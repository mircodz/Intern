using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Intern.Internal;

namespace Intern;

/// <summary>
/// A thread-safe string interner that keeps every canonical string alive for the lifetime of the interner.
/// </summary>
/// <remarks>
/// <para>
/// Interns from <see cref="string"/>, <see cref="ReadOnlySpan{T}"/> of <see cref="char"/>, or UTF-8 bytes,
/// allocating only the first time a given string is seen. Comparison is ordinal.
/// </para>
/// <para>
/// Lookups do not take locks and do not allocate. Only adding a new string takes a lock. Strings start out
/// hashed with a fast non-randomized hash. If an insert detects a flood of collisions, the table switches
/// to the randomized <see cref="string.GetHashCode(ReadOnlySpan{char})"/>.
/// </para>
/// </remarks>
[DebuggerDisplay("Count = {Count}")]
public sealed class StringInterner : IReadOnlyCollection<string>
{
    private Table _table;
    private int _count;
    private readonly Lock _lock = new();

    /// <summary>Creates an empty interner.</summary>
    public StringInterner()
        : this(0, null)
    {
    }

    /// <summary>Creates an empty interner.</summary>
    /// <param name="capacity">The number of strings to make room for before the interner has to grow.</param>
    /// <param name="options">The options, or <see langword="null"/> for the defaults.</param>
    public StringInterner(int capacity = 0, InternerOptions? options = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(capacity);
        _table = new Table(new Entry[HashHelpers.CapacityFor(capacity)], randomized: false);
        AllowNull = options?.AllowNull ?? false;
    }

    /// <summary>
    /// Whether <see cref="Intern(string)"/> returns <see langword="null"/> for a <see langword="null"/> string
    /// instead of throwing. Set with <see cref="InternerOptions.AllowNull"/>.
    /// </summary>
    public bool AllowNull { get; }

    /// <summary>The number of distinct strings in the interner.</summary>
    public int Count => Volatile.Read(ref _count);

    /// <summary>
    /// Returns the canonical string equal to <paramref name="value"/>, adding <paramref name="value"/> itself as
    /// the canonical instance if no equal string is present.
    /// </summary>
    /// <param name="value">The string to intern.</param>
    /// <returns>
    /// The canonical string, or <see langword="null"/> if <paramref name="value"/> is <see langword="null"/> and
    /// <see cref="AllowNull"/> is <see langword="true"/>, in which case nothing is added.
    /// </returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="value"/> is <see langword="null"/> and <see cref="AllowNull"/> is <see langword="false"/>.
    /// </exception>
    [return: NotNullIfNotNull(nameof(value))]
    public string? Intern(string? value)
    {
        if (value is null)
        {
            return NullArgument(nameof(value));
        }

        Table table = Volatile.Read(ref _table);
        uint hash = StringHash.Compute(value, table.Randomized);
        int index = table.Find(value, hash);
        if (index >= 0)
        {
            return table.ValueAt(index);
        }

        return AddSlow(value, value, hash, table);
    }

    /// <summary>
    /// Returns the canonical string equal to <paramref name="value"/>, allocating it only if no equal string
    /// is present.
    /// </summary>
    /// <param name="value">The characters to intern.</param>
    /// <returns>The canonical string.</returns>
    public string Intern(ReadOnlySpan<char> value)
    {
        Table table = Volatile.Read(ref _table);
        uint hash = StringHash.Compute(value, table.Randomized);
        int index = table.Find(value, hash);
        if (index >= 0)
        {
            return table.ValueAt(index);
        }

        return AddSlow(value, null, hash, table);
    }

    /// <summary>
    /// Returns the canonical string for the UTF-8 encoded <paramref name="utf8"/>, allocating it only if no
    /// equal string is present. Invalid UTF-8 is replaced with U+FFFD, as <see cref="System.Text.Encoding.UTF8"/> does.
    /// </summary>
    /// <param name="utf8">The UTF-8 bytes to decode and intern.</param>
    /// <returns>The canonical string.</returns>
    public string InternUtf8(ReadOnlySpan<byte> utf8)
    {
        if (utf8.Length <= Utf8Decoder.StackThreshold)
        {
            Span<char> buffer = stackalloc char[Utf8Decoder.StackThreshold];
            return Intern(buffer[..Utf8Decoder.Decode(utf8, buffer)]);
        }

        return InternUtf8Pooled(utf8);
    }

    /// <summary>Looks up the canonical string equal to <paramref name="value"/> without adding it.</summary>
    /// <param name="value">The characters to look up.</param>
    /// <param name="interned">The canonical string, if present.</param>
    /// <returns><see langword="true"/> if an equal string is interned.</returns>
    public bool TryGetValue(ReadOnlySpan<char> value, [NotNullWhen(true)] out string? interned)
    {
        Table table = Volatile.Read(ref _table);
        int index = table.Find(value, StringHash.Compute(value, table.Randomized));
        if (index >= 0)
        {
            interned = table.ValueAt(index);
            return true;
        }

        interned = null;
        return false;
    }

    /// <summary>Whether a string equal to <paramref name="value"/> is interned.</summary>
    /// <param name="value">The characters to look up.</param>
    public bool Contains(ReadOnlySpan<char> value) => TryGetValue(value, out _);

    /// <summary>Removes every string. Threads racing with the call may still observe strings interned before it.</summary>
    public void Clear()
    {
        lock (_lock)
        {
            Volatile.Write(ref _table, new Table(new Entry[HashHelpers.MinCapacity], _table.Randomized));
            Volatile.Write(ref _count, 0);
        }
    }

    /// <summary>Enumerates the interned strings in no particular order. Concurrent additions may or may not be observed.</summary>
    public Enumerator GetEnumerator() => new(Volatile.Read(ref _table).Entries);

    IEnumerator<string> IEnumerable<string>.GetEnumerator() => GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    /// <summary>Whether the table switched to randomized hashing after detecting colliding inputs.</summary>
    internal bool IsRandomized => Volatile.Read(ref _table).Randomized;

    /// <summary>
    /// Returns <see langword="null"/> for a <see langword="null"/> argument if <see cref="AllowNull"/> is set, and
    /// throws otherwise. Kept out of line so the callers stay small.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private string? NullArgument(string paramName)
    {
        if (!AllowNull)
        {
            ThrowHelper.ThrowArgumentNull(paramName);
        }

        return null;
    }

    private string InternUtf8Pooled(ReadOnlySpan<byte> utf8)
    {
        char[] rented = Utf8Decoder.Rent(utf8.Length);
        try
        {
            return Intern(rented.AsSpan(0, Utf8Decoder.Decode(utf8, rented)));
        }
        finally
        {
            Utf8Decoder.Return(rented);
        }
    }

    private string AddSlow(ReadOnlySpan<char> value, string? instance, uint hash, Table seen)
    {
        lock (_lock)
        {
            Table table = _table;
            if (table.Randomized != seen.Randomized)
            {
                hash = StringHash.Compute(value, table.Randomized);
            }

            int index = table.Find(value, hash);
            if (index >= 0)
            {
                return table.ValueAt(index);
            }

            int slot = ~index;
            int count = _count + 1;

            if (!table.Randomized && table.ProbeLength(hash, slot) > HashHelpers.MaxProbeLengthBeforeRandomizing)
            {
                table = Rebuild(table, table.Entries.Length, randomized: true);
                hash = StringHash.Randomized(value);
                slot = ~table.Find(value, hash);
            }

            if (HashHelpers.IsOverloaded(count, table.Entries.Length))
            {
                if (table.Entries.Length >= HashHelpers.MaxCapacity)
                {
                    HashHelpers.ThrowCapacityExceeded();
                }

                table = Rebuild(table, table.Entries.Length * 2, table.Randomized);
                slot = ~table.Find(value, hash);
            }

            instance ??= value.ToString();
            ref Entry entry = ref table.Entries[slot];
            entry.Value = instance;
            Volatile.Write(ref entry.Hash, hash);
            Volatile.Write(ref _count, count);
            return instance;
        }
    }

    private Table Rebuild(Table table, int capacity, bool randomized)
    {
        var entries = new Entry[capacity];
        uint mask = (uint)capacity - 1;
        int shift = HashHelpers.ShiftFor(capacity);
        bool rehash = randomized != table.Randomized;

        foreach (ref readonly Entry entry in table.Entries.AsSpan())
        {
            if (entry.Hash == 0)
            {
                continue;
            }

            uint hash = rehash ? StringHash.Randomized(entry.Value) : entry.Hash;
            uint index = hash >> shift;
            while (entries[index].Hash != 0)
            {
                index = (index + 1) & mask;
            }

            entries[index] = new Entry { Value = entry.Value, Hash = hash };
        }

        var rebuilt = new Table(entries, randomized);
        Volatile.Write(ref _table, rebuilt);
        return rebuilt;
    }

    private struct Entry
    {
        public string Value;

        /// <summary>Hash of <see cref="Value"/>; 0 marks an empty slot. Written last, with release semantics.</summary>
        public uint Hash;
    }

    /// <summary>An immutable pairing of slots with the hash function that placed them, so readers never mix the two.</summary>
    private sealed class Table(Entry[] entries, bool randomized)
    {
        public readonly Entry[] Entries = entries;
        public readonly bool Randomized = randomized;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public string ValueAt(int index) => Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(Entries), index).Value;

        /// <summary>Index of the entry equal to <paramref name="value"/>, or the complement of the empty slot that ends its probe sequence.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Find(ReadOnlySpan<char> value, uint hash)
        {
            Entry[] entries = Entries;
            ref Entry first = ref MemoryMarshal.GetArrayDataReference(entries);
            uint mask = (uint)entries.Length - 1;
            uint index = hash >> HashHelpers.ShiftFor(entries.Length);

            while (true)
            {
                ref Entry entry = ref Unsafe.Add(ref first, index);
                uint stored = Volatile.Read(ref entry.Hash);
                if (stored == hash && value.SequenceEqual(entry.Value))
                {
                    return (int)index;
                }

                if (stored == 0)
                {
                    return ~(int)index;
                }

                index = (index + 1) & mask;
            }
        }

        public int ProbeLength(uint hash, int slot)
        {
            uint home = hash >> HashHelpers.ShiftFor(Entries.Length);
            return (int)(((uint)slot - home) & ((uint)Entries.Length - 1));
        }
    }

    /// <summary>Enumerates the strings of a <see cref="StringInterner"/>.</summary>
    public struct Enumerator : IEnumerator<string>
    {
        private readonly Entry[] _entries;
        private int _index;

        internal Enumerator(object entries)
        {
            _entries = (Entry[])entries;
            _index = -1;
            Current = null!;
        }

        /// <inheritdoc />
        public string Current { get; private set; }

        readonly object IEnumerator.Current => Current;

        /// <inheritdoc />
        public bool MoveNext()
        {
            while (++_index < _entries.Length)
            {
                ref Entry entry = ref _entries[_index];
                if (Volatile.Read(ref entry.Hash) != 0)
                {
                    Current = entry.Value;
                    return true;
                }
            }

            Current = null!;
            return false;
        }

        /// <inheritdoc />
        public void Reset()
        {
            _index = -1;
            Current = null!;
        }

        /// <inheritdoc />
        public readonly void Dispose()
        {
        }
    }
}
