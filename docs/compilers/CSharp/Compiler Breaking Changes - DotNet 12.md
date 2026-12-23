# Breaking changes in Roslyn after .NET 11.0.100 through .NET 12.0.100

This document lists known breaking changes in Roslyn after .NET 11 general release (.NET SDK version 11.0.100) through .NET 12 general release (.NET SDK version 12.0.100).

## `safe` requires `/unsafe`

***Introduced in Visual Studio 2026 version 18.13***

Using the `safe` modifier requires `/unsafe` (`AllowUnsafeBlocks` in MSBuild), just like `unsafe`.

## Embedded statements introduce a nested ref-safety context

***Introduced in Visual Studio 2026 version 18.14***

Ref-safety analysis treats an embedded statement without braces as a nested context, just as it treats an explicit block.
This applies to the bodies of `if`/`else`, `while`, `do`, `for`, `foreach`, `using`, `lock`, and `fixed` statements,
including an `if` statement embedded in an `else` clause.

Previously, omitting braces could allow a reference to a temporary defensive copy to escape its context.
Such code now reports the same diagnostic with or without braces. For example:

```cs
using System.Diagnostics.CodeAnalysis;

struct S
{
    [UnscopedRef] public ref S Self => ref this;
}

class C
{
    static void M(in S s, bool condition)
    {
        ref S r = ref s.Self;
        if (condition)
            r = ref s.Self; // CS8374: 's.Self' has a narrower escape scope than 'r'.
    }
}
```

The non-readonly property access on the readonly receiver `s` creates a defensive copy.
The second access creates a copy in the embedded statement's nested context, which cannot escape to `r`.

If affected, evaluate the member access in the enclosing context and reuse the resulting reference:

```cs
ref S r = ref s.Self;
ref S replacement = ref s.Self;
if (condition)
    r = ref replacement;
```

## Type parameter inference uses generic constraints

***Introduced in Visual Studio 2026 version 18.15***

In C# 16, method type inference can infer type parameters that occur only in the constraints of other inferred type parameters.
As a result, a generic method that was previously excluded from overload resolution may become applicable.
This can change the selected overload, introduce an ambiguity, or produce a more specific diagnostic from the newly applicable candidate.
Constraint inference can also change type arguments that were already inferable from method arguments.

For example, the following call previously selected the non-generic overload because `U` could not be inferred.
It now selects the generic overload because `T` is fixed to `string` and `U` is then inferred as `char` from the `IEnumerable<U>` constraint.

```cs
using System;
using System.Collections.Generic;

class Program
{
    static void M(object value) => Console.WriteLine("non-generic");
    static void M<T, U>(T value) where T : IEnumerable<U> => Console.WriteLine("generic");

    static void Main()
    {
        M("test"); // C# 15: "non-generic"; C# 16: "generic"
    }
}
```

To preserve the previous overload selection, explicitly convert the argument to the intended parameter type:

```cs
M((object)"test"); // "non-generic"
```

Even when there is only one method and its type arguments were already inferable, constraint inference can change the inferred types.
This can change behavior or cause a previously valid call to fail a constraint check.
For example:

```cs
using System;

static Type M<T, U>(T t, U u) where T : I<U> where U : B => typeof(U);

Console.WriteLine(M(new Holder(), new B()).Name); // C# 15: "B"; C# 16: CS0311

interface I<in T> { }
class A { }
class B : A { }
class Holder : I<A> { }
```

Previously, `U` was inferred as `B` from the second argument.
It is now inferred as `A` after inference through the contravariant `I<U>` constraint, violating the `where U : B` constraint.
To preserve the previous type arguments, specify them explicitly:

```cs
Console.WriteLine(M<Holder, B>(new Holder(), new B()).Name); // "B"
```

The inferred types can also change without producing a diagnostic, including when a type argument is inferred from a lambda's return type:

```cs
using System;

static Type M<T, U, V>(T t, V v, Func<V, U> f) where T : I<U> => typeof(U);

Console.WriteLine(M(new Holder(), 0, x => new B()).Name); // C# 15: "B"; C# 16: "A"

interface I<in T> { }
class A { }
class B : A { }
class Holder : I<A> { }
```

Previously, `U` was inferred as `B` from the lambda's return type.
Constraint inference now contributes `A` through the `where T : I<U>` constraint, and `U` is inferred as `A`.
The lambda can still return a `B`, so the call remains valid, but the method executes with a different type argument.
To preserve the previous behavior, specify the type arguments explicitly:

```cs
Console.WriteLine(M<Holder, B, int>(new Holder(), 0, x => new B()).Name); // "B"
```

See [the type parameter inference from constraints proposal](https://github.com/dotnet/csharplang/issues/9453).

## Method type inference follows specification dependency rules

***Introduced in Visual Studio 2026 version 18.15***

This change aligns method type inference with the dependency and output-type inference rules in the C# language specification.
This can change inferred type arguments even when compiling with an earlier language version.
For example:

```cs
using System;

M(t: 0, u: new B(), f: x => x, g: x => (I<A>)null, h: y => y);

static void M<T, U>(T t, U u, Func<T, T> f, Func<T, I<U>> g, Func<U, U> h)
{
    Console.WriteLine(typeof(U)); // Previously: B; now: A
}

interface I<in T> { }
class A { }
class B : A { }
```

Previously, `U` was inferred as `B` from the `u` argument.
The dependency of `U` on `T` through `g` requires `T` to be fixed before output-type inference is performed for that lambda.
Its return type then contributes an upper bound of `A` for `U` through the contravariant `I<T>` interface, so `U` is inferred as `A`.
To preserve the previous behavior, specify the type arguments explicitly:

```cs
M<int, B>(t: 0, u: new B(), f: x => x, g: x => (I<A>)null, h: y => y);
```

## Uninitialized non-nullable events now report CS9404 instead of CS8618

***Introduced in Visual Studio 2026 version 18.15***

The compiler now reports CS9404 for an uninitialized non-nullable event instead of
CS8618.

This change can cause a warning to appear in existing code that suppresses CS8618,
for example:

```cs
#nullable enable

class C
{
#pragma warning disable CS8618
    public event System.Action E; // warning CS9404
#pragma warning restore CS8618
}
```

If the event is intentionally left uninitialized, update the suppression to include
CS9404. Otherwise, make the event nullable or initialize it as appropriate for the
application.

See also https://github.com/dotnet/roslyn/issues/81679.

## The `scoped ` modifier is not permitted on a reference type even when it is a type parameter with inherited `allows ref struct` constraint

***Introduced in Visual Studio 2026 version 18.15***

The compiler now reports "CS9048: The 'scoped' modifier can be used for refs and ref struct values only"
for a by-value `scoped` parameter of type parameter type `T`
when `T` is known to be a reference type, even if `T` inherits an
`allows ref struct` anti-constraint. This can occur in an override or explicit
interface implementation when a type argument makes an inherited constraint a
class constraint.

```cs
class B { }

class Base<U>
{
    public virtual ref int M<T>(scoped T value, ref int result)
        where T : U, allows ref struct => ref result;
}

class Derived : Base<B>
{
    public override ref int M<T>(scoped T value, ref int result) // CS9048
        => ref result;
}
```

Remove `scoped` from the by-value parameter in the override or implementation.
In this example, `T` must be `B` or derive from it, so it cannot be a ref struct. The base
declaration can keep `scoped` because its constraint does not guarantee that
`T` is a reference type. This change does not affect `scoped ref` parameters.

See also https://github.com/dotnet/roslyn/issues/86918.

## Taking the address of an element of a captured inline array is disallowed

***Introduced in Visual Studio 2026 version 18.15***

The compiler now reports CS1686 when the address of an inline-array element is taken
and the containing local or parameter is captured by a lambda expression, anonymous method, or local function.
Previously, such code was accepted even though the same restriction already applied
to taking the address of the captured variable itself or one of its struct fields.

For example, the following code previously compiled but now reports an error:

```cs
unsafe
{
    Buffer b = default;
    void F()
    {
        _ = &b[0]; // CS1686: Local 'b' or its members cannot have their address taken and be used inside an anonymous method or lambda expression
    }
    F();
}

[System.Runtime.CompilerServices.InlineArray(2)]
struct Buffer
{
    private int _element;
}
```

If affected, restructure the code so that the inline-array storage whose address is taken is not captured.

See also https://github.com/dotnet/roslyn/issues/86179.

## Records report an error for printable ref struct properties

***Introduced in Visual Studio 2026 version 18.15***

A record whose synthesized `PrintMembers` would print a public instance property of a ref struct type now reports an error, unless the ref struct declares a public override named `ToString`.
The same applies to a property whose type is a type parameter with the `allows ref struct` anti-constraint.
Previously, concrete ref struct properties compiled but printing the value required boxing the ref struct, so the generated `PrintMembers` method was invalid and failed at runtime with `InvalidProgramException`.
For a type parameter with only the `allows ref struct` anti-constraint, the generated method omitted the property value.
Adding a `struct` constraint could generate the same invalid boxing as a concrete ref struct.
For example:

```cs
record R
{
    public View Value => new View(); // error CS9407: Record member 'R.PrintMembers(StringBuilder)' must be declared explicitly because property 'R.Value' has type 'View'...
}

ref struct View { }
```

To fix this, declare `PrintMembers` explicitly, override `ToString` in the ref struct, or make the property non-public.
