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
/// A thread-safe string interner that does not keep canonical strings alive. Once nothing else references
/// a canonical string, the garbage collector can reclaim it and the next equal string becomes canonical.
/// </summary>
/// <remarks>
/// <para>
/// Interns from <see cref="string"/>, <see cref="ReadOnlySpan{T}"/> of <see cref="char"/>, or UTF-8 bytes,
/// allocating only when no equal live string is present. Comparison is ordinal.
/// </para>
/// <para>
/// Lookups do not take locks and do not allocate. Only adding a new string takes a lock. Slots of collected
/// strings are reused by later inserts and dropped whenever the table is resized, or explicitly with
/// <see cref="Prune"/>. Hashing works as in <see cref="StringInterner"/>: a fast hash that switches to a
/// randomized one if an insert detects a flood of collisions.
/// </para>
/// </remarks>
[DebuggerDisplay("Count = {Count}")]
public sealed class WeakStringInterner : IEnumerable<string>
{
    private Table _table;
    private int _used;
    private readonly WeakHandleStore<string> _handles = new();
    private readonly Lock _lock = new();

    /// <summary>Creates an empty interner.</summary>
    public WeakStringInterner()
        : this(0, null)
    {
    }

    /// <summary>Creates an empty interner.</summary>
    /// <param name="capacity">The number of strings to make room for before the interner has to grow.</param>
    /// <param name="options">The options, or <see langword="null"/> for the defaults.</param>
    public WeakStringInterner(int capacity = 0, InternerOptions? options = null)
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

    /// <summary>
    /// The number of occupied slots. This is an upper bound on the number of live strings, because it includes
    /// strings that were collected but whose slots have not yet been reused or pruned.
    /// </summary>
    public int Count => Volatile.Read(ref _used);

    /// <summary>
    /// Returns the canonical string equal to <paramref name="value"/>, adding <paramref name="value"/> itself as
    /// the canonical instance if no equal live string is present.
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
        return Find(table, value, hash) ?? AddSlow(value, value, hash, table);
    }

    /// <summary>
    /// Returns the canonical string equal to <paramref name="value"/>, allocating it only if no equal live
    /// string is present.
    /// </summary>
    /// <param name="value">The characters to intern.</param>
    /// <returns>The canonical string.</returns>
    public string Intern(ReadOnlySpan<char> value)
    {
        Table table = Volatile.Read(ref _table);
        uint hash = StringHash.Compute(value, table.Randomized);
        return Find(table, value, hash) ?? AddSlow(value, null, hash, table);
    }

    /// <summary>
    /// Returns the canonical string for the UTF-8 encoded <paramref name="utf8"/>, allocating it only if no
    /// equal live string is present. Invalid UTF-8 is replaced with U+FFFD, as <see cref="System.Text.Encoding.UTF8"/> does.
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

    /// <summary>Looks up the live canonical string equal to <paramref name="value"/> without adding it.</summary>
    /// <param name="value">The characters to look up.</param>
    /// <param name="interned">The canonical string, if present.</param>
    /// <returns><see langword="true"/> if an equal string is interned and alive.</returns>
    public bool TryGetValue(ReadOnlySpan<char> value, [NotNullWhen(true)] out string? interned)
    {
        Table table = Volatile.Read(ref _table);
        interned = Find(table, value, StringHash.Compute(value, table.Randomized));
        return interned is not null;
    }

    /// <summary>Whether a live string equal to <paramref name="value"/> is interned.</summary>
    /// <param name="value">The characters to look up.</param>
    public bool Contains(ReadOnlySpan<char> value) => TryGetValue(value, out _);

    /// <summary>Removes every string. Threads racing with the call may still observe strings interned before it.</summary>
    public void Clear()
    {
        lock (_lock)
        {
            foreach (ref readonly Entry entry in _table.Entries.AsSpan())
            {
                if (entry.Hash != 0)
                {
                    _handles.Return(entry.Handle);
                }
            }

            Volatile.Write(ref _table, new Table(new Entry[HashHelpers.MinCapacity], _table.Randomized));
            Volatile.Write(ref _used, 0);
        }
    }

    /// <summary>Drops the slots of collected strings and shrinks the table to fit the strings that are still alive.</summary>
    /// <returns>The number of slots reclaimed.</returns>
    public int Prune()
    {
        lock (_lock)
        {
            int before = _used;
            Rebuild(_table, extra: 0, _table.Randomized);
            return before - _used;
        }
    }

    /// <summary>Enumerates the live strings in no particular order. Concurrent additions may or may not be observed.</summary>
    public Enumerator GetEnumerator() => new(this);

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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private string? Find(Table table, ReadOnlySpan<char> value, uint hash)
    {
        Entry[] entries = table.Entries;
        ref Entry first = ref MemoryMarshal.GetArrayDataReference(entries);
        uint mask = (uint)entries.Length - 1;
        uint index = hash >> HashHelpers.ShiftFor(entries.Length);
        string? found = null;

        while (true)
        {
            ref Entry entry = ref Unsafe.Add(ref first, index);
            uint stored = Volatile.Read(ref entry.Hash);
            if (stored == hash && entry.Handle.TryGetTarget(out string? target) && value.SequenceEqual(target))
            {
                found = target;
                break;
            }

            if (stored == 0)
            {
                break;
            }

            index = (index + 1) & mask;
        }

        // Handles are freed when the interner is finalized; it must stay reachable while they are dereferenced.
        GC.KeepAlive(this);
        return found;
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

            ref Entry slot = ref FindSlotLocked(ref table, value, ref hash, out string? existing);
            if (existing is not null)
            {
                return existing;
            }

            instance ??= value.ToString();
            if (slot.Hash != 0)
            {
                // A collected slot: re-point its handle. Racing readers see null or this string, which is canonical.
                slot.Handle.SetTarget(instance);
            }
            else
            {
                slot.Handle = _handles.Rent(instance);
                Volatile.Write(ref _used, _used + 1);
            }

            Volatile.Write(ref slot.Hash, hash);
            return instance;
        }
    }

    /// <summary>
    /// Finds the live entry equal to <paramref name="value"/>, or else the slot to insert it into: the first
    /// collected slot on its probe sequence, or the empty slot that ends it. May switch to randomized hashing
    /// or grow, updating <paramref name="table"/> and <paramref name="hash"/>. Caller holds the lock.
    /// </summary>
    private ref Entry FindSlotLocked(ref Table table, ReadOnlySpan<char> value, ref uint hash, out string? existing)
    {
        Entry[] entries = table.Entries;
        uint mask = (uint)entries.Length - 1;
        uint home = hash >> HashHelpers.ShiftFor(entries.Length);
        uint index = home;
        int reusable = -1;

        while (true)
        {
            ref Entry entry = ref entries[index];
            if (entry.Hash == 0)
            {
                break;
            }

            if (entry.Handle.TryGetTarget(out string? target))
            {
                if (entry.Hash == hash && value.SequenceEqual(target))
                {
                    existing = target;
                    return ref entry;
                }
            }
            else if (reusable < 0)
            {
                reusable = (int)index;
            }

            index = (index + 1) & mask;
        }

        existing = null;
        if (reusable >= 0)
        {
            return ref entries[reusable];
        }

        bool randomize = !table.Randomized && ((index - home) & mask) > HashHelpers.MaxProbeLengthBeforeRandomizing;
        if (randomize || HashHelpers.IsOverloaded(_used + 1, entries.Length))
        {
            table = Rebuild(table, extra: 1, table.Randomized || randomize);
            if (randomize)
            {
                hash = StringHash.Randomized(value);
            }

            entries = table.Entries;
            mask = (uint)entries.Length - 1;
            index = hash >> HashHelpers.ShiftFor(entries.Length);
            while (entries[index].Hash != 0)
            {
                index = (index + 1) & mask;
            }
        }

        return ref entries[index];
    }

    /// <summary>
    /// Copies live entries into a table sized for them plus <paramref name="extra"/>, recycling the handles of
    /// collected ones, and rehashing if <paramref name="randomized"/> differs. Caller holds the lock.
    /// </summary>
    private Table Rebuild(Table table, int extra, bool randomized)
    {
        int live = 0;
        foreach (ref readonly Entry entry in table.Entries.AsSpan())
        {
            if (entry.Hash != 0 && entry.Handle.TryGetTarget(out _))
            {
                live++;
            }
        }

        // Leave headroom so a table full of live strings doubles instead of rebuilding on every insert.
        int capacity = HashHelpers.CapacityFor(extra == 0 ? live : (live + extra) * 2);
        var entries = new Entry[capacity];
        uint mask = (uint)capacity - 1;
        int shift = HashHelpers.ShiftFor(capacity);
        bool rehash = randomized != table.Randomized;
        int used = 0;

        foreach (ref readonly Entry entry in table.Entries.AsSpan())
        {
            if (entry.Hash == 0)
            {
                continue;
            }

            if (!entry.Handle.TryGetTarget(out string? target))
            {
                _handles.Return(entry.Handle);
                continue;
            }

            uint hash = rehash ? StringHash.Randomized(target) : entry.Hash;
            uint index = hash >> shift;
            while (entries[index].Hash != 0)
            {
                index = (index + 1) & mask;
            }

            entries[index] = new Entry { Handle = entry.Handle, Hash = hash };
            used++;
        }

        var rebuilt = new Table(entries, randomized);
        Volatile.Write(ref _table, rebuilt);
        Volatile.Write(ref _used, used);
        return rebuilt;
    }

    private struct Entry
    {
        public WeakGCHandle<string> Handle;

        /// <summary>Hash of the string the slot was filled with; 0 marks an empty slot. Written last, with release semantics.</summary>
        public uint Hash;
    }

    /// <summary>An immutable pairing of slots with the hash function that placed them, so readers never mix the two.</summary>
    private sealed class Table(Entry[] entries, bool randomized)
    {
        public readonly Entry[] Entries = entries;
        public readonly bool Randomized = randomized;
    }

    /// <summary>Enumerates the live strings of a <see cref="WeakStringInterner"/>.</summary>
    public struct Enumerator : IEnumerator<string>
    {
        private readonly WeakStringInterner _interner;
        private readonly Entry[] _entries;
        private int _index;

        internal Enumerator(WeakStringInterner interner)
        {
            _interner = interner;
            _entries = Volatile.Read(ref interner._table).Entries;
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
                if (Volatile.Read(ref entry.Hash) != 0 && entry.Handle.TryGetTarget(out string? target))
                {
                    Current = target;
                    GC.KeepAlive(_interner);
                    return true;
                }
            }

            Current = null!;
            GC.KeepAlive(_interner);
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
