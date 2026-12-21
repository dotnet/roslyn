// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml;
using System.Xml.Linq;

internal static class ProducerBindings
{
    public static void Bind(string inventory, string capturePath, string output)
    {
        var capture = ProducerEvidence.Read(capturePath);
        var containers = VsixComparison.ReadContainers(inventory);
        var hashes = new Dictionary<string, Origin>(StringComparer.Ordinal);
        for (int i = 0; i < capture.Sdk.Length; i++)
        {
            var source = capture.Sdk[i];
            string original = Resolve(capture.ArtifactRoot, source.RelativePath);
            if (ProducerEvidence.Hash(original) != source.SourceHash)
            {
                throw new InvalidDataException($"Producer source changed before binding: {source.RelativePath}");
            }
            Add(source.SourceHash, new Origin("Vssdk", i, source.Sdk.Package.IsExperimental));
            foreach (var candidate in containers.Where(container => container.Parts.Length == 1
                && Path.GetFileName(container.Parts[0]) == Path.GetFileName(source.RelativePath)
                && container.Hash != source.SourceHash))
            {
                string path = Resolve(capture.ArtifactRoot, candidate.Parts[0]);
                if (ProducerEvidence.Hash(path) != candidate.Hash)
                {
                    throw new InvalidDataException("Derived SDK archive changed before binding.");
                }
                ValidateInsertionAlias(original, path);
                Add(candidate.Hash, new Origin("Vssdk", i, Experimental: false));
            }
        }
        var swix = capture.Swix ?? [];
        for (int i = 0; i < swix.Length; i++)
        {
            Add(swix[i].SourceHash, new Origin("Swix", i, swix[i].Evidence.Package.IsExperimental));
        }
        var bindings = containers.Where(container => hashes.ContainsKey(container.Hash))
            .Select(container => new Binding(container.Parts, container.Hash, hashes[container.Hash])).ToArray();
        if (bindings.Length == 0
            || capture.Sdk.Where((_, index) => !bindings.Any(binding => binding.Origin.Kind == "Vssdk" && binding.Origin.Index == index)).Any()
            || swix.Where((_, index) => !bindings.Any(binding => binding.Origin.Kind == "Swix" && binding.Origin.Index == index)).Any())
        {
            throw new InvalidDataException("Producer evidence does not bind every declared SDK/SWIX source.");
        }
        File.WriteAllText(output, JsonSerializer.Serialize(new Bound(capture, bindings), ProducerEvidence.Json));
        Console.WriteLine($"PRODUCER_BINDINGS archives={bindings.Length}");

        void Add(string hash, Origin origin)
        {
            if (hashes.TryGetValue(hash, out var existing) && existing != origin)
            {
                throw new InvalidDataException("Ambiguous producer provenance for an archive.");
            }
            hashes[hash] = origin;
        }
    }

    internal static Bound? Read(string inventory)
    {
        string path = inventory + ".producers.json";
        return File.Exists(path)
            ? JsonSerializer.Deserialize<Bound>(File.ReadAllText(path), ProducerEvidence.Json)!
            : null;
    }

    internal static string Resolve(string root, string relative)
    {
        string directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
        string path = Path.GetFullPath(Path.Combine(directory, relative));
        if (!path.StartsWith(directory, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"Producer path escapes its artifact root: {relative}");
        }
        return path;
    }

    private static void ValidateInsertionAlias(string originalPath, string candidatePath)
    {
        using var original = ZipFile.OpenRead(originalPath);
        using var candidate = ZipFile.OpenRead(candidatePath);
        var expected = original.Entries.ToDictionary(entry => entry.FullName, StringComparer.Ordinal);
        var actual = candidate.Entries.ToDictionary(entry => entry.FullName, StringComparer.Ordinal);
        if (!expected.Keys.Order(StringComparer.Ordinal).SequenceEqual(actual.Keys.Order(StringComparer.Ordinal)))
        {
            throw new InvalidDataException("Insertion conversion changed SDK archive contents.");
        }
        string xml = ProducerEvidence.Text(original, "extension.vsixmanifest");
        var transformed = Xml(xml);
        XNamespace ns = "http://schemas.microsoft.com/developer/vsx-schema/2011";
        var installation = transformed.Root?.Element(ns + "Installation")
            ?? throw new InvalidDataException("Missing SDK installation declaration.");
        installation.Attribute("Experimental")?.Remove();
        installation.SetAttributeValue("SystemComponent", true);
        string currentXml = ProducerEvidence.Text(candidate, "extension.vsixmanifest");
        if (!XNode.DeepEquals(transformed, Xml(currentXml)))
        {
            throw new InvalidDataException("Unqualified SDK insertion XML transformation.");
        }
        var manifest = JsonNode.Parse(ProducerEvidence.Text(original, "manifest.json"))!;
        byte[] xmlBytes;
        using (var memory = new MemoryStream())
        {
            using var stream = actual["extension.vsixmanifest"].Open();
            stream.CopyTo(memory);
            xmlBytes = memory.ToArray();
        }
        var file = manifest["files"]!.AsArray().Single(item => item!["fileName"]!.GetValue<string>() == "/extension.vsixmanifest")!;
        file["sha256"] = Convert.ToHexString(SHA256.HashData(xmlBytes));
        if (!JsonNode.DeepEquals(manifest, JsonNode.Parse(ProducerEvidence.Text(candidate, "manifest.json"))))
        {
            throw new InvalidDataException("Insertion conversion changed SDK declarations outside the XML checksum.");
        }
        foreach (var (name, entry) in expected)
        {
            if (entry.ExternalAttributes != actual[name].ExternalAttributes)
            {
                throw new InvalidDataException($"Insertion conversion changed attributes: {name}");
            }
            if (name is "extension.vsixmanifest" or "manifest.json")
            {
                continue;
            }
            using var left = entry.Open();
            using var right = actual[name].Open();
            if (SHA256.HashData(left).SequenceEqual(SHA256.HashData(right)))
            {
                continue;
            }
            if ((name == "[Content_Types].xml" || name.Contains("_rels/", StringComparison.Ordinal))
                && XNode.DeepEquals(Xml(ProducerEvidence.Text(original, name)), Xml(ProducerEvidence.Text(candidate, name))))
            {
                continue;
            }
            throw new InvalidDataException($"Insertion conversion changed an SDK payload: {name}");
        }
    }

    private static XDocument Xml(string text)
    {
        using var reader = XmlReader.Create(new StringReader(text),
            new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, IgnoreWhitespace = true });
        return XDocument.Load(reader);
    }

    internal sealed record Origin(string Kind, int Index, bool Experimental);
    internal sealed record Binding(string[] Parts, string SourceHash, Origin Origin);
    internal sealed record Bound(ProducerEvidence.Capture Capture, Binding[] Bindings);
}
