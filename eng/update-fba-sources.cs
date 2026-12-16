#!/usr/bin/env dotnet
// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;

// Usage:
//   dotnet run --file eng/update-fba-sources.cs -- discover
//   dotnet run --file eng/update-fba-sources.cs -- sync <target-checkout>
// Uses GITHUB_REPOSITORY and GITHUB_TOKEN, plus TARGET_BRANCH, SDK_BRANCH, and SDK_COMMIT for sync.
// Writes workflow outputs to GITHUB_OUTPUT, or stdout when run locally.

const string syncedRoot = "src/Workspaces/CSharp/Portable/SyncedSource";
const string sourceRoot = syncedRoot + "/FileBasedPrograms";

// How far back to look for codeflow PRs into dotnet/dotnet; routes without a recent PR are treated as no longer configured.
const int codeflowRouteDays = 60;

if (args is not ["discover"] and not ["sync", _])
    throw new ArgumentException("Expected 'discover' or 'sync <target-checkout>'.");

var repository = GetRequiredEnvironmentVariable("GITHUB_REPOSITORY");
using var client = new HttpClient { BaseAddress = new Uri("https://api.github.com/") };
client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("roslyn-update-fba-sources", "1.0"));
var token = Environment.GetEnvironmentVariable("GITHUB_TOKEN");
if (!string.IsNullOrWhiteSpace(token))
    client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

if (args[0] == "discover")
    await DiscoverAsync(client, repository).ConfigureAwait(false);
else
    await SynchronizeAsync(client, repository, Path.GetFullPath(args[1])).ConfigureAwait(false);

static async Task DiscoverAsync(HttpClient client, string repository)
{
    // Maestro's subscription configuration isn't readable without credentials, so infer the configured Roslyn -> VMR and
    // SDK -> VMR codeflow routes from the PRs Maestro merges into dotnet/dotnet. A Roslyn branch is synced from the SDK branch
    // that flows into the same VMR branch, regardless of which Roslyn versions the SDK branches currently reference.
    var roslynRoutes = await GetCodeflowRoutesAsync(client, "roslyn").ConfigureAwait(false);
    var sdkRoutes = await GetCodeflowRoutesAsync(client, "sdk").ConfigureAwait(false);
    var pairings = new Dictionary<string, List<(string VmrBranch, string SdkBranch)>>();
    foreach (var (vmrBranch, roslynBranch) in roslynRoutes.OrderBy(route => route.Key, StringComparer.Ordinal))
    {
        if (!sdkRoutes.TryGetValue(vmrBranch, out var sdkBranch))
            continue;

        if (await GetBranchCommitAsync(client, "dotnet/dotnet", vmrBranch).ConfigureAwait(false) is null)
        {
            Console.WriteLine($"Ignoring codeflow routes into dotnet/dotnet branch {vmrBranch}, which was deleted or renamed.");
            continue;
        }

        Console.WriteLine($"Route: dotnet/roslyn {roslynBranch} -> dotnet/dotnet {vmrBranch} <- dotnet/sdk {sdkBranch}.");
        if (!pairings.TryGetValue(roslynBranch, out var list))
            pairings[roslynBranch] = list = [];

        list.Add((vmrBranch, sdkBranch));
    }

    var branches = await GetPagesAsync(client, $"repos/{repository}/branches", GitHubJsonContext.Default.GitHubBranchArray).ConfigureAwait(false);
    var targets = new List<TargetBranch>();
    var errors = new List<string>();
    var eligibleCount = 0;
    foreach (var branch in branches)
    {
        if (branch.Name != "main" && !branch.Name.StartsWith("release/", StringComparison.Ordinal))
            continue;

        if (await ReadFileAsync(client, repository, $"{syncedRoot}/commitid.txt", branch.Commit.Sha, optional: true).ConfigureAwait(false) is null)
        {
            Console.WriteLine($"Skipping {branch.Name}: no synced FBA sources.");
            continue;
        }

        eligibleCount++;
        if (!pairings.TryGetValue(branch.Name, out var routes))
        {
            // VS-only branches (e.g., release/stable and release/insiders) don't flow into dotnet/dotnet.
            if (branch.Name == "main")
                errors.Add($"Roslyn main doesn't flow into any dotnet/dotnet branch that dotnet/sdk also flows into (based on codeflow PRs from the last {codeflowRouteDays} days).");
            else
                Console.WriteLine($"::notice::Skipping {branch.Name}: it doesn't flow into any dotnet/dotnet branch that dotnet/sdk also flows into.");

            continue;
        }

        // A branch can flow into several VMR branches (e.g., main into main and a preview branch), so prefer the same name.
        var route = routes.FirstOrDefault(route => route.VmrBranch == branch.Name);
        if (route == default)
        {
            if (routes.Count > 1)
            {
                errors.Add($"Roslyn {branch.Name} flows into several dotnet/dotnet branches ({string.Join(", ", routes.Select(route => route.VmrBranch))}); cannot choose an SDK branch.");
                continue;
            }

            route = routes[0];
        }

        var sdkCommit = await GetBranchCommitAsync(client, "dotnet/sdk", route.SdkBranch).ConfigureAwait(false);
        if (sdkCommit is null)
        {
            errors.Add($"Roslyn {branch.Name} pairs with dotnet/sdk {route.SdkBranch} (via dotnet/dotnet {route.VmrBranch}), which was deleted or renamed.");
            continue;
        }

        targets.Add(new TargetBranch(branch.Name, route.SdkBranch, sdkCommit));
    }

    if (!targets.Any(target => target.SdkBranch == "main"))
        errors.Add("No Roslyn branch with synced FBA sources is synced from dotnet/sdk main.");

    // Something is wrong if there isn't at least one eligible branch (normally main), even if no sources need updating.
    // The upper bound is GitHub Actions' limit of 256 jobs per matrix.
    if (eligibleCount is < 1 or > 256)
        throw new InvalidOperationException($"Expected between 1 and 256 FBA target branches, found {eligibleCount}.");

    // Report errors through an output so that the other branches are still updated.
    if (errors.Count > 0)
        WriteOutput("error", string.Join("\n", errors));

    // GitHub Actions rejects an empty matrix, so leave the output unset when every branch is skipped.
    if (targets.Count > 0)
        WriteOutput("matrix", JsonSerializer.Serialize(new BranchMatrix(targets), GitHubJsonContext.Default.BranchMatrix));
}

// Returns the source branch of the latest codeflow PR that Maestro merged from dotnet/{sourceRepository} into each
// dotnet/dotnet branch, which reflects the configured subscription once it has flowed at least once.
static async Task<Dictionary<string, string>> GetCodeflowRoutesAsync(HttpClient client, string sourceRepository)
{
    var since = DateTimeOffset.UtcNow.AddDays(-codeflowRouteDays).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    var query = $"repo:dotnet/dotnet is:pr is:merged author:app/dotnet-maestro in:title \"Source code updates from dotnet/{sourceRepository}\" merged:>={since}";
    var title = new Regex($@"^\[(?<target>[^\]]+)\] Source code updates from dotnet/{Regex.Escape(sourceRepository)}$");
    var branch = new Regex($@"\*\*Branch\*\*: \[(?<source>[^\]]+)\]\(https://github\.com/dotnet/{Regex.Escape(sourceRepository)}/tree/");
    var latest = new Dictionary<string, (DateTimeOffset MergedAt, string Source)>();
    for (var page = 1; ; page++)
    {
        var payload = await GetGitHubStringAsync(client, $"search/issues?q={Uri.EscapeDataString(query)}&per_page=100&page={page}").ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Missing GitHub search response for dotnet/{sourceRepository} codeflow PRs.");
        var result = JsonSerializer.Deserialize(payload, GitHubJsonContext.Default.GitHubSearchResult)
            ?? throw new InvalidOperationException($"Expected a GitHub search response for dotnet/{sourceRepository} codeflow PRs.");

        // GitHub search returns at most 1000 results, and partial results could miss the latest route into a VMR branch.
        if (result.IncompleteResults || result.TotalCount > 1000)
            throw new InvalidOperationException($"GitHub search for dotnet/{sourceRepository} codeflow PRs was incomplete ({result.TotalCount} results).");

        foreach (var item in result.Items)
        {
            var titleMatch = title.Match(item.Title);
            var branchMatch = branch.Match(item.Body ?? "");
            if (!titleMatch.Success || !branchMatch.Success || item.PullRequest?.MergedAt is not { } mergedAt)
                continue;

            var target = titleMatch.Groups["target"].Value;
            if (!latest.TryGetValue(target, out var existing) || mergedAt > existing.MergedAt)
                latest[target] = (mergedAt, branchMatch.Groups["source"].Value);
        }

        if (result.Items.Length < 100)
            return latest.ToDictionary(entry => entry.Key, entry => entry.Value.Source);
    }
}

static async Task<string?> GetBranchCommitAsync(HttpClient client, string repository, string branch)
{
    var payload = await GetGitHubStringAsync(client, $"repos/{repository}/branches/{Uri.EscapeDataString(branch)}", optional: true).ConfigureAwait(false);
    if (payload is null)
        return null;

    var result = JsonSerializer.Deserialize(payload, GitHubJsonContext.Default.GitHubBranch)
        ?? throw new InvalidOperationException($"Missing GitHub branch response for {repository}@{branch}.");

    // GitHub follows branch renames, but a renamed branch's old routes are superseded by those of its new name.
    return result.Name == branch ? result.Commit.Sha : null;
}

static async Task SynchronizeAsync(HttpClient client, string repository, string target)
{
    var branch = GetRequiredEnvironmentVariable("TARGET_BRANCH");
    var sdkBranch = GetRequiredEnvironmentVariable("SDK_BRANCH");
    var sdkCommit = GetRequiredEnvironmentVariable("SDK_COMMIT");
    if (!Regex.IsMatch(sdkCommit, "^[a-f0-9]{40}$"))
        throw new InvalidOperationException($"Invalid SDK commit '{sdkCommit}' for {branch}.");

    var sources = Path.Combine(target, sourceRoot);
    var before = Fingerprint(sources);
    var commitFile = Path.Combine(target, syncedRoot, "commitid.txt");
    var previousCommit = File.ReadAllText(commitFile).Trim();
    File.WriteAllText(commitFile, sdkCommit);

    var engDirectory = AppContext.GetData("EntryPointFileDirectoryPath") as string
        ?? throw new InvalidOperationException("Could not locate the automation script directory.");
    var startInfo = new ProcessStartInfo("dotnet")
    {
        WorkingDirectory = Path.GetFullPath(Path.Combine(engDirectory, "..")),
        UseShellExecute = false,
    };
    foreach (var argument in new[]
    {
        "run", "--file", Path.Combine(engDirectory, "ensure-sources-synced.cs"),
        "--", "--update", "--repo-root", target, "--fail-on-rate-limit",
    })
    {
        startInfo.ArgumentList.Add(argument);
    }

    using var process = Process.Start(startInfo)
        ?? throw new InvalidOperationException("Could not start the source-sync script.");
    await process.WaitForExitAsync().ConfigureAwait(false);
    if (process.ExitCode != 0)
        throw new InvalidOperationException($"Source-sync script failed with exit code {process.ExitCode}.");

    var snapshot = Fingerprint(sources);
    if (snapshot == before)
    {
        Console.WriteLine($"No FBA source changes for {branch}; ignoring SDK commit-only changes.");
        WriteOutput("changed", "false");
        return;
    }

    var head = $"automation/fba/{branch}";
    var owner = repository.Split('/')[0];
    var pulls = await GetPagesAsync(client,
        $"repos/{repository}/pulls?base={Uri.EscapeDataString(branch)}&head={Uri.EscapeDataString($"{owner}:{head}")}&state=closed",
        GitHubJsonContext.Default.GitHubPullRequestArray).ConfigureAwait(false);
    var marker = $"<!-- fba-source-snapshot: {snapshot} -->";
    var declinedPull = pulls.FirstOrDefault(pull => pull.MergedAt is null && pull.Body?.Contains(marker, StringComparison.Ordinal) == true);
    if (declinedPull is not null)
    {
        Console.WriteLine($"Skipping previously declined FBA source snapshot {snapshot} for {branch}: PR #{declinedPull.Number} (https://github.com/{repository}/pull/{declinedPull.Number}).");
        WriteOutput("changed", "false");
        return;
    }

    WriteOutput("changed", "true");
    WriteOutput("head", head);
    WriteOutput("body", $"""
        Update the synced file-based app sources for `{branch}` from dotnet/sdk `{sdkBranch}`.

        SDK commit: https://github.com/dotnet/sdk/commit/{sdkCommit}
        Upstream changes: https://github.com/dotnet/sdk/compare/{previousCommit}...{sdkCommit}

        Close this PR without merging to ignore this exact source snapshot. Unrelated SDK commits will not reopen it; new FBA source changes can produce another PR.

        {marker}
        """);
}

static string Fingerprint(string directory)
{
    var entries = Directory.EnumerateFiles(directory)
        .Where(file => file.EndsWith(".cs", StringComparison.Ordinal) ||
            file.EndsWith(".resx", StringComparison.Ordinal) || Path.GetFileName(file) == ".editorconfig")
        .Select(file => new[]
        {
            Path.GetFileName(file),
            Encoding.UTF8.GetString(File.ReadAllBytes(file)).Replace("\r\n", "\n").Replace('\r', '\n'),
        })
        .OrderBy(entry => entry[0], StringComparer.Create(CultureInfo.GetCultureInfo("en"), ignoreCase: false))
        .ToArray();
    if (entries.Length == 0)
        throw new InvalidOperationException($"No synced FBA sources found in {directory}.");

    // Retain the JSON fingerprint format used by existing PR snapshot markers.
    var context = new GitHubJsonContext(new JsonSerializerOptions
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    });
    var json = JsonSerializer.SerializeToUtf8Bytes(entries, context.StringArrayArray);
    return Convert.ToHexStringLower(SHA256.HashData(json));
}

static async Task<string?> ReadFileAsync(HttpClient client, string repository, string path, string commit, bool optional = false)
{
    var payload = await GetGitHubStringAsync(client, $"repos/{repository}/contents/{path}?ref={Uri.EscapeDataString(commit)}", optional).ConfigureAwait(false);
    if (payload is null)
        return null;

    var file = JsonSerializer.Deserialize(payload, GitHubJsonContext.Default.GitHubFile)
        ?? throw new InvalidOperationException($"Missing GitHub file response for {repository}/{path}@{commit}.");
    if (file.Type != "file" || file.Encoding != "base64" || file.Content is null)
        throw new InvalidOperationException($"Expected a file at {repository}/{path}@{commit}.");

    using var stream = new MemoryStream(Convert.FromBase64String(file.Content));
    using var reader = new StreamReader(stream);
    return await reader.ReadToEndAsync().ConfigureAwait(false);
}

static async Task<List<T>> GetPagesAsync<T>(HttpClient client, string endpoint, JsonTypeInfo<T[]> typeInfo)
{
    var results = new List<T>();
    var separator = endpoint.Contains('?') ? '&' : '?';
    for (var page = 1; ; page++)
    {
        var payload = await GetGitHubStringAsync(client, $"{endpoint}{separator}per_page=100&page={page}").ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Missing GitHub response for {endpoint}.");
        var batch = JsonSerializer.Deserialize(payload, typeInfo)
            ?? throw new InvalidOperationException($"Expected a GitHub array response for {endpoint}.");
        results.AddRange(batch);
        if (batch.Length < 100)
            return results;
    }
}

static async Task<string?> GetGitHubStringAsync(HttpClient client, string endpoint, bool optional = false)
{
    using var response = await client.GetAsync(endpoint).ConfigureAwait(false);
    if (optional && response.StatusCode == HttpStatusCode.NotFound)
        return null;

    if (!response.IsSuccessStatusCode)
        throw new HttpRequestException($"GitHub request failed ({(int)response.StatusCode}) at '{response.RequestMessage?.RequestUri}'.");

    return await response.Content.ReadAsStringAsync().ConfigureAwait(false);
}

static string GetRequiredEnvironmentVariable(string name)
{
    var value = Environment.GetEnvironmentVariable(name);
    return !string.IsNullOrWhiteSpace(value) ? value : throw new InvalidOperationException($"Environment variable '{name}' must be set.");
}

static void WriteOutput(string name, string value)
{
    var output = Environment.GetEnvironmentVariable("GITHUB_OUTPUT");
    if (string.IsNullOrWhiteSpace(output))
    {
        Console.WriteLine($"{name}={value}");
        return;
    }

    var delimiter = Guid.NewGuid().ToString("N");
    File.AppendAllText(output, $"{name}<<{delimiter}\n{value}\n{delimiter}\n", new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
}

sealed record GitHubBranch(string Name, GitHubCommit Commit);
sealed record GitHubCommit(string Sha);
sealed record GitHubFile(string Type, string Encoding, string Content);
sealed record GitHubPullRequest(int Number, string? Body, [property: JsonPropertyName("merged_at")] string? MergedAt);
sealed record GitHubSearchResult(
    [property: JsonPropertyName("total_count")] int TotalCount,
    [property: JsonPropertyName("incomplete_results")] bool IncompleteResults,
    GitHubSearchItem[] Items);
sealed record GitHubSearchItem(string Title, string? Body, [property: JsonPropertyName("pull_request")] GitHubSearchPullRequest? PullRequest);
sealed record GitHubSearchPullRequest([property: JsonPropertyName("merged_at")] DateTimeOffset? MergedAt);
sealed record TargetBranch(string Branch, string SdkBranch, string SdkCommit);
sealed record BranchMatrix(List<TargetBranch> Include);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(GitHubBranch))]
[JsonSerializable(typeof(GitHubBranch[]))]
[JsonSerializable(typeof(GitHubFile))]
[JsonSerializable(typeof(GitHubPullRequest[]))]
[JsonSerializable(typeof(GitHubSearchResult))]
[JsonSerializable(typeof(BranchMatrix))]
[JsonSerializable(typeof(string[][]))]
partial class GitHubJsonContext : JsonSerializerContext;
