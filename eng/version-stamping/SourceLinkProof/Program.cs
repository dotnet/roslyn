// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Buffers.Binary;
using System.IO.Compression;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

if (args is ["expand-packages", var packageRoot, var expandedRoot, var expansionReport])
{
    Require(!Directory.Exists(expandedRoot), "Expanded output already exists.");
    Directory.CreateDirectory(expandedRoot);
    var leaves = new List<object>();
    var containers = new List<object>();
    var expandedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    foreach (var file in Directory.EnumerateFiles(packageRoot, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
    {
        Expand(File.ReadAllBytes(file), [Path.GetRelativePath(packageRoot, file)]);
    }
    File.WriteAllText(expansionReport, JsonSerializer.Serialize(new { containers, leaves },
        new JsonSerializerOptions { WriteIndented = true }));
    Console.WriteLine($"EXPANDED_PACKAGES containers={containers.Count} leaves={leaves.Count}");
    return;

    void Expand(byte[] content, string[] parts)
    {
        Require(parts.Length <= 12, "Unexpected container depth.");
        string extension = Path.GetExtension(parts[^1]).ToLowerInvariant();
        if (extension is ".nupkg" or ".vsix" or ".zip")
        {
            containers.Add(new { parts, hash = Convert.ToHexString(SHA256.HashData(content)), length = content.Length });
            using var archive = new ZipArchive(new MemoryStream(content), ZipArchiveMode.Read);
            foreach (var entry in archive.Entries.OrderBy(e => e.FullName, StringComparer.Ordinal))
            {
                if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\')) continue;
                using var input = entry.Open();
                using var output = new MemoryStream();
                input.CopyTo(output);
                Require(output.Length == entry.Length, "ZIP entry length mismatch.");
                Expand(output.ToArray(), [.. parts, entry.FullName]);
            }
            return;
        }

        string path = Path.Combine(parts).Replace('/', '\\');
        string destination = Path.GetFullPath(Path.Combine(expandedRoot, path));
        Require(destination.StartsWith(Path.GetFullPath(expandedRoot) + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase), "Archive member escapes the expanded root.");
        Require(expandedPaths.Add(destination), "Duplicate expanded package member.");
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        File.WriteAllBytes(destination, content);
        string? sourceLink = null;
        string? symbolId = null;
        bool portablePe = false;
        bool embedded = false;
        byte[]? pdb = null;
        if (content.AsSpan().StartsWith("BSJB"u8) && extension == ".pdb")
        {
            pdb = content;
        }
        else if (content.AsSpan().StartsWith("MZ"u8) && extension is ".dll" or ".exe")
        {
            using var pe = new PEReader(new MemoryStream(content));
            var portableEntries = pe.ReadDebugDirectory().Where(e => e.IsPortableCodeView).ToArray();
            Require(portableEntries.Length <= 1, "Ambiguous portable CodeView record.");
            if (portableEntries.Length == 1)
            {
                portablePe = true;
                var codeView = pe.ReadCodeViewDebugDirectoryData(portableEntries[0]);
                symbolId = $"{codeView.Guid:D}:{portableEntries[0].Stamp:x8}";
            }
            var entries = pe.ReadDebugDirectory().Where(e => e.Type == DebugDirectoryEntryType.EmbeddedPortablePdb).ToArray();
            Require(entries.Length <= 1, "Ambiguous embedded symbol payload.");
            if (entries.Length == 1)
            {
                embedded = true;
                pdb = Extract(content, entries[0]);
            }
        }
        if (pdb is not null)
        {
            using var provider = MetadataReaderProvider.FromPortablePdbStream(new MemoryStream(pdb));
            var reader = provider.GetMetadataReader();
            var id = new BlobContentId(reader.DebugMetadataHeader!.Id);
            string pdbId = $"{id.Guid:D}:{id.Stamp:x8}";
            Require(symbolId is null || symbolId == pdbId, "Embedded PDB binding mismatch.");
            symbolId = pdbId;
            foreach (var handle in reader.GetCustomDebugInformation(EntityHandle.ModuleDefinition))
            {
                var record = reader.GetCustomDebugInformation(handle);
                if (reader.GetGuid(record.Kind) != new Guid("cc110556-a091-4d38-9fec-25ab9a351a6a")) continue;
                Require(sourceLink is null, "Duplicate SourceLink record.");
                sourceLink = Encoding.UTF8.GetString(reader.GetBlobBytes(record.Value));
            }
        }
        leaves.Add(new { parts, path, hash = Convert.ToHexString(SHA256.HashData(content)), length = content.Length,
            sourceLink, embedded, portablePe, symbolId });
    }
}

if (args is ["inspect", var inspectionPath, var inspectionReport])
{
    var inspectionImage = File.ReadAllBytes(inspectionPath);
    using var inspectionPe = new PEReader(new MemoryStream(inspectionImage));
    var inspectionEmbedded = inspectionPe.ReadDebugDirectory().Where(e => e.Type == DebugDirectoryEntryType.EmbeddedPortablePdb).ToArray();
    var inspectionPdb = inspectionEmbedded.Length == 1
        ? Extract(inspectionImage, inspectionEmbedded[0])
        : File.ReadAllBytes(Path.ChangeExtension(inspectionPath, ".pdb"));
    using var inspectionProvider = MetadataReaderProvider.FromPortablePdbStream(new MemoryStream(inspectionPdb));
    var inspectionReader = inspectionProvider.GetMetadataReader();
    var inspectionId = new BlobContentId(inspectionReader.DebugMetadataHeader!.Id);
    var inspectionCodeViewEntry = inspectionPe.ReadDebugDirectory().Single(e => e.IsPortableCodeView);
    var inspectionCodeView = inspectionPe.ReadCodeViewDebugDirectoryData(inspectionCodeViewEntry);
    Require(inspectionCodeView.Guid == inspectionId.Guid && inspectionCodeViewEntry.Stamp == inspectionId.Stamp
        && inspectionCodeView.Age == 1, "PE/PDB identity mismatch.");
    var inspectionMetadata = inspectionPe.GetMetadataReader();
    File.WriteAllText(inspectionReport, JsonSerializer.Serialize(new
    {
        mvid = inspectionMetadata.GetGuid(inspectionMetadata.GetModuleDefinition().Mvid),
        pdbId = inspectionId.Guid,
        documents = inspectionReader.Documents.Count,
        documentPaths = inspectionReader.Documents.Select(h => inspectionReader.GetString(inspectionReader.GetDocument(h).Name)).ToArray(),
        documentHashes = inspectionReader.Documents.Select(h => new
        {
            path = inspectionReader.GetString(inspectionReader.GetDocument(h).Name),
            hash = Convert.ToHexString(inspectionReader.GetBlobBytes(inspectionReader.GetDocument(h).Hash)),
        }).ToArray(),
        moduleDebugRecords = inspectionReader.GetCustomDebugInformation(EntityHandle.ModuleDefinition).Select(h =>
        {
            var record = inspectionReader.GetCustomDebugInformation(h);
            var kind = inspectionReader.GetGuid(record.Kind);
            var bytes = inspectionReader.GetBlobBytes(record.Value);
            return new
            {
                kind, length = bytes.Length, hash = Convert.ToHexString(SHA256.HashData(bytes)),
                options = kind == new Guid("b5feec05-8cd0-4a83-96da-466284bb4bd8") ? Encoding.UTF8.GetString(bytes) : null,
            };
        }).ToArray(),
        embeddedSourceDocuments = inspectionReader.Documents.Count(h => inspectionReader.GetCustomDebugInformation(h)
            .Any(c => inspectionReader.GetGuid(inspectionReader.GetCustomDebugInformation(c).Kind)
                == new Guid("0e8a571b-6926-466e-b4ad-8ab04611f5fe"))),
        generatedAssemblySources = inspectionReader.Documents
            .Where(h => inspectionReader.GetString(inspectionReader.GetDocument(h).Name).EndsWith(".AssemblyInfo.cs", StringComparison.Ordinal))
            .SelectMany(h => inspectionReader.GetCustomDebugInformation(h).Select(c => (Document: h, Record: inspectionReader.GetCustomDebugInformation(c))))
            .Where(p => inspectionReader.GetGuid(p.Record.Kind) == new Guid("0e8a571b-6926-466e-b4ad-8ab04611f5fe"))
            .Select(p =>
            {
                var bytes = inspectionReader.GetBlobBytes(p.Record.Value);
                int uncompressedSize = BinaryPrimitives.ReadInt32LittleEndian(bytes);
                using var input = new MemoryStream(bytes, 4, bytes.Length - 4);
                using var output = new MemoryStream();
                if (uncompressedSize == 0) input.CopyTo(output);
                else
                {
                    Require(uncompressedSize is > 0 and < 1_000_000, "Invalid embedded generated source size.");
                    using var decompressor = new DeflateStream(input, CompressionMode.Decompress);
                    decompressor.CopyTo(output);
                    Require(output.Length == uncompressedSize, "Embedded generated source length mismatch.");
                }
                return new { path = inspectionReader.GetString(inspectionReader.GetDocument(p.Document).Name), text = Encoding.UTF8.GetString(output.ToArray()) };
            }).ToArray(),
        sourceLink = SourceLink(inspectionReader, inspectionPdb).Text,
        embedded = inspectionEmbedded.Length == 1,
    }, new JsonSerializerOptions { WriteIndented = true }));
    return;
}

bool full = args.Length is 7 or 8 && args[6] is "--full" or "--source-only" or "--legacy-source-only" or "--packaged" or "--packaged-source-only";
bool sourceOnly = full && args[6] is "--source-only" or "--legacy-source-only" or "--packaged-source-only";
bool legacyIdentity = full && args[6] == "--legacy-source-only";
bool packaged = full && args[6] is "--packaged" or "--packaged-source-only";
if (args.Length != 6 && !full)
{
    throw new ArgumentException("Expected neutral-root stamped-root neutral-inventory stamped-inventory values report.");
}

using var neutralInventory = JsonDocument.Parse(File.ReadAllText(args[2]));
using var stampedInventory = JsonDocument.Parse(File.ReadAllText(args[3]));
var originals = neutralInventory.RootElement.EnumerateArray().ToDictionary(a => a.GetProperty("Parts")[0].GetString()!);
var actuals = stampedInventory.RootElement.EnumerateArray().ToDictionary(a => a.GetProperty("Parts")[0].GetString()!);
var values = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(args[4]))!;
var revisions = values.Where(p => p.Key.StartsWith("SourceLinkRevision_", StringComparison.Ordinal))
    .ToDictionary(p => p.Key["SourceLinkRevision_".Length..], p => p.Value, StringComparer.Ordinal);
var symbols = new List<object>();
var standaloneSymbols = new List<object>();
var changedExternalPdbs = new HashSet<string>(StringComparer.Ordinal);
var verifiedExternalPdbs = new HashSet<string>(StringComparer.Ordinal);
var verifiedStandalonePdbs = new HashSet<string>(StringComparer.Ordinal);
var externalPeIds = new HashSet<BlobContentId>();
var pdbIndex = new Dictionary<BlobContentId, List<string>>();
var packageParts = new Dictionary<string, string[]>(StringComparer.Ordinal);
var originalRawHashes = new Dictionary<string, string>(StringComparer.Ordinal);
var actualRawHashes = new Dictionary<string, string>(StringComparer.Ordinal);
if (packaged)
{
    string evidenceRoot = Path.GetDirectoryName(args[2])!;
    LoadExpansion(Path.Combine(evidenceRoot, "neutral-expansion.json"), originalRawHashes, packageParts);
    LoadExpansion(Path.Combine(evidenceRoot, "finalized-expansion.json"), actualRawHashes, null);
    foreach (string path in originals.Keys.Where(p => Path.GetExtension(p).Equals(".pdb", StringComparison.OrdinalIgnoreCase)))
    {
        byte[] content = File.ReadAllBytes(Path.Combine(args[0], path));
        if (!content.AsSpan().StartsWith("BSJB"u8)) continue;
        using var provider = MetadataReaderProvider.FromPortablePdbStream(new MemoryStream(content));
        var id = new BlobContentId(provider.GetMetadataReader().DebugMetadataHeader!.Id);
        if (!pdbIndex.TryGetValue(id, out var paths)) pdbIndex.Add(id, paths = []);
        paths.Add(path);
    }
}
int versionSurfaces = 0;
int referenceManifests = 0;
Require(originals.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(actuals.Keys), "Closure members changed.");
foreach (var (path, original) in originals)
{
    var actual = actuals[path];
    if (packaged)
    {
        foreach (var (root, inventory) in new[] { (args[0], original), (args[1], actual) })
        {
            using var stream = File.OpenRead(Path.Combine(root, path));
            Require(Convert.ToHexString(SHA256.HashData(stream)) == inventory.GetProperty("Hash").GetString(),
                $"{path}: physical output no longer matches its inventory.");
        }
    }
    var beforeFacts = original.GetProperty("Facts");
    var afterFacts = actual.GetProperty("Facts");
    if (beforeFacts.ValueKind == JsonValueKind.Null)
    {
        var textEdits = original.GetProperty("Expected");
        bool changed = original.GetProperty("Hash").GetString() != actual.GetProperty("Hash").GetString();
        if (packaged && textEdits.EnumerateObject().Any())
        {
            byte[] content = File.ReadAllBytes(Path.Combine(args[0], path));
            var encoding = content.AsSpan().StartsWith(Encoding.Unicode.Preamble) ? Encoding.Unicode :
                content.AsSpan().StartsWith(Encoding.BigEndianUnicode.Preamble) ? Encoding.BigEndianUnicode : Encoding.UTF8;
            string expectedText = encoding.GetString(content);
            foreach (var edit in textEdits.EnumerateObject())
            {
                expectedText = expectedText.Replace(edit.Name, edit.Value.GetString()!, StringComparison.Ordinal);
                versionSurfaces++;
            }
            Require(encoding.GetBytes(expectedText).AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(args[1], path))),
                $"{path}: text specialization changed unrelated bytes.");
        }
        else if (full && Path.GetExtension(path).Equals(".pdb", StringComparison.OrdinalIgnoreCase)
            && changed)
        {
            changedExternalPdbs.Add(path);
        }
        else if (packaged && changed && VerifyReferenceJson(packageParts[path],
            File.ReadAllBytes(Path.Combine(args[0], path)), File.ReadAllBytes(Path.Combine(args[1], path)),
            originalRawHashes, actualRawHashes))
        {
            referenceManifests++;
        }
        else
        {
            Require(original.GetProperty("Hash").GetString() == actual.GetProperty("Hash").GetString(), $"{path}: unselected file changed.");
        }
        continue;
    }

    foreach (var field in new[] { "Identity", "Mvid", "IlHash", "Machine", "NonWindowsPe" })
    {
        bool equal = beforeFacts.GetProperty(field).GetRawText() == afterFacts.GetProperty(field).GetRawText();
        Require(legacyIdentity && field == "Mvid" ? !equal : equal, $"{path}: unexpected {field} identity policy.");
    }
    var expected = original.GetProperty("Expected");
    foreach (var field in beforeFacts.GetProperty("Versions").EnumerateObject())
    {
        var value = expected.TryGetProperty(field.Name, out var replacement) ? replacement.GetString() : field.Value.GetString();
        if (value is not null && field.Name.StartsWith("Fixed", StringComparison.Ordinal))
        {
            while (value.Count(c => c == '.') < 3) value += ".0";
        }
        Require(afterFacts.GetProperty("Versions").GetProperty(field.Name).GetString() == value, $"{path}: incorrect {field.Name}.");
    }
    versionSurfaces += expected.EnumerateObject().Count();
    var beforeBytes = File.ReadAllBytes(Path.Combine(args[0], path));
    var afterBytes = File.ReadAllBytes(Path.Combine(args[1], path));
    using var beforePe = new PEReader(new MemoryStream(beforeBytes));
    using var afterPe = new PEReader(new MemoryStream(afterBytes));
    var originalDebugEntries = beforePe.ReadDebugDirectory();
    if (!originalDebugEntries.Any(e => e.Type == DebugDirectoryEntryType.EmbeddedPortablePdb))
    {
        foreach (var entry in originalDebugEntries.Where(e => e.IsPortableCodeView))
        {
            externalPeIds.Add(new BlobContentId(beforePe.ReadCodeViewDebugDirectoryData(entry).Guid, entry.Stamp));
        }
    }
    bool sameTimestamp = beforePe.PEHeaders.CoffHeader.TimeDateStamp == afterPe.PEHeaders.CoffHeader.TimeDateStamp;
    Require(legacyIdentity ? !sameTimestamp : sameTimestamp, $"{path}: unexpected COFF timestamp policy.");
    if (full && beforeFacts.GetProperty("DebugHash").GetString() == afterFacts.GetProperty("DebugHash").GetString())
    {
        if (packaged && !expected.EnumerateObject().Any())
        {
            Require(original.GetProperty("Hash").GetString() == actual.GetProperty("Hash").GetString(),
                $"{path}: an unselected PE changed.");
        }
        continue;
    }
    var beforeEmbedded = beforePe.ReadDebugDirectory().Where(e => e.Type == DebugDirectoryEntryType.EmbeddedPortablePdb).ToArray();
    var afterEmbedded = afterPe.ReadDebugDirectory().Where(e => e.Type == DebugDirectoryEntryType.EmbeddedPortablePdb).ToArray();
    Require(beforeEmbedded.Length == afterEmbedded.Length, $"{path}: symbol format changed.");
    if (beforeEmbedded.Length == 0 && !full)
    {
        Require(beforeFacts.GetProperty("DebugHash").GetString() == afterFacts.GetProperty("DebugHash").GetString(), $"{path}: unrelated debug data changed.");
        continue;
    }
    Require(beforeEmbedded.Length <= 1, $"{path}: ambiguous embedded symbols.");
    byte[] beforePdb;
    byte[] afterPdb;
    if (beforeEmbedded.Length == 1)
    {
        beforePdb = Extract(beforeBytes, beforeEmbedded[0]);
        afterPdb = Extract(afterBytes, afterEmbedded[0]);
    }
    else
    {
        var originalEntry = beforePe.ReadDebugDirectory().Single(e => e.IsPortableCodeView);
        var originalCodeView = beforePe.ReadCodeViewDebugDirectoryData(originalEntry);
        string[] pdbPaths;
        if (packaged)
        {
            var id = new BlobContentId(originalCodeView.Guid, originalEntry.Stamp);
            Require(pdbIndex.TryGetValue(id, out var matches), $"{path}: external symbols are missing from the package closure.");
            pdbPaths = matches!.ToArray();
        }
        else
        {
            string pdbPath = Path.Combine(Path.GetDirectoryName(path)!, Path.GetFileName(originalCodeView.Path));
            Require(originals.ContainsKey(pdbPath), $"{path}: external symbol pair is missing: {pdbPath}");
            pdbPaths = [pdbPath];
        }
        beforePdb = File.ReadAllBytes(Path.Combine(args[0], pdbPaths[0]));
        afterPdb = File.ReadAllBytes(Path.Combine(args[1], pdbPaths[0]));
        foreach (string pdbPath in pdbPaths)
        {
            Require(beforePdb.AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(args[0], pdbPath)))
                && afterPdb.AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(args[1], pdbPath))),
                $"{path}: equal original PDB identities have inconsistent package copies.");
            verifiedExternalPdbs.Add(pdbPath);
        }
    }
    var pdbProof = VerifyPdb(beforePdb, afterPdb, path, revisions);
    var codeViewEntry = afterPe.ReadDebugDirectory().Single(e => e.IsPortableCodeView);
    var codeView = afterPe.ReadCodeViewDebugDirectoryData(codeViewEntry);
    Require(codeView.Guid == pdbProof.AfterId.Guid && codeViewEntry.Stamp == pdbProof.AfterId.Stamp && codeView.Age == 1, $"{path}: PE/PDB binding mismatch.");
    var originalCodeViewEntry = beforePe.ReadDebugDirectory().Single(e => e.IsPortableCodeView);
    var originalCodeViewData = beforePe.ReadCodeViewDebugDirectoryData(originalCodeViewEntry);
    Require(codeView.Path == originalCodeViewData.Path, $"{path}: PDB location changed.");
    Require(beforePe.ReadDebugDirectory().Select(e => e.Type).SequenceEqual(afterPe.ReadDebugDirectory().Select(e => e.Type)),
        $"{path}: debug record set changed.");
    foreach (var (beforeEntry, afterEntry) in beforePe.ReadDebugDirectory().Zip(afterPe.ReadDebugDirectory()))
    {
        if (beforeEntry.IsPortableCodeView
            || beforeEntry.Type is DebugDirectoryEntryType.PdbChecksum or DebugDirectoryEntryType.EmbeddedPortablePdb) continue;
        Require(beforeEntry.Equals(afterEntry) && beforeBytes.AsSpan(beforeEntry.DataPointer, beforeEntry.DataSize)
            .SequenceEqual(afterBytes.AsSpan(afterEntry.DataPointer, afterEntry.DataSize)), $"{path}: unrelated debug payload changed.");
    }
    Require(afterPe.ReadDebugDirectory().Count(e => e.Type == DebugDirectoryEntryType.PdbChecksum) == 1, $"{path}: missing or ambiguous PDB checksum.");
    foreach (var entry in afterPe.ReadDebugDirectory().Where(e => e.Type == DebugDirectoryEntryType.PdbChecksum))
    {
        var checksum = afterPe.ReadPdbChecksumDebugDirectoryData(entry);
        byte[] hash = checksum.AlgorithmName switch
        {
            "SHA256" => SHA256.HashData(pdbProof.ChecksumInput),
            "SHA1" => SHA1.HashData(pdbProof.ChecksumInput),
            _ => throw new InvalidDataException($"Unexpected PDB hash algorithm {checksum.AlgorithmName}."),
        };
        Require(hash.AsSpan().SequenceEqual(checksum.Checksum.AsSpan()), $"{path}: PDB checksum mismatch.");
    }

    symbols.Add(new
    {
        path,
        documents = pdbProof.Documents,
        beforePdbId = pdbProof.BeforeId.Guid,
        afterPdbId = pdbProof.AfterId.Guid,
        embedded = beforeEmbedded.Length == 1,
        originalEmbeddedBytes = beforeEmbedded.Length == 1 ? beforeEmbedded[0].DataSize : beforePdb.Length,
        finalizedEmbeddedBytes = afterEmbedded.Length == 1 ? afterEmbedded[0].DataSize : afterPdb.Length,
        growth = beforeEmbedded.Length == 1 ? afterEmbedded[0].DataSize - beforeEmbedded[0].DataSize : 0,
        sourceLink = pdbProof.SourceLink,
    });
}
foreach (string path in changedExternalPdbs.Except(verifiedExternalPdbs).Order(StringComparer.Ordinal))
{
    var pdbProof = VerifyPdb(File.ReadAllBytes(Path.Combine(args[0], path)),
        File.ReadAllBytes(Path.Combine(args[1], path)), path, revisions);
    Require(!externalPeIds.Contains(pdbProof.BeforeId),
        $"{path}: a changed external PDB has PE references that were not verified.");
    verifiedStandalonePdbs.Add(path);
    standaloneSymbols.Add(new
    {
        path,
        documents = pdbProof.Documents,
        beforePdbId = pdbProof.BeforeId.Guid,
        afterPdbId = pdbProof.AfterId.Guid,
        sourceLink = pdbProof.SourceLink,
    });
}
if (args.Length == 8)
{
    using var coverage = JsonDocument.Parse(File.ReadAllText(args[7]));
    Require(symbols.Count + standaloneSymbols.Count > 0 && symbols.Count == coverage.RootElement.GetProperty("expectedSymbolPairs").GetInt32()
        && versionSurfaces == coverage.RootElement.GetProperty("versionSurfaces").GetInt32(),
        "The independent proof did not cover every selected symbol/version surface.");
    int expectedStandalone = coverage.RootElement.TryGetProperty("expectedStandalonePdbs", out var count) ? count.GetInt32() : 0;
    Require(standaloneSymbols.Count == expectedStandalone, "The independent proof did not cover exactly the selected standalone PDBs.");
}
else
{
    Require(full ? symbols.Count >= 100 && (sourceOnly ? versionSurfaces == 0 : versionSurfaces >= 174) : symbols.Count == 3 && versionSurfaces == 174,
        "Unexpected Roslyn coverage.");
}
Require(changedExternalPdbs.IsSubsetOf(verifiedExternalPdbs.Union(verifiedStandalonePdbs)),
    "A changed external PDB was not verified.");
File.WriteAllText(args[5], JsonSerializer.Serialize(new { success = true, leaves = originals.Count, versionSurfaces,
    referenceManifests, changedExternalPdbs = changedExternalPdbs.Count, symbols, standaloneSymbols },
    new JsonSerializerOptions { WriteIndented = true }));
Console.WriteLine($"ROSLYN_PROOF leaves={originals.Count} versionSurfaces={versionSurfaces} symbolPairs={symbols.Count} standalonePdbs={standaloneSymbols.Count}");

static (BlobContentId BeforeId, BlobContentId AfterId, byte[] ChecksumInput, string SourceLink, int Documents)
    VerifyPdb(byte[] beforePdb, byte[] afterPdb, string path, IReadOnlyDictionary<string, string> revisions)
{
    using var beforeProvider = MetadataReaderProvider.FromPortablePdbStream(new MemoryStream(beforePdb));
    using var afterProvider = MetadataReaderProvider.FromPortablePdbStream(new MemoryStream(afterPdb));
    var beforeReader = beforeProvider.GetMetadataReader();
    var afterReader = afterProvider.GetMetadataReader();
    var beforeLink = SourceLink(beforeReader, beforePdb);
    var afterLink = SourceLink(afterReader, afterPdb);
    using var mapping = JsonDocument.Parse(afterLink.Text);
    Require(mapping.RootElement.GetProperty("documents").TryGetProperty("/_/*", out _), $"{path}: source paths are not mapped deterministically.");
    string expectedLink = beforeLink.Text;
    foreach (var (marker, revision) in revisions)
    {
        expectedLink = expectedLink.Replace(marker, revision, StringComparison.Ordinal);
    }
    Require(expectedLink != beforeLink.Text && expectedLink == afterLink.Text, $"{path}: incorrect SourceLink specialization.");
    Require(beforeLink.Offset == afterLink.Offset && beforeLink.Length == afterLink.Length, $"{path}: SourceLink allocation moved.");
    var beforeHeader = beforeReader.DebugMetadataHeader!;
    var afterHeader = afterReader.DebugMetadataHeader!;
    var beforeId = new BlobContentId(beforeHeader.Id);
    var afterId = new BlobContentId(afterHeader.Id);
    Require(beforeId != afterId, $"{path}: PDB identity was reused.");
    var checksumInput = (byte[])afterPdb.Clone();
    checksumInput.AsSpan(afterHeader.IdStartOffset, 20).Clear();
    Require(BlobContentId.FromHash(SHA256.HashData(checksumInput)) == afterId, $"{path}: incorrect deterministic PDB identity.");
    int documents = beforeReader.Documents.Count;
    beforePdb.AsSpan(beforeHeader.IdStartOffset, 20).Clear();
    afterPdb.AsSpan(afterHeader.IdStartOffset, 20).Clear();
    beforePdb.AsSpan(beforeLink.Offset, beforeLink.Length).Clear();
    afterPdb.AsSpan(afterLink.Offset, afterLink.Length).Clear();
    Require(beforePdb.AsSpan().SequenceEqual(afterPdb), $"{path}: unrelated PDB metadata changed.");
    return (beforeId, afterId, checksumInput, afterLink.Text, documents);
}

static void LoadExpansion(string path, Dictionary<string, string> hashes, Dictionary<string, string[]>? partsByPath)
{
    using var report = JsonDocument.Parse(File.ReadAllText(path));
    foreach (string section in new[] { "containers", "leaves" })
    {
        foreach (var item in report.RootElement.GetProperty(section).EnumerateArray())
        {
            var parts = item.GetProperty("parts").Deserialize<string[]>()!;
            Require(hashes.TryAdd(JsonSerializer.Serialize(parts), item.GetProperty("hash").GetString()!),
                "Duplicate archive-chain identity.");
            if (section == "leaves" && partsByPath is not null)
            {
                partsByPath.Add(item.GetProperty("path").GetString()!, parts);
            }
        }
    }
}

static bool VerifyReferenceJson(string[] parts, byte[] original, byte[] actual,
    Dictionary<string, string> originalHashes, Dictionary<string, string> actualHashes)
{
    bool embedded = parts.Length > 1 && Path.GetExtension(parts[^2]) == ".vsix" && parts[^1] == "manifest.json";
    bool installer = parts.Length == 1 && Path.GetExtension(parts[0]) is ".vsman" or ".vsmand";
    if (!embedded && !installer) return false;
    var before = JsonNode.Parse(Encoding.UTF8.GetString(original).TrimStart('\uFEFF'))!;
    var after = JsonNode.Parse(Encoding.UTF8.GetString(actual).TrimStart('\uFEFF'))!;
    foreach (var (document, hashes) in new[] { (before, originalHashes), (after, actualHashes) })
    {
        IEnumerable<JsonNode?> references = embedded
            ? document["files"]!.AsArray()
            : document["packages"]!.AsArray().SelectMany(p => p!["payloads"]?.AsArray().AsEnumerable() ?? []);
        int count = 0;
        foreach (var reference in references)
        {
            string name = reference!["fileName"]!.GetValue<string>();
            string relative = embedded && name.StartsWith('/') ? name[1..] : name;
            Require(!relative.Contains('\\') && relative.Split('/').All(p => p is not ("" or "." or "..")),
                "Invalid reference-manifest path.");
            string[] target = embedded ? [.. parts[..^1], relative] :
                [Path.Combine(Path.GetDirectoryName(parts[0])!, relative)];
            if (reference["sha256"] is { } checksum)
            {
                string hash = checksum.GetValue<string>();
                Require(hashes.TryGetValue(JsonSerializer.Serialize(target), out var expected)
                    && hash.Equals(expected, StringComparison.OrdinalIgnoreCase), "Stale reference-manifest SHA256.");
                reference["sha256"] = "<validated-sha256>";
                count++;
            }
            if (installer && reference["_buildInfo"]?["crc"] is { } crc)
            {
                Require(uint.TryParse(crc.GetValue<string>(), out _), "Invalid installer CRC encoding.");
                reference["_buildInfo"]!["crc"] = "<independently-checked-by-verify-installers>";
            }
        }
        Require(count > 0, "A changed reference manifest has no validated hashes.");
    }
    Require(JsonNode.DeepEquals(before, after), "Reference finalization changed unrelated manifest metadata.");
    return true;
}

static byte[] Extract(byte[] image, DebugDirectoryEntry entry)
{
    var payload = image.AsSpan(entry.DataPointer, entry.DataSize);
    Require(payload[..4].SequenceEqual("MPDB"u8), "Invalid embedded symbol signature.");
    int expectedLength = BinaryPrimitives.ReadInt32LittleEndian(payload[4..8]);
    using var input = new MemoryStream(payload[8..].ToArray());
    using var deflate = new DeflateStream(input, CompressionMode.Decompress);
    using var output = new MemoryStream();
    deflate.CopyTo(output);
    Require(output.Length == expectedLength, "Invalid embedded symbol length.");
    return output.ToArray();
}

static (string Text, int Offset, int Length) SourceLink(MetadataReader reader, byte[] content)
{
    var kind = new Guid("cc110556-a091-4d38-9fec-25ab9a351a6a");
    var record = reader.GetCustomDebugInformation(reader.GetCustomDebugInformation(EntityHandle.ModuleDefinition)
        .Single(h => reader.GetGuid(reader.GetCustomDebugInformation(h).Kind) == kind));
    var blob = reader.GetBlobBytes(record.Value);
    int offset = reader.GetHeapMetadataOffset(HeapIndex.Blob) + MetadataTokens.GetHeapOffset(record.Value);
    int prefix = content[offset] < 0x80 ? 1 : content[offset] < 0xc0 ? 2 : 4;
    return (Encoding.UTF8.GetString(blob), offset + prefix, blob.Length);
}

static void Require(bool condition, string message)
{
    if (!condition)
    {
        throw new InvalidDataException(message);
    }
}
