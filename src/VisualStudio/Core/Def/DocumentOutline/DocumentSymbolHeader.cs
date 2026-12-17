// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Windows.Controls;
using System.Windows.Input;

namespace Microsoft.VisualStudio.LanguageServices.DocumentOutline;

internal sealed class DocumentSymbolHeader : StackPanel
{
    public event Action<DocumentSymbolDataViewModel>? SymbolReselected;

    protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseLeftButtonDown(e);

        // Check before the TreeViewItem changes selection. A new selection will navigate through
        // SourceUpdated, but clicking the current symbol leaves the binding unchanged.
        if (e.ClickCount == 1 && DataContext is DocumentSymbolDataViewModel { IsSelected: true } symbol)
            SymbolReselected?.Invoke(symbol);
    }
}
