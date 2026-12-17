// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Threading.Tasks;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.RemoveUnnecessaryUnsafeModifier;
using Microsoft.CodeAnalysis.CSharp.Shared.Extensions;
using Microsoft.CodeAnalysis.CSharp.Test.Utilities;
using Microsoft.CodeAnalysis.Editor.UnitTests.CodeActions;
using Microsoft.CodeAnalysis.Shared.Extensions;
using Microsoft.CodeAnalysis.Test.Utilities;
using Microsoft.CodeAnalysis.Testing;
using Roslyn.Test.Utilities;
using Xunit;

namespace Microsoft.CodeAnalysis.Editor.CSharp.UnitTests.RemoveUnnecessaryUnsafeModifier;

using VerifyCS = CSharpCodeFixVerifier<
    CSharpRemoveUnnecessaryUnsafeModifierDiagnosticAnalyzer,
    CSharpRemoveUnnecessaryUnsafeModifierCodeFixProvider>;

[Trait(Traits.Feature, Traits.Features.CodeActionsRemoveUnnecessarySuppressions)]
[WorkItem("https://github.com/dotnet/roslyn/issues/48031")]
public sealed class RemoveUnnecessaryUnsafeModifierTests
{
    [Fact]
    public Task RemoveWhenNotNeeded_Method()
        => new VerifyCS.Test
        {
            TestCode = """
                class C
                {
                    [|unsafe|] void M()
                    {
                        int a = 0;
                        int b = a + 1;
                    }
                }
                """,
            FixedCode = """
                class C
                {
                    void M()
                    {
                        int a = 0;
                        int b = a + 1;
                    }
                }
                """,
        }.RunAsync(TestContext.Current.CancellationToken);

    [Fact]
    public Task RemoveWhenNotNeeded_LocalFunction()
        => new VerifyCS.Test
        {
            TestCode = """
                class C
                {
                    void Outer()
                    {
                        [|unsafe|] void M()
                        {
                            int a = 0;
                            int b = a + 1;
                        }
                    }
                }
                """,
            FixedCode = """
                class C
                {
                    void Outer()
                    {
                        void M()
                        {
                            int a = 0;
                            int b = a + 1;
                        }
                    }
                }
                """,
        }.RunAsync(TestContext.Current.CancellationToken);

    [Fact]
    public Task RemoveWhenNotNeeded_Type1()
        => new VerifyCS.Test
        {
            TestCode = """
                [|unsafe|] class C
                {
                }
                """,
            FixedCode = """
                class C
                {
                }
                """,
        }.RunAsync(TestContext.Current.CancellationToken);

    [Fact]
    public Task RemoveWhenNotNeeded_Type2()
        => new VerifyCS.Test
        {
            TestCode = """
                [|unsafe|] class C
                {
                    [|unsafe|] void M(int* i) { }
                }
                """,
            FixedCode = """
                class C
                {
                    unsafe void M(int* i) { }
                }
                """,
            BatchFixedCode = """
                unsafe class C
                {
                    void M(int* i) { }
                }
                """,
        }.RunAsync(TestContext.Current.CancellationToken);

    [Fact]
    public Task RemoveWhenNotNeeded_FixAll()
        => new VerifyCS.Test
        {
            TestCode = """
                [|unsafe|] class C
                {
                    [|unsafe|] void M() { }
                }
                """,
            FixedCode = """
                class C
                {
                    void M() { }
                }
                """,
            NumberOfFixAllIterations = 2,
        }.RunAsync(TestContext.Current.CancellationToken);

    [Fact, WorkItem("https://github.com/dotnet/roslyn/issues/84564")]
    public Task KeepWhenRequiredForExplicitLayoutField()
        => new VerifyCS.Test
        {
            TestCode = """
                using System.Runtime.InteropServices;

                [StructLayout(LayoutKind.Explicit)]
                struct S
                {
                    [FieldOffset(0)] public unsafe int F1;
                    [FieldOffset(4)] public unsafe int F2;
                }
                """,
            LanguageVersion = LanguageVersion.Preview,
            SolutionTransforms = { EnableUpdatedMemorySafetyRules },
        }.RunAsync(TestContext.Current.CancellationToken);

    [Fact, WorkItem("https://github.com/dotnet/roslyn/issues/84564")]
    public Task KeepWhenRequiredForExternMethod()
        => new VerifyCS.Test
        {
            TestCode = """
                class C
                {
                    public unsafe extern void M();
                }
                """,
            LanguageVersion = LanguageVersion.Preview,
            SolutionTransforms = { EnableUpdatedMemorySafetyRules },
        }.RunAsync(TestContext.Current.CancellationToken);

    [Theory, CombinatorialData]
    [WorkItem("https://github.com/dotnet/roslyn/issues/85732")]
    public async Task RemoveWhenNoSafetyCommentInV2(
        [CombinatorialValues(
            "public [|unsafe|] void M() { }",
            "public [|unsafe|] C() { }",
            "public [|unsafe|] int F;",
            "public [|unsafe|] int P => 0;",
            "public [|unsafe|] int this[int i] => 0;",
            "public [|unsafe|] event System.Action E { add { } remove { } }",
            "public static [|unsafe|] C operator +(C left, C right) => left;",
            "public static [|unsafe|] explicit operator int(C value) => 0;")] string member)
    {
        var testCode = $$"""
            class C
            {
                {{member}}
            }
            """;

        await new VerifyCS.Test
        {
            TestCode = testCode,
            FixedCode = testCode.Replace("[|unsafe|] ", ""),
            LanguageVersion = LanguageVersion.Preview,
            SolutionTransforms = { EnableUpdatedMemorySafetyRules },
        }.RunAsync(TestContext.Current.CancellationToken);
    }

    [Theory, CombinatorialData]
    [WorkItem("https://github.com/dotnet/roslyn/issues/86719")]
    public async Task MessageMentionsSafetyCommentInV2(bool v2)
    {
        var test = new VerifyCS.Test
        {
            TestCode = """
                class C
                {
                    unsafe void M() { }
                }
                """,
            FixedCode = """
                class C
                {
                    void M() { }
                }
                """,
            ExpectedDiagnostics =
            {
                new DiagnosticResult("IDE0380", DiagnosticSeverity.Hidden)
                    .WithSpan(3, 5, 3, 11)
                    .WithMessage(v2
                        ? AnalyzersResources.unsafe_modifier_is_unnecessary_add_safety_documentation_to_keep_it
                        : AnalyzersResources.unsafe_modifier_is_unnecessary)
                    .WithOptions(DiagnosticOptions.IgnoreAdditionalLocations),
            },
            LanguageVersion = LanguageVersion.Preview,
        };

        if (v2)
            test.SolutionTransforms.Add(EnableUpdatedMemorySafetyRules);

        await test.RunAsync(TestContext.Current.CancellationToken);
    }

    [Theory, CombinatorialData]
    [WorkItem("https://github.com/dotnet/roslyn/issues/85732")]
    public Task KeepWhenItHasSafetyCommentInV2(
        [CombinatorialValues(
            "public unsafe void M() { }",
            "public unsafe C() { }",
            "public unsafe int F;",
            "public unsafe int P => 0;",
            "public unsafe int this[int i] => 0;",
            "public unsafe event System.Action E { add { } remove { } }",
            "public static unsafe C operator +(C left, C right) => left;",
            "public static unsafe explicit operator int(C value) => 0;")] string member)
        => new VerifyCS.Test
        {
            TestCode = $$"""
                class C
                {
                    /// <safety>Calling this member requires unsafe code.</safety>
                    {{member}}
                }
                """,
            LanguageVersion = LanguageVersion.Preview,
            SolutionTransforms = { EnableUpdatedMemorySafetyRules },
        }.RunAsync(TestContext.Current.CancellationToken);

    [Fact, WorkItem("https://github.com/dotnet/roslyn/issues/85732")]
    public Task RemoveLocalFunctionWhenNoSafetyCommentInV2()
        => new VerifyCS.Test
        {
            TestCode = """
                static [|unsafe|] void Local() { }
                """,
            FixedCode = """
                static void Local() { }
                """,
            LanguageVersion = LanguageVersion.Preview,
            TestState = { OutputKind = OutputKind.ConsoleApplication },
            SolutionTransforms = { EnableUpdatedMemorySafetyRules },
        }.RunAsync(TestContext.Current.CancellationToken);

    [Fact, WorkItem("https://github.com/dotnet/roslyn/issues/85732")]
    public Task KeepLocalFunctionWhenItHasSafetyCommentInV2()
        => new VerifyCS.Test
        {
            TestCode = """
                /// <safety>Calling this function requires unsafe code.</safety>
                static unsafe void Local() { }
                """,
            LanguageVersion = LanguageVersion.Preview,
            TestState = { OutputKind = OutputKind.ConsoleApplication },
            SolutionTransforms = { EnableUpdatedMemorySafetyRules },
        }.RunAsync(TestContext.Current.CancellationToken);

    [Fact, WorkItem("https://github.com/dotnet/roslyn/issues/85732")]
    public Task KeepWhenItHasEmptySafetyElementInV2()
        => new VerifyCS.Test
        {
            TestCode = """
                class C
                {
                    /// <safety/>
                    public unsafe void M() { }
                }
                """,
            LanguageVersion = LanguageVersion.Preview,
            SolutionTransforms = { EnableUpdatedMemorySafetyRules },
        }.RunAsync(TestContext.Current.CancellationToken);

    [Fact, WorkItem("https://github.com/dotnet/roslyn/issues/85732")]
    public Task KeepWhenSafetyElementFollowsExistingDocumentationInV2()
        => new VerifyCS.Test
        {
            TestCode = """
                class C
                {
                    /// <summary>Does something.</summary>
                    /// <safety>Calling this member requires unsafe code.</safety>
                    public unsafe void M() { }
                }
                """,
            LanguageVersion = LanguageVersion.Preview,
            SolutionTransforms = { EnableUpdatedMemorySafetyRules },
        }.RunAsync(TestContext.Current.CancellationToken);

    [Fact, WorkItem("https://github.com/dotnet/roslyn/issues/85732")]
    public Task KeepWhenSafetyElementIsNestedInSummaryInV2()
        => new VerifyCS.Test
        {
            TestCode = """
                class C
                {
                    /// <summary>
                    /// <safety>Calling this member requires unsafe code.</safety>
                    /// </summary>
                    public unsafe void M() { }
                }
                """,
            LanguageVersion = LanguageVersion.Preview,
            SolutionTransforms = { EnableUpdatedMemorySafetyRules },
        }.RunAsync(TestContext.Current.CancellationToken);

    [Fact, WorkItem("https://github.com/dotnet/roslyn/issues/85732")]
    public Task KeepWhenMultilineSafetyElementHasLeadingAsterisksInV2()
        => new VerifyCS.Test
        {
            TestCode = """
                class C
                {
                    /**
                     * <summary>Does something.</summary>
                     * <safety>Calling this member requires unsafe code.</safety>
                     */
                    public unsafe void M() { }
                }
                """,
            LanguageVersion = LanguageVersion.Preview,
            SolutionTransforms = { EnableUpdatedMemorySafetyRules },
        }.RunAsync(TestContext.Current.CancellationToken);

    [Fact, WorkItem("https://github.com/dotnet/roslyn/issues/85732")]
    public Task KeepWhenMultilineSafetyElementHasNoLeadingAsterisksInV2()
        => new VerifyCS.Test
        {
            TestCode = """
                class C
                {
                    /**
                    <summary>Does something.</summary>
                    <safety>Calling this member requires unsafe code.</safety>
                    */
                    public unsafe void M() { }
                }
                """,
            LanguageVersion = LanguageVersion.Preview,
            SolutionTransforms = { EnableUpdatedMemorySafetyRules },
        }.RunAsync(TestContext.Current.CancellationToken);

    [Fact, WorkItem("https://github.com/dotnet/roslyn/issues/85732")]
    public Task SafetyCommentDoesNotChangeV1Behavior()
        => new VerifyCS.Test
        {
            TestCode = """
                class C
                {
                    /// <safety>Calling this member requires unsafe code.</safety>
                    public [|unsafe|] void M() { }
                }
                """,
            FixedCode = """
                class C
                {
                    /// <safety>Calling this member requires unsafe code.</safety>
                    public void M() { }
                }
                """,
        }.RunAsync(TestContext.Current.CancellationToken);

    [Fact, WorkItem("https://github.com/dotnet/roslyn/issues/85732")]
    public Task AddSafetyCommentInV2()
        => new VerifyCS.Test
        {
            TestCode = """
                class C
                {
                    public [|unsafe|] void M() { }
                }
                """,
            FixedCode = """
                class C
                {
                    /// <safety></safety>
                    public unsafe void M() { }
                }
                """,
            CodeActionIndex = 1,
            LanguageVersion = LanguageVersion.Preview,
            SolutionTransforms = { EnableUpdatedMemorySafetyRules },
        }.RunAsync(TestContext.Current.CancellationToken);

    [Fact, WorkItem("https://github.com/dotnet/roslyn/issues/85732")]
    public Task AddSafetyCommentInV2_AfterExistingDocumentationAndBeforeAttributes()
        => new VerifyCS.Test
        {
            TestCode = """
                class C
                {
                    /// <summary>Does something.</summary>
                    [System.Obsolete]
                    public [|unsafe|] void M() { }
                }
                """,
            FixedCode = """
                class C
                {
                    /// <summary>Does something.</summary>
                    /// <safety></safety>
                    [System.Obsolete]
                    public unsafe void M() { }
                }
                """,
            CodeActionIndex = 1,
            LanguageVersion = LanguageVersion.Preview,
            SolutionTransforms = { EnableUpdatedMemorySafetyRules },
        }.RunAsync(TestContext.Current.CancellationToken);

    [Fact, WorkItem("https://github.com/dotnet/roslyn/issues/85732")]
    public Task AddSafetyCommentToSingleLineBlockDocumentationInV2()
        => new VerifyCS.Test
        {
            TestCode = """
                class C
                {
                    /** */
                    public [|unsafe|] void M() { }
                }
                """,
            FixedCode = """
                class C
                {
                    /** <safety></safety> */
                    public unsafe void M() { }
                }
                """,
            CodeActionIndex = 1,
            LanguageVersion = LanguageVersion.Preview,
            SolutionTransforms = { EnableUpdatedMemorySafetyRules },
        }.RunAsync(TestContext.Current.CancellationToken);

    [Fact, WorkItem("https://github.com/dotnet/roslyn/issues/85732")]
    public Task AddSafetyCommentToMultilineDocumentationWithLeadingAsterisksInV2()
        => new VerifyCS.Test
        {
            TestCode = """
                class C
                {
                    /**
                     * <summary>Does something.</summary>
                     */
                    public [|unsafe|] void M() { }
                }
                """,
            FixedCode = """
                class C
                {
                    /**
                     * <summary>Does something.</summary>
                     * <safety></safety>
                     */
                    public unsafe void M() { }
                }
                """,
            CodeActionIndex = 1,
            LanguageVersion = LanguageVersion.Preview,
            SolutionTransforms = { EnableUpdatedMemorySafetyRules },
        }.RunAsync(TestContext.Current.CancellationToken);

    [Fact, WorkItem("https://github.com/dotnet/roslyn/issues/85732")]
    public Task AddSafetyCommentToMultilineDocumentationWithoutLeadingAsterisksInV2()
        => new VerifyCS.Test
        {
            TestCode = """
                class C
                {
                    /**
                    <summary>Does something.</summary>
                    */
                    public [|unsafe|] void M() { }
                }
                """,
            FixedCode = """
                class C
                {
                    /**
                    <summary>Does something.</summary>
                    <safety></safety>
                    */
                    public unsafe void M() { }
                }
                """,
            CodeActionIndex = 1,
            LanguageVersion = LanguageVersion.Preview,
            SolutionTransforms = { EnableUpdatedMemorySafetyRules },
        }.RunAsync(TestContext.Current.CancellationToken);

    [Fact, WorkItem("https://github.com/dotnet/roslyn/issues/85732")]
    public Task AddSafetyCommentInV2_FixAll()
        => new VerifyCS.Test
        {
            TestCode = """
                class C
                {
                    public [|unsafe|] void M() { }
                    public [|unsafe|] void N() { }
                }
                """,
            FixedCode = """
                class C
                {
                    /// <safety></safety>
                    public unsafe void M() { }
                    /// <safety></safety>
                    public unsafe void N() { }
                }
                """,
            BatchFixedCode = """
                class C
                {
                    /// <safety></safety>
                    public unsafe void M() { }
                    /// <safety></safety>
                    public unsafe void N() { }
                }
                """,
            CodeActionIndex = 1,
            LanguageVersion = LanguageVersion.Preview,
            SolutionTransforms = { EnableUpdatedMemorySafetyRules },
        }.RunAsync(TestContext.Current.CancellationToken);

    [Fact, WorkItem("https://github.com/dotnet/roslyn/issues/85732")]
    public Task RemoveUnsafeInV2_FixAll()
        => new VerifyCS.Test
        {
            TestCode = """
                class C
                {
                    public [|unsafe|] void M() { }
                    public [|unsafe|] void N() { }
                }
                """,
            FixedCode = """
                class C
                {
                    public void M() { }
                    public void N() { }
                }
                """,
            BatchFixedCode = """
                class C
                {
                    public void M() { }
                    public void N() { }
                }
                """,
            LanguageVersion = LanguageVersion.Preview,
            SolutionTransforms = { EnableUpdatedMemorySafetyRules },
        }.RunAsync(TestContext.Current.CancellationToken);

    [Theory, CombinatorialData]
    public Task RemoveWhenNotNeededDueToSafePointers(
        [CombinatorialValues(LanguageVersionExtensions.CSharpNext, LanguageVersion.Preview)] LanguageVersion languageVersion)
        => new VerifyCS.Test
        {
            TestCode = """
                class C
                {
                    public [|unsafe|] void M(int* p) { }
                }
                """,
            FixedCode = """
                class C
                {
                    public void M(int* p) { }
                }
                """,
            LanguageVersion = languageVersion,
        }.RunAsync(TestContext.Current.CancellationToken);

    [Fact]
    public Task KeepWhenNeeded_Method()
        => new VerifyCS.Test
        {
            TestCode = """
                class C
                {
                    unsafe void M(int* p)
                    {
                        int a = 0;
                        int b = a + 1;
                    }
                }
                """,
        }.RunAsync(TestContext.Current.CancellationToken);

    [Fact]
    public Task KeepWhenNeeded_LocalFunction()
        => new VerifyCS.Test
        {
            TestCode = """
                class C
                {
                    void Outer()
                    {
                        unsafe void M(int* p)
                        {
                            int a = 0;
                            int b = a + 1;
                        }
                    }
                }
                """,
        }.RunAsync(TestContext.Current.CancellationToken);

    [Fact]
    public Task KeepWhenNeeded_Type1()
        => new VerifyCS.Test
        {
            TestCode = """
                unsafe class C
                {
                    int* p;
                }
                """,
        }.RunAsync(TestContext.Current.CancellationToken);

    private static Solution EnableUpdatedMemorySafetyRules(Solution solution, ProjectId projectId)
    {
        var compilationOptions = (CSharpCompilationOptions)solution.GetRequiredProject(projectId).CompilationOptions!;
        return solution.WithProjectCompilationOptions(
                projectId, compilationOptions.WithMemorySafetyRulesVersion(MemorySafetyRulesVersion.Version2));
    }
}
