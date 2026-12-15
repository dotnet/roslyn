// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.TestPlatform.VsTestConsole.TranslationLayer;

namespace Microsoft.CodeAnalysis.LanguageServer.Testing;

internal sealed partial class VsTestRunner
{
    private const int STD_INPUT_HANDLE = -10;

    /// <summary>
    /// Serializes the temporary replacement of this process's standard input handle.
    /// </summary>
    private static readonly object s_startSessionGate = new();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetStdHandle(int nStdHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetStdHandle(int nStdHandle, IntPtr hHandle);

    /// <summary>
    /// Starts the vstest.console process with a valid standard input handle.
    /// </summary>
    /// <remarks>
    /// <see cref="VsTestConsoleWrapper"/> does not redirect standard input, so on Windows vstest.console receives
    /// this process's standard input handle value. The server marks its standard handles non-inheritable, which leaves
    /// vstest.console with a handle value that does not refer to its standard input. Newer runtimes duplicate that
    /// value when vstest.console launches the test host, which fails if it refers to an unrelated object. Give
    /// vstest.console an inheritable NUL handle instead, which also avoids leaking the client's pipes.
    /// </remarks>
    private static void StartSession(VsTestConsoleWrapper vsTestConsoleWrapper)
    {
        if (!OperatingSystem.IsWindows())
        {
            vsTestConsoleWrapper.StartSession();
            return;
        }

        lock (s_startSessionGate)
        {
            using var nullInput = File.OpenHandle("NUL", FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Inheritable);
            var originalInput = GetStdHandle(STD_INPUT_HANDLE);
            if (!SetStdHandle(STD_INPUT_HANDLE, nullInput.DangerousGetHandle()))
                throw new Win32Exception(Marshal.GetLastWin32Error());

            try
            {
                vsTestConsoleWrapper.StartSession();
            }
            finally
            {
                SetStdHandle(STD_INPUT_HANDLE, originalInput);
            }
        }
    }
}
