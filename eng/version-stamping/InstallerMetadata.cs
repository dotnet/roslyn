// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

internal static class InstallerMetadata
{
    private static readonly uint[] s_crc = CrcTable();

    public static uint Crc32(ReadOnlySpan<byte> bytes)
    {
        uint crc = uint.MaxValue;
        foreach (byte value in bytes)
        {
            crc = s_crc[(crc ^ value) & 255] ^ (crc >> 8);
        }
        return ~crc;
    }

    public static string? EmbeddedFileContentHash(string[] parts, byte[] bytes)
    {
        if (parts.Length < 2 || parts[^1] != "manifest.json" || Path.GetExtension(parts[^2]) != ".vsix")
        {
            return null;
        }
        int prefix = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? 3 : 0;
        var reader = new Utf8JsonReader(bytes.AsSpan(prefix));
        byte[] masked = (byte[])bytes.Clone();
        bool files = false;
        int checksums = 0;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.PropertyName && reader.CurrentDepth == 1)
            {
                files = reader.ValueTextEquals("files");
            }
            else if (files && reader.TokenType == JsonTokenType.PropertyName && reader.CurrentDepth == 3
                && reader.ValueTextEquals("sha256"))
            {
                reader.Read();
                if (reader.TokenType == JsonTokenType.Null)
                {
                    continue;
                }
                string? hash = reader.GetString();
                if (hash is null || hash.Length != 64 || !hash.All(char.IsAsciiHexDigit) || reader.ValueIsEscaped)
                {
                    throw new InvalidDataException("Invalid embedded installer checksum encoding.");
                }
                masked.AsSpan(checked(prefix + (int)reader.TokenStartIndex + 1), 64).Fill((byte)'0');
                checksums++;
            }
        }
        return checksums == 0 ? null : Convert.ToHexString(SHA256.HashData(masked));
    }

    public static List<string> EmbeddedFileFailures(IEnumerable<ArtifactInventory.Artifact> artifacts,
        IReadOnlyList<VsixComparison.Container>? rawContainers = null)
    {
        var leaves = artifacts.ToDictionary(a => JsonSerializer.Serialize(a.Parts), StringComparer.Ordinal);
        var raw = (rawContainers ?? []).ToDictionary(container => JsonSerializer.Serialize(container.Parts), StringComparer.Ordinal);
        var containers = new HashSet<string>(StringComparer.Ordinal);
        foreach (var artifact in leaves.Values)
        {
            for (int i = 1; i < artifact.Parts.Length; i++)
            {
                containers.Add(JsonSerializer.Serialize(artifact.Parts[..i]));
            }
        }
        var failures = new List<string>();
        foreach (var artifact in leaves.Values)
        {
            if (artifact.Parts.Length < 2 || artifact.Parts[^1] != "manifest.json"
                || Path.GetExtension(artifact.Parts[^2]) != ".vsix" || artifact.ComparisonMetadata is not { } text)
            {
                continue;
            }
            using var document = JsonDocument.Parse(text.TrimStart('\uFEFF'));
            var manifest = document.RootElement;
            if (!manifest.TryGetProperty("files", out var files))
            {
                continue;
            }
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var file in files.EnumerateArray())
            {
                string name = file.GetProperty("fileName").GetString()
                    ?? throw new InvalidDataException("Missing embedded installer filename.");
                string relative = name.StartsWith('/') ? name[1..] : name;
                if (relative.Contains('\\') || relative.Split('/').Any(part => part is "" or "." or "..")
                    || !seen.Add(relative))
                {
                    throw new InvalidDataException($"Invalid or duplicate embedded installer filename: {name}.");
                }
                string path = JsonSerializer.Serialize(artifact.Parts[..^1].Append(relative).ToArray());
                bool hasHash = file.TryGetProperty("sha256", out var hash) && hash.ValueKind != JsonValueKind.Null;
                if (!leaves.TryGetValue(path, out var target))
                {
                    if (!containers.Contains(path))
                    {
                        failures.Add($"{path}: embedded installer references a missing file.");
                    }
                    else if (hasHash && (!raw.TryGetValue(path, out var container)
                        || !string.Equals(hash.GetString(), container.Hash, StringComparison.OrdinalIgnoreCase)))
                    {
                        failures.Add($"{path}: a nested container checksum requires raw container evidence.");
                    }
                    continue;
                }
                // VS SDK manifests may declare no checksum; a declared checksum must bind actual bytes.
                if (hasHash)
                {
                    string expected = hash.GetString()
                        ?? throw new InvalidDataException($"Missing embedded installer hash: {path}.");
                    if (expected.Length != 64 || !expected.All(char.IsAsciiHexDigit)
                        || !expected.Equals(target.Hash, StringComparison.OrdinalIgnoreCase))
                    {
                        failures.Add($"{path}: embedded installer SHA256 does not match its payload.");
                    }
                }
            }
        }
        return failures;
    }

    public static void Verify(string root, string manifestList, string reportPath)
    {
        string directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var paths = JsonSerializer.Deserialize<string[]>(File.ReadAllText(manifestList))!;
        if (paths.Length == 0 || paths.Distinct(StringComparer.OrdinalIgnoreCase).Count() != paths.Length)
        {
            throw new InvalidDataException("The installer manifest list is empty or duplicated.");
        }
        var table = s_crc;
        var exact = File.Exists(manifestList + ".exact.json")
            ? JsonSerializer.Deserialize<Dictionary<string, long>>(File.ReadAllText(manifestList + ".exact.json"))!
            : new Dictionary<string, long>(StringComparer.Ordinal);
        var checkedExact = new HashSet<string>(StringComparer.Ordinal);
        var payloads = new Dictionary<string, (string Hash, uint Crc, long Length)>(StringComparer.OrdinalIgnoreCase);
        var references = new List<object>();
        foreach (string manifestName in paths)
        {
            string manifestPath = Resolve(manifestName);
            using var document = JsonDocument.Parse(File.ReadAllText(manifestPath));
            int count = 0;
            foreach (var package in document.RootElement.GetProperty("packages").EnumerateArray())
            {
                if (!package.TryGetProperty("payloads", out var packagePayloads))
                {
                    continue;
                }
                foreach (var payload in packagePayloads.EnumerateArray())
                {
                    string name = payload.GetProperty("fileName").GetString()
                        ?? throw new InvalidDataException($"Missing payload filename in {manifestName}.");
                    string path = Resolve(name);
                    if (!payloads.TryGetValue(path, out var actual))
                    {
                        using var stream = File.OpenRead(path);
                        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                        var buffer = new byte[65536];
                        uint crc = uint.MaxValue;
                        int read;
                        while ((read = stream.Read(buffer)) != 0)
                        {
                            sha.AppendData(buffer.AsSpan(0, read));
                            for (int i = 0; i < read; i++)
                            {
                                crc = table[(crc ^ buffer[i]) & 255] ^ (crc >> 8);
                            }
                        }
                        actual = (Convert.ToHexString(sha.GetHashAndReset()), ~crc, stream.Length);
                        payloads.Add(path, actual);
                    }
                    string hash = payload.GetProperty("sha256").GetString()
                        ?? throw new InvalidDataException($"Missing payload hash in {manifestName}: {name}.");
                    if (!hash.Equals(actual.Hash, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidDataException($"Stale installer payload hash in {manifestName}: {name}.");
                    }
                    if (payload.TryGetProperty("_buildInfo", out var buildInfo)
                        && buildInfo.TryGetProperty("crc", out var crcValue))
                    {
                        if (!uint.TryParse(crcValue.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out uint crc)
                            || crc != actual.Crc)
                        {
                            throw new InvalidDataException($"Stale installer payload CRC in {manifestName}: {name}.");
                        }
                    }
                    else if (Path.GetExtension(manifestName) == ".vsmand")
                    {
                        throw new InvalidDataException($"Missing resolved payload CRC in {manifestName}: {name}.");
                    }
                    // VS SDK download sizes are pre-sign estimates, not exact final archive lengths.
                    long estimate = payload.GetProperty("size").GetInt64();
                    if (estimate <= 0)
                    {
                        throw new InvalidDataException($"Invalid installer download-size estimate in {manifestName}: {name}.");
                    }
                    if (exact.TryGetValue(name, out long length))
                    {
                        if (length != actual.Length || estimate != actual.Length)
                        {
                            throw new InvalidDataException($"Stale exact installer payload length in {manifestName}: {name}.");
                        }
                        checkedExact.Add(name);
                    }
                    references.Add(new { manifestName, name, sha256 = actual.Hash, crc = actual.Crc, estimate, actual.Length });
                    count++;
                }
            }
            if (count == 0)
            {
                throw new InvalidDataException($"Installer manifest has no payload references: {manifestName}.");
            }
        }
        if (checkedExact.Count != exact.Count)
        {
            throw new InvalidDataException("Qualified exact payloads are missing from final insertion metadata.");
        }
        ArtifactInventory.Write(reportPath, new { success = true, manifests = paths.Length, uniquePayloads = payloads.Count,
            exactPayloads = checkedExact.Count, references });
        Console.WriteLine($"INSTALLER_VERIFY manifests={paths.Length} payloads={payloads.Count} references={references.Count}");

        string Resolve(string relative)
        {
            string path = Path.GetFullPath(Path.Combine(directory, relative));
            if (Path.IsPathRooted(relative) || !path.StartsWith(directory, comparison))
            {
                throw new InvalidDataException($"Installer path escapes its output root: {relative}.");
            }
            return path;
        }
    }

    private static uint[] CrcTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < table.Length; i++)
        {
            uint value = i;
            for (int bit = 0; bit < 8; bit++)
            {
                value = (value & 1) == 0 ? value >> 1 : (value >> 1) ^ 0xEDB88320;
            }
            table[i] = value;
        }
        return table;
    }
}
