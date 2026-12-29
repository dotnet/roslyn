' Licensed to the .NET Foundation under one or more agreements.
' The .NET Foundation licenses this file to you under the MIT license.
' See the LICENSE file in the project root for more information.

#If Not NET Then

Namespace Global.Microsoft.CodeAnalysis
    Friend NotInheritable Partial Class EmbeddedAttribute
        Inherits Global.System.Attribute
    End Class
End Namespace

Namespace Global.System.Diagnostics.CodeAnalysis
    <Global.Microsoft.CodeAnalysis.Embedded>
    <AttributeUsage(AttributeTargets.Property Or AttributeTargets.Field Or AttributeTargets.Parameter, AllowMultiple:=False, Inherited:=False)>
    Friend NotInheritable Class StringSyntaxAttribute
        Inherits Attribute

        Public Sub New(syntax As String)
            Me.Syntax = syntax
        End Sub

        Public ReadOnly Property Syntax As String
    End Class
End Namespace

#End If
