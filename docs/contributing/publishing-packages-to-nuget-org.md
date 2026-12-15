# Publishing packages to nuget.org

Use the `dotnet-roslyn-nuget-publish` pipeline in the `dnceng/internal` Azure DevOps project. The pipeline publishes packages from a completed `dotnet-roslyn-official` run through ESRP.

## Queue a publish

1. Select the `officialBuild` pipeline resource that contains the packages.
2. Set `PackageKind` to match the package folder:
   - `release` selects `Release`.
   - `prerelease` selects `PreRelease`.
   - `build` selects `Shipping`.
3. Leave `PackageIdsOverride` as `[]` to use the default Roslyn package list. To replace the list, enter one package ID per line.
4. Set `DryRun` to `true` to select packages, verify their signatures, and publish the `PackagesToPublish` artifact without calling ESRP.
5. Queue the pipeline.

An override for `roslyn-language-server` also selects its eight runtime identifier packages. The root `roslyn-language-server` package is currently available only with `PackageKind: build`. The `release` and `prerelease` folders contain only the runtime identifier packages.

If a selected package depends on a version that is neither selected nor on nuget.org, the pipeline pauses at **Review missing dependencies**. Select **Resume** to accept the dependency risk or **Reject** to stop the publish.

ESRP rejects a package version that already exists. Before you rerun a partly completed publish, check each selected package on nuget.org.

## Configure Azure DevOps once

An administrator must complete ESRP onboarding and replace the placeholders in `azure-pipelines-nuget-publish.yml`. The administrator must also configure:

- An approval check on the publishing environment.
- Approval, branch control, required-template, and pipeline-permission checks on the ESRP service connection.
- Pipeline permission for only the NuGet publishing pipeline.

Allow only `refs/heads/main` through the service connection's branch-control check. Do not grant the service connection to all pipelines.
