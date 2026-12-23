// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Collections.Immutable;
using System.Xml.Linq;
using NuGet.Packaging;
using NuGet.Packaging.Core;

namespace Microsoft.RoslynTools.NuGet;

internal sealed record NuGetPackageInfo(
    string Path,
    PackageIdentity Identity,
    ImmutableArray<PackageDependency> Dependencies,
    ImmutableArray<string> RuntimeIdentifierPackageIds)
{
    private const string DotnetToolPackageType = "DotnetTool";
    private const string DotnetToolSettingsFileName = "DotnetToolSettings.xml";

    internal static ImmutableArray<NuGetPackageInfo> ReadFromDirectory(string packagesDirectory)
    {
        var packages = ImmutableArray.CreateBuilder<NuGetPackageInfo>();

        foreach (var packagePath in Directory.EnumerateFiles(packagesDirectory, "*", SearchOption.TopDirectoryOnly))
        {
            if (!packagePath.EndsWith(".nupkg", StringComparison.OrdinalIgnoreCase) ||
                packagePath.EndsWith(".symbols.nupkg", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            using var packageReader = new PackageArchiveReader(packagePath);
            var nuspecReader = packageReader.NuspecReader;
            var packageTypes = nuspecReader.GetPackageTypes();
            var runtimeIdentifierPackageIds = packageTypes.Any(packageType => packageType.Name.Equals(DotnetToolPackageType, StringComparison.OrdinalIgnoreCase))
                ? ReadRuntimeIdentifierPackageIds(packageReader)
                : [];

            packages.Add(new(
                packagePath,
                nuspecReader.GetIdentity(),
                nuspecReader.GetDependencyGroups().SelectMany(group => group.Packages).ToImmutableArray(),
                runtimeIdentifierPackageIds));
        }

        return packages.ToImmutable();
    }

    private static ImmutableArray<string> ReadRuntimeIdentifierPackageIds(PackageArchiveReader packageReader)
    {
        var settingsPath = packageReader.GetFiles()
            .FirstOrDefault(path =>
                path.Replace('\\', '/').StartsWith("tools/", StringComparison.OrdinalIgnoreCase) &&
                System.IO.Path.GetFileName(path).Equals(DotnetToolSettingsFileName, StringComparison.OrdinalIgnoreCase));

        if (settingsPath is null)
        {
            return [];
        }

        using var settingsStream = packageReader.GetStream(settingsPath);
        var settings = XDocument.Load(settingsStream);
        return settings
            .Descendants()
            .Where(element => element.Name.LocalName == "RuntimeIdentifierPackage")
            .Select(element => (string?)element.Attribute("Id"))
            .Where(packageId => packageId is not null)
            .Select(packageId => packageId!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToImmutableArray();
    }
}
