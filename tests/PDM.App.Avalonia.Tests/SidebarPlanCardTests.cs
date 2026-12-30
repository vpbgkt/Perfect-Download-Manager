using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.Logging;
using PDM.App;
using PDM.App.Avalonia.Services;
using PDM.App.Avalonia.Views;
using PDM.App.Services;
using PDM.App.ViewModels;
using PDM.Core.Downloading;
using PDM.Core.Models;
using PDM.Core.Net;
using PDM.Core.Persistence;
using PDM.Infrastructure;
using PDM.Licensing;
using PDM.Platform;

namespace PDM.App.Avalonia.Tests;

/// <summary>
/// The sidebar plan card renders inside its rounded box at the real sidebar width, with the app's own
/// fonts and styles. A long owner name used to run past the card's right edge
/// (cut off on a laptop screen) because the text sat in a horizontal StackPanel, which never
/// constrains its children's width.
/// </summary>
public sealed class SidebarPlanCardTests
{
    private const string LongOwner = "Northwind Traders International";

    [AvaloniaTheory]
    [InlineData(LicenseStatus.Activated, LongOwner)]
    [InlineData(LicenseStatus.Community, null)]
    [InlineData(LicenseStatus.Expired, null)]
    public void PlanCard_TextStaysInsideTheCard(LicenseStatus status, string? owner)
    {
        string root = Path.Combine(Path.GetTempPath(), "pdm-sidebar-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var host = new StubHost(root)
            {
                License = new LicenseSnapshot(status, TimeSpan.MaxValue, owner, null,
                    status == LicenseStatus.Community ? LicenseEntitlements.Community : LicenseEntitlements.Full)
            };
            var window = new MainWindow(new MainViewModel(host, new AvaloniaUiDispatcher()), new AvaloniaNotifier())
            {
                Width = 1280,
                Height = 720
            };
            UiSnapshot.ApplyAppTheme(window);
            window.Show();
            Dispatcher.UIThread.RunJobs();

            List<TextBlock> cardTexts = window.GetVisualDescendants().OfType<TextBlock>()
                .Where(t => t.IsEffectivelyVisible && t.Text is { Length: > 0 } && CardOf(t) is not null)
                .Where(t => t.Text!.StartsWith("Licensed to", StringComparison.Ordinal) ||
                            t.Text == host.ExpectedCaption)
                .ToList();
            Assert.NotEmpty(cardTexts);

            foreach (TextBlock text in cardTexts)
            {
                Border card = CardOf(text)!;
                Point? rightEdge = text.TranslatePoint(new Point(text.Bounds.Width, 0), card);
                Assert.NotNull(rightEdge);
                double inside = card.Bounds.Width - card.Padding.Right;
                Assert.True(rightEdge!.Value.X <= inside + 0.5,
                    $"\"{text.Text}\" ends at {rightEdge.Value.X:0.#} but the card's content ends at {inside:0.#}.");
            }

            // The Premium card shows the plan and owner only: no thank-you line.
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<TextBlock>(),
                t => t.IsEffectivelyVisible && t.Text is { } s && s.Contains("Thank you", StringComparison.OrdinalIgnoreCase));

            // The whole owner name is shown (wrapped, not cut off).
            if (owner is not null)
            {
                Assert.Contains(cardTexts, t => t.Text == $"Licensed to {owner}" && t.TextTrimming == TextTrimming.None);
            }

            UiSnapshot.Save(window, $"sidebar-{status}");
            window.Close();
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>The rounded plan card: the nearest Border with a corner radius around the text.</summary>
    private static Border? CardOf(TextBlock text) =>
        text.GetVisualAncestors().OfType<Border>().FirstOrDefault(b => b.CornerRadius.TopLeft >= 10 && b.Padding.Left >= 10);
}
