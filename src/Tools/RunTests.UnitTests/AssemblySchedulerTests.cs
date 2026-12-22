// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

extern alias RunHelix;

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Microsoft.CodeAnalysis.Test.Utilities;
using RunHelix::TestRunner.Helix;

namespace TestRunner.RunTests.UnitTests;

public sealed class AssemblySchedulerTests
{
    [Fact]
    public void MixedWorkItemKeepsMethodFiltersWithTheirOwnAssembly()
    {
        using var root = new TempRoot();
        var baseDirectory = root.CreateDirectory();
        var first = createAssembly("First", "Example.Tests.Shared", "Example.Tests.FirstOnly");
        var second = createAssembly("Second", "Example.Tests.Shared", "Example.Tests.SecondOnly");
        var durations = new Dictionary<string, TimeSpan>
        {
            ["Example.Tests.Shared"] = TimeSpan.FromSeconds(1),
            ["Example.Tests.FirstOnly"] = TimeSpan.FromSeconds(1),
            ["Example.Tests.SecondOnly"] = TimeSpan.FromSeconds(1),
        };

        var workItem = Assert.Single(AssemblyScheduler.Schedule([first, second], "x64", durations));
        Assert.Collection(workItem.Assemblies,
            module =>
            {
                Assert.Equal(first, module.AssemblyPath);
                Assert.Equal(["Example.Tests.FirstOnly", "Example.Tests.Shared"], module.MethodNames);
            },
            module =>
            {
                Assert.Equal(second, module.AssemblyPath);
                Assert.Equal(["Example.Tests.SecondOnly", "Example.Tests.Shared"], module.MethodNames);
            });

        string createAssembly(string name, params string[] tests)
        {
            var directory = baseDirectory.CreateDirectory(name).Path;
            var assembly = Path.Combine(directory, name + ".dll");
            File.Copy(typeof(AssemblySchedulerTests).Assembly.Location, assembly);
            File.WriteAllText(Path.Combine(directory, "testlist.json"), JsonSerializer.Serialize(tests));
            return assembly;
        }
    }
}
