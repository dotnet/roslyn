// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis.CodeStyle;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Simplification;
using Microsoft.CodeAnalysis.Options;
using Microsoft.CodeAnalysis.Shared.Extensions;
using Microsoft.CodeAnalysis.Simplification;
using Microsoft.CodeAnalysis.Test.Utilities;
using Microsoft.CodeAnalysis.Text;
using Microsoft.CodeAnalysis.VisualBasic.Simplification;
using Roslyn.Test.Utilities;
using Xunit;
using VB = Microsoft.CodeAnalysis.VisualBasic;

namespace Microsoft.CodeAnalysis.Editor.UnitTests.Simplification;

[UseExportProvider]
[Trait(Traits.Feature, Traits.Features.Simplification)]
public sealed class SimplifierTests
{
    private static Document GetDocument()
    {
        var workspace = new AdhocWorkspace();
        var project = workspace.AddProject("CSharpTest", LanguageNames.CSharp);
        return workspace.AddDocument(project.Id, "CSharpFile.cs", SourceText.From("class C { }"));
    }

    [Fact]
    public async Task ExpandAsync_BadArguments()
    {
        var node = SyntaxFactory.IdentifierName(SyntaxFactory.Identifier("Test"));
        var semanticModel = await GetDocument().GetRequiredSemanticModelAsync(CancellationToken.None);

        await Assert.ThrowsAsync<ArgumentNullException>("node", () => Simplifier.ExpandAsync<SyntaxNode>(node: null!, document: null!));
        await Assert.ThrowsAsync<ArgumentNullException>("document", () => Simplifier.ExpandAsync(node: node, document: null!));
        await Assert.ThrowsAsync<ArgumentNullException>("document", () => Simplifier.ExpandAsync(token: default, document: null!));
    }

    [Fact, Obsolete("Testing obsolete API")]
    public async Task Expand_BadArguments()
    {
        var node = SyntaxFactory.IdentifierName(SyntaxFactory.Identifier("Test"));
        var semanticModel = await GetDocument().GetRequiredSemanticModelAsync(CancellationToken.None);

        Assert.Throws<ArgumentNullException>("node", () => Simplifier.Expand<SyntaxNode>(node: null!, semanticModel: null!, services: null!));
        Assert.Throws<ArgumentNullException>("semanticModel", () => Simplifier.Expand(node, semanticModel: null!, services: null!));
        Assert.Throws<ArgumentNullException>("services", () => Simplifier.Expand(node, semanticModel, services: null!));
        Assert.Throws<ArgumentNullException>("workspace", () => Simplifier.Expand(node, semanticModel, workspace: null!));
        Assert.Throws<ArgumentNullException>("workspace", () => Simplifier.Expand(token: default, semanticModel: null!, workspace: null!));
        Assert.Throws<ArgumentNullException>("workspace", () => Simplifier.Expand(token: default, semanticModel, workspace: null!));
    }

    [Fact]
    public async Task ReduceAsync_BadArguments()
    {
        var document = GetDocument();

#pragma warning disable RS0030 // Do not used banned APIs
        await Assert.ThrowsAsync<ArgumentNullException>("document", () => Simplifier.ReduceAsync(document: null!));
        await Assert.ThrowsAsync<ArgumentNullException>("document", () => Simplifier.ReduceAsync(document: null!, annotation: null!));
        await Assert.ThrowsAsync<ArgumentNullException>("annotation", () => Simplifier.ReduceAsync(document, annotation: null!));
        await Assert.ThrowsAsync<ArgumentNullException>("document", () => Simplifier.ReduceAsync(document: null!, span: default));
        await Assert.ThrowsAsync<ArgumentNullException>("document", () => Simplifier.ReduceAsync(document: null!, spans: null!));
        await Assert.ThrowsAsync<ArgumentNullException>("spans", () => Simplifier.ReduceAsync(document, spans: null!));
#pragma warning restore
    }

    [Fact, WorkItem("https://github.com/dotnet/roslyn/issues/86956")]
    public Task ReduceAsync_VisualBasicPreservesPrecedenceWhenRemovingCast()
        => TestVisualBasicCastAsync("a As ULong, b As ULong", @"CULng(a Mod a) \ b", @"(a Mod a) \ b");

    [Theory, WorkItem("https://github.com/dotnet/roslyn/pull/86960")]
    [InlineData("CInt( ' note\n    a)", "( ' note\n    a)")]
    [InlineData("CInt( _ ' note\n    a + b) * c", "( _ ' note\n    a + b) * c")]
    [InlineData(
        "CInt( ' explains this operand\n            a + b) * c _ '  c contains something important\n            + 2",
        "( ' explains this operand\n            a + b) * c _ '  c contains something important\n            + 2")]
    public Task ReduceAsync_VisualBasicPreservesCommentAfterOpeningCastParenthesis(string expression, string expected)
        => TestVisualBasicCastAsync("a As Integer, b As Integer, c As Integer", expression, expected);

    [Fact, WorkItem("https://github.com/dotnet/roslyn/pull/86960")]
    public Task ReduceAsync_VisualBasicPreservesCommentBeforeClosingCastParenthesis()
        => TestVisualBasicCastAsync("a As Integer, b As Integer", "CInt(a ' close\n    ) + b", "(a ' close\n    ) + b");

    [Theory, WorkItem("https://github.com/dotnet/roslyn/pull/86960")]
    [InlineData("CType(a, ' note\n    Integer)", "(a ' note\n    )")]
    [InlineData("CType(a,REM note\n    Integer)", "(a REM note\n    )")]
    public Task ReduceAsync_VisualBasicPreservesCommentAfterCastComma(string expression, string expected)
        => TestVisualBasicCastAsync("a As Integer", expression, expected);

    [Fact, WorkItem("https://github.com/dotnet/roslyn/pull/86960")]
    public Task ReduceAsync_VisualBasicSeparatesRemCommentFromCastOperand()
        => TestVisualBasicCastAsync("a As Integer", "CInt(a)REM note", "a REM note");

    [Fact, WorkItem("https://github.com/dotnet/roslyn/pull/86960")]
    public Task ReduceAsync_VisualBasicSeparatesCastOperandsFromOperatorsAndCommentsWithElasticMarkers()
    {
        static string GetSource(string mod, string afterCast, string afterComma) => $"""
            Class Test
                Sub M(a As Integer, b As Integer)
                    Dim x = {mod}
                    Dim y = {afterCast}
                    Dim z = {afterComma}
                End Sub
            End Class
            """;

        var root = VB.SyntaxFactory.ParseCompilationUnit(GetSource("CInt(a)Mod b", "CInt(a)REM note", "CType(a,REM note\n    Integer)"));
        var tokens = root.DescendantTokens().Where(t =>
            t.Parent is VB.Syntax.PredefinedCastExpressionSyntax && t.IsKind(VB.SyntaxKind.CloseParenToken) ||
            t.Parent is VB.Syntax.CastExpressionSyntax && t.IsKind(VB.SyntaxKind.CommaToken));
        var generated = root.ReplaceTokens(tokens, static (_, token) =>
            token.WithTrailingTrivia(token.TrailingTrivia.Insert(0, VB.SyntaxFactory.ElasticMarker)));

        return TestVisualBasicSimplificationAsync(generated, GetSource("a Mod b", "a REM note", "(a REM note\n    )"));
    }

    [Theory, WorkItem("https://github.com/dotnet/roslyn/pull/86960")]
    [InlineData("CInt(a.GetHashCode( ' call\n    )) + b", "a.GetHashCode( ' call\n    ) + b")]
    [InlineData("CObj(New Object( ' new\n    )) Is Nothing", "New Object( ' new\n    ) Is Nothing")]
    public Task ReduceAsync_VisualBasicPreservesCommentInEmptyArgumentList(string expression, string expected)
        => TestVisualBasicCastAsync("a As Integer, b As Integer", expression, expected);

    [Fact, WorkItem("https://github.com/dotnet/roslyn/pull/86960")]
    public Task ReduceAsync_VisualBasicPreservesCommentBeforeObjectInitializer()
        => TestVisualBasicCastAsync(
            "",
            "CObj(New System.Exception() _ ' ctor\n    With {.Source = Nothing}) Is Nothing",
            "New System.Exception() _ ' ctor\n    With {.Source = Nothing} Is Nothing");

    [Fact, WorkItem("https://github.com/dotnet/roslyn/pull/86960")]
    public Task ReduceAsync_VisualBasicRemovesEmptyArgumentListBeforeObjectInitializer()
        => TestVisualBasicCastAsync(
            "",
            "CObj(New System.Exception() With {.Source = Nothing}) Is Nothing",
            "New System.Exception With {.Source = Nothing} Is Nothing");

    [Fact, WorkItem("https://github.com/dotnet/roslyn/pull/86960")]
    public Task ReduceAsync_VisualBasicPreservesCommentWhenSimplifyingNullableCastType()
        => TestVisualBasicCastAsync("a As Integer", "CType(a, System.Nullable(Of Integer) ' type\n    )", "CType(a, Integer? ' type\n    )");

    [Fact, WorkItem("https://github.com/dotnet/roslyn/pull/86960")]
    public Task ReduceAsync_VisualBasicKeepsCastWithCommentOnKeyword()
    {
        const string expression = "CInt _ ' before\n    (a)";
        return TestVisualBasicCastAsync("a As Integer", expression, expression);
    }

    [Fact, WorkItem("https://github.com/dotnet/roslyn/pull/86960")]
    public Task ReduceAsync_VisualBasicKeepsCastWithCommentInQualifiedType()
    {
        const string expression = "CType(a, System. _ ' qualified\n    Int32)";
        return TestVisualBasicCastAsync("a As Integer", expression, expression);
    }

    [Fact, WorkItem("https://github.com/dotnet/roslyn/pull/86960")]
    public Task ReduceAsync_VisualBasicKeepsCastWithCommentsOnBothSidesOfComma()
    {
        const string expression = "CType(a _ ' operand\n    , ' type\n    Integer)";
        return TestVisualBasicCastAsync("a As Integer", expression, expression);
    }

    [Fact, WorkItem("https://github.com/dotnet/roslyn/issues/86956")]
    public Task ReduceAsync_VisualBasicPreservesSubtractionGroupingWhenRemovingCasts()
        => TestVisualBasicCastAsync("a As Integer, b As Integer, c As Integer", "CInt(a * b) - CType(b - c, Integer)", "a * b - (b - c)");

    [Fact, WorkItem("https://github.com/dotnet/roslyn/issues/86956")]
    public Task ReduceAsync_VisualBasicPreservesMemberAccessReceiverWhenRemovingCast()
        => TestVisualBasicCastAsync("s As String, t As String", "TryCast(s & t, String).Length", "(s & t).Length");

    [Fact, WorkItem("https://github.com/dotnet/roslyn/issues/86956")]
    public Task ReduceAsync_VisualBasicPreservesDictionaryAccessReceiverWhenRemovingCast()
        => TestVisualBasicCastAsync("a As Object, b As Object", "CObj(a + b)!x", "(a + b)!x");

    [Fact, WorkItem("https://github.com/dotnet/roslyn/issues/86956")]
    public Task ReduceAsync_VisualBasicPreservesTypeOfOperandWhenRemovingCast()
        => TestVisualBasicCastAsync("a As Object, b As Object", "TypeOf CObj(a And b) Is String", "TypeOf (a And b) Is String");

    [Fact, WorkItem("https://github.com/dotnet/roslyn/issues/86956")]
    public Task ReduceAsync_VisualBasicKeepsModOperatorSeparateWhenRemovingCast()
        => TestVisualBasicCastAsync("a As Integer, b As Integer, aModb As Integer", "CInt(a)Mod(b)", "a Mod b");

    [Fact, WorkItem("https://github.com/dotnet/roslyn/issues/86956")]
    public Task ReduceAsync_VisualBasicKeepsIsOperatorSeparateFromObjectCreationWhenRemovingCast()
        => TestVisualBasicCastAsync("", "CObj(New Object())Is Nothing", "New Object Is Nothing");

    [Theory, WorkItem("https://github.com/dotnet/roslyn/issues/86956")]
    [InlineData("CStr(a)& b", "a & b")]
    [InlineData("CStr(a.Trim())& b", "a.Trim & b")]
    public Task ReduceAsync_VisualBasicKeepsConcatenationOperatorSeparateWhenRemovingCast(string expression, string expected)
        => TestVisualBasicCastAsync("a As String, b As String", expression, expected);

    [Fact, WorkItem("https://github.com/dotnet/roslyn/issues/86956")]
    public Task ReduceAsync_VisualBasicPreventsCopyBackWhenRemovingCastsFromByRefArguments()
    {
        static string GetSource(string parameter, string element, string refReturn, string valueReturn, string extensionCall) => $"""
            Imports System.Runtime.CompilerServices
            Imports System.Runtime.InteropServices

            Public Module Extensions
                <Extension>
                Public Sub Bump(ByRef i As Integer)
                    i += 1
                End Sub
            End Module

            Public Class Test
                Public Shared Function M(a As Integer, x As Integer()) As Integer
                    Bump({parameter})
                    Bump({element})
                    Bump({refReturn})
                    Bump({valueReturn})
                    {extensionCall}
                    Return a + x(0)
                End Function
            End Class
            """;

        var source = GetSource("CInt(a)", "CInt(x(0))", "CInt(MemoryMarshal.GetArrayDataReference(x))", "CInt(System.Math.Abs(a))", "Call CInt(a).Bump()");
        var expected = GetSource("(a)", "(x(0))", "(MemoryMarshal.GetArrayDataReference(x))", "System.Math.Abs(a)", "Call (a).Bump");
        return TestVisualBasicSimplificationAsync(VB.SyntaxFactory.ParseCompilationUnit(source), expected, NetCoreApp.References);
    }

    [Fact, WorkItem("https://github.com/dotnet/roslyn/issues/86956")]
    public Task ReduceAsync_VisualBasicPreventsCopyBackWhenRemovingCastFromLateBoundArgument()
    {
        static string GetSource(string argument) => $"""
            Option Strict Off
            Public Class Test
                Public Sub Bump(ByRef i As Integer)
                    i += 1
                End Sub

                Public Shared Function M(target As Object, a As Integer) As Integer
                    target.Bump({argument})
                    Return a
                End Function
            End Class
            """;

        return TestVisualBasicSimplificationAsync(GetSource("CInt(a)"), GetSource("(a)"));
    }

    private static Task TestVisualBasicCastAsync(string parameters, string expression, string expectedExpression)
    {
        string GetSource(string value) => $"""
            Option Strict Off
            Public Class Test
                Public Shared Function M({parameters}) As Object
                    Return {value}
                End Function
            End Class
            """;

        return TestVisualBasicSimplificationAsync(GetSource(expression), GetSource(expectedExpression));
    }

    private static Task TestVisualBasicSimplificationAsync(string source, string expected)
        => TestVisualBasicSimplificationAsync(VB.SyntaxFactory.ParseCompilationUnit(source), expected);

    private static async Task TestVisualBasicSimplificationAsync(
        SyntaxNode root, string expected, IEnumerable<MetadataReference>? references = null)
    {
        using var workspace = new AdhocWorkspace();
        var project = workspace.AddProject("VB", LanguageNames.VisualBasic)
            .AddMetadataReferences(references ?? [NetFramework.mscorlib, NetFramework.MicrosoftVisualBasic]);
        var annotatedRoot = root.ReplaceNodes(root.DescendantNodesAndSelf(), static (_, node) => node.WithAdditionalAnnotations(Simplifier.Annotation));
        var document = project.AddDocument("Test.vb", annotatedRoot);

        var reduced = await Simplifier.ReduceAsync(document, VisualBasicSimplifierOptions.Default, CancellationToken.None);

        AssertEx.EqualOrDiff(expected, (await reduced.GetTextAsync()).ToString());
    }

    [Fact]
    public async Task ReduceAsync_Options()
    {
        using var workspace = new AdhocWorkspace();
        var csProject = workspace.AddProject("CS", LanguageNames.CSharp);
        var vbProject = workspace.AddProject("VB", LanguageNames.VisualBasic);
        var csDocument = workspace.AddDocument(csProject.Id, "File.cs", SourceText.From("class C { }"));
        var vbDocument = workspace.AddDocument(vbProject.Id, "File.vb", SourceText.From("Class C : End Class"));

        var updatedOptions = GetOptionSetWithChangedPublicOptions(workspace.CurrentSolution.Options);

        // Validate that options are read from specified OptionSet:

        ValidateCSharpOptions((CSharpSimplifierOptions)await Simplifier.GetOptionsAsync(csDocument, updatedOptions, CancellationToken.None));
        ValidateVisualBasicOptions((VisualBasicSimplifierOptions)await Simplifier.GetOptionsAsync(vbDocument, updatedOptions, CancellationToken.None));

        // Validate that options are read from solution snapshot as a fallback (we have no editorconfig file, so all options should fall back):

        var solutionWithUpdatedOptions = workspace.CurrentSolution.WithOptions(updatedOptions);
        var csDocumentWithUpdatedOptions = solutionWithUpdatedOptions.GetRequiredDocument(csDocument.Id);
        var vbDocumentWithUpdatedOptions = solutionWithUpdatedOptions.GetRequiredDocument(vbDocument.Id);

        ValidateCSharpOptions((CSharpSimplifierOptions)await Simplifier.GetOptionsAsync(csDocumentWithUpdatedOptions, optionSet: null, CancellationToken.None));
        ValidateVisualBasicOptions((VisualBasicSimplifierOptions)await Simplifier.GetOptionsAsync(vbDocumentWithUpdatedOptions, optionSet: null, CancellationToken.None));

        static OptionSet GetOptionSetWithChangedPublicOptions(OptionSet options)
        {
            // all public options and their non-default values:

            var publicOptions = new (IOption, object)[]
            {
                (CodeStyleOptions.QualifyFieldAccess, false),
                (CodeStyleOptions.QualifyPropertyAccess, false),
                (CodeStyleOptions.QualifyMethodAccess, false),
                (CodeStyleOptions.QualifyEventAccess, false),
                (CodeStyleOptions.PreferIntrinsicPredefinedTypeKeywordInMemberAccess, false),
                (CodeStyleOptions.PreferIntrinsicPredefinedTypeKeywordInDeclaration, false),
            };

            var updatedOptions = options;
            foreach (var (option, newValue) in publicOptions)
            {
                var languages = option.IsPerLanguage ? [LanguageNames.CSharp, LanguageNames.VisualBasic] : new string?[] { null };

                foreach (var language in languages)
                {
                    var key = new OptionKey(option, language);
                    var current = (ICodeStyleOption)options.GetOption(key)!;
                    updatedOptions = updatedOptions.WithChangedOption(key, current.WithValue(newValue));
                }
            }

            return updatedOptions;
        }

        static void ValidateCommonOptions(SimplifierOptions simplifierOptions)
        {
            Assert.False(simplifierOptions.QualifyFieldAccess.Value);
            Assert.False(simplifierOptions.QualifyPropertyAccess.Value);
            Assert.False(simplifierOptions.QualifyMethodAccess.Value);
            Assert.False(simplifierOptions.QualifyEventAccess.Value);
            Assert.False(simplifierOptions.PreferPredefinedTypeKeywordInMemberAccess.Value);
            Assert.False(simplifierOptions.PreferPredefinedTypeKeywordInDeclaration.Value);
        }

        static void ValidateCSharpOptions(CSharpSimplifierOptions simplifierOptions)
        {
            ValidateCommonOptions(simplifierOptions);
        }

        static void ValidateVisualBasicOptions(VisualBasicSimplifierOptions simplifierOptions)
        {
            ValidateCommonOptions(simplifierOptions);
        }
    }
}
