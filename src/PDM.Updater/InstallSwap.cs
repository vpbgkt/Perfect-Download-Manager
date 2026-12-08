using System.Text;
using System.Text.Json;

namespace PDM.Updater;

/// <summary>
/// Replaces files in the install folder even while some of them are in use.
///
/// <para><b>Why.</b> Windows refuses to overwrite an executable or DLL that a running process has
/// loaded, but it does allow renaming it. The browser keeps <c>pdm-native-host.exe</c> running for as
/// long as it is open (the extension holds a persistent native-messaging port), so overwriting that
/// file failed on almost every update: the updater rolled back and quietly relaunched the old
/// version. Moving the old file aside first, then moving the new one into place, works whether or
/// not the old one is running. The running process keeps executing its renamed image; the next
/// launch uses the new file. Leftovers are deleted once nothing has them open.</para>
///
/// <para>Compiled into both the app (PDM.Updater) and the standalone update launcher (linked
/// source), so there is one implementation of the swap.</para>
/// </summary>
public static class InstallSwap
{
    /// <summary>
    /// Suffix of a file shipped in an update package to be swapped into place under its real name.
    /// The update package carries the native host as <c>pdm-native-host.exe.pdm-new</c> so that even a
    /// pre-1.5.4 update launcher (which cannot replace an in-use file) never has to overwrite the
    /// running host; the app finishes the swap on its next start (<see cref="PromotePending"/>).
    /// </summary>
    public const string PendingSuffix = ".pdm-new";

    /// <summary>Marker in the name of a file moved aside by a swap: <c>name.ext.pdm-old-1a2b3c4d</c>.</summary>
    public const string AsideMarker = ".pdm-old-";

    /// <summary>
    /// Puts <paramref name="newFile"/> at <paramref name="destination"/>. An existing destination is
    /// renamed aside first, which succeeds even when a running process has it loaded. If the new file
    /// cannot be moved into place, the old one is moved back and the exception rethrown.
    /// </summary>
    /// <returns>The path the old file was moved to, or null when there was no old file.</returns>
    public static string? Replace(string newFile, string destination)
    {
        string? aside = null;
        if (File.Exists(destination))
        {
            aside = destination + AsideMarker + Guid.NewGuid().ToString("N")[..8];
            File.Move(destination, aside);
        }

        try
        {
            File.Move(newFile, destination);
        }
        catch
        {
            if (aside is not null)
            {
                File.Move(aside, destination);
            }

            throw;
        }

        return aside;
    }

    /// <summary>Reverses <see cref="Replace"/>: removes the new file and moves the old one back.</summary>
    public static void Undo(string destination, string? aside)
    {
        if (File.Exists(destination))
        {
            File.Delete(destination);
        }

        if (aside is not null && File.Exists(aside))
        {
            File.Move(aside, destination);
        }
    }

    /// <summary>
    /// Swaps every <c>*.pdm-new</c> file under <paramref name="directory"/> into place under its real
    /// name. A file that cannot be swapped is left pending (and reported) so the next start retries.
    /// </summary>
    /// <returns>The paths that were updated.</returns>
    public static IReadOnlyList<string> PromotePending(string directory, Action<string, Exception>? onError = null)
    {
        var promoted = new List<string>();
        if (!Directory.Exists(directory))
        {
            return promoted;
        }

        foreach (string pending in Directory.GetFiles(directory, "*" + PendingSuffix, SearchOption.AllDirectories))
        {
            string destination = pending[..^PendingSuffix.Length];
            try
            {
                Replace(pending, destination);
                promoted.Add(destination);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                onError?.Invoke(destination, ex);
            }
        }

        return promoted;
    }

    /// <summary>
    /// Deletes files moved aside by earlier swaps. Ones still in use (a native host the browser has not
    /// restarted yet) cannot be deleted and are left for a later run.
    /// </summary>
    /// <returns>How many were deleted.</returns>
    public static int CleanupAsides(string directory)
    {
        if (!Directory.Exists(directory))
        {
            return 0;
        }

        int deleted = 0;
        foreach (string aside in Directory.GetFiles(directory, "*" + AsideMarker + "*", SearchOption.AllDirectories))
        {
            try
            {
                File.Delete(aside);
                deleted++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Still loaded by a running process; a later run removes it.
            }
        }

        return deleted;
    }
}

/// <summary>What the update launcher reports back to the app about the last update attempt.</summary>
/// <param name="Succeeded">Whether the new files are in place.</param>
/// <param name="Version">The version that was being installed, when known.</param>
/// <param name="Error">Why it failed, for the user; null on success.</param>
/// <param name="AtUtc">When the attempt finished.</param>
public sealed record UpdateOutcome(bool Succeeded, string? Version, string? Error, DateTimeOffset AtUtc);

/// <summary>
/// The hand-off file between the update launcher and the app it relaunches, so the outcome of an
/// update is shown in the app instead of being lost (a failed update used to look exactly like no
/// update at all). Written with <see cref="Utf8JsonWriter"/> and read with <see cref="JsonDocument"/>:
/// no reflection, safe under NativeAOT and trimming.
/// </summary>
public static class UpdateOutcomeFile
{
    /// <summary><c>%LOCALAPPDATA%\PerfectDownloadManager\updates\last-update.json</c>.</summary>
    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PerfectDownloadManager", "updates", "last-update.json");

    public static void Write(string path, UpdateOutcome outcome)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteBoolean("succeeded", outcome.Succeeded);
            json.WriteString("version", outcome.Version);
            json.WriteString("error", outcome.Error);
            json.WriteString("atUtc", outcome.AtUtc);
            json.WriteEndObject();
        }

        File.WriteAllBytes(path, buffer.ToArray());
    }

    /// <summary>Reads the outcome and deletes the file, so it is reported once. Null when there is none.</summary>
    public static UpdateOutcome? Take(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
            JsonElement root = doc.RootElement;
            return new UpdateOutcome(
                root.TryGetProperty("succeeded", out JsonElement s) && s.ValueKind == JsonValueKind.True,
                root.TryGetProperty("version", out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null,
                root.TryGetProperty("error", out JsonElement e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null,
                root.TryGetProperty("atUtc", out JsonElement t) && t.TryGetDateTimeOffset(out DateTimeOffset at) ? at : DateTimeOffset.MinValue);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
        finally
        {
            try { File.Delete(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
