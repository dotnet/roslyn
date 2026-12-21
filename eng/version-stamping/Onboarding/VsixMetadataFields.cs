// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;

namespace VersionStamp.Onboarding;

internal static class VsixMetadataFields
{
    public static bool ExtensionDirectory(string pointer)
    {
        string[] parts = pointer.Split('/');
        return parts is ["", "extensionDir"]
            || parts is ["", "packages", var index, "extensionDir"] && Index(index);
    }

    public static bool PayloadSize(string pointer)
    {
        string[] parts = pointer.Split('/');
        return parts is ["", "payloads", var index, "size"] && Index(index)
            || parts is ["", "packages", var package, "payloads", var payload, "size"] && Index(package) && Index(payload);
    }

    public static bool TargetDrive(string pointer)
    {
        string[] parts = pointer.Split('/');
        return parts is ["", "installSizes", "targetDrive"]
            || parts is ["", "packages", var index, "installSizes", "targetDrive"] && Index(index);
    }

    private static bool Index(string value) =>
        value.Length > 0 && (value.Length == 1 || value[0] != '0') && value.All(char.IsAsciiDigit)
        && int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out _);
}
