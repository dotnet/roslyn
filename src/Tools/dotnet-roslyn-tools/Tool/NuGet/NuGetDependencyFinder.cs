// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using Microsoft.Extensions.Logging;
using NuGet.Packaging.Core;
using NuGet.Protocol;
using NuGet.Protocol.Core.Types;
using NuGet.Versioning;
using NuGetLogger = NuGet.Common.NullLogger;

namespace Microsoft.RoslynTools.NuGet;

internal interface INuGetPackageLookup
{
    Task<IReadOnlyList<NuGetVersion>> GetAllVersionsAsync(string packageId, CancellationToken cancellationToken);
}

internal sealed class NuGetOrgPackageLookup(FindPackageByIdResource packageFinder, SourceCacheContext cache) : INuGetPackageLookup
{
    public static async Task<NuGetOrgPackageLookup> CreateAsync(CancellationToken cancellationToken)
    {
        var nugetOrg = Repository.Factory.GetCoreV3("https://api.nuget.org/v3/index.json");
        var packageFinder = await nugetOrg.GetResourceAsync<FindPackageByIdResource>(cancellationToken).ConfigureAwait(false);
        return new(packageFinder, new SourceCacheContext());
    }

    public async Task<IReadOnlyList<NuGetVersion>> GetAllVersionsAsync(string packageId, CancellationToken cancellationToken)
        => [.. await packageFinder.GetAllVersionsAsync(packageId, cache, NuGetLogger.Instance, cancellationToken).ConfigureAwait(false)];
}

internal static class NuGetDependencyFinder
{
    internal enum DependencyResult
    {
        SiblingPackage,
        ReleasedPackage,
        MissingPackage,
        ReleasePackageUnavailable,
        ReleasePackageAvailable,
    }

    public static async Task<int> FindDependenciesAsync(string packageFolder, ILogger logger, CancellationToken cancellationToken = default)
    {
        var packages = NuGetPackageInfo.ReadFromDirectory(packageFolder);
        var result = await FindDependenciesAsync(packages, logger, packageLookup: null, cancellationToken).ConfigureAwait(false);
        return result == NuGetPrepare.MissingDependenciesExitCode ? 0 : result;
    }

    public static async Task<int> FindDependenciesAsync(
        IReadOnlyCollection<NuGetPackageInfo> selectedPackages,
        ILogger logger,
        INuGetPackageLookup? packageLookup,
        CancellationToken cancellationToken)
    {
        try
        {
            logger.LogInformation("Finding dependencies...");

            var dependencies = new Dictionary<DependencyResult, List<(PackageDependency Dependency, NuGetVersion? DesiredVersion)>>();
            var selectedVersions = selectedPackages.ToDictionary(
                package => package.Identity.Id,
                package => package.Identity.Version,
                StringComparer.OrdinalIgnoreCase);
            var packageVersions = new Dictionary<string, IReadOnlyList<NuGetVersion>>(StringComparer.OrdinalIgnoreCase);

            foreach (var dependency in GetAllDependencies())
            {
                DependencyResult result;
                NuGetVersion? desiredVersion = null;

                if (selectedVersions.TryGetValue(dependency.Id, out var selectedVersion) &&
                    dependency.VersionRange.Satisfies(selectedVersion))
                {
                    result = DependencyResult.SiblingPackage;
                }
                else
                {
                    packageLookup ??= await NuGetOrgPackageLookup.CreateAsync(cancellationToken).ConfigureAwait(false);
                    if (!packageVersions.TryGetValue(dependency.Id, out var versions))
                    {
                        versions = await packageLookup.GetAllVersionsAsync(dependency.Id, cancellationToken).ConfigureAwait(false);
                        packageVersions.Add(dependency.Id, versions);
                    }

                    var dependencyVersionExists = versions.Any(dependency.VersionRange.Satisfies);

                    if (!dependencyVersionExists)
                    {
                        result = DependencyResult.MissingPackage;
                    }
                    else if (dependency.VersionRange.MinVersion is not { IsPrerelease: true } minimumVersion)
                    {
                        result = DependencyResult.ReleasedPackage;
                    }
                    else
                    {
                        desiredVersion = (from version in versions
                                          where !version.IsPrerelease
                                          where version.Version > minimumVersion.Version
                                          select version).FirstOrDefault();

                        result = desiredVersion is null
                            ? DependencyResult.ReleasePackageUnavailable
                            : DependencyResult.ReleasePackageAvailable;
                    }
                }

                var list = dependencies.TryGetValue(result, out var value) ? value : [];
                list.Add((dependency, desiredVersion));
                dependencies[result] = list;
            }

            logger.LogInformation("Dependencies found.");

            if (dependencies.TryGetValue(DependencyResult.SiblingPackage, out var siblingPackages))
            {
                logger.LogTrace("");
                logger.LogTrace("Dependencies in this folder:");
                foreach (var (dependency, _) in siblingPackages.OrderBy(x => x.Dependency.Id))
                {
                    logger.LogTrace("{DependencyId}, {DependencyMinVersion}", dependency.Id, dependency.VersionRange.MinVersion);
                }
            }

            if (dependencies.TryGetValue(DependencyResult.ReleasedPackage, out var releasedPackages))
            {
                logger.LogDebug("");
                logger.LogDebug("Dependencies on a release version:");
                foreach (var (dependency, _) in releasedPackages.OrderBy(x => x.Dependency.Id))
                {
                    logger.LogDebug("{DependencyId}, {DependencyMinVersion}", dependency.Id, dependency.VersionRange.MinVersion);
                }
            }

            if (dependencies.TryGetValue(DependencyResult.ReleasePackageAvailable, out var releaseAvailablePackages))
            {
                logger.LogInformation("");
                logger.LogInformation("Dependencies where a release version is available:");
                foreach (var (dependency, desiredVersion) in releaseAvailablePackages.OrderBy(x => x.Dependency.Id))
                {
                    logger.LogInformation("{DependencyId}, {DependencyMinVersion}: Upgrade to {DesiredVersion}", dependency.Id, dependency.VersionRange.MinVersion, desiredVersion);
                }
            }

            if (dependencies.TryGetValue(DependencyResult.ReleasePackageUnavailable, out var releaseUnavailablePackages))
            {
                logger.LogWarning("");
                logger.LogWarning("Dependencies where a release version is unavailable:");
                foreach (var (dependency, _) in releaseUnavailablePackages.OrderBy(x => x.Dependency.Id))
                {
                    logger.LogWarning("{DependencyId}, {DependencyMinVersion}", dependency.Id, dependency.VersionRange.MinVersion);
                }
            }

            if (dependencies.TryGetValue(DependencyResult.MissingPackage, out var missingPackages))
            {
                logger.LogError("");
                logger.LogError("Dependencies missing from NuGet.org:");
                foreach (var (dependency, _) in missingPackages.OrderBy(x => x.Dependency.Id))
                {
                    logger.LogError("{DependencyId}, {DependencyMinVersion}", dependency.Id, dependency.VersionRange.MinVersion);
                }
            }

            return dependencies.ContainsKey(DependencyResult.MissingPackage)
                ? NuGetPrepare.MissingDependenciesExitCode
                : 0;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "{Message}", ex.Message);
            return NuGetPrepare.FailureExitCode;
        }

        IEnumerable<PackageDependency> GetAllDependencies()
        {
            var foundDependencies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var package in selectedPackages)
            {
                foreach (var dependency in package.Dependencies)
                {
                    var dependencyKey = $"{dependency.Id}\0{dependency.VersionRange.ToNormalizedString()}";
                    if (foundDependencies.Add(dependencyKey))
                    {
                        yield return dependency;
                    }
                }
            }
        }
    }
}
