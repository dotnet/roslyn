// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.CodeAnalysis.LanguageServer.BrokeredServices;
using Microsoft.CodeAnalysis.LanguageServer.LanguageServer.Handler.Logging;
using Microsoft.CodeAnalysis.LanguageServer.Logging;
using Microsoft.CommonLanguageServerProtocol.Framework;
using Microsoft.Extensions.Logging;
using Roslyn.LanguageServer.Protocol;
using Xunit.Abstractions;

namespace Microsoft.CodeAnalysis.LanguageServer.UnitTests;

/// <summary>
/// Test using <see cref="AbstractLanguageServerMefHost"/> to ensure server initialization works correctly
/// with the real MEF export provider and composition logic. 
/// </summary>
public sealed class ServerInitializationTests(ITestOutputHelper testOutputHelper) : AbstractLanguageServerMefHost(testOutputHelper)
{
    [Fact]
    public async Task TestServerHandlesTextSyncRequestsAsync()
    {
        await using var server = await CreateLanguageServerAsync();
        var document = new VersionedTextDocumentIdentifier { DocumentUri = ProtocolConversions.CreateAbsoluteDocumentUri("C:\\\ue25b\ud86d\udeac.cs") };
        var response = await server.ExecuteRequestAsync<DidOpenTextDocumentParams, object>(Methods.TextDocumentDidOpenName, new DidOpenTextDocumentParams
        {
            TextDocument = new TextDocumentItem
            {
                DocumentUri = document.DocumentUri,
                Text = "Write"
            }
        }, CancellationToken.None);

        // These are notifications so we should get a null response (but no exceptions).
        Assert.Null(response);

        response = await server.ExecuteRequestAsync<DidChangeTextDocumentParams, object>(Methods.TextDocumentDidChangeName, new DidChangeTextDocumentParams
        {
            TextDocument = document,
            ContentChanges =
            [
               new TextDocumentContentChangePartial
               {
                   Range = new Roslyn.LanguageServer.Protocol.Range { Start = new Position(0, 0), End = new Position(0, 0) },
                   Text = "Console."
               }
            ]
        }, CancellationToken.None);

        // These are notifications so we should get a null response (but no exceptions).
        Assert.Null(response);

        response = await server.ExecuteRequestAsync<DidCloseTextDocumentParams, object>(Methods.TextDocumentDidCloseName, new DidCloseTextDocumentParams
        {
            TextDocument = document
        }, CancellationToken.None);

        // These are notifications so we should get a null response (but no exceptions).
        Assert.Null(response);
    }

    [Fact]
    public async Task TestOnAutoInsertCapabilitiesSerializedCorrectly()
    {
        await using var server = await CreateLanguageServerAsync();

        var capabilities = server.ServerCapabilities as VSInternalServerCapabilities;
        Assert.NotNull(capabilities);
        Assert.NotNull(capabilities.OnAutoInsertProvider);
        Assert.NotEmpty(capabilities.OnAutoInsertProvider.TriggerCharacters);
    }

    [Fact]
    public async Task TestUpdateLogLevelAppliesToNextWindowLogMessagesAsync()
    {
        var debugOne = "DebugOne";
        var infoOne = "InfoOne";
        var debugTwo = "DebugTwo";
        var infoTwo = "InfoTwo";
        var logEnd = "LogEnd";
        var logMessages = new ConcurrentQueue<string>();
        await using (var server = await CreateLanguageServerAsync())
        {
            var logCompletionSource = new TaskCompletionSource<LogMessageParams>();

            server.LogMessageReceived += logMessage =>
            {
                logMessages.Enqueue(logMessage.Message);
                if (logMessage.Message.Contains(logEnd, StringComparison.Ordinal))
                {
                    logCompletionSource.TrySetResult(logMessage);
                }
            };

            var lspLogger = server.GetRequiredLspService<ILspLogger>();

            // At the initial trace level, expect both the debug and info messages to be logged.
            lspLogger.LogDebug(debugOne);
            lspLogger.LogInformation(infoOne);

            // Update log level to Information. Expect only info messages to be logged after this.
            await server.ExecuteNotificationAsync(UpdateLogLevelHandler.MethodName, new { logLevel = nameof(LogLevel.Information) });
            // Update log level is a notification, so we need to wait until the server processes it.
            await WaitForLogLevelUpdate(server, LogLevel.Information);

            lspLogger.LogDebug(debugTwo);
            lspLogger.LogInformation(infoTwo);
            lspLogger.LogInformation(logEnd);
            await logCompletionSource.Task;
        }

        var logMessagesSnapshot = logMessages.ToArray();

        Assert.Contains(debugOne, logMessagesSnapshot);
        Assert.Contains(infoOne, logMessagesSnapshot);
        Assert.DoesNotContain(debugTwo, logMessagesSnapshot);
        Assert.Contains(infoTwo, logMessagesSnapshot);

        async Task WaitForLogLevelUpdate(TestLspServer server, LogLevel newLevel)
        {
            while (!server.GetRequiredLspService<LspLoggerFactory>().LogConfiguration.LogLevel.Equals(newLevel))
            {
                await Task.Delay(50);
            }
        }
    }

    [Fact]
    public async Task ServiceBrokerTraceSourceFollowsLogLevelAsync()
    {
        await using var server = await CreateLanguageServerAsync(
            serverConfiguration: DefaultServerConfiguration with { InitialLogLevel = LogLevel.Information });
        var brokerSource = server.GetRequiredLspService<ServiceBrokerFactory>().TraceSource;
        var jsonRpcSource = server.GetJsonRpcTraceSource();
        var jsonRpcDefaultLevel = jsonRpcSource.Switch.Level;
        Assert.Equal(SourceLevels.ActivityTracing | SourceLevels.Warning, jsonRpcDefaultLevel);
        var brokerLog = WriteDefaultListenerToFile(brokerSource);
        var jsonRpcLog = WriteDefaultListenerToFile(jsonRpcSource);

        brokerSource.TraceEvent(TraceEventType.Verbose, 0, "broker verbose at information");
        brokerSource.TraceEvent(TraceEventType.Information, 0, "broker information at information");
        jsonRpcSource.TraceEvent(TraceEventType.Information, 0, "jsonrpc information at information");
        jsonRpcSource.TraceEvent(TraceEventType.Warning, 0, "jsonrpc warning at information");

        await server.ExecuteNotificationAsync(UpdateLogLevelHandler.MethodName, new { logLevel = nameof(LogLevel.Debug) });
        await WaitForConditionAsync(() => server.GetRequiredLspService<LspLoggerFactory>().LogConfiguration.LogLevel == LogLevel.Debug);

        brokerSource.TraceEvent(TraceEventType.Verbose, 0, "broker verbose at debug");
        jsonRpcSource.TraceEvent(TraceEventType.Verbose, 0, "jsonrpc verbose at debug");
        jsonRpcSource.TraceEvent(TraceEventType.Information, 0, "jsonrpc information at debug");

        var brokerOutput = File.ReadAllText(brokerLog);
        Assert.DoesNotContain("broker verbose at information", brokerOutput);
        Assert.Contains("broker information at information", brokerOutput);
        Assert.Contains("broker verbose at debug", brokerOutput);

        var jsonRpcOutput = File.ReadAllText(jsonRpcLog);
        Assert.DoesNotContain("jsonrpc information at information", jsonRpcOutput);
        Assert.Contains("jsonrpc warning at information", jsonRpcOutput);
        Assert.DoesNotContain("jsonrpc verbose at debug", jsonRpcOutput);
        Assert.DoesNotContain("jsonrpc information at debug", jsonRpcOutput);
        Assert.Equal(jsonRpcDefaultLevel, jsonRpcSource.Switch.Level);

        string WriteDefaultListenerToFile(TraceSource source)
        {
            // The default listener writes to syslog on Unix. A log file shows what it receives on every platform.
            var path = Path.Combine(TempRoot.CreateDirectory().Path, $"{source.Name}.log");
            source.Listeners.OfType<DefaultTraceListener>().Single().LogFileName = path;
            return path;
        }
    }
}
