// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Razor.Test.Common;
using Microsoft.CodeAnalysis.Razor.Formatting;
using Microsoft.CodeAnalysis.Text;
using Microsoft.VisualStudio.Razor.LanguageClient.Cohost.Formatting;
using Xunit;
using Xunit.Abstractions;

namespace Microsoft.CodeAnalysis.Razor.DotNetFormat;

// With dotnet format there is no Html formatter, so script and style bodies are placed relative to their start tag.
// These cover the settings that make that placement harder than the default of four spaces and C# braces at the block level.
public class ScriptAndStyleBodyIndentationTest(ITestOutputHelper testOutput) : DocumentFormattingTestBase(testOutput)
{
    [Fact]
    [WorkItem("https://github.com/dotnet/roslyn/issues/86429")]
    public Task BodyFollowsStartTagThatIsIndentedByPartOfALevel()
        => AssertFormatsAsync(
            input: """
                  <script>
                      var x = 1;
                  </script>
                """.Replace("\r\n", "\n"),
            expected: """
                <script>
                    var x = 1;
                </script>
                """);

    [Fact]
    [WorkItem("https://github.com/dotnet/roslyn/issues/86429")]
    public Task BodyFollowsStartTagWhenSpacesBecomeTabs()
        => AssertFormatsAsync(
            input: "<div>\n    <script>\n        var x = 1;\n    </script>\n</div>",
            expected: "<div>\n\t<script>\n\t\tvar x = 1;\n\t</script>\n</div>",
            editorConfig: """
                [*.razor]
                indent_style = tab
                indent_size = 4
                tab_width = 4
                """);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [WorkItem("https://github.com/dotnet/roslyn/issues/86429")]
    public async Task BodyInIfIsStableWhenCSharpBracesAreIndented(bool indentBraces)
    {
        const string Input = """
            @if (true)
            {
                <script>
                    var x = 1;
                </script>
            }
            """;

        var editorConfig = $"""
            [*.razor]
            csharp_indent_braces = {(indentBraces ? "true" : "false")}
            """;

        var first = await FormatAsync(Input, editorConfig);
        var second = await FormatAsync(first, editorConfig);
        var third = await FormatAsync(second, editorConfig);

        // Whatever the formatter settles on, formatting its output again must not move the body.
        Assert.Equal(first, second);
        Assert.Equal(second, third);

        // And the body stays one level inside its tag, wherever the C# formatter puts the tag.
        var lines = first.Replace("\r\n", "\n").Split('\n');
        var tagIndentation = lines[Array.FindIndex(lines, static line => line.Contains("<script>", StringComparison.Ordinal))].IndexOf('<');
        var bodyIndentation = lines[Array.FindIndex(lines, static line => line.Contains("var x", StringComparison.Ordinal))].IndexOf('v');
        Assert.Equal(tagIndentation + 4, bodyIndentation);
    }

    private async Task AssertFormatsAsync(string input, string expected, string? editorConfig = null)
    {
        var first = await FormatAsync(input, editorConfig);
        Assert.Equal(expected.Replace("\r\n", "\n"), first.Replace("\r\n", "\n"));

        var second = await FormatAsync(first, editorConfig);
        Assert.Equal(first, second);
    }

    private async Task<string> FormatAsync(string text, string? editorConfig)
    {
        using var workspace = new AdhocWorkspace();
        var (project, documentId) = CreateProject(
            workspace,
            text,
            additionalFiles: editorConfig is null ? null : [(".editorconfig", "root = true\n" + editorConfig)]);

        var formatted = await RazorFormatter.TryFormatAsync(project, documentId, CancellationToken.None);
        Assert.NotNull(formatted);
        return formatted.ToString();
    }
}
