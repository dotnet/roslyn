// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Immutable;
using Roslyn.Test.Utilities;
using Xunit;

namespace Microsoft.AspNetCore.Razor.Language;

public class DefaultRazorProjectEngineIntegrationTest
{
    [Fact]
    public void Process_SetsOptions_Runtime()
    {
        // Arrange
        var projectItem = new TestRazorProjectItem("Index.cshtml");

        var projectEngine = RazorProjectEngine.Create(RazorConfiguration.Default, TestRazorProjectFileSystem.Empty);

        // Act
        var codeDocument = projectEngine.Process(projectItem, TestContext.Current.CancellationToken);

        // Assert
        var codeGenerationOptions = codeDocument.CodeGenerationOptions;
        Assert.NotNull(codeGenerationOptions);
        Assert.False(codeGenerationOptions.SuppressChecksum);
        Assert.False(codeGenerationOptions.SuppressMetadataAttributes);
    }

    [Fact]
    public void Process_GetsImportsFromFeature()
    {
        // Arrange
        var projectItem = new TestRazorProjectItem("Index.cshtml");

        var testImport = new TestRazorProjectItem("testvalue");
        var importFeature = new TestImportProjectFeature(testImport);

        var projectEngine = RazorProjectEngine.Create(RazorConfiguration.Default, TestRazorProjectFileSystem.Empty, builder =>
        {
            builder.SetImportFeature(importFeature);
        });

        // Act
        var codeDocument = projectEngine.Process(projectItem, TestContext.Current.CancellationToken);

        // Assert
        var import = Assert.Single(codeDocument.Imports);
        Assert.Equal("testvalue", import.FilePath);
    }

    [Fact]
    public void Process_GetsImportsFromFeature_MultipleFeatures()
    {
        // Arrange
        var projectItem = new TestRazorProjectItem("Index.cshtml");

        var testImport1 = new TestRazorProjectItem("testvalue1");
        var importFeature1 = new TestImportProjectFeature(testImport1);

        var testImport2 = new TestRazorProjectItem("testvalue2");
        var importFeature2 = new TestImportProjectFeature(testImport2);

        var projectEngine = RazorProjectEngine.Create(RazorConfiguration.Default, TestRazorProjectFileSystem.Empty, builder =>
        {
            builder.Features.Add(importFeature1);
            builder.Features.Add(importFeature2);
        });

        // Act
        var codeDocument = projectEngine.Process(projectItem, TestContext.Current.CancellationToken);

        // Assert
        Assert.Collection(codeDocument.Imports,
            i => Assert.Equal("testvalue1", i.FilePath),
            i => Assert.Equal("testvalue2", i.FilePath));
    }

    [Fact]
    public void Process_GeneratesCodeDocumentWithValidCSharpDocument()
    {
        // Arrange
        var projectItem = new TestRazorProjectItem("Index.cshtml");
        var projectEngine = RazorProjectEngine.Create(RazorConfiguration.Default, TestRazorProjectFileSystem.Empty);

        // Act
        var codeDocument = projectEngine.Process(projectItem, TestContext.Current.CancellationToken);

        // Assert
        var csharpDocument = codeDocument.GetRequiredImplCSharpDocument();
        Assert.NotNull(csharpDocument);
        Assert.Empty(csharpDocument.Diagnostics);
    }

    [Fact, WorkItem("https://github.com/dotnet/razor/issues/12810")]
    public void Process_EmptyOuterTag_DoesNotReportWarningAtRazorWarningLevel10()
    {
        // Arrange
        var projectItem = new TestRazorProjectItem("Index.cshtml")
        {
            Content = "@{<>foo</>}"
        };
        var configuration = RazorConfiguration.Default with { RazorWarningLevel = 10 };
        var projectEngine = RazorProjectEngine.Create(configuration, TestRazorProjectFileSystem.Empty);

        // Act
        var codeDocument = projectEngine.Process(projectItem, TestContext.Current.CancellationToken);

        // Assert
        Assert.Empty(codeDocument.GetRequiredImplCSharpDocument().Diagnostics);
    }

    [Fact, WorkItem("https://github.com/dotnet/razor/issues/12810")]
    public void Process_EmptyOuterTag_ReportsWarningAtRazorWarningLevel11()
    {
        // Arrange
        var projectItem = new TestRazorProjectItem("Index.cshtml")
        {
            Content = "@{<>foo</>}"
        };
        var configuration = RazorConfiguration.Default with { RazorWarningLevel = 11 };
        var projectEngine = RazorProjectEngine.Create(configuration, TestRazorProjectFileSystem.Empty);

        // Act
        var codeDocument = projectEngine.Process(projectItem, TestContext.Current.CancellationToken);

        // Assert
        var diagnostic = Assert.Single(codeDocument.GetRequiredImplCSharpDocument().Diagnostics);
        Assert.Equal("RZ1022", diagnostic.Id);
        Assert.Equal(RazorDiagnosticSeverity.Warning, diagnostic.Severity);
        Assert.Equal(11, diagnostic.WarningLevel);
    }

    [Fact]
    public void Process_WithImportsAndTagHelpers_SetsOnCodeDocument()
    {
        // Arrange
        var projectItem = new TestRazorProjectItem("Index.cshtml");
        var importItem = new TestRazorProjectItem("_import.cshtml");
        var expectedImports = ImmutableArray.Create(RazorSourceDocument.ReadFrom(importItem));
        TagHelperCollection expectedTagHelpers =
        [
            TagHelperDescriptorBuilder.CreateTagHelper("TestTagHelper", "TestAssembly").Build(),
            TagHelperDescriptorBuilder.CreateTagHelper("Test2TagHelper", "TestAssembly").Build(),
        ];

        var projectEngine = RazorProjectEngine.Create(RazorConfiguration.Default, TestRazorProjectFileSystem.Empty);

        // Act
        var codeDocument = projectEngine.Process(RazorSourceDocument.ReadFrom(projectItem), RazorFileKind.Legacy, expectedImports, expectedTagHelpers, TestContext.Current.CancellationToken);

        // Assert
        var tagHelpers = codeDocument.GetTagHelpers();
        Assert.Same(expectedTagHelpers, tagHelpers);
        Assert.Equal(expectedImports, codeDocument.Imports);
    }

    [Fact]
    public void Process_WithFileKind_SetsOnCodeDocument()
    {
        // Arrange
        var projectItem = new TestRazorProjectItem("Index.cshtml");

        var projectEngine = RazorProjectEngine.Create(RazorConfiguration.Default, TestRazorProjectFileSystem.Empty);

        // Act
        var codeDocument = projectEngine.Process(RazorSourceDocument.ReadFrom(projectItem), RazorFileKind.Legacy, importSources: default, tagHelpers: null, cancellationToken: TestContext.Current.CancellationToken);

        // Assert
        var actual = codeDocument.FileKind;
        Assert.Equal(RazorFileKind.Legacy, actual);
    }

    [Fact]
    public void Process_WithNullTagHelpers_SetsOnCodeDocument()
    {
        // Arrange
        var projectItem = new TestRazorProjectItem("Index.cshtml");

        var projectEngine = RazorProjectEngine.Create(RazorConfiguration.Default, TestRazorProjectFileSystem.Empty);

        // Act
        var codeDocument = projectEngine.Process(RazorSourceDocument.ReadFrom(projectItem), RazorFileKind.Legacy, importSources: default, tagHelpers: null, cancellationToken: TestContext.Current.CancellationToken);

        // Assert
        var tagHelpers = codeDocument.GetTagHelpers();
        Assert.Null(tagHelpers);
    }

    [Fact]
    public void Process_SetsNullTagHelpersOnCodeDocument()
    {
        // Arrange
        var projectItem = new TestRazorProjectItem("Index.cshtml");

        var projectEngine = RazorProjectEngine.Create(RazorConfiguration.Default, TestRazorProjectFileSystem.Empty);

        // Act
        var codeDocument = projectEngine.Process(projectItem, TestContext.Current.CancellationToken);

        // Assert
        var tagHelpers = codeDocument.GetTagHelpers();
        Assert.Null(tagHelpers);
    }

    [Fact]
    public void Process_SetsInferredFileKindOnCodeDocument_MvcFile()
    {
        // Arrange
        var projectItem = new TestRazorProjectItem("Index.cshtml");

        var projectEngine = RazorProjectEngine.Create(RazorConfiguration.Default, TestRazorProjectFileSystem.Empty);

        // Act
        var codeDocument = projectEngine.Process(projectItem, TestContext.Current.CancellationToken);

        // Assert
        var actual = codeDocument.FileKind;
        Assert.Equal(RazorFileKind.Legacy, actual);
    }

    [Fact]
    public void Process_SetsInferredFileKindOnCodeDocument_Component()
    {
        // Arrange
        var projectItem = new TestRazorProjectItem("Index.razor");

        var projectEngine = RazorProjectEngine.Create(RazorConfiguration.Default, TestRazorProjectFileSystem.Empty);

        // Act
        var codeDocument = projectEngine.Process(projectItem, TestContext.Current.CancellationToken);

        // Assert
        var actual = codeDocument.FileKind;
        Assert.Equal(RazorFileKind.Component, actual);
    }

    [Fact]
    public void Process_WithNullImports_SetsEmptyListOnCodeDocument()
    {
        // Arrange
        var projectItem = new TestRazorProjectItem("Index.cshtml");

        var projectEngine = RazorProjectEngine.Create(RazorConfiguration.Default, TestRazorProjectFileSystem.Empty);

        // Act
        var codeDocument = projectEngine.Process(RazorSourceDocument.ReadFrom(projectItem), RazorFileKind.Legacy, importSources: default, tagHelpers: null, cancellationToken: TestContext.Current.CancellationToken);

        // Assert
        Assert.Empty(codeDocument.Imports);
    }
}
