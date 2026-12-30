using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Win32;
using PDM.Agent;
using PDM.AgentProtocol;
using PDM.App.AiApps;
using PDM.Platform.Windows;

namespace PDM.App.Tests.AiApps;

/// <summary>The feature as a whole: switched on, an app connected and used, and switched off again.</summary>
public sealed class AiAppsServiceTests : IAsyncLifetime
{
    private readonly string _pipe = "PDM.Test." + Guid.NewGuid().ToString("N");
    private readonly PackServer _packs = new();
    private AiFixture _pdm = null!;
    private AiAppsService _service = null!;

    private string PackFolder => Path.Combine(_pdm.Root, "ai-apps");
    private string AppSettings => Path.Combine(_pdm.Root, "app", "mcp.json");

    public async Task InitializeAsync()
    {
        _pdm = await AiFixture.CreateAsync();
        _service = Create();
        await _service.StartAsync(_pdm.User);
    }

    public async Task DisposeAsync()
    {
        await _service.DisposeAsync();
        await _pdm.DisposeAsync();
        _packs.Dispose();
    }

    [Fact]
    public async Task Off_means_nobody_can_connect_and_nothing_was_fetched()
    {
        Assert.False(_service.Store.Enabled);
        Assert.Empty(_packs.Requests);
        Assert.Equal(AgentError.PdmNotRunning, (await ListAsync("any")).Error);
    }

    [Fact]
    public async Task A_folder_the_user_allows_is_used_without_a_question()
    {
        string key = await _pdm.ConnectAsync("cursor", "Cursor");
        string folder = Path.Combine(_pdm.Root, "models");
        Assert.True(await _service.AllowFolderAsync("cursor", folder + "\\"));

        AgentDownload saved = await _pdm.FinishAsync(key,
            await _pdm.AddAsync(key, "https://files.example/a.bin", Path.Combine(folder, "new")));

        Assert.Empty(_pdm.User.Questions);
        Assert.Equal(Path.Combine(folder, "new", "a.bin"), saved.SavedTo);
    }

    [Theory]
    [InlineData(@"C:\Windows")]
    [InlineData(@"\\nas.example\share")]
    [InlineData(@"C:\work\.git")]
    [InlineData("")]
    public async Task Some_folders_can_never_be_allowed(string folder)
    {
        await _pdm.ConnectAsync("cursor", "Cursor");
        Assert.False(await _service.AllowFolderAsync("cursor", folder));
        Assert.All(_service.Store.Apps, app => Assert.Empty(app.Folders));
    }

    [Fact]
    public async Task On_connect_use_restart_and_off()
    {
        _packs.Publish("1.0.0", "helper"u8.ToArray());
        await _service.EnableAsync();
        await _service.ConnectAsync(_service.Connectors[0]);

        // The app starts the helper with what PDM wrote into its settings.
        JsonNode entry = JsonNode.Parse(File.ReadAllText(AppSettings))!["mcpServers"]!["perfectdm"]!;
        Assert.True(File.Exists((string?)entry["command"]));
        string key = (string)entry["env"]![AgentPipe.KeyVariable]!;
        Assert.Null((await ListAsync(key)).Error);
        Assert.NotNull(_service.Entries.Single(e => e.Id == "app").Connected);

        // After PDM starts again the same key still works, even when the update server cannot be reached.
        await _service.DisposeAsync();
        _packs["/ai-pack/manifest.json"] = "gone"u8.ToArray();
        _service = Create();
        await _service.StartAsync(_pdm.User);
        Assert.Null((await ListAsync(key)).Error);

        Assert.Empty(await _service.DisableAsync());
        Assert.False(Directory.Exists(PackFolder));
        Assert.DoesNotContain("perfectdm", File.ReadAllText(AppSettings));
        Assert.Equal(AgentError.PdmNotRunning, (await ListAsync(key)).Error);
        Assert.Empty(_service.Store.Apps);
    }

    [Fact]
    public async Task A_pack_that_cannot_be_installed_leaves_the_feature_off()
    {
        await Assert.ThrowsAsync<AiPackException>(() => _service.EnableAsync());

        Assert.False(_service.Store.Enabled);
        Assert.Equal(AgentError.PdmNotRunning, (await ListAsync("any")).Error);
    }

    [Fact]
    public async Task An_app_whose_settings_cannot_be_changed_gets_no_key()
    {
        _packs.Publish("1.0.0", "helper"u8.ToArray());
        await _service.EnableAsync();
        Directory.CreateDirectory(Path.GetDirectoryName(AppSettings)!);
        File.WriteAllText(AppSettings, "{ // mine\n}");

        await Assert.ThrowsAsync<AiAppConnectException>(() => _service.ConnectAsync(_service.Connectors[0]));

        Assert.Empty(_service.Store.Apps);
    }

    [Fact]
    public async Task An_app_set_up_by_hand_works_until_it_is_disconnected()
    {
        _packs.Publish("1.0.0", "helper"u8.ToArray());
        await _service.EnableAsync();
        AiAppManualSetup setup = await _service.ConnectManuallyAsync("  My agent ");
        string key = (string)JsonNode.Parse(setup.Json)!["mcpServers"]!["perfectdm"]!["env"]![AgentPipe.KeyVariable]!;
        Assert.Contains(key, setup.ClaudeCodeCommand);
        Assert.Null((await ListAsync(key)).Error);

        AiAppEntry entry = _service.Entries.Single(e => e.Name == "My agent");
        Assert.False(await _service.DisconnectAsync(entry)); // only the user can take it out of the app

        Assert.Equal(AgentError.NotConnected, (await ListAsync(key)).Error);
    }

    [Fact]
    public void The_users_path_keeps_its_variables_and_order()
    {
        string key = @"Software\PDM.Test." + Guid.NewGuid().ToString("N");
        try
        {
            const string before = @"%USERPROFILE%\bin;C:\Tools\;;D:\x";
            using (RegistryKey registry = Registry.CurrentUser.CreateSubKey(key))
            {
                registry.SetValue("Path", before, RegistryValueKind.ExpandString);
            }

            var path = new WindowsUserPath(key);
            path.Add(@"C:\PDM\ai");
            path.Add(@"C:\pdm\AI\"); // already there
            Assert.Equal((before + @";C:\PDM\ai", RegistryValueKind.ExpandString), Read(key));
            path.Remove(@"C:\PDM\ai");
            path.Remove(@"C:\PDM\ai");
            Assert.Equal((before, RegistryValueKind.ExpandString), Read(key));
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(key, throwOnMissingSubKey: false);
        }

        static (string?, RegistryValueKind) Read(string key)
        {
            using RegistryKey registry = Registry.CurrentUser.OpenSubKey(key)!;
            return (registry.GetValue("Path", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string,
                registry.GetValueKind("Path"));
        }
    }

    private AiAppsService Create() => new(_pdm.Manager, _pdm.Store, _packs.CreatePack(PackFolder),
        [new JsonAppConnector("app", "App", "", () => [AppSettings], "mcpServers")], NullLogger.Instance, _pipe);

    // Patient while PDM should answer, because build machines can be busy.
    private Task<AgentReply> ListAsync(string key) => new PdmClient(key, _pipe, PackFolder + "-none",
            _service.Store.Enabled ? TimeSpan.FromSeconds(20) : null)
        .SendAsync(new AgentRequest { Action = AgentAction.List }, default);
}
