// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using Microsoft.CodeAnalysis.Test.Utilities;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.RoslynTools.NuGet;
using NuGet.Versioning;

namespace Microsoft.RoslynTools.UnitTests.NuGet;

public class NuGetPrepareTests
{
    private const string PackageVersion = "1.2.3";

    [Fact]
    public async Task DefaultPackageListMovesUnselectedPackages()
    {
        using var tempRoot = new TempRoot();
        var packagesDirectory = tempRoot.CreateDirectory();
        foreach (var packageId in NuGetPublish.RoslynPackageIds)
        {
            CreatePackage(packagesDirectory.Path, packageId);
        }

        CreatePackage(packagesDirectory.Path, "Unselected.Package");
        CreatePackage(packagesDirectory.Path, "Symbols.Package", fileNameSuffix: ".symbols");

        var result = await NuGetPrepare.PrepareAsync(
            packagesDirectory.Path,
            outputDirectory: null,
            requestedPackageIds: [],
            NullLogger.Instance);

        Assert.Equal(0, result);
        Assert.All(
            NuGetPublish.RoslynPackageIds,
            packageId => Assert.True(File.Exists(GetPackagePath(packagesDirectory.Path, packageId))));
        Assert.True(File.Exists(GetPackagePath(packagesDirectory.Path, "Symbols.Package", ".symbols")));
        Assert.True(File.Exists(GetPackagePath(Path.Combine(packagesDirectory.Path, "NotPublished"), "Unselected.Package")));
    }

    [Fact]
    public async Task PackageIdOverrideCopiesOnlySelectedPackages()
    {
        using var tempRoot = new TempRoot();
        var packagesDirectory = tempRoot.CreateDirectory();
        var outputDirectory = tempRoot.CreateDirectory();
        CreatePackage(packagesDirectory.Path, "Selected.Package");
        CreatePackage(packagesDirectory.Path, "Other.Package");

        var result = await NuGetPrepare.PrepareAsync(
            packagesDirectory.Path,
            outputDirectory.Path,
            requestedPackageIds: ["selected.package"],
            NullLogger.Instance);

        Assert.Equal(0, result);
        Assert.Equal(
            [Path.GetFileName(GetPackagePath(outputDirectory.Path, "Selected.Package"))],
            Directory.GetFiles(outputDirectory.Path).Select(Path.GetFileName));
        Assert.Equal(2, Directory.GetFiles(packagesDirectory.Path).Length);
    }

    [Fact]
    public async Task DotnetToolIncludesRuntimeIdentifierPackages()
    {
        using var tempRoot = new TempRoot();
        var packagesDirectory = tempRoot.CreateDirectory();
        var outputDirectory = tempRoot.CreateDirectory();
        CreatePackage(
            packagesDirectory.Path,
            "roslyn-language-server",
            packageType: "DotnetTool",
            runtimeIdentifierPackageIds: ["roslyn-language-server.win-x64", "roslyn-language-server.linux-x64"]);
        CreatePackage(packagesDirectory.Path, "roslyn-language-server.win-x64");
        CreatePackage(packagesDirectory.Path, "roslyn-language-server.linux-x64");

        var result = await NuGetPrepare.PrepareAsync(
            packagesDirectory.Path,
            outputDirectory.Path,
            requestedPackageIds: ["roslyn-language-server"],
            NullLogger.Instance);

        Assert.Equal(0, result);
        Assert.Equal(
            [
                "roslyn-language-server.1.2.3.nupkg",
                "roslyn-language-server.linux-x64.1.2.3.nupkg",
                "roslyn-language-server.win-x64.1.2.3.nupkg",
            ],
            Directory.GetFiles(outputDirectory.Path).Select(Path.GetFileName).Order());
    }

    [Fact]
    public async Task MissingRequestedPackageFailsBeforeStaging()
    {
        using var tempRoot = new TempRoot();
        var packagesDirectory = tempRoot.CreateDirectory();
        var outputDirectory = Path.Combine(tempRoot.CreateDirectory().Path, "output");
        CreatePackage(packagesDirectory.Path, "Existing.Package");

        var result = await NuGetPrepare.PrepareAsync(
            packagesDirectory.Path,
            outputDirectory,
            requestedPackageIds: ["Missing.Package"],
            NullLogger.Instance);

        Assert.Equal(NuGetPrepare.FailureExitCode, result);
        Assert.False(Directory.Exists(outputDirectory));
        Assert.Single(Directory.GetFiles(packagesDirectory.Path));
    }

    [Fact]
    public async Task MissingRuntimeIdentifierPackageFailsBeforeStaging()
    {
        using var tempRoot = new TempRoot();
        var packagesDirectory = tempRoot.CreateDirectory();
        var outputDirectory = Path.Combine(tempRoot.CreateDirectory().Path, "output");
        CreatePackage(
            packagesDirectory.Path,
            "roslyn-language-server",
            packageType: "DotnetTool",
            runtimeIdentifierPackageIds: ["roslyn-language-server.win-x64"]);

        var result = await NuGetPrepare.PrepareAsync(
            packagesDirectory.Path,
            outputDirectory,
            requestedPackageIds: ["roslyn-language-server"],
            NullLogger.Instance);

        Assert.Equal(NuGetPrepare.FailureExitCode, result);
        Assert.False(Directory.Exists(outputDirectory));
        Assert.Single(Directory.GetFiles(packagesDirectory.Path));
    }

    [Fact]
    public async Task PackageIdWithMultipleVersionsFailsBeforeStaging()
    {
        using var tempRoot = new TempRoot();
        var packagesDirectory = tempRoot.CreateDirectory();
        var outputDirectory = Path.Combine(tempRoot.CreateDirectory().Path, "output");
        CreatePackage(packagesDirectory.Path, "Duplicate.Package", version: "1.0.0");
        CreatePackage(packagesDirectory.Path, "Duplicate.Package", version: "2.0.0");

        var result = await NuGetPrepare.PrepareAsync(
            packagesDirectory.Path,
            outputDirectory,
            requestedPackageIds: ["Duplicate.Package"],
            NullLogger.Instance);

        Assert.Equal(NuGetPrepare.FailureExitCode, result);
        Assert.False(Directory.Exists(outputDirectory));
        Assert.Equal(2, Directory.GetFiles(packagesDirectory.Path).Length);
    }

    [Fact]
    public async Task UnselectedPackageWithMultipleVersionsDoesNotFail()
    {
        using var tempRoot = new TempRoot();
        var packagesDirectory = tempRoot.CreateDirectory();
        var outputDirectory = tempRoot.CreateDirectory();
        CreatePackage(packagesDirectory.Path, "Selected.Package");
        CreatePackage(packagesDirectory.Path, "Duplicate.Package", version: "1.0.0");
        CreatePackage(packagesDirectory.Path, "Duplicate.Package", version: "2.0.0");

        var result = await NuGetPrepare.PrepareAsync(
            packagesDirectory.Path,
            outputDirectory.Path,
            requestedPackageIds: ["Selected.Package"],
            NullLogger.Instance);

        Assert.Equal(0, result);
        Assert.Single(Directory.GetFiles(outputDirectory.Path));
    }

    [Fact]
    public async Task MissingDependencyReturnsDedicatedExitCode()
    {
        using var tempRoot = new TempRoot();
        var packagesDirectory = tempRoot.CreateDirectory();
        var outputDirectory = tempRoot.CreateDirectory();
        CreatePackage(packagesDirectory.Path, "Selected.Package", dependencies: [("Missing.Dependency", "[1.0.0]")]);

        var result = await NuGetPrepare.PrepareAsync(
            packagesDirectory.Path,
            outputDirectory.Path,
            requestedPackageIds: ["Selected.Package"],
            NullLogger.Instance,
            new TestPackageLookup([]));

        Assert.Equal(NuGetPrepare.MissingDependenciesExitCode, result);
        Assert.Single(Directory.GetFiles(outputDirectory.Path));
    }

    private static string CreatePackage(
        string directory,
        string packageId,
        string version = PackageVersion,
        string? fileNameSuffix = null,
        string? packageType = null,
        string[]? runtimeIdentifierPackageIds = null,
        (string Id, string Version)[]? dependencies = null)
    {
        var packagePath = GetPackagePath(directory, packageId, fileNameSuffix, version);
        using var archive = ZipFile.Open(packagePath, ZipArchiveMode.Create);

        var metadata = new XElement(
            "metadata",
            new XElement("id", packageId),
            new XElement("version", version),
            new XElement("authors", "Roslyn"),
            new XElement("description", "Test package"));

        if (packageType is not null)
        {
            metadata.Add(new XElement("packageTypes", new XElement("packageType", new XAttribute("name", packageType))));
        }

        if (dependencies is { Length: > 0 })
        {
            metadata.Add(
                new XElement(
                    "dependencies",
                    dependencies.Select(dependency =>
                        new XElement(
                            "dependency",
                            new XAttribute("id", dependency.Id),
                            new XAttribute("version", dependency.Version)))));
        }

        WriteEntry(
            archive,
            $"{packageId}.nuspec",
            new XDocument(new XElement("package", metadata)).ToString(SaveOptions.DisableFormatting));

        if (runtimeIdentifierPackageIds is { Length: > 0 })
        {
            WriteEntry(
                archive,
                "tools/any/any/DotnetToolSettings.xml",
                new XDocument(
                    new XElement(
                        "DotNetCliTool",
                        new XElement(
                            "RuntimeIdentifierPackages",
                            runtimeIdentifierPackageIds.Select(packageId =>
                                new XElement("RuntimeIdentifierPackage", new XAttribute("Id", packageId)))))).ToString(SaveOptions.DisableFormatting));
        }

        return packagePath;
    }

    private static string GetPackagePath(string directory, string packageId, string? fileNameSuffix = null, string version = PackageVersion)
        => Path.Combine(directory, $"{packageId}.{version}{fileNameSuffix}.nupkg");

    private static void WriteEntry(ZipArchive archive, string entryName, string content)
    {
        var entry = archive.CreateEntry(entryName);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        writer.Write(content);
    }

    private sealed class TestPackageLookup(IReadOnlyList<NuGetVersion> versions) : INuGetPackageLookup
    {
        public Task<IReadOnlyList<NuGetVersion>> GetAllVersionsAsync(string packageId, CancellationToken cancellationToken)
            => Task.FromResult(versions);
    }
}
