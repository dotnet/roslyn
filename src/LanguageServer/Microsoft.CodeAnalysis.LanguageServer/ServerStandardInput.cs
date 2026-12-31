// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Microsoft.CodeAnalysis.LanguageServer;

internal static class ServerStandardInput
{
    private const int STD_INPUT_HANDLE = -10;

    /// <summary>
    /// Keeps the replacement open for the server's lifetime. <see cref="SetStdHandle"/> doesn't take ownership of it.
    /// </summary>
    private static SafeFileHandle? s_nullInput;

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetStdHandle(int nStdHandle, IntPtr hHandle);

    /// <summary>
    /// Returns the server's standard input stream and, on Windows, gives child processes an empty standard input instead.
    /// </summary>
    /// <remarks>
    /// On Windows, a child process started with only some of its standard streams redirected is given this process's
    /// handle values for the others. The server's own handles aren't inheritable, so that value would be invalid in the
    /// child, or refer to an unrelated object. In an AppContainer, using it can crash the child during startup.
    /// </remarks>
    public static Stream OpenAndDetachFromChildProcesses()
    {
        var standardInput = Console.OpenStandardInput();
        if (OperatingSystem.IsWindows())
        {
            var nullInput = File.OpenHandle("NUL", FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Inheritable);
            if (!SetStdHandle(STD_INPUT_HANDLE, nullInput.DangerousGetHandle()))
            {
                var error = Marshal.GetLastWin32Error();
                nullInput.Dispose();
                throw new Win32Exception(error);
            }

            s_nullInput = nullInput;
        }

        return standardInput;
    }
}
