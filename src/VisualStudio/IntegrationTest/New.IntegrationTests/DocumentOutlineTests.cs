// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Shared.TestHooks;
using Microsoft.CodeAnalysis.Test.Utilities;
using Microsoft.VisualStudio.IntegrationTest.Utilities;
using Microsoft.VisualStudio.IntegrationTest.Utilities.Interop;
using Microsoft.VisualStudio.LanguageServices.DocumentOutline;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell.Interop;
using Roslyn.Test.Utilities;
using Roslyn.VisualStudio.IntegrationTests;
using Xunit;

namespace Roslyn.VisualStudio.NewIntegrationTests;

[Trait(Traits.Feature, Traits.Features.DocumentOutline)]
public sealed class DocumentOutlineTests : AbstractIntegrationTest
{
    [IdeFact, WorkItem("https://github.com/dotnet/roslyn/issues/86896")]
    public Task NavigateToCSharpSymbolsWithMouseAndKeyboard()
        => VerifyNavigationAsync(LanguageNames.CSharp, """
            class [|C|]
            {
                // Class body$$
                class [|Nested|] { }
            }
            """);

    [IdeFact, WorkItem("https://github.com/dotnet/roslyn/issues/86896")]
    public Task NavigateToVisualBasicSymbolsWithMouseAndKeyboard()
        => VerifyNavigationAsync(LanguageNames.VisualBasic, """
            Class [|C|]
                ' Class body$$
                Class [|Nested|]
                End Class
            End Class
            """);

    private async Task VerifyNavigationAsync(string language, string markup)
    {
        var cancellationToken = HangMitigatingCancellationToken;
        MarkupTestFile.GetPositionAndSpans(markup, out var code, out var start, out var declarations);

        await TestServices.SolutionExplorer.CreateSolutionAsync(SolutionName, cancellationToken);
        await TestServices.SolutionExplorer.AddProjectAsync(ProjectName, WellKnownProjectTemplates.ClassLibrary, language, cancellationToken);
        await TestServices.Editor.SetTextAsync(code, cancellationToken);
        await TestServices.Editor.MoveCaretAsync(start, cancellationToken);

        await TestServices.Shell.ExecuteCommandAsync("View.DocumentOutline", cancellationToken);
        var dte = await TestServices.Shell.GetRequiredGlobalServiceAsync<SDTE, EnvDTE.DTE>(cancellationToken);
        await JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
        var window = dte.Windows.Item(EnvDTE.Constants.vsWindowKindDocumentOutline);
        var autoHides = window.AutoHides;
        try
        {
            // Keep the outline visible while it follows the caret in the active editor.
            window.AutoHides = false;
            await TestServices.Editor.ActivateAsync(cancellationToken);
            await TestServices.Workspace.WaitForAsyncOperationsAsync(FeatureAttribute.DocumentOutline, cancellationToken);
            await TestServices.EditorVerifier.CaretPositionAsync(start, cancellationToken);

            await JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            var outline = GetDocumentOutline(window.HWnd);
            var outer = Assert.Single(outline.SymbolTree.FindDescendants<TreeViewItem>(), item => item.IsSelected);
            var nested = Assert.Single(outer.FindDescendants<TreeViewItem>());

            // Clicking the current symbol navigates without changing the selection.
            ClickSymbol(outer, "C");
            await TestServices.EditorVerifier.CaretPositionAsync(declarations[0].Start, cancellationToken);

            // Let the tree select a different symbol and give it keyboard focus.
            ClickSymbol(nested, "Nested");
            Assert.True(nested.IsSelected);
            await TestServices.EditorVerifier.CaretPositionAsync(declarations[1].Start, cancellationToken);

            nested.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(nested), 0, Key.Up)
            {
                RoutedEvent = Keyboard.KeyDownEvent,
            });
            Assert.True(outer.IsSelected);
            await TestServices.EditorVerifier.CaretPositionAsync(declarations[0].Start, cancellationToken);
        }
        finally
        {
            await JoinableTaskFactory.SwitchToMainThreadAsync(CancellationToken.None);
            window.AutoHides = autoHides;
            window.Visible = false;
        }
    }

    private static void ClickSymbol(TreeViewItem item, string name)
    {
        var label = Assert.Single(item.FindDescendants<Microsoft.VisualStudio.Shell.Controls.TextBlock>(), block => block.Text == name);

        // The header handles the preview event and the TreeViewItem handles the bubbling event.
        var args = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
        {
            RoutedEvent = Mouse.PreviewMouseDownEvent,
        };
        label.RaiseEvent(args);
        args.RoutedEvent = Mouse.MouseDownEvent;
        label.RaiseEvent(args);
    }

    private static DocumentOutlineView GetDocumentOutline(nint windowHandle)
    {
        // The tool window hosts the WPF view in a child HWND.
        return PresentationSource.CurrentSources.OfType<HwndSource>()
            .Where(source => source.CheckAccess() && NativeMethods.IsChild(windowHandle, source.Handle))
            .SelectMany(source => source.RootVisual.FindDescendants<DocumentOutlineView>())
            .Single(view => view.IsVisible);
    }
}
