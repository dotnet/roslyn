// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis.CSharp.Symbols;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.CSharp.Test.Utilities;
using Microsoft.CodeAnalysis.Test.Utilities;
using Roslyn.Test.Utilities;
using Xunit;

namespace Microsoft.CodeAnalysis.CSharp.UnitTests
{
    /// <summary>
    /// Tests for traversals of the symbol table that are limited to the declarations of a single tree.
    /// </summary>
    public class FilterTreeTests : CSharpTestBase
    {
        /// <summary>
        /// Checks that the members found through the declarations of a tree include all namespaces and types that are defined in it
        /// according to <see cref="Symbol.IsDefinedInSourceTree(SyntaxTree, CodeAnalysis.Text.TextSpan?, CancellationToken)"/>, and that their containing namespaces are found as well.
        /// </summary>
        private static void VerifyNamespaceMembers(CSharpCompilation compilation)
        {
            foreach (var globalNamespace in new[] { compilation.Assembly.GlobalNamespace, compilation.SourceModule.GlobalNamespace })
            {
                foreach (var tree in compilation.SyntaxTrees)
                {
                    var actual = compilation.GetNamespaceMembersWithNamesDeclaredInTree(globalNamespace, tree, CancellationToken.None);
                    Assert.True(actual.ContainsKey(globalNamespace));
                    verify(globalNamespace, tree, actual);
                }
            }

            static void verify(NamespaceSymbol @namespace, SyntaxTree tree, Dictionary<NamespaceSymbol, ImmutableArray<Symbol>> actual)
            {
                var expected = @namespace.GetMembers().WhereAsArray(m => m.IsDefinedInSourceTree(tree, definedWithinSpan: null));
                if (!actual.TryGetValue(@namespace, out var members))
                {
                    Assert.Empty(expected);
                    return;
                }

                Assert.Equal(members.Length, members.Distinct().Count());
                AssertEx.SetEqual(expected, members.Where(m => m.IsDefinedInSourceTree(tree, definedWithinSpan: null)));

                foreach (var nested in @namespace.GetMembers().OfType<NamespaceSymbol>())
                {
                    verify(nested, tree, actual);
                }
            }
        }

        [Fact]
        public void NamespaceMembers()
        {
            var compilation = CreateCompilation(new[]
            {
                Parse("""
                    class Global { }
                    partial class P { }
                    namespace A.B { class C { } partial class P { } }
                    namespace A { namespace B { class C<T> { } class D { class Nested { } } } class E { } }
                    namespace A.B { partial class P { } delegate void F(); enum G { } }
                    """, "0.cs"),
                Parse("""
                    namespace A.B;
                    partial class P { }
                    class C<T, U> { }
                    interface I { }
                    record R;
                    """, "1.cs"),
                Parse("""
                    partial class P { }
                    namespace B { class C { } }
                    namespace a { class E { } }
                    namespace Empty { }
                    """, "2.cs"),
                Parse("""
                    namespace A { file class L { } }
                    """, "3.cs"),
                Parse("""
                    namespace A { file class L { } namespace @class { struct @struct { } } }
                    """, "4.cs"),
                Parse("""
                    System.Console.WriteLine();
                    """, "5.cs"),
                Parse("", "6.cs"),
            }, options: TestOptions.ReleaseExe, targetFramework: TargetFramework.NetCoreApp);

            compilation.VerifyDiagnostics();
            VerifyNamespaceMembers(compilation);

            var names = compilation.GetNamespaceMembersWithNamesDeclaredInTree(compilation.SourceModule.GlobalNamespace, compilation.SyntaxTrees[2], CancellationToken.None)
                .Select(p => $"{p.Key.ToTestDisplayString()}: {string.Join(", ", p.Value.ToTestDisplayStrings())}");
            AssertEx.SetEqual(["<global namespace>: P, B, a, Empty", "B: B.C", "a: a.E", "Empty: "], names);
        }

        [Fact]
        public void NamespaceMembers_Errors()
        {
            // A type and a namespace with the same name, duplicate types, members and extensions outside of types, and incomplete names.
            VerifyNamespaceMembers(CreateCompilation(new[]
            {
                Parse("namespace N { class X { } class X { } class Y { } }", "0.cs"),
                Parse("class N { } namespace N.X { class Z { } }", "1.cs"),
                Parse("namespace N { class X { } void M() { } int F; extension(object o) { } }", "2.cs"),
                Parse("namespace { class { } } namespace N. { class W { } }", "3.cs"),
                Parse("void M() { } class", "4.cs"),
            }));
        }

        [Fact]
        public void NamespaceMembers_Script()
        {
            VerifyNamespaceMembers(CreateCompilation(new[]
            {
                Parse("namespace N { class C { } } class D { } int x = 1;", "0.csx", TestOptions.Regular.WithKind(SourceCodeKind.Script)),
                Parse("namespace N { class E { } } namespace Scripts { class F { } }", "1.cs", TestOptions.Regular)
            }, options: TestOptions.ReleaseDll.WithScriptClassName("Scripts.Nested.Script")));
        }

        [Fact]
        public void NamespaceMembers_AddedModule()
        {
            var module = CreateCompilation("namespace N { public class FromModule { } namespace M { public class C { } } }", options: TestOptions.ReleaseModule).EmitToImageReference();
            var compilation = CreateCompilation(new[]
            {
                Parse("namespace N { public class A { } }", "0.cs"),
                Parse("namespace N.M { public class B { } } namespace O { class D { } }", "1.cs"),
            }, references: [module]);

            compilation.VerifyDiagnostics();
            Assert.IsType<MergedNamespaceSymbol>(compilation.Assembly.GlobalNamespace);
            VerifyNamespaceMembers(compilation);
        }

        [Fact]
        public void NamespaceMembers_TreeNotInCompilation()
        {
            var compilation = CreateCompilation("class C { }");
            Assert.Empty(compilation.GetNamespaceMembersWithNamesDeclaredInTree(compilation.SourceModule.GlobalNamespace, Parse("class C { }"), CancellationToken.None));
        }

        [Theory]
        [ValidatePooledObjects(LeakReason = "Cancellation exceptions leak pooled objects.")]
        [InlineData("class C { }")]
        [InlineData("namespace N { }")]
        public void NamespaceMembers_Canceled(string source)
        {
            var compilation = CreateCompilation(source);
            var cancellationToken = new CancellationToken(canceled: true);
            var exception = Assert.Throws<OperationCanceledException>(
                () => compilation.GetNamespaceMembersWithNamesDeclaredInTree(compilation.SourceModule.GlobalNamespace, compilation.SyntaxTrees[0], cancellationToken));
            Assert.Equal(cancellationToken, exception.CancellationToken);
        }

        /// <summary>
        /// Namespace members in trees are found concurrently, and don't depend on which trees were requested before.
        /// </summary>
        [Fact]
        public void NamespaceMembers_Concurrent()
        {
            var trees = Enumerable.Range(0, 200).Select(i => Parse($"namespace N{i % 7}.M{i % 3} {{ class C{i} {{ }} }}", $"{i}.cs")).ToArray();
            var compilation = CreateCompilation(trees);
            Parallel.For(0, trees.Length, i =>
            {
                var members = compilation.GetNamespaceMembersWithNamesDeclaredInTree(compilation.SourceModule.GlobalNamespace, trees[i], CancellationToken.None);
                Assert.Equal($"C{i}", Assert.Single(members.SelectMany(p => p.Value).OfType<NamedTypeSymbol>()).Name);
            });
        }

        private static readonly string[] s_clsSources =
        [
            """
            [assembly: System.CLSCompliant(true)]
            namespace N._Bad { public class C { public uint F; } }
            namespace N { public class Ca { } public partial class P { public uint F1; } }
            """,
            """
            namespace n { public class C { } }
            namespace N { public class CA { public uint F; } public partial class P { public uint F2; } }
            """,
            """
            namespace N._Bad { public class D { public uint F; } }
            public class _Global { }
            """
        ];

        [Fact]
        public void ClsCompliance()
        {
            var trees = s_clsSources.Select((source, i) => Parse(source, $"{i}.cs")).ToArray();
            var expected = new[]
            {
                new[]
                {
                    // 0.cs(2,13): warning CS3008: Identifier '_Bad' is not CLS-compliant
                    // namespace N._Bad { public class C { public uint F; } }
                    Diagnostic(ErrorCode.WRN_CLS_BadIdentifier, "_Bad").WithArguments("_Bad").WithLocation(2, 13),
                    // 0.cs(2,49): warning CS3003: Type of 'C.F' is not CLS-compliant
                    // namespace N._Bad { public class C { public uint F; } }
                    Diagnostic(ErrorCode.WRN_CLS_BadFieldPropType, "F").WithArguments("N._Bad.C.F").WithLocation(2, 49),
                    // 0.cs(3,72): warning CS3003: Type of 'P.F1' is not CLS-compliant
                    // namespace N { public class Ca { } public partial class P { public uint F1; } }
                    Diagnostic(ErrorCode.WRN_CLS_BadFieldPropType, "F1").WithArguments("N.P.F1").WithLocation(3, 72),
                },
                new[]
                {
                    // The difference in casing is with a namespace that is declared in another tree.
                    // 1.cs(1,11): warning CS3005: Identifier 'n' differing only in case is not CLS-compliant
                    // namespace n { public class C { } }
                    Diagnostic(ErrorCode.WRN_CLS_BadIdentifierCase, "n").WithArguments("n").WithLocation(1, 11),
                    // 1.cs(2,45): warning CS3003: Type of 'CA.F' is not CLS-compliant
                    // namespace N { public class CA { public uint F; } public partial class P { public uint F2; } }
                    Diagnostic(ErrorCode.WRN_CLS_BadFieldPropType, "F").WithArguments("N.CA.F").WithLocation(2, 45),
                    // 1.cs(2,87): warning CS3003: Type of 'P.F2' is not CLS-compliant
                    // namespace N { public class CA { public uint F; } public partial class P { public uint F2; } }
                    Diagnostic(ErrorCode.WRN_CLS_BadFieldPropType, "F2").WithArguments("N.P.F2").WithLocation(2, 87),
                },
                new[]
                {
                    // 2.cs(1,49): warning CS3003: Type of 'D.F' is not CLS-compliant
                    // namespace N._Bad { public class D { public uint F; } }
                    Diagnostic(ErrorCode.WRN_CLS_BadFieldPropType, "F").WithArguments("N._Bad.D.F").WithLocation(1, 49),
                    // 2.cs(2,14): warning CS3008: Identifier '_Global' is not CLS-compliant
                    // public class _Global { }
                    Diagnostic(ErrorCode.WRN_CLS_BadIdentifier, "_Global").WithArguments("_Global").WithLocation(2, 14),
                }
            };

            CreateCompilation(trees).GetDeclarationDiagnostics().Verify([
                .. expected.SelectMany(d => d),
                // Differences in casing with types of other trees are only reported for the whole compilation.
                // 1.cs(2,28): warning CS3005: Identifier 'CA' differing only in case is not CLS-compliant
                // namespace N { public class CA { public uint F; } public partial class P { public uint F2; } }
                Diagnostic(ErrorCode.WRN_CLS_BadIdentifierCase, "CA").WithArguments("N.CA").WithLocation(2, 28)]);

            var compilation = CreateCompilation(trees);
            for (int i = 0; i < trees.Length; i++)
            {
                // With and without having requested the diagnostics of other trees.
                compilation.GetSemanticModel(trees[i]).GetDeclarationDiagnostics().Verify(expected[i]);
                CreateCompilation(trees).GetSemanticModel(trees[i]).GetDeclarationDiagnostics().Verify(expected[i]);
            }

            var type = trees[1].GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>().Single(c => c.Identifier.ValueText == "P");
            compilation.GetSemanticModel(trees[1]).GetDeclarationDiagnostics(type.Span).Verify(expected[1][^1]);
        }

        [Fact]
        public void ClsCompliance_AddedModule()
        {
            var module = CreateCompilation("[module: System.CLSCompliant(true)] namespace N { public class FromModule { } }", options: TestOptions.ReleaseModule).EmitToImageReference();
            var trees = new[]
            {
                Parse("[assembly: System.CLSCompliant(true)] [module: System.CLSCompliant(true)]", "0.cs"),
                Parse("namespace N { public class C { public uint F; } }", "1.cs")
            };

            var compilation = CreateCompilation(trees, references: [module]);
            compilation.GetSemanticModel(trees[1]).GetDeclarationDiagnostics().Verify(
                // 1.cs(1,44): warning CS3003: Type of 'C.F' is not CLS-compliant
                // namespace N { public class C { public uint F; } }
                Diagnostic(ErrorCode.WRN_CLS_BadFieldPropType, "F").WithArguments("N.C.F").WithLocation(1, 44));
        }

        [Fact]
        public void DocumentationComments()
        {
            var options = TestOptions.RegularWithDocumentationComments;
            var trees = new[]
            {
                Parse("""
                    namespace N.M { public class A { } }
                    /// <see cref="Bad0"/>
                    public partial class P { }
                    """, "0.cs", options),
                Parse("""
                    namespace N.M { public class B { public void M() { } } }
                    namespace N { /** <see cref="Bad1"/> */ class C { } }
                    public partial class P { /** <see cref="Bad2"/> */ void M() { } }
                    """, "1.cs", options),
            };

            var expected = new[]
            {
                new[]
                {
                    // 0.cs(1,30): warning CS1591: Missing XML comment for publicly visible type or member 'A'
                    // namespace N.M { public class A { } }
                    Diagnostic(ErrorCode.WRN_MissingXMLComment, "A").WithArguments("N.M.A").WithLocation(1, 30),
                    // 0.cs(2,16): warning CS1574: XML comment has cref attribute 'Bad0' that could not be resolved
                    // /// <see cref="Bad0"/>
                    Diagnostic(ErrorCode.WRN_BadXMLRef, "Bad0").WithArguments("Bad0").WithLocation(2, 16),
                },
                new[]
                {
                    // 1.cs(1,30): warning CS1591: Missing XML comment for publicly visible type or member 'B'
                    // namespace N.M { public class B { public void M() { } } }
                    Diagnostic(ErrorCode.WRN_MissingXMLComment, "B").WithArguments("N.M.B").WithLocation(1, 30),
                    // 1.cs(1,46): warning CS1591: Missing XML comment for publicly visible type or member 'B.M()'
                    // namespace N.M { public class B { public void M() { } } }
                    Diagnostic(ErrorCode.WRN_MissingXMLComment, "M").WithArguments("N.M.B.M()").WithLocation(1, 46),
                    // 1.cs(2,30): warning CS1574: XML comment has cref attribute 'Bad1' that could not be resolved
                    // namespace N { /** <see cref="Bad1"/> */ class C { } }
                    Diagnostic(ErrorCode.WRN_BadXMLRef, "Bad1").WithArguments("Bad1").WithLocation(2, 30),
                    // 1.cs(3,41): warning CS1574: XML comment has cref attribute 'Bad2' that could not be resolved
                    // public partial class P { /** <see cref="Bad2"/> */ void M() { } }
                    Diagnostic(ErrorCode.WRN_BadXMLRef, "Bad2").WithArguments("Bad2").WithLocation(3, 41),
                }
            };

            CreateCompilation(trees).GetDiagnostics().Verify(expected.SelectMany(d => d).ToArray());

            var compilation = CreateCompilation(trees);
            for (int i = 0; i < trees.Length; i++)
            {
                compilation.GetSemanticModel(trees[i]).GetMethodBodyDiagnostics().Verify(expected[i]);
            }
        }

        [Fact]
        public void DocumentationComments_Order()
        {
            var options = TestOptions.RegularWithDocumentationComments;
            var trees = new[]
            {
                Parse("""
                    /** first */ partial class Z { }
                    """, "0.cs", options),
                Parse("""
                    /** b */ class B { }
                    /** a */ class A { }
                    /** second */ partial class Z { }
                    """, "1.cs", options),
            };

            // Z is written first since it is declared first in another tree.
            var text = DocumentationCommentCompilerTests.GetDocumentationCommentText(CreateCompilation(trees, assemblyName: "Test"), outputName: null, filterTree: trees[1]);
            var ids = System.Xml.Linq.XDocument.Parse(text).Descendants("member").Select(m => m.Attribute("name")!.Value);
            AssertEx.Equal(["T:Z", "T:B", "T:A"], ids);
        }
    }
}
