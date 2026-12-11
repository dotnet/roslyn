// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis.CommandLine;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Text;
using Roslyn.Utilities;
using Roslyn.Test.Utilities;
using Xunit;
using Xunit.Abstractions;

namespace Microsoft.CodeAnalysis.CompilerServer.UnitTests
{
    public class CompilationCacheTests : TestBase
    {
        private static readonly DateTime s_outputTimestampUtc = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);

        private readonly ICompilerServerLogger _logger;

        public CompilationCacheTests(ITestOutputHelper testOutputHelper)
        {
            _logger = new XunitCompilerServerLogger(testOutputHelper);
        }

        [Fact]
        public void TryCreate_ReturnsNull_WhenFeatureFlagNotSet()
        {
            var cache = CompilationCache.TryCreate(ParseArguments(["test.cs"]), _logger);
            Assert.Null(cache);
        }

        [Fact]
        public void TryCreate_ReturnsCache_WhenFeatureFlagUsesDefaultPath()
        {
            var expectedPath = PathUtilities.GetTempCachePath("roslyn-cache");
            var logMessages = new List<string>();
            var cache = CompilationCache.TryCreate(
                ParseArguments(["/features:use-global-cache", "test.cs"]),
                new CollectingLogger(logMessages));

            if (expectedPath is null)
            {
                Assert.Null(cache);
                Assert.Contains(logMessages, m => m.Contains("Compilation cache disabled because LocalApplicationData is unavailable.", StringComparison.Ordinal));
            }
            else
            {
                Assert.NotNull(cache);
                Assert.Contains(logMessages, m => m.Contains($"Compilation cache enabled at: {expectedPath}", StringComparison.Ordinal));
            }
        }

        [Fact]
        public void TryCreate_ReturnsCache_WhenFeatureFlagHasExplicitPath()
        {
            var cacheDir = Temp.CreateDirectory().Path;
            var logMessages = new List<string>();
            var cache = CompilationCache.TryCreate(
                ParseArguments([$"/features:{Feature.UseGlobalCache}={cacheDir}", "test.cs"]),
                new CollectingLogger(logMessages));

            Assert.NotNull(cache);
            Assert.Contains(logMessages, m => m.Contains($"Compilation cache enabled at: {cacheDir}", StringComparison.Ordinal));
        }

        [Fact]
        public void ComputeHashKey_IsDeterministic()
        {
            var key = "some deterministic key content";
            var hash1 = CompilationCache.ComputeHashKey(key);
            var hash2 = CompilationCache.ComputeHashKey(key);

            Assert.Equal(hash1, hash2);
            Assert.Equal(64, hash1.Length); // SHA-256 produces 32 bytes = 64 hex chars
            Assert.Equal(hash1, hash1.ToLowerInvariant()); // lowercase
        }

        [Fact]
        public void ComputeHashKey_DifferentInputs_ProduceDifferentHashes()
        {
            var hash1 = CompilationCache.ComputeHashKey("input A");
            var hash2 = CompilationCache.ComputeHashKey("input B");
            Assert.NotEqual(hash1, hash2);
        }

        [Fact]
        public void TryRestoreCachedResult_ReturnsFalse_WhenEntryMissing()
        {
            var cacheDir = Temp.CreateDirectory().Path;
            var cache = CreateCache(cacheDir);
            var outputDir = Temp.CreateDirectory().Path;

            var outputFiles = new CompilationOutputFiles
            {
                AssemblyPath = Path.Combine(outputDir, "Util.dll"),
            };

            var result = cache.TryRestoreCachedResult("Util.dll", "abc123", outputFiles, "", _logger, s_outputTimestampUtc, out _, out var missReason);

            Assert.False(result);
            Assert.Equal(CompilationCacheMissReason.NotFound, missReason);
            Assert.False(File.Exists(outputFiles.AssemblyPath));
        }

        [Fact]
        public void TryRestoreCachedResult_ReturnsTrue_WhenEntryExists()
        {
            var cacheDir = Temp.CreateDirectory().Path;
            var cache = CreateCache(cacheDir);
            var dllName = "Util.dll";
            var hashKey = "abc123def456";
            var outputDir = Temp.CreateDirectory().Path;

            // Create the cache entry manually.
            var entryDir = Path.Combine(cacheDir, dllName, hashKey);
            Directory.CreateDirectory(entryDir);
            File.WriteAllBytes(Path.Combine(entryDir, "assembly"), [1, 2, 3]);
            WriteCachedDiagnostics(entryDir);

            var outputFiles = new CompilationOutputFiles
            {
                AssemblyPath = Path.Combine(outputDir, dllName),
            };

            var result = cache.TryRestoreCachedResult(dllName, hashKey, outputFiles, "", _logger, s_outputTimestampUtc, out var diagnosticOutput, out var missReason);

            Assert.True(result);
            Assert.Equal(CompilationCacheMissReason.None, missReason);
            Assert.Equal("", diagnosticOutput);
            Assert.True(File.Exists(outputFiles.AssemblyPath));
            Assert.Equal([1, 2, 3], File.ReadAllBytes(outputFiles.AssemblyPath));
        }

        [Fact]
        public void TryRestoreCachedResult_RestoresAllOutputFiles()
        {
            var cacheDir = Temp.CreateDirectory().Path;
            var cache = CreateCache(cacheDir);
            var dllName = "MyLib.dll";
            var hashKey = "fullhash";
            var outputDir = Temp.CreateDirectory().Path;

            // Create cache entry with all output files.
            var entryDir = Path.Combine(cacheDir, dllName, hashKey);
            Directory.CreateDirectory(entryDir);
            File.WriteAllBytes(Path.Combine(entryDir, "assembly"), [1]);
            File.WriteAllBytes(Path.Combine(entryDir, "pdb"), [2]);
            File.WriteAllBytes(Path.Combine(entryDir, "refassembly"), [3]);
            File.WriteAllBytes(Path.Combine(entryDir, "xmldoc"), [4]);
            WriteCachedDiagnostics(entryDir);

            var outputFiles = new CompilationOutputFiles
            {
                AssemblyPath = Path.Combine(outputDir, dllName),
                PdbPath = Path.Combine(outputDir, "MyLib.pdb"),
                RefAssemblyPath = Path.Combine(outputDir, "ref", dllName),
                XmlDocPath = Path.Combine(outputDir, "MyLib.xml"),
            };

            Directory.CreateDirectory(Path.Combine(outputDir, "ref"));

            var result = cache.TryRestoreCachedResult(dllName, hashKey, outputFiles, "", _logger, s_outputTimestampUtc, out _, out _);

            Assert.True(result);
            Assert.Equal([1], File.ReadAllBytes(outputFiles.AssemblyPath));
            Assert.Equal([2], File.ReadAllBytes(outputFiles.PdbPath!));
            Assert.Equal([3], File.ReadAllBytes(outputFiles.RefAssemblyPath!));
            Assert.Equal([4], File.ReadAllBytes(outputFiles.XmlDocPath!));
        }

        [Theory, CombinatorialData, WorkItem("https://github.com/dotnet/roslyn/issues/86198")]
        public void TryRestoreCachedResult_ValidatesDiagnosticContext(bool hasWarnings, bool sameContext)
        {
            var cacheDir = Temp.CreateDirectory().Path;
            var cache = CreateCache(cacheDir);
            var outputFiles = new CompilationOutputFiles { AssemblyPath = Temp.CreateFile().Path };
            File.WriteAllBytes(outputFiles.AssemblyPath, [1, 2, 3]);
            var expectedOutput = hasWarnings ? "warning CS0618: Example warning" + Environment.NewLine : "";
            Assert.Equal(CompilationCacheStoreResult.Stored, cache.TryStoreResult("Util.dll", "hash", outputFiles, "key", "original context", expectedOutput, _logger));
            File.WriteAllBytes(outputFiles.AssemblyPath, [4]);

            var restored = cache.TryRestoreCachedResult("Util.dll", "hash", outputFiles, sameContext ? "original context" : "different context", _logger, s_outputTimestampUtc, out var diagnosticOutput, out var missReason);

            var expectedHit = !hasWarnings || sameContext;
            Assert.Equal(expectedHit, restored);
            Assert.Equal(expectedHit ? CompilationCacheMissReason.None : CompilationCacheMissReason.DiagnosticContextMismatch, missReason);
            Assert.Equal(expectedHit ? expectedOutput : null, diagnosticOutput);
            Assert.Equal(expectedHit ? [1, 2, 3] : new byte[] { 4 }, File.ReadAllBytes(outputFiles.AssemblyPath));
        }

        [Theory, CombinatorialData, WorkItem("https://github.com/dotnet/roslyn/issues/86198")]
        public void TryRestoreCachedResult_RejectsMissingOrInvalidDiagnostics(bool invalidDiagnostics)
        {
            var cacheDir = Temp.CreateDirectory().Path;
            var cache = CreateCache(cacheDir);
            var entryDir = Path.Combine(cacheDir, "Util.dll", "hash");
            Directory.CreateDirectory(entryDir);
            File.WriteAllBytes(Path.Combine(entryDir, "assembly"), [1, 2, 3]);
            if (invalidDiagnostics)
            {
                File.WriteAllBytes(Path.Combine(entryDir, "diagnostics"), [3]);
            }

            var outputFiles = new CompilationOutputFiles { AssemblyPath = Temp.CreateFile().Path };
            File.WriteAllBytes(outputFiles.AssemblyPath, [4]);
            var logMessages = new List<string>();

            Assert.False(cache.TryRestoreCachedResult("Util.dll", "hash", outputFiles, "", new CollectingLogger(logMessages), s_outputTimestampUtc, out var diagnosticOutput, out var missReason));
            Assert.Equal(invalidDiagnostics ? CompilationCacheMissReason.InvalidDiagnostics : CompilationCacheMissReason.MissingOutputs, missReason);
            Assert.Null(diagnosticOutput);
            Assert.Equal([4], File.ReadAllBytes(outputFiles.AssemblyPath));
            Assert.Contains(logMessages, message => message.Contains(invalidDiagnostics ? "Cache miss because entry has invalid diagnostic data" : "Cache miss because entry is missing required output files", StringComparison.Ordinal));
        }

        [Fact]
        [WorkItem("https://github.com/dotnet/roslyn/issues/83801")]
        public void TryRestoreCachedResult_CopiesAndUpdatesOutputTimestamps()
        {
            var cacheDir = Temp.CreateDirectory().Path;
            var cache = CreateCache(cacheDir);
            var dllName = "Timestamped.dll";
            var hashKey = "timestampedhash";
            var outputDir = Temp.CreateDirectory().Path;
            var cachedTimestampUtc = s_outputTimestampUtc.AddDays(-1);

            var entryDir = Path.Combine(cacheDir, dllName, hashKey);
            Directory.CreateDirectory(entryDir);

            writeCachedFile("assembly", [1]);
            writeCachedFile("pdb", [2]);
            writeCachedFile("refassembly", [3]);
            writeCachedFile("xmldoc", [4]);
            WriteCachedDiagnostics(entryDir);

            var outputFiles = new CompilationOutputFiles
            {
                AssemblyPath = Path.Combine(outputDir, dllName),
                PdbPath = Path.Combine(outputDir, "Timestamped.pdb"),
                RefAssemblyPath = Path.Combine(outputDir, "ref", dllName),
                XmlDocPath = Path.Combine(outputDir, "Timestamped.xml"),
            };

            Directory.CreateDirectory(Path.Combine(outputDir, "ref"));

            var result = cache.TryRestoreCachedResult(dllName, hashKey, outputFiles, "", _logger, s_outputTimestampUtc, out _, out _);

            Assert.True(result);
            Assert.Equal(s_outputTimestampUtc, File.GetLastWriteTimeUtc(outputFiles.AssemblyPath));
            Assert.Equal(s_outputTimestampUtc, File.GetLastWriteTimeUtc(outputFiles.PdbPath!));
            Assert.Equal(s_outputTimestampUtc, File.GetLastWriteTimeUtc(outputFiles.RefAssemblyPath!));
            Assert.Equal(s_outputTimestampUtc, File.GetLastWriteTimeUtc(outputFiles.XmlDocPath!));

            void writeCachedFile(string fileName, byte[] contents)
            {
                var path = Path.Combine(entryDir, fileName);
                File.WriteAllBytes(path, contents);
                File.SetLastWriteTimeUtc(path, cachedTimestampUtc);
            }
        }

        [Fact]
        public void TryRestoreCachedResult_ReturnsFalse_WhenRequestedOutputFileMissingFromCache()
        {
            var cacheDir = Temp.CreateDirectory().Path;
            var cache = CreateCache(cacheDir);
            var dllName = "MyLib.dll";
            var hashKey = "assemblonly";
            var outputDir = Temp.CreateDirectory().Path;

            // Cache entry with only the assembly (no PDB).
            var entryDir = Path.Combine(cacheDir, dllName, hashKey);
            Directory.CreateDirectory(entryDir);
            File.WriteAllBytes(Path.Combine(entryDir, "assembly"), [10]);
            WriteCachedDiagnostics(entryDir);

            var outputFiles = new CompilationOutputFiles
            {
                AssemblyPath = Path.Combine(outputDir, dllName),
                PdbPath = Path.Combine(outputDir, "MyLib.pdb"),
            };

            var logMessages = new List<string>();
            var logger = new CollectingLogger(logMessages);
            var result = cache.TryRestoreCachedResult(dllName, hashKey, outputFiles, "", logger, s_outputTimestampUtc, out _, out var missReason);

            // PDB was requested but not cached — should be treated as a cache miss.
            Assert.False(result);
            Assert.Equal(CompilationCacheMissReason.MissingOutputs, missReason);
            Assert.Contains(logMessages, m => m.Contains("Cache miss because entry is missing required output files:", StringComparison.Ordinal));
        }

        [Fact]
        public void TryRestoreCachedResult_ReturnsTrue_WhenPublishedEntryIsLocked()
        {
            var cacheDir = Temp.CreateDirectory().Path;
            var cache = CreateCache(cacheDir);
            var dllName = "MyLib.dll";
            var hashKey = "locked-entry";
            var outputDir = Temp.CreateDirectory().Path;
            var logMessages = new List<string>();
            var logger = new CollectingLogger(logMessages);

            var entryDir = Path.Combine(cacheDir, dllName, hashKey);
            Directory.CreateDirectory(entryDir);
            File.WriteAllBytes(Path.Combine(entryDir, "assembly"), [1, 2, 3]);
            WriteCachedDiagnostics(entryDir);

            var outputFiles = new CompilationOutputFiles
            {
                AssemblyPath = Path.Combine(outputDir, dllName),
            };

            using var entryLock = AcquireEntryMutex(cache, dllName, hashKey);
            var result = cache.TryRestoreCachedResult(dllName, hashKey, outputFiles, "", logger, s_outputTimestampUtc, out _, out _);

            Assert.True(result);
            Assert.Equal([1, 2, 3], File.ReadAllBytes(outputFiles.AssemblyPath));
            Assert.DoesNotContain(logMessages, m => m.Contains("Cache miss because entry is being populated:", StringComparison.Ordinal));
        }

        [Fact]
        public void TryRestoreCachedResult_ReturnsFalseAndLogs_WhenMissingEntryIsLocked()
        {
            var cacheDir = Temp.CreateDirectory().Path;
            var cache = CreateCache(cacheDir);
            var dllName = "MyLib.dll";
            var hashKey = "locked-miss";
            var outputDir = Temp.CreateDirectory().Path;
            var logMessages = new List<string>();
            var logger = new CollectingLogger(logMessages);

            Directory.CreateDirectory(Path.Combine(cacheDir, dllName));

            var outputFiles = new CompilationOutputFiles
            {
                AssemblyPath = Path.Combine(outputDir, dllName),
            };

            using var entryLock = AcquireEntryMutex(cache, dllName, hashKey);
            var result = cache.TryRestoreCachedResult(dllName, hashKey, outputFiles, "", logger, s_outputTimestampUtc, out _, out var missReason);

            Assert.False(result);
            Assert.Equal(CompilationCacheMissReason.NotFound, missReason);
            Assert.False(File.Exists(outputFiles.AssemblyPath));
            Assert.Contains(logMessages, m => m.Contains("Cache miss because entry is being populated:", StringComparison.Ordinal));
        }

        [Fact]
        public void TryStoreResult_WritesAllOutputFiles()
        {
            var cacheDir = Temp.CreateDirectory().Path;
            var cache = CreateCache(cacheDir);
            var dllName = "MyLib.dll";
            var hashKey = CompilationCache.ComputeHashKey("some key");
            var deterministicKey = """{ "compilation": "data" }""";

            // Create fake output files.
            var outputDir = Temp.CreateDirectory().Path;
            var assemblyPath = Path.Combine(outputDir, dllName);
            var pdbPath = Path.Combine(outputDir, "MyLib.pdb");
            var refPath = Path.Combine(outputDir, "ref", dllName);
            var xmlPath = Path.Combine(outputDir, "MyLib.xml");
            Directory.CreateDirectory(Path.Combine(outputDir, "ref"));
            File.WriteAllBytes(assemblyPath, [10, 20, 30]);
            File.WriteAllBytes(pdbPath, [40, 50]);
            File.WriteAllBytes(refPath, [60]);
            File.WriteAllBytes(xmlPath, [70, 80, 90]);

            var outputFiles = new CompilationOutputFiles
            {
                AssemblyPath = assemblyPath,
                PdbPath = pdbPath,
                RefAssemblyPath = refPath,
                XmlDocPath = xmlPath,
            };

            cache.TryStoreResult(dllName, hashKey, outputFiles, deterministicKey, "", "", _logger);

            var entryDir = Path.Combine(cacheDir, dllName, hashKey);
            Assert.Equal([10, 20, 30], File.ReadAllBytes(Path.Combine(entryDir, "assembly")));
            Assert.Equal([40, 50], File.ReadAllBytes(Path.Combine(entryDir, "pdb")));
            Assert.Equal([60], File.ReadAllBytes(Path.Combine(entryDir, "refassembly")));
            Assert.Equal([70, 80, 90], File.ReadAllBytes(Path.Combine(entryDir, "xmldoc")));
            Assert.Equal(deterministicKey, File.ReadAllText(Path.Combine(entryDir, dllName + ".key"), Encoding.UTF8));
        }

        [Fact]
        public void TryStoreResult_SkipsOptionalFiles_WhenNotPresent()
        {
            var cacheDir = Temp.CreateDirectory().Path;
            var cache = CreateCache(cacheDir);
            var dllName = "MyLib.dll";
            var hashKey = CompilationCache.ComputeHashKey("key");

            // Only the assembly exists.
            var outputDir = Temp.CreateDirectory().Path;
            var assemblyPath = Path.Combine(outputDir, dllName);
            File.WriteAllBytes(assemblyPath, [1, 2, 3]);

            var outputFiles = new CompilationOutputFiles
            {
                AssemblyPath = assemblyPath,
                PdbPath = null,
                RefAssemblyPath = null,
                XmlDocPath = null,
            };

            cache.TryStoreResult(dllName, hashKey, outputFiles, "key", "", "", _logger);

            var entryDir = Path.Combine(cacheDir, dllName, hashKey);
            Assert.True(File.Exists(Path.Combine(entryDir, "assembly")));
            Assert.False(File.Exists(Path.Combine(entryDir, "pdb")));
            Assert.False(File.Exists(Path.Combine(entryDir, "refassembly")));
            Assert.False(File.Exists(Path.Combine(entryDir, "xmldoc")));
        }

        [Fact]
        public void TryStoreResult_DoesNotThrow_WhenAssemblyFileNotFound()
        {
            var cacheDir = Temp.CreateDirectory().Path;
            var cache = CreateCache(cacheDir);

            var outputFiles = new CompilationOutputFiles
            {
                AssemblyPath = "/nonexistent/path/Util.dll",
            };

            // No exception should escape even if the source file doesn't exist.
            cache.TryStoreResult("Util.dll", "hash", outputFiles, "key", "", "", _logger);
        }

        [Fact]
        public void TryStoreResult_SkipsEntry_WhenUserScopedMutexIsHeld()
        {
            var cacheDir = Temp.CreateDirectory().Path;
            var cache = CreateCache(cacheDir);
            var dllName = "MyLib.dll";
            var deterministicKey = "locked-store";
            var hashKey = CompilationCache.ComputeHashKey(deterministicKey);
            var assemblyPath = Path.Combine(Temp.CreateDirectory().Path, dllName);
            File.WriteAllBytes(assemblyPath, [1, 2, 3]);
            var outputFiles = new CompilationOutputFiles { AssemblyPath = assemblyPath };

            using var entryLock = AcquireEntryMutex(cache, dllName, hashKey);
            var result = cache.TryStoreResult(dllName, hashKey, outputFiles, deterministicKey, "", "", _logger);

            Assert.Equal(CompilationCacheStoreResult.SkippedRace, result);
            Assert.False(Directory.Exists(Path.Combine(cacheDir, dllName, hashKey)));
        }

        [Theory, CombinatorialData, WorkItem("https://github.com/dotnet/roslyn/issues/86198")]
        public void TryStoreResult_OnlyOneWriterStoresEntry(bool existingIncompleteEntry)
        {
            var cacheDir = Temp.CreateDirectory().Path;
            var cache = CreateCache(cacheDir);
            var dllName = "MyLib.dll";
            var hashKey = CompilationCache.ComputeHashKey("shared key");
            var deterministicKey = """{ "compilation": "data" }""";

            var outputDir = Temp.CreateDirectory().Path;
            var assemblyPath = Path.Combine(outputDir, dllName);
            File.WriteAllBytes(assemblyPath, [10, 20, 30]);

            var outputFiles = new CompilationOutputFiles
            {
                AssemblyPath = assemblyPath,
            };

            var entryDir = Path.Combine(cacheDir, dllName, hashKey);
            if (existingIncompleteEntry)
            {
                Directory.CreateDirectory(entryDir);
                File.WriteAllBytes(Path.Combine(entryDir, "assembly"), [99]);
            }

            var logger1Messages = new List<string>();
            var logger2Messages = new List<string>();
            var logger1 = new CollectingLogger(logger1Messages);
            var logger2 = new CollectingLogger(logger2Messages);

            var task1 = Task.Run(() => cache.TryStoreResult(dllName, hashKey, outputFiles, deterministicKey, "", "", logger1));
            var task2 = Task.Run(() => cache.TryStoreResult(dllName, hashKey, outputFiles, deterministicKey, "", "", logger2));
            Task.WaitAll(task1, task2);

            Assert.Contains(existingIncompleteEntry ? CompilationCacheStoreResult.ReplacedEntry : CompilationCacheStoreResult.Stored, new[] { task1.Result, task2.Result });
            Assert.Equal([10, 20, 30], File.ReadAllBytes(Path.Combine(entryDir, "assembly")));
            Assert.True(File.Exists(Path.Combine(entryDir, "diagnostics")));
            Assert.Equal(entryDir, Assert.Single(Directory.GetDirectories(Path.Combine(cacheDir, dllName))));

            var allMessages = logger1Messages.Concat(logger2Messages).ToArray();
            Assert.Equal(1, allMessages.Count(m => m.StartsWith("Cache stored:", StringComparison.Ordinal)));
            Assert.Contains(allMessages, m =>
                m.StartsWith("Cache store skipped because another writer is populating:", StringComparison.Ordinal) ||
                m.StartsWith("Cache store skipped because entry already exists:", StringComparison.Ordinal));
        }

        [Fact]
        public void RoundTrip_StoreAndRetrieve()
        {
            var cacheDir = Temp.CreateDirectory().Path;
            var cache = CreateCache(cacheDir);
            var dllName = "Round.dll";
            var deterministicKey = "the key";
            var hashKey = CompilationCache.ComputeHashKey(deterministicKey);

            var outputDir = Temp.CreateDirectory().Path;
            var assemblyPath = Path.Combine(outputDir, dllName);
            File.WriteAllBytes(assemblyPath, [0xAB, 0xCD]);

            var restoreDir = Temp.CreateDirectory().Path;
            var restoreFiles = new CompilationOutputFiles
            {
                AssemblyPath = Path.Combine(restoreDir, dllName),
            };

            // Initially no cache hit.
            Assert.False(cache.TryRestoreCachedResult(dllName, hashKey, restoreFiles, "", _logger, s_outputTimestampUtc, out _, out _));

            // Store the result.
            var storeFiles = new CompilationOutputFiles { AssemblyPath = assemblyPath };
            cache.TryStoreResult(dllName, hashKey, storeFiles, deterministicKey, "", "", _logger);

            // Now there should be a cache hit.
            Assert.True(cache.TryRestoreCachedResult(dllName, hashKey, restoreFiles, "", _logger, s_outputTimestampUtc, out _, out _));
            Assert.Equal([0xAB, 0xCD], File.ReadAllBytes(restoreFiles.AssemblyPath));
        }

        [Fact]
        public void TryStoreResult_ReturnsStored_ThenSkippedExists()
        {
            var cacheDir = Temp.CreateDirectory().Path;
            var cache = CreateCache(cacheDir);
            var dllName = "Store.dll";
            var deterministicKey = "the key";
            var hashKey = CompilationCache.ComputeHashKey(deterministicKey);

            var outputDir = Temp.CreateDirectory().Path;
            var assemblyPath = Path.Combine(outputDir, dllName);
            File.WriteAllBytes(assemblyPath, [1, 2, 3]);
            var outputFiles = new CompilationOutputFiles { AssemblyPath = assemblyPath };

            Assert.Equal(CompilationCacheStoreResult.Stored, cache.TryStoreResult(dllName, hashKey, outputFiles, deterministicKey, "", "", _logger));
            Assert.Equal(CompilationCacheStoreResult.SkippedExists, cache.TryStoreResult(dllName, hashKey, outputFiles, deterministicKey, "", "", _logger));
        }

        [Fact]
        public void TryStoreResult_ReturnsFailed_WhenAssemblyMissing()
        {
            var cacheDir = Temp.CreateDirectory().Path;
            var cache = CreateCache(cacheDir);

            var outputFiles = new CompilationOutputFiles { AssemblyPath = "/nonexistent/path/Util.dll" };

            Assert.Equal(CompilationCacheStoreResult.Failed, cache.TryStoreResult("Util.dll", "hash", outputFiles, "key", "", "", _logger));
        }

        [Theory]
        [InlineData("assembly")]
        [InlineData("pdb")]
        [InlineData("refassembly")]
        [InlineData("xmldoc")]
        [InlineData("diagnostics")]
        [WorkItem("https://github.com/dotnet/roslyn/issues/86198")]
        public void TryStoreResult_ReplacesEntryWithMissingRequiredOutput(string missingFile)
        {
            var cacheDir = Temp.CreateDirectory().Path;
            var cache = CreateCache(cacheDir);
            var outputDir = Temp.CreateDirectory().Path;
            var outputFiles = new CompilationOutputFiles
            {
                AssemblyPath = Path.Combine(outputDir, "Util.dll"),
                PdbPath = Path.Combine(outputDir, "Util.pdb"),
                RefAssemblyPath = Path.Combine(outputDir, "Util.ref.dll"),
                XmlDocPath = Path.Combine(outputDir, "Util.xml"),
            };
            File.WriteAllBytes(outputFiles.AssemblyPath, [1]);
            File.WriteAllBytes(outputFiles.PdbPath, [2]);
            File.WriteAllBytes(outputFiles.RefAssemblyPath, [3]);
            File.WriteAllBytes(outputFiles.XmlDocPath, [4]);
            var hashKey = CompilationCache.ComputeHashKey("key");
            Assert.Equal(CompilationCacheStoreResult.Stored, cache.TryStoreResult("Util.dll", hashKey, outputFiles, "key", "context", "old diagnostic", _logger));

            var entryDir = Path.Combine(cacheDir, "Util.dll", hashKey);
            File.Delete(Path.Combine(entryDir, missingFile));
            Assert.False(cache.TryRestoreCachedResult("Util.dll", hashKey, outputFiles, "context", _logger, s_outputTimestampUtc, out _, out var missReason));
            Assert.Equal(CompilationCacheMissReason.MissingOutputs, missReason);
            File.WriteAllBytes(outputFiles.AssemblyPath, [11]);
            File.WriteAllBytes(outputFiles.PdbPath, [12]);
            File.WriteAllBytes(outputFiles.RefAssemblyPath, [13]);
            File.WriteAllBytes(outputFiles.XmlDocPath, [14]);

            Assert.Equal(CompilationCacheStoreResult.ReplacedEntry, cache.TryStoreResult("Util.dll", hashKey, outputFiles, "key", "context", "new diagnostic", _logger));
            File.Delete(outputFiles.AssemblyPath);
            File.Delete(outputFiles.PdbPath);
            File.Delete(outputFiles.RefAssemblyPath);
            File.Delete(outputFiles.XmlDocPath);

            Assert.True(cache.TryRestoreCachedResult("Util.dll", hashKey, outputFiles, "context", _logger, s_outputTimestampUtc, out var diagnosticOutput, out _));
            Assert.Equal("new diagnostic", diagnosticOutput);
            Assert.Equal([11], File.ReadAllBytes(outputFiles.AssemblyPath));
            Assert.Equal([12], File.ReadAllBytes(outputFiles.PdbPath));
            Assert.Equal([13], File.ReadAllBytes(outputFiles.RefAssemblyPath));
            Assert.Equal([14], File.ReadAllBytes(outputFiles.XmlDocPath));
            Assert.Equal(entryDir, Assert.Single(Directory.GetDirectories(Path.Combine(cacheDir, "Util.dll"))));
        }

        [Theory]
        [InlineData("truncated")]
        [InlineData("trailing")]
        [InlineData("invalid-length")]
        [InlineData("negative-length")]
        [WorkItem("https://github.com/dotnet/roslyn/issues/86198")]
        public void TryStoreResult_ReplacesEntryWithMalformedDiagnostics(string corruption)
        {
            var cacheDir = Temp.CreateDirectory().Path;
            var cache = CreateCache(cacheDir);
            var outputFiles = new CompilationOutputFiles { AssemblyPath = Temp.CreateFile().Path };
            File.WriteAllBytes(outputFiles.AssemblyPath, [1]);
            Assert.Equal(CompilationCacheStoreResult.Stored, cache.TryStoreResult("Util.dll", "hash", outputFiles, "key", "context", "old diagnostic", _logger));
            var entryDir = Path.Combine(cacheDir, "Util.dll", "hash");
            var diagnosticsPath = Path.Combine(entryDir, "diagnostics");
            File.WriteAllBytes(diagnosticsPath, corruption switch
            {
                "truncated" => [3],
                "trailing" => [.. File.ReadAllBytes(diagnosticsPath), 1],
                "invalid-length" => [0x80, 0x80, 0x80, 0x80, 0x80],
                "negative-length" => [0xFF, 0xFF, 0xFF, 0xFF, 0x0F],
                _ => throw new InvalidOperationException(),
            });
            Assert.False(cache.TryRestoreCachedResult("Util.dll", "hash", outputFiles, "context", _logger, s_outputTimestampUtc, out _, out var missReason));
            Assert.Equal(CompilationCacheMissReason.InvalidDiagnostics, missReason);
            File.WriteAllBytes(outputFiles.AssemblyPath, [2]);

            Assert.Equal(CompilationCacheStoreResult.ReplacedEntry, cache.TryStoreResult("Util.dll", "hash", outputFiles, "key", "context", "new diagnostic", _logger));
            File.Delete(outputFiles.AssemblyPath);

            Assert.True(cache.TryRestoreCachedResult("Util.dll", "hash", outputFiles, "context", _logger, s_outputTimestampUtc, out var diagnosticOutput, out _));
            Assert.Equal("new diagnostic", diagnosticOutput);
            Assert.Equal([2], File.ReadAllBytes(outputFiles.AssemblyPath));
        }

        [Theory, CombinatorialData, WorkItem("https://github.com/dotnet/roslyn/issues/86198")]
        public void TryStoreResult_PreservesEntryWhenStagingFails(bool missingAssembly)
        {
            var cacheDir = Temp.CreateDirectory().Path;
            var cache = CreateCache(cacheDir);
            var outputDir = Temp.CreateDirectory().Path;
            var outputFiles = new CompilationOutputFiles
            {
                AssemblyPath = Path.Combine(outputDir, "Util.dll"),
                PdbPath = Path.Combine(outputDir, "Util.pdb"),
            };
            File.WriteAllBytes(outputFiles.AssemblyPath, [1]);
            File.WriteAllBytes(outputFiles.PdbPath, [2]);
            Assert.Equal(CompilationCacheStoreResult.Stored, cache.TryStoreResult("Util.dll", "hash", outputFiles, "key", "context", "old diagnostic", _logger));
            var entryDir = Path.Combine(cacheDir, "Util.dll", "hash");
            var originalDiagnostics = File.ReadAllBytes(Path.Combine(entryDir, "diagnostics"));
            // Make the cached entry incomplete to force a replacement attempt instead of SkippedExists.
            // The replacement will fail below; its changed assembly bytes let us detect a partial overwrite.
            File.Delete(Path.Combine(entryDir, "pdb"));
            File.WriteAllBytes(outputFiles.AssemblyPath, [3]);
            File.Delete(missingAssembly ? outputFiles.AssemblyPath : outputFiles.PdbPath);
            var messages = new List<string>();

            Assert.Equal(CompilationCacheStoreResult.Failed, cache.TryStoreResult("Util.dll", "hash", outputFiles, "key", "context", "new diagnostic", new CollectingLogger(messages)));

            Assert.Equal([1], File.ReadAllBytes(Path.Combine(entryDir, "assembly")));
            Assert.Equal(originalDiagnostics, File.ReadAllBytes(Path.Combine(entryDir, "diagnostics")));
            Assert.False(File.Exists(Path.Combine(entryDir, "pdb")));
            Assert.Equal(entryDir, Assert.Single(Directory.GetDirectories(Path.Combine(cacheDir, "Util.dll"))));
            Assert.Contains(messages, message => message.StartsWith("Cache store failed", StringComparison.Ordinal));
        }

        [Theory, CombinatorialData, WorkItem("https://github.com/dotnet/roslyn/issues/86198")]
        public void TryStoreResult_PreservesCompleteEntryAfterRestoreFailure(bool differentContext)
        {
            var cacheDir = Temp.CreateDirectory().Path;
            var cache = CreateCache(cacheDir);
            var outputFiles = new CompilationOutputFiles { AssemblyPath = Temp.CreateFile().Path };
            File.WriteAllBytes(outputFiles.AssemblyPath, [1]);
            Assert.Equal(CompilationCacheStoreResult.Stored, cache.TryStoreResult("Util.dll", "hash", outputFiles, "key", "original context", "original diagnostic", _logger));
            var context = differentContext ? "different context" : "original context";
            var restoreDir = Temp.CreateDirectory().Path;
            var restoreFiles = new CompilationOutputFiles
            {
                AssemblyPath = differentContext ? Path.Combine(restoreDir, "Util.dll") : Path.Combine(restoreDir, "missing-directory", "Util.dll"),
            };
            Assert.False(cache.TryRestoreCachedResult("Util.dll", "hash", restoreFiles, context, _logger, s_outputTimestampUtc, out _, out var missReason));
            Assert.Equal(differentContext ? CompilationCacheMissReason.DiagnosticContextMismatch : CompilationCacheMissReason.RestoreFailed, missReason);
            Assert.False(File.Exists(restoreFiles.AssemblyPath));
            File.WriteAllBytes(outputFiles.AssemblyPath, [2]);

            Assert.Equal(CompilationCacheStoreResult.SkippedExists, cache.TryStoreResult("Util.dll", "hash", outputFiles, "key", context, "new diagnostic", _logger));
            File.Delete(outputFiles.AssemblyPath);

            Assert.True(cache.TryRestoreCachedResult("Util.dll", "hash", outputFiles, "original context", _logger, s_outputTimestampUtc, out var diagnosticOutput, out _));
            Assert.Equal("original diagnostic", diagnosticOutput);
            Assert.Equal([1], File.ReadAllBytes(outputFiles.AssemblyPath));
        }

        [ConditionalFact(typeof(WindowsOnly))]
        [WorkItem("https://github.com/dotnet/roslyn/issues/86198")]
        public void TryStoreResult_ReturnsFailed_WhenDiagnosticsLocked()
        {
            var cacheDir = Temp.CreateDirectory().Path;
            var cache = CreateCache(cacheDir);
            var outputFiles = new CompilationOutputFiles { AssemblyPath = Temp.CreateFile().Path };
            File.WriteAllBytes(outputFiles.AssemblyPath, [1]);
            Assert.Equal(CompilationCacheStoreResult.Stored, cache.TryStoreResult("Util.dll", "hash", outputFiles, "key", "context", "original diagnostic", _logger));
            File.WriteAllBytes(outputFiles.AssemblyPath, [2]);
            var messages = new List<string>();

            using (File.Open(Path.Combine(cacheDir, "Util.dll", "hash", "diagnostics"), FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Assert.False(cache.TryRestoreCachedResult("Util.dll", "hash", outputFiles, "context", _logger, s_outputTimestampUtc, out _, out var missReason));
                Assert.Equal(CompilationCacheMissReason.RestoreFailed, missReason);
                Assert.Equal(CompilationCacheStoreResult.Failed, cache.TryStoreResult("Util.dll", "hash", outputFiles, "key", "context", "new diagnostic", new CollectingLogger(messages)));
            }

            Assert.Equal([2], File.ReadAllBytes(outputFiles.AssemblyPath));
            Assert.Equal(Path.Combine(cacheDir, "Util.dll", "hash"), Assert.Single(Directory.GetDirectories(Path.Combine(cacheDir, "Util.dll"))));
            Assert.Contains(messages, message => message.StartsWith("Cache store replacing incomplete or invalid entry:", StringComparison.Ordinal));
            Assert.Contains(messages, message => message.StartsWith("Cache store failed", StringComparison.Ordinal));
        }

        [Fact]
        public void CompilationCacheTelemetry_HasData_OnlyWhenStatusSet()
        {
            var telemetry = new CompilationCacheTelemetry();
            Assert.False(telemetry.HasData);

            telemetry.Status = CompilationCacheStatus.Miss;
            Assert.True(telemetry.HasData);
        }

        [Fact]
        public void CompilationCacheTelemetry_ToTelemetryEvent_MapsFields()
        {
            var telemetry = new CompilationCacheTelemetry
            {
                Status = CompilationCacheStatus.Miss,
                MissReason = CompilationCacheMissReason.DiagnosticContextMismatch,
                StoreResult = CompilationCacheStoreResult.Stored,
                CompileResult = CompilationCacheCompileResult.Succeeded,
                KeyComputeMilliseconds = 5,
                RestoreMilliseconds = 6,
                StoreMilliseconds = 7,
                CompileMilliseconds = 8,
            };

            var telemetryEvent = telemetry.ToTelemetryEvent(LanguageNames.CSharp);

            Assert.Equal(CompilationCacheTelemetry.EventName, telemetryEvent.EventName);
            Assert.Equal("miss", telemetryEvent.Properties["cachestatus"]);
            Assert.Equal("diagnosticcontextmismatch", telemetryEvent.Properties["missreason"]);
            Assert.Equal("stored", telemetryEvent.Properties["storeresult"]);
            Assert.Equal("succeeded", telemetryEvent.Properties["compileresult"]);
            Assert.Equal(LanguageNames.CSharp, telemetryEvent.Properties["language"]);
            Assert.Equal("5", telemetryEvent.Properties["keycomputems"]);
            Assert.Equal("6", telemetryEvent.Properties["restorems"]);
            Assert.Equal("7", telemetryEvent.Properties["storems"]);
            Assert.Equal("8", telemetryEvent.Properties["compilems"]);
            Assert.Equal(9, telemetryEvent.Properties.Count);
        }

        [Theory]
        [InlineData(CompilationCacheMissReason.None, null)]
        [InlineData(CompilationCacheMissReason.NotFound, "notfound")]
        [InlineData(CompilationCacheMissReason.MissingOutputs, "missingoutputs")]
        [InlineData(CompilationCacheMissReason.InvalidDiagnostics, "invaliddiagnostics")]
        [InlineData(CompilationCacheMissReason.DiagnosticContextMismatch, "diagnosticcontextmismatch")]
        [InlineData(CompilationCacheMissReason.RestoreFailed, "restorefailed")]
        internal void CompilationCacheTelemetry_ToTelemetryEvent_MapsMissReason(CompilationCacheMissReason reason, string? expectedValue)
        {
            var telemetry = new CompilationCacheTelemetry
            {
                Status = CompilationCacheStatus.Miss,
                MissReason = reason,
            };

            var telemetryEvent = telemetry.ToTelemetryEvent(LanguageNames.CSharp);

            Assert.Equal("miss", telemetryEvent.Properties["cachestatus"]);
            if (expectedValue is null)
            {
                Assert.False(telemetryEvent.Properties.ContainsKey("missreason"));
            }
            else
            {
                Assert.Equal(expectedValue, telemetryEvent.Properties["missreason"]);
            }
        }

        [Theory]
        [InlineData(CompilationCacheStoreResult.None, "none")]
        [InlineData(CompilationCacheStoreResult.Stored, "stored")]
        [InlineData(CompilationCacheStoreResult.ReplacedEntry, "replaced")]
        [InlineData(CompilationCacheStoreResult.SkippedRace, "skippedrace")]
        [InlineData(CompilationCacheStoreResult.SkippedExists, "skippedexists")]
        [InlineData(CompilationCacheStoreResult.Failed, "failed")]
        internal void CompilationCacheTelemetry_ToTelemetryEvent_MapsStoreResult(CompilationCacheStoreResult result, string expectedValue)
        {
            var telemetry = new CompilationCacheTelemetry
            {
                Status = CompilationCacheStatus.Miss,
                StoreResult = result,
            };

            var telemetryEvent = telemetry.ToTelemetryEvent(LanguageNames.CSharp);

            Assert.Equal(expectedValue, telemetryEvent.Properties["storeresult"]);
        }

        [Theory, CombinatorialData]
        public void CompilationCacheUtilities_ReportsLookupOutcome(bool differentContext)
        {
            var cache = CreateCache(Temp.CreateDirectory().Path);
            var outputDirectory = Temp.CreateDirectory().Path;
            var outputFile = Path.Combine(outputDirectory, "Util.dll");
            var sourceFile = Path.Combine(outputDirectory, "test.cs");
            var arguments = ParseArguments([$"/out:{outputFile}", "/t:library", "/deterministic", sourceFile]);
            var compilation = CSharpCompilation.Create(
                "Util",
                syntaxTrees: [CSharpSyntaxTree.ParseText("public class C { }", path: sourceFile)],
                options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, deterministic: true));
            var telemetry = new CompilationCacheTelemetry();

            Assert.Null(CompilationCacheUtilities.CheckCache(
                cache, _logger, arguments, compilation, [], [], [], [], null, CultureInfo.GetCultureInfo("en"), TextWriter.Null,
                telemetry, CancellationToken.None, out var cacheState));
            Assert.Equal("notfound", telemetry.ToTelemetryEvent(LanguageNames.CSharp).Properties["missreason"]);

            File.WriteAllBytes(outputFile, [1]);
            const string diagnosticOutput = "warning CS0618: Example warning";
            CompilationCacheUtilities.OnCompilationSucceeded(cache, _logger, arguments, cacheState, diagnosticOutput, telemetry);
            Assert.Equal(CompilationCacheStoreResult.Stored, telemetry.StoreResult);
            File.Delete(outputFile);

            var lookupTelemetry = new CompilationCacheTelemetry();
            using var output = new StringWriter();
            var exitCode = CompilationCacheUtilities.CheckCache(
                cache, _logger, arguments, compilation, [], [], [], [], null, CultureInfo.GetCultureInfo(differentContext ? "fr" : "en"), output,
                lookupTelemetry, CancellationToken.None, out _);
            var telemetryEvent = lookupTelemetry.ToTelemetryEvent(LanguageNames.CSharp);

            if (differentContext)
            {
                Assert.Null(exitCode);
                Assert.Equal("miss", telemetryEvent.Properties["cachestatus"]);
                Assert.Equal("diagnosticcontextmismatch", telemetryEvent.Properties["missreason"]);
                Assert.Equal("", output.ToString());
                Assert.False(File.Exists(outputFile));
            }
            else
            {
                Assert.Equal(CommonCompiler.Succeeded, exitCode);
                Assert.Equal("hit", telemetryEvent.Properties["cachestatus"]);
                Assert.False(telemetryEvent.Properties.ContainsKey("missreason"));
                Assert.Equal(diagnosticOutput, output.ToString());
                Assert.Equal([1], File.ReadAllBytes(outputFile));
            }
        }

        [Fact]
        public void CompilationCacheUtilities_ReusesEntryWithMappedAnalyzerConfigPaths()
        {
            var cache = CreateCache(Temp.CreateDirectory().Path);
            var outputDirectory = Temp.CreateDirectory().Path;
            var firstConfigDirectory = Temp.CreateDirectory().Path;
            var secondConfigDirectory = Temp.CreateDirectory().Path;
            var outputFile = Path.Combine(outputDirectory, "Util.dll");
            var sourceFile = Path.Combine(outputDirectory, "test.cs");
            var compilation = CSharpCompilation.Create(
                "Util",
                syntaxTrees: [CSharpSyntaxTree.ParseText("public class C { }", path: sourceFile)],
                options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, deterministic: true));
            const string configContent = "is_global = true\ncache_value = 1";
            var configText = SourceText.From(configContent);
            var firstConfigPath = Path.Combine(firstConfigDirectory, ".globalconfig");
            var secondConfigPath = Path.Combine(secondConfigDirectory, ".globalconfig");
            var firstConfig = AnalyzerConfig.Parse(configText, firstConfigPath);
            var secondConfig = AnalyzerConfig.Parse(configText, secondConfigPath);
            var firstConfigSet = AnalyzerConfigSet.Create(new[] { firstConfig });
            var secondConfigSet = AnalyzerConfigSet.Create(new[] { secondConfig });
            var firstArguments = ParseArguments([$"/out:{outputFile}", "/t:library", "/deterministic", $"/pathmap:{firstConfigDirectory}=X:\\mapped", sourceFile]);
            var telemetry = new CompilationCacheTelemetry();
            Assert.Null(CompilationCacheUtilities.CheckCache(
                cache, _logger, firstArguments, compilation, [], [], [], [firstConfig], firstConfigSet,
                CultureInfo.GetCultureInfo("en"), TextWriter.Null, telemetry, CancellationToken.None, out var firstState));
            File.WriteAllBytes(outputFile, [1]);
            CompilationCacheUtilities.OnCompilationSucceeded(cache, _logger, firstArguments, firstState, "", telemetry);
            Assert.Equal(CompilationCacheStoreResult.Stored, telemetry.StoreResult);
            File.Delete(outputFile);

            var secondArguments = ParseArguments([$"/out:{outputFile}", "/t:library", "/deterministic", $"/pathmap:{secondConfigDirectory}=X:\\mapped", sourceFile]);
            var exitCode = CompilationCacheUtilities.CheckCache(
                cache, _logger, secondArguments, compilation, [], [], [], [secondConfig], secondConfigSet,
                CultureInfo.GetCultureInfo("en"), TextWriter.Null, new CompilationCacheTelemetry(), CancellationToken.None, out var secondState);

            Assert.NotNull(firstState);
            Assert.NotNull(secondState);
            Assert.Equal(CommonCompiler.Succeeded, exitCode);
            Assert.Equal(firstState.HashKey, secondState.HashKey);
            Assert.Equal([1], File.ReadAllBytes(outputFile));
        }

        [Fact]
        public void CompilationCacheTelemetry_ToTelemetryEvent_OmitsCompileAndStore_OnHit()
        {
            var telemetry = new CompilationCacheTelemetry
            {
                Status = CompilationCacheStatus.Hit,
                MissReason = CompilationCacheMissReason.DiagnosticContextMismatch,
                StoreResult = CompilationCacheStoreResult.None,
                KeyComputeMilliseconds = 3,
                RestoreMilliseconds = 4,
                // No compilation ran and no store was attempted.
                CompileMilliseconds = null,
            };

            var telemetryEvent = telemetry.ToTelemetryEvent(LanguageNames.CSharp);

            Assert.Equal("hit", telemetryEvent.Properties["cachestatus"]);
            Assert.False(telemetryEvent.Properties.ContainsKey("missreason"));
            Assert.Equal("none", telemetryEvent.Properties["storeresult"]);
            Assert.False(telemetryEvent.Properties.ContainsKey("compileresult"));
            Assert.Equal("3", telemetryEvent.Properties["keycomputems"]);
            Assert.Equal("4", telemetryEvent.Properties["restorems"]);
            Assert.False(telemetryEvent.Properties.ContainsKey("storems"));
            Assert.False(telemetryEvent.Properties.ContainsKey("compilems"));
        }

        [Fact]
        public void CompilationCacheTelemetry_Timers_RecordElapsed()
        {
            var telemetry = new CompilationCacheTelemetry();

            telemetry.StartKeyComputeTimer();
            telemetry.StopKeyComputeTimer();
            telemetry.StartRestoreTimer();
            telemetry.StopRestoreTimer();
            telemetry.StartCompileTimer();
            telemetry.StopCompileTimer(succeeded: true);
            telemetry.StartStoreTimer();
            telemetry.StopStoreTimer();

            Assert.True(telemetry.KeyComputeMilliseconds >= 0);
            Assert.True(telemetry.RestoreMilliseconds >= 0);
            Assert.True(telemetry.CompileMilliseconds >= 0);
            Assert.Equal(CompilationCacheCompileResult.Succeeded, telemetry.CompileResult);
            Assert.True(telemetry.StoreMilliseconds >= 0);
        }

        [Fact]
        public void CompilationCacheTelemetry_CompileTimer_StopWithoutStart_IsNoOp()
        {
            var telemetry = new CompilationCacheTelemetry();

            telemetry.StopCompileTimer(succeeded: true);

            Assert.Null(telemetry.CompileMilliseconds);
            Assert.Equal(CompilationCacheCompileResult.None, telemetry.CompileResult);
        }

        [Fact]
        public void CompilationCacheTelemetry_CompileTimer_FailedCompilation_RecordsElapsedAndResult()
        {
            var telemetry = new CompilationCacheTelemetry();

            telemetry.StartCompileTimer();
            telemetry.StopCompileTimer(succeeded: false);

            Assert.True(telemetry.CompileMilliseconds >= 0);
            Assert.Equal(CompilationCacheCompileResult.Failed, telemetry.CompileResult);

            telemetry.StartKeyComputeTimer();
            telemetry.StopKeyComputeTimer();
            Assert.True(telemetry.KeyComputeMilliseconds >= 0);

            var telemetryEvent = telemetry.ToTelemetryEvent(LanguageNames.CSharp);
            Assert.Equal("failed", telemetryEvent.Properties["compileresult"]);
            Assert.True(long.Parse(telemetryEvent.Properties["compilems"]) >= 0);
        }

        [Fact]
        public void LogCacheMiss_LogsNothing_WhenNoPriorEntries()
        {
            var cacheDir = Temp.CreateDirectory().Path;
            var cache = CreateCache(cacheDir);
            var logMessages = new List<string>();
            var logger = new CollectingLogger(logMessages);

            // Should complete without error and log only the miss line.
            cache.LogCacheMiss("NewLib.dll", "newhash", "current key content", logger);

            Assert.Single(logMessages);
            Assert.Contains("Cache miss:", logMessages[0]);
        }

        [Fact]
        public void LogCacheMiss_IncludesDiff_WhenPriorEntriesExist()
        {
            var cacheDir = Temp.CreateDirectory().Path;
            var cache = CreateCache(cacheDir);

            var dllName = "Util.dll";
            var oldHashKey = "oldhash";
            var oldKeyContent = """{ "version": "1", "source": "old" }""";

            // Create an old cache entry.
            var oldEntryDir = Path.Combine(cacheDir, dllName, oldHashKey);
            Directory.CreateDirectory(oldEntryDir);
            File.WriteAllText(Path.Combine(oldEntryDir, dllName + ".key"), oldKeyContent, Encoding.UTF8);
            // Also place a fake assembly so the directory looks like a valid entry.
            File.WriteAllBytes(Path.Combine(oldEntryDir, "assembly"), [1]);

            var logMessages = new List<string>();
            var logger = new CollectingLogger(logMessages);

            var newKeyContent = """{ "version": "1", "source": "new" }""";
            cache.LogCacheMiss(dllName, "newhash", newKeyContent, logger);

            // There should be a miss line plus at least one diff line.
            Assert.True(logMessages.Count >= 2);
            Assert.Contains(logMessages, m => m.Contains("Cache miss:"));
            Assert.Contains(logMessages, m => m.Contains("diff vs entry"));
        }

        [Fact]
        public void TryRestoreCachedResult_TouchesLastUsedFile()
        {
            var cacheDir = Temp.CreateDirectory().Path;
            var cache = CreateCache(cacheDir);
            var dllName = "Tracked.dll";
            var hashKey = "tracked_hash";
            var outputDir = Temp.CreateDirectory().Path;

            var entryDir = Path.Combine(cacheDir, dllName, hashKey);
            Directory.CreateDirectory(entryDir);
            File.WriteAllBytes(Path.Combine(entryDir, "assembly"), [1, 2, 3]);
            WriteCachedDiagnostics(entryDir);

            var outputFiles = new CompilationOutputFiles
            {
                AssemblyPath = Path.Combine(outputDir, dllName),
            };

            var result = cache.TryRestoreCachedResult(dllName, hashKey, outputFiles, "", _logger, s_outputTimestampUtc, out _, out _);
            Assert.True(result);

            // The last-used file should exist after a cache hit
            var lastUsedPath = Path.Combine(entryDir, "last-used");
            Assert.True(File.Exists(lastUsedPath));
        }

        [Fact]
        public void TryStoreResult_TouchesLastUsedFile()
        {
            var cacheDir = Temp.CreateDirectory().Path;
            var cache = CreateCache(cacheDir);
            var dllName = "Stored.dll";
            var hashKey = CompilationCache.ComputeHashKey("stored key");

            var outputDir = Temp.CreateDirectory().Path;
            var assemblyPath = Path.Combine(outputDir, dllName);
            File.WriteAllBytes(assemblyPath, [10, 20]);

            var outputFiles = new CompilationOutputFiles { AssemblyPath = assemblyPath };
            cache.TryStoreResult(dllName, hashKey, outputFiles, "stored key", "", "", _logger);

            // The last-used file should exist after a store
            var entryDir = Path.Combine(cacheDir, dllName, hashKey);
            var lastUsedPath = Path.Combine(entryDir, "last-used");
            Assert.True(File.Exists(lastUsedPath));
        }

        [Fact]
        public void TryStoreResult_WritesCreatedFile()
        {
            var cacheDir = Temp.CreateDirectory().Path;
            var cache = CreateCache(cacheDir);
            var dllName = "Created.dll";
            var hashKey = CompilationCache.ComputeHashKey("created key");

            var outputDir = Temp.CreateDirectory().Path;
            var assemblyPath = Path.Combine(outputDir, dllName);
            File.WriteAllBytes(assemblyPath, [10, 20]);

            var outputFiles = new CompilationOutputFiles { AssemblyPath = assemblyPath };
            cache.TryStoreResult(dllName, hashKey, outputFiles, "created key", "", "", _logger);

            var entryDir = Path.Combine(cacheDir, dllName, hashKey);
            var createdPath = Path.Combine(entryDir, "created");
            Assert.True(File.Exists(createdPath));
            var text = File.ReadAllText(createdPath).Trim();
            Assert.True(DateTimeOffset.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var parsed));
            Assert.True(parsed <= DateTimeOffset.UtcNow);
            Assert.True(parsed > DateTimeOffset.UtcNow.AddMinutes(-1));
        }

        [Fact]
        public void GetCacheStats_CountsAllEntries()
        {
            var cacheDir = Temp.CreateDirectory().Path;
            var now = DateTimeOffset.UtcNow;

            // Create several entries
            var entry1 = Path.Combine(cacheDir, "A.dll", "hash1");
            Directory.CreateDirectory(entry1);
            File.WriteAllBytes(Path.Combine(entry1, "assembly"), [1]);
            File.WriteAllText(Path.Combine(entry1, "created"), now.AddHours(-1).ToString("O"));
            File.WriteAllText(Path.Combine(entry1, "last-used"), now.AddSeconds(1).ToString("O"));

            var entry2 = Path.Combine(cacheDir, "B.dll", "hash2");
            Directory.CreateDirectory(entry2);
            File.WriteAllBytes(Path.Combine(entry2, "assembly"), [2]);
            File.WriteAllText(Path.Combine(entry2, "created"), now.AddSeconds(1).ToString("O"));
            File.WriteAllText(Path.Combine(entry2, "last-used"), now.AddSeconds(1).ToString("O"));

            var entry3 = Path.Combine(cacheDir, "C.dll", "hash3");
            Directory.CreateDirectory(entry3);
            File.WriteAllBytes(Path.Combine(entry3, "assembly"), [3]);
            File.WriteAllText(Path.Combine(entry3, "created"), now.AddHours(-2).ToString("O"));
            File.WriteAllText(Path.Combine(entry3, "last-used"), now.AddHours(-1).ToString("O"));

            // Since = now => entry1 is a hit (created before, used after), entry2 is a store (created after), entry3 is untouched
            var stats = CompilationCache.GetCacheStats(cacheDir, now, _logger);
            Assert.Equal(1, stats.Hits);
            Assert.Equal(1, stats.Stores);
            Assert.Equal(1, stats.Untouched);
            Assert.Contains(stats.HitDetails, d => d.DllName == "A.dll");
            Assert.Contains(stats.StoreDetails, d => d.DllName == "B.dll");
        }

        [Fact]
        public void GetCacheStats_VerboseSummaryIncludesGroupedDlls()
        {
            var cacheDir = Temp.CreateDirectory().Path;
            var now = DateTimeOffset.UtcNow;

            var entry = Path.Combine(cacheDir, "MyLib.dll", "hash_abc");
            Directory.CreateDirectory(entry);
            File.WriteAllBytes(Path.Combine(entry, "assembly"), [1]);
            File.WriteAllText(Path.Combine(entry, "created"), now.AddHours(-2).ToString("O"));
            File.WriteAllText(Path.Combine(entry, "last-used"), now.ToString("O"));

            var stats = CompilationCache.GetCacheStats(cacheDir, now, _logger);
            var summary = stats.FormatSummary(cacheDir, verbosity: 1);

            Assert.Contains("Hits (reused):  1", summary);
            Assert.Contains("Hit details:", summary);
            Assert.Contains("MyLib.dll (1)", summary);
            // Verbosity 1 does not show individual hash keys
            Assert.DoesNotContain("hash_abc", summary);
        }

        [Fact]
        public void GetCacheStats_Verbosity2ShowsIndividualEntries()
        {
            var cacheDir = Temp.CreateDirectory().Path;
            var now = DateTimeOffset.UtcNow;

            var entry = Path.Combine(cacheDir, "MyLib.dll", "hash_abc");
            Directory.CreateDirectory(entry);
            File.WriteAllBytes(Path.Combine(entry, "assembly"), [1]);
            File.WriteAllText(Path.Combine(entry, "created"), now.AddHours(-2).ToString("O"));
            File.WriteAllText(Path.Combine(entry, "last-used"), now.ToString("O"));

            var stats = CompilationCache.GetCacheStats(cacheDir, now, _logger);
            var summary = stats.FormatSummary(cacheDir, verbosity: 2);

            Assert.Contains("MyLib.dll (1)", summary);
            Assert.Contains("hash_abc", summary);
            Assert.Contains("created:", summary);
            Assert.Contains("last used:", summary);
        }

        [Fact]
        public void PurgeEntries_DeletesOldEntries()
        {
            var cacheDir = Temp.CreateDirectory().Path;

            var oldEntry = Path.Combine(cacheDir, "Old.dll", "hash_old");
            Directory.CreateDirectory(oldEntry);
            File.WriteAllBytes(Path.Combine(oldEntry, "assembly"), [1, 2, 3]);
            File.WriteAllText(Path.Combine(oldEntry, "last-used"), DateTimeOffset.UtcNow.AddHours(-2).ToString("O"));

            var newEntry = Path.Combine(cacheDir, "New.dll", "hash_new");
            Directory.CreateDirectory(newEntry);
            File.WriteAllBytes(Path.Combine(newEntry, "assembly"), [4, 5, 6]);
            File.WriteAllText(Path.Combine(newEntry, "last-used"), DateTimeOffset.UtcNow.ToString("O"));

            var result = CompilationCache.PurgeEntries(cacheDir, DateTimeOffset.UtcNow.AddHours(-1), _logger);

            Assert.Contains("Deleted: 1", result);
            Assert.Contains("Kept: 1", result);
            Assert.False(Directory.Exists(oldEntry));
            Assert.True(Directory.Exists(newEntry));
        }

        [Fact]
        public void PurgeEntries_KeepsAllRecentEntries()
        {
            var cacheDir = Temp.CreateDirectory().Path;

            var entry1 = Path.Combine(cacheDir, "A.dll", "hash1");
            var entry2 = Path.Combine(cacheDir, "B.dll", "hash2");
            Directory.CreateDirectory(entry1);
            File.WriteAllBytes(Path.Combine(entry1, "assembly"), [1]);
            File.WriteAllText(Path.Combine(entry1, "last-used"), DateTimeOffset.UtcNow.ToString("O"));
            Directory.CreateDirectory(entry2);
            File.WriteAllBytes(Path.Combine(entry2, "assembly"), [2]);
            File.WriteAllText(Path.Combine(entry2, "last-used"), DateTimeOffset.UtcNow.ToString("O"));

            var result = CompilationCache.PurgeEntries(cacheDir, DateTimeOffset.UtcNow.AddHours(-1), _logger);

            Assert.Contains("Deleted: 0", result);
            Assert.Contains("Kept: 2", result);
            Assert.True(Directory.Exists(entry1));
            Assert.True(Directory.Exists(entry2));
        }

        [Fact]
        public void PurgeEntries_RemovesEmptyDllDirectories()
        {
            var cacheDir = Temp.CreateDirectory().Path;

            var dllDir = Path.Combine(cacheDir, "Orphan.dll");
            var entryDir = Path.Combine(dllDir, "hash_orphan");
            Directory.CreateDirectory(entryDir);
            File.WriteAllBytes(Path.Combine(entryDir, "assembly"), [1]);
            File.WriteAllText(Path.Combine(entryDir, "last-used"), DateTimeOffset.UtcNow.AddHours(-2).ToString("O"));

            var result = CompilationCache.PurgeEntries(cacheDir, DateTimeOffset.UtcNow.AddHours(-1), _logger);

            Assert.Contains("Deleted: 1", result);
            Assert.False(Directory.Exists(dllDir), "Empty DLL directory should be removed");
        }

        [Fact]
        public void PurgeEntries_SkipsStagingDirectories()
        {
            var cacheDir = Temp.CreateDirectory().Path;

            var dllDir = Path.Combine(cacheDir, "Lib.dll");
            var stagingDir = Path.Combine(dllDir, "somehash.abc123.tmp");
            Directory.CreateDirectory(stagingDir);

            var usedDir = Path.Combine(dllDir, "hash_used");
            Directory.CreateDirectory(usedDir);
            File.WriteAllBytes(Path.Combine(usedDir, "assembly"), [1]);
            File.WriteAllText(Path.Combine(usedDir, "last-used"), DateTimeOffset.UtcNow.ToString("O"));

            var result = CompilationCache.PurgeEntries(cacheDir, DateTimeOffset.UtcNow.AddHours(-1), _logger);

            Assert.Contains("Deleted: 0", result);
            Assert.True(Directory.Exists(stagingDir), "Staging directories should not be deleted");
        }

        [Fact]
        public void PurgeEntries_HandlesMixedOldAndNewEntries()
        {
            var cacheDir = Temp.CreateDirectory().Path;

            var dllDir = Path.Combine(cacheDir, "Lib.dll");
            var oldEntry = Path.Combine(dllDir, "hash_old");
            Directory.CreateDirectory(oldEntry);
            File.WriteAllBytes(Path.Combine(oldEntry, "assembly"), [1]);
            File.WriteAllText(Path.Combine(oldEntry, "last-used"), DateTimeOffset.UtcNow.AddHours(-2).ToString("O"));

            var newEntry = Path.Combine(dllDir, "hash_current");
            Directory.CreateDirectory(newEntry);
            File.WriteAllBytes(Path.Combine(newEntry, "assembly"), [2]);
            File.WriteAllText(Path.Combine(newEntry, "last-used"), DateTimeOffset.UtcNow.ToString("O"));

            var result = CompilationCache.PurgeEntries(cacheDir, DateTimeOffset.UtcNow.AddHours(-1), _logger);

            Assert.Contains("Deleted: 1", result);
            Assert.Contains("Kept: 1", result);
            Assert.True(Directory.Exists(newEntry));
            Assert.False(Directory.Exists(oldEntry));
            Assert.True(Directory.Exists(dllDir));
        }

        [Fact]
        public void GetDeterministicKey_DiffersWithSourceLink()
        {
            var compilation = CSharpCompilation.Create(
                "TestAssembly",
                [CSharpSyntaxTree.ParseText("class C { }")],
                [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)],
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, deterministic: true));

            var emitOptions = new EmitOptions();

            var keyWithoutSourceLink = compilation.GetDeterministicKey(
                emitOptions: emitOptions,
                sourceLinkStream: null);

            using var sourceLinkStream = new MemoryStream("""{ "documents": { "*": "https://example.com/*" } }"""u8.ToArray());
            var keyWithSourceLink = compilation.GetDeterministicKey(
                emitOptions: emitOptions,
                sourceLinkStream: sourceLinkStream);

            Assert.NotEqual(keyWithoutSourceLink, keyWithSourceLink);
        }

        [Fact]
        public void GetDeterministicKey_DiffersWithDifferentSourceLinkContent()
        {
            var compilation = CSharpCompilation.Create(
                "TestAssembly",
                [CSharpSyntaxTree.ParseText("class C { }")],
                [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)],
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, deterministic: true));

            var emitOptions = new EmitOptions();

            using var sourceLinkStreamA = new MemoryStream("""{ "documents": { "*": "https://a.com/*" } }"""u8.ToArray());
            var keyA = compilation.GetDeterministicKey(
                emitOptions: emitOptions,
                sourceLinkStream: sourceLinkStreamA);

            using var sourceLinkStreamB = new MemoryStream("""{ "documents": { "*": "https://b.com/*" } }"""u8.ToArray());
            var keyB = compilation.GetDeterministicKey(
                emitOptions: emitOptions,
                sourceLinkStream: sourceLinkStreamB);

            Assert.NotEqual(keyA, keyB);
        }

        private static void WriteCachedDiagnostics(string entryDirectory, string context = "", string output = "")
        {
            using var stream = File.Create(Path.Combine(entryDirectory, "diagnostics"));
            using var writer = new BinaryWriter(stream, Encoding.UTF8);
            writer.Write(context);
            writer.Write(output);
        }

        private static CompilationCache CreateCache(string cachePath)
        {
            return CompilationCache.TryCreate(
                ParseArguments([$"/features:{Feature.UseGlobalCache}={cachePath}", "test.cs"]),
                EmptyCompilerServerLogger.Instance)
                ?? throw new InvalidOperationException("Failed to create cache");
        }

        private static CommandLineArguments ParseArguments(string[] args)
            => CSharpCommandLineParser.Default.Parse(args, baseDirectory: Directory.GetCurrentDirectory(), sdkDirectory: null, additionalReferenceDirectories: null);

        private static IDisposable AcquireEntryMutex(CompilationCache cache, string dllName, string hashKey)
            => new NamedMutexLease(cache.GetCacheEntryMutexName(dllName, hashKey));

        private sealed class NamedMutexLease : IDisposable
        {
            private readonly ManualResetEventSlim _acquired = new(initialState: false);
            private readonly ManualResetEventSlim _release = new(initialState: false);
            private readonly Thread _thread;
            private Exception? _exception;

            internal NamedMutexLease(string mutexName)
            {
                _thread = new Thread(() =>
                {
                    try
                    {
                        using var mutex = new ServerNamedMutex(mutexName, out var createdNew);
                        if (!createdNew && !mutex.TryLock(timeoutMs: Timeout.Infinite))
                        {
                            throw new InvalidOperationException("Failed to acquire named mutex.");
                        }

                        _acquired.Set();
                        _release.Wait();
                    }
                    catch (Exception ex)
                    {
                        _exception = ex;
                        _acquired.Set();
                    }
                })
                {
                    IsBackground = true,
                };

                _thread.Start();
                _acquired.Wait();

                if (_exception is not null)
                {
                    _release.Set();
                    _thread.Join();
                    throw new InvalidOperationException("Failed to acquire named mutex for test.", _exception);
                }
            }

            public void Dispose()
            {
                _release.Set();
                _thread.Join();
                _acquired.Dispose();
                _release.Dispose();
            }
        }

        private sealed class CollectingLogger : ICompilerServerLogger
        {
            private readonly List<string> _messages;

            public CollectingLogger(List<string> messages) => _messages = messages;

            public bool IsEnabled(CompilerServerLogKind kind) => true;

            public void Log(CompilerServerLogKind kind, string message) => _messages.Add(message);
        }
    }
}
