// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Immutable;
using System.Composition;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Editing;
using Microsoft.CodeAnalysis.Host.Mef;
using Microsoft.CodeAnalysis.PooledObjects;
using Microsoft.CodeAnalysis.Shared.Extensions;

namespace Microsoft.CodeAnalysis.CSharp.RemoveUnreachableCode;

[ExportCodeFixProvider(LanguageNames.CSharp, Name = PredefinedCodeFixProviderNames.RemoveUnreachableCode), Shared]
[method: ImportingConstructor]
[method: Obsolete(MefConstruction.ImportingConstructorMessage, error: true)]
internal sealed class CSharpRemoveUnreachableCodeCodeFixProvider() : SyntaxEditorBasedCodeFixProvider
{
    public override ImmutableArray<string> FixableDiagnosticIds { get; } =
        [IDEDiagnosticIds.RemoveUnreachableCodeDiagnosticId];

    public override async Task RegisterCodeFixesAsync(CodeFixContext context)
    {
        var diagnostic = context.Diagnostics[0];

        // Only the first reported unreachable line will have a squiggle.  On that line, make the code action normal
        // priority as the user is likely bringing up the lightbulb to fix the squiggle.  On all the other lines
        // make the code action low priority as it's definitely helpful, but shouldn't interfere with anything else
        // the user is doing.
        var priority = IsSubsequentSection(diagnostic)
            ? CodeActionPriority.Low
            : CodeActionPriority.Default;

        RegisterCodeFix(context, CSharpCodeFixesResources.Remove_unreachable_code, nameof(CSharpCodeFixesResources.Remove_unreachable_code), priority);
    }

    protected override bool IncludeDiagnosticDuringFixAll(Diagnostic diagnostic)
        => !IsSubsequentSection(diagnostic);

    private static bool IsSubsequentSection(Diagnostic diagnostic)
        => diagnostic.Properties.ContainsKey(CSharpRemoveUnreachableCodeDiagnosticAnalyzer.IsSubsequentSection);

    protected override async Task FixAllAsync(
        Document document,
        ImmutableArray<Diagnostic> diagnostics,
        SyntaxEditor editor,
        CancellationToken cancellationToken)
    {
        using var _ = PooledHashSet<SyntaxNode>.GetInstance(out var removedStatements);

        // Process diagnostics from the outside in so we can skip nested statements once their
        // enclosing statement has been marked for removal.
        foreach (var diagnostic in diagnostics.OrderBy(static d => d.Location.SourceSpan.Start))
        {
            var firstUnreachableStatementLocation = diagnostic.AdditionalLocations[0];
            var firstUnreachableStatement = CSharpRemoveUnreachableCodeDiagnosticAnalyzer.TryGetContainingStatement(
                firstUnreachableStatementLocation.FindNode(getInnermostNodeForTie: true, cancellationToken));

            if (firstUnreachableStatement is null)
                continue;

            RemoveStatement(firstUnreachableStatement);

            var sections = RemoveUnreachableCodeHelpers.GetSubsequentUnreachableSections(firstUnreachableStatement);
            foreach (var section in sections)
            {
                foreach (var statement in section)
                {
                    RemoveStatement(statement);
                }
            }
        }

        return;

        void RemoveStatement(SyntaxNode statement)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (statement.AncestorsAndSelf().Any(removedStatements.Contains))
                return;

            removedStatements.Add(statement);

            if (statement.Parent?.Kind()
                    is not SyntaxKind.Block
                    and not SyntaxKind.SwitchSection
                    and not SyntaxKind.GlobalStatement)
            {
                editor.ReplaceNode(statement, SyntaxFactory.Block());
            }
            else
            {
                editor.RemoveNode(statement, SyntaxRemoveOptions.KeepUnbalancedDirectives);
            }
        }
    }
}
