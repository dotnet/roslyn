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
    public Task ClickingSelectedCSharpClassNavigatesToDeclaration()
        => VerifyNavigationAsync(LanguageNames.CSharp, """
            class [|C|]
            {
                // Class body$$
            }
            """);

    [IdeFact, WorkItem("https://github.com/dotnet/roslyn/issues/86896")]
    public Task ClickingSelectedVisualBasicClassNavigatesToDeclaration()
        => VerifyNavigationAsync(LanguageNames.VisualBasic, """
            Class [|C|]
                ' Class body$$
            End Class
            """);

    private async Task VerifyNavigationAsync(string language, string markup)
    {
        var cancellationToken = HangMitigatingCancellationToken;
        MarkupTestFile.GetPositionAndSpan(markup, out var code, out int start, out var declaration);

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
            var item = Assert.Single(outline.SymbolTree.FindDescendants<TreeViewItem>(), item => item.IsSelected);
            var label = Assert.Single(item.FindDescendants<Microsoft.VisualStudio.Shell.Controls.TextBlock>(), block => block.Text == "C");

            // Route the click through the header created by the production XAML template.
            label.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
            {
                RoutedEvent = Mouse.PreviewMouseDownEvent,
            });

            await TestServices.EditorVerifier.CaretPositionAsync(declaration.Start, cancellationToken);
        }
        finally
        {
            await JoinableTaskFactory.SwitchToMainThreadAsync(CancellationToken.None);
            window.AutoHides = autoHides;
            window.Visible = false;
        }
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
