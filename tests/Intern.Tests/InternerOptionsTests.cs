using System;
using System.Collections.Generic;

namespace Intern.Tests;

public class InternerOptionsTests
{
    private static readonly InternerOptions AllowNull = new() { AllowNull = true };

    [Fact]
    public void WithoutAllowNull_NullThrows()
    {
        var options = new InternerOptions();
        var interner = new Interner<string>(options: options);
        var weak = new WeakInterner<string>(options: options);

        Assert.False(interner.AllowNull);
        Assert.False(weak.AllowNull);
        Assert.Throws<ArgumentNullException>("value", () => interner.Intern(null!));
        Assert.Throws<ArgumentNullException>(() => interner.TryGetValue(null!, out _));
        Assert.Throws<ArgumentNullException>(() => interner.Contains(null!));
        Assert.Throws<ArgumentNullException>("value", () => weak.Intern(null));
        Assert.Throws<ArgumentNullException>(() => weak.TryGetValue(null, out _));
        Assert.Throws<ArgumentNullException>(() => weak.Contains(null));
        Assert.Throws<ArgumentNullException>("value", () => new StringInterner(options: options).Intern(null));
        Assert.Throws<ArgumentNullException>("value", () => new WeakStringInterner(options: options).Intern(null));
    }

    [Fact]
    public void Generic_AllowNull_PassesNullThroughWithoutAddingIt()
    {
        var interner = new Interner<Box?>(options: AllowNull);
        var weak = new WeakInterner<Box>(options: AllowNull);
        Box one = new(1);

        Assert.True(interner.AllowNull);
        Assert.True(weak.AllowNull);
        Assert.Null(interner.Intern(null));
        Assert.Null(weak.Intern(null));
        Assert.False(interner.TryGetValue(null, out Box? found));
        Assert.Null(found);
        Assert.False(weak.TryGetValue(null, out found));
        Assert.Null(found);
        Assert.False(interner.Contains(null));
        Assert.False(weak.Contains(null));
        Assert.Equal(0, interner.Count);
        Assert.Equal(0, weak.Count);
        Assert.Empty(interner);
        Assert.Empty(weak);

        Assert.Same(one, interner.Intern(one));
        Assert.Same(one, interner.Intern(new Box(1)));
        Assert.Same(one, weak.Intern(one));
        Assert.Same(one, weak.Intern(new Box(1)));
        Assert.Equal(1, interner.Count);
        Assert.Equal(1, weak.Count);
        GC.KeepAlive(one);
    }

    [Fact]
    public void NullableValueType_AllowNull_InternsOnlyNonNullValues()
    {
        var interner = new Interner<int?>(options: AllowNull);

        Assert.Null(interner.Intern(null));
        Assert.False(interner.Contains(null));
        Assert.Equal(0, interner.Intern(0));
        Assert.Equal(1, interner.Count);
        Assert.Throws<ArgumentNullException>(() => new Interner<int?>().Intern(null));
    }

    [Fact]
    public void String_AllowNull_PassesNullThroughWithoutAddingIt()
    {
        var strings = new StringInterner(options: AllowNull);
        var weak = new WeakStringInterner(options: AllowNull);
        string a = TestData.Fresh("a");

        Assert.True(strings.AllowNull);
        Assert.True(weak.AllowNull);
        Assert.Null(strings.Intern(null));
        Assert.Null(weak.Intern(null));
        Assert.Equal(0, strings.Count);
        Assert.Equal(0, weak.Count);
        Assert.Empty(strings);
        Assert.Empty(weak);

        Assert.Same(a, strings.Intern(a));
        Assert.Same(a, strings.Intern(TestData.Fresh("a")));
        Assert.Same(a, weak.Intern(a));
        Assert.Same(a, weak.Intern(TestData.Fresh("a")));
        Assert.Equal(1, strings.Count);
        Assert.Equal(1, weak.Count);
        GC.KeepAlive(a);
    }

    [Fact]
    public void Constructors_AcceptEveryArgumentCombination()
    {
        StringComparer comparer = StringComparer.OrdinalIgnoreCase;

        // Calls that bind to the comparer-only constructor.
        AssertInterner(new Interner<string>(null), StringComparer.Ordinal, allowNull: false);
        AssertInterner(new Interner<string>(default), StringComparer.Ordinal, allowNull: false);
        AssertInterner(new Interner<string>(comparer), comparer, allowNull: false);
        AssertInterner(new Interner<string>(comparer: comparer), comparer, allowNull: false);
        AssertWeak(new WeakInterner<string>(null), StringComparer.Ordinal, allowNull: false);
        AssertWeak(new WeakInterner<string>(default), StringComparer.Ordinal, allowNull: false);
        AssertWeak(new WeakInterner<string>(comparer), comparer, allowNull: false);
        AssertWeak(new WeakInterner<string>(comparer: comparer), comparer, allowNull: false);

        // Calls that bind to the all-optional constructor.
        AssertInterner(new Interner<string>(), StringComparer.Ordinal, allowNull: false);
        AssertInterner(new Interner<string>(16), StringComparer.Ordinal, allowNull: false);
        AssertInterner(new Interner<string>(16, comparer), comparer, allowNull: false);
        AssertInterner(new Interner<string>(16, comparer, AllowNull), comparer, allowNull: true);
        AssertInterner(new Interner<string>(options: AllowNull), StringComparer.Ordinal, allowNull: true);
        AssertInterner(new Interner<string>(comparer: comparer, options: AllowNull), comparer, allowNull: true);
        AssertInterner(new Interner<string>(16, options: AllowNull), StringComparer.Ordinal, allowNull: true);
        AssertWeak(new WeakInterner<string>(), StringComparer.Ordinal, allowNull: false);
        AssertWeak(new WeakInterner<string>(16), StringComparer.Ordinal, allowNull: false);
        AssertWeak(new WeakInterner<string>(16, comparer), comparer, allowNull: false);
        AssertWeak(new WeakInterner<string>(16, comparer, AllowNull), comparer, allowNull: true);
        AssertWeak(new WeakInterner<string>(options: AllowNull), StringComparer.Ordinal, allowNull: true);
        AssertWeak(new WeakInterner<string>(comparer: comparer, options: AllowNull), comparer, allowNull: true);
        AssertWeak(new WeakInterner<string>(16, options: AllowNull), StringComparer.Ordinal, allowNull: true);

        Assert.False(new StringInterner().AllowNull);
        Assert.False(new StringInterner(default).AllowNull);
        Assert.False(new StringInterner(16).AllowNull);
        Assert.True(new StringInterner(16, AllowNull).AllowNull);
        Assert.True(new StringInterner(options: AllowNull).AllowNull);
        Assert.False(new WeakStringInterner().AllowNull);
        Assert.False(new WeakStringInterner(default).AllowNull);
        Assert.False(new WeakStringInterner(16).AllowNull);
        Assert.True(new WeakStringInterner(16, AllowNull).AllowNull);
        Assert.True(new WeakStringInterner(options: AllowNull).AllowNull);

        Assert.Throws<ArgumentOutOfRangeException>(() => new Interner<string>(-1, options: AllowNull));
        Assert.Throws<ArgumentOutOfRangeException>(() => new WeakInterner<string>(-1, options: AllowNull));
        Assert.Throws<ArgumentOutOfRangeException>(() => new StringInterner(-1, AllowNull));
        Assert.Throws<ArgumentOutOfRangeException>(() => new WeakStringInterner(-1, AllowNull));

        // A parameterless constructor exists for new() constraints and reflection.
        AssertInterner(Create<Interner<string>>(), StringComparer.Ordinal, allowNull: false);
        AssertWeak(Create<WeakInterner<string>>(), StringComparer.Ordinal, allowNull: false);
        Assert.False(Create<StringInterner>().AllowNull);
        Assert.False(Create<WeakStringInterner>().AllowNull);
        Assert.IsType<Interner<string>>(Activator.CreateInstance(typeof(Interner<string>)));
        Assert.IsType<WeakInterner<string>>(Activator.CreateInstance(typeof(WeakInterner<string>)));
        Assert.IsType<StringInterner>(Activator.CreateInstance(typeof(StringInterner)));
        Assert.IsType<WeakStringInterner>(Activator.CreateInstance(typeof(WeakStringInterner)));

        static TInterner Create<TInterner>()
            where TInterner : new() => new();

        static void AssertInterner(Interner<string> interner, IEqualityComparer<string> comparer, bool allowNull)
        {
            Assert.Same(comparer, interner.Comparer);
            Assert.Equal(allowNull, interner.AllowNull);
        }

        static void AssertWeak(WeakInterner<string> interner, IEqualityComparer<string> comparer, bool allowNull)
        {
            Assert.Same(comparer, interner.Comparer);
            Assert.Equal(allowNull, interner.AllowNull);
        }
    }

    [Fact]
    public void NullOptions_MeansDefaults()
    {
        Assert.False(new Interner<string>(0, null, null).AllowNull);
        Assert.False(new WeakInterner<string>(0, null, null).AllowNull);
        Assert.False(new StringInterner(0, null).AllowNull);
        Assert.False(new WeakStringInterner(0, null).AllowNull);
        Assert.Throws<ArgumentNullException>("value", () => new StringInterner(options: null).Intern(null));
    }
}
