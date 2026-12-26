using System.Text.Json.Nodes;
using PDM.AgentProtocol;
using PDM.App.AiApps;

namespace PDM.App.Tests.AiApps;

/// <summary>PDM changes other programs' settings here, so what was in them must survive.</summary>
public sealed class AiAppConnectorTests : IDisposable
{
    private const string Helper = @"C:\Users\Zoë ""Z"" O'Neil\perfectdm.exe";
    private readonly string _dir = Directory.CreateTempSubdirectory("pdm-connect-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public async Task Json_settings_keep_everything_else()
    {
        string file = Path.Combine(_dir, "mcp.json");
        File.WriteAllText(file, """{"theme":"d’accord <b>","mcpServers":{"github":{"command":"gh","args":["a"]}},"n":1.50}""");
        var connector = new JsonAppConnector("x", "X", "", () => [file], "mcpServers");

        await connector.ConnectAsync(Helper, "key1");
        await connector.ConnectAsync(Helper, "key2"); // connecting again replaces the entry

        string text = File.ReadAllText(file);
        JsonObject root = JsonNode.Parse(text)!.AsObject();
        Assert.Equal(Helper, (string?)root["mcpServers"]!["perfectdm"]!["command"]);
        Assert.Equal("key2", (string?)root["mcpServers"]!["perfectdm"]!["env"]![AgentPipe.KeyVariable]);
        Assert.Equal("gh", (string?)root["mcpServers"]!["github"]!["command"]);
        Assert.Contains("d’accord <b>", text);
        Assert.Contains("1.50", text);

        await connector.DisconnectAsync();
        root = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
        Assert.Equal(["github"], root["mcpServers"]!.AsObject().Select(p => p.Key));
        Assert.Single(Directory.GetFiles(_dir)); // no temporary file left
    }

    [Fact]
    public async Task A_missing_or_empty_file_is_created_and_vs_code_gets_its_type()
    {
        string missing = Path.Combine(_dir, "Code", "mcp.json");
        string empty = Path.Combine(_dir, "empty.json");
        File.WriteAllText(empty, "\n");

        await new JsonAppConnector("x", "X", "", () => [missing, empty], "servers", addType: true).ConnectAsync(Helper, "k");

        foreach (string file in (string[])[missing, empty])
        {
            Assert.Equal("stdio", (string?)JsonNode.Parse(File.ReadAllText(file))!["servers"]!["perfectdm"]!["type"]);
        }
    }

    [Theory]
    [InlineData("{ // my servers\n \"mcpServers\": {} }")]
    [InlineData("{ \"mcpServers\": {}, }")]
    [InlineData("[]")]
    [InlineData("{ \"mcpServers\": [] }")]
    public async Task A_file_pdm_cannot_keep_intact_is_left_alone(string text)
    {
        string good = Path.Combine(_dir, "good.json");
        string file = Path.Combine(_dir, "mcp.json");
        File.WriteAllText(good, "{}");
        File.WriteAllText(file, text);

        await Assert.ThrowsAsync<AiAppConnectException>(() =>
            new JsonAppConnector("x", "X", "", () => [good, file], "mcpServers").ConnectAsync(Helper, "k"));

        Assert.Equal(text, File.ReadAllText(file));
        Assert.Equal("{}", File.ReadAllText(good)); // all or nothing
    }

    [Fact]
    public void Codex_settings_keep_everything_else()
    {
        const string before = "# mine\r\nmodel = \"x\"\r\n\r\n[mcp_servers.github]\r\ncommand = \"gh\" # keep\r\n\r\n[mcp_servers.perfectdm2]\r\ncommand = \"no\"\r\n";

        string added = CodexConnector.Add(before, Helper, "key1");
        string again = CodexConnector.Add(added, Helper, "key2");

        Assert.StartsWith(before.TrimEnd(), again);
        Assert.Equal(1, Count(again, "[mcp_servers.perfectdm]"));
        Assert.Contains("""command = "C:\\Users\\Zoë \"Z\" O'Neil\\perfectdm.exe" """.Trim(), again);
        Assert.Contains("PERFECTDM_KEY = \"key2\"", again);
        Assert.DoesNotContain("key1", again);
        Assert.Equal(before.TrimEnd(), CodexConnector.Remove(again).TrimEnd());
    }

    [Fact]
    public void Codex_tables_the_user_added_below_pdms_entry_go_with_it_and_later_ones_stay()
    {
        string text = CodexConnector.Add("", Helper, "k") +
                      "\n[mcp_servers.\"perfectdm\".tools.add_download]\napproval_mode = \"approve\"\n\n[profiles.fast]\nmodel = \"y\"\n";

        Assert.Equal("[profiles.fast]\nmodel = \"y\"\n", CodexConnector.Remove(text));
    }

    [Fact]
    public async Task Codex_settings_written_another_way_are_left_alone()
    {
        string file = Path.Combine(_dir, "config.toml");
        const string text = "mcp_servers = { github = { command = \"gh\" } }\n";
        File.WriteAllText(file, text);

        await Assert.ThrowsAsync<AiAppConnectException>(() => new CodexConnector(_dir).ConnectAsync(Helper, "k"));

        Assert.Equal(text, File.ReadAllText(file));
    }

    private static int Count(string text, string part) => text.Split(part).Length - 1;
}
