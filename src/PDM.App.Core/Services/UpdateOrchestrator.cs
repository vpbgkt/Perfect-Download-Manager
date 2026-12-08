using Microsoft.Extensions.Logging;
using PDM.Core.Util;
using PDM.Licensing.Aws;
using PDM.Updater;

namespace PDM.App.Services;

/// <summary>
/// Owns the client side of the auto-update flow: fetches the signed manifest, decides whether an
/// update is available, downloads and hash-verifies the package, and hands off to the launcher
/// for the actual file swap. Kept out of the UI so the same logic can run headlessly (background
/// checks on startup) and interactively (Check for Updates button).
/// </summary>
public sealed class UpdateOrchestrator
{
    private readonly IAppHost _host;
    private readonly ILogger _logger;

    public UpdateOrchestrator(IAppHost host)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _logger = host.LoggerFactory.CreateLogger("PDM.Updates");
    }

    /// <summary>Returns null when auto-update isn't configured for this build.</summary>
    public UpdateService? BuildService()
    {
        if (!LicensingConfig.IsUpdateConfigured)
        {
            return null;
        }

        ManifestSignatureVerifier verifier;
        try
        {
            verifier = ManifestSignatureVerifier.FromBase64(LicensingConfig.UpdatePublicKeyBase64);
        }
        catch (FormatException ex)
        {
            _logger.LogError(ex, "Update public key is malformed; auto-update disabled.");
            return null;
        }

        string staging = Path.Combine(AppPaths.Root, "updates");
        return new UpdateService(_host.HttpClientProvider.Client, verifier, staging);
    }

    /// <summary>Returns the currently-running assembly version.</summary>
    public static Version CurrentVersion =>
        typeof(UpdateOrchestrator).Assembly.GetName().Version ?? new Version(1, 0, 0, 0);

    /// <summary>
    /// Checks whether an update is available on the configured channel. Any failure (offline,
    /// bad signature, malformed manifest) is logged and returned as a CheckFailed result.
    /// </summary>
    public async Task<UpdateCheckResult> CheckAsync(CancellationToken cancellationToken = default)
    {
        UpdateService? service = BuildService();
        if (service is null)
        {
            return new UpdateCheckResult
            {
                Availability = UpdateAvailability.CheckFailed,
                Message = "Auto-update is not configured in this build."
            };
        }

        ReleaseChannel channel = ResolveChannel();
        Uri manifestUrl = new(channel == ReleaseChannel.Beta
            ? LicensingConfig.UpdateManifestUrlBeta
            : LicensingConfig.UpdateManifestUrlStable);

        Version? floor = ParseFloor(_host.Settings.UpdateVersionFloor);

        UpdateCheckResult result = await service
            .CheckAsync(manifestUrl, channel, CurrentVersion, cancellationToken, floor)
            .ConfigureAwait(false);

        switch (result.Availability)
        {
            case UpdateAvailability.UpToDate:
                _logger.LogInformation("Update check: up to date ({Version})", CurrentVersion);
                await RaiseFloorAsync(result.Manifest, floor, cancellationToken).ConfigureAwait(false);
                break;
            case UpdateAvailability.UpdateAvailable:
                _logger.LogInformation("Update available: {Version} ({Size} bytes)",
                    result.Manifest!.Version, result.Manifest.PackageSizeBytes);
                await RaiseFloorAsync(result.Manifest, floor, cancellationToken).ConfigureAwait(false);
                break;
            case UpdateAvailability.CheckFailed:
                _logger.LogWarning("Update check failed: {Message}", result.Message);
                break;
        }

        return result;
    }

    private static Version? ParseFloor(string? stored) =>
        Version.TryParse(stored, out Version? v) ? v : null;

    /// <summary>
    /// Advances the persisted anti-rollback floor when a validly-signed manifest reports a version
    /// at or above what we have seen. Persisted so a later stale-manifest replay is rejected.
    /// </summary>
    private async Task RaiseFloorAsync(UpdateManifest? manifest, Version? currentFloor, CancellationToken cancellationToken)
    {
        if (manifest is null || !Version.TryParse(manifest.Version, out Version? seen))
        {
            return;
        }

        if (currentFloor is not null && seen <= currentFloor)
        {
            return; // floor already at or above this version
        }

        _host.Settings.UpdateVersionFloor = seen.ToString();
        try
        {
            await _host.SettingsStore.SaveAsync(_host.Settings, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not persist the update version floor.");
        }
    }

    /// <summary>Downloads the update package into staging; the caller then applies it.</summary>
    public async Task<string> DownloadAsync(
        UpdateManifest manifest,
        IProgress<double>? progress,
        CancellationToken cancellationToken = default)
    {
        UpdateService service = BuildService()
            ?? throw new InvalidOperationException("Auto-update is not configured.");
        string staged = await service.DownloadAsync(manifest, progress, cancellationToken).ConfigureAwait(false);
        _logger.LogInformation("Update {Version} staged at {Path}", manifest.Version, staged);
        return staged;
    }

    /// <summary>
    /// Applies the staged update package by copying <c>pdm-update.exe</c> to a temp location
    /// and running <b>that</b> copy - never the copy in the install directory. This is critical:
    /// Windows refuses to overwrite an exe that is currently running, so if the launcher were
    /// started from the install dir it would fail to replace itself and the whole update would
    /// roll back. Running from temp releases the file lock and lets the swap succeed.
    /// </summary>
    /// <param name="stagedPackagePath">The verified update package.</param>
    /// <param name="version">The version being installed, reported back after the restart.</param>
    public bool StartApply(string stagedPackagePath, string? version = null)
    {
        string installDir = AppContext.BaseDirectory;
        string launcher = Path.Combine(installDir, "pdm-update.exe");
        if (!File.Exists(launcher))
        {
            _logger.LogError("Update launcher not found at {Path}; cannot apply update.", launcher);
            return false;
        }

        string tempLauncher;
        try
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "pdm-updater");
            Directory.CreateDirectory(tempDir);
            tempLauncher = Path.Combine(tempDir, $"pdm-update-{Guid.NewGuid():N}.exe");
            File.Copy(launcher, tempLauncher, overwrite: false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not stage the update launcher into a temp folder.");
            return false;
        }

        int pid = System.Diagnostics.Process.GetCurrentProcess().Id;
        var psi = new System.Diagnostics.ProcessStartInfo(tempLauncher)
        {
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("--package"); psi.ArgumentList.Add(stagedPackagePath);
        psi.ArgumentList.Add("--install-dir"); psi.ArgumentList.Add(installDir.TrimEnd('\\'));
        psi.ArgumentList.Add("--exe"); psi.ArgumentList.Add("PDM.exe");
        psi.ArgumentList.Add("--wait-pid"); psi.ArgumentList.Add(pid.ToString());
        if (!string.IsNullOrWhiteSpace(version))
        {
            psi.ArgumentList.Add("--version"); psi.ArgumentList.Add(version);
        }

        try
        {
            System.Diagnostics.Process.Start(psi);
            _logger.LogInformation(
                "Update launcher started from {Temp} (waiting on pid {Pid}).", tempLauncher, pid);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to start the update launcher.");
            return false;
        }
    }

    /// <summary>
    /// Finishes what an update left for the app to do, then returns what the update launcher reported.
    /// Call once at startup, before the browser integration registers the native host:
    /// <list type="bullet">
    ///   <item>swaps in files the package shipped as <c>*.pdm-new</c>. The package carries the native
    ///         host that way so even an older launcher, which cannot replace a file the browser has
    ///         running, installs the update; the swap here works while it runs (see
    ///         <see cref="InstallSwap"/>);</item>
    ///   <item>deletes files earlier swaps moved aside, once nothing has them open;</item>
    ///   <item>removes the <c>.backup</c> / <c>.staging</c> folders an interrupted or pre-1.5.4 update
    ///         left next to the install folder.</item>
    /// </list>
    /// Never throws: a failure here must not stop PDM from starting.
    /// </summary>
    /// <returns>The last update's outcome, reported once, or null when there is none to report.</returns>
    public static UpdateOutcome? FinishPendingInstall(ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(logger);
        string installDir = AppContext.BaseDirectory.TrimEnd('\\', '/');

        try
        {
            IReadOnlyList<string> promoted = InstallSwap.PromotePending(installDir,
                (path, ex) => logger.LogWarning(ex, "Could not finish installing {File}; will retry on next start.", path));
            foreach (string file in promoted)
            {
                logger.LogInformation("Installed updated {File}.", Path.GetFileName(file));
            }

            InstallSwap.CleanupAsides(installDir);
            DeleteSiblingFolder(installDir + ".backup", logger);
            DeleteSiblingFolder(installDir + ".staging", logger);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Finishing the pending update install failed.");
        }

        UpdateOutcome? outcome = UpdateOutcomeFile.Take(UpdateOutcomeFile.DefaultPath);
        if (outcome is not null)
        {
            if (outcome.Succeeded)
            {
                logger.LogInformation("Update to {Version} was installed.", outcome.Version);
            }
            else
            {
                logger.LogWarning("Update to {Version} could not be installed: {Error}", outcome.Version, outcome.Error);
            }
        }

        return outcome;
    }

    private static void DeleteSiblingFolder(string path, ILogger logger)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
                logger.LogInformation("Removed leftover update folder {Path}.", path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Could not remove {Path}.", path);
        }
    }

    private ReleaseChannel ResolveChannel()
    {
        return Enum.TryParse(_host.Settings.UpdateChannel, ignoreCase: true, out ReleaseChannel c)
            ? c
            : ReleaseChannel.Stable;
    }
}
