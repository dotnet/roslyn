#!/usr/bin/env dotnet
// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#:property TargetFramework=net11.0
#:property PublishAot=false
#:property Nullable=enable
#:property TreatWarningsAsErrors=true
#:ref check.cs
#:ref compile.cs

using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

var source = new SourceContext("example/roslyn", 42, "https://github.com/example/roslyn/pull/42",
    "abc", "A feature", null, "example/docs", "automation/docs", "docs/roslyn-pr-42", null, []);
const string createdUrl = "https://github.com/example/docs/pull/7";
var sourcePr = JsonNode.Parse("""
    {
      "number": 42, "merged": true, "merge_commit_sha": "abc", "changed_files": 1,
      "title": "A feature", "html_url": "https://github.com/example/roslyn/pull/42",
      "base": { "ref": "main", "repo": { "full_name": "example/roslyn" } },
      "user": { "login": "author", "type": "User" }, "assignees": [], "labels": []
    }
    """)!;
var docsPr = JsonNode.Parse("""
    {
      "number": 7, "html_url": "https://github.com/example/docs/pull/7", "state": "open", "draft": false,
      "user": { "login": "docs-bot[bot]", "type": "Bot" },
      "base": { "ref": "main", "repo": { "full_name": "example/docs" } },
      "head": { "ref": "docs/roslyn-pr-42", "repo": { "full_name": "automation/docs" } }
    }
    """)!;
var count = 0;
var tests = new (string Name, Func<Task> Run)[]
{
    ("CLI help describes every command without requiring credentials", async () =>
    {
        var commands = new[] { "prepare", "validate-intent", "validate-outcome", "publish" };
        var help = await InvokeCommandAsync(["--help"]);
        Equal(0, help.ExitCode);
        Equal("", help.Error);
        foreach (var command in commands)
        {
            Equal(true, help.Output.Contains(command, StringComparison.Ordinal));
            Equal(0, (await InvokeCommandAsync([command, "--help"])).ExitCode);
        }
    }),
    ("CLI rejects missing, unknown, and extra arguments", async () =>
    {
        foreach (var arguments in new string[][] { [], ["unknown"], ["Prepare"], ["prepare", "extra"], ["publish", "--unknown"] })
        {
            var result = await InvokeCommandAsync(arguments);
            Equal(true, result.ExitCode != 0);
            Equal(true, !string.IsNullOrWhiteSpace(result.Error));
        }
    }),
    ("CLI preserves required environment inputs and staged publication", async () =>
    {
        var previousToken = Environment.GetEnvironmentVariable("GH_TOKEN");
        var previousStaged = Environment.GetEnvironmentVariable("GH_AW_SAFE_OUTPUTS_STAGED");
        try
        {
            Environment.SetEnvironmentVariable("GH_TOKEN", null);
            Environment.SetEnvironmentVariable("GH_AW_SAFE_OUTPUTS_STAGED", null);
            foreach (var command in new[] { "prepare", "validate-intent", "validate-outcome", "publish" })
                await ThrowsAsync(() => DocsCheck.RunAsync([command]), "Missing GH_TOKEN.");

            Environment.SetEnvironmentVariable("GH_AW_SAFE_OUTPUTS_STAGED", "true");
            var result = await InvokeCommandAsync(["publish"]);
            Equal(0, result.ExitCode);
            Equal("Staged run: no notifications or metadata changes will be published.", result.Output.Trim());
            Equal("", result.Error);
        }
        finally
        {
            Environment.SetEnvironmentVariable("GH_TOKEN", previousToken);
            Environment.SetEnvironmentVariable("GH_AW_SAFE_OUTPUTS_STAGED", previousStaged);
        }
    }),
    ("Only the exact merged PR on main is accepted", () =>
    {
        DocsCheck.ValidateSource(sourcePr, source.SourceRepo, 42);
        foreach (var branch in new[] { "release/dev17.14", "Main" })
        {
            var changed = sourcePr.DeepClone();
            changed["base"]!["ref"] = branch;
            Throws(() => DocsCheck.ValidateSource(changed, source.SourceRepo, 42));
        }
        var unmerged = sourcePr.DeepClone();
        unmerged["merged"] = false;
        Throws(() => DocsCheck.ValidateSource(unmerged, source.SourceRepo, 42));
        Throws(() => DocsCheck.ValidateSource(sourcePr, source.SourceRepo, 43));
        Throws(() => DocsCheck.ValidateSource(sourcePr, "other/roslyn", 42));
        return Task.CompletedTask;
    }),
    ("Signals cover removed and renamed APIs, syntax, diagnostics, options, and strings", () =>
    {
        var signals = DocsCheck.SignalsFor(sourcePr,
        [
            new("src/Workspaces/Core/Portable/PublicAPI.Unshipped.txt"),
            new("archive/api.txt", "src/Features/Core/PublicAPI.Shipped.txt"),
            new("src/Compilers/CSharp/Portable/Syntax/Syntax.xml"),
            new("src/Compilers/CSharp/Portable/Errors/ErrorCode.cs"),
            new("src/Compilers/CSharp/Portable/CommandLine/CSharpCommandLineParser.cs"),
            new("src/Workspaces/SharedUtilitiesAndExtensions/Compiler/CSharp/CodeStyle/CSharpCodeStyleOptions.cs"),
            new("src/Compilers/VisualBasic/Portable/VBResources.resx"),
        ]);
        Equal(2, signals["public_api"].Count);
        foreach (var name in new[] { "language_syntax_or_semantics", "diagnostics", "compiler_options",
            "configuration_options", "user_facing_strings", "missing_source_patch" })
            Equal(true, signals[name].Count > 0);
        return Task.CompletedTask;
    }),
    ("Tests and build files do not force docs; explicit labels do", () =>
    {
        Equal(0, DocsCheck.SignalsFor(sourcePr,
        [
            new("src/Compilers/CSharp/Test/Syntax/Syntax.xml"),
            new("src/Workspaces/CoreTest/PublicAPI.Unshipped.txt"),
            new("eng/targets/OptionsStorage.cs"),
        ]).Count);
        var labeled = sourcePr.DeepClone();
        labeled["labels"] = JsonNode.Parse("""[{"name":"Breaking change"}]""");
        Equal(true, DocsCheck.SignalsFor(labeled, []).ContainsKey("explicit_documentation_label"));
        return Task.CompletedTask;
    }),
    ("Outcomes bind notification, repository, branch, and remote creation", () =>
    {
        Equal("drafted", DocsCheck.ValidateOutcome(Output("drafted"), source, createdUrl).Result);
        Equal("draft_failed", DocsCheck.ValidateOutcome(Output("drafted"), source).Result);
        Equal("drafted", DocsCheck.ValidateOutcome(Output("drafted"), source, pending: true).Result);
        Equal("skipped", DocsCheck.ValidateOutcome(Output("skipped"), source).Result);
        Equal("draft_failed", DocsCheck.ValidateOutcome(Output("draft_failed"), source).Result);
        foreach (var url in new[] { "https://github.com/other/docs/pull/7", $"{createdUrl}/files" })
            Equal("draft_failed", DocsCheck.ValidateOutcome(Output("drafted"), source, url).Result);
        Throws(() => DocsCheck.ValidateOutcome(JsonNode.Parse("""{"items":[]}""")!, source));
        var duplicate = Output("skipped");
        duplicate["items"]!.AsArray().Add(duplicate["items"]![0]!.DeepClone());
        Throws(() => DocsCheck.ValidateOutcome(duplicate, source));
        var wrongSource = Output("skipped");
        wrongSource["items"]![0]!["source_pr_number"] = 43;
        Throws(() => DocsCheck.ValidateOutcome(wrongSource, source));
        Throws(() => DocsCheck.ValidateOutcome(Output("skipped"), source, createdUrl));
        foreach (var (property, value) in new[] { ("base", "release/1"), ("branch", "docs/other"), ("repo", "other/docs") })
        {
            var changed = Output("drafted");
            changed["items"]![1]![property] = value;
            Throws(() => DocsCheck.ValidateOutcome(changed, source, createdUrl));
        }
        Throws(() => DocsCheck.ValidateOutcome(Output("drafted"), source with { ExistingDocsPrUrl = createdUrl }, createdUrl));
        return Task.CompletedTask;
    }),
    ("Live verification rejects the wrong fork, base, branch, and draft state", async () =>
    {
        using var api = Api(_ => docsPr);
        await DocsCheck.VerifyCreatedPrAsync(api, source, createdUrl, default);
        foreach (var (container, property, value) in new[]
        {
            ("base", "ref", "release/1"), ("head", "ref", "other"),
            ("", "state", "closed"),
        })
        {
            var changed = docsPr.DeepClone();
            (container.Length == 0 ? changed : changed[container])![property] = value;
            using var invalid = Api(_ => changed);
            await ThrowsAsync(() => DocsCheck.VerifyCreatedPrAsync(invalid, source, createdUrl, default));
        }
        var draft = docsPr.DeepClone();
        draft["draft"] = true;
        using var draftApi = Api(_ => draft);
        await ThrowsAsync(() => DocsCheck.VerifyCreatedPrAsync(draftApi, source, createdUrl, default));
        var fork = docsPr.DeepClone();
        fork["head"]!["repo"]!["full_name"] = "other/docs";
        using var forkApi = Api(_ => fork);
        await ThrowsAsync(() => DocsCheck.VerifyCreatedPrAsync(forkApi, source, createdUrl, default));
    }),
    ("Assignment excludes bots and duplicate humans", () =>
    {
        var pr = JsonNode.Parse("""
            { "user": {"login":"coding-bot","type":"Bot"},
              "assignees":[{"login":"owner","type":"User"},{"login":"owner","type":"User"}] }
            """)!;
        Equal("owner", string.Join(",", DocsCheck.AssigneesFor(pr)));
        return Task.CompletedTask;
    }),
    ("Preparation requires a distinct fork and rejects truncated input and unrelated forks", async () =>
    {
        var files = JsonNode.Parse("""[{"filename":"src/Features/Core/PublicAPI.Unshipped.txt","patch":"+API"}]""")!.AsArray();
        var unrelated = false;
        var isFork = true;
        using var api = Api(request =>
        {
            var url = request.RequestUri!.PathAndQuery;
            if (url.StartsWith("/repos/example/roslyn/pulls/42/files?", StringComparison.Ordinal)) return files;
            if (url == "/repos/example/roslyn/pulls/42") return sourcePr;
            if (url == "/repos/example/docs") return JsonNode.Parse("""{"full_name":"example/docs","private":false}""")!;
            if (url == "/repos/automation/docs") return new JsonObject
            {
                ["full_name"] = "automation/docs", ["private"] = false, ["fork"] = isFork,
                ["source"] = new JsonObject { ["full_name"] = unrelated ? "other/docs" : "example/docs" },
            };
            if (url == "/repos/example/docs/branches/main") return new JsonObject();
            if (url.StartsWith("/repos/example/docs/pulls?", StringComparison.Ordinal)) return new JsonArray(docsPr.DeepClone());
            throw new InvalidOperationException($"Unexpected request: {url}");
        });
        var prepared = await DocsCheck.PrepareAsync(api, source.SourceRepo, "42", source.DocsRepo, source.HeadRepo, default, "skip");
        Equal(createdUrl, prepared.Context.ExistingDocsPrUrl);
        Equal(true, prepared.Context.Signals.ContainsKey("public_api"));
        await ThrowsAsync(() => DocsCheck.PrepareAsync(api, source.SourceRepo, "42", source.DocsRepo, source.DocsRepo, default), "distinct fork");
        await ThrowsAsync(() => DocsCheck.PrepareAsync(api, source.SourceRepo, "42", source.DocsRepo, "EXAMPLE/DOCS", default), "distinct fork");
        isFork = false;
        await ThrowsAsync(() => DocsCheck.PrepareAsync(api, source.SourceRepo, "42", source.DocsRepo, source.HeadRepo, default), "fork network");
        isFork = true;
        await ThrowsAsync(() => DocsCheck.PrepareAsync(api, source.SourceRepo, "42; exit 0", source.DocsRepo, source.HeadRepo, default), "positive integer");
        files.Clear();
        await ThrowsAsync(() => DocsCheck.PrepareAsync(api, source.SourceRepo, "42", source.DocsRepo, source.HeadRepo, default), "Incomplete");
        files.Add(new JsonObject { ["filename"] = "file.cs" });
        unrelated = true;
        await ThrowsAsync(() => DocsCheck.PrepareAsync(api, source.SourceRepo, "42", source.DocsRepo, source.HeadRepo, default), "fork network");
    }),
    ("Orchestrator draft modes other than skip are rejected before API access", async () =>
    {
        using var api = Api(_ => throw new InvalidOperationException("Must not query GitHub for an unsupported draft mode."));
        foreach (var mode in new[] { "refresh", "", "SKIP" })
            await ThrowsAsync(() => DocsCheck.PrepareAsync(api, source.SourceRepo, "42", source.DocsRepo, source.HeadRepo, default, mode),
                "Only existing_draft=skip is supported");
    }),
    ("API pagination retains all entries and existing query parameters", async () =>
    {
        var pages = new List<string>();
        using var api = Api(request =>
        {
            pages.Add(request.RequestUri!.Query);
            return pages.Count == 1
                ? new JsonArray(Enumerable.Range(1, 100).Select(number => (JsonNode)new JsonObject { ["number"] = number }).ToArray())
                : new JsonArray(new JsonObject { ["number"] = 101 });
        });
        var entries = await api.ListAsync("repos/example/docs/pulls?state=all", default);
        Equal(101, entries.Count);
        Equal("?state=all&per_page=100&page=2", pages[1]);
        var roundTrip = JsonSerializer.Deserialize<SourceContext>(
            JsonSerializer.Serialize(source, DocsCheck.JsonOptions), DocsCheck.JsonOptions)!;
        Equal(source.SourcePrNumber, roundTrip.SourcePrNumber);
        Equal(source.WorkBranch, roundTrip.WorkBranch);
    }),
    ("Publication requests reviews from the source author and configured docs owner", async () =>
    {
        var operations = new List<string>();
        var warnings = new List<string>();
        var forbidden = false;
        using var api = Api(request =>
        {
            var url = request.RequestUri!.AbsolutePath;
            if (url == "/repos/example/roslyn/pulls/42")
                return sourcePr;
            if (request.Method == HttpMethod.Get)
                return new JsonArray();
            operations.Add("notification");
            var body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            Equal(true, DocsCheck.Text(JsonNode.Parse(body)!, "body").StartsWith(
                "<!-- pr-docs-check:notify-source-pr -->\n<!-- roslyn-pr-docs-check -->\n", StringComparison.Ordinal));
            Equal(true, body.Contains(createdUrl, StringComparison.Ordinal));
            Equal(true, body.Contains("Human review", StringComparison.Ordinal));
            return new JsonObject();
        });
        using var docs = Api(request =>
        {
            if (request.Method == HttpMethod.Get)
                return docsPr;
            Equal(true, request.RequestUri!.AbsolutePath is "/repos/example/docs/issues/7/assignees"
                or "/repos/example/docs/pulls/7/requested_reviewers");
            operations.Add(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            return new JsonObject();
        }, request => request.Method == HttpMethod.Get ? HttpStatusCode.OK :
            forbidden ? HttpStatusCode.Forbidden :
            request.RequestUri!.AbsolutePath.EndsWith("/assignees", StringComparison.Ordinal)
                ? HttpStatusCode.UnprocessableEntity : HttpStatusCode.OK);
        await DocsCheck.PublishAsync(api, docs, source, new("drafted", "New option guidance."), createdUrl,
            "docs-bot[bot]", "language-owner", "https://github.com/example/roslyn/actions/runs/123", warnings.Add, default);
        Equal("notification", operations[0]);
        Equal(1, warnings.Count);
        Equal(4, operations.Count);
        Equal("""{"assignees":["author"]}""", operations[1]);
        Equal("""{"reviewers":["author"]}""", operations[2]);
        Equal("""{"reviewers":["language-owner"]}""", operations[3]);
        forbidden = true;
        try
        {
            await DocsCheck.PublishAsync(api, docs, source, new("drafted", "New option guidance."), createdUrl,
                "docs-bot[bot]", "language-owner", "https://github.com/example/roslyn/actions/runs/123", warnings.Add, default);
            throw new InvalidOperationException("Expected permission failure.");
        }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.Forbidden)
        {
        }
    }),
    ("Review requests exclude bots, duplicate reviewers, and the docs PR author", async () =>
    {
        foreach (var (author, authorType, owner, docsAuthor, expected) in new[]
        {
            ("automation[bot]", "Bot", "language-owner", "docs-bot[bot]", """[{"reviewers":["language-owner"]}]"""),
            ("author", "User", "AUTHOR", "docs-bot[bot]", """[{"reviewers":["author"]}]"""),
            ("author", "User", "language-owner", "AUTHOR", """[{"reviewers":["language-owner"]}]"""),
            ("author", "User", "language-owner", "LANGUAGE-OWNER", """[{"reviewers":["author"]}]"""),
            ("author", "User", "AUTHOR", "AUTHOR", "[]"),
        })
        {
            var pr = sourcePr.DeepClone();
            pr["user"]!["login"] = author;
            pr["user"]!["type"] = authorType;
            pr["assignees"] = JsonNode.Parse("""[{"login":"unrelated-assignee","type":"User"}]""");
            var created = docsPr.DeepClone();
            created["user"]!["login"] = docsAuthor;
            var reviews = new JsonArray();
            using var api = Api(request => request.RequestUri!.AbsolutePath == "/repos/example/roslyn/pulls/42"
                ? pr : request.Method == HttpMethod.Get ? new JsonArray() : new JsonObject());
            using var docs = Api(request =>
            {
                if (request.Method == HttpMethod.Get)
                    return created;
                if (request.RequestUri!.AbsolutePath == "/repos/example/docs/pulls/7/requested_reviewers")
                    reviews.Add(JsonNode.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult()));
                else
                    Equal("/repos/example/docs/issues/7/assignees", request.RequestUri.AbsolutePath);
                return new JsonObject();
            });
            await DocsCheck.PublishAsync(api, docs, source, new("drafted", "New option guidance."), createdUrl,
                "docs-bot[bot]", owner, "https://github.com/example/roslyn/actions/runs/123",
                message => throw new InvalidOperationException(message), default);
            Equal(expected, reviews.ToJsonString(new JsonSerializerOptions { WriteIndented = false }));
        }
    }),
    ("Ineligible reviewers warn independently and review permission failures propagate", async () =>
    {
        var reviews = new List<string>();
        var warnings = new List<string>();
        var forbidden = false;
        using var api = Api(request => request.RequestUri!.AbsolutePath == "/repos/example/roslyn/pulls/42"
            ? sourcePr : request.Method == HttpMethod.Get ? new JsonArray() : new JsonObject());
        using var docs = Api(request =>
        {
            if (request.Method == HttpMethod.Get)
                return docsPr;
            if (request.RequestUri!.AbsolutePath == "/repos/example/docs/pulls/7/requested_reviewers")
                reviews.Add(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            else
                Equal("/repos/example/docs/issues/7/assignees", request.RequestUri.AbsolutePath);
            return new JsonObject();
        }, request => request.RequestUri!.AbsolutePath.EndsWith("/requested_reviewers", StringComparison.Ordinal)
            ? forbidden ? HttpStatusCode.Forbidden
                : reviews.Count == 0 ? HttpStatusCode.UnprocessableEntity : HttpStatusCode.OK
            : HttpStatusCode.OK);
        await DocsCheck.PublishAsync(api, docs, source, new("drafted", "New option guidance."), createdUrl,
            "docs-bot[bot]", "language-owner", "https://github.com/example/roslyn/actions/runs/123", warnings.Add, default);
        Equal(1, warnings.Count);
        Equal(true, warnings[0].StartsWith("Review request for author could not be applied:", StringComparison.Ordinal));
        Equal("""{"reviewers":["author"]},{"reviewers":["language-owner"]}""", string.Join(",", reviews));
        forbidden = true;
        try
        {
            await DocsCheck.PublishAsync(api, docs, source, new("drafted", "New option guidance."), createdUrl,
                "docs-bot[bot]", "language-owner", "https://github.com/example/roslyn/actions/runs/123", warnings.Add, default);
            throw new InvalidOperationException("Expected review permission failure.");
        }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.Forbidden)
        {
        }
    }),
    ("Publication updates legacy bot comments and marks skipped and failed outcomes for orchestration", async () =>
    {
        var bodies = new List<string>();
        using var api = Api(request =>
        {
            var url = request.RequestUri!.AbsolutePath;
            if (url == "/repos/example/roslyn/pulls/42") return sourcePr;
            if (request.Method == HttpMethod.Get) return JsonNode.Parse("""
                [
                  {"id":1,"user":{"login":"someone"},"body":"<!-- pr-docs-check:notify-source-pr -->"},
                  {"id":2,"user":{"login":"docs-bot[bot]"},"body":"<!-- pr-docs-check:notify-source-pr -->"}
                ]
                """)!;
            Equal("/repos/example/roslyn/issues/comments/2", url);
            Equal(HttpMethod.Patch, request.Method);
            bodies.Add(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            return new JsonObject();
        });
        using var unusedDocs = Api(_ => throw new InvalidOperationException("Must not query missing docs PR."));
        var failure = DocsCheck.ValidateOutcome(Output("drafted"), source);
        await ThrowsAsync(() => DocsCheck.PublishAsync(api, unusedDocs, source, failure, "",
            "docs-bot[bot]", "language-owner", "https://github.com/example/roslyn/actions/runs/123", _ => { }, default));
        Equal(true, bodies[0].Contains("drafting failed", StringComparison.Ordinal));
        Equal(false, bodies[0].Contains("Documentation proposed", StringComparison.Ordinal));
        await DocsCheck.PublishAsync(api, unusedDocs, source, new("skipped", "Tests only."), "",
            "docs-bot[bot]", "language-owner", "https://github.com/example/roslyn/actions/runs/123", _ => { }, default);
        Equal(true, bodies[1].Contains("No new documentation PR", StringComparison.Ordinal));
        foreach (var body in bodies)
            Equal(true, DocsCheck.Text(JsonNode.Parse(body)!, "body").StartsWith(
                "<!-- pr-docs-check:notify-source-pr -->\n<!-- roslyn-pr-docs-check -->\n", StringComparison.Ordinal));
    }),
    ("Compilation narrows native publishing grants and removes shared token overrides", () =>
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
                  checks: read
                  id-token: write
            """.Replace("\r\n", "\n"), StringComparison.Ordinal));
        Equal(true, narrowed.Contains("github-token: ${{ github.token }}", StringComparison.Ordinal));
        Equal(false, narrowed.Contains("secrets.GH_AW_GITHUB_TOKEN", StringComparison.Ordinal));
        Equal(true, narrowed.Contains("permission-contents: write", StringComparison.Ordinal));
        Equal(true, narrowed.Contains("issues: write", StringComparison.Ordinal));
        Equal(narrowed, DocsWorkflowCompiler.ApplyPolicy(narrowed));
        return Task.CompletedTask;
    }),
    ("Compilation rejects unexpected jobs, grants, duplicate scopes, and changed YAML layout", () =>
    {
        var compiled = CompiledWorkflow();
        foreach (var changed in new[]
        {
            compiled.Replace("permissions: {}", "permissions: write-all", StringComparison.Ordinal),
            compiled.Replace("jobs:", "jobs: {}", StringComparison.Ordinal),
            compiled.Replace("  agent:", "  unrecognized:", StringComparison.Ordinal),
            compiled.Replace("      contents: read", "      contents: write", StringComparison.Ordinal),
            compiled.Replace("      contents: read", "      deployments: read", StringComparison.Ordinal),
            compiled.Replace("      contents: read", "      contents: read\n      contents: read", StringComparison.Ordinal),
            compiled.Replace("    permissions:\n      contents: write", "    permissions: write-all", StringComparison.Ordinal),
            compiled.Replace("  safe_outputs:", "  conclusion:", StringComparison.Ordinal),
            compiled.Replace("secrets.GH_AW_GITHUB_TOKEN || secrets.GITHUB_TOKEN", "secrets.GH_AW_GITHUB_TOKEN || secrets.OTHER", StringComparison.Ordinal),
            compiled[..compiled.IndexOf("  conclusion:", StringComparison.Ordinal)],
        })
            Throws(() => DocsWorkflowCompiler.ApplyPolicy(changed));
        return Task.CompletedTask;
    }),
    ("Checked-in workflow restricts content writes to the fork App token", async () =>
    {
        var yaml = await File.ReadAllTextAsync(Path.Combine("..", "pr-docs-check.lock.yml"));
        Equal(true, yaml.Replace("\r\n", "\n").Equals(DocsWorkflowCompiler.ApplyPolicy(yaml), StringComparison.Ordinal));
        var tokens = Regex.Matches(yaml, @"(?ms)^      - name: Mint (?<purpose>[^\n]+)\n(?<body>.*?)(?=^      - |\z)");
        Equal(3, tokens.Count);
        foreach (Match mint in tokens)
        {
            var body = mint.Groups["body"].Value;
            var fork = mint.Groups["purpose"].Value == "fork content token";
            var publication = mint.Groups["purpose"].Value == "documentation PR token";
            var grants = Regex.Matches(body, @"(?m)^          permission-([a-z-]+): ([a-z]+)$");
            Equal(publication ? 2 : 1, grants.Count);
            Equal(fork ? "contents:write" : publication ? "contents:read,pull-requests:write" : "pull-requests:write",
                string.Join(",", grants.Select(grant => $"{grant.Groups[1].Value}:{grant.Groups[2].Value}")));
            Equal(true, body.Contains(fork ? "secrets.PR_DOCS_FORK_APP_PRIVATE_KEY" : "secrets.PR_DOCS_APP_PRIVATE_KEY", StringComparison.Ordinal));
            Equal(true, body.Contains(fork ? "vars.PR_DOCS_HEAD_NAME" : "vars.PR_DOCS_TARGET_NAME", StringComparison.Ordinal));
        }
    }),
};

foreach (var (name, run) in tests)
{
    await run();
    Console.WriteLine($"PASS {name}");
    count++;
}
Console.WriteLine($"{count} tests passed.");

JsonNode Output(string result)
{
    var notification = new JsonObject
    {
        ["type"] = "notify_source_pr",
        ["source_pr_number"] = 42,
        ["result"] = result,
        ["summary"] = "Specific supporting evidence.",
    };
    var items = new JsonArray(notification);
    if (result == "drafted")
        items.Add(new JsonObject
        {
            ["type"] = "create_pull_request",
            ["base"] = "main",
            ["branch"] = source.WorkBranch,
            ["repo"] = source.DocsRepo
        });
    return new JsonObject { ["items"] = items };
}

static string CompiledWorkflow() => """
    permissions: {}
    jobs:
      agent:
        permissions:
          contents: read
        steps:
          - uses: actions/github-script@pinned
            with:
              github-token: ${{ secrets.GH_AW_GITHUB_TOKEN || secrets.GITHUB_TOKEN }}
      notify_source_pr:
        permissions:
          contents: read
          issues: write
          pull-requests: read
      safe_outputs:
        permissions:
          contents: write # Inferred by gh-aw
          issues: write
          pull-requests: write
        steps:
          - uses: actions/create-github-app-token@pinned
            with:
              permission-contents: write
      conclusion:
        permissions:
          actions: read
          checks: read
          contents: write
          id-token: write
          issues: read
          pull-requests: write
        steps: []

    """.Replace("\r\n", "\n");

static GitHubApi Api(Func<HttpRequestMessage, JsonNode> response, Func<HttpRequestMessage, HttpStatusCode>? status = null)
    => new(new HttpClient(new FakeGitHub(response, status)));
static async Task<(int ExitCode, string Output, string Error)> InvokeCommandAsync(string[] arguments)
{
    var previousOutput = Console.Out;
    var previousError = Console.Error;
    using var output = new StringWriter();
    using var error = new StringWriter();
    try
    {
        Console.SetOut(output);
        Console.SetError(error);
        var exitCode = await DocsCheck.RunAsync(arguments);
        return (exitCode, output.ToString(), error.ToString());
    }
    finally
    {
        Console.SetOut(previousOutput);
        Console.SetError(previousError);
    }
}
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
static async Task ThrowsAsync(Func<Task> action, string? expectedMessage = null)
{
    try { await action(); }
    catch (InvalidOperationException error) when (expectedMessage is null || error.Message.Contains(expectedMessage, StringComparison.Ordinal)) { return; }
    throw new InvalidOperationException("Expected validation failure.");
}

sealed class FakeGitHub(Func<HttpRequestMessage, JsonNode> response, Func<HttpRequestMessage, HttpStatusCode>? status) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        => Task.FromResult(new HttpResponseMessage(status?.Invoke(request) ?? HttpStatusCode.OK)
        {
            Content = new StringContent(response(request).ToJsonString(), Encoding.UTF8, "application/json"),
        });
}
