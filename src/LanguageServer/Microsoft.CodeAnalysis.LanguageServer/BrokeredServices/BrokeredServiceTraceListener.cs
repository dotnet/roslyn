// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.Logging;

namespace Microsoft.CodeAnalysis.LanguageServer.BrokeredServices;

internal sealed class BrokeredServiceTraceListener : TraceListener
{
    private readonly ILogger _logger;

    private BrokeredServiceTraceListener(ILoggerFactory loggerFactory)
    {
        _logger = loggerFactory.CreateLogger(nameof(BrokeredServiceTraceListener));
    }

    public static TraceSource CreateTraceSource(ILoggerFactory loggerFactory, LogConfiguration logConfiguration)
    {
        var traceSource = new TraceSource("ServiceBroker");
        traceSource.FollowLogLevel(logConfiguration);
        traceSource.Listeners.Add(new BrokeredServiceTraceListener(loggerFactory));
        return traceSource;
    }

    public override void TraceEvent(TraceEventCache? eventCache, string source, TraceEventType eventType, int id, string? message)
    {
        if (Filter is null || Filter.ShouldTrace(eventCache, source, eventType, id, message, null, null, null))
            Log(eventType, id, message);
    }

    public override void TraceEvent(TraceEventCache? eventCache, string source, TraceEventType eventType, int id, string? format, params object?[]? args)
    {
        if (Filter is null || Filter.ShouldTrace(eventCache, source, eventType, id, format, args, null, null))
            Log(eventType, id, args is null ? format : string.Format(CultureInfo.InvariantCulture, format!, args));
    }

    public override void TraceData(TraceEventCache? eventCache, string source, TraceEventType eventType, int id, object? data)
    {
        if (Filter is null || Filter.ShouldTrace(eventCache, source, eventType, id, null, null, data, null))
            Log(eventType, id, data?.ToString());
    }

    public override void TraceData(TraceEventCache? eventCache, string source, TraceEventType eventType, int id, params object?[]? data)
    {
        if (Filter is null || Filter.ShouldTrace(eventCache, source, eventType, id, null, null, null, data))
            Log(eventType, id, data is null ? string.Empty : string.Join(", ", data));
    }

    private void Log(TraceEventType eventType, int id, string? message)
        => _logger.Log(GetLogLevel(eventType), new EventId(id), "{Message}", message);

    private static LogLevel GetLogLevel(TraceEventType eventType)
        => eventType switch
        {
            TraceEventType.Critical => LogLevel.Critical,
            TraceEventType.Error => LogLevel.Error,
            TraceEventType.Warning => LogLevel.Warning,
            TraceEventType.Information => LogLevel.Information,
            TraceEventType.Verbose => LogLevel.Debug,
            TraceEventType.Start or TraceEventType.Stop or TraceEventType.Suspend or TraceEventType.Resume or TraceEventType.Transfer => LogLevel.Trace,
            _ => throw ExceptionUtilities.UnexpectedValue(eventType),
        };

    public override void Write(string? message)
    {
        Log(TraceEventType.Verbose, 0, message);
    }

    public override void WriteLine(string? message)
    {
        Log(TraceEventType.Verbose, 0, message);
    }
}
