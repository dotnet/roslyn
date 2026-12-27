' Licensed to the .NET Foundation under one or more agreements.
' The .NET Foundation licenses this file to you under the MIT license.
' See the LICENSE file in the project root for more information.

Imports System.Runtime.CompilerServices
Imports Microsoft.CodeAnalysis.Simplification
Imports Microsoft.CodeAnalysis.VisualBasic.Syntax

Namespace Microsoft.CodeAnalysis.VisualBasic.Extensions
    Friend Module CastExpressionSyntaxExtensions
        <Extension>
        Public Function UncastAndParenthesize(node As ExpressionSyntax) As ParenthesizedExpressionSyntax
            Dim predefined = TryCast(node, PredefinedCastExpressionSyntax)
            If predefined IsNot Nothing Then
                Return UncastAndParenthesize(node, predefined.OpenParenToken, predefined.Expression, predefined.CloseParenToken)
            End If

            Dim cast = TryCast(node, CastExpressionSyntax)
            If cast Is Nothing Then
                Throw ExceptionUtilities.UnexpectedValue(node)
            End If

            Dim expression = cast.Expression
            Dim closeParen = cast.CloseParenToken
            Dim afterComma = cast.CommaToken.TrailingTrivia
            If afterComma.Any(SyntaxKind.CommentTrivia) Then
                expression = expression.WithTrailingTrivia(afterComma.PreserveTrailingComment())
                closeParen = closeParen.WithLeadingTrivia(cast.Type.GetLeadingTrivia())
            End If

            Return UncastAndParenthesize(cast, cast.OpenParenToken, expression, closeParen)
        End Function

        Private Function UncastAndParenthesize(
            cast As ExpressionSyntax, openParen As SyntaxToken, expression As ExpressionSyntax, closeParen As SyntaxToken
        ) As ParenthesizedExpressionSyntax
            Dim operand = SimplificationHelpers.CopyAnnotations(cast, expression)
            If HasCommentInsideParentheses(openParen, operand, closeParen) Then
                openParen = openParen.WithLeadingTrivia(cast.GetLeadingTrivia())
            Else
                openParen = SyntaxFactory.Token(cast.GetLeadingTrivia(), SyntaxKind.OpenParenToken)
                closeParen = SyntaxFactory.Token(SyntaxKind.CloseParenToken, closeParen.TrailingTrivia)
                If operand.HasLeadingTrivia OrElse operand.HasTrailingTrivia Then
                    operand = operand.WithoutTrivia()
                End If
            End If

            Return SyntaxFactory.ParenthesizedExpression(openParen, operand, closeParen).WithAdditionalAnnotations(Simplifier.Annotation)
        End Function
    End Module
End Namespace
