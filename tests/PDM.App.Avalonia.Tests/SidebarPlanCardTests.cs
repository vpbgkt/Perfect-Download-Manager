using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Markup.Xaml.Styling;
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
            ApplyAppTheme(window);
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

            SaveSnapshot(window, $"sidebar-{status}.png");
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

    /// <summary>The real app's design tokens and styles (fonts, caption size), as App.axaml loads them.</summary>
    private static void ApplyAppTheme(Window window)
    {
        var baseUri = new Uri("avares://PDM/");

        // The styles use StaticResource tokens, resolved while they load, so the tokens must already be
        // reachable at application level (as App.axaml merges them). Added once per test run.
        IResourceDictionary appResources = Application.Current!.Resources;
        if (!appResources.ContainsKey("FontSizeCaption"))
        {
            appResources.MergedDictionaries.Add(
                new ResourceInclude(baseUri) { Source = new Uri("avares://PDM/Theme/Tokens.axaml") });
        }

        window.Styles.Add(new StyleInclude(baseUri) { Source = new Uri("avares://PDM/Theme/Styles.axaml") });
    }

    /// <summary>Writes a rendered frame when PDM_UI_SNAPSHOT_DIR is set, for eyeballing the layout.</summary>
    private static void SaveSnapshot(Window window, string fileName)
    {
        string? dir = Environment.GetEnvironmentVariable("PDM_UI_SNAPSHOT_DIR");
        if (string.IsNullOrEmpty(dir))
        {
            return;
        }

        Directory.CreateDirectory(dir);
        window.CaptureRenderedFrame()?.Save(Path.Combine(dir, fileName));
    }

    /// <summary>A host with a real (idle) download manager, enough for the main window to bind.</summary>
    private sealed class StubHost : IAppHost
    {
        public StubHost(string root)
        {
            var client = new HttpClient();
            var engine = new DownloadEngine(new RemoteFileInspector(client),
                new JsonSidecarStateStore(Path.Combine(root, "state")), client);
            var repository = new SqliteDownloadRepository(Path.Combine(root, "pdm.db"));
            repository.InitializeAsync().GetAwaiter().GetResult();
            Repository = repository;
            Settings = new AppSettings { DefaultDownloadDirectory = root, BrowserExtensionConnected = true };
            DownloadManager = new DownloadManager(engine, repository, Settings);
        }

        public string? ExpectedCaption => License.Status switch
        {
            LicenseStatus.Community => "Join the PDM channel",
            LicenseStatus.Expired => "Upgrade for full speed",
            _ => null
        };

        public LicenseSnapshot License { get; set; }
        public AppSettings Settings { get; }
        public SqliteDownloadRepository Repository { get; }
        public DownloadManager DownloadManager { get; }
        public RefreshCoordinator RefreshCoordinator { get; } = new();
        public ILoggerFactory LoggerFactory => throw new NotSupportedException();
        public INotifier Notifications => throw new NotSupportedException();
        public LicenseService LicenseService => throw new NotSupportedException();
        public JsonSettingsStore SettingsStore => throw new NotSupportedException();
        public HttpClientProvider HttpClientProvider => throw new NotSupportedException();
        public IArchiveExtractor ArchiveExtractor => throw new NotSupportedException();
        public event Action BrowserExtensionConnected { add { } remove { } }
        public void MarkBrowserExtensionConnected() { }
    }
}
