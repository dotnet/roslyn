' Licensed to the .NET Foundation under one or more agreements.
' The .NET Foundation licenses this file to you under the MIT license.
' See the LICENSE file in the project root for more information.

Imports System.Threading
Imports Microsoft.CodeAnalysis.PooledObjects
Imports Microsoft.CodeAnalysis.Simplification
Imports Microsoft.CodeAnalysis.VisualBasic.LanguageService
Imports Microsoft.CodeAnalysis.VisualBasic.Syntax

Namespace Microsoft.CodeAnalysis.VisualBasic.Simplification
    Partial Friend Class VisualBasicMiscellaneousReducer
        Inherits AbstractVisualBasicReducer

        Private Shared ReadOnly s_pool As ObjectPool(Of IReductionRewriter) =
            New ObjectPool(Of IReductionRewriter)(Function() New Rewriter(s_pool))

        Private Shared ReadOnly s_simplifyParameter As Func(Of ParameterSyntax, SemanticModel, SimplifierOptions, CancellationToken, ParameterSyntax) = AddressOf SimplifyParameter

        Public Sub New()
            MyBase.New(s_pool)
        End Sub

        Public Overrides Function IsApplicable(options As VisualBasicSimplifierOptions) As Boolean
            Return True
        End Function

        Private Shared Function SimplifyParameter(
            parameter As ParameterSyntax,
            semanticModel As SemanticModel,
            options As SimplifierOptions,
            cancellationToken As CancellationToken
        ) As ParameterSyntax
            If parameter.CanRemoveAsClause(semanticModel, cancellationToken) Then
                Dim newParameter = parameter.WithAsClause(Nothing).NormalizeWhitespace()
                newParameter = SimplificationHelpers.CopyAnnotations(parameter, newParameter).WithoutAnnotations(Simplifier.Annotation)
                Return newParameter
            End If

            Return parameter
        End Function

        Private Shared Function GetTrailingTriviaAfterRemovingArgumentList(argumentList As ArgumentListSyntax) As SyntaxTriviaList
            Dim nextToken = argumentList.CloseParenToken.GetNextToken()
            If argumentList.Span.End = nextToken.SpanStart AndAlso
               VisualBasicSyntaxFacts.Instance.RequiresTokenSeparator(argumentList.OpenParenToken.GetPreviousToken(), nextToken) Then
                Return SyntaxFactory.TriviaList(SyntaxFactory.ElasticSpace)
            End If

            Return argumentList.GetTrailingTrivia().PreserveTrailingComment()
        End Function

        Private Shared ReadOnly s_simplifyInvocationExpression As Func(Of InvocationExpressionSyntax, SemanticModel, SimplifierOptions, CancellationToken, SyntaxNode) = AddressOf SimplifyInvocationExpression

        Private Shared Function SimplifyInvocationExpression(
            invocationExpression As InvocationExpressionSyntax,
            semanticModel As SemanticModel,
            options As SimplifierOptions,
            cancellationToken As CancellationToken
        ) As InvocationExpressionSyntax

            If Not invocationExpression.CanRemoveEmptyArgumentList(semanticModel) Then
                Return invocationExpression
            End If

            Dim trailing = GetTrailingTriviaAfterRemovingArgumentList(invocationExpression.ArgumentList)
            Dim result = invocationExpression.WithArgumentList(Nothing).WithTrailingTrivia(trailing)
            Return SimplificationHelpers.CopyAnnotations(invocationExpression, result)
        End Function

        Private Shared ReadOnly s_simplifyObjectCreationExpression As Func(Of ObjectCreationExpressionSyntax, SemanticModel, SimplifierOptions, CancellationToken, SyntaxNode) = AddressOf SimplifyObjectCreationExpression

        Private Shared Function SimplifyObjectCreationExpression(
            objectCreationExpression As ObjectCreationExpressionSyntax,
            semanticModel As SemanticModel,
            options As SimplifierOptions,
            cancellationToken As CancellationToken
        ) As ObjectCreationExpressionSyntax

            If Not objectCreationExpression.CanRemoveEmptyArgumentList() Then
                Return objectCreationExpression
            End If

            ' The trivia after () belongs before any With or From initializer.
            Dim trailing = GetTrailingTriviaAfterRemovingArgumentList(objectCreationExpression.ArgumentList)
            Dim type = objectCreationExpression.Type.WithTrailingTrivia(trailing)
            Dim result = objectCreationExpression.WithType(type).WithArgumentList(Nothing)
            Return SimplificationHelpers.CopyAnnotations(objectCreationExpression, result)
        End Function
    End Class
End Namespace
