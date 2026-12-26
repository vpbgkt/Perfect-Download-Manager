using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using PDM.AgentProtocol;
using PDM.App.AiApps;

namespace PDM.App.Tests.AiApps;

/// <summary>PDM runs what it downloads here, so only a genuine pack may be installed.</summary>
public sealed class AiPackTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pdm-pack-" + Guid.NewGuid().ToString("N"));
    private readonly PackServer _server = new();

    public void Dispose()
    {
        _server.Dispose();
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    [Fact]
    public async Task Installs_replaces_a_running_helper_and_removes()
    {
        _server.Publish("1.0.0", "first"u8.ToArray());
        AiPack pack = Pack();
        var progress = new List<double>();
        await pack.EnsureAsync(new Direct(progress));
        Assert.Equal("first", File.ReadAllText(pack.HelperPath));
        Assert.Equal(1, progress[^1]);

        // The test file has no version, so PDM takes the newer pack. Windows keeps a running program open
        // so that it can be renamed but not overwritten; this does the same.
        _server.Publish("1.1.0", "second"u8.ToArray());
        using (File.Open(pack.HelperPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
        {
            await pack.EnsureAsync();
            Assert.Equal("second", File.ReadAllText(pack.HelperPath));
        }

        pack.WriteAppPath(@"C:\PDM\PDM.exe");
        pack.Remove();
        Assert.False(Directory.Exists(_dir));
    }

    [Fact]
    public async Task An_unchanged_version_is_not_downloaded_again()
    {
        // A program with a version: this test's own host.
        Directory.CreateDirectory(_dir);
        AiPack pack = Pack();
        File.Copy(Path.Combine(AppContext.BaseDirectory, "perfectdm.exe"), pack.HelperPath);
        Version installed = pack.InstalledVersion!;

        _server.Publish(installed.ToString(3), "x"u8.ToArray());
        await pack.EnsureAsync();

        Assert.Equal(["/ai-pack/manifest.json"], _server.Requests);
    }

    [Theory]
    [InlineData("other key")]
    [InlineData("version")]
    [InlineData("file")]
    [InlineData("protocol")]
    [InlineData("size")]
    [InlineData("missing helper")]
    public async Task Anything_that_is_not_genuine_is_not_installed(string problem)
    {
        using var otherKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        _server.Publish("1.0.0", "evil"u8.ToArray(),
            signer: problem == "other key" ? otherKey : null,
            protocol: problem == "protocol" ? AgentPipe.Version + 1 : AgentPipe.Version,
            entry: problem == "missing helper" ? "other.exe" : "perfectdm.exe",
            change: problem switch
            {
                "version" => m => PackServer.Copy(m, version: "9.0.0"),
                "size" => m => PackServer.Copy(m, size: m.PackageSizeBytes + 1),
                _ => null
            });
        if (problem == "file")
        {
            _server["/ai-pack/pack.zip"][^1] ^= 1;
        }

        await Assert.ThrowsAsync<AiPackException>(() => Pack().EnsureAsync());

        Assert.True(!Directory.Exists(_dir) || Directory.GetFiles(_dir).Length == 0);
    }

    [Fact]
    public void A_signature_for_a_pdm_update_does_not_fit_a_pack()
    {
        // Both are signed by the same key. An update's signed text is JSON, a pack's starts with its purpose.
        byte[] text = new AiPackManifest
        {
            Version = "1.0.0", Protocol = 1, PackageUrl = "https://a.example/p.zip", PackageSizeBytes = 5,
            PackageSha256 = "ab", Signature = ""
        }.SignedBytes();
        Assert.Equal("pdm-ai-pack\n1.0.0\n1\nhttps://a.example/p.zip\n5\nab", System.Text.Encoding.UTF8.GetString(text));
    }

    private AiPack Pack() => _server.CreatePack(_dir);

    private sealed class Direct(List<double> values) : IProgress<double>
    {
        public void Report(double value) => values.Add(value);
    }
}

/// <summary>Publishes packs signed with a key of its own.</summary>
internal sealed class PackServer : HttpMessageHandler
{
    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly Dictionary<string, byte[]> _files = [];

    public List<string> Requests { get; } = [];
    public byte[] this[string path] { get => _files[path]; set => _files[path] = value; }

    public AiPack CreatePack(string folder) => new(new HttpClient(this),
        Convert.ToBase64String(_key.ExportSubjectPublicKeyInfo()), new Uri("https://updates.example/ai-pack/manifest.json"), folder);

    public void Publish(string version, byte[] helper, ECDsa? signer = null, int protocol = AgentPipe.Version,
        string entry = "perfectdm.exe", Func<AiPackManifest, AiPackManifest>? change = null)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            using Stream file = zip.CreateEntry(entry).Open();
            file.Write(helper);
        }

        byte[] package = stream.ToArray();
        var manifest = new AiPackManifest
        {
            Version = version, Protocol = protocol, PackageUrl = "https://updates.example/ai-pack/pack.zip",
            PackageSizeBytes = package.Length, PackageSha256 = Convert.ToHexStringLower(SHA256.HashData(package)), Signature = ""
        };
        manifest = Copy(manifest, signature: Convert.ToBase64String((signer ?? _key).SignData(
            manifest.SignedBytes(), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence)));
        _files["/ai-pack/pack.zip"] = package;
        _files["/ai-pack/manifest.json"] = JsonSerializer.SerializeToUtf8Bytes(
            change?.Invoke(manifest) ?? manifest, AiAppsJson.Default.AiPackManifest);
    }

    public static AiPackManifest Copy(AiPackManifest m, string? version = null, long? size = null, string? signature = null) => new()
    {
        Version = version ?? m.Version, Protocol = m.Protocol, PackageUrl = m.PackageUrl,
        PackageSizeBytes = size ?? m.PackageSizeBytes, PackageSha256 = m.PackageSha256, Signature = signature ?? m.Signature
    };

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        string path = request.RequestUri!.AbsolutePath;
        Requests.Add(path);
        return Task.FromResult(_files.TryGetValue(path, out byte[]? file)
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(file) }
            : new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    protected override void Dispose(bool disposing)
    {
        _key.Dispose();
        base.Dispose(disposing);
    }
}
