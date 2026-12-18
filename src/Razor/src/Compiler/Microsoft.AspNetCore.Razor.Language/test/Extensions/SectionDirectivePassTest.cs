// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Immutable;
using System.Linq;
using Microsoft.AspNetCore.Razor.Language.Intermediate;
using Roslyn.Test.Utilities;
using Xunit;
using static Microsoft.AspNetCore.Razor.Language.Intermediate.IntermediateNodeAssert;

namespace Microsoft.AspNetCore.Razor.Language.Extensions;

public class SectionDirectivePassTest : RazorProjectEngineTestBase
{
    protected override RazorLanguageVersion Version => RazorLanguageVersion.Version_2_1;

    protected override void ConfigureProjectEngine(RazorProjectEngineBuilder builder)
    {
        SectionDirective.Register(builder);
    }

    protected override void ConfigureCodeDocumentProcessor(RazorCodeDocumentProcessor processor)
    {
        // Need the document classifier (for the namespace/class/method wrapping the test asserts on) and
        // tag-helper rewrite (so legacy markup like <p>...</p> is collapsed into HtmlContent rather than
        // left as an UnresolvedElement). The directive classifier is skipped because SectionDirectivePass
        // is itself an IRazorDirectiveClassifierPass, and the test wants to call its Execute manually
        // rather than have the directive classifier convert @section into a SectionIntermediateNode. Decl
        // lowering is skipped because it would emit C# for a half-processed tree.
        processor.ExecutePhasesThroughExcept<DefaultRazorTagHelperRewritePhase>(
            typeof(DefaultRazorDirectiveClassifierPhase),
            typeof(DefaultRazorDeclCSharpLoweringPhase));
    }

    [Fact]
    public void Execute_SkipsDocumentWithNoClassNode()
    {
        // Arrange
        var source = TestRazorSourceDocument.Create("@section Header { <p>Hello World</p> }");
        var codeDocument = ProjectEngine.CreateCodeDocument(source);

        var docuemntNode = new DocumentIntermediateNode();
        docuemntNode.Children.Add(new DirectiveIntermediateNode() { Directive = SectionDirective.Directive, });

        // Act
        ProjectEngine.ExecutePass<SectionDirectivePass>(codeDocument, docuemntNode);

        // Assert
        Children(
            docuemntNode,
            node => Assert.IsType<DirectiveIntermediateNode>(node));
    }

    [Fact]
    public void Execute_WrapsStatementInSectionNode()
    {
        // Arrange
        var content = "@section Header { <p>Hello World</p> }";
        var source = TestRazorSourceDocument.Create(content);
        var codeDocument = ProjectEngine.CreateCodeDocument(source);
        var processor = CreateCodeDocumentProcessor(codeDocument);

        // Act
        processor.ExecutePass<SectionDirectivePass>();

        // Assert
        var documentNode = processor.GetDocumentNode();

        Children(
            documentNode,
            node => Assert.IsType<NamespaceDeclarationIntermediateNode>(node));

        var @namespace = documentNode.Children[0];
        Children(
            @namespace,
            node => Assert.IsType<ClassDeclarationIntermediateNode>(node));

        var @class = @namespace.Children[0];
        var method = SingleChild<MethodDeclarationIntermediateNode>(@class);

        Children(
            method,
            node => Assert.IsType<DirectiveIntermediateNode>(node),
            node => Assert.IsType<SectionIntermediateNode>(node));

        var section = Assert.IsType<SectionIntermediateNode>(method.Children[1]);
        Assert.Equal("Header", section.SectionName);
        Children(section, c => Html(" <p>Hello World</p> ", c));
    }

    [Fact, WorkItem("https://github.com/dotnet/razor/issues/11273")]
    public void SectionDirective_IsRecognizedInLegacyFiles()
    {
        // Arrange
        var content = "@section Header { <p>Hello World</p> }";
        var source = TestRazorSourceDocument.Create(content, filePath: "test.cshtml", relativePath: "test.cshtml");
        
        // Act
        var codeDocument = ProjectEngine.Process(source, RazorFileKind.Legacy, [], tagHelpers: null, cancellationToken: TestContext.Current.CancellationToken);

        // Assert
        var syntaxTree = codeDocument.GetSyntaxTree();
        Assert.NotNull(syntaxTree);
        
        // The section directive should be recognized without errors
        var diagnostics = syntaxTree.Diagnostics;
        Assert.Empty(diagnostics);

        // Verify that a RazorDirective node for 'section' exists in the syntax tree
        var directiveNodes = syntaxTree.Root.DescendantNodes()
            .OfType<Microsoft.AspNetCore.Razor.Language.Syntax.RazorDirectiveSyntax>()
            .ToImmutableArray();

        Assert.Contains(directiveNodes, d => d.DirectiveDescriptor?.Directive == "section");
    }

    [Fact, WorkItem("https://github.com/dotnet/razor/issues/11273")]
    public void SectionDirective_IsNotRecognizedInComponentFiles()
    {
        // Arrange
        var content = "@section Header { <p>Hello World</p> }";
        var source = TestRazorSourceDocument.Create(content, filePath: "test.razor", relativePath: "test.razor");
        
        // Act
        var codeDocument = ProjectEngine.Process(source, RazorFileKind.Component, [], tagHelpers: null, cancellationToken: TestContext.Current.CancellationToken);

        // Assert
        var syntaxTree = codeDocument.GetSyntaxTree();
        Assert.NotNull(syntaxTree);
        
        // The section directive should NOT be recognized in component files.
        // Verify that no RazorDirective node for 'section' exists in the syntax tree
        var directiveNodes = syntaxTree.Root.DescendantNodes()
            .OfType<Microsoft.AspNetCore.Razor.Language.Syntax.RazorDirectiveSyntax>()
            .ToImmutableArray();
        
        Assert.DoesNotContain(directiveNodes, d => d.DirectiveDescriptor?.Directive == "section");
    }
}
