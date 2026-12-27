' Licensed to the .NET Foundation under one or more agreements.
' The .NET Foundation licenses this file to you under the MIT license.
' See the LICENSE file in the project root for more information.

Imports System.Threading
Imports Microsoft.CodeAnalysis.LanguageService
Imports Microsoft.CodeAnalysis.PooledObjects
Imports Microsoft.CodeAnalysis.Simplification
Imports Microsoft.CodeAnalysis.VisualBasic.LanguageService
Imports Microsoft.CodeAnalysis.VisualBasic.Syntax

Namespace Microsoft.CodeAnalysis.VisualBasic.Simplification
    Partial Friend MustInherit Class AbstractVisualBasicReducer
        Inherits AbstractReducer

        Protected Sub New(pool As ObjectPool(Of IReductionRewriter))
            MyBase.New(pool)
        End Sub

        Protected Shared ReadOnly s_reduceParentheses As Func(Of ParenthesizedExpressionSyntax, SemanticModel, SimplifierOptions, CancellationToken, SyntaxNode) = AddressOf ReduceParentheses

        Protected Shared Function ReduceParentheses(
            node As ParenthesizedExpressionSyntax,
            semanticModel As SemanticModel,
            options As SimplifierOptions,
            cancellationToken As CancellationToken
        ) As SyntaxNode

            If Not node.CanRemoveParentheses(semanticModel, cancellationToken) Then
                Return node
            End If

            ' ReduceAsync can emit text without formatting. A zero-width marker would let adjacent tokens merge.
            Dim operand = VisualBasicSyntaxFacts.Instance.Unparenthesize(node, SyntaxFactory.ElasticSpace)
            Return SimplificationHelpers.CopyAnnotations(node, PreserveTrailingComment(operand))
        End Function

        Protected Shared Function PreserveTrailingComment(node As SyntaxNode) As SyntaxNode
            Dim trailing = node.GetTrailingTrivia()
            Dim preserved = trailing.PreserveTrailingComment()
            Return If(preserved = trailing, node, node.WithTrailingTrivia(preserved))
        End Function

        Public NotOverridable Overrides Function IsApplicable(options As SimplifierOptions) As Boolean
            Return IsApplicable(CType(options, VisualBasicSimplifierOptions))
        End Function

        Public MustOverride Overloads Function IsApplicable(options As VisualBasicSimplifierOptions) As Boolean
    End Class
End Namespace
