// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

internal static class ExactPayloadSizes
{
    public static void Refresh(string insertionRoot, string boundPath, string report)
    {
        var bound = JsonSerializer.Deserialize<ProducerBindings.Bound>(File.ReadAllText(boundPath), ProducerEvidence.Json)!;
        string directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(insertionRoot)) + Path.DirectorySeparatorChar;
        var lengths = new Dictionary<string, long>(StringComparer.Ordinal);
        var changes = new List<object>();
        foreach (var binding in bound.Bindings.Where(binding => binding.Origin.Kind == "Swix" && binding.Parts.Length == 1))
        {
            string payload = ProducerBindings.Resolve(bound.Capture.ArtifactRoot, binding.Parts[0]);
            if (!payload.StartsWith(directory, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            string source = Path.ChangeExtension(payload, ".json");
            var catalog = JsonNode.Parse(File.ReadAllText(source))!;
            var packages = catalog["packages"]!.AsArray();
            if (packages.Count != 1)
            {
                throw new InvalidDataException("Exact-size source must be the producer's single-package catalog.");
            }
            var package = packages[0]!;
            var expected = bound.Capture.Swix![binding.Origin.Index].Evidence.Package;
            using var document = JsonDocument.Parse(package.ToJsonString());
            if (ProducerEvidence.Identity(document.RootElement, binding.Origin.Experimental) != expected
                || package["payloads"]!.AsArray().Count != 1
                || package["payloads"]![0]!["fileName"]!.GetValue<string>() != Path.GetFileName(payload))
            {
                throw new InvalidDataException("Exact-size source does not match captured producer identity and payload.");
            }
            long current = new FileInfo(payload).Length;
            long previous = package["payloads"]![0]!["size"]!.GetValue<long>();
            lengths.Add(Path.GetFileName(payload), current);
            if (previous == current)
            {
                continue;
            }
            package["payloads"]![0]!["size"] = current;
            string temporary = source + ".size-" + Guid.NewGuid().ToString("N");
            try
            {
                File.WriteAllText(temporary, catalog.ToJsonString(new JsonSerializerOptions { WriteIndented = true }),
                    new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                File.SetAttributes(source, File.GetAttributes(source) & ~FileAttributes.ReadOnly);
                File.Move(temporary, source, overwrite: true);
            }
            finally
            {
                if (File.Exists(temporary))
                {
                    File.Delete(temporary);
                }
            }
            changes.Add(new { source, payload, previous, current });
        }
        if (lengths.Count == 0)
        {
            throw new InvalidDataException("No qualified exact-length insertion payloads were found.");
        }
        ArtifactInventory.Write(report, new { success = true, lengths, changes });
        Console.WriteLine($"EXACT_PAYLOAD_SIZES checked={lengths.Count} refreshed={changes.Count}");
    }
}
