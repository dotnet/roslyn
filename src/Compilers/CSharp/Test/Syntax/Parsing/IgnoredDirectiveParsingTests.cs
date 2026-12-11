// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Linq;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.CSharp.Test.Utilities;
using Microsoft.CodeAnalysis.Test.Utilities;
using Roslyn.Test.Utilities;
using Xunit;
using Xunit.Abstractions;

namespace Microsoft.CodeAnalysis.CSharp.UnitTests;

public sealed class IgnoredDirectiveParsingTests(ITestOutputHelper output) : ParsingTests(output)
{
    private const string FeatureName = CodeAnalysis.Feature.FileBasedProgram;

    [Theory, CombinatorialData]
    public void FeatureFlag(bool script)
    {
        var options = script ? TestOptions.Script : TestOptions.Regular;

        var source = """
            #!xyz
            #:name value
            """;

        var expectedDiagnostics = script
            ? new[]
            {
                // (2,2): error CS9282: '#:' directives can be only used in file-based programs ('-features:FileBasedProgram')
                // #:name value
                Diagnostic(ErrorCode.ERR_PPIgnoredNeedsFileBasedProgram, ":").WithLocation(2, 2)
            }
            : new[]
            {
                // (1,2): error CS9314: '#!' directives can be only used in scripts or file-based programs
                // #!xyz
                Diagnostic(ErrorCode.ERR_PPShebangInProjectBasedProgram, "!").WithLocation(1, 2),
                // (2,2): error CS9282: '#:' directives can be only used in file-based programs ('-features:FileBasedProgram')
                // #:name value
                Diagnostic(ErrorCode.ERR_PPIgnoredNeedsFileBasedProgram, ":").WithLocation(2, 2)
            };

        VerifyTrivia();
        UsingTree(source, options, expectedDiagnostics);

        N(SyntaxKind.CompilationUnit);
        {
            N(SyntaxKind.EndOfFileToken);
            {
                L(SyntaxKind.ShebangDirectiveTrivia);
                {
                    N(SyntaxKind.HashToken);
                    N(SyntaxKind.ExclamationToken);
                    N(SyntaxKind.StringLiteralToken, "xyz");
                    N(SyntaxKind.EndOfDirectiveToken);
                    {
                        T(SyntaxKind.EndOfLineTrivia, "\n");
                    }
                }
                L(SyntaxKind.IgnoredDirectiveTrivia);
                {
                    N(SyntaxKind.HashToken);
                    N(SyntaxKind.ColonToken);
                    N(SyntaxKind.StringLiteralToken, "name value");
                    N(SyntaxKind.EndOfDirectiveToken);
                }
            }
        }
        EOF();

        UsingTree(source, options.WithFeature(FeatureName));

        N(SyntaxKind.CompilationUnit);
        {
            N(SyntaxKind.EndOfFileToken);
            {
                L(SyntaxKind.ShebangDirectiveTrivia);
                {
                    N(SyntaxKind.HashToken);
                    N(SyntaxKind.ExclamationToken);
                    N(SyntaxKind.StringLiteralToken, "xyz");
                    N(SyntaxKind.EndOfDirectiveToken);
                    {
                        T(SyntaxKind.EndOfLineTrivia, "\n");
                    }
                }
                L(SyntaxKind.IgnoredDirectiveTrivia);
                {
                    N(SyntaxKind.HashToken);
                    N(SyntaxKind.ColonToken);
                    N(SyntaxKind.StringLiteralToken, "name value");
                    N(SyntaxKind.EndOfDirectiveToken);
                }
            }
        }
        EOF();
    }

    [Fact]
    public void Semantics()
    {
        var source = """
            #!xyz
            #:name value
            System.Console.WriteLine(123);
            """;
        CompileAndVerify(source,
            parseOptions: TestOptions.Regular.WithFeature(FeatureName),
            expectedOutput: "123").VerifyDiagnostics();
    }

    [Fact]
    public void Api()
    {
        var source = """
            #:abc
            """;
        var root = SyntaxFactory.ParseCompilationUnit(source, options: TestOptions.Regular.WithFeature(FeatureName));
        var trivia = root.EndOfFileToken.GetLeadingTrivia().Single();
        Assert.Equal(SyntaxKind.IgnoredDirectiveTrivia, trivia.Kind());
        Assert.True(SyntaxFacts.IsPreprocessorDirective(trivia.Kind()));
        Assert.True(SyntaxFacts.IsTrivia(trivia.Kind()));
        var structure = (IgnoredDirectiveTriviaSyntax)trivia.GetStructure()!;
        Assert.Equal(":", structure.DirectiveNameToken.ToFullString());
        Assert.Empty(structure.EndOfDirectiveToken.GetLeadingTrivia());
        var content = structure.Content;
        Assert.Equal(SyntaxKind.StringLiteralToken, content.Kind());
        Assert.Equal("abc", content.ToString());
        trivia.GetDiagnostics().Verify();
    }

    [Fact]
    public void Api_Diagnostics()
    {
        var source = """
            #if X
            #endif
            #:abc
            """;
        var root = SyntaxFactory.ParseCompilationUnit(source, options: TestOptions.Regular.WithFeature(FeatureName));
        var trivia = root.EndOfFileToken.GetLeadingTrivia().Last();
        Assert.Equal(SyntaxKind.IgnoredDirectiveTrivia, trivia.Kind());
        Assert.True(SyntaxFacts.IsPreprocessorDirective(trivia.Kind()));
        Assert.True(SyntaxFacts.IsTrivia(trivia.Kind()));
        var structure = (IgnoredDirectiveTriviaSyntax)trivia.GetStructure()!;
        Assert.Equal(":", structure.DirectiveNameToken.ToFullString());
        Assert.Empty(structure.EndOfDirectiveToken.GetLeadingTrivia());
        var content = structure.Content;
        Assert.Equal(SyntaxKind.StringLiteralToken, content.Kind());
        Assert.Equal("abc", content.ToString());
        trivia.GetDiagnostics().Verify(
            // (3,2): error CS9283: '#:' directives cannot be after '#if' directive
            // #:abc
            Diagnostic(ErrorCode.ERR_PPIgnoredFollowsIf, ":").WithLocation(3, 2));
    }

#pragma warning disable CS0618 // Testing obsolete compatibility overloads
    [Fact]
    public void Api_Shebang()
    {
        var root = SyntaxFactory.ParseCompilationUnit("#!abc", options: TestOptions.Regular.WithFeature(FeatureName));
        var trivia = root.EndOfFileToken.GetLeadingTrivia().Last();
        Assert.Equal(SyntaxKind.ShebangDirectiveTrivia, trivia.Kind());
        var structure = (ShebangDirectiveTriviaSyntax)trivia.GetStructure()!;
        var xyz = SyntaxFactory.Token(default, SyntaxKind.StringLiteralToken, "xyz", "xyz", default);
        var ijk = SyntaxFactory.Token(default, SyntaxKind.StringLiteralToken, "ijk", "ijk", default);
        AssertEx.Equal("#!xyz", structure.WithContent(xyz).ToFullString());
        AssertEx.Equal("#!ijk", structure.WithContent(xyz).WithContent(ijk).ToFullString());

        var legacy = SyntaxFactory.ShebangDirectiveTrivia(
            SyntaxFactory.Token(SyntaxKind.HashToken),
            SyntaxFactory.Token(SyntaxKind.ExclamationToken),
            SyntaxFactory.Token(SyntaxKind.EndOfDirectiveToken).WithLeadingTrivia(SyntaxFactory.PreprocessingMessage("legacy")),
            isActive: true);
        AssertEx.Equal("#!legacy", legacy.ToFullString());
        AssertEx.Equal("legacy", legacy.Content.ToString());
        Assert.Empty(legacy.EndOfDirectiveToken.LeadingTrivia);
        Assert.Same(legacy, legacy.Update(legacy.HashToken, legacy.ExclamationToken, legacy.EndOfDirectiveToken, legacy.IsActive));

        var annotation = new SyntaxAnnotation();
        var annotatedLegacy = legacy.WithAdditionalAnnotations(annotation);
        var updatedLegacy = annotatedLegacy.Update(
            annotatedLegacy.HashToken,
            annotatedLegacy.ExclamationToken,
            SyntaxFactory.Token(SyntaxKind.EndOfDirectiveToken).WithLeadingTrivia(SyntaxFactory.PreprocessingMessage("updated")),
            annotatedLegacy.IsActive);
        AssertEx.Equal("#!updated", updatedLegacy.ToFullString());
        AssertEx.Equal("updated", updatedLegacy.Content.ToString());
        Assert.True(updatedLegacy.HasAnnotation(annotation));

        var withRealLeadingTrivia = SyntaxFactory.ShebangDirectiveTrivia(
            SyntaxFactory.Token(SyntaxKind.HashToken),
            SyntaxFactory.Token(SyntaxKind.ExclamationToken),
            SyntaxFactory.Token(default, SyntaxKind.StringLiteralToken, "content", "content", default),
            SyntaxFactory.Token(SyntaxKind.EndOfDirectiveToken).WithLeadingTrivia(SyntaxFactory.Whitespace(" ")),
            isActive: true);
        Assert.Same(
            withRealLeadingTrivia,
            withRealLeadingTrivia.Update(
                withRealLeadingTrivia.HashToken,
                withRealLeadingTrivia.ExclamationToken,
                withRealLeadingTrivia.EndOfDirectiveToken,
                withRealLeadingTrivia.IsActive));

        var exclamationAnnotation = new SyntaxAnnotation();
        var updatedExclamation = withRealLeadingTrivia.ExclamationToken.WithAdditionalAnnotations(exclamationAnnotation);
        var updatedWithRealLeadingTrivia = withRealLeadingTrivia.Update(
            withRealLeadingTrivia.HashToken,
            updatedExclamation,
            withRealLeadingTrivia.EndOfDirectiveToken,
            withRealLeadingTrivia.IsActive);
        AssertEx.Equal("content", updatedWithRealLeadingTrivia.Content.ToString());
        Assert.True(updatedWithRealLeadingTrivia.ExclamationToken.HasAnnotation(exclamationAnnotation));

        var endOfDirectiveAnnotation = new SyntaxAnnotation();
        var annotatedEndOfDirective = withRealLeadingTrivia.EndOfDirectiveToken.WithAdditionalAnnotations(endOfDirectiveAnnotation);
        var updatedEndOfDirective = withRealLeadingTrivia.Update(
            withRealLeadingTrivia.HashToken,
            withRealLeadingTrivia.ExclamationToken,
            annotatedEndOfDirective,
            withRealLeadingTrivia.IsActive);
        AssertEx.Equal("content", updatedEndOfDirective.Content.ToString());
        Assert.True(updatedEndOfDirective.EndOfDirectiveToken.HasAnnotation(endOfDirectiveAnnotation));

        var endOfDirectiveWithNewLine = withRealLeadingTrivia.EndOfDirectiveToken.WithTrailingTrivia(SyntaxFactory.EndOfLine("\r\n"));
        var updatedEndOfDirectiveTrivia = withRealLeadingTrivia.Update(
            withRealLeadingTrivia.HashToken,
            withRealLeadingTrivia.ExclamationToken,
            endOfDirectiveWithNewLine,
            withRealLeadingTrivia.IsActive);
        AssertEx.Equal("content", updatedEndOfDirectiveTrivia.Content.ToString());
        AssertEx.Equal("\r\n", updatedEndOfDirectiveTrivia.EndOfDirectiveToken.TrailingTrivia.ToString());
    }
#pragma warning restore CS0618

    [Theory, CombinatorialData]
    public void ShebangNotFirst(bool script, bool featureFlag)
    {
        var options = script ? TestOptions.Script : TestOptions.Regular;

        if (featureFlag)
        {
            options = options.WithFeature(FeatureName);
        }

        var source = """
             #!xyz
            """;

        var expectedDiagnostics = script || featureFlag
            ? new[]
            {
                // (1,2): error CS9378: '#!' must be the first characters on the first line of the file
                //  #!xyz
                Diagnostic(ErrorCode.ERR_PPShebangNotOnFirstLine, "#").WithLocation(1, 2)
            }
            : new[]
            {
                // (1,2): error CS9378: '#!' must be the first characters on the first line of the file
                //  #!xyz
                Diagnostic(ErrorCode.ERR_PPShebangNotOnFirstLine, "#").WithLocation(1, 2),
                // (1,3): error CS9314: '#!' directives can be only used in scripts or file-based programs
                //  #!xyz
                Diagnostic(ErrorCode.ERR_PPShebangInProjectBasedProgram, "!").WithLocation(1, 3)
            };

        VerifyTrivia();
        UsingTree(source, options, expectedDiagnostics);

        N(SyntaxKind.CompilationUnit);
        {
            N(SyntaxKind.EndOfFileToken);
            {
                L(SyntaxKind.WhitespaceTrivia, " ");
                L(SyntaxKind.ShebangDirectiveTrivia);
                {
                    N(SyntaxKind.HashToken);
                    N(SyntaxKind.ExclamationToken);
                    N(SyntaxKind.StringLiteralToken, "xyz");
                    N(SyntaxKind.EndOfDirectiveToken);
                }
            }
        }
        EOF();
    }

    [Theory, CombinatorialData]
    public void ShebangInDisabledRegion(bool script, bool featureFlag)
    {
        var options = script ? TestOptions.Script : TestOptions.Regular;

        if (featureFlag)
        {
            options = options.WithFeature(FeatureName);
        }

        var source = """
            #if false
            #!xyz
             # !abc
            #if true
            #!nested
            #endif
            #endif
            #if true
            #else
            #!else
            #endif
            """;

        var root = SyntaxFactory.ParseCompilationUnit(source, options: options);
        root.GetDiagnostics().Verify();
        Assert.Equal(source, root.ToFullString());

        var shebangs = root.DescendantTrivia()
            .Select(trivia => trivia.GetStructure())
            .OfType<ShebangDirectiveTriviaSyntax>()
            .ToArray();
        AssertEx.Equal(["xyz", "abc", "nested", "else"], shebangs.Select(shebang => shebang.Content.ValueText));
        Assert.All(shebangs, shebang => Assert.False(shebang.IsActive));
    }

    [Theory, CombinatorialData]
    public void ShebangAfterDisabledRegion(bool script, bool featureFlag)
    {
        var options = script ? TestOptions.Script : TestOptions.Regular;

        if (featureFlag)
        {
            options = options.WithFeature(FeatureName);
        }

        var source = """
            #if false
            #!ignored
            #endif
            #!active
            """;

        DiagnosticDescription[] expectedDiagnostics = script || featureFlag
            ?
            [
                // (4,1): error CS9378: '#!' must be the first characters on the first line of the file
                // #!active
                Diagnostic(ErrorCode.ERR_PPShebangNotOnFirstLine, "#").WithLocation(4, 1),
            ]
            :
            [
                // (4,1): error CS9378: '#!' must be the first characters on the first line of the file
                // #!active
                Diagnostic(ErrorCode.ERR_PPShebangNotOnFirstLine, "#").WithLocation(4, 1),
                // (4,2): error CS9314: '#!' directives can be only used in scripts or file-based programs
                // #!active
                Diagnostic(ErrorCode.ERR_PPShebangInProjectBasedProgram, "!").WithLocation(4, 2),
            ];

        UsingTree(source, options, expectedDiagnostics);

        N(SyntaxKind.CompilationUnit);
        N(SyntaxKind.EndOfFileToken);
        EOF();
    }

    [Fact]
    public void AfterToken()
    {
        var source = """
            #:x
            M();
            #:y
            """;

        VerifyTrivia();
        UsingTree(source, TestOptions.Regular.WithFeature(FeatureName),
            // (3,2): error CS9281: '#:' directives cannot be after first token in file
            // #:y
            Diagnostic(ErrorCode.ERR_PPIgnoredFollowsToken, ":").WithLocation(3, 2));

        N(SyntaxKind.CompilationUnit);
        {
            N(SyntaxKind.GlobalStatement);
            {
                N(SyntaxKind.ExpressionStatement);
                {
                    N(SyntaxKind.InvocationExpression);
                    {
                        N(SyntaxKind.IdentifierName);
                        {
                            N(SyntaxKind.IdentifierToken, "M");
                            {
                                L(SyntaxKind.IgnoredDirectiveTrivia);
                                {
                                    N(SyntaxKind.HashToken);
                                    N(SyntaxKind.ColonToken);
                                    N(SyntaxKind.StringLiteralToken, "x");
                                    N(SyntaxKind.EndOfDirectiveToken);
                                    {
                                        T(SyntaxKind.EndOfLineTrivia, "\n");
                                    }
                                }
                            }
                        }
                        N(SyntaxKind.ArgumentList);
                        {
                            N(SyntaxKind.OpenParenToken);
                            N(SyntaxKind.CloseParenToken);
                        }
                    }
                    N(SyntaxKind.SemicolonToken);
                    {
                        T(SyntaxKind.EndOfLineTrivia, "\n");
                    }
                }
            }
            N(SyntaxKind.EndOfFileToken);
            {
                L(SyntaxKind.IgnoredDirectiveTrivia);
                {
                    N(SyntaxKind.HashToken);
                    N(SyntaxKind.ColonToken);
                    N(SyntaxKind.StringLiteralToken, "y");
                    N(SyntaxKind.EndOfDirectiveToken);
                }
            }
        }
        EOF();
    }

    [Fact, WorkItem("https://github.com/dotnet/roslyn/issues/78157")]
    public void AfterIf()
    {
        var source = """
            #:x
            #if X
            #:y
            #endif
            #:z
            """;

        VerifyTrivia();
        UsingTree(source, TestOptions.Regular.WithFeature(FeatureName).WithPreprocessorSymbols("X"),
            // (3,2): error CS9283: '#:' directives cannot be after '#if' directive
            // #:y
            Diagnostic(ErrorCode.ERR_PPIgnoredFollowsIf, ":").WithLocation(3, 2),
            // (5,2): error CS9283: '#:' directives cannot be after '#if' directive
            // #:z
            Diagnostic(ErrorCode.ERR_PPIgnoredFollowsIf, ":").WithLocation(5, 2));

        N(SyntaxKind.CompilationUnit);
        {
            N(SyntaxKind.EndOfFileToken);
            {
                L(SyntaxKind.IgnoredDirectiveTrivia);
                {
                    N(SyntaxKind.HashToken);
                    N(SyntaxKind.ColonToken);
                    N(SyntaxKind.StringLiteralToken, "x");
                    N(SyntaxKind.EndOfDirectiveToken);
                    {
                        T(SyntaxKind.EndOfLineTrivia, "\n");
                    }
                }
                L(SyntaxKind.IfDirectiveTrivia);
                {
                    N(SyntaxKind.HashToken);
                    N(SyntaxKind.IfKeyword);
                    {
                        T(SyntaxKind.WhitespaceTrivia, " ");
                    }
                    N(SyntaxKind.IdentifierName);
                    {
                        N(SyntaxKind.IdentifierToken, "X");
                    }
                    N(SyntaxKind.EndOfDirectiveToken);
                    {
                        T(SyntaxKind.EndOfLineTrivia, "\n");
                    }
                }
                L(SyntaxKind.IgnoredDirectiveTrivia);
                {
                    N(SyntaxKind.HashToken);
                    N(SyntaxKind.ColonToken);
                    N(SyntaxKind.StringLiteralToken, "y");
                    N(SyntaxKind.EndOfDirectiveToken);
                    {
                        T(SyntaxKind.EndOfLineTrivia, "\n");
                    }
                }
                L(SyntaxKind.EndIfDirectiveTrivia);
                {
                    N(SyntaxKind.HashToken);
                    N(SyntaxKind.EndIfKeyword);
                    N(SyntaxKind.EndOfDirectiveToken);
                    {
                        T(SyntaxKind.EndOfLineTrivia, "\n");
                    }
                }
                L(SyntaxKind.IgnoredDirectiveTrivia);
                {
                    N(SyntaxKind.HashToken);
                    N(SyntaxKind.ColonToken);
                    N(SyntaxKind.StringLiteralToken, "z");
                    N(SyntaxKind.EndOfDirectiveToken);
                }
            }
        }
        EOF();

        UsingTree(source, TestOptions.Regular.WithFeature(FeatureName),
            // (5,2): error CS9299: '#:' directives cannot be after '#if' directive
            // #:z
            Diagnostic(ErrorCode.ERR_PPIgnoredFollowsIf, ":").WithLocation(5, 2));

        N(SyntaxKind.CompilationUnit);
        {
            N(SyntaxKind.EndOfFileToken);
            {
                L(SyntaxKind.IgnoredDirectiveTrivia);
                {
                    N(SyntaxKind.HashToken);
                    N(SyntaxKind.ColonToken);
                    N(SyntaxKind.StringLiteralToken, "x");
                    N(SyntaxKind.EndOfDirectiveToken);
                    {
                        T(SyntaxKind.EndOfLineTrivia, "\n");
                    }
                }
                L(SyntaxKind.IfDirectiveTrivia);
                {
                    N(SyntaxKind.HashToken);
                    N(SyntaxKind.IfKeyword);
                    {
                        T(SyntaxKind.WhitespaceTrivia, " ");
                    }
                    N(SyntaxKind.IdentifierName);
                    {
                        N(SyntaxKind.IdentifierToken, "X");
                    }
                    N(SyntaxKind.EndOfDirectiveToken);
                    {
                        T(SyntaxKind.EndOfLineTrivia, "\n");
                    }
                }
                L(SyntaxKind.IgnoredDirectiveTrivia);
                {
                    N(SyntaxKind.HashToken);
                    N(SyntaxKind.ColonToken);
                    N(SyntaxKind.StringLiteralToken, "y");
                    N(SyntaxKind.EndOfDirectiveToken);
                    {
                        T(SyntaxKind.EndOfLineTrivia, "\n");
                    }
                }
                L(SyntaxKind.EndIfDirectiveTrivia);
                {
                    N(SyntaxKind.HashToken);
                    N(SyntaxKind.EndIfKeyword);
                    N(SyntaxKind.EndOfDirectiveToken);
                    {
                        T(SyntaxKind.EndOfLineTrivia, "\n");
                    }
                }
                L(SyntaxKind.IgnoredDirectiveTrivia);
                {
                    N(SyntaxKind.HashToken);
                    N(SyntaxKind.ColonToken);
                    N(SyntaxKind.StringLiteralToken, "z");
                    N(SyntaxKind.EndOfDirectiveToken);
                }
            }
        }
        EOF();
    }

    [Fact]
    public void AfterComment()
    {
        var source = """
            #:x
            // comment
            #:y
            """;

        VerifyTrivia();
        UsingTree(source, TestOptions.Regular.WithFeature(FeatureName));

        N(SyntaxKind.CompilationUnit);
        {
            N(SyntaxKind.EndOfFileToken);
            {
                L(SyntaxKind.IgnoredDirectiveTrivia);
                {
                    N(SyntaxKind.HashToken);
                    N(SyntaxKind.ColonToken);
                    N(SyntaxKind.StringLiteralToken, "x");
                    N(SyntaxKind.EndOfDirectiveToken);
                    {
                        T(SyntaxKind.EndOfLineTrivia, "\n");
                    }
                }
                L(SyntaxKind.SingleLineCommentTrivia);
                L(SyntaxKind.EndOfLineTrivia, "\n");
                L(SyntaxKind.IgnoredDirectiveTrivia);
                {
                    N(SyntaxKind.HashToken);
                    N(SyntaxKind.ColonToken);
                    N(SyntaxKind.StringLiteralToken, "y");
                    N(SyntaxKind.EndOfDirectiveToken);
                }
            }
        }
        EOF();
    }

    [Fact]
    public void AfterDefine()
    {
        var source = """
            #:x
            #define y
            #:y
            """;

        VerifyTrivia();
        UsingTree(source, TestOptions.Regular.WithFeature(FeatureName));

        N(SyntaxKind.CompilationUnit);
        {
            N(SyntaxKind.EndOfFileToken);
            {
                L(SyntaxKind.IgnoredDirectiveTrivia);
                {
                    N(SyntaxKind.HashToken);
                    N(SyntaxKind.ColonToken);
                    N(SyntaxKind.StringLiteralToken, "x");
                    N(SyntaxKind.EndOfDirectiveToken);
                    {
                        T(SyntaxKind.EndOfLineTrivia, "\n");
                    }
                }
                L(SyntaxKind.DefineDirectiveTrivia);
                {
                    N(SyntaxKind.HashToken);
                    N(SyntaxKind.DefineKeyword);
                    {
                        T(SyntaxKind.WhitespaceTrivia, " ");
                    }
                    N(SyntaxKind.IdentifierToken, "y");
                    N(SyntaxKind.EndOfDirectiveToken);
                    {
                        T(SyntaxKind.EndOfLineTrivia, "\n");
                    }
                }
                L(SyntaxKind.IgnoredDirectiveTrivia);
                {
                    N(SyntaxKind.HashToken);
                    N(SyntaxKind.ColonToken);
                    N(SyntaxKind.StringLiteralToken, "y");
                    N(SyntaxKind.EndOfDirectiveToken);
                }
            }
        }
        EOF();
    }

    [Fact]
    public void SpaceBeforeHash()
    {
        var source = """
             #:x
            """;

        VerifyTrivia();
        UsingTree(source, TestOptions.Regular.WithFeature(FeatureName));

        N(SyntaxKind.CompilationUnit);
        {
            N(SyntaxKind.EndOfFileToken);
            {
                L(SyntaxKind.WhitespaceTrivia, " ");
                L(SyntaxKind.IgnoredDirectiveTrivia);
                {
                    N(SyntaxKind.HashToken);
                    N(SyntaxKind.ColonToken);
                    N(SyntaxKind.StringLiteralToken, "x");
                    N(SyntaxKind.EndOfDirectiveToken);
                }
            }
        }
        EOF();
    }

    [Fact]
    public void SpacesAfterHash()
    {
        var source = """
             # : x
            """;

        VerifyTrivia();
        UsingTree(source, TestOptions.Regular.WithFeature(FeatureName),
            // (1,2): error CS1024: Preprocessor directive expected
            //  # : x
            Diagnostic(ErrorCode.ERR_PPDirectiveExpected, "#").WithLocation(1, 2));

        N(SyntaxKind.CompilationUnit);
        {
            N(SyntaxKind.EndOfFileToken);
            {
                L(SyntaxKind.WhitespaceTrivia, " ");
                L(SyntaxKind.BadDirectiveTrivia);
                {
                    N(SyntaxKind.HashToken);
                    {
                        T(SyntaxKind.WhitespaceTrivia, " ");
                    }
                    M(SyntaxKind.IdentifierToken);
                    N(SyntaxKind.EndOfDirectiveToken);
                    {
                        L(SyntaxKind.SkippedTokensTrivia);
                        {
                            N(SyntaxKind.ColonToken);
                            {
                                T(SyntaxKind.WhitespaceTrivia, " ");
                            }
                            N(SyntaxKind.IdentifierToken, "x");
                        }
                    }
                }
            }
        }
        EOF();
    }

    [Fact]
    public void NoMessage()
    {
        var source = """
            #:
            """;

        VerifyTrivia();
        UsingTree(source, TestOptions.Regular.WithFeature(FeatureName));

        N(SyntaxKind.CompilationUnit);
        {
            N(SyntaxKind.EndOfFileToken);
            {
                L(SyntaxKind.IgnoredDirectiveTrivia);
                {
                    N(SyntaxKind.HashToken);
                    N(SyntaxKind.ColonToken);
                    N(SyntaxKind.EndOfDirectiveToken);
                }
            }
        }
        EOF();
    }

    [Fact]
    public void NoColon()
    {
        var source = """
            #
            """;

        VerifyTrivia();
        UsingTree(source, TestOptions.Regular.WithFeature(FeatureName),
            // (1,1): error CS1024: Preprocessor directive expected
            // #
            Diagnostic(ErrorCode.ERR_PPDirectiveExpected, "#").WithLocation(1, 1));

        N(SyntaxKind.CompilationUnit);
        {
            N(SyntaxKind.EndOfFileToken);
            {
                L(SyntaxKind.BadDirectiveTrivia);
                {
                    N(SyntaxKind.HashToken);
                    M(SyntaxKind.IdentifierToken);
                    N(SyntaxKind.EndOfDirectiveToken);
                }
            }
        }
        EOF();
    }

    [Fact, WorkItem("https://github.com/dotnet/roslyn/issues/78054")]
    public void ShebangCorrectlyPlaced()
    {
        var source = """
            #!/usr/bin/env dotnet
            Console.WriteLine("Hello");
            """;

        VerifyTrivia();
        UsingTree(source, TestOptions.Script);

        N(SyntaxKind.CompilationUnit);
        {
            N(SyntaxKind.GlobalStatement);
            {
                N(SyntaxKind.ExpressionStatement);
                {
                    N(SyntaxKind.InvocationExpression);
                    {
                        N(SyntaxKind.SimpleMemberAccessExpression);
                        {
                            N(SyntaxKind.IdentifierName);
                            {
                                N(SyntaxKind.IdentifierToken, "Console");
                                {
                                    L(SyntaxKind.ShebangDirectiveTrivia);
                                    {
                                        N(SyntaxKind.HashToken);
                                        N(SyntaxKind.ExclamationToken);
                                        N(SyntaxKind.StringLiteralToken, "/usr/bin/env dotnet");
                                        N(SyntaxKind.EndOfDirectiveToken);
                                        {
                                            T(SyntaxKind.EndOfLineTrivia, "\n");
                                        }
                                    }
                                }
                            }
                            N(SyntaxKind.DotToken);
                            N(SyntaxKind.IdentifierName);
                            {
                                N(SyntaxKind.IdentifierToken, "WriteLine");
                            }
                        }
                        N(SyntaxKind.ArgumentList);
                        {
                            N(SyntaxKind.OpenParenToken);
                            N(SyntaxKind.Argument);
                            {
                                N(SyntaxKind.StringLiteralExpression);
                                {
                                    N(SyntaxKind.StringLiteralToken, "\"Hello\"");
                                }
                            }
                            N(SyntaxKind.CloseParenToken);
                        }
                    }
                    N(SyntaxKind.SemicolonToken);
                }
            }
            N(SyntaxKind.EndOfFileToken);
        }
        EOF();
    }

    [Fact, WorkItem("https://github.com/dotnet/roslyn/issues/78054")]
    public void ShebangWithTriviaInBetween()
    {
        var source = """
            # !xyz
            """;

        VerifyTrivia();
        UsingTree(source, TestOptions.Script,
            // (1,1): error CS9378: '#!' must be the first characters on the first line of the file
            // # !xyz
            Diagnostic(ErrorCode.ERR_PPShebangNotOnFirstLine, "#").WithLocation(1, 1));

        N(SyntaxKind.CompilationUnit);
        {
            N(SyntaxKind.EndOfFileToken);
            {
                L(SyntaxKind.ShebangDirectiveTrivia);
                {
                    N(SyntaxKind.HashToken);
                    {
                        T(SyntaxKind.WhitespaceTrivia, " ");
                    }
                    N(SyntaxKind.ExclamationToken);
                    N(SyntaxKind.StringLiteralToken, "xyz");
                    N(SyntaxKind.EndOfDirectiveToken);
                }
            }
        }
        EOF();
    }

    [Fact, WorkItem("https://github.com/dotnet/roslyn/issues/78054")]
    public void ShebangIncorrectlyPlaced()
    {
        var source = """
            // Comment
            #!xyz
            """;

        VerifyTrivia();
        UsingTree(source, TestOptions.Script,
            // (2,1): error CS9378: '#!' must be the first characters on the first line of the file
            // #!xyz
            Diagnostic(ErrorCode.ERR_PPShebangNotOnFirstLine, "#").WithLocation(2, 1));

        N(SyntaxKind.CompilationUnit);
        {
            N(SyntaxKind.EndOfFileToken);
            {
                L(SyntaxKind.SingleLineCommentTrivia, "// Comment");
                L(SyntaxKind.EndOfLineTrivia, "\n");
                L(SyntaxKind.ShebangDirectiveTrivia);
                {
                    N(SyntaxKind.HashToken);
                    N(SyntaxKind.ExclamationToken);
                    N(SyntaxKind.StringLiteralToken, "xyz");
                    N(SyntaxKind.EndOfDirectiveToken);
                }
            }
        }
        EOF();
    }

    [Fact, WorkItem("https://github.com/dotnet/roslyn/issues/83111")]
    public void ShebangIncorrectlyPlaced_FileBasedProgram()
    {
        // Shebang on the first column of a non-first line should get a specific error,
        // not the generic "must appear as the first non-whitespace character on a line" error.
        var source = """
            // Comment
            #!/usr/bin/env dotnet
            """;

        VerifyTrivia();
        UsingTree(source, TestOptions.Regular.WithFeature(FeatureName),
            // (2,1): error CS9378: '#!' must be the first characters on the first line of the file
            // #!/usr/bin/env dotnet
            Diagnostic(ErrorCode.ERR_PPShebangNotOnFirstLine, "#").WithLocation(2, 1));

        N(SyntaxKind.CompilationUnit);
        {
            N(SyntaxKind.EndOfFileToken);
            {
                L(SyntaxKind.SingleLineCommentTrivia, "// Comment");
                L(SyntaxKind.EndOfLineTrivia, "\n");
                L(SyntaxKind.ShebangDirectiveTrivia);
                {
                    N(SyntaxKind.HashToken);
                    N(SyntaxKind.ExclamationToken);
                    N(SyntaxKind.StringLiteralToken, "/usr/bin/env dotnet");
                    N(SyntaxKind.EndOfDirectiveToken);
                }
            }
        }
        EOF();
    }
}
