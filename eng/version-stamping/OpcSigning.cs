// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

internal static class OpcSigning
{
    private static readonly Dictionary<string, Evidence> s_verified = new(StringComparer.Ordinal);

    public static Evidence? Verify(ZipArchive archive, byte[] bytes, string[] parts,
        IReadOnlyDictionary<string, ArtifactInventory.Artifact> before,
        IReadOnlyDictionary<string, VsixComparison.Container> containers)
    {
        var relationships = archive.GetEntry("_rels/.rels");
        if (relationships is null)
        {
            return null;
        }
        using (var stream = relationships.Open())
        using (var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null }))
        {
            var xml = XDocument.Load(reader);
            XNamespace ns = "http://schemas.openxmlformats.org/package/2006/relationships";
            if (!xml.Descendants(ns + "Relationship").Any(element => (string?)element.Attribute("Type")
                == "http://schemas.openxmlformats.org/package/2006/relationships/digital-signature/origin"))
            {
                return null;
            }
        }

        string key = JsonSerializer.Serialize(parts);
        if (!containers.TryGetValue(key, out var original))
        {
            throw new InvalidDataException("OPC signing has no original container evidence.");
        }
        string hash = Convert.ToHexString(SHA256.HashData(bytes));
        if (hash == original.Hash)
        {
            return null;
        }
        string cacheKey = original.Hash + ":" + hash;
        if (s_verified.TryGetValue(cacheKey, out var cached))
        {
            return cached;
        }
        string contentTypes = Metadata("[Content_Types].xml")
            ?? throw new InvalidDataException("The original OPC content-types evidence is missing.");
        string? rootRelationships = Metadata("_rels/.rels");
        string scratch = Directory.CreateTempSubdirectory("versionstamp-opc-").FullName;
        try
        {
            string package = Path.Combine(scratch, "package.vsix");
            string request = Path.Combine(scratch, "request.json");
            string response = Path.Combine(scratch, "response.json");
            File.WriteAllBytes(package, bytes);
            File.WriteAllText(request, JsonSerializer.Serialize(new
            {
                Archive = package,
                ArchiveHash = hash,
                BeforeContentTypes = contentTypes,
                BeforeRelationships = rootRelationships,
                BeforeEntries = original.Entries.Select(entry => entry.Name).ToArray(),
            }));
            string desktop = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
                @"WindowsPowerShell\v1.0\powershell.exe");
            string supportDirectory = Path.GetDirectoryName(typeof(OpcSigning).Assembly.Location)
                ?? throw new InvalidOperationException("OPC verification requires a file-backed host assembly.");
            var start = new ProcessStartInfo(desktop)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            foreach (string argument in new[]
            {
                "-NoProfile", "-NonInteractive", "-File", Path.Combine(supportDirectory, "Invoke-DesktopEvidence.ps1"),
                "-WorkerScript", Path.Combine(supportDirectory, "VerifyOpcSignature.ps1"),
                "-CommandsFile", request, "-OutputDirectory", Path.Combine(scratch, "worker"), "-EvidenceFile", response,
            })
            {
                start.ArgumentList.Add(argument);
            }
            start.Environment["PSModulePath"] = Path.Combine(Path.GetDirectoryName(desktop)!, "Modules");
            using var process = Process.Start(start) ?? throw new IOException("Cannot start OPC signature verification.");
            var output = process.StandardOutput.ReadToEndAsync();
            var errors = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(240_000))
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit();
                throw new TimeoutException("OPC signature verification timed out.");
            }
            string stdout = output.GetAwaiter().GetResult();
            string stderr = errors.GetAwaiter().GetResult();
            if (process.ExitCode != 0)
            {
                throw new InvalidDataException($"OPC signature verification failed: {stdout}{stderr}");
            }
            var evidence = JsonSerializer.Deserialize<Evidence>(File.ReadAllText(response))
                ?? throw new InvalidDataException("OPC verification did not return evidence.");
            if (evidence.ArchiveHash != hash || evidence.Signers.Length == 0
                || evidence.SignatureEntries.Distinct(StringComparer.Ordinal).Count() != evidence.SignatureEntries.Length
                || evidence.SignatureEntries.Any(name => archive.GetEntry(name) is null
                    || original.Entries.Any(entry => entry.Name == name))
                || evidence.MetadataEntries.Any(name => Metadata(name) is null))
            {
                throw new InvalidDataException("OPC signature evidence does not bind this archive and its original metadata.");
            }
            foreach (string signer in evidence.Signers)
            {
                Console.WriteLine($"OPC_SIGNATURE Trusted {key}: {signer}");
            }
            s_verified.Add(cacheKey, evidence);
            return evidence;
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
        }

        string? Metadata(string name) =>
            before.TryGetValue(JsonSerializer.Serialize((string[])[.. parts, name]), out var artifact)
                ? artifact.ComparisonMetadata : null;
    }

    internal sealed record Evidence(string ArchiveHash, string[] SignatureEntries, string[] MetadataEntries, string[] Signers);
}
