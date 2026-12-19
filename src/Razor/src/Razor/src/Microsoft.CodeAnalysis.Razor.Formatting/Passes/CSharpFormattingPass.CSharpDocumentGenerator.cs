// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Linq;
using System.Text;
using Microsoft.AspNetCore.Razor;
using Microsoft.AspNetCore.Razor.Language;
using Microsoft.AspNetCore.Razor.Language.Components;
using Microsoft.AspNetCore.Razor.Language.Syntax;
using Microsoft.AspNetCore.Razor.PooledObjects;
using Microsoft.CodeAnalysis.CSharp.Formatting;
using Microsoft.CodeAnalysis.Razor;
using Microsoft.CodeAnalysis.Razor.Settings;
using Microsoft.CodeAnalysis.Remote.Razor.DocumentMapping;
using Microsoft.CodeAnalysis.Text;
using RazorSyntaxNode = Microsoft.AspNetCore.Razor.Language.Syntax.SyntaxNode;
using RazorSyntaxToken = Microsoft.AspNetCore.Razor.Language.Syntax.SyntaxToken;

namespace Microsoft.CodeAnalysis.Remote.Razor.Formatting;

internal partial class CSharpFormattingPass
{
    /// <summary>
    /// Generates a C# document in order to get Roslyn formatting behaviour on a Razor document
    /// </summary>
    /// <remarks>
    /// <para>
    /// The general theory is to take a Razor syntax tree and convert it to something that looks to Roslyn like a C#
    /// document, in a way that accurately represents the indentation constructs that a Razor user is expressing when
    /// they write the Razor code.
    /// </para>
    /// <para>
    /// For example, given the following Razor file:
    /// <code>
    /// &lt;div&gt;
    ///     @if (true)
    ///     {
    ///         // Some code
    ///     }
    /// &lt;/div&gt;
    ///
    /// @code {
    ///     private string Name { get; set; }
    /// }
    /// </code>
    /// </para>
    /// <para>
    /// The generator will go through that syntax tree and produce the following C# document:
    /// <code>
    /// { // &lt;div&gt;
    ///     @if (true)
    ///     {
    ///         // Some code
    ///     }
    /// } // &lt;/div&gt;
    ///
    /// class F
    /// {
    ///     private string Name { get; set; }
    /// }
    /// </code>
    /// </para>
    /// <para>
    /// The class definition is clearly not present in the source Razor document, but it represents the intended
    /// indentation that the user would expect to see for the property declaration. The Html element start and
    /// end tags are emited as braces so they cause the right amount of indentation, and the indentation of the
    /// @if block is recorded, so that any quirks of Roslyn formatting are the same as what the user would expect
    /// when looking at equivalent code in C#. ie, there might only be one level of indentation in C# for "Some code"
    /// but conceptually the user is expecting two, due to the Html element.
    /// </para>
    /// <para>
    /// For more complete examples, the full test log for every formatting test includes the generated C# document.
    /// </para>
    /// <para>
    /// A final important note about this class, whilst it is a SyntaxVisitor, it is not intended to be a general
    /// purpose one, and things won't work as expected if the Visit method is called on arbitrary nodes. The visit
    /// methods are implemented with the assumption they will only see a node if it is the first one on a line of
    /// a Razor file.
    /// </para>
    /// </remarks>
    private sealed class CSharpDocumentGenerator
    {
        public static FormattedDocument Generate(RazorCodeDocument codeDocument, SyntaxNode csharpSyntaxRoot, SyntaxNode? declSyntaxRoot, FormattingEngineOptions options)
        {
            using var _1 = StringBuilderPool.GetPooledObject(out var builder);
            using var _2 = ArrayBuilderPool<LineInfo>.GetPooledObject(out var lineInfoBuilder);
            using var _3 = DictionaryPool<int, int>.GetPooledObject(out var closeBraceCountsByLine);
            lineInfoBuilder.SetCapacityIfLarger(codeDocument.Source.Text.Lines.Count);

            var generator = new Generator(codeDocument, csharpSyntaxRoot, declSyntaxRoot, options, builder, lineInfoBuilder, closeBraceCountsByLine);

            generator.Generate();

            var text = SourceText.From(builder.ToString());

            return new(text, lineInfoBuilder.ToImmutableAndClear());
        }

        private static string GetAdditionalLineComment(SourceSpan originalSpan)
        {
            // IMPORTANT: The format here needs to match the parse method below
            return $"// {originalSpan.AbsoluteIndex} {originalSpan.Length}";
        }

        public static bool TryParseAdditionalLineComment(TextLine line, out int start, out int length)
        {
            start = 0;
            length = 0;

            // We're looking for a line that matches "// {start} {length}", where start and length are integers.

            // Need at least 6 chars for two single digit integers separated by a space, plus "// "
            if (line.Span.Length < 6)
            {
                return false;
            }

            if (line.CharAt(0) != '/' ||
                line.CharAt(1) != '/' ||
                line.CharAt(2) != ' ')
            {
                return false;
            }

            var span = line.ToString().AsSpan();
            var toParse = span[3..];
            var space = toParse.IndexOf(' ');
            if (space == -1)
            {
                return false;
            }

            var startSpan = toParse[..space];
            var lengthSpan = toParse[(space + 1)..];

#if NET8_0_OR_GREATER
            return int.TryParse(startSpan, out start)
                && int.TryParse(lengthSpan, out length);
#else
            return int.TryParse(startSpan.ToString(), out start)
                && int.TryParse(lengthSpan.ToString(), out length);
#endif
        }

        private sealed class Generator(
            RazorCodeDocument codeDocument,
            SyntaxNode csharpSyntaxRoot,
            SyntaxNode? declSyntaxRoot,
            FormattingEngineOptions options,
            StringBuilder builder,
            ImmutableArray<LineInfo>.Builder lineInfoBuilder,
            Dictionary<int, int> closeBraceCountsByLine) : SyntaxVisitor<LineInfo>
        {
            private const string SyntheticLambdaBodyStart = "() => {";
            private const int SyntheticLambdaSignatureLength = 5;

            private readonly SourceText _sourceText = codeDocument.Source.Text;
            private readonly RazorCodeDocument _codeDocument = codeDocument;
            private readonly SyntaxNode _csharpSyntaxRoot = csharpSyntaxRoot;
            private readonly SyntaxNode? _declSyntaxRoot = declSyntaxRoot;
            private readonly bool _insertSpaces = options.InsertSpaces;
            private readonly int _tabSize = options.TabSize;
            private readonly int _indentSize = options.IndentSize;
            private readonly AttributeIndentStyle _attributeIndentStyle = options.AttributeIndentStyle;
            private readonly bool _ignoreIndentationInScriptOrStyleBlocksWithComplexRazor = options.IgnoreIndentationInScriptOrStyleBlocksWithComplexRazor;
            private readonly CSharpSyntaxFormattingOptions _csharpSyntaxFormattingOptions = options.CSharpSyntaxFormattingOptions;
            private readonly StringBuilder _builder = builder;
            private readonly ImmutableArray<LineInfo>.Builder _lineInfoBuilder = lineInfoBuilder;

            private TextLine _currentLine;
            private int _currentFirstNonWhitespacePosition;

            private RazorSyntaxToken _currentToken;
            private RazorSyntaxToken _previousCurrentToken;

            /// <summary>
            /// The line number of the last line of an element, if we're inside one, where we care about the Html formatters indentation
            /// </summary>
            /// <remarks>
            /// This is used to track if the syntax node at the start of each line is parented by an element node, without
            /// having to do lots of tree traversal. We use this to make sure we format the contents of script and style tags as
            /// the Html formatter intends.
            /// </remarks>
            private int? _honourHtmlFormattingUntilLine;
            /// <summary>
            /// The number of Html indentation levels already represented in the generated C# document while honouring Html formatting.
            /// </summary>
            private int _htmlIndentationLevelInGeneratedDocument;
            /// <summary>
            /// The line number of the last line of a block where C# formatting should be ignored
            /// </summary>
            /// <remarks>
            /// Some Html constructs, such as &lt;textarea&gt; and &lt;pre&gt;, should not be formatted. Script/style bodies with
            /// complex Razor use this to preserve the indentation from the input to this pass after Html formatting has run.
            /// This field tracks the last ignored line so we can avoid repeatedly traversing the syntax tree.
            /// </remarks>
            private int? _ignoreUntilLine;
            /// <summary>
            /// The number of close braces to emit after each line, for end tags of elements that we emitted an open brace for, but
            /// that won't be visited because they aren't the first thing on their line.
            /// </summary>
            private readonly Dictionary<int, int> _closeBraceCountsByLine = closeBraceCountsByLine;

            public void Generate()
            {
                using var _ = StringBuilderPool.GetPooledObject(out var additionalLinesBuilder);

                var root = _codeDocument.GetRequiredSyntaxRoot();
                var sourceMappings = GetAllSourceMappingOriginalSpans();
                var iMapping = 0;
                foreach (var line in _sourceText.Lines)
                {
                    if (line.GetFirstNonWhitespacePosition() is int firstNonWhitespacePosition)
                    {
                        _previousCurrentToken = _currentToken;
                        _currentLine = line;
                        _currentFirstNonWhitespacePosition = firstNonWhitespacePosition;
                        _currentToken = root.FindToken(firstNonWhitespacePosition);

                        var length = _builder.Length;

                        // If there are C# mappings on this line, we want to output additional lines that represent the C# blocks.
                        while (iMapping < sourceMappings.Length)
                        {
                            var originalSpan = sourceMappings[iMapping];
                            if (originalSpan.AbsoluteIndex < _currentFirstNonWhitespacePosition)
                            {
                                iMapping++;
                            }
                            else if (originalSpan.AbsoluteIndex > _currentFirstNonWhitespacePosition &&
                                (originalSpan.AbsoluteIndex + originalSpan.Length) <= line.Span.End)
                            {
                                // We've found a span mapping that means there is some C# on this line, so if its an explicit or implicit expression
                                // we need to format it, but separately to the rest of the document.
                                var node = root.FindInnermostNode(originalSpan.AbsoluteIndex);
                                if (_ignoreUntilLine is null &&
                                    node is CSharpExpressionLiteralSyntax)
                                {
                                    AddAdditionalLineFormattingContent(additionalLinesBuilder, node, originalSpan);
                                }

                                iMapping++;
                            }
                            else
                            {
                                break;
                            }
                        }

                        var lineInfo = Visit(_currentToken.Parent);
                        lineInfo = EmitCloseBracesForEndTagsLaterInLine(lineInfo, line.LineNumber);
                        _lineInfoBuilder.Add(EmitOpenBracesForStartTagsLaterInLine(lineInfo));
                        Debug.Assert(_builder.Length > length, "Didn't output any generated code!");
                    }
                    else if (DocumentMappingHelper.IsInStringLiteral(_codeDocument, _csharpSyntaxRoot, _declSyntaxRoot, line.Start, multilineOnly: false))
                    {
                        // Whitespace in a multiline string is content, so preserve it in the formatting document.
                        _currentLine = line;
                        _currentFirstNonWhitespacePosition = line.Start;
                        _builder.AppendLine(line.ToString());
                        _lineInfoBuilder.Add(CreateLineInfo(processIndentation: false, processFormatting: true, checkForNewLines: true));
                    }
                    else
                    {
                        _builder.AppendLine();
                        _lineInfoBuilder.Add(CreateLineInfo(processIndentation: false));
                    }

                    // If we're at or past an element that wants us to ignore Html formatting, clear the field that tracks it.
                    if (_honourHtmlFormattingUntilLine is { } endLine &&
                        endLine <= line.LineNumber)
                    {
                        _honourHtmlFormattingUntilLine = null;
                        _htmlIndentationLevelInGeneratedDocument = 0;
                    }

                    if (_ignoreUntilLine is { } endLine2 &&
                        endLine2 == line.LineNumber)
                    {
                        _ignoreUntilLine = null;
                    }
                }

                _builder.AppendLine();
                _builder.AppendLine(additionalLinesBuilder.ToString());
            }

            /// <summary>
            /// Source mappings are stored separately for each C# document, but for the purposes of finding C# code in the middle of a line
            /// of Razor code, we want to treat them as one combined list sorted by their position in the original Razor document. As long
            /// as we know which C# document they came from, we can still find the relevant syntax nodes in the C# syntax tree.
            /// </summary>
            private ImmutableArray<SourceSpan> GetAllSourceMappingOriginalSpans()
            {
                var csharpDoc = _codeDocument.GetRequiredCSharpDocument(declarationDocument: false);

                using var _ = HashSetPool<SourceSpan>.GetPooledObject(out var mappings);
                mappings.AddRange(csharpDoc.SourceMappingsSortedByOriginal.Select(static m => m.OriginalSpan));

                if (_declSyntaxRoot is not null)
                {
                    var declDoc = _codeDocument.GetRequiredCSharpDocument(declarationDocument: true);
                    mappings.AddRange(declDoc.SourceMappingsSortedByOriginal.Select(static m => m.OriginalSpan));
                }

                // We assume that if there is a location in a Razor document that maps to both C# documents, it's because it maps to the
                // same construct (ie, a using directive that appears in both C# documents) and so we can just include one.
                return mappings.OrderAsArray(static (lhs, rhs) => lhs.AbsoluteIndex.CompareTo(rhs.AbsoluteIndex));
            }

            private void AddAdditionalLineFormattingContent(StringBuilder additionalLinesBuilder, RazorSyntaxNode node, SourceSpan originalSpan)
            {
                // Rather than bother to store more data about the formatted file, since we don't actually know where
                // these will end up in that file once it's all said and done, we are just going to use a simple comment
                // format that we can easily parse.

                // Special case, for attributes that represent generic type parameters, we want to output something such
                // that Roslyn knows to format it as a type. For example, the meaning and spacing around "?"s should be
                // what the user expects.
                if (node is { Parent.Parent: MarkupTagHelperAttributeSyntax attribute } &&
                    attribute is { Parent.Parent: MarkupTagHelperElementSyntax element } &&
                    element.TagHelperInfo.BindingResult.TagHelpers is [{ } descriptor, ..] &&
                    descriptor.IsGenericTypedComponent() &&
                    descriptor.BoundAttributes.FirstOrDefault(d => d.Name == attribute.TagHelperAttributeInfo.Name) is { } boundAttribute &&
                    boundAttribute.IsTypeParameterProperty())
                {
                    additionalLinesBuilder.AppendLine("F<");
                    additionalLinesBuilder.AppendLine(GetAdditionalLineComment(originalSpan));
                    additionalLinesBuilder.AppendLine(_sourceText.ToString(new TextSpan(originalSpan.AbsoluteIndex, originalSpan.Length)));
                    additionalLinesBuilder.AppendLine("> x;");
                    return;
                }

                additionalLinesBuilder.AppendLine("_ =");
                additionalLinesBuilder.AppendLine(GetAdditionalLineComment(originalSpan));
                additionalLinesBuilder.AppendLine(_sourceText.ToString(new TextSpan(originalSpan.AbsoluteIndex, originalSpan.Length)));
                additionalLinesBuilder.AppendLine(";");
            }

            public override LineInfo Visit(RazorSyntaxNode? node)
            {
                // Sometimes we are in a block where we want to do no formatting at all
                if (_ignoreUntilLine is not null)
                {
                    return EmitCurrentLineWithNoFormatting();
                }

                // Body and closing-brace lines start in literal or meta-code nodes, not the directive node.
                // Route them through the same projection so the XML stays inside the generated doc comment.
                if (node?.FirstAncestorOrSelf<RazorDocumentationDirectiveSyntax>() is { } documentation)
                {
                    return VisitRazorDocumentationDirective(documentation);
                }

                return base.Visit(node);
            }

            protected override LineInfo DefaultVisit(RazorSyntaxNode node)
            {
                return EmitCurrentLineAsCSharp();
            }

            public override LineInfo VisitCSharpExpressionLiteral(CSharpExpressionLiteralSyntax node)
            {
                if (_sourceText.GetLinePositionSpan(node.Span).SpansMultipleLines())
                {
                    return VisitMultilineCSharpExpressionLiteral(node);
                }

                Debug.Assert(node.LiteralTokens.Count > 0);
                return VisitCSharpLiteral(node, node.LiteralTokens[^1]);
            }

            private LineInfo VisitMultilineCSharpExpressionLiteral(CSharpExpressionLiteralSyntax node)
            {
                // Literals that span multiple lines are interesting. eg, given:
                //
                // <div class="@(foo
                //              .bar)" />
                //
                // When we visit the second line, the first thing on the line is already the middle of the C# expression.
                // Roslyn still needs the previous line's `@(foo` context to indent `.Bar)` sensibly, so we may need to
                // carry that previous line forward into the generated C# document. In attribute cases like:
                //
                // <button class="btn"
                //         @onclick="@(async e =>
                //         {
                //
                // we also need to remember where that carried-forward line started so the mapped result can be applied
                // back onto the attribute text correctly.
                int? skippedPreviousLineOriginOffset = null;
                var nodeStartLine = GetLineNumber(node);
                var expressionStartsBlockLambda = IsBlockLambdaStart(node.SpanStart, _sourceText.Lines[nodeStartLine]);
                var previousTokenParent = _previousCurrentToken.Parent;
                var previousLineStartedWithAttributeName =
                    previousTokenParent is not null &&
                    RazorSyntaxFacts.IsAttributeName(previousTokenParent, out _);

                if (nodeStartLine == _currentLine.LineNumber - 1 &&
                    _sourceText.Lines[nodeStartLine] is { } previousLine &&
                    previousLine.GetFirstNonWhitespacePosition() != node.Position &&
                    (_previousCurrentToken.Kind != SyntaxKind.Transition || previousLineStartedWithAttributeName))
                {
                    var skippedPreviousLineText = _sourceText.ToString(TextSpan.FromBounds(node.SpanStart, previousLine.End));
                    _builder.AppendLine(skippedPreviousLineText);
                    skippedPreviousLineOriginOffset = node.SpanStart - previousLine.Start;
                }

                // The last line of this might not be entirely C#, so we have to trim off the end so as not to cause issues. For the
                // middle lines, we don't need to worry about that, but we do have to deal with quirks for Html attribute (see below)
                // so this code handles both cases:

                // We can't use node.Span because it can contain newlines from the line before, so we have to work a little.

                // If we're inside an Html attribute, the indentation recorded in the Razor file already includes the containing
                // markup indentation that Roslyn will recreate, plus fixed attribute indentation that mapping will reapply.
                // Remove that baseline here so Roslyn only sees the relative indentation within the expression.
                var htmlIndentLevel = 0;
                int? additionalIndentation = null;
                // This is only removed from the generated C# indentation. Unlike additionalIndentation, it must not be
                // passed through LineInfo and reapplied because Roslyn recreates the containing tag indentation structurally.
                var startTagIndentationWidth = 0;
                var attributeNode = node.Ancestors().FirstOrDefault(n => n.IsAnyAttributeSyntax())
                    ?? (previousLineStartedWithAttributeName ? previousTokenParent?.Parent : null);
                if (attributeNode?.Parent is BaseMarkupStartTagSyntax attributeStartTag)
                {
                    GetAttributeIndentation(attributeStartTag, out htmlIndentLevel, out var attributeAdditionalIndentation);
                    additionalIndentation = attributeAdditionalIndentation;
                    // A leading '[' identifies a collection expression. Roslyn preserves its continuation indentation,
                    // so unlike ordinary expressions we must not subtract the start tag indentation.
                    if (!expressionStartsBlockLambda &&
                        _sourceText[node.SpanStart] != '[')
                    {
                        startTagIndentationWidth = _sourceText.Lines[GetLineNumber(attributeStartTag.Name)].GetIndentationSize(_tabSize);
                        if (ElementCausesIndentation(attributeStartTag))
                        {
                            // The start tag is emitted as an open brace, so Roslyn contributes one more structural indent.
                            startTagIndentationWidth += _indentSize;
                        }
                    }
                }

                // First, emit the whitespace, so user spacing is honoured if possible. We do this while taking into account
                // any indentation we want to add to line up attribute content, otherwise we'd end up pushing that content to
                // the right repeatedly.
                var attributeIndentationWidth = startTagIndentationWidth + (htmlIndentLevel * _indentSize) + additionalIndentation.GetValueOrDefault();

                // For lambda attributes like `OnClick=@(() => ...)`, Roslyn already contributes the
                // lambda-body indentation on wrapped lines. If we keep applying the full attribute
                // indentation baseline to those continuation lines, every format pass shifts the block
                // body one level to the right.
                if (expressionStartsBlockLambda &&
                    attributeNode is MarkupAttributeBlockSyntax or MarkupTagHelperAttributeSyntax &&
                    _currentLine.LineNumber > nodeStartLine &&
                    htmlIndentLevel > 0)
                {
                    htmlIndentLevel--;
                }

                if (attributeIndentationWidth <= 0)
                {
                    // Attributes don't affect indentation here, so the user's indentation is all we need.
                    _builder.Append(_sourceText.ToString(TextSpan.FromBounds(_currentLine.Start, _currentFirstNonWhitespacePosition)));
                }
                else
                {
                    // Take the user's indentation, and subtract our desired attribute indentation, so it's not added repeatedly.
                    var indentationWidth = Math.Max(_currentLine.GetIndentationSize(_tabSize) - attributeIndentationWidth, 0);
                    _builder.Append(FormattingUtilities.GetIndentationString(indentationWidth, _insertSpaces, _tabSize));
                }

                // Now emit the contents of the line. If this is the last line of the expression literal, then we want to stop at the
                // end of the node, as there could be other contents afterwards, so work out if we're in that case first.
                var toEndOfNode = _sourceText.GetLinePosition(node.EndPosition).Line == _currentLine.LineNumber;

                var emitSemiColon = false;
                var end = _currentLine.End;

                if (toEndOfNode)
                {
                    // A special case here is if we're inside an explicit expression body, one of the bits of content after the node will
                    // be the final close parens, so we need to emit that or the C# expression won't be valid, and we can't trust the formatter.
                    var potentialExplicitExpression = node.Parent.Parent;
                    if (potentialExplicitExpression is CSharpExplicitExpressionBodySyntax or CSharpImplicitExpressionBodySyntax &&
                        _sourceText.GetLinePosition(potentialExplicitExpression.EndPosition).Line == _currentLine.LineNumber)
                    {
                        emitSemiColon = true;
                        end = potentialExplicitExpression.EndPosition;
                    }
                    else
                    {
                        end = node.EndPosition;
                        // Semi-colons are vitally important for block bodied lambdas, and for expressions that are the entire value
                        // of a component or directive attribute (eg `@onclick="() => Show(1,` ... `2)"`), to not affect subsequent lines
                        emitSemiColon = (expressionStartsBlockLambda || node.Parent is MarkupTagHelperAttributeValueSyntax) &&
                            end != _currentLine.End;
                    }
                }

                var span = TextSpan.FromBounds(_currentFirstNonWhitespacePosition, end);
                _builder.Append(_sourceText.ToString(span));

                // Keep track of how many characters we add to the end of the line, so the formatter knows to ignore them.
                var offsetFromEnd = 0;

                // If we're at the end of an explicit expression, we want to add a semi-colon to the end of the line, so that C# after the
                // expression is formatted correctly. ie, we need to "close" the expression.
                if (emitSemiColon)
                {
                    offsetFromEnd++;
                    _builder.Append(';');
                }

                // Append a comment at the end so whitespace isn't removed, as Roslyn thinks its the end of the line, but it might not be.
                // eg, given "4, 5, @<div></div>", we want Roslyn to keep the space after the last comma, because there is something after it,
                // but we can't let Roslyn see the "@<div>" that it is.
                // We use a multi-line comment because Roslyn has a desire to line up "//" comments with the previous line, which we could interpret
                // as Roslyn suggesting we indent some trailing Html.
                if (end != _currentLine.End)
                {
                    const string EndOfLineComment = " /* */";
                    offsetFromEnd += EndOfLineComment.Length;
                    _builder.Append(EndOfLineComment);
                }

                _builder.AppendLine();

                if (offsetFromEnd == 0)
                {
                    // If we're not doing any extra emitting of our own, then we can safely check for newlines
                    return CreateLineInfo(
                        skippedPreviousLineOriginOffset: skippedPreviousLineOriginOffset,
                        processFormatting: true,
                        htmlIndentLevel: htmlIndentLevel,
                        additionalIndentation: additionalIndentation,
                        checkForNewLines: true);
                }

                return CreateLineInfo(
                    skippedPreviousLineOriginOffset: skippedPreviousLineOriginOffset,
                    processFormatting: true,
                    formattedLength: span.Length,
                    formattedOffsetFromEndOfLine: offsetFromEnd,
                    htmlIndentLevel: htmlIndentLevel,
                    additionalIndentation: additionalIndentation,
                    checkForNewLines: false);
            }

            public override LineInfo VisitCSharpStatementLiteral(CSharpStatementLiteralSyntax node)
            {
                Debug.Assert(node.LiteralTokens.Count > 0);

                // If this is the end of a multi-line CSharp template (ie, RenderFragment) then we need to close
                // out the lambda expression that we started when we opened it.
                // When there are two templates directly following each other, the parser will put the semicolon of one
                // and the declaration of the next in the same literal, so we have to be careful to only do this when the
                // semicolon we find is on the line we're trying to process.
                if (node.LiteralTokens.FirstOrDefault(static t => !t.IsWhitespace()) is { Content: ";" } semicolon &&
                    GetLineNumber(semicolon) == GetLineNumber(_currentToken) &&
                    node.TryGetPreviousSibling(out var previousSibling) &&
                    previousSibling is CSharpTemplateBlockSyntax &&
                    GetLineNumber(previousSibling.GetFirstToken()) != GetLineNumber(previousSibling.GetLastToken()))
                {
                    _builder.AppendLine(";");
                    return CreateLineInfo();
                }

                return VisitCSharpLiteral(node, node.LiteralTokens[^1]);
            }

            private LineInfo VisitCSharpLiteral(RazorSyntaxNode node, RazorSyntaxToken lastToken)
            {
                // If we get here we have a line of code which starts in C#, but Razor being Razor means we can't assume it
                // is entirely C#. For example it could be:
                //
                // Render(@<div></div>);
                //
                // In these situations we simply stop at the transition away from C# and output the line as C#. The only
                // interesting thing we have to do is tell the formatter that we've done that, so it doesn't expect the
                // line contents to match the original line entirely. The Html formatter will have dealt with the bits after
                // the transition anyway.
                //
                // The final quirk is that the node in question can span multiple lines, but the transition can only
                // possibly be on the last line.
                if (lastToken.GetNextToken() is { Kind: SyntaxKind.Transition } token &&
                    GetLineNumber(token) == GetLineNumber(_currentToken))
                {
                    // We can't use node.Span because it can contain newlines from the line before.
                    // Emit the whitespace, so user spacing is honoured if possible
                    _builder.Append(_sourceText.ToString(TextSpan.FromBounds(_currentLine.Start, _currentFirstNonWhitespacePosition)));
                    // Now emit the contents
                    var span = TextSpan.FromBounds(_currentFirstNonWhitespacePosition, node.EndPosition);
                    _builder.Append(_sourceText.ToString(span));

                    // If the template is multiline we emit a block-bodied lambda opener so Roslyn has a statement-friendly
                    // context for the template body. For example:
                    //
                    //     Render(@<div>
                    //         @if (showDetails)
                    //         {
                    //             <p>Hello</p>
                    //         }
                    //     </div>);
                    //
                    // The `@<div> ... </div>` template is in an expression position, but its body can contain statements.
                    // For single-line templates we can get away with a `null` placeholder instead.
                    if (token.Parent?.Parent.Parent is CSharpTemplateBlockSyntax template &&
                        _sourceText.GetLinePositionSpan(template.Span).SpansMultipleLines())
                    {
                        var charsAppended = AppendSyntheticLambdaBodyStart();
                        return CreateLineInfo(
                            skipNextLineIfBrace: true,
                            formattedLength: span.Length,
                            formattedOffsetFromEndOfLine: charsAppended,
                            processFormatting: true,
                            // We turn off check for new lines because that only works if the content doesn't change from the original,
                            // but we're deliberately leaving out a bunch of the original file because it would confuse the Roslyn formatter.
                            checkForNewLines: false);
                    }

                    // Putting a semi-colon on the end might make for invalid C#, but it means this line won't cause indentation,
                    // which is all we need. If we're in an explicit expression body though, we don't want to do this, as the
                    // close paren of the expression will do the same job (and the semi-colon would confuse that).
                    var emitSemiColon = node.Parent.Parent is not CSharpExplicitExpressionBodySyntax;
                    _builder.AppendLine("null");

                    if (emitSemiColon)
                    {
                        _builder.AppendLine(";");
                    }

                    return CreateLineInfo(
                        skipNextLines: emitSemiColon ? 1 : 0,
                        formattedLength: span.Length,
                        formattedOffsetFromEndOfLine: 4, // "null".Length
                        processFormatting: true,
                        // We turn off check for new lines because that only works if the content doesn't change from the original,
                        // but we're deliberately leaving out a bunch of the original file because it would confuse the Roslyn formatter.
                        checkForNewLines: false);
                }

                // If we're here, it means this is a "normal" line of C#, so we can just emit it as is. The exception to this is
                // when we're inside a string literal. We still want to emit it as is, but we need to make sure we tell the formatter
                // to ignore any existing indentation too.
                if (DocumentMappingHelper.IsInStringLiteral(_codeDocument, _csharpSyntaxRoot, _declSyntaxRoot, _currentToken.SpanStart, multilineOnly: true))
                {
                    _builder.AppendLine(_currentLine.ToString());
                    return CreateLineInfo(processIndentation: false, processFormatting: true, checkForNewLines: true);
                }

                return EmitCurrentLineAsCSharp();
            }

            public override LineInfo VisitMarkupStartTag(MarkupStartTagSyntax node)
            {
                return VisitStartTag(node);
            }

            public override LineInfo VisitMarkupTagHelperStartTag(MarkupTagHelperStartTagSyntax node)
            {
                return VisitStartTag(node);
            }

            private LineInfo VisitStartTag(BaseMarkupStartTagSyntax node)
            {
                var closeAngle = node.GetEndTag()?.CloseAngle ?? node.CloseAngle;
                if (HtmlFormattingFacts.HasSignificantWhitespace(node))
                {
                    // The contents of some html tags is significant, so we never want any formatting to happen in their contents
                    if (GetLineNumber(node) == GetLineNumber(node.CloseAngle))
                    {
                        _ignoreUntilLine = GetLineNumber(closeAngle);
                    }

                    return EmitCurrentLineAsComment();
                }

                LineInfo lineInfo;
                if (ElementCausesIndentation(node))
                {
                    // When an element causes indentation, we emit an open brace to tell the C# formatter to indent.
                    lineInfo = EmitOpenBraceLine();
                    RecordEndTagNotStartingALine(node);
                }
                else if (ContainsMultilineCollectionExpressionStartingOnCurrentLine(node))
                {
                    lineInfo = EmitCollectionExpressionAssignmentLine();
                }
                else
                {
                    // This is a single line element, so it doesn't cause indentation.
                    lineInfo = EmitCurrentLineAsComment();
                }

                if (RazorSyntaxFacts.IsScriptOrStyleBlock(node.ParentElement) &&
                    _honourHtmlFormattingUntilLine is null)
                {
                    // If this is an element at the root level, we want to record where it ends. We can't rely on the Visit method
                    // for it, because it might not be at the start of a line. We only care about contents though, so thats why
                    // we are doing this after emitting this line, and subtracting one from the end element line number.
                    var honouredEndLine = GetLineNumber(closeAngle) - 1;
                    if (honouredEndLine > _currentLine.LineNumber)
                    {
                        if (_ignoreIndentationInScriptOrStyleBlocksWithComplexRazor &&
                            RazorSyntaxFacts.ContainsComplexRazorInScriptOrStyleBody(node.ParentElement, _sourceText))
                        {
                            if (GetLineNumber(node.CloseAngle) == _currentLine.LineNumber)
                            {
                                _ignoreUntilLine = GetElementBodyEndLine(node);
                            }
                        }
                        else
                        {
                            _honourHtmlFormattingUntilLine = honouredEndLine;

                            // Walk the ancestors once per multiline script/style block so each content line can reuse the result.
                            _htmlIndentationLevelInGeneratedDocument = GetHtmlIndentationLevel(node);
                        }
                    }
                }

                return lineInfo;
            }

            private int GetHtmlIndentationLevel(BaseMarkupStartTagSyntax startTag)
            {
                var indentationLevel = 0;
                for (RazorSyntaxNode? node = startTag.ParentElement; node is not null; node = node.Parent)
                {
                    if (node is BaseMarkupElementSyntax { StartTag: { } ancestorStartTag } &&
                        ElementCausesIndentation(ancestorStartTag))
                    {
                        indentationLevel++;
                    }
                }

                return indentationLevel;
            }

            private bool ContainsMultilineCollectionExpressionStartingOnCurrentLine(RazorSyntaxNode node)
                => node.DescendantNodes()
                    .OfType<CSharpExpressionLiteralSyntax>()
                    .Any(expression =>
                        GetLineNumber(expression) == _currentLine.LineNumber &&
                        _sourceText.GetLinePositionSpan(expression.Span).SpansMultipleLines() &&
                        _sourceText[expression.SpanStart] == '[');

            public override LineInfo VisitMarkupEndTag(MarkupEndTagSyntax node)
            {
                return VisitEndTag(node);
            }

            public override LineInfo VisitMarkupTagHelperEndTag(MarkupTagHelperEndTagSyntax node)
            {
                return VisitEndTag(node);
            }

            private LineInfo VisitEndTag(BaseMarkupEndTagSyntax node)
            {
                var closesTemplate = TryGetMultilineTemplateClosure(node, out var appendSemicolon);

                // Some start tags, like <html>, don't emit an open brace, so their end tag mustn't emit a close brace either,
                // or it would close whatever C# block the element is in. If the end tag finishes a template though, we still
                // need the close brace for the synthetic lambda body.
                if (!closesTemplate &&
                    node.GetStartTag() is { } startTag &&
                    !ElementCausesIndentation(startTag))
                {
                    _builder.AppendLine("//");
                }
                else
                {
                    // End tags are emited as close braces, to remove the indent their start tag caused. We don't need to worry
                    // about single-line elements here, because these Visit methods only ever see the first node on a line.
                    _builder.Append('}');

                    // Close multiline template lambdas when the template ends on this line.
                    if (closesTemplate && appendSemicolon)
                    {
                        _builder.Append(';');
                    }

                    _builder.AppendLine();
                }

                return TryVisitSiblingStartTagOnSameLine(node) ?? CreateLineInfo();
            }

            private LineInfo? TryVisitSiblingStartTagOnSameLine(BaseMarkupEndTagSyntax endTag)
            {
                if (FindSiblingStartTagToVisitOnSameLine(endTag) is { } startTag)
                {
                    // Capture the end tag's indentation before visiting the sibling, which can change formatting state.
                    var lineInfo = CreateLineInfo(skipNextLines: 1);
                    VisitStartTag(startTag);
                    return lineInfo;
                }

                return null;
            }

            private BaseMarkupStartTagSyntax? FindSiblingStartTagToVisitOnSameLine(BaseMarkupEndTagSyntax endTag)
            {
                // The Html formatter can leave sibling elements on the same line as this end tag. Skip any single-line
                // siblings, then find the first multiline start tag so its contents get the right indentation. eg:
                //
                // </section><span>hi</span><section>
                //    ^         ^               ^
                //    |         |               The multiline start tag we find
                //    |         A single-line sibling we skip
                //    The end tag we're looking at
                var nextToken = endTag.CloseAngle.GetNextToken();
                while (nextToken != default && nextToken.SpanStart < _currentLine.End)
                {
                    if (nextToken.Kind == SyntaxKind.Whitespace)
                    {
                        nextToken = nextToken.GetNextToken();
                        continue;
                    }

                    if (nextToken.Parent is not BaseMarkupStartTagSyntax startTag || nextToken != startTag.OpenAngle)
                    {
                        break;
                    }

                    if (ElementCausesIndentation(startTag))
                    {
                        if (!HtmlFormattingFacts.HasSignificantWhitespace(startTag))
                        {
                            return startTag;
                        }

                        break;
                    }

                    nextToken = startTag.ParentElement.GetLastToken().GetNextToken();
                }

                return null;
            }

            private void RecordEndTagNotStartingALine(BaseMarkupStartTagSyntax startTag)
            {
                // The Visit methods only ever see the first node on a line, so an end tag that comes later in the line, eg:
                //
                // <div>
                //     @* comment *@ </div>
                //
                // won't be visited, and won't emit the close brace that matches the open brace we just emitted. Without it,
                // everything after the element would be indented one level too deep, so we remember which line the end tag is on.
                // If the end tag continues onto another line, then that line starts inside the end tag, and VisitEndTag will
                // emit the close brace for it.
                if (startTag.GetEndTag() is not { } endTag)
                {
                    return;
                }

                var endTagLine = _sourceText.Lines.GetLineFromPosition(endTag.Position);
                if (endTagLine.GetFirstNonWhitespacePosition() == endTag.Position ||
                    endTag.EndPosition > endTagLine.End)
                {
                    return;
                }

                _closeBraceCountsByLine.TryGetValue(endTagLine.LineNumber, out var count);
                _closeBraceCountsByLine[endTagLine.LineNumber] = count + 1;
            }

            private LineInfo EmitCloseBracesForEndTagsLaterInLine(LineInfo lineInfo, int lineNumber)
            {
                // Lines that might be followed by an open brace, depending on how Roslyn formats them, can't also be followed by
                // close braces that we skip, so we leave those alone.
                if (lineInfo.SkipNextLineIfBrace ||
                    !_closeBraceCountsByLine.TryGetValue(lineNumber, out var closeBraceCount))
                {
                    return lineInfo;
                }

                // We emit the close braces on lines after this one, which leaves this line indented as content of the element,
                // and skip those lines when mapping the formatted document back.
                for (var i = 0; i < closeBraceCount; i++)
                {
                    _builder.AppendLine("}");
                }

                return lineInfo with { SkipNextLines = lineInfo.SkipNextLines + closeBraceCount };
            }

            private LineInfo EmitOpenBracesForStartTagsLaterInLine(LineInfo lineInfo)
            {
                // The Visit methods only ever see the first node on a line, so a start tag that comes later in the line, eg:
                //
                // <div>
                //     text <span>
                //         a
                //     </span>
                // </div>
                //
                // won't be visited, and won't emit the open brace that its end tag will close. Without it, the contents of the
                // element, and everything after it, would be indented one level too shallow. Lines that might be followed by an
                // open brace, depending on how Roslyn formats them, are left alone for the same reason as close braces are, and so
                // are lines we're not formatting.
                if (lineInfo.SkipNextLineIfBrace ||
                    _ignoreUntilLine is { } ignoreUntilLine && ignoreUntilLine > _currentLine.LineNumber)
                {
                    return lineInfo;
                }

                // A line that starts with an end tag already visits a multiline sibling start tag after it, so we leave that one alone.
                var siblingVisited = _currentToken.Parent is BaseMarkupEndTagSyntax endTag
                    ? FindSiblingStartTagToVisitOnSameLine(endTag)
                    : null;

                var openBraceCount = 0;
                for (var token = _currentToken.GetNextToken();
                    token.Kind != SyntaxKind.None && token.Position < _currentLine.End;
                    token = token.GetNextToken())
                {
                    if (token.Parent is CSharpStatementLiteralSyntax or MarkupTransitionSyntax ||
                        token.Parent is RazorMetaCodeSyntax { Parent: not CSharpExplicitExpressionBodySyntax })
                    {
                        // Markup after C# code on the same line, or in a template, is handled by the C# formatting, so we stop. The
                        // parentheses of an explicit expression are the exception, because the expression is only a comment in the
                        // generated document, so what follows it is still markup.
                        break;
                    }

                    if (token.Kind == SyntaxKind.OpenAngle &&
                        token.Parent is BaseMarkupStartTagSyntax startTag &&
                        startTag != siblingVisited &&
                        !CloseAngleStartsItsLine(startTag) &&
                        !HtmlFormattingFacts.HasSignificantWhitespace(startTag) &&
                        ElementCausesIndentation(startTag))
                    {
                        openBraceCount++;
                        RecordEndTagNotStartingALine(startTag);
                    }
                }

                // We emit the open braces on lines after this one, which leaves this line indented as content of the element's
                // parent, and skip those lines when mapping the formatted document back.
                for (var i = 0; i < openBraceCount; i++)
                {
                    _builder.AppendLine("{");
                }

                return lineInfo with { SkipNextLines = lineInfo.SkipNextLines + openBraceCount };
            }

            private bool CloseAngleStartsItsLine(BaseMarkupStartTagSyntax startTag)
            {
                // A start tag that continues onto later lines emits its own open brace when we visit a line that starts with its
                // close angle bracket, so it must not also be emitted here, or the element would be opened twice.
                var closeAngleLine = _sourceText.Lines.GetLineFromPosition(startTag.CloseAngle.SpanStart);
                return closeAngleLine.LineNumber > _currentLine.LineNumber &&
                    closeAngleLine.GetFirstNonWhitespacePosition() == startTag.CloseAngle.SpanStart;
            }

            private bool ElementCausesIndentation(BaseMarkupStartTagSyntax node)
            {
                if (node.Name.Content.Equals("html", StringComparison.OrdinalIgnoreCase))
                {
                    // <html> doesn't cause indentation in Visual Studio or VS Code, so we honour that.
                    return false;
                }

                if (node.IsSelfClosing())
                {
                    // Self-closing elements don't cause indentation
                    return false;
                }

                if (node.IsVoidElement())
                {
                    // Void elements don't cause indentation
                    return false;
                }

                if (node.GetEndTag() is { } endTag &&
                    GetLineNumber(endTag) == GetLineNumber(node.CloseAngle))
                {
                    // End tag is on the same line as the start tag's close angle bracket
                    return false;
                }

                return true;
            }

            public override LineInfo VisitRazorMetaCode(RazorMetaCodeSyntax node)
            {
                // This could be a directive attribute, like @bind-Value="asdf"
                if (TryVisitAttribute(node) is { } result)
                {
                    return result;
                }

                // Meta code is a few things, and mostly they're valid C#, but one case we have to specifically handle is
                // bound attributes that start on their own line, eg the second line of:
                //
                // <Thing foo="bar"
                //        @bind-value="baz" />
                if (node.MetaCode is [{ Kind: SyntaxKind.Transition }, ..])
                {
                    // This is not C# so we just need to avoid the default visit
                    return EmitCurrentLineAsComment();
                }

                if (node is
                    {
                        Parent: CSharpExplicitExpressionBodySyntax,
                        MetaCode: [{ Kind: SyntaxKind.RightParenthesis } paren]
                    } &&
                    paren.GetPreviousToken() is { Parent: CSharpExpressionLiteralSyntax literal })
                {
                    // This is the close bracket of a multi-line "@( .. )" expression at the start of a line, ie the last line of:
                    //
                    //    @(DateTime.
                    //      Now
                    //    )
                    //
                    // This needs some funky handling because there could be non-C# after the close parens, but fortunately
                    // the method we already have that handles the intervening lines has all of the right code.
                    return VisitMultilineCSharpExpressionLiteral(literal);
                }

                return EmitCurrentLineAsCSharp();
            }

            public override LineInfo VisitMarkupEphemeralTextLiteral(MarkupEphemeralTextLiteralSyntax node)
            {
                // A MarkupEphemeralTextLiteral is an escaped @ sign, eg in CSS "@@font-face". We just treat it like markup text
                if (IsQuotedAttributeValueContinuation(node))
                {
                    // The leading whitespace is part of an attribute value, see VisitMarkupTextLiteral.
                    return EmitCurrentLineWithNoFormatting();
                }

                return EmitCurrentLineAsComment();
            }

            public override LineInfo VisitMarkupTextLiteral(MarkupTextLiteralSyntax node)
            {
                if (node.Parent is MarkupCommentBlockSyntax comment)
                {
                    return VisitMarkupCommentBlock(comment);
                }

                if (TryVisitAttribute(node) is { } result)
                {
                    return result;
                }

                if (IsQuotedAttributeValueContinuation(node))
                {
                    // This line continues a quoted attribute value that started on a previous line, eg the second line of:
                    //
                    // <p class="a
                    //    b c"
                    //
                    // The leading whitespace is part of the attribute value, so changing it would change the value.
                    return EmitCurrentLineWithNoFormatting();
                }

                return EmitCurrentLineAsComment();
            }

            private bool IsQuotedAttributeValueContinuation(RazorSyntaxNode node)
            {
                // The node at the start of the line is a known, short distance from the attribute whose value contains it:
                //
                // Html attribute:   MarkupAttributeBlock > GenericBlock > MarkupLiteralAttributeValue > MarkupTextLiteral
                //                   MarkupAttributeBlock > GenericBlock > MarkupBlock > MarkupTextLiteral (for an "@@" escape)
                //                   MarkupAttributeBlock > GenericBlock > MarkupDynamicAttributeValue > GenericBlock > CSharpCodeBlock > expression
                // Tag helper and    Attribute > MarkupTagHelperAttributeValue > MarkupTextLiteral
                // directive         Attribute > MarkupTagHelperAttributeValue > MarkupLiteralAttributeValue > MarkupTextLiteral
                // attribute:        Attribute > MarkupTagHelperAttributeValue > MarkupBlock > MarkupTextLiteral (for an "@@" escape)
                //                   Attribute > MarkupTagHelperAttributeValue > MarkupBlock > CSharpCodeBlock > expression
                //                   Attribute > MarkupTagHelperAttributeValue > MarkupDynamicAttributeValue > GenericBlock > CSharpCodeBlock > expression
                //
                // In legacy (.cshtml) files, "data-*" attributes aren't conditional, so their values are flatter, and the first "@"
                // of an "@@" escape is a MarkupEphemeralTextLiteral:
                //
                // Html attribute:   MarkupAttributeBlock > GenericBlock > MarkupTextLiteral or MarkupEphemeralTextLiteral
                //                   MarkupAttributeBlock > GenericBlock > CSharpCodeBlock > expression
                // Tag helper        Attribute > MarkupTagHelperAttributeValue > MarkupTextLiteral or MarkupEphemeralTextLiteral
                // attribute:        Attribute > MarkupTagHelperAttributeValue > CSharpCodeBlock > expression
                //
                // A closing quote on its own line is the attribute's ValueSuffix, so its parent is the attribute itself.
                var parent = node.Parent;
                if (node is CSharpExplicitExpressionSyntax or CSharpImplicitExpressionSyntax)
                {
                    parent = parent switch
                    {
                        CSharpCodeBlockSyntax { Parent: GenericBlockSyntax { Parent: MarkupDynamicAttributeValueSyntax value } } => value,
                        CSharpCodeBlockSyntax { Parent: MarkupBlockSyntax or GenericBlockSyntax or MarkupTagHelperAttributeValueSyntax } codeBlock => codeBlock.Parent,
                        _ => null
                    };
                }

                if (parent is MarkupLiteralAttributeValueSyntax or MarkupDynamicAttributeValueSyntax or MarkupBlockSyntax)
                {
                    parent = parent.Parent;
                }

                if (parent is GenericBlockSyntax or MarkupTagHelperAttributeValueSyntax)
                {
                    parent = parent.Parent;
                }

                var valuePrefix = parent switch
                {
                    MarkupAttributeBlockSyntax attribute => attribute.ValuePrefix,
                    MarkupTagHelperAttributeSyntax attribute => attribute.ValuePrefix,
                    MarkupTagHelperDirectiveAttributeSyntax attribute => attribute.ValuePrefix,
                    _ => null
                };

                // The value prefix is the opening quote, so if it's on an earlier line, and we're after it, then we're inside
                // the value.
                return valuePrefix is { Width: > 0 } &&
                    _currentFirstNonWhitespacePosition >= valuePrefix.EndPosition &&
                    GetLineNumber(valuePrefix) < _currentLine.LineNumber;
            }

            public override LineInfo VisitMarkupCommentBlock(MarkupCommentBlockSyntax node)
            {
                // The contents of html comments might be significant (eg tables or ASCII flow charts),
                // so we never want any formatting to happen inside them.
                _ignoreUntilLine = _sourceText.Lines.GetLineFromPosition(node.EndPosition).LineNumber;

                return EmitCurrentLineAsComment();
            }

            private LineInfo? TryVisitAttribute(RazorSyntaxNode node)
            {
                if (RazorSyntaxFacts.IsAttributeName(node, out var startTag))
                {
                    GetAttributeIndentation(startTag, out var htmlIndentLevel, out var additionalIndentation);

                    // Keep collection-expression scaffolding scoped to this attribute instead of another attribute on the tag.
                    var attributeNode = node.Parent;
                    Debug.Assert(attributeNode?.IsAnyAttributeSyntax() == true);
                    if (attributeNode is not null &&
                        ContainsMultilineCollectionExpressionStartingOnCurrentLine(attributeNode))
                    {
                        return EmitCollectionExpressionAssignmentLine(htmlIndentLevel, additionalIndentation);
                    }

                    // Self-closing tags can be the last line of a multiline template, so emit the synthetic close here.
                    if (startTag.IsSelfClosing() &&
                        GetLineNumber(startTag.CloseAngle) == _currentLine.LineNumber &&
                        TryGetMultilineTemplateClosure(startTag, out _))
                    {
                        return EmitSyntheticLambdaBodyCloseLine(startTag, htmlIndentLevel, additionalIndentation);
                    }

                    if (HtmlFormattingFacts.HasSignificantWhitespace(startTag) &&
                        GetLineNumber(node) == GetLineNumber(startTag.CloseAngle))
                    {
                        // If this is the last line of a tag that shouldn't be indented, honour that
                        _ignoreUntilLine = GetLineNumber(startTag.GetEndTag()?.CloseAngle ?? startTag.CloseAngle);
                    }
                    else if (_ignoreIndentationInScriptOrStyleBlocksWithComplexRazor &&
                        GetLineNumber(node) == GetLineNumber(startTag.CloseAngle) &&
                        startTag.ParentElement is { } element &&
                        RazorSyntaxFacts.IsScriptOrStyleBlock(element) &&
                        RazorSyntaxFacts.ContainsComplexRazorInScriptOrStyleBody(element, _sourceText))
                    {
                        // A multiline start tag reaches this path on its final attribute line. Start ignoring after that so
                        // only the body keeps its indentation; otherwise the start tag's continuation lines would be ignored too.
                        var ignoredEndLine = GetElementBodyEndLine(startTag);
                        if (ignoredEndLine > _currentLine.LineNumber)
                        {
                            _ignoreUntilLine = ignoredEndLine;
                        }
                    }

                    return EmitCurrentLineAsComment(htmlIndentLevel: htmlIndentLevel, additionalIndentation: additionalIndentation);
                }

                return null;
            }

            private int GetElementBodyEndLine(BaseMarkupStartTagSyntax startTag)
            {
                var endTag = startTag.GetEndTag();
                Debug.Assert(endTag is not null);

                var endTagLine = _sourceText.Lines.GetLineFromPosition(endTag.SpanStart);
                // Exclude a line containing only the end tag, but include it when body content appears before the end tag.
                return endTagLine.GetFirstNonWhitespacePosition() == endTag.SpanStart
                    ? endTagLine.LineNumber - 1
                    : endTagLine.LineNumber;
            }

            private LineInfo EmitCollectionExpressionAssignmentLine(int htmlIndentLevel = 0, int? additionalIndentation = null)
            {
                // Without an expression context, C# parses the leading '[' as an attribute list and loses the element's
                // structural indentation. This line is synthetic, so only its indentation is mapped back to Razor.
                _builder.AppendLine("_ =");
                return CreateLineInfo(htmlIndentLevel: htmlIndentLevel, additionalIndentation: additionalIndentation);
            }

            private void GetAttributeIndentation(BaseMarkupStartTagSyntax startTag, out int htmlIndentLevel, out int additionalIndentation)
            {
                additionalIndentation = 0;
                var startTagAddsIndentation = ElementCausesIndentation(startTag) && !HtmlFormattingFacts.HasSignificantWhitespace(startTag);
                var firstAttribute = startTag.Attributes[0];
                var firstAttributeNameSpan = RazorSyntaxFacts.GetFullAttributeNameSpan(firstAttribute);

                if (_attributeIndentStyle == AttributeIndentStyle.IndentByOne)
                {
                    // Indent attributes by one level to match child elements.
                    htmlIndentLevel = startTagAddsIndentation ? 0 : 1;
                }
                else if (_attributeIndentStyle == AttributeIndentStyle.IndentByTwo)
                {
                    // Indent attributes by two levels to differentiate them from child elements.
                    htmlIndentLevel = startTagAddsIndentation ? 1 : 2;
                }
                else if (_attributeIndentStyle == AttributeIndentStyle.AlignWithFirst)
                {
                    // Align attributes with the first attribute in their tag.
                    // We need to line up with the first attribute, but the start tag might not be the first thing on the line,
                    // so it's really relative to the first non-whitespace character on the line. We use the line that the attribute
                    // is on, just in case it's not on the same line as the start tag.
                    var lineStart = _sourceText.Lines[GetLineNumber(firstAttributeNameSpan)].GetFirstNonWhitespacePosition().GetValueOrDefault();
                    htmlIndentLevel = FormattingUtilities.GetIndentationLevel(firstAttributeNameSpan.Start - lineStart, _indentSize, out additionalIndentation);

                    if (startTagAddsIndentation &&
                        GetLineNumber(firstAttributeNameSpan) == GetLineNumber(startTag.Name))
                    {
                        // If the element has caused indentation, then we'll want to take one level off our attribute indentation to
                        // compensate.
                        htmlIndentLevel--;
                    }
                }
                else
                {
                    throw new InvalidOperationException($"Unknown attribute indentation style '{_attributeIndentStyle}'.");
                }

                if (TemplateStartAddsIndentation(startTag, firstAttributeNameSpan) && htmlIndentLevel > 0)
                {
                    // Inline multiline templates already contribute a continuation indent through the synthetic lambda body.
                    htmlIndentLevel--;
                }
            }

            private bool TemplateStartAddsIndentation(BaseMarkupStartTagSyntax startTag, TextSpan firstAttributeNameSpan)
            {
                if (GetContainingTemplate(startTag) is not { } template ||
                    !_sourceText.GetLinePositionSpan(template.Span).SpansMultipleLines() ||
                    GetLineNumber(template.GetFirstToken()) != GetLineNumber(startTag.Name) ||
                    GetLineNumber(firstAttributeNameSpan) != GetLineNumber(startTag.Name))
                {
                    return false;
                }

                var templateLine = _sourceText.Lines[GetLineNumber(template.GetFirstToken())];
                return templateLine.GetFirstNonWhitespacePosition() is int firstNonWhitespacePosition &&
                    template.GetFirstToken().Position > firstNonWhitespacePosition;
            }

            public override LineInfo VisitMarkupTransition(MarkupTransitionSyntax node)
            {
                // A transition to Html means the start of a RenderFragment. These are challenging because conceptually
                // they are like a Write() call, because their contents are sent to the output, but they can also contain
                // statements. eg:
                //
                // RenderFragment f =
                //     @<div>
                //          @if (true)
                //          {
                //              <p>Some text</p>
                //          }
                //     </div>;
                //
                // If we convert that to C# the way we normally do, we end up with statements in a C# context where only
                // expressions are valid. To avoid that, we need to emit C# such that we can be sure we're in a context
                // where statements are valid. To do this we emit a block bodied lambda expression. Ironically this whole
                // formatting engine arguably exists because the compiler loves to emit lambda expressions, but they're
                // really annoying to format. This just happens to be the one case where a lambda is the right choice.

                // Emit the whitespace, so user spacing is honoured if possible
                _builder.Append(_sourceText.ToString(TextSpan.FromBounds(_currentLine.Start, _currentFirstNonWhitespacePosition)));

                // If its a one-line render fragment, then we don't need to worry.
                if (GetLineNumber(node.Parent.GetLastToken()) == GetLineNumber(_currentToken))
                {
                    _builder.AppendLine("null;");
                    return CreateLineInfo();
                }

                // Roslyn may move the opening brace to the next line, depending on its options. Unlike with code block
                // formatting where we put the opening brace on the next line ourselves (and Roslyn might bring it back)
                // if we do that for lambdas, Roslyn won't adjust the opening brace position at all. See, told you lambdas
                // were annoying to format.
                return EmitSyntheticLambdaBodyStartLine();
            }

            public override LineInfo VisitRazorCommentBlock(RazorCommentBlockSyntax node)
            {
                // Every line of a multiline Razor comment will hit this method, but we have two different ways to handle it.
                // For the start comment, we output a C# comment, so it gets indented as normal. For all of the other lines,
                // we just tell the formatter to completely skip this line. The Html formatter also skips comment lines, so
                // they will be left exactly as the user wrote them.
                if (_currentToken.Kind == SyntaxKind.RazorCommentTransition)
                {
                    return EmitCurrentLineAsComment();
                }

                // Do nothing for any lines inside the comment
                return EmitCurrentLineWithNoFormatting();
            }

            public override LineInfo VisitCSharpTransition(CSharpTransitionSyntax node)
            {
                // Empty transition we just emit as nothing interesting
                if (node.Parent is null)
                {
                    return EmitCurrentLineAsComment();
                }

                // Other transitions, we decide based on the parent
                return base.Visit(node.Parent);
            }

            public override LineInfo VisitCSharpImplicitExpression(CSharpImplicitExpressionSyntax node)
            {
                // This matches like @DateTime.Now, which you would think we want to format as C#, but there can be multiple of them
                // on the same line, and they don't have to be the first thing on the line. We handle these above in GetCSharpDocumentContents,
                // so we can actually just emit these lines as a comment so the indentation is correct, and then let the code above
                // handle them. Essentially, whether these are at the start or int he middle of a line is irrelevant.

                // The exception to this is if the implicit expressions are multi-line. In that case, it's possible that the contents
                // of this line (ie, the first line) will affect the indentation of subsequent lines. Emitting this as a comment, won't
                // help when we emit the following lines in their original form. So lets do that for this line too. Since it's multi-line
                // we know, by definition, there can't be more than one on this line anyway.

                if (_sourceText.GetLinePositionSpan(node.Span).SpansMultipleLines())
                {
                    var csharpCode = ((CSharpImplicitExpressionBodySyntax)node.Body).CSharpCode;
                    return VisitCSharpCodeBlock(node, csharpCode);
                }

                return EmitSingleLineExpressionLine(node);
            }

            private LineInfo EmitSingleLineExpressionLine(RazorSyntaxNode node)
            {
                if (IsQuotedAttributeValueContinuation(node))
                {
                    // This line continues a quoted attribute value that started on a previous line, eg the second line of:
                    //
                    // <p title="first
                    //    @(1 + 2)"
                    //
                    // The leading whitespace is part of the attribute value. The expression itself is still formatted, along
                    // with any others on this line, by the additional lines we emit in Generate.
                    return EmitCurrentLineWithNoFormatting();
                }

                return EmitCurrentLineAsComment();
            }

            public override LineInfo VisitCSharpExplicitExpression(CSharpExplicitExpressionSyntax node)
            {
                // If this is a single line expression, we handle it like we do for implicit expressions, irrelevant
                // of whether its at the start or in the middle of the line.
                var body = (CSharpExplicitExpressionBodySyntax)node.Body;
                var closeParen = body.CloseParen;
                var csharpCode = body.CSharpCode;
                if (GetLineNumber(closeParen) == GetLineNumber(node))
                {
                    return EmitSingleLineExpressionLine(node);
                }

                return VisitCSharpCodeBlock(node, csharpCode);
            }

            private LineInfo VisitCSharpCodeBlock(RazorSyntaxNode node, CSharpCodeBlockSyntax csharpCode)
            {
                // If this spans multiple lines however, the indentation of this line will affect the next, so we handle it in the
                // same way we handle a C# literal syntax. That includes checking if the C# doesn't go to the end of the line.
                // If the whole explicit expression is C#, then the children will be a single CSharpExpressionLiteral. If not, there
                // will be multiple children, and the second one is not C#, so thats the one we need to exclude from the generated
                // document.
                if (csharpCode.Children is [_, { } secondChild, ..] &&
                    GetLineNumber(secondChild) == GetLineNumber(node))
                {
                    // Emit the whitespace, so user spacing is honoured if possible
                    _builder.Append(_sourceText.ToString(TextSpan.FromBounds(_currentLine.Start, _currentFirstNonWhitespacePosition)));
                    var span = TextSpan.FromBounds(_currentFirstNonWhitespacePosition + 1, secondChild.Position);
                    _builder.Append(_sourceText.ToString(span));

                    if (secondChild is CSharpTemplateBlockSyntax template &&
                        _sourceText.GetLinePositionSpan(template.Span).SpansMultipleLines())
                    {
                        // This is the explicit-expression version of the RenderFragment case above, e.g.
                        //
                        //     @(BuildFragment(@<div>
                        //         @if (showDetails)
                        //         {
                        //             <p>Hello</p>
                        //         }
                        //     </div>))
                        //
                        // The C# before the template stays on this line, but the template body still needs a synthetic
                        // lambda opener so Roslyn can format any statements nested inside the template.
                        var charsAppended = AppendSyntheticLambdaBodyStart();
                        return CreateLineInfo(
                            skipNextLineIfBrace: true,
                            originOffset: 1,
                            formattedLength: span.Length,
                            formattedOffsetFromEndOfLine: charsAppended,
                            processFormatting: true,
                            // We turn off check for new lines because that only works if the content doesn't change from the original,
                            // but we're deliberately leaving out a bunch of the original file because it would confuse the Roslyn formatter.
                            checkForNewLines: false);
                    }

                    // Append a comment at the end so whitespace isn't removed, as Roslyn thinks its the end of the line, but we know it isn't.
                    _builder.AppendLine(" //");

                    return CreateLineInfo(
                        formattedLength: span.Length,
                        formattedOffsetFromEndOfLine: 3,
                        originOffset: 1,
                        processFormatting: true,
                        // We turn off check for new lines because that only works if the content doesn't change from the original,
                        // but we're deliberately leaving out a bunch of the original file because it would confuse the Roslyn formatter.
                        checkForNewLines: false);
                }

                // Multi-line expressions are often not formatted by Roslyn much at all, but it will often move subsequent lines
                // relative to the first, so make sure we include the users indentation so everything moves together, and is stable.
                _builder.Append(_sourceText.ToString(TextSpan.FromBounds(_currentLine.Start, _currentFirstNonWhitespacePosition)));
                _builder.AppendLine(_sourceText.ToString(TextSpan.FromBounds(_currentToken.Position + 1, _currentLine.End)));
                return CreateLineInfo(
                    processFormatting: true,
                    checkForNewLines: true,
                    originOffset: 1,
                    formattedOffset: 0);
            }

            public override LineInfo VisitCSharpCodeBlock(CSharpCodeBlockSyntax node)
            {
                // Matches things like @if, so skip the first character, but output as C# otherwise
                // Make sure to output leading whitespace, if any, as Roslyn can move multi-line constructs relative to the first
                // line, and if we don't maintain input whitespace, we're effectively de-denting, which means when it re-indents,
                // Roslyn will indent other lines, causing them to migrate right over time.
                _builder.Append(_sourceText.ToString(TextSpan.FromBounds(_currentLine.Start, _currentFirstNonWhitespacePosition)));
                _builder.AppendLine(_sourceText.ToString(TextSpan.FromBounds(_currentToken.Position + 1, _currentLine.End)));

                return CreateLineInfo(
                    processFormatting: true,
                    checkForNewLines: true,
                    originOffset: 1,
                    formattedOffset: 0);
            }

            public override LineInfo VisitCSharpStatement(CSharpStatementSyntax node)
            {
                // Matches "@{".
                // Logically we can just output an open brace, but there is one quirk we have to handle, which is if there is nothing but
                // whitespace between the open and close braces, then we have to check if they're on the same line. Otherwise we'd output
                // and open brace and there would be no matching close. Fortunately in this situation we don't actually have to do anything
                // because an empty set of braces has no flow on effects. If we wanted to be opinionated and shrink the whitespace down
                // to a single space, that would be a job for the RazorFormattingPass.
                var body = (CSharpStatementBodySyntax)node.Body;
                if (GetLineNumber(body.OpenBrace) == GetLineNumber(body.CloseBrace))
                {
                    return EmitCurrentLineAsComment();
                }

                // We don't need to worry about formatting, or offsetting, because the RazorFormattingPass will
                // have ensured this node is followed by a newline, and if there was a space between the "@" and "{"
                // then it wouldn't be a CSharpStatementSyntax so we wouldn't be here!
                return EmitOpenBraceLine();
            }

            public override LineInfo VisitRazorDirective(RazorDirectiveSyntax node)
            {
                // Unfortunately the Razor syntax tree doesn't distinguish many different directives with different syntax node types,
                // so this method is handles way more cases that ideally it would. Sorry! I've split it up into separate methods
                // so we can pretend, for readability of those methods, if not this one.

                if (node.IsAttributeDirective(out var attribute))
                {
                    return VisitAttributeDirective(attribute);
                }

                if (node.IsConstrainedTypeParamDirective(out var typeParam, out var conditions))
                {
                    return VisitTypeParamDirective(typeParam, conditions);
                }

                if (node.IsCodeDirective() ||
                    node.IsFunctionsDirective())
                {
                    return VisitCodeOrFunctionsDirective();
                }

                // All other directives that have braces are handled here
                if (node.DirectiveBody.CSharpCode.Children.TryGetOpenBraceToken(out var brace) &&
                    // If the open brace is on the same line as the directive, then we need to ensure the contents are indented.
                    GetLineNumber(brace) == GetLineNumber(_currentToken))
                {
                    return EmitOpenBraceLine();
                }

                // If the brace is on a different line, then we don't need to do anything, as the brace will be output when
                // processing the next line.
                return EmitCurrentLineAsComment();
            }

            private LineInfo VisitCodeOrFunctionsDirective()
            {
                // If its an @code or @functions we want to wrap the contents in a class so that access modifiers
                // on any members declared within it are valid, and will be formatted as appropriate.
                // We let the users content be the class name, as it will either be "@code" or "@functions", which
                // are both valid, and it might have an open brace after it, or that might be on the next line,
                // but if we just let that flow to the generated document, we don't need to do any fancy checking.
                _builder.Append("class ");
                _builder.AppendLine(_currentLine.ToString());

                return CreateLineInfo(skipNextLineIfBrace: true);
            }

            public override LineInfo VisitRazorUsingDirective(RazorUsingDirectiveSyntax node)
            {
                // For @using we just skip over the @ and format as a C# using directive
                // "@using System" to "using System"
                // Roslyn's parser is smart enough to not care about missing semicolons.
                _builder.AppendLine(_sourceText.ToString(TextSpan.FromBounds(_currentToken.Position + 1, _currentLine.End)));
                return CreateLineInfo(
                    processFormatting: true,
                    originOffset: 1,
                    formattedOffset: 0);
            }

            public override LineInfo VisitRazorDocumentationDirective(RazorDocumentationDirectiveSyntax node)
            {
                // We want Roslyn's documentation-comment formatting, not C# statement formatting or our own
                // XML formatter. Replace the Razor header/braces with C# doc-comment delimiters, essentially
                // the same way the compiler emits these directives:
                //
                // @documentation {             /**
                //     <summary>...</summary>        <summary>...</summary>
                // }                            */
                //
                // Like the rest of this visitor, we emit only the current line. Keeping the same number of
                // lines lets LineInfo map Roslyn's formatted output back to the Razor document. Roslyn decides
                // how to reindent comment exteriors; we don't normalise the XML text ourselves.
                var children = node.DirectiveBody.CSharpCode.Children;
                // An incomplete or invalid directive (particularly one containing "*/") cannot safely form
                // a C# doc comment. Emit an inert placeholder instead, so it cannot affect subsequent code.
                // When the opening brace is on a later line, the header also needs a placeholder until then.
                if (node.GetDiagnostics().Any(static diagnostic => diagnostic.Severity == RazorDiagnosticSeverity.Error) ||
                    !children.TryGetOpenBraceToken(out var openBrace) ||
                    !children.TryGetCloseBraceToken(out var closeBrace) ||
                    _currentLine.LineNumber < GetLineNumber(openBrace))
                {
                    return EmitCurrentLineAsComment();
                }

                // XML can share a line with either brace, including a wholly single-line directive.
                // Select only this line's portion of the body, excluding the Razor header and braces.
                var isOpeningLine = _currentLine.LineNumber == GetLineNumber(openBrace);
                var isClosingLine = _currentLine.LineNumber == GetLineNumber(closeBrace);
                var contentStart = isOpeningLine ? openBrace.Span.End : _currentLine.Start;
                var contentEnd = isClosingLine ? closeBrace.Position : _currentLine.End;

                // The space prevents a leading '/' or '*' in the body from closing the comment or turning
                // it into an ordinary block comment.
                const string commentStart = "/** ";
                const string commentEnd = "*/";
                if (isOpeningLine)
                {
                    // Roslyn reindents multiline comments relative to their opener. Preserve its original
                    // column so the body moves by the same delta, rather than drifting on repeated formatting.
                    _builder.Append(_sourceText.ToString(TextSpan.FromBounds(_currentLine.Start, _currentFirstNonWhitespacePosition)));
                    _builder.Append(commentStart);
                }

                _builder.Append(_sourceText.ToString(TextSpan.FromBounds(contentStart, contentEnd)));
                if (isClosingLine)
                {
                    _builder.Append(commentEnd);
                }

                _builder.AppendLine();

                // LineInfo handles leading indentation separately. Content edits map only the XML: skip the
                // Razor prefix on the original side and the synthetic delimiters on the formatted side.
                // A zero FormattedLength normally means "the rest of the line", so disable content edits when
                // there is no body text to map (e.g. a closing-brace-only line). Indentation can still change.
                var originalStart = Math.Max(contentStart, _currentFirstNonWhitespacePosition);
                var originalLength = Math.Max(0, contentEnd - originalStart);
                return CreateLineInfo(
                    processFormatting: originalLength > 0,
                    originOffset: originalStart - _currentFirstNonWhitespacePosition,
                    formattedLength: originalLength,
                    formattedOffset: isOpeningLine ? commentStart.Length : 0,
                    formattedOffsetFromEndOfLine: isClosingLine ? commentEnd.Length : 0);
            }

            private LineInfo VisitTypeParamDirective(RazorSyntaxNode typeParam, RazorSyntaxNode conditions)
            {
                // For @typeparam we just need C# to format things after the "where", so we construct a local function that looks right
                // "@typeparam T where T : IDisposable" to "void F<T>() where T : IDisposable"
                // This is one of the weirder ones.
                var methodDef = $"void F<{typeParam.GetContent()}>() ";
                _builder.Append(methodDef);
                _builder.AppendLine(conditions.GetContent());
                _builder.AppendLine("=> null");

                return CreateLineInfo(
                    skipNextLines: 1,
                    processFormatting: true,
                    originOffset: conditions.SpanStart - _currentToken.Position,
                    formattedOffset: methodDef.Length);
            }

            private LineInfo VisitAttributeDirective(RazorSyntaxNode attribute)
            {
                // For @attribute we skip over the directive itself and Roslyn can handle the rest
                // "@attribute [AttributeUsage(AttributeTargets.All)]" to "[AttributeUsage(AttributeTargets.All)]"
                // Roslyn's parser doesn't care whether the attribute is on a valid member, at least for formatting purposes
                // Continuation lines are visited separately.
                var span = TextSpan.FromBounds(attribute.SpanStart, Math.Min(attribute.EndPosition, _currentLine.End));
                _builder.AppendLine(_sourceText.ToString(span));
                return CreateLineInfo(
                    processFormatting: true,
                    originOffset: attribute.SpanStart - _currentToken.Position,
                    formattedOffset: 0);
            }

            private int GetLineNumber(TextSpan span)
                => _sourceText.GetLinePositionSpan(span).Start.Line;

            private int GetLineNumber(RazorSyntaxNode node)
                => _sourceText.Lines.GetLineFromPosition(node.Position).LineNumber;

            private int GetLineNumber(RazorSyntaxToken token)
                => _sourceText.Lines.GetLineFromPosition(token.Position).LineNumber;

            private bool IsBlockLambdaStart(int startPosition, TextLine line)
            {
                // The lambda body can start on the same line (`() => {`) or on the next line (`() =>` + `{`).
                // Scan the current line backwards to the last lambda arrow, then walk forward to the next
                // non-whitespace character in the source text so we cover both shapes without allocating substrings.
                var i = line.End - 1;
                for (; i > startPosition; i--)
                {
                    if (_sourceText[i] == '>' && _sourceText[i - 1] == '=')
                    {
                        break;
                    }
                }

                if (i <= startPosition)
                {
                    return false;
                }

                for (i++; i < _sourceText.Length; i++)
                {
                    if (!char.IsWhiteSpace(_sourceText[i]))
                    {
                        return _sourceText[i] == '{';
                    }
                }

                return false;
            }

            private LineInfo EmitCurrentLineAsCSharp()
            {
                _builder.AppendLine(_currentLine.ToString());
                return CreateLineInfo(processFormatting: true, checkForNewLines: true);
            }

            private LineInfo EmitCurrentLineAsComment(int htmlIndentLevel = 0, int? additionalIndentation = null)
            {
                _builder.AppendLine($"//");
                return CreateLineInfo(htmlIndentLevel: htmlIndentLevel, additionalIndentation: additionalIndentation);
            }

            private LineInfo EmitSyntheticLambdaBodyStartLine()
            {
                // Used when Razor markup is being formatted in an expression position but still needs a statement-friendly
                // body, such as a multiline RenderFragment or `@<div> ... </div>` template.
                AppendSyntheticLambdaBodyStart();
                return CreateLineInfo(skipNextLineIfBrace: true);
            }

            private LineInfo EmitSyntheticLambdaBodyCloseLine(BaseMarkupStartTagSyntax startTag, int htmlIndentLevel, int? additionalIndentation)
            {
                _builder.Append('}');

                // Preserve any same-line C# that follows the self-closing tag, such as the `);` in
                // `Render(@<Component />);`.
                var closeAngleEnd = startTag.CloseAngle.Position + startTag.CloseAngle.Content.Length;
                if (closeAngleEnd < _currentLine.End)
                {
                    _builder.Append(_sourceText.ToString(TextSpan.FromBounds(closeAngleEnd, _currentLine.End)));
                }

                _builder.AppendLine();

                // Roslyn indents the synthetic `}` one level shallower than the attribute lines it closes, so compensate
                // here to keep the last attribute aligned with the preceding ones when we map indentation back to Razor.
                return CreateLineInfo(htmlIndentLevel: htmlIndentLevel + 1, additionalIndentation: additionalIndentation);
            }

            private int AppendSyntheticLambdaBodyStart()
            {
                _builder.AppendLine(SyntheticLambdaBodyStart);

                // Roslyn may keep the opener as `() => {` or rewrite it to:
                //
                //     () =>
                //     {
                //
                // The formatted offset tells the mapping code to ignore whichever representation Roslyn chose, because
                // the synthetic lambda opener is scaffolding for formatting and should not be copied back into Razor.
                return _csharpSyntaxFormattingOptions.NewLines.IsFlagSet(NewLinePlacement.BeforeOpenBraceInLambdaExpressionBody)
                    ? SyntheticLambdaSignatureLength
                    : SyntheticLambdaBodyStart.Length;
            }

            private bool TryGetMultilineTemplateClosure(RazorSyntaxNode node, out bool appendSemicolon)
            {
                appendSemicolon = false;

                // Only the last line of a multiline C# template closes the synthetic lambda body.
                if (GetContainingTemplate(node) is not { } template ||
                    GetLineNumber(template.GetFirstToken()) == GetLineNumber(template.GetLastToken()) ||
                    GetLineNumber(template.GetLastToken()) != _currentLine.LineNumber)
                {
                    return false;
                }

                // Preserve a same-line semicolon when the template ends as `</div>);` or `/>);`.
                appendSemicolon = template.GetLastToken().GetNextToken() is { } semiColonToken &&
                    semiColonToken.Content == ";" &&
                    GetLineNumber(semiColonToken) == _currentLine.LineNumber;

                return true;
            }

            private static CSharpTemplateBlockSyntax? GetContainingTemplate(RazorSyntaxNode node)
            {
                for (var current = node; current is not null; current = current.Parent as RazorSyntaxNode)
                {
                    if (current is CSharpTemplateBlockSyntax template)
                    {
                        return template;
                    }
                }

                return null;
            }

            private LineInfo EmitOpenBraceLine()
            {
                // Any open brace we emit that represents something "real" must have something after it to avoid
                // us skipping it due to SkipNextLineIfOpenBrace on the previous line.
                _builder.AppendLine("{ /* */");
                return CreateLineInfo();
            }

            private LineInfo EmitCurrentLineWithNoFormatting()
            {
                // Keep ignored nonblank lines distinguishable from actual blank lines when mapping the formatted document back.
                _builder.AppendLine("//");
                return CreateLineInfo(processIndentation: false);
            }

            private LineInfo CreateLineInfo(
                bool processIndentation = true,
                bool processFormatting = false,
                bool checkForNewLines = false,
                int? skippedPreviousLineOriginOffset = null,
                int skipNextLines = 0,
                bool skipNextLineIfBrace = false,
                int htmlIndentLevel = 0,
                int originOffset = 0,
                int formattedLength = 0,
                int formattedOffset = 0,
                int formattedOffsetFromEndOfLine = 0,
                int? additionalIndentation = null)
            {
                // We sometimes want to honour the indentation that the Html formatter supplied inside script and style tags.
                // The generated C# document already represents every enclosing Html element as a brace, so remove those
                // structural levels and preserve only the embedded language's relative indentation.
                if (additionalIndentation is null &&
                    htmlIndentLevel == 0 &&
                    _honourHtmlFormattingUntilLine is { } endLine &&
                    endLine >= _currentLine.LineNumber)
                {
                    htmlIndentLevel = FormattingUtilities.GetIndentationLevel(_currentLine, _currentFirstNonWhitespacePosition, _insertSpaces, _indentSize, out var calculatedAdditionalIndentation) - _htmlIndentationLevelInGeneratedDocument;
                    additionalIndentation = calculatedAdditionalIndentation;
                }

                return new(
                    ProcessIndentation: processIndentation,
                    ProcessFormatting: processFormatting,
                    CheckForNewLines: checkForNewLines,
                    SkippedPreviousLineOriginOffset: skippedPreviousLineOriginOffset,
                    SkipNextLines: skipNextLines,
                    SkipNextLineIfBrace: skipNextLineIfBrace,
                    FixedIndentLevel: htmlIndentLevel,
                    OriginOffset: originOffset,
                    FormattedLength: formattedLength,
                    FormattedOffset: formattedOffset,
                    FormattedOffsetFromEndOfLine: formattedOffsetFromEndOfLine,
                    AdditionalIndentation: additionalIndentation);
            }
        }
    }
}
