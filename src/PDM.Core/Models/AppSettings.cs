namespace PDM.Core.Models;

/// <summary>
/// Application-wide user settings, persisted as JSON. Controls default download behavior,
/// UI preferences, and the manager-level queue/scheduler.
/// </summary>
public sealed class AppSettings
{
    /// <summary>
    /// Schema version the newest build writes. A brand-new install starts here (see
    /// <c>JsonSettingsStore.LoadAsync</c>) so first-run migrations — which assume an upgraded
    /// existing user — do not run and suppress the first-run onboarding.
    /// </summary>
    public const int CurrentSettingsVersion = 4;

    /// <summary>
    /// Schema version of the persisted settings file, used to apply one-time migrations when defaults
    /// change. 0 means the file predates versioning. See <c>JsonSettingsStore.Migrate</c>.
    /// </summary>
    public int SettingsVersion { get; set; }

    /// <summary>
    /// True once the first-run welcome has been shown. Fresh installs start <c>false</c> so the
    /// welcome appears exactly once; existing installs are set <c>true</c> by migration so an upgrade
    /// never interrupts them.
    /// </summary>
    public bool WelcomeShown { get; set; }

    /// <summary>
    /// True once the browser extension has handed PDM at least one download. Drives the gentle
    /// "add the browser extension" reminder, which disappears for good once this is set. Existing
    /// installs are set <c>true</c> by migration so established users are never nagged.
    /// </summary>
    public bool BrowserExtensionConnected { get; set; }

    /// <summary>Directory used when a download does not specify one.</summary>
    public string DefaultDownloadDirectory { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");

    /// <summary>Per-category folders (relative to <see cref="DefaultDownloadDirectory"/> or absolute).</summary>
    public Dictionary<DownloadCategory, string> CategoryFolders { get; set; } = new()
    {
        [DownloadCategory.General] = "Others",
        [DownloadCategory.Documents] = "Documents",
        [DownloadCategory.Compressed] = "Compressed",
        [DownloadCategory.Music] = "Music",
        [DownloadCategory.Video] = "Video",
        [DownloadCategory.Programs] = "Programs"
    };

    /// <summary>Maximum number of downloads that may transfer at the same time.</summary>
    public int MaxSimultaneousDownloads { get; set; } = 3;

    /// <summary>
    /// Default per-download connection count. 8 is the stable default established managers (e.g. IDM)
    /// use: it sits under the per-IP connection limit most servers enforce, so it delivers full speed
    /// without triggering the refusals/throttling and retry churn that higher counts cause. Users can
    /// raise it for servers that reward more connections.
    /// </summary>
    public int MaxConnectionsPerDownload { get; set; } = 8;

    /// <summary>Global speed cap in bytes/sec across all downloads; 0 = unlimited.</summary>
    public long GlobalMaxBytesPerSecond { get; set; }

    /// <summary>User-Agent header used for outgoing requests; null uses the default.</summary>
    public string? UserAgent { get; set; }

    /// <summary>When true, add downloads directly to the running queue; otherwise leave them Queued only.</summary>
    public bool AutoStartAddedDownloads { get; set; } = true;

    /// <summary>Optional proxy URL (e.g. http://user:pass@host:8080). Null uses system default / none.</summary>
    public string? ProxyUrl { get; set; }

    /// <summary>Theme preference: "system", "light", or "dark".</summary>
    public string Theme { get; set; } = "system";

    /// <summary>Accent colour id: "blue", "purple", "green", "orange", "pink", "red", or "teal".</summary>
    public string AccentColor { get; set; } = "blue";

    /// <summary>Show desktop notifications on completion/failure.</summary>
    public bool ShowNotifications { get; set; } = true;

    /// <summary>Scheduled quiet-hours start-time (local, 24h HH:mm); null disables the schedule.</summary>
    public string? ScheduleStart { get; set; }

    /// <summary>Scheduled quiet-hours end-time (local, 24h HH:mm); null disables the schedule.</summary>
    public string? ScheduleEnd { get; set; }

    /// <summary>Release channel to subscribe to for auto-updates ("Stable" or "Beta").</summary>
    public string UpdateChannel { get; set; } = "Stable";

    /// <summary>Manifest URL for auto-update checks; null disables updates.</summary>
    public string? UpdateManifestUrl { get; set; }

    /// <summary>Base64 SPKI of the ECDSA P-256 public key used to verify update signatures.</summary>
    public string? UpdatePublicKeyBase64 { get; set; }

    /// <summary>
    /// Highest update version this install has ever been offered by a valid signed manifest
    /// (anti-rollback / freeze defence, M4). A later fetch of a validly-signed but <i>older</i>
    /// manifest — e.g. a MITM replaying a stale release to suppress a security update — is rejected
    /// when its version is below this floor. Stored as a version string; empty until the first check.
    /// </summary>
    public string? UpdateVersionFloor { get; set; }

    /// <summary>How to handle name collisions when the destination file already exists.</summary>
    public OverwritePolicy OverwritePolicy { get; set; } = OverwritePolicy.Rename;

    /// <summary>
    /// When true (the default), browser-captured downloads are held for user confirmation
    /// before they start, so an accidental click in the browser can't kick off an unwanted
    /// download. Manual Add Download / Add Many entries are never gated.
    /// </summary>
    public bool ConfirmBrowserDownloads { get; set; } = true;

    /// <summary>
    /// When true, a page link sent from a paired phone waits in a list until the user opens it. When
    /// false (the default) it opens in the browser as it arrives.
    /// </summary>
    public bool AskBeforeOpeningPhoneLinks { get; set; }

    /// <summary>
    /// When true, PDM starts with Windows (in the notification area) and stays there when its window is
    /// closed, so links from a phone arrive at any time.
    /// </summary>
    public bool KeepRunning { get; set; }

    /// <summary>
    /// Optional command (executable path) invoked after a download completes; the command
    /// is called with the destination path as the sole argument. Common uses: virus scan,
    /// checksum verification, custom processing. Null disables the hook.
    /// </summary>
    public string? PostDownloadCommand { get; set; }

    /// <summary>
    /// Full path to the browser executable the user last chose via the toolbar "Open browser" button.
    /// Remembered so future clicks reuse it. Null means no preference yet (use the first detected
    /// browser).
    /// </summary>
    public string? PreferredBrowserPath { get; set; }

    /// <summary>
    /// How many days before a time-limited license expires the main window begins showing the
    /// expiration warning bar. Default 7; set to 0 to only warn on the final day.
    /// </summary>
    public int LicenseExpiryWarningDays { get; set; } = 7;

    /// <summary>Resolves the destination directory for the given category.</summary>
    public string ResolveCategoryFolder(DownloadCategory category)
    {
        if (!CategoryFolders.TryGetValue(category, out string? sub) || string.IsNullOrWhiteSpace(sub))
        {
            sub = category.ToString();
        }

        return Path.IsPathRooted(sub) ? sub : Path.Combine(DefaultDownloadDirectory, sub);
    }
}
