// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Testing;
using Microsoft.CodeAnalysis.Testing;
using Xunit;
using Verify = Microsoft.CodeAnalysis.CSharp.Testing.CSharpAnalyzerVerifier<Sample.Analyzers.SyntaxTreeAnalyzer, Microsoft.CodeAnalysis.Testing.DefaultVerifier>;

namespace Sample.Analyzers.Test
{
    public class SyntaxTreeAnalyzerUnitTests
    {
        [Fact]
        public async Task SyntaxTreeAnalyzerTest()
        {
            string test = @"
class C
{
    public void M()
    {
    }
}";
            DiagnosticResult expected = Verify.Diagnostic().WithArguments("Test0.cs");

            await new CSharpAnalyzerTest<SyntaxTreeAnalyzer, DefaultVerifier>
            {
                TestCode = test,
                SolutionTransforms =
                {
                    (solution, projectId) =>
                    {
                        CSharpParseOptions parseOptions = CSharpParseOptions.Default.WithDocumentationMode(DocumentationMode.Diagnose);
                        return solution.WithProjectParseOptions(projectId, parseOptions);
                    },
                }
            }.RunAsync(TestContext.Current.CancellationToken);

            await new CSharpAnalyzerTest<SyntaxTreeAnalyzer, DefaultVerifier>
            {
                TestCode = test,
                ExpectedDiagnostics = { expected },
                SolutionTransforms =
                {
                    (solution, projectId) =>
                    {
                        CSharpParseOptions parseOptions = CSharpParseOptions.Default.WithDocumentationMode(DocumentationMode.None);
                        return solution.WithProjectParseOptions(projectId, parseOptions);
                    },
                }
            }.RunAsync(TestContext.Current.CancellationToken);

            await new CSharpAnalyzerTest<SyntaxTreeAnalyzer, DefaultVerifier>
            {
                TestCode = test,
                ExpectedDiagnostics = { expected },
                SolutionTransforms =
                {
                    (solution, projectId) =>
                    {
                        CSharpParseOptions parseOptions = CSharpParseOptions.Default.WithDocumentationMode(DocumentationMode.Parse);
                        return solution.WithProjectParseOptions(projectId, parseOptions);
                    },
                }
            }.RunAsync(TestContext.Current.CancellationToken);
        }
    }
}
