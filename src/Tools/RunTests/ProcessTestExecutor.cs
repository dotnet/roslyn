// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Security;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;

namespace TestRunner.RunTests
{
    internal sealed class ProcessTestExecutor
    {
        // Work items of the same assembly share one 32-bit copy per run.
        private static readonly ConcurrentDictionary<string, Lazy<string>> s_x86Executables = new(StringComparer.OrdinalIgnoreCase);

        private readonly CancellationToken _userCancellationToken;

        public ProcessTestExecutor(CancellationToken userCancellationToken)
        {
            _userCancellationToken = userCancellationToken;
        }

        /// <summary>
        /// Point apphosts launched by tests at the selected runtime, preserving any explicit
        /// architecture-specific DOTNET_ROOT setting.
        /// </summary>
        internal static void AddDotNetRootEnvironmentVariables(
            Dictionary<string, string> environmentVariables,
            string dotnetPath,
            string architecture,
            Func<string, string?> getEnvironmentVariable)
        {
            var dotnetDir = Path.GetDirectoryName(dotnetPath)!;
            environmentVariables["DOTNET_ROOT"] = dotnetDir;

            var archSuffix = architecture.ToLowerInvariant() switch
            {
                "x86" => "X86",
                "x64" => "X64",
                "arm64" => "ARM64",
                _ => null,
            };

            if (archSuffix is not null)
            {
                var variableName = $"DOTNET_ROOT_{archSuffix}";
                if (!environmentVariables.ContainsKey(variableName) && string.IsNullOrEmpty(getEnvironmentVariable(variableName)))
                {
                    environmentVariables[variableName] = dotnetDir;
                }
            }
        }

        private static Architecture? GetRequestedArchitecture(string architecture)
            => architecture.ToLowerInvariant() switch
            {
                "x64" => Architecture.X64,
                "arm64" => Architecture.Arm64,
                _ => null,
            };

        public static string GetResultsFilePath(WorkItemInfo workItemInfo, RunTestOptions options, string? suffix = null)
        {
            suffix ??= options.TestResultsFormat == "trx" ? "trx" : "xml";
            var fileName = $"WorkItem_{workItemInfo.PartitionIndex}_{options.Architecture}_test_results.{suffix}";
            return Path.Combine(options.TestResultsDirectory, fileName);
        }

        private static string GetWorkItemDirectory(WorkItemInfo workItemInfo, RunTestOptions options)
            => Path.Combine(options.TestResultsDirectory, $"WorkItem_{workItemInfo.PartitionIndex}_{options.Architecture}");

        public async Task<TestResult> RunTestAsync(WorkItemInfo workItemInfo, RunTestOptions options, CancellationToken cancellationToken)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var resultsFilePath = GetResultsFilePath(workItemInfo, options);
                var workItemDirectory = GetWorkItemDirectory(workItemInfo, options);
                // Separate each invocation's diagnostics so old dumps cannot be attributed to this run.
                workItemDirectory = Path.Combine(workItemDirectory, Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(workItemDirectory);
                var htmlResultsFilePath = options.IncludeHtml ? GetResultsFilePath(workItemInfo, options, "html") : null;
                File.Delete(GetSyntheticFailurePath(resultsFilePath));
                File.Delete(resultsFilePath);
                if (htmlResultsFilePath is not null)
                    File.Delete(htmlResultsFilePath);

                var assembly = workItemInfo.Assembly;
                var isDesktop = Path.GetExtension(assembly.AssemblyPath) == ".exe";
                var processResultList = new List<ProcessResult>();

                var environmentVariables = new Dictionary<string, string>(options.EnvironmentVariables, options.EnvironmentVariables.Comparer);
                var dotnetPath = options.DotnetFilePath;
                if (!isDesktop && OperatingSystem.IsWindows() && string.Equals(options.Architecture, "x86", StringComparison.OrdinalIgnoreCase))
                {
                    var x86Root = environmentVariables.GetValueOrDefault("DOTNET_ROOT_X86") ?? Environment.GetEnvironmentVariable("DOTNET_ROOT_X86");
                    if (!string.IsNullOrEmpty(x86Root))
                        dotnetPath = Path.Combine(x86Root, "dotnet.exe");
                    else if (RuntimeInformation.ProcessArchitecture != Architecture.X86)
                        dotnetPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "dotnet", "dotnet.exe");
                }
                else if (!isDesktop && GetRequestedArchitecture(options.Architecture) is { } requestedArchitecture && requestedArchitecture != RuntimeInformation.ProcessArchitecture)
                {
                    // The test host runs with the architecture of the dotnet that launches it.
                    var variableName = $"DOTNET_ROOT_{options.Architecture.ToUpperInvariant()}";
                    var root = environmentVariables.GetValueOrDefault(variableName) ?? Environment.GetEnvironmentVariable(variableName);
                    if (string.IsNullOrEmpty(root))
                        throw new InvalidOperationException($"Cannot run {options.Architecture} tests from a {RuntimeInformation.ProcessArchitecture} process without setting {variableName} to a {options.Architecture} .NET installation.");

                    dotnetPath = Path.Combine(root, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
                }

                AddDotNetRootEnvironmentVariables(environmentVariables, dotnetPath, options.Architecture, Environment.GetEnvironmentVariable);
                var executablePath = assembly.AssemblyPath;
                if (isDesktop && string.Equals(options.Architecture, "x86", StringComparison.OrdinalIgnoreCase) && Environment.Is64BitOperatingSystem)
                {
                    executablePath = s_x86Executables.GetOrAdd(
                        Path.GetFullPath(executablePath),
                        static path => new Lazy<string>(() => CreateX86Executable(path))).Value;
                }

                var startInfo = ProcessRunner.CreateProcessStartInfo(
                    isDesktop ? executablePath : dotnetPath,
                    arguments: "",
                    displayWindow: false,
                    captureOutput: true,
                    environmentVariables: environmentVariables);
                if (!isDesktop)
                    startInfo.ArgumentList.Add(assembly.AssemblyPath);

                // Allow a longer idle period for local VSIX deployment and hive setup.
                foreach (var argument in MtpTestArguments.Create(
                    Path.GetFullPath(workItemDirectory), Path.GetFileName(resultsFilePath), Path.GetFileName(htmlResultsFilePath),
                    hangTimeoutMinutes: 25, collectCrashDumps: !isDesktop))
                {
                    startInfo.ArgumentList.Add(argument);
                }

                if (!string.IsNullOrWhiteSpace(options.TestFilter))
                {
                    startInfo.ArgumentList.Add("--filter-query");
                    startInfo.ArgumentList.Add(options.TestFilter);
                }

                var commandLineArguments = string.Join(" ", startInfo.ArgumentList);

                var start = DateTime.UtcNow;
                var dotnetProcessInfo = ProcessRunner.CreateProcess(
                    startInfo,
                    lowPriority: false);
                Logger.Log($"Create xunit process with id {dotnetProcessInfo.Id} for test {workItemInfo.DisplayName}");

                var (xunitProcessResult, timeoutMessage) = await waitForCompletionAsync(resultsFilePath);
                var span = DateTime.UtcNow - start;

                Logger.Log($"Exit xunit process with id {dotnetProcessInfo.Id} for test {workItemInfo.DisplayName} with code {xunitProcessResult.ExitCode}");
                processResultList.Add(xunitProcessResult);

                resultsFilePath = moveReport(resultsFilePath);
                htmlResultsFilePath = moveReport(htmlResultsFilePath);

                Logger.Log($"Command line {workItemInfo.DisplayName} completed in {span.TotalSeconds} seconds: {startInfo.FileName} {commandLineArguments}");
                var standardOutput = string.Join(Environment.NewLine, xunitProcessResult.OutputLines) ?? "";
                var errorOutput = string.Join(Environment.NewLine, xunitProcessResult.ErrorLines) ?? "";

                var exitCode = timeoutMessage is not null ? Program.ExitFailure : xunitProcessResult.ExitCode;
                if (exitCode == 0 && resultsFilePath is null)
                {
                    errorOutput += $"{Environment.NewLine}The test application did not produce its result report.";
                    exitCode = Program.ExitFailure;
                }

                // A query may legitimately match only some modules. TestRunner checks that
                // at least one module matched before treating the overall run as successful.
                if (exitCode != 0 && !(exitCode == MtpTestArguments.ZeroTestsExitCode && !string.IsNullOrWhiteSpace(options.TestFilter)))
                {
                    var syntheticPath = GetSyntheticFailurePath(GetResultsFilePath(workItemInfo, options));
                    if (!_userCancellationToken.IsCancellationRequested)
                    {
                        CheckForCrashes(GetResultsFilePath(workItemInfo, options), workItemInfo.DisplayName,
                            workItemDirectory, timeoutMessage);
                    }

                    if (!File.Exists(syntheticPath) && !ContainsFailedTest(resultsFilePath))
                    {
                        writeSyntheticFailure(GetResultsFilePath(workItemInfo, options), workItemInfo.DisplayName,
                            $"Test runner exited with code {exitCode} without a failed test result.{Environment.NewLine}{errorOutput}");
                    }

                    resultsFilePath ??= syntheticPath;
                }

                var testResultInfo = new TestResultInfo(
                    exitCode: exitCode,
                    resultsFilePath: resultsFilePath,
                    htmlResultsFilePath: htmlResultsFilePath,
                    elapsed: span,
                    standardOutput: standardOutput,
                    errorOutput: errorOutput);

                return new TestResult(
                    workItemInfo,
                    testResultInfo,
                    commandLineArguments,
                    processResults: ImmutableArray.CreateRange(processResultList));

                async Task<(ProcessResult Result, string? TimeoutMessage)> waitForCompletionAsync(string resultsFilePath)
                {
                    try
                    {
                        return (await dotnetProcessInfo.Result.WaitAsync(cancellationToken), null);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        var timeoutMessage = _userCancellationToken.IsCancellationRequested
                            ? $"Run cancelled by user while running {workItemInfo.DisplayName}."
                            : $"Global deadline exceeded while running {workItemInfo.DisplayName}.";
                        ConsoleUtil.Error(timeoutMessage);
                        await handleCancellationAsync(resultsFilePath, timeoutMessage).ConfigureAwait(false);
                        return (await dotnetProcessInfo.Result, timeoutMessage);
                    }
                }

                async Task handleCancellationAsync(string resultsFilePath, string timeoutMessage)
                {
                    var processes = new List<Process> { dotnetProcessInfo.Process };
                    try
                    {
                        writeSyntheticFailure(resultsFilePath, workItemInfo.DisplayName, timeoutMessage);
                        if (_userCancellationToken.IsCancellationRequested)
                            return;

                        processes.AddRange(await getChildProcessesAsync(dotnetProcessInfo.Process).ConfigureAwait(false));
                        await DumpCollector.CollectAsync(processes, options, workItemDirectory).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        ConsoleUtil.Warning($"Unable to collect timeout dumps: {ex.Message}");
                    }
                    finally
                    {
                        foreach (var process in processes)
                        {
                            ProcessUtil.KillTree(process);
                            if (process != dotnetProcessInfo.Process)
                                process.Dispose();
                        }
                    }

                    static async Task<List<Process>> getChildProcessesAsync(Process root)
                    {
                        try
                        {
                            ConsoleUtil.Write($"Getting child process tree for process {root.ProcessName} ({root.Id}) ... ");
                            var children = await ProcessUtil.GetChildProcessesAsync(root).ConfigureAwait(false);
                            ConsoleUtil.WriteLine("completed");
                            return children;
                        }
                        catch (Exception ex)
                        {
                            ConsoleUtil.WriteLine("failed");
                            // The root process is already known and can still be dumped even if
                            // descendant discovery fails.
                            ConsoleUtil.Warning($"Unable to enumerate descendant processes: {ex.Message}");
                            return new List<Process>();
                        }
                    }
                }

                string? moveReport(string? destination)
                {
                    if (destination is null)
                        return null;

                    var source = new FileInfo(Path.Combine(workItemDirectory, Path.GetFileName(destination)));
                    if (!source.Exists || source.Length == 0)
                        return null;

                    source.MoveTo(destination);
                    return destination;
                }

                static void writeSyntheticFailure(string resultsFilePath, string displayName, string message)
                {
                    if (Path.GetExtension(resultsFilePath) == ".trx")
                    {
                        WriteTrxFailure(GetSyntheticFailurePath(resultsFilePath), displayName, displayName, "WorkItemFailure", message, stackTrace: null);
                        return;
                    }

                    var escapedDisplayName = SecurityElement.Escape(displayName);
                    var xml = $"""
                        <?xml version="1.0" encoding="utf-8"?>
                        <assemblies>
                          <assembly name="{escapedDisplayName}" total="1" passed="0" failed="1" skipped="0">
                            <collection name="RunTests" total="1" passed="0" failed="1" skipped="0">
                              <test name="{escapedDisplayName}" type="RunTests.WorkItem" method="Execute" time="0" result="Fail">
                                <failure exception-type="WorkItemFailure">
                                  <message>{SecurityElement.Escape(message)}</message>
                                </failure>
                              </test>
                            </collection>
                          </assembly>
                        </assemblies>
                        """;
                    File.WriteAllText(GetSyntheticFailurePath(resultsFilePath), xml);
                }
            }
            catch (Exception ex)
            {
                throw new Exception($"Unable to run {workItemInfo.DisplayName} with {options.DotnetFilePath}. {ex}");
            }
        }

        private static string GetSyntheticFailurePath(string resultsFilePath)
            => Path.Combine(Path.GetDirectoryName(resultsFilePath)!,
                Path.GetFileNameWithoutExtension(resultsFilePath) + "_synthetic_failure" + Path.GetExtension(resultsFilePath));

        /// <summary>
        /// Returns the display names of tests that started but did not end, according to the
        /// "STARTED/ENDED &lt;tab&gt; timestamp &lt;tab&gt; uid &lt;tab&gt; name-or-state" journal written by
        /// Microsoft.Testing.Extensions.CrashDump.
        /// </summary>
        internal static string? GetRunningTestsFromSequenceLog(IEnumerable<string> lines)
        {
            var running = new Dictionary<string, string>(StringComparer.Ordinal);
            var order = new List<string>();
            foreach (var line in lines)
            {
                var parts = line.Split('\t', 4);
                if (parts.Length < 3)
                    continue;

                switch (parts[0])
                {
                    case "STARTED":
                        running[parts[2]] = parts.Length > 3 ? parts[3] : parts[2];
                        order.Add(parts[2]);
                        break;
                    case "ENDED":
                        running.Remove(parts[2]);
                        break;
                }
            }

            var names = order.Distinct().Where(running.ContainsKey).Select(uid => running[uid]).ToList();
            return names.Count == 0 ? null : string.Join(", ", names);
        }

        /// <summary>
        /// .NET Framework test executables are AnyCPU, so create a copy that requires a 32-bit process
        /// (the equivalent of "CorFlags /32BIT+") to run x86 tests on a 64-bit OS. xUnit derives the
        /// assembly name used by query filters from the executable's file name, so the copy keeps that
        /// name in an <c>x86</c> subdirectory whose other files mirror the original output directory.
        /// </summary>
        internal static string CreateX86Executable(string executablePath)
        {
            var sourceDirectory = Path.GetDirectoryName(executablePath)!;
            var x86Directory = Path.Combine(sourceDirectory, "x86");
            var x86Path = Path.Combine(x86Directory, Path.GetFileName(executablePath));
            MirrorDirectory(sourceDirectory, x86Directory, excludedFileNames: [Path.GetFileName(executablePath), Path.GetFileName(executablePath) + ".config"]);

            // The config can change without the executable being rebuilt, so keep it in sync even when reusing the copy.
            var configPath = executablePath + ".config";
            var x86ConfigPath = x86Path + ".config";
            if (File.Exists(configPath))
            {
                if (!File.Exists(x86ConfigPath) || File.GetLastWriteTimeUtc(x86ConfigPath) != File.GetLastWriteTimeUtc(configPath))
                    File.Copy(configPath, x86ConfigPath, overwrite: true);
            }
            else
            {
                File.Delete(x86ConfigPath);
            }

            // File.Copy preserves the source timestamp and patching makes the copy newer, so a newer copy is
            // already patched. Reusing it avoids overwriting an executable another RunTests process is running.
            if (File.Exists(x86Path) && File.GetLastWriteTimeUtc(x86Path) > File.GetLastWriteTimeUtc(executablePath))
                return x86Path;

            File.Copy(executablePath, x86Path, overwrite: true);

            int flagsOffset;
            using (var stream = File.OpenRead(x86Path))
            using (var peReader = new PEReader(stream))
            {
                var headers = peReader.PEHeaders;
                if (headers.CorHeader is null || headers.PEHeader?.Magic != PEMagic.PE32)
                    throw new InvalidOperationException($"'{executablePath}' is not an AnyCPU managed executable.");

                // Flags follow cb (4), runtime version (2 + 2) and the metadata directory (8).
                flagsOffset = headers.CorHeaderStartOffset + 16;
            }

            using var file = File.Open(x86Path, FileMode.Open, FileAccess.ReadWrite);
            var buffer = new byte[sizeof(int)];
            file.Position = flagsOffset;
            file.ReadExactly(buffer);
            var flags = (CorFlags)BinaryPrimitives.ReadInt32LittleEndian(buffer) | CorFlags.Requires32Bit;
            BinaryPrimitives.WriteInt32LittleEndian(buffer, (int)flags);
            file.Position = flagsOffset;
            file.Write(buffer);
            return x86Path;
        }

        /// <summary>
        /// Hard link (or copy) the files of <paramref name="sourceDirectory"/> into <paramref name="destinationDirectory"/>,
        /// replacing destination files that no longer match their source.
        /// </summary>
        private static void MirrorDirectory(string sourceDirectory, string destinationDirectory, string[] excludedFileNames)
        {
            Directory.CreateDirectory(destinationDirectory);
            foreach (var sourcePath in Directory.EnumerateFiles(sourceDirectory))
            {
                var fileName = Path.GetFileName(sourcePath);
                if (excludedFileNames.Contains(fileName, StringComparer.OrdinalIgnoreCase))
                    continue;

                var destinationPath = Path.Combine(destinationDirectory, fileName);
                var source = new FileInfo(sourcePath);
                var destination = new FileInfo(destinationPath);
                if (destination.Exists && destination.Length == source.Length && destination.LastWriteTimeUtc == source.LastWriteTimeUtc)
                    continue;

                try
                {
                    File.Delete(destinationPath);
                    if (!OperatingSystem.IsWindows() || !CreateHardLink(destinationPath, sourcePath, IntPtr.Zero))
                        File.Copy(sourcePath, destinationPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && File.Exists(destinationPath))
                {
                    // Another RunTests process is using the existing file; keep it.
                }
            }

            foreach (var sourceSubdirectory in Directory.EnumerateDirectories(sourceDirectory))
            {
                if (string.Equals(Path.GetFullPath(sourceSubdirectory), Path.GetFullPath(destinationDirectory), StringComparison.OrdinalIgnoreCase))
                    continue;

                MirrorDirectory(sourceSubdirectory, Path.Combine(destinationDirectory, Path.GetFileName(sourceSubdirectory)), excludedFileNames: []);
            }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CreateHardLink(string fileName, string existingFileName, IntPtr securityAttributes);

        private static bool ContainsFailedTest(string? resultsFilePath)
        {
            if (resultsFilePath is null)
                return false;

            try
            {
                using var reader = XmlReader.Create(resultsFilePath, new XmlReaderSettings { XmlResolver = null });
                while (reader.Read())
                {
                    if (reader.NodeType != XmlNodeType.Element)
                        continue;

                    if (Path.GetExtension(resultsFilePath) == ".trx" &&
                        reader.LocalName == "UnitTestResult" &&
                        reader.GetAttribute("outcome") == "Failed")
                    {
                        return true;
                    }

                    if (reader.Name == "test" &&
                        reader.GetAttribute("result") == "Fail")
                    {
                        return true;
                    }
                }
            }
            catch (Exception ex)
            {
                ConsoleUtil.Warning($"Unable to check test results '{resultsFilePath}' for failures: {ex.Message}");
            }

            return false;
        }

        private static void WriteTrxFailure(
            string resultsFilePath,
            string displayName,
            string testName,
            string failureType,
            string message,
            string? stackTrace)
        {
            var escapedDisplayName = SecurityElement.Escape(displayName);
            var escapedTestName = SecurityElement.Escape(testName);
            var escapedFailureType = SecurityElement.Escape(failureType);
            var escapedMessage = SecurityElement.Escape(message);
            var escapedStackTrace = SecurityElement.Escape(stackTrace);
            var testRunId = Guid.NewGuid();
            var testId = Guid.NewGuid();
            var executionId = Guid.NewGuid();
            var testSettingsId = Guid.NewGuid();
            var timestamp = DateTime.UtcNow.ToString("o");
            var xml = $"""
                    <?xml version="1.0" encoding="utf-8"?>
                    <TestRun id="{testRunId}" name="{escapedDisplayName}" runUser="{SecurityElement.Escape(Environment.UserName)}" xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
                      <Times creation="{timestamp}" queuing="{timestamp}" start="{timestamp}" finish="{timestamp}" />
                      <TestSettings name="default" id="{testSettingsId}" />
                      <Results>
                        <UnitTestResult executionId="{executionId}" testId="{testId}" testName="{escapedTestName}" computerName="{SecurityElement.Escape(Environment.MachineName)}" duration="00:00:00" startTime="{timestamp}" endTime="{timestamp}" testType="13cdc9d9-ddb5-4fa4-a97d-d965ccfc6d4b" outcome="Failed">
                          <Output>
                            <ErrorInfo>
                              <Message>{escapedMessage}</Message>
                              <StackTrace>{escapedStackTrace}</StackTrace>
                            </ErrorInfo>
                          </Output>
                        </UnitTestResult>
                      </Results>
                      <TestDefinitions>
                        <UnitTest name="{escapedTestName}" storage="RunTests" id="{testId}">
                          <Execution id="{executionId}" />
                          <TestMethod codeBase="RunTests" adapterTypeName="executor://xunit/VsTestRunner2/netcoreapp" className="RunTests.{escapedFailureType}" name="{escapedTestName}" />
                        </UnitTest>
                      </TestDefinitions>
                      <ResultSummary outcome="Failed">
                        <Counters total="1" executed="1" passed="0" failed="1" error="0" timeout="0" aborted="0" inconclusive="0" passedButRunAborted="0" notRunnable="0" notExecuted="0" disconnected="0" warning="0" completed="1" inProgress="0" pending="0" />
                      </ResultSummary>
                    </TestRun>
                    """;
            File.WriteAllText(resultsFilePath, xml);
        }

        /// <summary>
        /// Surface host failures in AzDO even when the test application did not produce a failed test result.
        /// Only inspect the diagnostics directory belonging to this work-item invocation.
        /// </summary>
        private static void CheckForCrashes(string resultsFilePath, string displayName, string testResultsDirectory, string? timeoutMessage)
        {
            var (dumpFiles, crashingTest, isHang) = detectDumpFiles();
            // A crash journal with unfinished tests identifies a host crash even when no dump could be written.
            if (dumpFiles.Length == 0 && crashingTest is null && timeoutMessage is null)
            {
                return;
            }

            isHang |= timeoutMessage is not null;
            Logger.Log($"Detected dump files for {displayName}: {string.Join(", ", dumpFiles)}");

            // Emit as AzDO timeline errors so they display prominently in the build results
            var failureType = isHang ? "timeout" : "crash";
            if (crashingTest is string test)
            {
                ConsoleUtil.Error($"Test host {failureType} detected for {displayName}. Test running at time of {failureType}: {test}");
            }
            else
            {
                ConsoleUtil.Error($"Test host {failureType} detected for {displayName}");
            }

            foreach (var dump in dumpFiles)
            {
                ConsoleUtil.WriteLine(ConsoleColor.Red, $"  Dump: {dump}");
            }

            if (!File.Exists(GetSyntheticFailurePath(resultsFilePath)))
                writeSyntheticFailure(resultsFilePath, dumpFiles, crashingTest, isHang);

            (string[] DumpFiles, string? CrashingTest, bool IsHang) detectDumpFiles()
            {
                if (!Directory.Exists(testResultsDirectory))
                {
                    return ([], null, false);
                }

                var dumpFiles = Directory.GetFiles(testResultsDirectory, "*.dmp", SearchOption.AllDirectories);

                // MTP names hang dumps "<process>_<pid>_hang.dmp"; DumpCollector uses "-hangdump.dmp" for global deadlines.
                var isHang = dumpFiles.Any(f =>
                {
                    var name = Path.GetFileName(f);
                    return name.EndsWith("_hang.dmp", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("hangdump", StringComparison.OrdinalIgnoreCase);
                });
                string? crashingTest = null;
                foreach (var sequenceFile in Directory.GetFiles(testResultsDirectory, "*.sequence.log", SearchOption.AllDirectories))
                {
                    try
                    {
                        crashingTest = GetRunningTestsFromSequenceLog(File.ReadLines(sequenceFile));
                    }
                    catch (Exception ex)
                    {
                        Logger.Log($"Warning: Failed to read sequence file {sequenceFile}: {ex.Message}");
                    }

                    if (crashingTest is not null)
                        break;
                }

                return (dumpFiles, crashingTest, isHang);
            }

            void writeSyntheticFailure(string resultsFilePath, string[] dumpFiles, string? crashingTest, bool isHang)
            {
                try
                {
                    var failureType = isHang ? "HANG" : "CRASH";
                    var testName = crashingTest ?? "Unknown";
                    var dumpFileNames = string.Join(", ", dumpFiles.Select(Path.GetFileName));
                    var dumpFilePaths = string.Join("\n", dumpFiles);

                    if (Path.GetExtension(resultsFilePath) == ".trx")
                    {
                        WriteTrxFailure(GetSyntheticFailurePath(resultsFilePath), displayName, $"[{failureType}] {testName}",
                            $"TestHost{failureType}Exception",
                            $"{timeoutMessage} Test host {failureType.ToLower()} detected. Test running at time of {failureType.ToLower()}: {testName}. Dump files: {dumpFileNames}",
                            $"Dump files collected:{Environment.NewLine}{dumpFilePaths}");
                        return;
                    }

                    var escapedWorkItemName = SecurityElement.Escape(displayName);
                    var escapedTestName = SecurityElement.Escape(testName);
                    var escapedDumpFileNames = SecurityElement.Escape(dumpFileNames);
                    var escapedDumpFilePaths = SecurityElement.Escape(dumpFilePaths);

                    var syntheticPath = GetSyntheticFailurePath(resultsFilePath);

                    var xml = $"""
                        <?xml version="1.0" encoding="utf-8"?>
                        <assemblies>
                          <assembly name="{escapedWorkItemName}" total="1" passed="0" failed="1" skipped="0">
                            <collection name="Crash/Hang Detection" total="1" passed="0" failed="1" skipped="0">
                              <test name="[{failureType}] {escapedTestName}" type="RunTests.{failureType}Detection" method="{escapedTestName}" time="0" result="Fail">
                                <failure exception-type="TestHost{failureType}Exception">
                                  <message>{SecurityElement.Escape(timeoutMessage)} Test host {failureType.ToLower()} detected. Test running at time of {failureType.ToLower()}: {escapedTestName}. Dump files: {escapedDumpFileNames}</message>
                                  <stack-trace>Dump files collected:
                        {escapedDumpFilePaths}</stack-trace>
                                </failure>
                              </test>
                            </collection>
                          </assembly>
                        </assemblies>
                        """;

                    File.WriteAllText(syntheticPath, xml);
                }
                catch (Exception ex)
                {
                    Logger.Log($"Warning: Failed to write synthetic test failure: {ex.Message}");
                }
            }
        }
    }
}
