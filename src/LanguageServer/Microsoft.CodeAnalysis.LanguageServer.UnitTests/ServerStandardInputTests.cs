// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using Roslyn.Test.Utilities;

namespace Microsoft.CodeAnalysis.LanguageServer.UnitTests;

public sealed class ServerStandardInputTests
{
    private const int STD_INPUT_HANDLE = -10;

    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(30);

    [ConditionalFact(typeof(WindowsOnly)), WorkItem("https://github.com/dotnet/roslyn/issues/86971")]
    public async Task ChildProcessesGetEmptyStandardInput()
    {
        using var client = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.None);
        using var clientInput = client.ClientSafePipeHandle;
        var originalInput = GetStdHandle(STD_INPUT_HANDLE);
        Assert.True(SetStdHandle(STD_INPUT_HANDLE, clientInput.DangerousGetHandle()));
        try
        {
            using var serverInput = ServerStandardInput.OpenAndDetachFromChildProcesses();

            // Standard input is deliberately not redirected. sort.exe reads it to the end before exiting.
            using var child = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "sort.exe"))
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });
            Assert.NotNull(child);
            try
            {
                var output = child.StandardOutput.ReadToEndAsync();
                var error = child.StandardError.ReadToEndAsync();
                await Task.WhenAll(output, error, child.WaitForExitAsync()).WaitAsync(s_timeout);

                Assert.Equal("", await error);
                Assert.Equal("", await output);
                Assert.Equal(0, child.ExitCode);
            }
            finally
            {
                if (!child.HasExited)
                    child.Kill();
            }

            // The server still reads what the client sends.
            client.Write("client"u8);
            var buffer = new byte[6];
            await serverInput.ReadExactlyAsync(buffer).AsTask().WaitAsync(s_timeout);
            Assert.Equal("client"u8, buffer);
        }
        finally
        {
            Assert.True(SetStdHandle(STD_INPUT_HANDLE, originalInput));
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetStdHandle(int nStdHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetStdHandle(int nStdHandle, IntPtr hHandle);
}
