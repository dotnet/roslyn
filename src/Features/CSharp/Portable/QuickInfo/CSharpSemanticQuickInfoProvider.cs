// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Immutable;
using System.Composition;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis.Copilot;
using Microsoft.CodeAnalysis.CSharp.Extensions;
using Microsoft.CodeAnalysis.CSharp.LanguageService;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.ErrorReporting;
using Microsoft.CodeAnalysis.GoToDefinition;
using Microsoft.CodeAnalysis.Host;
using Microsoft.CodeAnalysis.Host.Mef;
using Microsoft.CodeAnalysis.Internal.Log;
using Microsoft.CodeAnalysis.PooledObjects;
using Microsoft.CodeAnalysis.QuickInfo;
using Microsoft.CodeAnalysis.Shared.Extensions;

namespace Microsoft.CodeAnalysis.CSharp.QuickInfo;

[ExportQuickInfoProvider(QuickInfoProviderNames.Semantic, LanguageNames.CSharp), Shared]
[method: ImportingConstructor]
[method: Obsolete(MefConstruction.ImportingConstructorMessage, error: true)]
internal sealed class CSharpSemanticQuickInfoProvider() : CommonSemanticQuickInfoProvider
{
    /// <summary>
    /// Display variable name only.
    /// </summary>
    private static readonly SymbolDisplayFormat s_nullableDisplayFormat = new();

    /// <summary>
    /// If the token is the '=>' in a lambda, or the 'delegate' in an anonymous function,
    /// return the syntax for the lambda or anonymous function.
    /// </summary>
    protected override bool GetBindableNodeForTokenIndicatingLambda(SyntaxToken token, [NotNullWhen(returnValue: true)] out SyntaxNode? found)
    {
        if (token.IsKind(SyntaxKind.EqualsGreaterThanToken)
            && token.Parent is (kind: SyntaxKind.ParenthesizedLambdaExpression or SyntaxKind.SimpleLambdaExpression))
        {
            // () =>
            found = token.Parent;
            return true;
        }
        else if (token.IsKind(SyntaxKind.DelegateKeyword) && token.Parent.IsKind(SyntaxKind.AnonymousMethodExpression))
        {
            // delegate (...) { ... }
            found = token.Parent;
            return true;
        }

        found = null;
        return false;
    }

    protected override bool GetBindableNodeForTokenIndicatingPossibleIndexerAccess(SyntaxToken token, [NotNullWhen(returnValue: true)] out SyntaxNode? found)
    {
        if (token.Kind() is SyntaxKind.CloseBracketToken or SyntaxKind.OpenBracketToken &&
            token.Parent?.Parent.IsKind(SyntaxKind.ElementAccessExpression) == true)
        {
            found = token.Parent.Parent;
            return true;
        }

        found = null;
        return false;
    }

    protected override bool GetBindableNodeForTokenIndicatingMemberAccess(SyntaxToken token, out SyntaxToken found)
    {
        if (token.IsKind(SyntaxKind.DotToken) &&
            token.Parent is MemberAccessExpressionSyntax memberAccess)
        {
            found = memberAccess.Name.Identifier;
            return true;
        }

        found = default;
        return false;
    }

    protected override bool ShouldCheckPreviousToken(SyntaxToken token)
        => !token.Parent.IsKind(SyntaxKind.XmlCrefAttribute);

    protected override ImmutableArray<ISymbol> FilterMemberGroup(
        SemanticModel semanticModel, SyntaxNode bindableParent, ImmutableArray<ISymbol> memberGroup, CancellationToken cancellationToken)
    {
        var invokedExpression = bindableParent as ExpressionSyntax;
        if (invokedExpression?.Parent is MemberAccessExpressionSyntax parentAccess && parentAccess.Name == invokedExpression)
            invokedExpression = parentAccess;

        var invocation = bindableParent as InvocationExpressionSyntax;
        if (invocation == null && invokedExpression?.Parent is InvocationExpressionSyntax parentInvocation && parentInvocation.Expression == invokedExpression)
            invocation = parentInvocation;

        // Invocation filtering only applies to method groups.
        if (invocation == null || memberGroup.IsEmpty || !memberGroup.All(static s => s is IMethodSymbol))
            return memberGroup;

        return [.. InvocationMethodGroupFilter.FilterByStaticness(
            semanticModel, invocation, memberGroup.Cast<IMethodSymbol>(), out _, cancellationToken)];
    }

    protected override ImmutableArray<TaggedText> GetInterceptorDisplayParts(
        SemanticModel semanticModel,
        SyntaxToken token,
        CancellationToken cancellationToken)
    {
        // Walk up from the token to find the InvocationExpressionSyntax.
        // The token could be the method name identifier in `obj.Method()` or `Method()`.
        var node = token.Parent;
        InvocationExpressionSyntax? invocation = null;
        while (node != null)
        {
            if (node is InvocationExpressionSyntax inv)
            {
                invocation = inv;
                break;
            }

            // Don't walk past statement or member boundaries
            if (node is StatementSyntax or MemberDeclarationSyntax)
                break;

            node = node.Parent;
        }

        if (invocation is null)
            return default;

        // Only show interceptor info when hovering over the method name itself,
        // not other parts of the invocation expression (like the receiver type).
        var nameSyntax = invocation.Expression switch
        {
            MemberAccessExpressionSyntax memberAccess => (SyntaxNode)memberAccess.Name,
            MemberBindingExpressionSyntax memberBinding => memberBinding.Name,
            SimpleNameSyntax name => name,
            _ => null
        };

        if (nameSyntax is null || !nameSyntax.Span.Contains(token.Span))
            return default;

        var interceptor = semanticModel.GetInterceptorMethod(invocation, cancellationToken);
        if (interceptor is null)
            return default;

        // If the interceptor is generic, substitute type arguments from the original call.
        // Per the interceptors spec, type arguments are passed from outermost containing type
        // to innermost, then method type arguments.
        if (interceptor.IsGenericMethod)
        {
            var symbolInfo = semanticModel.GetSymbolInfo(invocation, cancellationToken);
            if (symbolInfo.Symbol is IMethodSymbol resolvedMethod)
            {
                var typeArguments = GetInterceptorTypeArguments(resolvedMethod);
                if (typeArguments.Length == interceptor.TypeParameters.Length)
                {
                    interceptor = interceptor.Construct(typeArguments, default);
                }
            }
        }

        return interceptor.ToDisplayParts(SymbolDisplayFormat.MinimallyQualifiedFormat).ToTaggedText();
    }

    /// <summary>
    /// Gets the type arguments that should be substituted into the interceptor method.
    /// Per the interceptors spec, these are the type arguments from the outermost containing
    /// type to innermost, followed by the method's own type arguments.
    /// </summary>
    private static ImmutableArray<ITypeSymbol> GetInterceptorTypeArguments(IMethodSymbol resolvedMethod)
    {
        using var _ = ArrayBuilder<ITypeSymbol>.GetInstance(out var typeArgs);

        // Collect containing type arguments from outermost to innermost
        CollectContainingTypeArguments(resolvedMethod.ContainingType, typeArgs);

        // Then add method type arguments
        typeArgs.AddRange(resolvedMethod.TypeArguments);

        return typeArgs.ToImmutableAndClear();

        static void CollectContainingTypeArguments(INamedTypeSymbol? type, ArrayBuilder<ITypeSymbol> builder)
        {
            if (type is null)
                return;

            CollectContainingTypeArguments(type.ContainingType, builder);

            if (type.IsGenericType)
                builder.AddRange(type.TypeArguments);
        }
    }

    protected override string? GetNullabilityAnalysis(
        SemanticModel semanticModel,
        ISymbol symbol,
        SyntaxNode node,
        CancellationToken cancellationToken)
    {
        // Anything less than C# 8 we just won't show anything, even if the compiler could theoretically give analysis
        if (semanticModel.SyntaxTree.Options.LanguageVersion() < LanguageVersion.CSharp8)
            return null;

        // If the user doesn't have nullable enabled, don't show anything. For now we're not trying to be more precise if the user has just annotations or just
        // warnings. If the user has annotations off then things that are oblivious might become non-null (which is a lie) and if the user has warnings off then
        // that probably implies they're not actually trying to know if their code is correct. We can revisit this if we have specific user scenarios.
        var nullableContext = semanticModel.GetNullableContext(node.SpanStart);
        if (!nullableContext.WarningsEnabled() || !nullableContext.AnnotationsEnabled())
            return null;

        // When hovering over the 'var' keyword, give the nullability of the variable being declared there. e.g.
        //
        //  $$var v = ...;
        //
        // Should say both the type of 'v' and say if 'v' is non-null/null at this point.
        if (node is IdentifierNameSyntax { IsVar: true, Parent: VariableDeclarationSyntax { Variables: [var declarator] } })
        {
            // Recurse back into GetNullabilityAnalysis which acts as if the user asked for QI on the
            // variable declarator itself.
            var variable = semanticModel.GetDeclaredSymbol(declarator, cancellationToken);
            if (variable is ILocalSymbol local)
                return GetNullabilityAnalysis(semanticModel, local, declarator, cancellationToken);
        }

        // Although GetTypeInfo can return nullability for uses of all sorts of things, it's not always useful for quick info.
        // For example, if you have a call to a method with a nullable return, the fact it can be null is already captured
        // in the return type shown -- there's no flow analysis information there.
        switch (symbol)
        {
            // Ignore constant values for nullability flow state
            case IFieldSymbol { HasConstantValue: true }: return null;
            case ILocalSymbol { HasConstantValue: true }: return null;

            // Symbols with useful quick info
            case IFieldSymbol:
            case ILocalSymbol:
            case IParameterSymbol:
            case IPropertySymbol:
            case IRangeVariableSymbol:
                break;

            // Although methods have no nullable flow state, we still want to show when they are "not nullable aware"
            // (either through their return type or through any of their parameters).
            case IMethodSymbol:
                break;

            default:
                return null;
        }

        var nullabilityInfo = GetNullabilityInfo();
        if (nullabilityInfo is not (var annotation, var flowState))
            return null;

        return (annotation, flowState) switch
        {
            (_, NullableFlowState.None) => null,
            (NullableAnnotation.None, _) => string.Format(FeaturesResources._0_is_not_nullable_aware, symbol.ToDisplayString(s_nullableDisplayFormat)),
            (_, NullableFlowState.MaybeNull) => string.Format(FeaturesResources._0_may_be_null_here, symbol.ToDisplayString(s_nullableDisplayFormat)),
            (_, NullableFlowState.NotNull) => string.Format(FeaturesResources._0_is_not_null_here, symbol.ToDisplayString(s_nullableDisplayFormat)),
            _ => null
        };

        (NullableAnnotation annotation, NullableFlowState flowState)? GetNullabilityInfo()
        {
            if (symbol.GetMemberType() is { IsValueType: false, NullableAnnotation: NullableAnnotation.None })
                return (NullableAnnotation.None, NullableFlowState.NotNull);

            // Void-returning methods have no flow state at all.  Only their parameters can be not nullable aware.
            if (symbol is IMethodSymbol { ReturnsVoid: true })
                return HasObliviousParameter(symbol) ? (NullableAnnotation.None, NullableFlowState.NotNull) : null;

            var typeInfo = GetTypeInfo(semanticModel, symbol, node, cancellationToken);

            // Nullability is a reference type only feature, value types can use
            // something like "int?"  to be nullable but that ends up encasing as
            // Nullable<int>, which isn't exactly the same. To avoid confusion and
            // extra noise, we won't show nullable flow state for value types
            var nullability = typeInfo.Nullability;
            if (typeInfo.Type is not { IsValueType: true } && nullability.FlowState != NullableFlowState.None)
                return (nullability.Annotation, nullability.FlowState);

            // Methods and indexers may not have any flow state of their own, but their signature can still contain
            // parameters that are not nullable aware.  Callers would want to know about that as they then can't rely
            // on the signature to tell them whether passing a null value is allowed.
            if (HasObliviousParameter(symbol))
                return (NullableAnnotation.None, NullableFlowState.NotNull);

            return null;
        }

        static bool HasObliviousParameter(ISymbol symbol)
        {
            ImmutableArray<IParameterSymbol> parameters = symbol switch
            {
                // For reduced extension method calls (e.g. 's.M()'), 'Parameters' excludes the 'this' parameter.
                // Look at the unreduced method so that an oblivious receiver parameter is considered as well.
                IMethodSymbol method => (method.GetConstructedReducedFrom() ?? method).Parameters,
                IPropertySymbol property => property.Parameters,
                _ => [],
            };

            return parameters.Any(static p => p.Type is
            {
                IsValueType: false,
                NullableAnnotation: NullableAnnotation.None,
                TypeKind: not (TypeKind.Error or TypeKind.Pointer or TypeKind.FunctionPointer),
            });
        }

        static TypeInfo GetTypeInfo(SemanticModel semanticModel, ISymbol symbol, SyntaxNode node, CancellationToken cancellationToken)
        {
            // We may be on the declarator of some local like:
            //
            // string x = "";
            // var $$y = 1;
            //
            // In this case, 'y' will have the type 'string?'.  But we'll still want to say that it is has a non-null
            // value to begin with.

            if (symbol is ILocalSymbol && node is VariableDeclaratorSyntax
                {
                    Parent: VariableDeclarationSyntax { Type.IsVar: true },
                    Initializer.Value: { } initializer,
                })
            {
                return semanticModel.GetTypeInfo(initializer, cancellationToken);
            }
            else
            {
                return semanticModel.GetTypeInfo(node, cancellationToken);
            }
        }
    }

    protected override async Task<OnTheFlyDocsInfo?> GetOnTheFlyDocsInfoAsync(
        QuickInfoContext context, CancellationToken cancellationToken)
    {
        try
        {
            return await GetOnTheFlyDocsInfoWorkerAsync(context, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (FatalError.ReportAndCatchUnlessCanceled(e))
        {
            return null;
        }
    }

    private static async Task<OnTheFlyDocsInfo?> GetOnTheFlyDocsInfoWorkerAsync(
        QuickInfoContext context, CancellationToken cancellationToken)
    {
        var document = context.Document;
        var position = context.Position;

        if (document.GetLanguageService<ICopilotCodeAnalysisService>() is not { } copilotService ||
            !await copilotService.IsOnTheFlyDocsAvailableAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        if (document.GetLanguageService<ICopilotOptionsService>() is not { } service ||
            !await service.IsOnTheFlyDocsOptionEnabledAsync().ConfigureAwait(false))
        {
            return null;
        }

        if (document.IsRazorDocument())
            return null;

        var symbolService = document.GetRequiredLanguageService<IGoToDefinitionSymbolService>();
        var semanticModel = await document.GetRequiredSemanticModelAsync(cancellationToken).ConfigureAwait(false);
        var (symbol, _, _) = await symbolService.GetSymbolProjectAndBoundSpanAsync(
            document, semanticModel, position, cancellationToken).ConfigureAwait(false);

        // Don't show on-the-fly-docs for namespace symbols.
        if (symbol is null or INamespaceSymbol)
            return null;

        if (symbol.MetadataToken != 0)
        {
            OnTheFlyDocsLogger.LogHoveredMetadataSymbol();
        }
        else
        {
            OnTheFlyDocsLogger.LogHoveredSourceSymbol();
        }

        if (symbol.DeclaringSyntaxReferences.Length == 0)
            return null;

        var hasContentExcluded = false;
        foreach (var syntaxReference in symbol.DeclaringSyntaxReferences)
        {
            if (await copilotService.IsFileExcludedFromOnTheFlyDocsAsync(syntaxReference.SyntaxTree.FilePath, cancellationToken).ConfigureAwait(false))
            {
                hasContentExcluded = true;
                Logger.Log(FunctionId.Copilot_On_The_Fly_Docs_Content_Excluded, logLevel: LogLevel.Information);
                break;
            }
        }

        var solution = document.Project.Solution;
        var declarationCode = symbol.DeclaringSyntaxReferences.SelectAsArray(reference =>
        {
            var span = reference.Span;
            var syntaxReferenceDocument = solution.GetDocument(reference.SyntaxTree);
            return syntaxReferenceDocument is null ? null : new OnTheFlyDocsRelevantFileInfo(syntaxReferenceDocument, span);
        });

        var additionalContext = OnTheFlyDocsUtilities.GetAdditionalOnTheFlyDocsContext(solution, symbol);

        return new OnTheFlyDocsInfo(symbol.ToDisplayString(), declarationCode, symbol.Language, hasContentExcluded, additionalContext);
    }
}
