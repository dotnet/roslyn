#!/usr/bin/env dotnet
// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#:property TargetFramework=net11.0
#:property PublishAot=false
#:property Nullable=enable
#:property TreatWarningsAsErrors=true
#:ref compile.cs

var tests = new (string Name, Func<Task> Run)[]
{
    ("Destination tokens stay read-only and fork-only publishing grants remain unchanged", () =>
    {
        var narrowed = DocsWorkflowCompiler.ApplyPolicy(CompiledWorkflow());
        Equal(true, narrowed.Contains("""
                  - name: Generate GitHub App token for checkout (0)
                    with:
                      permission-contents: read
                  - name: Mint docs destination token
                    with:
                      permission-contents: read
                      permission-pull-requests: write
                      repositories: docs
                  - name: Mint docs fork token
                    with:
                      permission-contents: write
            """.Replace("\r\n", "\n"), StringComparison.Ordinal));
        return Task.CompletedTask;
    }),
    ("Compilation rejects a runtime without the split-token fork fix", () =>
    {
        Throws(() => DocsWorkflowCompiler.ApplyPolicy(CompiledWorkflow().Replace(
            "github/gh-aw/actions/setup@0c390c499d31d380ad20b7c03a3b10b4d26f49bd",
            "github/gh-aw-actions/setup@77d9990c6365a3aec005be071518ac236abafce5",
            StringComparison.Ordinal)));
        return Task.CompletedTask;
    }),
    ("Compilation narrows source permissions and disables shared-token fallbacks", () =>
    {
        var narrowed = DocsWorkflowCompiler.ApplyPolicy(CompiledWorkflow());
        Equal(true, narrowed.Contains("""
              safe_outputs:
                permissions:
                  contents: read
                  pull-requests: read
            """.Replace("\r\n", "\n"), StringComparison.Ordinal));
        Equal(true, narrowed.Contains("""
              conclusion:
                permissions:
                  actions: read
                  id-token: write
            """.Replace("\r\n", "\n"), StringComparison.Ordinal));
        Equal(true, narrowed.Contains("github-token: ${{ github.token }}", StringComparison.Ordinal));
        Equal(false, narrowed.Contains("secrets.GH_AW_GITHUB_TOKEN", StringComparison.Ordinal));
        Equal(true, narrowed.Contains("permission-contents: write", StringComparison.Ordinal));
        Equal(true, narrowed.Contains("issues: write", StringComparison.Ordinal));
        Equal(narrowed, DocsWorkflowCompiler.ApplyPolicy(narrowed));
        return Task.CompletedTask;
    }),
    ("Compilation rejects unsupported compilers and unexpected source grants or YAML layout", () =>
    {
        var compiled = CompiledWorkflow();
        foreach (var changed in new[]
        {
            compiled.Replace("v1.4.8", "v0.92.0", StringComparison.Ordinal),
            compiled.Replace("permissions: {}", "permissions: write-all", StringComparison.Ordinal),
            compiled.Replace("jobs:", "jobs: {}", StringComparison.Ordinal),
            compiled.Replace("  agent:", "  unrecognized:", StringComparison.Ordinal),
            compiled.Replace("      contents: read", "      contents: write", StringComparison.Ordinal),
            compiled.Replace("      contents: read", "      deployments: read", StringComparison.Ordinal),
            compiled.Replace("      contents: read", "      contents: read\n      contents: read", StringComparison.Ordinal),
            compiled.Replace("    permissions:\n      contents: write", "    permissions: write-all", StringComparison.Ordinal),
            compiled.Replace("  safe_outputs:", "  conclusion:", StringComparison.Ordinal),
            compiled.Replace("Mint docs destination token", "Unrecognized docs token", StringComparison.Ordinal),
            compiled.Replace("repositories: docs,docs.Automation", "repositories: docs,docs.Automation,another", StringComparison.Ordinal),
            compiled.Replace("secrets.GH_AW_GITHUB_TOKEN || secrets.GITHUB_TOKEN", "secrets.GH_AW_GITHUB_TOKEN || secrets.OTHER", StringComparison.Ordinal),
            compiled[..compiled.IndexOf("  conclusion:", StringComparison.Ordinal)],
        })
            Throws(() => DocsWorkflowCompiler.ApplyPolicy(changed));
        return Task.CompletedTask;
    }),
    ("Checked-in shared workflow retains the source and destination permission policy", async () =>
    {
        var yaml = await File.ReadAllTextAsync(Path.Combine("..", "pr-docs-check.lock.yml"));
        Equal(yaml.Replace("\r\n", "\n"), DocsWorkflowCompiler.ApplyPolicy(yaml));
    }),
};

foreach (var (name, run) in tests)
{
    await run();
    Console.WriteLine($"PASS {name}");
}
Console.WriteLine($"{tests.Length} tests passed.");

static string CompiledWorkflow() => """
    # gh-aw-metadata: {"compiler_version":"v1.4.8"}
    permissions: {}
    jobs:
      agent:
        permissions:
          contents: read
        steps:
          - name: Setup pinned runtime
            uses: github/gh-aw/actions/setup@0c390c499d31d380ad20b7c03a3b10b4d26f49bd
          - uses: actions/github-script@pinned
            env:
              GH_TOKEN: ${{ secrets.GH_AW_GITHUB_TOKEN || github.token }}
            with:
              github-token: ${{ secrets.GH_AW_GITHUB_TOKEN || secrets.GITHUB_TOKEN }}
      notify_source_pr:
        permissions:
          contents: read
          issues: write
          pull-requests: write
      safe_outputs:
        permissions:
          contents: write # Inferred by gh-aw
          issues: write
          pull-requests: write
        steps:
          - name: Generate GitHub App token for checkout (0)
            with:
              permission-contents: read
              permission-issues: read
              permission-pull-requests: read
          - name: Mint docs destination token
            with:
              permission-contents: write
              permission-pull-requests: write
              repositories: docs,docs.Automation
          - name: Mint docs fork token
            with:
              permission-contents: write
      conclusion:
        permissions:
          actions: read
          id-token: write
          contents: write
          issues: write
          pull-requests: write
        steps: []

    """.Replace("\r\n", "\n");

static void Equal<T>(T expected, T actual)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
        throw new InvalidOperationException($"Expected {expected}; actual {actual}.");
}

static void Throws(Action action)
{
    try { action(); }
    catch (InvalidOperationException) { return; }
    throw new InvalidOperationException("Expected validation failure.");
}
