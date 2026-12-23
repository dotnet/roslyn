// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.IO;
using System.Linq;
using System.Text;
using Basic.Reference.Assemblies;
using BenchmarkDotNet.Attributes;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace Benchmarks;

/// <summary>
/// Benchmarks requests for the diagnostics of single trees, for which the CLS compliance and documentation comment checks are
/// limited to the declarations of the tree, and a build, for which they are not.
/// </summary>
/// <seealso href="https://github.com/dotnet/roslyn/issues/86951"/>
[MemoryDiagnoser]
public class FilterTreeBenchmarks
{
    private SyntaxTree[] _trees = null!;
    private CSharpCompilation _compilation = null!;

    [Params(100, 1000, 3000)]
    public int TreeCount { get; set; }

    /// <summary>
    /// Whether the assembly is marked as CLS compliant, which enables more checks.
    /// </summary>
    [Params(false, true)]
    public bool ClsCompliant { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _trees = Enumerable.Range(0, TreeCount).Select(i => Parse($$"""
            {{(ClsCompliant && i == 0 ? "[assembly: System.CLSCompliant(true)]" : "")}}
            namespace Company.Product.Area{{i % 20}}.Feature{{i % 200}};

            public class C{{i}}
            {
                public int P { get; set; }
                public string M(int p) => p.ToString();
            }

            public interface I{{i}} { }
            """, $"{i}.cs")).ToArray();
        _compilation = CreateCompilation(_trees);
    }

    internal static SyntaxTree Parse(string source, string path)
        => CSharpSyntaxTree.ParseText(SourceText.From(source), path: path);

    internal static CSharpCompilation CreateCompilation(params SyntaxTree[] trees)
    {
        var compilation = CSharpCompilation.Create(
            "BenchmarkAssembly",
            trees,
            Net90.References.All,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var diagnostics = compilation.GetDiagnostics();
        if (!diagnostics.IsEmpty)
        {
            throw new Exception("Compilation failed: " + string.Join(Environment.NewLine, diagnostics));
        }

        return compilation;
    }

    /// <summary>
    /// Includes the CLS compliance checks.
    /// </summary>
    [Benchmark]
    public int DeclarationDiagnosticsOfAllTrees()
    {
        var count = 0;
        foreach (var tree in _trees)
        {
            count += _compilation.GetSemanticModel(tree).GetDeclarationDiagnostics().Length;
        }

        return count;
    }

    /// <summary>
    /// Includes the documentation comment checks.
    /// </summary>
    [Benchmark]
    public int MethodBodyDiagnosticsOfAllTrees()
    {
        var count = 0;
        foreach (var tree in _trees)
        {
            count += _compilation.GetSemanticModel(tree).GetMethodBodyDiagnostics().Length;
        }

        return count;
    }

    [Benchmark]
    public object Emit()
    {
        var stream = new MemoryStream();
        var result = _compilation.Clone().Emit(stream);
        if (!result.Success)
        {
            throw new Exception("Compilation failed: " + string.Join(Environment.NewLine, result.Diagnostics));
        }

        return stream;
    }
}

/// <summary>
/// Benchmarks the worst case for finding symbols by the declarations of a tree: a tree with all declarations of the compilation.
/// </summary>
[MemoryDiagnoser]
public class FilterTreeSingleTreeBenchmarks
{
    private CSharpCompilation _compilation = null!;

    /// <summary>
    /// The number of namespaces that the types are distributed to.
    /// </summary>
    [Params(1, 5000)]
    public int NamespaceCount { get; set; }

    [Params(5000)]
    public int TypeCount { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        var source = new StringBuilder();
        for (int i = 0; i < TypeCount; i++)
        {
            source.AppendLine($"namespace N{i % NamespaceCount} {{ public class C{i} {{ }} }}");
        }

        _compilation = FilterTreeBenchmarks.CreateCompilation(FilterTreeBenchmarks.Parse(source.ToString(), "0.cs"));
    }

    [Benchmark]
    public object DeclarationDiagnostics() => _compilation.GetSemanticModel(_compilation.SyntaxTrees[0]).GetDeclarationDiagnostics();
}
