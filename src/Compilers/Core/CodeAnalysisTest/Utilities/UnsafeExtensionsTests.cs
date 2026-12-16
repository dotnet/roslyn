// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Runtime.CompilerServices;
using Xunit;

namespace Microsoft.CodeAnalysis.UnitTests;

public class UnsafeExtensionsTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(int.MinValue)]
    [InlineData(0x7FC00001)]
    [InlineData(unchecked((int)0xFFC00001))]
    public void BitCastPreservesFloatingPointBits(int bits)
    {
        float value = UnsafeExtensions.BitCast<int, float>(bits);
        Assert.Equal(bits, BitConverter.ToInt32(BitConverter.GetBytes(value), 0));
    }

    [Fact]
    public void BitCastPreservesAggregateBits()
    {
        var values = UnsafeExtensions.BitCast<(long, long), (double, double)>((0x3FF0000000000000, unchecked((long)0xBFF0000000000000)));
        Assert.Equal(1.0, values.Item1);
        Assert.Equal(-1.0, values.Item2);
    }

    [Fact]
    public void BitCastRejectsMismatchedSizes()
    {
        Assert.Throws<NotSupportedException>(() => UnsafeExtensions.BitCast<int, long>(1));
        Assert.Throws<NotSupportedException>(() => UnsafeExtensions.BitCast<long, int>(1));
    }
}
