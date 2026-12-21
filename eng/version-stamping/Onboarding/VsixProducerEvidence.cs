// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json.Serialization;

namespace VersionStamp.Onboarding;

public static class VsixProducers
{
    public const string Vssdk181590 = "Microsoft.VSSDK.BuildTools/18.15.90";
    public const string Swix11286 = "Microsoft.VisualStudioEng.MicroBuild.Plugins.SwixBuild/1.1.286";
}

public sealed record VsixPackageIdentity(
    string Id,
    string Version,
    string? ProductArchitecture = null,
    string? Language = null,
    bool IsExperimental = false);

public enum VsixInstallationRoot
{
    Extensions,
    CommonExtensions,
    VSExtensions,
}

public sealed record VsixDirectoryEvidence(
    string Producer,
    VsixPackageIdentity Package,
    [property: JsonRequired] VsixInstallationRoot InstallationRoot,
    bool? InputsCaptured,
    [property: JsonRequired] string? InstallationFolder = null,
    [property: JsonRequired] string? ExistingExtensionDirectory = null);

public sealed record VsixDirectoryOccurrence(
    VsixPackageIdentity Package,
    string Document,
    string JsonPointer,
    string Value);

public sealed class ValidatedVsixDirectory
{
    internal ValidatedVsixDirectory(VsixDirectoryEvidence evidence, string directory, bool allocated)
    {
        Evidence = evidence;
        Directory = directory;
        IsAllocated = allocated;
    }

    public VsixDirectoryEvidence Evidence { get; }
    public string Directory { get; }
    public bool IsAllocated { get; }
}

public sealed record VsixArchiveEntry(string Name, long Length);

public sealed record VsixArchiveFacts(long Length, string Sha256, IReadOnlyList<VsixArchiveEntry> Entries);

public sealed record VssdkSizeEvidence(
    string Producer,
    VsixPackageIdentity Package,
    VsixArchiveFacts PreMetadataArchive,
    string ProvisionalCatalogJson,
    string ProvisionalManifestJson,
    bool? IsUpdate,
    bool? HasResourcePackages,
    bool? HasExternalComponentManifest);

public sealed record SwixSizeEvidence(
    string Producer,
    VsixPackageIdentity Package,
    VsixArchiveFacts ProducedArchive,
    IReadOnlyList<string> CountedFiles,
    IReadOnlyList<string> GeneratedFiles,
    bool? HasAuthoredInstallSizes);

public sealed record VsixSizeOccurrence(
    VsixPackageIdentity Package,
    string Document,
    string JsonPointer,
    long Value);

public sealed class ValidatedVsixSizes
{
    internal ValidatedVsixSizes(string producer, VsixPackageIdentity package, long download, long targetDrive)
    {
        Producer = producer;
        Package = package;
        DownloadSize = download;
        TargetDriveSize = targetDrive;
    }

    public string Producer { get; }
    public VsixPackageIdentity Package { get; }
    public long DownloadSize { get; }
    public long TargetDriveSize { get; }
}
