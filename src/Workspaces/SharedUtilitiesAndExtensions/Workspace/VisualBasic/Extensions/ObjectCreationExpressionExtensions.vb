' Licensed to the .NET Foundation under one or more agreements.
' The .NET Foundation licenses this file to you under the MIT license.
' See the LICENSE file in the project root for more information.

Imports System.Runtime.CompilerServices
Imports Microsoft.CodeAnalysis.VisualBasic.Syntax

Namespace Microsoft.CodeAnalysis.VisualBasic.Extensions
    Friend Module ObjectCreationExpressionExtensions

        <Extension>
        Public Function CanRemoveEmptyArgumentList(objectCreationExpression As ObjectCreationExpressionSyntax) As Boolean
            If Not objectCreationExpression.ArgumentList.CanRemoveEmptyArgumentList() Then
                Return False
            End If

            If objectCreationExpression.Initializer IsNot Nothing Then
                Return Not objectCreationExpression.ArgumentList.GetTrailingTrivia().Any(SyntaxKind.CommentTrivia)
            End If

            Dim nextToken = objectCreationExpression.GetLastToken().GetNextToken()
            Return Not nextToken.IsKindOrHasMatchingText(SyntaxKind.OpenParenToken) AndAlso
                Not nextToken.IsKind(SyntaxKind.QuestionToken) AndAlso
                (Not nextToken.IsKindOrHasMatchingText(SyntaxKind.DotToken) OrElse TypeOf objectCreationExpression.Type Is PredefinedTypeSyntax)
        End Function

    End Module
End Namespace
