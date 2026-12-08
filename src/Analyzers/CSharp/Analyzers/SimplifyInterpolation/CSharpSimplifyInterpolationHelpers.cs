// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.SimplifyInterpolation;

namespace Microsoft.CodeAnalysis.CSharp.Analyzers.SimplifyInterpolation;

internal sealed class CSharpSimplifyInterpolationHelpers
    : AbstractSimplifyInterpolationHelpers<InterpolationSyntax, ExpressionSyntax>
{
    public static CSharpSimplifyInterpolationHelpers Instance { get; } = new();

    private CSharpSimplifyInterpolationHelpers() { }

    protected override bool PermitNonLiteralAlignmentComponents => true;

    protected override SyntaxNode GetPreservedInterpolationExpressionSyntax(IOperation operation)
    {
        return operation.Syntax switch
        {
            ConditionalExpressionSyntax { Parent: ParenthesizedExpressionSyntax parent } => parent,
            var syntax => syntax,
        };
    }

    protected override bool CanRepresentFormatString(SyntaxNode interpolation, string formatString)
    {
        if (!base.CanRepresentFormatString(interpolation, formatString))
            return false;

        // Raw strings have no escape sequences, so a quote can't be written in the format clause (it would end it).
        return !IsRawInterpolatedString(interpolation.Parent) || formatString.IndexOf('"') < 0;
    }

    public static bool IsRawInterpolatedString(SyntaxNode? node)
        => node is InterpolatedStringExpressionSyntax interpolatedString &&
           interpolatedString.StringStartToken.Kind() is SyntaxKind.InterpolatedSingleLineRawStringStartToken or SyntaxKind.InterpolatedMultiLineRawStringStartToken;
}
