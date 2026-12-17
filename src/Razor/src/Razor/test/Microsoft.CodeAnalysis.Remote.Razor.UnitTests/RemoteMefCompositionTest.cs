// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.IO;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Razor.Test.Common;
using Microsoft.CodeAnalysis.Remote.Razor;
using Microsoft.CodeAnalysis.Test.Utilities;
using Xunit;
using Xunit.Abstractions;

namespace Microsoft.CodeAnalysis.Razor.Remote;

public class RemoteMefCompositionTest(ITestOutputHelper testOutputHelper) : ToolingTestBase(testOutputHelper)
{
    [Fact]
    public async Task CompositionIsCached()
    {
        using var tempRoot = new TempRoot();
        var cacheDirectory = tempRoot.CreateDirectory().Path;
        var exportProvider = await RemoteMefComposition.CreateExportProviderAsync(cacheDirectory, DisposalToken);

        Assert.NotNull(RemoteMefComposition.TestAccessor.SaveCacheFileTask);
        await RemoteMefComposition.TestAccessor.SaveCacheFileTask;

        Assert.Single(Directory.GetFiles(cacheDirectory));
    }

    [Fact]
    public async Task CacheFileIsUsed()
    {
        using var tempRoot = new TempRoot();
        var cacheDirectory = tempRoot.CreateDirectory().Path;
        var exportProvider = await RemoteMefComposition.CreateExportProviderAsync(cacheDirectory, DisposalToken);

        Assert.NotNull(RemoteMefComposition.TestAccessor.SaveCacheFileTask);
        await RemoteMefComposition.TestAccessor.SaveCacheFileTask;

        Assert.Single(Directory.GetFiles(cacheDirectory));

        RemoteMefComposition.TestAccessor.ClearSaveCacheFileTask();

        exportProvider = await RemoteMefComposition.CreateExportProviderAsync(cacheDirectory, DisposalToken);

        Assert.Null(RemoteMefComposition.TestAccessor.SaveCacheFileTask);
    }

    [Fact]
    public async Task NoCacheDirectoryCreatesFreshProviders()
    {
        RemoteMefComposition.TestAccessor.ClearSaveCacheFileTask();

        var firstExportProvider = await RemoteMefComposition.CreateExportProviderAsync(cacheDirectory: null, DisposalToken);
        var secondExportProvider = await RemoteMefComposition.CreateExportProviderAsync(cacheDirectory: null, DisposalToken);

        Assert.NotSame(firstExportProvider, secondExportProvider);
        Assert.Null(RemoteMefComposition.TestAccessor.SaveCacheFileTask);
    }

    [Fact]
    public async Task CorruptCacheFileIsOverwritten()
    {
        using var tempRoot = new TempRoot();
        var cacheDirectory = tempRoot.CreateDirectory().Path;
        var cacheFile = RemoteMefComposition.TestAccessor.GetCacheCompositionFile(cacheDirectory);

        File.WriteAllText(cacheFile, "This is not a valid cache file.");

        var exportProvider = await RemoteMefComposition.CreateExportProviderAsync(cacheDirectory, DisposalToken);

        Assert.NotNull(RemoteMefComposition.TestAccessor.SaveCacheFileTask);
        await RemoteMefComposition.TestAccessor.SaveCacheFileTask;

        Assert.Single(Directory.GetFiles(cacheDirectory));
        Assert.True(new FileInfo(cacheFile).Length > 35);
    }

    [Fact]
    public async Task CleansOldCacheFiles()
    {
        using var tempRoot = new TempRoot();
        var cacheDirectory = tempRoot.CreateDirectory().Path;
        File.WriteAllText(Path.Combine(cacheDirectory, "razor.mef.old.cache"), "");

        var cacheFile = RemoteMefComposition.TestAccessor.GetCacheCompositionFile(cacheDirectory);

        var exportProvider = await RemoteMefComposition.CreateExportProviderAsync(cacheDirectory, DisposalToken);

        Assert.NotNull(RemoteMefComposition.TestAccessor.SaveCacheFileTask);
        await RemoteMefComposition.TestAccessor.SaveCacheFileTask;

        Assert.Single(Directory.GetFiles(cacheDirectory));
        Assert.True(new FileInfo(cacheFile).Length > 35);
    }

    [Fact]
    public async Task PreservesLanguageServerCacheWhenSavingRazorCache()
    {
        using var tempRoot = new TempRoot();
        var cacheDirectory = tempRoot.CreateDirectory().Path;
        var languageServerCacheFile = Path.Combine(cacheDirectory, "c#-languageserver.test.mef-composition");
        File.WriteAllText(languageServerCacheFile, "Language server composition");

        await RemoteMefComposition.CreateExportProviderAsync(cacheDirectory, DisposalToken);

        Assert.NotNull(RemoteMefComposition.TestAccessor.SaveCacheFileTask);
        await RemoteMefComposition.TestAccessor.SaveCacheFileTask;

        Assert.True(File.Exists(RemoteMefComposition.TestAccessor.GetCacheCompositionFile(cacheDirectory)));
        Assert.Equal("Language server composition", File.ReadAllText(languageServerCacheFile));
    }
}
