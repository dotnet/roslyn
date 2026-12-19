// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

namespace Microsoft.CodeAnalysis.QuickInfo.Presentation;

/// <summary>
/// A section of quick info that can be expanded and collapsed, such as the exceptions.
/// </summary>
internal sealed class QuickInfoCollapsibleElement(string header, QuickInfoContainerElement content) : QuickInfoElement
{
    public string Header { get; } = header;
    public QuickInfoContainerElement Content { get; } = content;
}
