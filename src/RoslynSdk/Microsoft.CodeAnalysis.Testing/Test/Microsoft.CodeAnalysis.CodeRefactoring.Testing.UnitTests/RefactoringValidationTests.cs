// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Composition;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeRefactorings;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using Xunit;

namespace Microsoft.CodeAnalysis.Testing
{
    public class RefactoringValidationTests
    {
        private static readonly string ReplaceThisWithBaseTestCode =
            """

            class TestClass {
              void TestMethod() { [|this|].Equals(null); }
            }

            """.ReplaceLineEndings("\r\n");

        private static readonly string ReplaceThisWithBaseFixedCode =
            """

            class TestClass {
              void TestMethod() { base.Equals(null); }
            }

            """.ReplaceLineEndings("\r\n");

        [Fact]
        [WorkItem(149, "https://github.com/dotnet/roslyn-sdk/pull/149")]
        public async Task TestFullValidationFailsSemantics()
        {
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            {
                await new ReplaceThisWithBaseTest<ReplaceThisWithBaseTokenFix>
                {
                    TestCode = ReplaceThisWithBaseTestCode,
                    FixedCode = ReplaceThisWithBaseFixedCode,
                    CodeActionValidationMode = CodeActionValidationMode.Full,
                }.RunAsync(TestContext.Current.CancellationToken);
            });

            Assert.Equal(
                """
                Context: Code refactoring application
                Actual and expected values differ. Expected shown in baseline of diff:
                 Node(CompilationUnit):
                   Node(ClassDeclaration):
                     Token(ClassKeyword): class
                       Leading(EndOfLineTrivia): \r\n
                       Trailing(WhitespaceTrivia):  
                     Token(IdentifierToken): TestClass
                       Trailing(WhitespaceTrivia):  
                     Token(OpenBraceToken): {
                       Trailing(EndOfLineTrivia): \r\n
                     Node(MethodDeclaration):
                       Node(PredefinedType):
                         Token(VoidKeyword): void
                           Leading(WhitespaceTrivia):   
                           Trailing(WhitespaceTrivia):  
                       Token(IdentifierToken): TestMethod
                       Node(ParameterList):
                         Token(OpenParenToken): (
                         Token(CloseParenToken): )
                           Trailing(WhitespaceTrivia):  
                       Node(Block):
                         Token(OpenBraceToken): {
                           Trailing(WhitespaceTrivia):  
                         Node(ExpressionStatement):
                           Node(InvocationExpression):
                             Node(SimpleMemberAccessExpression):
                -              Node(BaseExpression):
                -                Token(BaseKeyword): base
                +              Node(ThisExpression):
                +                Token(ThisKeyword): base
                               Token(DotToken): .
                               Node(IdentifierName):
                                 Token(IdentifierToken): Equals
                             Node(ArgumentList):
                               Token(OpenParenToken): (
                               Node(Argument):
                                 Node(NullLiteralExpression):
                                   Token(NullKeyword): null
                               Token(CloseParenToken): )
                           Token(SemicolonToken): ;
                             Trailing(WhitespaceTrivia):  
                         Token(CloseBraceToken): }
                           Trailing(EndOfLineTrivia): \r\n
                     Token(CloseBraceToken): }
                       Trailing(EndOfLineTrivia): \r\n
                   Token(EndOfFileToken): 
                 

                """,
                failure.Message);
        }

        [Fact]
        [WorkItem(149, "https://github.com/dotnet/roslyn-sdk/pull/149")]
        public async Task TestFullValidationFailsWhitespace()
        {
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            {
                await new ReplaceThisWithBaseTest<ReplaceThisWithBaseShiftWhitespaceFix>
                {
                    TestCode = ReplaceThisWithBaseTestCode,
                    FixedCode = ReplaceThisWithBaseFixedCode,
                    CodeActionValidationMode = CodeActionValidationMode.Full,
                }.RunAsync(TestContext.Current.CancellationToken);
            });

            Assert.Equal(
                """
                Context: Code refactoring application
                Actual and expected values differ. Expected shown in baseline of diff:
                 Node(CompilationUnit):
                   Node(ClassDeclaration):
                     Token(ClassKeyword): class
                       Leading(EndOfLineTrivia): \r\n
                       Trailing(WhitespaceTrivia):  
                     Token(IdentifierToken): TestClass
                       Trailing(WhitespaceTrivia):  
                     Token(OpenBraceToken): {
                       Trailing(EndOfLineTrivia): \r\n
                     Node(MethodDeclaration):
                       Node(PredefinedType):
                         Token(VoidKeyword): void
                           Leading(WhitespaceTrivia):   
                           Trailing(WhitespaceTrivia):  
                       Token(IdentifierToken): TestMethod
                       Node(ParameterList):
                         Token(OpenParenToken): (
                         Token(CloseParenToken): )
                           Trailing(WhitespaceTrivia):  
                       Node(Block):
                         Token(OpenBraceToken): {
                -          Trailing(WhitespaceTrivia):  
                         Node(ExpressionStatement):
                           Node(InvocationExpression):
                             Node(SimpleMemberAccessExpression):
                               Node(BaseExpression):
                                 Token(BaseKeyword): base
                +                  Leading(WhitespaceTrivia):  
                               Token(DotToken): .
                               Node(IdentifierName):
                                 Token(IdentifierToken): Equals
                             Node(ArgumentList):
                               Token(OpenParenToken): (
                               Node(Argument):
                                 Node(NullLiteralExpression):
                                   Token(NullKeyword): null
                               Token(CloseParenToken): )
                           Token(SemicolonToken): ;
                             Trailing(WhitespaceTrivia):  
                         Token(CloseBraceToken): }
                           Trailing(EndOfLineTrivia): \r\n
                     Token(CloseBraceToken): }
                       Trailing(EndOfLineTrivia): \r\n
                   Token(EndOfFileToken): 
                 

                """,
                failure.Message);
        }

        [Fact]
        [WorkItem(149, "https://github.com/dotnet/roslyn-sdk/pull/149")]
        public async Task TestFullValidationPassesFull()
        {
            await new ReplaceThisWithBaseTest<ReplaceThisWithBaseNodeFix>
            {
                TestCode = ReplaceThisWithBaseTestCode,
                FixedCode = ReplaceThisWithBaseFixedCode,
                CodeActionValidationMode = CodeActionValidationMode.Full,
            }.RunAsync(TestContext.Current.CancellationToken);
        }

        [Fact]
        [WorkItem(149, "https://github.com/dotnet/roslyn-sdk/pull/149")]
        public async Task TestSemanticValidationFailsSemantics()
        {
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            {
                await new ReplaceThisWithBaseTest<ReplaceThisWithBaseTokenFix>
                {
                    TestCode = ReplaceThisWithBaseTestCode,
                    FixedCode = ReplaceThisWithBaseFixedCode,
                    CodeActionValidationMode = CodeActionValidationMode.SemanticStructure,
                }.RunAsync(TestContext.Current.CancellationToken);
            });

            Assert.Equal(
                """
                Context: Code refactoring application
                Actual and expected values differ. Expected shown in baseline of diff:
                 Node(CompilationUnit):
                   Node(ClassDeclaration):
                     Token(ClassKeyword): class
                     Token(IdentifierToken): TestClass
                     Token(OpenBraceToken): {
                     Node(MethodDeclaration):
                       Node(PredefinedType):
                         Token(VoidKeyword): void
                       Token(IdentifierToken): TestMethod
                       Node(ParameterList):
                         Token(OpenParenToken): (
                         Token(CloseParenToken): )
                       Node(Block):
                         Token(OpenBraceToken): {
                         Node(ExpressionStatement):
                           Node(InvocationExpression):
                             Node(SimpleMemberAccessExpression):
                -              Node(BaseExpression):
                -                Token(BaseKeyword): base
                +              Node(ThisExpression):
                +                Token(ThisKeyword): base
                               Token(DotToken): .
                               Node(IdentifierName):
                                 Token(IdentifierToken): Equals
                             Node(ArgumentList):
                               Token(OpenParenToken): (
                               Node(Argument):
                                 Node(NullLiteralExpression):
                                   Token(NullKeyword): null
                               Token(CloseParenToken): )
                           Token(SemicolonToken): ;
                         Token(CloseBraceToken): }
                     Token(CloseBraceToken): }
                   Token(EndOfFileToken): 
                 

                """,
                failure.Message);
        }

        [Fact]
        [WorkItem(149, "https://github.com/dotnet/roslyn-sdk/pull/149")]
        public async Task TestSemanticValidationPassesWhitespace()
        {
            await new ReplaceThisWithBaseTest<ReplaceThisWithBaseShiftWhitespaceFix>
            {
                TestCode = ReplaceThisWithBaseTestCode,
                FixedCode = ReplaceThisWithBaseFixedCode,
                CodeActionValidationMode = CodeActionValidationMode.SemanticStructure,
            }.RunAsync(TestContext.Current.CancellationToken);
        }

        [Fact]
        [WorkItem(991, "https://github.com/dotnet/roslyn-sdk/issues/991")]
        public async Task TestErrorForLackOfTriggerSpan()
        {
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            {
                await new ReplaceThisWithBaseTest<ReplaceThisWithBaseShiftWhitespaceFix>
                {
                    TestCode =
                    """

                    class TestClass {
                      void TestMethod() { this.Equals(null); }
                    }

                    """,
                }.RunAsync(TestContext.Current.CancellationToken);
            });

            Assert.Equal(
                @"Expected the refactoring test to specify the refactoring result in 'FixedState'",
                failure.Message);
        }

        [Fact]
        [WorkItem(149, "https://github.com/dotnet/roslyn-sdk/pull/149")]
        public async Task TestSemanticValidationPassesFull()
        {
            await new ReplaceThisWithBaseTest<ReplaceThisWithBaseNodeFix>
            {
                TestCode = ReplaceThisWithBaseTestCode,
                FixedCode = ReplaceThisWithBaseFixedCode,
                CodeActionValidationMode = CodeActionValidationMode.SemanticStructure,
            }.RunAsync(TestContext.Current.CancellationToken);
        }

        [Fact]
        [WorkItem(149, "https://github.com/dotnet/roslyn-sdk/pull/149")]
        public async Task TestNoValidationPassesSemantics()
        {
            await new ReplaceThisWithBaseTest<ReplaceThisWithBaseTokenFix>
            {
                TestCode = ReplaceThisWithBaseTestCode,
                FixedCode = ReplaceThisWithBaseFixedCode,
                CodeActionValidationMode = CodeActionValidationMode.None,
            }.RunAsync(TestContext.Current.CancellationToken);
        }

        [Fact]
        [WorkItem(149, "https://github.com/dotnet/roslyn-sdk/pull/149")]
        public async Task TestNoValidationPassesWhitespace()
        {
            await new ReplaceThisWithBaseTest<ReplaceThisWithBaseShiftWhitespaceFix>
            {
                TestCode = ReplaceThisWithBaseTestCode,
                FixedCode = ReplaceThisWithBaseFixedCode,
                CodeActionValidationMode = CodeActionValidationMode.None,
            }.RunAsync(TestContext.Current.CancellationToken);
        }

        [Fact]
        [WorkItem(149, "https://github.com/dotnet/roslyn-sdk/pull/149")]
        public async Task TestNoValidationPassesFull()
        {
            await new ReplaceThisWithBaseTest<ReplaceThisWithBaseNodeFix>
            {
                TestCode = ReplaceThisWithBaseTestCode,
                FixedCode = ReplaceThisWithBaseFixedCode,
                CodeActionValidationMode = CodeActionValidationMode.None,
            }.RunAsync(TestContext.Current.CancellationToken);
        }

        [Fact]
        [WorkItem(806, "https://github.com/dotnet/roslyn-sdk/issues/806")]
        public async Task TestWithAdditionalProject_SameLanguage()
        {
            await new ReplaceThisWithBaseTest<ReplaceThisWithBaseNodeFix>
            {
                TestState =
                {
                    Sources = { "public class Ignored { }" },
                    AdditionalProjects =
                    {
                        ["Additional"] =
                        {
                            Sources = { ReplaceThisWithBaseTestCode },
                        },
                    },
                },
                FixedState =
                {
                    Sources = { "public class Ignored { }" },
                    AdditionalProjects =
                    {
                        ["Additional"] =
                        {
                            Sources = { ReplaceThisWithBaseFixedCode },
                        },
                    },
                },
            }.RunAsync(TestContext.Current.CancellationToken);
        }

        [Fact]
        [WorkItem(806, "https://github.com/dotnet/roslyn-sdk/issues/806")]
        public async Task TestWithAdditionalProject_DifferentLanguage()
        {
            await new ReplaceThisWithBaseTestVisualBasic<ReplaceThisWithBaseNodeFix>
            {
                TestState =
                {
                    Sources = { "Public Class Ignored : End Class" },
                    AdditionalProjects =
                    {
                        ["Additional", LanguageNames.CSharp] =
                        {
                            Sources = { ReplaceThisWithBaseTestCode },
                        },
                    },
                },
                FixedState =
                {
                    Sources = { "Public Class Ignored : End Class" },
                    AdditionalProjects =
                    {
                        ["Additional", LanguageNames.CSharp] =
                        {
                            Sources = { ReplaceThisWithBaseFixedCode },
                        },
                    },
                },
            }.RunAsync(TestContext.Current.CancellationToken);
        }

        [ExportCodeRefactoringProvider(LanguageNames.CSharp), Shared]
        [PartNotDiscoverable]
        private class ReplaceThisWithBaseTokenFix : CodeRefactoringProvider
        {
            [ImportingConstructor]
            [Obsolete("This exported object must be obtained through the MEF export provider.", error: true)]
            public ReplaceThisWithBaseTokenFix()
            {
            }

            public override Task ComputeRefactoringsAsync(CodeRefactoringContext context)
            {
                context.RegisterRefactoring(
                    CodeAction.Create(
                        "ThisToBase",
                        cancellationToken => CreateChangedDocument(context.Document, context.Span, cancellationToken),
                        nameof(ReplaceThisWithBaseTokenFix)));

                return Task.CompletedTask;
            }

            private static async Task<Document> CreateChangedDocument(Document document, TextSpan sourceSpan, CancellationToken cancellationToken)
            {
                var tree = (await document.GetSyntaxTreeAsync(cancellationToken))!;
                var root = await tree.GetRootAsync(cancellationToken);
                var token = root.FindToken(sourceSpan.Start);
                var newToken = SyntaxFactory.Token(token.LeadingTrivia, token.Kind(), "base", "base", token.TrailingTrivia);
                return document.WithSyntaxRoot(root.ReplaceToken(token, newToken));
            }
        }

        [ExportCodeRefactoringProvider(LanguageNames.CSharp), Shared]
        [PartNotDiscoverable]
        private class ReplaceThisWithBaseShiftWhitespaceFix : CodeRefactoringProvider
        {
            [ImportingConstructor]
            [Obsolete("This exported object must be obtained through the MEF export provider.", error: true)]
            public ReplaceThisWithBaseShiftWhitespaceFix()
            {
            }

            public override Task ComputeRefactoringsAsync(CodeRefactoringContext context)
            {
                context.RegisterRefactoring(
                    CodeAction.Create(
                        "ThisToBase",
                        cancellationToken => CreateChangedDocument(context.Document, context.Span, cancellationToken),
                        nameof(ReplaceThisWithBaseTokenFix)));

                return Task.CompletedTask;
            }

            private static async Task<Document> CreateChangedDocument(Document document, TextSpan sourceSpan, CancellationToken cancellationToken)
            {
                var tree = (await document.GetSyntaxTreeAsync(cancellationToken))!;
                var root = await tree.GetRootAsync(cancellationToken);
                var token = root.FindToken(sourceSpan.Start);
                var node = token.Parent!;
                var newToken = SyntaxFactory.Token(token.LeadingTrivia, SyntaxKind.BaseKeyword, "base", "base", token.TrailingTrivia);

                // Intentionally relocate a whitespace trivia node so the text is the same but the tree shape changes
                newToken = newToken.WithLeadingTrivia(SyntaxFactory.Space);
                var newNode = SyntaxFactory.BaseExpression(newToken);
                var braceToken = token.GetPreviousToken();
                var newBraceToken = braceToken.WithTrailingTrivia(SyntaxTriviaList.Empty);

                return document.WithSyntaxRoot(root.ReplaceSyntax(
                    new[] { node },
                    (originalNode, rewrittenNode) => newNode,
                    new[] { braceToken },
                    (originalToken, rewrittenToken) => newBraceToken,
                    Array.Empty<SyntaxTrivia>(),
                    (originalTrivia, rewrittenTrivia) => rewrittenTrivia));
            }
        }

        [ExportCodeRefactoringProvider(LanguageNames.CSharp), Shared]
        [PartNotDiscoverable]
        private class ReplaceThisWithBaseNodeFix : CodeRefactoringProvider
        {
            [ImportingConstructor]
            [Obsolete("This exported object must be obtained through the MEF export provider.", error: true)]
            public ReplaceThisWithBaseNodeFix()
            {
            }

            public override Task ComputeRefactoringsAsync(CodeRefactoringContext context)
            {
                context.RegisterRefactoring(
                    CodeAction.Create(
                        "ThisToBase",
                        cancellationToken => CreateChangedDocument(context.Document, context.Span, cancellationToken),
                        nameof(ReplaceThisWithBaseTokenFix)));

                return Task.CompletedTask;
            }

            private static async Task<Document> CreateChangedDocument(Document document, TextSpan sourceSpan, CancellationToken cancellationToken)
            {
                var tree = (await document.GetSyntaxTreeAsync(cancellationToken))!;
                var root = await tree.GetRootAsync(cancellationToken);
                var token = root.FindToken(sourceSpan.Start);
                var node = token.Parent!;
                var newToken = SyntaxFactory.Token(token.LeadingTrivia, SyntaxKind.BaseKeyword, "base", "base", token.TrailingTrivia);
                var newNode = SyntaxFactory.BaseExpression(newToken);
                return document.WithSyntaxRoot(root.ReplaceNode(node, newNode));
            }
        }

        private class ReplaceThisWithBaseTest<TCodeRefactoring> : CodeRefactoringTest<DefaultVerifier>
            where TCodeRefactoring : CodeRefactoringProvider, new()
        {
            public override string Language => LanguageNames.CSharp;

            public override Type SyntaxKindType => typeof(SyntaxKind);

            protected override string DefaultFileExt => "cs";

            protected override CompilationOptions CreateCompilationOptions()
            {
                return new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary);
            }

            protected override ParseOptions CreateParseOptions()
            {
                return new CSharpParseOptions(LanguageVersion.Default, DocumentationMode.Diagnose);
            }

            protected override IEnumerable<CodeRefactoringProvider> GetCodeRefactoringProviders()
            {
                yield return new TCodeRefactoring();
            }
        }

        private class ReplaceThisWithBaseTestVisualBasic<TCodeRefactoring> : CodeRefactoringTest<DefaultVerifier>
            where TCodeRefactoring : CodeRefactoringProvider, new()
        {
            public override string Language => LanguageNames.VisualBasic;

            public override Type SyntaxKindType => typeof(VisualBasic.SyntaxKind);

            protected override string DefaultFileExt => "vb";

            protected override CompilationOptions CreateCompilationOptions()
            {
                return new VisualBasic.VisualBasicCompilationOptions(OutputKind.DynamicallyLinkedLibrary);
            }

            protected override ParseOptions CreateParseOptions()
            {
                return new VisualBasic.VisualBasicParseOptions(VisualBasic.LanguageVersion.Default, DocumentationMode.Diagnose);
            }

            protected override IEnumerable<CodeRefactoringProvider> GetCodeRefactoringProviders()
            {
                yield return new TCodeRefactoring();
            }
        }
    }
}
