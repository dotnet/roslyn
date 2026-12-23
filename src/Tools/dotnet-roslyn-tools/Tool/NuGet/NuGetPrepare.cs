// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Logging;

namespace Microsoft.RoslynTools.NuGet;

internal class NuGetPrepare
{
    internal const int FailureExitCode = 1;
    internal const int MissingDependenciesExitCode = 2;

    private const string NotPublishedDirectoryName = "NotPublished";

    internal static async Task<int> PrepareAsync(
        string packagesDirectory,
        string? outputDirectory,
        IReadOnlyCollection<string> requestedPackageIds,
        ILogger logger,
        INuGetPackageLookup? packageLookup = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            packagesDirectory = Path.GetFullPath(packagesDirectory);

            if (!Directory.Exists(packagesDirectory))
            {
                logger.LogError("The packages directory '{PackagesDirectory}' does not exist.", packagesDirectory);
                return FailureExitCode;
            }

            var packages = NuGetPackageInfo.ReadFromDirectory(packagesDirectory);
            var packagesById = packages
                .GroupBy(package => package.Identity.Id, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.OrdinalIgnoreCase);

            var packageIds = requestedPackageIds.Count > 0
                ? requestedPackageIds
                : NuGetPublish.RoslynPackageIds;
            var missingPackageIds = packageIds
                .Where(packageId => !packagesById.ContainsKey(packageId))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(packageId => packageId, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            if (missingPackageIds.Length > 0)
            {
                logger.LogError(
                    "The packages directory '{PackagesDirectory}' does not contain the requested package IDs: {MissingPackageIds}.",
                    packagesDirectory,
                    string.Join(", ", missingPackageIds));
                return FailureExitCode;
            }

            var selectedPackages = ExpandSelectedPackages(packageIds, packagesById, packagesDirectory, logger);
            if (selectedPackages.IsDefault)
            {
                return FailureExitCode;
            }

            StagePackages(packages, selectedPackages, packagesDirectory, outputDirectory);

            logger.LogInformation("Selected packages:");
            foreach (var package in selectedPackages.OrderBy(package => package.Identity.Id, StringComparer.OrdinalIgnoreCase))
            {
                logger.LogInformation("{PackageId}, {PackageVersion}", package.Identity.Id, package.Identity.Version);
            }

            return await NuGetDependencyFinder.FindDependenciesAsync(
                selectedPackages,
                logger,
                packageLookup,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "{Message}", ex.Message);
            return FailureExitCode;
        }

        static ImmutableArray<NuGetPackageInfo> ExpandSelectedPackages(
            IEnumerable<string> requestedPackageIds,
            IReadOnlyDictionary<string, NuGetPackageInfo[]> packagesById,
            string packagesDirectory,
            ILogger logger)
        {
            var selectedPackages = ImmutableArray.CreateBuilder<NuGetPackageInfo>();
            var selectedPackageIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var packagesToExpand = new Queue<NuGetPackageInfo>();

            foreach (var packageId in requestedPackageIds)
            {
                if (!TryGetSingleVersion(packageId, out var package))
                {
                    return default;
                }

                if (selectedPackageIds.Add(package.Identity.Id))
                {
                    selectedPackages.Add(package);
                    packagesToExpand.Enqueue(package);
                }
            }

            while (packagesToExpand.TryDequeue(out var package))
            {
                foreach (var runtimeIdentifierPackageId in package.RuntimeIdentifierPackageIds)
                {
                    if (!packagesById.ContainsKey(runtimeIdentifierPackageId))
                    {
                        logger.LogError(
                            "The packages directory '{PackagesDirectory}' does not contain runtime identifier package '{PackageId}' at version {PackageVersion}, required by '{RootPackageId}'.",
                            packagesDirectory,
                            runtimeIdentifierPackageId,
                            package.Identity.Version,
                            package.Identity.Id);
                        return default;
                    }

                    if (!TryGetSingleVersion(runtimeIdentifierPackageId, out var matchingPackage))
                    {
                        return default;
                    }

                    if (matchingPackage.Identity.Version != package.Identity.Version)
                    {
                        logger.LogError(
                            "The packages directory '{PackagesDirectory}' contains runtime identifier package '{PackageId}' at version {ActualVersion}, but '{RootPackageId}' requires version {ExpectedVersion}.",
                            packagesDirectory,
                            runtimeIdentifierPackageId,
                            matchingPackage.Identity.Version,
                            package.Identity.Id,
                            package.Identity.Version);
                        return default;
                    }

                    if (selectedPackageIds.Add(matchingPackage.Identity.Id))
                    {
                        selectedPackages.Add(matchingPackage);
                        packagesToExpand.Enqueue(matchingPackage);
                    }
                }
            }

            return selectedPackages.ToImmutable();

            bool TryGetSingleVersion(string packageId, [NotNullWhen(true)] out NuGetPackageInfo? package)
            {
                var matchingPackages = packagesById[packageId];
                if (matchingPackages.Length > 1)
                {
                    logger.LogError(
                        "Package ID '{PackageId}' has more than one version in '{PackagesDirectory}': {Versions}.",
                        packageId,
                        packagesDirectory,
                        string.Join(", ", matchingPackages.Select(matchingPackage => matchingPackage.Identity.Version).Order()));
                    package = null;
                    return false;
                }

                package = matchingPackages[0];
                return true;
            }
        }

        static void StagePackages(
            ImmutableArray<NuGetPackageInfo> packages,
            ImmutableArray<NuGetPackageInfo> selectedPackages,
            string packagesDirectory,
            string? outputDirectory)
        {
            if (outputDirectory is not null)
            {
                outputDirectory = Path.GetFullPath(outputDirectory);
                Directory.CreateDirectory(outputDirectory);

                foreach (var package in selectedPackages)
                {
                    File.Copy(package.Path, Path.Combine(outputDirectory, Path.GetFileName(package.Path)), overwrite: true);
                }

                return;
            }

            var notPublishedDirectory = Path.Combine(packagesDirectory, NotPublishedDirectoryName);
            Directory.CreateDirectory(notPublishedDirectory);
            var selectedPaths = selectedPackages.Select(package => package.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var package in packages)
            {
                if (!selectedPaths.Contains(package.Path))
                {
                    File.Move(package.Path, Path.Combine(notPublishedDirectory, Path.GetFileName(package.Path)));
                }
            }
        }
    }
}
