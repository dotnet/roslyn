// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Collections.Immutable;
using System.Composition;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using Microsoft.Build.Locator;
using Microsoft.CodeAnalysis.FileBasedPrograms;
using Microsoft.CodeAnalysis.Host;
using Microsoft.CodeAnalysis.Host.Mef;
using Microsoft.CodeAnalysis.LanguageServer.Handler;
using Microsoft.CodeAnalysis.Options;
using Microsoft.CodeAnalysis.Shared.Extensions;
using Microsoft.CodeAnalysis.Shared.TestHooks;
using Microsoft.CodeAnalysis.Workspaces.ProjectSystem;
using Microsoft.CommonLanguageServerProtocol.Framework;
using Microsoft.Extensions.Logging;
using Microsoft.NET.ProjectData;
using Roslyn.Utilities;
using LSP = Roslyn.LanguageServer.Protocol;

namespace Microsoft.CodeAnalysis.LanguageServer.HostWorkspace;

/// <summary>
/// LSP service factory that constructs the per-LSP-server <see cref="LanguageServerProjectSystem"/>.
/// </summary>
[ExportCSharpVisualBasicLspServiceFactory(typeof(LanguageServerProjectSystem)), Shared]
[method: ImportingConstructor]
[method: Obsolete(MefConstruction.ImportingConstructorMessage, error: true)]
internal sealed class LanguageServerProjectSystemServiceFactory(
    IGlobalOptionService globalOptionService,
    IAsynchronousOperationListenerProvider listenerProvider,
    ServerConfigurationFactory serverConfigurationFactory) : ILspServiceFactory
{
    public ILspService CreateILspService(LspServices lspServices, WellKnownLspServerKinds serverKind)
        => new LanguageServerProjectSystem(
            lspServices,
            globalOptionService,
            lspServices.GetRequiredService<ILoggerFactory>(),
            listenerProvider,
            serverConfigurationFactory,
            lspServices.GetRequiredService<IBinLogPathProvider>(),
            lspServices.GetRequiredService<DotnetCliHelper>());
}

internal sealed class LanguageServerProjectSystem : LanguageServerProjectLoader, ILspService
{
    private readonly ILogger _logger;
    private readonly ProjectFileExtensionRegistry _projectFileExtensionRegistry;
    private readonly ProjectSystemProjectFactory _hostProjectFactory;
    private readonly ImmutableHashSet<string> _supportedLanguages;
    private readonly IClientLanguageServerManager _clientLanguageServerManager;

    public LanguageServerProjectSystem(
        ILspServices lspServices,
        IGlobalOptionService globalOptionService,
        ILoggerFactory loggerFactory,
        IAsynchronousOperationListenerProvider listenerProvider,
        ServerConfigurationFactory serverConfigurationFactory,
        IBinLogPathProvider binLogPathProvider,
        DotnetCliHelper dotnetCliHelper)
            : base(
                lspServices,
                globalOptionService,
                loggerFactory,
                listenerProvider,
                serverConfigurationFactory,
                binLogPathProvider,
                dotnetCliHelper)
    {
        _logger = loggerFactory.CreateLogger(nameof(LanguageServerProjectSystem));
        _hostProjectFactory = lspServices.GetRequiredService<LanguageServerWorkspaceFactory>().HostProjectFactory;
        _clientLanguageServerManager = lspServices.GetRequiredService<IClientLanguageServerManager>();
        var workspace = _hostProjectFactory.Workspace;
        _projectFileExtensionRegistry = new ProjectFileExtensionRegistry(new DiagnosticReporter(workspace), workspace.Services.GetService<IFileBasedProgramService>());
        _supportedLanguages = workspace.Services.SolutionServices.GetSupportedLanguages<ICommandLineParserService>().ToImmutableHashSet();
    }

    /// <summary>
    /// When a solution has been opened (either explicitly or via auto-load), restore the solution as a whole rather
    /// than restoring each contained project individually. A single solution-level restore is significantly faster than
    /// running <c>dotnet restore</c> once per project, which matters most for large, completely unrestored solutions.
    /// </summary>
    /// <remarks>
    /// A solution-level restore only covers the projects contained in the solution. It is possible for a project to be
    /// loaded into this project system without being part of the open solution (for example, a project opened on its own
    /// via <see cref="OpenProjectsAsync"/>). Such projects are not covered by the solution restore, so they are still
    /// restored individually alongside the solution. The solution's project set is re-read from disk here (rather than
    /// cached) so that edits to the solution file are always reflected in the restore scope.
    /// </remarks>
    protected override async ValueTask<ImmutableArray<string>> GetPathsToRestoreAsync(ImmutableArray<string> projectsThatNeedRestore, CancellationToken cancellationToken)
    {
        var solutionPath = _hostProjectFactory.SolutionPath;

        // If no solution is open, restore each project individually.
        if (solutionPath is null)
            return projectsThatNeedRestore;

        // If there's only one project to restore, then there's no advantage to restoring the entire solution
        if (projectsThatNeedRestore.Length == 1)
            return projectsThatNeedRestore;

        // Re-read the solution's current project set so a solution-level restore only collapses projects that are
        // actually part of the solution as it exists on disk right now (the set can change if the solution file is
        // edited between restores).
        ImmutableHashSet<string> solutionProjectPaths;
        try
        {
            var (_, projects) = await SolutionFileReader.ReadSolutionFileAsync(solutionPath, DiagnosticReportingMode.Throw, cancellationToken);
            solutionProjectPaths = projects.Select(static p => p.ProjectPath).ToImmutableHashSet(PathUtilities.Comparer);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // If the solution can't be read (for example it was edited into an invalid state), fall back to restoring
            // each project individually rather than failing the restore entirely.
            _logger.LogWarning(e, "Unable to read solution '{SolutionPath}' to determine restore scope; restoring {ProjectCount} project(s) individually.", solutionPath, projectsThatNeedRestore.Length);
            return projectsThatNeedRestore;
        }

        // Separate out any projects that need a restore but are not part of the open solution. Those are not covered by
        // a solution-level restore, so they must still be restored on their own.
        var projectsNotInSolution = projectsThatNeedRestore.WhereAsArray(
            static (path, solutionProjectPaths) => !solutionProjectPaths.Contains(path), solutionProjectPaths);

        // If none of the projects that need a restore are actually part of the solution, restore them individually
        // rather than kicking off a solution restore that would not cover any of them.
        if (projectsNotInSolution.Length == projectsThatNeedRestore.Length)
            return projectsThatNeedRestore;

        if (projectsNotInSolution.IsEmpty)
            _logger.LogInformation("Restoring solution '{SolutionPath}' instead of {ProjectCount} individual project(s).", solutionPath, projectsThatNeedRestore.Length);
        else
            _logger.LogInformation("Restoring solution '{SolutionPath}' for its projects, plus {ProjectCount} project(s) not contained in the solution.", solutionPath, projectsNotInSolution.Length);

        // Restore the solution as a whole (covering all of its projects), plus any projects outside the solution.
        return [solutionPath, .. projectsNotInSolution];
    }

    private string NormalizeDriveLetter(string filePath)
    {
        // VS Code likes to have drive letters lowercase, so let's match what the rest of the system will expect;
        // if we don't do this, when we shell out to things like dotnet restore, we'll pass lowercase drive letters,
        // and this tends to result in various part of NuGet writing out cache files with different casing
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows) && filePath.Length > 3)
        {
            if (char.IsLower(filePath[0]) && filePath[1] == ':' && filePath[2] == Path.DirectorySeparatorChar)
                return char.ToUpper(filePath[0]) + filePath.Substring(1);
        }

        return filePath;
    }

    public async Task OpenSolutionAsync(string solutionFilePath, IProgress<LSP.WorkDoneProgress>? progressReporter = null)
    {
        solutionFilePath = NormalizeDriveLetter(solutionFilePath);

        _logger.LogInformation(string.Format(LanguageServerResources.Loading_0, solutionFilePath));
        _hostProjectFactory.SolutionPath = solutionFilePath;

        var (_, allProjects) = await SolutionFileReader.ReadSolutionFileAsync(solutionFilePath, DiagnosticReportingMode.Throw, CancellationToken.None);
        var supportedProjects = allProjects.WhereAsArray(p => IsSupportedProjectLoggingIfNot(p.ProjectPath));

        await using var progressTracker = progressReporter != null && supportedProjects.Length > 0
            ? new WorkDoneProgressTracker(progressReporter, supportedProjects.Length)
            : null;

        var loadedProjects = ImmutableArray.CreateBuilder<LoadedProject>(supportedProjects.Length);
        foreach (var (path, guid) in supportedProjects)
        {
            var loadedProject = await BeginLoadingProjectAsync(path);
            if (guid is not null)
                await loadedProject.SetProjectGuidForTelemetryAsync(Guid.Parse(guid));

            loadedProjects.Add(loadedProject);
        }

        await WaitForProjectLoadsAsync(loadedProjects.MoveToImmutable(), progressTracker);
        await ProjectInitializationHandler.SendProjectInitializationCompleteNotificationAsync(_clientLanguageServerManager);
    }

    public async Task OpenProjectsAsync(ImmutableArray<string> projectFilePaths, IProgress<LSP.WorkDoneProgress>? progressReporter = null)
    {
        if (!projectFilePaths.Any())
            return;

        projectFilePaths = projectFilePaths.Select(NormalizeDriveLetter).Where(IsSupportedProjectLoggingIfNot).ToImmutableArray();

        await using var progressTracker = progressReporter != null && projectFilePaths.Length > 0
            ? new WorkDoneProgressTracker(progressReporter, projectFilePaths.Length)
            : null;

        var loadedProjects = ImmutableArray.CreateBuilder<LoadedProject>(projectFilePaths.Length);
        foreach (var path in projectFilePaths)
        {
            var loadedProject = await BeginLoadingProjectAsync(path);
            loadedProjects.Add(loadedProject);
        }

        await WaitForProjectLoadsAsync(loadedProjects.MoveToImmutable(), progressTracker, CancellationToken.None);
        await ProjectInitializationHandler.SendProjectInitializationCompleteNotificationAsync(_clientLanguageServerManager);
    }

    internal ImmutableArray<string> GetSupportedProjectFileExtensions()
        => _projectFileExtensionRegistry.GetRegisteredProjectFileExtensions().WhereAsArray(
            extension => _projectFileExtensionRegistry.TryGetLanguageNameFromExtension(extension, out var languageName) && _supportedLanguages.Contains(languageName));

    /// <summary>
    /// Gets the language of a project we can load. Projects without one are never queued, so project loading itself can assume it exists.
    /// </summary>
    private bool TryGetSupportedLanguage(string projectPath, [NotNullWhen(true)] out string? languageName)
        => _projectFileExtensionRegistry.TryGetLanguageNameFromProjectPath(projectPath, DiagnosticReportingMode.Ignore, out languageName) && _supportedLanguages.Contains(languageName);

    private bool IsSupportedProjectLoggingIfNot(string projectPath)
    {
        if (TryGetSupportedLanguage(projectPath, out _))
            return true;

        // Shared projects are expected solution entries, but don't need to be loaded since we don't do anything special with them
        if (projectPath.EndsWith(".shproj", StringComparison.OrdinalIgnoreCase))
            return false;

        _logger.LogInformation("Not loading project '{ProjectPath}' because its language is not supported.", projectPath);
        return false;
    }

    protected override async Task<RemoteProjectLoadResult?> TryLoadProjectInMSBuildHostAsync(
        BuildHostProcessManager buildHostProcessManager, string projectPath, CancellationToken cancellationToken)
    {
        Contract.ThrowIfFalse(PathUtilities.IsAbsolute(projectPath));
        Contract.ThrowIfFalse(TryGetSupportedLanguage(projectPath, out var languageName));

        var preferredBuildHostKind = BuildHostProcessManager.GetKindForProject(projectPath);
        var (buildHost, actualBuildHostKind) = await buildHostProcessManager.GetBuildHostWithFallbackAsync(preferredBuildHostKind, projectPath, cancellationToken);

        await using var loadedFile = await buildHost.LoadProjectFileAsync(projectPath, languageName, cancellationToken);
        return new RemoteProjectLoadResult
        {
            ProjectFileInfos = await loadedFile.GetProjectFileInfosAsync(cancellationToken),
            DiagnosticLogItems = await loadedFile.GetDiagnosticLogItemsAsync(cancellationToken),
            ProjectRestorePath = projectPath,
            ProjectFactory = _hostProjectFactory,
            IsFileBasedProgram = false,
            HasFileBasedAppDirectives = false,
            IsMiscellaneousFile = false,
            HasAllInformation = true,
            PreferredBuildHostKind = preferredBuildHostKind,
            ActualBuildHostKind = actualBuildHostKind
        };
    }

    protected override async Task<(ImmutableArray<ProjectFileInfo>, ProjectSystemProjectFactory)?> TryLoadProjectFromCacheAsync(string projectPath, CancellationToken cancellationToken)
    {
        Contract.ThrowIfFalse(TryGetSupportedLanguage(projectPath, out var languageName));

        // Just query this for every project without any caching. It's only a few milliseconds of overhead which is tiny compared to the other work
        // we do once we process the loaded result. If other stuff gets (a lot) faster than we could consider adding a cache.
        var cachePathResolver = new CachePathResolver();
        try
        {
            var sdk = MSBuildLocator.QueryVisualStudioInstances(new VisualStudioInstanceQueryOptions
            {
                DiscoveryTypes = DiscoveryType.DotNetSdk,
                WorkingDirectory = Path.GetDirectoryName(projectPath),
                // We can pass AllowAllRuntimeVersions because we aren't loading this -- we just need the SDK version to expand cached paths that are relative to it
                AllowAllRuntimeVersions = true,
                AllowAllDotnetLocations = true,
            }).FirstOrDefault();

            if (sdk is not null)
                cachePathResolver = new CachePathResolver(sdk.Version.ToString(), sdk.MSBuildPath);
        }
        catch (InvalidOperationException)
        {
            // MSBuildLocator throws if global.json requests an SDK that isn't installed. Load what we can from the cache;
            // the full load afterwards will report the missing SDK.
        }

        var projectSnapshots = await CacheFileReader.ReadProjectDataSnapshotsAsync(
            projectPath,
            cacheInProject: false,
            cachePathResolver,
            solutionPath: _hostProjectFactory.SolutionPath,
            stringPool: null,
            cancellationToken);

        if (projectSnapshots.IsEmpty)
            return null;

        return (projectSnapshots.SelectAsArray(snapshot =>
        {
            var projectDirectory = PathUtilities.GetDirectoryName(snapshot.ProjectPath);
            Contract.ThrowIfNull(projectDirectory);

            return new ProjectFileInfo
            {
                IsEmpty = false,
                Language = languageName,
                FilePath = snapshot.ProjectPath,
                OutputFilePath = snapshot.Properties["TargetPath"],
                OutputRefFilePath = snapshot.Properties["TargetRefPath"],
                IntermediateOutputFilePath = snapshot.Properties["IntermediateAssembly"],
                GeneratedFilesOutputDirectory = snapshot.Properties["CompilerGeneratedFilesOutputPath"],
                DefaultNamespace = snapshot.Properties["RootNamespace"],
                TargetFramework = snapshot.Properties["TargetFramework"],
                TargetFrameworkIdentifier = snapshot.Properties["TargetFrameworkIdentifier"],
                TargetFrameworkVersion = snapshot.Properties["TargetFrameworkVersion"],
                ProjectAssetsFilePath = snapshot.Properties["ProjectAssetsFile"],
                CommandLineArgs = GetItems("CommandLineArgument").Select(static item => item.ItemSpec).ToArray(),
                Documents = GetItems("Compile").Select(item => CreateDocumentFileInfo(item, projectDirectory)).ToArray(),
                AdditionalDocuments = GetItems("AdditionalFile").Select(item => CreateDocumentFileInfo(item, projectDirectory)).ToArray(),
                AnalyzerConfigDocuments = GetItems("AnalyzerConfigFile").Select(item => CreateDocumentFileInfo(item, projectDirectory)).ToArray(),
                ProjectReferences = GetItems("ProjectReference").Select(item =>
                    new ProjectFileReference(item.ItemSpec, GetAliases(item), GetReferenceOutputAssembly(item))).ToArray(),
                MetadataReferences = GetItems("MetadataReference").Select(item =>
                    new MetadataReferenceItem(item.ItemSpec, GetAliases(item), EmbedInteropTypes: item.Metadata["embedInteropTypes"] is not null)).ToArray(),
                AnalyzerReferences = GetItems("AnalyzerReference").Select(static item => item.ItemSpec).ToArray(),
                ProjectCapabilities = [.. snapshot.Capabilities],
                ContentFilePaths = [],
                PackageReferences = [],
                FileGlobs = [],
            };

            ImmutableArray<ProjectDataItem> GetItems(string itemType)
                => snapshot.ItemsByType.TryGetValue(itemType, out var items) ? items : [];

            static DocumentFileInfo CreateDocumentFileInfo(ProjectDataItem item, string projectDirectory)
            {
                var link = item.Metadata["Link"];
                if (!string.IsNullOrEmpty(link))
                {
                    return new DocumentFileInfo(item.ItemSpec, link, isLinked: true, isGenerated: false, folders: GetFolders(link));
                }

                var relativePath = PathUtilities.GetRelativePath(projectDirectory, item.ItemSpec);
                return new DocumentFileInfo(item.ItemSpec, item.ItemSpec, isLinked: false, isGenerated: false, folders: GetFolders(relativePath));

                static string[] GetFolders(string relativePath)
                {
                    var folderPath = PathUtilities.GetDirectoryName(relativePath);
                    return folderPath is null
                        ? []
                        : folderPath.Split([PathUtilities.DirectorySeparatorChar, PathUtilities.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
                }
            }

            static string[] GetAliases(ProjectDataItem item)
                => item.Metadata["aliases"] is string aliases ? aliases.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : [];
        }), _hostProjectFactory);
    }

    internal static bool GetReferenceOutputAssembly(ProjectDataItem item)
        => !string.Equals(item.Metadata["ReferenceOutputAssembly"], bool.FalseString, StringComparison.OrdinalIgnoreCase);

    internal new TestAccessor GetTestAccessor() => new(this);

    internal new readonly struct TestAccessor(LanguageServerProjectSystem projectSystem)
    {
        public Task<(ImmutableArray<ProjectFileInfo>, ProjectSystemProjectFactory)?> TryLoadProjectFromCacheAsync(string projectPath, CancellationToken cancellationToken)
            => projectSystem.TryLoadProjectFromCacheAsync(projectPath, cancellationToken);

        public ValueTask<ImmutableArray<string>> GetLoadedProjectPathsAsync()
            => ((LanguageServerProjectLoader)projectSystem).GetTestAccessor().GetLoadedProjectPathsAsync();
    }
}
