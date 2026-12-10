#!/usr/bin/env dotnet
// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#:property TargetFramework=net11.0
#:property PublishAot=false
#:property Nullable=enable
#:property TreatWarningsAsErrors=true
#:ref check.cs

using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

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
      "base": { "ref": "main", "repo": { "full_name": "example/docs" } },
      "head": { "ref": "docs/roslyn-pr-42", "repo": { "full_name": "automation/docs" } }
    }
    """)!;
var count = 0;
var tests = new (string Name, Func<Task> Run)[]
{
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
    ("Ownership excludes bots and superseded approvals", () =>
    {
        var pr = JsonNode.Parse("""
            { "user": {"login":"coding-bot","type":"Bot"},
              "assignees":[{"login":"owner","type":"User"},{"login":"owner","type":"User"}] }
            """)!;
        var reviews = JsonNode.Parse("""
            [
              {"user":{"login":"first","type":"User"},"state":"APPROVED","submitted_at":"2026-01-01"},
              {"user":{"login":"first","type":"User"},"state":"CHANGES_REQUESTED","submitted_at":"2026-01-02"},
              {"user":{"login":"second","type":"User"},"state":"APPROVED","submitted_at":"2026-01-03"},
              {"user":{"login":"review-bot","type":"Bot"},"state":"APPROVED","submitted_at":"2026-01-04"}
            ]
            """)!.AsArray();
        var people = DocsCheck.PeopleFor(pr, reviews);
        Equal("owner", string.Join(",", people.Assignees));
        Equal("second", people.Reviewer);
        return Task.CompletedTask;
    }),
    ("Preparation records existing proposals and rejects truncated input and unrelated forks", async () =>
    {
        var files = JsonNode.Parse("""[{"filename":"src/Features/Core/PublicAPI.Unshipped.txt","patch":"+API"}]""")!.AsArray();
        var unrelated = false;
        using var api = Api(request =>
        {
            var url = request.RequestUri!.PathAndQuery;
            if (url.StartsWith("/repos/example/roslyn/pulls/42/files?", StringComparison.Ordinal)) return files;
            if (url == "/repos/example/roslyn/pulls/42") return sourcePr;
            if (url == "/repos/example/docs") return JsonNode.Parse("""{"full_name":"example/docs","private":false}""")!;
            if (url == "/repos/automation/docs") return JsonNode.Parse(unrelated
                ? """{"full_name":"automation/docs","private":false}"""
                : """{"full_name":"automation/docs","source":{"full_name":"example/docs"},"private":false}""")!;
            if (url == "/repos/example/docs/branches/main") return new JsonObject();
            if (url.StartsWith("/repos/example/docs/pulls?", StringComparison.Ordinal)) return new JsonArray(docsPr.DeepClone());
            throw new InvalidOperationException($"Unexpected request: {url}");
        });
        var prepared = await DocsCheck.PrepareAsync(api, source.SourceRepo, "42", source.DocsRepo, source.HeadRepo, default);
        Equal(createdUrl, prepared.Context.ExistingDocsPrUrl);
        Equal(true, prepared.Context.Signals.ContainsKey("public_api"));
        await ThrowsAsync(() => DocsCheck.PrepareAsync(api, source.SourceRepo, "42; exit 0", source.DocsRepo, source.HeadRepo, default), "positive integer");
        files.Clear();
        await ThrowsAsync(() => DocsCheck.PrepareAsync(api, source.SourceRepo, "42", source.DocsRepo, source.HeadRepo, default), "Incomplete");
        files.Add(new JsonObject { ["filename"] = "file.cs" });
        unrelated = true;
        await ThrowsAsync(() => DocsCheck.PrepareAsync(api, source.SourceRepo, "42", source.DocsRepo, source.HeadRepo, default), "fork network");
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
    ("Successful publication links the real PR and isolates ineligible metadata", async () =>
    {
        var operations = new List<string>();
        var warnings = new List<string>();
        var forbidden = false;
        using var api = Api(request =>
        {
            var url = request.RequestUri!.AbsolutePath;
            if (url == "/repos/example/roslyn/pulls/42")
                return sourcePr;
            if (url.EndsWith("/reviews", StringComparison.Ordinal))
                return JsonNode.Parse("""[{"user":{"login":"expert","type":"User"},"state":"APPROVED"}]""")!;
            if (request.Method == HttpMethod.Get)
                return new JsonArray();
            operations.Add("notification");
            var body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            Equal(true, body.Contains(createdUrl, StringComparison.Ordinal));
            Equal(true, body.Contains("Human review", StringComparison.Ordinal));
            return new JsonObject();
        });
        using var docs = Api(request =>
        {
            if (request.Method == HttpMethod.Get)
                return docsPr;
            operations.Add(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            return new JsonObject();
        }, request => request.Method == HttpMethod.Get ? HttpStatusCode.OK :
            forbidden ? HttpStatusCode.Forbidden :
            request.RequestUri!.AbsolutePath.EndsWith("/assignees", StringComparison.Ordinal)
                ? HttpStatusCode.UnprocessableEntity : HttpStatusCode.OK);
        await DocsCheck.PublishAsync(api, docs, source, new("drafted", "New option guidance."), createdUrl,
            "docs-bot[bot]", "https://github.com/example/roslyn/actions/runs/123", warnings.Add, default);
        Equal("notification", operations[0]);
        Equal(1, warnings.Count);
        Equal(true, operations.Any(operation => operation.Contains("expert", StringComparison.Ordinal)));
        Equal(true, operations.Any(operation => operation.Contains("copilot-pull-request-reviewer[bot]", StringComparison.Ordinal)));
        forbidden = true;
        try
        {
            await DocsCheck.PublishAsync(api, docs, source, new("drafted", "New option guidance."), createdUrl,
                "docs-bot[bot]", "https://github.com/example/roslyn/actions/runs/123", warnings.Add, default);
            throw new InvalidOperationException("Expected permission failure.");
        }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.Forbidden)
        {
        }
    }),
    ("Publication updates only the publishing bot and surfaces missing remote creation", async () =>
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
            "docs-bot[bot]", "https://github.com/example/roslyn/actions/runs/123", _ => { }, default));
        Equal(true, bodies[0].Contains("drafting failed", StringComparison.Ordinal));
        Equal(false, bodies[0].Contains("Documentation proposed", StringComparison.Ordinal));
        await DocsCheck.PublishAsync(api, unusedDocs, source, new("skipped", "Tests only."), "",
            "docs-bot[bot]", "https://github.com/example/roslyn/actions/runs/123", _ => { }, default);
        Equal(true, bodies[1].Contains("No new documentation PR", StringComparison.Ordinal));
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

static GitHubApi Api(Func<HttpRequestMessage, JsonNode> response, Func<HttpRequestMessage, HttpStatusCode>? status = null)
    => new(new HttpClient(new FakeGitHub(response, status)));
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
