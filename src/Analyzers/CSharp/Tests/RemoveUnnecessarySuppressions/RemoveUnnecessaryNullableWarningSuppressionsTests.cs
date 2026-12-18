// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Threading.Tasks;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.RemoveUnnecessarySuppressions;
using Microsoft.CodeAnalysis.Editor.UnitTests.CodeActions;
using Microsoft.CodeAnalysis.Test.Utilities;
using Microsoft.CodeAnalysis.Testing;
using Roslyn.Test.Utilities;
using Xunit;

namespace Microsoft.CodeAnalysis.Editor.CSharp.UnitTests.RemoveUnnecessarySuppressions;

using VerifyCS = CSharpCodeFixVerifier<
    CSharpRemoveUnnecessaryNullableWarningSuppressionsDiagnosticAnalyzer,
    CSharpRemoveUnnecessaryNullableWarningSuppressionsCodeFixProvider>;

[Trait(Traits.Feature, Traits.Features.CodeActionsRemoveUnnecessarySuppressions)]
[WorkItem("https://github.com/dotnet/roslyn/issues/44176")]
public sealed class RemoveUnnecessaryNullableWarningSuppressionsTests
{
    [Fact]
    public Task KeepWhenNeeded1()
        => new VerifyCS.Test
        {
            TestCode = """
                #nullable enable

                class C
                {
                    void M(string? s)
                    {
                        var t = s!.ToString();
                    }
                }
                """,
        }.RunAsync(TestContext.Current.CancellationToken);

    [Fact]
    public Task KeepWhenNeeded2()
        => new VerifyCS.Test
        {
            TestCode = """
                #nullable enable

                class C
                {
                    void M()
                    {
                        object o = null!;
                    }
                }
                """,
        }.RunAsync(TestContext.Current.CancellationToken);

    [Fact]
    public Task RemoveWhenNotNeeded1()
        => new VerifyCS.Test
        {
            TestCode = """
                #nullable enable

                class C
                {
                    void M()
                    {
                        object o = ""[|!|];
                    }
                }
                """,
            FixedCode = """
                #nullable enable

                class C
                {
                    void M()
                    {
                        object o = "";
                    }
                }
                """,
        }.RunAsync(TestContext.Current.CancellationToken);

    [Fact]
    public Task RemoveWhenNotNeeded_FixAll()
        => new VerifyCS.Test
        {
            TestCode = """
                #nullable enable

                class C
                {
                    void M()
                    {
                        object o = ((""[|!|]) + "")[|!|];
                    }
                }
                """,
            FixedCode = """
                #nullable enable

                class C
                {
                    void M()
                    {
                        object o = (("") + "");
                    }
                }
                """,
        }.RunAsync(TestContext.Current.CancellationToken);

    [Fact]
    public Task TestWithDefaultAndTypeParameter()
        => new VerifyCS.Test
        {
            TestCode = """
                #nullable enable

                class C
                {
                    public TLanguageService GetService<TLanguageService>()
                    {
                        return default!;
                    }
                }
                """,
        }.RunAsync(TestContext.Current.CancellationToken);

    [Fact]
    public Task TestInAttribute()
        => new VerifyCS.Test
        {
            TestCode = """
                #nullable enable

                class XAttribute : System.Attribute
                {
                    public XAttribute(string? s) { }
                }

                [X(null[|!|])]
                class C
                {
                }
                """,
            FixedCode = """
                #nullable enable
            
                class XAttribute : System.Attribute
                {
                    public XAttribute(string? s) { }
                }
            
                [X(null)]
                class C
                {
                }
                """,
        }.RunAsync(TestContext.Current.CancellationToken);

    [Fact]
    public Task KeepWhenNeeded_FieldInitializer()
        => new VerifyCS.Test
        {
            TestCode = """
                #nullable enable

                class C
                {
                    string s = null!;
                }
                """,
        }.RunAsync(TestContext.Current.CancellationToken);

    [Fact]
    public Task KeepWhenNeeded_PropertyInitializer()
        => new VerifyCS.Test
        {
            TestCode = """
                #nullable enable

                class C
                {
                    public string S { get; } = null!;
                }
                """,
        }.RunAsync(TestContext.Current.CancellationToken);

    [Fact, WorkItem("https://github.com/dotnet/roslyn/issues/81843")]
    public Task KeepWhenNeeded_PropertyInitializer_Net9()
        => new VerifyCS.Test
        {
            TestCode = """
                #nullable enable

                class C
                {
                    public C() { }
                    public string S { get; set; } = null!;
                }
                """,
            LanguageVersion = LanguageVersion.CSharp14,
            ReferenceAssemblies = ReferenceAssemblies.Net.Net90,
        }.RunAsync(TestContext.Current.CancellationToken);
}
