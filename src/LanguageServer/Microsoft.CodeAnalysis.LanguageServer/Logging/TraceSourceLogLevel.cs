// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Microsoft.CodeAnalysis.LanguageServer;

internal static class TraceSourceLogLevel
{
    /// <summary>
    /// Keeps the trace source's switch at the server's log level. Filtering at the source stops events
    /// before they reach any listener, including the default listener that writes to syslog on Unix.
    /// </summary>
    public static void FollowLogLevel(this TraceSource traceSource, LogConfiguration logConfiguration)
    {
        // Subscribe before applying the current level so a concurrent update is not missed. Both paths
        // read the latest level under the lock, so the last write always reflects the current level.
        logConfiguration.LogLevelChanged += UpdateLevel;
        UpdateLevel();

        void UpdateLevel()
        {
            lock (traceSource)
                traceSource.Switch.Level = GetSourceLevel(logConfiguration.LogLevel);
        }
    }

    private static SourceLevels GetSourceLevel(LogLevel level)
        => level switch
        {
            LogLevel.Trace => SourceLevels.All,
            LogLevel.Debug => SourceLevels.Verbose,
            LogLevel.Information => SourceLevels.Information,
            LogLevel.Warning => SourceLevels.Warning,
            LogLevel.Error => SourceLevels.Error,
            LogLevel.Critical => SourceLevels.Critical,
            LogLevel.None => SourceLevels.Off,
            _ => throw ExceptionUtilities.UnexpectedValue(level),
        };
}
