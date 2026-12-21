// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Linq;
using System.Text.Json;
using Microsoft.AspNetCore.Razor.Language;
using Microsoft.AspNetCore.Razor.LanguageServer.Test;
using Microsoft.AspNetCore.Razor.Test.Common;
using Microsoft.AspNetCore.Razor.Test.Common.Logging;
using Microsoft.CodeAnalysis.Razor.Completion;
using Microsoft.CodeAnalysis.Razor.Tooltip;
using Microsoft.CodeAnalysis.Testing;
using Microsoft.CodeAnalysis.Text;
using Xunit;

namespace Microsoft.CodeAnalysis.Remote.Razor.Completion;

public class RazorCompletionListProviderTest
{
    private readonly IRazorCompletionFactsService _completionFactsService;
    private readonly CompletionListCache _completionListCache;
    private readonly VSInternalClientCapabilities _clientCapabilities;
    private readonly VSInternalCompletionContext _defaultCompletionContext;
    private readonly RazorCompletionOptions _razorCompletionOptions;
    private readonly TestOutputLoggerFactory _loggerFactory;

    public RazorCompletionListProviderTest(ITestOutputHelper testOutput)
    {
        _completionFactsService = new RazorCompletionFactsService(GetCompletionProviders());
        _completionListCache = new CompletionListCache();
        _clientCapabilities = new VSInternalClientCapabilities()
        {
            TextDocument = new TextDocumentClientCapabilities()
            {
                Completion = new VSInternalCompletionSetting()
                {
                    CompletionItemKind = new CompletionItemKindSetting()
                    {
                        ValueSet = [CompletionItemKind.TagHelper]
                    },
                    CompletionList = new VSInternalCompletionListSetting()
                    {
                        CommitCharacters = true,
                        Data = true,
                    }
                }
            }
        };

        _defaultCompletionContext = new VSInternalCompletionContext();
        _razorCompletionOptions = new RazorCompletionOptions(SnippetsSupported: true, AutoInsertAttributeQuotes: true, CommitElementsWithSpace: true, IsVsCode: false);

        _loggerFactory = new TestOutputLoggerFactory(testOutput);
    }

    private static IRazorCompletionItemProvider[] GetCompletionProviders()
        => [
            new DirectiveCompletionItemProvider(),
            new DirectiveAttributeCompletionItemProvider(),
            new TagHelperCompletionProvider(new TagHelperCompletionService())
        ];

    [Fact]
    public void TryConvert_Directive_ReturnsTrue()
    {
        // Arrange
        var completionItem = RazorCompletionItem.CreateDirective(
            displayText: "testDisplay",
            insertText: "testInsert",
            sortText: null,
            descriptionInfo: new("Something"),
            commitCharacters: [],
            isSnippet: false);

        // Act
        Assert.True(RazorCompletionListProvider.TryConvert(completionItem, _clientCapabilities, out var converted));

        // Assert
        Assert.Equal(completionItem.DisplayText, converted.Label);
        Assert.Equal(completionItem.InsertText, converted.InsertText);
        Assert.Equal(completionItem.DisplayText, converted.FilterText);
        Assert.Equal(completionItem.DisplayText, converted.SortText);
        Assert.Null(converted.Detail);
        Assert.Null(converted.Documentation);
    }

    [Fact]
    public void TryConvert_Directive_SerializationDoesNotThrow()
    {
        // Arrange
        var completionItem = RazorCompletionItem.CreateDirective(
            displayText: "testDisplay",
            insertText: "testInsert",
            sortText: null,
            descriptionInfo: new("Something"),
            commitCharacters: [],
            isSnippet: false);

        RazorCompletionListProvider.TryConvert(completionItem, _clientCapabilities, out var converted);

        // Act & Assert
        JsonSerializer.Serialize(converted);
    }

    [Fact]
    public void TryConvert_DirectiveAttributeTransition_SerializationDoesNotThrow()
    {
        // Arrange
        var directiveAttributeTransitionCompletionItemProvider = new DirectiveAttributeTransitionCompletionItemProvider(new TestClientCapabilitiesService(new()));
        var completionItem = directiveAttributeTransitionCompletionItemProvider.TransitionCompletionItem;
        RazorCompletionListProvider.TryConvert(completionItem, _clientCapabilities, out var converted);

        // Act & Assert
        JsonSerializer.Serialize(converted);
    }

    [Fact]
    public void TryConvert_DirectiveAttributeTransition_ReturnsTrue()
    {
        // Arrange
        var directiveAttributeTransitionCompletionItemProvider = new DirectiveAttributeTransitionCompletionItemProvider(new TestClientCapabilitiesService(new()));
        var completionItem = directiveAttributeTransitionCompletionItemProvider.TransitionCompletionItem;

        // Act
        Assert.True(RazorCompletionListProvider.TryConvert(completionItem, _clientCapabilities, out var converted));

        // Assert
        Assert.False(converted.Preselect);
        Assert.Equal(completionItem.DisplayText, converted.Label);
        Assert.Equal(completionItem.InsertText, converted.InsertText);
        Assert.Equal(completionItem.DisplayText, converted.FilterText);
        Assert.Equal(completionItem.DisplayText, converted.SortText);
        Assert.Null(converted.Detail);
        Assert.Null(converted.Documentation);
        Assert.NotNull(converted.Command);
    }

    [Fact]
    public void TryConvert_MarkupTransition_ReturnsTrue()
    {
        // Arrange
        var completionItem = MarkupTransitionCompletionItemProvider.MarkupTransitionCompletionItem;

        // Act
        Assert.True(RazorCompletionListProvider.TryConvert(completionItem, _clientCapabilities, out var converted));

        // Assert
        Assert.Equal(completionItem.DisplayText, converted.Label);
        Assert.Equal(completionItem.InsertText, converted.InsertText);
        Assert.Equal(completionItem.DisplayText, converted.FilterText);
        Assert.Equal(completionItem.DisplayText, converted.SortText);
        Assert.Null(converted.Detail);
        Assert.Null(converted.Documentation);
        Assert.Equal(converted.CommitCharacters, completionItem.CommitCharacters.Select(c => c.Character));
    }

    [Fact]
    public void TryConvert_MarkupTransition_SerializationDoesNotThrow()
    {
        // Arrange
        var completionItem = MarkupTransitionCompletionItemProvider.MarkupTransitionCompletionItem;
        RazorCompletionListProvider.TryConvert(completionItem, _clientCapabilities, out var converted);

        // Act & Assert
        JsonSerializer.Serialize(converted);
    }

    [Fact]
    public void TryConvert_DirectiveAttribute_ReturnsTrue()
    {
        // Arrange
        var completionItem = RazorCompletionItem.CreateDirectiveAttribute(
            displayText: "@testDisplay",
            insertText: "testInsert",
            descriptionInfo: null!,
            commitCharacters: RazorCommitCharacter.CreateArray(["=", ":"]),
            isSnippet: false);

        // Act
        Assert.True(RazorCompletionListProvider.TryConvert(completionItem, _clientCapabilities, out var converted));

        // Assert
        Assert.Equal(completionItem.DisplayText, converted.Label);
        Assert.Equal(completionItem.InsertText, converted.InsertText);
        Assert.Equal(completionItem.DisplayText, converted.FilterText);
        Assert.Equal(completionItem.DisplayText, converted.SortText);
        Assert.Equal(completionItem.CommitCharacters.Select(c => c.Character), converted.CommitCharacters);
        Assert.Null(converted.Detail);
        Assert.Null(converted.Documentation);
        Assert.Null(converted.Command);
    }

    [Fact]
    [WorkItem("https://github.com/dotnet/roslyn/issues/86908")]
    public void TryConvert_DirectiveAttribute_PreservesNonInsertingCommitCharactersAcrossClients()
    {
        var completionItem = RazorCompletionItem.CreateDirectiveAttribute(
            displayText: "@bind",
            insertText: "@bind=$0",
            descriptionInfo: null!,
            commitCharacters: [new("=", Insert: false), new(" ", Insert: false)],
            isSnippet: true);
        var vsCapabilities = new VSInternalClientCapabilities { SupportsVisualStudioExtensions = true };

        Assert.True(RazorCompletionListProvider.TryConvert(completionItem, _clientCapabilities, out var nonVsItem));
        Assert.NotNull(nonVsItem.CommitCharacters);
        Assert.Equal(["=", " "], nonVsItem.CommitCharacters);

        Assert.True(RazorCompletionListProvider.TryConvert(completionItem, vsCapabilities, out var vsItem));
        Assert.NotNull(vsItem.VsCommitCharacters);
        Assert.True(vsItem.VsCommitCharacters.Value.TryGetSecond(out var commitCharacters));
        Assert.Collection(commitCharacters,
            character =>
            {
                Assert.Equal("=", character.Character);
                Assert.False(character.Insert);
            },
            character =>
            {
                Assert.Equal(" ", character.Character);
                Assert.False(character.Insert);
            });
    }

    [Fact]
    public void TryConvert_DirectiveAttributeParameter_ReturnsTrue()
    {
        // Arrange
        var completionItem = RazorCompletionItem.CreateDirectiveAttributeParameter(displayText: "format", insertText: "format", descriptionInfo: null!, commitCharacters: [], isSnippet: false);

        // Act
        Assert.True(RazorCompletionListProvider.TryConvert(completionItem, _clientCapabilities, out var converted));

        // Assert
        Assert.Equal(completionItem.DisplayText, converted.Label);
        Assert.Equal(completionItem.InsertText, converted.InsertText);
        Assert.Equal(completionItem.InsertText, converted.FilterText);
        Assert.Equal(completionItem.InsertText, converted.SortText);
        Assert.Null(converted.Detail);
        Assert.Null(converted.Documentation);
        Assert.Null(converted.Command);
    }

    [Fact]
    public void TryConvert_TagHelperElement_ReturnsTrue()
    {
        // Arrange
        var completionItem = RazorCompletionItem.CreateTagHelperElement(displayText: "format", insertText: "format", descriptionInfo: null!, commitCharacters: []);

        // Act
        Assert.True(RazorCompletionListProvider.TryConvert(completionItem, _clientCapabilities, out var converted));

        // Assert
        Assert.Equal(completionItem.DisplayText, converted.Label);
        Assert.Equal(completionItem.InsertText, converted.InsertText);
        Assert.Equal(completionItem.InsertText, converted.FilterText);
        Assert.Equal(completionItem.InsertText, converted.SortText);
        Assert.Null(converted.Detail);
        Assert.Null(converted.Documentation);
        Assert.Null(converted.Command);
    }

    [Fact]
    public void TryConvert_TagHelperAttribute_ForBool_ReturnsTrue()
    {
        // Arrange
        var attributeCompletionDescription = new AggregateBoundAttributeDescription([
            new BoundAttributeDescriptionInfo("System.Boolean", "Stuff", "format", "SomeDocs")
        ]);

        var completionItem = RazorCompletionItem.CreateTagHelperAttribute(
            displayText: "format",
            insertText: "format",
            sortText: null,
            descriptionInfo: attributeCompletionDescription,
            commitCharacters: [],
            isSnippet: false);

        // Act
        Assert.True(RazorCompletionListProvider.TryConvert(completionItem, _clientCapabilities, out var converted));

        // Assert
        Assert.Equal(completionItem.DisplayText, converted.Label);
        Assert.Equal("format", converted.InsertText);
        Assert.Equal(InsertTextFormat.Plaintext, converted.InsertTextFormat);
        Assert.Equal(completionItem.InsertText, converted.FilterText);
        Assert.Equal(completionItem.InsertText, converted.SortText);
        Assert.Null(converted.Detail);
        Assert.Null(converted.Documentation);
        Assert.Null(converted.Command);
    }

    [Fact]
    public void TryConvert_TagHelperAttribute_ForHtml_ReturnsTrue()
    {
        // Arrange
        var completionItem = RazorCompletionItem.CreateTagHelperAttribute(
            displayText: "format",
            insertText: "format=\"$0\"",
            sortText: null,
            descriptionInfo: AggregateBoundAttributeDescription.Empty,
            commitCharacters: [],
            isSnippet: true);

        // Act
        Assert.True(RazorCompletionListProvider.TryConvert(completionItem, _clientCapabilities, out var converted));

        // Assert
        Assert.Equal(completionItem.DisplayText, converted.Label);
        Assert.Equal("format=\"$0\"", converted.InsertText);
        Assert.Equal(InsertTextFormat.Snippet, converted.InsertTextFormat);
        Assert.Equal(completionItem.DisplayText, converted.FilterText);
        Assert.Equal(completionItem.DisplayText, converted.SortText);
        Assert.Null(converted.Detail);
        Assert.Null(converted.Documentation);
        Assert.Null(converted.Command);
    }

    [Fact]
    public void TryConvert_TagHelperAttribute_ReturnsTrue()
    {
        // Arrange
        var completionItem = RazorCompletionItem.CreateTagHelperAttribute(
            displayText: "format",
            insertText: "format=\"$0\"",
            sortText: null,
            descriptionInfo: null!,
            commitCharacters: [],
            isSnippet: true);

        // Act
        Assert.True(RazorCompletionListProvider.TryConvert(completionItem, _clientCapabilities, out var converted));

        // Assert
        Assert.Equal(completionItem.DisplayText, converted.Label);
        Assert.Equal("format=\"$0\"", converted.InsertText);
        Assert.Equal(InsertTextFormat.Snippet, converted.InsertTextFormat);
        Assert.Equal(completionItem.DisplayText, converted.FilterText);
        Assert.Equal(completionItem.DisplayText, converted.SortText);
        Assert.Null(converted.Detail);
        Assert.Null(converted.Documentation);
        Assert.Null(converted.Command);
    }

    // This is more of an integration test to validate that all the pieces work together
    [Theory]
    [InlineData("@$$")]
    [InlineData("@$$\r\n")]
    [InlineData("@page\r\n@$$")]
    [InlineData("@page\r\n@$$\r\n")]
    [InlineData("@page\r\n<div></div>\r\n@f$$")]
    [InlineData("@page\r\n<div></div>\r\n@f$$\r\n")]
    [WorkItem("https://github.com/dotnet/razor-tooling/issues/4547")]
    [WorkItem("https://github.com/dotnet/razor/issues/9955")]
    public void GetCompletionList_ProvidesDirectiveCompletionItems(string documentText)
    {
        // Arrange
        var documentPath = "C:/path/to/document.cshtml";
        TestFileMarkupParser.GetPosition(documentText, out documentText, out var cursorPosition);
        var codeDocument = CreateCodeDocument(documentText, documentPath);
        var provider = new RazorCompletionListProvider(_completionFactsService, _completionListCache, _loggerFactory);

        // Act
        var completionList = GetCompletionList(provider,
            codeDocument, absoluteIndex: cursorPosition, _defaultCompletionContext, _clientCapabilities, _razorCompletionOptions);

        // Assert

        Assert.NotNull(completionList);

        // These are the default directives that don't need to be separately registered, they should always be part of the completion list.
        Assert.Collection(completionList.Items,
            DirectiveVerifier.DefaultDirectiveCollectionVerifiers
        );
    }

    [Fact]
    public void GetCompletionListAsync_ProvidesDirectiveCompletions_IncompleteTriggerOnDeletion()
    {
        // Arrange
        var documentPath = "C:/path/to/document.cshtml";
        var codeDocument = CreateCodeDocument("@", documentPath);
        var completionContext = new VSInternalCompletionContext()
        {
            TriggerKind = CompletionTriggerKind.TriggerForIncompleteCompletions,
            InvokeKind = VSInternalCompletionInvokeKind.Deletion,
        };

        var provider = new RazorCompletionListProvider(_completionFactsService, _completionListCache, _loggerFactory);

        // Act
        var completionList = GetCompletionList(provider,
            codeDocument, absoluteIndex: 1, completionContext, _clientCapabilities, _razorCompletionOptions);

        // Assert
        Assert.NotNull(completionList);

        // These are the default directives that don't need to be separately registered, they should always be part of the completion list.
        Assert.Contains(completionList.Items, item => item.InsertText == "addTagHelper");
        Assert.Contains(completionList.Items, item => item.InsertText == "removeTagHelper");
        Assert.Contains(completionList.Items, item => item.InsertText == "tagHelperPrefix");
    }

    [Fact]
    [WorkItem("https://github.com/dotnet/razor-tooling/issues/4547")]
    public void GetCompletionList_ProvidesInjectOnIncomplete_KeywordIn()
    {
        // Arrange
        var documentPath = "C:/path/to/document.razor";
        var builder = TagHelperDescriptorBuilder.CreateComponent("TestTagHelper", "TestAssembly");
        builder.TypeName = "TestNamespace.TestTagHelper";
        builder.TagMatchingRule(rule => rule.TagName = "Test");
        var tagHelper = builder.Build();
        var codeDocument = CreateCodeDocument("@in", documentPath, [tagHelper]);
        var provider = new RazorCompletionListProvider(_completionFactsService, _completionListCache, _loggerFactory);
        var completionContext = new VSInternalCompletionContext()
        {
            TriggerKind = CompletionTriggerKind.TriggerForIncompleteCompletions,
        };

        // Act
        var completionList = GetCompletionList(provider,
            codeDocument, absoluteIndex: 1, completionContext, _clientCapabilities, _razorCompletionOptions);

        // Assert
        Assert.NotNull(completionList);

        Assert.Collection(completionList.Items,
            DirectiveVerifier.DefaultDirectiveCollectionVerifiers
        );
    }

    [Fact]
    public void GetCompletionList_DoesNotProvideInjectOnInvoked()
    {
        // Arrange
        var documentPath = "C:/path/to/document.razor";
        var builder = TagHelperDescriptorBuilder.CreateComponent("TestTagHelper", "TestAssembly");
        builder.TypeName = "TestNamespace.TestTagHelper";
        builder.TagMatchingRule(rule => rule.TagName = "Test");
        var tagHelper = builder.Build();
        var codeDocument = CreateCodeDocument("@inje", documentPath, [tagHelper]);
        var provider = new RazorCompletionListProvider(_completionFactsService, _completionListCache, _loggerFactory);
        var completionContext = new VSInternalCompletionContext()
        {
            TriggerKind = CompletionTriggerKind.TriggerCharacter,
        };

        // Act
        var completionList = GetCompletionList(provider,
            codeDocument, absoluteIndex: 1, completionContext, _clientCapabilities, _razorCompletionOptions);

        // Assert
        Assert.Null(completionList);
    }

    [Fact]
    [WorkItem("https://github.com/dotnet/razor-tooling/issues/4547")]
    public void GetCompletionList_ProvidesInjectOnIncomplete()
    {
        // Arrange
        var documentPath = "C:/path/to/document.razor";
        var builder = TagHelperDescriptorBuilder.CreateComponent("TestTagHelper", "TestAssembly");
        builder.TypeName = "TestNamespace.TestTagHelper";
        builder.TagMatchingRule(rule => rule.TagName = "Test");
        var tagHelper = builder.Build();
        var codeDocument = CreateCodeDocument("@inje", documentPath, [tagHelper]);
        var provider = new RazorCompletionListProvider(_completionFactsService, _completionListCache, _loggerFactory);
        var completionContext = new VSInternalCompletionContext()
        {
            TriggerKind = CompletionTriggerKind.TriggerForIncompleteCompletions,
        };

        // Act
        var completionList = GetCompletionList(provider,
            codeDocument, absoluteIndex: 1, completionContext, _clientCapabilities, _razorCompletionOptions);

        // Assert
        Assert.NotNull(completionList);

        Assert.Collection(completionList.Items,
            DirectiveVerifier.DefaultDirectiveCollectionVerifiers
        );
    }

    // This is more of an integration test to validate that all the pieces work together
    [Fact]
    public void GetCompletionList_ProvidesTagHelperElementCompletionItems()
    {
        // Arrange
        var documentPath = "C:/path/to/document.cshtml";
        var componentBuilder = TagHelperDescriptorBuilder.CreateComponent("TestTagHelper", "TestAssembly");
        componentBuilder.TypeName = "TestNamespace.TestTagHelper";
        componentBuilder.TagMatchingRule(rule => rule.TagName = "Test");
        var componentTagHelper = componentBuilder.Build();

        // Add an HTML-targeting tag helper so NeedsHtmlCompletions returns true
        // (pure component-only documents skip the HTML-dependent phase entirely).
        var htmlBuilder = TagHelperDescriptorBuilder.Create("InputTagHelper", "TestAssembly");
        htmlBuilder.TagMatchingRule(rule => rule.TagName = "input");
        var htmlTagHelper = htmlBuilder.Build();

        var codeDocument = CreateCodeDocument("<", documentPath, [componentTagHelper, htmlTagHelper]);
        var provider = new RazorCompletionListProvider(_completionFactsService, _completionListCache, _loggerFactory);

        // Act — set HtmlLabels on context so tag helper provider runs with them
        var razorCompletionContext = RazorCompletionListProvider.CreateCompletionContext(
            codeDocument, absoluteIndex: 1, _defaultCompletionContext, _razorCompletionOptions)
            with
        { HtmlLabels = [] };
        var completionList = provider.GetCompletionList(razorCompletionContext, _clientCapabilities);

        // Assert
        Assert.NotNull(completionList);
        Assert.Contains(completionList.Items, item => item.InsertText == "Test");
    }

    // This is more of an integration test to validate that all the pieces work together
    [Fact]
    public void GetCompletionList_ProvidesTagHelperAttributeItems()
    {
        // Arrange
        var documentPath = "C:/path/to/document.cshtml";
        var builder = TagHelperDescriptorBuilder.CreateComponent("TestTagHelper", "TestAssembly");
        builder.TypeName = "TestNamespace.TestTagHelper";
        builder.TagMatchingRule(rule => rule.TagName = "*");
        builder.BindAttribute(attribute =>
        {
            attribute.Name = "testAttribute";
            attribute.TypeName = typeof(string).FullName;
            attribute.PropertyName = "TestAttribute";
        });
        var tagHelper = builder.Build();
        var codeDocument = CreateCodeDocument("<test  ", documentPath, [tagHelper]);
        var provider = new RazorCompletionListProvider(_completionFactsService, _completionListCache, _loggerFactory);

        // Act
        var completionList = GetCompletionList(provider,
            codeDocument, absoluteIndex: 6, _defaultCompletionContext, _clientCapabilities, _razorCompletionOptions);

        // Assert
        Assert.NotNull(completionList);
        Assert.Contains(completionList.Items, item => item.InsertText == "testAttribute=\"$0\"");
    }

    [Fact]
    public void GetCompletionList_ProvidesTagHelperAttributeItems_AttributeQuotesOff()
    {
        // Arrange
        var documentPath = "C:/path/to/document.cshtml";
        var builder = TagHelperDescriptorBuilder.CreateComponent("TestTagHelper", "TestAssembly");
        builder.TypeName = "TestNamespace.TestTagHelper";
        builder.TagMatchingRule(rule => rule.TagName = "*");
        builder.BindAttribute(attribute =>
        {
            attribute.Name = "testAttribute";
            attribute.TypeName = typeof(string).FullName;
            attribute.PropertyName = "TestAttribute";
        });
        var tagHelper = builder.Build();
        var codeDocument = CreateCodeDocument("<test  ", documentPath, [tagHelper]);

        // Set up desired options
        var razorCompletionOptions = new RazorCompletionOptions(SnippetsSupported: true, AutoInsertAttributeQuotes: false, CommitElementsWithSpace: true, IsVsCode: false);

        var completionFactsService = new RazorCompletionFactsService(GetCompletionProviders());
        var provider = new RazorCompletionListProvider(completionFactsService, _completionListCache, _loggerFactory);

        // Act
        var completionList = GetCompletionList(provider,
            codeDocument, absoluteIndex: 6, _defaultCompletionContext, _clientCapabilities, razorCompletionOptions);

        // Assert
        Assert.NotNull(completionList);
        Assert.Contains(completionList.Items, item => item.InsertText == "testAttribute=$0");
    }

    private static RazorCodeDocument CreateCodeDocument(string text, string documentFilePath, TagHelperCollection? tagHelpers = null)
    {
        var codeDocument = TestRazorCodeDocument.CreateEmpty();
        var sourceDocument = TestRazorSourceDocument.Create(text, filePath: documentFilePath);
        var syntaxTree = RazorSyntaxTree.Parse(sourceDocument);
        codeDocument = codeDocument.WithTagHelperRewrittenSyntaxTree(syntaxTree);
        var tagHelperDocumentContext = TagHelperDocumentContext.GetOrCreate(tagHelpers ?? []);
        codeDocument = codeDocument.WithTagHelperContext(tagHelperDocumentContext);
        return codeDocument;
    }

    private static RazorVSInternalCompletionList? GetCompletionList(
        RazorCompletionListProvider provider,
        RazorCodeDocument codeDocument,
        int absoluteIndex,
        VSInternalCompletionContext completionContext,
        VSInternalClientCapabilities clientCapabilities,
        RazorCompletionOptions completionOptions)
    {
        var razorCompletionContext = RazorCompletionListProvider.CreateCompletionContext(
            codeDocument, absoluteIndex, completionContext, completionOptions);
        return provider.GetCompletionList(razorCompletionContext, clientCapabilities);
    }

    [Fact]
    public void FilterCompletionItems_CapsAt1000Items_ByDefault()
    {
        // Arrange
        var items = new VSInternalCompletionItem[1500];

        for (var i = 0; i < items.Length; i++)
        {
            items[i] = new VSInternalCompletionItem { Label = $"Item{i:D4}", SortText = $"Item{i:D4}" };
        }

        var completionList = new RazorVSInternalCompletionList { Items = items };
        var sourceText = SourceText.From("<");

        // Act
        RazorCompletionListProvider.TestAccessor.FilterCompletionItems(completionList, sourceText, absoluteIndex: 1);

        // Assert
        Assert.Equal(1000, completionList.Items.Length);
        Assert.True(completionList.IsIncomplete);
    }

    [Fact]
    public void FilterCompletionItems_IncludesPreselectItems_BeyondCap()
    {
        // Arrange
        var items = new VSInternalCompletionItem[50];

        for (var i = 0; i < items.Length; i++)
        {
            items[i] = new VSInternalCompletionItem
            {
                Label = $"Item{i:D2}",
                SortText = $"Item{i:D2}",
                Preselect = (i >= 20 && i < 25) // Items 20-24 are preselected
            };
        }

        var completionList = new RazorVSInternalCompletionList { Items = items };
        var sourceText = SourceText.From("<");

        // Act - cap at 10 items
        RazorCompletionListProvider.TestAccessor.FilterCompletionItems(completionList, sourceText, absoluteIndex: 1, maxCompletionListSize: 10);

        // Assert - should have 10 + 5 preselected = 15 items
        Assert.Equal(15, completionList.Items.Length);
        Assert.True(completionList.IsIncomplete);

        // First 10 should be Items00-09
        Assert.Equal("Item00", completionList.Items[0].Label);
        Assert.Equal("Item09", completionList.Items[9].Label);

        // Last 5 should be the preselected items
        Assert.True(completionList.Items[10].Preselect);
        Assert.Equal("Item20", completionList.Items[10].Label);
        Assert.Equal("Item24", completionList.Items[14].Label);
    }

    [Fact]
    public void FilterCompletionItems_PatternMatches_FilterText()
    {
        // Arrange - create 15 items, 3 items starting with each char from 'A' to 'E'
        var items = new VSInternalCompletionItem[15];

        for (var i = 0; i < items.Length; i++)
        {
            var letter = (char)('A' + (i % 5));
            items[i] = new VSInternalCompletionItem
            {
                Label = $"{letter}Component{i:D2}",
                SortText = $"{letter}Component{i:D2}"
            };
        }

        var completionList = new RazorVSInternalCompletionList { Items = items };
        var sourceText = SourceText.From("<B");

        // Act - cap at 5 items, cursor after "B"
        RazorCompletionListProvider.TestAccessor.FilterCompletionItems(completionList, sourceText, absoluteIndex: 2, maxCompletionListSize: 5);

        // Assert - items starting with 'B' should come first (better pattern match)
        Assert.Equal(5, completionList.Items.Length);
        Assert.True(completionList.IsIncomplete);

        // First 3 items should be the 'B' items (better match)
        Assert.StartsWith("B", completionList.Items[0].Label);
        Assert.StartsWith("B", completionList.Items[1].Label);
        Assert.StartsWith("B", completionList.Items[2].Label);
    }

    [Fact]
    public void FilterCompletionItems_DoesNotFilter_WhenUnderLimit()
    {
        // Arrange
        var items = new VSInternalCompletionItem[500];

        for (var i = 0; i < items.Length; i++)
        {
            items[i] = new VSInternalCompletionItem { Label = $"Item{i:D3}", SortText = $"Item{i:D3}" };
        }

        var completionList = new RazorVSInternalCompletionList { Items = items };
        var sourceText = SourceText.From("<He");

        // Act
        RazorCompletionListProvider.TestAccessor.FilterCompletionItems(completionList, sourceText, absoluteIndex: 1);

        // Assert - should not filter or set incomplete
        Assert.Equal(500, completionList.Items.Length);
        Assert.False(completionList.IsIncomplete);
    }

    [Fact]
    public void FilterCompletionItems_ExtractsFilterText_FromAbsoluteIndex()
    {
        // Arrange
        var items = new VSInternalCompletionItem[15];

        for (var i = 0; i < items.Length; i++)
        {
            // Mix of items: some match "Hel", some don't
            var prefix = i < 5 || i >= 10 ? "Hello" : "World";
            items[i] = new VSInternalCompletionItem
            {
                Label = $"{prefix}{i:D2}",
                SortText = $"{prefix}{i:D2}"
            };
        }

        var completionList = new RazorVSInternalCompletionList { Items = items };
        var sourceText = SourceText.From("<Hel");

        // Act - cap at 8 items, cursor after "Hel"
        RazorCompletionListProvider.TestAccessor.FilterCompletionItems(completionList, sourceText, absoluteIndex: 4, maxCompletionListSize: 8);

        // Assert - should get 8 items that match "Hel" (not "World" items)
        Assert.Equal(8, completionList.Items.Length);
        Assert.True(completionList.IsIncomplete);

        // All returned items should match "Hello" - none should be "World" items
        Assert.All(completionList.Items, item => Assert.StartsWith("Hello", item.Label));
        Assert.DoesNotContain(completionList.Items, item => item.Label.Contains("World"));
    }
}
