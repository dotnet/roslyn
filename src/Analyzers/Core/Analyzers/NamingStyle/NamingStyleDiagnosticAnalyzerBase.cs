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
    /// Returns the type that the value of <paramref name="tupleLiteral"/> is converted to by its context, or
    /// <see langword="null"/> if the context does not determine a type.
    /// </summary>
    /// <param name="containingExpression">
    /// The outermost expression containing <paramref name="tupleLiteral"/> whose value is converted to the returned
    /// type, such as a conditional expression whose branch is <paramref name="tupleLiteral"/>.
    /// </param>
    /// <remarks>
    /// The semantic model reports the converted type of a tuple literal whose element names match its target type
    /// with the element locations of the literal, so the target type is determined from the context of the literal.
    /// </remarks>
    protected abstract ITypeSymbol? GetTupleLiteralTargetType(
        SyntaxNode tupleLiteral, SemanticModel semanticModel, CancellationToken cancellationToken, out SyntaxNode containingExpression);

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
    private IFieldSymbol? GetTupleLiteralElementDeclaringName(
        SyntaxNode tupleLiteral, int elementIndex, SemanticModel semanticModel, CancellationToken cancellationToken)
    {
        if (semanticModel.GetTypeInfo(tupleLiteral, cancellationToken).Type is not INamedTypeSymbol { IsTupleType: true } naturalType ||
            elementIndex >= naturalType.TupleElements.Length)
        {
            return null;
        }

        // An element name that matches a named element of the target type is the name declared by the target type,
        // unless the target type is inferred from the expression that contains the literal.
        if (GetTupleType(GetTupleLiteralTargetType(tupleLiteral, semanticModel, cancellationToken, out var containingExpression)) is { } targetType &&
            elementIndex < targetType.TupleElements.Length &&
            targetType.TupleElements[elementIndex] is { IsImplicitlyDeclared: false } targetElement &&
            !targetElement.Locations.Any(location =>
                location.SourceTree == containingExpression.SyntaxTree && containingExpression.Span.Contains(location.SourceSpan)))
        {
            return null;
        }

        return naturalType.TupleElements[elementIndex];
    }

    /// <summary>
    /// Returns <paramref name="type"/>, or its underlying type if it is a nullable value type, if that is a tuple type;
    /// otherwise returns <see langword="null"/>.
    /// </summary>
    protected static INamedTypeSymbol? GetTupleType(ITypeSymbol? type)
        => type.RemoveNullableIfPresent() is INamedTypeSymbol { IsTupleType: true } tupleType ? tupleType : null;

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
