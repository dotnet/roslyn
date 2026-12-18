// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Razor;
using Microsoft.AspNetCore.Razor.Language;
using Microsoft.AspNetCore.Razor.PooledObjects;
using Microsoft.AspNetCore.Razor.Test.Common;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.LanguageServer;
using Microsoft.CodeAnalysis.Razor.Completion;
using Microsoft.CodeAnalysis.Razor.Protocol;
using Microsoft.CodeAnalysis.Razor.Settings;
using Microsoft.CodeAnalysis.Razor.Telemetry;
using Microsoft.CodeAnalysis.Razor.Workspaces.Resources;
using Microsoft.CodeAnalysis.Remote.Razor.Completion;
using Microsoft.CodeAnalysis.Text;
using Roslyn.Test.Utilities;
using Roslyn.Text.Adornments;
using Xunit;
using WorkItemAttribute = Roslyn.Test.Utilities.WorkItemAttribute;
using RoslynConditionalFact = Roslyn.Test.Utilities.ConditionalFactAttribute;

#if !VSCODE
using Microsoft.VisualStudio.ProjectSystem;
using Microsoft.VisualStudio.Razor.Snippets;
#endif

namespace Microsoft.VisualStudio.Razor.LanguageClient.Cohost;

public partial class CohostDocumentCompletionEndpointTest(ITestOutputHelper testOutputHelper) : CohostEndpointTestBase(testOutputHelper)
{
    [Fact]
    public async Task NotWhenAutoShowCompletionIsOff()
    {
        var settings = ClientSettingsManager.GetClientSettings();
        ClientSettingsManager.Update(settings.ClientCompletionSettings with { AutoShowCompletion = false });

        await VerifyCompletionListAsync(
            input: """
                This is a Razor document.

                @$$

                The end.
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Typing,
                TriggerCharacter = "@",
                TriggerKind = CompletionTriggerKind.TriggerCharacter
            },
            expectedItemLabels: null);
    }

    [Fact]
    [WorkItem("https://github.com/dotnet/razor/issues/13074")]
    public async Task NotWhenAtSignFollowsDollarInEmmetAbbreviation()
    {
        await VerifyCompletionListAsync(
            input: """
                <div>
                    ul>li.item$@$$
                </div>
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Typing,
                TriggerCharacter = "@",
                TriggerKind = CompletionTriggerKind.TriggerCharacter
            },
            expectedItemLabels: null);
    }

    [Fact]
    [WorkItem("https://github.com/dotnet/razor/issues/13074")]
    public async Task ExplicitInvocationAtDollarAtStillShowsCompletion()
    {
        await VerifyCompletionListAsync(
            input: """
                <div>
                    ul>li.item$@$$
                </div>
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Explicit,
                TriggerKind = CompletionTriggerKind.Invoked
            },
            expectedItemLabels: ["char", "DateTime", "Exception"]);
    }

    [Fact]
    [WorkItem("https://github.com/dotnet/razor/issues/13074")]
    public async Task DollarAtInNonEmmetContextStillShowsCompletion()
    {
        await VerifyCompletionListAsync(
            input: """
                <div>
                    Your cost is $@$$
                </div>
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Typing,
                TriggerCharacter = "@",
                TriggerKind = CompletionTriggerKind.TriggerCharacter
            },
            expectedItemLabels: ["char", "DateTime", "Exception"]);
    }

    [Fact]
    public async Task CSharpInEmptyExplicitStatement()
    {
        await VerifyCompletionListAsync(
            input: """
                This is a Razor document.

                @{
                    $$
                }

                The end.
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Explicit,
                TriggerKind = CompletionTriggerKind.Invoked
            },
            expectedItemLabels: ["var", "char", "DateTime", "Exception"]);
    }

    [Theory, CombinatorialData]
    [WorkItem("https://github.com/dotnet/roslyn/issues/85414")]
    public async Task DocumentationDirective_Keyword(bool isComponent)
    {
        var result = await VerifyCompletionListAsync(
            input: "@$$",
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Typing,
                TriggerCharacter = "@",
                TriggerKind = CompletionTriggerKind.TriggerCharacter
            },
            expectedItemLabels: ["documentation"],
            itemToResolve: "documentation",
            expected: "@documentation",
            expectedResolvedItemDescription: "Specify XML documentation for the generated class.",
            fileKind: isComponent ? RazorFileKind.Component : RazorFileKind.Legacy,
            projectConfigure: static builder => builder.RazorLanguageVersion = RazorLanguageVersion.Version_12_0);

        Assert.NotNull(result);
        var item = Assert.Single(result.Items, item => item.Label == "documentation");
        Assert.Equal(CompletionItemKind.Keyword, item.Kind);
    }

    [Theory, CombinatorialData]
    [WorkItem("https://github.com/dotnet/roslyn/issues/85414")]
    public async Task DocumentationDirective_PartialKeyword(bool isComponent)
    {
        await VerifyCompletionListAsync(
            input: "@doc$$",
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Explicit,
                TriggerKind = CompletionTriggerKind.Invoked
            },
            expectedItemLabels: ["documentation"],
            fileKind: isComponent ? RazorFileKind.Component : RazorFileKind.Legacy,
            projectConfigure: static builder => builder.RazorLanguageVersion = RazorLanguageVersion.Version_12_0);
    }

    [Theory, CombinatorialData]
    [WorkItem("https://github.com/dotnet/roslyn/issues/85414")]
    public async Task DocumentationDirective_SummarySnippet(bool isComponent)
    {
        var result = await VerifyCompletionListAsync(
            input: """
                <p>Before</p>
                @$$
                <p>After</p>
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Typing,
                TriggerCharacter = "@",
                TriggerKind = CompletionTriggerKind.TriggerCharacter
            },
            expectedItemLabels: ["documentation", $"documentation {SR.Directive} ..."],
            itemToResolve: $"documentation {SR.Directive} ...",
            expected: """
                <p>Before</p>
                @documentation {
                    <summary>
                        $0
                    </summary>
                }
                <p>After</p>
                """,
            expectedResolvedItemDescription: $$"""
                @documentation {
                    <summary>
                        ...
                    </summary>
                }
                {{SR.DirectiveSnippetDescription}}
                """,
            fileKind: isComponent ? RazorFileKind.Component : RazorFileKind.Legacy,
            projectConfigure: static builder => builder.RazorLanguageVersion = RazorLanguageVersion.Version_12_0);

        Assert.NotNull(result);
        var item = Assert.Single(result.Items, item => item.Label == $"documentation {SR.Directive} ...");
        Assert.Equal(CompletionItemKind.Snippet, item.Kind);
        Assert.Equal(InsertTextFormat.Snippet, item.InsertTextFormat);
    }

    [Theory, CombinatorialData]
    [WorkItem("https://github.com/dotnet/roslyn/issues/85414")]
    public async Task DocumentationDirective_NotOfferedBeforeRazor12(bool isComponent)
    {
        await VerifyCompletionListAsync(
            input: "@$$",
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Typing,
                TriggerCharacter = "@",
                TriggerKind = CompletionTriggerKind.TriggerCharacter
            },
            expectedItemLabels: ["using"],
            unexpectedItemLabels: ["documentation", $"documentation {SR.Directive} ..."],
            fileKind: isComponent ? RazorFileKind.Component : RazorFileKind.Legacy,
            projectConfigure: static builder => builder.RazorLanguageVersion = RazorLanguageVersion.Version_11_0);
    }

    [Theory, CombinatorialData]
    [WorkItem("https://github.com/dotnet/roslyn/issues/85414")]
    public async Task DocumentationDirective_XmlElements(bool isComponent)
    {
        await VerifyCompletionListAsync(
            input: """
                @documentation {
                    <$$
                }
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Typing,
                TriggerCharacter = "<",
                TriggerKind = CompletionTriggerKind.TriggerCharacter
            },
            expectedItemLabels: ["summary", "remarks", "example"],
            unexpectedItemLabels: ["div", "string", "DateTime"],
            fileKind: isComponent ? RazorFileKind.Component : RazorFileKind.Legacy);
    }

    [Theory, CombinatorialData]
    [WorkItem("https://github.com/dotnet/roslyn/issues/85414")]
    public async Task DocumentationDirective_NestedXmlElements(bool isComponent)
    {
        await VerifyCompletionListAsync(
            input: """
                @documentation {
                    <summary>
                    <$$
                    </summary>
                }
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Typing,
                TriggerCharacter = "<",
                TriggerKind = CompletionTriggerKind.TriggerCharacter
            },
            expectedItemLabels: ["see", "seealso", "c", "code", "para"],
            unexpectedItemLabels: ["div", "string", "DateTime"],
            fileKind: isComponent ? RazorFileKind.Component : RazorFileKind.Legacy);
    }

    [Theory, CombinatorialData]
    [WorkItem("https://github.com/dotnet/roslyn/issues/85414")]
    public async Task DocumentationDirective_XmlElementCompletionEdit(bool isComponent)
    {
        await VerifyCompletionListAsync(
            input: """
                <p>Before</p>
                @documentation {
                    <su$$
                }
                <p>After</p>
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Explicit,
                TriggerKind = CompletionTriggerKind.Invoked
            },
            expectedItemLabels: ["summary"],
            itemToResolve: "summary",
            expected: """
                <p>Before</p>
                @documentation {
                    <summary
                }
                <p>After</p>
                """,
            expectedResolvedItemDescription: "",
            fileKind: isComponent ? RazorFileKind.Component : RazorFileKind.Legacy);
    }

    [Theory, CombinatorialData]
    [WorkItem("https://github.com/dotnet/roslyn/issues/85414")]
    public async Task DocumentationDirective_CrefTypeCompletion(bool isComponent)
    {
        await VerifyCompletionListAsync(
            input: """
                <p>Before</p>
                @documentation {
                    <summary>See <see cref="$$"/>.</summary>
                }
                <p>After</p>
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Explicit,
                TriggerKind = CompletionTriggerKind.Invoked
            },
            expectedItemLabels: ["DocumentationTarget"],
            unexpectedItemLabels: ["summary", "div"],
            itemToResolve: "DocumentationTarget",
            expected: """
                <p>Before</p>
                @documentation {
                    <summary>See <see cref="DocumentationTarget"/>.</summary>
                }
                <p>After</p>
                """,
            expectedResolvedItemDescription: "class DocumentationTarget",
            fileKind: isComponent ? RazorFileKind.Component : RazorFileKind.Legacy,
            additionalFiles:
            [
                ("DocumentationTarget.cs", """
                    public class DocumentationTarget
                    {
                    }
                    """)
            ]);
    }

    [Theory, CombinatorialData]
    [WorkItem("https://github.com/dotnet/roslyn/issues/85414")]
    public async Task DocumentationDirective_CrefMemberCompletion(bool isComponent)
    {
        await VerifyCompletionListAsync(
            input: """
                <p>Before</p>
                @documentation {
                    <summary>See <see cref="DocumentationTarget.$$"/>.</summary>
                }
                <p>After</p>
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Typing,
                TriggerCharacter = ".",
                TriggerKind = CompletionTriggerKind.TriggerCharacter
            },
            expectedItemLabels: ["Value"],
            unexpectedItemLabels: ["summary", "div"],
            itemToResolve: "Value",
            expected: """
                <p>Before</p>
                @documentation {
                    <summary>See <see cref="DocumentationTarget.Value"/>.</summary>
                }
                <p>After</p>
                """,
            expectedResolvedItemDescription: "int DocumentationTarget.Value { get; }",
            fileKind: isComponent ? RazorFileKind.Component : RazorFileKind.Legacy,
            additionalFiles:
            [
                ("DocumentationTarget.cs", """
                    public class DocumentationTarget
                    {
                        public int Value => 42;
                    }
                    """)
            ]);
    }

    [Fact]
    public async Task CSharpClassesAtTransition()
    {
        await VerifyCompletionListAsync(
            input: """
                This is a Razor document.

                <div>@$$</div>

                The end.
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Typing,
                TriggerCharacter = "@",
                TriggerKind = CompletionTriggerKind.TriggerCharacter
            },
            expectedItemLabels: ["char", "DateTime", "Exception"],
            itemToResolve: "DateTime",
            expectedResolvedItemDescription: "readonly struct System.DateTime",
            expected: """
                This is a Razor document.

                <div>@DateTime</div>

                The end.
                """);
    }

    [Fact]
    public async Task ImplicitExpression_SuggestionModeIsCleared()
    {
        // In implicit expressions, the generated C# wraps the expression in __builder.AddContent(seq, expr).
        // AddContent has a RenderFragment (delegate) overload that causes Roslyn to set SuggestionMode.
        // We clear it because lambdas are not a practical completion scenario at the top level of implicit expressions.
        var result = await VerifyCompletionListAsync(
            input: """
                This is a Razor document.

                <div>@h$$</div>

                The end.
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Typing,
                TriggerKind = CompletionTriggerKind.Invoked
            },
            expectedItemLabels: ["HashSet<>"]);

        Assert.NotNull(result);
        Assert.False(result.SuggestionMode);
    }

    [Fact]
    public async Task ImplicitExpression_InsideParens_SuggestionModeIsPreserved()
    {
        // Inside parentheses of a method that takes a delegate parameter, SuggestionMode should be
        // preserved because the user may legitimately be starting a lambda expression.
        var result = await VerifyCompletionListAsync(
            input: """
                @using System.Linq

                <div>@items.Where($$)</div>

                @code {
                    List<string> items = new();
                }
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Typing,
                TriggerKind = CompletionTriggerKind.Invoked
            },
            expectedItemLabels: ["items"]);

        Assert.NotNull(result);
        Assert.True(result.SuggestionMode);
    }

    [Fact]
    public async Task CSharpClassesBeforeTag()
    {
        await VerifyCompletionListAsync(
            input: """
                @page
                @model IndexModel
                @{
                    ViewData["Title"] = "Home page";
                }
                @da$$
                <div class="text-center">
                    <h1 class="display-4">Welcome</h1>
                    <p>Learn about <a href="https://learn.microsoft.com/aspnet/core">building Web apps with ASP.NET Core</a>.</p>
                </div>
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Typing,
                TriggerCharacter = "@",
                TriggerKind = CompletionTriggerKind.TriggerCharacter
            },
            expectedItemLabels: ["char", "DateTime", "Exception"],
            itemToResolve: "DateTime",
            expectedResolvedItemDescription: "readonly struct System.DateTime",
            expected: """
                @page
                @model IndexModel
                @{
                    ViewData["Title"] = "Home page";
                }
                @DateTime
                <div class="text-center">
                    <h1 class="display-4">Welcome</h1>
                    <p>Learn about <a href="https://learn.microsoft.com/aspnet/core">building Web apps with ASP.NET Core</a>.</p>
                </div>
                """,
            fileKind: RazorFileKind.Legacy);
    }

    [Fact]
    public async Task CSharpClassMembersAtProvisionalCompletion()
    {
        await VerifyCompletionListAsync(
            input: """
                This is a Razor document.

                <div>@DateTime.$$</div>

                The end.
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Typing,
                TriggerCharacter = ".",
                TriggerKind = CompletionTriggerKind.TriggerCharacter
            },
            expectedItemLabels: ["DaysInMonth", "IsLeapYear", "Now"],
            itemToResolve: "Now",
            expectedResolvedItemDescription: "DateTime DateTime.Now { get; }",
            expected: """
            This is a Razor document.
            
            <div>@DateTime.Now</div>
            
            The end.
            """);
    }

    [Fact]
    public async Task CSharpClassMembersInExplicitStatement()
    {
        await VerifyCompletionListAsync(
            input: """
                This is a Razor document.

                @{
                    DateTime.$$
                }

                The end.
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Typing,
                TriggerCharacter = ".",
                TriggerKind = CompletionTriggerKind.TriggerCharacter
            },
            expectedItemLabels: ["DaysInMonth", "IsLeapYear", "Now"],
            itemToResolve: "Now",
            expectedResolvedItemDescription: "DateTime DateTime.Now { get; }",
            expected: """
                This is a Razor document.
            
                @{
                    DateTime.Now
                }
            
                The end.
                """);
    }

    [Fact]
    public async Task CSharpClassMembersInExplicitStatement_Legacy()
    {
        await VerifyCompletionListAsync(
            input: """
                @page

                @{
                    DateTime.$$
                }

                <div></div>
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Typing,
                TriggerCharacter = ".",
                TriggerKind = CompletionTriggerKind.TriggerCharacter
            },
            expectedItemLabels: ["DaysInMonth", "IsLeapYear", "Now"],
            itemToResolve: "Now",
            expectedResolvedItemDescription: "DateTime DateTime.Now { get; }",
            expected: """
                @page
            
                @{
                    DateTime.Now
                }
            
                <div></div>
                """,
            fileKind: RazorFileKind.Legacy);
    }

    [Fact]
    [WorkItem("https://github.com/dotnet/razor/issues/8442")]
    public async Task CSharpClassMembersInComponentParameterWithoutLeadingAt()
    {
        await VerifyCompletionListAsync(
            input: """
                This is a Razor document.

                <EditForm Model="DateTime.$$"></EditForm>

                The end.
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Typing,
                TriggerCharacter = ".",
                TriggerKind = CompletionTriggerKind.TriggerCharacter
            },
            expectedItemLabels: ["DaysInMonth", "IsLeapYear", "Now"],
            itemToResolve: "Now",
            expectedResolvedItemDescription: "DateTime DateTime.Now { get; }",
            expected: """
                This is a Razor document.
            
                <EditForm Model="DateTime.Now"></EditForm>
            
                The end.
                """);
    }

    [Fact]
    [WorkItem("https://github.com/dotnet/razor/issues/8442")]
    public async Task CSharpClassMembersInComponentParameterWithLeadingAt()
    {
        await VerifyCompletionListAsync(
            input: """
                This is a Razor document.

                <EditForm Model="@DateTime.$$"></EditForm>

                The end.
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Typing,
                TriggerCharacter = ".",
                TriggerKind = CompletionTriggerKind.TriggerCharacter
            },
            expectedItemLabels: ["DaysInMonth", "IsLeapYear", "Now"],
            itemToResolve: "Now",
            expectedResolvedItemDescription: "DateTime DateTime.Now { get; }",
            expected: """
                This is a Razor document.
            
                <EditForm Model="@DateTime.Now"></EditForm>
            
                The end.
                """);
    }

    [Fact]
    [WorkItem("https://github.com/dotnet/razor/issues/8442")]
    public async Task CSharpClassMembersInComponentParameterWithLeadingAt_Incomplete()
    {
        await VerifyCompletionListAsync(
            input: """
                This is a Razor document.

                <EditForm Model="@DateTime.$$

                The end.
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Typing,
                TriggerCharacter = ".",
                TriggerKind = CompletionTriggerKind.TriggerCharacter
            },
            expectedItemLabels: ["DaysInMonth", "IsLeapYear", "Now"]);
    }

    [Fact]
    public async Task CSharpClassesInCodeBlock()
    {
        await VerifyCompletionListAsync(
            input: """
                This is a Razor document.

                <div></div>

                @code{ $$ }

                The end.
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Explicit,
                TriggerCharacter = null,
                TriggerKind = CompletionTriggerKind.Invoked
            },
            expectedItemLabels: ["char", "DateTime", "Exception"]);
    }

    [Fact]
    public async Task CSharpClassMembersInCodeBlock()
    {
        await VerifyCompletionListAsync(
            input: """
                This is a Razor document.

                <div></div>

                @code{
                    void foo()
                    {
                        DateTime.$$
                    }
                }

                The end.
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Typing,
                TriggerCharacter = ".",
                TriggerKind = CompletionTriggerKind.TriggerCharacter
            },
            expectedItemLabels: ["DaysInMonth", "IsLeapYear", "Now"]);
    }

    [RoslynConditionalFact(typeof(IsEnglishLocal))]
    public async Task CSharpOverrideMethods()
    {
        await VerifyCompletionListAsync(
            input: """
                This is a Razor document.

                <div></div>

                @code {
                    public override $$
                }

                The end.
                """,
            expected: """
                @using System.Threading.Tasks
                This is a Razor document.
            
                <div></div>
            
                @code {
                    public override Task SetParametersAsync(ParameterView parameters)
                    {
                        return base.SetParametersAsync(parameters);
                    }
                }
            
                The end.
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Explicit,
                TriggerCharacter = null,
                TriggerKind = CompletionTriggerKind.Invoked
            },
            expectedItemLabels: ["Equals(object? obj)", "GetHashCode()", "SetParametersAsync(ParameterView parameters)", "ToString()"],
            itemToResolve: "SetParametersAsync(ParameterView parameters)",
            expectedResolvedItemDescription: "(awaitable) Task ComponentBase.SetParametersAsync(ParameterView parameters)");
    }

    [RoslynConditionalFact(typeof(IsEnglishLocal))]
    public async Task CSharpOverrideMethods_UsesCSharpFormattingOptions()
    {
        await VerifyCompletionListAsync(
            input: """
                This is a Razor document.

                <div></div>

                @code {
                    public override $$
                }

                The end.
                """,
            expected: """
                @using System.Threading.Tasks
                This is a Razor document.

                <div></div>

                @code {
                    public override Task SetParametersAsync(ParameterView parameters)
                    {
                    return base.SetParametersAsync(parameters);
                    }
                }

                The end.
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Explicit,
                TriggerCharacter = null,
                TriggerKind = CompletionTriggerKind.Invoked
            },
            expectedItemLabels: ["Equals(object? obj)", "GetHashCode()", "SetParametersAsync(ParameterView parameters)", "ToString()"],
            itemToResolve: "SetParametersAsync(ParameterView parameters)",
            expectedResolvedItemDescription: "(awaitable) Task ComponentBase.SetParametersAsync(ParameterView parameters)",
            additionalFiles:
            [
                (".editorconfig", """
                    root = true

                    [*.razor]
                    csharp_indent_block_contents = false
                    """)
            ]);
    }

    [RoslynConditionalFact(typeof(IsEnglishLocal))]
    [WorkItem("https://github.com/dotnet/razor/issues/5607")]
    public async Task CSharpOverrideMethods_UsesEditorConfig_Razor()
    {
        await VerifyCompletionListAsync(
            input: """
                @inherits TestBase
                @code {
                    public override $$
                }
                """,
            expected: """
                @inherits TestBase
                @code {
                    public override void M()
                    {
                    base.M();
                    }
                }
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Explicit,
                TriggerCharacter = null,
                TriggerKind = CompletionTriggerKind.Invoked
            },
            expectedItemLabels: ["M()"],
            itemToResolve: "M()",
            expectedResolvedItemDescription: "void TestBase.M()",
            additionalFiles:
            [
                ("TestBase.cs", """
                    using Microsoft.AspNetCore.Components;

                    public abstract class TestBase : ComponentBase
                    {
                        public virtual void M()
                        {
                        }
                    }
                    """),
                (".editorconfig", """
                    root = true

                    [*.razor]
                    csharp_indent_block_contents = false
                    """)
            ]);
    }

    [RoslynConditionalFact(typeof(IsEnglishLocal))]
    [WorkItem("https://github.com/dotnet/razor/issues/5607")]
    public async Task CSharpOverrideMethods_UsesEditorConfig_Cshtml()
    {
        await VerifyCompletionListAsync(
            input: """
                @inherits TestBase
                @functions {
                    public override $$
                }
                """,
            expected: """
                @inherits TestBase
                @functions {
                    public override void M()
                    {
                    base.M();
                    }
                }
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Explicit,
                TriggerCharacter = null,
                TriggerKind = CompletionTriggerKind.Invoked
            },
            expectedItemLabels: ["M()"],
            itemToResolve: "M()",
            expectedResolvedItemDescription: "void TestBase.M()",
            fileKind: RazorFileKind.Legacy,
            additionalFiles:
            [
                ("TestBase.cs", """
                    public abstract class TestBase : Microsoft.AspNetCore.Mvc.Razor.RazorPage<dynamic>
                    {
                        public virtual void M()
                        {
                        }
                    }
                    """),
                (".editorconfig", """
                    root = true

                    [*.cshtml]
                    csharp_indent_block_contents = false
                    """)
            ]);
    }

    // Tests MarkupTransitionCompletionItemProvider
    [Fact]
    public async Task CSharpMarkupTransitionAndTagHelpersInCodeBlock()
    {
        await VerifyCompletionListAsync(
            input: """
                This is a Razor document.

                <div></div>

                @code{
                    void foo()
                    {
                        <$$
                    }
                }

                The end.
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Typing,
                TriggerCharacter = "<",
                TriggerKind = CompletionTriggerKind.TriggerCharacter
            },
#if VSCODE
            htmlItemLabels: ["div"],
#endif
            expectedItemLabels: ["text", "EditForm", "InputDate", "div"]);
    }

    [Fact]
    public async Task RazorDirectives()
    {
        var expectedDirectiveLabels = new string[]
            {
                "attribute", "implements", "inherits", "inject", "layout", "namespace", "page",
                "preservewhitespace", "typeparam", "using"
            };
        var expectedDirectiveSnippetLabels = expectedDirectiveLabels.Select(label => $"{label} {SR.Directive} ...");
        var expectedCSharpLabels = new string[] { "char", "DateTime", "Exception" };
        var expectedLabels = expectedDirectiveLabels
            .Concat(expectedDirectiveSnippetLabels)
            .Concat(expectedCSharpLabels)
            .ToArray();

        await VerifyCompletionListAsync(
            input: """
                @$$
                This is a Razor document.

                <div></div>

                @code{
                    void foo()
                    {

                    }
                }

                The end.
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Typing,
                TriggerCharacter = "@",
                TriggerKind = CompletionTriggerKind.TriggerCharacter
            },
            expectedItemLabels: expectedLabels,
            itemToResolve: "page",
            expected: """
                @page
                This is a Razor document.

                <div></div>

                @code{
                    void foo()
                    {

                    }
                }

                The end.
                """,
            expectedResolvedItemDescription: "Mark the page as a routable component.");
    }

    [Fact]
    public async Task ElementNameTagHelpersCompletion()
    {
        await VerifyCompletionListAsync(
            input: """
                This is a Razor document.

                <$$

                The end.
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Typing,
                TriggerCharacter = "<",
                TriggerKind = CompletionTriggerKind.TriggerCharacter
            },
            expectedItemLabels: ["LayoutView", "EditForm", "ValidationMessage", "div"],
#if VSCODE
            htmlItemLabels: ["div"],
#endif
            itemToResolve: "EditForm",
            expectedResolvedItemDescription: "Microsoft.AspNetCore.Components.Forms.EditForm");
    }

    [Fact]
    public async Task HtmlElementNamesAndTagHelpersCompletion()
    {
        await VerifyCompletionListAsync(
            input: """
                This is a Razor document.

                <$$

                The end.
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Typing,
                TriggerCharacter = "<",
                TriggerKind = CompletionTriggerKind.TriggerCharacter
            },
#if VSCODE
            htmlItemLabels: ["div", "h1"],
#endif
            expectedItemLabels: ["div", "h1", "LayoutView", "EditForm", "ValidationMessage"]);
    }

    [Fact]
    public async Task OutputElementHintTagHelper_ShownWhenHintElementIsPresent()
    {
        // A tag helper with [OutputElementHint("strong")] should appear in completions
        // when HTML completions include "strong".
        await VerifyCompletionListAsync(
            input: """
                @addTagHelper *, SomeProject
                <$$
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Typing,
                TriggerCharacter = "<",
                TriggerKind = CompletionTriggerKind.TriggerCharacter
            },
            expectedItemLabels: ["my-bold", "strong"],
#if VSCODE
            htmlItemLabels: ["strong"],
#endif
            fileKind: RazorFileKind.Legacy,
            additionalFiles: [("TestTagHelper.cs", """
                using Microsoft.AspNetCore.Razor.TagHelpers;

                namespace SomeProject
                {
                    [OutputElementHint("strong")]
                    [HtmlTargetElement("my-bold")]
                    public class BoldTagHelper : TagHelper
                    {
                        public override void Process(TagHelperContext context, TagHelperOutput output)
                        {
                            output.TagName = "strong";
                        }
                    }
                }
                """)]);
    }

    [Fact]
    public async Task OutputElementHintTagHelper_NotShownWhenHintElementNotValidInContext()
    {
        // A tag helper with [OutputElementHint("strong")] should NOT appear in completions
        // inside <select> because "strong" is only valid in flow/phrasing content contexts,
        // not inside <select> which only allows <option> and <optgroup>.
        await VerifyCompletionListAsync(
            input: """
                @addTagHelper *, SomeProject
                <select>
                <$$
                </select>
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Typing,
                TriggerCharacter = "<",
                TriggerKind = CompletionTriggerKind.TriggerCharacter
            },
            expectedItemLabels: ["option"],
            unexpectedItemLabels: ["my-bold"],
            fileKind: RazorFileKind.Legacy,
            additionalFiles: [("TestTagHelper.cs", """
                using Microsoft.AspNetCore.Razor.TagHelpers;

                namespace SomeProject
                {
                    [OutputElementHint("strong")]
                    [HtmlTargetElement("my-bold")]
                    public class BoldTagHelper : TagHelper
                    {
                        public override void Process(TagHelperContext context, TagHelperOutput output)
                        {
                            output.TagName = "strong";
                        }
                    }
                }
                """)]);
    }

    [Fact]
    [WorkItem("https://github.com/dotnet/razor/issues/11512")]
    public async Task ParentTagConstraint_AttributeCompletedWhenParentMatches()
    {
        // A tag helper with ParentTag constraint should have its attributes shown in completion
        // when the element is inside the correct parent.
        await VerifyCompletionListAsync(
            input: """
                @addTagHelper *, SomeProject
                <container><header $$></header></container>
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Explicit,
                TriggerKind = CompletionTriggerKind.Invoked
            },
            expectedItemLabels: ["priority"],
            fileKind: RazorFileKind.Legacy,
            additionalFiles: [("TestTagHelper.cs", """
                using Microsoft.AspNetCore.Razor.TagHelpers;

                namespace SomeProject
                {
                    [HtmlTargetElement("container")]
                    public class ContainerTagHelper : TagHelper
                    {
                        public override void Process(TagHelperContext context, TagHelperOutput output)
                        {
                        }
                    }

                    [HtmlTargetElement("header", ParentTag = "container")]
                    public class HeaderTagHelper : TagHelper
                    {
                        public string Priority { get; set; }

                        public override void Process(TagHelperContext context, TagHelperOutput output)
                        {
                        }
                    }
                }
                """)]);
    }

    [Fact]
    [WorkItem("https://github.com/dotnet/razor/issues/11512")]
    public async Task ParentTagConstraint_AttributeNotCompletedWhenParentDoesNotMatch()
    {
        // A tag helper with ParentTag constraint should NOT have its attributes shown
        // when the element is inside the wrong parent.
        await VerifyCompletionListAsync(
            input: """
                @addTagHelper *, SomeProject
                <div><header $$></header></div>
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Explicit,
                TriggerKind = CompletionTriggerKind.Invoked
            },
            unexpectedItemLabels: ["priority"],
            expectedItemLabels: ["style"],
#if VSCODE
            htmlItemLabels: ["style"],
#endif
            fileKind: RazorFileKind.Legacy,
            additionalFiles: [("TestTagHelper.cs", """
                using Microsoft.AspNetCore.Razor.TagHelpers;

                namespace SomeProject
                {
                    [HtmlTargetElement("container")]
                    public class ContainerTagHelper : TagHelper
                    {
                        public override void Process(TagHelperContext context, TagHelperOutput output)
                        {
                        }
                    }

                    [HtmlTargetElement("header", ParentTag = "container")]
                    public class HeaderTagHelper : TagHelper
                    {
                        public string Priority { get; set; }

                        public override void Process(TagHelperContext context, TagHelperOutput output)
                        {
                        }
                    }
                }
                """)]);
    }

#if !VSCODE
    [Fact]
    public async Task HtmlCompletionFailure_LocalProviderStillSucceeds()
    {
        // When the HTML language server fails to respond (e.g., not yet initialized on first document open),
        // the local HTML completion provider still returns results from the compiled schema, so the user
        // gets HTML completions without waiting for WebTools initialization.
        var input = new TestCode("""
            This is a Razor document.

            <$$

            The end.
            """);

        var document = CreateProjectAndRazorDocument(input.Text);
        var sourceText = await document.GetTextAsync(DisposalToken);

        // Use a TestHtmlRequestInvoker that returns null (simulating HTML server not ready)
        var requestInvoker = new TestHtmlRequestInvoker((Methods.TextDocumentCompletionName, (object?)null));

        var snippetCompletionItemProvider = new SnippetCompletionItemProvider(new SnippetCache());

        var completionListCache = new CompletionListCache();
        var endpoint = new CohostDocumentCompletionEndpoint(
            IncompatibleProjectService,
            RemoteServiceInvoker,
            ClientSettingsManager,
            ClientCapabilitiesService,
            snippetCompletionItemProvider,
            requestInvoker,
            completionListCache,
            NoOpTelemetryReporter.Instance,
            LoggerFactory);

        var request = new RazorVSInternalCompletionParams()
        {
            TextDocument = new TextDocumentIdentifier()
            {
                DocumentUri = document.GetURI()
            },
            Position = sourceText.GetPosition(input.Position),
            Context = new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Typing,
                TriggerCharacter = "<",
                TriggerKind = CompletionTriggerKind.TriggerCharacter
            }
        };

        var result = await endpoint.GetTestAccessor().HandleRequestAsync(request, document, DisposalToken);

        Assert.NotNull(result);
        Assert.False(result.IsIncomplete);
        // Local schema-based completions provide standard HTML elements even without WebTools
        Assert.Contains(result.Items, item => item.Label == "div");
        Assert.Contains(result.Items, item => item.Label == "span");
    }
#endif

    [Fact]
    public async Task ElementCompletion_HtmlDelegationBehavior()
    {
        await VerifyCompletionListAsync(
            input: """
                This is a Razor document.

                <$$

                The end.
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Typing,
                TriggerCharacter = "<",
                TriggerKind = CompletionTriggerKind.TriggerCharacter
            },
#if VSCODE
            // VS Code always delegates to HTML LSP
            expectedItemLabels: ["html-from-lsp"],
            htmlItemLabels: ["html-from-lsp"]);
#else
            // VS handles locally — no delegation occurs
            expectedItemLabels: ["div", "span", "a", "p"],
            unexpectedItemLabels: ["html-should-not-delegate"],
            htmlItemLabels: ["html-should-not-delegate"]);
#endif
    }

    [Fact]
    public async Task AttributeCompletion_HtmlDelegationBehavior()
    {
        await VerifyCompletionListAsync(
            input: """
                This is a Razor document.

                <div $$></div>

                The end.
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Explicit,
                TriggerKind = CompletionTriggerKind.Invoked
            },
#if VSCODE
            expectedItemLabels: ["html-from-lsp"],
            htmlItemLabels: ["html-from-lsp"]);
#else
            expectedItemLabels: ["id", "class", "style"],
            unexpectedItemLabels: ["html-should-not-delegate"],
            htmlItemLabels: ["html-should-not-delegate"]);
#endif
    }

    [Fact]
    public async Task AttributeValueCompletion_HtmlDelegationBehavior()
    {
        await VerifyCompletionListAsync(
            input: """
                This is a Razor document.

                <input type="t$$" />

                The end.
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Typing,
                TriggerKind = CompletionTriggerKind.Invoked
            },
#if VSCODE
            expectedItemLabels: ["html-from-lsp"],
            htmlItemLabels: ["html-from-lsp"]);
#else
            expectedItemLabels: ["text", "tel"],
            unexpectedItemLabels: ["html-should-not-delegate"],
            htmlItemLabels: ["html-should-not-delegate"]);
#endif
    }

#if !VSCODE // "/" is only a registered trigger character in VS, not VS Code
    [Fact]
    public async Task CloseTagCompletion_SkipsHtmlDelegation()
    {
        await VerifyCompletionListAsync(
            input: """
                This is a Razor document.

                <div></$$

                The end.
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Typing,
                TriggerCharacter = "/",
                TriggerKind = CompletionTriggerKind.TriggerCharacter
            },
            expectedItemLabels: ["/div>"],
            unexpectedItemLabels: ["html-should-not-delegate"],
            htmlItemLabels: ["html-should-not-delegate"]);
    }
#endif

    [Fact]
    public async Task EntityCompletion_HtmlDelegationBehavior()
    {
        await VerifyCompletionListAsync(
            input: """
                This is a Razor document.

                <div>&$$</div>

                The end.
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Typing,
                TriggerKind = CompletionTriggerKind.Invoked
            },
#if VSCODE
            expectedItemLabels: ["html-from-lsp"],
            htmlItemLabels: ["html-from-lsp"],
#else
            expectedItemLabels: ["&amp; (&)", "&lt; (<)", "&gt; (>)", "&nbsp; (\u00A0)"],
            unexpectedItemLabels: ["html-should-not-delegate"],
            htmlItemLabels: ["html-should-not-delegate"],
#endif
            snippetLabels: []);
    }

    [Fact]
    public async Task PlainTextContent_HtmlDelegationBehavior()
    {
        await VerifyCompletionListAsync(
            input: """
                This is a Razor document.

                <div>some text $$</div>

                The end.
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Explicit,
                TriggerKind = CompletionTriggerKind.Invoked
            },
#if VSCODE
            // VS Code always delegates to HTML LSP, even for plain text content
            expectedItemLabels: ["html-from-lsp"],
            htmlItemLabels: ["html-from-lsp"],
#else
            // VS handles locally — plain text returns empty, no delegation
            expectedItemLabels: [],
            unexpectedItemLabels: ["html-should-not-delegate"],
            htmlItemLabels: ["html-should-not-delegate"],
#endif
            snippetLabels: []);
    }

    [Fact]
    public async Task ScriptBlock_DelegatesToHtml()
    {
        // Inside <script> content, the local provider returns null, so the endpoint
        // must delegate to the external HTML provider.
        await VerifyCompletionListAsync(
            input: """
                This is a Razor document.

                <script>$$</script>

                The end.
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Explicit,
                TriggerKind = CompletionTriggerKind.Invoked
            },
            expectedItemLabels: ["js-completion"],
            htmlItemLabels: ["js-completion"],
            snippetLabels: []);
    }

    [Fact]
    public async Task StyleBlock_DelegatesToHtml()
    {
        // Inside <style> content, the local provider returns null, so the endpoint
        // must delegate to the external HTML provider.
        await VerifyCompletionListAsync(
            input: """
                This is a Razor document.

                <style>$$</style>

                The end.
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Explicit,
                TriggerKind = CompletionTriggerKind.Invoked
            },
            expectedItemLabels: ["css-completion"],
            htmlItemLabels: ["css-completion"],
            snippetLabels: []);
    }

    [Fact]
    public async Task ClassAttributeValue_DelegatesToHtml()
    {
        // The "class" attribute has HasExternalCompletion — CSS class names come from
        // the external HTML provider (WebTools), not the local schema.
        await VerifyCompletionListAsync(
            input: """
                This is a Razor document.

                <div class="$$"></div>

                The end.
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Explicit,
                TriggerKind = CompletionTriggerKind.Invoked
            },
            expectedItemLabels: ["my-css-class"],
            htmlItemLabels: ["my-css-class"]);
    }

    [Fact]
    public async Task Component_FullyQualified()
    {
        await VerifyCompletionListAsync(
            input: """
                This is a Razor document.

                <$$

                The end.
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Typing,
                TriggerCharacter = "<",
                TriggerKind = CompletionTriggerKind.TriggerCharacter
            },
            expectedItemLabels: ["EditForm", "SectionOutlet - @using Microsoft.AspNetCore.Components.Sections", "Microsoft.AspNetCore.Components.Sections.SectionOutlet"],
            itemToResolve: "Microsoft.AspNetCore.Components.Sections.SectionOutlet",
            expectedResolvedItemDescription: "Microsoft.AspNetCore.Components.Sections.SectionOutlet",
            expected: """
            This is a Razor document.
            
            <Microsoft.AspNetCore.Components.Sections.SectionOutlet
            
            The end.
            """);
    }

    [Fact]
    public async Task Completion_WithUsing()
    {
        await VerifyCompletionListAsync(
            input: """
                This is a Razor document.

                <$$

                The end.
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Typing,
                TriggerCharacter = "<",
                TriggerKind = CompletionTriggerKind.TriggerCharacter
            },
            expectedItemLabels: ["EditForm", "SectionOutlet - @using Microsoft.AspNetCore.Components.Sections", "Microsoft.AspNetCore.Components.Sections.SectionOutlet"],
            itemToResolve: "SectionOutlet - @using Microsoft.AspNetCore.Components.Sections",
            expectedResolvedItemDescription: "Microsoft.AspNetCore.Components.Sections.SectionOutlet",
            expected: """
            @using Microsoft.AspNetCore.Components.Sections
            This is a Razor document.
            
            <SectionOutlet
            
            The end.
            """);
    }

    [Fact]
    public async Task HtmlElementNamesAndTagHelpersCompletion_EndOfDocument()
    {
        await VerifyCompletionListAsync(
            input: """
                This is a Razor document.

                <$$
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Typing,
                TriggerCharacter = "<",
                TriggerKind = CompletionTriggerKind.TriggerCharacter
            },
            expectedItemLabels: ["div", "h1", "LayoutView", "EditForm", "ValidationMessage"],
#if VSCODE
            htmlItemLabels: ["div", "h1"],
#endif
            unexpectedItemLabels: ["snippet1", "snippet2"]);
    }

    [Fact]
    public async Task HtmlElementNamesCompletion_UsesRazorVSInternalCompletionParams()
    {
        await VerifyCompletionListParamsTypeAsync(
            input: """
                This is a Razor document.

                <$$1
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Typing,
                TriggerCharacter = "<",
                TriggerKind = CompletionTriggerKind.TriggerCharacter
            });
    }

    [Fact]
    public async Task HtmlElementDoNotCommitWithSpace()
    {
        await VerifyCompletionListAsync(
            input: """
                This is a Razor document.

                <$$

                The end.
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Typing,
                TriggerCharacter = "<",
                TriggerKind = CompletionTriggerKind.TriggerCharacter
            },
            expectedItemLabels: ["div", "h1", "LayoutView", "EditForm", "ValidationMessage"],
#if VSCODE
            htmlItemLabels: ["div", "h1"],
#endif
            commitElementsWithSpace: false);
    }

    // Tests HTML attributes and DirectiveAttributeTransitionCompletionItemProvider
    [Fact]
    public async Task HtmlAndDirectiveAttributeTransitionNamesCompletion()
    {
        await VerifyCompletionListAsync(
            input: """
                This is a Razor document.

                <div $$></div>

                The end.
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Explicit,
                TriggerCharacter = null,
                TriggerKind = CompletionTriggerKind.Invoked
            },
#if VSCODE
            htmlItemLabels: ["style", "dir"],
#endif
            expectedItemLabels: ["style", "dir", "@..."]);
    }

    [Fact]
    [WorkItem("https://github.com/dotnet/roslyn/issues/85320")]
    public async Task HtmlAttributeNamesCompletion_WithoutDirectiveAttributes()
    {
        // A miscellaneous file has no Blazor references to provide directive attributes.
        await VerifyCompletionListAsync(
            input: "<div $$></div>",
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Explicit,
                TriggerKind = CompletionTriggerKind.Invoked
            },
#if VSCODE
            htmlItemLabels: ["style", "dir"],
#endif
            expectedItemLabels: ["style", "dir"],
            unexpectedItemLabels: ["@..."],
            miscellaneousFile: true);
    }

    // Tests HTML attributes and DirectiveAttributeCompletionItemProvider
    [Fact]
    public async Task HtmlAndDirectiveAttributeNamesCompletion()
    {
        await VerifyCompletionListAsync(
            input: """
                This is a Razor document.

                <div @$$></div>

                The end.
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Typing,
                TriggerCharacter = "@",
                TriggerKind = CompletionTriggerKind.TriggerCharacter
            },
            expectedItemLabels: ["style", "dir", "@rendermode", "@bind-..."],
            itemToResolve: "@rendermode",
            expected: """
                This is a Razor document.

                <div @rendermode="$0"></div>

                The end.
                """,
#if VSCODE
            htmlItemLabels: ["style", "dir"],
            expectedResolvedItemDescription: """
                IComponentRenderMode RenderMode.RenderMode

                Specifies the render mode for a component.
                """);
#else
            expectedResolvedItemDescription: """
                IComponentRenderMode Microsoft.AspNetCore.Components.RenderMode.RenderMode
                Specifies the render mode for a component.
                """);
#endif
    }

    [Fact]
    [WorkItem("https://github.com/dotnet/roslyn/issues/86908")]
    public async Task HtmlAndDirectiveAttributeNamesCompletion_AutoInsertAttributeQuotesDisabled()
    {
        await VerifyCompletionListAsync(
            input: """
                This is a Razor document.

                <div @$$></div>

                The end.
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Typing,
                TriggerCharacter = "@",
                TriggerKind = CompletionTriggerKind.TriggerCharacter
            },
            expectedItemLabels: ["style", "dir", "@rendermode", "@bind-..."],
            itemToResolve: "@rendermode",
            expected: """
                This is a Razor document.

                <div @rendermode=$0></div>

                The end.
                """,
            autoInsertAttributeQuotes: false,
#if VSCODE
            htmlItemLabels: ["style", "dir"],
            expectedResolvedItemDescription: """
                IComponentRenderMode RenderMode.RenderMode

                Specifies the render mode for a component.
                """);
#else
            expectedResolvedItemDescription: """
                IComponentRenderMode Microsoft.AspNetCore.Components.RenderMode.RenderMode
                Specifies the render mode for a component.
                """);
#endif
    }

    // The @bind docs have <code> blocks in their summary, so this checks they're formatted rather than shown as raw XML
    [Fact]
    [WorkItem("https://github.com/dotnet/roslyn/issues/85487")]
    public async Task DirectiveAttributeCompletion_FormatsDocumentation()
    {
        await VerifyCompletionListAsync(
            input: """
                This is a Razor document.

                <div @$$></div>

                The end.
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Typing,
                TriggerCharacter = "@",
                TriggerKind = CompletionTriggerKind.TriggerCharacter
            },
            expectedItemLabels: ["@bind-..."],
            itemToResolve: "@bind-...",
            expected: """
                This is a Razor document.

                <div @bind-></div>

                The end.
                """,
#if VSCODE
            htmlItemLabels: ["style", "dir"],
            expectedResolvedItemDescription: """
                Dictionary<string, object> Bind.Bind

                Binds the provided expression to an attribute and a change event, based on the naming of the bind attribute. For example:

                @bind-value="..."

                and

                @bind-value:event="onchange"

                will assign the current value of the expression to the 'value' attribute, and assign a delegate that attempts to set the value to the 'onchange' attribute.
                """);
#else
            expectedResolvedItemDescription: """
                Dictionary<string, object> Microsoft.AspNetCore.Components.Bind.Bind
                Binds the provided expression to an attribute and a change event, based on the naming of the bind attribute. For example:

                @bind-value="..."

                and

                @bind-value:event="onchange"

                will assign the current value of the expression to the 'value' attribute, and assign a delegate that attempts to set the value to the 'onchange' attribute.
                """);
#endif
    }

    // Tests that directive attribute parameter positions only show bind modifiers, not HTML attributes
    [Fact]
    public async Task HtmlAndDirectiveAttributeParameterNamesCompletion()
    {
        await VerifyCompletionListAsync(
            input: """
                This is a Razor document.

                <input @bind:f$$></div>

                The end.
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Typing,
                TriggerCharacter = null,
                TriggerKind = CompletionTriggerKind.Invoked
            },
            expectedItemLabels: ["culture", "event", "format", "get", "set", "after"]);
    }

    // Tests that cursor at end of parameter name before equals still shows bind modifiers
    [Fact]
    public async Task HtmlAndDirectiveAttributeParameterNamesBeforeEqualsCompletion()
    {
        await VerifyCompletionListAsync(
            input: """
                This is a Razor document.

                <input @bind-Value:fo$$=""></div>

                The end.
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Typing,
                TriggerCharacter = null,
                TriggerKind = CompletionTriggerKind.Invoked
            },
            expectedItemLabels: ["culture", "event", "format", "get", "set", "after"],
            unexpectedItemLabels: ["dir", "lang", "@bind-Value"]);
    }

    // Tests that cursor immediately after colon (no parameter text yet) shows bind modifiers
    [Fact]
    public async Task HtmlAndDirectiveAttributeParameterNamesAfterColonCompletion()
    {
        await VerifyCompletionListAsync(
            input: """
                This is a Razor document.

                <input @bind-Value:$$></div>

                The end.
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Typing,
                TriggerCharacter = null,
                TriggerKind = CompletionTriggerKind.Invoked
            },
            expectedItemLabels: ["culture", "event", "format", "get", "set", "after"],
            unexpectedItemLabels: ["dir", "lang", "@bind-Value"]);
    }

    // Tests that committing a directive attribute parameter completion with an existing parameter
    // does not duplicate the parameter portion (e.g., @bind-:after="" -> @bind-Value:after="", not @bind-Value:after:after="")
    [Fact]
    public async Task DirectiveAttributeParameterCompletion_WithExistingParameter_HasTextEditReplacingFullSpan()
    {
        var result = await VerifyCompletionListAsync(
            input: """
                This is a Razor document.

                <input @bind-Value$$:after=""></div>

                The end.
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Typing,
                TriggerCharacter = null,
                TriggerKind = CompletionTriggerKind.Invoked
            },
            expectedItemLabels: ["@bind-value", "@bind-value:format"],
            unexpectedItemLabels: ["dir", "lang"]);

        Assert.NotNull(result);

        var item = Assert.Single(result.Items, i => i.Label == "@bind-value:format");

        // The list should have an EditRange that replaces the full "@bind-Value:after" span.
        // Since the TextEdit.NewText equals the Label ("@bind-value:format"), the optimizer
        // omits TextEditText (the client falls back to Label as the replacement text).
        Assert.True(result.ItemDefaults!.EditRange.HasValue, "Expected ItemDefaults.EditRange on the completion list to prevent duplication");
        Assert.Null(item.TextEditText);
        var textEditRange = Assert.IsType<LspRange>(result.ItemDefaults!.EditRange.Value.Value);

        // The range should cover "@bind-Value:after" (full attribute name including '@' through end of parameter name)
        Assert.Equal(textEditRange.Start.Line, textEditRange.End.Line);
        var replacedLength = textEditRange.End.Character - textEditRange.Start.Character;
        Assert.Equal("@bind-Value:after".Length, replacedLength);
    }

    [Fact]
    public async Task HtmlAndDirectiveAttributeEventParameterEmptyNoSuffixHtmlEventNamesCompletion()
    {
        await VerifyCompletionListAsync(
            input: """
                This is a Razor document.

                <input @bind="str" @bind:event="$$ />

                The end.

                @code {
                    private string? str;
                }
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Typing,
                TriggerCharacter = null,
                TriggerKind = CompletionTriggerKind.Invoked
            },
            expectedItemLabels: ["oninput", "onchange", "onblur"],
            commitElementsWithSpace: true);
    }

    [Fact]
    public async Task HtmlAndDirectiveAttributeEventParameterEmptyHtmlEventNamesCompletion()
    {
        await VerifyCompletionListAsync(
            input: """
                This is a Razor document.

                <input @bind="str" @bind:event="$$" />

                The end.

                @code {
                    private string? str;
                }
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Typing,
                TriggerCharacter = null,
                TriggerKind = CompletionTriggerKind.Invoked
            },
            expectedItemLabels: ["oninput", "onchange", "onblur"],
            commitElementsWithSpace: true);
    }

    [Fact]
    public async Task HtmlAndDirectiveAttributeEventParameterNonEmptyHtmlEventNamesCompletion()
    {
        await VerifyCompletionListAsync(
            input: """
                This is a Razor document.

                <input @bind="str" @bind:event="on$$" />

                The end.

                @code {
                    private string? str;
                }
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Typing,
                TriggerCharacter = null,
                TriggerKind = CompletionTriggerKind.Invoked
            },
            expectedItemLabels: ["oninput", "onchange", "onblur"],
            commitElementsWithSpace: true);
    }

    [Fact]
    public async Task HtmlAttributeNamesAndTagHelpersCompletion()
    {
        await VerifyCompletionListAsync(
            input: """
                This is a Razor document.

                <EditForm $$></EditForm>

                The end.
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Explicit,
                TriggerCharacter = null,
                TriggerKind = CompletionTriggerKind.Invoked
            },
            expectedItemLabels: ["style", "dir", "FormName", "OnValidSubmit", "@..."],
            itemToResolve: "FormName",
            expected: """
                This is a Razor document.

                <EditForm FormName="$0"></EditForm>

                The end.
                """,
#if VSCODE
            htmlItemLabels: ["style", "dir"],
            expectedResolvedItemDescription: "string EditForm.FormName");
#else
            expectedResolvedItemDescription: "string Microsoft.AspNetCore.Components.Forms.EditForm.FormName");
#endif
    }

    [Fact]
    [WorkItem("https://github.com/dotnet/roslyn/issues/85487")]
    public async Task ComponentAttributeCompletion_FormatsDocumentation()
    {
        // Request standard LSP documentation in both hosts so this checks the formatter, not VS's classified signature.
        UpdateClientLSPInitializationOptions(options =>
        {
            options.ClientCapabilities.SupportsVisualStudioExtensions = false;
            options.ClientCapabilities.TextDocument!.Completion!.CompletionItem!.DocumentationFormat = [MarkupKind.PlainText];
            return options;
        });

        await VerifyCompletionListAsync(
            input: """
                @using Test

                <DocComponent $$ />
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Explicit,
                TriggerKind = CompletionTriggerKind.Invoked
            },
            expectedItemLabels: ["Value"],
            htmlItemLabels: [],
            itemToResolve: "Value",
            expectedResolvedItemDescription: """
                int DocComponent.Value

                Use int for whole numbers.

                Values must be positive.
                """,
            expectedResolvedItemDocumentationKind: MarkupKind.PlainText,
            additionalFiles:
            [
                ("DocComponent.cs", """
                    using Microsoft.AspNetCore.Components;

                    namespace Test;

                    public class DocComponent : ComponentBase
                    {
                        /// <summary>
                        /// Use <see cref="System.Int32"/> for <c>whole numbers</c>.
                        /// <para>Values must be positive.</para>
                        /// </summary>
                        [Parameter]
                        public int Value { get; set; }
                    }
                    """)
            ]);
    }

    [Fact]
    [WorkItem("https://github.com/dotnet/roslyn/issues/85487")]
    public async Task ComponentAttributeCompletion_FormatsDocumentation_Markdown()
    {
        UpdateClientLSPInitializationOptions(options =>
        {
            options.ClientCapabilities.SupportsVisualStudioExtensions = false;
            options.ClientCapabilities.TextDocument!.Completion!.CompletionItem!.DocumentationFormat = [MarkupKind.Markdown];
            return options;
        });

        await VerifyCompletionListAsync(
            input: """
                @using Test

                <DocComponent $$ />
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Explicit,
                TriggerKind = CompletionTriggerKind.Invoked
            },
            expectedItemLabels: ["Value"],
            htmlItemLabels: [],
            itemToResolve: "Value",
            expectedResolvedItemDescription: """
                **int** DocComponent.**Value**

                Use&nbsp;int&nbsp;for&nbsp;`whole numbers`\.  
                  
                Values must be positive\.
                """,
            expectedResolvedItemDocumentationKind: MarkupKind.Markdown,
            additionalFiles:
            [
                ("DocComponent.cs", """
                    using Microsoft.AspNetCore.Components;

                    namespace Test;

                    public class DocComponent : ComponentBase
                    {
                        /// <summary>
                        /// Use <see cref="System.Int32"/> for <c>whole numbers</c>.
                        /// <para>Values must be positive.</para>
                        /// </summary>
                        [Parameter]
                        public int Value { get; set; }
                    }
                    """)
            ]);
    }

    [Fact]
    public async Task HtmlAttributeNamesAndTagHelpersCompletion_SelfClosing()
    {
        await VerifyCompletionListAsync(
            input: """
                This is a Razor document.

                <EditForm $$/>

                The end.
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Explicit,
                TriggerCharacter = null,
                TriggerKind = CompletionTriggerKind.Invoked
            },
            expectedItemLabels: ["style", "dir", "FormName", "OnValidSubmit", "@..."],
            itemToResolve: "FormName",
            expected: """
                This is a Razor document.

                <EditForm FormName="$0"/>

                The end.
                """,
#if VSCODE
            htmlItemLabels: ["style", "dir"],
            expectedResolvedItemDescription: "string EditForm.FormName");
#else
            expectedResolvedItemDescription: "string Microsoft.AspNetCore.Components.Forms.EditForm.FormName");
#endif
    }

    [Fact]
    public async Task HtmlAttributeNamesAndTagHelpersCompletion_EndOfDocument()
    {
        await VerifyCompletionListAsync(
            input: """
                This is a Razor document.

                <EditForm $$
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Explicit,
                TriggerCharacter = null,
                TriggerKind = CompletionTriggerKind.Invoked
            },
#if VSCODE
            htmlItemLabels: ["style", "dir"],
#endif
            expectedItemLabels: ["style", "dir", "FormName", "OnValidSubmit", "@..."]);
    }

    [Fact]
    [WorkItem("https://devdiv.visualstudio.com/DevDiv/_workitems/edit/3107449")]
    public async Task LegacyFormTagHelperAttribute_InsertsQuotedValue()
    {
        var result = await VerifyCompletionListAsync(
            input: """
                <div>
                    <form $$></form>
                </div>
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Typing,
                TriggerCharacter = " ",
                TriggerKind = CompletionTriggerKind.TriggerCharacter
            },
            expectedItemLabels: ["asp-action"],
            itemToResolve: "asp-action",
            expected: """
                <div>
                    <form asp-action="$0"></form>
                </div>
                """,
#if VSCODE
            htmlItemLabels: ["style"],
            expectedResolvedItemDescription: "string FormTagHelper.Action",
#else
            expectedResolvedItemDescription: "string Microsoft.AspNetCore.Mvc.TagHelpers.FormTagHelper.Action",
#endif
            fileKind: RazorFileKind.Legacy);

        Assert.NotNull(result);
        var item = Assert.Single(result.Items, item => item.Label == "asp-action");
        Assert.Equal(InsertTextFormat.Snippet, item.InsertTextFormat);
    }

    [Fact]
    public async Task TagHelperAttributes_NoAutoInsertQuotes_Completion()
    {
        await VerifyCompletionListAsync(
            input: """
                This is a Razor document.

                <EditForm $$></EditForm>

                The end.
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Explicit,
                TriggerCharacter = null,
                TriggerKind = CompletionTriggerKind.Invoked
            },
            expectedItemLabels: ["FormName", "OnValidSubmit", "@...", "style"],
#if VSCODE
            htmlItemLabels: ["style"],
#endif
            itemToResolve: "FormName",
#if VSCODE
            expectedResolvedItemDescription: "string EditForm.FormName",
#else
            expectedResolvedItemDescription: "string Microsoft.AspNetCore.Components.Forms.EditForm.FormName",
#endif
            expected: """
                This is a Razor document.

                <EditForm FormName=$0></EditForm>

                The end.
                """,
            autoInsertAttributeQuotes: false);
    }

#if VSCODE
    [Fact]
    public async Task TagHelperAttributes_NoCommitChars_VSCode()
    {
        var list = await VerifyCompletionListAsync(
            input: """
                This is a Razor document.

                <EditForm $$></EditForm>

                The end.
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Explicit,
                TriggerKind = CompletionTriggerKind.Invoked
            },
            expectedItemLabels: ["FormName", "OnValidSubmit", "@...", "style"],
            autoInsertAttributeQuotes: false,
            htmlItemLabels: ["style"]);

        Assert.NotNull(list);
        Assert.All(list.Items, item => Assert.DoesNotContain("=", item.CommitCharacters ?? []));
    }

    [Fact]
    public async Task CSharp_WithUsing()
    {
        // Roslyn won't send unimported types if SupportsVisualStudioExtensions is true

        await VerifyCompletionListAsync(
            input: """
                @{
                    void Foo()
                    {
                        String$$
                    }
                }
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Explicit,
                TriggerCharacter = null,
                TriggerKind = CompletionTriggerKind.Invoked
            },
            expectedItemLabels: ["char", "DateTime", "StringBuilder"],
            itemToResolve: "StringBuilder",
            expectedResolvedItemDescription: "class System.Text.StringBuilder",
            expected: """
                @using System.Text
                @{
                    void Foo()
                    {
                        StringBuilder
                    }
                }
                """,
            // Completion from unimported types is computed in the background
            retryTimeout: TimeSpan.FromSeconds(5));
    }
#endif

    [Fact]
    public async Task ComponentWithEditorRequiredAttributes()
    {
        await VerifyCompletionListAsync(
            input: """
                This is a Razor document.

                <$$

                The end.
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Typing,
                TriggerCharacter = "<",
                TriggerKind = CompletionTriggerKind.TriggerCharacter
            },
            expectedItemLabels: ["LayoutView", "EditForm", "ValidationMessage", "div", "Router", SR.FormatComponentCompletionWithRequiredAttributesLabel("Router")],
#if VSCODE
            htmlItemLabels: ["div"],
#endif
            itemToResolve: SR.FormatComponentCompletionWithRequiredAttributesLabel("Router"),
            expectedResolvedItemDescription: "Microsoft.AspNetCore.Components.Routing.Router",
            expected: $"""
                This is a Razor document.

                <Router AppAssembly="$1" Found="$2">$0</Router>

                The end.
                """);
    }

    [Fact]
    [WorkItem("https://github.com/dotnet/roslyn/issues/86908")]
    public async Task ComponentWithEditorRequiredAttributes_AutoInsertAttributeQuotesDisabled()
    {
        await VerifyCompletionListAsync(
            input: """
                This is a Razor document.

                <$$

                The end.
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Typing,
                TriggerCharacter = "<",
                TriggerKind = CompletionTriggerKind.TriggerCharacter
            },
            expectedItemLabels: ["LayoutView", "EditForm", "ValidationMessage", "div", "Router", SR.FormatComponentCompletionWithRequiredAttributesLabel("Router")],
#if VSCODE
            htmlItemLabels: ["div"],
#endif
            itemToResolve: SR.FormatComponentCompletionWithRequiredAttributesLabel("Router"),
            expectedResolvedItemDescription: "Microsoft.AspNetCore.Components.Routing.Router",
            expected: """
                This is a Razor document.

                <Router AppAssembly=$1 Found=$2>$0</Router>

                The end.
                """,
            autoInsertAttributeQuotes: false);
    }

    [Fact]
    [WorkItem("https://github.com/dotnet/razor/issues/9378")]
    public async Task BlazorDataEnhanceAttributeCompletion_OnFormElement()
    {
        await VerifyCompletionListAsync(
            input: """
                This is a Razor document.

                <form $$></form>

                The end.
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Explicit,
                TriggerCharacter = null,
                TriggerKind = CompletionTriggerKind.Invoked
            },
#if VSCODE
            htmlItemLabels: ["dir"],
#endif
            expectedItemLabels: ["data-enhance", "data-enhance-nav", "data-permanent", "dir", "@..."]);
    }

    [Fact]
    [WorkItem("https://github.com/dotnet/roslyn/issues/86908")]
    public async Task BlazorDataEnhanceAttributeCompletion_AutoInsertAttributeQuotesEnabled()
    {
        await VerifyCompletionListAsync(
            input: """
                This is a Razor document.

                <form $$></form>

                The end.
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Explicit,
                TriggerCharacter = null,
                TriggerKind = CompletionTriggerKind.Invoked
            },
#if VSCODE
            htmlItemLabels: ["dir"],
#endif
            expectedItemLabels: ["data-enhance"],
            itemToResolve: "data-enhance",
            expectedResolvedItemDescription: "Opts in to enhanced form handling for a form element.",
            expected: """
                This is a Razor document.

                <form data-enhance="$0"></form>

                The end.
                """);
    }

    [Fact]
    [WorkItem("https://github.com/dotnet/roslyn/issues/86908")]
    public async Task BlazorDataEnhanceAttributeCompletion_AutoInsertAttributeQuotesDisabled()
    {
        await VerifyCompletionListAsync(
            input: """
                This is a Razor document.

                <form $$></form>

                The end.
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Explicit,
                TriggerCharacter = null,
                TriggerKind = CompletionTriggerKind.Invoked
            },
#if VSCODE
            htmlItemLabels: ["dir"],
#endif
            expectedItemLabels: ["data-enhance"],
            itemToResolve: "data-enhance",
            expectedResolvedItemDescription: "Opts in to enhanced form handling for a form element.",
            expected: """
                This is a Razor document.

                <form data-enhance=$0></form>

                The end.
                """,
            autoInsertAttributeQuotes: false);
    }

    [Fact]
    [WorkItem("https://github.com/dotnet/razor/issues/9378")]
    public async Task BlazorDataEnhanceNavAttributeCompletion_OnAnyElement()
    {
        await VerifyCompletionListAsync(
            input: """
                This is a Razor document.

                <div $$></div>

                The end.
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Explicit,
                TriggerCharacter = null,
                TriggerKind = CompletionTriggerKind.Invoked
            },
            expectedItemLabels: ["data-enhance-nav", "data-permanent", "dir", "@..."],
#if VSCODE
            htmlItemLabels: ["dir"],
#endif
            unexpectedItemLabels: ["data-enhance"]);
    }

    [Fact]
    [WorkItem("https://github.com/dotnet/razor/issues/9378")]
    public async Task BlazorDataPermanentAttributeCompletion_OnAnchorElement()
    {
        await VerifyCompletionListAsync(
            input: """
                This is a Razor document.

                <a $$></a>

                The end.
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Explicit,
                TriggerCharacter = null,
                TriggerKind = CompletionTriggerKind.Invoked
            },
            expectedItemLabels: ["data-enhance-nav", "data-permanent", "dir", "@..."],
#if VSCODE
            htmlItemLabels: ["dir"],
#endif
            unexpectedItemLabels: ["data-enhance"]);
    }

    [Fact]
    [WorkItem("https://github.com/dotnet/razor/issues/9378")]
    public async Task BlazorDataAttributeCompletion_DoesNotDuplicateExistingAttribute()
    {
        await VerifyCompletionListAsync(
            input: """
                This is a Razor document.

                <form data-enhance $$></form>

                The end.
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Explicit,
                TriggerCharacter = null,
                TriggerKind = CompletionTriggerKind.Invoked
            },
            expectedItemLabels: ["data-enhance-nav", "data-permanent", "dir", "@..."],
#if VSCODE
            htmlItemLabels: ["dir"],
#endif
            unexpectedItemLabels: ["data-enhance"]);
    }

    [Fact]
    public async Task RazorCSharpKeywordCompletion_ReturnsKeywords()
    {
        await VerifyCompletionListAsync(
            input: """
                This is a Razor document.

                @$$

                The end.
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Typing,
                TriggerCharacter = "@",
                TriggerKind = CompletionTriggerKind.TriggerCharacter
            },
            expectedItemLabels: [.. CSharpRazorKeywordCompletionItemProvider.CSharpRazorKeywords]);
    }

    [RoslynConditionalFact(typeof(IsEnglishLocal))]
    public async Task CSharp_AwaitKeyword()
    {
        await VerifyCompletionListAsync(
            input: """
                @{
                    Task FooAsync()
                    {
                    awai$$
                    }
                }
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Explicit,
                TriggerCharacter = null,
                TriggerKind = CompletionTriggerKind.Invoked
            },
            expectedItemLabels: ["char", "DateTime", "await"],
            itemToResolve: "await",
            expectedResolvedItemDescription: "await Keyword\r\nAsynchronously waits for the task to finish.",
            expected: """
                @{
                    async Task FooAsync()
                    {
                        await
                    }
                }
                """);
    }

#if !VSCODE
    [RoslynConditionalFact(typeof(IsEnglishLocal))]
    public async Task CSharp_AwaitKeywordInMarkup()
    {
        var result = await VerifyCompletionListAsync(
            input: "<div>@awa$$</div>",
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Explicit,
                TriggerKind = CompletionTriggerKind.Invoked
            },
            expectedItemLabels: ["await"],
            itemToResolve: "await",
            expectedResolvedItemDescription: "await Keyword\r\nAsynchronously waits for the task to finish.",
            expected: """
                @using System.Threading.Tasks
                <div>@await</div>
                """);

        Assert.NotNull(result);
        Assert.NotNull(result.ItemDefaults?.EditRange);
        var item = Assert.Single(result.Items, static item => item.Label == "await");
        Assert.True(item.VsResolveTextEditOnCommit);
        Assert.Null(item.TextEdit);
    }
#endif

    [RoslynConditionalFact(typeof(IsEnglishLocal))]
    public async Task CSharp_AwaitKeyword_AtTransition()
    {
        await VerifyCompletionListAsync(
            input: """
                @awai$$
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Explicit,
                TriggerCharacter = null,
                TriggerKind = CompletionTriggerKind.Invoked
            },
            expectedItemLabels: ["char", "DateTime", "await"],
            itemToResolve: "await",
            expectedResolvedItemDescription: "await Keyword\r\nAsynchronously waits for the task to finish.",
            expected: """
                @using System.Threading.Tasks
                @await
                """);
    }

    [RoslynConditionalFact(typeof(IsEnglishLocal))]
    [WorkItem("https://github.com/dotnet/razor/issues/13202")]
    public async Task CSharp_AwaitKeyword_OutsideCodeBlock()
    {
        await VerifyCompletionListAsync(
            input: """
                @if (awai$$)
                {
                }
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Explicit,
                TriggerCharacter = null,
                TriggerKind = CompletionTriggerKind.Invoked
            },
            expectedItemLabels: ["char", "DateTime", "await"],
            itemToResolve: "await",
            expectedResolvedItemDescription: "await Keyword\r\nAsynchronously waits for the task to finish.",
            expected: """
                @using System.Threading.Tasks
                @if (await)
                {
                }
                """);
    }

    [RoslynConditionalFact(typeof(IsEnglishLocal))]
    [WorkItem("https://github.com/dotnet/razor/issues/13202")]
    public async Task CSharp_AwaitKeyword_OutsideCodeBlock_Legacy()
    {
        await VerifyCompletionListAsync(
            input: """
                @if (awai$$)
                {
                }
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Explicit,
                TriggerCharacter = null,
                TriggerKind = CompletionTriggerKind.Invoked
            },
            expectedItemLabels: ["char", "DateTime", "await"],
            itemToResolve: "await",
            expectedResolvedItemDescription: "await Keyword\r\nAsynchronously waits for the task to finish.",
            expected: """
                @if (await)
                {
                }
                """,
            fileKind: RazorFileKind.Legacy);
    }

    [Fact]
    public async Task RazorHelpersFilteredOut()
    {
        await VerifyCompletionListAsync(
            input: """
                This is a Razor document.

                @{ var __helper = 3; }

                @$$

                The end.
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Explicit,
                TriggerCharacter = null,
                TriggerKind = CompletionTriggerKind.Invoked,
            },
            expectedItemLabels: ["char", "DateTime", "Exception"],
            unexpectedItemLabels: ["__builder", "__helper"]);
    }

    [Fact]
    public async Task RazorHelpersNotFilteredIfTyping()
    {
        await VerifyCompletionListAsync(
            input: """
                This is a Razor document.

                @{ var __helper = 3; }

                @__$$

                The end.
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Explicit,
                TriggerCharacter = null,
                TriggerKind = CompletionTriggerKind.Invoked,
            },
            expectedItemLabels: ["char", "DateTime", "Exception", "__helper"],
            unexpectedItemLabels: ["__builder"]);
    }

    [Fact]
    public async Task EmptyLayoutFilteredInCodeBlock()
    {
        await VerifyCompletionListAsync(
            input: """
                @layout null
                @code {
                    private int __helper;
                    private void M()
                    {
                        $$
                    }
                }
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Explicit,
                TriggerCharacter = null,
                TriggerKind = CompletionTriggerKind.Invoked,
            },
            expectedItemLabels: ["char", "DateTime", "Exception"],
            unexpectedItemLabels: ["__EmptyLayout", "__helper"]);
    }

    [Fact]
    public async Task EmptyLayoutFilteredInCodeBlockIfTyping()
    {
        await VerifyCompletionListAsync(
            input: """
                @layout null
                @code {
                    private class __UserType { }
                    private void M()
                    {
                        var type = typeof(__$$);
                    }
                }
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Explicit,
                TriggerCharacter = null,
                TriggerKind = CompletionTriggerKind.Invoked,
            },
            expectedItemLabels: ["char", "DateTime", "Exception"],
            unexpectedItemLabels: ["__EmptyLayout"]);
    }

    [Fact]
    public async Task EmptyLayoutFilteredInExpressionIfTyping()
    {
        await VerifyCompletionListAsync(
            input: """
                @layout null
                @__$$
                @code {
                    private int __helper;
                }
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Explicit,
                TriggerCharacter = null,
                TriggerKind = CompletionTriggerKind.Invoked,
            },
            expectedItemLabels: ["__helper"],
            unexpectedItemLabels: ["__EmptyLayout", "__builder"]);
    }

    [Fact]
    public async Task EmptyLayoutFilteredInUnsplitExpressionIfTyping()
    {
        await VerifyCompletionListAsync(
            input: """
                @layout null
                @__$$
                @code {
                    private int __helper;
                    #if DEBUG
                    #endif
                }
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Explicit,
                TriggerCharacter = null,
                TriggerKind = CompletionTriggerKind.Invoked,
            },
            expectedItemLabels: ["__helper"],
            unexpectedItemLabels: ["__EmptyLayout", "__builder"]);
    }

    [Fact]
    public async Task IndexerAttributes1()
    {
        await VerifyCompletionListAsync(
            input: """
                This is a Razor document.

                <a $$
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Explicit,
                TriggerCharacter = null,
                TriggerKind = CompletionTriggerKind.Invoked
            },
            expected: """
                This is a Razor document.

                <a asp-route="$0"
                """,
            expectedItemLabels: ["asp-route", "asp-route-..."],
            itemToResolve: "asp-route",
#if VSCODE
            expectedResolvedItemDescription: "string AnchorTagHelper.Route",
#else
            expectedResolvedItemDescription: "string Microsoft.AspNetCore.Mvc.TagHelpers.AnchorTagHelper.Route",
#endif
            fileKind: RazorFileKind.Legacy);
    }

    [Fact]
    public async Task IndexerAttributes2()
    {
        await VerifyCompletionListAsync(
            input: """
                This is a Razor document.

                <a $$
                """,
            completionContext: new VSInternalCompletionContext()
            {
                InvokeKind = VSInternalCompletionInvokeKind.Explicit,
                TriggerCharacter = null,
                TriggerKind = CompletionTriggerKind.Invoked
            },
            expected: """
                This is a Razor document.

                <a asp-route-
                """,
            expectedItemLabels: ["asp-route", "asp-route-..."],
            itemToResolve: "asp-route-...",
#if VSCODE
            expectedResolvedItemDescription: "string AnchorTagHelper.RouteValues",
#else
            expectedResolvedItemDescription: "string System.String> Microsoft.AspNetCore.Mvc.TagHelpers.AnchorTagHelper.RouteValues",
#endif
            fileKind: RazorFileKind.Legacy);
    }

    private async Task<RazorVSInternalCompletionList?> VerifyCompletionListAsync(
        TestCode input,
        VSInternalCompletionContext completionContext,
        string[]? expectedItemLabels,
        string[]? unexpectedItemLabels = null,
        string[]? htmlItemLabels = null,
        string[]? htmlItemCommitCharacters = null,
        string[]? snippetLabels = null,
        string? itemToResolve = null,
        string? expected = null,
        string? expectedResolvedItemDescription = null,
        bool autoInsertAttributeQuotes = true,
        bool commitElementsWithSpace = true,
        RazorFileKind? fileKind = null,
        TimeSpan? retryTimeout = null,
        (string fileName, string contents)[]? additionalFiles = null,
        Action<RazorProjectBuilder>? projectConfigure = null,
        MarkupKind? expectedResolvedItemDocumentationKind = null,
        bool miscellaneousFile = false)
    {
        var document = CreateProjectAndRazorDocument(
            input.Text,
            fileKind,
            additionalFiles: additionalFiles,
            miscellaneousFile: miscellaneousFile,
            projectConfigure: projectConfigure);
        var sourceText = await document.GetTextAsync(DisposalToken);

        ClientSettingsManager.Update(ClientAdvancedSettings.Default with { AutoInsertAttributeQuotes = autoInsertAttributeQuotes, CommitElementsWithSpace = commitElementsWithSpace });

#if VSCODE
        // VS Code always delegates to the HTML LSP, so there's no "unexpected delegation" scenario to catch.
        htmlItemLabels ??= [];
#else
        // If htmlItemLabels wasn't supplied, supply our own to ensure delegation isn't happening and causing a false positive result.
        const string InvalidLabel = "_INVALID_";
        htmlItemLabels ??= [InvalidLabel];
#endif
        var response = new RazorVSInternalCompletionList()
        {
            Items = [.. htmlItemLabels.Select((label) => new VSInternalCompletionItem()
            {
                Label = label,
                CommitCharacters = htmlItemCommitCharacters,
                // If test specifies not to commit with space, set kind to element since we remove space
                // commit from elements only. Otherwise test doesn't care, so set to None
                Kind = !commitElementsWithSpace ? CompletionItemKind.Element : CompletionItemKind.None,
            })],
            IsIncomplete = true
        };

        var requestInvoker = new TestHtmlRequestInvoker([(Methods.TextDocumentCompletionName, response)]);

#if VSCODE
        ISnippetCompletionItemProvider? snippetCompletionItemProvider = null;
#else
        var snippetCompletionItemProvider = new SnippetCompletionItemProvider(new SnippetCache());
        // If snippetLabels wasn't supplied, supply our own to ensure snippets aren't being requested and causing a false positive result
        snippetLabels ??= [InvalidLabel];
        var snippetInfos = snippetLabels.Select(label => new SnippetInfo(label, label, label, string.Empty, SnippetLanguage.Html)).ToImmutableArray();
        snippetCompletionItemProvider.SnippetCache.Update(SnippetLanguage.Html, snippetInfos);
#endif

        var completionListCache = new CompletionListCache();
        var endpoint = new CohostDocumentCompletionEndpoint(
            IncompatibleProjectService,
            RemoteServiceInvoker,
            ClientSettingsManager,
            ClientCapabilitiesService,
            snippetCompletionItemProvider,
            requestInvoker,
            completionListCache,
            NoOpTelemetryReporter.Instance,
            LoggerFactory);

        var request = new RazorVSInternalCompletionParams()
        {
            TextDocument = new TextDocumentIdentifier()
            {
                DocumentUri = document.GetURI()
            },
            Position = sourceText.GetPosition(input.Position),
            Context = completionContext
        };

        var result = await endpoint.GetTestAccessor().HandleRequestAsync(request, document, DisposalToken);

        if (result is null)
        {
            Assert.Null(expectedItemLabels);
            return null;
        }

        Assert.NotNull(expectedItemLabels);

        if (retryTimeout is not null && itemToResolve is not null)
        {
            var sw = Stopwatch.StartNew();
            while (result.Items.FirstOrDefault(i => i.Label == itemToResolve) == null)
            {
                Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), "Failed to resolve unimported completion item after 5 second.");

                // Roslyn only computes unimported types in the background, and we have no access to its internal workings to wait for it to be
                // finished, so we just have to delay and ask for completion items again.
                await Task.Delay(100, DisposalToken);
                result = await endpoint.GetTestAccessor().HandleRequestAsync(request, document, DisposalToken);
                Assert.NotNull(result);
            }
        }

        using var _ = HashSetPool<string>.GetPooledObject(out var labelSet);
        labelSet.AddRange(result.Items.SelectAsArray((item) => item.Label));

#if !VSCODE
        Assert.DoesNotContain(InvalidLabel, labelSet);
#endif

        foreach (var expectedItemLabel in expectedItemLabels)
        {
            Assert.Contains(expectedItemLabel, labelSet);
        }

        if (unexpectedItemLabels is not null)
        {
            foreach (var unexpectedItemLabel in unexpectedItemLabels)
            {
                Assert.DoesNotContain(unexpectedItemLabel, labelSet);
            }
        }

        if (!commitElementsWithSpace)
        {
            Assert.False(result.Items.Any(item => item.CommitCharacters?.Any(commitCharacter => commitCharacter.Contains(' ')) ?? false));
        }

        if (itemToResolve is not null)
        {
            // In the real world the client will send us back the data for the item to resolve, but in tests its easier if we just set it here.
            // We clone the item first though, to ensure us setting the data doesn't hide a bug in our caching logic, around wrapping" the data.
            var item = Assert.Single(result.Items, i => i.Label == itemToResolve);
            item = JsonSerializer.Deserialize<VSInternalCompletionItem>(JsonSerializer.SerializeToElement(item, JsonHelpers.JsonSerializerOptions), JsonHelpers.JsonSerializerOptions)!;
            item.Data ??= result.Data ?? result.ItemDefaults?.Data;

            Assert.NotNull(item);
            Assert.NotNull(expectedResolvedItemDescription);

            await VerifyCompletionResolveAsync(document, completionListCache, item, result.ItemDefaults, expected, expectedResolvedItemDescription, request.Position, expectedResolvedItemDocumentationKind);
        }

        return result;
    }

    private async Task VerifyCompletionListParamsTypeAsync(
        TestCode input,
        VSInternalCompletionContext completionContext,
        RazorFileKind? fileKind = null)
    {
        var document = CreateProjectAndRazorDocument(input.Text, fileKind);
        var sourceText = await document.GetTextAsync(DisposalToken);

        // Assert the request invoker is passed a RazorVSInternalCompletionParams
        var requestInvoker = new TestHtmlRequestInvoker((Methods.TextDocumentCompletionName, ValidateArgType));

        var completionListCache = new CompletionListCache();
        var endpoint = new CohostDocumentCompletionEndpoint(
            IncompatibleProjectService,
            RemoteServiceInvoker,
            ClientSettingsManager,
            ClientCapabilitiesService,
            new ThrowingSnippetResolveProvider(),
            requestInvoker,
            completionListCache,
            NoOpTelemetryReporter.Instance,
            LoggerFactory);

        var request = new RazorVSInternalCompletionParams()
        {
            TextDocument = new TextDocumentIdentifier()
            {
                DocumentUri = document.GetURI()
            },
            Position = sourceText.GetPosition(input.Position),
            Context = completionContext
        };

        await endpoint.GetTestAccessor().HandleRequestAsync(request, document, DisposalToken);

        static RazorVSInternalCompletionList? ValidateArgType(object arg)
        {
            Assert.Equal(typeof(RazorVSInternalCompletionParams), arg.GetType());
            return default;
        }
    }

    private async Task VerifyCompletionResolveAsync(
        CodeAnalysis.TextDocument document,
        CompletionListCache completionListCache,
        VSInternalCompletionItem item,
        CompletionListItemDefaults? itemDefaults,
        string? expected,
        string expectedResolvedItemDescription,
        Position position,
        MarkupKind? expectedResolvedItemDocumentationKind = null)
    {
        // We expect data to be a JsonElement, so for tests we have to _not_ strongly type
        item.Data = JsonSerializer.SerializeToElement(item.Data, JsonHelpers.JsonSerializerOptions);

        var endpoint = new CohostDocumentCompletionResolveEndpoint(
            IncompatibleProjectService,
            completionListCache,
            RemoteServiceInvoker,
            ClientSettingsManager,
            new TestHtmlRequestInvoker(),
            ClientCapabilitiesService,
            new ThrowingSnippetResolveProvider(),
            LoggerFactory);

        var tdi = endpoint.GetTestAccessor().GetRazorTextDocumentIdentifier(item);
        Assert.NotNull(tdi);
        Assert.Equal(document.GetURI(), tdi.DocumentUri);

        var result = await endpoint.GetTestAccessor().HandleRequestAsync(item, document, DisposalToken);

        Assert.NotNull(result);

        if (expectedResolvedItemDocumentationKind is not null)
        {
            Assert.Null(result.Description);
            var documentation = Assert.IsType<MarkupContent>(result.Documentation?.Value);
            Assert.Equal(expectedResolvedItemDocumentationKind, documentation.Kind);
        }

        SourceText? changedText = null;
        if (result.Command is { Arguments: [_, TextEdit textEdit, ..] })
        {
            Assert.NotNull(expected);

            var text = await document.GetTextAsync(DisposalToken).ConfigureAwait(false);
            // Complex C# completions use a no-op TextEdit and apply the actual edit through the command.
            changedText = text.WithChanges(text.GetTextChange(textEdit));
        }
        else if (result.TextEdit is { Value: TextEdit edit })
        {
            Assert.NotNull(expected);

            var text = await document.GetTextAsync(DisposalToken).ConfigureAwait(false);
            changedText = text.WithChanges(text.GetTextChange(edit));
        }
        else if (itemDefaults?.EditRange?.Value is LspRange editRange)
        {
            // When the list has a default edit range, and the item doesn't have its own TextEdit, the LSP spec says the client
            // replaces that range with TextEditText, or the Label if there isn't one. InsertText is ignored, which is what
            // VS does, so we need to do the same here or we'll miss bugs where the wrong text gets inserted.
            var text = await document.GetTextAsync(DisposalToken).ConfigureAwait(false);
            changedText = text.WithChanges(text.GetTextChange(new TextEdit { Range = editRange, NewText = result.TextEditText ?? result.Label }));
        }
        else if (result.InsertText is { } insertText)
        {
            // We'll let expected be null here, since its just simple text insertion

            var text = await document.GetTextAsync(DisposalToken).ConfigureAwait(false);
            var insertIndex = text.GetRequiredAbsoluteIndex(position);
            changedText = text.WithChanges(new TextChange(new TextSpan(insertIndex, 0), insertText));
        }
        else if (result.Label is { } label)
        {
            // We'll let expected be null here, since its just simple text insertion

            var text = await document.GetTextAsync(DisposalToken).ConfigureAwait(false);
            var insertIndex = text.GetRequiredAbsoluteIndex(position);
            var startIndex = insertIndex;
            // If there is already a word in the document, replace it
            for (var i = insertIndex - 1; i > 0; i--)
            {
                if (!char.IsLetter(text[i]))
                {
                    startIndex = i + 1;
                    break;
                }
            }

            changedText = text.WithChanges(new TextChange(TextSpan.FromBounds(startIndex, insertIndex), label));
        }
        else if (expected is not null)
        {
            Assert.Fail("Expected a TextEdit or Command with TextEdit, or InsertText, or Label, but got none. Presumably resolve failed. Result: " + JsonSerializer.SerializeToElement(result).ToString());
        }

        if (result.AdditionalTextEdits is not null)
        {
            // Can't be only additional texts. They're additional!
            Assert.NotNull(changedText);
            Assert.NotNull(expected);

            changedText = changedText.WithChanges(result.AdditionalTextEdits.Select(changedText.GetTextChange));
        }

        if (expected is not null)
        {
            Assert.NotNull(changedText);
            AssertEx.EqualOrDiff(expected, changedText.ToString());
        }

        if (result.Description is not null)
        {
            AssertEx.EqualOrDiff(expectedResolvedItemDescription, FlattenDescription(result.Description));
        }
        else if (result.Documentation is { Value: string description })
        {
            AssertEx.EqualOrDiff(expectedResolvedItemDescription, description);
        }
        else if (result.Documentation is { Value: MarkupContent content })
        {
            Assert.Equal(expectedResolvedItemDocumentationKind ?? MarkupKind.PlainText, content.Kind);
            AssertEx.EqualOrDiff(expectedResolvedItemDescription, content.Value);
        }
        else
        {
            Assert.Fail("Unhandled description type: " + JsonSerializer.SerializeToElement(result).ToString());
        }
    }

    private static string? FlattenDescription(ClassifiedTextElement? description)
    {
        if (description is null)
        {
            return null;
        }

        var sb = new StringBuilder();
        foreach (var run in description.Runs)
        {
            sb.Append(run.Text);
        }

        return sb.ToString();
    }
}
