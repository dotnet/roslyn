// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable disable

using System;
using System.Collections.Generic;
using System.Linq;
using Basic.Reference.Assemblies;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Diagnosers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace Benchmarks;

/// <summary>
/// Benchmarks binding against extensions.
/// </summary>
[MemoryDiagnoser]
[EventPipeProfiler(EventPipeProfile.GcVerbose)]
public partial class ExtensionsBenchmarks
{
    private const int TypeCount1 = 100;
    private const int TypeCount2 = 1000;

    private CSharpCompilationReference _library1;
    private string _consumerSource1;

    [GlobalSetup]
    public void Setup()
    {
        var source1 = @"
#nullable disable

using System;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;

";

        for (int i = 0; i < TypeCount1; i++)
        {
            var sourceM = $$$"""
public sealed class M{{{i}}} { }
public sealed class M{{{i}}}Read { public int Id { get; set; } }

public static class M{{{i}}}Access
{
    extension(M{{{i}}})
    {
        public static IQueryable<TResult> Select<TResult>(Expression<Func<M{{{i}}}Read, TResult>> selector) => throw null!;
        public static Task<T> Query<T>(Func<IQueryable<M{{{i}}}Read>, CancellationToken, Task<T>> query, CancellationToken ct = default) => throw null!;
    }
}
""";
            source1 += sourceM;
        }

        var sourceText = SourceText.From(source1);
        var syntaxTree = CSharpSyntaxTree.ParseText(sourceText);
        var compilation = CSharpCompilation.Create(
            "Library",
            [syntaxTree],
            Net90.References.All,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var diagnostics = compilation.GetDiagnostics(CompilationStage.Declare, includeEarlierStages: true, null, default);
        if (!diagnostics.IsEmpty)
        {
            throw new Exception("Compilation failed: " + string.Join(Environment.NewLine, diagnostics));
        }

        _library1 = new CSharpCompilationReference(compilation);

        _consumerSource1 = @"
#nullable disable

using System.Threading.Tasks;
using System.Linq;

static class Test
{
#pragma warning disable CS9236 // Compiling requires binding the lambda expression at least 100 times. Consider declaring the lambda expression with explicit parameter types, or if the containing method call is generic, consider using explicit type arguments.
    static object A() => M0.Query((q, ct) =>
        Task.FromResult(q.Where(s => s.Id > 0).GroupBy(s => s.Id).Select(g => g.Count()).ToList()));
#pragma warning restore CS9236
}
";

        var source21 = @"
#nullable disable

";

        for (int i = 0; i < TypeCount2; i++)
        {
            var sourceM = $$$"""
public class C{{{i}}} { }
public static class X{{{i}}} { extension(C{{{i}}} c) { public void M() { } } }
""";
            source21 += sourceM;
        }

        sourceText = SourceText.From(source21);
        syntaxTree = CSharpSyntaxTree.ParseText(sourceText);
        compilation = CSharpCompilation.Create(
            "Library",
            [syntaxTree],
            Net90.References.All,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        diagnostics = compilation.GetDiagnostics(CompilationStage.Declare, includeEarlierStages: true, null, default);
        if (!diagnostics.IsEmpty)
        {
            throw new Exception("Compilation failed: " + string.Join(Environment.NewLine, diagnostics));
        }
    }

    [Benchmark]
    public void CompileScenario1()
    {
        Compile(_consumerSource1, _library1);
    }

    private static void Compile(string consumerSource, CSharpCompilationReference library)
    {
        var sourceText = SourceText.From(consumerSource);
        var syntaxTree = CSharpSyntaxTree.ParseText(sourceText);
        var compilation = CSharpCompilation.Create(
            "BenchmarkAssembly",
            [syntaxTree],
            ((IEnumerable<MetadataReference>)Net90.References.All).Append(library),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var diagnostics = compilation.GetDiagnostics(CompilationStage.Compile, includeEarlierStages: true, null, default);
        if (!diagnostics.IsEmpty)
        {
            throw new Exception("Compilation failed: " + string.Join(Environment.NewLine, diagnostics));
        }
    }
}
