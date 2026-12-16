// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Collections.Immutable;
using System.Composition;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeRefactorings;
using Microsoft.CodeAnalysis.GenerateFromMembers;
using Microsoft.CodeAnalysis.LanguageService;
using Microsoft.CodeAnalysis.PooledObjects;
using Microsoft.CodeAnalysis.Shared.Extensions;
using Microsoft.CodeAnalysis.Text;
using Roslyn.Utilities;

namespace Microsoft.CodeAnalysis.GenerateToStringFromMembers;

using static GenerateFromMembersHelpers;

/// <summary>
/// Offers to generate an explicit <see cref="object.ToString"/> from the selected
/// members of a class, struct, or record, so its logic can be customized instead of
/// written from scratch. For records, <c>PrintMembers</c> can be generated as well,
/// either on its own or together with a <c>ToString</c> that delegates to it.
/// </summary>
[ExportCodeRefactoringProvider(LanguageNames.CSharp, LanguageNames.VisualBasic,
    Name = PredefinedCodeRefactoringProviderNames.GenerateToStringFromMembers), Shared]
[ExtensionOrder(After = PredefinedCodeRefactoringProviderNames.GenerateEqualsAndGetHashCodeFromMembers)]
[method: ImportingConstructor]
[method: SuppressMessage("RoslynDiagnosticsReliability", "RS0033:Importing constructor should be [Obsolete]", Justification = "Used in test code: https://github.com/dotnet/roslyn/issues/42814")]
internal sealed partial class GenerateToStringFromMembersCodeRefactoringProvider() : CodeRefactoringProvider
{
    private const string ToStringName = nameof(object.ToString);
    private const string PrintMembersName = WellKnownMemberNames.PrintMembersMethodName;

    /// <summary>
    /// How the generated <c>ToString</c> prints the members: directly in its own body,
    /// or by delegating to <c>PrintMembers</c> like the synthesized record
    /// <c>ToString</c> does.
    /// </summary>
    private enum ToStringKind
    {
        None,
        InlinedMembers,
        DelegatingToPrintMembers,
    }

    public override async Task ComputeRefactoringsAsync(CodeRefactoringContext context)
    {
        var (document, textSpan, cancellationToken) = context;
        if (document.Project.Solution.WorkspaceKind == WorkspaceKind.MiscellaneousFiles)
            return;

        var actions = await GetSelectedMembersRefactoringsAsync(document, textSpan, cancellationToken).ConfigureAwait(false);
        if (!actions.IsDefaultOrEmpty)
        {
            context.RegisterRefactorings(actions);
            return;
        }

        if (textSpan.IsEmpty)
        {
            actions = await GetTypeHeaderRefactoringsAsync(document, textSpan, cancellationToken).ConfigureAwait(false);
            context.RegisterRefactorings(actions, textSpan);
        }
    }

    private static async Task<ImmutableArray<CodeAction>> GetSelectedMembersRefactoringsAsync(
        Document document, TextSpan textSpan, CancellationToken cancellationToken)
    {
        var info = await GetSelectedMemberInfoAsync(document, textSpan, allowPartialSelection: false, cancellationToken).ConfigureAwait(false);
        if (info is null ||
            !info.SelectedMembers.All(IsReadableInstanceFieldOrProperty) ||
            info.ContainingType is not { TypeKind: TypeKind.Class or TypeKind.Struct, IsStatic: false })
        {
            return default;
        }

        var semanticModel = await document.GetRequiredSemanticModelAsync(cancellationToken).ConfigureAwait(false);
        if (!IsStringBuilderAvailable(semanticModel))
            return default;

        var syntaxFacts = document.GetRequiredLanguageService<ISyntaxFactsService>();
        var root = await document.GetRequiredSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        var typeDeclaration = syntaxFacts.GetContainingTypeDeclaration(root, textSpan.Start);
        RoslynDebug.AssertNotNull(typeDeclaration);

        return CreateActions(document, typeDeclaration, info.ContainingType, info.SelectedMembers);
    }

    private static async Task<ImmutableArray<CodeAction>> GetTypeHeaderRefactoringsAsync(
        Document document, TextSpan textSpan, CancellationToken cancellationToken)
    {
        var helpers = document.GetRequiredLanguageService<IRefactoringHelpersService>();
        var root = await document.GetRequiredSyntaxRootAsync(cancellationToken).ConfigureAwait(false);

        // We offer the refactoring when the user is on the header of a class,
        // struct, or record. We deliberately do not offer it between members: the
        // caret landing there is too weak a signal, and the offering would show up
        // in every gap between members of every type.
        if (!helpers.IsOnTypeHeader(root, textSpan.Start, out var typeDeclaration))
            return default;

        var semanticModel = await document.GetRequiredSemanticModelAsync(cancellationToken).ConfigureAwait(false);

        var containingType = semanticModel.GetDeclaredSymbol(typeDeclaration, cancellationToken) as INamedTypeSymbol;
        if (containingType is not { TypeKind: TypeKind.Class or TypeKind.Struct, IsStatic: false })
            return default;

        if (!IsStringBuilderAvailable(semanticModel))
            return default;

        // For records, the synthesized PrintMembers prints the public instance fields
        // and properties declared in the record, so generate from exactly those
        // members. For other types, generate from all readable instance fields and
        // properties declared in the type.
        var members = containingType.IsRecord
            ? containingType.GetMembers().WhereAsArray(IsPrintableRecordMember)
            : containingType.GetMembers().WhereAsArray(IsReadableInstanceFieldOrProperty);

        // With no members to print there is no useful ToString to generate.
        if (members.IsEmpty)
            return default;

        return CreateActions(document, typeDeclaration, containingType, members);
    }

    private static bool IsStringBuilderAvailable(SemanticModel semanticModel)
        => semanticModel.Compilation.GetTypeByMetadataName("System.Text.StringBuilder") != null;

    private static ImmutableArray<CodeAction> CreateActions(
        Document document, SyntaxNode typeDeclaration, INamedTypeSymbol containingType, ImmutableArray<ISymbol> members)
    {
        GetExistingMemberInfo(containingType, out var hasToString, out var hasPrintMembers);

        using var _ = ArrayBuilder<CodeAction>.GetInstance(out var actions);

        if (!hasToString)
        {
            // One click should give a viable ToString. If the record already has a
            // PrintMembers, delegate to it like the synthesized ToString does.
            // Otherwise print the members directly in the ToString body, so the
            // generated member works on its own without also needing PrintMembers.
            var toStringKind = containingType.IsRecord && hasPrintMembers
                ? ToStringKind.DelegatingToPrintMembers
                : ToStringKind.InlinedMembers;
            actions.Add(new GenerateToStringAction(
                document, typeDeclaration, containingType, members,
                toStringKind, generatePrintMembers: false));
        }

        if (containingType.IsRecord && !hasPrintMembers)
        {
            // Records also get the option to generate PrintMembers: on its own when
            // a ToString already exists, or together with a ToString that delegates
            // to it when it does not.
            actions.Add(hasToString
                ? new GenerateToStringAction(
                    document, typeDeclaration, containingType, members,
                    ToStringKind.None, generatePrintMembers: true)
                : new GenerateToStringAction(
                    document, typeDeclaration, containingType, members,
                    ToStringKind.DelegatingToPrintMembers, generatePrintMembers: true));
        }

        return actions.ToImmutableAndClear();
    }

    private static void GetExistingMemberInfo(INamedTypeSymbol containingType, out bool hasToString, out bool hasPrintMembers)
    {
        // GetMembers only returns members declared in this type itself, so an
        // inherited PrintMembers does not count here: a derived record can still
        // be offered an override of it.
        hasToString = containingType
            .GetMembers(ToStringName)
            .Any(m => m is IMethodSymbol { Parameters.Length: 0, IsStatic: false, IsImplicitlyDeclared: false });

        hasPrintMembers = containingType
            .GetMembers(PrintMembersName)
            .Any(m => m is IMethodSymbol { Parameters.Length: 1, IsStatic: false, IsImplicitlyDeclared: false });
    }

    /// <summary>
    /// Whether the synthesized <c>PrintMembers</c> prints this member: public
    /// instance fields and properties (properties must have a getter and must not
    /// be indexers or overrides).
    /// </summary>
    private static bool IsPrintableRecordMember(ISymbol member)
    {
        if (member.IsStatic || member.DeclaredAccessibility != Accessibility.Public)
            return false;

        return member switch
        {
            IFieldSymbol field => field is { AssociatedSymbol: null, CanBeReferencedByName: true },
            IPropertySymbol property => property is { Parameters.IsEmpty: true, CanBeReferencedByName: true, GetMethod: not null, IsIndexer: false, IsOverride: false },
            _ => false,
        };
    }
}
