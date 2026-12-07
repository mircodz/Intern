# Intern

Fast, thread-safe strong and weak interners for .NET.

```csharp
using Intern;

// Strong: canonical strings live as long as the interner.
var strings = new StringInterner();
string a = strings.Intern("hello");
string b = strings.Intern("hello".AsSpan());   // no allocation on a hit
string c = strings.InternUtf8("hello"u8);      // straight from UTF-8 bytes
// a, b and c are the same instance

// Sequences: every interner has InternAll, which lazily yields each element's canonical instance,
// in order and including duplicates. A null element throws.
List<string> names = strings.InternAll(rawNames).ToList();

// Options: every interner's constructor takes an optional InternerOptions.
// With AllowNull, Intern(null) returns null instead of throwing, and nothing is added.
var lenient = new StringInterner(options: new InternerOptions { AllowNull = true });
string? none = lenient.Intern(null);

// Weak: canonical strings can be garbage collected once unused.
var weak = new WeakStringInterner();
string d = weak.Intern(buffer.AsSpan(0, length));

// Generic: any type, with an optional comparer.
var points = new Interner<Point>();
Point p = points.Intern(new Point(1, 2));

var nodes = new WeakInterner<Node>(new NodeComparer());
Node n = nodes.Intern(node);
```
