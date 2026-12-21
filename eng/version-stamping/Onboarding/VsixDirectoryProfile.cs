// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace VersionStamp.Onboarding;

public static class VsixDirectoryProfile
{
    private const string InstallRoot = "[installdir]\\";

    public static ValidatedVsixDirectory Validate(
        VsixDirectoryEvidence evidence,
        IReadOnlyList<VsixDirectoryOccurrence> occurrences)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        ArgumentNullException.ThrowIfNull(evidence.Package);
        ArgumentNullException.ThrowIfNull(occurrences);
        if (evidence.Producer != VsixProducers.Vssdk181590 || evidence.InputsCaptured != true)
        {
            throw new InvalidDataException($"Unsupported directory producer or missing captured inputs: '{evidence.Producer}'.");
        }
        if (string.IsNullOrWhiteSpace(evidence.Package.Id) || string.IsNullOrWhiteSpace(evidence.Package.Version))
        {
            throw new InvalidDataException("A package identity and final version are required.");
        }
        if (occurrences.Count == 0)
        {
            throw new InvalidDataException("Directory validation requires observed extensionDir fields.");
        }

        string root = evidence.InstallationRoot switch
        {
            VsixInstallationRoot.Extensions => InstallRoot + @"Common7\IDE\Extensions",
            VsixInstallationRoot.CommonExtensions => InstallRoot + @"Common7\IDE\CommonExtensions",
            VsixInstallationRoot.VSExtensions => InstallRoot + @"Common7\IDE\VSExtensions",
            _ => throw new InvalidDataException("Unsupported SDK installation root."),
        };
        string directory;
        bool allocated = false;
        if (!string.IsNullOrEmpty(evidence.ExistingExtensionDirectory))
        {
            directory = evidence.ExistingExtensionDirectory;
            if (!directory.StartsWith(InstallRoot, StringComparison.Ordinal))
            {
                throw new InvalidDataException("An explicit extension directory must be anchored to [installdir].");
            }
            ValidateRelative(directory[InstallRoot.Length..]);
        }
        else if (!string.IsNullOrEmpty(evidence.InstallationFolder))
        {
            ValidateRelative(evidence.InstallationFolder);
            directory = root + "\\" + evidence.InstallationFolder;
        }
        else
        {
            if (evidence.InstallationRoot == VsixInstallationRoot.CommonExtensions)
            {
                throw new InvalidDataException("The SDK requires an explicit CommonExtensions folder.");
            }
            ArgumentNullException.ThrowIfNull(occurrences[0]);
            string value = occurrences[0].Value;
            string prefix = root + "\\";
            if (value is null || !value.StartsWith(prefix, StringComparison.Ordinal)
                || !IsRandomFileName(value.AsSpan(prefix.Length)))
            {
                throw new InvalidDataException("The observed directory does not match the SDK allocation contract.");
            }
            directory = value;
            allocated = true;
        }

        var locations = new HashSet<(string Document, string Pointer)>();
        foreach (var occurrence in occurrences)
        {
            ArgumentNullException.ThrowIfNull(occurrence);
            if (occurrence.Package != evidence.Package)
            {
                throw new InvalidDataException($"Directory occurrence in '{occurrence.Document}' belongs to another package variant.");
            }
            if (string.IsNullOrWhiteSpace(occurrence.Document)
                || string.IsNullOrEmpty(occurrence.JsonPointer)
                || !VsixMetadataFields.ExtensionDirectory(occurrence.JsonPointer)
                || !locations.Add((occurrence.Document, occurrence.JsonPointer)))
            {
                throw new InvalidDataException("Directory occurrences require unique document and extensionDir field locations.");
            }
            if (!string.Equals(occurrence.Value, directory, StringComparison.Ordinal))
            {
                throw new InvalidDataException($"Inconsistent extensionDir at '{occurrence.Document}{occurrence.JsonPointer}'.");
            }
        }
        return new ValidatedVsixDirectory(evidence, directory, allocated);
    }

    public static void Compare(ValidatedVsixDirectory reference, ValidatedVsixDirectory candidate)
    {
        ArgumentNullException.ThrowIfNull(reference);
        ArgumentNullException.ThrowIfNull(candidate);
        if (reference.Evidence.Package != candidate.Evidence.Package
            || reference.Evidence.Producer != candidate.Evidence.Producer
            || reference.Evidence.InstallationRoot != candidate.Evidence.InstallationRoot
            || reference.IsAllocated != candidate.IsAllocated)
        {
            throw new InvalidDataException("Directory comparison requires the same package variant, producer, root, and allocation mode.");
        }
        if (!reference.IsAllocated && reference.Directory != candidate.Directory)
        {
            throw new InvalidDataException("Explicit installation directories must agree.");
        }
    }

    private static bool IsRandomFileName(ReadOnlySpan<char> value)
    {
        if (value.Length != 12 || value[8] != '.')
        {
            return false;
        }
        for (int i = 0; i < value.Length; i++)
        {
            if (i != 8 && value[i] is not (>= 'a' and <= 'z' or >= '0' and <= '5'))
            {
                return false;
            }
        }
        return true;
    }

    private static void ValidateRelative(string path)
    {
        foreach (string component in path.Split('\\'))
        {
            if (string.IsNullOrEmpty(component) || component is "." or ".."
                || component.EndsWith(' ') || component.EndsWith('.')
                || component.Any(c => char.IsControl(c) || c is '<' or '>' or ':' or '"' or '/' or '|' or '?' or '*'
                    or '[' or ']'))
            {
                throw new InvalidDataException($"Unsafe installation folder '{path}'.");
            }
        }
    }
}
