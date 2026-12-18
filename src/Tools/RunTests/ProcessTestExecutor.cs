// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;

namespace RunTests
{
    internal sealed class ProcessTestExecutor
    {
        private readonly CancellationToken _userCancellationToken;

        public ProcessTestExecutor(CancellationToken userCancellationToken)
        {
            _userCancellationToken = userCancellationToken;
        }

        public static string BuildRspFileContents(WorkItemInfo workItem, Options options, string xmlResultsFilePath, string? htmlResultsFilePath, string diagnosticsDirectory)
        {
            var fileContentsBuilder = new StringBuilder();

            // Add each assembly we want to test on a new line.
            var assemblyPaths = workItem.Filters.Keys.Select(assembly => assembly.AssemblyPath);
            foreach (var path in assemblyPaths)
            {
                fileContentsBuilder.AppendLine($"\"{path}\"");
            }

            fileContentsBuilder.AppendLine($@"/Platform:{options.Architecture}");
            if (options.TestResultsFormat == "trx")
            {
                fileContentsBuilder.AppendLine($@"/Logger:trx;LogFileName=""{Path.GetFullPath(xmlResultsFilePath)}""");
            }
            else
            {
                fileContentsBuilder.AppendLine($@"/Logger:xunit;LogFilePath={xmlResultsFilePath}");
            }

            if (htmlResultsFilePath != null)
            {
                fileContentsBuilder.AppendLine($@"/Logger:html;LogFileName={htmlResultsFilePath}");
            }

            // Always use CollectDump and CollectHangDump to ensure we get actionable data on both
            // crashes and hangs, matching the Helix configuration.
            var blameOption = "CollectDump;CollectHangDump";

            // Local runs allow longer VSIX deployment/hive setup.
            // https://github.com/dotnet/roslyn/issues/59851
            var timeout = options.UseHelix ? "15minutes" : "25minutes";
            fileContentsBuilder.AppendLine($"/Blame:{blameOption};TestTimeout={timeout};DumpType=full");

            // Specifies the results directory - this is where dumps from the blame options will get published.
            fileContentsBuilder.AppendLine($"/ResultsDirectory:\"{diagnosticsDirectory}\"");

            // Build the filter string
            var filterStringBuilder = new StringBuilder();
            var filters = workItem.Filters.Values.SelectMany(filter => filter).Where(filter => !string.IsNullOrEmpty(filter.FullyQualifiedName)).ToImmutableArray();

            if (filters.Length > 0 || !string.IsNullOrWhiteSpace(options.TestFilter))
            {
                filterStringBuilder.Append("/TestCaseFilter:\"");
                var any = false;
                foreach (var filter in filters)
                {
                    MaybeAddSeparator();
                    filterStringBuilder.Append($"FullyQualifiedName={filter.FullyQualifiedName}");
                }

                if (options.TestFilter is not null)
                {
                    MaybeAddSeparator();
                    filterStringBuilder.Append(options.TestFilter);
                }

                filterStringBuilder.Append('"');

                void MaybeAddSeparator(char separator = '|')
                {
                    if (any)
                    {
                        filterStringBuilder.Append(separator);
                    }

                    any = true;
                }
            }

            fileContentsBuilder.AppendLine(filterStringBuilder.ToString());
            return fileContentsBuilder.ToString();
        }

        private static string GetVsTestConsolePath(string dotnetPath)
        {
            var dotnetDir = Path.GetDirectoryName(dotnetPath)!;
            var sdkDir = Path.Combine(dotnetDir, "sdk");
            var vsTestConsolePath = Directory.EnumerateFiles(sdkDir, "vstest.console.dll", SearchOption.AllDirectories).Last();
            return vsTestConsolePath;
        }

        /// <summary>
        /// vstest.console.dll launches each test host as an apphost (e.g. testhost.exe / testhost),
        /// which uses hostfxr to locate the shared framework/runtime. hostfxr looks first at
        /// architecture-specific and generic DOTNET_ROOT* environment variables before falling back
        /// to other install-location probing. On CI agents where those variables are not set for the
        /// architecture actually in use (observed on some Linux legs), the test host fails to start
        /// with a "libhostfxr" load failure. We already know exactly which dotnet install we want
        /// (<paramref name="dotnetPath"/>), so set DOTNET_ROOT explicitly and set the current
        /// architecture's DOTNET_ROOT_* variable only when neither test options nor the ambient
        /// environment already specifies it.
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

        public static string GetResultsFilePath(WorkItemInfo workItemInfo, Options options, string? suffix = null)
        {
            suffix ??= options.TestResultsFormat == "trx" ? "trx" : "xml";
            var fileName = $"WorkItem_{workItemInfo.PartitionIndex}_{options.Architecture}_test_results.{suffix}";
            return Path.Combine(options.TestResultsDirectory, fileName);
        }

        private static string GetWorkItemDirectory(WorkItemInfo workItemInfo, Options options)
            => Path.Combine(options.TestResultsDirectory, $"WorkItem_{workItemInfo.PartitionIndex}_{options.Architecture}");

        public async Task<TestResult> RunTestAsync(WorkItemInfo workItemInfo, Options options, CancellationToken cancellationToken)
        {
            ProcessJob? job = null;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var resultsFilePath = GetResultsFilePath(workItemInfo, options);
                var workItemDirectory = GetWorkItemDirectory(workItemInfo, options);
                // Separate each invocation's diagnostics so old dumps cannot be attributed to this run.
                Directory.CreateDirectory(workItemDirectory);
                workItemDirectory = Path.Combine(workItemDirectory, Guid.NewGuid().ToString("N"));
                var htmlResultsFilePath = options.IncludeHtml ? GetResultsFilePath(workItemInfo, options, "html") : null;
                File.Delete(GetSyntheticFailurePath(resultsFilePath));
                var rspFileContents = BuildRspFileContents(workItemInfo, options, resultsFilePath, htmlResultsFilePath, workItemDirectory);
                var rspFilePath = Path.Combine(getRspDirectory(), $"vstest_{workItemInfo.PartitionIndex}.rsp");
                File.WriteAllText(rspFilePath, rspFileContents);

                var vsTestConsolePath = GetVsTestConsolePath(options.DotnetFilePath);

                var commandLineArguments = $"exec \"{vsTestConsolePath}\" @\"{rspFilePath}\"";

                var resultsDir = Path.GetDirectoryName(resultsFilePath);
                var processResultList = new List<ProcessResult>();

                // NOTE: xUnit doesn't always create the log directory
                Directory.CreateDirectory(resultsDir!);

                // Define environment variables for processes started via ProcessRunner.
                var environmentVariables = new Dictionary<string, string>(options.EnvironmentVariables, options.EnvironmentVariables.Comparer);
                AddDotNetRootEnvironmentVariables(environmentVariables, options.DotnetFilePath, options.Architecture, Environment.GetEnvironmentVariable);

                // NOTE: xUnit seems to have an occasional issue creating logs create
                // an empty log just in case, so our runner will still fail.
                File.Create(resultsFilePath).Close();

                var start = DateTime.UtcNow;
                var dotnetProcessInfo = ProcessRunner.CreateProcess(
                    ProcessRunner.CreateProcessStartInfo(
                        options.DotnetFilePath,
                        commandLineArguments,
                        displayWindow: false,
                        captureOutput: true,
                        environmentVariables: environmentVariables),
                    lowPriority: false,
                    onProcessStartHandler: process =>
                    {
                        if (OperatingSystem.IsWindows())
                            job = ProcessJob.TryCreate(process);
                    });
                Logger.Log($"Create xunit process with id {dotnetProcessInfo.Id} for test {workItemInfo.DisplayName}");

                var (xunitProcessResult, timeoutMessage) = await waitForCompletionAsync(resultsFilePath);
                var span = DateTime.UtcNow - start;

                Logger.Log($"Exit xunit process with id {dotnetProcessInfo.Id} for test {workItemInfo.DisplayName} with code {xunitProcessResult.ExitCode}");
                processResultList.Add(xunitProcessResult);

                if (timeoutMessage is null && xunitProcessResult.OutputDrainTimedOut)
                    await handleLeakedProcessesAsync().ConfigureAwait(false);

                if ((timeoutMessage is not null || xunitProcessResult.ExitCode != 0) &&
                    removeEmptyResultsFile(resultsFilePath))
                {
                    resultsFilePath = null;
                    htmlResultsFilePath = null;
                }

                Logger.Log($"Command line {workItemInfo.DisplayName} completed in {span.TotalSeconds} seconds: {options.DotnetFilePath} {commandLineArguments}");
                var standardOutput = string.Join(Environment.NewLine, xunitProcessResult.OutputLines) ?? "";
                var errorOutput = string.Join(Environment.NewLine, xunitProcessResult.ErrorLines) ?? "";

                var exitCode = timeoutMessage is not null ? Program.ExitFailure : xunitProcessResult.ExitCode;
                if (exitCode != 0)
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

                        // The job also finds descendants whose parent has exited, which the process tree cannot.
                        var jobProcesses = getJobProcesses();
                        if (jobProcesses is not null)
                        {
                            foreach (var process in jobProcesses)
                            {
                                if (process.Id == dotnetProcessInfo.Id)
                                    process.Dispose();
                                else
                                    processes.Add(process);
                            }
                        }
                        else
                        {
                            processes.AddRange(await getChildProcessesAsync(dotnetProcessInfo.Process).ConfigureAwait(false));
                        }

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

                        terminateJob();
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

                async Task handleLeakedProcessesAsync()
                {
                    ConsoleUtil.Warning($"{workItemInfo.DisplayName}: the test process exited but its output did not close within {ProcessRunner.DefaultOutputDrainTimeout.TotalSeconds} seconds. A process it started is still running and holding the output pipe open.");
                    var processes = getJobProcesses() ?? new List<Process>();
                    try
                    {
                        if (processes.Count == 0)
                            ConsoleUtil.WriteLine("No processes from this work item were found still running.");

                        foreach (var process in processes)
                            ConsoleUtil.WriteLine($"Leaked process: {describeProcess(process)}");

                        await DumpCollector.CollectAsync(processes, options, workItemDirectory).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        ConsoleUtil.Warning($"Unable to collect leaked process dumps: {ex.Message}");
                    }
                    finally
                    {
                        terminateJob();
                        foreach (var process in processes)
                            process.Dispose();
                    }

                    static string describeProcess(Process process)
                    {
                        try
                        {
                            var commandLine = OperatingSystem.IsWindows() ? ProcessJob.TryGetCommandLine(process) : null;
                            return $"{process.ProcessName} ({process.Id}) started {process.StartTime:O}: {commandLine ?? "<command line unavailable>"}";
                        }
                        catch (Exception ex)
                        {
                            return $"{process.Id}: {ex.Message}";
                        }
                    }
                }

                List<Process>? getJobProcesses()
                {
                    if (job is null || !OperatingSystem.IsWindows())
                        return null;

                    try
                    {
                        return job.GetProcesses();
                    }
                    catch (Exception ex)
                    {
                        ConsoleUtil.Warning($"Unable to enumerate job processes: {ex.Message}");
                        return null;
                    }
                }

                void terminateJob()
                {
                    if (job is not null && OperatingSystem.IsWindows())
                        job.Terminate();
                }

                static bool removeEmptyResultsFile(string resultsFilePath)
                {
                    // A crashed test host may leave an empty result file that must not be published.
                    var resultData = string.Empty;
                    try
                    {
                        resultData = File.ReadAllText(resultsFilePath).Trim();
                    }
                    catch
                    {
                        // Happens if xunit didn't produce a log file
                    }

                    if (resultData.Length != 0)
                        return false;

                    File.Delete(resultsFilePath);
                    return true;
                }

                string getRspDirectory()
                {
                    // There is no artifacts directory on Helix, just use the current directory
                    if (options.UseHelix)
                    {
                        return Directory.GetCurrentDirectory();
                    }

                    var dirPath = Path.Combine(options.ArtifactsDirectory, "tmp", options.Configuration, "vstest-rsp");
                    Directory.CreateDirectory(dirPath);
                    return dirPath;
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
            finally
            {
                job?.Dispose();
            }
        }

        private static string GetSyntheticFailurePath(string resultsFilePath)
            => Path.Combine(Path.GetDirectoryName(resultsFilePath)!,
                Path.GetFileNameWithoutExtension(resultsFilePath) + "_synthetic_failure" + Path.GetExtension(resultsFilePath));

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
        /// Surface host failures in AzDO even when VSTest did not produce a failed test result.
        /// Only inspect the diagnostics directory belonging to this work-item invocation.
        /// </summary>
        private static void CheckForCrashes(string resultsFilePath, string displayName, string testResultsDirectory, string? timeoutMessage)
        {
            var (dumpFiles, sequenceFiles, crashingTest, isHang) = detectDumpFiles();
            if (dumpFiles.Length == 0 && timeoutMessage is null)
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

            // Copy sequence files to the test results directory so they are included in artifacts
            copySequenceFilesToArtifacts(sequenceFiles, testResultsDirectory);

            if (!File.Exists(GetSyntheticFailurePath(resultsFilePath)))
                writeSyntheticFailure(resultsFilePath, dumpFiles, crashingTest, isHang);

            (string[] DumpFiles, string[] SequenceFiles, string? CrashingTest, bool IsHang) detectDumpFiles()
            {
                if (!Directory.Exists(testResultsDirectory))
                {
                    return ([], [], null, false);
                }

                var dumpFiles = Directory.GetFiles(testResultsDirectory, "*.dmp", SearchOption.AllDirectories);
                if (dumpFiles.Length == 0)
                {
                    return ([], [], null, false);
                }

                var isHang = dumpFiles.Any(f => Path.GetFileName(f).Contains("hangdump", StringComparison.OrdinalIgnoreCase));
                string? crashingTest = null;
                var allSequenceFiles = new List<string>();

                var dumpDirectories = dumpFiles.Select(Path.GetDirectoryName).Distinct();
                foreach (var dir in dumpDirectories)
                {
                    if (dir == null) continue;
                    var sequenceFiles = Directory.GetFiles(dir, "Sequence_*.xml", SearchOption.TopDirectoryOnly);
                    allSequenceFiles.AddRange(sequenceFiles);
                    if (sequenceFiles.Length > 0 && crashingTest == null)
                    {
                        crashingTest = getLastTestFromSequenceFile(sequenceFiles[0]);
                    }
                }

                return (dumpFiles, allSequenceFiles.ToArray(), crashingTest, isHang);
            }

            static string? getLastTestFromSequenceFile(string sequenceFilePath)
            {
                try
                {
                    var doc = XDocument.Load(sequenceFilePath);
                    var tests = doc.Descendants("Test");
                    var incomplete = tests.Where(t => t.Attribute("Completed")?.Value == "False");
                    var target = incomplete.FirstOrDefault() ?? tests.LastOrDefault();
                    return target?.Attribute("Name")?.Value;
                }
                catch
                {
                    return null;
                }
            }

            static void copySequenceFilesToArtifacts(string[] sequenceFiles, string testResultsDirectory)
            {
                foreach (var sequenceFile in sequenceFiles)
                {
                    try
                    {
                        var destPath = Path.Combine(testResultsDirectory, Path.GetFileName(sequenceFile));
                        if (!string.Equals(Path.GetFullPath(sequenceFile), Path.GetFullPath(destPath), StringComparison.OrdinalIgnoreCase))
                        {
                            File.Copy(sequenceFile, destPath, overwrite: true);
                        }

                        Logger.Log($"Copied sequence file to artifacts: {destPath}");
                    }
                    catch (Exception ex)
                    {
                        Logger.Log($"Warning: Failed to copy sequence file {sequenceFile}: {ex.Message}");
                    }
                }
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
