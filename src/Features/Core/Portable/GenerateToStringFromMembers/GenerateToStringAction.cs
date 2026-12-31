// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeGeneration;
using Microsoft.CodeAnalysis.Collections;
using Microsoft.CodeAnalysis.Editing;
using Microsoft.CodeAnalysis.PooledObjects;
using Microsoft.CodeAnalysis.Shared.Extensions;
using Microsoft.CodeAnalysis.Simplification;
using Microsoft.CodeAnalysis.Text;
using Roslyn.Utilities;

namespace Microsoft.CodeAnalysis.GenerateToStringFromMembers;

internal sealed partial class GenerateToStringFromMembersCodeRefactoringProvider
{
    private sealed partial class GenerateToStringAction(
        Document document,
        TextSpan textSpan,
        INamedTypeSymbol containingType,
        ImmutableArray<ISymbol> selectedMembers,
        bool delegateToPrintMembers,
        bool generatePrintMembers) : CodeAction
    {
        private const string BuilderName = "builder";
        private const string AppendName = "Append";
        private const string EnsureSufficientExecutionStackName = "EnsureSufficientExecutionStack";

        public override string EquivalenceKey => Title;

        public override string Title
            => generatePrintMembers
                ? FeaturesResources.Generate_ToString_and_PrintMembers
                : FeaturesResources.Generate_ToString;

        protected override async Task<Document> GetChangedDocumentAsync(CancellationToken cancellationToken)
        {
            var compilation = await document.Project.GetRequiredCompilationAsync(cancellationToken).ConfigureAwait(false);
            var generator = document.GetRequiredLanguageService<SyntaxGenerator>();
            var generatorInternal = document.GetRequiredLanguageService<SyntaxGeneratorInternal>();
            var simplifierOptions = await document.GetSimplifierOptionsAsync(cancellationToken).ConfigureAwait(false);

            // The synthesized ToString is readonly exactly when the synthesized
            // PrintMembers is readonly (for example, in record structs), so mirror
            // the readonly-ness of the PrintMembers the record currently has.
            var isReadOnly = IsPrintMembersReadOnly(containingType);

            using var _ = ArrayBuilder<IMethodSymbol>.GetInstance(out var methods);

            methods.Add(WithIsReadOnly(
                CreateToStringMethod(generator, generatorInternal, simplifierOptions, document.Project.ParseOptions, compilation, containingType, selectedMembers, delegateToPrintMembers),
                isReadOnly));

            if (generatePrintMembers)
            {
                methods.Add(WithIsReadOnly(
                    CreatePrintMembersMethod(generator, compilation, containingType, selectedMembers),
                    isReadOnly));
            }

            // Add the methods to the containing type symbol, passing the current
            // location so the code generation service picks the right part of a
            // partial type to generate into.
            var syntaxTree = await document.GetRequiredSyntaxTreeAsync(cancellationToken).ConfigureAwait(false);
            var solutionContext = new CodeGenerationSolutionContext(
                document.Project.Solution,
                new CodeGenerationContext(contextLocation: Location.Create(syntaxTree, textSpan)));

            var codeGenService = document.GetRequiredLanguageService<ICodeGenerationService>();
            return await codeGenService.AddMembersAsync(
                solutionContext, containingType, methods, cancellationToken).ConfigureAwait(false);
        }

        private static IMethodSymbol WithIsReadOnly(IMethodSymbol method, bool isReadOnly)
            => CodeGenerationSymbolFactory.CreateMethodSymbol(
                method,
                modifiers: method.GetSymbolModifiers().WithIsReadOnly(isReadOnly),
                statements: CodeGenerationMethodInfo.GetStatements(method));

        private static bool IsPrintMembersReadOnly(INamedTypeSymbol containingType)
            => containingType.GetMembers(PrintMembersName)
                .OfType<IMethodSymbol>()
                .FirstOrDefault(m => m is { Parameters.Length: 1, IsStatic: false })?.IsReadOnly == true;

        /// <summary>
        /// Creates the <c>ToString</c> override. When
        /// <paramref name="delegateToPrintMembers"/> is true, this is the one the
        /// compiler synthesizes for records, delegating the member printing to
        /// <c>PrintMembers</c>. Otherwise the members are printed directly in the
        /// <c>ToString</c> body, so the generated member works on its own. For
        /// example, for <c>record Program(int a)</c> delegating:
        /// <code>
        /// public override string ToString()
        /// {
        ///     StringBuilder builder = new StringBuilder();
        ///     builder.Append(nameof(Program));
        ///     builder.Append(" { ");
        ///     if (PrintMembers(builder))
        ///     {
        ///         builder.Append(' ');
        ///     }
        ///     builder.Append('}');
        ///     return builder.ToString();
        /// }
        /// </code>
        /// and for <c>class Program { int a; }</c> printing directly:
        /// <code>
        /// public override string ToString()
        /// {
        ///     StringBuilder builder = new StringBuilder();
        ///     builder.Append(nameof(Program));
        ///     builder.Append(" { ");
        ///     builder.Append(nameof(a));
        ///     builder.Append(" = ");
        ///     builder.Append(a);
        ///     builder.Append('}');
        ///     return builder.ToString();
        /// }
        /// </code>
        /// </summary>
        private static IMethodSymbol CreateToStringMethod(
            SyntaxGenerator generator,
            SyntaxGeneratorInternal generatorInternal,
            SimplifierOptions simplifierOptions,
            ParseOptions? parseOptions,
            Compilation compilation,
            INamedTypeSymbol containingType,
            ImmutableArray<ISymbol> members,
            bool delegateToPrintMembers)
        {
            using var statements = TemporaryArray<SyntaxNode>.Empty;

            var builderName = generator.IdentifierName(BuilderName);

            statements.Add(CreateBuilderDeclarationStatement(generator, generatorInternal, simplifierOptions, parseOptions, compilation));

            // builder.Append(nameof(Program));
            statements.Add(CreateAppendCall(generator, builderName,
                generator.NameOfExpression(generator.IdentifierName(containingType.Name))));

            // builder.Append(" { ");
            statements.Add(CreateAppendStringCall(generator, builderName, " { "));

            if (delegateToPrintMembers)
            {
                // if (PrintMembers(builder)) builder.Append(' ');
                statements.Add(generator.IfStatement(
                    CreatePrintMembersCall(generator, builderName),
                    [CreateAppendCharCall(generator, builderName, ' ')]));

                // builder.Append('}');
                statements.Add(CreateAppendCharCall(generator, builderName, '}'));
            }
            else
            {
                statements.AddRange(CreateAppendMembersStatements(generator, compilation, builderName, members));

                // Records print a space before the closing brace, matching the
                // synthesized output (for example, "Program { a = 1 }").
                if (containingType.IsRecord)
                {
                    statements.Add(CreateAppendStringCall(generator, builderName, " }"));
                }
                else
                {
                    statements.Add(CreateAppendCharCall(generator, builderName, '}'));
                }
            }

            statements.Add(CreateReturnBuilderToStringStatement(generator, builderName));

            return CodeGenerationSymbolFactory.CreateMethodSymbol(
                attributes: default,
                accessibility: Accessibility.Public,
                modifiers: DeclarationModifiers.Override,
                returnType: compilation.GetSpecialType(SpecialType.System_String),
                refKind: RefKind.None,
                explicitInterfaceImplementations: default,
                name: ToStringName,
                typeParameters: default,
                parameters: default,
                statements: statements.ToImmutableAndClear());
        }

        /// <summary>
        /// Creates a <c>bool PrintMembers(StringBuilder builder)</c> method matching
        /// the one the compiler synthesizes for records: it prints the supplied
        /// members in the form <c>"&lt;name&gt; = &lt;value&gt;"</c>, separated by
        /// <c>", "</c>, delegating to the base record's <c>PrintMembers</c> first
        /// when the record derives from another record, and returns
        /// <see langword="true"/> if any member was printed.
        /// </summary>
        private static IMethodSymbol CreatePrintMembersMethod(
            SyntaxGenerator generator,
            Compilation compilation,
            INamedTypeSymbol containingType,
            ImmutableArray<ISymbol> members)
        {
            using var statements = TemporaryArray<SyntaxNode>.Empty;

            var builderName = generator.IdentifierName(BuilderName);
            var hasBaseRecord = !containingType.IsValueType &&
                containingType.BaseType is { } baseType && baseType.SpecialType != SpecialType.System_Object;

            if (hasBaseRecord)
            {
                var baseCall = CreateBasePrintMembersCall(generator, builderName);

                if (members.Length == 0)
                {
                    // return base.PrintMembers(builder);
                    statements.Add(generator.ReturnStatement(baseCall));
                }
                else
                {
                    // if (base.PrintMembers(builder)) builder.Append(", ");
                    statements.Add(generator.IfStatement(
                        baseCall,
                        [CreateAppendStringCall(generator, builderName, ", ")]));
                }
            }
            else if (members.Length == 0)
            {
                // return false;
                statements.Add(generator.ReturnStatement(generator.FalseLiteralExpression()));
            }
            else if (!containingType.IsValueType)
            {
                // The compiler emits this guard in the synthesized PrintMembers of a
                // record whose base type is object, to fail fast with an insufficient
                // execution stack exception instead of overflowing the stack on
                // recursive ToString calls. It is only available on frameworks that
                // define the method, so it is omitted when the method cannot be found.
                var ensureStackCall = CreateEnsureSufficientExecutionStackCall(generator, compilation);
                if (ensureStackCall != null)
                    statements.Add(ensureStackCall);
            }

            if (members.Length > 0)
            {
                statements.AddRange(CreateAppendMembersStatements(generator, compilation, builderName, members));
                statements.Add(generator.ReturnStatement(generator.TrueLiteralExpression()));
            }

            GetPrintMembersModifiers(containingType, out var accessibility, out var modifiers);

            return CodeGenerationSymbolFactory.CreateMethodSymbol(
                attributes: default,
                accessibility: accessibility,
                modifiers: modifiers,
                returnType: compilation.GetSpecialType(SpecialType.System_Boolean),
                refKind: RefKind.None,
                explicitInterfaceImplementations: default,
                name: PrintMembersName,
                typeParameters: default,
                parameters: [CodeGenerationSymbolFactory.CreateParameterSymbol(GetStringBuilderType(compilation), BuilderName)],
                statements: statements.ToImmutableAndClear());
        }

        private static void GetPrintMembersModifiers(
            INamedTypeSymbol containingType, out Accessibility accessibility, out DeclarationModifiers modifiers)
        {
            // Matches the modifiers of the synthesized PrintMembers method (see
            // SynthesizedRecordPrintMembers.MakeDeclarationModifiers):
            //
            //  - record struct: private
            //  - derived record: protected override
            //  - sealed record: private
            //  - otherwise: protected virtual
            if (containingType.IsValueType)
            {
                accessibility = Accessibility.Private;
                modifiers = DeclarationModifiers.None;
            }
            else if (containingType.BaseType is { } baseType && baseType.SpecialType != SpecialType.System_Object)
            {
                accessibility = Accessibility.Protected;
                modifiers = DeclarationModifiers.Override;
            }
            else if (containingType.IsSealed)
            {
                accessibility = Accessibility.Private;
                modifiers = DeclarationModifiers.None;
            }
            else
            {
                accessibility = Accessibility.Protected;
                modifiers = DeclarationModifiers.Virtual;
            }
        }

        /// <summary>
        /// The statements that print each member in the form
        /// <c>"&lt;name&gt; = &lt;value&gt;"</c>, separated by <c>", "</c>.
        /// </summary>
        private static ImmutableArray<SyntaxNode> CreateAppendMembersStatements(
            SyntaxGenerator generator,
            Compilation compilation,
            SyntaxNode builderName,
            ImmutableArray<ISymbol> members)
        {
            using var statements = TemporaryArray<SyntaxNode>.Empty;

            for (var i = 0; i < members.Length; i++)
            {
                var member = members[i];

                if (i > 0)
                {
                    // builder.Append(", ");
                    statements.Add(CreateAppendStringCall(generator, builderName, ", "));
                }

                // builder.Append(nameof(a));
                // builder.Append(" = ");
                statements.Add(CreateAppendCall(generator, builderName,
                    generator.NameOfExpression(generator.IdentifierName(member.Name))));
                statements.Add(CreateAppendStringCall(generator, builderName, " = "));

                statements.Add(CreateAppendCall(generator, builderName,
                    CreateMemberValueExpression(generator, compilation, member)));
            }

            return statements.ToImmutableAndClear();
        }

        private static SyntaxNode CreateMemberValueExpression(
            SyntaxGenerator generator, Compilation compilation, ISymbol member)
        {
            var memberAccess = generator.MemberAccessExpression(
                    generator.ThisExpression(), generator.IdentifierName(member.Name))
                .WithAdditionalAnnotations(Simplifier.Annotation);

            var memberType = member.GetSymbolType();

            // Use a dedicated StringBuilder.Append overload when one exists for the
            // member type (for example, Append(int) or Append(string)).
            if (memberType != null && HasAppendOverload(compilation, memberType))
                return memberAccess;

            // Otherwise, non-nullable value types are printed via ToString(), as there
            // is no Append overload for arbitrary value types. Everything else goes
            // through Append(object).
            if (memberType is { IsValueType: true } &&
                memberType.OriginalDefinition.SpecialType != SpecialType.System_Nullable_T)
            {
                return generator.InvocationExpression(
                    generator.MemberAccessExpression(memberAccess, generator.IdentifierName(ToStringName)));
            }

            return generator.CastExpression(compilation.GetSpecialType(SpecialType.System_Object), memberAccess);
        }

        private static bool HasAppendOverload(Compilation compilation, ITypeSymbol memberType)
        {
            var stringBuilderType = GetStringBuilderType(compilation);
            return stringBuilderType.GetMembers(AppendName)
                .OfType<IMethodSymbol>()
                .Any(m => m.Parameters.Length == 1 &&
                    SymbolEqualityComparer.Default.Equals(m.Parameters[0].Type, memberType));
        }

        private static INamedTypeSymbol GetStringBuilderType(Compilation compilation)
        {
            var stringBuilderType = compilation.GetTypeByMetadataName("System.Text.StringBuilder");
            Contract.ThrowIfNull(stringBuilderType);
            return stringBuilderType;
        }

        private static SyntaxNode CreateBuilderDeclarationStatement(
            SyntaxGenerator generator, SyntaxGeneratorInternal generatorInternal,
            SimplifierOptions simplifierOptions, ParseOptions? parseOptions, Compilation compilation)
        {
            var stringBuilderType = GetStringBuilderType(compilation);

            // StringBuilder builder = new StringBuilder();
            //
            // The object creation respects the user's target-typed-new preference,
            // and the declaration is annotated for simplification so the user's var
            // preference is applied as well.
            return SimpleLocalDeclarationStatement(
                    generator, generatorInternal, stringBuilderType, BuilderName,
                    generatorInternal.ObjectCreationExpression(generator, simplifierOptions, parseOptions, stringBuilderType))
                .WithAdditionalAnnotations(Simplifier.Annotation);
        }

        private static SyntaxNode CreateReturnBuilderToStringStatement(SyntaxGenerator generator, SyntaxNode builderName)
            => generator.ReturnStatement(
                generator.InvocationExpression(
                    generator.MemberAccessExpression(builderName, generator.IdentifierName(ToStringName))));

        private static SyntaxNode CreatePrintMembersCall(SyntaxGenerator generator, SyntaxNode builderName)
            => generator.InvocationExpression(
                generator.IdentifierName(PrintMembersName),
                builderName);

        private static SyntaxNode CreateBasePrintMembersCall(SyntaxGenerator generator, SyntaxNode builderName)
            => generator.InvocationExpression(
                generator.MemberAccessExpression(
                    generator.BaseExpression(),
                    generator.IdentifierName(PrintMembersName)),
                builderName);

        /// <summary>
        /// In VB it's more idiomatic to write things like <c>Dim t = TryCast(obj, SomeType)</c>
        /// instead of <c>Dim t As SomeType = TryCast(obj, SomeType)</c>, so we just elide the type
        /// from the decl.  For C# we don't want to do this though.  We want to always include the
        /// type and let the simplifier decide if it should be <c>var</c> or not.
        /// </summary>
        private static SyntaxNode SimpleLocalDeclarationStatement(
            SyntaxGenerator generator, SyntaxGeneratorInternal generatorInternal, INamedTypeSymbol namedTypeSymbol,
            string name, SyntaxNode initializer)
        {
            return generatorInternal.RequiresLocalDeclarationType()
                ? generator.LocalDeclarationStatement(namedTypeSymbol, name, initializer)
                : generator.LocalDeclarationStatement(name, initializer);
        }

        private static SyntaxNode? CreateEnsureSufficientExecutionStackCall(SyntaxGenerator generator, Compilation compilation)
        {
            var runtimeHelpersType = compilation.GetTypeByMetadataName("System.Runtime.CompilerServices.RuntimeHelpers");
            var ensureMethod = runtimeHelpersType?.GetMembers(EnsureSufficientExecutionStackName)
                .OfType<IMethodSymbol>()
                .FirstOrDefault(m => m is { Parameters.Length: 0, IsStatic: true });

            if (runtimeHelpersType == null || ensureMethod == null)
                return null;

            return generator.ExpressionStatement(
                generator.InvocationExpression(
                    generator.MemberAccessExpression(
                        generator.TypeExpression(runtimeHelpersType),
                        generator.IdentifierName(EnsureSufficientExecutionStackName))));
        }

        private static SyntaxNode CreateAppendStringCall(SyntaxGenerator generator, SyntaxNode builderName, string value)
            => CreateAppendCall(generator, builderName, generator.LiteralExpression(value));

        private static SyntaxNode CreateAppendCharCall(SyntaxGenerator generator, SyntaxNode builderName, char value)
            => CreateAppendCall(generator, builderName, generator.LiteralExpression(value));

        private static SyntaxNode CreateAppendCall(SyntaxGenerator generator, SyntaxNode builderName, SyntaxNode value)
            => generator.ExpressionStatement(
                generator.InvocationExpression(
                    generator.MemberAccessExpression(builderName, AppendName),
                    value));
    }
}
