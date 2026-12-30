// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Linq;
using Microsoft.CodeAnalysis.CSharp.Symbols;
using Microsoft.CodeAnalysis.CSharp.Symbols.Metadata.PE;
using Microsoft.CodeAnalysis.CSharp.Symbols.Retargeting;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.CSharp.Test.Utilities;
using Microsoft.CodeAnalysis.Test.Utilities;
using Roslyn.Test.Utilities;
using Xunit;

namespace Microsoft.CodeAnalysis.CSharp.UnitTests.Semantics;

/// <summary>
/// Lookup of extensions in namespaces with many types that contain extensions.
/// </summary>
[CompilerTrait(CompilerFeature.Extensions)]
[WorkItem("https://github.com/dotnet/roslyn/issues/69050")]
public class ExtensionLookupTests : CompilingTestBase
{
    public enum LibraryKind
    {
        SameCompilation,
        CompilationReference,
        RetargetedCompilationReference,
        Metadata,
    }

    private static CSharpCompilation CreateCompilationWithLibrary(string source, string[] librarySources, LibraryKind kind)
    {
        // CS1701 is reported for the retargeted library, which references an older version of the framework.
        var options = TestOptions.DebugExe.WithSpecificDiagnosticOptions("CS1701", ReportDiagnostic.Suppress);

        if (kind == LibraryKind.SameCompilation)
        {
            return CreateCompilation([source, .. librarySources], options: options, targetFramework: TargetFramework.Net100);
        }

        var library = CreateCompilation(librarySources,
            targetFramework: kind == LibraryKind.RetargetedCompilationReference ? TargetFramework.Net90 : TargetFramework.Net100);
        library.VerifyEmitDiagnostics();

        var comp = CreateCompilation(source, options: options, targetFramework: TargetFramework.Net100,
            references: [kind == LibraryKind.Metadata ? library.EmitToImageReference() : library.ToMetadataReference()]);

        var c = comp.GetTypeByMetadataName("C");
        switch (kind)
        {
            case LibraryKind.CompilationReference:
                Assert.IsAssignableFrom<SourceNamedTypeSymbol>(c);
                break;
            case LibraryKind.RetargetedCompilationReference:
                Assert.IsType<RetargetingNamedTypeSymbol>(c);
                break;
            case LibraryKind.Metadata:
                Assert.IsAssignableFrom<PENamedTypeSymbol>(c);
                break;
        }

        return comp;
    }

    private void CompileAndVerifyOutput(CSharpCompilation comp, LibraryKind kind, string expectedOutput)
    {
        if (kind == LibraryKind.RetargetedCompilationReference)
        {
            // Can't be executed, because the references contain two versions of the framework.
            comp.VerifyEmitDiagnostics();
            return;
        }

        CompileAndVerify(comp, expectedOutput: ExecutionConditionUtil.IsMonoOrCoreClr ? expectedOutput : null, verify: Verification.FailsPEVerify).VerifyDiagnostics();
    }

    [Theory, CombinatorialData]
    public void AllKindsOfMembers(LibraryKind kind)
    {
        var library1 = """
            namespace N
            {
                public static class Unrelated1 { public static void X1(this object o) { } }
                public static class Method { public static string M(this C c) => "M "; }
                public static class KeywordMethod { public static string @class(this C c) => "class "; }
                public static partial class PartialMethod { public static void X2(this object o) { } }
                public static class NewMethod { extension(C c) { public string NewM() => "NewM "; } }
                public static class NewStaticMethod { extension(C) { public static string NewStaticM() => "NewStaticM "; } }
                public static class Property { extension(C c) { public string P => "P "; } }
                public static class StaticProperty { extension(C) { public static string StaticP => "StaticP "; } }
                public static class Operator { extension(C) { public static string operator +(C c, int i) => "+ "; } }
                public static class CompoundOperator { extension(C c) { public void operator +=(bool b) { System.Console.Write("+= "); } } }
                public static class Indexer { extension(C c) { public string this[int i] => "this "; } }
                public static class Unrelated2 { extension(object o) { public void X3() { } public int X4 => 0; } }
            }

            public class C { }
            """;

        var library2 = """
            namespace N
            {
                public static partial class PartialMethod { public static string PartialM(this C c) => "PartialM "; }
            }
            """;

        var source = """
            using N;

            var c = new C();
            System.Console.Write(c.M());
            System.Console.Write(c.@class());
            System.Console.Write(c.PartialM());
            System.Console.Write(c.NewM());
            System.Console.Write(NewMethod.NewM(c));
            System.Console.Write(C.NewStaticM());
            System.Console.Write(c.P);
            System.Console.Write(C.StaticP);
            System.Console.Write(c + 1);
            c += true;
            System.Console.Write(c[0]);
            """;

        var comp = CreateCompilationWithLibrary(source, [library1, library2], kind);
        CompileAndVerifyOutput(comp, kind, "M class PartialM NewM NewM NewStaticM P StaticP + += this");
    }

    [Theory, CombinatorialData]
    public void IndexerWithMetadataName(LibraryKind kind)
    {
        var library = """
            namespace N
            {
                public static class E1 { extension(C c) { public int MyIndexer => 1; } }
                public static class E2
                {
                    extension(C c)
                    {
                        [System.Runtime.CompilerServices.IndexerName("MyIndexer")]
                        public int this[int i] => 2;
                    }
                }
            }

            public class C { }
            """;

        var source = """
            using N;

            System.Console.Write(new C()[0]);
            System.Console.Write(new C().MyIndexer);
            """;

        var comp = CreateCompilationWithLibrary(source, [library], kind);
        CompileAndVerifyOutput(comp, kind, "21");
    }

    [Theory, CombinatorialData]
    public void SameNameInMultipleTypes(LibraryKind kind)
    {
        var library = """
            namespace N
            {
                public static class E3 { public static void M(this C c) { } }
                public static class Unrelated1 { public static void X(this C c) { } }
                public static class E1 { extension(C c) { public void M() { } } }
                public static class Unrelated2 { public static int M => 0; public static void X(this C c, int i) { } }
                public static class E2 { public static void M(this C c) { } public static void M(this C c, int i) { } }
            }

            public class C { }
            """;

        var source = """
            using N;

            class Program
            {
                static void Main()
                {
                    new C().M();
                    new C().M(1);
                }
            }
            """;

        var comp = CreateCompilationWithLibrary(source, [library], kind);
        Assert.Equal((int)ErrorCode.ERR_AmbigCall, comp.GetDiagnostics().Single().Code);

        // The candidates are in the order in which the namespace returns its types, whatever that is.
        string[] expectedTypes = comp.GetMember<NamespaceSymbol>("N").ConstituentNamespaces
            .SelectMany(n => n.GetTypeMembersUnordered())
            .SelectMany(t => t.Name switch { "E1" or "E3" => [t.Name], "E2" => [t.Name, t.Name], _ => Enumerable.Empty<string>() })
            .ToArray();
        Assert.Equal(4, expectedTypes.Length);

        var tree = comp.SyntaxTrees[0];
        var model = comp.GetSemanticModel(tree);
        var calls = tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>().ToArray();

        AssertEx.Equal(expectedTypes, model.GetSymbolInfo(calls[0]).CandidateSymbols.Select(containerName));
        AssertEx.Equal("void C.M(System.Int32 i)", model.GetSymbolInfo(calls[1]).Symbol.ToTestDisplayString());
        AssertEx.Equal(expectedTypes, model.GetMemberGroup(((MemberAccessExpressionSyntax)calls[1].Expression)).Select(containerName));

        static string containerName(ISymbol symbol)
            => symbol is IMethodSymbol { ReducedFrom: { } reducedFrom } ? reducedFrom.ContainingType.Name
                : symbol.ContainingType is { IsExtension: true } extension ? extension.ContainingType.Name : symbol.ContainingType.Name;
    }

    [Theory, CombinatorialData]
    public void LengthAndCountInDifferentTypes(LibraryKind kind, bool hasLength, bool hasCount)
    {
        // Length and Count are looked up together.
        var library = $$"""
            namespace N
            {
                public static class E1 { extension(C c) { public int {{(hasCount ? "Count" : "X1")}} { get { System.Console.Write("Count "); return 3; } } } }
                public static class E2 { public static void X2(this C c) { } }
                public static class E3 { extension(C c) { public int {{(hasLength ? "Length" : "X3")}} { get { System.Console.Write("Length "); return 3; } } } }
                public static class E4 { extension(C c) { public int this[int i] { get { System.Console.Write($"this[{i}] "); return i; } } } }
            }

            public class C { }
            """;

        var source = """
            using N;

            _ = new C()[^1];
            """;

        var comp = CreateCompilationWithLibrary(source, [library], kind);

        if (!hasLength && !hasCount)
        {
            comp.VerifyDiagnostics(
                // (3,5): error CS0021: Cannot apply indexing with [] to an expression of type 'C'
                // _ = new C()[^1];
                Diagnostic(ErrorCode.ERR_BadIndexLHS, "new C()[^1]").WithArguments("C").WithLocation(3, 5));
            return;
        }

        CompileAndVerifyOutput(comp, kind, hasLength ? "Length this[2]" : "Count this[2]");
    }

    [Theory, CombinatorialData]
    public void LookupSymbols(LibraryKind kind)
    {
        var library = """
            namespace N
            {
                public static class E1 { public static void M1(this C c) { } }
                public static class E2 { extension(C c) { public void M2() { } public int P => 0; } }
                public static class E3 { public static void M1(this C c, int i) { } public static void NotAnExtension() { } }
            }

            public class C { }
            """;

        var source = """
            using N;

            new C().ToString();
            """;

        var comp = CreateCompilationWithLibrary(source, [library], kind);
        comp.VerifyDiagnostics(
            // (1,1): hidden CS8019: Unnecessary using directive.
            // using N;
            Diagnostic(ErrorCode.HDN_UnusedUsingDirective, "using N;").WithLocation(1, 1));

        var tree = comp.SyntaxTrees[0];
        var model = comp.GetSemanticModel(tree);
        var position = tree.GetRoot().DescendantNodes().OfType<ExpressionStatementSyntax>().Single().SpanStart;
        var c = comp.GetTypeByMetadataName("C").GetPublicSymbol();

        // Lookup by name first, so that the lookup without a name can't be the reason that members are found.
        AssertEx.SetEqual(["M1", "M1"], names("M1"));
        AssertEx.SetEqual(["M2"], names("M2"));
        AssertEx.SetEqual(["P"], names("P"));
        Assert.Empty(names("NotAnExtension"));
        Assert.Empty(names("Missing"));
        AssertEx.SetEqual(["M1", "M1", "M2", "P"], names(null).Where(n => c!.BaseType!.GetMembers(n).IsEmpty));

        string[] names(string? name)
            => model.LookupSymbols(position, c, name, includeReducedExtensionMethods: true).Select(s => s.Name).ToArray();
    }
}
