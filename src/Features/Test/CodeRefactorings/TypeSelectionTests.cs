// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeRefactorings;
using Microsoft.CodeAnalysis.CodeRefactorings.MoveType;
using Microsoft.CodeAnalysis.CSharp.AddDebuggerDisplay;
using Microsoft.CodeAnalysis.CSharp.ConvertToRecord;
using Microsoft.CodeAnalysis.Shared.Extensions;
using Microsoft.CodeAnalysis.Test.Utilities;
using Microsoft.CodeAnalysis.Text;
using Microsoft.CodeAnalysis.VisualBasic.AddDebuggerDisplay;
using Roslyn.Test.Utilities;
using Xunit;

namespace Microsoft.CodeAnalysis.UnitTests.CodeRefactorings;

[UseExportProvider]
public sealed class TypeSelectionTests
{
    [Fact]
    public Task CSharpMoveTypeNotOfferedOnSelectedProperty()
        => VerifyMissingAsync<MoveTypeCodeRefactoringProvider>(LanguageNames.CSharp,
            """
            class C { [|public int P { get; set; }|] public string Q { get; set; } }
            """);

    [Fact]
    public Task CSharpMoveTypeOfferedOnSelectedTypeKeywordAndName()
        => VerifyOfferedAsync<MoveTypeCodeRefactoringProvider>(LanguageNames.CSharp,
            """
            [|class C|] { public int P { get; set; } public string Q { get; set; } }
            """);

    [Fact]
    public Task CSharpMoveTypeOfferedOnEntireSelectedType()
        => VerifyOfferedAsync<MoveTypeCodeRefactoringProvider>(LanguageNames.CSharp,
            """
            [|class C { public int P { get; set; } public string Q { get; set; } }|]
            """);

    [Fact]
    public Task CSharpMoveTypeOfferedOnSelectedTypeName()
        => VerifyOfferedAsync<MoveTypeCodeRefactoringProvider>(LanguageNames.CSharp,
            """
            class [|C|] { public int P { get; set; } public string Q { get; set; } }
            """);

    [Fact]
    public Task CSharpMoveTypeOfferedOnSelectionFromTypeNameIntoBody()
        => VerifyOfferedAsync<MoveTypeCodeRefactoringProvider>(LanguageNames.CSharp,
            """
            class [|C { public int P { get; set; }|] public string Q { get; set; } }
            """);

    [Fact]
    public Task CSharpMoveTypeOfferedOnSelectionFromBaseListIntoBody()
        => VerifyOfferedAsync<MoveTypeCodeRefactoringProvider>(LanguageNames.CSharp,
            """
            interface I { } class C [|: I { public int P { get; set; }|] public string Q { get; set; } }
            """);

    [Fact]
    public Task CSharpMoveTypeNotOfferedOnSelectedProperties()
        => VerifyMissingAsync<MoveTypeCodeRefactoringProvider>(LanguageNames.CSharp,
            """
            class C { [|public int P { get; set; } public string Q { get; set; }|] }
            """);

    [Fact]
    public Task CSharpMoveTypeNotOfferedOnSelectionStartingAtBodyBrace()
        => VerifyMissingAsync<MoveTypeCodeRefactoringProvider>(LanguageNames.CSharp,
            """
            class C [|{ public int P { get; set; } public string Q { get; set; } }|]
            """);

    [Fact]
    public Task CSharpMoveTypeNotOfferedOnSelectionStartingAtBodyBraceAfterBaseList()
        => VerifyMissingAsync<MoveTypeCodeRefactoringProvider>(LanguageNames.CSharp,
            """
            interface I { } class C : I [|{ public int P { get; set; } public string Q { get; set; } }|]
            """);

    [Fact]
    public Task CSharpMoveTypeNotOfferedOnSelectedNestedTypes()
        => VerifyMissingAsync<MoveTypeCodeRefactoringProvider>(LanguageNames.CSharp,
            """
            class C { public int P { get; set; } [|class A { } class B { }|] }
            """);

    [Fact]
    public Task CSharpMoveTypeOfferedOnSelectionFromNestedTypeNameIntoBody()
        => VerifyOfferedAsync<MoveTypeCodeRefactoringProvider>(LanguageNames.CSharp,
            """
            class Outer { class [|C { public int P { get; set; }|] public string Q { get; set; } } }
            """);

    [Fact]
    public Task CSharpMoveTypeOfferedOnSelectedAttributesAndHeader()
        => VerifyOfferedAsync<MoveTypeCodeRefactoringProvider>(LanguageNames.CSharp,
            """
            [|[System.Obsolete] [System.Serializable] class C|] { public int P { get; set; } public string Q { get; set; } }
            """);

    [Fact]
    public Task CSharpMoveTypeOfferedOnSelectionFromSecondAttributeIntoHeader()
        => VerifyOfferedAsync<MoveTypeCodeRefactoringProvider>(LanguageNames.CSharp,
            """
            [System.Obsolete] [|[System.Serializable] class C|] { public int P { get; set; } public string Q { get; set; } }
            """);

    [Fact]
    public Task CSharpMoveTypeOfferedOnSelectionFromSecondAttributeTouchingHeader()
        => VerifyOfferedAsync<MoveTypeCodeRefactoringProvider>(LanguageNames.CSharp,
            """
            [System.Obsolete][|[System.Serializable]class C|] { public int P { get; set; } public string Q { get; set; } }
            """);

    [Fact]
    public Task CSharpMoveTypeOfferedOnSelectedHeaderAfterAttributes()
        => VerifyOfferedAsync<MoveTypeCodeRefactoringProvider>(LanguageNames.CSharp,
            """
            [System.Obsolete] [System.Serializable] [|class C|] { public int P { get; set; } public string Q { get; set; } }
            """);

    [Fact]
    public Task CSharpMoveTypeOfferedOnSelectionFromAttributedTypeNameIntoBody()
        => VerifyOfferedAsync<MoveTypeCodeRefactoringProvider>(LanguageNames.CSharp,
            """
            [System.Obsolete] [System.Serializable] class [|C { public int P { get; set; }|] public string Q { get; set; } }
            """);

    [Fact]
    public Task CSharpMoveTypeNotOfferedOnMultipleSelectedAttributeLists()
        => VerifyMissingAsync<MoveTypeCodeRefactoringProvider>(LanguageNames.CSharp,
            """
            // Selecting both attribute lists makes the containing type the smallest enclosing node.
            [|[System.Obsolete] [System.Serializable]|] class C { public int P { get; set; } public string Q { get; set; } }
            """);

    [Fact]
    public Task CSharpMoveTypeNotOfferedOnSelectedAttributesTouchingHeader()
        => VerifyMissingAsync<MoveTypeCodeRefactoringProvider>(LanguageNames.CSharp,
            """
            [|[System.Obsolete][System.Serializable]|]class C { public int P { get; set; } public string Q { get; set; } }
            """);

    [Fact]
    public Task CSharpMoveTypeNotOfferedOnSingleSelectedAttributeList()
        => VerifyMissingAsync<MoveTypeCodeRefactoringProvider>(LanguageNames.CSharp,
            """
            [System.Obsolete] [|[System.Serializable]|] class C { public int P { get; set; } public string Q { get; set; } }
            """);

    [Fact]
    public Task CSharpMoveTypeNotOfferedOnSelectedPropertiesOfAttributedType()
        => VerifyMissingAsync<MoveTypeCodeRefactoringProvider>(LanguageNames.CSharp,
            """
            [System.Obsolete] [System.Serializable] class C { [|public int P { get; set; } public string Q { get; set; }|] }
            """);

    [Fact]
    public Task CSharpMoveTypeOfferedAtClosingBrace()
        => VerifyOfferedAsync<MoveTypeCodeRefactoringProvider>(LanguageNames.CSharp,
            """
            class C { public int P { get; set; } public string Q { get; set; } [||]}
            """);

    [Fact]
    public Task CSharpMoveTypeNotOfferedOnSelectedClosingBrace()
        => VerifyMissingAsync<MoveTypeCodeRefactoringProvider>(LanguageNames.CSharp,
            """
            class C { public int P { get; set; } public string Q { get; set; } [|}|]
            """);

    [Fact]
    public Task CSharpMoveTypeNotOfferedAtFieldName()
        => VerifyMissingAsync<MoveTypeCodeRefactoringProvider>(LanguageNames.CSharp,
            """
            class C { int [||]i; public string Q { get; set; } }
            """);

    [Fact]
    public Task CSharpAddDebuggerDisplayNotOfferedOnSelectedProperty()
        => VerifyMissingAsync<CSharpAddDebuggerDisplayCodeRefactoringProvider>(LanguageNames.CSharp,
            """
            class C { [|public int P { get; set; }|] public string Q { get; set; } }
            """);

    [Fact]
    public Task CSharpAddDebuggerDisplayOfferedOnSelectedTypeKeywordAndName()
        => VerifyOfferedAsync<CSharpAddDebuggerDisplayCodeRefactoringProvider>(LanguageNames.CSharp,
            """
            [|class C|] { public int P { get; set; } public string Q { get; set; } }
            """);

    [Fact]
    public Task CSharpAddDebuggerDisplayOfferedOnEntireSelectedType()
        => VerifyOfferedAsync<CSharpAddDebuggerDisplayCodeRefactoringProvider>(LanguageNames.CSharp,
            """
            [|class C { public int P { get; set; } public string Q { get; set; } }|]
            """);

    [Fact]
    public Task CSharpAddDebuggerDisplayOfferedOnSelectedTypeName()
        => VerifyOfferedAsync<CSharpAddDebuggerDisplayCodeRefactoringProvider>(LanguageNames.CSharp,
            """
            class [|C|] { public int P { get; set; } public string Q { get; set; } }
            """);

    [Fact]
    public Task CSharpAddDebuggerDisplayOfferedOnSelectionFromTypeNameIntoBody()
        => VerifyOfferedAsync<CSharpAddDebuggerDisplayCodeRefactoringProvider>(LanguageNames.CSharp,
            """
            class [|C { public int P { get; set; }|] public string Q { get; set; } }
            """);

    [Fact]
    public Task CSharpAddDebuggerDisplayOfferedOnSelectionFromBaseListIntoBody()
        => VerifyOfferedAsync<CSharpAddDebuggerDisplayCodeRefactoringProvider>(LanguageNames.CSharp,
            """
            interface I { } class C [|: I { public int P { get; set; }|] public string Q { get; set; } }
            """);

    [Fact]
    public Task CSharpAddDebuggerDisplayNotOfferedOnSelectedProperties()
        => VerifyMissingAsync<CSharpAddDebuggerDisplayCodeRefactoringProvider>(LanguageNames.CSharp,
            """
            class C { [|public int P { get; set; } public string Q { get; set; }|] }
            """);

    [Fact]
    public Task CSharpAddDebuggerDisplayNotOfferedOnSelectionStartingAtBodyBrace()
        => VerifyMissingAsync<CSharpAddDebuggerDisplayCodeRefactoringProvider>(LanguageNames.CSharp,
            """
            class C [|{ public int P { get; set; } public string Q { get; set; } }|]
            """);

    [Fact]
    public Task CSharpAddDebuggerDisplayNotOfferedOnSelectionStartingAtBodyBraceAfterBaseList()
        => VerifyMissingAsync<CSharpAddDebuggerDisplayCodeRefactoringProvider>(LanguageNames.CSharp,
            """
            interface I { } class C : I [|{ public int P { get; set; } public string Q { get; set; } }|]
            """);

    [Fact]
    public Task CSharpAddDebuggerDisplayNotOfferedOnSelectedNestedTypes()
        => VerifyMissingAsync<CSharpAddDebuggerDisplayCodeRefactoringProvider>(LanguageNames.CSharp,
            """
            class C { public int P { get; set; } [|class A { } class B { }|] }
            """);

    [Fact]
    public Task CSharpAddDebuggerDisplayOfferedOnSelectionFromNestedTypeNameIntoBody()
        => VerifyOfferedAsync<CSharpAddDebuggerDisplayCodeRefactoringProvider>(LanguageNames.CSharp,
            """
            class Outer { class [|C { public int P { get; set; }|] public string Q { get; set; } } }
            """);

    [Fact]
    public Task CSharpAddDebuggerDisplayOfferedOnSelectedAttributesAndHeader()
        => VerifyOfferedAsync<CSharpAddDebuggerDisplayCodeRefactoringProvider>(LanguageNames.CSharp,
            """
            [|[System.Obsolete] [System.Serializable] class C|] { public int P { get; set; } public string Q { get; set; } }
            """);

    [Fact]
    public Task CSharpAddDebuggerDisplayOfferedOnSelectionFromSecondAttributeIntoHeader()
        => VerifyOfferedAsync<CSharpAddDebuggerDisplayCodeRefactoringProvider>(LanguageNames.CSharp,
            """
            [System.Obsolete] [|[System.Serializable] class C|] { public int P { get; set; } public string Q { get; set; } }
            """);

    [Fact]
    public Task CSharpAddDebuggerDisplayOfferedOnSelectionFromSecondAttributeTouchingHeader()
        => VerifyOfferedAsync<CSharpAddDebuggerDisplayCodeRefactoringProvider>(LanguageNames.CSharp,
            """
            [System.Obsolete][|[System.Serializable]class C|] { public int P { get; set; } public string Q { get; set; } }
            """);

    [Fact]
    public Task CSharpAddDebuggerDisplayOfferedOnSelectedHeaderAfterAttributes()
        => VerifyOfferedAsync<CSharpAddDebuggerDisplayCodeRefactoringProvider>(LanguageNames.CSharp,
            """
            [System.Obsolete] [System.Serializable] [|class C|] { public int P { get; set; } public string Q { get; set; } }
            """);

    [Fact]
    public Task CSharpAddDebuggerDisplayOfferedOnSelectionFromAttributedTypeNameIntoBody()
        => VerifyOfferedAsync<CSharpAddDebuggerDisplayCodeRefactoringProvider>(LanguageNames.CSharp,
            """
            [System.Obsolete] [System.Serializable] class [|C { public int P { get; set; }|] public string Q { get; set; } }
            """);

    [Fact]
    public Task CSharpAddDebuggerDisplayNotOfferedOnMultipleSelectedAttributeLists()
        => VerifyMissingAsync<CSharpAddDebuggerDisplayCodeRefactoringProvider>(LanguageNames.CSharp,
            """
            [|[System.Obsolete] [System.Serializable]|] class C { public int P { get; set; } public string Q { get; set; } }
            """);

    [Fact]
    public Task CSharpAddDebuggerDisplayNotOfferedOnSelectedAttributesTouchingHeader()
        => VerifyMissingAsync<CSharpAddDebuggerDisplayCodeRefactoringProvider>(LanguageNames.CSharp,
            """
            [|[System.Obsolete][System.Serializable]|]class C { public int P { get; set; } public string Q { get; set; } }
            """);

    [Fact]
    public Task CSharpAddDebuggerDisplayNotOfferedOnSingleSelectedAttributeList()
        => VerifyMissingAsync<CSharpAddDebuggerDisplayCodeRefactoringProvider>(LanguageNames.CSharp,
            """
            [System.Obsolete] [|[System.Serializable]|] class C { public int P { get; set; } public string Q { get; set; } }
            """);

    [Fact]
    public Task CSharpAddDebuggerDisplayNotOfferedOnSelectedPropertiesOfAttributedType()
        => VerifyMissingAsync<CSharpAddDebuggerDisplayCodeRefactoringProvider>(LanguageNames.CSharp,
            """
            [System.Obsolete] [System.Serializable] class C { [|public int P { get; set; } public string Q { get; set; }|] }
            """);

    [Fact]
    public Task CSharpAddDebuggerDisplayOfferedAtClosingBrace()
        => VerifyOfferedAsync<CSharpAddDebuggerDisplayCodeRefactoringProvider>(LanguageNames.CSharp,
            """
            class C { public int P { get; set; } public string Q { get; set; } [||]}
            """);

    [Fact]
    public Task CSharpAddDebuggerDisplayNotOfferedOnSelectedClosingBrace()
        => VerifyMissingAsync<CSharpAddDebuggerDisplayCodeRefactoringProvider>(LanguageNames.CSharp,
            """
            class C { public int P { get; set; } public string Q { get; set; } [|}|]
            """);

    [Fact]
    public Task CSharpAddDebuggerDisplayNotOfferedAtFieldName()
        => VerifyMissingAsync<CSharpAddDebuggerDisplayCodeRefactoringProvider>(LanguageNames.CSharp,
            """
            class C { int [||]i; public string Q { get; set; } }
            """);

    [Fact]
    public Task CSharpConvertToRecordNotOfferedOnSelectedProperty()
        => VerifyMissingAsync<CSharpConvertToRecordRefactoringProvider>(LanguageNames.CSharp,
            """
            class C { [|public int P { get; set; }|] public string Q { get; set; } }
            """);

    [Fact]
    public Task CSharpConvertToRecordOfferedOnSelectedTypeKeywordAndName()
        => VerifyOfferedAsync<CSharpConvertToRecordRefactoringProvider>(LanguageNames.CSharp,
            """
            [|class C|] { public int P { get; set; } public string Q { get; set; } }
            """);

    [Fact]
    public Task CSharpConvertToRecordOfferedOnEntireSelectedType()
        => VerifyOfferedAsync<CSharpConvertToRecordRefactoringProvider>(LanguageNames.CSharp,
            """
            [|class C { public int P { get; set; } public string Q { get; set; } }|]
            """);

    [Fact]
    public Task CSharpConvertToRecordOfferedOnSelectedTypeName()
        => VerifyOfferedAsync<CSharpConvertToRecordRefactoringProvider>(LanguageNames.CSharp,
            """
            class [|C|] { public int P { get; set; } public string Q { get; set; } }
            """);

    [Fact]
    public Task CSharpConvertToRecordOfferedOnSelectionFromTypeNameIntoBody()
        => VerifyOfferedAsync<CSharpConvertToRecordRefactoringProvider>(LanguageNames.CSharp,
            """
            class [|C { public int P { get; set; }|] public string Q { get; set; } }
            """);

    [Fact]
    public Task CSharpConvertToRecordOfferedOnSelectionFromBaseListIntoBody()
        => VerifyOfferedAsync<CSharpConvertToRecordRefactoringProvider>(LanguageNames.CSharp,
            """
            interface I { } class C [|: I { public int P { get; set; }|] public string Q { get; set; } }
            """);

    [Fact]
    public Task CSharpConvertToRecordNotOfferedOnSelectedProperties()
        => VerifyMissingAsync<CSharpConvertToRecordRefactoringProvider>(LanguageNames.CSharp,
            """
            class C { [|public int P { get; set; } public string Q { get; set; }|] }
            """);

    [Fact]
    public Task CSharpConvertToRecordNotOfferedOnSelectionStartingAtBodyBrace()
        => VerifyMissingAsync<CSharpConvertToRecordRefactoringProvider>(LanguageNames.CSharp,
            """
            class C [|{ public int P { get; set; } public string Q { get; set; } }|]
            """);

    [Fact]
    public Task CSharpConvertToRecordNotOfferedOnSelectionStartingAtBodyBraceAfterBaseList()
        => VerifyMissingAsync<CSharpConvertToRecordRefactoringProvider>(LanguageNames.CSharp,
            """
            interface I { } class C : I [|{ public int P { get; set; } public string Q { get; set; } }|]
            """);

    [Fact]
    public Task CSharpConvertToRecordNotOfferedOnSelectedNestedTypes()
        => VerifyMissingAsync<CSharpConvertToRecordRefactoringProvider>(LanguageNames.CSharp,
            """
            class C { public int P { get; set; } [|class A { } class B { }|] }
            """);

    [Fact]
    public Task CSharpConvertToRecordOfferedOnSelectionFromNestedTypeNameIntoBody()
        => VerifyOfferedAsync<CSharpConvertToRecordRefactoringProvider>(LanguageNames.CSharp,
            """
            class Outer { class [|C { public int P { get; set; }|] public string Q { get; set; } } }
            """);

    [Fact]
    public Task CSharpConvertToRecordOfferedOnSelectedAttributesAndHeader()
        => VerifyOfferedAsync<CSharpConvertToRecordRefactoringProvider>(LanguageNames.CSharp,
            """
            [|[System.Obsolete] [System.Serializable] class C|] { public int P { get; set; } public string Q { get; set; } }
            """);

    [Fact]
    public Task CSharpConvertToRecordOfferedOnSelectionFromSecondAttributeIntoHeader()
        => VerifyOfferedAsync<CSharpConvertToRecordRefactoringProvider>(LanguageNames.CSharp,
            """
            [System.Obsolete] [|[System.Serializable] class C|] { public int P { get; set; } public string Q { get; set; } }
            """);

    [Fact]
    public Task CSharpConvertToRecordOfferedOnSelectionFromSecondAttributeTouchingHeader()
        => VerifyOfferedAsync<CSharpConvertToRecordRefactoringProvider>(LanguageNames.CSharp,
            """
            [System.Obsolete][|[System.Serializable]class C|] { public int P { get; set; } public string Q { get; set; } }
            """);

    [Fact]
    public Task CSharpConvertToRecordOfferedOnSelectedHeaderAfterAttributes()
        => VerifyOfferedAsync<CSharpConvertToRecordRefactoringProvider>(LanguageNames.CSharp,
            """
            [System.Obsolete] [System.Serializable] [|class C|] { public int P { get; set; } public string Q { get; set; } }
            """);

    [Fact]
    public Task CSharpConvertToRecordOfferedOnSelectionFromAttributedTypeNameIntoBody()
        => VerifyOfferedAsync<CSharpConvertToRecordRefactoringProvider>(LanguageNames.CSharp,
            """
            [System.Obsolete] [System.Serializable] class [|C { public int P { get; set; }|] public string Q { get; set; } }
            """);

    [Fact]
    public Task CSharpConvertToRecordNotOfferedOnMultipleSelectedAttributeLists()
        => VerifyMissingAsync<CSharpConvertToRecordRefactoringProvider>(LanguageNames.CSharp,
            """
            [|[System.Obsolete] [System.Serializable]|] class C { public int P { get; set; } public string Q { get; set; } }
            """);

    [Fact]
    public Task CSharpConvertToRecordNotOfferedOnSelectedAttributesTouchingHeader()
        => VerifyMissingAsync<CSharpConvertToRecordRefactoringProvider>(LanguageNames.CSharp,
            """
            [|[System.Obsolete][System.Serializable]|]class C { public int P { get; set; } public string Q { get; set; } }
            """);

    [Fact]
    public Task CSharpConvertToRecordNotOfferedOnSingleSelectedAttributeList()
        => VerifyMissingAsync<CSharpConvertToRecordRefactoringProvider>(LanguageNames.CSharp,
            """
            [System.Obsolete] [|[System.Serializable]|] class C { public int P { get; set; } public string Q { get; set; } }
            """);

    [Fact]
    public Task CSharpConvertToRecordNotOfferedOnSelectedPropertiesOfAttributedType()
        => VerifyMissingAsync<CSharpConvertToRecordRefactoringProvider>(LanguageNames.CSharp,
            """
            [System.Obsolete] [System.Serializable] class C { [|public int P { get; set; } public string Q { get; set; }|] }
            """);

    [Fact]
    public Task CSharpConvertToRecordOfferedAtClosingBrace()
        => VerifyOfferedAsync<CSharpConvertToRecordRefactoringProvider>(LanguageNames.CSharp,
            """
            class C { public int P { get; set; } public string Q { get; set; } [||]}
            """);

    [Fact]
    public Task CSharpConvertToRecordNotOfferedOnSelectedClosingBrace()
        => VerifyMissingAsync<CSharpConvertToRecordRefactoringProvider>(LanguageNames.CSharp,
            """
            class C { public int P { get; set; } public string Q { get; set; } [|}|]
            """);

    [Fact]
    public Task CSharpConvertToRecordNotOfferedAtFieldName()
        => VerifyMissingAsync<CSharpConvertToRecordRefactoringProvider>(LanguageNames.CSharp,
            """
            class C { int [||]i; public string Q { get; set; } }
            """);

    [Fact]
    public Task VisualBasicAddDebuggerDisplayNotOfferedOnSelectedField()
        => VerifyMissingAsync<VisualBasicAddDebuggerDisplayCodeRefactoringProvider>(LanguageNames.VisualBasic,
            """
            Class C
            [|Dim i As Integer|]
            Dim s As String
            End Class
            """);

    [Fact]
    public Task VisualBasicAddDebuggerDisplayNotOfferedOnSelectedTypeStatement()
        => VerifyMissingAsync<VisualBasicAddDebuggerDisplayCodeRefactoringProvider>(LanguageNames.VisualBasic,
            """
            [|Class C|]
            Dim i As Integer
            Dim s As String
            End Class
            """);

    [Fact]
    public Task VisualBasicAddDebuggerDisplayOfferedOnEntireSelectedType()
        => VerifyOfferedAsync<VisualBasicAddDebuggerDisplayCodeRefactoringProvider>(LanguageNames.VisualBasic,
            """
            [|Class C
            Dim i As Integer
            Dim s As String
            End Class|]
            """);

    [Fact]
    public Task VisualBasicAddDebuggerDisplayNotOfferedOnSelectedTypeName()
        => VerifyMissingAsync<VisualBasicAddDebuggerDisplayCodeRefactoringProvider>(LanguageNames.VisualBasic,
            """
            Class [|C|]
            Dim i As Integer
            Dim s As String
            End Class
            """);

    [Fact]
    public Task VisualBasicAddDebuggerDisplayOfferedOnSelectionFromTypeNameIntoBody()
        => VerifyOfferedAsync<VisualBasicAddDebuggerDisplayCodeRefactoringProvider>(LanguageNames.VisualBasic,
            """
            Class [|C
            Dim i As Integer|]
            Dim s As String
            End Class
            """);

    [Fact]
    public Task VisualBasicAddDebuggerDisplayNotOfferedOnSelectedFields()
        => VerifyMissingAsync<VisualBasicAddDebuggerDisplayCodeRefactoringProvider>(LanguageNames.VisualBasic,
            """
            Class C
            [|Dim i As Integer
            Dim s As String|]
            End Class
            """);

    [Fact]
    public Task VisualBasicAddDebuggerDisplayNotOfferedOnSelectedNestedTypes()
        => VerifyMissingAsync<VisualBasicAddDebuggerDisplayCodeRefactoringProvider>(LanguageNames.VisualBasic,
            """
            Class C
            [|Class A
            End Class
            Class B
            End Class|]
            End Class
            """);

    [Fact]
    public Task VisualBasicAddDebuggerDisplayOfferedOnSelectionFromNestedTypeNameIntoBody()
        => VerifyOfferedAsync<VisualBasicAddDebuggerDisplayCodeRefactoringProvider>(LanguageNames.VisualBasic,
            """
            Class Outer
            Class [|C
            Dim i As Integer|]
            Dim s As String
            End Class
            End Class
            """);

    [Fact]
    public Task VisualBasicAddDebuggerDisplayOfferedOnSelectedAttributesAndHeader()
        => VerifyOfferedAsync<VisualBasicAddDebuggerDisplayCodeRefactoringProvider>(LanguageNames.VisualBasic,
            """
            [|<System.Obsolete> <System.Serializable> Class C
            Dim i As Integer|]
            Dim s As String
            End Class
            """);

    [Fact]
    public Task VisualBasicAddDebuggerDisplayOfferedOnSelectionFromSecondAttributeIntoHeader()
        => VerifyOfferedAsync<VisualBasicAddDebuggerDisplayCodeRefactoringProvider>(LanguageNames.VisualBasic,
            """
            <System.Obsolete> [|<System.Serializable> Class C
            Dim i As Integer|]
            Dim s As String
            End Class
            """);

    [Fact]
    public Task VisualBasicAddDebuggerDisplayOfferedOnSelectedHeaderAfterAttributes()
        => VerifyOfferedAsync<VisualBasicAddDebuggerDisplayCodeRefactoringProvider>(LanguageNames.VisualBasic,
            """
            <System.Obsolete> <System.Serializable> [|Class C
            Dim i As Integer|]
            Dim s As String
            End Class
            """);

    [Fact]
    public Task VisualBasicAddDebuggerDisplayNotOfferedOnMultipleSelectedAttributeLists()
        => VerifyMissingAsync<VisualBasicAddDebuggerDisplayCodeRefactoringProvider>(LanguageNames.VisualBasic,
            """
            [|<System.Obsolete> <System.Serializable>|] Class C
            Dim i As Integer
            Dim s As String
            End Class
            """);

    [Fact]
    public Task VisualBasicAddDebuggerDisplayNotOfferedOnSingleSelectedAttributeList()
        => VerifyMissingAsync<VisualBasicAddDebuggerDisplayCodeRefactoringProvider>(LanguageNames.VisualBasic,
            """
            <System.Obsolete> [|<System.Serializable>|] Class C
            Dim i As Integer
            Dim s As String
            End Class
            """);

    [Fact]
    public Task VisualBasicAddDebuggerDisplayNotOfferedOnSelectedFieldsOfAttributedType()
        => VerifyMissingAsync<VisualBasicAddDebuggerDisplayCodeRefactoringProvider>(LanguageNames.VisualBasic,
            """
            <System.Obsolete> <System.Serializable> Class C
            [|Dim i As Integer
            Dim s As String|]
            End Class
            """);

    [Fact]
    public Task VisualBasicAddDebuggerDisplayOfferedAtTypeName()
        => VerifyOfferedAsync<VisualBasicAddDebuggerDisplayCodeRefactoringProvider>(LanguageNames.VisualBasic,
            """
            Class [||]C
            Dim i As Integer
            Dim s As String
            End Class
            """);

    [Fact]
    public Task VisualBasicAddDebuggerDisplayNotOfferedOnSelectedEndStatement()
        => VerifyMissingAsync<VisualBasicAddDebuggerDisplayCodeRefactoringProvider>(LanguageNames.VisualBasic,
            """
            Class C
            Dim i As Integer
            Dim s As String
            [|End Class|]
            """);

    [Fact]
    public Task VisualBasicAddDebuggerDisplayNotOfferedAtFieldName()
        => VerifyMissingAsync<VisualBasicAddDebuggerDisplayCodeRefactoringProvider>(LanguageNames.VisualBasic,
            """
            Class C
            Dim [||]i As Integer
            Dim s As String
            End Class
            """);

    [Fact]
    public Task VisualBasicMoveTypeOfferedOnSelectedTypeStatement()
        => VerifyOfferedAsync<MoveTypeCodeRefactoringProvider>(LanguageNames.VisualBasic,
            """
            [|Class C|]
            Dim i As Integer
            End Class
            """);

    [Fact]
    public Task VisualBasicMoveTypeOfferedOnSelectedTypeName()
        => VerifyOfferedAsync<MoveTypeCodeRefactoringProvider>(LanguageNames.VisualBasic,
            """
            Class [|C|]
            Dim i As Integer
            End Class
            """);

    [Fact]
    public Task VisualBasicMoveTypeOfferedOnSelectedAttributesAndHeader()
        => VerifyOfferedAsync<MoveTypeCodeRefactoringProvider>(LanguageNames.VisualBasic,
            """
            [|<System.Obsolete> <System.Serializable> Class C|]
            Dim i As Integer
            End Class
            """);

    [Fact]
    public Task VisualBasicMoveTypeOfferedOnSelectionFromSecondAttributeIntoHeader()
        => VerifyOfferedAsync<MoveTypeCodeRefactoringProvider>(LanguageNames.VisualBasic,
            """
            <System.Obsolete> [|<System.Serializable> Class C|]
            Dim i As Integer
            End Class
            """);

    [Fact]
    public Task VisualBasicMoveTypeOfferedOnSelectionFromSecondAttributeTouchingHeader()
        => VerifyOfferedAsync<MoveTypeCodeRefactoringProvider>(LanguageNames.VisualBasic,
            """
            <System.Obsolete>[|<System.Serializable>Class C|]
            Dim i As Integer
            End Class
            """);

    [Fact]
    public Task VisualBasicMoveTypeOfferedOnSelectedHeaderAfterAttributes()
        => VerifyOfferedAsync<MoveTypeCodeRefactoringProvider>(LanguageNames.VisualBasic,
            """
            <System.Obsolete> <System.Serializable> [|Class C|]
            Dim i As Integer
            End Class
            """);

    [Fact]
    public Task VisualBasicMoveTypeNotOfferedOnMultipleSelectedAttributeLists()
        => VerifyMissingAsync<MoveTypeCodeRefactoringProvider>(LanguageNames.VisualBasic,
            """
            [|<System.Obsolete> <System.Serializable>|] Class C
            Dim i As Integer
            End Class
            """);

    [Fact]
    public Task VisualBasicMoveTypeNotOfferedOnSelectedAttributesTouchingHeader()
        => VerifyMissingAsync<MoveTypeCodeRefactoringProvider>(LanguageNames.VisualBasic,
            """
            [|<System.Obsolete><System.Serializable>|]Class C
            Dim i As Integer
            End Class
            """);

    [Fact]
    public Task VisualBasicMoveTypeNotOfferedOnSingleSelectedAttributeList()
        => VerifyMissingAsync<MoveTypeCodeRefactoringProvider>(LanguageNames.VisualBasic,
            """
            <System.Obsolete> [|<System.Serializable>|] Class C
            Dim i As Integer
            End Class
            """);

    [Fact]
    public Task VisualBasicMoveTypeNotOfferedOnSelectedFields()
        => VerifyMissingAsync<MoveTypeCodeRefactoringProvider>(LanguageNames.VisualBasic,
            """
            Class C
            [|Dim i As Integer
            Dim s As String|]
            End Class
            """);

    [Fact]
    public Task VisualBasicMoveTypeNotOfferedOnSelectedNestedTypes()
        => VerifyMissingAsync<MoveTypeCodeRefactoringProvider>(LanguageNames.VisualBasic,
            """
            Class C
            [|Class A
            End Class
            Class B
            End Class|]
            End Class
            """);

    [Fact]
    public Task VisualBasicMoveTypeOfferedAtTypeName()
        => VerifyOfferedAsync<MoveTypeCodeRefactoringProvider>(LanguageNames.VisualBasic,
            """
            Class [||]C
            Dim i As Integer
            End Class
            """);

    [Fact]
    public Task VisualBasicMoveTypeNotOfferedAtFieldName()
        => VerifyMissingAsync<MoveTypeCodeRefactoringProvider>(LanguageNames.VisualBasic,
            """
            Class C
            Dim [||]i As Integer
            End Class
            """);

    [Fact]
    public Task CSharpAddDebuggerDisplayOfferedOnSelectedToStringOverride()
        => VerifyOfferedAsync<CSharpAddDebuggerDisplayCodeRefactoringProvider>(LanguageNames.CSharp,
            """
            class C { public override string [|ToString|]() => ""; }
            """);

    [Fact]
    public Task CSharpAddDebuggerDisplayNotOfferedOnSelectedOrdinaryMethod()
        => VerifyMissingAsync<CSharpAddDebuggerDisplayCodeRefactoringProvider>(LanguageNames.CSharp,
            """
            class C { public string [|M|]() => ""; }
            """);

    [Fact]
    public Task VisualBasicAddDebuggerDisplayOfferedOnSelectedToStringOverride()
        => VerifyOfferedAsync<VisualBasicAddDebuggerDisplayCodeRefactoringProvider>(LanguageNames.VisualBasic,
            """
            Class C
            Public Overrides Function [|ToString|]() As String
            Return ""
            End Function
            End Class
            """);

    [Fact]
    public Task VisualBasicAddDebuggerDisplayNotOfferedOnSelectedOrdinaryMethod()
        => VerifyMissingAsync<VisualBasicAddDebuggerDisplayCodeRefactoringProvider>(LanguageNames.VisualBasic,
            """
            Class C
            Public Function [|M|]() As String
            Return ""
            End Function
            End Class
            """);

    private static async Task VerifyOfferedAsync<TProvider>(string language, string markup)
        where TProvider : CodeRefactoringProvider
        => Assert.NotEmpty(await GetRefactoringsAsync<TProvider>(language, markup));

    private static async Task VerifyMissingAsync<TProvider>(string language, string markup)
        where TProvider : CodeRefactoringProvider
        => Assert.Empty(await GetRefactoringsAsync<TProvider>(language, markup));

    private static async Task<List<CodeAction>> GetRefactoringsAsync<TProvider>(string language, string markup)
        where TProvider : CodeRefactoringProvider
    {
        using var workspace = language == LanguageNames.CSharp
            ? TestWorkspace.CreateCSharp(markup)
            : TestWorkspace.CreateVisualBasic(markup);
        var hostDocument = workspace.Documents.Single();
        var document = workspace.CurrentSolution.GetRequiredDocument(hostDocument.Id);
        var span = hostDocument.CursorPosition is int position
            ? new TextSpan(position, 0)
            : hostDocument.SelectedSpans.Single();
        var provider = workspace.ExportProvider.GetExportedValues<CodeRefactoringProvider>().OfType<TProvider>().Single();
        var actions = new List<CodeAction>();

        await provider.ComputeRefactoringsAsync(new CodeRefactoringContext(document, span, actions.Add, CancellationToken.None));

        return actions;
    }
}
