// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using Xunit;

namespace APISamples
{
    public class Compilations
    {
        [Fact]
        public void EndToEndCompileAndRun()
        {
            string expression = "6 * 7";
            string text = @"public class Calculator
{
    public static object Evaluate()
    {
        return $;
    } 
}".Replace("$", expression);

            SyntaxTree tree = SyntaxFactory.ParseSyntaxTree(text, cancellationToken: TestContext.Current.CancellationToken);
            CSharpCompilation compilation = CSharpCompilation.Create(
                "calc.dll",
                options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary),
                syntaxTrees: new[] { tree },
                references: new[] { MetadataReference.CreateFromFile(typeof(object).Assembly.Location) });

            Assembly compiledAssembly;
            using (MemoryStream stream = new MemoryStream())
            {
                Microsoft.CodeAnalysis.Emit.EmitResult compileResult = compilation.Emit(stream, cancellationToken: TestContext.Current.CancellationToken);
                compiledAssembly = Assembly.Load(stream.GetBuffer());
            }

            Type calculator = compiledAssembly.GetType("Calculator");
            MethodInfo evaluate = calculator.GetMethod("Evaluate");
            string answer = evaluate.Invoke(null, null).ToString();

            Assert.Equal("42", answer);
        }

        [Fact]
        public void GetErrorsAndWarnings()
        {
            string text = @"class Program
{
    static int Main(string[] args)
    {
    }
}";
            SyntaxTree tree = SyntaxFactory.ParseSyntaxTree(text, cancellationToken: TestContext.Current.CancellationToken);
            CSharpCompilation compilation = CSharpCompilation
                .Create("program.exe")
                .AddSyntaxTrees(tree)
                .AddReferences(MetadataReference.CreateFromFile(typeof(object).Assembly.Location));
            IEnumerable<Diagnostic> errorsAndWarnings = compilation.GetDiagnostics(TestContext.Current.CancellationToken);
            Assert.Single(errorsAndWarnings);
            Diagnostic error = errorsAndWarnings.First();
            Assert.Equal(
                "'Program.Main(string[])': not all code paths return a value",
                error.GetMessage(CultureInfo.InvariantCulture));
            Location errorLocation = error.Location;
            Assert.Equal(4, error.Location.SourceSpan.Length);
            SourceText programText = errorLocation.SourceTree.GetText(TestContext.Current.CancellationToken);
            Assert.Equal("Main", programText.ToString(errorLocation.SourceSpan));
            FileLinePositionSpan span = error.Location.GetLineSpan();
            Assert.Equal(15, span.StartLinePosition.Character);
            Assert.Equal(2, span.StartLinePosition.Line);
        }
    }
}
