// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Collections.Generic;
using System.IO;

namespace TestRunner;

internal static class MtpTestArguments
{
    public const int ZeroTestsExitCode = 8;

    public static IEnumerable<string> Create(
        string resultsDirectory, string resultFileName, string? htmlFileName, int hangTimeoutMinutes, bool collectCrashDumps)
    {
        yield return "--results-directory";
        yield return resultsDirectory;
        yield return "--progress";
        yield return "off";

        var report = Path.GetExtension(resultFileName) == ".trx" ? "--report-trx" : "--report-xunit-xml";
        yield return report;
        yield return report + "-filename";
        yield return resultFileName;

        if (htmlFileName is not null)
        {
            yield return "--report-xunit-html";
            yield return "--report-xunit-html-filename";
            yield return htmlFileName;
        }

        if (collectCrashDumps)
        {
            yield return "--crashdump";
            yield return "--crashdump-type";
            yield return "Full";
        }

        yield return "--hangdump";
        yield return "--hangdump-timeout";
        yield return $"{hangTimeoutMinutes}m";
        yield return "--hangdump-type";
        yield return "Full";
    }
}
