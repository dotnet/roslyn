// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable disable

using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.CSharp.UnitTests;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Xunit;
using Roslyn.Test.Utilities;

namespace Microsoft.CodeAnalysis.CSharp.Semantic.UnitTests.Semantics
{
    public class PropertyAccessTests : CompilingTestBase
    {
        [Fact]
        [WorkItem(1140706, "http://vstfdevdiv:8080/DevDiv2/DevDiv/_workitems/edit/1140706")]
        public void SetArrayLength()
        {
            var text =
@"class Test
{
    void M()
    {
        int[] arr = { 1 };
        arr.Length = 0;
    }
}";
            var comp = CreateEmptyCompilation(
                source: new[] { Parse(text) },
                references: new[] { AacorlibRef });

            comp.VerifyEmitDiagnostics();
        }

        [Fact]
        [WorkItem("https://github.com/dotnet/roslyn/issues/86974")]
        public void GetDeclaredSymbol_Accessors_PropertiesEventsIndexersAndPartialProperties()
        {
            var text = """
using System;

interface I { int P { get; set; } }

partial class C : I
{
    public int AutoProp { get; init; }
    public int ExprProp => 1;
    public int this[int i] { get => i; set { } }
    public event EventHandler CustomEvent { add { } remove { } }
    int I.P { get => 0; set { } }
    public partial int PartialProp { get; set; }
}

partial class C
{
    public partial int PartialProp { get => 1; set { } }
}

namespace System.Runtime.CompilerServices
{
    internal static class IsExternalInit { }
}
""";
            var comp = CreateCompilation(text);
            comp.VerifyDiagnostics();

            var tree = comp.SyntaxTrees[0];
            var model = comp.GetSemanticModel(tree);
            var root = tree.GetRoot();

            var accessors = root.DescendantNodes().OfType<AccessorDeclarationSyntax>().ToArray();
            Assert.Equal(14, accessors.Length);
            Assert.All(accessors, a => Assert.NotNull(model.GetDeclaredSymbol(a)));

            var properties = root.DescendantNodes().OfType<PropertyDeclarationSyntax>().ToArray();
            Assert.Equal(6, properties.Length);
            Assert.All(properties, p => Assert.NotNull(model.GetDeclaredSymbol(p)));
        }
    }
}
