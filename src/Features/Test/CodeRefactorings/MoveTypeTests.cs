// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeRefactorings.MoveType;
using Microsoft.CodeAnalysis.Shared.Extensions;
using Microsoft.CodeAnalysis.Test.Utilities;
using Roslyn.Test.Utilities;
using Xunit;

namespace Microsoft.CodeAnalysis.UnitTests.CodeRefactorings;

[UseExportProvider]
public sealed class MoveTypeTests
{
    [Theory]
    [InlineData(LanguageNames.CSharp, "class C { [|int i; string s;|] }")]
    [InlineData(LanguageNames.VisualBasic, "Class C\n[|Dim i As Integer\nDim s As String|]\nEnd Class")]
    public async Task NotOfferedOnSelectedFields(string language, string markup)
    {
        var actions = await GetRefactoringsAsync(language, markup);

        Assert.Empty(actions);
    }

    [Theory]
    [InlineData(LanguageNames.CSharp, "class C { int [|i; string s|]; }")]
    [InlineData(LanguageNames.VisualBasic, "Class C\nDim [|i As Integer\nDim s|] As String\nEnd Class")]
    public async Task NotOfferedOnPartiallySelectedFields(string language, string markup)
    {
        var actions = await GetRefactoringsAsync(language, markup);

        Assert.Empty(actions);
    }

    [Theory]
    [InlineData(LanguageNames.CSharp, "class C { [|int P { get; set; } string Q { get; set; }|] }")]
    [InlineData(LanguageNames.VisualBasic, "Class C\n[|Property P As Integer\nProperty Q As String|]\nEnd Class")]
    public async Task NotOfferedOnSelectedProperties(string language, string markup)
    {
        var actions = await GetRefactoringsAsync(language, markup);

        Assert.Empty(actions);
    }

    [Theory]
    [InlineData(LanguageNames.CSharp, "class C { [|void M() { } void N() { }|] }")]
    [InlineData(LanguageNames.VisualBasic, "Class C\n[|Sub M()\nEnd Sub\nSub N()\nEnd Sub|]\nEnd Class")]
    public async Task NotOfferedOnSelectedMethods(string language, string markup)
    {
        var actions = await GetRefactoringsAsync(language, markup);

        Assert.Empty(actions);
    }

    [Fact]
    public async Task NotOfferedOnSelectedNestedTypes()
    {
        var actions = await GetRefactoringsAsync(LanguageNames.CSharp,
            """
            class C { [|class A { } class B { }|] }
            """);

        Assert.Empty(actions);
    }

    [Theory]
    [InlineData(LanguageNames.CSharp, "[|class C|] { int i; string s; }")]
    [InlineData(LanguageNames.VisualBasic, "[|Class C|]\nDim i As Integer\nDim s As String\nEnd Class")]
    public async Task OfferedOnSelectedTypeHeader(string language, string markup)
    {
        var actions = await GetRefactoringsAsync(language, markup);

        Assert.NotEmpty(actions);
    }

    [Theory]
    [InlineData(LanguageNames.CSharp, "[|[System.Obsolete] class C|] { int i; string s; }")]
    [InlineData(LanguageNames.VisualBasic, "[|<System.Obsolete> Class C|]\nDim i As Integer\nDim s As String\nEnd Class")]
    public async Task OfferedOnSelectedAttributesAndHeader(string language, string markup)
    {
        var actions = await GetRefactoringsAsync(language, markup);

        Assert.NotEmpty(actions);
    }

    [Fact]
    public async Task OfferedOnEntireSelectedType()
    {
        var actions = await GetRefactoringsAsync(LanguageNames.CSharp,
            """
            [|class C { int i; string s; }|]
            """);

        Assert.NotEmpty(actions);
    }

    [Fact]
    public async Task OfferedOnEntireSelectedNestedType()
    {
        var actions = await GetRefactoringsAsync(LanguageNames.CSharp,
            """
            class Outer { [|class C { int i; string s; }|] }
            """);

        Assert.NotEmpty(actions);
    }

    private static async Task<ImmutableArray<CodeAction>> GetRefactoringsAsync(string language, string markup)
    {
        using var workspace = language == LanguageNames.CSharp
            ? TestWorkspace.CreateCSharp(markup)
            : TestWorkspace.CreateVisualBasic(markup);
        var document = workspace.CurrentSolution.Projects.Single().Documents.Single();
        var span = workspace.Documents.Single().SelectedSpans.Single();
        var service = document.GetRequiredLanguageService<IMoveTypeService>();

        return await service.GetRefactoringAsync(document, span, CancellationToken.None);
    }
}
