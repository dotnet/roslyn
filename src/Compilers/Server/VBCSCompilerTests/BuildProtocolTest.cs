// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable disable

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis.CommandLine;
using Roslyn.Test.Utilities;
using Xunit;

namespace Microsoft.CodeAnalysis.CompilerServer.UnitTests
{
    public class BuildProtocolTest : TestBase
    {
        private void VerifyShutdownRequest(BuildRequest request)
        {
            Assert.Equal(1, request.Arguments.Count);

            var argument = request.Arguments[0];
            Assert.Equal(BuildProtocolConstants.ArgumentId.Shutdown, argument.ArgumentId);
            Assert.Equal(0, argument.ArgumentIndex);
            Assert.Equal("", argument.Value);
        }

        [Fact]
        public async Task ReadWriteCompleted()
        {
            var response = new CompletedBuildResponse(42, utf8output: false, output: "a string");
            var memoryStream = new MemoryStream();
            await response.WriteAsync(memoryStream, default(CancellationToken));
            Assert.True(memoryStream.Position > 0);
            memoryStream.Position = 0;
            var read = (CompletedBuildResponse)(await BuildResponse.ReadAsync(memoryStream, default(CancellationToken)));
            Assert.Equal(42, read.ReturnCode);
            Assert.False(read.Utf8Output);
            Assert.Equal("a string", read.Output);
            Assert.Empty(read.TelemetryEvents);
        }

        [Theory]
        [InlineData("hit", null, "none")]
        [InlineData("miss", "diagnosticcontextmismatch", "skippedexists")]
        [InlineData("miss", "invaliddiagnostics", "replaced")]
        public async Task ReadWriteCompleted_WithTelemetryEvents(string cacheStatus, string missReason, string storeResult)
        {
            var properties = new Dictionary<string, string>
            {
                ["cachestatus"] = cacheStatus,
                ["storeresult"] = storeResult,
                ["language"] = "C#",
                ["restorems"] = "12",
            };
            if (missReason is not null)
            {
                properties["missreason"] = missReason;
            }

            var events = new[]
            {
                new BuildTelemetryEvent("roslyn/compilercache", properties),
                new BuildTelemetryEvent("roslyn/other", new Dictionary<string, string>()),
            };

            var response = new CompletedBuildResponse(0, utf8output: true, output: "out", telemetryEvents: events);
            var memoryStream = new MemoryStream();
            await response.WriteAsync(memoryStream, CancellationToken.None);
            memoryStream.Position = 0;
            var read = (CompletedBuildResponse)await BuildResponse.ReadAsync(memoryStream, CancellationToken.None);

            Assert.Equal(0, read.ReturnCode);
            Assert.True(read.Utf8Output);
            Assert.Equal("out", read.Output);
            Assert.Equal(2, read.TelemetryEvents.Count);

            Assert.Equal("roslyn/compilercache", read.TelemetryEvents[0].EventName);
            Assert.Equal(cacheStatus, read.TelemetryEvents[0].Properties["cachestatus"]);
            Assert.Equal(storeResult, read.TelemetryEvents[0].Properties["storeresult"]);
            if (missReason is null)
            {
                Assert.False(read.TelemetryEvents[0].Properties.ContainsKey("missreason"));
            }
            else
            {
                Assert.Equal(missReason, read.TelemetryEvents[0].Properties["missreason"]);
            }
            Assert.Equal("C#", read.TelemetryEvents[0].Properties["language"]);
            Assert.Equal("12", read.TelemetryEvents[0].Properties["restorems"]);

            Assert.Equal("roslyn/other", read.TelemetryEvents[1].EventName);
            Assert.Empty(read.TelemetryEvents[1].Properties);
        }

        [Fact]
        public async Task ReadWriteRequest()
        {
            var request = new BuildRequest(
                RequestLanguage.VisualBasicCompile,
                "HashValue",
                ImmutableArray.Create(
                    new BuildRequest.Argument(BuildProtocolConstants.ArgumentId.CurrentDirectory, argumentIndex: 0, value: "directory"),
                    new BuildRequest.Argument(BuildProtocolConstants.ArgumentId.CommandLineArgument, argumentIndex: 1, value: "file")));
            var memoryStream = new MemoryStream();
            await request.WriteAsync(memoryStream, default(CancellationToken));
            Assert.True(memoryStream.Position > 0);
            memoryStream.Position = 0;
            var read = await BuildRequest.ReadAsync(memoryStream, default(CancellationToken));
            Assert.Equal(RequestLanguage.VisualBasicCompile, read.Language);
            Assert.Equal("HashValue", read.CompilerHash);
            Assert.Equal(2, read.Arguments.Count);
            Assert.Equal(BuildProtocolConstants.ArgumentId.CurrentDirectory, read.Arguments[0].ArgumentId);
            Assert.Equal(0, read.Arguments[0].ArgumentIndex);
            Assert.Equal("directory", read.Arguments[0].Value);
            Assert.Equal(BuildProtocolConstants.ArgumentId.CommandLineArgument, read.Arguments[1].ArgumentId);
            Assert.Equal(1, read.Arguments[1].ArgumentIndex);
            Assert.Equal("file", read.Arguments[1].Value);
        }

        [Theory, CombinatorialData]
        public async Task ReadWriteCreatedRequest(bool isCSharp, bool includeOptionalArguments)
        {
            var language = isCSharp ? RequestLanguage.CSharpCompile : RequestLanguage.VisualBasicCompile;
            var request = BuildServerConnection.CreateBuildRequest(
                requestId: "request-id",
                language,
                arguments: new List<string> { "/nologo", "file" },
                workingDirectory: "directory",
                keepAlive: includeOptionalArguments ? "42" : null,
                libDirectory: includeOptionalArguments ? "library-directory" : null,
                compilerHash: "HashValue");
            var expectedArguments = new List<BuildRequest.Argument>
            {
                new BuildRequest.Argument(BuildProtocolConstants.ArgumentId.CurrentDirectory, 0, "directory")
            };
            if (includeOptionalArguments)
            {
                expectedArguments.Add(new BuildRequest.Argument(BuildProtocolConstants.ArgumentId.KeepAlive, 0, "42"));
                expectedArguments.Add(new BuildRequest.Argument(BuildProtocolConstants.ArgumentId.LibEnvVariable, 0, "library-directory"));
            }

            expectedArguments.Add(new BuildRequest.Argument(BuildProtocolConstants.ArgumentId.CommandLineArgument, 0, "/nologo"));
            expectedArguments.Add(new BuildRequest.Argument(BuildProtocolConstants.ArgumentId.CommandLineArgument, 1, "file"));

            using var memoryStream = new MemoryStream();
            await request.WriteAsync(memoryStream, CancellationToken.None);
            memoryStream.Position = 0;
            var read = await BuildRequest.ReadAsync(memoryStream, CancellationToken.None);
            Assert.Equal("request-id", read.RequestId);
            Assert.Equal(language, read.Language);
            Assert.Equal("HashValue", read.CompilerHash);
            AssertEx.Equal(expectedArguments, read.Arguments, itemInspector: argument => $"{argument.ArgumentId}({argument.ArgumentIndex}): {argument.Value}");
        }

        [Fact]
        public async Task ReadRequestWithAsynchronousReadsOnly()
        {
            var request = BuildRequest.Create(
                RequestLanguage.CSharpCompile,
                ["/nologo", "file.cs"],
                workingDirectory: "directory",
                compilerHash: "HashValue",
                requestId: "request-id",
                keepAlive: "42",
                libDirectory: "library-directory");
            using var memoryStream = new MemoryStream();
            await request.WriteAsync(memoryStream, CancellationToken.None);

            // The server's pipe is opened for asynchronous I/O. On Windows a synchronous read on it is sync-over-async
            // and needs a free thread pool thread, so the request must be read with asynchronous reads only.
            using var stream = new AsyncOnlyReadStream(memoryStream.ToArray());
            var read = await BuildRequest.ReadAsync(stream, CancellationToken.None);
            Assert.Equal("request-id", read.RequestId);
            Assert.Equal(RequestLanguage.CSharpCompile, read.Language);
            Assert.Equal("HashValue", read.CompilerHash);
            AssertEx.Equal(request.Arguments, read.Arguments, itemInspector: argument => $"{argument.ArgumentId}({argument.ArgumentIndex}): {argument.Value}");
        }

        [Fact]
        public async Task ReadWriteLargeRequest()
        {
            var arguments = Enumerable.Range(0, 500)
                .Select(i => new BuildRequest.Argument(BuildProtocolConstants.ArgumentId.CommandLineArgument, i, $"/reference:{new string('a', 200)}{i}.dll"))
                .ToList();
            var request = new BuildRequest(RequestLanguage.VisualBasicCompile, "HashValue", arguments, requestId: "request-id");
            using var memoryStream = new MemoryStream();
            await request.WriteAsync(memoryStream, CancellationToken.None);

            // Larger than the large object heap threshold.
            Assert.True(memoryStream.Length > 85_000);
            memoryStream.Position = 0;
            var read = await BuildRequest.ReadAsync(memoryStream, CancellationToken.None);
            Assert.Equal("request-id", read.RequestId);
            Assert.Equal(RequestLanguage.VisualBasicCompile, read.Language);
            Assert.Equal("HashValue", read.CompilerHash);
            AssertEx.Equal(arguments, read.Arguments, itemInspector: argument => $"{argument.ArgumentId}({argument.ArgumentIndex}): {argument.Value}");
        }

        [Fact]
        public void ShutdownMessage()
        {
            var request = BuildRequest.CreateShutdown();
            VerifyShutdownRequest(request);
            Assert.Equal(1, request.Arguments.Count);

            var argument = request.Arguments[0];
            Assert.Equal(BuildProtocolConstants.ArgumentId.Shutdown, argument.ArgumentId);
            Assert.Equal(0, argument.ArgumentIndex);
            Assert.Equal("", argument.Value);
        }

        [Fact]
        public async Task ShutdownRequestWriteRead()
        {
            var memoryStream = new MemoryStream();
            var request = BuildRequest.CreateShutdown();
            await request.WriteAsync(memoryStream, CancellationToken.None);
            memoryStream.Position = 0;
            var read = await BuildRequest.ReadAsync(memoryStream, CancellationToken.None);
            VerifyShutdownRequest(read);
        }

        [Fact]
        public async Task ShutdownResponseWriteRead()
        {
            var response = new ShutdownBuildResponse(42);
            Assert.Equal(BuildResponse.ResponseType.Shutdown, response.Type);

            var memoryStream = new MemoryStream();
            await response.WriteAsync(memoryStream, CancellationToken.None);
            memoryStream.Position = 0;

            var read = await BuildResponse.ReadAsync(memoryStream, CancellationToken.None);
            Assert.Equal(BuildResponse.ResponseType.Shutdown, read.Type);
            var typed = (ShutdownBuildResponse)read;
            Assert.Equal(42, typed.ServerProcessId);
        }

        /// <summary>
        /// A stream that only supports asynchronous reads.
        /// </summary>
        private sealed class AsyncOnlyReadStream : Stream
        {
            private readonly MemoryStream _stream;

            public AsyncOnlyReadStream(byte[] buffer)
            {
                _stream = new MemoryStream(buffer, writable: false);
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
                => _stream.ReadAsync(buffer, offset, count, cancellationToken);

            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException("Synchronous read");
            public override int ReadByte() => throw new NotSupportedException("Synchronous read");
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }
}
