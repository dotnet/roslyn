// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using VersionStamp.Onboarding;

internal static class ProducerEvidence
{
    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static void CaptureSwix(string commandsPath, string sdkPath, string output)
    {
        var spec = JsonSerializer.Deserialize<ProducerCommands.Specification>(File.ReadAllText(commandsPath), Json)!;
        var capture = Read(sdkPath);
        var records = new List<SwixRecord>();
        foreach (var command in spec.Commands.Where(command => command.Kind == "Swix"))
        {
            string archive = Path.GetFullPath(Argument(command.Arguments, "-o"));
            string extension = Path.GetFullPath(Argument(command.Arguments, "-ext"));
            if (Argument(command.Arguments, "-t") != "vsix"
                || Hash(extension) != "B516AB502874F3C0E6BFDFA9570DDF821EB88FAADD40E661885EFCE7DA8320B2")
            {
                throw new InvalidDataException("Unqualified SWIX file-package command.");
            }
            var sources = command.Arguments.Where(value => value.EndsWith(".swr", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (sources.Length == 0)
            {
                throw new InvalidDataException("SWIX authoring sources were not captured.");
            }
            foreach (string source in sources)
            {
                string text = File.ReadAllText(source);
                if (text.Contains("installSize", StringComparison.OrdinalIgnoreCase)
                    || Regex.IsMatch(text, @"(?im)^\s*(include|import)\b|\.\s*\$\("))
                {
                    throw new InvalidDataException($"Unsupported install-size authoring or indirection: {source}");
                }
            }
            if (command.Arguments.Any(value => value.Contains("installSize", StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidDataException("SWIX command contains authored size variables.");
            }
            string fileList = Path.Combine(Path.GetDirectoryName(archive)!, "files.txt");
            string[] files = File.ReadAllLines(fileList);
            if (files.Length == 0 || files.Any(string.IsNullOrWhiteSpace))
            {
                throw new InvalidDataException("Missing SWIX-authored source file list.");
            }
            var sourceHashes = files.Select(Hash).GroupBy(hash => hash, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
            using var zip = ZipFile.OpenRead(archive);
            using var manifest = JsonDocument.Parse(Text(zip, "manifest.json"));
            var package = Identity(manifest.RootElement, experimental: false);
            var counted = new List<string>();
            var generated = new List<string>();
            foreach (var file in manifest.RootElement.GetProperty("files").EnumerateArray())
            {
                string name = file.GetProperty("fileName").GetString()!;
                string part = name.TrimStart('/').Replace("#", "%23", StringComparison.Ordinal);
                var entry = zip.GetEntry(part) ?? throw new InvalidDataException($"Missing SWIX part '{part}'.");
                if (file.TryGetProperty("sha256", out var sha) && sha.ValueKind != JsonValueKind.Null)
                {
                    string hash = sha.GetString()!.ToUpperInvariant();
                    using var bytes = entry.Open();
                    if (Convert.ToHexString(SHA256.HashData(bytes)) != hash
                        || !sourceHashes.TryGetValue(hash, out int count) || count == 0)
                    {
                        throw new InvalidDataException($"SWIX source evidence does not bind '{part}'.");
                    }
                    sourceHashes[hash] = count - 1;
                    counted.Add(part);
                }
                else
                {
                    if (!part.StartsWith("contents/", StringComparison.Ordinal) || !part.EndsWith(".vstman", StringComparison.Ordinal))
                    {
                        throw new InvalidDataException($"Unsupported SWIX generated part '{part}'.");
                    }
                    generated.Add(part);
                }
            }
            if (sourceHashes.Values.Any(count => count != 0))
            {
                throw new InvalidDataException("SWIX file-list and authored manifest multiplicities differ.");
            }
            var evidence = new SwixSizeEvidence(VsixProducers.Swix11286, package,
                VsixSizeProfile.ReadArchive(archive), counted, generated, HasAuthoredInstallSizes: false);
            using var catalog = JsonDocument.Parse(File.ReadAllText(Path.ChangeExtension(archive, ".json")));
            var declared = catalog.RootElement.GetProperty("packages").EnumerateArray()
                .Single(value => value.GetProperty("type").GetString() == "Vsix");
            if (Identity(declared, experimental: false) != package)
            {
                throw new InvalidDataException("SWIX catalog package identity does not match its archive.");
            }
            VsixSizeProfile.Validate(evidence,
            [
                new(package, archive, "/installSizes/targetDrive", manifest.RootElement.GetProperty("installSizes").GetProperty("targetDrive").GetInt64()),
                new(package, Path.ChangeExtension(archive, ".json"), "/packages/0/installSizes/targetDrive", declared.GetProperty("installSizes").GetProperty("targetDrive").GetInt64()),
                new(package, Path.ChangeExtension(archive, ".json"), "/packages/0/payloads/0/size", declared.GetProperty("payloads")[0].GetProperty("size").GetInt64()),
            ]);
            string[] aliases = Directory.GetFiles(spec.ArtifactRoot, Path.GetFileName(archive), SearchOption.AllDirectories)
                .Where(path => Hash(path) == evidence.ProducedArchive.Sha256).Select(path => Path.GetRelativePath(spec.ArtifactRoot, path)).ToArray();
            if (aliases.Length == 0)
            {
                throw new InvalidDataException($"SWIX package was not materialized in the publication tree: {archive}");
            }
            records.Add(new SwixRecord(evidence.ProducedArchive.Sha256, aliases, evidence,
                sources.Select(path => new Source(Path.GetFullPath(path), Hash(path))).Append(new Source(fileList, Hash(fileList))).ToArray()));
        }
        if (records.Count == 0)
        {
            throw new InvalidDataException("No SWIX producer evidence was captured.");
        }
        File.WriteAllText(output, JsonSerializer.Serialize(capture with { Swix = records.ToArray() }, Json));
        Console.WriteLine($"PRODUCER_CAPTURE sdk={capture.Sdk.Length} swix={records.Count}");
    }

    internal static Capture Read(string path) =>
        JsonSerializer.Deserialize<Capture>(File.ReadAllText(path), Json)!;

    internal static VsixPackageIdentity Identity(JsonElement value, bool experimental) =>
        new(value.GetProperty("id").GetString()!, value.GetProperty("version").GetString()!,
            value.Optional("productArch"), value.Optional("language"), experimental);

    private static string? Optional(this JsonElement value, string name) =>
        value.TryGetProperty(name, out var property) ? property.GetString() : null;

    internal static string Text(ZipArchive archive, string name)
    {
        using var reader = new StreamReader((archive.GetEntry(name)
            ?? throw new InvalidDataException($"Missing producer metadata '{name}'.")).Open());
        return reader.ReadToEnd().TrimStart('\uFEFF');
    }

    internal static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static string Argument(string[] arguments, string name)
    {
        var matches = Enumerable.Range(0, arguments.Length).Where(index => arguments[index] == name).ToArray();
        if (matches.Length != 1 || matches[0] + 1 == arguments.Length)
        {
            throw new InvalidDataException($"Missing or repeated producer argument '{name}'.");
        }
        return arguments[matches[0] + 1];
    }

    internal sealed record Capture(string ArtifactRoot, SdkRecord[] Sdk, SwixRecord[]? Swix = null);
    internal sealed record SdkRecord(string RelativePath, string SourceHash, string ToolHash,
        VssdkSizeEvidence Sdk, VsixDirectoryEvidence Directory);
    internal sealed record SwixRecord(string SourceHash, string[] Aliases, SwixSizeEvidence Evidence, Source[] Sources);
    internal sealed record Source(string Path, string Hash);
}
