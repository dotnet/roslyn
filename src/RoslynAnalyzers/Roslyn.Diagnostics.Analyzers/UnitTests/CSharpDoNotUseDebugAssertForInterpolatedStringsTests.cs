// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Threading.Tasks;
using Microsoft.CodeAnalysis.Testing;
using Test.Utilities;
using Xunit;
using VerifyCS = Test.Utilities.CSharpCodeFixVerifier<
    Roslyn.Diagnostics.CSharp.Analyzers.CSharpDoNotUseDebugAssertForInterpolatedStrings,
    Roslyn.Diagnostics.CSharp.Analyzers.CSharpDoNotUseDebugAssertForInterpolatedStringsFixer>;

namespace Roslyn.Diagnostics.Analyzers.UnitTests
{
    public class CSharpDoNotUseInterpolatedStringsForDebugAssertTests
    {
        private const string RoslynDebug =
            """
            namespace Roslyn.Utilities
            {
                public static class RoslynDebug
                {
                    public static void Assert(bool condition, string message) { }
                }
            }
            """;

        [Theory]
        [InlineData("""
            $"{0}"
            """)]
        [InlineData("""
            $@"{0}"
            """)]
        [InlineData("""
            @$"{0}"
            """)]
        [InlineData(""""
            $"""{0}"""
            """")]
        public Task InterpolatedString(string @string)
            => new VerifyCS.Test
            {
                ReferenceAssemblies = ReferenceAssemblies.NetFramework.Net472.Default,
                TestCode = $$"""
                using System.Diagnostics;

                class C
                {
                    void M()
                    {
                        [|Debug.Assert(false, {{@string}})|];
                    }
                }

                {{RoslynDebug}}
                """,
                FixedCode = $$"""
                using System.Diagnostics;
                using Roslyn.Utilities;

                class C
                {
                    void M()
                    {
                        RoslynDebug.Assert(false, {{@string}});
                    }
                }

                {{RoslynDebug}}
                """,
                LanguageVersion = Microsoft.CodeAnalysis.CSharp.LanguageVersion.CSharp12,
            }.RunAsync(TestContext.Current.CancellationToken);

        [Fact]
        public Task NoCrashOnUsingStaticedAssert()
            => new VerifyCS.Test
            {
                ReferenceAssemblies = ReferenceAssemblies.NetFramework.Net472.Default,
                TestCode = $$"""
                using static System.Diagnostics.Debug;

                class C
                {
                    void M()
                    {
                        [|Assert(false, $"{0}")|];
                    }
                }

                {{RoslynDebug}}
                """,
                LanguageVersion = Microsoft.CodeAnalysis.CSharp.LanguageVersion.CSharp12,
            }.RunAsync(TestContext.Current.CancellationToken);

        [Fact]
        public Task NoAssertForInterpolatedStringHandler()
            => new VerifyCS.Test
            {
                ReferenceAssemblies = ReferenceAssemblies.Net.Net100,
                TestCode = $$"""
                using System.Diagnostics;

                class C
                {
                    void M()
                    {
                        Debug.Assert(false, $"{0}");
                    }
                }

                {{RoslynDebug}}
                """,
                LanguageVersion = Microsoft.CodeAnalysis.CSharp.LanguageVersion.CSharp12,
            }.RunAsync(TestContext.Current.CancellationToken);

        [Theory]
        [InlineData("""
            $"{"0"}"
            """)]
        [InlineData("""
            $@"{"0"}"
            """)]
        [InlineData("""
            @$"{"0"}"
            """)]
        [InlineData(""""
            $"""{"0"}"""
            """")]
        public Task NoAssertForConstantString(string @string)
            => new VerifyCS.Test
            {
                TestCode = $$"""
                using System.Diagnostics;

                class C
                {
                    void M()
                    {
                        Debug.Assert(false, {{@string}});
                    }
                }

                {{RoslynDebug}}
                """,
                LanguageVersion = Microsoft.CodeAnalysis.CSharp.LanguageVersion.CSharp12,
            }.RunAsync(TestContext.Current.CancellationToken);
    }
}
