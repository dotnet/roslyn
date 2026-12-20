// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable disable

using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Runtime.InteropServices;
using Microsoft.CodeAnalysis.Text;
using Roslyn.Test.Utilities;
using ILAssembler = Microsoft.DotNet.ILAssembler;

namespace Microsoft.CodeAnalysis.Test.Utilities
{
    public static class IlasmUtilities
    {
        private static string GetArchitecture()
        {
#if NET8_0_OR_GREATER
            return RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
#else
            return "x64";
#endif
        }

        public static readonly string Architecture = GetArchitecture();

        private static string GetIlasmPath()
        {
            if (ExecutionConditionUtil.IsWindowsDesktop)
            {
                // The desktop ilasm is still necessary because a number of our tests depend on being able to 
                // emit PDB files for net modules. That feature is not available on coreclr ilasm.
                return Path.Combine(
                    Path.GetDirectoryName(RuntimeUtilities.GetAssemblyLocation(typeof(object))),
                    "ilasm.exe");
            }

            var ilasmExeName = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "ilasm.exe" : "ilasm";
            var directory = Path.GetDirectoryName(RuntimeUtilities.GetAssemblyLocation(typeof(RuntimeUtilities)));
            string ridName;
            if (ExecutionConditionUtil.IsWindows)
            {
                ridName = "win-x64";
            }
            else if (ExecutionConditionUtil.IsMacOS)
            {
                ridName = "osx-x64";
            }
            else if (ExecutionConditionUtil.IsLinux)
            {
                ridName = $"linux-{GetArchitecture()}";
            }
            else
            {
                throw new PlatformNotSupportedException("Runtime platform not supported for testing");
            }

            return Path.Combine(directory, "runtimes", ridName, "native", ilasmExeName);
        }

        private static string GetAssemblyPath()
            => Path.Combine(TempRoot.Root, $"_{Guid.NewGuid()}.dll");

        internal static ImmutableArray<byte> AssembleImage(string declarations, bool appendDefaultHeader = true, string expectedILErrors = "")
            => Assemble(declarations, appendDefaultHeader, includePdb: false, autoInherit: true, expectedILErrors).Assembly;

        internal static (ImmutableArray<byte> Assembly, ImmutableArray<byte> Pdb) Assemble(string declarations, bool appendDefaultHeader, bool includePdb, bool autoInherit, string expectedILErrors = "")
        {
            if (declarations == null)
                throw new ArgumentNullException(nameof(declarations));

            var assemblyPath = GetAssemblyPath();
            var sourceFileName = Path.GetFileNameWithoutExtension(assemblyPath);
            string completeIL;
            if (appendDefaultHeader)
            {
                const string corLibName = "mscorlib";
                const string corLibVersion = "4:0:0:0";
                const string corLibKey = "B7 7A 5C 56 19 34 E0 89";

                completeIL =
$@".assembly '{sourceFileName}' {{}}

.assembly extern {corLibName}
{{
  .publickeytoken = ({corLibKey})
  .ver {corLibVersion}
}}

{declarations}";
            }
            else
            {
                completeIL = declarations.Replace("<<GeneratedFileName>>", sourceFileName);
            }

            var emitPdb = includePdb && !MonoHelpers.IsRunningOnMono();
            var options = new ILAssembler.Options
            {
                Dll = true,
                NoAutoInherit = !autoInherit,
                ErrorTolerant = true,
                OutputFileName = Path.GetFileName(assemblyPath),
                Pdb = emitPdb,
                PdbFilePath = emitPdb ? Path.ChangeExtension(assemblyPath, "pdb") : null,
            };

            var sourceText = new ILAssembler.SourceText(completeIL, Path.ChangeExtension(assemblyPath, "il"));
            var (diagnostics, result) = new ILAssembler.DocumentCompiler().Compile(
                sourceText,
                path => new ILAssembler.SourceText(File.ReadAllText(path), path),
                path => File.Exists(path) ? File.ReadAllBytes(path) : null,
                options);

            if (result == null)
            {
                var diagnosticText = string.Join(Environment.NewLine, diagnostics.Select(diagnostic => $"{diagnostic.Location}: {diagnostic.Severity} {diagnostic.Id}: {diagnostic.Message}"));
                throw new ArgumentException(
                    "The provided IL cannot be compiled." + Environment.NewLine +
                    (diagnosticText.Length > 0 ? diagnosticText : "No compilation result was produced."),
                    nameof(declarations));
            }

            var actualErrors = string.Join("\n", diagnostics
                .Where(diagnostic => diagnostic.Severity == ILAssembler.DiagnosticSeverity.Error)
                .Select(diagnostic =>
                {
                    var source = SourceText.From(diagnostic.Location.Source.Text);
                    var position = source.Lines.GetLinePosition(Math.Min(diagnostic.Location.Span.Start, source.Length));
                    return $"({position.Line + 1},{position.Character + 1}): {diagnostic.Id}: {diagnostic.Message}";
                }));
            AssertEx.AssertEqualToleratingWhitespaceDifferences(expectedILErrors ?? "", actualErrors);

            var imageBuilder = new BlobBuilder();
            result.Serialize(imageBuilder);
            if (emitPdb && !result.PortablePdb.HasValue)
            {
                throw new InvalidOperationException("The IL assembler did not produce the requested PDB.");
            }

            return (imageBuilder.ToImmutableArray(), emitPdb ? result.PortablePdb.Value : default);
        }
    }
}
