// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis.AddImport;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeGeneration;
using Microsoft.CodeAnalysis.Editing;
using Microsoft.CodeAnalysis.PooledObjects;
using Microsoft.CodeAnalysis.Shared.Extensions;
using Roslyn.Utilities;

namespace Microsoft.CodeAnalysis.GenerateToStringFromMembers;

internal sealed partial class GenerateToStringFromMembersCodeRefactoringProvider
{
    private sealed partial class GenerateToStringAction(
        Document document,
        SyntaxNode typeDeclaration,
        INamedTypeSymbol containingType,
        ImmutableArray<ISymbol> selectedMembers,
        ToStringKind toStringKind,
        bool generatePrintMembers) : CodeAction
    {
        public override string EquivalenceKey => Title;

        public override string Title
            => (toStringKind, generatePrintMembers) switch
            {
                (ToStringKind.InlinedMembers, false) => FeaturesResources.Generate_ToString,
                (ToStringKind.DelegatingToPrintMembers, false) => FeaturesResources.Generate_ToString,
                (ToStringKind.DelegatingToPrintMembers, true) => FeaturesResources.Generate_ToString_and_PrintMembers,
                (ToStringKind.None, true) => FeaturesResources.Generate_PrintMembers,
                _ => throw ExceptionUtilities.Unreachable(),
            };

        protected override async Task<Document> GetChangedDocumentAsync(CancellationToken cancellationToken)
        {
            using var _ = ArrayBuilder<IMethodSymbol>.GetInstance(out var methods);

            var compilation = await document.Project.GetRequiredCompilationAsync(cancellationToken).ConfigureAwait(false);
            var generator = document.GetRequiredLanguageService<SyntaxGenerator>();
            var generatorInternal = document.GetRequiredLanguageService<SyntaxGeneratorInternal>();

            // The synthesized ToString is readonly exactly when the synthesized
            // PrintMembers is readonly (for example, in record structs), so mirror
            // the readonly-ness of the PrintMembers the record currently has.
            var isReadOnly = IsPrintMembersReadOnly(containingType);

            if (toStringKind == ToStringKind.DelegatingToPrintMembers)
            {
                methods.Add(generator.CreateRecordToStringMethod(
                    generatorInternal, compilation, containingType, isReadOnly));
            }
            else if (toStringKind == ToStringKind.InlinedMembers)
            {
                methods.Add(generator.CreateInlinedMembersToStringMethod(
                    generatorInternal, compilation, containingType, selectedMembers, isReadOnly));
            }

            if (generatePrintMembers)
            {
                methods.Add(generator.CreatePrintMembersMethod(
                    compilation, containingType, selectedMembers, isReadOnly));
            }

            var info = await document.GetCodeGenerationInfoAsync(CodeGenerationContext.Default, cancellationToken).ConfigureAwait(false);
            var newTypeDeclaration = info.Service.AddMembers(typeDeclaration, methods, info, cancellationToken);

            return await UpdateDocumentAndAddImportsAsync(
                typeDeclaration, newTypeDeclaration, cancellationToken).ConfigureAwait(false);
        }

        private static bool IsPrintMembersReadOnly(INamedTypeSymbol containingType)
            => containingType.GetMembers(WellKnownMemberNames.PrintMembersMethodName)
                .OfType<IMethodSymbol>()
                .FirstOrDefault(m => m is { Parameters.Length: 1, IsStatic: false })?.IsReadOnly == true;

        private async Task<Document> UpdateDocumentAndAddImportsAsync(SyntaxNode oldType, SyntaxNode newType, CancellationToken cancellationToken)
        {
            var oldRoot = await document.GetRequiredSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
            var newDocument = document.WithSyntaxRoot(oldRoot.ReplaceNode(oldType, newType));
            var addImportOptions = await document.GetAddImportPlacementOptionsAsync(cancellationToken).ConfigureAwait(false);

            newDocument = await ImportAdder.AddImportsFromSymbolAnnotationAsync(newDocument, addImportOptions, cancellationToken).ConfigureAwait(false);
            return newDocument;
        }
    }
}
