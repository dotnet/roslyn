// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Threading.Tasks;
using Xunit;

namespace Microsoft.CodeAnalysis.MSBuild.UnitTests;

public sealed class BuildHostConnectionTests
{
    [Fact]
    public async Task WaitForConnectionAsync_TimesOutWhenParentNeverConnects()
    {
        var neverConnects = new TaskCompletionSource<object?>();
        var connected = await BuildHostConnection.WaitForConnectionAsync(
            neverConnects.Task,
            TimeSpan.FromMilliseconds(10)).ConfigureAwait(false);
        Assert.False(connected);
    }

    [Fact]
    public async Task WaitForConnectionAsync_ReturnsTrueWhenConnectionCompletes()
    {
        var connected = await BuildHostConnection.WaitForConnectionAsync(
            Task.CompletedTask,
            BuildHostConnection.ConnectionTimeout).ConfigureAwait(false);
        Assert.True(connected);
    }

    [Fact]
    public async Task WaitForConnectionAsync_PropagatesConnectionFailure()
    {
        var failure = new InvalidOperationException();
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => BuildHostConnection.WaitForConnectionAsync(
                Task.FromException(failure),
                BuildHostConnection.ConnectionTimeout)).ConfigureAwait(false);
        Assert.Same(failure, exception);
    }
}
