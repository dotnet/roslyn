// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

// Consumed by eng\buildxl.ps1, which sets every ROSLYN_BUILDXL_* variable read below.
config({
    disableDefaultSourceResolver: true,
    disableInBoxSdkSourceResolver: true,
    mounts: [
        {
            name: a`Roslyn`,
            path: Environment.getPathValue("ROSLYN_BUILDXL_ROOT"),
            isReadable: true,
            // The native resolver declares the checkout as a catch-all shared output.
            isWritable: true,
            isScrubbable: false,
            trackSourceFileChanges: true
        },
        {
            name: a`DotNet`,
            path: Environment.getPathValue("DOTNET_ROOT"),
            isReadable: true,
            isWritable: false,
            isScrubbable: false,
            trackSourceFileChanges: true
        },
        {
            name: a`NuGetPackages`,
            path: Environment.getPathValue("NUGET_PACKAGES"),
            isReadable: true,
            isWritable: false,
            isScrubbable: false,
            trackSourceFileChanges: true
        }
    ],
    resolvers: [{
        kind: "MsBuild",
        moduleName: "Roslyn",
        root: Environment.getDirectoryValue("ROSLYN_BUILDXL_ROOT"),
        fileNameEntryPoints: [
            RelativePath.create(Environment.getStringValue("ROSLYN_BUILDXL_PROJECT"))
        ],
        msBuildRuntime: "DotNetCore",
        msBuildSearchLocations: [Environment.getDirectoryValue("ROSLYN_BUILDXL_MSBUILD")],
        dotNetSearchLocations: [Environment.getDirectoryValue("DOTNET_ROOT")],
        initialTargets: ["Build"],
        environment: Map.empty<string, string>().addRange(
            ["PATH", Environment.getStringValue("PATH")],
            ["SystemRoot", Environment.getStringValue("SystemRoot")],
            ["SystemDrive", Environment.getStringValue("SystemDrive")],
            ["ComSpec", Environment.getStringValue("ComSpec")],
            ["OS", "Windows_NT"],
            ["TEMP", Environment.getStringValue("TEMP")],
            ["TMP", Environment.getStringValue("TMP")],
            ["USERPROFILE", Environment.getStringValue("USERPROFILE")],
            ["APPDATA", Environment.getStringValue("APPDATA")],
            ["LOCALAPPDATA", Environment.getStringValue("LOCALAPPDATA")],
            ["ProgramFiles", Environment.getStringValue("ProgramFiles")],
            ["ProgramFiles(x86)", Environment.getStringValue("ProgramFiles(x86)")],
            ["DOTNET_ROOT", Environment.getStringValue("DOTNET_ROOT")],
            ["DOTNET_HOST_PATH", Environment.getStringValue("DOTNET_ROOT") + "/dotnet.exe"],
            ["DOTNET_MSBUILD_SDK_RESOLVER_CLI_DIR", Environment.getStringValue("DOTNET_MSBUILD_SDK_RESOLVER_CLI_DIR")],
            ["DOTNET_MULTILEVEL_LOOKUP", "0"],
            ["DOTNET_NOLOGO", "1"],
            ["DOTNET_CLI_TELEMETRY_OPTOUT", "1"],
            ["ROSLYN_BUILDXL_BUILD", "1"],
            ["NUGET_PACKAGES", Environment.getStringValue("NUGET_PACKAGES")]
        ),
        // eng\buildxl.ps1 passes the same global properties to the restore that precedes this build, as
        // "Name=Value" pairs separated by '|'. Neither names nor values may contain '=' or '|'.
        globalProperties: Map.empty<string, string>().addRange(
            ...Environment.getStringValue("ROSLYN_BUILDXL_PROPERTIES").split("|").map(p => <[string, string]>[p.split("=")[0], p.split("=")[1]])
        ),
        logVerbosity: "minimal",
        enableBinLogTracing: true,
        keepProjectGraphFile: true,
        useManagedSharedCompilation: true
    }]
});
