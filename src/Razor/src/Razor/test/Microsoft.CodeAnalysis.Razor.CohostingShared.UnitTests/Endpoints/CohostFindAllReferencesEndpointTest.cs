// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Razor;
using Microsoft.AspNetCore.Razor.Language;
using Microsoft.AspNetCore.Razor.Test.Common;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.LanguageServer;
using Microsoft.CodeAnalysis.Razor;
using Microsoft.CodeAnalysis.Razor.Utilities;
using Microsoft.CodeAnalysis.Text;
using Roslyn.Text.Adornments;
using Xunit;

namespace Microsoft.VisualStudio.Razor.LanguageClient.Cohost;

public class CohostFindAllReferencesEndpointTest(ITestOutputHelper testOutputHelper) : CohostEndpointTestBase(testOutputHelper)
{
    [Fact]
    public Task FindCSharpMember()
        => VerifyFindAllReferencesAsync("""
            @{
                string M()
                {
                    return [|MyName|];
                }
            }

            <p>@[|MyName|]</p>

            @code {
                private const string [|$$MyName|] = "David";
            }
            """);

    [Fact, WorkItem("https://github.com/dotnet/roslyn/issues/84352")]
    public Task FindCSharpMember_AtDirective_NoLeadingWhitespace()
        => VerifyFindAllReferencesAsync("""
            @if ([|MyName|] == "test")
            {
                <p>yes</p>
            }

            @code {
                private const string [|$$MyName|] = "David";
            }
            """);

    [Fact, WorkItem("https://github.com/dotnet/roslyn/issues/84352")]
    public Task FindCSharpMember_AtDirective_WithLeadingWhitespace()
        => VerifyFindAllReferencesAsync("""
                @if ([|MyName|] == "test")
                {
                    <p>yes</p>
                }

            @code {
                private const string [|$$MyName|] = "David";
            }
            """);

    [Fact, WorkItem("https://github.com/dotnet/roslyn/issues/84352")]
    public Task FindCSharpMember_ExplicitStatementBlock_WholeCSharpLine()
        => VerifyFindAllReferencesAsync("""
            @{
                var x = [|MyName|];
            }

            @code {
                private const string [|$$MyName|] = "David";
            }
            """);

    [Fact]
    public Task FindCSharpMember_Legacy()
        => VerifyFindAllReferencesAsync("""
            @{
                string M()
                {
                    return [|MyName|];
                }
            }

            <p>@[|MyName|]</p>

            @functions {
                private const string [|$$MyName|] = "David";
            }
            """, RazorFileKind.Legacy);

    [Fact]
    public Task FindCSharpMember_EventHandlerAttribute()
        => VerifyFindAllReferencesAsync("""
            <button class="btn btn-primary" @onclick="[|IncrementCount|]">Click me</button>

            @code {
                private void [|Increment$$Count|]()
                {
                }
            }
            """);

    [Fact]
    public async Task ComponentAttribute_DeclaredInCodeBehind()
    {
        TestCode input = """
            <p>@[|My$$Property|]</p>
            """;

        // lang=c#-test
        TestCode codeBehind = """
            using Microsoft.AspNetCore.Components;

            namespace SomeProject;

            public partial class File1
            {
                [Parameter] public string? [|MyProperty|] { get; set; }
            }
            """;

        TestCode myPage = """
            <File1 [|MyProperty|]="123" />
            """;

        await VerifyFindAllReferencesAsync(input,
            (FilePath("File1.razor.cs"), codeBehind),
            (FilePath("MyPage.razor"), myPage));
    }

    [Fact]
    public async Task ComponentAttribute()
    {
        TestCode input = """
            <SurveyPrompt [|Ti$$tle|]="InputValue" />
            """;

        TestCode surveyPrompt = """
            @namespace SomeProject

            <div></div>

            @code
            {
                [Parameter]
                public string [|Title|] { get; set; }
            }
            """;

        await VerifyFindAllReferencesAsync(input,
            (FilePath("SurveyPrompt.razor"), surveyPrompt));
    }

    [Fact]
    public async Task GenericComponentTypeArgument()
    {
        // Each component parameter generates another C# reference to the same type argument.
        TestCode input = """
            @typeparam [|TItem|]

            <GenericComponent TItem="[|$$TItem|]" Value="default" Title="First" />
            <GenericComponent TItem="[|TItem|]" Value="default" Title="Second" />
            """;

        TestCode component = """
            @typeparam TItem

            @code
            {
                [Parameter] public TItem Value { get; set; }
                [Parameter] public string Title { get; set; }
            }
            """;

        await VerifyFindAllReferencesAsync(input,
            (FilePath("GenericComponent.razor"), component));
    }

    [Fact]
    public async Task OtherCSharpFile()
    {
        TestCode input = """
            @code
            {
                public void M()
                {
                    var x = new OtherClass();
                    x.[|D$$ate|].ToString();
                }
            }
            """;

        TestCode otherClass = """
            using System;

            namespace SomeProject;

            public class OtherClass
            {
                public DateTime [|Date|] => DateTime.Now;
            }
            """;

        await VerifyFindAllReferencesAsync(input,
            (FilePath("OtherClass.cs"), otherClass));
    }

    [Fact]
    public async Task OtherCSharpFile_Legacy()
    {
        TestCode input = """
            @using SomeProject

            @functions
            {
                public void M()
                {
                    var x = new OtherClass();
                    x.[|D$$ate|].ToString();
                }
            }
            """;

        TestCode otherClass = """
            using System;

            namespace SomeProject;

            public class OtherClass
            {
                public DateTime [|Date|] => DateTime.Now;
            }
            """;

        await VerifyFindAllReferencesAsync(input, RazorFileKind.Legacy,
            (FilePath("OtherClass.cs"), otherClass));
    }

    [Fact]
    public async Task Component_DefinedInCSharp()
    {
        TestCode input = """
            <[|Surv$$eyPrompt|] Title="InputValue" />
            """;

        // lang=c#-test
        TestCode surveyPrompt = """
            using Microsoft.AspNetCore.Components;
            using Microsoft.AspNetCore.Components.Rendering;

            namespace SomeProject;

            public class [|SurveyPrompt|] : ComponentBase
            {
                [Parameter]
                public string Title { get; set; } = "Hello";

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    builder.OpenElement(0, "div");
                    builder.AddContent(1, Title + " from a C#-defined component!");
                    builder.CloseElement();
                }
            }
            """;

        await VerifyFindAllReferencesAsync(input,
            (FilePath("SurveyPrompt.cs"), surveyPrompt));
    }

    [Fact]
    public async Task ComponentEndTag_DefinedInCSharp()
    {
        TestCode input = """
            <[|SurveyPrompt|] Title="InputValue"></Surv$$eyPrompt>
            """;

        // lang=c#-test
        TestCode surveyPrompt = """
            using Microsoft.AspNetCore.Components;
            using Microsoft.AspNetCore.Components.Rendering;

            namespace SomeProject;

            public class [|SurveyPrompt|] : ComponentBase
            {
                [Parameter]
                public string Title { get; set; } = "Hello";

                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
                    builder.OpenElement(0, "div");
                    builder.AddContent(1, Title + " from a C#-defined component!");
                    builder.CloseElement();
                }
            }
            """;

        await VerifyFindAllReferencesAsync(input,
            (FilePath("SurveyPrompt.cs"), surveyPrompt));
    }

    [Fact]
    public async Task Component_FromRazor()
    {
        TestCode input = """
            <[|Sur$$veyPrompt|] Title="InputValue" />

            @nameof([|SurveyPrompt|])
            """;

        TestCode surveyPrompt = """
            [||]<div>
            </div>
            """;

        await VerifyFindAllReferencesAsync(input,
            (FilePath("SurveyPrompt.razor"), surveyPrompt));
    }

    [Fact]
    public async Task Component_FromCSharp()
    {
        TestCode input = """
            <[|SurveyPrompt|] Title="InputValue" />

            @nameof([|Survey$$Prompt|])
            """;

        TestCode surveyPrompt = """
            [||]<div>
            </div>
            """;

        await VerifyFindAllReferencesAsync(input,
            (FilePath("SurveyPrompt.razor"), surveyPrompt));
    }

    [Fact]
    public async Task ComponentAttribute_CrossProject()
    {
        // Note: This test doesn't simulate syncing solutions to the remote workspace, so strictly speaking is running in the "wrong" MEF composition
        // but thats not an important aspect of this scenario.

        var someProjectId = ProjectId.CreateNewId();
        var surveyPromptId = DocumentId.CreateNewId(someProjectId);
        TestCode surveyPrompt = """
            @namespace SomeProject

            <div></div>

            @code
            {
                [Parameter]
                public string [|Title|] { get; set; }
            }
            """;

        var anotherProjectId = ProjectId.CreateNewId();
        var componentId = DocumentId.CreateNewId(anotherProjectId);
        TestCode component = """
            @using SomeProject

            <File1 [|Ti$$tle|]="InputValue" />
            """;

        var solution = LocalWorkspace.CurrentSolution;
        var project1 = AddProjectAndRazorDocument(solution, TestProjectData.SomeProject.FilePath, someProjectId, surveyPromptId, TestProjectData.SomeProjectComponentFile1.FilePath, surveyPrompt.Text).Project;
        var project2 = AddProjectAndRazorDocument(project1.Solution, TestProjectData.AnotherProject.FilePath, anotherProjectId, componentId, TestProjectData.AnotherProjectComponentFile2.FilePath, component.Text).Project;
        project2 = project2.AddProjectReference(new ProjectReference(project1.Id));
        project1 = project2.Solution.GetRequiredProject(project1.Id);

        var surveyPromptDocument = project1.GetAdditionalDocument(surveyPromptId);
        Assert.NotNull(surveyPromptDocument);
        var componentDocument = project2.GetAdditionalDocument(componentId);
        Assert.NotNull(componentDocument);

        var position = (await componentDocument.GetTextAsync(DisposalToken)).GetPosition(component.Position);
        var result = await GetFindAllReferencesResultsAsync(componentDocument, position);

        Assert.Collection(result,
            t =>
            {
                var location = GetLocation(t);
                Assert.Equal(surveyPromptDocument.GetURI(), location.DocumentUri);
                var text = SourceText.From(surveyPrompt.Text);
                var range = text.GetRange(surveyPrompt.Spans[0]);
                Assert.Equal(range, location.Range);
            },
            t =>
            {
                var location = GetLocation(t);
                Assert.Equal(componentDocument.GetURI(), location.DocumentUri);
                var text = SourceText.From(component.Text);
                var range = text.GetRange(component.Spans[0]);
                Assert.Equal(range, location.Range);
            });
    }

    private async Task VerifyFindAllReferencesAsync(TestCode input, params (string fileName, TestCode testCode)[] additionalFiles)
        => await VerifyFindAllReferencesAsync(input, fileKind: null, additionalFiles);

    private async Task VerifyFindAllReferencesAsync(TestCode input, RazorFileKind? fileKind, params (string fileName, TestCode testCode)[] additionalFiles)
    {
        var document = CreateProjectAndRazorDocument(input.Text, fileKind, additionalFiles: [.. additionalFiles.Select(f => (f.fileName, f.testCode.Text))]);
        var inputText = await document.GetTextAsync(DisposalToken);
        var position = inputText.GetPosition(input.Position);
        var results = await GetFindAllReferencesResultsAsync(document, position);

        var totalSpans = input.Spans.Length + additionalFiles.Sum(f => f.testCode.TryGetNamedSpans("", out var spans) ? spans.Length : 0);
        Assert.Equal(totalSpans, results.Length);

        var razorDocumentUri = document.GetURI();

        foreach (var result in results)
        {
            if (result.TryGetFirst(out var referenceItem))
            {
                if (referenceItem.DisplayPath is not null)
                {
                    Assert.False(referenceItem.DisplayPath.EndsWith(".g.cs"));
                }

                if (referenceItem.DocumentName is not null)
                {
                    Assert.False(referenceItem.DocumentName.EndsWith(".g.cs"));
                }
            }
        }

        foreach (var result in results)
        {
            var location = GetLocation(result);
            string matchedText;
            if (razorDocumentUri.Equals(location.DocumentUri))
            {
                matchedText = inputText.Lines[location.Range.Start.Line].ToString();
                Assert.Single(input.Spans, s => inputText.GetRange(s).Equals(location.Range));
            }
            else
            {
                var (fileName, testCode) = Assert.Single(additionalFiles, f => FilePathNormalizingComparer.Instance.Equals(f.fileName, location.DocumentUri.GetRequiredSystemUri().AbsolutePath));
                var text = SourceText.From(testCode.Text);
                matchedText = text.Lines[location.Range.Start.Line].ToString();
                Assert.Single(testCode.Spans, s => text.GetRange(s).Equals(location.Range));
            }

            if (result.TryGetFirst(out var referenceItem))
            {
                Assert.Equal(matchedText.Trim(), GetText(referenceItem));
            }
        }
    }

    private async Task<SumType<VSInternalReferenceItem, LspLocation>[]> GetFindAllReferencesResultsAsync(TextDocument document, Position position)
    {
        var endpoint = new CohostFindAllReferencesEndpoint(IncompatibleProjectService, RemoteServiceInvoker);

        var results = await endpoint.GetTestAccessor().HandleRequestAsync(document, position, DisposalToken);

        Contract.ThrowIfNull(results);
        return results;
    }

    private static string GetText(VSInternalReferenceItem referenceItem)
    {
        if (referenceItem.Text is ClassifiedTextElement classifiedText)
        {
            return string.Join("", classifiedText.Runs.Select(s => s.Text));
        }

        return referenceItem.Text.AssumeNotNull().ToString()!;
    }

    private static LspLocation GetLocation(SumType<VSInternalReferenceItem, LspLocation> r)
    {
        return r.TryGetFirst(out var refItem)
            ? refItem.Location ?? Assumed.Unreachable<LspLocation>()
            : r.Second;
    }
}
