// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Text;

internal static class MachOSigning
{
    public static Facts? Inspect(string[] parts, byte[] bytes)
    {
        string name = Path.GetFileName(parts[^1]);
        if (name is not ("libgit2-a418d9d.dylib" or "libe_sqlite3.dylib"))
        {
            return null;
        }
        if (bytes.Length < 32 || U32(bytes, 0) != 0xfeedfacf)
        {
            throw new InvalidDataException("The qualified native signing profile requires a little-endian 64-bit Mach-O image.");
        }
        int count = checked((int)U32(bytes, 16));
        int commandBytes = checked((int)U32(bytes, 20));
        int commandsEnd = checked(32 + commandBytes);
        if (count < 1 || count > commandBytes / 8 || commandsEnd > bytes.Length)
        {
            throw new InvalidDataException("Invalid Mach-O load-command bounds.");
        }
        int linkEdit = -1;
        int signature = -1;
        int offset = 32;
        for (int index = 0; index < count; index++)
        {
            if (offset + 8 > commandsEnd)
            {
                throw new InvalidDataException("Truncated Mach-O load command.");
            }
            uint kind = U32(bytes, offset);
            int size = checked((int)U32(bytes, offset + 4));
            if (size < 8 || size % 8 != 0 || size > commandsEnd - offset)
            {
                throw new InvalidDataException("Invalid Mach-O load-command size.");
            }
            if (kind == 0x19 && size >= 72
                && Encoding.ASCII.GetString(bytes, offset + 8, 16).TrimEnd('\0') == "__LINKEDIT")
            {
                if (linkEdit >= 0 || size != 72 || U32(bytes, offset + 64) != 0)
                {
                    throw new InvalidDataException("Unsupported Mach-O link-edit segment.");
                }
                linkEdit = offset;
            }
            if (kind == 0x1d)
            {
                if (signature >= 0 || size != 16 || index != count - 1)
                {
                    throw new InvalidDataException("Unsupported Mach-O code-signature command.");
                }
                signature = offset;
            }
            offset += size;
        }
        if (offset != commandsEnd || linkEdit < 0)
        {
            throw new InvalidDataException("Incomplete Mach-O command or link-edit layout.");
        }
        ulong fileOffset = U64(bytes, linkEdit + 40);
        ulong fileSize = U64(bytes, linkEdit + 48);
        ulong vmSize = U64(bytes, linkEdit + 32);
        if (fileOffset > (ulong)bytes.Length || fileSize != (ulong)bytes.Length - fileOffset
            || (vmSize != Align(fileSize, 4096) && vmSize != Align(fileSize, 16384)))
        {
            throw new InvalidDataException("Mach-O link-edit bounds or page allocation are invalid.");
        }

        int payloadEnd = checked((int)Align((ulong)bytes.Length, 16));
        bool cms = false;
        if (signature >= 0)
        {
            payloadEnd = checked((int)U32(bytes, signature + 8));
            int signatureLength = checked((int)U32(bytes, signature + 12));
            if (payloadEnd < commandsEnd || payloadEnd % 16 != 0
                || payloadEnd < (long)fileOffset || signatureLength != bytes.Length - payloadEnd)
            {
                throw new InvalidDataException("Mach-O signature is not an aligned terminal link-edit payload.");
            }
            cms = ValidateSignature(bytes, payloadEnd, signatureLength);
        }
        if ((ulong)payloadEnd < fileOffset)
        {
            throw new InvalidDataException("Mach-O payload does not contain its link-edit segment.");
        }
        var canonical = new byte[payloadEnd];
        bytes.AsSpan(0, Math.Min(bytes.Length, payloadEnd)).CopyTo(canonical);
        if (signature >= 0)
        {
            canonical.AsSpan(signature, 16).Clear();
            BinaryPrimitives.WriteUInt32LittleEndian(canonical.AsSpan(16), checked((uint)(count - 1)));
            BinaryPrimitives.WriteUInt32LittleEndian(canonical.AsSpan(20), checked((uint)(commandBytes - 16)));
        }
        // Code signing changes only the terminal signature, its load command, and the
        // link-edit sizes derived from that terminal allocation. Every other byte is bound.
        ulong canonicalSize = (ulong)payloadEnd - fileOffset;
        BinaryPrimitives.WriteUInt64LittleEndian(canonical.AsSpan(linkEdit + 48), canonicalSize);
        BinaryPrimitives.WriteUInt64LittleEndian(canonical.AsSpan(linkEdit + 32), Align(canonicalSize, 16384));
        return new Facts(Convert.ToHexString(SHA256.HashData(canonical)), cms);
    }

    private static bool ValidateSignature(byte[] image, int offset, int size)
    {
        var signature = image.AsSpan(offset, size);
        if (size < 12 || Be32(signature, 0) != 0xfade0cc0)
        {
            throw new InvalidDataException("Invalid Mach-O embedded-signature superblob.");
        }
        int length = checked((int)Be32(signature, 4));
        int count = checked((int)Be32(signature, 8));
        if (length < 12 || length > size || count < 1 || count > (length - 12) / 8
            || signature[length..].IndexOfAnyExcept((byte)0) >= 0)
        {
            throw new InvalidDataException("Invalid Mach-O signature table or padding.");
        }
        var types = new HashSet<uint>();
        var ranges = new List<(int Start, int End)>();
        bool primary = false;
        bool cms = false;
        byte[]? primaryDirectory = null;
        byte[]? cmsBytes = null;
        for (int index = 0; index < count; index++)
        {
            uint type = Be32(signature, 12 + index * 8);
            int start = checked((int)Be32(signature, 16 + index * 8));
            if (!types.Add(type) || start < 12 + count * 8 || start > length - 8)
            {
                throw new InvalidDataException("Invalid or duplicate Mach-O signature slot.");
            }
            int blobLength = checked((int)Be32(signature, start + 4));
            if (blobLength < 8 || blobLength > length - start
                || ranges.Any(range => start < range.End && start + blobLength > range.Start))
            {
                throw new InvalidDataException("Overlapping or truncated Mach-O signature blobs.");
            }
            ranges.Add((start, start + blobLength));
            var blob = signature.Slice(start, blobLength);
            uint magic = Be32(blob, 0);
            if (magic == 0xfade0c02)
            {
                ValidateCodeDirectory(image, offset, blob);
                primary |= type == 0;
                if (type == 0)
                {
                    primaryDirectory = blob.ToArray();
                }
            }
            if (type == 0x10000)
            {
                if (magic != 0xfade0b01 || blobLength <= 8)
                {
                    throw new InvalidDataException("Invalid Mach-O CMS wrapper.");
                }
                cms = true;
                cmsBytes = blob[8..].ToArray();
            }
        }
        if (!primary)
        {
            throw new InvalidDataException("Mach-O signature has no primary code directory.");
        }
        if (cmsBytes is not null)
        {
            var signed = new SignedCms(new ContentInfo(primaryDirectory!), detached: true);
            signed.Decode(cmsBytes);
            if (!signed.Detached || !signed.ContentInfo.Content.AsSpan().SequenceEqual(primaryDirectory))
            {
                throw new InvalidDataException("Mach-O CMS does not bind the primary code directory as detached content.");
            }
            signed.CheckSignature(verifySignatureOnly: true);
            if (signed.SignerInfos.Count != 1 || signed.SignerInfos[0].Certificate is not { } certificate)
            {
                throw new InvalidDataException("Mach-O CMS requires one identifiable signer.");
            }
            Console.WriteLine($"MACHO_CMS SignatureValid {certificate.Subject}");
        }
        return cms;
    }

    private static void ValidateCodeDirectory(byte[] image, int signatureOffset, ReadOnlySpan<byte> directory)
    {
        if (directory.Length < 44)
        {
            throw new InvalidDataException("Truncated Mach-O code directory.");
        }
        int hashes = checked((int)Be32(directory, 16));
        int slots = checked((int)Be32(directory, 28));
        uint limit = Be32(directory, 32);
        int hashSize = directory[36];
        int hashType = directory[37];
        int pageShift = directory[39];
        int expectedSize = hashType switch { 1 => 20, 2 => 32, 3 => 20, 4 => 48, _ => 0 };
        if (limit != signatureOffset || pageShift is < 12 or > 16 || hashSize != expectedSize || hashSize == 0
            || hashes < 44 || hashes > directory.Length || slots > (directory.Length - hashes) / hashSize
            || slots != ((long)limit + (1 << pageShift) - 1) / (1 << pageShift))
        {
            throw new InvalidDataException("Unsupported Mach-O code-page hash layout.");
        }
        for (int index = 0; index < slots; index++)
        {
            int start = index * (1 << pageShift);
            var page = image.AsSpan(start, Math.Min(1 << pageShift, signatureOffset - start));
            byte[] hash = hashType switch
            {
                1 => SHA1.HashData(page),
                2 or 3 => SHA256.HashData(page),
                4 => SHA384.HashData(page),
                _ => throw new InvalidDataException("Unsupported Mach-O code hash."),
            };
            if (!directory.Slice(hashes + index * hashSize, hashSize).SequenceEqual(hash.AsSpan(0, hashSize)))
            {
                throw new InvalidDataException("Mach-O code-directory hash does not bind an image page.");
            }
        }
    }

    private static uint U32(byte[] bytes, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset, 4));
    private static ulong U64(byte[] bytes, int offset) => BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(offset, 8));
    private static uint Be32(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(offset, 4));
    private static ulong Align(ulong value, ulong alignment) => checked((value + alignment - 1) / alignment * alignment);

    internal sealed record Facts(string ImageHash, bool HasCmsSignature);
}
