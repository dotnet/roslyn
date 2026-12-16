// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Text;
using Microsoft.RoslynTools.Insertion;
using Microsoft.TeamFoundation.SourceControl.WebApi;
using Microsoft.VisualStudio.Services.Common;
using NuGet.Versioning;

namespace Microsoft.RoslynTools.UnitTests.Insertion;

public class CoreXTTests
{
    [Fact]
    public async Task LoadSkipsImportedPropsThatAreNotInTheRepo()
    {
        var files = new Dictionary<string, string>
        {
            [".corext/Configs/components.json"] = "{}",
            ["/Directory.Packages.props"] = """
                <Project>
                  <Import Project="src\ConfigData\Packages\**\*.props" />
                  <Import Project="$(MSBuildThisFileDirectory)Directory.Packages.props.user" Condition="Exists('$(MSBuildThisFileDirectory)Directory.Packages.props.user')" />
                </Project>
                """,
            ["/src/ConfigData/Packages/Roslyn.props"] = """
                <Project>
                  <ItemGroup>
                    <PackageVersion Include="VS.ExternalAPIs.Roslyn" Version="1.2.3" />
                  </ItemGroup>
                </Project>
                """,
        };

        RoslynInsertionTool.Options = CreateOptions();
        try
        {
            using var client = new Client(files);

            var coreXT = await CoreXT.Load(client, "commit");

            Assert.True(coreXT.TryGetPackageVersion(new PackageInfo("VS.ExternalAPIs.Roslyn", "Roslyn", NuGetVersion.Parse("9.9.9")), out var version));
            Assert.Equal(NuGetVersion.Parse("1.2.3"), version);
        }
        finally
        {
            RoslynInsertionTool.Options = null!;
        }
    }

    private static RoslynInsertionToolOptions CreateOptions()
        => new(
            VisualStudioRepoAzdoUsername: "",
            VisualStudioRepoAzdoUri: "",
            VisualStudioRepoProjectName: "",
            ComponentBuildQueueName: "",
            InsertionBranchName: "",
            BuildDropPath: "",
            InsertCoreXTPackages: true,
            UpdateCoreXTLibraries: false,
            UpdateXamlRoslynVersion: false,
            InsertDevDivSourceFiles: false,
            InsertWillowPackages: false,
            InsertionName: "Roslyn",
            RetainInsertedBuild: false,
            QueueValidationBuild: false,
            RunDDRITsInValidation: false,
            RunRPSInValidation: false,
            RunSpeedometerInValidation: false,
            LogFileLocation: "",
            CreateDraftPr: false,
            SkipCoreXTPackages: []);

    /// <summary>
    /// Serves files from memory and throws the Azure DevOps "item not found" error for missing paths.
    /// </summary>
    private sealed class Client(IReadOnlyDictionary<string, string> files)
        : GitHttpClient(new Uri("https://dev.azure.com/example"), new VssBasicCredential("", "test-token"))
    {
        public override Task<List<GitItem>> GetItemsAsync(
            Guid repositoryId,
            string? scopePath = null,
            VersionControlRecursionType? recursionLevel = null,
            bool? includeContentMetadata = null,
            bool? latestProcessedChange = null,
            bool? download = null,
            bool? includeLinks = null,
            GitVersionDescriptor? versionDescriptor = null,
            bool? zipForUnix = null,
            object? userState = null,
            CancellationToken cancellationToken = default)
        {
            var prefix = "/" + scopePath!.Replace('\\', '/').TrimStart('/');
            var items = files.Keys
                .Where(path => path == prefix || path.StartsWith(prefix + "/"))
                .Select(path => new GitItem { Path = path })
                .ToList();

            if (items.Count == 0)
            {
                throw new VssServiceException($"TF401174: The item '{scopePath}' could not be found in the repository.");
            }

            return Task.FromResult(items);
        }

        public override Task<Stream> GetItemContentAsync(
            Guid repositoryId,
            string path,
            string? scopePath = null,
            VersionControlRecursionType? recursionLevel = null,
            bool? includeContentMetadata = null,
            bool? latestProcessedChange = null,
            bool? download = null,
            GitVersionDescriptor? versionDescriptor = null,
            bool? includeContent = null,
            bool? resolveLfs = null,
            bool? sanitize = null,
            object? userState = null,
            CancellationToken cancellationToken = default)
        {
            if (!files.TryGetValue(path, out var content))
            {
                throw new VssServiceException($"TF401174: The item '{path}' could not be found in the repository.");
            }

            return Task.FromResult<Stream>(new MemoryStream(Encoding.UTF8.GetBytes(content)));
        }
    }
}
