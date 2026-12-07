using System;
using System.Collections.Generic;

namespace Intern;

/// <summary>
/// Extension methods for <see cref="Interner{T}"/>, <see cref="WeakInterner{T}"/>, <see cref="StringInterner"/>
/// and <see cref="WeakStringInterner"/>.
/// </summary>
public static class ExtensionMethods
{
    /// <summary>
    /// Interns every element of <paramref name="source"/> and yields the canonical instance of each, in the
    /// same order and including duplicates.
    /// </summary>
    /// <typeparam name="T">The type of values to intern.</typeparam>
    /// <param name="interner">The interner to intern into.</param>
    /// <param name="source">The values to intern.</param>
    /// <returns>The canonical instance of each element of <paramref name="source"/>.</returns>
    /// <remarks>
    /// Elements are interned one at a time as the result is enumerated, and again on every enumeration.
    /// A <see langword="null"/> element throws <see cref="ArgumentNullException"/> when it is reached, unless
    /// <see cref="Interner{T}.AllowNull"/> is <see langword="true"/>, in which case it is yielded as <see langword="null"/>.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="interner"/> or <paramref name="source"/> is <see langword="null"/>.</exception>
    public static IEnumerable<T> InternAll<T>(this Interner<T> interner, IEnumerable<T> source)
    {
        ArgumentNullException.ThrowIfNull(interner);
        ArgumentNullException.ThrowIfNull(source);

        return Iterate(interner, source);

        static IEnumerable<T> Iterate(Interner<T> interner, IEnumerable<T> source)
        {
            foreach (T value in source)
            {
                yield return interner.Intern(value);
            }
        }
    }

    /// <summary>
    /// Interns every element of <paramref name="source"/> and yields the canonical instance of each, in the
    /// same order and including duplicates.
    /// </summary>
    /// <typeparam name="T">The type of values to intern.</typeparam>
    /// <param name="interner">The interner to intern into.</param>
    /// <param name="source">The values to intern.</param>
    /// <returns>The canonical instance of each element of <paramref name="source"/>.</returns>
    /// <remarks>
    /// <para>
    /// Elements are interned one at a time as the result is enumerated, and again on every enumeration.
    /// A <see langword="null"/> element throws <see cref="ArgumentNullException"/> when it is reached, unless
    /// <see cref="WeakInterner{T}.AllowNull"/> is <see langword="true"/>, in which case it is yielded as <see langword="null"/>.
    /// </para>
    /// <para>
    /// The interner does not keep yielded instances alive. If one is collected before an equal element is
    /// reached, that element becomes the new canonical instance.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="interner"/> or <paramref name="source"/> is <see langword="null"/>.</exception>
    public static IEnumerable<T> InternAll<T>(this WeakInterner<T> interner, IEnumerable<T> source)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(interner);
        ArgumentNullException.ThrowIfNull(source);

        return Iterate(interner, source);

        static IEnumerable<T> Iterate(WeakInterner<T> interner, IEnumerable<T> source)
        {
            foreach (T value in source)
            {
                yield return interner.Intern(value);
            }
        }
    }

    /// <summary>
    /// Interns every string in <paramref name="source"/> and yields the canonical instance of each, in the
    /// same order and including duplicates.
    /// </summary>
    /// <param name="interner">The interner to intern into.</param>
    /// <param name="source">The strings to intern.</param>
    /// <returns>The canonical instance of each string in <paramref name="source"/>.</returns>
    /// <remarks>
    /// Strings are interned one at a time as the result is enumerated, and again on every enumeration.
    /// A <see langword="null"/> element throws <see cref="ArgumentNullException"/> when it is reached, unless
    /// <see cref="StringInterner.AllowNull"/> is <see langword="true"/>, in which case it is yielded as <see langword="null"/>.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="interner"/> or <paramref name="source"/> is <see langword="null"/>.</exception>
    public static IEnumerable<string> InternAll(this StringInterner interner, IEnumerable<string> source)
    {
        ArgumentNullException.ThrowIfNull(interner);
        ArgumentNullException.ThrowIfNull(source);

        return Iterate(interner, source);

        static IEnumerable<string> Iterate(StringInterner interner, IEnumerable<string> source)
        {
            foreach (string value in source)
            {
                yield return interner.Intern(value);
            }
        }
    }

    /// <summary>
    /// Interns every string in <paramref name="source"/> and yields the canonical instance of each, in the
    /// same order and including duplicates.
    /// </summary>
    /// <param name="interner">The interner to intern into.</param>
    /// <param name="source">The strings to intern.</param>
    /// <returns>The canonical instance of each string in <paramref name="source"/>.</returns>
    /// <remarks>
    /// <para>
    /// Strings are interned one at a time as the result is enumerated, and again on every enumeration.
    /// A <see langword="null"/> element throws <see cref="ArgumentNullException"/> when it is reached, unless
    /// <see cref="WeakStringInterner.AllowNull"/> is <see langword="true"/>, in which case it is yielded as <see langword="null"/>.
    /// </para>
    /// <para>
    /// The interner does not keep yielded strings alive. If one is collected before an equal string is
    /// reached, that string becomes the new canonical instance.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="interner"/> or <paramref name="source"/> is <see langword="null"/>.</exception>
    public static IEnumerable<string> InternAll(this WeakStringInterner interner, IEnumerable<string> source)
    {
        ArgumentNullException.ThrowIfNull(interner);
        ArgumentNullException.ThrowIfNull(source);

        return Iterate(interner, source);

        static IEnumerable<string> Iterate(WeakStringInterner interner, IEnumerable<string> source)
        {
            foreach (string value in source)
            {
                yield return interner.Intern(value);
            }
        }
    }
}
