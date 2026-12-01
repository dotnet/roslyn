// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis.CodeStyle;
using Microsoft.CodeAnalysis.NamingStyles;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Shared.Extensions;
using Roslyn.Utilities;

namespace Microsoft.CodeAnalysis.Diagnostics.Analyzers.NamingStyles;

internal abstract class NamingStyleDiagnosticAnalyzerBase<TLanguageKindEnum>
    : AbstractBuiltInCodeStyleDiagnosticAnalyzer
    where TLanguageKindEnum : struct
{
    private static readonly LocalizableString s_localizableMessageFormat = new LocalizableResourceString(nameof(AnalyzersResources.Naming_rule_violation_0), AnalyzersResources.ResourceManager, typeof(AnalyzersResources));
    private static readonly LocalizableString s_localizableTitleNamingStyle = new LocalizableResourceString(nameof(AnalyzersResources.Naming_Styles), AnalyzersResources.ResourceManager, typeof(AnalyzersResources));

    protected NamingStyleDiagnosticAnalyzerBase()
        : base(IDEDiagnosticIds.NamingRuleId,
               EnforceOnBuildValues.NamingRule,
               option: null,    // No unique option to configure the diagnosticId
               s_localizableTitleNamingStyle,
               s_localizableMessageFormat)
    {
    }

    // Applicable SymbolKind list is limited due to https://github.com/dotnet/roslyn/issues/8753. 
    // Locals and fields are handled by SupportedSyntaxKinds for now.
    private static readonly ImmutableArray<SymbolKind> _symbolKinds = [SymbolKind.Event, SymbolKind.Method, SymbolKind.NamedType, SymbolKind.Namespace, SymbolKind.Property];

    // Workaround: RegisterSymbolAction doesn't work with locals, local functions, parameters, or type parameters.
    // see https://github.com/dotnet/roslyn/issues/14061
    protected abstract ImmutableArray<TLanguageKindEnum> SupportedSyntaxKinds { get; }

    protected abstract bool ShouldIgnore(ISymbol symbol);

    /// <summary>
    /// Returns <see langword="true"/> if <paramref name="node"/>, whose kind is one of <see cref="SupportedSyntaxKinds"/>,
    /// declares a symbol whose name should be analyzed.
    /// </summary>
    protected virtual bool ShouldAnalyzeNode(SyntaxNode node)
        => true;

    /// <summary>
    /// If <paramref name="node"/> is an explicitly named element of a tuple literal, returns the tuple literal and sets
    /// <paramref name="elementIndex"/> to the index of the element; otherwise returns <see langword="null"/>.
    /// </summary>
    protected abstract SyntaxNode? TryGetTupleLiteral(SyntaxNode node, out int elementIndex);

    /// <summary>
    /// Returns <see langword="true"/> if the name of the tuple type element declared by <paramref name="declaration"/>
    /// is determined by another declaration, such as the signature of an overridden or implemented member, and
    /// therefore cannot be changed independently.
    /// </summary>
    protected abstract bool IsTupleElementNameConstrained(
        SyntaxNode declaration, SemanticModel semanticModel, CancellationToken cancellationToken);

    /// <summary>
    /// Returns <see langword="true"/> if <paramref name="member"/> overrides or implements another member, which
    /// requires its signature to use the tuple element names of that member.
    /// </summary>
    protected static bool IsOverrideOrInterfaceImplementation([NotNullWhen(true)] ISymbol? member)
        => member is not null && (member.IsOverride || !member.ExplicitOrImplicitInterfaceImplementations().IsEmpty);

    protected override void InitializeWorker(AnalysisContext context)
        => context.RegisterCompilationStartAction(CompilationStartAction);

    private void CompilationStartAction(CompilationStartAnalysisContext context)
    {
        var idToCachedResult = new ConcurrentDictionary<Guid, ConcurrentDictionary<string, string?>>(
            concurrencyLevel: 2, capacity: 0);

        context.RegisterSymbolAction(SymbolAction, _symbolKinds);
        context.RegisterSyntaxNodeAction(SyntaxNodeAction, SupportedSyntaxKinds);
        return;

        // Local functions

        void SymbolAction(SymbolAnalysisContext symbolContext)
        {
            var sourceTree = symbolContext.Symbol.Locations.FirstOrDefault()?.SourceTree;
            if (sourceTree == null
                || ShouldSkipAnalysis(sourceTree, symbolContext.Options, symbolContext.Compilation.Options, notification: null, symbolContext.CancellationToken))
            {
                return;
            }

            var diagnostic = TryGetDiagnostic(
                symbolContext.Compilation,
                symbolContext.Symbol,
                sourceTree,
                symbolContext.Options,
                idToCachedResult);

            if (diagnostic != null)
            {
                symbolContext.ReportDiagnostic(diagnostic);
            }
        }

        void SyntaxNodeAction(SyntaxNodeAnalysisContext syntaxContext)
        {
            if (!ShouldAnalyzeNode(syntaxContext.Node) ||
                ShouldSkipAnalysis(syntaxContext, notification: null))
            {
                return;
            }

            var node = syntaxContext.Node;
            var semanticModel = syntaxContext.SemanticModel;
            var cancellationToken = syntaxContext.CancellationToken;

            ISymbol? symbol;
            if (TryGetTupleLiteral(node, out var elementIndex) is { } tupleLiteral)
            {
                symbol = GetTupleLiteralElementDeclaringName(tupleLiteral, elementIndex, semanticModel, cancellationToken);
            }
            else
            {
                symbol = semanticModel.GetDeclaredSymbol(node, cancellationToken);

                // Unnamed tuple elements declare implicit ItemN fields whose names are not written in source.
                if (symbol is IFieldSymbol { ContainingType.IsTupleType: true } tupleElement &&
                    (tupleElement.IsImplicitlyDeclared || IsTupleElementNameConstrained(node, semanticModel, cancellationToken)))
                {
                    return;
                }
            }

            if (symbol?.Locations.FirstOrDefault()?.SourceTree is not { } sourceTree)
            {
                // Catch clauses don't need to have a declaration.
                return;
            }

            var diagnostic = TryGetDiagnostic(
                syntaxContext.Compilation,
                symbol,
                sourceTree,
                syntaxContext.Options,
                idToCachedResult);

            if (diagnostic != null)
            {
                syntaxContext.ReportDiagnostic(diagnostic);
            }
        }
    }

    /// <summary>
    /// Returns the tuple element declared by the explicitly named element at <paramref name="elementIndex"/> of
    /// <paramref name="tupleLiteral"/>, or <see langword="null"/> if the name of the element is determined by the
    /// tuple type that the literal is converted to.
    /// </summary>
    private static IFieldSymbol? GetTupleLiteralElementDeclaringName(
        SyntaxNode tupleLiteral, int elementIndex, SemanticModel semanticModel, CancellationToken cancellationToken)
    {
        var operation = semanticModel.GetOperation(tupleLiteral, cancellationToken);
        if (operation is IConversionOperation { IsImplicit: true, Operand: ITupleOperation operand } &&
            operand.Syntax == tupleLiteral)
        {
            operation = operand;
        }

        if (operation is not ITupleOperation { NaturalType: INamedTypeSymbol { IsTupleType: true } naturalType } tuple ||
            elementIndex >= naturalType.TupleElements.Length)
        {
            return null;
        }

        // An element name that matches a named element of the target type is the name declared by the target type,
        // unless the target type is inferred from the expression that contains the literal.
        if (GetTargetType(tuple, semanticModel, cancellationToken, out var expression) is INamedTypeSymbol { IsTupleType: true } targetType &&
            elementIndex < targetType.TupleElements.Length &&
            targetType.TupleElements[elementIndex] is { IsImplicitlyDeclared: false } targetElement &&
            !targetElement.Locations.Any(location =>
                location.SourceTree == expression.Syntax.SyntaxTree && expression.Syntax.Span.Contains(location.SourceSpan)))
        {
            return null;
        }

        return naturalType.TupleElements[elementIndex];
    }

    /// <summary>
    /// Returns the type that the value of <paramref name="operation"/> is converted to by its context, or
    /// <see langword="null"/> if the context does not determine a type. A nullable value type is returned as its
    /// underlying type.
    /// </summary>
    /// <param name="expression">
    /// The outermost expression containing <paramref name="operation"/> whose value is converted to the returned type,
    /// such as a conditional expression whose branch is <paramref name="operation"/>.
    /// </param>
    /// <remarks>
    /// The semantic model reports the type of a tuple literal whose element names match its target type with the
    /// element locations of the literal, so the target type is determined from the operation that consumes the value.
    /// </remarks>
    private static ITypeSymbol? GetTargetType(
        IOperation operation, SemanticModel semanticModel, CancellationToken cancellationToken, out IOperation expression)
    {
        expression = operation;
        var targetType = operation.Parent switch
        {
            IConversionOperation conversion => conversion.Type,
            IVariableInitializerOperation { Parent: IVariableDeclaratorOperation declarator } => declarator.Symbol.Type,
            IVariableInitializerOperation { Parent: IVariableDeclarationOperation declaration } => declaration.Declarators.FirstOrDefault()?.Symbol.Type,
            IFieldInitializerOperation fieldInitializer => fieldInitializer.InitializedFields.FirstOrDefault()?.Type,
            IPropertyInitializerOperation propertyInitializer => propertyInitializer.InitializedProperties.FirstOrDefault()?.Type,
            IParameterInitializerOperation parameterInitializer => parameterInitializer.Parameter.Type,
            IArgumentOperation argument => argument.Parameter?.Type,
            ISimpleAssignmentOperation assignment when assignment.Value == operation => assignment.Target.Type,
            ITupleOperation containingTuple
                => GetTargetType(containingTuple, semanticModel, cancellationToken, out expression) is INamedTypeSymbol { IsTupleType: true } containingTupleType &&
                   containingTuple.Elements.IndexOf(operation) is var index and >= 0 &&
                   index < containingTupleType.TupleElements.Length
                    ? containingTupleType.TupleElements[index].Type
                    : null,
            IConditionalOperation conditional when conditional.WhenTrue == operation || conditional.WhenFalse == operation
                => GetTargetType(conditional, semanticModel, cancellationToken, out expression),
            ISwitchExpressionArmOperation { Parent: ISwitchExpressionOperation switchExpression } arm when arm.Value == operation
                => GetTargetType(switchExpression, semanticModel, cancellationToken, out expression),
            ICoalesceOperation coalesce when coalesce.WhenNull == operation
                => GetTargetType(coalesce, semanticModel, cancellationToken, out expression),
            IReturnOperation { Kind: OperationKind.Return or OperationKind.YieldReturn } returnOperation
                => GetReturnedValueType(
                    semanticModel.GetEnclosingSymbol(operation.Syntax.SpanStart, cancellationToken) as IMethodSymbol,
                    isYield: returnOperation.Kind == OperationKind.YieldReturn),
            _ => null,
        };

        return targetType is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T, TypeArguments: [var underlyingType] }
            ? underlyingType
            : targetType;

        // The value of a yield return is an element of the iterator's sequence, and the value of a return in an async
        // method is the result of its task.
        static ITypeSymbol? GetReturnedValueType(IMethodSymbol? method, bool isYield)
            => method is null ? null
                : isYield || method.IsAsync ? (method.ReturnType is INamedTypeSymbol { TypeArguments: [var elementType] } ? elementType : null)
                : method.ReturnType;
    }

    private static readonly Func<Guid, ConcurrentDictionary<string, string?>> s_createCache =
        _ => new ConcurrentDictionary<string, string?>(concurrencyLevel: 2, capacity: 0);

    private Diagnostic? TryGetDiagnostic(
        Compilation compilation,
        ISymbol symbol,
        SyntaxTree sourceTree,
        AnalyzerOptions options,
        ConcurrentDictionary<Guid, ConcurrentDictionary<string, string?>> idToCachedResult)
    {
        if (string.IsNullOrEmpty(symbol.Name))
        {
            return null;
        }

        if (symbol is IMethodSymbol methodSymbol && methodSymbol.IsEntryPoint(compilation.TaskType(), compilation.TaskOfTType()))
        {
            return null;
        }

        if (ShouldIgnore(symbol))
        {
            return null;
        }

        if (symbol.IsSymbolWithSpecialDiscardName())
        {
            return null;
        }

        var namingPreferences = options.GetAnalyzerOptions(sourceTree).NamingPreferences;
        var namingStyleRules = namingPreferences.Rules;

        if (!namingStyleRules.TryGetApplicableRule(symbol, out var applicableRule) ||
            applicableRule.EnforcementLevel == ReportDiagnostic.Suppress)
        {
            return null;
        }

        var cache = idToCachedResult.GetOrAdd(applicableRule.NamingStyle.ID, s_createCache);

        if (!cache.TryGetValue(symbol.Name, out var failureReason))
        {
            if (applicableRule.NamingStyle.IsNameCompliant(symbol.Name, out failureReason))
            {
                failureReason = null;
            }

            cache.TryAdd(symbol.Name, failureReason);
        }

        if (failureReason == null)
        {
            return null;
        }

        var builder = ImmutableDictionary.CreateBuilder<string, string?>();
        builder[nameof(NamingStyle)] = applicableRule.NamingStyle.CreateXElement().ToString();
        builder["OptionName"] = nameof(NamingStyleOptions.NamingPreferences);
        builder["OptionLanguage"] = compilation.Language;

        return DiagnosticHelper.Create(Descriptor, symbol.Locations.First(), NotificationOption2.ForSeverity(applicableRule.EnforcementLevel), options, additionalLocations: null, builder.ToImmutable(), failureReason);
    }

    public override DiagnosticAnalyzerCategory GetAnalyzerCategory()
        => DiagnosticAnalyzerCategory.SemanticSpanAnalysis;
}
