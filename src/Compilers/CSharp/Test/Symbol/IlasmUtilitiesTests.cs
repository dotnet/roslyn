// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using Microsoft.CodeAnalysis.Test.Utilities;
using Xunit;

namespace Microsoft.CodeAnalysis.CSharp.UnitTests;

public class IlasmUtilitiesTests
{
    [Fact]
    public void AssembleWithRecoverableErrors()
    {
        var image = IlasmUtilities.AssembleImage("""
            .assembly Test {}
            .assembly extern D {}
            .class extern forwarder C { .assembly extern D }
            .class extern forwarder C { .assembly extern D }
            """, appendDefaultHeader: false, expectedILErrors: "(4,1): ILA0065: Duplicate exported type 'C'");

        Assert.False(image.IsDefaultOrEmpty);
    }
}
