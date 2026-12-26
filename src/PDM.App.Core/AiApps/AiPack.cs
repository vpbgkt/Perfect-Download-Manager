using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PDM.AgentProtocol;

namespace PDM.App.AiApps;

/// <summary>Describes the AI pack on the update server. Made and signed by backend/updates/publish-ai-pack.ps1.</summary>
public sealed class AiPackManifest
{
    public required string Version { get; init; }

    /// <summary>The <see cref="AgentPipe.Version"/> the helper speaks.</summary>
    public required int Protocol { get; init; }

    public required string PackageUrl { get; init; }
    public required long PackageSizeBytes { get; init; }

    /// <summary>Lowercase hex.</summary>
    public required string PackageSha256 { get; init; }

    /// <summary>ECDSA P-256 over <see cref="SignedBytes"/>, base64 of the DER form, by PDM's update key.</summary>
    public required string Signature { get; init; }

    /// <summary>
    /// What is signed. The first line keeps a signature for the pack from passing as one for a PDM update,
    /// which the same key signs, and the other way round.
    /// </summary>
    public byte[] SignedBytes() => Encoding.UTF8.GetBytes(
        string.Join('\n', "pdm-ai-pack", Version, Protocol.ToString(System.Globalization.CultureInfo.InvariantCulture),
            PackageUrl, PackageSizeBytes.ToString(System.Globalization.CultureInfo.InvariantCulture), PackageSha256));
}

/// <summary>The AI pack could not be downloaded or is not genuine. The message is for the user.</summary>
public sealed class AiPackException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// The helper program AI apps start. It is not part of the installer: PDM downloads it when the user switches
/// on AI apps, and removes it when they switch it off.
/// </summary>
public sealed class AiPack
{
    private const string HelperName = "perfectdm.exe";
    private const long MaxPackageBytes = 40L << 20;
    private const long MaxHelperBytes = 80L << 20;

    private readonly HttpClient _client;
    private readonly byte[] _publicKey;
    private readonly Uri _manifestUrl;
    private readonly string _folder;

    public AiPack(HttpClient client, string publicKeyBase64, Uri manifestUrl, string folder)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _publicKey = Convert.FromBase64String(publicKeyBase64);
        _manifestUrl = manifestUrl ?? throw new ArgumentNullException(nameof(manifestUrl));
        _folder = folder ?? throw new ArgumentNullException(nameof(folder));
    }

    public string Folder => _folder;

    /// <summary>The helper program, whether or not it is there.</summary>
    public string HelperPath => Path.Combine(_folder, HelperName);

    public Version? InstalledVersion
    {
        get
        {
            try
            {
                return File.Exists(HelperPath) &&
                       Version.TryParse(FileVersionInfo.GetVersionInfo(HelperPath).FileVersion, out Version? version)
                    ? version
                    : null;
            }
            catch (IOException)
            {
                return null;
            }
        }
    }

    /// <summary>Installs the pack, or updates it when a newer one is out.</summary>
    /// <exception cref="AiPackException">It could not be downloaded, or it is not genuine.</exception>
    public async Task EnsureAsync(IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        try
        {
            AiPackManifest manifest = await FetchManifestAsync(cancellationToken).ConfigureAwait(false);
            var offered = Version.Parse(manifest.Version);
            Version? installed = InstalledVersion;
            if (installed is not null && Normalize(installed) >= Normalize(offered))
            {
                return;
            }

            Directory.CreateDirectory(_folder);
            RemoveLeftovers();
            string package = Path.Combine(_folder, $"pack-{Guid.NewGuid():N}.tmp");
            string helper = Path.Combine(_folder, $"helper-{Guid.NewGuid():N}.tmp");
            try
            {
                await DownloadAsync(manifest, package, progress, cancellationToken).ConfigureAwait(false);
                Extract(package, helper);
                Replace(helper);
            }
            finally
            {
                File.Delete(package);
                File.Delete(helper);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or FormatException or InvalidDataException
                                       or CryptographicException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw new AiPackException("The AI pack could not be downloaded. Check your connection and try again.", ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new AiPackException($"The AI pack could not be saved: {ex.Message}", ex);
        }
    }

    /// <summary>Deletes the pack. An AI app may still be running the helper; then it goes at the next start.</summary>
    public void Remove()
    {
        if (!Directory.Exists(_folder))
        {
            return;
        }

        try
        {
            if (File.Exists(HelperPath))
            {
                File.Move(HelperPath, OldName());
            }

            foreach (string name in (string[])[AgentPipe.AppPathFile, AgentPipe.CommandLineKeyFile])
            {
                File.Delete(Path.Combine(_folder, name));
            }

            RemoveLeftovers();
            if (!Directory.EnumerateFileSystemEntries(_folder).Any())
            {
                Directory.Delete(_folder);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Without a connected app and with the pipe closed, what is left can do nothing.
        }
    }

    /// <summary>Tells the helper where this PDM is, so it can start it.</summary>
    public void WriteAppPath(string appPath)
    {
        try
        {
            File.WriteAllText(Path.Combine(_folder, AgentPipe.AppPathFile), appPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // AI apps then only work while PDM is open.
        }
    }

    private async Task<AiPackManifest> FetchManifestAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        byte[] json = await _client.GetByteArrayAsync(_manifestUrl, timeout.Token).ConfigureAwait(false);
        AiPackManifest manifest = JsonSerializer.Deserialize(json, AiAppsJson.Default.AiPackManifest)
                                  ?? throw new JsonException("Empty manifest.");

        using var key = ECDsa.Create();
        key.ImportSubjectPublicKeyInfo(_publicKey, out _);
        if (!key.VerifyData(manifest.SignedBytes(), Convert.FromBase64String(manifest.Signature),
                HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence))
        {
            throw new AiPackException("The AI pack is not signed by Perfect Download Manager, so it was not installed.");
        }

        if (manifest.Protocol != AgentPipe.Version)
        {
            throw new AiPackException("The AI pack needs a newer version of PDM. Update PDM first.");
        }

        return manifest;
    }

    private async Task DownloadAsync(
        AiPackManifest manifest, string path, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        if (manifest.PackageSizeBytes is <= 0 or > MaxPackageBytes)
        {
            throw new InvalidDataException("Unexpected size.");
        }

        using HttpResponseMessage response = await _client
            .GetAsync(manifest.PackageUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using Stream network = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        byte[] buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await network.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            total += read;
            if (total > manifest.PackageSizeBytes)
            {
                break;
            }

            hash.AppendData(buffer, 0, read);
            await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            progress?.Report(total / (double)manifest.PackageSizeBytes);
        }

        if (total != manifest.PackageSizeBytes ||
            Convert.ToHexStringLower(hash.GetHashAndReset()) != manifest.PackageSha256.ToLowerInvariant())
        {
            throw new InvalidDataException("The package does not match its manifest.");
        }
    }

    private static void Extract(string package, string helper)
    {
        using ZipArchive zip = ZipFile.OpenRead(package);
        ZipArchiveEntry entry = zip.GetEntry(HelperName) ?? throw new InvalidDataException("The helper is missing.");
        if (entry.Length > MaxHelperBytes)
        {
            throw new InvalidDataException("Unexpected size.");
        }

        entry.ExtractToFile(helper);
    }

    /// <summary>Windows lets a running program be renamed but not overwritten, so the old one is moved aside.</summary>
    private void Replace(string helper)
    {
        string? old = null;
        if (File.Exists(HelperPath))
        {
            old = OldName();
            File.Move(HelperPath, old);
        }

        try
        {
            File.Move(helper, HelperPath);
        }
        catch when (old is not null)
        {
            File.Move(old, HelperPath);
            throw;
        }

        RemoveLeftovers();
    }

    private string OldName() => Path.Combine(_folder, $"perfectdm-{Guid.NewGuid():N}.old");

    private void RemoveLeftovers()
    {
        foreach (string file in Directory.EnumerateFiles(_folder)
                     .Where(f => Path.GetExtension(f) is ".old" or ".tmp").ToArray())
        {
            try
            {
                File.Delete(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Still running. Tried again next time.
            }
        }
    }

    // "1.6.0" and "1.6.0.0" are the same version; Version compares them as different.
    private static Version Normalize(Version v) => new(v.Major, v.Minor, Math.Max(v.Build, 0), Math.Max(v.Revision, 0));
}
