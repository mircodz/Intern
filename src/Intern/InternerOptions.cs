namespace Intern;

/// <summary>
/// Options for creating an <see cref="Interner{T}"/>, <see cref="WeakInterner{T}"/>, <see cref="StringInterner"/>
/// or <see cref="WeakStringInterner"/>. The interner copies the options when it is created.
/// </summary>
public sealed class InternerOptions
{
    /// <summary>
    /// Whether the interner returns <see langword="null"/> for a <see langword="null"/> value instead of throwing
    /// <see cref="System.ArgumentNullException"/>. The default is <see langword="false"/>.
    /// </summary>
    public bool AllowNull { get; init; }
}
