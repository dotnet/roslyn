#!/usr/bin/env dotnet
// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#:property TargetFramework=net11.0
#:property PublishAot=false
#:property Nullable=enable
#:property TreatWarningsAsErrors=true

using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

return await DocsWorkflowCompiler.RunAsync(args);

public static class DocsWorkflowCompiler
{
    private static readonly Dictionary<string, Dictionary<string, string>> s_permissions = new()
    {
        ["activation"] = new()
        {
            ["actions"] = "read",
            ["contents"] = "read",
            ["id-token"] = "write"
        },
        ["agent"] = new()
        {
            ["contents"] = "read",
            ["issues"] = "read",
            ["pull-requests"] = "read"
        },
        ["conclusion"] = new()
        {
            ["actions"] = "read",
            ["id-token"] = "write"
        },
        ["detection"] = new()
        {
            ["contents"] = "read"
        },
        ["notify_source_pr"] = new()
        {
            ["contents"] = "read",
            ["issues"] = "write",
            ["pull-requests"] = "write"
        },
        ["pre_activation"] = new() { },
        ["docs_context"] = new()
        {
            ["contents"] = "read",
            ["pull-requests"] = "read"
        },
        ["safe_outputs"] = new()
        {
            ["contents"] = "read",
            ["pull-requests"] = "read"
        },
    };

    public static async Task<int> RunAsync(string[] args)
    {
        if (args.Length > 1 || !File.Exists("compile.cs") || !File.Exists("global.json"))
            throw new ArgumentException("Run compile.cs [path-to-gh-aw] from .github/workflows/pr-docs-check.");

        var root = Path.GetFullPath(Path.Combine("..", "..", ".."));
        var lockPath = Path.Combine(root, ".github", "workflows", "pr-docs-check.lock.yml");
        var previous = File.Exists(lockPath) ? await File.ReadAllBytesAsync(lockPath) : null;
        var complete = false;
        try
        {
            var start = new ProcessStartInfo(args.Length == 0 ? "gh" : args[0]) { WorkingDirectory = root };
            if (args.Length == 0)
                start.ArgumentList.Add("aw");
            foreach (var argument in new[] { "compile", "pr-docs-check", "--no-check-update" })
                start.ArgumentList.Add(argument);
            using var compiler = Process.Start(start) ?? throw new InvalidOperationException("Could not start gh-aw.");
            await compiler.WaitForExitAsync();
            if (compiler.ExitCode != 0)
                return compiler.ExitCode;

            var compiled = await File.ReadAllTextAsync(lockPath);
            await File.WriteAllTextAsync(lockPath, ApplyPolicy(compiled), new UTF8Encoding(false));
            complete = true;
            Console.WriteLine("Compiled shared documentation workflow with restricted source-repository permissions.");
            return 0;
        }
        finally
        {
            if (!complete)
            {
                if (previous is not null)
                    await File.WriteAllBytesAsync(lockPath, previous);
                else if (File.Exists(lockPath))
                    File.Delete(lockPath);
            }
        }
    }

    public static string ApplyPolicy(string yaml)
    {
        yaml = yaml.Replace("\r\n", "\n");
        if (!Regex.IsMatch(yaml, @"\A# gh-aw-metadata: \{[^\n]*""compiler_version"":""v1\.4\.8"""))
            throw new InvalidOperationException("The shared documentation workflow requires gh-aw v1.4.8.");
        if (Regex.Matches(yaml, @"(?m)^permissions: \{\}$").Count != 1 ||
            Regex.Matches(yaml, @"(?m)^jobs:$").Count != 1)
            throw new InvalidOperationException("Expected compiler-generated YAML with default-deny permissions.");

        // Do not allow the compiler's optional shared PAT to bypass job-scoped GITHUB_TOKEN permissions.
        yaml = yaml.Replace("${{ secrets.GH_AW_GITHUB_TOKEN || secrets.GITHUB_TOKEN }}", "${{ github.token }}");
        yaml = yaml.Replace("${{ secrets.GH_AW_GITHUB_TOKEN || github.token }}", "${{ github.token }}");
        foreach (var secret in new[] { "GH_AW_GITHUB_TOKEN", "GH_AW_GITHUB_MCP_SERVER_TOKEN", "GH_AW_CI_TRIGGER_TOKEN" })
            yaml = yaml.Replace("${{ secrets." + secret + " }}", "${{ '' }}");
        if (Regex.IsMatch(yaml, @"secrets\.GH_AW_(?:GITHUB_TOKEN|GITHUB_MCP_SERVER_TOKEN|CI_TRIGGER_TOKEN)"))
            throw new InvalidOperationException("Unrecognized shared GitHub token reference.");

        var jobsStart = yaml.IndexOf("\njobs:\n", StringComparison.Ordinal) + "\njobs:\n".Length;
        var seen = new HashSet<string>();
        var jobs = Regex.Replace(yaml[jobsStart..],
            @"(?ms)^  (?<id>[A-Za-z_][A-Za-z0-9_-]*):\n(?<body>.*?)(?=^  [A-Za-z_][A-Za-z0-9_-]*:\n|\z)", job =>
            {
                var id = job.Groups["id"].Value;
                if (!s_permissions.TryGetValue(id, out var allowed) || !seen.Add(id))
                    throw new InvalidOperationException($"Unexpected or duplicate generated job: {id}.");

                var body = job.Groups["body"].Value;
                // gh-aw derives checkout App scopes from source permissions, but checkout only reads docs contents.
                body = Regex.Replace(body,
                    @"(?ms)^      - name: Generate GitHub App token for checkout \(0\)\n.*?(?=^      - |\z)",
                    checkout => Regex.Replace(checkout.Value, @"(?m)^          permission-(issues|pull-requests): read\n", ""));
                var blocks = Regex.Matches(body, @"(?m)^    permissions:(?<inline>[^\n]*)\n(?<entries>(?:      [^\n]*\n)*)");
                if (blocks.Count == 0 && allowed.Count == 0)
                    return job.Value;
                if (blocks.Count != 1 || blocks[0].Groups["inline"].Value.Length != 0)
                    throw new InvalidOperationException($"Unexpected permission block in {id}.");

                var block = blocks[0];
                var scopes = new HashSet<string>();
                foreach (var line in block.Groups["entries"].Value.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    var grant = Regex.Match(line, @"^      (?<scope>[a-z-]+): (?<level>read|write|none)(?: #[^\n]*)?$");
                    var scope = grant.Groups["scope"].Value;
                    var level = grant.Groups["level"].Value;
                    if (!grant.Success || !scopes.Add(scope))
                        throw new InvalidOperationException($"Unrecognized or duplicate permission in {id}: {line}.");

                    // gh-aw infers native publishing grants for these two jobs even with separate App tokens.
                    if ((id is "safe_outputs" or "conclusion") && (scope is "contents" or "issues" or "pull-requests"))
                        continue;
                    if (!allowed.TryGetValue(scope, out var limit) || (level == "write" && limit != "write"))
                        throw new InvalidOperationException($"Unexpected permission in {id}: {scope}: {level}.");
                }

                if (id is not ("safe_outputs" or "conclusion"))
                    return $"  {id}:\n{body}";

                var replacement = "    permissions:\n" +
                    string.Concat(allowed.Select(grant => $"      {grant.Key}: {grant.Value}\n"));
                return $"  {id}:\n{body[..block.Index]}{replacement}{body[(block.Index + block.Length)..]}";
            });
        if (!seen.Contains("safe_outputs") || !seen.Contains("conclusion"))
            throw new InvalidOperationException("Missing generated publishing or conclusion job.");
        return yaml[..jobsStart] + jobs;
    }
}
