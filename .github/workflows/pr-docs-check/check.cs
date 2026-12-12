#!/usr/bin/env dotnet
// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#:property TargetFramework=net11.0
#:property PublishAot=false
#:property Nullable=enable
#:property TreatWarningsAsErrors=true
#:package System.CommandLine@3.0.1

using System.CommandLine;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

return await DocsCheck.RunAsync(args);

public static class DocsCheck
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        WriteIndented = true,
    };

    public static Task<int> RunAsync(string[] args)
    {
        var root = new RootCommand("Prepare and publish documentation proposals for merged Roslyn PRs.")
        {
            CreateCommand("prepare", "Validate the source PR and prepare documentation signals.", PrepareCommandAsync),
            CreateCommand("validate-intent", "Validate the proposed outcome before publication.",
                token => ValidateCommandAsync(pending: true, token)),
            CreateCommand("validate-outcome", "Require a conclusive outcome and verify any created PR.",
                token => ValidateCommandAsync(pending: false, token)),
            CreateCommand("publish", "Publish the source notification, assign the documentation PR, and request reviews.", PublishCommandAsync),
        };
        return root.Parse(args).InvokeAsync(new InvocationConfiguration { EnableDefaultExceptionHandler = false });
    }

    private static Command CreateCommand(string name, string description, Func<CancellationToken, Task> action)
    {
        var command = new Command(name, description);
        command.SetAction(async (_, cancellationToken) =>
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromMinutes(5));
            await action(timeout.Token);
        });
        return command;
    }

    private static async Task PrepareCommandAsync(CancellationToken token)
    {
        using var github = new GitHubApi(RequiredEnvironment("GH_TOKEN"));
        var source = await PrepareAsync(github, RequiredEnvironment("GITHUB_REPOSITORY"),
            RequiredEnvironment("PR_NUMBER"), RequiredEnvironment("DOCS_REPO"),
            RequiredEnvironment("HEAD_REPO"), token, RequiredEnvironment("EXISTING_DRAFT"));
        var directory = RequiredEnvironment("CONTEXT_DIRECTORY");
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(Path.Combine(directory, "context.json"),
            JsonSerializer.Serialize(source.Context, JsonOptions), token);
        await File.WriteAllTextAsync(Path.Combine(directory, "files.json"), source.Files.ToJsonString(), token);
    }

    private static async Task ValidateCommandAsync(bool pending, CancellationToken token)
    {
        using var github = new GitHubApi(RequiredEnvironment("GH_TOKEN"));
        var (context, outcome, createdUrl) = await ReadOutcomeAsync("AGENT_OUTPUT", pending, token);
        if (pending)
            return;
        if (outcome.Result == "draft_failed")
            throw new InvalidOperationException(outcome.Summary);
        if (outcome.Result == "drafted")
            await VerifyCreatedPrAsync(github, context, createdUrl, token);
    }

    private static async Task PublishCommandAsync(CancellationToken token)
    {
        if (Environment.GetEnvironmentVariable("GH_AW_SAFE_OUTPUTS_STAGED") == "true")
        {
            Console.WriteLine("Staged run: no notifications or metadata changes will be published.");
            return;
        }

        using var github = new GitHubApi(RequiredEnvironment("GH_TOKEN"));
        var (context, outcome, createdUrl) = await ReadOutcomeAsync("GH_AW_AGENT_OUTPUT", pending: false, token);
        using var docs = new GitHubApi(RequiredEnvironment("DOCS_TOKEN"));
        await PublishAsync(github, docs, context, outcome, createdUrl,
            RequiredEnvironment("PUBLISHER_LOGIN"), RequiredEnvironment("DOCS_OWNER"),
            $"{RequiredEnvironment("GITHUB_SERVER_URL")}/{context.SourceRepo}/actions/runs/{RequiredEnvironment("GITHUB_RUN_ID")}",
            message => Console.WriteLine($"::warning::{EscapeAnnotation(message)}"), token);
    }

    private static async Task<(SourceContext Context, Outcome Outcome, string CreatedUrl)> ReadOutcomeAsync(
        string outputVariable, bool pending, CancellationToken token)
    {
        var context = JsonSerializer.Deserialize<SourceContext>(
            await File.ReadAllTextAsync(RequiredEnvironment("SOURCE_CONTEXT"), token), JsonOptions)
            ?? throw new InvalidOperationException("Missing verified source context.");
        var output = JsonNode.Parse(await File.ReadAllTextAsync(RequiredEnvironment(outputVariable), token))
            ?? throw new InvalidOperationException("Missing canonical agent output.");
        var createdUrl = Environment.GetEnvironmentVariable("CREATED_PR_URL") ?? "";
        return (context, ValidateOutcome(output, context, createdUrl, pending), createdUrl);
    }

    private static string RequiredEnvironment(string name)
        => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value
            ? value : throw new InvalidOperationException($"Missing {name}.");

    private static string EscapeAnnotation(string message)
        => message.Replace("%", "%25").Replace("\r", "%0D").Replace("\n", "%0A");

    public static string Repository(string value)
    {
        if (!Regex.IsMatch(value, @"\A[A-Za-z0-9][A-Za-z0-9-]*/[A-Za-z0-9][A-Za-z0-9_.-]*\z"))
            throw new InvalidOperationException($"Invalid repository configuration: {value}");
        return value;
    }

    public static string Text(JsonNode node, params string[] names)
    {
        JsonNode? current = node;
        foreach (var name in names)
            current = current?[name];
        return current?.GetValue<string>() ?? throw new InvalidOperationException($"Missing {string.Join(".", names)}.");
    }

    public static void ValidateSource(JsonNode pr, string sourceRepo, int number)
    {
        if (number <= 0 || pr["number"]?.GetValue<int>() != number ||
            pr["merged"]?.GetValue<bool>() != true || Text(pr, "base", "ref") != "main" ||
            !Text(pr, "base", "repo", "full_name").Equals(sourceRepo, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Expected the specified PR to be merged into this repository main branch.");
        }
    }

    public static Dictionary<string, List<string>> SignalsFor(JsonNode pr, IEnumerable<ChangedFile> files)
    {
        var signals = new Dictionary<string, List<string>>();
        void Signal(string signal, string evidence)
        {
            if (!signals.TryGetValue(signal, out var entries))
                signals.Add(signal, entries = []);
            entries.Add(evidence);
        }

        foreach (var file in files)
        {
            // Old paths retain evidence of a removed public surface after renames.
            foreach (var name in new[] { file.Filename, file.PreviousFilename }.OfType<string>().Distinct())
            {
                if (!name.StartsWith("src/", StringComparison.Ordinal) ||
                    Regex.IsMatch(name, @"/[^/]*(?:Test|Tests|TestUtilities|Test2)/", RegexOptions.IgnoreCase))
                    continue;

                if (Regex.IsMatch(name, @"/PublicAPI\.(Shipped|Unshipped)\.txt$"))
                    Signal("public_api", name);
                if (Regex.IsMatch(name, @"/(Syntax|BoundNodes)\.xml$"))
                    Signal("language_syntax_or_semantics", name);
                if (Regex.IsMatch(name, @"/(ErrorCode|ErrorFacts)\.(cs|vb)$|/(Diagnostic|Analyzer)Releases\.(Shipped|Unshipped)\.md$|/IDEDiagnosticIds\.cs$"))
                    Signal("diagnostics", name);
                if (Regex.IsMatch(name, @"/CommandLine/|/(CSharp|VisualBasic)CommandLineParser\.(cs|vb)$"))
                    Signal("compiler_options", name);
                if (Regex.IsMatch(name, @"/(.*CodeStyleOptions[^/]*|.*OptionsStorage|.*OptionProvider)\.(cs|vb)$"))
                    Signal("configuration_options", name);
                if (name.EndsWith(".resx", StringComparison.Ordinal))
                    Signal("user_facing_strings", name);
                if (Regex.IsMatch(name, @"\.(cs|vb|xml)$") && file.Patch is null)
                    Signal("missing_source_patch", name);
            }
        }

        foreach (var label in pr["labels"]?.AsArray() ?? [])
        {
            var name = Text(label ?? throw new InvalidOperationException("Invalid label."), "name");
            if (Regex.IsMatch(name, @"breaking.?change|documentation.?required|needs.?docs", RegexOptions.IgnoreCase))
                Signal("explicit_documentation_label", name);
        }

        return signals;
    }

    public static async Task<(SourceContext Context, JsonArray Files)> PrepareAsync(
        GitHubApi github, string sourceRepo, string prNumber, string docsRepo, string headRepo, CancellationToken token,
        string existingDraft = "skip")
    {
        if (existingDraft != "skip")
            throw new InvalidOperationException("Only existing_draft=skip is supported; existing documentation PRs are never refreshed.");
        Repository(sourceRepo);
        Repository(docsRepo);
        Repository(headRepo);
        if (docsRepo.Equals(headRepo, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The head repository must be a distinct fork of the documentation repository.");
        if (!Regex.IsMatch(prNumber, @"\A[1-9][0-9]*\z") || !int.TryParse(prNumber, out var number))
            throw new InvalidOperationException("PR number must be a positive integer.");

        var pr = await github.GetAsync($"repos/{sourceRepo}/pulls/{number}", token);
        ValidateSource(pr, sourceRepo, number);
        var files = await github.ListAsync($"repos/{sourceRepo}/pulls/{number}/files", token);
        if (files.Count == 0 || files.Count != pr["changed_files"]?.GetValue<int>())
            throw new InvalidOperationException("Incomplete source file list; refusing to analyze a truncated PR.");

        var docs = await github.GetAsync($"repos/{docsRepo}", token);
        var fork = await github.GetAsync($"repos/{headRepo}", token);
        if (docs["private"]?.GetValue<bool>() != false || fork["private"]?.GetValue<bool>() != false)
            throw new InvalidOperationException("Only public documentation repositories are supported.");
        static string Root(JsonNode repo) => repo["source"] is { } source ? Text(source, "full_name") : Text(repo, "full_name");
        if (fork["fork"]?.GetValue<bool>() != true ||
            !Root(docs).Equals(Root(fork), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The head repository must be in the documentation fork network.");
        await github.GetAsync($"repos/{docsRepo}/branches/main", token);

        var workBranch = $"docs/roslyn-pr-{number}";
        var headOwner = headRepo.Split('/')[0];
        var proposals = await github.ListAsync(
            $"repos/{docsRepo}/pulls?state=all&base=main&head={Uri.EscapeDataString($"{headOwner}:{workBranch}")}", token);
        var existing = proposals.OfType<JsonObject>().FirstOrDefault(proposal =>
            proposal["head"]?["repo"]?["full_name"]?.GetValue<string>().Equals(headRepo, StringComparison.OrdinalIgnoreCase) == true &&
            Text(proposal, "head", "ref") == workBranch);
        var changed = files.Deserialize<ChangedFile[]>(JsonOptions) ?? throw new InvalidOperationException("Invalid files.");
        return (new SourceContext(sourceRepo, number, Text(pr, "html_url"), Text(pr, "merge_commit_sha"),
            Text(pr, "title"), pr["body"]?.GetValue<string>(), docsRepo, headRepo, workBranch,
            existing is null ? null : Text(existing, "html_url"), SignalsFor(pr, changed)), files);
    }

    public static Outcome ValidateOutcome(JsonNode output, SourceContext source, string createdUrl = "", bool pending = false)
    {
        var items = output["items"]?.AsArray() ?? throw new InvalidOperationException("Missing canonical safe-output items.");
        var notifications = items.OfType<JsonObject>().Where(item => Text(item, "type") == "notify_source_pr").ToArray();
        var prs = items.OfType<JsonObject>().Where(item => Text(item, "type") == "create_pull_request").ToArray();
        if (notifications.Length != 1)
            throw new InvalidOperationException("Expected exactly one documentation outcome.");

        var notification = notifications[0];
        var result = Text(notification, "result");
        var summary = Text(notification, "summary");
        if (notification["source_pr_number"]?.GetValue<int>() != source.SourcePrNumber ||
            result is not ("drafted" or "skipped" or "draft_failed") ||
            string.IsNullOrWhiteSpace(summary) || summary.Length > 6000)
            throw new InvalidOperationException("Invalid documentation outcome or source PR identity.");

        if (result != "drafted")
        {
            if (prs.Length != 0 || createdUrl.Length != 0)
                throw new InvalidOperationException("A non-drafting outcome cannot create a PR.");
            return new(result, summary);
        }

        if (source.ExistingDocsPrUrl is not null || prs.Length != 1 ||
            Text(prs[0], "base") != "main" || Text(prs[0], "branch") != source.WorkBranch ||
            (prs[0]["repo"] is { } repo && !repo.GetValue<string>().Equals(source.DocsRepo, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Expected one documentation PR on the verified branch and main base.");

        if (pending)
            return new(result, summary);

        var prefix = $"https://github.com/{source.DocsRepo}/pull/";
        if (!createdUrl.StartsWith(prefix, StringComparison.Ordinal) ||
            !Regex.IsMatch(createdUrl[prefix.Length..], @"\A[1-9][0-9]*\z"))
            return new("draft_failed", $"Documentation was required, but PR creation failed. {summary}");
        return new(result, summary);
    }

    public static async Task<JsonNode> VerifyCreatedPrAsync(GitHubApi github, SourceContext source, string url, CancellationToken token)
    {
        var number = int.Parse(url.Split('/')[^1], System.Globalization.CultureInfo.InvariantCulture);
        var pr = await github.GetAsync($"repos/{source.DocsRepo}/pulls/{number}", token);
        if (Text(pr, "html_url") != url || Text(pr, "base", "ref") != "main" ||
            !Text(pr, "base", "repo", "full_name").Equals(source.DocsRepo, StringComparison.OrdinalIgnoreCase) ||
            pr["head"]?["repo"]?["full_name"]?.GetValue<string>().Equals(source.HeadRepo, StringComparison.OrdinalIgnoreCase) != true ||
            Text(pr, "head", "ref") != source.WorkBranch || pr["draft"]?.GetValue<bool>() != false ||
            Text(pr, "state") != "open")
            throw new InvalidOperationException("Created documentation PR does not match the verified target, fork, branch, or review state.");
        return pr;
    }

    public static string[] AssigneesFor(JsonNode pr)
    {
        var author = pr["user"] ?? throw new InvalidOperationException("Missing PR author.");
        var humans = new[] { author }.Concat(pr["assignees"]?.AsArray().OfType<JsonNode>() ?? [])
            .Where(user => Text(user, "type") == "User");
        return humans.Select(user => Text(user, "login")).Distinct().Take(10).ToArray();
    }

    public static async Task PublishAsync(GitHubApi github, GitHubApi docs, SourceContext source, Outcome outcome,
        string createdUrl, string publisher, string docsOwner, string runUrl, Action<string> warning, CancellationToken token)
    {
        var pr = await github.GetAsync($"repos/{source.SourceRepo}/pulls/{source.SourcePrNumber}", token);
        ValidateSource(pr, source.SourceRepo, source.SourcePrNumber);
        if (Text(pr, "merge_commit_sha") != source.MergeCommitSha)
            throw new InvalidOperationException("Source merge revision changed.");

        JsonNode? docsPr = null;
        if (outcome.Result == "drafted")
        {
            try
            {
                docsPr = await VerifyCreatedPrAsync(docs, source, createdUrl, token);
            }
            catch (Exception error) when (error is InvalidOperationException or HttpRequestException)
            {
                outcome = new("draft_failed", $"Documentation PR verification failed: {error.Message}");
            }
        }

        const string marker = "<!-- pr-docs-check:notify-source-pr -->";
        var heading = outcome.Result switch
        {
            "drafted" => $"Documentation proposed in [{source.DocsRepo}#{docsPr!["number"]}]({createdUrl}). Human review is required.",
            "skipped" => "No new documentation PR is needed.",
            _ => "**Documentation drafting failed.**",
        };
        var body = $"{marker}\n<!-- roslyn-pr-docs-check -->\n{heading}\n\n{outcome.Summary}\n\nGenerated by [PR Documentation Check]({runUrl}).";
        var comments = await github.ListAsync($"repos/{source.SourceRepo}/issues/{source.SourcePrNumber}/comments", token);
        var existing = comments.OfType<JsonObject>().FirstOrDefault(comment =>
            Text(comment, "user", "login") == publisher && comment["body"]?.GetValue<string>().StartsWith(marker, StringComparison.Ordinal) == true);
        var commentPath = existing is null
            ? $"repos/{source.SourceRepo}/issues/{source.SourcePrNumber}/comments"
            : $"repos/{source.SourceRepo}/issues/comments/{existing["id"]}";
        await github.SendAsync(existing is null ? HttpMethod.Post : HttpMethod.Patch, commentPath, new { body }, token);
        if (outcome.Result == "draft_failed")
            throw new InvalidOperationException(outcome.Summary);
        if (docsPr is null)
            return;

        async Task MetadataAsync(string operation, string endpoint, object payload)
        {
            try
            {
                await docs.SendAsync(HttpMethod.Post, endpoint, payload, token);
            }
            catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                warning($"{operation} could not be applied: {error.Message}");
            }
        }

        foreach (var assignee in AssigneesFor(pr))
            await MetadataAsync("Source PR assignee", $"repos/{source.DocsRepo}/issues/{docsPr["number"]}/assignees", new { assignees = new[] { assignee } });

        var author = pr["user"] ?? throw new InvalidOperationException("Missing PR author.");
        var reviewers = (Text(author, "type") == "User" ? new[] { Text(author, "login"), docsOwner } : new[] { docsOwner })
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(login => !login.Equals(Text(docsPr, "user", "login"), StringComparison.OrdinalIgnoreCase));
        foreach (var reviewer in reviewers)
            await MetadataAsync($"Review request for {reviewer}", $"repos/{source.DocsRepo}/pulls/{docsPr["number"]}/requested_reviewers",
                new { reviewers = new[] { reviewer } });
    }
}

public sealed record ChangedFile(string Filename, string? PreviousFilename = null, string? Patch = null);
public sealed record SourceContext(string SourceRepo, int SourcePrNumber, string SourcePrUrl,
    string MergeCommitSha, string Title, string? Body, string DocsRepo, string HeadRepo,
    string WorkBranch, string? ExistingDocsPrUrl, Dictionary<string, List<string>> Signals);
public sealed record Outcome(string Result, string Summary);

public sealed class GitHubApi : IDisposable
{
    private readonly HttpClient _client;

    public GitHubApi(string token) : this(new HttpClient())
        => _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

    public GitHubApi(HttpClient client)
    {
        _client = client;
        _client.BaseAddress = new Uri("https://api.github.com/");
        _client.DefaultRequestHeaders.UserAgent.ParseAdd("roslyn-pr-docs-check");
        _client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        _client.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
    }

    public async Task<JsonNode> GetAsync(string endpoint, CancellationToken token)
    {
        using var response = await _client.GetAsync(endpoint, token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonNode>(token)
            ?? throw new InvalidOperationException("Empty GitHub API response.");
    }

    public async Task<JsonArray> ListAsync(string endpoint, CancellationToken token)
    {
        var result = new JsonArray();
        for (var page = 1; page <= 100; page++)
        {
            var separator = endpoint.Contains('?') ? '&' : '?';
            var entries = (await GetAsync($"{endpoint}{separator}per_page=100&page={page}", token)).AsArray();
            foreach (var entry in entries)
                result.Add(entry?.DeepClone());
            if (entries.Count < 100)
                return result;
        }

        throw new InvalidOperationException("GitHub pagination limit reached; refusing partial data.");
    }

    public async Task SendAsync(HttpMethod method, string endpoint, object payload, CancellationToken token)
    {
        using var request = new HttpRequestMessage(method, endpoint) { Content = JsonContent.Create(payload) };
        using var response = await _client.SendAsync(request, token);
        response.EnsureSuccessStatusCode();
    }

    public void Dispose() => _client.Dispose();
}
