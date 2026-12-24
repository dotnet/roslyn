// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Immutable;
using System.IO.Compression;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

/// <summary>
/// Recomputes the content-derived identity Roslyn's deterministic emitter writes -- MVID, COFF
/// timestamp, PDB ID, PDB checksum, generated-source checksums, and the metadata-reference records
/// in dependents' PDBs -- after equal-length markers are stamped, so stamped outputs can be
/// byte-identical to a real-value compile. Identity is a function of content alone, so every copy
/// of an output, including copies inside packages, receives the same result.
/// </summary>
internal static class IdentityRecompute
{
    private static readonly Guid s_sha256Document = new("8829d00f-11b8-4213-878b-770e8597ac16");
    private static readonly Guid s_sha1Document = new("ff1816ec-aa5e-4d10-87f7-6f4963833460");
    private static readonly Guid s_metadataReferences = new("7E4D4708-096E-4C5C-AEDA-CB10BA6A740D");
    private static readonly Guid s_embeddedSource = new("0E8A571B-6926-466E-B4AD-8AB04611F5FE");
    private const int ReadyToRunManifestAssemblyMvids = 118;
    private const int ExampleLimit = 20;
    private static readonly JsonSerializerOptions s_json = new() { WriteIndented = true };

    private sealed record Request(string RepoRoot, string Values, string[] Roots, string? ReferenceRoot);

    private sealed record Replacements(List<(byte[] Marker, byte[] Value)> Bytes, List<(byte[] Marker, byte[] Value)> Numeric)
    {
        public List<byte[]> Markers { get; } = [];
    }

    private sealed class Unit(string sha, Guid mvid, string name)
    {
        public string Sha { get; } = sha;
        public Guid Mvid { get; } = mvid;
        public string Name { get; } = name;
        public string? PdbSha { get; set; }
        public HashSet<Guid> Dependencies { get; } = [];
    }

    private sealed class Report
    {
        public string? Skipped { get; set; }
        public int CompileOutputs { get; set; }
        public int CompileOutputsNotReproducible { get; set; }
        public int ReferenceAssemblies { get; set; }
        public int ReferenceAssembliesWithCodeView { get; set; }
        public int Units { get; set; }
        public int UnitsRecomputed { get; set; }
        public int UnitsWithoutPdb { get; set; }
        public int UnitsNotReproducible { get; set; }
        public int UnitsStillMarked { get; set; }
        public int UnitsFailed { get; set; }
        public int UnitsWithEmbeddedPdb { get; set; }
        public int MvidConflicts { get; set; }
        public int DependencyCycles { get; set; }
        public int DocumentsUpdated { get; set; }
        public int DocumentChecksumMismatches { get; set; }
        public int EmbeddedSourcesUpdated { get; set; }
        public int EmbeddedSourcesResized { get; set; }
        public int EmbeddedSourcesSizeChanged { get; set; }
        public int EmbeddedSourcesCompressorMismatch { get; set; }
        public int ReferenceRecordsUpdated { get; set; }
        public int ReadyToRunImagesUpdated { get; set; }
        public int ShippedReferenceAssembliesMatchingObj { get; set; }
        public int ShippedReferenceAssembliesDifferingFromObj { get; set; }
        public int FilesRewritten { get; set; }
        public int ArchivesRewritten { get; set; }
        public int VsixManifestHashesUpdated { get; set; }
        public int LeavesRewritten { get; set; }
        public Verification? ReferenceVerification { get; set; }
        public SortedDictionary<string, List<string>> Examples { get; } = new(StringComparer.Ordinal);

        public void Example(string category, string text)
        {
            var list = Examples.TryGetValue(category, out var existing) ? existing : Examples[category] = [];
            if (list.Count < ExampleLimit)
            {
                list.Add(text);
            }
        }
    }

    private sealed class Verification
    {
        public int PeChecked { get; set; }
        public int PeReproduced { get; set; }
        public int PdbChecked { get; set; }
        public int PdbReproduced { get; set; }
        public List<string> Mismatches { get; } = [];
    }

    public static void Run(string requestPath, string workRoot, string reportPath)
    {
        var request = JsonSerializer.Deserialize<Request>(File.ReadAllText(requestPath), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        var values = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(request.Values))!;
        var report = new Report();
        var replacements = CreateReplacements(values, out string? skipped);
        if (replacements is null)
        {
            report.Skipped = skipped;
            File.WriteAllText(reportPath, JsonSerializer.Serialize(report, s_json));
            Console.WriteLine($"IDENTITY skipped: {skipped}");
            return;
        }

        Directory.CreateDirectory(workRoot);
        var store = Path.Combine(workRoot, "store");
        Directory.CreateDirectory(store);

        // Compile outputs are identified by the MVIDs the marker build's compiler wrote into obj.
        var compileOutputs = new Dictionary<Guid, string>();
        var notReproducible = new HashSet<Guid>();
        var mapping = new Dictionary<Guid, (Guid Mvid, uint Stamp)>();
        var shippedReferenceHashes = new Dictionary<Guid, string>();
        foreach (string path in Directory.EnumerateFiles(Path.Combine(request.RepoRoot, "artifacts", "obj"), "*.*", SearchOption.AllDirectories)
            .Where(path => Path.GetExtension(path).ToLowerInvariant() is ".dll" or ".exe"))
        {
            byte[] pe = File.ReadAllBytes(path);
            if (!TryReadMvid(pe, out Guid mvid, out bool readyToRun) || readyToRun)
            {
                continue;
            }
            report.CompileOutputs++;
            compileOutputs.TryAdd(mvid, path);
            if (PeId(pe) != (mvid, ReadCoffStamp(pe)))
            {
                notReproducible.Add(mvid);
                report.CompileOutputsNotReproducible++;
                report.Example("compile output not reproducible", path);
                continue;
            }

            string directory = Path.GetFileName(Path.GetDirectoryName(path)!);
            if (directory is "ref" or "refint" && !mapping.ContainsKey(mvid))
            {
                // Dependents' PDBs record the reference assembly their compile consumed, which never
                // ships through the stamper; equal-length markers make stamping it a byte replacement.
                if (TryCodeViewId(pe, out _))
                {
                    report.ReferenceAssembliesWithCodeView++;
                    report.Example("reference assembly with CodeView", path);
                }
                byte[] stamped = StampInPlace(pe, replacements);
                var identity = PeId(stamped);
                WritePeId(stamped, identity.Mvid, identity.Stamp);
                mapping[mvid] = identity;
                shippedReferenceHashes[mvid] = Hash(stamped);
                report.ReferenceAssemblies++;
            }
        }

        // Index every stamped compile output and portable PDB in the outputs by content.
        var units = new Dictionary<string, Unit>(StringComparer.Ordinal);
        var pdbsById = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string root in request.Roots)
        {
            foreach (var (parts, content) in Leaves(root))
            {
                if (IsPortablePdb(content))
                {
                    string sha = Save(store, content);
                    pdbsById.TryAdd(Convert.ToHexString(PdbIdBytes(content)), sha);
                }
                else if (TryReadMvid(content, out Guid mvid, out bool readyToRun) && !readyToRun && compileOutputs.ContainsKey(mvid))
                {
                    string sha = Save(store, content);
                    units.TryAdd(sha, new Unit(sha, mvid, Path.GetFileName(parts[^1])));
                }
            }
        }
        report.Units = units.Count;

        foreach (var unit in units.Values)
        {
            byte[] pe = Load(store, unit.Sha);
            if (TryCodeViewId(pe, out string? id) && pdbsById.TryGetValue(id!, out string? pdbSha))
            {
                unit.PdbSha = pdbSha;
                try
                {
                    foreach (Guid reference in ReferencedMvids(Load(store, pdbSha)))
                    {
                        if (reference != unit.Mvid)
                        {
                            unit.Dependencies.Add(reference);
                        }
                    }
                }
                catch (Exception exception) when (exception is BadImageFormatException or ArgumentException)
                {
                    report.Example("unreadable metadata references", $"{unit.Name}: {exception.Message}");
                }
            }
        }

        // A unit's identity depends on its PDB, which records the identity of everything it
        // referenced, so units are processed after the units they reference.
        var pending = units.Values.GroupBy(unit => unit.Mvid).ToDictionary(group => group.Key, group => group.Count());
        var fixes = new Dictionary<string, string>(StringComparer.Ordinal);
        var remaining = units.Values.OrderBy(unit => unit.Name, StringComparer.Ordinal).ThenBy(unit => unit.Sha, StringComparer.Ordinal).ToList();
        while (remaining.Count != 0)
        {
            var ready = remaining.Where(unit => unit.Dependencies.All(dependency => !pending.ContainsKey(dependency))).ToList();
            if (ready.Count == 0)
            {
                report.DependencyCycles++;
                report.Example("dependency cycle", string.Join(", ", remaining.Take(5).Select(unit => unit.Name)));
                ready = [remaining[0]];
            }
            foreach (var unit in ready)
            {
                remaining.Remove(unit);
                try
                {
                    Process(unit);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    report.UnitsFailed++;
                    report.Example("unit failed", $"{unit.Name}: {exception.GetType().Name}: {exception.Message}");
                }
                if (--pending[unit.Mvid] == 0)
                {
                    pending.Remove(unit.Mvid);
                }
            }
        }

        // Rewrite every output, including archive entries, whose content changed.
        var cache = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (string root in request.Roots)
        {
            foreach (string path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                byte[] content = File.ReadAllBytes(path);
                byte[]? updated = Transform(Path.GetFileName(path), content);
                if (updated is not null)
                {
                    File.WriteAllBytes(path, updated);
                    report.FilesRewritten++;
                }
            }
        }

        if (request.ReferenceRoot is { } referenceRoot && Directory.Exists(referenceRoot))
        {
            report.ReferenceVerification = Verify(referenceRoot, units.Values.Select(unit => unit.Name).ToHashSet(StringComparer.OrdinalIgnoreCase));
        }

        File.WriteAllText(reportPath, JsonSerializer.Serialize(report, s_json));
        Console.WriteLine($"IDENTITY units={report.Units} recomputed={report.UnitsRecomputed} withoutPdb={report.UnitsWithoutPdb} notReproducible={report.UnitsNotReproducible} " +
            $"refs={report.ReferenceAssemblies} documents={report.DocumentsUpdated} embeddedSources={report.EmbeddedSourcesUpdated}/{report.EmbeddedSourcesSizeChanged} " +
            $"r2r={report.ReadyToRunImagesUpdated} files={report.FilesRewritten} archives={report.ArchivesRewritten} leaves={report.LeavesRewritten}");

        void Process(Unit unit)
        {
            if (notReproducible.Contains(unit.Mvid))
            {
                report.UnitsNotReproducible++;
                return;
            }
            byte[] pe = Load(store, unit.Sha);
            if (replacements.Markers.Any(marker => pe.AsSpan().IndexOf(marker) >= 0))
            {
                // Copies the stamping rules preserve keep their markers and their identity.
                report.UnitsStillMarked++;
                report.Example("unit still has markers", unit.Name);
                return;
            }
            if (unit.PdbSha is null)
            {
                if (TryCodeViewId(pe, out _))
                {
                    // Without the finalized PDB the CodeView entry cannot be made current, so the
                    // MVID would be derived from stale content.
                    report.UnitsWithoutPdb++;
                    report.Example("unit without PDB", unit.Name);
                    return;
                }
                // Reference assemblies have no PDB, so their identity depends on the image alone.
                Finish(unit, pe);
                return;
            }

            byte[] pdb = Load(store, unit.PdbSha);
            string objPdb = Path.ChangeExtension(compileOutputs[unit.Mvid], ".pdb");
            if (File.Exists(objPdb) && File.ReadAllBytes(objPdb) is var compiled && !PdbIdBytes(compiled).AsSpan().SequenceEqual(PdbId(compiled).Id))
            {
                report.UnitsNotReproducible++;
                report.Example("PDB not reproducible", objPdb);
                return;
            }
            PatchPdb(unit, ref pdb);
            var (pdbId, pdbHash) = PdbId(pdb);
            pdbId.CopyTo(pdb, PdbStreamStart(pdb));
            if (!UpdateDebugDirectory(pe, new BlobContentId(pdbId), pdbHash))
            {
                report.UnitsWithEmbeddedPdb++;
                report.Example("unit with embedded PDB", unit.Name);
            }
            fixes[unit.PdbSha] = Save(store, pdb);
            Finish(unit, pe);
        }

        void Finish(Unit unit, byte[] pe)
        {
            var identity = PeId(pe);
            WritePeId(pe, identity.Mvid, identity.Stamp);
            if (mapping.TryGetValue(unit.Mvid, out var existing) && existing != identity)
            {
                report.MvidConflicts++;
                report.Example("MVID conflict", unit.Name);
            }
            mapping[unit.Mvid] = identity;
            fixes[unit.Sha] = Save(store, pe);
            report.UnitsRecomputed++;
        }

        void PatchPdb(Unit unit, ref byte[] pdb)
        {
            var resizes = new List<(BlobHandle Blob, byte[] Content)>();
            using (var provider = MetadataReaderProvider.FromPortablePdbImage(pdb.ToImmutableArray()))
            {
                var metadata = provider.GetMetadataReader();
                var embedded = new Dictionary<DocumentHandle, BlobHandle>();
                foreach (var handle in metadata.CustomDebugInformation)
                {
                    var information = metadata.GetCustomDebugInformation(handle);
                    var kind = metadata.GetGuid(information.Kind);
                    if (kind == s_embeddedSource && information.Parent.Kind == HandleKind.Document)
                    {
                        embedded[(DocumentHandle)information.Parent] = information.Value;
                    }
                    else if (kind == s_metadataReferences)
                    {
                        PatchReferences(pdb, BlobStart(metadata, information.Value), metadata.GetBlobReader(information.Value).Length);
                    }
                }

                foreach (var handle in metadata.Documents)
                {
                    var document = metadata.GetDocument(handle);
                    string? path = MapDocument(metadata.GetString(document.Name));
                    if (path is null || !File.Exists(path))
                    {
                        continue;
                    }
                    byte[] marker = File.ReadAllBytes(path);
                    if (!replacements.Markers.Any(m => marker.AsSpan().IndexOf(m) >= 0))
                    {
                        continue;
                    }
                    Guid algorithm = metadata.GetGuid(document.HashAlgorithm);
                    byte[] recorded = metadata.GetBlobBytes(document.Hash);
                    if (!(algorithm == s_sha256Document ? SHA256.HashData(marker) : algorithm == s_sha1Document ? SHA1.HashData(marker) : []).AsSpan().SequenceEqual(recorded))
                    {
                        report.DocumentChecksumMismatches++;
                        report.Example("document checksum mismatch", $"{unit.Name}: {path}");
                        continue;
                    }
                    byte[] real = StampInPlace(marker, replacements);
                    (algorithm == s_sha256Document ? SHA256.HashData(real) : SHA1.HashData(real)).CopyTo(pdb, BlobStart(metadata, document.Hash));
                    report.DocumentsUpdated++;

                    if (embedded.TryGetValue(handle, out var blob) && EmbeddedSource(unit, metadata.GetBlobBytes(blob), marker, real) is { } content)
                    {
                        resizes.Add((blob, content));
                        if (content.Length != metadata.GetBlobReader(blob).Length)
                        {
                            report.EmbeddedSourcesResized++;
                        }
                    }
                }
            }

            if (resizes.Count == 0)
            {
                return;
            }
            var replacementsByOffset = resizes.ToDictionary(resize => MetadataTokens.GetHeapOffset(resize.Blob), resize => resize.Content);
            if (RebuildBlobHeap(pdb, replacementsByOffset, out string? failure) is { } rebuilt)
            {
                pdb = rebuilt;
                report.EmbeddedSourcesUpdated += resizes.Count;
            }
            else
            {
                report.EmbeddedSourcesSizeChanged += resizes.Count;
                report.Example("blob heap could not be rebuilt", $"{unit.Name}: {failure}");
            }
        }

        byte[]? EmbeddedSource(Unit unit, byte[] blob, byte[] marker, byte[] real)
        {
            // Roslyn stores sources under 200 bytes as-is (format 0), larger ones deflated after
            // their uncompressed length.
            int format = BitConverter.ToInt32(blob, 0);
            if (format == 0 ? !blob.AsSpan(4).SequenceEqual(marker) : !Deflate(marker).AsSpan().SequenceEqual(blob.AsSpan(4)))
            {
                report.EmbeddedSourcesCompressorMismatch++;
                report.Example("embedded source compressor mismatch", unit.Name);
                return null;
            }
            return [.. blob.AsSpan(0, 4), .. format == 0 ? real : Deflate(real)];
        }

        void PatchReferences(byte[] pdb, int start, int length)
        {
            // Each record: file name\0, aliases\0, flags (1), timestamp (4), image size (4), MVID (16).
            int position = start;
            while (position < start + length)
            {
                int nameEnd = Array.IndexOf(pdb, (byte)0, position);
                int aliasesEnd = Array.IndexOf(pdb, (byte)0, nameEnd + 1);
                int fixedStart = aliasesEnd + 2;
                // The recorded MVID identifies the exact binary the compile consumed.
                if (mapping.TryGetValue(new Guid(pdb.AsSpan(fixedStart + 8, 16)), out var identity))
                {
                    BitConverter.GetBytes(identity.Stamp).CopyTo(pdb, fixedStart);
                    identity.Mvid.ToByteArray().CopyTo(pdb, fixedStart + 8);
                    report.ReferenceRecordsUpdated++;
                }
                position = fixedStart + 24;
            }
        }

        string? MapDocument(string name)
        {
            // Deterministic source paths map the repository root to /_/.
            if (!name.StartsWith("/_/", StringComparison.Ordinal))
            {
                return null;
            }
            string path = Path.GetFullPath(Path.Combine(request.RepoRoot, name[3..]));
            return path.StartsWith(Path.Combine(request.RepoRoot, "artifacts", "obj"), StringComparison.OrdinalIgnoreCase) ? path : null;
        }

        byte[]? Transform(string name, byte[] content)
        {
            if (Path.GetExtension(name).ToLowerInvariant() is ".zip" or ".nupkg" or ".vsix")
            {
                return TransformArchive(name, content);
            }
            string sha = Hash(content);
            if (cache.TryGetValue(sha, out string? cached))
            {
                return cached is null ? null : Load(store, cached);
            }
            byte[]? result = null;
            bool isPe = TryReadMvid(content, out Guid mvid, out bool readyToRun);
            if (fixes.TryGetValue(sha, out string? fixedSha))
            {
                result = fixedSha == sha ? null : Load(store, fixedSha);
            }
            else if (isPe && readyToRun && compileOutputs.ContainsKey(mvid))
            {
                try
                {
                    result = TransformReadyToRun(content, mvid);
                }
                catch (Exception exception) when (exception is BadImageFormatException or ArgumentException or InvalidOperationException)
                {
                    report.Example("ReadyToRun image failed", $"{name}: {exception.Message}");
                }
            }
            if (isPe && !readyToRun && shippedReferenceHashes.TryGetValue(mvid, out string? reference))
            {
                // Confirms that stamping obj's reference assemblies by byte replacement agrees with
                // the stamper's result for shipped copies of the same assembly.
                if (Hash(result ?? content) == reference)
                {
                    report.ShippedReferenceAssembliesMatchingObj++;
                }
                else
                {
                    report.ShippedReferenceAssembliesDifferingFromObj++;
                    report.Example("shipped reference assembly differs from obj", name);
                }
            }
            cache[sha] = result is null ? null : Save(store, result);
            if (result is not null)
            {
                report.LeavesRewritten++;
            }
            return result;
        }

        byte[]? TransformArchive(string archiveName, byte[] content)
        {
            var changes = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            var hashes = new List<(string Old, string New)>();
            byte[]? manifest = null;
            using (var archive = new ZipArchive(new MemoryStream(content), ZipArchiveMode.Read))
            {
                foreach (var entry in archive.Entries.Where(entry => !entry.FullName.EndsWith('/')))
                {
                    byte[] data = Read(entry);
                    if (entry.FullName == "manifest.json")
                    {
                        manifest = data;
                    }
                    if (Transform(entry.Name, data) is { } updated)
                    {
                        changes[entry.FullName] = updated;
                        hashes.Add((Hash(data), Hash(updated)));
                    }
                }
            }
            if (changes.Count == 0)
            {
                return null;
            }

            // A VSIX manifest records each payload's SHA-256; the replacement has the same length, so
            // nothing else in the manifest moves.
            if (Path.GetExtension(archiveName).Equals(".vsix", StringComparison.OrdinalIgnoreCase) && manifest is not null && !changes.ContainsKey("manifest.json"))
            {
                byte[] updated = (byte[])manifest.Clone();
                int replaced = 0;
                foreach (var (oldHash, newHash) in hashes)
                {
                    replaced += ReplaceAll(updated, Encoding.ASCII.GetBytes(oldHash), Encoding.ASCII.GetBytes(newHash));
                    replaced += ReplaceAll(updated, Encoding.ASCII.GetBytes(oldHash.ToLowerInvariant()), Encoding.ASCII.GetBytes(newHash.ToLowerInvariant()));
                }
                if (replaced != 0)
                {
                    changes["manifest.json"] = updated;
                    report.VsixManifestHashesUpdated += replaced;
                }
            }

            // Update mode copies unchanged entries' compressed bytes as they are.
            var stream = new MemoryStream();
            stream.Write(content);
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Update, leaveOpen: true))
            {
                foreach (var (name, data) in changes)
                {
                    var entry = archive.GetEntry(name)!;
                    var time = entry.LastWriteTime;
                    using (var entryStream = entry.Open())
                    {
                        entryStream.SetLength(0);
                        entryStream.Write(data);
                    }
                    entry.LastWriteTime = time;
                }
            }
            report.ArchivesRewritten++;
            return stream.ToArray();
        }

        byte[]? TransformReadyToRun(byte[] content, Guid mvid)
        {
            // A ReadyToRun image carries its IL's MVID and, for version bubbles, the MVIDs of the
            // assemblies it was compiled against.
            byte[] result = (byte[])content.Clone();
            bool changed = false;
            if (mapping.TryGetValue(mvid, out var own))
            {
                changed |= ReplaceAll(result, mvid.ToByteArray(), own.Mvid.ToByteArray()) > 0;
            }
            foreach (int offset in ReadyToRunManifestMvids(result))
            {
                if (mapping.TryGetValue(new Guid(result.AsSpan(offset, 16)), out var referenced))
                {
                    referenced.Mvid.ToByteArray().CopyTo(result, offset);
                    changed = true;
                }
            }
            if (changed)
            {
                report.ReadyToRunImagesUpdated++;
            }
            return changed ? result : null;
        }
    }

    private static Verification Verify(string root, HashSet<string> names)
    {
        // Proves the identity algorithms against the ordinary build's own outputs.
        var verification = new Verification();
        var pdbs = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var pes = new List<(string Path, byte[] Content)>();
        foreach (var (parts, content) in Leaves(root))
        {
            if (!names.Contains(Path.GetFileName(parts[^1])) && !names.Contains(Path.ChangeExtension(Path.GetFileName(parts[^1]), ".dll")))
            {
                continue;
            }
            if (IsPortablePdb(content))
            {
                pdbs.TryAdd(Convert.ToHexString(PdbIdBytes(content)), content);
            }
            else if (TryReadMvid(content, out _, out bool readyToRun) && !readyToRun)
            {
                pes.Add((string.Join("/", parts), content));
            }
        }
        foreach (var (path, pe) in pes)
        {
            verification.PeChecked++;
            if (PeId(pe) == (ReadMvid(pe), ReadCoffStamp(pe)))
            {
                verification.PeReproduced++;
            }
            else if (verification.Mismatches.Count < ExampleLimit)
            {
                verification.Mismatches.Add("MVID " + path);
            }
        }
        foreach (var (id, pdb) in pdbs)
        {
            verification.PdbChecked++;
            if (PdbId(pdb).Id.AsSpan().SequenceEqual(Convert.FromHexString(id)))
            {
                verification.PdbReproduced++;
            }
            else if (verification.Mismatches.Count < ExampleLimit)
            {
                verification.Mismatches.Add("PDB ID " + id);
            }
        }
        return verification;
    }

    private static Replacements? CreateReplacements(Dictionary<string, string> values, out string? skipped)
    {
        var replacements = new Replacements([], []);
        for (int index = 0; index < ArtifactInventory.s_domains.Length; index++)
        {
            string domain = ArtifactInventory.s_domains[index];
            if (!values.ContainsKey(domain + "FileVersion"))
            {
                continue;
            }
            if (!values.TryGetValue(domain + "FileVersionMarker", out string? fileMarker) ||
                !values.TryGetValue(domain + "InformationalVersionMarker", out string? informationalMarker))
            {
                skipped = $"{domain} uses the default long markers; identity can only be recomputed for equal-length markers.";
                return null;
            }
            foreach (var (marker, value) in new[] { (fileMarker, values[domain + "FileVersion"]), (informationalMarker, values[domain + "InformationalVersion"]) })
            {
                if (marker.Length != value.Length)
                {
                    skipped = $"{domain} marker '{marker}' is not as long as '{value}'.";
                    return null;
                }
                Add(marker, value);
            }
            int component = 255 - index;
            replacements.Numeric.Add((FixedVersion(fileMarker), FixedVersion(values[domain + "FileVersion"])));
            replacements.Numeric.Add((FixedVersion($"{component}.{component}.{component}.0"), FixedVersion(values[domain + "ProductVersion"])));
        }
        if (values.TryGetValue("CompilerCommitHash", out string? commit))
        {
            Add(ArtifactInventory.CompilerCommitMarker, commit);
        }
        skipped = replacements.Bytes.Count == 0 ? "No version values were captured." : null;
        return replacements.Bytes.Count == 0 ? null : replacements;

        void Add(string marker, string value)
        {
            foreach (var encoding in new Encoding[] { Encoding.UTF8, Encoding.Unicode })
            {
                replacements.Bytes.Add((encoding.GetBytes(marker), encoding.GetBytes(value)));
            }
            replacements.Markers.Add(Encoding.UTF8.GetBytes(marker));
        }
    }

    private static byte[] FixedVersion(string text)
    {
        // VS_FIXEDFILEINFO stores a version as two DWORDs: (major << 16 | minor), (build << 16 | revision).
        var version = Version.Parse(text);
        return
        [
            .. BitConverter.GetBytes((uint)(version.Major << 16 | version.Minor)),
            .. BitConverter.GetBytes((uint)(version.Build << 16 | Math.Max(version.Revision, 0))),
        ];
    }

    private static byte[] StampInPlace(byte[] content, Replacements replacements)
    {
        byte[] result = (byte[])content.Clone();
        foreach (var (marker, value) in replacements.Bytes)
        {
            ReplaceAll(result, marker, value);
        }
        byte[] signature = BitConverter.GetBytes(0xFEEF04BDu);
        for (int offset = result.AsSpan().IndexOf(signature); offset >= 0;)
        {
            // dwSignature, dwStrucVersion, then the file and product versions.
            foreach (int field in new[] { offset + 8, offset + 16 })
            {
                foreach (var (marker, value) in replacements.Numeric)
                {
                    if (field + 8 <= result.Length && result.AsSpan(field, 8).SequenceEqual(marker))
                    {
                        value.CopyTo(result, field);
                        break;
                    }
                }
            }
            int next = result.AsSpan(offset + 4).IndexOf(signature);
            offset = next < 0 ? -1 : offset + 4 + next;
        }
        return result;
    }

    private static int ReplaceAll(byte[] content, byte[] marker, byte[] value)
    {
        int count = 0;
        for (int offset = content.AsSpan().IndexOf(marker); offset >= 0;)
        {
            value.CopyTo(content, offset);
            count++;
            int next = content.AsSpan(offset + marker.Length).IndexOf(marker);
            offset = next < 0 ? -1 : offset + marker.Length + next;
        }
        return count;
    }

    private static byte[] Deflate(byte[] content)
    {
        var output = new MemoryStream();
        using (var deflater = new DeflateStream(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            deflater.Write(content);
        }
        return output.ToArray();
    }

    private static IEnumerable<(string[] Parts, byte[] Content)> Leaves(string root)
    {
        foreach (string path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            foreach (var leaf in Leaves([Path.GetRelativePath(root, path)], File.ReadAllBytes(path)))
            {
                yield return leaf;
            }
        }
    }

    private static IEnumerable<(string[] Parts, byte[] Content)> Leaves(string[] parts, byte[] content)
    {
        if (Path.GetExtension(parts[^1]).ToLowerInvariant() is not (".zip" or ".nupkg" or ".vsix"))
        {
            yield return (parts, content);
            yield break;
        }
        using var archive = new ZipArchive(new MemoryStream(content), ZipArchiveMode.Read);
        foreach (var entry in archive.Entries.Where(entry => !entry.FullName.EndsWith('/')))
        {
            foreach (var leaf in Leaves([.. parts, entry.FullName], Read(entry)))
            {
                yield return leaf;
            }
        }
    }

    private static byte[] Read(ZipArchiveEntry entry)
    {
        using var stream = entry.Open();
        var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    private static string Hash(byte[] content) => Convert.ToHexString(SHA256.HashData(content));

    private static string Save(string store, byte[] content)
    {
        string sha = Hash(content);
        string path = Path.Combine(store, sha);
        if (!File.Exists(path))
        {
            File.WriteAllBytes(path, content);
        }
        return sha;
    }

    private static byte[] Load(string store, string sha) => File.ReadAllBytes(Path.Combine(store, sha));

    private static bool TryReadMvid(byte[] content, out Guid mvid, out bool readyToRun)
    {
        mvid = default;
        readyToRun = false;
        if (content.Length < 2 || content[0] != 'M' || content[1] != 'Z')
        {
            return false;
        }
        try
        {
            using var reader = new PEReader(new MemoryStream(content));
            if (!reader.HasMetadata)
            {
                return false;
            }
            var metadata = reader.GetMetadataReader();
            mvid = metadata.GetGuid(metadata.GetModuleDefinition().Mvid);
            readyToRun = reader.PEHeaders.CorHeader!.ManagedNativeHeaderDirectory.Size != 0;
            return true;
        }
        catch (Exception exception) when (exception is BadImageFormatException or InvalidOperationException or ArgumentException)
        {
            return false;
        }
    }

    private static bool IsPortablePdb(byte[] content)
    {
        if (content.Length < 4 || BitConverter.ToUInt32(content, 0) != 0x424A5342)
        {
            return false;
        }
        try
        {
            PdbStreamStart(content);
            return true;
        }
        catch (Exception exception) when (exception is InvalidDataException or ArgumentException or IndexOutOfRangeException)
        {
            return false;
        }
    }

    private static bool TryCodeViewId(byte[] pe, out string? id)
    {
        using var reader = new PEReader(new MemoryStream(pe));
        foreach (var entry in reader.ReadDebugDirectory())
        {
            if (entry.Type == DebugDirectoryEntryType.CodeView)
            {
                var codeView = reader.ReadCodeViewDebugDirectoryData(entry);
                id = Convert.ToHexString([.. codeView.Guid.ToByteArray(), .. BitConverter.GetBytes(entry.Stamp)]);
                return true;
            }
        }
        id = null;
        return false;
    }

    private static IEnumerable<Guid> ReferencedMvids(byte[] pdb)
    {
        var result = new List<Guid>();
        using var provider = MetadataReaderProvider.FromPortablePdbImage(pdb.ToImmutableArray());
        var metadata = provider.GetMetadataReader();
        foreach (var handle in metadata.CustomDebugInformation)
        {
            var information = metadata.GetCustomDebugInformation(handle);
            if (metadata.GetGuid(information.Kind) != s_metadataReferences)
            {
                continue;
            }
            byte[] blob = metadata.GetBlobBytes(information.Value);
            for (int position = 0; position < blob.Length;)
            {
                int nameEnd = Array.IndexOf(blob, (byte)0, position);
                int aliasesEnd = Array.IndexOf(blob, (byte)0, nameEnd + 1);
                int fixedStart = aliasesEnd + 2;
                result.Add(new Guid(blob.AsSpan(fixedStart + 8, 16)));
                position = fixedStart + 24;
            }
        }
        return result;
    }

    /// <returns>False when the PE embeds its PDB, which this cannot update.</returns>
    private static bool UpdateDebugDirectory(byte[] pe, BlobContentId pdbId, byte[] pdbHash)
    {
        bool complete = true;
        using var reader = new PEReader(new MemoryStream((byte[])pe.Clone()));
        var headers = reader.PEHeaders;
        headers.TryGetDirectoryOffset(headers.PEHeader!.DebugTableDirectory, out int table);
        int index = 0;
        foreach (var entry in reader.ReadDebugDirectory())
        {
            int entryOffset = table + index++ * 28;
            if (entry.Type == DebugDirectoryEntryType.CodeView)
            {
                // RSDS signature, GUID, age, path; the entry's timestamp carries the PDB stamp.
                pdbId.Guid.ToByteArray().CopyTo(pe, entry.DataPointer + 4);
                BitConverter.GetBytes(pdbId.Stamp).CopyTo(pe, entryOffset + 4);
            }
            else if (entry.Type == DebugDirectoryEntryType.PdbChecksum)
            {
                int algorithmEnd = Array.IndexOf(pe, (byte)0, entry.DataPointer);
                pdbHash.CopyTo(pe, algorithmEnd + 1);
            }
            else if (entry.Type == DebugDirectoryEntryType.EmbeddedPortablePdb)
            {
                complete = false;
            }
        }
        return complete;
    }

    private static (byte[] Id, byte[] Hash) PdbId(byte[] pdb)
    {
        byte[] copy = (byte[])pdb.Clone();
        Array.Clear(copy, PdbStreamStart(copy), 20);
        byte[] hash = SHA256.HashData(copy);
        var id = BlobContentId.FromHash(hash.ToImmutableArray());
        return ([.. id.Guid.ToByteArray(), .. BitConverter.GetBytes(id.Stamp)], hash);
    }

    private static byte[] PdbIdBytes(byte[] pdb) => pdb.AsSpan(PdbStreamStart(pdb), 20).ToArray();

    private static void WritePeId(byte[] pe, Guid mvid, uint stamp)
    {
        foreach (int offset in MvidOffsets(pe))
        {
            mvid.ToByteArray().CopyTo(pe, offset);
        }
        BitConverter.GetBytes(stamp).CopyTo(pe, CoffStampOffset(pe));
        int checksum = ChecksumOffset(pe);
        if (BitConverter.ToUInt32(pe, checksum) != 0)
        {
            BitConverter.GetBytes(PeChecksum(pe, checksum)).CopyTo(pe, checksum);
        }
    }

    private static (Guid Mvid, uint Stamp) PeId(byte[] pe)
    {
        // The emitter hashes the image before writing the MVID, timestamp, checksum, and any
        // strong-name signature, so those are zero in the hashed content.
        byte[] copy = (byte[])pe.Clone();
        foreach (int offset in MvidOffsets(copy))
        {
            Array.Clear(copy, offset, 16);
        }
        Array.Clear(copy, CoffStampOffset(copy), 4);
        Array.Clear(copy, ChecksumOffset(copy), 4);
        using (var reader = new PEReader(new MemoryStream(pe)))
        {
            if (reader.PEHeaders.TryGetDirectoryOffset(reader.PEHeaders.CorHeader!.StrongNameSignatureDirectory, out int signature))
            {
                Array.Clear(copy, signature, reader.PEHeaders.CorHeader.StrongNameSignatureDirectory.Size);
            }
        }
        var id = BlobContentId.FromHash(SHA256.HashData(copy).ToImmutableArray());
        return (id.Guid, id.Stamp);
    }

    private static Guid ReadMvid(byte[] pe) => new(pe.AsSpan(MvidOffsets(pe)[0], 16));
    private static uint ReadCoffStamp(byte[] pe) => BitConverter.ToUInt32(pe, CoffStampOffset(pe));

    private static int CoffStampOffset(byte[] pe)
    {
        using var reader = new PEReader(new MemoryStream(pe));
        return reader.PEHeaders.CoffHeaderStartOffset + 4;
    }

    private static int ChecksumOffset(byte[] pe)
    {
        using var reader = new PEReader(new MemoryStream(pe));
        return reader.PEHeaders.PEHeaderStartOffset + 64;
    }

    private static uint PeChecksum(byte[] pe, int checksumOffset)
    {
        ulong sum = 0;
        for (int offset = 0; offset < pe.Length; offset += 2)
        {
            if (offset == checksumOffset || offset == checksumOffset + 2)
            {
                continue;
            }
            sum += offset + 1 < pe.Length ? BitConverter.ToUInt16(pe, offset) : pe[offset];
            sum = (sum & 0xFFFF) + (sum >> 16);
        }
        sum = (sum & 0xFFFF) + (sum >> 16);
        return (uint)sum + (uint)pe.Length;
    }

    // Roslyn writes the MVID into the #GUID heap and, for reference assemblies, into a .mvid section.
    private static List<int> MvidOffsets(byte[] pe)
    {
        using var reader = new PEReader(new MemoryStream(pe));
        reader.PEHeaders.TryGetDirectoryOffset(reader.PEHeaders.CorHeader!.MetadataDirectory, out int metadataStart);
        var metadata = reader.GetMetadataReader();
        int heap = metadataStart + metadata.GetHeapMetadataOffset(HeapIndex.Guid);
        var offsets = new List<int> { heap + (MetadataTokens.GetHeapOffset(metadata.GetModuleDefinition().Mvid) - 1) * 16 };
        offsets.AddRange(reader.PEHeaders.SectionHeaders.Where(section => section.Name == ".mvid").Select(section => section.PointerToRawData));
        return offsets;
    }

    private static List<int> ReadyToRunManifestMvids(byte[] pe)
    {
        var result = new List<int>();
        using var reader = new PEReader(new MemoryStream(pe));
        var headers = reader.PEHeaders;
        if (!headers.TryGetDirectoryOffset(headers.CorHeader!.ManagedNativeHeaderDirectory, out int header) ||
            BitConverter.ToUInt32(pe, header) != 0x00525452)
        {
            return result;
        }
        int sections = BitConverter.ToInt32(pe, header + 12);
        for (int index = 0; index < sections; index++)
        {
            int entry = header + 16 + index * 12;
            if (BitConverter.ToInt32(pe, entry) != ReadyToRunManifestAssemblyMvids)
            {
                continue;
            }
            int rva = BitConverter.ToInt32(pe, entry + 4);
            int size = BitConverter.ToInt32(pe, entry + 8);
            var section = headers.SectionHeaders.First(section => rva >= section.VirtualAddress && rva < section.VirtualAddress + section.VirtualSize);
            int start = rva - section.VirtualAddress + section.PointerToRawData;
            for (int offset = start; offset + 16 <= start + size; offset += 16)
            {
                result.Add(offset);
            }
        }
        return result;
    }

    private static int PdbStreamStart(byte[] pdb) => StreamOffset(pdb, "#Pdb");

    /// <summary>
    /// Rewrites a portable PDB's blob heap with some blobs replaced. Roslyn's writer lays blobs out
    /// in insertion order and pads the heap to four bytes, so re-emitting every blob in order
    /// reproduces what the compiler writes for the new content. Document names and import scopes
    /// encode heap offsets of earlier blobs, so they are re-encoded through the offset map.
    /// </summary>
    private static byte[]? RebuildBlobHeap(byte[] pdb, Dictionary<int, byte[]> replacements, out string? failure)
    {
        using var provider = MetadataReaderProvider.FromPortablePdbImage(pdb.ToImmutableArray());
        var metadata = provider.GetMetadataReader();
        int heapStart = metadata.GetHeapMetadataOffset(HeapIndex.Blob);
        int heapSize = metadata.GetHeapSize(HeapIndex.Blob);
        var names = metadata.Documents.Select(handle => MetadataTokens.GetHeapOffset(metadata.GetDocument(handle).Name)).ToHashSet();
        var imports = metadata.ImportScopes.Select(handle => MetadataTokens.GetHeapOffset(metadata.GetImportScope(handle).ImportsBlob)).ToHashSet();

        // Trailing zeros after the last non-empty blob are alignment padding.
        var blobs = new List<BlobHandle>();
        int used = 1;
        for (var blob = MetadataTokens.BlobHandle(0); ;)
        {
            blob = metadata.GetNextHandle(blob);
            if (blob.IsNil)
            {
                break;
            }
            blobs.Add(blob);
            int length = metadata.GetBlobReader(blob).Length;
            if (length != 0)
            {
                used = MetadataTokens.GetHeapOffset(blob) + CompressedIntegerSize(length) + length;
            }
        }

        var map = new Dictionary<int, int> { [0] = 0 };
        var heap = new List<byte>(heapSize + 1024) { 0 };
        foreach (var blob in blobs)
        {
            int offset = MetadataTokens.GetHeapOffset(blob);
            if (offset >= used)
            {
                break;
            }
            byte[]? content = replacements.TryGetValue(offset, out byte[]? replacement) ? replacement : metadata.GetBlobBytes(blob);
            if (names.Contains(offset))
            {
                // A document name is a separator byte followed by the heap offsets of its parts.
                content = RemapOffsets(content, 1, map);
            }
            else if (imports.Contains(offset))
            {
                content = RemapImports(content, map);
            }
            if (content is null)
            {
                failure = $"blob at {offset} refers to a later blob";
                return null;
            }
            map[offset] = heap.Count;
            heap.AddRange(CompressedInteger(content.Length));
            heap.AddRange(content);
        }
        while (heap.Count % 4 != 0)
        {
            heap.Add(0);
        }

        int indexSize = (pdb[StreamOffset(pdb, "#~") + 6] & 0x04) != 0 ? 4 : 2;
        // Index width follows heap size; a change in width would move every table row.
        if (indexSize == 4 != heapSize >= 0x10000 || indexSize == 4 != heap.Count >= 0x10000)
        {
            failure = $"blob index width would change ({heapSize} -> {heap.Count})";
            return null;
        }

        byte[] result = (byte[])pdb.Clone();
        foreach (var (table, columns) in BlobColumns(metadata, indexSize))
        {
            int rows = metadata.GetTableRowCount(table);
            int rowSize = metadata.GetTableRowSize(table);
            int tableStart = metadata.GetTableMetadataOffset(table);
            for (int row = 0; row < rows; row++)
            {
                foreach (int column in columns)
                {
                    int position = tableStart + row * rowSize + column;
                    int value = indexSize == 4 ? BitConverter.ToInt32(result, position) : BitConverter.ToUInt16(result, position);
                    if (!map.TryGetValue(value, out int mapped))
                    {
                        failure = $"{table} refers to blob offset {value}, which is not a blob start";
                        return null;
                    }
                    if (indexSize == 4)
                    {
                        BitConverter.GetBytes(mapped).CopyTo(result, position);
                    }
                    else
                    {
                        BitConverter.GetBytes((ushort)mapped).CopyTo(result, position);
                    }
                }
            }
        }

        // Rewrite the stream headers: the blob heap's size and the offsets of streams after it.
        int delta = heap.Count - heapSize;
        int versionLength = BitConverter.ToInt32(result, 12);
        int header = 16 + versionLength + 2;
        int streams = BitConverter.ToUInt16(result, header);
        header += 2;
        for (int i = 0; i < streams; i++)
        {
            int streamOffset = BitConverter.ToInt32(result, header);
            int nameStart = header + 8;
            int nameEnd = Array.IndexOf(result, (byte)0, nameStart);
            if (streamOffset == heapStart)
            {
                BitConverter.GetBytes(heap.Count).CopyTo(result, header + 4);
            }
            else if (streamOffset > heapStart)
            {
                BitConverter.GetBytes(streamOffset + delta).CopyTo(result, header);
            }
            header = (nameEnd + 1 + 3) & ~3;
        }
        failure = null;
        return [.. result.AsSpan(0, heapStart), .. heap, .. result.AsSpan(heapStart + heapSize)];
    }

    /// <summary>
    /// Re-encodes a blob of compressed blob offsets after a fixed prefix. Returns null when an
    /// offset refers to a blob not yet placed.
    /// </summary>
    private static byte[]? RemapOffsets(byte[] content, int prefix, Dictionary<int, int> map)
    {
        var result = new List<byte>(content.AsSpan(0, prefix).ToArray());
        int position = prefix;
        while (position < content.Length)
        {
            int value = ReadCompressedInteger(content, ref position);
            if (!map.TryGetValue(value, out int mapped))
            {
                return null;
            }
            result.AddRange(CompressedInteger(mapped));
        }
        return [.. result];
    }

    private static byte[]? RemapImports(byte[] content, Dictionary<int, int> map)
    {
        // Each import is a kind followed by its operands; B marks blob offsets, K values kept as-is.
        string[] layouts = ["", "B", "KB", "K", "BB", "B", "BK", "BB", "BKB", "BK"];
        var result = new List<byte>(content.Length);
        int position = 0;
        while (position < content.Length)
        {
            int kind = ReadCompressedInteger(content, ref position);
            if (kind <= 0 || kind >= layouts.Length)
            {
                return null;
            }
            result.AddRange(CompressedInteger(kind));
            foreach (char operand in layouts[kind])
            {
                int value = ReadCompressedInteger(content, ref position);
                if (operand == 'B')
                {
                    if (!map.TryGetValue(value, out value))
                    {
                        return null;
                    }
                }
                result.AddRange(CompressedInteger(value));
            }
        }
        return [.. result];
    }

    private static int ReadCompressedInteger(byte[] content, ref int position)
    {
        byte first = content[position];
        if ((first & 0x80) == 0)
        {
            position += 1;
            return first;
        }
        if ((first & 0xC0) == 0x80)
        {
            int value = (first & 0x3F) << 8 | content[position + 1];
            position += 2;
            return value;
        }
        int large = (first & 0x1F) << 24 | content[position + 1] << 16 | content[position + 2] << 8 | content[position + 3];
        position += 4;
        return large;
    }

    private static int StreamOffset(byte[] metadata, string name)
    {
        int versionLength = BitConverter.ToInt32(metadata, 12);
        int position = 16 + versionLength + 2;
        int count = BitConverter.ToUInt16(metadata, position);
        position += 2;
        for (int i = 0; i < count; i++)
        {
            int nameStart = position + 8;
            int nameEnd = Array.IndexOf(metadata, (byte)0, nameStart);
            if (Encoding.ASCII.GetString(metadata, nameStart, nameEnd - nameStart) == name)
            {
                return BitConverter.ToInt32(metadata, position);
            }
            position = (nameEnd + 1 + 3) & ~3;
        }
        throw new InvalidDataException($"No {name} stream.");
    }

    private static IEnumerable<(TableIndex Table, int[] Columns)> BlobColumns(MetadataReader metadata, int blob)
    {
        // Portable PDB schema: Document(Name blob, HashAlgorithm guid, Hash blob, Language guid);
        // MethodDebugInformation(Document, SequencePoints blob); LocalConstant(Name string,
        // Signature blob); ImportScope(Parent, Imports blob); CustomDebugInformation(Parent, Kind
        // guid, Value blob). The trailing blob column ends each of the last four rows.
        int documentRow = metadata.GetTableRowSize(TableIndex.Document);
        int guid = (documentRow - 2 * blob) / 2;
        yield return (TableIndex.Document, [0, blob + guid]);
        foreach (var table in new[] { TableIndex.MethodDebugInformation, TableIndex.LocalConstant, TableIndex.ImportScope, TableIndex.CustomDebugInformation })
        {
            yield return (table, [metadata.GetTableRowSize(table) - blob]);
        }
    }

    private static int CompressedIntegerSize(int value) => value < 0x80 ? 1 : value < 0x4000 ? 2 : 4;

    private static byte[] CompressedInteger(int value) => value switch
    {
        < 0x80 => [(byte)value],
        < 0x4000 => [(byte)(0x80 | value >> 8), (byte)value],
        _ => [(byte)(0xC0 | value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value],
    };

    private static int BlobStart(MetadataReader metadata, BlobHandle handle)
    {
        int size = metadata.GetBlobReader(handle).Length;
        int prefix = size < 0x80 ? 1 : size < 0x4000 ? 2 : 4;
        return metadata.GetHeapMetadataOffset(HeapIndex.Blob) + MetadataTokens.GetHeapOffset(handle) + prefix;
    }
}
