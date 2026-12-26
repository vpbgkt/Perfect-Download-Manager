using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Threading;

namespace PDM.App.Avalonia.Tests;

/// <summary>Renders test windows the way the app does, and saves them for a look when asked to.</summary>
internal static class UiSnapshot
{
    /// <summary>The real app's design tokens and styles (fonts, caption size), as App.axaml loads them.</summary>
    public static void ApplyAppTheme(Window window)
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
    public static void Save(Window window, string name)
    {
        string? dir = Environment.GetEnvironmentVariable("PDM_UI_SNAPSHOT_DIR");
        if (string.IsNullOrEmpty(dir))
        {
            return;
        }

        Directory.CreateDirectory(dir);
        // The first frame after a change can still have the old size.
        Dispatcher.UIThread.RunJobs();
        window.CaptureRenderedFrame()?.Dispose();
        window.CaptureRenderedFrame()?.Save(Path.Combine(dir, name + ".png"));
    }
}
