// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text;
using Microsoft.Build.Framework;
using Microsoft.Build.Logging;

internal static class ProducerCommands
{
    public static void Capture(string binlog, string artifactRoot, string output)
    {
        var commands = new List<Command>();
        var replay = new BinaryLogReplayEventSource { AllowForwardCompatibility = true };
        replay.AnyEventRaised += (_, value) =>
        {
            if (value is not TaskCommandLineEventArgs command)
            {
                return;
            }
            bool sdk = command.TaskName is "VsixUtil" || command.TaskName.EndsWith(".VsixUtil", StringComparison.Ordinal);
            bool swix = command.TaskName is "SimplifiedWixCompilerToolTask";
            if (!sdk && !swix)
            {
                return;
            }
            string[] arguments = Split(command.CommandLine);
            if (sdk && arguments.Length > 1 && arguments[1] != "package")
            {
                return;
            }
            if (arguments.Length < 2
                || Path.GetFileName(arguments[0]) != (sdk ? "VsixUtil.exe" : "swc.exe"))
            {
                throw new InvalidDataException("Unexpected producer command-line shape.");
            }
            commands.Add(new Command(sdk ? "Vssdk" : "Swix", arguments[0], arguments[1..]));
        };
        // Agent images can ship a newer MSBuild than this reader. Only task command-line events are needed,
        // so skip record kinds this reader does not know.
        using var reader = BinaryLogReplayEventSource.OpenBuildEventsReader(
            BinaryLogReplayEventSource.OpenReader(binlog), closeInput: true, allowForwardCompatibility: true);
        int skipped = 0;
        replay.RecoverableReadError += _ => skipped++;
        replay.Replay(reader, CancellationToken.None);
        if (skipped != 0)
        {
            Console.WriteLine($"Skipped {skipped} binlog record(s) unknown to this MSBuild reader.");
        }
        if (commands.Count == 0)
        {
            throw new InvalidDataException("The build log did not contain a qualified producer command.");
        }
        ArtifactInventory.Write(output, new { artifactRoot = Path.GetFullPath(artifactRoot), commands });
        Console.WriteLine($"PRODUCER_COMMANDS sdk={commands.Count(command => command.Kind == "Vssdk")} swix={commands.Count(command => command.Kind == "Swix")}");
    }

    internal static string[] Split(string command)
    {
        var arguments = new List<string>();
        int index = 0;
        while (index < command.Length)
        {
            while (index < command.Length && char.IsWhiteSpace(command[index]))
            {
                index++;
            }
            if (index == command.Length)
            {
                break;
            }
            var token = new StringBuilder();
            bool quoted = false;
            while (index < command.Length)
            {
                int slashes = 0;
                while (index < command.Length && command[index] == '\\')
                {
                    index++;
                    slashes++;
                }
                if (index < command.Length && command[index] == '"')
                {
                    token.Append('\\', slashes / 2);
                    index++;
                    if (slashes % 2 != 0)
                    {
                        token.Append('"');
                    }
                    else if (quoted && index < command.Length && command[index] == '"')
                    {
                        token.Append('"');
                        index++;
                    }
                    else
                    {
                        quoted = !quoted;
                    }
                    continue;
                }
                token.Append('\\', slashes);
                if (index == command.Length || (!quoted && char.IsWhiteSpace(command[index])))
                {
                    break;
                }
                token.Append(command[index++]);
            }
            if (quoted)
            {
                throw new InvalidDataException("Unterminated quote in a producer command.");
            }
            arguments.Add(token.ToString());
        }
        return arguments.ToArray();
    }

    internal sealed record Command(string Kind, string Tool, string[] Arguments);
    internal sealed record Specification(string ArtifactRoot, Command[] Commands);
}
