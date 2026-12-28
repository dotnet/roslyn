' Licensed to the .NET Foundation under one or more agreements.
' The .NET Foundation licenses this file to you under the MIT license.
' See the LICENSE file in the project root for more information.

Imports System.Collections.Immutable
Imports System.Threading
Imports Microsoft.CodeAnalysis.Diagnostics
Imports Microsoft.CodeAnalysis.Diagnostics.Analyzers.NamingStyles
Imports Microsoft.CodeAnalysis.VisualBasic.Extensions
Imports Microsoft.CodeAnalysis.VisualBasic.Syntax

Namespace Microsoft.CodeAnalysis.VisualBasic.Diagnostics.Analyzers
    <DiagnosticAnalyzer(LanguageNames.VisualBasic)>
    Friend NotInheritable Class VisualBasicNamingStyleDiagnosticAnalyzer
        Inherits NamingStyleDiagnosticAnalyzerBase(Of SyntaxKind)

        Protected Overrides ReadOnly Property SupportedSyntaxKinds As ImmutableArray(Of SyntaxKind) =
            ImmutableArray.Create(
                SyntaxKind.ModifiedIdentifier,
                SyntaxKind.CatchStatement,
                SyntaxKind.Parameter,
                SyntaxKind.TypeParameter,
                SyntaxKind.NamedTupleElement,
                SyntaxKind.SimpleArgument)

        Protected Overrides Function ShouldAnalyzeNode(node As SyntaxNode) As Boolean
            ' Of all arguments, only explicitly named tuple literal arguments declare a symbol (a tuple element).
            Return TypeOf node IsNot SimpleArgumentSyntax OrElse TryGetTupleLiteral(node, elementIndex:=Nothing) IsNot Nothing
        End Function

        Protected Overrides Function TryGetTupleLiteral(node As SyntaxNode, ByRef elementIndex As Integer) As SyntaxNode
            Dim argument = TryCast(node, SimpleArgumentSyntax)
            Dim tupleExpression = TryCast(argument?.Parent, TupleExpressionSyntax)
            If argument IsNot Nothing AndAlso argument.IsNamed AndAlso tupleExpression IsNot Nothing Then
                elementIndex = tupleExpression.Arguments.IndexOf(argument)
                Return tupleExpression
            End If

            elementIndex = -1
            Return Nothing
        End Function

        Protected Overrides Function GetTupleLiteralTargetType(
                tupleLiteral As SyntaxNode,
                semanticModel As SemanticModel,
                cancellationToken As CancellationToken,
                ByRef containingExpression As SyntaxNode) As ITypeSymbol

            Dim branch = DirectCast(tupleLiteral, ExpressionSyntax).WalkUpParentheses()
            Dim expression = branch

            ' A branch of a conditional expression is converted to the type that the conditional expression is converted to.
            Do
                Dim ternaryConditional = TryCast(expression.Parent, TernaryConditionalExpressionSyntax)
                Dim binaryConditional = TryCast(expression.Parent, BinaryConditionalExpressionSyntax)
                If ternaryConditional IsNot Nothing AndAlso ternaryConditional.Condition IsNot expression Then
                    expression = ternaryConditional.WalkUpParentheses()
                ElseIf binaryConditional IsNot Nothing AndAlso binaryConditional.SecondExpression Is expression Then
                    expression = binaryConditional.WalkUpParentheses()
                Else
                    Exit Do
                End If
            Loop

            Dim targetType As ITypeSymbol
            Dim argument = TryCast(expression.Parent, SimpleArgumentSyntax)
            Dim containingTuple = TryCast(argument?.Parent, TupleExpressionSyntax)
            If containingTuple IsNot Nothing Then
                Dim index = containingTuple.Arguments.IndexOf(argument)
                Dim containingTupleType = GetTupleType(GetTupleLiteralTargetType(containingTuple, semanticModel, cancellationToken, containingExpression))
                targetType = If(containingTupleType IsNot Nothing AndAlso index < containingTupleType.TupleElements.Length,
                                containingTupleType.TupleElements(index).Type,
                                Nothing)
            Else
                containingExpression = expression
                targetType = expression.GetTargetType(semanticModel, cancellationToken)
            End If

            ' If the containing expression has no target type, its type, and therefore the type that the branch is converted
            ' to, is determined by the other operands, such as the first operand of a binary conditional expression.
            If targetType Is Nothing AndAlso expression IsNot branch Then
                targetType = branch.GetTargetType(semanticModel, cancellationToken)
            End If

            Return targetType
        End Function

        Protected Overrides Function IsTupleElementNameConstrained(
                declaration As SyntaxNode, semanticModel As SemanticModel, cancellationToken As CancellationToken) As Boolean

            ' Find the member whose signature contains the tuple type.
            Dim current = declaration.Parent
            While TypeOf current Is TypeSyntax OrElse
                  TypeOf current Is TupleElementSyntax OrElse
                  TypeOf current Is TypeArgumentListSyntax OrElse
                  (TypeOf current Is AsClauseSyntax AndAlso TypeOf current.Parent Is TupleElementSyntax)
                current = current.Parent
            End While

            If TypeOf current Is AsClauseSyntax Then
                current = current.Parent
            End If

            If TypeOf current Is ParameterSyntax AndAlso TypeOf current.Parent Is ParameterListSyntax Then
                current = current.Parent.Parent
            End If

            If TypeOf current Is MethodStatementSyntax OrElse
               TypeOf current Is PropertyStatementSyntax OrElse
               TypeOf current Is EventStatementSyntax Then
                Return semanticModel.GetDeclaredSymbol(current, cancellationToken).IsOverrideOrInterfaceImplementation()
            End If

            Return False
        End Function

        Protected Overrides Function ShouldIgnore(symbol As ISymbol) As Boolean
            If symbol.IsExtern Then
                ' Extern symbols are mainly P/Invoke And runtime invoke, probably requiring their name
                ' to match external definition exactly.
                ' Simply ignoring them.
                Return True
            End If

            Return False
        End Function
    End Class
End Namespace
