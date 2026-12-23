// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Microsoft.AspNetCore.Razor.Language;
using Microsoft.AspNetCore.Razor.Language.Intermediate;
using Microsoft.CodeAnalysis.Razor.Compiler.CSharp;
using System;
using System.Diagnostics;
using System.Threading;

namespace Microsoft.NET.Sdk.Razor.SourceGenerators;

internal sealed class SourceGeneratorProjectEngine
{
    private readonly RazorProjectEngine _projectEngine;

    private readonly IRazorEnginePhase _discoveryPhase;
    private readonly int _discoveryPhaseIndex = -1;
    private readonly int _rewritePhaseIndex = -1;
    private readonly int _utf8PhaseIndex = -1;
    private readonly int _csharpLoweringPhaseIndex = -1;

    private ReadOnlySpan<IRazorEnginePhase> Phases => _projectEngine.Engine.Phases.AsSpan();

    public SourceGeneratorProjectEngine(RazorProjectEngine projectEngine)
    {
        _projectEngine = projectEngine;

        var index = 0;

        foreach (var phase in Phases)
        {
            switch (phase)
            {
                case DefaultRazorTagHelperContextDiscoveryPhase:
                    _discoveryPhase = phase;
                    _discoveryPhaseIndex = index;
                    break;

                case DefaultRazorTagHelperRewritePhase:
                    _rewritePhaseIndex = index;
                    break;

                case Utf8WriteLiteralPhase:
                    _utf8PhaseIndex = index;
                    break;

                case DefaultRazorCSharpLoweringPhase:
                    _csharpLoweringPhaseIndex = index;
                    break;
            }

            index++;
        }

        Debug.Assert(_discoveryPhase is not null);
        Debug.Assert(_discoveryPhaseIndex >= 0);
        Debug.Assert(_rewritePhaseIndex >= 0);
        Debug.Assert(_utf8PhaseIndex >= 0);
        Debug.Assert(_csharpLoweringPhaseIndex >= 0);
        Debug.Assert(_discoveryPhaseIndex < _rewritePhaseIndex);
        Debug.Assert(_rewritePhaseIndex < _utf8PhaseIndex);
        Debug.Assert(_utf8PhaseIndex < _csharpLoweringPhaseIndex);
    }

    public SourceGeneratorRazorCodeDocument ProcessInitialParse(RazorProjectItem projectItem, CancellationToken cancellationToken)
    {
        var codeDocument = _projectEngine.CreateCodeDocument(projectItem);

        codeDocument = ExecutePhases(Phases[.._discoveryPhaseIndex], codeDocument, cancellationToken);

        return new SourceGeneratorRazorCodeDocument(codeDocument);
    }

    /// <summary>
    ///  Runs tag-helper discovery, resolution and rewrite for a document. The generator calls this twice per
    ///  document: first with <paramref name="checkForIdempotency"/> <see langword="false"/> to do the initial
    ///  pass, then again with <see langword="true"/>. The second call is an incremental gate -- its inputs
    ///  include the project-wide tag-helper set and alias-target results, so it re-runs whenever either
    ///  changes, but it returns the document unchanged unless its bindings are affected. Only then does it
    ///  replay resolution. The first call's inputs deliberately ignore those project-wide changes, so it
    ///  re-runs only when the document itself changes.
    /// </summary>
    public SourceGeneratorRazorCodeDocument ProcessTagHelpers(
        SourceGeneratorRazorCodeDocument sgDocument,
        TagHelperCollection tagHelpers,
        bool checkForIdempotency,
        ComponentAliasTargetMap aliasTargets,
        CancellationToken cancellationToken)
    {
        Debug.Assert(sgDocument.CodeDocument.GetSyntaxTree() is not null);

        var codeDocument = sgDocument.CodeDocument;
        var previousAliasTargets = codeDocument.GetComponentAliasTargets();
        var aliasTargetsChanged = !ReferenceEquals(aliasTargets, previousAliasTargets) &&
            (previousAliasTargets is null || !aliasTargets.EqualsForDocument(codeDocument, previousAliasTargets));
        codeDocument = codeDocument.WithComponentAliasTargets(aliasTargets);

        if (checkForIdempotency && codeDocument.TryGetTagHelpers(out var previousTagHelpers))
        {
            // compare the tag helpers with the ones the document last used
            if (!aliasTargetsChanged && tagHelpers.Equals(previousTagHelpers))
            {
                // Neither descriptors nor compilation-backed alias lookup changed.
                return sgDocument;
            }

            // Inputs changed; determine whether this document needs to be rebound.
            var previousAliasChecksum = codeDocument.GetRequiredTagHelperContext().AliasChecksum;
            var previousTagHelpersInScope = codeDocument.GetRequiredTagHelperContext().TagHelpers;
            var previousUsedTagHelpers = codeDocument.GetRequiredReferencedTagHelpers();

            // re-run discovery to figure out which tag helpers are now in scope for this document
            codeDocument = codeDocument.WithTagHelpers(tagHelpers);
            codeDocument = _discoveryPhase.Execute(codeDocument, cancellationToken);

            var newTagHelpersInScope = codeDocument.GetRequiredTagHelperContext().TagHelpers;
            var aliasesChanged = !previousAliasChecksum.Equals(codeDocument.GetRequiredTagHelperContext().AliasChecksum);

            // Alias candidates can change even if an ordinary import keeps its descriptor in scope.
            // Only reuse the previous bindings when alias targets, candidates, and descriptors are unchanged.
            if (!aliasTargetsChanged && !aliasesChanged && !RequiresRewrite(newTagHelpersInScope, previousTagHelpersInScope, previousUsedTagHelpers))
            {
                // No newly visible tag helpers, and any that got removed weren't used by this document anyway
                return sgDocument;
            }

            codeDocument = ResolveTagHelpers(codeDocument);

            return new SourceGeneratorRazorCodeDocument(codeDocument);
        }

        codeDocument = codeDocument.WithTagHelpers(tagHelpers);
        codeDocument = _discoveryPhase.Execute(codeDocument, cancellationToken);
        codeDocument = ResolveTagHelpers(codeDocument);

        return new SourceGeneratorRazorCodeDocument(codeDocument);

        RazorCodeDocument ResolveTagHelpers(RazorCodeDocument codeDocument)
        {
            // Capture the unresolved node on the first pass (discovery doesn't mutate it), then resolve a
            // clone of it every time. Resolution binds tag helpers by mutating the IR in place, so cloning
            // keeps the stored node pristine for later replays -- which start from it instead of re-lowering.
            var unresolvedDocumentNode = codeDocument.GetUnresolvedDocumentNode();
            if (unresolvedDocumentNode is null)
            {
                unresolvedDocumentNode = codeDocument.GetRequiredDocumentNode();
                codeDocument = codeDocument.WithUnresolvedDocumentNode(unresolvedDocumentNode);
            }

            codeDocument = codeDocument.WithDocumentNode((DocumentIntermediateNode)unresolvedDocumentNode.Clone());
            return ExecutePhases(Phases[(_discoveryPhaseIndex + 1)..(_rewritePhaseIndex + 1)], codeDocument, cancellationToken);
        }
    }

    private static bool RequiresRewrite(
        TagHelperCollection newTagHelpers,
        TagHelperCollection previousTagHelpers,
        TagHelperCollection previousUsedTagHelpers)
    {
        // Check if any new tag helpers were added (that weren't in scope before)
        // Check if any previously used tag helpers were removed (no longer in scope)
        return HasAnyNotIn(newTagHelpers, previousTagHelpers) ||
               HasAnyNotIn(previousUsedTagHelpers, newTagHelpers);
    }

    /// <summary>
    ///  Determines whether the first collection contains any tag helper descriptors that are not present
    ///  in the second collection.
    /// </summary>
    /// <param name="first">The collection to check for unique items.</param>
    /// <param name="second">The collection to compare against.</param>
    /// <returns>
    ///  <see langword="true"/> if <paramref name="first"/> contains any descriptors not present in 
    ///  <paramref name="second"/>; otherwise, <see langword="false"/>.
    /// </returns>
    private static bool HasAnyNotIn(TagHelperCollection first, TagHelperCollection second)
    {
        if (first.IsEmpty)
        {
            return false;
        }

        if (second.IsEmpty)
        {
            return true;
        }

        if (first.Equals(second))
        {
            return false;
        }

        // For each item in the first collection, check if it exists in the second collection
        foreach (var item in first)
        {
            if (!second.Contains(item))
            {
                return true;
            }
        }

        return false;
    }

    public SourceGeneratorRazorCodeDocument ProcessOptimizationPasses(SourceGeneratorRazorCodeDocument sgDocument, CancellationToken cancellationToken)
    {
        var codeDocument = sgDocument.CodeDocument;
        Debug.Assert(codeDocument.GetReferencedTagHelpers() is not null);

        // Optimization mutates the IR, so keep the cached input untouched in case it is reused.
        codeDocument = codeDocument.WithDocumentNode((DocumentIntermediateNode)codeDocument.GetRequiredDocumentNode().Clone());
        codeDocument = ExecutePhases(Phases[(_rewritePhaseIndex + 1).._utf8PhaseIndex], codeDocument, cancellationToken);

        return new SourceGeneratorRazorCodeDocument(codeDocument);
    }

    /// <summary>
    ///  Runs the <see cref="Utf8WriteLiteralPhase"/> with the support map and returns the UTF-8 flag
    ///  it records on the document.
    /// </summary>
    /// <remarks>
    ///  Kept as its own step so the support map stays out of the cached optimization passes.
    /// </remarks>
    public bool ProcessUtf8(SourceGeneratorRazorCodeDocument sgDocument, Utf8SupportMap utf8SupportMap, CancellationToken cancellationToken)
    {
        var codeDocument = sgDocument.CodeDocument.WithUtf8SupportMap(utf8SupportMap);
        codeDocument = ExecutePhases(Phases[_utf8PhaseIndex.._csharpLoweringPhaseIndex], codeDocument, cancellationToken);

        return codeDocument.GetDocumentNode()?.Options?.WriteHtmlUtf8StringLiterals ?? false;
    }

    public SourceGeneratorRazorCodeDocument ProcessCSharp(SourceGeneratorRazorCodeDocument sgDocument, CancellationToken cancellationToken)
    {
        var codeDocument = ExecutePhases(Phases[_csharpLoweringPhaseIndex..], sgDocument.CodeDocument, cancellationToken);

        return new SourceGeneratorRazorCodeDocument(codeDocument);
    }

    private static RazorCodeDocument ExecutePhases(ReadOnlySpan<IRazorEnginePhase> phases, RazorCodeDocument codeDocument, CancellationToken cancellationToken)
    {
        var currentDocument = codeDocument;
        foreach (var phase in phases)
        {
            currentDocument = phase.Execute(currentDocument, cancellationToken);
        }
        return currentDocument;
    }
}