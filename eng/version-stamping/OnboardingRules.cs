// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json;
using VersionStamp.Onboarding;

internal sealed class OnboardingRules
{
    private readonly Dictionary<string, Proof> _fields = new(StringComparer.Ordinal);

    public static OnboardingRules Load(string inventory, IEnumerable<ArtifactInventory.Artifact> artifacts,
        IReadOnlyList<VsixComparison.Container> containers)
    {
        var result = new OnboardingRules();
        var bound = ProducerBindings.Read(inventory);
        if (bound is null)
        {
            return result;
        }
        var bindings = bound.Bindings.ToDictionary(binding => Key(binding.Parts), StringComparer.Ordinal);
        var raw = containers.ToDictionary(container => Key(container.Parts), StringComparer.Ordinal);
        foreach (string path in bindings.Keys)
        {
            if (!raw.ContainsKey(path))
            {
                throw new InvalidDataException($"A producer-bound archive disappeared: {path}");
            }
        }
        var groups = bindings.ToDictionary(pair => pair.Key,
            pair => new Group(pair.Value, raw[pair.Key]), StringComparer.Ordinal);
        foreach (var artifact in artifacts.Where(artifact => artifact.ComparisonMetadata is not null))
        {
            string name = artifact.Parts[^1].Replace('\\', '/');
            if (Path.GetExtension(name) is not (".json" or ".vsmand" or ".vsman"))
            {
                continue;
            }
            using var document = JsonDocument.Parse(artifact.ComparisonMetadata!.TrimStart('\uFEFF'));
            var root = document.RootElement;
            if (artifact.Parts.Length > 1 && groups.TryGetValue(Key(artifact.Parts[..^1]), out var owner))
            {
                if (name == "manifest.json" && IsVsix(root))
                {
                    Collect(owner, root, "", embedded: true);
                }
                else if (name == "catalog.json" && root.TryGetProperty("packages", out var packages))
                {
                    int index = 0;
                    foreach (var package in packages.EnumerateArray())
                    {
                        if (IsVsix(package))
                        {
                            Collect(owner, package, "/packages/" + index, embedded: false);
                        }
                        index++;
                    }
                }
            }
            else if (artifact.Parts.Length == 1 && root.TryGetProperty("packages", out var packages))
            {
                int index = 0;
                foreach (var package in packages.EnumerateArray())
                {
                    if (IsVsix(package) && package.TryGetProperty("payloads", out var payloads))
                    {
                        if (payloads.GetArrayLength() != 1)
                        {
                            throw new InvalidDataException("Unsupported producer package payload multiplicity.");
                        }
                        string payload = payloads[0].GetProperty("fileName").GetString()!;
                        if (payload.Contains('\\') || payload.Contains('/') || payload is "." or "..")
                        {
                            throw new InvalidDataException("Unqualified producer payload filename.");
                        }
                        string path = Path.Combine(Path.GetDirectoryName(artifact.Parts[0])!, payload);
                        if (groups.TryGetValue(Key([path]), out var group))
                        {
                            Collect(group, package, "/packages/" + index, embedded: false);
                        }
                    }
                    index++;
                }
            }

            void Collect(Group group, JsonElement package, string prefix, bool embedded)
            {
                var origin = group.Binding.Origin;
                var expected = origin.Kind == "Vssdk"
                    ? bound.Capture.Sdk[origin.Index].Sdk.Package
                    : bound.Capture.Swix![origin.Index].Evidence.Package;
                expected = expected with { IsExperimental = origin.Experimental };
                var actual = ProducerEvidence.Identity(package, origin.Experimental);
                if (actual.Id != expected.Id || actual.Version != expected.Version || actual.Language != expected.Language
                    || ((!embedded || package.TryGetProperty("productArch", out _)) && actual.ProductArchitecture != expected.ProductArchitecture))
                {
                    throw new InvalidDataException($"Producer package association does not match {Key(artifact.Parts)}{prefix}.");
                }
                string documentName = Key(artifact.Parts);
                if (package.TryGetProperty("installSizes", out var sizes) && sizes.TryGetProperty("targetDrive", out var target))
                {
                    group.Sizes.Add(new(expected, documentName, prefix + "/installSizes/targetDrive", target.GetInt64()));
                }
                if (package.TryGetProperty("payloads", out var payloads))
                {
                    for (int index = 0; index < payloads.GetArrayLength(); index++)
                    {
                        group.Sizes.Add(new(expected, documentName, prefix + "/payloads/" + index + "/size",
                            payloads[index].GetProperty("size").GetInt64()));
                    }
                }
                if (package.TryGetProperty("extensionDir", out var directory) && origin.Kind == "Vssdk")
                {
                    group.Directories.Add(new(expected, documentName, prefix + "/extensionDir", directory.GetString()!));
                }
            }
        }
        foreach (var group in groups.Values)
        {
            var origin = group.Binding.Origin;
            ValidatedVsixSizes sizes;
            ValidatedVsixDirectory? directory = null;
            if (origin.Kind == "Vssdk")
            {
                var source = bound.Capture.Sdk[origin.Index];
                var identity = source.Sdk.Package with { IsExperimental = origin.Experimental };
                sizes = VsixSizeProfile.Validate(source.Sdk with { Package = identity }, group.Sizes);
                directory = VsixDirectoryProfile.Validate(source.Directory with { Package = identity }, group.Directories);
            }
            else
            {
                var source = bound.Capture.Swix![origin.Index].Evidence;
                var identity = source.Package with { IsExperimental = origin.Experimental };
                var archive = new VsixArchiveFacts(group.Raw.Length, group.Raw.Hash,
                    group.Raw.Entries.Select(entry => new VsixArchiveEntry(entry.Name, entry.Length)).ToArray());
                sizes = VsixSizeProfile.Validate(source with { Package = identity, ProducedArchive = archive }, group.Sizes);
            }
            foreach (var field in group.Sizes)
            {
                result._fields.Add(field.Document + field.JsonPointer, new Proof(sizes, null));
            }
            foreach (var field in group.Directories)
            {
                result._fields.Add(field.Document + field.JsonPointer, new Proof(null, directory));
            }
        }
        ArtifactInventory.Write(inventory + ".producer-validation.json", new
        {
            success = true,
            archives = groups.Count,
            sizeFields = groups.Values.Sum(group => group.Sizes.Count),
            directoryFields = groups.Values.Sum(group => group.Directories.Count),
        });
        return result;
    }

    public bool Compare(OnboardingRules candidate, string key, string pointer, List<string> accepted)
    {
        string field = key + pointer;
        if (!_fields.TryGetValue(field, out var reference) || !candidate._fields.TryGetValue(field, out var current))
        {
            return false;
        }
        if (reference.Size is { } before && current.Size is { } after)
        {
            VsixSizeProfile.Compare(before, after);
            accepted.Add($"{field}: producer-derived size independently validated on both builds ({before.Producer}).");
            return true;
        }
        if (reference.Directory is { } left && current.Directory is { } right)
        {
            VsixDirectoryProfile.Compare(left, right);
            accepted.Add($"{field}: package-scoped SDK allocation independently validated on both builds.");
            return true;
        }
        throw new InvalidDataException("Producer field roles differ across the comparison.");
    }

    private static bool IsVsix(JsonElement value) =>
        value.TryGetProperty("type", out var type) && type.GetString() == "Vsix";

    private static string Key(string[] parts) => JsonSerializer.Serialize(parts);

    private sealed record Proof(ValidatedVsixSizes? Size, ValidatedVsixDirectory? Directory);
    private sealed class Group(ProducerBindings.Binding binding, VsixComparison.Container raw)
    {
        public ProducerBindings.Binding Binding { get; } = binding;
        public VsixComparison.Container Raw { get; } = raw;
        public List<VsixSizeOccurrence> Sizes { get; } = [];
        public List<VsixDirectoryOccurrence> Directories { get; } = [];
    }
}
