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
/// A thread-safe interner that maps every value to a single canonical instance without keeping that
/// instance alive. Once nothing else references a canonical instance, the garbage collector can reclaim
/// it and the next equal value becomes canonical.
/// </summary>
/// <typeparam name="T">The type of values to intern.</typeparam>
/// <remarks>
/// <para>
/// Lookups do not take locks and do not allocate. Only adding a new value takes a lock. Slots of collected
/// values are reused by later inserts and dropped whenever the table is resized, or explicitly with
/// <see cref="Prune"/>.
/// </para>
/// <para>
/// To intern from another representation of a value, use <see cref="GetAlternateLookup{TAlternate}"/> with a
/// comparer that implements <see cref="IAlternateEqualityComparer{TAlternate, T}"/>. For strings,
/// <see cref="WeakStringInterner"/> is faster.
/// </para>
/// </remarks>
[DebuggerDisplay("Count = {Count}")]
public sealed class WeakInterner<T> : IEnumerable<T>
    where T : class
{
    private Entry[] _entries;
    private int _used;
    private readonly IEqualityComparer<T> _comparer;
    private readonly WeakHandleStore<T> _handles = new();
    private readonly Lock _lock = new();

    /// <summary>Creates an empty interner that uses the default equality comparer.</summary>
    public WeakInterner()
        : this(0, null, null)
    {
    }

    /// <summary>Creates an empty interner that uses <paramref name="comparer"/>.</summary>
    /// <param name="comparer">The comparer, or <see langword="null"/> for <see cref="EqualityComparer{T}.Default"/>.</param>
    public WeakInterner(IEqualityComparer<T>? comparer)
        : this(0, comparer)
    {
    }

    /// <summary>Creates an empty interner.</summary>
    /// <param name="capacity">The number of values to make room for before the interner has to grow.</param>
    /// <param name="comparer">The comparer, or <see langword="null"/> for <see cref="EqualityComparer{T}.Default"/>.</param>
    /// <param name="options">The options, or <see langword="null"/> for the defaults.</param>
    public WeakInterner(int capacity = 0, IEqualityComparer<T>? comparer = null, InternerOptions? options = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(capacity);

        _entries = new Entry[HashHelpers.CapacityFor(capacity)];
        AllowNull = options?.AllowNull ?? false;

        if (typeof(T) == typeof(string) && (comparer is null || ReferenceEquals(comparer, EqualityComparer<string>.Default)))
        {
            // Same semantics and hash codes as the default comparer, but it also supports ReadOnlySpan<char> alternate lookups.
            _comparer = (IEqualityComparer<T>)(object)StringComparer.Ordinal;
        }
        else
        {
            _comparer = comparer ?? EqualityComparer<T>.Default;
        }
    }

    /// <summary>The comparer that decides which values are equal.</summary>
    public IEqualityComparer<T> Comparer => _comparer;

    /// <summary>
    /// Whether <see cref="Intern(T)"/> returns <see langword="null"/> for a <see langword="null"/> value instead of
    /// throwing. Set with <see cref="InternerOptions.AllowNull"/>.
    /// </summary>
    public bool AllowNull { get; }

    /// <summary>
    /// The number of occupied slots. This is an upper bound on the number of live values, because it includes
    /// values that were collected but whose slots have not yet been reused or pruned.
    /// </summary>
    public int Count => Volatile.Read(ref _used);

    /// <summary>
    /// Returns the canonical instance equal to <paramref name="value"/>, adding <paramref name="value"/> as the
    /// canonical instance if no equal live value is present.
    /// </summary>
    /// <param name="value">The value to intern.</param>
    /// <returns>
    /// The canonical instance, or <see langword="null"/> if <paramref name="value"/> is <see langword="null"/> and
    /// <see cref="AllowNull"/> is <see langword="true"/>, in which case nothing is added.
    /// </returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="value"/> is <see langword="null"/> and <see cref="AllowNull"/> is <see langword="false"/>.
    /// </exception>
    [return: NotNullIfNotNull(nameof(value))]
    public T? Intern(T? value)
    {
        if (value is null)
        {
            return NullArgument(nameof(value));
        }

        uint hash = HashHelpers.Condition(_comparer.GetHashCode(value));
        return Find(Volatile.Read(ref _entries), value, hash) ?? AddSlow(value, hash);
    }

    /// <summary>Looks up the live canonical instance equal to <paramref name="equalValue"/> without adding it.</summary>
    /// <param name="equalValue">The value to look up.</param>
    /// <param name="actualValue">The canonical instance, if present.</param>
    /// <returns>
    /// <see langword="true"/> if an equal value is interned and alive; <see langword="false"/> if not, or if
    /// <paramref name="equalValue"/> is <see langword="null"/> and <see cref="AllowNull"/> is <see langword="true"/>.
    /// </returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="equalValue"/> is <see langword="null"/> and <see cref="AllowNull"/> is <see langword="false"/>.
    /// </exception>
    public bool TryGetValue(T? equalValue, [NotNullWhen(true)] out T? actualValue)
    {
        if (equalValue is null)
        {
            actualValue = NullArgument(nameof(equalValue));
            return false;
        }

        actualValue = Find(Volatile.Read(ref _entries), equalValue, HashHelpers.Condition(_comparer.GetHashCode(equalValue)));
        return actualValue is not null;
    }

    /// <summary>Whether a live value equal to <paramref name="value"/> is interned.</summary>
    /// <param name="value">The value to look up.</param>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="value"/> is <see langword="null"/> and <see cref="AllowNull"/> is <see langword="false"/>.
    /// </exception>
    public bool Contains(T? value) => TryGetValue(value, out _);

    /// <summary>Removes every value. Threads racing with the call may still observe values interned before it.</summary>
    public void Clear()
    {
        lock (_lock)
        {
            foreach (ref readonly Entry entry in _entries.AsSpan())
            {
                if (entry.Hash != 0)
                {
                    _handles.Return(entry.Handle);
                }
            }

            Volatile.Write(ref _entries, new Entry[HashHelpers.MinCapacity]);
            Volatile.Write(ref _used, 0);
        }
    }

    /// <summary>
    /// Drops the slots of collected values and shrinks the table to fit the values that are still alive.
    /// </summary>
    /// <returns>The number of slots reclaimed.</returns>
    public int Prune()
    {
        lock (_lock)
        {
            int before = _used;
            Rebuild(_entries, extra: 0);
            return before - _used;
        }
    }

    /// <summary>
    /// Gets a view of the interner that interns and looks up <typeparamref name="TAlternate"/> keys, such as
    /// <see cref="ReadOnlySpan{T}"/> of <see cref="char"/> for a <c>WeakInterner&lt;string&gt;</c>.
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

    /// <summary>Enumerates the live values in no particular order. Concurrent additions may or may not be observed.</summary>
    public Enumerator GetEnumerator() => new(this);

    IEnumerator<T> IEnumerable<T>.GetEnumerator() => GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    /// <summary>
    /// Returns <see langword="null"/> for a <see langword="null"/> argument if <see cref="AllowNull"/> is set, and
    /// throws otherwise. Kept out of line so the callers stay small enough to inline.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private T? NullArgument(string paramName)
    {
        if (!AllowNull)
        {
            ThrowHelper.ThrowArgumentNull(paramName);
        }

        return null;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private T? Find(Entry[] entries, T value, uint hash)
    {
        ref Entry first = ref MemoryMarshal.GetArrayDataReference(entries);
        uint mask = (uint)entries.Length - 1;
        uint index = hash >> HashHelpers.ShiftFor(entries.Length);
        T? found = null;

        while (true)
        {
            ref Entry entry = ref Unsafe.Add(ref first, index);
            uint stored = Volatile.Read(ref entry.Hash);
            if (stored == hash && entry.Handle.TryGetTarget(out T? target) && _comparer.Equals(target, value))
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

    private T AddSlow(T value, uint hash)
    {
        lock (_lock)
        {
            ref Entry slot = ref FindSlotLocked(value, hash, out T? existing);
            if (existing is not null)
            {
                return existing;
            }

            Store(ref slot, value, hash);
            return value;
        }
    }

    /// <summary>
    /// Finds the live entry equal to <paramref name="value"/>, or else the slot to insert it into: the first
    /// collected slot on its probe sequence, or the empty slot that ends it (after growing if needed).
    /// </summary>
    private ref Entry FindSlotLocked(T value, uint hash, out T? existing)
    {
        Entry[] entries = _entries;
        uint mask = (uint)entries.Length - 1;
        uint index = hash >> HashHelpers.ShiftFor(entries.Length);
        int reusable = -1;

        while (true)
        {
            ref Entry entry = ref entries[index];
            if (entry.Hash == 0)
            {
                break;
            }

            if (entry.Handle.TryGetTarget(out T? target))
            {
                if (entry.Hash == hash && _comparer.Equals(target, value))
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

        if (HashHelpers.IsOverloaded(_used + 1, entries.Length))
        {
            entries = Rebuild(entries, extra: 1);
            mask = (uint)entries.Length - 1;
            index = hash >> HashHelpers.ShiftFor(entries.Length);
            while (entries[index].Hash != 0)
            {
                index = (index + 1) & mask;
            }
        }

        return ref entries[index];
    }

    /// <summary>Fills a collected or empty slot. Caller holds the lock.</summary>
    private void Store(ref Entry slot, T value, uint hash)
    {
        if (slot.Hash != 0)
        {
            // A collected slot: re-point its handle. Racing readers see null or this value, which is canonical.
            slot.Handle.SetTarget(value);
        }
        else
        {
            slot.Handle = _handles.Rent(value);
            Volatile.Write(ref _used, _used + 1);
        }

        Volatile.Write(ref slot.Hash, hash);
    }

    /// <summary>
    /// Copies live entries into a table sized for them plus <paramref name="extra"/>, recycling the handles of
    /// collected ones. Caller holds the lock.
    /// </summary>
    private Entry[] Rebuild(Entry[] entries, int extra)
    {
        int live = 0;
        foreach (ref readonly Entry entry in entries.AsSpan())
        {
            if (entry.Hash != 0 && entry.Handle.TryGetTarget(out _))
            {
                live++;
            }
        }

        // Leave headroom so a table full of live values doubles instead of rebuilding on every insert.
        int capacity = HashHelpers.CapacityFor(extra == 0 ? live : (live + extra) * 2);
        var rebuilt = new Entry[capacity];
        uint mask = (uint)capacity - 1;
        int shift = HashHelpers.ShiftFor(capacity);
        int used = 0;

        foreach (ref readonly Entry entry in entries.AsSpan())
        {
            if (entry.Hash == 0)
            {
                continue;
            }

            if (!entry.Handle.TryGetTarget(out _))
            {
                _handles.Return(entry.Handle);
                continue;
            }

            uint index = entry.Hash >> shift;
            while (rebuilt[index].Hash != 0)
            {
                index = (index + 1) & mask;
            }

            rebuilt[index] = entry;
            used++;
        }

        Volatile.Write(ref _entries, rebuilt);
        Volatile.Write(ref _used, used);
        return rebuilt;
    }

    private struct Entry
    {
        public WeakGCHandle<T> Handle;

        /// <summary>Conditioned hash of the value the slot was filled with; 0 marks an empty slot. Written last, with release semantics.</summary>
        public uint Hash;
    }

    /// <summary>Enumerates the live values of a <see cref="WeakInterner{T}"/>.</summary>
    public struct Enumerator : IEnumerator<T>
    {
        private readonly WeakInterner<T> _interner;
        private readonly Entry[] _entries;
        private int _index;

        internal Enumerator(WeakInterner<T> interner)
        {
            _interner = interner;
            _entries = Volatile.Read(ref interner._entries);
            _index = -1;
            Current = null!;
        }

        /// <inheritdoc />
        public T Current { get; private set; }

        readonly object IEnumerator.Current => Current;

        /// <inheritdoc />
        public bool MoveNext()
        {
            while (++_index < _entries.Length)
            {
                ref Entry entry = ref _entries[_index];
                if (Volatile.Read(ref entry.Hash) != 0 && entry.Handle.TryGetTarget(out T? target))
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

    /// <summary>
    /// A view of a <see cref="WeakInterner{T}"/> that interns and looks up <typeparamref name="TAlternate"/> keys,
    /// creating the canonical <typeparamref name="T"/> only when no equal live value is interned.
    /// </summary>
    /// <typeparam name="TAlternate">The alternate key type.</typeparam>
    public readonly struct AlternateLookup<TAlternate>
        where TAlternate : allows ref struct
    {
        private readonly IAlternateEqualityComparer<TAlternate, T> _comparer;

        internal AlternateLookup(WeakInterner<T> interner, IAlternateEqualityComparer<TAlternate, T> comparer)
        {
            Interner = interner;
            _comparer = comparer;
        }

        /// <summary>The interner this view reads from and adds to.</summary>
        public WeakInterner<T> Interner { get; }

        /// <summary>
        /// Returns the canonical instance equal to <paramref name="key"/>, creating and adding one with
        /// <see cref="IAlternateEqualityComparer{TAlternate, T}.Create"/> if no equal live value is present.
        /// </summary>
        /// <param name="key">The key to intern.</param>
        /// <returns>The canonical instance.</returns>
        public T Intern(TAlternate key)
        {
            uint hash = HashHelpers.Condition(_comparer.GetHashCode(key));
            return Find(key, hash) ?? AddSlow(key, hash);
        }

        /// <summary>Looks up the live canonical instance equal to <paramref name="key"/> without adding it.</summary>
        /// <param name="key">The key to look up.</param>
        /// <param name="value">The canonical instance, if present.</param>
        /// <returns><see langword="true"/> if an equal value is interned and alive.</returns>
        public bool TryGetValue(TAlternate key, [NotNullWhen(true)] out T? value)
        {
            value = Find(key, HashHelpers.Condition(_comparer.GetHashCode(key)));
            return value is not null;
        }

        /// <summary>Whether a live value equal to <paramref name="key"/> is interned.</summary>
        /// <param name="key">The key to look up.</param>
        public bool Contains(TAlternate key) => TryGetValue(key, out _);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private T? Find(TAlternate key, uint hash)
        {
            WeakInterner<T> interner = Interner;
            Entry[] entries = Volatile.Read(ref interner._entries);
            ref Entry first = ref MemoryMarshal.GetArrayDataReference(entries);
            uint mask = (uint)entries.Length - 1;
            uint index = hash >> HashHelpers.ShiftFor(entries.Length);
            T? found = null;

            while (true)
            {
                ref Entry entry = ref Unsafe.Add(ref first, index);
                uint stored = Volatile.Read(ref entry.Hash);
                if (stored == hash && entry.Handle.TryGetTarget(out T? target) && _comparer.Equals(key, target))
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

            GC.KeepAlive(interner);
            return found;
        }

        private T AddSlow(TAlternate key, uint hash)
        {
            WeakInterner<T> interner = Interner;
            lock (interner._lock)
            {
                // Re-probe with the alternate key; FindSlotLocked needs a T, which would mean creating one up front.
                T? existing = Find(key, hash);
                if (existing is not null)
                {
                    return existing;
                }

                T value = _comparer.Create(key);
                if (value is null)
                {
                    ThrowHelper.ThrowCreatedNull();
                }

                ref Entry slot = ref interner.FindSlotLocked(value, hash, out existing);
                if (existing is not null)
                {
                    return existing;
                }

                interner.Store(ref slot, value, hash);
                return value;
            }
        }
    }
}
