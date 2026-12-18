// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace APISamples
{
    public class SyntaxTrees
    {
        [Fact]
        public void FindNodeUsingMembers()
        {
            string text = "class C { void M(int i) { } }";
            SyntaxTree tree = SyntaxFactory.ParseSyntaxTree(text, cancellationToken: TestContext.Current.CancellationToken);
            CompilationUnitSyntax compilationUnit = (CompilationUnitSyntax)tree.GetRoot(TestContext.Current.CancellationToken);
            TypeDeclarationSyntax typeDeclaration = (TypeDeclarationSyntax)compilationUnit.Members[0];
            MethodDeclarationSyntax methodDeclaration = (MethodDeclarationSyntax)typeDeclaration.Members[0];
            ParameterSyntax parameter = methodDeclaration.ParameterList.Parameters[0];
            SyntaxToken parameterName = parameter.Identifier;
            Assert.Equal("i", parameterName.ValueText);
        }

        [Fact]
        public void FindNodeUsingQuery()
        {
            string text = "class C { void M(int i) { } }";
            SyntaxNode root = SyntaxFactory.ParseCompilationUnit(text);
            ParameterSyntax parameterDeclaration = root
                .DescendantNodes()
                .OfType<ParameterSyntax>()
                .First();
            Assert.Equal("i", parameterDeclaration.Identifier.ValueText);
        }

        [Fact]
        public void UpdateNode()
        {
            string text = "class C { void M() { } }";
            SyntaxTree tree = SyntaxFactory.ParseSyntaxTree(text, cancellationToken: TestContext.Current.CancellationToken);
            CompilationUnitSyntax root = (CompilationUnitSyntax)tree.GetRoot(TestContext.Current.CancellationToken);
            MethodDeclarationSyntax method = root
                .DescendantNodes()
                .OfType<MethodDeclarationSyntax>()
                .First();
            MethodDeclarationSyntax newMethod = method.Update(
                method.AttributeLists,
                method.Modifiers,
                method.ReturnType,
                method.ExplicitInterfaceSpecifier,
                SyntaxFactory.Identifier("NewMethodName"),
                method.TypeParameterList,
                method.ParameterList,
                method.ConstraintClauses,
                method.Body,
                method.ExpressionBody,
                method.SemicolonToken);

            root = root.ReplaceNode(method, newMethod);
            tree = tree.WithRootAndOptions(root, tree.Options);
            Assert.Equal("class C { void NewMethodName() { } }", tree.GetText(TestContext.Current.CancellationToken).ToString());
        }

        [Fact]
        public void InsertNode()
        {
            string text = "class C { void M() { } }";
            SyntaxTree tree = SyntaxFactory.ParseSyntaxTree(text, cancellationToken: TestContext.Current.CancellationToken);
            CompilationUnitSyntax root = (CompilationUnitSyntax)tree.GetRoot(TestContext.Current.CancellationToken);
            ClassDeclarationSyntax classNode = root.ChildNodes().First() as ClassDeclarationSyntax;

            MethodDeclarationSyntax newMethod = SyntaxFactory.MethodDeclaration(SyntaxFactory.ParseTypeName("int"), SyntaxFactory.Identifier("NewMethod"))
                .WithBody(SyntaxFactory.Block());

            SyntaxList<MemberDeclarationSyntax> newMembers = SyntaxFactory.List<MemberDeclarationSyntax>(classNode.Members.Concat(new[] { newMethod }));

            ClassDeclarationSyntax newClass = SyntaxFactory.ClassDeclaration(
                classNode.AttributeLists,
                classNode.Modifiers,
                classNode.Keyword,
                classNode.Identifier,
                classNode.TypeParameterList,
                classNode.BaseList,
                classNode.ConstraintClauses,
                classNode.OpenBraceToken,
                newMembers,
                classNode.CloseBraceToken,
                classNode.SemicolonToken).NormalizeWhitespace(elasticTrivia: true);

            root = root.ReplaceNode(classNode, newClass);
            tree = tree.WithRootAndOptions(root, tree.Options);
            Assert.Equal(@"class C
{
    void M()
    {
    }

    int NewMethod()
    {
    }
}", tree.GetText(TestContext.Current.CancellationToken).ToString());
        }

        [Fact]
        public void WalkTreeUsingSyntaxWalker()
        {
            string text = "class Class { void Method1() { } struct S { } void Method2() { } }";
            SyntaxNode node = SyntaxFactory.ParseCompilationUnit(text);
            FileContentsDumper visitor = new FileContentsDumper();
            visitor.Visit(node);
            Assert.Equal(@"class Class
  Method1
struct S
  Method2
", visitor.ToString());
        }

        [Fact]
        public void TransformTreeUsingSyntaxRewriter()
        {
            string text = "class C { void M() { } int field; }";
            SyntaxTree tree = SyntaxFactory.ParseSyntaxTree(text, cancellationToken: TestContext.Current.CancellationToken);
            SyntaxNode newRoot = new RemoveMethodsRewriter().Visit(tree.GetRoot(TestContext.Current.CancellationToken));
            Assert.Equal("class C { int field; }", newRoot.ToFullString());
        }

        private class RemoveMethodsRewriter : CSharpSyntaxRewriter
        {
            public override SyntaxNode VisitMethodDeclaration(MethodDeclarationSyntax node)
            {
                return null;
            }
        }

        private class FileContentsDumper : CSharpSyntaxWalker
        {
            private readonly StringBuilder sb = new StringBuilder();

            public override void VisitClassDeclaration(ClassDeclarationSyntax node)
            {
                sb.AppendLine(node.Keyword.ValueText + " " + node.Identifier.ValueText);
                base.VisitClassDeclaration(node);
            }

            public override void VisitStructDeclaration(StructDeclarationSyntax node)
            {
                sb.AppendLine(node.Keyword.ValueText + " " + node.Identifier.ValueText);
                base.VisitStructDeclaration(node);
            }

            public override void VisitInterfaceDeclaration(InterfaceDeclarationSyntax node)
            {
                sb.AppendLine(node.Keyword.ValueText + " " + node.Identifier.ValueText);
                base.VisitInterfaceDeclaration(node);
            }

            public override void VisitMethodDeclaration(MethodDeclarationSyntax node)
            {
                sb.AppendLine("  " + node.Identifier.ToString());
                base.VisitMethodDeclaration(node);
            }

            public override string ToString()
            {
                return sb.ToString();
            }
        }
    }
}
