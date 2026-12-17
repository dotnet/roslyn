// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#if DEBUG
using System;
#endif
using System.Collections.Immutable;
using Microsoft.AspNetCore.Razor.Language;
using Microsoft.AspNetCore.Razor.Test.Common;
using Microsoft.CodeAnalysis.Remote.Razor.DocumentMapping;
using Microsoft.CodeAnalysis.Remote.Razor.ProjectSystem;
using Microsoft.CodeAnalysis.Text;
using Xunit;

namespace Microsoft.CodeAnalysis.Razor;

public class RazorDocumentMappingServiceTest(ITestOutputHelper testOutput) : ToolingTestBase(testOutput)
{
    private IDocumentMappingService CreateMappingService()
    {
        var snapshotManager = new RemoteSnapshotManager();
        return new DocumentMappingService(snapshotManager, LoggerFactory);
    }

    [Fact]
    public void TryMapToHostDocumentRange_Strict_StartOnlyMaps_ReturnsFalse()
    {
        // Arrange
        var service = CreateMappingService();
        var codeDoc = CreateCodeDocumentWithCSharpProjection(
            razorSource: "<p>@DateTime.Now</p>",
            projectedCSharpSource: "__o = DateTime.Now;",
            sourceMappings: [new SourceMapping(new SourceSpan(4, 12), new SourceSpan(6, 12))]);
        var projectedRange = new LinePositionSpan(new LinePosition(0, 10), new LinePosition(0, 19));

        // Act
        var result = service.TryMapToRazorDocumentRange(
            codeDoc.GetRequiredCSharpDocument(declarationDocument: false),
            projectedRange,
            MappingBehavior.Strict,
            out var originalRange);

        // Assert
        Assert.False(result);
        Assert.Equal(default, originalRange);
    }

    [Fact]
    public void TryMapToHostDocumentRange_Strict_EndOnlyMaps_ReturnsFalse()
    {
        // Arrange
        var service = CreateMappingService();
        var codeDoc = CreateCodeDocumentWithCSharpProjection(
            razorSource: "<p>@DateTime.Now</p>",
            projectedCSharpSource: "__o = DateTime.Now;",
            sourceMappings: [new SourceMapping(new SourceSpan(4, 12), new SourceSpan(6, 12))]);
        var projectedRange = new LinePositionSpan(new LinePosition(0, 0), new LinePosition(0, 12));

        // Act
        var result = service.TryMapToRazorDocumentRange(
            codeDoc.GetRequiredCSharpDocument(declarationDocument: false),
            projectedRange,
            MappingBehavior.Strict,
            out var originalRange);

        // Assert
        Assert.False(result);
        Assert.Equal(default, originalRange);
    }

    [Fact]
    public void TryMapToHostDocumentRange_Strict_StartAndEndMap_ReturnsTrue()
    {
        // Arrange
        var service = CreateMappingService();
        var codeDoc = CreateCodeDocumentWithCSharpProjection(
            razorSource: "<p>@DateTime.Now</p>",
            projectedCSharpSource: "__o = DateTime.Now;",
            sourceMappings: [new SourceMapping(new SourceSpan(4, 12), new SourceSpan(6, 12))]);
        var projectedRange = new LinePositionSpan(new LinePosition(0, 6), new LinePosition(0, 18));
        var expectedOriginalRange = new LinePositionSpan(new LinePosition(0, 4), new LinePosition(0, 16));

        // Act
        var result = service.TryMapToRazorDocumentRange(
            codeDoc.GetRequiredCSharpDocument(declarationDocument: false),
            projectedRange,
            MappingBehavior.Strict,
            out var originalRange);

        // Assert
        Assert.True(result);
        Assert.Equal(expectedOriginalRange, originalRange);
    }

    [Fact]
    public void TryMapToHostDocumentRange_Inclusive_DirectlyMaps_ReturnsTrue()
    {
        // Arrange
        var service = CreateMappingService();
        var codeDoc = CreateCodeDocumentWithCSharpProjection(
            razorSource: "<p>@DateTime.Now</p>",
            projectedCSharpSource: "__o = DateTime.Now;",
            sourceMappings: [new SourceMapping(new SourceSpan(4, 12), new SourceSpan(6, 12))]);
        var projectedRange = new LinePositionSpan(new LinePosition(0, 6), new LinePosition(0, 18));
        var expectedOriginalRange = new LinePositionSpan(new LinePosition(0, 4), new LinePosition(0, 16));

        // Act
        var result = service.TryMapToRazorDocumentRange(
            codeDoc.GetRequiredCSharpDocument(declarationDocument: false),
            projectedRange,
            MappingBehavior.Inclusive,
            out var originalRange);

        // Assert
        Assert.True(result);
        Assert.Equal(expectedOriginalRange, originalRange);
    }

    [Fact]
    public void TryMapToHostDocumentRange_Inclusive_StartSinglyIntersects_ReturnsTrue()
    {
        // Arrange
        var service = CreateMappingService();
        var codeDoc = CreateCodeDocumentWithCSharpProjection(
            razorSource: "<p>@DateTime.Now</p>",
            projectedCSharpSource: "__o = DateTime.Now;",
            sourceMappings: [new SourceMapping(new SourceSpan(4, 12), new SourceSpan(6, 12))]);
        var projectedRange = new LinePositionSpan(new LinePosition(0, 10), new LinePosition(0, 19));
        var expectedOriginalRange = new LinePositionSpan(new LinePosition(0, 4), new LinePosition(0, 16));

        // Act
        var result = service.TryMapToRazorDocumentRange(
            codeDoc.GetRequiredCSharpDocument(declarationDocument: false),
            projectedRange,
            MappingBehavior.Inclusive,
            out var originalRange);

        // Assert
        Assert.True(result);
        Assert.Equal(expectedOriginalRange, originalRange);
    }

    [Fact]
    public void TryMapToHostDocumentRange_Inclusive_EndSinglyIntersects_ReturnsTrue()
    {
        // Arrange
        var service = CreateMappingService();
        var codeDoc = CreateCodeDocumentWithCSharpProjection(
            razorSource: "<p>@DateTime.Now</p>",
            projectedCSharpSource: "__o = DateTime.Now;",
            sourceMappings: [new SourceMapping(new SourceSpan(4, 12), new SourceSpan(6, 12))]);
        var projectedRange = new LinePositionSpan(new LinePosition(0, 0), new LinePosition(0, 10));
        var expectedOriginalRange = new LinePositionSpan(new LinePosition(0, 4), new LinePosition(0, 16));

        // Act
        var result = service.TryMapToRazorDocumentRange(
            codeDoc.GetRequiredCSharpDocument(declarationDocument: false),
            projectedRange,
            MappingBehavior.Inclusive,
            out var originalRange);

        // Assert
        Assert.True(result);
        Assert.Equal(expectedOriginalRange, originalRange);
    }

    [Fact]
    public void TryMapToHostDocumentRange_Inclusive_StartDoublyIntersects_ReturnsFalse()
    {
        // Arrange
        var service = CreateMappingService();
        var codeDoc = CreateCodeDocumentWithCSharpProjection(
            razorSource: "<p>@DateTime.Now</p>",
            projectedCSharpSource: "__o = DateTime.Now;",
            sourceMappings: [
                new SourceMapping(new SourceSpan(4, 8), new SourceSpan(6, 8)), // DateTime
                new SourceMapping(new SourceSpan(12, 4), new SourceSpan(14, 4)) // .Now
            ]);
        var projectedRange = new LinePositionSpan(new LinePosition(0, 14), new LinePosition(0, 19));

        // Act
        var result = service.TryMapToRazorDocumentRange(
            codeDoc.GetRequiredCSharpDocument(declarationDocument: false),
            projectedRange,
            MappingBehavior.Inclusive,
            out var originalRange);

        // Assert
        Assert.False(result);
        Assert.Equal(default, originalRange);
    }

    [Fact]
    public void TryMapToHostDocumentRange_Inclusive_EndDoublyIntersects_ReturnsFalse()
    {
        // Arrange
        var service = CreateMappingService();
        var codeDoc = CreateCodeDocumentWithCSharpProjection(
            razorSource: "<p>@DateTime.Now</p>",
            projectedCSharpSource: "__o = DateTime.Now;",
            sourceMappings: [
                new SourceMapping(new SourceSpan(4, 8), new SourceSpan(6, 8)), // DateTime
                new SourceMapping(new SourceSpan(12, 4), new SourceSpan(14, 4)) // .Now
            ]);
        var projectedRange = new LinePositionSpan(new LinePosition(0, 0), new LinePosition(0, 14));

        // Act
        var result = service.TryMapToRazorDocumentRange(
            codeDoc.GetRequiredCSharpDocument(declarationDocument: false),
            projectedRange,
            MappingBehavior.Inclusive,
            out var originalRange);

        // Assert
        Assert.False(result);
        Assert.Equal(default, originalRange);
    }

    [Fact]
    public void TryMapToHostDocumentRange_Inclusive_OverlapsSingleMapping_ReturnsTrue()
    {
        // Arrange
        var service = CreateMappingService();
        var codeDoc = CreateCodeDocumentWithCSharpProjection(
            razorSource: "<p>@DateTime.Now</p>",
            projectedCSharpSource: "__o = DateTime.Now;",
            sourceMappings: [new SourceMapping(new SourceSpan(4, 12), new SourceSpan(6, 12))]);
        var projectedRange = new LinePositionSpan(new LinePosition(0, 0), new LinePosition(0, 19));
        var expectedOriginalRange = new LinePositionSpan(new LinePosition(0, 4), new LinePosition(0, 16));

        // Act
        var result = service.TryMapToRazorDocumentRange(
            codeDoc.GetRequiredCSharpDocument(declarationDocument: false),
            projectedRange,
            MappingBehavior.Inclusive,
            out var originalRange);

        // Assert
        Assert.True(result);
        Assert.Equal(expectedOriginalRange, originalRange);
    }

    [Fact]
    public void TryMapToHostDocumentRange_Inclusive_OverlapsTwoMappings_ReturnsFalse()
    {
        // Arrange
        var service = CreateMappingService();
        var codeDoc = CreateCodeDocumentWithCSharpProjection(
            razorSource: "<p>@DateTime.Now</p>",
            projectedCSharpSource: "__o = DateTime.Now;",
            sourceMappings: [
                new SourceMapping(new SourceSpan(4, 8), new SourceSpan(6, 8)), // DateTime
                new SourceMapping(new SourceSpan(12, 4), new SourceSpan(14, 4)) // .Now
            ]);
        var projectedRange = new LinePositionSpan(new LinePosition(0, 0), new LinePosition(0, 19));

        // Act
        var result = service.TryMapToRazorDocumentRange(
            codeDoc.GetRequiredCSharpDocument(declarationDocument: false),
            projectedRange,
            MappingBehavior.Inclusive,
            out var originalRange);

        // Assert
        Assert.False(result);
        Assert.Equal(default, originalRange);
    }

    [Fact]
    public void TryMapToHostDocumentRange_Inferred_DirectlyMaps_ReturnsTrue()
    {
        // Arrange
        var service = CreateMappingService();
        var codeDoc = CreateCodeDocumentWithCSharpProjection(
            razorSource: "<p>@DateTime.Now</p>",
            projectedCSharpSource: "__o = DateTime.Now;",
            sourceMappings: [new SourceMapping(new SourceSpan(4, 12), new SourceSpan(6, 12))]);
        var projectedRange = new LinePositionSpan(new LinePosition(0, 6), new LinePosition(0, 18));
        var expectedOriginalRange = new LinePositionSpan(new LinePosition(0, 4), new LinePosition(0, 16));

        // Act
        var result = service.TryMapToRazorDocumentRange(
            codeDoc.GetRequiredCSharpDocument(declarationDocument: false),
            projectedRange,
            MappingBehavior.Inferred,
            out var originalRange);

        // Assert
        Assert.True(result);
        Assert.Equal(expectedOriginalRange, originalRange);
    }

    [Fact]
    public void TryMapToHostDocumentRange_Inferred_BeginningOfDocAndProjection_ReturnsFalse()
    {
        // Arrange
        var service = CreateMappingService();
        var codeDoc = CreateCodeDocumentWithCSharpProjection(
            razorSource: "@<unclosed></unclosed><p>@DateTime.Now</p>",
            projectedCSharpSource: "(__builder) => { };__o = DateTime.Now;",
            sourceMappings: [new SourceMapping(new SourceSpan(26, 12), new SourceSpan(25, 12))]);
        var projectedRange = new LinePositionSpan(new LinePosition(0, 0), new LinePosition(0, 19));

        // Act
        var result = service.TryMapToRazorDocumentRange(
            codeDoc.GetRequiredCSharpDocument(declarationDocument: false),
            projectedRange,
            MappingBehavior.Inferred,
            out var originalRange);

        // Assert
        Assert.False(result);
        Assert.Equal(default, originalRange);
    }

    [Fact]
    public void TryMapToHostDocumentRange_Inferred_InBetweenProjections_ReturnsTrue()
    {
        // Arrange
        var service = CreateMappingService();
        var codeDoc = CreateCodeDocumentWithCSharpProjection(
            razorSource: "@{ var abc = @<unclosed></unclosed> }",
            projectedCSharpSource: " var abc =  (__builder) => { } ",
            sourceMappings: [
                new SourceMapping(new SourceSpan(2, 11), new SourceSpan(0, 11)),
                new SourceMapping(new SourceSpan(35, 1), new SourceSpan(30, 1))
            ]);
        var projectedRange = new LinePositionSpan(new LinePosition(0, 12), new LinePosition(0, 29));
        var expectedOriginalRange = new LinePositionSpan(new LinePosition(0, 13), new LinePosition(0, 35));

        // Act
        var result = service.TryMapToRazorDocumentRange(
            codeDoc.GetRequiredCSharpDocument(declarationDocument: false),
            projectedRange,
            MappingBehavior.Inferred,
            out var originalRange);

        // Assert
        Assert.True(result);
        Assert.Equal(expectedOriginalRange, originalRange);
    }

    [Fact]
    public void TryMapToHostDocumentRange_Inferred_InBetweenProjectionAndEndOfDoc_ReturnsTrue()
    {
        // Arrange
        var service = CreateMappingService();
        var codeDoc = CreateCodeDocumentWithCSharpProjection(
            razorSource: "@{ var abc = @<unclosed></unclosed>",
            projectedCSharpSource: " var abc =  (__builder) => { }",
            sourceMappings: [new SourceMapping(new SourceSpan(2, 11), new SourceSpan(0, 11))]);
        var projectedRange = new LinePositionSpan(new LinePosition(0, 12), new LinePosition(0, 29));
        var expectedOriginalRange = new LinePositionSpan(new LinePosition(0, 13), new LinePosition(0, 35));

        // Act
        var result = service.TryMapToRazorDocumentRange(
            codeDoc.GetRequiredCSharpDocument(declarationDocument: false),
            projectedRange,
            MappingBehavior.Inferred,
            out var originalRange);

        // Assert
        Assert.True(result);
        Assert.Equal(expectedOriginalRange, originalRange);
    }

    [Fact]
    public void TryMapToHostDocumentRange_Inferred_OutsideDoc_ReturnsFalse()
    {
        // Arrange
        var service = CreateMappingService();
        var codeDoc = CreateCodeDocumentWithCSharpProjection(
            razorSource: "@{ var abc = @<unclosed></unclosed>",
            projectedCSharpSource: " var abc =  (__builder) => { }",
            sourceMappings: [new SourceMapping(new SourceSpan(2, 11), new SourceSpan(0, 11))]);
        var projectedRange = new LinePositionSpan(new LinePosition(2, 12), new LinePosition(2, 29));

        // Act
        var result = service.TryMapToRazorDocumentRange(
            codeDoc.GetRequiredCSharpDocument(declarationDocument: false),
            projectedRange,
            MappingBehavior.Inferred,
            out _);

        // Assert
        Assert.False(result);
    }

    [Fact]
    public void TryMapToHostDocumentRange_Inferred_OutOfOrderMappings_DoesNotThrow()
    {
        // Real world repo is something like:
        //
        // <Component1>
        //    @if (true)
        //    {
        //        <Component2 att="val"
        //                    onclick="() => thing()""    <-- note double quotes
        //                    att2="val" />
        //    }
        // </Component1>
        //
        // Ends up with an unterminated string in the generated code, and a "missing }" diagnostic
        // that has some very strange mappings!

        // Arrange
        var service = CreateMappingService();
        var codeDoc = CreateCodeDocumentWithCSharpProjection(
            razorSource: "@{ var abc = @<unclosed></unclosed>",
            projectedCSharpSource: " var abc =  (__builder) => { }",
            sourceMappings: [new(new(30, 1), new(2, 1)), new(new(28, 2), new(30, 2))]);
        var projectedRange = new LinePositionSpan(new LinePosition(0, 25), new LinePosition(0, 25));

        // Act
        var result = service.TryMapToRazorDocumentRange(
            codeDoc.GetRequiredCSharpDocument(declarationDocument: false),
            projectedRange,
            MappingBehavior.Inferred,
            out var originalRange);

        // Assert
        // We're really just happy this doesn't throw an exception. The behavior is to map to the end of the file
        Assert.True(result);
        Assert.Equal(0, originalRange.Start.Line);
        Assert.Equal(31, originalRange.Start.Character);
        Assert.Equal(0, originalRange.End.Line);
        Assert.Equal(35, originalRange.End.Character);
    }

    [Fact]
    public void TryMapToGeneratedDocumentPosition_NotMatchingAnyMapping()
    {
        // Arrange
        var service = CreateMappingService();
        var codeDoc = CreateCodeDocumentWithCSharpProjection(
            razorSource: "test razor source",
            projectedCSharpSource: "test C# source",
            sourceMappings: [new SourceMapping(new SourceSpan(2, 100), new SourceSpan(0, 100))]);

        // Act
        var result = service.TryMapToCSharpDocumentPosition(
            codeDoc.GetRequiredCSharpDocument(declarationDocument: false),
            razorIndex: 1,
            out _,
            out _);

        // Assert
        Assert.False(result);
    }

    [Fact]
    public void TryMapToGeneratedDocumentPosition_CSharp_OnLeadingEdge()
    {
        // Arrange
        var service = CreateMappingService();
        var codeDoc = CreateCodeDocumentWithCSharpProjection(
            razorSource: "Line 1\nLine 2 @{ var abc;\nvar def; }",
            projectedCSharpSource: "\n// Prefix\n var abc;\nvar def; \n// Suffix",
            sourceMappings: [
                new SourceMapping(new SourceSpan(0, 1), new SourceSpan(0, 1)),
                new SourceMapping(new SourceSpan(16, 19), new SourceSpan(11, 19))
            ]);

        // Act
        var result = service.TryMapToCSharpDocumentPosition(
            codeDoc.GetRequiredCSharpDocument(declarationDocument: false),
            razorIndex: 16,
            out var projectedPosition,
            out var projectedPositionIndex);

        Assert.True(result);
        Assert.Equal(2, projectedPosition.Line);
        Assert.Equal(0, projectedPosition.Character);
        Assert.Equal(11, projectedPositionIndex);
    }

    [Fact]
    public void TryMapToGeneratedDocumentPosition_CSharp_InMiddle()
    {
        // Arrange
        var service = CreateMappingService();
        var codeDoc = CreateCodeDocumentWithCSharpProjection(
            razorSource: "Line 1\nLine 2 @{ var abc;\nvar def; }",
            projectedCSharpSource: "\n// Prefix\n var abc;\nvar def; \n// Suffix",
            sourceMappings: [
                new SourceMapping(new SourceSpan(0, 1), new SourceSpan(0, 1)),
                new SourceMapping(new SourceSpan(16, 19), new SourceSpan(11, 19))
            ]);

        // Act & Assert
        var result = service.TryMapToCSharpDocumentPosition(
            codeDoc.GetRequiredCSharpDocument(declarationDocument: false),
            razorIndex: 28,
            out var projectedPosition,
            out var projectedPositionIndex);

        Assert.True(result);
        Assert.Equal(3, projectedPosition.Line);
        Assert.Equal(2, projectedPosition.Character);
        Assert.Equal(23, projectedPositionIndex);
    }

    [Fact]
    public void TryMapToGeneratedDocumentPosition_CSharp_OnTrailingEdge()
    {
        // Arrange
        var service = CreateMappingService();
        var codeDoc = CreateCodeDocumentWithCSharpProjection(
            razorSource: "Line 1\nLine 2 @{ var abc;\nvar def; }",
            projectedCSharpSource: "\n// Prefix\n var abc;\nvar def; \n// Suffix",
            sourceMappings: [
                new SourceMapping(new SourceSpan(0, 1), new SourceSpan(0, 1)),
                new SourceMapping(new SourceSpan(16, 19), new SourceSpan(11, 19))
            ]);

        // Act & Assert
        var result = service.TryMapToCSharpDocumentPosition(
            codeDoc.GetRequiredCSharpDocument(declarationDocument: false),
            razorIndex: 35,
            out var projectedPosition,
            out var projectedPositionIndex);

        Assert.True(result);
        Assert.Equal(3, projectedPosition.Line);
        Assert.Equal(9, projectedPosition.Character);
        Assert.Equal(30, projectedPositionIndex);
    }

    [Fact]
    public void TryMapToCSharpDocumentLinePosition_SelectsImplementationOrDeclaration()
    {
        var service = CreateMappingService();
        var codeDocument = CreateCodeDocumentWithCSharpProjection(
            razorSource: "foo",
            projectedCSharpSource: "\nfoo",
            sourceMappings: [new SourceMapping(new SourceSpan(0, 3), new SourceSpan(1, 3))]);
        var declDocument = TestRazorCSharpDocument.Create(
            codeDocument,
            "\n\nfoo",
            [new SourceMapping(new SourceSpan(0, 3), new SourceSpan(2, 3))]);
        codeDocument = codeDocument.WithDeclCSharpDocument(declDocument);

        Assert.True(service.TryMapToCSharpDocumentLinePosition(codeDocument, 0, out var position, out var index, out var inDeclDocument));
        Assert.Equal(new LinePosition(1, 0), position);
        Assert.Equal(1, index);
        Assert.False(inDeclDocument);

        var implDocument = TestRazorCSharpDocument.Create(codeDocument, "\nfoo", sourceMappings: []);
        codeDocument = codeDocument.WithImplCSharpDocument(implDocument);

        Assert.True(service.TryMapToCSharpDocumentLinePosition(codeDocument, 0, out position, out index, out inDeclDocument));
        Assert.Equal(new LinePosition(2, 0), position);
        Assert.Equal(2, index);
        Assert.True(inDeclDocument);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TryMapToCSharpDocumentLinePosition_UnmappedPosition_PreservesFailureOutputs(bool hasDeclarationDocument)
    {
        var service = CreateMappingService();
        var codeDocument = CreateCodeDocumentWithCSharpProjection("foo", "\nfoo", []);
        if (hasDeclarationDocument)
        {
            codeDocument = codeDocument.WithDeclCSharpDocument(
                TestRazorCSharpDocument.Create(codeDocument, "\n\nfoo", sourceMappings: []));
        }

        Assert.False(service.TryMapToCSharpDocumentLinePosition(codeDocument, 1, out var position, out var index, out var inDeclDocument));
        Assert.Equal(default, position);
        Assert.Equal(default, index);
        Assert.True(inDeclDocument);
    }

    [Fact]
    public void TryMapToHostDocumentPosition_NotMatchingAnyMapping()
    {
        // Arrange
        var service = CreateMappingService();
        var codeDoc = CreateCodeDocumentWithCSharpProjection(
            razorSource: "test razor source",
            projectedCSharpSource: "projectedCSharpSource: test C# source",
            sourceMappings: [new SourceMapping(new SourceSpan(2, 100), new SourceSpan(2, 100))]);

        // Act
        var result = service.TryMapToRazorDocumentPosition(
            codeDoc.GetRequiredCSharpDocument(declarationDocument: false),
            csharpIndex: 1,
            out _,
            out _);

        // Assert
        Assert.False(result);
    }

    [Fact]
    public void TryMapToHostDocumentPosition_CSharp_OnLeadingEdge()
    {
        // Arrange
        var service = CreateMappingService();
        var codeDoc = CreateCodeDocumentWithCSharpProjection(
            razorSource: "Line 1\nLine 2 @{ var abc;\nvar def; }",
            projectedCSharpSource: "\n// Prefix\n var abc;\nvar def; \n// Suffix",
            sourceMappings: [
                new SourceMapping(new SourceSpan(0, 1), new SourceSpan(0, 1)),
                new SourceMapping(new SourceSpan(16, 19), new SourceSpan(11, 19))
            ]);

        // Act & Assert
        var result = service.TryMapToRazorDocumentPosition(
            codeDoc.GetRequiredCSharpDocument(declarationDocument: false),
            csharpIndex: 11, // @{|
            out var hostDocumentPosition,
            out var razorIndex);

        Assert.True(result);
        Assert.Equal(1, hostDocumentPosition.Line);
        Assert.Equal(9, hostDocumentPosition.Character);
        Assert.Equal(16, razorIndex);
    }

    [Fact]
    public void TryMapToHostDocumentPosition_CSharp_InMiddle()
    {
        // Arrange
        var service = CreateMappingService();
        var codeDoc = CreateCodeDocumentWithCSharpProjection(
            razorSource: "Line 1\nLine 2 @{ var abc;\nvar def; }",
            projectedCSharpSource: "\n// Prefix\n var abc;\nvar def; \n// Suffix",
            sourceMappings: [
                new SourceMapping(new SourceSpan(0, 1), new SourceSpan(0, 1)),
                new SourceMapping(new SourceSpan(16, 19), new SourceSpan(11, 19))
            ]);

        // Act & Assert
        var result = service.TryMapToRazorDocumentPosition(
            codeDoc.GetRequiredCSharpDocument(declarationDocument: false),
            csharpIndex: 21, // |var def
            out var hostDocumentPosition,
            out var razorIndex);

        Assert.True(result);
        Assert.Equal(2, hostDocumentPosition.Line);
        Assert.Equal(0, hostDocumentPosition.Character);
        Assert.Equal(26, razorIndex);
    }

    [Fact]
    public void TryMapToHostDocumentPosition_CSharp_OnTrailingEdge()
    {
        // Arrange
        var service = CreateMappingService();
        var codeDoc = CreateCodeDocumentWithCSharpProjection(
            razorSource: "Line 1\nLine 2 @{ var abc;\nvar def; }",
            projectedCSharpSource: "\n// Prefix\n var abc;\nvar def; \n// Suffix",
            sourceMappings: [
                new SourceMapping(new SourceSpan(0, 1), new SourceSpan(0, 1)),
                new SourceMapping(new SourceSpan(16, 19), new SourceSpan(11, 19))
            ]);

        // Act & Assert
        var result = service.TryMapToRazorDocumentPosition(
            codeDoc.GetRequiredCSharpDocument(declarationDocument: false),
            csharpIndex: 30, // def; |}
            out var hostDocumentPosition,
            out var razorIndex);

        Assert.True(result);
        Assert.Equal(2, hostDocumentPosition.Line);
        Assert.Equal(9, hostDocumentPosition.Character);
        Assert.Equal(35, razorIndex);
    }

    [Fact]
    public void TryMapToGeneratedDocumentRange_CSharp()
    {
        // Arrange
        var service = CreateMappingService();
        var codeDoc = CreateCodeDocumentWithCSharpProjection(
            razorSource: "Line 1\nLine 2 @{ var abc;\nvar def; }",
            projectedCSharpSource: "\n// Prefix\n var abc;\nvar def; \n// Suffix",
            sourceMappings: [
                new SourceMapping(new SourceSpan(0, 1), new SourceSpan(0, 1)),
                new SourceMapping(new SourceSpan(16, 19), new SourceSpan(11, 19))
            ]);
        var range = new LinePositionSpan(new LinePosition(1, 10), new LinePosition(1, 13));

        // Act & Assert
        var result = service.TryMapToCSharpDocumentRange(
            codeDoc.GetRequiredCSharpDocument(declarationDocument: false),
            range, // |var| abc
            out var projectedRange);

        Assert.True(result);
        Assert.Equal(2, projectedRange.Start.Line);
        Assert.Equal(1, projectedRange.Start.Character);
        Assert.Equal(2, projectedRange.End.Line);
        Assert.Equal(4, projectedRange.End.Character);
    }

    [Fact]
    public void TryMapToGeneratedDocumentRange_CSharp_OneLine()
    {
        // Arrange
        var service = CreateMappingService();
        var codeDoc = CreateCodeDocumentWithCSharpProjection(
            razorSource: "@{ a; }",
            projectedCSharpSource: "1\n2 a; ",
            sourceMappings: [
                new SourceMapping(new SourceSpan(2, 4), new SourceSpan(3, 4)),
            ]);
        var range = new LinePositionSpan(new LinePosition(0, 3), new LinePosition(0, 5));

        // Act & Assert
        var result = service.TryMapToCSharpDocumentRange(
            codeDoc.GetRequiredCSharpDocument(declarationDocument: false),
            range, // |a;|
            out var projectedRange);

        Assert.True(result);
        Assert.Equal("(1,2)-(1,4)", projectedRange.ToString());
    }

    [Fact]
    public void TryMapToGeneratedDocumentRange_CSharp_TwoLines()
    {
        // Arrange
        var service = CreateMappingService();
        var codeDoc = CreateCodeDocumentWithCSharpProjection(
            razorSource: "@{ a\n; }",
            projectedCSharpSource: "1\n2 a\n; ",
            sourceMappings: [
                new SourceMapping(new SourceSpan(2, 5), new SourceSpan(3, 5)),
            ]);
        var range = new LinePositionSpan(new LinePosition(0, 3), new LinePosition(1, 2));

        // Act & Assert
        var result = service.TryMapToCSharpDocumentRange(
            codeDoc.GetRequiredCSharpDocument(declarationDocument: false),
            range, // |a\n;|
            out var projectedRange);

        Assert.True(result);
        Assert.Equal("(1,2)-(2,2)", projectedRange.ToString());
    }

    [Fact]
    public void TryMapToGeneratedDocumentRange_CSharp_ThreeLines()
    {
        // Arrange
        var service = CreateMappingService();
        var codeDoc = CreateCodeDocumentWithCSharpProjection(
            razorSource: "@{ a\n\n; }",
            projectedCSharpSource: "1\n2 a\n\n; ",
            sourceMappings: [
                new SourceMapping(new SourceSpan(2, 6), new SourceSpan(3, 6)),
            ]);
        var range = new LinePositionSpan(new LinePosition(0, 3), new LinePosition(2, 2));

        // Act & Assert
        var result = service.TryMapToCSharpDocumentRange(
            codeDoc.GetRequiredCSharpDocument(declarationDocument: false),
            range, // |a\n\n;|
            out var projectedRange);

        Assert.True(result);
        Assert.Equal("(1,2)-(3,2)", projectedRange.ToString());
    }

    [Fact]
    public void TryMapToGeneratedDocumentRange_CSharp_MissingSourceMappings()
    {
        // Arrange
        var service = CreateMappingService();
        var codeDoc = CreateCodeDocumentWithCSharpProjection(
            razorSource: "Line 1\nLine 2 @{ var abc;\nvar def; }",
            projectedCSharpSource: "\n// Prefix\n var abc;\nvar def; \n// Suffix",
            sourceMappings: [new SourceMapping(new SourceSpan(0, 1), new SourceSpan(0, 1))]);
        var range = new LinePositionSpan(new LinePosition(1, 10), new LinePosition(1, 13));

        // Act
        var result = service.TryMapToCSharpDocumentRange(
            codeDoc.GetRequiredCSharpDocument(declarationDocument: false),
            range, // |var| abc
            out _);

        // Assert
        Assert.False(result);
    }

    [Fact]
    public void TryMapToGeneratedDocumentRange_CSharp_End_LessThan_Start()
    {
        // Arrange
        var service = CreateMappingService();
        var codeDoc = CreateCodeDocumentWithCSharpProjection(
            razorSource: "Line 1\nLine 2 @{ var abc;\nvar def; }",
            projectedCSharpSource: "\n// Prefix\n var abc;\nvar def; \n// Suffix",
            sourceMappings: [
                new SourceMapping(new SourceSpan(0, 1), new SourceSpan(0, 1)),
                new SourceMapping(new SourceSpan(19, 10), new SourceSpan(5, 10)),
                new SourceMapping(new SourceSpan(16, 3), new SourceSpan(11, 3))
            ]);
        var range = new LinePositionSpan(new LinePosition(1, 10), new LinePosition(1, 13));

        // Act
        var result = service.TryMapToCSharpDocumentRange(
            codeDoc.GetRequiredCSharpDocument(declarationDocument: false),
            range, // |var| abc
            out _);

        // Assert
        Assert.False(result);
    }

    [Fact]
    public void RazorCSharpDocument_Constructor_WhenMappingsNotOrderedByGeneratedSpans()
    {
        // Arrange
        var razorSource = "Line 1\nLine 2 @{ var abc;\nvar def; }";
        var projectedCSharpSource = "\n// Prefix\n var abc;\nvar def; \n// Suffix";
        var sourceDocument = TestRazorSourceDocument.Create(razorSource);
        var projectEngine = RazorProjectEngine.Create(builder =>
        {
            builder.ConfigureParserOptions(builder =>
            {
                builder.UseRoslynTokenizer = true;
            });
        });

        var codeDocument = projectEngine.Process(sourceDocument, RazorFileKind.Legacy, importSources: default, tagHelpers: [], cancellationToken: DisposalToken);
        ImmutableArray<SourceMapping> sourceMappings = [
            new SourceMapping(new SourceSpan(0, 1), new SourceSpan(0, 1)),
            new SourceMapping(new SourceSpan(16, 3), new SourceSpan(11, 3)),
            new SourceMapping(new SourceSpan(19, 10), new SourceSpan(5, 10))
        ];

        // Act/Assert
#if DEBUG
        Assert.Throws<Xunit.Sdk.TraceAssertException>(() =>
        {
            _ = TestRazorCSharpDocument.Create(
                codeDocument,
                projectedCSharpSource,
                sourceMappings);
        });
#else
        var doc = TestRazorCSharpDocument.Create(
                codeDocument,
                projectedCSharpSource,
                sourceMappings);

        Assert.NotStrictEqual(doc.SourceMappingsSortedByOriginal, sourceMappings);
#endif
    }

    private static RazorCodeDocument CreateCodeDocumentWithCSharpProjection(string razorSource, string projectedCSharpSource, ImmutableArray<SourceMapping> sourceMappings)
    {
        var sourceDocument = TestRazorSourceDocument.Create(razorSource);
        var projectEngine = RazorProjectEngine.Create(builder =>
        {
            builder.ConfigureParserOptions(builder =>
            {
                builder.UseRoslynTokenizer = true;
            });
        });

        var codeDocument = projectEngine.Process(sourceDocument, RazorFileKind.Legacy, importSources: default, tagHelpers: []);

        var csharpDocument = TestRazorCSharpDocument.Create(
            codeDocument,
            projectedCSharpSource,
            sourceMappings);
        codeDocument = codeDocument.WithImplCSharpDocument(csharpDocument);

        return codeDocument;
    }
}
