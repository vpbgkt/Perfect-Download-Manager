using System.Security.Cryptography;
using PDM.Core.Downloading;
using PDM.Core.Models;
using PDM.Core.Net;
using PDM.Core.Persistence;
using PDM.Core.Util;
using PDM.TestSupport;
using Xunit;

namespace PDM.Core.Tests;

/// <summary>What a finished file must pass, and carry, before it is in the user's folder.</summary>
public sealed class DeliveryTrustTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pdm-trust-" + Guid.NewGuid().ToString("N"));
    private readonly byte[] _content = RandomNumberGenerator.GetBytes(200_000);

    public DeliveryTrustTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public async Task A_file_with_the_required_checksum_is_delivered()
    {
        DownloadState state = await PrepareAsync("https://files.example/tool.zip");
        state.RequiredSha256 = Convert.ToHexStringLower(SHA256.HashData(_content));

        await Engine().RunAsync(state);

        Assert.Equal(DownloadStatus.Completed, state.Status);
        Assert.Equal(_content, File.ReadAllBytes(state.DestinationPath));
    }

    [Fact]
    public async Task A_file_with_another_checksum_is_not_delivered_even_when_digest_checks_are_off()
    {
        DownloadState state = await PrepareAsync("https://files.example/tool.zip");
        state.RequiredSha256 = new string('0', 64);

        await Assert.ThrowsAsync<DownloadException>(() =>
            Engine().RunAsync(state, options: new DownloadOptions { VerifyContentDigest = false }));

        Assert.Equal(DownloadStatus.Failed, state.Status);
        Assert.Equal(DownloadWorker.ChecksumMismatchMessage, state.ErrorMessage);
        Assert.False(File.Exists(state.DestinationPath));
        Assert.Equal(0, state.BytesDownloaded);
    }

    [Fact]
    public async Task A_download_for_an_ai_app_never_uses_the_ordinary_client()
    {
        DownloadState state = await PrepareAsync("https://files.example/tool.zip");
        state.RequestedByApp = "app";

        await Assert.ThrowsAsync<InvalidOperationException>(() => Engine().RunAsync(state));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => Engine().InspectForAppAsync(new Uri("https://files.example/tool.zip")));
    }

    [Fact]
    public async Task A_finished_file_is_marked_as_coming_from_the_internet_without_the_full_link()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // the mark is a Windows feature
        }

        DownloadState state = await PrepareAsync("https://files.example/setup.exe?token=private");

        await Engine().RunAsync(state);

        string mark = File.ReadAllText(state.DestinationPath + ":Zone.Identifier");
        Assert.Contains("ZoneId=3", mark);
        Assert.Contains("HostUrl=https://files.example/\r\n", mark);
        Assert.DoesNotContain("private", mark);
        Assert.Equal(_content, File.ReadAllBytes(state.DestinationPath));
    }

    [Theory]
    [InlineData("http://localhost:8080/a.exe", false)]
    [InlineData("http://nas/a.exe", false)]
    [InlineData("http://192.168.1.5/a.exe", true)]
    [InlineData("https://[2606:4700::1111]/a.exe", true)]
    public void Files_from_a_computer_named_without_a_domain_are_not_marked(string source, bool marked)
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // the mark is a Windows feature
        }

        string file = Path.Combine(_dir, Guid.NewGuid().ToString("N"));
        File.WriteAllText(file, "x");

        InternetMark.Apply(file, source);

        Assert.Equal(marked, File.Exists(file + ":Zone.Identifier"));
    }

    private DownloadEngine Engine()
    {
        var client = new HttpClient(new InMemoryHttpHandler(_content));
        return new DownloadEngine(new RemoteFileInspector(client),
            new JsonSidecarStateStore(Path.Combine(_dir, "state")), client);
    }

    private Task<DownloadState> PrepareAsync(string link) => Engine().PrepareAsync(new Uri(link), _dir);
}
