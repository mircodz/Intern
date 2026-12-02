using System;
using System.Collections.Generic;
using System.Linq;

namespace Intern.Tests;

public class ExtensionMethodsTests
{
    [Fact]
    public void InternAll_Generic_YieldsCanonicalInstancesInOrder()
    {
        var interner = new Interner<Box>();
        var weak = new WeakInterner<Box>();
        Box one = interner.Intern(new Box(1));
        weak.Intern(one);
        Box[] source = [new Box(2), new Box(1), new Box(2), new Box(1)];

        foreach (Box[] result in new[] { interner.InternAll(source).ToArray(), weak.InternAll(source).ToArray() })
        {
            Assert.Equal(source, result);
            Assert.Same(source[0], result[0]);
            Assert.Same(one, result[1]);
            Assert.Same(source[0], result[2]);
            Assert.Same(one, result[3]);
        }

        Assert.Equal(2, interner.Count);
        Assert.Equal(2, weak.Count);
        GC.KeepAlive(one);
    }

    [Fact]
    public void InternAll_String_YieldsCanonicalInstancesInOrder()
    {
        var interner = new StringInterner();
        var weak = new WeakStringInterner();
        string a = interner.Intern(TestData.Fresh("a"));
        weak.Intern(a);
        string[] source = [TestData.Fresh("b"), TestData.Fresh("a"), TestData.Fresh("b"), TestData.Fresh("a")];

        foreach (string[] result in new[] { interner.InternAll(source).ToArray(), weak.InternAll(source).ToArray() })
        {
            Assert.Equal(source, result);
            Assert.Same(source[0], result[0]);
            Assert.Same(a, result[1]);
            Assert.Same(source[0], result[2]);
            Assert.Same(a, result[3]);
        }

        Assert.Equal(2, interner.Count);
        Assert.Equal(2, weak.Count);
        GC.KeepAlive(a);
    }

    [Fact]
    public void InternAll_NullElement_ThrowsWhenReached()
    {
        var interner = new Interner<string>();
        var weak = new WeakInterner<string>();
        var strings = new StringInterner();
        var weakStrings = new WeakStringInterner();
        string[] withNull = [TestData.Fresh("a"), null!];

        IEnumerable<string>[] results =
            [interner.InternAll(withNull), weak.InternAll(withNull), strings.InternAll(withNull), weakStrings.InternAll(withNull)];

        foreach (IEnumerable<string> result in results)
        {
            Assert.Throws<ArgumentNullException>(() => result.ToList());
        }

        Assert.Equal(1, interner.Count);
        Assert.Equal(1, weak.Count);
        Assert.Equal(1, strings.Count);
        Assert.Equal(1, weakStrings.Count);
        GC.KeepAlive(withNull);
    }

    [Fact]
    public void InternAll_AllowNull_YieldsNullElements()
    {
        var options = new InternerOptions { AllowNull = true };
        var interner = new Interner<string?>(options: options);
        var weak = new WeakInterner<string>(options: options);
        var strings = new StringInterner(options: options);
        var weakStrings = new WeakStringInterner(options: options);
        string?[] source = [null, TestData.Fresh("a"), null, TestData.Fresh("a")];

        IEnumerable<string?>[] results =
            [interner.InternAll(source), weak.InternAll<string>(source!), strings.InternAll(source!), weakStrings.InternAll(source!)];

        foreach (IEnumerable<string?> result in results)
        {
            string?[] items = result.ToArray();
            Assert.Equal(source, items);
            Assert.Same(source[1], items[1]);
            Assert.Same(source[1], items[3]);
        }

        Assert.Equal(1, interner.Count);
        Assert.Equal(1, weak.Count);
        Assert.Equal(1, strings.Count);
        Assert.Equal(1, weakStrings.Count);
        GC.KeepAlive(source);
    }

    [Fact]
    public void InternAll_InternsOnlyWhatIsEnumerated()
    {
        var interner = new Interner<string>();
        var weak = new WeakInterner<string>();
        var strings = new StringInterner();
        var weakStrings = new WeakStringInterner();
        string[] source = TestData.Distinct(3);

        IEnumerable<string>[] results =
            [interner.InternAll(source), weak.InternAll(source), strings.InternAll(source), weakStrings.InternAll(source)];

        Assert.Equal(0, interner.Count);
        Assert.Equal(0, weak.Count);
        Assert.Equal(0, strings.Count);
        Assert.Equal(0, weakStrings.Count);

        foreach (IEnumerable<string> result in results)
        {
            Assert.Same(source[0], result.First());
        }

        Assert.Equal(1, interner.Count);
        Assert.Equal(1, weak.Count);
        Assert.Equal(1, strings.Count);
        Assert.Equal(1, weakStrings.Count);
    }

    [Fact]
    public void InternAll_InternsAgainOnEveryEnumeration()
    {
        var interner = new StringInterner();
        IEnumerable<string> result = interner.InternAll(TestData.Distinct(2));

        Assert.Equal(2, result.Count());
        interner.Clear();
        Assert.Equal(2, result.Count());
        Assert.Equal(2, interner.Count);
    }

    [Fact]
    public void InternAll_NullArguments_Throw()
    {
        Box[] boxes = [];
        string[] strings = [];

        Assert.Throws<ArgumentNullException>("interner", () => ((Interner<Box>)null!).InternAll(boxes));
        Assert.Throws<ArgumentNullException>("source", () => new Interner<Box>().InternAll(null!));
        Assert.Throws<ArgumentNullException>("interner", () => ((WeakInterner<Box>)null!).InternAll(boxes));
        Assert.Throws<ArgumentNullException>("source", () => new WeakInterner<Box>().InternAll(null!));
        Assert.Throws<ArgumentNullException>("interner", () => ((StringInterner)null!).InternAll(strings));
        Assert.Throws<ArgumentNullException>("source", () => new StringInterner().InternAll(null!));
        Assert.Throws<ArgumentNullException>("interner", () => ((WeakStringInterner)null!).InternAll(strings));
        Assert.Throws<ArgumentNullException>("source", () => new WeakStringInterner().InternAll(null!));
    }
}
