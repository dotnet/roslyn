' Licensed to the .NET Foundation under one or more agreements.
' The .NET Foundation licenses this file to you under the MIT license.
' See the LICENSE file in the project root for more information.

Imports Microsoft.CodeAnalysis.CodeFixes
Imports Microsoft.CodeAnalysis.CodeFixes.NamingStyles
Imports Microsoft.CodeAnalysis.Diagnostics
Imports Microsoft.CodeAnalysis.Editor.UnitTests.Diagnostics.NamingStyles
Imports Microsoft.CodeAnalysis.Editor.UnitTests.Workspaces
Imports Microsoft.CodeAnalysis.VisualBasic.Diagnostics.Analyzers

Namespace Microsoft.CodeAnalysis.Editor.VisualBasic.UnitTests.Diagnostics.NamingStyles
    <Trait(Traits.Feature, Traits.Features.NamingStyle)>
    Public Class NamingStylesTests
        Inherits AbstractVisualBasicDiagnosticProviderBasedUserDiagnosticTest_NoEditor

        Private Shared ReadOnly s_options As NamingStylesTestOptionSets = New NamingStylesTestOptionSets(LanguageNames.VisualBasic)

        Friend Overrides Function CreateDiagnosticProviderAndFixer(workspace As Workspace) As (DiagnosticAnalyzer, CodeFixProvider)
            Return (New VisualBasicNamingStyleDiagnosticAnalyzer(), New NamingStyleCodeFixProvider())
        End Function

        Protected Overrides Function GetComposition() As TestComposition
            Return MyBase.GetComposition().AddParts(GetType(TestSymbolRenamedCodeActionOperationFactoryWorkspaceService))
        End Function

        ' TODO: everything else apart from locals

        ''' <summary>
        ''' Tuple element names are reported by a naming rule that applies only to tuple elements, and no code fix is
        ''' offered, since renaming a tuple element also renames the elements of independently declared tuples of the
        ''' same shape.
        ''' </summary>
        <Fact>
        Public Async Function TestTupleElementNamesArePascalCase() As Task
            Dim markup = "module C
    sub M()
        dim value as ([|foo|] as integer, Bar as integer, integer)
        dim x = value.foo
    end sub
end module"
            Await TestDiagnosticInfoAsync(markup, parseOptions:=Nothing, compilationOptions:=Nothing, s_options.TupleElementNamesArePascalCase, IDEDiagnosticIds.NamingRuleId, DiagnosticSeverity.Error)
            Await TestMissingAsync(markup, New TestParameters(options:=s_options.TupleElementNamesArePascalCase))
        End Function

        ''' <summary>
        ''' Element names declared in a tuple literal without a target tuple type are reported, and no code fix is offered.
        ''' </summary>
        <Fact>
        Public Async Function TestTupleLiteralElementNamesArePascalCase() As Task
            Dim markup = "module C
    sub M()
        dim value = ([|foo|]:=1, Bar:=2)
        dim x = value.foo
    end sub
end module"
            Await TestDiagnosticInfoAsync(markup, parseOptions:=Nothing, compilationOptions:=Nothing, s_options.TupleElementNamesArePascalCase, IDEDiagnosticIds.NamingRuleId, DiagnosticSeverity.Error)
            Await TestMissingAsync(markup, New TestParameters(options:=s_options.TupleElementNamesArePascalCase))
        End Function

        ''' <summary>
        ''' Tuple literal element names that come from a target tuple type declared elsewhere, such as the type of a
        ''' local, nullable local, field, parameter, or function return, are reported only at the declaration of that
        ''' type, including when the literal is a branch of a conditional expression.
        ''' </summary>
        <Fact>
        Public Async Function TestTupleLiteralElementNamesFromTargetTypeAreNotReported() As Task
            Await TestDiagnosticMissingAsync(
"class C
    private _field as (foo as integer, bar as integer)

    function M(parameter as (foo as integer, bar as integer), condition as boolean) as (foo as integer, bar as integer)
        dim nullable as (foo as integer, bar as integer)? = nothing
        dim local as (foo as integer, nested as (bar as integer, baz as integer)) = [|(foo:=1, nested:=(bar:=2, baz:=3))
        nullable = (foo:=1, bar:=2)
        _field = (foo:=1, bar:=2)
        _field = If(condition, (foo:=1, bar:=2), (foo:=3, bar:=4))
        M((foo:=1, bar:=2), condition)
        return (foo:=1, bar:=2)|]
    end function
end class",
                New TestParameters(options:=s_options.TupleElementNamesArePascalCase))
        End Function

        ''' <summary>
        ''' Tuple literal element names that come from a target tuple type declared elsewhere, such as the type of an
        ''' iterator element, an async function result, or a lambda return, are reported only at the declaration of that
        ''' type, including when the literal is the second operand of a binary conditional expression.
        ''' </summary>
        <Theory>
        <InlineData("iterator function GetSequence() as IEnumerable(of (foo as integer, bar as integer))
        [|yield (foo:=1, bar:=2)|]
    end function")>
        <InlineData("async function GetAsync() as Task(of (foo as integer, bar as integer))
        await Task.Yield()
        [|return (foo:=1, bar:=2)|]
    end function")>
        <InlineData("sub M()
        dim lambda as Func(of (foo as integer, bar as integer)) = [|function() (foo:=1, bar:=2)|]
    end sub")>
        <InlineData("sub M()
        dim lambda as Func(of Task(of (foo as integer, bar as integer))) = [|async function() (foo:=1, bar:=2)|]
    end sub")>
        <InlineData("sub M()
        dim lambda as Func(of (foo as integer, bar as integer)) =
            function()
                [|return (foo:=1, bar:=2)|]
            end function
    end sub")>
        <InlineData("async function GetAsync(nullable as (foo as integer, bar as integer)?) as Task(of (foo as integer, bar as integer))
        await Task.Yield()
        [|return If(nullable, (foo:=1, bar:=2))|]
    end function")>
        Public Async Function TestTupleLiteralElementNamesFromReturnedTargetTypeAreNotReported(member As String) As Task
            Await TestDiagnosticMissingAsync(
"imports System
imports System.Collections.Generic
imports System.Threading.Tasks

class C
    " & member & "
end class",
                New TestParameters(options:=s_options.TupleElementNamesArePascalCase))
        End Function

        ''' <summary>
        ''' Tuple literal element names that come from the tuple type of another operand of a conditional expression whose
        ''' type is inferred are reported only at the declaration of that type, including when the expression is an
        ''' element of a tuple literal.
        ''' </summary>
        <Theory>
        <InlineData("If(nullable, (foo:=1, bar:=2))")>
        <InlineData("If(condition, local, (foo:=1, bar:=2))")>
        <InlineData("(Outer:=1, Inner:=If(nullable, (foo:=1, bar:=2)))")>
        Public Async Function TestTupleLiteralElementNamesFromOperandTypeAreNotReported(initializer As String) As Task
            Await TestDiagnosticMissingAsync(
"class C
    sub M(local as (foo as integer, bar as integer), nullable as (foo as integer, bar as integer)?, condition as boolean)
        dim value = [|" & initializer & "|]
    end sub
end class",
                New TestParameters(options:=s_options.TupleElementNamesArePascalCase))
        End Function

        ''' <summary>
        ''' Element names declared in the tuple literal branches of a conditional expression whose type is inferred from
        ''' its branches are reported in each branch.
        ''' </summary>
        <Theory>
        <InlineData("([|foo|]:=1, Bar:=2), (foo:=3, Bar:=4)")>
        <InlineData("(foo:=1, Bar:=2), ([|foo|]:=3, Bar:=4)")>
        Public Async Function TestTupleLiteralElementNamesInConditionalWithoutTargetTypeAreReported(branches As String) As Task
            Dim markup = "module C
    sub M(condition as boolean)
        dim value = If(condition, " & branches & ")
    end sub
end module"
            Await TestDiagnosticInfoAsync(markup, parseOptions:=Nothing, compilationOptions:=Nothing, s_options.TupleElementNamesArePascalCase, IDEDiagnosticIds.NamingRuleId, DiagnosticSeverity.Error)
        End Function

        ''' <summary>
        ''' Tuple element names required by the signature of an overridden or implemented member are not reported.
        ''' </summary>
        <Fact>
        Public Async Function TestTupleElementNamesConstrainedByInheritedSignatureAreNotReported() As Task
            Await TestDiagnosticMissingAsync(
"interface IContract
    function [Get](value as (foo as integer, bar as integer)) as (foo as integer, bar as integer)
end interface

mustinherit class Base
    public mustoverride readonly property Value as (foo as integer, nested as (bar as integer, baz as integer))
end class

class C
    inherits Base
    implements IContract

    [|public function [Get](value as (foo as integer, bar as integer)) as (foo as integer, bar as integer) implements IContract.Get
        return value
    end function

    public overrides readonly property Value as (foo as integer, nested as (bar as integer, baz as integer))
        get
            return nothing
        end get
    end property|]
end class",
                New TestParameters(options:=s_options.TupleElementNamesArePascalCase))
        End Function

        <Fact>
        Public Async Function TestCamelCaseParameters() As Task
            Await TestInRegularAndScriptAsync(
"module C
    sub M([|X|] as integer)
    end sub
end module",
"module C
    sub M(x as integer)
    end sub
end module",
                New TestParameters(options:=s_options.ParameterNamesAreCamelCase))
        End Function

        <Fact>
        Public Async Function TestCamelCaseLocals_LocalDeclaration1() As Task
            Await TestInRegularAndScriptAsync(
"module C
    sub M()
        dim [|X|] = 0
    end sub
end module",
"module C
    sub M()
        dim x = 0
    end sub
end module",
                New TestParameters(options:=s_options.LocalNamesAreCamelCase))
        End Function

        <Fact>
        Public Async Function TestCamelCaseLocals_LocalDeclaration2() As Task
            Await TestInRegularAndScriptAsync(
"module C
    sub M()
        dim X as integer, [|Y|], Z as string
    end sub
end module",
"module C
    sub M()
        dim X as integer, y, Z as string
    end sub
end module",
                New TestParameters(options:=s_options.LocalNamesAreCamelCase))
        End Function

        <Fact>
        Public Async Function TestCamelCaseLocals_LocalDeclaration3() As Task
            Await TestInRegularAndScriptAsync(
"module C
    sub M()
        dim [|X|](0 to 4) as integer, Y as new object(), Z%? as integer
    end sub
end module",
"module C
    sub M()
        dim x(0 to 4) as integer, Y as new object(), Z%? as integer
    end sub
end module",
                New TestParameters(options:=s_options.LocalNamesAreCamelCase))
        End Function

        <Fact>
        Public Async Function TestCamelCaseLocals_LocalDeclaration4() As Task
            Await TestInRegularAndScriptAsync(
"module C
    sub M()
        dim X(0 to 4) as integer, [|Y|] as new object(), Z%? as integer
    end sub
end module",
"module C
    sub M()
        dim X(0 to 4) as integer, y as new object(), Z%? as integer
    end sub
end module",
                New TestParameters(options:=s_options.LocalNamesAreCamelCase))
        End Function

        <Fact>
        Public Async Function TestCamelCaseLocals_LocalDeclaration5() As Task
            Await TestInRegularAndScriptAsync(
"module C
    sub M()
        dim X(0 to 4) as integer, Y as new object(), [|Z%|]? as integer
    end sub
end module",
"module C
    sub M()
        dim X(0 to 4) as integer, Y as new object(), z%? as integer
    end sub
end module",
                New TestParameters(options:=s_options.LocalNamesAreCamelCase))
        End Function

        <Fact>
        Public Async Function TestCamelCaseLocals_UsingVariable1() As Task
            Await TestInRegularAndScriptAsync(
"module C
    sub M()
        using [|A|] = nothing
        end using
    end sub
end module",
"module C
    sub M()
        using a = nothing
        end using
    end sub
end module",
                New TestParameters(options:=s_options.LocalNamesAreCamelCase))
        End Function

        <Fact>
        Public Async Function TestCamelCaseLocals_UsingVariable2() As Task
            Await TestInRegularAndScriptAsync(
"module C
    sub M()
        using A = nothing, [|B|] as new object()
        end using
    end sub
end module",
"module C
    sub M()
        using A = nothing, b as new object()
        end using
    end sub
end module",
                New TestParameters(options:=s_options.LocalNamesAreCamelCase))
        End Function

        <Fact(Skip:="Implicit declarations cannot be found by syntax. Requires https://github.com/dotnet/roslyn/issues/14061")>
        Public Async Function TestCamelCaseLocals_ForVariable1_ImplicitlyDeclared() As Task
            Await TestInRegularAndScriptAsync(
"module C
    sub M()
        for [|I|] = 1 to 10
        next
    end sub
end module",
"module C
    sub M()
        for i = 1 to 10
        next
    end sub
end module",
                New TestParameters(options:=s_options.LocalNamesAreCamelCase))
        End Function

        <Fact>
        Public Async Function TestCamelCaseLocals_ForVariable1_NotWhenDeclaredPreviously() As Task
            Await TestMissingInRegularAndScriptAsync(
"module C
    sub M()
        dim I as integer
        for [|I|] = 1 to 10
        next
    end sub
end module", New TestParameters(options:=s_options.LocalNamesAreCamelCase))
        End Function

        <Fact>
        Public Async Function TestCamelCaseLocals_ForVariable2() As Task
            Await TestInRegularAndScriptAsync(
"module C
    sub M()
        for [|I|]? as integer = 1 to 10
        next
    end sub
end module",
"module C
    sub M()
        for i? as integer = 1 to 10
        next
    end sub
end module",
                New TestParameters(options:=s_options.LocalNamesAreCamelCase))
        End Function

        <Fact(Skip:="Implicit declarations cannot be found by syntax. Requires https://github.com/dotnet/roslyn/issues/14061")>
        Public Async Function TestCamelCaseLocals_ForEachVariable1_ImplicitlyDeclared() As Task
            Await TestInRegularAndScriptAsync(
"module C
    sub M()
        for each [|X|] in {}
        next
    end sub
end module",
"module C
    sub M()
        for each x in {}
        next
    end sub
end module",
                New TestParameters(options:=s_options.LocalNamesAreCamelCase))
        End Function

        <Fact>
        Public Async Function TestCamelCaseLocals_ForEachVariable1_NotWhenDeclaredPreviously() As Task
            Await TestMissingInRegularAndScriptAsync(
"module C
    sub M()
        dim X
        for each [|X|] in {}
        next
    end sub
end module", New TestParameters(options:=s_options.LocalNamesAreCamelCase))
        End Function

        <Fact>
        Public Async Function TestCamelCaseLocals_ForEachVariable2() As Task
            Await TestInRegularAndScriptAsync(
"module C
    sub M()
        for each [|X|]? as integer in {}
        next
    end sub
end module",
"module C
    sub M()
        for each x? as integer in {}
        next
    end sub
end module",
                New TestParameters(options:=s_options.LocalNamesAreCamelCase))
        End Function

        <Fact>
        Public Async Function TestCamelCaseLocals_CatchVariable() As Task
            Await TestInRegularAndScriptAsync(
"imports System
module C
    sub M()
        try
        catch [|Exception|] as Exception
        end try
    end sub
end module",
"imports System
module C
    sub M()
        try
        catch exception as Exception
        end try
    end sub
end module",
                New TestParameters(options:=s_options.LocalNamesAreCamelCase))
        End Function

        <Fact>
        Public Async Function TestCamelCaseLocals_CatchWithoutDeclarationIgnored() As Task
            Await TestMissingInRegularAndScriptAsync(
"imports System
module C
    sub M()
        try
        [|catch|]
        end try
    end sub
end module", New TestParameters(options:=s_options.LocalNamesAreCamelCase))
        End Function

        <Fact(Skip:="Implicit declarations cannot be found by syntax. Requires https://github.com/dotnet/roslyn/issues/14061")>
        Public Async Function TestCamelCaseLocals_ImplicitlyDeclaredLocal() As Task
            Await TestInRegularAndScriptAsync(
"module C
    sub M()
        [|Value|] = 0
        System.Console.WriteLine(Value)
    end sub
end module",
"module C
    sub M()
        value = 0
        System.Console.WriteLine(value)
    end sub
end module",
                New TestParameters(options:=s_options.LocalNamesAreCamelCase))
        End Function

        <Fact>
        Public Async Function TestCamelCaseLocals_ImplicitlyDeclaredLocal_NotOnSecondUse() As Task
            Await TestMissingInRegularAndScriptAsync(
"module C
    sub M()
        Value = 0
        System.Console.WriteLine([|Value|])
    end sub
end module", New TestParameters(options:=s_options.LocalNamesAreCamelCase))
        End Function

        <Fact>
        Public Async Function TestCamelCaseLocals_NotWhenLocalDeclaredPreviously() As Task
            Await TestMissingInRegularAndScriptAsync(
"module C
    sub M()
        dim Value as integer
        [|Value|] = 0
        System.Console.WriteLine(Value)
    end sub
end module", New TestParameters(options:=s_options.LocalNamesAreCamelCase))
        End Function

        <Fact>
        Public Async Function TestCamelCaseLocals_QueryFromClauseIgnored() As Task
            ' This is an IRangeVariableSymbol, not ILocalSymbol
            Await TestMissingInRegularAndScriptAsync(
"module C
    sub M()
        dim squares =
            from [|STR|] in {string.Empty}
            let Number = integer.Parse(STR)
            select Number * Number
    end sub
end module", New TestParameters(options:=s_options.LocalNamesAreCamelCase))
        End Function

        <Fact>
        Public Async Function TestCamelCaseLocals_QueryLetClauseIgnored() As Task
            ' This is an IRangeVariableSymbol, not ILocalSymbol
            Await TestMissingInRegularAndScriptAsync(
"module C
    sub M()
        dim squares =
            from STR in {string.Empty}
            let [|Number|] = integer.Parse(STR)
            select Number * Number
    end sub
end module", New TestParameters(options:=s_options.LocalNamesAreCamelCase))
        End Function

        <Fact>
        Public Async Function TestCamelCaseLocals_ParameterIgnored() As Task
            Await TestMissingInRegularAndScriptAsync(
"module C
    sub M([|X|] as integer)
    end sub
end module", New TestParameters(options:=s_options.LocalNamesAreCamelCase))
        End Function

        <Fact>
        Public Async Function TestCamelCaseLocals_TupleTypeElementNameIgnored1() As Task
            Await TestMissingInRegularAndScriptAsync(
"module C
    sub M()
        dim tuple as ([|A|] as integer, B as string)
    end sub
end module", New TestParameters(options:=s_options.LocalNamesAreCamelCase))
        End Function

        <Fact>
        Public Async Function TestCamelCaseLocals_TupleTypeElementNameIgnored2() As Task
            Await TestMissingInRegularAndScriptAsync(
"module C
    sub M()
        dim tuple as (A as integer, ([|B|] as string, C as string)) = (0, (string.Empty, string.Empty))
    end sub
end module", New TestParameters(options:=s_options.LocalNamesAreCamelCase))
        End Function

        <Fact>
        Public Async Function TestCamelCaseLocals_TupleExpressionElementNameIgnored() As Task
            Await TestMissingInRegularAndScriptAsync(
"module C
    sub M()
        dim tuple = ([|A|]:=0, B:=0)
    end sub
end module", New TestParameters(options:=s_options.LocalNamesAreCamelCase))
        End Function

        <Fact>
        Public Async Function TestUpperCaseConstants_ConstField() As Task
            Await TestInRegularAndScriptAsync(
"module C
    const [|field|] = 0
end module",
"module C
    const FIELD = 0
end module",
                New TestParameters(options:=s_options.ConstantsAreUpperCase))
        End Function

        <Fact>
        Public Async Function TestUpperCaseConstants_ConstLocal() As Task
            Await TestInRegularAndScriptAsync(
"module C
    sub M()
        const local1 = 0, [|local2|] as integer = 0
    end sub
end module",
"module C
    sub M()
        const local1 = 0, LOCAL2 as integer = 0
    end sub
end module",
                New TestParameters(options:=s_options.ConstantsAreUpperCase))
        End Function

        <Fact>
        Public Async Function TestUpperCaseConstants_NonConstFieldIgnored() As Task
            Await TestMissingInRegularAndScriptAsync(
"module C
    readonly [|field|] = 0
end module", New TestParameters(options:=s_options.ConstantsAreUpperCase))
        End Function

        <Fact>
        Public Async Function TestUpperCaseConstants_NonConstLocalIgnored() As Task
            Await TestMissingInRegularAndScriptAsync(
"module C
    sub M()
        dim local1 = 0, [|local2|] as integer = 0
    end sub
end module", New TestParameters(options:=s_options.ConstantsAreUpperCase))
        End Function

        <Fact>
        Public Async Function TestCamelCaseLocalsUpperCaseConstants_ConstLocal() As Task
            Await TestInRegularAndScriptAsync(
"module C
    sub M()
        const [|PascalCase|] = 0
    end sub
end module",
"module C
    sub M()
        const PASCALCASE = 0
    end sub
end module",
                New TestParameters(options:=s_options.LocalsAreCamelCaseConstantsAreUpperCase))
        End Function

        <Fact>
        Public Async Function TestCamelCaseLocalsUpperCaseConstants_NonConstLocal() As Task
            Await TestInRegularAndScriptAsync(
"module C
    sub M()
        dim [|PascalCase|] = 0
    end sub
end module",
"module C
    sub M()
        dim pascalCase = 0
    end sub
end module",
                New TestParameters(options:=s_options.LocalsAreCamelCaseConstantsAreUpperCase))
        End Function

        <Fact, WorkItem("https://github.com/dotnet/roslyn/issues/38513")>
        Public Async Function TestInterfaceNamesStartWithI() As Task
            Await TestInRegularAndScriptAsync(
"Interface [|test|]
End Interface",
"Interface ITest
End Interface",
                New TestParameters(options:=s_options.InterfaceNamesStartWithI))
        End Function

        <Fact, WorkItem("https://github.com/dotnet/roslyn/issues/38513")>
        Public Async Function TestTypeParameterNamesStartWithT() As Task
            Await TestInRegularAndScriptAsync(
"Public Class classHolder(Of [|type|])
End Class",
"Public Class classHolder(Of TType)
End Class",
                New TestParameters(options:=s_options.TypeParameterNamesStartWithT))
        End Function

        <Fact, WorkItem("https://github.com/dotnet/roslyn/issues/51727")>
        Public Async Function TestExternMethod() As Task
            Await TestMissingInRegularAndScriptAsync(
"Public Class C
    Declare Sub [|some_p_invoke|] Lib ""some""()
End Class",
                New TestParameters(options:=s_options.MethodNamesArePascalCase))
        End Function
    End Class
End Namespace
