// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using Roslyn.Test.Utilities;

namespace Microsoft.NET.ProjectData.Tests;

/// <summary>
/// Paths on a different drive or UNC share than the project can't be expressed relative
/// to the project directory. Writers emit them as absolute paths; older writers emitted
/// a <c>..</c> run followed by the absolute path (e.g. <c>../../C:/...</c>).
/// </summary>
public sealed class CachePathResolverCrossRootTests
{
	private const string ProjectDirectory = @"D:\Projects\App";

	[ConditionalTheory(typeof(WindowsOnly))]
	[InlineData("C:/Program Files/Unity/Foo.dll", @"C:\Program Files\Unity\Foo.dll")]
	[InlineData("//server/share/Foo.dll", @"\\server\share\Foo.dll")]
	[InlineData("../../../C:/Program Files/Unity/Foo.dll", @"C:\Program Files\Unity\Foo.dll")]
	[InlineData("../..///server/share/Foo.dll", @"\\server\share\Foo.dll")]
	[InlineData("../..///?/C:/Program Files/Foo.dll", @"\\?\C:\Program Files\Foo.dll")]
	[InlineData("../Shared/Foo.dll", @"D:\Projects\Shared\Foo.dll")]
	[InlineData("src/Program.cs", @"D:\Projects\App\src\Program.cs")]
	public void ToAbsolute_ResolvesAbsoluteAndLegacyCrossRootPaths(string portablePath, string expected)
	{
		var resolver = new CachePathResolver();

		Assert.Equal(expected, resolver.ToAbsolute(portablePath, ProjectDirectory));
	}

	[ConditionalTheory(typeof(WindowsOnly))]
	[InlineData("/analyzer:<PATH>../../../C:/Program Files/Unity/Foo.dll", @"/analyzer:C:\Program Files\Unity\Foo.dll")]
	[InlineData("/analyzer:<PATH>../Shared/Foo.dll", @"/analyzer:D:\Projects\Shared\Foo.dll")]
	public void MakeAbsolute_PathSentinel_ResolvesLegacyCrossRootPaths(string text, string expected)
	{
		var resolver = new CachePathResolver();

		Assert.Equal(expected, resolver.MakeAbsolute(text, ProjectDirectory));
	}

	[ConditionalFact(typeof(UnixLikeOnly))]
	public void RepairLegacyCrossRootPath_IsWindowsOnly()
	{
		// "C:" is a valid directory name on Unix, so a "../C:/" path is left unchanged.
		Assert.Equal("../C:/Foo.dll", CachePathResolver.RepairLegacyCrossRootPath("../C:/Foo.dll"));
	}
}
