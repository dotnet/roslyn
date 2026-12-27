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
    [InlineData("CInt(a ' close\n    ) + b", "(a ' close\n    ) + b")]
    public Task ReduceAsync_VisualBasicPreservesCommentInsideCastParentheses(string expression, string expected)
        => TestVisualBasicCastAsync("a As Integer, b As Integer, c As Integer", expression, expected);

    [Theory, WorkItem("https://github.com/dotnet/roslyn/issues/86956")]
    [InlineData("CInt((\n    a))", "(\n    a)")]
    [InlineData("CInt((a\n    )) + b", "(a\n    ) + b")]
    public Task ReduceAsync_VisualBasicPreservesImplicitLineContinuationWhenRemovingCast(string expression, string expected)
        => TestVisualBasicCastAsync("a As Integer, b As Integer", expression, expected);

    [Theory, WorkItem("https://github.com/dotnet/roslyn/pull/86960")]
    [InlineData("CType(a, ' note\n    Integer)", "(a ' note\n    )")]
    [InlineData("CType(a,REM note\n    Integer)", "(a REM note\n    )")]
    public Task ReduceAsync_VisualBasicPreservesCommentAfterCastComma(string expression, string expected)
        => TestVisualBasicCastAsync("a As Integer", expression, expected);

    [Fact, WorkItem("https://github.com/dotnet/roslyn/pull/86960")]
    public Task ReduceAsync_VisualBasicSeparatesRemCommentFromCastOperand()
        => TestVisualBasicCastAsync("a As Integer", "CInt(a)REM note", "a REM note");

    [Theory, WorkItem("https://github.com/dotnet/roslyn/pull/86960")]
    [InlineData("CInt(a)Mod b", VB.SyntaxKind.CloseParenToken, "a Mod b")]
    [InlineData("CInt(a)REM note", VB.SyntaxKind.CloseParenToken, "a REM note")]
    [InlineData("CType(a,REM note\n    Integer)", VB.SyntaxKind.CommaToken, "(a REM note\n    )")]
    public Task ReduceAsync_VisualBasicSeparatesCastOperandWithElasticMarker(string expression, VB.SyntaxKind kind, string expected)
    {
        static string GetSource(string value) => GetVisualBasicCastSource("a As Integer, b As Integer", value);

        var root = VB.SyntaxFactory.ParseCompilationUnit(GetSource(expression));
        var statement = root.DescendantNodes().OfType<VB.Syntax.ReturnStatementSyntax>().Single();
        var token = statement.DescendantTokens().Single(t => t.IsKind(kind));
        var generated = root.ReplaceToken(token, token.WithTrailingTrivia(token.TrailingTrivia.Insert(0, VB.SyntaxFactory.ElasticMarker)));
        return TestVisualBasicSimplificationAsync(generated, GetSource(expected));
    }

    [Theory, WorkItem("https://github.com/dotnet/roslyn/pull/86960")]
    [InlineData("CInt(a.GetHashCode( ' call\n    )) + b", "a.GetHashCode( ' call\n    ) + b")]
    [InlineData("CObj(New Object( ' new\n    )) Is Nothing", "New Object( ' new\n    ) Is Nothing")]
    public Task ReduceAsync_VisualBasicPreservesCommentInEmptyArgumentList(string expression, string expected)
        => TestVisualBasicCastAsync("a As Integer, b As Integer", expression, expected);

    [Theory, WorkItem("https://github.com/dotnet/roslyn/pull/86960")]
    [InlineData(
        "CObj(New System.Exception() _ ' ctor\n    With {.Source = Nothing}) Is Nothing",
        "New System.Exception() _ ' ctor\n    With {.Source = Nothing} Is Nothing")]
    [InlineData("CObj(New System.Exception() With {.Source = Nothing}) Is Nothing", "New System.Exception With {.Source = Nothing} Is Nothing")]
    public Task ReduceAsync_VisualBasicSimplifiesEmptyArgumentListBeforeInitializer(string expression, string expected)
        => TestVisualBasicCastAsync("", expression, expected);

    [Theory, WorkItem("https://github.com/dotnet/roslyn/pull/86960")]
    [InlineData("CType(a, System.Nullable(Of Integer) ' type\n    )")]
    [InlineData("CType(a, System.Nullable(Of Integer\n    ) ' type\n    )")]
    public Task ReduceAsync_VisualBasicPreservesCommentWhenSimplifyingNullableCastType(string expression)
        => TestVisualBasicCastAsync("a As Integer", expression, "CType(a, Integer? ' type\n    )");

    [Theory, WorkItem("https://github.com/dotnet/roslyn/pull/86960")]
    [InlineData("CInt _ ' before\n    (a)")]
    [InlineData("CType _ ' before\n    (a, Integer)")]
    [InlineData("CType(a, System. _ ' qualified\n    Int32)")]
    [InlineData("CType(a _ ' operand\n    , ' type\n    Integer)")]
    public Task ReduceAsync_VisualBasicKeepsCastWhenRemovingItWouldLoseComments(string expression)
        => TestVisualBasicCastAsync("a As Integer", expression, expression);

    [Fact, WorkItem("https://github.com/dotnet/roslyn/issues/86956")]
    public Task ReduceAsync_VisualBasicPreservesSubtractionGroupingWhenRemovingCasts()
        => TestVisualBasicCastAsync("a As Integer, b As Integer, c As Integer", "CInt(a * b) - CType(b - c, Integer)", "a * b - (b - c)");

    [Theory, WorkItem("https://github.com/dotnet/roslyn/issues/86956")]
    [InlineData("s As String, t As String", "TryCast(s & t, String).Length", "(s & t).Length")]
    [InlineData("a As Object, b As Object", "CObj(a + b)!x", "(a + b)!x")]
    public Task ReduceAsync_VisualBasicPreservesMemberAccessReceiverWhenRemovingCast(string parameters, string expression, string expected)
        => TestVisualBasicCastAsync(parameters, expression, expected);

    [Theory, WorkItem("https://github.com/dotnet/roslyn/issues/86956")]
    [InlineData("CObj(New Object)?.ToString()", "(New Object)?.ToString")]
    [InlineData("CObj(New Object())?.ToString()", "New Object()?.ToString")]
    public Task ReduceAsync_VisualBasicKeepsConditionalAccessSeparateFromCreatedType(string expression, string expected)
        => TestVisualBasicCastAsync("", expression, expected);

    [Fact, WorkItem("https://github.com/dotnet/roslyn/issues/86956")]
    public Task ReduceAsync_VisualBasicPreservesArrayLiteralBeforeBinaryOperator()
        => TestVisualBasicSimplificationAsync(value => $"""
            Class Test
                Public Shared Operator +(x As Integer(), y As Test) As Integer
                    Return x(0)
                End Operator
                Function M() As Integer
                    Return {value} + Me
                End Function
            End Class
            """, "CType({1}, Integer())", "({1})");

    [Fact, WorkItem("https://github.com/dotnet/roslyn/issues/86956")]
    public Task ReduceAsync_VisualBasicKeepsParenthesesBeforeSpacedDictionaryKey()
        => TestVisualBasicCastAsync("a As Object", "CObj(a)! key", "(a)! key");

    [Fact, WorkItem("https://github.com/dotnet/roslyn/issues/86956")]
    public Task ReduceAsync_VisualBasicSeparatesDictionaryAccessWhenUnescapingIdentifier()
        => TestVisualBasicCastAsync("a As Object", "[a]! key", "a ! key");

    [Theory, WorkItem("https://github.com/dotnet/roslyn/issues/86956")]
    [InlineData("Return(CDate(#1/1/2001#))", "Return #1/1/2001#")]
    [InlineData("Return(CStr($\"x\"))", "Return $\"x\"")]
    public Task ReduceAsync_VisualBasicSeparatesReturnFromLiteral(string expression, string expected)
        => TestVisualBasicSimplificationAsync(value => $"""
            Class Test
                Function M() As Object
                    {value}
                End Function
            End Class
            """, expression, expected);

    [Fact, WorkItem("https://github.com/dotnet/roslyn/issues/86956")]
    public Task ReduceAsync_VisualBasicInvokesReturnedDelegateInsteadOfOverload()
        => TestVisualBasicSimplificationAsync(value => $"""
            Imports System
            Class Test
                Function Factory() As Func(Of Integer, Integer)
                    Return Function(i) i + 1
                End Function
                Function Factory(i As Integer) As Integer
                    Return i + 7
                End Function
                Function M() As Integer
                    Return {value}(3)
                End Function
            End Class
            """, "CType((Factory), Func(Of Integer, Integer))", "(Factory)");

    [Fact, WorkItem("https://github.com/dotnet/roslyn/issues/86956")]
    public Task ReduceAsync_VisualBasicIndexesLateBoundReturnValue()
        => TestVisualBasicCastAsync("target As Object", "CObj((target.Factory))(0)", "(target.Factory)(0)");

    [Theory, WorkItem("https://github.com/dotnet/roslyn/issues/86956")]
    [InlineData("<x><%= CInt(a)%></x>", "<x><%= a %></x>")]
    [InlineData("<x><%= CInt(2)%></x>", "<x><%= 2 %></x>")]
    public Task ReduceAsync_VisualBasicSeparatesEmbeddedExpressionFromXmlDelimiter(string expression, string expected)
        => TestVisualBasicSimplificationAsync(value => $"""
            Imports System.Xml.Linq
            Class Test
                Function M(a As Integer) As XElement
                    Return {value}
                End Function
            End Class
            """, expression, expected, NetCoreApp.References);

    [Fact, WorkItem("https://github.com/dotnet/roslyn/issues/86956")]
    public Task ReduceAsync_VisualBasicPreservesTypeOfOperandWhenRemovingCast()
        => TestVisualBasicCastAsync("a As Object, b As Object", "TypeOf CObj(a And b) Is String", "TypeOf (a And b) Is String");

    [Theory, WorkItem("https://github.com/dotnet/roslyn/issues/86956")]
    [InlineData("CInt(a)Mod(b)")]
    [InlineData("CInt([a]Mod[b])")]
    public Task ReduceAsync_VisualBasicKeepsModOperatorSeparateWhenRemovingCast(string expression)
        => TestVisualBasicCastAsync("a As Integer, b As Integer, aModb As Integer", expression, "a Mod b");

    [Fact, WorkItem("https://github.com/dotnet/roslyn/issues/86956")]
    public Task ReduceAsync_VisualBasicKeepsIsOperatorSeparateFromObjectCreationWhenRemovingCast()
        => TestVisualBasicCastAsync("", "CObj(New Object())Is Nothing", "New Object Is Nothing");

    [Theory, WorkItem("https://github.com/dotnet/roslyn/issues/86956")]
    [InlineData("CStr(a)& b", "a & b")]
    [InlineData("CStr(a.Trim())& b", "a.Trim & b")]
    [InlineData("a &CStr(b1)", "a & b1")]
    public Task ReduceAsync_VisualBasicKeepsConcatenationOperatorSeparateWhenRemovingCast(string expression, string expected)
        => TestVisualBasicCastAsync("a As String, b As String, b1 As String", expression, expected);

    [Fact, WorkItem("https://github.com/dotnet/roslyn/issues/86956")]
    public Task ReduceAsync_VisualBasicKeepsRemCommentWhenUnescapingCastOperand()
        => TestVisualBasicCastAsync("a As Integer", "CInt([a]REM note\n    )", "(a REM note\n    )");

    [Fact, WorkItem("https://github.com/dotnet/roslyn/issues/86956")]
    public Task ReduceAsync_VisualBasicKeepsConcatenationSeparateWhenSimplifyingTypeName()
        => TestVisualBasicCastAsync("s As String", "CStr(s)&System.Byte.MaxValue", "s & Byte.MaxValue");

    [Fact, WorkItem("https://github.com/dotnet/roslyn/issues/86956")]
    public Task ReduceAsync_VisualBasicKeepsRemCommentWhenSimplifyingCastType()
        => TestVisualBasicCastAsync("a As Integer", "CType(a, System.[Int32]REM note\n    )", "CType(a, Integer REM note\n    )");

    [Fact, WorkItem("https://github.com/dotnet/roslyn/issues/86956")]
    public Task ReduceAsync_VisualBasicKeepsConcatenationAssignmentSeparateWhenRemovingArgumentList()
        => TestVisualBasicSimplificationAsync(statement => $"""
            Class Test
                Property P As String
                Sub M(b As String)
                    {statement}
                End Sub
            End Class
            """, "P()&= CStr(b)", "P &= b");

    [Theory, WorkItem("https://github.com/dotnet/roslyn/issues/86956")]
    [InlineData("2 + CInt(a * Not b) + 1", "2 + (a * Not b) + 1")]
    [InlineData("CDbl(a ^ -b) ^ c", "(a ^ -b) ^ c")]
    public Task ReduceAsync_VisualBasicKeepsFollowingOperatorOutOfUnaryOperand(string expression, string expected)
        => TestVisualBasicCastAsync("a As Integer, b As Integer, c As Integer", expression, expected);

    [Fact, WorkItem("https://github.com/dotnet/roslyn/issues/86956")]
    public Task ReduceAsync_VisualBasicPreservesGroupingOfLateBoundOperators()
        => TestVisualBasicCastAsync("a As Object, b As Object, c As Object", "a And CObj(b And c)", "a And (b And c)");

    [Theory, WorkItem("https://github.com/dotnet/roslyn/issues/86956")]
    [InlineData("a As Decimal, b As Decimal, c As Decimal", "a * CDec(b * c)", "a * (b * c)")]
    [InlineData("a As Double?, b As Double?, c As Double?", "a * CType(b * c, Double?)", "a * (b * c)")]
    public Task ReduceAsync_VisualBasicPreservesProductGroupingWithoutIntegerOverflowChecks(string parameters, string expression, string expected)
        => TestVisualBasicCastAsync(parameters, expression, expected, checkOverflow: false);

    [Fact, WorkItem("https://github.com/dotnet/roslyn/issues/86956")]
    public Task ReduceAsync_VisualBasicRegroupsNullableIntegerProductWithoutOverflowChecks()
        => TestVisualBasicCastAsync("a As Integer?, b As Integer?, c As Integer?", "a * CType(b * c, Integer?)", "a * b * c", checkOverflow: false);

    [Fact, WorkItem("https://github.com/dotnet/roslyn/issues/86956")]
    public Task ReduceAsync_VisualBasicKeepsFollowingOperatorOutOfLambdaBody()
        => TestVisualBasicCastAsync("", "CBool(Nothing Is Function() False) OrElse True", "(Nothing Is Function() False) OrElse True");

    [Theory, WorkItem("https://github.com/dotnet/roslyn/issues/86956")]
    [InlineData("CInt(Await From n In xs Select n)", "(Await From n In xs Select n)")]
    [InlineData("CInt(1 + Await From n In xs Select n)", "(1 + Await From n In xs Select n)")]
    public Task ReduceAsync_VisualBasicKeepsFollowingArgumentOutOfQuery(string expression, string expected)
        => TestVisualBasicSimplificationAsync(value => $"""
            Imports System.Collections.Generic
            Imports System.Linq
            Imports System.Runtime.CompilerServices
            Imports System.Threading.Tasks
            Module Test
                <Extension>
                Function GetAwaiter(values As IEnumerable(Of Integer)) As TaskAwaiter(Of Integer)
                    Return Task.FromResult(values.Sum).GetAwaiter
                End Function
                Async Function M(xs As Integer()) As Task(Of Integer)
                    Return System.Math.Max({value}, 4)
                End Function
            End Module
            """, expression, expected, NetCoreApp.References);

    [Fact, WorkItem("https://github.com/dotnet/roslyn/issues/86956")]
    public Task ReduceAsync_VisualBasicPreservesJoinKeys()
        => TestVisualBasicSimplificationAsync(value => $"""
            Imports System.Linq
            Class Test
                Function M(xs As Integer(), ys As Integer()) As Object
                    Return From p In xs Join q In ys On {value} Select p
                End Function
            End Class
            """, "CBool(p > 0) Equals CBool(q > 0)", "(p > 0) Equals (q > 0)", NetCoreApp.References);

    [Fact, WorkItem("https://github.com/dotnet/roslyn/issues/86956")]
    public Task ReduceAsync_VisualBasicPreservesAwaitOperand()
        => TestVisualBasicSimplificationAsync(value => $"""
            Imports System.Threading.Tasks
            Class Test
                Public Shared Operator +(x As Test, y As Test) As Task(Of Integer)
                    Return Task.FromResult(42)
                End Operator
                Async Function M(x As Test, y As Test) As Task(Of Integer)
                    Return Await {value}
                End Function
            End Class
            """, "DirectCast(x + y, Task(Of Integer))", "(x + y)", NetCoreApp.References);

    [Fact, WorkItem("https://github.com/dotnet/roslyn/issues/86956")]
    public Task ReduceAsync_VisualBasicPreservesXmlAxisReceiver()
        => TestVisualBasicSimplificationAsync(value => $"""
            Imports System.Xml.Linq
            Class Test
                Public Shared Operator -(x As Test, y As Test) As XElement
                    Return New XElement("x")
                End Operator
                Function M(x As Test, y As Test) As String
                    Return {value}.@id
                End Function
            End Class
            """, "DirectCast(x - y, XElement)", "(x - y)", NetCoreApp.References);

    [Fact, WorkItem("https://github.com/dotnet/roslyn/issues/86956")]
    public Task ReduceAsync_VisualBasicPreservesImplicitLineContinuationAfterDot()
        => TestVisualBasicSimplificationAsync(value => $"""
            Class Test
                Property P As Integer
                Function M() As Integer
                    Return {value}
                End Function
            End Class
            """, "CInt(Me.\n            P)", "Me.\n            P");

    [Fact, WorkItem("https://github.com/dotnet/roslyn/issues/86956")]
    public Task ReduceAsync_VisualBasicPreventsCopyBackToXmlAttribute()
        => TestVisualBasicSimplificationAsync(value => $"""
            Imports System.Xml.Linq
            Class Test
                Sub Change(ByRef s As String)
                    s = "changed"
                End Sub
                Sub M(xml As XElement)
                    Change({value})
                End Sub
            End Class
            """, "CStr(xml.@key)", "(xml.@key)", NetCoreApp.References);

    [Fact, WorkItem("https://github.com/dotnet/roslyn/issues/86956")]
    public Task ReduceAsync_VisualBasicPreventsCopyBackFromCollectionInitializer()
        => TestVisualBasicSimplificationAsync(value => $$"""
            Option Strict Off
            Imports System.Collections.Generic
            Class Bag
                Inherits List(Of Object)
                Public Shadows Sub Add(ByRef i As Integer)
                    i += 1
                End Sub
                Public Shadows Sub Add(ByRef s As String)
                    s &= "!"
                End Sub
                Public Shadows Sub Add(ByRef i As Integer, j As Integer)
                    i += j
                End Sub
                Function M(a As Integer, b As Object) As Bag
                    Return New Bag From { {{value}} }
                End Function
            End Class
            """, "CInt(a), CObj(b), {CInt(a), CInt(a)}", "(a), (b), {(a), a}");

    [Fact, WorkItem("https://github.com/dotnet/roslyn/issues/86956")]
    public Task ReduceAsync_VisualBasicPreventsCopyBackWhenRaisingEvent()
        => TestVisualBasicSimplificationAsync(value => $"""
            Class Test
                Event E(ByRef i As Integer)
                Sub M(a As Integer)
                    RaiseEvent E({value})
                End Sub
            End Class
            """, "CInt(a)", "(a)");

    [Theory, WorkItem("https://github.com/dotnet/roslyn/issues/86956")]
    [InlineData("Bump(CInt(a))", "Bump((a))")]
    [InlineData("Bump(I:=CInt(a))", "Bump(I:=(a))")]
    [InlineData("Bump(CInt(x(0)))", "Bump((x(0)))")]
    [InlineData(
        "Bump(CInt(System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(x)))",
        "Bump((System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(x)))")]
    public Task ReduceAsync_VisualBasicPreventsCopyBackToByRefArgument(string statement, string expected)
        => TestByRefCallAsync(statement, expected);

    [Fact, WorkItem("https://github.com/dotnet/roslyn/issues/86956")]
    public Task ReduceAsync_VisualBasicPreventsCopyBackToExtensionReceiver()
        => TestByRefCallAsync("Call CInt(a).Bump()", "Call (a).Bump");

    [Fact, WorkItem("https://github.com/dotnet/roslyn/issues/86956")]
    public Task ReduceAsync_VisualBasicRemovesParenthesesAroundByValReturn()
        => TestByRefCallAsync("Bump(CInt(System.Math.Abs(a)))", "Bump(System.Math.Abs(a))");

    private static Task TestByRefCallAsync(string statement, string expected)
        => TestVisualBasicSimplificationAsync(value => $"""
            Imports System.Runtime.CompilerServices
            Module Extensions
                <Extension>
                Sub Bump(ByRef i As Integer)
                    i += 1
                End Sub
                Sub M(a As Integer, x As Integer())
                    {value}
                End Sub
            End Module
            """, statement, expected, NetCoreApp.References);

    [Fact, WorkItem("https://github.com/dotnet/roslyn/issues/86956")]
    public Task ReduceAsync_VisualBasicPreventsCopyBackWhenRemovingCastFromLateBoundArgument()
        => TestVisualBasicSimplificationAsync(argument => $"""
            Option Strict Off
            Public Class Test
                Public Shared Function M(target As Object, a As Integer) As Integer
                    target.Bump({argument})
                    Return a
                End Function
            End Class
            """, "CInt(a)", "(a)");

    private static string GetVisualBasicCastSource(string parameters, string value) => $"""
        Option Strict Off
        Public Class Test
            Public Shared Function M({parameters}) As Object
                Return {value}
            End Function
        End Class
        """;

    private static Task TestVisualBasicCastAsync(
        string parameters, string expression, string expected, bool checkOverflow = true)
        => TestVisualBasicSimplificationAsync(
            VB.SyntaxFactory.ParseCompilationUnit(GetVisualBasicCastSource(parameters, expression)),
            GetVisualBasicCastSource(parameters, expected), checkOverflow: checkOverflow);

    private static Task TestVisualBasicSimplificationAsync(
        Func<string, string> getSource, string expression, string expected, IEnumerable<MetadataReference>? references = null)
        => TestVisualBasicSimplificationAsync(VB.SyntaxFactory.ParseCompilationUnit(getSource(expression)), getSource(expected), references);

    private static async Task TestVisualBasicSimplificationAsync(
        SyntaxNode root, string expected, IEnumerable<MetadataReference>? references = null, bool checkOverflow = true)
    {
        using var workspace = new AdhocWorkspace();
        var project = workspace.AddProject("VB", LanguageNames.VisualBasic)
            .AddMetadataReferences(references ?? [NetFramework.mscorlib, NetFramework.MicrosoftVisualBasic]);
        project = project.WithCompilationOptions(project.CompilationOptions!.WithOverflowChecks(checkOverflow));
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
