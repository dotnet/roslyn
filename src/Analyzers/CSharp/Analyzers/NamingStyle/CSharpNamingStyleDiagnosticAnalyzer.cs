// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis.CSharp.Extensions;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Diagnostics.Analyzers.NamingStyles;
using Microsoft.CodeAnalysis.Shared.Extensions;

namespace Microsoft.CodeAnalysis.CSharp.Diagnostics.NamingStyles;

[DiagnosticAnalyzer(LanguageNames.CSharp)]
internal sealed class CSharpNamingStyleDiagnosticAnalyzer : NamingStyleDiagnosticAnalyzerBase<SyntaxKind>
{
    protected override ImmutableArray<SyntaxKind> SupportedSyntaxKinds { get; } =
        [
            SyntaxKind.VariableDeclarator,
            SyntaxKind.ForEachStatement,
            SyntaxKind.CatchDeclaration,
            SyntaxKind.SingleVariableDesignation,
            SyntaxKind.TupleElement,
            SyntaxKind.Argument,
            SyntaxKind.LocalFunctionStatement,
            SyntaxKind.Parameter,
            SyntaxKind.TypeParameter,
        ];

    protected override bool ShouldAnalyzeNode(SyntaxNode node)
        // Of all arguments, only explicitly named tuple literal arguments declare a symbol (a tuple element).
        => node is not ArgumentSyntax || TryGetTupleLiteral(node, out _) is not null;

    protected override SyntaxNode? TryGetTupleLiteral(SyntaxNode node, out int elementIndex)
    {
        if (node is ArgumentSyntax { NameColon: not null, Parent: TupleExpressionSyntax tupleExpression } argument)
        {
            elementIndex = tupleExpression.Arguments.IndexOf(argument);
            return tupleExpression;
        }

        elementIndex = -1;
        return null;
    }

    protected override ITypeSymbol? GetTupleLiteralTargetType(
        SyntaxNode tupleLiteral, SemanticModel semanticModel, CancellationToken cancellationToken, out SyntaxNode containingExpression)
    {
        var branch = ((ExpressionSyntax)tupleLiteral).WalkUpParentheses();
        var expression = branch;

        // A branch of a conditional, switch, or null-coalescing expression is converted to the type that the containing
        // expression is converted to.
        while (expression.Parent switch
        {
            ConditionalExpressionSyntax conditional when conditional.Condition != expression => conditional,
            SwitchExpressionArmSyntax { Parent: SwitchExpressionSyntax switchExpression } arm when arm.Expression == expression => switchExpression,
            BinaryExpressionSyntax(SyntaxKind.CoalesceExpression) coalesce when coalesce.Right == expression => coalesce,
            _ => (ExpressionSyntax?)null,
        } is { } containingBranchingExpression)
        {
            expression = containingBranchingExpression.WalkUpParentheses();
        }

        ITypeSymbol? targetType;
        if (expression.Parent is ArgumentSyntax { Parent: TupleExpressionSyntax containingTuple } argument)
        {
            var index = containingTuple.Arguments.IndexOf(argument);
            targetType = GetTupleType(GetTupleLiteralTargetType(containingTuple, semanticModel, cancellationToken, out containingExpression)) is { } containingTupleType &&
                index < containingTupleType.TupleElements.Length
                ? containingTupleType.TupleElements[index].Type
                : null;
        }
        else
        {
            containingExpression = expression;
            targetType = expression.GetTargetType(semanticModel, cancellationToken);
        }

        // If the containing expression has no target type, its type, and therefore the type that the branch is converted
        // to, is determined by the other operands, such as the left operand of a null-coalescing expression.
        if (targetType is null && expression != branch)
            targetType = branch.GetTargetType(semanticModel, cancellationToken);

        return targetType;
    }

    protected override bool IsTupleElementNameConstrained(
        SyntaxNode declaration, SemanticModel semanticModel, CancellationToken cancellationToken)
    {
        // Find the member whose signature contains the tuple type.
        var current = declaration.Parent;
        while (current is TypeSyntax or TupleElementSyntax or TypeArgumentListSyntax)
            current = current.Parent;

        // A positional record parameter declares a property with the same type.
        if (current is ParameterSyntax { Parent: ParameterListSyntax { Parent: RecordDeclarationSyntax } } recordParameter)
        {
            return semanticModel.GetDeclaredSymbol(recordParameter, cancellationToken) is { } parameter &&
                parameter.ContainingType.GetMembers(parameter.Name).Any(member => member is IPropertySymbol && member.IsOverrideOrInterfaceImplementation());
        }

        if (current is ParameterSyntax { Parent: BaseParameterListSyntax { Parent: { } parameterListOwner } })
            current = parameterListOwner;

        return current switch
        {
            BaseMethodDeclarationSyntax or BasePropertyDeclarationSyntax
                => semanticModel.GetDeclaredSymbol(current, cancellationToken).IsOverrideOrInterfaceImplementation(),
            VariableDeclarationSyntax { Parent: EventFieldDeclarationSyntax } eventVariables
                => eventVariables.Variables.Any(variable => semanticModel.GetDeclaredSymbol(variable, cancellationToken).IsOverrideOrInterfaceImplementation()),
            _ => false,
        };
    }

    protected override bool ShouldIgnore(ISymbol symbol)
    {
        if (symbol.IsKind(SymbolKind.Parameter)
            && symbol.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is ParameterSyntax
            {
                Parent: ParameterListSyntax
                {
                    Parent: RecordDeclarationSyntax
                }
            })
        {
            // Parameters of positional record declarations should be ignored because they also
            // considered properties, and that naming style makes more sense
            return true;
        }

        if (!symbol.CanBeReferencedByName)
        {
            // Explicit interface implementation falls into here, as they don't own their names
            // Two symbols are involved here, and symbol.ExplicitInterfaceImplementations only applies for one
            return true;
        }

        if (symbol.IsExtern)
        {
            // Extern symbols are mainly P/Invoke and runtime invoke, probably requiring their name
            // to match external definition exactly.
            // Simply ignoring them.
            return true;
        }

        return false;
    }
}
