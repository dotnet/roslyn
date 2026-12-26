' Licensed to the .NET Foundation under one or more agreements.
' The .NET Foundation licenses this file to you under the MIT license.
' See the LICENSE file in the project root for more information.

Imports System.Runtime.CompilerServices
Imports Microsoft.CodeAnalysis.VisualBasic.Syntax

Namespace Microsoft.CodeAnalysis.VisualBasic.Extensions
    Friend Module SyntaxTriviaListExtensions

        <Extension>
        Public Function StartsWithRemComment(list As SyntaxTriviaList) As Boolean
            ' Unlike an apostrophe, REM can become part of the preceding identifier.
            For Each trivia In list
                If Not trivia.Span.IsEmpty Then
                    Return trivia.IsKind(SyntaxKind.CommentTrivia) AndAlso SyntaxFacts.IsIdentifierStartCharacter(trivia.ToString()(0))
                End If
            Next

            Return False
        End Function

        <Extension>
        Public Function PreserveTrailingComment(list As SyntaxTriviaList) As SyntaxTriviaList
            If Not list.Any(SyntaxKind.CommentTrivia) Then
                Return list
            End If

            ' An elastic marker can move an inline comment to a new line and break implicit continuation.
            If list(0).Span.IsEmpty Then
                list = list.SkipWhile(Function(t) t.Span.IsEmpty).ToSyntaxTriviaList()
            End If

            Return If(list.StartsWithRemComment(), list.Insert(0, SyntaxFactory.Space), list)
        End Function

        <Extension()>
        Public Function ContainsPreprocessorDirective(list As SyntaxTriviaList) As Boolean
            Return list.Any(Function(t) t.HasStructure AndAlso TypeOf t.GetStructure() Is DirectiveTriviaSyntax)
        End Function

        <Extension()>
        Public Function WithoutLeadingWhitespaceOrEndOfLine(list As IEnumerable(Of SyntaxTrivia)) As SyntaxTriviaList
            Return list.SkipWhile(Function(t) t.IsWhitespaceOrEndOfLine()).ToSyntaxTriviaList()
        End Function
    End Module
End Namespace
