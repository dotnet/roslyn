// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using Xunit;

namespace APISamples
{
    public class Parsing
    {
        [Fact]
        public void TextParseTreeRoundtrip()
        {
            string text = "class C { void M() { } } // exact text round trip, including comments and whitespace";
            SyntaxTree tree = SyntaxFactory.ParseSyntaxTree(text, cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(text, tree.ToString());
        }

        [Fact]
        public void DetermineValidIdentifierName()
        {
            ValidIdentifier("@class", true);
            ValidIdentifier("class", false);
        }

        private void ValidIdentifier(string identifier, bool expectedValid)
        {
            SyntaxToken token = SyntaxFactory.ParseToken(identifier);
            Assert.Equal(expectedValid,
                token.Kind() == SyntaxKind.IdentifierToken && token.Span.Length == identifier.Length);
        }

        [Fact]
        public void SyntaxFactsMethods()
        {
            Assert.Equal("protected internal", SyntaxFacts.GetText(Accessibility.ProtectedOrInternal));
            Assert.Equal("private protected", SyntaxFacts.GetText(Accessibility.ProtectedAndInternal));
            Assert.Equal("??", SyntaxFacts.GetText(SyntaxKind.QuestionQuestionToken));
            Assert.Equal("this", SyntaxFacts.GetText(SyntaxKind.ThisKeyword));

            Assert.Equal(SyntaxKind.CharacterLiteralExpression, SyntaxFacts.GetLiteralExpression(SyntaxKind.CharacterLiteralToken));
            Assert.Equal(SyntaxKind.CoalesceExpression, SyntaxFacts.GetBinaryExpression(SyntaxKind.QuestionQuestionToken));
            Assert.Equal(SyntaxKind.None, SyntaxFacts.GetBinaryExpression(SyntaxKind.UndefDirectiveTrivia));
            Assert.False(SyntaxFacts.IsPunctuation(SyntaxKind.StringLiteralToken));
        }

        [Fact]
        public void ParseTokens()
        {
            IEnumerable<SyntaxToken> tokens = SyntaxFactory.ParseTokens("class C { // trivia");
            IEnumerable<string> fullTexts = tokens.Select(token => token.ToFullString());

            Assert.True(fullTexts.SequenceEqual(new[]
            {
                "class ",
                "C ",
                "{ // trivia",
                "" // EOF
            }));
        }

        [Fact]
        public void ParseExpression()
        {
            ExpressionSyntax expression = SyntaxFactory.ParseExpression("1 + 2");
            if (expression.Kind() == SyntaxKind.AddExpression)
            {
                BinaryExpressionSyntax binaryExpression = (BinaryExpressionSyntax)expression;
                SyntaxToken operatorToken = binaryExpression.OperatorToken;
                Assert.Equal("+", operatorToken.ToString());

                ExpressionSyntax left = binaryExpression.Left;
                Assert.Equal(SyntaxKind.NumericLiteralExpression, left.Kind());
            }
        }

        [Fact]
        public void IncrementalParse()
        {
            SourceText oldText = SourceText.From("class C { }");
            SourceText newText = oldText.WithChanges(new TextChange(new TextSpan(9, 0), "void M() { } "));

            SyntaxTree tree = SyntaxFactory.ParseSyntaxTree(oldText, cancellationToken: TestContext.Current.CancellationToken);

            SyntaxTree newTree = tree.WithChangedText(newText);

            Assert.Equal(newText.ToString(), newTree.ToString());
        }

        [Fact]
        public void PreprocessorDirectives()
        {
            SyntaxTree tree = SyntaxFactory.ParseSyntaxTree(@"#if true
class A { }
#else
class B { }
#endif", cancellationToken: TestContext.Current.CancellationToken);
            SyntaxToken eof = tree.GetRoot(TestContext.Current.CancellationToken).FindToken(tree.GetText(TestContext.Current.CancellationToken).Length, false);
            Assert.True(eof.HasLeadingTrivia);
            Assert.False(eof.HasTrailingTrivia);
            Assert.True(eof.ContainsDirectives);

            SyntaxTriviaList trivia = eof.LeadingTrivia;
            Assert.Equal(3, trivia.Count);
            Assert.Equal("#else", trivia.ElementAt(0).ToString());
            Assert.Equal(SyntaxKind.DisabledTextTrivia, trivia.ElementAt(1).Kind());
            Assert.Equal("#endif", trivia.ElementAt(2).ToString());

            DirectiveTriviaSyntax directive = tree.GetRoot(TestContext.Current.CancellationToken).GetLastDirective();
            Assert.Equal("endif", directive.DirectiveNameToken.Value);

            directive = directive.GetPreviousDirective();
            Assert.Equal("else", directive.DirectiveNameToken.Value);
        }
    }
}
