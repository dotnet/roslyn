// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis.CodeGeneration;
using Microsoft.CodeAnalysis.Collections;
using Microsoft.CodeAnalysis.Editing;
using Microsoft.CodeAnalysis.Shared.Extensions;
using Microsoft.CodeAnalysis.Simplification;
using Roslyn.Utilities;

namespace Microsoft.CodeAnalysis.GenerateToStringFromMembers;

/// <summary>
/// Generates the <c>ToString</c> and <c>PrintMembers</c> members offered by
/// <see cref="GenerateToStringFromMembersCodeRefactoringProvider"/>. Everything here
/// is built through <see cref="SyntaxGenerator"/> so the same code works for both
/// C# and Visual Basic.
/// </summary>
internal static class SyntaxGeneratorExtensions
{
    private const string ToStringName = nameof(object.ToString);
    private const string PrintMembersName = WellKnownMemberNames.PrintMembersMethodName;
    private const string BuilderName = "builder";
    private const string AppendName = "Append";
    private const string EnsureSufficientExecutionStackName = "EnsureSufficientExecutionStack";

    /// <summary>
    /// Generates the <c>ToString</c> override the compiler synthesizes for records,
    /// which delegates the member printing to <c>PrintMembers</c>. For example, for
    /// <c>record Program(int a)</c>:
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
    /// </summary>
    public static IMethodSymbol CreateRecordToStringMethod(
        this SyntaxGenerator factory,
        SyntaxGeneratorInternal generatorInternal,
        Compilation compilation,
        INamedTypeSymbol containingType,
        bool isReadOnly)
    {
        var statements = CreateRecordToStringMethodStatements(factory, generatorInternal, compilation, containingType);

        return CodeGenerationSymbolFactory.CreateMethodSymbol(
            attributes: default,
            accessibility: Accessibility.Public,
            modifiers: DeclarationModifiers.Override.WithIsReadOnly(isReadOnly),
            returnType: compilation.GetSpecialType(SpecialType.System_String),
            refKind: RefKind.None,
            explicitInterfaceImplementations: default,
            name: ToStringName,
            typeParameters: default,
            parameters: default,
            statements: statements);
    }

    private static ImmutableArray<SyntaxNode> CreateRecordToStringMethodStatements(
        SyntaxGenerator factory,
        SyntaxGeneratorInternal generatorInternal,
        Compilation compilation,
        INamedTypeSymbol containingType)
    {
        using var statements = TemporaryArray<SyntaxNode>.Empty;

        var builderName = factory.IdentifierName(BuilderName);

        statements.Add(CreateBuilderDeclarationStatement(factory, generatorInternal, compilation));

        // builder.Append(nameof(Program));
        statements.Add(CreateAppendCall(factory, builderName,
            factory.NameOfExpression(factory.IdentifierName(containingType.Name))));

        // builder.Append(" { ");
        statements.Add(CreateAppendStringCall(factory, builderName, " { "));

        // if (PrintMembers(builder)) builder.Append(' ');
        statements.Add(factory.IfStatement(
            CreatePrintMembersCall(factory, builderName),
            [CreateAppendCharCall(factory, builderName, ' ')]));

        // builder.Append('}');
        statements.Add(CreateAppendCharCall(factory, builderName, '}'));

        statements.Add(CreateReturnBuilderToStringStatement(factory, builderName));

        return statements.ToImmutableAndClear();
    }

    /// <summary>
    /// Generates a <c>ToString</c> override that prints the supplied members directly
    /// in its own body, without delegating to <c>PrintMembers</c>. This is what
    /// non-record types get, and what records get when the user only asks for
    /// <c>ToString</c>. For example, for <c>class Program { int a; }</c>:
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
    public static IMethodSymbol CreateInlinedMembersToStringMethod(
        this SyntaxGenerator factory,
        SyntaxGeneratorInternal generatorInternal,
        Compilation compilation,
        INamedTypeSymbol containingType,
        ImmutableArray<ISymbol> members,
        bool isReadOnly)
    {
        var statements = CreateInlinedMembersToStringMethodStatements(
            factory, generatorInternal, compilation, containingType, members);

        return CodeGenerationSymbolFactory.CreateMethodSymbol(
            attributes: default,
            accessibility: Accessibility.Public,
            modifiers: DeclarationModifiers.Override.WithIsReadOnly(isReadOnly),
            returnType: compilation.GetSpecialType(SpecialType.System_String),
            refKind: RefKind.None,
            explicitInterfaceImplementations: default,
            name: ToStringName,
            typeParameters: default,
            parameters: default,
            statements: statements);
    }

    private static ImmutableArray<SyntaxNode> CreateInlinedMembersToStringMethodStatements(
        SyntaxGenerator factory,
        SyntaxGeneratorInternal generatorInternal,
        Compilation compilation,
        INamedTypeSymbol containingType,
        ImmutableArray<ISymbol> members)
    {
        using var statements = TemporaryArray<SyntaxNode>.Empty;

        var builderName = factory.IdentifierName(BuilderName);

        statements.Add(CreateBuilderDeclarationStatement(factory, generatorInternal, compilation));

        // builder.Append(nameof(Program));
        statements.Add(CreateAppendCall(factory, builderName,
            factory.NameOfExpression(factory.IdentifierName(containingType.Name))));

        // builder.Append(" { ");
        statements.Add(CreateAppendStringCall(factory, builderName, " { "));

        statements.AddRange(CreateAppendMembersStatements(factory, compilation, builderName, members));

        // Records print a space before the closing brace, matching the synthesized
        // output (for example, "Program { a = 1 }").
        if (containingType.IsRecord)
        {
            statements.Add(CreateAppendStringCall(factory, builderName, " }"));
        }
        else
        {
            statements.Add(CreateAppendCharCall(factory, builderName, '}'));
        }

        statements.Add(CreateReturnBuilderToStringStatement(factory, builderName));

        return statements.ToImmutableAndClear();
    }

    /// <summary>
    /// Generates a <c>bool PrintMembers(StringBuilder builder)</c> method matching the
    /// one the compiler synthesizes for records: it prints the supplied members in the
    /// form <c>"&lt;name&gt; = &lt;value&gt;"</c>, separated by <c>", "</c>, delegating to
    /// the base record's <c>PrintMembers</c> first when the record derives from another
    /// record, and returns <see langword="true"/> if any member was printed.
    /// </summary>
    public static IMethodSymbol CreatePrintMembersMethod(
        this SyntaxGenerator factory,
        Compilation compilation,
        INamedTypeSymbol containingType,
        ImmutableArray<ISymbol> members,
        bool isReadOnly)
    {
        var stringBuilderType = GetStringBuilderType(compilation);

        var statements = CreatePrintMembersMethodStatements(
            factory, compilation, containingType, members);

        GetPrintMembersModifiers(containingType, out var accessibility, out var modifiers);

        return CodeGenerationSymbolFactory.CreateMethodSymbol(
            attributes: default,
            accessibility: accessibility,
            modifiers: modifiers.WithIsReadOnly(isReadOnly),
            returnType: compilation.GetSpecialType(SpecialType.System_Boolean),
            refKind: RefKind.None,
            explicitInterfaceImplementations: default,
            name: PrintMembersName,
            typeParameters: default,
            parameters: [CodeGenerationSymbolFactory.CreateParameterSymbol(stringBuilderType, BuilderName)],
            statements: statements);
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

    private static ImmutableArray<SyntaxNode> CreatePrintMembersMethodStatements(
        SyntaxGenerator factory,
        Compilation compilation,
        INamedTypeSymbol containingType,
        ImmutableArray<ISymbol> members)
    {
        using var statements = TemporaryArray<SyntaxNode>.Empty;

        var builderName = factory.IdentifierName(BuilderName);
        var hasBaseRecord = !containingType.IsValueType &&
            containingType.BaseType is { } baseType && baseType.SpecialType != SpecialType.System_Object;

        if (hasBaseRecord)
        {
            var baseCall = CreateBasePrintMembersCall(factory, builderName);

            if (members.Length == 0)
            {
                // return base.PrintMembers(builder);
                statements.Add(factory.ReturnStatement(baseCall));
                return statements.ToImmutableAndClear();
            }

            // if (base.PrintMembers(builder)) builder.Append(", ");
            statements.Add(factory.IfStatement(
                baseCall,
                [CreateAppendStringCall(factory, builderName, ", ")]));
        }
        else if (members.Length == 0)
        {
            // return false;
            statements.Add(factory.ReturnStatement(factory.FalseLiteralExpression()));
            return statements.ToImmutableAndClear();
        }
        else if (!containingType.IsValueType)
        {
            // The compiler emits this guard in the synthesized PrintMembers of a record
            // whose base type is object, to fail fast with an insufficient execution
            // stack exception instead of overflowing the stack on recursive ToString
            // calls. It is only available on frameworks that define the method, so it
            // is omitted when the method cannot be found.
            var ensureStackCall = CreateEnsureSufficientExecutionStackCall(factory, compilation);
            if (ensureStackCall != null)
                statements.Add(ensureStackCall);
        }

        statements.AddRange(CreateAppendMembersStatements(factory, compilation, builderName, members));

        statements.Add(factory.ReturnStatement(factory.TrueLiteralExpression()));

        return statements.ToImmutableAndClear();
    }

    /// <summary>
    /// The statements that print each member in the form
    /// <c>"&lt;name&gt; = &lt;value&gt;"</c>, separated by <c>", "</c>.
    /// </summary>
    private static ImmutableArray<SyntaxNode> CreateAppendMembersStatements(
        SyntaxGenerator factory,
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
                statements.Add(CreateAppendStringCall(factory, builderName, ", "));
            }

            // builder.Append(nameof(a));
            // builder.Append(" = ");
            statements.Add(CreateAppendCall(factory, builderName,
                factory.NameOfExpression(factory.IdentifierName(member.Name))));
            statements.Add(CreateAppendStringCall(factory, builderName, " = "));

            statements.Add(CreateAppendCall(factory, builderName,
                CreateMemberValueExpression(factory, compilation, member)));
        }

        return statements.ToImmutableAndClear();
    }

    private static SyntaxNode CreateMemberValueExpression(
        SyntaxGenerator factory, Compilation compilation, ISymbol member)
    {
        var memberAccess = factory.MemberAccessExpression(
                factory.ThisExpression(), factory.IdentifierName(member.Name))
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
            return factory.InvocationExpression(
                factory.MemberAccessExpression(memberAccess, factory.IdentifierName(ToStringName)));
        }

        return factory.CastExpression(compilation.GetSpecialType(SpecialType.System_Object), memberAccess);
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
        SyntaxGenerator factory, SyntaxGeneratorInternal generatorInternal, Compilation compilation)
    {
        var stringBuilderType = GetStringBuilderType(compilation);

        // StringBuilder builder = new StringBuilder();
        //
        // Annotated for simplification so the user's var / target-typed-new
        // preferences are applied to the generated declaration.
        return SimpleLocalDeclarationStatement(
                factory, generatorInternal, stringBuilderType, BuilderName,
                factory.ObjectCreationExpression(stringBuilderType))
            .WithAdditionalAnnotations(Simplifier.Annotation);
    }

    private static SyntaxNode CreateReturnBuilderToStringStatement(SyntaxGenerator factory, SyntaxNode builderName)
        => factory.ReturnStatement(
            factory.InvocationExpression(
                factory.MemberAccessExpression(builderName, factory.IdentifierName(ToStringName))));

    private static SyntaxNode CreatePrintMembersCall(SyntaxGenerator factory, SyntaxNode builderName)
        => factory.InvocationExpression(
            factory.IdentifierName(PrintMembersName),
            builderName);

    private static SyntaxNode CreateBasePrintMembersCall(SyntaxGenerator factory, SyntaxNode builderName)
        => factory.InvocationExpression(
            factory.MemberAccessExpression(
                factory.BaseExpression(),
                factory.IdentifierName(PrintMembersName)),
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

    private static SyntaxNode? CreateEnsureSufficientExecutionStackCall(SyntaxGenerator factory, Compilation compilation)
    {
        var runtimeHelpersType = compilation.GetTypeByMetadataName("System.Runtime.CompilerServices.RuntimeHelpers");
        var ensureMethod = runtimeHelpersType?.GetMembers(EnsureSufficientExecutionStackName)
            .OfType<IMethodSymbol>()
            .FirstOrDefault(m => m is { Parameters.Length: 0, IsStatic: true });

        if (runtimeHelpersType == null || ensureMethod == null)
            return null;

        return factory.ExpressionStatement(
            factory.InvocationExpression(
                factory.MemberAccessExpression(
                    factory.TypeExpression(runtimeHelpersType),
                    factory.IdentifierName(EnsureSufficientExecutionStackName))));
    }

    private static SyntaxNode CreateAppendStringCall(SyntaxGenerator factory, SyntaxNode builderName, string value)
        => CreateAppendCall(factory, builderName, factory.LiteralExpression(value));

    private static SyntaxNode CreateAppendCharCall(SyntaxGenerator factory, SyntaxNode builderName, char value)
        => CreateAppendCall(factory, builderName, factory.LiteralExpression(value));

    private static SyntaxNode CreateAppendCall(SyntaxGenerator factory, SyntaxNode builderName, SyntaxNode value)
        => factory.ExpressionStatement(
            factory.InvocationExpression(
                factory.MemberAccessExpression(builderName, AppendName),
                value));
}
