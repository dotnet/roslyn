// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.IO;
using System.Linq;
using Basic.Reference.Assemblies;
using BenchmarkDotNet.Attributes;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Benchmarks;

/// <summary>
/// Benchmarks consumers that never ask for the diagnostics of a single tree, such as a command line build.
/// </summary>
/// <seealso href="https://github.com/dotnet/roslyn/issues/86951"/>
[MemoryDiagnoser]
public class CompilationDeclarationDiagnosticsBenchmarks
{
    private SyntaxTree[] _trees = null!;

    [Params(100, 1000, 3000)]
    public int TreeCount { get; set; }

    [GlobalSetup]
    public void Setup() => _trees = CreateTrees(TreeCount);

    [Benchmark]
    public object GetDeclarationDiagnostics() => CreateCompilation(_trees).GetDeclarationDiagnostics();

    [Benchmark]
    public object Emit()
    {
        var stream = new MemoryStream();
        var result = CreateCompilation(_trees).Emit(stream);
        if (!result.Success)
        {
            throw new Exception("Compilation failed: " + string.Join(Environment.NewLine, result.Diagnostics));
        }

        return stream;
    }

    internal static CSharpCompilation CreateCompilation(SyntaxTree[] trees)
        => CSharpCompilation.Create(
            "BenchmarkAssembly",
            trees,
            Net90.References.All,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

    /// <summary>
    /// Creates trees with types that have attributes and are used in the declarations of other trees. Whether such a type
    /// is obsolete is often not known yet when its use is bound, which leaves void entries in the declaration diagnostic bag.
    /// </summary>
    internal static SyntaxTree[] CreateTrees(int count)
        => Enumerable.Range(0, count).Select(i => CSharpSyntaxTree.ParseText(SourceText.From($$"""
            using System;
            using System.Collections.Generic;

            namespace N{{i % 50}};

            [Serializable]
            public class C{{i}}
            {
                public N{{(i + 1) % count % 50}}.C{{(i + 1) % count}} P1 { get; set; }
                public N{{(i + 7) % count % 50}}.C{{(i + 7) % count}} P2 { get; set; }

                public List<N{{(i + 13) % count % 50}}.C{{(i + 13) % count}}> M(N{{(i + 29) % count % 50}}.C{{(i + 29) % count}} p)
                {
                    var result = new List<N{{(i + 13) % count % 50}}.C{{(i + 13) % count}}>();
                    if (p != null && P1 != null)
                    {
                        result.Add(new N{{(i + 13) % count % 50}}.C{{(i + 13) % count}}());
                    }

                    return result;
                }
            }
            """), path: $"{i}.cs")).ToArray();
}

/// <summary>
/// Benchmarks requests for the diagnostics of single trees, as made by analyzers such as IDE0005.
/// </summary>
/// <seealso href="https://github.com/dotnet/roslyn/issues/86951"/>
[MemoryDiagnoser]
public class SemanticModelDeclarationDiagnosticsBenchmarks
{
    private SyntaxTree[] _trees = null!;
    private Diagnostic[] _lateDiagnostics = null!;
    private CSharpCompilation _compilation = null!;

    [Params(100, 1000, 3000)]
    public int TreeCount { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _trees = CompilationDeclarationDiagnosticsBenchmarks.CreateTrees(TreeCount);
        _lateDiagnostics = _trees.Select(tree => (Diagnostic)new CSDiagnostic(
            new CSDiagnosticInfo(ErrorCode.WRN_UnreferencedField, "Late"),
            tree.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>().Single().Identifier.GetLocation())).ToArray();

        SetupCompleted();
        if (!_compilation.DeclarationDiagnostics.AsEnumerableWithoutResolution().Any(d => d.Severity == InternalDiagnosticSeverity.Void))
        {
            throw new Exception("Expected void entries in the declaration diagnostic bag.");
        }

        Console.WriteLine($"// Declaration diagnostic bag: {_compilation.DeclarationDiagnostics.Count} entries");
    }

    [IterationSetup(Targets = [nameof(AllTreesDeclarationDiagnostics), nameof(AllTreesDiagnostics), nameof(SingleTree), nameof(AllTreesWithLateDiagnostics)])]
    public void SetupCompleted()
    {
        _compilation = CompilationDeclarationDiagnosticsBenchmarks.CreateCompilation(_trees);
        _compilation.GetDeclarationDiagnostics();
    }

    [IterationSetup(Target = nameof(SingleTreeOfNewCompilation))]
    public void SetupNew()
        => _compilation = CompilationDeclarationDiagnosticsBenchmarks.CreateCompilation(_trees);

    [Benchmark]
    public int AllTreesDeclarationDiagnostics()
    {
        var count = 0;
        foreach (var tree in _trees)
        {
            count += _compilation.GetSemanticModel(tree).GetDeclarationDiagnostics().Length;
        }

        return count;
    }

    /// <summary>
    /// The request made by IDE0005, which also binds method bodies.
    /// </summary>
    [Benchmark]
    public int AllTreesDiagnostics()
    {
        var count = 0;
        foreach (var tree in _trees)
        {
            count += _compilation.GetSemanticModel(tree).GetDiagnostics().Length;
        }

        return count;
    }

    /// <summary>
    /// The cost of a request that cannot share its work with requests for other trees.
    /// </summary>
    [Benchmark]
    public object SingleTree() => _compilation.GetSemanticModel(_trees[0]).GetDeclarationDiagnostics();

    /// <summary>
    /// The worst case for caching: declaration diagnostics are added between requests, see https://github.com/dotnet/roslyn/issues/846.
    /// </summary>
    [Benchmark]
    public int AllTreesWithLateDiagnostics()
    {
        var count = 0;
        for (int i = 0; i < _trees.Length; i++)
        {
            _compilation.DeclarationDiagnostics.Add(_lateDiagnostics[i]);
            count += _compilation.GetSemanticModel(_trees[i]).GetDeclarationDiagnostics().Length;
        }

        return count;
    }

    /// <summary>
    /// A request for a tree of a compilation whose declaration diagnostics have not been completed.
    /// </summary>
    [Benchmark]
    public object SingleTreeOfNewCompilation() => _compilation.GetSemanticModel(_trees[0]).GetDeclarationDiagnostics();
}
