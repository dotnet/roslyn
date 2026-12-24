// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using System.IO.Compression;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

internal static class ArtifactInventory
{
    private static readonly JsonSerializerOptions s_json = new() { WriteIndented = true };
    internal static readonly string[] s_domains = ["Roslyn", "Razor", "RoslynAuto", "RazorVsix", "EditorConfig"];
    internal const string CompilerCommitMarker = "STAMP-COMMIT-wwwwwwwwwwwwwwwwwwwwwwwwwww";

    public static void Write<T>(string path, T value) =>
        File.WriteAllText(path, JsonSerializer.Serialize(value, s_json));

    public static void Create(string root, string valuesPath, string inventoryPath)
    {
        var values = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(valuesPath))!;
        var markers = Markers(values);
        var inventory = new List<Artifact>();
        var containers = new List<VsixComparison.Container>();
        Visit(root, (parts, content, facts) =>
        {
            var surfaces = new Dictionary<string, string>(StringComparer.Ordinal);
            if (facts is not null)
            {
                foreach (var (field, current) in facts.Versions)
                {
                    if (markers.TryGetValue(current, out var marker))
                    {
                        string key = marker.Domain + (field == "FixedProductVersion" ? "ProductVersion" : marker.Suffix);
                        surfaces.Add(field, values[key]);
                    }
                    else if (current.Contains("-STAMP+", StringComparison.Ordinal) || current == CompilerCommitMarker)
                    {
                        throw new InvalidDataException($"Unrecognized PE marker at {Display(parts)}: {field}={current}");
                    }
                }
            }
            else if (Path.GetExtension(parts[^1]) is ".json" or ".pkgdef")
            {
                var encoding = TextEncoding(content);
                foreach (var (marker, descriptor) in markers)
                {
                    if (content.AsSpan().IndexOf(encoding.GetBytes(marker)) >= 0)
                    {
                        surfaces.Add(marker, values[descriptor.Domain + descriptor.Suffix]);
                    }
                }
            }

            inventory.Add(new Artifact(parts, Convert.ToHexString(SHA256.HashData(content)), facts, surfaces,
                RegistrationHash(parts, content), ExtensionHash(parts, content), ComparisonMetadata(parts, content),
                InstallerMetadata.EmbeddedFileContentHash(parts, content), content.LongLength, MachOSigning.Inspect(parts, content)));
        }, containers);
        Write(inventoryPath, inventory);
        Write(inventoryPath + ".containers.json", containers);
        var failures = InstallerMetadata.EmbeddedFileFailures(inventory, containers);
        if (failures.Count != 0)
        {
            throw new InvalidDataException(string.Join(Environment.NewLine, failures.Take(20)));
        }
        Console.WriteLine($"INVENTORY leaves={inventory.Count} markerSurfaces={inventory.Sum(a => a.Expected.Count)} nonWindowsPe={inventory.Count(a => a.Expected.Count > 0 && a.Facts?.NonWindowsPe == true)}");
    }

    public static void Verify(string root, string inventoryPath, string reportPath, bool signed)
    {
        var before = Read(inventoryPath).ToDictionary(a => Display(a.Parts), StringComparer.Ordinal);
        var failures = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var actualInventory = new List<Artifact>();
        var containers = new List<VsixComparison.Container>();
        var originalContainers = VsixComparison.ReadContainers(inventoryPath)
            .ToDictionary(container => Display(container.Parts), StringComparer.Ordinal);
        var signedMetadata = new HashSet<string>(StringComparer.Ordinal);
        int surfaces = 0;
        Visit(root, (parts, content, facts) =>
        {
            string path = Display(parts);
            if (signed && parts.Length > 1 && parts[^1] == ".signature.p7s"
                && Path.GetExtension(parts[^2]).Equals(".nupkg", StringComparison.OrdinalIgnoreCase))
            {
                if (before.ContainsKey(path) && !seen.Add(path))
                {
                    throw new InvalidDataException($"Duplicate NuGet signature leaf: {path}");
                }
                return;
            }
            if (!seen.Add(path) || !before.TryGetValue(path, out var original))
            {
                throw new InvalidDataException($"Unexpected or duplicate leaf: {path}");
            }
            string hash = Convert.ToHexString(SHA256.HashData(content));
            actualInventory.Add(new Artifact(parts, hash, facts, new Dictionary<string, string>(),
                RegistrationHash(parts, content), ExtensionHash(parts, content), ComparisonMetadata(parts, content),
                InstallerMetadata.EmbeddedFileContentHash(parts, content), content.LongLength, MachOSigning.Inspect(parts, content)));
            if (original.Expected.Count == 0)
            {
                if (signed && original.Facts is { } unchangedFacts && facts is not null)
                {
                    if (unchangedFacts.Identity != facts.Identity || unchangedFacts.IlHash != facts.IlHash
                        || unchangedFacts.Mvid != facts.Mvid || unchangedFacts.DebugHash != facts.DebugHash
                        || unchangedFacts.Machine != facts.Machine
                        || unchangedFacts.Versions.Any(p => !facts.Versions.TryGetValue(p.Key, out var value) || value != p.Value))
                    {
                        failures.Add($"{path}: signing changed an unselected PE's identity or content surfaces.");
                    }
                }
                else if (original.Hash != hash && !(signed && Path.GetExtension(parts[^1]) == ".cat")
                    && !(signed && Path.GetExtension(parts[^1]) == ".ps1"
                        && PowerShellSigning.IsSignatureOnlyChange(content, original.Hash))
                    && !(signed && original.MachO is { } native
                        && actualInventory[^1].MachO is { HasCmsSignature: true } signedNative
                        && native.ImageHash == signedNative.ImageHash)
                    && !signedMetadata.Contains(path)
                    && !(original.EmbeddedFileContentHash is { } manifest
                        && manifest == actualInventory[^1].EmbeddedFileContentHash))
                {
                    failures.Add($"{path}: an unselected leaf changed.");
                }
                return;
            }
            if (original.Facts is { } originalFacts)
            {
                if (facts is null || originalFacts.Identity != facts.Identity || originalFacts.Mvid != facts.Mvid
                    || originalFacts.IlHash != facts.IlHash || originalFacts.DebugHash != facts.DebugHash
                    || originalFacts.Machine != facts.Machine)
                {
                    failures.Add($"{path}: assembly identity, MVID, IL, or debug directory changed.");
                }
                foreach (var (field, expected) in original.Expected)
                {
                    string normalized = field.StartsWith("Fixed", StringComparison.Ordinal) ? Normalize(expected) : expected;
                    if (facts is null || !facts.Versions.TryGetValue(field, out var actual) || actual != normalized)
                    {
                        failures.Add($"{path}: {field} expected '{normalized}'.");
                    }
                    surfaces++;
                }
            }
            else
            {
                var encoding = TextEncoding(content);
                foreach (var (marker, expected) in original.Expected)
                {
                    if (content.AsSpan().IndexOf(encoding.GetBytes(marker)) >= 0
                        || content.AsSpan().IndexOf(encoding.GetBytes(expected)) < 0)
                    {
                        failures.Add($"{path}: text marker survives or replacement is missing.");
                    }
                    surfaces++;
                }
            }
        }, containers, signed ? before : null, originalContainers, signedMetadata);
        failures.AddRange(before.Keys.Except(seen, StringComparer.Ordinal).Select(p => $"{p}: missing leaf."));
        failures.AddRange(InstallerMetadata.EmbeddedFileFailures(actualInventory, containers));
        Write(reportPath + ".inventory.json", actualInventory);
        Write(reportPath + ".inventory.json.containers.json", containers);
        Write(reportPath, new { success = failures.Count == 0, leaves = seen.Count, surfaces, failures });
        Console.WriteLine($"VERIFY leaves={seen.Count} surfaces={surfaces} failures={failures.Count}");
        if (failures.Count != 0)
        {
            throw new InvalidDataException(string.Join(Environment.NewLine, failures.Take(20)));
        }
    }

    public static void Apply(string validatedRoot, string outputRoot, string inventoryPath)
    {
        if (Read(inventoryPath).Count == 0)
        {
            throw new InvalidDataException("Cannot publish an empty artifact inventory.");
        }
        int replaced = 0;
        foreach (string source in Directory.GetFiles(validatedRoot, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(validatedRoot, source);
            string destination = Path.Combine(outputRoot, relative);
            if (!File.Exists(destination))
            {
                throw new FileNotFoundException("Publication input disappeared.", destination);
            }
            if (Hash(source) == Hash(destination))
            {
                continue;
            }
            // Replacing the directory entry preserves marker-space obj/cache files sharing the old inode.
            string temporary = destination + ".versionstamp-" + Guid.NewGuid().ToString("N");
            try
            {
                File.Copy(source, temporary);
                File.SetAttributes(destination, File.GetAttributes(destination) & ~FileAttributes.ReadOnly);
                File.Move(temporary, destination, overwrite: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                throw new IOException($"Cannot replace publication output '{destination}'. Close any process mapping that output before stamping.", exception);
            }
            finally
            {
                if (File.Exists(temporary))
                {
                    File.Delete(temporary);
                }
            }
            replaced++;
        }
        Console.WriteLine($"APPLY replacements={replaced}");
    }

    public static void Compare(string referencePath, string stampedPath, string reportPath)
    {
        var reference = Read(referencePath).ToDictionary(a => Display(a.Parts), StringComparer.Ordinal);
        var stamped = Read(stampedPath).ToDictionary(a => Display(a.Parts), StringComparer.Ordinal);
        var differences = new List<string>();
        var accepted = new List<string>();
        var referenceContainers = VsixComparison.ReadContainers(referencePath);
        var stampedContainers = VsixComparison.ReadContainers(stampedPath);
        differences.AddRange(InstallerMetadata.EmbeddedFileFailures(reference.Values, referenceContainers));
        differences.AddRange(InstallerMetadata.EmbeddedFileFailures(stamped.Values, stampedContainers));
        differences.AddRange(VsixComparison.Validate(reference.Values, referenceContainers));
        differences.AddRange(VsixComparison.Validate(stamped.Values, stampedContainers));
        differences.AddRange(VsixComparison.CompareContainers(referenceContainers, stampedContainers));
        bool integrityValid = differences.Count == 0;
        var referenceProducers = OnboardingRules.Load(referencePath, reference.Values, referenceContainers);
        var stampedProducers = OnboardingRules.Load(stampedPath, stamped.Values, stampedContainers);
        foreach (var (path, expected) in reference)
        {
            if (!stamped.TryGetValue(path, out var actual))
            {
                differences.Add($"{path}: missing stamped leaf.");
            }
            else if (expected.Facts is { } expectedPe && actual.Facts is { } actualPe)
            {
                if (expectedPe.Identity != actualPe.Identity || expectedPe.IlHash != actualPe.IlHash
                    || expectedPe.Versions.Any(p => !actualPe.Versions.TryGetValue(p.Key, out var value) || value != p.Value))
                {
                    differences.Add($"{path}: ordinary and stamped identities, IL, or versions differ.");
                }
            }
            else if (expected.RegistrationHash is { } registration && actual.RegistrationHash is { } actualRegistration)
            {
                if (registration != actualRegistration)
                {
                    differences.Add($"{path}: ordinary and stamped registration values differ.");
                }
            }
            else if (expected.ExtensionHash is { } extension && actual.ExtensionHash is { } actualExtension)
            {
                if (extension != actualExtension)
                {
                    differences.Add($"{path}: ordinary and stamped extension configuration differs.");
                }
            }
            else if (VsixComparison.CompareMetadata(expected, actual, integrityValid, differences, accepted,
                referenceProducers, stampedProducers))
            {
                // Format-specific comparison still checks every field outside validated derived spans.
            }
            // PDB identity changes across compilations; Verify checks its preservation within stamping.
            else if (Path.GetExtension(expected.Parts[^1]) is not ".pdb" && expected.Hash != actual.Hash)
            {
                differences.Add($"{path}: ordinary and stamped content differs.");
            }
        }
        differences.AddRange(stamped.Keys.Except(reference.Keys, StringComparer.Ordinal).Select(p => $"{p}: extra stamped leaf."));
        Write(reportPath, new { success = differences.Count == 0, leaves = reference.Count, differences, acceptedDifferences = accepted });
        Console.WriteLine($"COMPARE leaves={reference.Count} differences={differences.Count}");
        if (differences.Count != 0)
        {
            throw new InvalidDataException(string.Join(Environment.NewLine, differences.Take(20)));
        }
    }

    private static List<Artifact> Read(string path) =>
        JsonSerializer.Deserialize<List<Artifact>>(File.ReadAllText(path))!;

    private static Dictionary<string, (string Domain, string Suffix)> Markers(Dictionary<string, string> values)
    {
        var result = new Dictionary<string, (string, string)>(StringComparer.Ordinal);
        if (values.ContainsKey("CompilerCommitHash"))
        {
            result.Add(CompilerCommitMarker, ("", "CompilerCommitHash"));
        }
        for (int index = 0; index < s_domains.Length; index++)
        {
            string domain = s_domains[index];
            if (!values.ContainsKey(domain + "FileVersion"))
            {
                continue;
            }
            string prefix = $"{255 - index}.{255 - index}.{255 - index}";
            result.Add(values.GetValueOrDefault(domain + "FileVersionMarker") ?? prefix + ".65535", (domain, "FileVersion"));
            result.Add(values.GetValueOrDefault(domain + "InformationalVersionMarker") ?? prefix + "-STAMP+" + new string('w', 66), (domain, "InformationalVersion"));
            result.Add(prefix + ".0", (domain, "ProductVersion"));
        }
        return result;
    }

    private static string Display(string[] parts) => JsonSerializer.Serialize(parts);
    private static Encoding TextEncoding(byte[] content) =>
        content.AsSpan().StartsWith(Encoding.Unicode.GetPreamble()) ? Encoding.Unicode :
        content.AsSpan().StartsWith(Encoding.BigEndianUnicode.GetPreamble()) ? Encoding.BigEndianUnicode :
        Encoding.UTF8;

    private static string? RegistrationHash(string[] parts, byte[] content)
    {
        if (Path.GetExtension(parts[^1]) != ".pkgdef")
        {
            return null;
        }
        var encoding = TextEncoding(content);
        string[] lines = encoding.GetString(content).Split('\n');
        const string sectionPrefix = @"[$RootKey$\SettingsManifests\";
        const string tagPrefix = "\"CacheTag\"=qword:";
        bool settingsManifest = false;
        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i].TrimEnd('\r');
            if (i == 0)
            {
                line = line.TrimStart('\uFEFF');
            }
            if (line.StartsWith('['))
            {
                settingsManifest = line.StartsWith(sectionPrefix, StringComparison.Ordinal)
                    && line.EndsWith(']')
                    && Guid.TryParse(line[sectionPrefix.Length..^1], out _);
            }
            else if (settingsManifest && line.StartsWith(tagPrefix, StringComparison.Ordinal))
            {
                string value = line[tagPrefix.Length..];
                if (value.Length != 16 || !value.All(char.IsAsciiHexDigit))
                {
                    throw new InvalidDataException("Invalid settings-manifest CacheTag.");
                }
                _ = new DateTime(Convert.ToInt64(value, 16));
                // VS SDK emits a generation-time cache tag on each registration pass.
                lines[i] = tagPrefix + "<generation-time>" + (lines[i].EndsWith('\r') ? "\r" : "");
            }
        }
        return Convert.ToHexString(SHA256.HashData(encoding.GetBytes(string.Join('\n', lines))));
    }

    private static bool IsExtensionConfiguration(string[] parts)
    {
        string path = parts[^1].Replace('\\', '/');
        return path == ".vsextension/extension.json"
            || path.EndsWith("/.vsextension/extension.json", StringComparison.Ordinal);
    }

    private static string? ExtensionHash(string[] parts, byte[] content)
    {
        if (!IsExtensionConfiguration(parts))
        {
            return null;
        }
        string text = TextEncoding(content).GetString(content).TrimStart('\uFEFF');
        var root = JsonNode.Parse(text) as JsonObject
            ?? throw new InvalidDataException($"Invalid extension configuration at {Display(parts)}.");
        var commandSets = root["commandSets"] as JsonArray
            ?? throw new InvalidDataException($"Missing extension command sets at {Display(parts)}.");
        using var document = JsonDocument.Parse(text);
        var strings = new List<string>();
        CollectStrings(document.RootElement);
        var commands = new HashSet<(string Set, string Name)>();
        foreach (var set in commandSets)
        {
            string setName = set?["name"]?.GetValue<string>()
                ?? throw new InvalidDataException("Missing extension command-set name.");
            var entries = set["commands"] as JsonArray
                ?? throw new InvalidDataException("Missing extension commands.");
            foreach (var command in entries)
            {
                string name = command?["name"]?.GetValue<string>()
                    ?? throw new InvalidDataException("Missing extension command name.");
                if (!commands.Add((setName, name)))
                {
                    throw new InvalidDataException($"Duplicate extension command: {setName}/{name}.");
                }
                if (command["visibleWhen"] is not { } constraint)
                {
                    continue;
                }
                string identifier = constraint["identifier"]?.GetValue<string>()
                    ?? throw new InvalidDataException("Missing extension visibility identifier.");
                if (!Guid.TryParseExact(identifier, "N", out var guid) || guid == Guid.Empty
                    || strings.Count(value => value.Contains(identifier, StringComparison.OrdinalIgnoreCase)
                        || value.Contains(guid.ToString("D"), StringComparison.OrdinalIgnoreCase)) != 1)
                {
                    throw new InvalidDataException($"Invalid, duplicate, or referenced extension visibility identifier: {identifier}.");
                }
                // The pinned VS SDK's constraint serializer generates a fresh GUID on each write.
                constraint["identifier"] = $"<generated:{setName}/{name}>";
            }
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(root.ToJsonString())));

        void CollectStrings(JsonElement value)
        {
            if (value.ValueKind == JsonValueKind.String)
            {
                strings.Add(value.GetString()!);
            }
            else if (value.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in value.EnumerateObject())
                {
                    strings.Add(property.Name);
                    CollectStrings(property.Value);
                }
            }
            else if (value.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in value.EnumerateArray())
                {
                    CollectStrings(item);
                }
            }
        }
    }

    private static string? ComparisonMetadata(string[] parts, byte[] content)
    {
        string path = parts[^1].Replace('\\', '/');
        string name = path[(path.LastIndexOf('/') + 1)..];
        bool setupJson = parts.Length == 1 && path.StartsWith("Release/", StringComparison.Ordinal)
            && Path.GetExtension(path) == ".json";
        return name is "manifest.json" or "catalog.json"
            || IsExtensionConfiguration(parts)
            || Path.GetExtension(path) is ".rels" or ".vsman" or ".vsmand"
            || (parts.Length > 1 && Path.GetExtension(parts[^2]) == ".vsix" && Path.GetExtension(path) == ".xml")
            || setupJson
            ? TextEncoding(content).GetString(content) : null;
    }

    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }
    private static string Normalize(string value)
    {
        var version = Version.Parse(value);
        return $"{version.Major}.{version.Minor}.{Math.Max(version.Build, 0)}.{Math.Max(version.Revision, 0)}";
    }

    private static void Visit(string root, Action<string[], byte[], PeFacts?> inspect,
        List<VsixComparison.Container> containers,
        IReadOnlyDictionary<string, Artifact>? signingBaseline = null,
        IReadOnlyDictionary<string, VsixComparison.Container>? originalContainers = null,
        HashSet<string>? signedMetadata = null)
    {
        var cache = new Dictionary<string, PeFacts>(StringComparer.Ordinal);
        string scratch = Path.Combine(Path.GetTempPath(), "roslyn-stamp-inspect-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratch);
        try
        {
            foreach (string file in Directory.GetFiles(root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
            {
                Walk([Path.GetRelativePath(root, file)], File.ReadAllBytes(file), file);
            }
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
        }

        void Walk(string[] parts, byte[] bytes, string? physicalPath)
        {
            if (Path.GetExtension(parts[^1]).ToLowerInvariant() is ".zip" or ".nupkg" or ".vsix")
            {
                using var archive = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var entry in archive.Entries)
                {
                    if (!names.Add(entry.FullName))
                    {
                        throw new InvalidDataException($"Duplicate archive entry at {Display(parts)}: {entry.FullName}.");
                    }
                }
                var envelope = signingBaseline is not null && Path.GetExtension(parts[^1]) == ".vsix"
                    ? OpcSigning.Verify(archive, bytes, parts, signingBaseline, originalContainers!) : null;
                containers.Add(new VsixComparison.Container(parts, Convert.ToHexString(SHA256.HashData(bytes)),
                    bytes.LongLength, InstallerMetadata.Crc32(bytes), archive.Entries.Select(entry =>
                        new VsixComparison.Entry(entry.FullName, entry.Length, entry.CompressedLength, entry.ExternalAttributes)).ToArray(), envelope));
                if (envelope is not null)
                {
                    foreach (string name in envelope.MetadataEntries)
                    {
                        signedMetadata!.Add(Display([.. parts, name]));
                    }
                }
                foreach (var entry in archive.Entries)
                {
                    if (entry.FullName.EndsWith('/')
                        || (envelope is not null && envelope.SignatureEntries.Contains(entry.FullName, StringComparer.Ordinal)))
                    {
                        continue;
                    }
                    using var stream = entry.Open();
                    using var buffer = new MemoryStream();
                    stream.CopyTo(buffer);
                    Walk([.. parts, entry.FullName], buffer.ToArray(), null);
                }
                return;
            }

            PeFacts? facts = null;
            if (bytes.Length >= 2 && bytes[0] == 'M' && bytes[1] == 'Z')
            {
                string hash = Convert.ToHexString(SHA256.HashData(bytes));
                if (!cache.TryGetValue(hash, out facts))
                {
                    string path = physicalPath ?? Path.Combine(scratch, hash + ".dll");
                    if (physicalPath is null)
                    {
                        File.WriteAllBytes(path, bytes);
                    }
                    facts = InspectPe(bytes, path);
                    cache.Add(hash, facts);
                }
            }
            inspect(parts, bytes, facts);
        }
    }

    private static PeFacts InspectPe(byte[] image, string path)
    {
        using var pe = new PEReader(new MemoryStream(image));
        var versions = new Dictionary<string, string>(StringComparer.Ordinal);
        string identity = "";
        string mvid = "";
        using var il = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        if (pe.HasMetadata)
        {
            var metadata = pe.GetMetadataReader();
            mvid = metadata.GetGuid(metadata.GetModuleDefinition().Mvid).ToString();
            if (metadata.IsAssembly)
            {
                var assembly = metadata.GetAssemblyDefinition();
                identity = metadata.GetString(assembly.Name) + "," + assembly.Version + "," + Convert.ToHexString(metadata.GetBlobBytes(assembly.PublicKey));
                foreach (var handle in assembly.GetCustomAttributes())
                {
                    var attribute = metadata.GetCustomAttribute(handle);
                    string? name = AttributeTypeName(metadata, attribute.Constructor);
                    if (name is "System.Reflection.AssemblyFileVersionAttribute" or "System.Reflection.AssemblyInformationalVersionAttribute"
                        or "Microsoft.CodeAnalysis.CommitHashAttribute")
                    {
                        var blob = metadata.GetBlobReader(attribute.Value);
                        if (blob.ReadUInt16() != 1)
                        {
                            throw new BadImageFormatException($"Invalid attribute '{name}' in {path}.");
                        }
                        string field = name switch
                        {
                            "System.Reflection.AssemblyFileVersionAttribute" => "AssemblyFileVersion",
                            "System.Reflection.AssemblyInformationalVersionAttribute" => "AssemblyInformationalVersion",
                            _ => "CompilerCommitHash",
                        };
                        versions.Add(field, blob.ReadSerializedString()
                            ?? throw new BadImageFormatException($"Null attribute '{name}' in {path}."));
                    }
                }
            }
            foreach (var handle in metadata.MethodDefinitions)
            {
                int rva = metadata.GetMethodDefinition(handle).RelativeVirtualAddress;
                if (rva != 0)
                {
                    il.AppendData(pe.GetMethodBody(rva).GetILContent().AsSpan());
                }
            }
        }
        var info = FileVersionInfo.GetVersionInfo(path);
        if (info.FileVersion is not null)
        {
            versions.Add("FileVersion", info.FileVersion);
            versions.Add("ProductVersion", info.ProductVersion!);
            versions.Add("FixedFileVersion", $"{info.FileMajorPart}.{info.FileMinorPart}.{info.FileBuildPart}.{info.FilePrivatePart}");
            versions.Add("FixedProductVersion", $"{info.ProductMajorPart}.{info.ProductMinorPart}.{info.ProductBuildPart}.{info.ProductPrivatePart}");
        }
        using var debug = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var entry in pe.ReadDebugDirectory())
        {
            debug.AppendData(image.AsSpan(entry.DataPointer, entry.DataSize));
        }
        ushort machine = (ushort)pe.PEHeaders.CoffHeader.Machine;
        return new PeFacts(identity, mvid, Convert.ToHexString(il.GetHashAndReset()), Convert.ToHexString(debug.GetHashAndReset()), versions,
            machine, machine is 0xFD1D or 0xD11D or 0xC020 or 0xEC20);
    }

    private static string? AttributeTypeName(MetadataReader metadata, EntityHandle constructor)
    {
        var parent = constructor.Kind switch
        {
            HandleKind.MemberReference => metadata.GetMemberReference((MemberReferenceHandle)constructor).Parent,
            HandleKind.MethodDefinition => metadata.GetMethodDefinition((MethodDefinitionHandle)constructor).GetDeclaringType(),
            _ => throw new BadImageFormatException($"Invalid custom attribute constructor: {constructor.Kind}."),
        };
        if (parent.Kind == HandleKind.TypeReference)
        {
            var type = metadata.GetTypeReference((TypeReferenceHandle)parent);
            return metadata.GetString(type.Namespace) + "." + metadata.GetString(type.Name);
        }
        if (parent.Kind == HandleKind.TypeDefinition)
        {
            var type = metadata.GetTypeDefinition((TypeDefinitionHandle)parent);
            return metadata.GetString(type.Namespace) + "." + metadata.GetString(type.Name);
        }
        // Generic attributes cannot be one of the non-generic version or revision attributes.
        if (parent.Kind == HandleKind.TypeSpecification)
        {
            return null;
        }
        throw new BadImageFormatException($"Invalid custom attribute type: {parent.Kind}.");
    }

    internal sealed record Artifact(string[] Parts, string Hash, PeFacts? Facts, Dictionary<string, string> Expected,
        string? RegistrationHash = null, string? ExtensionHash = null, string? ComparisonMetadata = null,
        string? EmbeddedFileContentHash = null, long? Length = null, MachOSigning.Facts? MachO = null);
    internal sealed record PeFacts(string Identity, string Mvid, string IlHash, string DebugHash, Dictionary<string, string> Versions, ushort Machine, bool NonWindowsPe);
}
