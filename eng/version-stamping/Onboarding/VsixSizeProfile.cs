// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace VersionStamp.Onboarding;

public static class VsixSizeProfile
{
    public static VsixArchiveFacts ReadArchive(string path)
    {
        using var stream = File.OpenRead(path);
        string hash = Convert.ToHexString(SHA256.HashData(stream));
        stream.Position = 0;
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        return new VsixArchiveFacts(stream.Length, hash,
            archive.Entries.Select(entry => new VsixArchiveEntry(entry.FullName, entry.Length)).ToArray());
    }

    public static ValidatedVsixSizes Validate(
        VssdkSizeEvidence evidence,
        IReadOnlyList<VsixSizeOccurrence> occurrences)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        if (evidence.Producer != VsixProducers.Vssdk181590
            || evidence.IsUpdate != false || evidence.HasResourcePackages != false
            || evidence.HasExternalComponentManifest != false)
        {
            throw new InvalidDataException("The VSSDK size profile requires captured fresh, single-package, generated-catalog inputs.");
        }
        var entries = Entries(evidence.PreMetadataArchive);
        if (!entries.ContainsKey("extension.vsixmanifest") || entries.ContainsKey("manifest.json")
            || entries.ContainsKey("catalog.json"))
        {
            throw new InvalidDataException("The VSSDK archive must be captured before generated metadata is embedded.");
        }
        long payload = 0;
        foreach (var entry in entries.Values.Where(entry => !Infrastructure(entry.Name)))
        {
            payload = checked(payload + entry.Length);
        }
        using var catalog = JsonDocument.Parse(evidence.ProvisionalCatalogJson);
        using var manifest = JsonDocument.Parse(evidence.ProvisionalManifestJson);
        ValidateJson(catalog.RootElement);
        ValidateJson(manifest.RootElement);
        if (catalog.RootElement.GetProperty("manifestVersion").GetString() != "1.1")
        {
            throw new InvalidDataException("Unsupported provisional SDK catalog schema.");
        }
        var packages = catalog.RootElement.GetProperty("packages").EnumerateArray()
            .Where(package => package.TryGetProperty("type", out var type) && type.GetString() == "Vsix").ToArray();
        if (packages.Length != 1)
        {
            throw new InvalidDataException("The provisional SDK catalog must contain exactly one VSIX package.");
        }
        ValidateIdentity(packages[0], evidence.Package, architectureRequired: true);
        ValidateIdentity(manifest.RootElement, evidence.Package, architectureRequired: false);
        long initialDownload = checked(evidence.PreMetadataArchive.Length + 4096);
        var payloads = packages[0].GetProperty("payloads");
        if (payloads.GetArrayLength() != 1
            || payloads[0].GetProperty("size").GetInt64() != initialDownload
            || TargetDrive(packages[0]) != payload)
        {
            throw new InvalidDataException("The provisional catalog does not describe the captured SDK input stage.");
        }
        // The producer accounts for UTF-16 String.Length, not UTF-8 serialization bytes.
        long catalogCharacters = evidence.ProvisionalCatalogJson.Length;
        if (TargetDrive(manifest.RootElement) != checked(payload + catalogCharacters))
        {
            throw new InvalidDataException("The provisional manifest does not describe the post-catalog size stage.");
        }
        var result = new ValidatedVsixSizes(evidence.Producer, evidence.Package,
            checked(initialDownload + catalogCharacters + evidence.ProvisionalManifestJson.Length),
            checked(payload + catalogCharacters + evidence.ProvisionalManifestJson.Length));
        ValidateOccurrences(result, occurrences);
        return result;
    }

    public static ValidatedVsixSizes Validate(
        SwixSizeEvidence evidence,
        IReadOnlyList<VsixSizeOccurrence> occurrences)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        ArgumentNullException.ThrowIfNull(evidence.CountedFiles);
        ArgumentNullException.ThrowIfNull(evidence.GeneratedFiles);
        if (evidence.Producer != VsixProducers.Swix11286 || evidence.HasAuthoredInstallSizes != false)
        {
            throw new InvalidDataException("The SWIX file-package profile requires captured automatic install-size authoring.");
        }
        var entries = Entries(evidence.ProducedArchive);
        if (!entries.Remove("manifest.json") || entries.ContainsKey("catalog.json") || evidence.CountedFiles.Count == 0)
        {
            throw new InvalidDataException("The SWIX profile requires current file-package archive facts and counted file inputs.");
        }
        long footprint = 0;
        foreach (string name in evidence.CountedFiles)
        {
            footprint = checked(footprint + Consume(name, generated: false).Length);
        }
        foreach (string name in evidence.GeneratedFiles)
        {
            Consume(name, generated: true);
        }
        if (entries.Values.Any(entry => !Infrastructure(entry.Name)))
        {
            throw new InvalidDataException("SWIX source evidence does not classify every packaged file.");
        }
        var result = new ValidatedVsixSizes(evidence.Producer, evidence.Package, evidence.ProducedArchive.Length, footprint);
        ValidateOccurrences(result, occurrences);
        return result;

        VsixArchiveEntry Consume(string name, bool generated)
        {
            // Template generation uses a different content-root spelling than authored files.
            string prefix = generated ? "contents/" : "Contents/";
            if (string.IsNullOrEmpty(name) || !name.StartsWith(prefix, StringComparison.Ordinal)
                || !entries.Remove(name, out var entry))
            {
                throw new InvalidDataException($"Missing, duplicate, or unsupported SWIX source entry '{name}'.");
            }
            return entry;
        }
    }

    public static void Compare(ValidatedVsixSizes reference, ValidatedVsixSizes candidate)
    {
        ArgumentNullException.ThrowIfNull(reference);
        ArgumentNullException.ThrowIfNull(candidate);
        if (reference.Package != candidate.Package || reference.Producer != candidate.Producer)
        {
            throw new InvalidDataException("Size comparison requires the same package variant and producer recipe.");
        }
    }

    private static Dictionary<string, VsixArchiveEntry> Entries(VsixArchiveFacts archive)
    {
        ArgumentNullException.ThrowIfNull(archive);
        ArgumentNullException.ThrowIfNull(archive.Entries);
        if (archive.Length <= 0 || archive.Sha256 is not { Length: 64 } || !archive.Sha256.All(char.IsAsciiHexDigit))
        {
            throw new InvalidDataException("Archive evidence requires a positive raw length and SHA256 binding.");
        }
        var entries = new Dictionary<string, VsixArchiveEntry>(StringComparer.Ordinal);
        foreach (var entry in archive.Entries)
        {
            ArgumentNullException.ThrowIfNull(entry);
            ArgumentNullException.ThrowIfNull(entry.Name);
            string[] parts = entry.Name.Split('/');
            if (entry.Length < 0 || string.IsNullOrEmpty(entry.Name) || entry.Name.Contains('\\')
                || parts.Any(part => !SafeComponent(part))
                || parts.Take(parts.Length - 1).Any(string.IsNullOrEmpty)
                || !entries.TryAdd(entry.Name, entry))
            {
                throw new InvalidDataException($"Invalid or duplicate archive entry '{entry.Name}'.");
            }
            if (parts[^1].Length == 0 && entry.Length != 0)
            {
                throw new InvalidDataException($"Directory entry '{entry.Name}' has nonzero length.");
            }
        }
        return entries;
    }

    private static bool SafeComponent(string component)
    {
        string decoded = Uri.UnescapeDataString(component);
        return decoded is not ("." or "..")
            && !decoded.Any(c => char.IsControl(c) || c is ':' or '/' or '\\' or '%');
    }

    private static bool Infrastructure(string name) =>
        name == "[Content_Types].xml" || name.StartsWith("_rels/", StringComparison.Ordinal)
        || name.Contains("/_rels/", StringComparison.Ordinal);

    private static void ValidateJson(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in value.EnumerateObject())
            {
                if (!names.Add(property.Name))
                {
                    throw new InvalidDataException($"Duplicate producer metadata property '{property.Name}'.");
                }
                ValidateJson(property.Value);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray())
            {
                ValidateJson(item);
            }
        }
    }

    private static void ValidateIdentity(JsonElement package, VsixPackageIdentity identity, bool architectureRequired)
    {
        ArgumentNullException.ThrowIfNull(identity);
        if (string.IsNullOrWhiteSpace(identity.Id) || string.IsNullOrWhiteSpace(identity.Version)
            || package.GetProperty("id").GetString() != identity.Id
            || package.GetProperty("version").GetString() != identity.Version
            || !package.TryGetProperty("type", out var type) || type.GetString() != "Vsix"
            || ((architectureRequired || package.TryGetProperty("productArch", out _))
                && Optional("productArch") != identity.ProductArchitecture)
            || Optional("language") != identity.Language)
        {
            throw new InvalidDataException("Producer metadata does not match the expected package identity.");
        }

        string? Optional(string name) =>
            package.TryGetProperty(name, out var property) ? property.GetString() : null;
    }

    private static long TargetDrive(JsonElement package) =>
        package.GetProperty("installSizes").GetProperty("targetDrive").GetInt64();

    private static void ValidateOccurrences(ValidatedVsixSizes result, IReadOnlyList<VsixSizeOccurrence> occurrences)
    {
        ArgumentNullException.ThrowIfNull(occurrences);
        ArgumentNullException.ThrowIfNull(result.Package);
        if (string.IsNullOrWhiteSpace(result.Package.Id) || string.IsNullOrWhiteSpace(result.Package.Version))
        {
            throw new InvalidDataException("A package identity and final version are required.");
        }
        var locations = new HashSet<(string Document, string Pointer)>();
        bool download = false;
        bool footprint = false;
        foreach (var occurrence in occurrences)
        {
            ArgumentNullException.ThrowIfNull(occurrence);
            if (occurrence.Package != result.Package || string.IsNullOrWhiteSpace(occurrence.Document)
                || string.IsNullOrEmpty(occurrence.JsonPointer) || !occurrence.JsonPointer.StartsWith("/", StringComparison.Ordinal)
                || !locations.Add((occurrence.Document, occurrence.JsonPointer)))
            {
                throw new InvalidDataException("Size occurrences require the same package and unique metadata field locations.");
            }
            long expected;
            if (VsixMetadataFields.PayloadSize(occurrence.JsonPointer))
            {
                expected = result.DownloadSize;
                download = true;
            }
            else if (VsixMetadataFields.TargetDrive(occurrence.JsonPointer))
            {
                expected = result.TargetDriveSize;
                footprint = true;
            }
            else
            {
                throw new InvalidDataException($"Unsupported size field '{occurrence.JsonPointer}'.");
            }
            if (occurrence.Value != expected)
            {
                throw new InvalidDataException($"Incorrect producer-derived size at '{occurrence.Document}{occurrence.JsonPointer}': expected {expected}, found {occurrence.Value}.");
            }
        }
        if (!download || !footprint)
        {
            throw new InvalidDataException("Size validation requires both download and installed-footprint observations.");
        }
    }
}
