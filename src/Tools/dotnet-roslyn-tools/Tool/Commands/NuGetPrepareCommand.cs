// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.CommandLine;
using System.CommandLine.Invocation;
using Microsoft.RoslynTools.NuGet;

namespace Microsoft.RoslynTools.Commands;

using static CommonOptions;

internal class NuGetPrepareCommand
{
    private static readonly NuGetPrepareCommandDefaultHandler s_nuGetPrepareCommandHandler = new();

    internal static readonly Option<string> PackagesDirectoryOption = new("--packages-dir")
    {
        Description = "The directory that contains the packages. The current directory is used by default.",
        DefaultValueFactory = _ => Environment.CurrentDirectory,
    };
    internal static readonly Option<string?> OutputDirectoryOption = new("--output")
    {
        Description = "Copy the selected packages to this directory and leave the packages directory unchanged.",
    };
    internal static readonly Option<string[]> PackageIdsOption = new("--package-id")
    {
        Description = "Select this package ID instead of the default Roslyn package list. Can be specified multiple times.",
        DefaultValueFactory = _ => [],
    };

    public static Command GetCommand()
    {
        var command = new Command("nuget-prepare", "Prepares packages built from the Roslyn repo for validation.")
        {
            PackagesDirectoryOption,
            OutputDirectoryOption,
            PackageIdsOption,
            VerbosityOption,
        };
        command.Action = s_nuGetPrepareCommandHandler;
        return command;
    }

    private class NuGetPrepareCommandDefaultHandler : AsynchronousCommandLineAction
    {
        public override Task<int> InvokeAsync(ParseResult parseResult, CancellationToken cancellationToken)
        {
            var logger = parseResult.SetupLogging();
            var packagesDirectory = parseResult.GetValue(PackagesDirectoryOption)!;
            var outputDirectory = parseResult.GetValue(OutputDirectoryOption);
            var packageIds = parseResult.GetValue(PackageIdsOption);
            ArgumentNullException.ThrowIfNull(packageIds);

            return NuGetPrepare.PrepareAsync(
                packagesDirectory,
                outputDirectory,
                packageIds,
                logger,
                cancellationToken: cancellationToken);
        }
    }
}

