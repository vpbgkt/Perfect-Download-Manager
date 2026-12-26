using System.Text.Json.Serialization;

namespace PDM.App.AiApps;

/// <summary>An AI app the user connected.</summary>
public sealed class ConnectedAiApp
{
    /// <summary>Which kind of app this is ("cursor"), or a random id for one the user named.</summary>
    public required string Id { get; init; }

    /// <summary>The name PDM shows. Set by PDM or the user, never by the app.</summary>
    public required string Name { get; init; }

    /// <summary>SHA-256 of the app's key. The key itself is only in the app's own settings.</summary>
    public required string KeyHash { get; init; }

    public required DateTimeOffset Connected { get; init; }

    /// <summary>
    /// Folders this app may save to without asking. Empty, the default, means PDM asks every time.
    /// Replaced as a whole, never changed in place, because requests read it at any time.
    /// </summary>
    public IReadOnlyList<string> Folders { get; set; } = [];
}

/// <summary>Something an AI app asked for, for the user to look back at.</summary>
/// <param name="At">When.</param>
/// <param name="App">The app's name.</param>
/// <param name="Text">What happened, with the file and the site but never the full link.</param>
public sealed record AiActivity(DateTimeOffset At, string App, string Text);

/// <summary>What PDM remembers about AI apps, stored encrypted.</summary>
internal sealed class AiAppsState
{
    public bool Enabled { get; set; }
    public List<ConnectedAiApp> Apps { get; set; } = [];

    /// <summary>Oldest first.</summary>
    public List<AiActivity> Activity { get; set; } = [];
}

[JsonSerializable(typeof(AiAppsState))]
[JsonSerializable(typeof(AiPackManifest))]
internal sealed partial class AiAppsJson : JsonSerializerContext;

/// <summary>What the user is asked when an AI app wants to download a file.</summary>
/// <param name="AppName">The app.</param>
/// <param name="FileName">The name the file is saved under.</param>
/// <param name="Site">The site the file comes from, after redirects.</param>
/// <param name="LinkSite">The site in the link, when it is another one; otherwise null.</param>
/// <param name="SizeBytes">Size, or null when the site does not say.</param>
/// <param name="Folder">Where the file goes.</param>
/// <param name="AppChoseFolder">True when the app named the folder.</param>
/// <param name="IsProgram">True when the file can run or change something on this PC.</param>
/// <param name="HasChecksum">True when PDM will check the file against a checksum the app gave.</param>
/// <param name="IsEncrypted">False when the link is plain http, so others on the network could change the file.</param>
/// <param name="RememberFolder">The folder a "don't ask again" would cover, or null when that is not offered.</param>
public sealed record AiPrompt(
    string AppName, string FileName, string Site, string? LinkSite, long? SizeBytes, string Folder,
    bool AppChoseFolder, bool IsProgram, bool HasChecksum, bool IsEncrypted, string? RememberFolder);

/// <summary>The user's answer.</summary>
/// <param name="Accepted">Download the file.</param>
/// <param name="Folder">Another folder the user picked, or null for the one shown.</param>
/// <param name="Remember">Do not ask again for this app and <see cref="AiPrompt.RememberFolder"/>.</param>
public sealed record AiPromptAnswer(bool Accepted, string? Folder = null, bool Remember = false);

/// <summary>Asks the user in PDM's own window.</summary>
public interface IAiPrompt
{
    /// <summary>
    /// Shows the question. When <paramref name="cancellationToken"/> is cancelled the window closes and the
    /// method throws <see cref="OperationCanceledException"/>.
    /// </summary>
    Task<AiPromptAnswer> AskAsync(AiPrompt prompt, CancellationToken cancellationToken);
}
