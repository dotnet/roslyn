// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

internal static class VsixComparison
{
    private const string RelationshipNamespace = "http://schemas.openxmlformats.org/package/2006/relationships";

    public static List<Container> ReadContainers(string inventory)
    {
        string path = inventory + ".containers.json";
        return File.Exists(path) ? JsonSerializer.Deserialize<List<Container>>(File.ReadAllText(path))! : [];
    }

    public static IEnumerable<string> CompareContainers(IReadOnlyList<Container> reference, IReadOnlyList<Container> stamped)
    {
        var actual = stamped.ToDictionary(container => Key(container.Parts), StringComparer.Ordinal);
        foreach (var expected in reference)
        {
            string key = Key(expected.Parts);
            if (!actual.Remove(key, out var container))
            {
                yield return $"{key}: missing raw container evidence.";
                continue;
            }
            var entries = container.Entries.ToDictionary(entry => entry.Name, StringComparer.Ordinal);
            foreach (var entry in expected.Entries)
            {
                if (!entries.Remove(entry.Name, out var current) || entry.Attributes != current.Attributes)
                {
                    yield return $"{key}: archive entry or attributes differ: {entry.Name}.";
                }
            }
            foreach (string extra in entries.Keys)
            {
                yield return $"{key}: extra archive entry: {extra}.";
            }
        }
        foreach (string extra in actual.Keys)
        {
            yield return $"{extra}: extra raw container evidence.";
        }
    }

    public static List<string> Validate(IEnumerable<ArtifactInventory.Artifact> artifacts, IReadOnlyList<Container> containers)
    {
        var files = artifacts.ToDictionary(artifact => Key(artifact.Parts), StringComparer.Ordinal);
        var archives = containers.ToDictionary(container => Key(container.Parts), StringComparer.Ordinal);
        var failures = new List<string>();
        foreach (var file in files.Values.Where(file => file.ComparisonMetadata is not null))
        {
            string name = file.Parts[^1].Replace('\\', '/');
            if (name is ("_rels/.rels" or "_rels/manifest.json.rels")
                && file.Parts.Length > 1 && Path.GetExtension(file.Parts[^2]) == ".vsix")
            {
                if (!archives.TryGetValue(Key(file.Parts[..^1]), out var archive))
                {
                    failures.Add($"{Key(file.Parts)}: missing raw container evidence for relationships.");
                    continue;
                }
                var graph = Relationships(file);
                foreach (var edge in graph)
                {
                    if (!archive.Entries.Any(entry => entry.Name == edge.Target.TrimStart('/')))
                    {
                        failures.Add($"{Key(file.Parts)}: missing relationship target {edge.Target}.");
                    }
                    if (files.Values.Any(other => other != file && other.Parts.Length == file.Parts.Length
                        && other.Parts[..^1].SequenceEqual(file.Parts[..^1]) && other.ComparisonMetadata is { } text
                        && text.Contains(edge.Id, StringComparison.Ordinal)))
                    {
                        failures.Add($"{Key(file.Parts)}: generated relationship ID has an unqualified external reference.");
                    }
                }
            }
            else if (file.Parts.Length == 1 && Path.GetExtension(name) is (".vsmand" or ".vsman"))
            {
                using var document = Parse(file.ComparisonMetadata!);
                ValidatePackageIdentities(document.RootElement);
                foreach (var package in document.RootElement.GetProperty("packages").EnumerateArray())
                {
                    if (!package.TryGetProperty("payloads", out var payloads))
                    {
                        continue;
                    }
                    foreach (var payload in payloads.EnumerateArray())
                    {
                        string payloadName = payload.GetProperty("fileName").GetString()!;
                        ValidateRelative(payloadName);
                        string path = name[..(name.LastIndexOf('/') + 1)] + payloadName;
                        string key = Key([path.Replace('/', '\\')]);
                        if (!archives.TryGetValue(key, out var target))
                        {
                            failures.Add($"{Key(file.Parts)}: missing raw payload evidence for {payloadName}.");
                            continue;
                        }
                        if (!payload.GetProperty("sha256").GetString()!.Equals(target.Hash, StringComparison.OrdinalIgnoreCase))
                        {
                            failures.Add($"{Key(file.Parts)}: stale payload SHA256 for {payloadName}.");
                        }
                        if (!payload.TryGetProperty("_buildInfo", out var build)
                            || !build.TryGetProperty("crc", out var crc)
                            || !uint.TryParse(crc.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out uint value)
                            || value != target.Crc)
                        {
                            failures.Add($"{Key(file.Parts)}: missing or stale payload CRC32 for {payloadName}.");
                        }
                    }
                }
            }
        }
        return failures;
    }

    public static bool CompareMetadata(ArtifactInventory.Artifact expected, ArtifactInventory.Artifact actual,
        bool integrityValid, List<string> failures, List<string> accepted,
        OnboardingRules referenceProducers, OnboardingRules stampedProducers)
    {
        if (expected.ComparisonMetadata is not { } left || actual.ComparisonMetadata is not { } right)
        {
            return false;
        }
        string name = expected.Parts[^1].Replace('\\', '/');
        string key = Key(expected.Parts);
        if (expected.Parts.Length > 1 && Path.GetExtension(expected.Parts[^2]) == ".vsix"
            && name is ("_rels/.rels" or "_rels/manifest.json.rels"))
        {
            var before = Relationships(expected);
            var after = Relationships(actual);
            if (!before.Select(edge => (edge.Type, edge.Target)).SequenceEqual(after.Select(edge => (edge.Type, edge.Target))))
            {
                failures.Add($"{key}: OPC relationship type, target, or multiplicity differs.");
            }
            else if (expected.Hash != actual.Hash && integrityValid)
            {
                accepted.Add($"{key}: generated relationship IDs differ; exact type/target graph validated.");
            }
            return true;
        }
        if (Path.GetExtension(name) is not (".json" or ".vsmand" or ".vsman"))
        {
            return false;
        }
        using var a = Parse(left);
        using var b = Parse(right);
        bool embedded = expected.Parts.Length > 1 && Path.GetExtension(expected.Parts[^2]) == ".vsix" && name == "manifest.json"
            && a.RootElement.TryGetProperty("type", out var type) && type.GetString() == "Vsix";
        bool catalog = a.RootElement.TryGetProperty("manifestVersion", out var version) && version.GetString() == "1.1"
            && a.RootElement.TryGetProperty("packages", out var packages) && packages.ValueKind == JsonValueKind.Array;
        if (!embedded && !catalog)
        {
            return false;
        }
        if (catalog)
        {
            ValidatePackageIdentities(a.RootElement);
            ValidatePackageIdentities(b.RootElement);
        }
        Compare(a.RootElement, b.RootElement, "");
        return true;

        void Compare(JsonElement x, JsonElement y, string pointer)
        {
            if (x.ValueKind == y.ValueKind && x.ValueKind == JsonValueKind.Object)
            {
                var properties = y.EnumerateObject().ToDictionary(property => property.Name, property => property.Value, StringComparer.Ordinal);
                foreach (var property in x.EnumerateObject())
                {
                    if (!properties.Remove(property.Name, out var value))
                    {
                        failures.Add($"{key}{pointer}/{property.Name}: missing property.");
                    }
                    else
                    {
                        Compare(property.Value, value, pointer + "/" + property.Name);
                    }
                }
                foreach (string extra in properties.Keys)
                {
                    failures.Add($"{key}{pointer}/{extra}: extra property.");
                }
            }
            else if (x.ValueKind == y.ValueKind && x.ValueKind == JsonValueKind.Array)
            {
                if (x.GetArrayLength() != y.GetArrayLength())
                {
                    failures.Add($"{key}{pointer}: array length differs.");
                    return;
                }
                for (int i = 0; i < x.GetArrayLength(); i++)
                {
                    Compare(x[i], y[i], pointer + "/" + i.ToString(CultureInfo.InvariantCulture));
                }
            }
            else if (!JsonElement.DeepEquals(x, y))
            {
                string[] segments = pointer.Split('/');
                if (integrityValid && embedded && segments is ["", "files", _, "sha256"]
                    && x.ValueKind == JsonValueKind.String && y.ValueKind == JsonValueKind.String)
                {
                    accepted.Add($"{key}{pointer}: independently validated payload SHA256 differs across compilations.");
                }
                else if (integrityValid && expected.Parts.Length == 1 && Path.GetExtension(name) is (".vsmand" or ".vsman")
                    && segments is (["", "packages", _, "payloads", _, "sha256"]
                        or ["", "packages", _, "payloads", _, "_buildInfo", "crc"])
                    && x.ValueKind == JsonValueKind.String && y.ValueKind == JsonValueKind.String)
                {
                    accepted.Add($"{key}{pointer}: independently validated raw container digest differs across builds.");
                }
                else if (!integrityValid || !referenceProducers.Compare(stampedProducers, key, pointer, accepted))
                {
                    string reason = segments[^1] switch
                    {
                        "size" or "targetDrive" => "producer size derivation is not yet qualified",
                        "extensionDir" => "producer directory-allocation evidence is required",
                        _ => "installation metadata must agree",
                    };
                    failures.Add($"{key}{pointer}: values differ; {reason}.");
                }
            }
        }
    }

    private static List<Relationship> Relationships(ArtifactInventory.Artifact artifact)
    {
        using var reader = XmlReader.Create(new StringReader(artifact.ComparisonMetadata!.TrimStart('\uFEFF')),
            new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        var xml = XDocument.Load(reader);
        XNamespace ns = RelationshipNamespace;
        if (xml.Root?.Name != ns + "Relationships" || xml.Root.Attributes().Any(attribute => !attribute.IsNamespaceDeclaration))
        {
            throw new InvalidDataException($"Unsupported OPC relationships at {Key(artifact.Parts)}.");
        }
        string expectedType = artifact.Parts[^1] == "_rels/.rels" ? "PackageRelationshipType" : "ResourceRelationshipType";
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var graph = new List<Relationship>();
        foreach (var node in xml.Root.Elements())
        {
            if (node.Name != ns + "Relationship" || node.HasElements || node.Value.Length != 0
                || node.Attributes().Any(attribute => attribute.Name.LocalName is not ("Id" or "Type" or "Target") || attribute.Name.Namespace != XNamespace.None))
            {
                throw new InvalidDataException("Unsupported OPC relationship content.");
            }
            string id = (string?)node.Attribute("Id") ?? throw new InvalidDataException("Missing relationship ID.");
            XmlConvert.VerifyNCName(id);
            if (!ids.Add(id) || id.Length != 17 || id[0] != 'R' || !id[1..].All(char.IsAsciiHexDigit))
            {
                throw new InvalidDataException("Invalid or duplicate generated relationship ID.");
            }
            string type = (string?)node.Attribute("Type") ?? throw new InvalidDataException("Missing relationship type.");
            string target = (string?)node.Attribute("Target") ?? throw new InvalidDataException("Missing relationship target.");
            if (type != expectedType || !target.StartsWith('/') || (expectedType == "PackageRelationshipType" && target != "/manifest.json"))
            {
                throw new InvalidDataException("Unsupported OPC relationship profile.");
            }
            ValidateRelative(target[1..]);
            graph.Add(new Relationship(id, type, target));
        }
        return graph.OrderBy(edge => edge.Type, StringComparer.Ordinal).ThenBy(edge => edge.Target, StringComparer.Ordinal).ToList();
    }

    private static JsonDocument Parse(string text)
    {
        var document = JsonDocument.Parse(text.TrimStart('\uFEFF'));
        Validate(document.RootElement);
        return document;

        static void Validate(JsonElement value)
        {
            if (value.ValueKind == JsonValueKind.Object)
            {
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in value.EnumerateObject())
                {
                    if (!names.Add(property.Name))
                    {
                        throw new InvalidDataException($"Duplicate installer JSON property: {property.Name}.");
                    }
                    Validate(property.Value);
                }
            }
            else if (value.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in value.EnumerateArray()) { Validate(item); }
            }
        }
    }

    private static void ValidatePackageIdentities(JsonElement root)
    {
        var identities = new HashSet<string>(StringComparer.Ordinal);
        foreach (var package in root.GetProperty("packages").EnumerateArray())
        {
            foreach (string field in new[] { "id", "version", "type" })
            {
                if (string.IsNullOrWhiteSpace(package.GetProperty(field).GetString()))
                {
                    throw new InvalidDataException($"Missing installer package {field}.");
                }
            }
            string identity = JsonSerializer.Serialize(new[]
            {
                package.GetProperty("id").GetString(), package.GetProperty("version").GetString(),
                package.GetProperty("type").GetString(),
                package.TryGetProperty("productArch", out var architecture) ? architecture.GetString() : null,
                package.TryGetProperty("language", out var language) ? language.GetString() : null,
            });
            if (!identities.Add(identity))
            {
                throw new InvalidDataException($"Duplicate installer package identity: {identity}.");
            }
        }
    }

    private static void ValidateRelative(string value)
    {
        if (value.IndexOfAny(['\\', ':', '%', '?', '#']) >= 0 || value.Split('/').Any(segment => segment is "" or "." or ".."))
        {
            throw new InvalidDataException($"Invalid package-relative target: {value}.");
        }
    }

    private static string Key(string[] parts) => JsonSerializer.Serialize(parts);

    internal sealed record Container(string[] Parts, string Hash, long Length, uint Crc, Entry[] Entries,
        OpcSigning.Evidence? Signing = null);
    internal sealed record Entry(string Name, long Length, long CompressedLength, int Attributes);
    private sealed record Relationship(string Id, string Type, string Target);
}
