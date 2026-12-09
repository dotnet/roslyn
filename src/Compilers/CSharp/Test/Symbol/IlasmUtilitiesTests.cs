// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using Microsoft.CodeAnalysis.Test.Utilities;
using Xunit;
using Xunit.Sdk;

namespace Microsoft.CodeAnalysis.CSharp.UnitTests;

public class IlasmUtilitiesTests
{
    private const string DuplicateForwarder = """
        .assembly Test {}
        .assembly extern D {}
        .class extern forwarder C { .assembly extern D }
        .class extern forwarder C { .assembly extern D }
        """;

    private const string DuplicateForwarderError = "ILA0065: Duplicate exported type 'C'";

    [Fact]
    public void AssembleWithUnexpectedRecoverableErrors()
    {
        var exception = Assert.Throws<EqualException>(() => IlasmUtilities.AssembleImage(DuplicateForwarder, appendDefaultHeader: false));

        Assert.Contains("ILA0065", exception.Message);
    }

    [Fact]
    public void AssembleWithRecoverableErrors()
    {
        var image = IlasmUtilities.AssembleImage(DuplicateForwarder, appendDefaultHeader: false, expectedErrors: DuplicateForwarderError);

        Assert.False(image.IsDefaultOrEmpty);
        Assert.False(IlasmUtilities.AssembleImage("""
            .assembly extern D {}
            .class extern forwarder C { .assembly extern D }
            .class extern forwarder C { .assembly extern D }
            """, expectedErrors: DuplicateForwarderError).IsDefaultOrEmpty);
    }

    [Fact]
    public void AssembleWithIncorrectExpectedErrors()
    {
        Assert.Throws<EqualException>(() => IlasmUtilities.AssembleImage(DuplicateForwarder, appendDefaultHeader: false, expectedErrors: "ILA0065: Wrong message"));
        Assert.Throws<EqualException>(() => IlasmUtilities.AssembleImage(".class public C {}", expectedErrors: DuplicateForwarderError));
        Assert.False(IlasmUtilities.AssembleImage(".class public C {}").IsDefaultOrEmpty);
    }

    [Fact]
    public void AssembleWithRepeatedErrors()
    {
        var il = DuplicateForwarder + "\n.class extern forwarder C { .assembly extern D }";
        var expectedErrors = DuplicateForwarderError + "\r\n" + DuplicateForwarderError;
        Assert.False(IlasmUtilities.AssembleImage(il, appendDefaultHeader: false, expectedErrors: expectedErrors).IsDefaultOrEmpty);
        Assert.Throws<EqualException>(() => IlasmUtilities.AssembleImage(il, appendDefaultHeader: false, expectedErrors: DuplicateForwarderError));
    }

    [Fact]
    public void AssembleWithSyntaxError()
    {
        var exception = Assert.Throws<EqualException>(() => IlasmUtilities.AssembleImage(".class {"));
        Assert.Contains("ILA0000", exception.Message);
    }

    [Fact]
    public void AssembleWithWarnings()
    {
        Assert.False(IlasmUtilities.AssembleImage("""
            .assembly Test {}
            .class extern forwarder C {}
            .class extern forwarder C {}
            """, appendDefaultHeader: false).IsDefaultOrEmpty);
    }
}
