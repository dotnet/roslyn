// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.AspNetCore.Razor.Test.Common;
using Xunit;
using Xunit.Abstractions;

namespace Microsoft.VisualStudio.LanguageServer.ContainedLanguage;

public class XunitDisposeHookTest(ITestOutputHelper testOutput) : ToolingTestBase(testOutput)
{
    [Fact]
    public void ToolingTestBasePatchesRunnerDispose()
    {
        var getDefaultDomain = typeof(AppDomain).GetMethod("GetDefaultDomain", BindingFlags.NonPublic | BindingFlags.Static);
        var defaultDomain = (AppDomain)getDefaultDomain!.Invoke(null, null)!;
        var probeType = typeof(DisposeProbe);
        var probe = (DisposeProbe)defaultDomain.CreateInstanceFromAndUnwrap(probeType.Assembly.CodeBase, probeType.FullName);

        Assert.True(probe.IsDisposePatched(), "The xUnit AppDomain manager's Dispose method should return without unloading the test AppDomain.");
    }

    public sealed class DisposeProbe : MarshalByRefObject
    {
        public bool IsDisposePatched()
        {
            var adapter = AppDomain.CurrentDomain.GetAssemblies().Single(assembly => assembly.GetName().Name == "xunit.runner.visualstudio.testadapter");
            var dispose = adapter.GetType("Xunit.AppDomainManager_AppDomain", throwOnError: true)!.GetMethod("Dispose")!;
            var handle = dispose.MethodHandle;
            RuntimeHelpers.PrepareMethod(handle);
            var entryPoint = handle.GetFunctionPointer();

            return RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.X86 or Architecture.X64 => Marshal.ReadByte(entryPoint) == 0xC3,
                Architecture.Arm64 => Marshal.ReadInt32(entryPoint) == unchecked((int)0xD65F03C0),
                _ => throw new PlatformNotSupportedException(),
            };
        }
    }
}
