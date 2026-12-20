// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Linq;
using Microsoft.CodeAnalysis.CodeStyle;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.PooledObjects;

namespace Microsoft.CodeAnalysis.CSharp.RemoveUnnecessaryUnsafeModifier;

[DiagnosticAnalyzer(LanguageNames.CSharp)]
internal sealed partial class CSharpRemoveUnnecessaryUnsafeModifierDiagnosticAnalyzer()
    : AbstractBuiltInUnnecessaryCodeStyleDiagnosticAnalyzer([s_descriptor, s_memorySafetyRulesV2Descriptor])
{
    private static readonly LocalizableResourceString s_title = new(nameof(AnalyzersResources.Remove_unnecessary_unsafe_modifier), AnalyzersResources.ResourceManager, typeof(AnalyzersResources));

    private static readonly DiagnosticDescriptor s_descriptor = CreateDescriptorWithId(
        IDEDiagnosticIds.RemoveUnnecessaryUnsafeModifier,
        EnforceOnBuildValues.RemoveUnnecessaryUnsafeModifier,
        hasAnyCodeStyleOption: false,
        s_title,
        new LocalizableResourceString(nameof(AnalyzersResources.unsafe_modifier_is_unnecessary), AnalyzersResources.ResourceManager, typeof(CompilerExtensionsResources)),
        isUnnecessary: true);

    private static readonly DiagnosticDescriptor s_memorySafetyRulesV2Descriptor = CreateDescriptorWithId(
        IDEDiagnosticIds.RemoveUnnecessaryUnsafeModifier,
        EnforceOnBuildValues.RemoveUnnecessaryUnsafeModifier,
        hasAnyCodeStyleOption: false,
        s_title,
        new LocalizableResourceString(nameof(AnalyzersResources.unsafe_modifier_is_unnecessary_add_safety_documentation_to_keep_it), AnalyzersResources.ResourceManager, typeof(AnalyzersResources)),
        isUnnecessary: true);

    public override DiagnosticAnalyzerCategory GetAnalyzerCategory()
        => DiagnosticAnalyzerCategory.SemanticDocumentAnalysis;

    protected override void InitializeWorker(AnalysisContext context)
        => context.RegisterCompilationStartAction(context =>
        {
            var compilation = context.Compilation;
            var options = (CSharpCompilationOptions)compilation.Options;
            if (!options.AllowUnsafe)
                return;

            var checkForSafetyComment = compilation.SourceModule.MemorySafetyRulesVersion is MemorySafetyRulesVersion.Version2;
            context.RegisterSemanticModelAction(context => AnalyzeSemanticModel(context, checkForSafetyComment));
        });

    private void AnalyzeSemanticModel(SemanticModelAnalysisContext context, bool checkForSafetyComment)
    {
        if (ShouldSkipAnalysis(context, notification: null))
            return;

        using var _ = ArrayBuilder<SyntaxNode>.GetInstance(out var unnecessaryNodes);
        UnnecessaryUnsafeModifierUtilities.AddUnnecessaryNodes(context.SemanticModel, unnecessaryNodes, context.CancellationToken);

        foreach (var declaration in unnecessaryNodes)
        {
            if (checkForSafetyComment && HasSafetyComment(declaration))
                continue;

            context.ReportDiagnostic(Diagnostic.Create(
                checkForSafetyComment ? s_memorySafetyRulesV2Descriptor : s_descriptor,
                UnnecessaryUnsafeModifierUtilities.GetUnsafeModifier(declaration).GetLocation(),
                [declaration.GetLocation()]));
        }
    }

    private static bool HasSafetyComment(SyntaxNode declaration)
        => declaration.GetLeadingTrivia().Any(static trivia =>
            trivia.GetStructure() is DocumentationCommentTriviaSyntax documentationComment &&
            documentationComment.DescendantNodes().Any(static node =>
                node is XmlElementSyntax { StartTag.Name.LocalName.ValueText: "safety" }
                     or XmlEmptyElementSyntax { Name.LocalName.ValueText: "safety" }));
}
