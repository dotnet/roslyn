// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Diagnostics.Analyzers.NamingStyles;
using Microsoft.CodeAnalysis.Operations;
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
        // Of all arguments, only explicitly named tuple-expression arguments declare a symbol (a tuple element).
        => node is not ArgumentSyntax argument || argument is { NameColon: not null, Parent: TupleExpressionSyntax };

    protected override bool IsTupleElementNameConstrained(
        SyntaxNode declaration, IFieldSymbol tupleElement, SemanticModel semanticModel, CancellationToken cancellationToken)
    {
        if (declaration is ArgumentSyntax { Parent: TupleExpressionSyntax tupleExpression } argument)
        {
            // A tuple literal whose target type is a tuple type with explicitly named elements takes its element names
            // from that type, which is analyzed at its own declaration.
            var index = tupleExpression.Arguments.IndexOf(argument);
            return GetTargetType(tupleExpression, semanticModel, cancellationToken) is INamedTypeSymbol { IsTupleType: true } targetType &&
                index < targetType.TupleElements.Length &&
                targetType.TupleElements[index] is { IsImplicitlyDeclared: false } targetElement &&
                !targetElement.Locations.Contains(tupleElement.Locations[0]);
        }

        // Find the member whose signature contains the tuple type.
        var current = declaration.Parent;
        while (current is TypeSyntax or TupleElementSyntax or TypeArgumentListSyntax)
            current = current.Parent;

        if (current is ParameterSyntax { Parent: BaseParameterListSyntax { Parent: { } parameterListOwner } })
            current = parameterListOwner;

        return current switch
        {
            BaseMethodDeclarationSyntax or BasePropertyDeclarationSyntax
                => IsOverrideOrInterfaceImplementation(semanticModel.GetDeclaredSymbol(current, cancellationToken)),
            VariableDeclarationSyntax { Parent: EventFieldDeclarationSyntax } eventVariables
                => eventVariables.Variables.Any(variable => IsOverrideOrInterfaceImplementation(semanticModel.GetDeclaredSymbol(variable, cancellationToken))),
            _ => false,
        };
    }

    /// <summary>
    /// Returns the type that the value of <paramref name="tupleExpression"/> is converted to by its context, or
    /// <see langword="null"/> if the context does not determine a type.
    /// </summary>
    /// <remarks>
    /// The semantic model reports the type of a tuple literal whose element names match its target type with the
    /// element locations of the literal, so the target type is determined from the operation that consumes the literal.
    /// </remarks>
    private static ITypeSymbol? GetTargetType(TupleExpressionSyntax tupleExpression, SemanticModel semanticModel, CancellationToken cancellationToken)
    {
        var operation = semanticModel.GetOperation(tupleExpression, cancellationToken);
        return operation?.Parent switch
        {
            IConversionOperation conversion => conversion.Type,
            IVariableInitializerOperation { Parent: IVariableDeclaratorOperation declarator } => declarator.Symbol.Type,
            IFieldInitializerOperation fieldInitializer => fieldInitializer.InitializedFields.FirstOrDefault()?.Type,
            IPropertyInitializerOperation propertyInitializer => propertyInitializer.InitializedProperties.FirstOrDefault()?.Type,
            IParameterInitializerOperation parameterInitializer => parameterInitializer.Parameter.Type,
            IArgumentOperation argument => argument.Parameter?.Type,
            ISimpleAssignmentOperation assignment when assignment.Value == operation => assignment.Target.Type,
            ITupleOperation { Syntax: TupleExpressionSyntax containingTuple }
                => GetTargetType(containingTuple, semanticModel, cancellationToken) is INamedTypeSymbol { IsTupleType: true } containingTupleType &&
                   containingTuple.Arguments.IndexOf(argument => argument.Expression == tupleExpression) is var index and >= 0 &&
                   index < containingTupleType.TupleElements.Length
                    ? containingTupleType.TupleElements[index].Type
                    : null,
            IReturnOperation { Kind: OperationKind.Return } => GetReturnType(semanticModel.GetEnclosingSymbol(tupleExpression.SpanStart, cancellationToken) as IMethodSymbol),
            _ => null,
        };

        static ITypeSymbol? GetReturnType(IMethodSymbol? method)
            => method is { IsAsync: true, ReturnType: INamedTypeSymbol { TypeArguments: [var resultType] } } ? resultType : method?.ReturnType;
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
