// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace TestRunner
{
    /// <summary>
    /// Tracks every process descended from a work item, including processes whose parent has already
    /// exited. Descendants join the job automatically, which parent-process enumeration cannot find
    /// once the process tree is broken.
    /// </summary>
    internal sealed class ProcessJob : IDisposable
    {
        private const int JobObjectExtendedLimitInformation = 9;
        private const int JobObjectBasicProcessIdList = 3;
        private const uint JOB_OBJECT_LIMIT_BREAKAWAY_OK = 0x00000800;
        private const int ERROR_MORE_DATA = 234;

        private readonly SafeFileHandle _handle;

        private ProcessJob(SafeFileHandle handle)
        {
            _handle = handle;
        }

        /// <summary>
        /// Creates a job containing <paramref name="process"/>. Processes it starts before it is assigned
        /// to the job are not tracked. Returns null when the job cannot be created.
        /// </summary>
        [SupportedOSPlatform("windows")]
        internal static ProcessJob? TryCreate(Process process)
        {
            SafeFileHandle? handle = null;
            try
            {
                handle = CreateJobObjectW(IntPtr.Zero, null);
                if (handle.IsInvalid)
                    throw new Win32Exception(Marshal.GetLastWin32Error());

                // Allow processes that explicitly request it to leave the job rather than failing to start.
                var limits = new JobObjectExtendedLimitInformationData { BasicLimitInformation = { LimitFlags = JOB_OBJECT_LIMIT_BREAKAWAY_OK } };
                if (!SetInformationJobObject(handle, JobObjectExtendedLimitInformation, ref limits, (uint)Marshal.SizeOf<JobObjectExtendedLimitInformationData>()))
                    throw new Win32Exception(Marshal.GetLastWin32Error());

                if (!AssignProcessToJobObject(handle, process.SafeHandle))
                    throw new Win32Exception(Marshal.GetLastWin32Error());

                var job = new ProcessJob(handle);
                handle = null;
                return job;
            }
            catch (Exception ex)
            {
                ConsoleUtil.Warning($"Unable to track processes for {process.Id} in a job object: {ex.Message}");
                return null;
            }
            finally
            {
                handle?.Dispose();
            }
        }

        /// <summary>
        /// Returns the processes currently running in the job. The caller owns the returned instances.
        /// </summary>
        [SupportedOSPlatform("windows")]
        internal List<Process> GetProcesses()
        {
            var capacity = 64;
            while (true)
            {
                var headerSize = 2 * sizeof(uint);
                var size = headerSize + (capacity * IntPtr.Size);
                var buffer = Marshal.AllocHGlobal(size);
                try
                {
                    if (!QueryInformationJobObject(_handle, JobObjectBasicProcessIdList, buffer, (uint)size, out _))
                    {
                        var error = Marshal.GetLastWin32Error();
                        if (error != ERROR_MORE_DATA)
                            throw new Win32Exception(error);
                    }

                    var assignedCount = Marshal.ReadInt32(buffer, 0);
                    var listedCount = Marshal.ReadInt32(buffer, sizeof(uint));
                    if (listedCount < assignedCount)
                    {
                        capacity = assignedCount * 2;
                        continue;
                    }

                    var processes = new List<Process>(listedCount);
                    for (var i = 0; i < listedCount; i++)
                    {
                        var pid = (int)Marshal.ReadIntPtr(buffer, headerSize + (i * IntPtr.Size));
                        try
                        {
                            processes.Add(Process.GetProcessById(pid));
                        }
                        catch (ArgumentException)
                        {
                            // The process exited after the job was queried.
                        }
                    }

                    return processes;
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
        }

        [SupportedOSPlatform("windows")]
        internal void Terminate()
        {
            if (!TerminateJobObject(_handle, unchecked((uint)-1)))
                ConsoleUtil.Warning($"Failed to terminate job processes: {new Win32Exception(Marshal.GetLastWin32Error()).Message}");
        }

        [SupportedOSPlatform("windows")]
        internal static string? TryGetCommandLine(Process process)
        {
            const int ProcessCommandLineInformation = 60;
            const int STATUS_INFO_LENGTH_MISMATCH = unchecked((int)0xC0000004);

            var size = 1024;
            while (true)
            {
                var buffer = Marshal.AllocHGlobal(size);
                try
                {
                    var status = NtQueryInformationProcess(process.SafeHandle, ProcessCommandLineInformation, buffer, (uint)size, out var returnLength);
                    if (status == STATUS_INFO_LENGTH_MISMATCH && returnLength > size)
                    {
                        size = (int)returnLength;
                        continue;
                    }

                    if (status != 0)
                        return null;

                    // The buffer holds a UNICODE_STRING whose Buffer points into the same allocation.
                    var length = (ushort)Marshal.ReadInt16(buffer, 0);
                    var text = Marshal.ReadIntPtr(buffer, IntPtr.Size);
                    return Marshal.PtrToStringUni(text, length / sizeof(char));
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
        }

        public void Dispose() => _handle.Dispose();

        [StructLayout(LayoutKind.Sequential)]
        private struct JobObjectBasicLimitInformationData
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize;
            public UIntPtr MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JobObjectExtendedLimitInformationData
        {
            public JobObjectBasicLimitInformationData BasicLimitInformation;
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
            public UIntPtr ProcessMemoryLimit;
            public UIntPtr JobMemoryLimit;
            public UIntPtr PeakProcessMemoryUsed;
            public UIntPtr PeakJobMemoryUsed;
        }

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern SafeFileHandle CreateJobObjectW(IntPtr jobAttributes, string? name);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetInformationJobObject(SafeFileHandle job, int infoClass, ref JobObjectExtendedLimitInformationData info, uint infoLength);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool QueryInformationJobObject(SafeFileHandle job, int infoClass, IntPtr info, uint infoLength, out uint returnLength);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool TerminateJobObject(SafeFileHandle job, uint exitCode);

        [DllImport("ntdll.dll", ExactSpelling = true)]
        private static extern int NtQueryInformationProcess(SafeProcessHandle process, int infoClass, IntPtr info, uint infoLength, out uint returnLength);
    }
}
