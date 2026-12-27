' Licensed to the .NET Foundation under one or more agreements.
' The .NET Foundation licenses this file to you under the MIT license.
' See the LICENSE file in the project root for more information.

Imports System.Runtime.CompilerServices
Imports System.Threading
Imports Microsoft.CodeAnalysis.LanguageService
Imports Microsoft.CodeAnalysis.Operations
Imports Microsoft.CodeAnalysis.Shared.Extensions
Imports Microsoft.CodeAnalysis.VisualBasic.Syntax

Namespace Microsoft.CodeAnalysis.VisualBasic.Extensions
    Friend Module ParenthesizedExpressionSyntaxExtensions

        Public Function HasCommentInsideParentheses(
            openParen As SyntaxToken, expression As ExpressionSyntax, closeParen As SyntaxToken
        ) As Boolean
            Return openParen.TrailingTrivia.Any(SyntaxKind.CommentTrivia) OrElse
                expression.GetLeadingTrivia().Any(SyntaxKind.CommentTrivia) OrElse
                expression.GetTrailingTrivia().Any(SyntaxKind.CommentTrivia) OrElse
                closeParen.LeadingTrivia.Any(SyntaxKind.CommentTrivia)
        End Function

        Private Function CanPassByRef(
            node As ParenthesizedExpressionSyntax, semanticModel As SemanticModel, cancellationToken As CancellationToken
        ) As Boolean
            If node.IsParentKind(SyntaxKind.SimpleMemberAccessExpression) Then
                ' The receiver of an extension method can be passed ByRef.
                Return node.IsWrittenTo(semanticModel, cancellationToken)
            End If

            If node.IsParentKind(SyntaxKind.SimpleArgument) Then
                ' Avoid building the operation tree for ordinary calls.
                Dim arguments = TryCast(node.Parent.Parent, ArgumentListSyntax)
                If TypeOf arguments?.Parent Is ExpressionSyntax Then
                    Return node.IsInRefContext(semanticModel, cancellationToken) OrElse
                        semanticModel.GetSymbolInfo(arguments.Parent, cancellationToken).CandidateReason = CandidateReason.LateBound
                End If
            ElseIf Not node.IsParentKind(SyntaxKind.CollectionInitializer) Then
                Return False
            End If

            ' RaiseEvent and implicit Add calls have no invocation expression.
            Dim parent = semanticModel.GetOperation(node, cancellationToken)?.Parent
            While TypeOf parent Is IConversionOperation
                parent = parent.Parent
            End While

            Dim parameter = TryCast(parent, IArgumentOperation)?.Parameter
            Return TypeOf parent Is IDynamicInvocationOperation OrElse
                (parameter IsNot Nothing AndAlso parameter.RefKind <> RefKind.None)
        End Function

        Private Function EndsQuery(token As SyntaxToken, semanticModel As SemanticModel, cancellationToken As CancellationToken) As Boolean
            Dim query = token.Parent.FirstAncestorOrSelf(Of QueryExpressionSyntax)()
            If query IsNot Nothing Then
                Return query.GetLastToken() = token
            Else
                Dim invocationAtLast = token.Parent.FirstAncestorOrSelf(Of InvocationExpressionSyntax)()
                Return invocationAtLast IsNot Nothing AndAlso
                   invocationAtLast.GetLastToken() = token AndAlso
                   invocationAtLast.CanRemoveEmptyArgumentList(semanticModel) AndAlso
                   EndsQuery(invocationAtLast.Expression.GetLastToken(), semanticModel, cancellationToken)
            End If

            Return False
        End Function

        Private Function EndsVariableDeclarator(token As SyntaxToken) As Boolean
            Dim variableDeclarator = token.Parent.FirstAncestorOrSelf(Of VariableDeclaratorSyntax)()
            Return variableDeclarator IsNot Nothing AndAlso
                   variableDeclarator.GetLastToken() = token
        End Function

        Private Function EndsLambda(token As SyntaxToken) As Boolean
            Dim lambda = token.Parent.FirstAncestorOrSelf(Of SingleLineLambdaExpressionSyntax)()
            Return lambda IsNot Nothing AndAlso
                   lambda.GetLastToken() = token
        End Function

        <Extension>
        Public Function CanRemoveParentheses(
            node As ParenthesizedExpressionSyntax,
            semanticModel As SemanticModel,
            cancellationToken As CancellationToken
        ) As Boolean

            If node.OpenParenToken.IsMissing OrElse node.CloseParenToken.IsMissing Then
                ' Cases:
                '   (3
                Return False
            End If

            Dim expression = node.Expression

            ' Removing the parentheses can end the statement at a comment or an implicit line break.
            If node.OpenParenToken.TrailingTrivia.Any(SyntaxKind.EndOfLineTrivia) OrElse
               expression.GetTrailingTrivia().Any(SyntaxKind.EndOfLineTrivia) OrElse
               HasCommentInsideParentheses(node.OpenParenToken, expression, node.CloseParenToken) Then
                Return False
            End If

            ' Formatting only the replacement can turn (a)! key into a! key, where ! is a type character.
            If node.IsParentKind(SyntaxKind.DictionaryAccessExpression) AndAlso
               DirectCast(node.Parent, MemberAccessExpressionSyntax).OperatorToken.HasTrailingTrivia Then
                Return False
            End If

            ' These expressions already delimit their operands or have no operands to regroup.
            If expression.IsKind(SyntaxKind.ParenthesizedExpression, SyntaxKind.TupleExpression) OrElse
               expression.IsAnyLiteralExpression() OrElse
               TypeOf expression Is InterpolatedStringExpressionSyntax OrElse
               TypeOf expression Is InstanceExpressionSyntax OrElse
               TypeOf expression Is CastExpressionSyntax OrElse
               TypeOf expression Is PredefinedCastExpressionSyntax Then
                Return True
            End If

            Select Case expression.Kind
                Case SyntaxKind.AddressOfExpression,
                     SyntaxKind.AnonymousObjectCreationExpression,
                     SyntaxKind.TernaryConditionalExpression,
                     SyntaxKind.BinaryConditionalExpression,
                     SyntaxKind.NameOfExpression,
                     SyntaxKind.GetTypeExpression
                    Return True
            End Select

            If expression.IsKind(SyntaxKind.CollectionInitializer) Then
                ' Adjacent opening braces in an interpolated string would escape the interpolation.
                Dim interpolation = TryCast(node.Parent, InterpolationSyntax)
                If interpolation IsNot Nothing AndAlso
                   interpolation.OpenBraceToken.Span.End = node.OpenParenToken.SpanStart AndAlso
                   node.OpenParenToken.Span.End = expression.SpanStart Then
                    Return False
                End If

                If node.IsParentKind(SyntaxKind.CollectionInitializer) Then
                    ' From {({1})} passes one array to Add. Only a nested argument list such as
                    ' From {{({1})}} can lose the parentheses without changing the initializer.
                    Return node.Parent.IsParentKind(SyntaxKind.CollectionInitializer) AndAlso
                        node.Parent.Parent.IsParentKind(SyntaxKind.ObjectCollectionInitializer)
                End If

                ' The parser does not consume binary operators after a bare array literal.
                Return Not SyntaxFacts.IsBinaryExpressionOperatorToken(node.CloseParenToken.GetNextToken().Kind)
            End If

            Dim firstToken = expression.GetFirstToken()
            Dim previousToken = node.OpenParenToken.GetPreviousToken()

            ' Case:
            '   0 > <x/>.Value
            '   0 < <x/>.Value
            If firstToken.IsKind(SyntaxKind.LessThanToken) AndAlso
               previousToken.IsKind(SyntaxKind.LessThanToken, SyntaxKind.GreaterThanToken) Then

                Return False
            End If

            ' Removing parentheses around a variable can enable ByRef copy-back.
            If (TypeOf expression Is SimpleNameSyntax OrElse TypeOf expression Is MemberAccessExpressionSyntax OrElse
                expression.IsKind(SyntaxKind.InvocationExpression, SyntaxKind.XmlAttributeAccessExpression)) AndAlso
               CanPassByRef(node, semanticModel, cancellationToken) Then
                Dim method = TryCast(semanticModel.GetSymbolInfo(expression, cancellationToken).Symbol, IMethodSymbol)
                If method Is Nothing OrElse method.ReturnsByRef Then
                    Return False
                End If
            End If

            ' Cases:
            '   (<xml/>)
            '   (<xml></xml>)
            '   (<x/>.@a)
            '   (<x/>...<b>)
            '   (<x/>.<a>)
            If expression.IsKind(SyntaxKind.XmlEmptyElement) OrElse
               expression.IsKind(SyntaxKind.XmlElement) OrElse
               expression.IsKind(SyntaxKind.XmlAttributeAccessExpression) OrElse
               expression.IsKind(SyntaxKind.XmlDescendantAccessExpression) OrElse
               expression.IsKind(SyntaxKind.XmlElementAccessExpression) Then
                Return True
            End If

            Dim lastToken = expression.GetLastToken()
            Dim nextToken = node.CloseParenToken.GetNextToken()

            ' Cases:
            '   Dim x = (Goo)
            If node.IsParentKind(SyntaxKind.EqualsValue) AndAlso
               Not EndsQuery(lastToken, semanticModel, cancellationToken) AndAlso
               Not EndsLambda(lastToken) AndAlso
               Not nextToken.IsKindOrHasMatchingText(SyntaxKind.CommaToken) Then
                Return True
            End If

            ' Cases:
            '   (New Goo)
            '   (New Goo())
            If expression.IsKind(SyntaxKind.ObjectCreationExpression) Then
                Dim objectCreation = DirectCast(expression, ObjectCreationExpressionSyntax)

                If objectCreation.ArgumentList Is Nothing AndAlso objectCreation.Initializer Is Nothing Then
                    ' Without (), '?' becomes a nullable suffix and '.Member' can extend the type name.
                    If nextToken.IsKind(SyntaxKind.QuestionToken) OrElse
                       (nextToken.IsKindOrHasMatchingText(SyntaxKind.DotToken) AndAlso TypeOf objectCreation.Type IsNot PredefinedTypeSyntax) Then
                        Return False
                    End If
                End If

                Return Not nextToken.IsKindOrHasMatchingText(SyntaxKind.OpenParenToken)
            End If

            ' Cases:
            ' 1.   (Goo)
            ' 2.   (Goo())
            ' 3.   <x/>.GetHashCode()
            ' 4.   1 < (<x/>.GetHashCode()) Or 1 > (<x/>.GetHashCode())
            If expression.IsKind(SyntaxKind.InvocationExpression) Then
                Dim invocationExpression = DirectCast(expression, InvocationExpressionSyntax)

                If invocationExpression.Expression.IsKind(SyntaxKind.SimpleMemberAccessExpression) Then
                    Dim memberAccess = DirectCast(invocationExpression.Expression, MemberAccessExpressionSyntax)
                    If (TypeOf memberAccess.Expression Is XmlNodeSyntax AndAlso
                        (previousToken.IsKindOrHasMatchingText(SyntaxKind.LessThanToken) OrElse
                        previousToken.IsKindOrHasMatchingText(SyntaxKind.GreaterThanToken))) Then

                        Return False
                    End If
                End If

                If invocationExpression.ArgumentList Is Nothing Then
                    Return Not nextToken.IsKindOrHasMatchingText(SyntaxKind.OpenParenToken)
                End If

                Return True
            End If

            ' Cases:
            '   (Goo.Bar)
            '   (Goo)
            If expression.IsKind(SyntaxKind.IdentifierName) OrElse
               expression.IsKind(SyntaxKind.SimpleMemberAccessExpression) Then

                If nextToken.IsKindOrHasMatchingText(SyntaxKind.OpenParenToken) Then
                    ' (Factory)(i) invokes the return value. Factory(i) can select a different overload.
                    Dim invocation = TryCast(node.Parent, InvocationExpressionSyntax)
                    Return invocation?.Expression Is node AndAlso invocation.ArgumentList IsNot Nothing AndAlso
                        invocation.ArgumentList.OpenParenToken = nextToken AndAlso
                        semanticModel.GetSymbolInfo(expression, cancellationToken).Symbol.MatchesKind(SymbolKind.Local, SymbolKind.Parameter, SymbolKind.Field)
                End If

                Return True
            End If

            ' Case:
            '   (Goo(Of Bar))
            If expression.IsKind(SyntaxKind.GenericName) Then
                Return Not nextToken.IsKindOrHasMatchingText(SyntaxKind.OpenParenToken)
            End If

            Dim isNodeCloseParenLastTokenOfStatement = node.CloseParenToken.IsLastTokenOfStatement(checkColonTrivia:=True)
            Dim nextNextToken = nextToken.GetNextToken()

            ' Dim z = Function() (From x In "") ' OK
            ' Select 1
            ' End Select
            ' Select is the only keyword in LINQ which has dual usage 1. Case selection 2. Query Select Clause
            If isNodeCloseParenLastTokenOfStatement AndAlso
                EndsQuery(lastToken, semanticModel, cancellationToken) AndAlso
                nextToken.Kind = SyntaxKind.SelectKeyword AndAlso
                nextNextToken.Kind <> SyntaxKind.CaseKeyword Then
                Return False
            End If

            Dim lastOperand = expression
            Dim isOperator = TypeOf expression Is BinaryExpressionSyntax OrElse TypeOf expression Is UnaryExpressionSyntax
            If isOperator OrElse TypeOf expression Is AwaitExpressionSyntax Then
                If isOperator AndAlso Not CanRemoveParenthesesFromOperator(node, semanticModel, cancellationToken) Then
                    Return False
                End If

                ' In (a * Not b) + c the + would bind inside Not, even though * binds more tightly.
                Dim nextPrecedence = GetOperatorPrecedence(SyntaxFacts.GetBinaryExpression(nextToken.Kind))
                While TypeOf lastOperand Is BinaryExpressionSyntax OrElse TypeOf lastOperand Is UnaryExpressionSyntax
                    Dim unary = TryCast(lastOperand, UnaryExpressionSyntax)
                    If unary IsNot Nothing AndAlso unary.GetOperatorPrecedence() < nextPrecedence Then
                        Return False
                    End If

                    lastOperand = If(unary?.Operand, DirectCast(lastOperand, BinaryExpressionSyntax).Right)
                End While

                ' A trailing lambda or query can absorb another operator or a comma, even after Await.
                While TypeOf lastOperand Is AwaitExpressionSyntax
                    lastOperand = DirectCast(lastOperand, AwaitExpressionSyntax).Expression
                End While

                If TypeOf lastOperand IsNot SingleLineLambdaExpressionSyntax AndAlso TypeOf lastOperand IsNot QueryExpressionSyntax Then
                    Return isOperator OrElse isNodeCloseParenLastTokenOfStatement OrElse nextToken.Kind = SyntaxKind.CommaToken
                End If
            End If

            ' Cases:
            '   (Sub() From x in y), Goo
            '   Dim a = (Sub() If True Then Dim x), b = a
            '   Dim y = (Function() Console.ReadLine)()
            '   Call (Sub() Exit Sub)
            '   Dim x = <x <%= (Sub() If True Then Else) %>/>
            If TypeOf lastOperand Is SingleLineLambdaExpressionSyntax Then
                If node.CloseParenToken.IsLastTokenOfStatementWithEndOfLine() AndAlso
                    lastToken.Kind = SyntaxKind.ThenKeyword Then
                    Return False
                End If

                If nextToken.IsKindOrHasMatchingText(SyntaxKind.CommaToken) Then
                    Dim lastStatement = lastToken.Parent.GetFirstEnclosingStatement()
                    If EndsQuery(lastToken, semanticModel, cancellationToken) OrElse EndsVariableDeclarator(lastToken) OrElse
                            (EndsLambda(lastToken) AndAlso
                            Not previousToken.IsKindOrHasMatchingText(SyntaxKind.OpenParenToken) AndAlso
                            lastStatement IsNot Nothing AndAlso lastStatement.Kind = SyntaxKind.ReDimStatement) Then
                        Return False
                    End If

                    Return True
                End If

                ' case:
                ' (Sub() If True Then Dim y = Sub(z As Integer)
                '                             End Sub).Invoke()
                If nextToken.IsKindOrHasMatchingText(SyntaxKind.DotToken) AndAlso
                       nextToken.Parent.IsKind(SyntaxKind.SimpleMemberAccessExpression) Then
                    Return False
                End If

                ' case:
                ' 1. Call (Sub() If True Then Dim y = Sub(z As Integer)
                '                             End Sub)
                ' 2. (Sub() If True Then Dim y = Sub()
                '                                End Sub) Is Nothing
                ' 3. TypeOf (Sub() If True Then Dim y = Sub()
                '                                End Sub) Is Object
                ' 4. TypeOf (Sub() If True Then Dim y = Sub()
                '                                End Sub) IsNot Object
                If (node.Parent.Kind = SyntaxKind.InvocationExpression OrElse
                        node.Parent.Kind = SyntaxKind.IsExpression OrElse
                        node.Parent.Kind = SyntaxKind.TypeOfIsExpression OrElse
                        node.Parent.Kind = SyntaxKind.TypeOfIsNotExpression) Then
                    Return False
                End If

                ' case:
                ' 1. (Sub() If True Then) Implements I.A
                ' 2. If True Then : Dim x As Action = (Sub() If True Then) : Else : Return : End If
                If nextToken.IsKindOrHasMatchingText(SyntaxKind.CloseParenToken) OrElse
                       nextToken.IsKindOrHasMatchingText(SyntaxKind.CloseBraceToken) OrElse
                       lastToken.IsLastTokenOfStatement(checkColonTrivia:=True) OrElse
                       node.Parent.Kind = SyntaxKind.XmlEmbeddedExpression Then
                    Return True
                End If

                ' case:
                ' 1 .
                ' Dim a = Sub() If False Then Console.WriteLine() Else Dim q = From x In ""
                ' [Take]()
                If isNodeCloseParenLastTokenOfStatement AndAlso
                    EndsQuery(lastToken, semanticModel, cancellationToken) AndAlso
                  nextToken.IsKeyword Then
                    Return True
                End If

                If isNodeCloseParenLastTokenOfStatement AndAlso
                    Not EndsQuery(lastToken, semanticModel, cancellationToken) Then
                    Return True
                End If

                Return False
            End If

            If TypeOf expression Is MultiLineLambdaExpressionSyntax Then
                Return True
            End If

            ' Cases:
            '   {(From x in y), From x in y}
            '
            '   Dim q = (From x in "")
            '   Select 1
            '   End Select
            '
            '   With New StringBuilder
            '       Dim q = (From x in "")
            '       .Length = 0
            '   End With
            '
            ' Dim y = (From c In "" Distinct)
            '    !A = !B
            If EndsQuery(lastToken, semanticModel, cancellationToken) Then
                If nextToken.IsKindOrHasMatchingText(SyntaxKind.CloseParenToken) OrElse
                   nextToken.IsKindOrHasMatchingText(SyntaxKind.CloseBraceToken) OrElse
                   node.CloseParenToken.IsLastTokenOfStatement() Then

                    Dim nextTokenTextKind = SyntaxFacts.GetContextualKeywordKind(nextToken.Text)
                    Select Case nextTokenTextKind
                        Case SyntaxKind.AscendingKeyword,
                             SyntaxKind.DescendingKeyword,
                             SyntaxKind.DistinctKeyword,
                             SyntaxKind.GroupKeyword,
                             SyntaxKind.IntoKeyword,
                             SyntaxKind.OrderKeyword,
                             SyntaxKind.SkipKeyword,
                             SyntaxKind.TakeKeyword,
                             SyntaxKind.WhereKeyword,
                             SyntaxKind.JoinKeyword,
                             SyntaxKind.InKeyword,
                             SyntaxKind.LetKeyword,
                             SyntaxKind.OnKeyword,
                             SyntaxKind.SelectKeyword,
                             SyntaxKind.AggregateKeyword,
                             SyntaxKind.FromKeyword
                            Return False
                    End Select

                    If Not (nextToken.IsKindOrHasMatchingText(SyntaxKind.DotToken) AndAlso
                            nextToken.Parent.IsKind(SyntaxKind.SimpleMemberAccessExpression)) AndAlso
                       Not (nextToken.IsKindOrHasMatchingText(SyntaxKind.SelectKeyword) AndAlso
                            nextToken.Parent.IsKind(SyntaxKind.SelectStatement)) AndAlso
                       Not (nextToken.IsKindOrHasMatchingText(SyntaxKind.ExclamationToken) AndAlso
                            lastToken.IsKeyword AndAlso
                            nextToken.Parent.IsKind(SyntaxKind.DictionaryAccessExpression)) Then

                        Return True
                    End If
                End If

                Return False
            End If

            ' case:
            ' 1. (!b) => !b
            If expression.Kind = SyntaxKind.DictionaryAccessExpression AndAlso
                node.CloseParenToken.IsLastTokenOfStatement() Then
                Return True
            End If

            Return False
        End Function

        Private Function CanRemoveParenthesesFromOperator(
            node As ParenthesizedExpressionSyntax, semanticModel As SemanticModel, cancellationToken As CancellationToken
        ) As Boolean
            Dim parent = node.Parent
            If TypeOf parent Is MemberAccessExpressionSyntax OrElse
               TypeOf parent Is XmlMemberAccessExpressionSyntax OrElse
               parent.IsKind(SyntaxKind.ConditionalAccessExpression, SyntaxKind.InvocationExpression, SyntaxKind.AwaitExpression) Then
                Return False
            End If

            Dim expression = node.Expression
            Dim precedence = expression.GetOperatorPrecedence()

            ' The parser reads TypeOf operands and both Join keys up to relational precedence.
            Dim parentPrecedence = If(TypeOf parent Is TypeOfExpressionSyntax OrElse TypeOf parent Is JoinConditionSyntax,
                                      OperatorPrecedence.PrecedenceRelational,
                                      GetOperatorPrecedence(parent.Kind))
            If precedence <> parentPrecedence Then
                Return precedence > parentPrecedence
            End If

            ' Binary operators associate to the left. Regrouping a right operand must also be safe at run time.
            Dim binary = TryCast(expression, BinaryExpressionSyntax)
            Dim outer = TryCast(parent, BinaryExpressionSyntax)
            Return binary IsNot Nothing AndAlso outer IsNot Nothing AndAlso
                (outer.Left Is node OrElse
                 (binary.Kind = outer.Kind AndAlso IsAssociative(binary, semanticModel, cancellationToken) AndAlso
                  VisualBasicSemanticFacts.Instance.IsSafeToChangeAssociativity(binary, outer, semanticModel)))
        End Function

        Private Function IsAssociative(binary As BinaryExpressionSyntax, semanticModel As SemanticModel, cancellationToken As CancellationToken) As Boolean
            Select Case binary.Kind
                Case SyntaxKind.AddExpression,
                     SyntaxKind.MultiplyExpression,
                     SyntaxKind.AndExpression,
                     SyntaxKind.AndAlsoExpression,
                     SyntaxKind.OrExpression,
                     SyntaxKind.ExclusiveOrExpression,
                     SyntaxKind.OrElseExpression
                    ' Object operators can bind at run time. Decimal and floating-point operations can
                    ' overflow even when integer overflow checks are disabled, including lifted operators.
                    Select Case semanticModel.GetTypeInfo(binary, cancellationToken).Type.RemoveNullableIfPresent()?.SpecialType
                        Case SpecialType.System_Object, SpecialType.System_Decimal, SpecialType.System_Single, SpecialType.System_Double
                            Return False
                    End Select

                    Return True
            End Select

            Return False
        End Function
    End Module
End Namespace
