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
/// A thread-safe interner that maps every value to a single canonical instance and keeps that instance
/// alive for the lifetime of the interner.
/// </summary>
/// <typeparam name="T">The type of values to intern.</typeparam>
/// <remarks>
/// <para>
/// Lookups do not take locks and do not allocate. Only adding a new value takes a lock. Entries are
/// never removed except by <see cref="Clear"/>.
/// </para>
/// <para>
/// To intern from another representation of a value without first building a <typeparamref name="T"/>
/// (for example from <see cref="ReadOnlySpan{T}"/> of <see cref="char"/> when <typeparamref name="T"/> is
/// <see cref="string"/>), use <see cref="GetAlternateLookup{TAlternate}"/> with a comparer that implements
/// <see cref="IAlternateEqualityComparer{TAlternate, T}"/>. For strings, <see cref="StringInterner"/> is faster.
/// </para>
/// </remarks>
[DebuggerDisplay("Count = {Count}")]
public sealed class Interner<T> : IReadOnlyCollection<T>
{
    private Entry[] _entries;
    private int _count;
    private readonly IEqualityComparer<T>? _comparer;
    private readonly Lock _lock = new();

    /// <summary>Creates an empty interner that uses the default equality comparer.</summary>
    public Interner()
        : this(0, null, null)
    {
    }

    /// <summary>Creates an empty interner that uses <paramref name="comparer"/>.</summary>
    /// <param name="comparer">The comparer, or <see langword="null"/> for <see cref="EqualityComparer{T}.Default"/>.</param>
    public Interner(IEqualityComparer<T>? comparer)
        : this(0, comparer)
    {
    }

    /// <summary>Creates an empty interner.</summary>
    /// <param name="capacity">The number of values to make room for before the interner has to grow.</param>
    /// <param name="comparer">The comparer, or <see langword="null"/> for <see cref="EqualityComparer{T}.Default"/>.</param>
    /// <param name="options">The options, or <see langword="null"/> for the defaults.</param>
    public Interner(int capacity = 0, IEqualityComparer<T>? comparer = null, InternerOptions? options = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(capacity);

        _entries = new Entry[HashHelpers.CapacityFor(capacity)];
        AllowNull = options?.AllowNull ?? false;

        if (typeof(T) == typeof(string) && (comparer is null || ReferenceEquals(comparer, EqualityComparer<string>.Default)))
        {
            // Same semantics and hash codes as the default comparer, but it also supports ReadOnlySpan<char> alternate lookups.
            _comparer = (IEqualityComparer<T>)(object)StringComparer.Ordinal;
        }
        else if (!typeof(T).IsValueType)
        {
            _comparer = comparer ?? EqualityComparer<T>.Default;
        }
        else if (comparer is not null && !ReferenceEquals(comparer, EqualityComparer<T>.Default))
        {
            _comparer = comparer;
        }
    }

    /// <summary>The comparer that decides which values are equal.</summary>
    public IEqualityComparer<T> Comparer => _comparer ?? EqualityComparer<T>.Default;

    /// <summary>
    /// Whether <see cref="Intern(T)"/> returns <see langword="null"/> for a <see langword="null"/> value instead of
    /// throwing. Set with <see cref="InternerOptions.AllowNull"/>.
    /// </summary>
    public bool AllowNull { get; }

    /// <summary>The number of distinct values in the interner.</summary>
    public int Count => Volatile.Read(ref _count);

    /// <summary>
    /// Returns the canonical instance equal to <paramref name="value"/>, adding <paramref name="value"/> as the
    /// canonical instance if no equal value is present.
    /// </summary>
    /// <param name="value">The value to intern.</param>
    /// <returns>
    /// The canonical instance, or <see langword="null"/> if <paramref name="value"/> is <see langword="null"/> and
    /// <see cref="AllowNull"/> is <see langword="true"/>, in which case nothing is added.
    /// </returns>
    /// <remarks>
    /// To pass <see langword="null"/> without nullable warnings, use a nullable type argument, such as
    /// <c>Interner&lt;string?&gt;</c>.
    /// </remarks>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="value"/> is <see langword="null"/> and <see cref="AllowNull"/> is <see langword="false"/>.
    /// </exception>
    [return: NotNullIfNotNull(nameof(value))]
    public T Intern(T value)
    {
        if (value is null)
        {
            return NullArgument(nameof(value));
        }

        uint hash = Hash(value);
        Entry[] entries = Volatile.Read(ref _entries);
        int index = Find(entries, value, hash);
        if (index >= 0)
        {
            return Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(entries), index).Value!;
        }

        return AddSlow(value, hash)!;
    }

    /// <summary>Looks up the canonical instance equal to <paramref name="equalValue"/> without adding it.</summary>
    /// <param name="equalValue">The value to look up.</param>
    /// <param name="actualValue">The canonical instance, if present.</param>
    /// <returns>
    /// <see langword="true"/> if an equal value is interned; <see langword="false"/> if not, or if
    /// <paramref name="equalValue"/> is <see langword="null"/> and <see cref="AllowNull"/> is <see langword="true"/>.
    /// </returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="equalValue"/> is <see langword="null"/> and <see cref="AllowNull"/> is <see langword="false"/>.
    /// </exception>
    public bool TryGetValue(T equalValue, [MaybeNullWhen(false)] out T actualValue)
    {
        if (equalValue is null)
        {
            actualValue = NullArgument(nameof(equalValue));
            return false;
        }

        Entry[] entries = Volatile.Read(ref _entries);
        int index = Find(entries, equalValue, Hash(equalValue));
        if (index >= 0)
        {
            actualValue = Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(entries), index).Value;
            return true;
        }

        actualValue = default;
        return false;
    }

    /// <summary>Whether a value equal to <paramref name="value"/> is interned.</summary>
    /// <param name="value">The value to look up.</param>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="value"/> is <see langword="null"/> and <see cref="AllowNull"/> is <see langword="false"/>.
    /// </exception>
    public bool Contains(T value) => TryGetValue(value, out _);

    /// <summary>Removes every value. Threads racing with the call may still observe values interned before it.</summary>
    public void Clear()
    {
        lock (_lock)
        {
            Volatile.Write(ref _entries, new Entry[HashHelpers.MinCapacity]);
            Volatile.Write(ref _count, 0);
        }
    }

    /// <summary>
    /// Gets a view of the interner that interns and looks up <typeparamref name="TAlternate"/> keys, such as
    /// <see cref="ReadOnlySpan{T}"/> of <see cref="char"/> for an <c>Interner&lt;string&gt;</c>.
    /// </summary>
    /// <typeparam name="TAlternate">The alternate key type.</typeparam>
    /// <exception cref="InvalidOperationException">
    /// The comparer does not implement <see cref="IAlternateEqualityComparer{TAlternate, T}"/>.
    /// </exception>
    public AlternateLookup<TAlternate> GetAlternateLookup<TAlternate>()
        where TAlternate : allows ref struct
    {
        if (!TryGetAlternateLookup(out AlternateLookup<TAlternate> lookup))
        {
            ThrowHelper.ThrowIncompatibleComparer();
        }

        return lookup;
    }

    /// <summary>Tries to get a view of the interner that interns and looks up <typeparamref name="TAlternate"/> keys.</summary>
    /// <typeparam name="TAlternate">The alternate key type.</typeparam>
    /// <param name="lookup">The view, if the comparer supports <typeparamref name="TAlternate"/>.</param>
    /// <returns><see langword="true"/> if the comparer implements <see cref="IAlternateEqualityComparer{TAlternate, T}"/>.</returns>
    public bool TryGetAlternateLookup<TAlternate>(out AlternateLookup<TAlternate> lookup)
        where TAlternate : allows ref struct
    {
        if (_comparer is IAlternateEqualityComparer<TAlternate, T> alternate)
        {
            lookup = new AlternateLookup<TAlternate>(this, alternate);
            return true;
        }

        lookup = default;
        return false;
    }

    /// <summary>Enumerates the interned values in no particular order. Concurrent additions may or may not be observed.</summary>
    public Enumerator GetEnumerator() => new(Volatile.Read(ref _entries));

    IEnumerator<T> IEnumerable<T>.GetEnumerator() => GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    /// <summary>
    /// Returns <see langword="null"/> for a <see langword="null"/> argument if <see cref="AllowNull"/> is set, and
    /// throws otherwise. Kept out of line so the callers stay small enough to inline.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private T NullArgument(string paramName)
    {
        if (!AllowNull)
        {
            ThrowHelper.ThrowArgumentNull(paramName);
        }

        return default!;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint Hash(T value)
    {
        if (typeof(T).IsValueType && _comparer is null)
        {
            return HashHelpers.Condition(EqualityComparer<T>.Default.GetHashCode(value!));
        }

        return HashHelpers.Condition(_comparer!.GetHashCode(value!));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool AreEqual(T stored, T value)
    {
        if (typeof(T).IsValueType && _comparer is null)
        {
            return EqualityComparer<T>.Default.Equals(stored, value);
        }

        return _comparer!.Equals(stored, value);
    }

    /// <summary>Index of the entry equal to <paramref name="value"/>, or the complement of the empty slot that ends its probe sequence.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int Find(Entry[] entries, T value, uint hash)
    {
        ref Entry first = ref MemoryMarshal.GetArrayDataReference(entries);
        uint mask = (uint)entries.Length - 1;
        uint index = hash >> HashHelpers.ShiftFor(entries.Length);

        while (true)
        {
            ref Entry entry = ref Unsafe.Add(ref first, index);
            uint stored = Volatile.Read(ref entry.Hash);
            if (stored == hash && AreEqual(entry.Value, value))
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

    private T AddSlow(T value, uint hash)
    {
        lock (_lock)
        {
            Entry[] entries = _entries;
            int index = Find(entries, value, hash);
            if (index >= 0)
            {
                return entries[index].Value;
            }

            Publish(ref entries, ~index, value, hash);
            return value;
        }
    }

    /// <summary>Stores a value known to be absent into <paramref name="slot"/>, growing the table first if needed. Caller holds the lock.</summary>
    private void Publish(ref Entry[] entries, int slot, T value, uint hash)
    {
        int count = _count + 1;
        if (HashHelpers.IsOverloaded(count, entries.Length))
        {
            entries = Grow(entries);
            slot = ~Find(entries, value, hash);
        }

        ref Entry entry = ref entries[slot];
        entry.Value = value;
        Volatile.Write(ref entry.Hash, hash);
        Volatile.Write(ref _count, count);
    }

    private Entry[] Grow(Entry[] entries)
    {
        if (entries.Length >= HashHelpers.MaxCapacity)
        {
            HashHelpers.ThrowCapacityExceeded();
        }

        var grown = new Entry[entries.Length * 2];
        uint mask = (uint)grown.Length - 1;
        int shift = HashHelpers.ShiftFor(grown.Length);

        foreach (ref readonly Entry entry in entries.AsSpan())
        {
            if (entry.Hash == 0)
            {
                continue;
            }

            uint index = entry.Hash >> shift;
            while (grown[index].Hash != 0)
            {
                index = (index + 1) & mask;
            }

            grown[index] = entry;
        }

        Volatile.Write(ref _entries, grown);
        return grown;
    }

    private struct Entry
    {
        public T Value;

        /// <summary>Conditioned hash of <see cref="Value"/>; 0 marks an empty slot. Written last, with release semantics.</summary>
        public uint Hash;
    }

    /// <summary>Enumerates the values of an <see cref="Interner{T}"/>.</summary>
    public struct Enumerator : IEnumerator<T>
    {
        private readonly Entry[] _entries;
        private int _index;

        internal Enumerator(object entries)
        {
            _entries = (Entry[])entries;
            _index = -1;
            Current = default!;
        }

        /// <inheritdoc />
        public T Current { get; private set; }

        readonly object? IEnumerator.Current => Current;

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

            Current = default!;
            return false;
        }

        /// <inheritdoc />
        public void Reset()
        {
            _index = -1;
            Current = default!;
        }

        /// <inheritdoc />
        public readonly void Dispose()
        {
        }
    }

    /// <summary>
    /// A view of an <see cref="Interner{T}"/> that interns and looks up <typeparamref name="TAlternate"/> keys,
    /// creating the canonical <typeparamref name="T"/> only when a key is not yet interned.
    /// </summary>
    /// <typeparam name="TAlternate">The alternate key type.</typeparam>
    public readonly struct AlternateLookup<TAlternate>
        where TAlternate : allows ref struct
    {
        private readonly IAlternateEqualityComparer<TAlternate, T> _comparer;

        internal AlternateLookup(Interner<T> interner, IAlternateEqualityComparer<TAlternate, T> comparer)
        {
            Interner = interner;
            _comparer = comparer;
        }

        /// <summary>The interner this view reads from and adds to.</summary>
        public Interner<T> Interner { get; }

        /// <summary>
        /// Returns the canonical instance equal to <paramref name="key"/>, creating and adding one with
        /// <see cref="IAlternateEqualityComparer{TAlternate, T}.Create"/> if none is present.
        /// </summary>
        /// <param name="key">The key to intern.</param>
        /// <returns>The canonical instance.</returns>
        public T Intern(TAlternate key)
        {
            uint hash = HashHelpers.Condition(_comparer.GetHashCode(key));
            Entry[] entries = Volatile.Read(ref Interner._entries);
            int index = Find(entries, key, hash);
            if (index >= 0)
            {
                return Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(entries), index).Value;
            }

            return AddSlow(key, hash);
        }

        /// <summary>Looks up the canonical instance equal to <paramref name="key"/> without adding it.</summary>
        /// <param name="key">The key to look up.</param>
        /// <param name="value">The canonical instance, if present.</param>
        /// <returns><see langword="true"/> if an equal value is interned.</returns>
        public bool TryGetValue(TAlternate key, [MaybeNullWhen(false)] out T value)
        {
            Entry[] entries = Volatile.Read(ref Interner._entries);
            int index = Find(entries, key, HashHelpers.Condition(_comparer.GetHashCode(key)));
            if (index >= 0)
            {
                value = Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(entries), index).Value;
                return true;
            }

            value = default;
            return false;
        }

        /// <summary>Whether a value equal to <paramref name="key"/> is interned.</summary>
        /// <param name="key">The key to look up.</param>
        public bool Contains(TAlternate key) => TryGetValue(key, out _);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int Find(Entry[] entries, TAlternate key, uint hash)
        {
            ref Entry first = ref MemoryMarshal.GetArrayDataReference(entries);
            uint mask = (uint)entries.Length - 1;
            uint index = hash >> HashHelpers.ShiftFor(entries.Length);

            while (true)
            {
                ref Entry entry = ref Unsafe.Add(ref first, index);
                uint stored = Volatile.Read(ref entry.Hash);
                if (stored == hash && _comparer.Equals(key, entry.Value))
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

        private T AddSlow(TAlternate key, uint hash)
        {
            Interner<T> interner = Interner;
            lock (interner._lock)
            {
                Entry[] entries = interner._entries;
                int index = Find(entries, key, hash);
                if (index >= 0)
                {
                    return entries[index].Value;
                }

                T value = _comparer.Create(key);
                if (value is null)
                {
                    ThrowHelper.ThrowCreatedNull();
                }

                interner.Publish(ref entries, ~index, value, hash);
                return value;
            }
        }
    }
}
