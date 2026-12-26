// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Immutable;
using System.IO.Compression;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text.Json;

/// <summary>
/// Reports which bytes differ between two artifact trees and attributes each differing byte to a
/// named PE or Portable PDB region. This measures how far stamped outputs are from byte identity;
/// it is not an equivalence verdict.
/// </summary>
internal static class RawDifferences
{
    private const int ExampleLimit = 5;
    private const int LeafLimit = 3000;
    private static readonly JsonSerializerOptions s_json = new() { WriteIndented = true };
    private static readonly HashSet<string> s_signatureRegions =
        ["Authenticode signature", "PE checksum", "Strong-name signature", "Package signature"];
    private static readonly Dictionary<Guid, string> s_customDebugInformation = new()
    {
        [new Guid("0E8A571B-6926-466E-B4AD-8AB04611F5FE")] = "PDB embedded source",
        [new Guid("7E4D4708-096E-4C5C-AEDA-CB10BA6A740D")] = "PDB metadata references",
        [new Guid("CC110556-A091-4D38-9FEC-25AB9A351A6A")] = "PDB SourceLink",
        [new Guid("B5FEEC05-8CD0-4A83-96DA-466284BB4BD8")] = "PDB compilation options",
    };

    public static void Report(string referenceRoot, string stampedRoot, string reportPath)
    {
        var report = new Accumulator();
        var left = Files(referenceRoot);
        var right = Files(stampedRoot);
        foreach (string path in left.Keys.Union(right.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            if (!left.TryGetValue(path, out string? expected))
            {
                report.Extra++;
            }
            else if (!right.TryGetValue(path, out string? actual))
            {
                report.Missing++;
            }
            else
            {
                Walk([path], File.ReadAllBytes(expected), File.ReadAllBytes(actual), report);
            }
        }

        File.WriteAllText(reportPath, JsonSerializer.Serialize(new
        {
            report.Leaves,
            report.Identical,
            Different = report.Leaves - report.Identical,
            report.SignatureOnly,
            report.Missing,
            report.Extra,
            Kinds = report.Kinds.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .ToDictionary(pair => pair.Key, pair => pair.Value),
            Regions = report.Regions.OrderByDescending(pair => pair.Value.Leaves).ThenBy(pair => pair.Key, StringComparer.Ordinal)
                .ToDictionary(pair => pair.Key, pair => pair.Value),
            DifferentLeaves = report.DifferentLeaves,
            DifferentLeavesTruncated = report.Leaves - report.Identical > report.DifferentLeaves.Count,
        }, s_json));
        Console.WriteLine($"RAWDIFF leaves={report.Leaves} identical={report.Identical} different={report.Leaves - report.Identical} signatureOnly={report.SignatureOnly} missing={report.Missing} extra={report.Extra}");
    }

    private static Dictionary<string, string> Files(string root) =>
        Directory.GetFiles(root, "*", SearchOption.AllDirectories)
            .ToDictionary(file => Path.GetRelativePath(root, file), file => file, StringComparer.Ordinal);

    private static void Walk(string[] parts, byte[] expected, byte[] actual, Accumulator report)
    {
        if (Path.GetExtension(parts[^1]).ToLowerInvariant() is ".zip" or ".nupkg" or ".vsix")
        {
            using var leftArchive = new ZipArchive(new MemoryStream(expected), ZipArchiveMode.Read);
            using var rightArchive = new ZipArchive(new MemoryStream(actual), ZipArchiveMode.Read);
            var entries = rightArchive.Entries.Where(entry => !entry.FullName.EndsWith('/'))
                .ToDictionary(entry => entry.FullName, StringComparer.Ordinal);
            foreach (var entry in leftArchive.Entries.Where(entry => !entry.FullName.EndsWith('/')))
            {
                if (!entries.Remove(entry.FullName, out var other))
                {
                    report.Missing++;
                    continue;
                }
                Walk([.. parts, entry.FullName], Read(entry), Read(other), report);
            }
            report.Extra += entries.Count;
            return;
        }

        report.Leaves++;
        if (expected.AsSpan().SequenceEqual(actual))
        {
            report.Identical++;
            return;
        }

        string kind = IsPackageSignature(parts[^1]) ? "package signature" : Kind(expected);
        var regions = new SortedDictionary<string, int>(StringComparer.Ordinal);
        if (kind is "managed PE" or "native PE")
        {
            // Authenticode signatures are appended and vary in length, so compare the signed
            // images without them; otherwise a signature change hides every other region.
            (expected, byte[] expectedCertificates) = SplitAuthenticode(expected);
            (actual, byte[] actualCertificates) = SplitAuthenticode(actual);
            if (!expectedCertificates.AsSpan().SequenceEqual(actualCertificates))
            {
                regions["Authenticode signature"] = Math.Max(expectedCertificates.Length, actualCertificates.Length);
            }
        }
        if (kind == "package signature")
        {
            regions["Package signature"] = Math.Max(expected.Length, actual.Length);
        }
        else if (expected.Length != actual.Length)
        {
            regions["Length changed"] = actual.Length - expected.Length;
        }
        else
        {
            var layout = kind switch
            {
                "managed PE" or "native PE" => PeRegions(expected),
                "portable PDB" => PdbRegions(expected, 0, expected.Length, "PDB"),
                _ => [],
            };
            for (int offset = 0; offset < expected.Length; offset++)
            {
                if (expected[offset] != actual[offset])
                {
                    string name = layout.FirstOrDefault(region => offset >= region.Start && offset < region.Start + region.Length).Name ?? "Other";
                    regions[name] = regions.GetValueOrDefault(name) + 1;
                }
            }
        }
        if (regions.Keys.All(s_signatureRegions.Contains))
        {
            report.SignatureOnly++;
        }

        string path = JsonSerializer.Serialize(parts);
        var counts = report.Kinds.TryGetValue(kind, out var existing) ? existing : report.Kinds[kind] = new KindCounts();
        counts.Different++;
        if (expected.Length != actual.Length)
        {
            counts.LengthChanged++;
        }
        foreach (var (name, bytes) in regions)
        {
            var region = report.Regions.TryGetValue(name, out var value) ? value : report.Regions[name] = new RegionCounts();
            region.Leaves++;
            region.Bytes += Math.Abs((long)bytes);
            if (region.Examples.Count < ExampleLimit)
            {
                region.Examples.Add(path);
            }
        }
        if (report.DifferentLeaves.Count < LeafLimit)
        {
            report.DifferentLeaves.Add(new DifferentLeaf(path, kind, regions));
        }
    }

    private static bool IsPackageSignature(string name) =>
        name.Equals(".signature.p7s", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("package/services/digital-signature/", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Separates an appended Authenticode certificate table from the image it signs. The image
    /// keeps its length up to the table, with the certificate directory entry cleared.
    /// </summary>
    private static (byte[] Image, byte[] Certificates) SplitAuthenticode(byte[] image)
    {
        try
        {
            using var pe = new PEReader(new MemoryStream(image));
            var headers = pe.PEHeaders;
            var directory = headers.PEHeader!.CertificateTableDirectory;
            int start = directory.RelativeVirtualAddress;
            if (directory.Size == 0 || start + directory.Size != image.Length)
            {
                return (image, []);
            }
            byte[] signed = image.AsSpan(0, start).ToArray();
            int entry = headers.PEHeaderStartOffset + (headers.PEHeader.Magic == PEMagic.PE32 ? 96 : 112) + 4 * 8;
            signed.AsSpan(entry, 8).Clear();
            return (signed, image.AsSpan(start).ToArray());
        }
        catch (BadImageFormatException)
        {
            return (image, []);
        }
    }

    private static string Kind(byte[] content)
    {
        if (content.AsSpan().StartsWith("BSJB"u8))
        {
            return "portable PDB";
        }
        if (content.Length >= 2 && content[0] == 'M' && content[1] == 'Z')
        {
            try
            {
                using var pe = new PEReader(new MemoryStream(content));
                return pe.PEHeaders.CorHeader is null ? "native PE" : "managed PE";
            }
            catch (BadImageFormatException)
            {
                return "malformed PE";
            }
        }
        return "other";
    }

    /// <summary>
    /// Returns regions in priority order; a byte belongs to the first region containing it, so
    /// identity fields are listed before the streams and sections that contain them.
    /// </summary>
    private static List<Region> PeRegions(byte[] image)
    {
        var regions = new List<Region>();
        try
        {
            using var pe = new PEReader(new MemoryStream(image));
            var headers = pe.PEHeaders;
            regions.Add(new("COFF timestamp", headers.CoffHeaderStartOffset + 4, 4));
            regions.Add(new("PE checksum", headers.PEHeaderStartOffset + 64, 4));
            if (headers.TryGetDirectoryOffset(headers.PEHeader!.DebugTableDirectory, out int debugTable))
            {
                regions.Add(new("Debug directory", debugTable, headers.PEHeader.DebugTableDirectory.Size));
                foreach (var entry in pe.ReadDebugDirectory())
                {
                    regions.Add(new("Debug data: " + entry.Type, entry.DataPointer, entry.DataSize));
                }
            }
            var certificates = headers.PEHeader.CertificateTableDirectory;
            if (certificates.Size > 0)
            {
                // The certificate table directory holds a file offset rather than an RVA.
                regions.Add(new("Authenticode signature", certificates.RelativeVirtualAddress, certificates.Size));
            }
            if (headers.CorHeader is { } cor)
            {
                Add("Strong-name signature", cor.StrongNameSignatureDirectory);
                Add("Managed resources", cor.ResourcesDirectory);
                if (headers.TryGetDirectoryOffset(cor.MetadataDirectory, out int metadataStart))
                {
                    var metadata = pe.GetMetadataReader();
                    var mvid = metadata.GetModuleDefinition().Mvid;
                    if (!mvid.IsNil)
                    {
                        int guidHeap = metadataStart + metadata.GetHeapMetadataOffset(HeapIndex.Guid);
                        regions.Add(new("MVID", guidHeap + (MetadataTokens.GetHeapOffset(mvid) - 1) * 16, 16));
                    }
                    AddCustomAttributeValues(metadata, metadataStart);
                    regions.AddRange(Streams(image, metadataStart, cor.MetadataDirectory.Size, "Metadata"));
                }
            }
            Add("Win32 resources", headers.PEHeader.ResourceTableDirectory);
            foreach (var section in headers.SectionHeaders)
            {
                string name = section.Name == ".mvid" ? "MVID" : "Section " + section.Name;
                regions.Add(new(name, section.PointerToRawData, section.SizeOfRawData));
            }
            regions.Add(new("PE headers", 0, headers.PEHeader.SizeOfHeaders));

            void Add(string name, DirectoryEntry directory)
            {
                if (directory.Size > 0 && headers.TryGetDirectoryOffset(directory, out int offset))
                {
                    regions.Add(new(name, offset, directory.Size));
                }
            }

            void AddCustomAttributeValues(MetadataReader metadata, int metadataStart)
            {
                int blobHeap = metadataStart + metadata.GetHeapMetadataOffset(HeapIndex.Blob);
                foreach (var handle in metadata.GetCustomAttributes(EntityHandle.AssemblyDefinition))
                {
                    var attribute = metadata.GetCustomAttribute(handle);
                    string? type = AttributeTypeName(metadata, attribute.Constructor);
                    if (type is "System.Reflection.AssemblyFileVersionAttribute" or "System.Reflection.AssemblyInformationalVersionAttribute"
                        or "Microsoft.CodeAnalysis.CommitHashAttribute")
                    {
                        regions.Add(BlobRegion("Version attribute value", metadata, attribute.Value, blobHeap));
                    }
                }
            }
        }
        catch (BadImageFormatException)
        {
            regions.Clear();
        }
        return regions;
    }

    private static List<Region> PdbRegions(byte[] content, int start, int length, string prefix)
    {
        var regions = new List<Region>();
        try
        {
            var streams = Streams(content, start, length, prefix);
            var pdbStream = streams.FirstOrDefault(stream => stream.Name == prefix + " #Pdb");
            if (pdbStream.Name is not null)
            {
                regions.Add(new("PDB ID", pdbStream.Start, 20));
            }
            using var provider = MetadataReaderProvider.FromPortablePdbImage(content.AsMemory(start, length).ToArray().ToImmutableArray());
            var metadata = provider.GetMetadataReader();
            int blobHeap = start + metadata.GetHeapMetadataOffset(HeapIndex.Blob);
            foreach (var handle in metadata.Documents)
            {
                var document = metadata.GetDocument(handle);
                if (!document.Hash.IsNil)
                {
                    regions.Add(BlobRegion("PDB document checksum", metadata, document.Hash, blobHeap));
                }
            }
            foreach (var handle in metadata.CustomDebugInformation)
            {
                var information = metadata.GetCustomDebugInformation(handle);
                if (!information.Value.IsNil && s_customDebugInformation.TryGetValue(metadata.GetGuid(information.Kind), out string? name))
                {
                    regions.Add(BlobRegion(name, metadata, information.Value, blobHeap));
                }
            }
            regions.AddRange(streams);
        }
        catch (BadImageFormatException)
        {
            regions.Clear();
        }
        return regions;
    }

    /// <summary>
    /// Parses the ECMA-335 metadata root so each stream can be reported separately.
    /// </summary>
    private static List<Region> Streams(byte[] content, int start, int length, string prefix)
    {
        var reader = new BinaryReader(new MemoryStream(content, start, length));
        reader.BaseStream.Position = 12;
        int versionLength = reader.ReadInt32();
        reader.BaseStream.Position = 16 + versionLength + 2;
        int count = reader.ReadUInt16();
        var regions = new List<Region>();
        for (int index = 0; index < count; index++)
        {
            int offset = reader.ReadInt32();
            int size = reader.ReadInt32();
            var name = new List<byte>();
            for (byte value; (value = reader.ReadByte()) != 0;)
            {
                name.Add(value);
            }
            reader.BaseStream.Position = (reader.BaseStream.Position + 3) & ~3;
            regions.Add(new($"{prefix} {System.Text.Encoding.ASCII.GetString(name.ToArray())}", start + offset, size));
        }
        regions.Add(new($"{prefix} header", start, (int)reader.BaseStream.Position));
        return regions;
    }

    private static Region BlobRegion(string name, MetadataReader metadata, BlobHandle handle, int heapStart)
    {
        int offset = MetadataTokens.GetHeapOffset(handle);
        int size = metadata.GetBlobReader(handle).Length;
        int prefix = size < 0x80 ? 1 : size < 0x4000 ? 2 : 4;
        return new(name, heapStart + offset, prefix + size);
    }

    private static string? AttributeTypeName(MetadataReader metadata, EntityHandle constructor)
    {
        var type = constructor.Kind switch
        {
            HandleKind.MemberReference => metadata.GetMemberReference((MemberReferenceHandle)constructor).Parent,
            HandleKind.MethodDefinition => metadata.GetMethodDefinition((MethodDefinitionHandle)constructor).GetDeclaringType(),
            _ => default,
        };
        return type.Kind switch
        {
            HandleKind.TypeReference => Name(metadata.GetTypeReference((TypeReferenceHandle)type).Namespace, metadata.GetTypeReference((TypeReferenceHandle)type).Name),
            HandleKind.TypeDefinition => Name(metadata.GetTypeDefinition((TypeDefinitionHandle)type).Namespace, metadata.GetTypeDefinition((TypeDefinitionHandle)type).Name),
            _ => null,
        };

        string Name(StringHandle ns, StringHandle name) => metadata.GetString(ns) + "." + metadata.GetString(name);
    }

    private static byte[] Read(ZipArchiveEntry entry)
    {
        using var stream = entry.Open();
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    private readonly record struct Region(string Name, int Start, int Length);

    private sealed record DifferentLeaf(string Path, string Kind, SortedDictionary<string, int> Regions);

    private sealed class KindCounts
    {
        public int Different { get; set; }
        public int LengthChanged { get; set; }
    }

    private sealed class RegionCounts
    {
        public int Leaves { get; set; }
        public long Bytes { get; set; }
        public List<string> Examples { get; } = [];
    }

    private sealed class Accumulator
    {
        public int Leaves { get; set; }
        public int Identical { get; set; }
        public int SignatureOnly { get; set; }
        public int Missing { get; set; }
        public int Extra { get; set; }
        public Dictionary<string, KindCounts> Kinds { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, RegionCounts> Regions { get; } = new(StringComparer.Ordinal);
        public List<DifferentLeaf> DifferentLeaves { get; } = [];
    }
}
