// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.ComponentModel.Composition;
using System.Windows;
using System.Windows.Controls;
using Microsoft.CodeAnalysis.Classification;
using Microsoft.CodeAnalysis.Editor.Implementation.IntelliSense;
using Microsoft.CodeAnalysis.Host.Mef;
using Microsoft.CodeAnalysis.Options;
using Microsoft.CodeAnalysis.QuickInfo.Presentation;
using Microsoft.VisualStudio.Text.Adornments;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Utilities;

namespace Microsoft.CodeAnalysis.QuickInfo;

[Export(typeof(IViewElementFactory))]
[Name("QuickInfoCollapsibleElement converter")]
[TypeConversion(from: typeof(QuickInfoCollapsibleElement), to: typeof(UIElement))]
[Order(Before = "Default")]
[method: ImportingConstructor]
[method: Obsolete(MefConstruction.ImportingConstructorMessage, error: true)]
internal sealed class QuickInfoCollapsibleViewFactory(
    IViewElementFactoryService factoryService,
    IGlobalOptionService globalOptions) : IViewElementFactory
{
    public static readonly Option2<bool> ExpandExceptions = new("dotnet_expand_exceptions_in_quick_info", defaultValue: false);

    public TView? CreateViewElement<TView>(ITextView textView, object model) where TView : class
    {
        if (typeof(TView) != typeof(UIElement))
            throw new InvalidOperationException("TView must be UIElement");

        var element = (QuickInfoCollapsibleElement)model;
        var expander = new Expander
        {
            Header = factoryService.CreateViewElement<UIElement>(textView, new ClassifiedTextElement(new ClassifiedTextRun(ClassificationTypeNames.Text, element.Header))),
            Content = factoryService.CreateViewElement<UIElement>(textView, element.Content.ToVsElement()),
            IsExpanded = globalOptions.GetOption(ExpandExceptions),
        };

        expander.Expanded += (_, _) => globalOptions.SetGlobalOption(ExpandExceptions, true);
        expander.Collapsed += (_, _) => globalOptions.SetGlobalOption(ExpandExceptions, false);
        return expander as TView;
    }
}
