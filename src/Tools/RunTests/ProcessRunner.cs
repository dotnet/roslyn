// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace RunTests
{
    public readonly struct ProcessResult
    {
        public Process Process { get; }
        public int ExitCode { get; }
        public ReadOnlyCollection<string> OutputLines { get; }
        public ReadOnlyCollection<string> ErrorLines { get; }

        /// <summary>
        /// True when the process exited but its redirected output did not reach end of stream within
        /// the output drain timeout. This happens when a process that inherited the output pipe outlives
        /// the process that was started. The output lines are then incomplete.
        /// </summary>
        public bool OutputDrainTimedOut { get; }

        public ProcessResult(Process process, int exitCode, ReadOnlyCollection<string> outputLines, ReadOnlyCollection<string> errorLines, bool outputDrainTimedOut = false)
        {
            Process = process;
            ExitCode = exitCode;
            OutputLines = outputLines;
            ErrorLines = errorLines;
            OutputDrainTimedOut = outputDrainTimedOut;
        }
    }

    public readonly struct ProcessInfo
    {
        public Process Process { get; }
        public ProcessStartInfo StartInfo { get; }
        public Task<ProcessResult> Result { get; }

        public int Id => Process.Id;

        public ProcessInfo(Process process, ProcessStartInfo startInfo, Task<ProcessResult> result)
        {
            Process = process;
            StartInfo = startInfo;
            Result = result;
        }
    }

    public static class ProcessRunner
    {
        /// <summary>
        /// How long to wait for redirected output to reach end of stream after the process exits.
        /// </summary>
        internal static readonly TimeSpan DefaultOutputDrainTimeout = TimeSpan.FromMinutes(1);

        public static void OpenFile(string file)
        {
            if (File.Exists(file))
            {
                Process.Start(file);
            }
        }

        public static ProcessInfo CreateProcess(
            string executable,
            string arguments,
            bool lowPriority = false,
            string? workingDirectory = null,
            bool captureOutput = false,
            bool displayWindow = true,
            Dictionary<string, string>? environmentVariables = null,
            Action<Process>? onProcessStartHandler = null,
            Action<DataReceivedEventArgs>? onOutputDataReceived = null)
            => CreateProcess(
                CreateProcessStartInfo(executable, arguments, workingDirectory, captureOutput, displayWindow, environmentVariables),
                lowPriority: lowPriority,
                onProcessStartHandler: onProcessStartHandler,
                onOutputDataReceived: onOutputDataReceived);

        public static ProcessInfo CreateProcess(
            ProcessStartInfo processStartInfo,
            bool lowPriority = false,
            Action<Process>? onProcessStartHandler = null,
            Action<DataReceivedEventArgs>? onOutputDataReceived = null,
            TimeSpan? outputDrainTimeout = null)
        {
            var errorLines = new List<string>();
            var outputLines = new List<string>();
            var process = new Process();
            process.StartInfo = processStartInfo;

            // Process.WaitForExitAsync also waits for redirected output to reach end of stream. Any process that
            // inherited the output pipe keeps it open, so observe the exit separately and bound the output drain.
            var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            process.EnableRaisingEvents = true;
            process.Exited += (s, e) => exited.TrySetResult();

            process.OutputDataReceived += (s, e) =>
            {
                if (e.Data != null)
                {
                    onOutputDataReceived?.Invoke(e);
                    lock (outputLines)
                    {
                        outputLines.Add(e.Data);
                    }
                }
            };

            process.ErrorDataReceived += (s, e) =>
            {
                if (e.Data != null)
                {
                    lock (errorLines)
                    {
                        errorLines.Add(e.Data);
                    }
                }
            };

            process.Start();
            onProcessStartHandler?.Invoke(process);

            if (lowPriority)
            {
                process.PriorityClass = ProcessPriorityClass.BelowNormal;
            }

            if (processStartInfo.RedirectStandardOutput)
            {
                process.BeginOutputReadLine();
            }

            if (processStartInfo.RedirectStandardError)
            {
                process.BeginErrorReadLine();
            }

            return new ProcessInfo(process, processStartInfo, CompleteAsync());

            async Task<ProcessResult> CompleteAsync()
            {
                await exited.Task.ConfigureAwait(false);

                var outputDrainTimedOut = false;
                using (var drainCancellationSource = new CancellationTokenSource(outputDrainTimeout ?? DefaultOutputDrainTimeout))
                {
                    try
                    {
                        await process.WaitForExitAsync(drainCancellationSource.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (drainCancellationSource.IsCancellationRequested)
                    {
                        outputDrainTimedOut = true;
                        if (processStartInfo.RedirectStandardOutput)
                            process.CancelOutputRead();
                        if (processStartInfo.RedirectStandardError)
                            process.CancelErrorRead();
                    }
                }

                return new ProcessResult(process, process.ExitCode, snapshot(outputLines), snapshot(errorLines), outputDrainTimedOut);

                static ReadOnlyCollection<string> snapshot(List<string> lines)
                {
                    lock (lines)
                    {
                        return new ReadOnlyCollection<string>(lines.ToArray());
                    }
                }
            }
        }

        public static ProcessStartInfo CreateProcessStartInfo(
            string executable,
            string arguments,
            string? workingDirectory = null,
            bool captureOutput = false,
            bool displayWindow = true,
            Dictionary<string, string>? environmentVariables = null)
        {
            var processStartInfo = new ProcessStartInfo(executable, arguments);

            if (!string.IsNullOrEmpty(workingDirectory))
            {
                processStartInfo.WorkingDirectory = workingDirectory;
            }

            if (environmentVariables != null)
            {
                foreach (var pair in environmentVariables)
                {
                    processStartInfo.EnvironmentVariables[pair.Key] = pair.Value;
                }
            }

            if (captureOutput)
            {
                processStartInfo.UseShellExecute = false;
                processStartInfo.RedirectStandardOutput = true;
                processStartInfo.RedirectStandardError = true;
            }
            else
            {
                processStartInfo.CreateNoWindow = !displayWindow;
                processStartInfo.UseShellExecute = displayWindow;
            }

            return processStartInfo;
        }
    }
}
