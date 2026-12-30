using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Server;
using PDM.Agent;
using PDM.AgentProtocol;
using PDM.App.AiApps;

namespace PDM.App.Tests.AiApps;

/// <summary>The perfectdm helper talking to PDM over a real pipe.</summary>
public sealed class HelperTests : IAsyncLifetime
{
    private readonly string _pipe = "PDM.Test." + Guid.NewGuid().ToString("N");
    private static readonly TimeSpan Patient = TimeSpan.FromSeconds(20); // for busy build machines
    private AiFixture _pdm = null!;
    private AiAppsPipeServer _server = null!;
    private string _key = null!;

    public async Task InitializeAsync()
    {
        _pdm = await AiFixture.CreateAsync();
        _key = await _pdm.ConnectAsync("command-line", "Command line");
        _server = new AiAppsPipeServer((r, t) => _pdm.Handler.HandleAsync(r, t), NullLogger.Instance, _pipe);
    }

    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
        await _pdm.DisposeAsync();
    }

    [Fact]
    public async Task An_app_can_connect_as_soon_as_pdm_listens()
    {
        for (int i = 0; i < 20; i++)
        {
            string name = _pipe + "-" + i;
            await using var server = new AiAppsPipeServer((r, t) => _pdm.Handler.HandleAsync(r, t), NullLogger.Instance, name);
            await using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
            client.Connect(0); // throws when there is no pipe yet
        }

        string stopped = _pipe + "-stopped";
        await new AiAppsPipeServer((r, t) => _pdm.Handler.HandleAsync(r, t), NullLogger.Instance, stopped).DisposeAsync();
        await using var late = new NamedPipeClientStream(".", stopped, PipeDirection.InOut, PipeOptions.Asynchronous);
        Assert.Throws<TimeoutException>(() => late.Connect(50));
    }

    [Fact]
    public async Task The_command_adds_waits_and_reports()
    {
        (int code, string output, _) = await RunAsync(
            "add", AiFixture.Link, "--sha256", _pdm.Internet.Sha256, "--folder", _pdm.Root, "--wait", "--json");

        AgentReply reply = JsonSerializer.Deserialize(output, AgentJsonContext.Default.AgentReply)!;
        Assert.Equal(0, code);
        Assert.Equal("matches", reply.Download!.Checksum);
        Assert.Equal(_pdm.Internet.Content, File.ReadAllBytes(reply.Download.SavedTo!));

        Assert.Equal(1, (await RunAsync("add", "https://files.example/b.zip", "--sha256", new string('0', 64), "--wait")).Code);
        Assert.Contains("failed", (await RunAsync("list")).Output);
    }

    [Theory]
    [InlineData("add")]
    [InlineData("add", "https://a.example/x", "--sha256")]
    [InlineData("list", "extra")]
    [InlineData("pause")]
    [InlineData("check", "https://a.example/x", "--folder", "C:\\x")]
    [InlineData("frobnicate")]
    public async Task Mistakes_in_the_command_are_explained(params string[] args)
    {
        (int code, _, string errors) = await RunAsync(args);
        Assert.Equal(CommandLine.Usage, code);
        Assert.Contains("perfectdm help", errors);
    }

    [Fact]
    public async Task Without_a_key_or_without_pdm_the_app_is_told_what_to_do()
    {
        var request = new AgentRequest { Action = AgentAction.List };
        Assert.Equal(AgentError.NotConnected, (await new PdmClient(null, _pipe).SendAsync(request, default)).Error);
        AgentReply reply = await new PdmClient(_key, _pipe + "-none", _pdm.Root).SendAsync(request, default);
        Assert.Equal(AgentError.PdmNotRunning, reply.Error);
    }

    [Fact]
    public void File_names_stay_readable() =>
        Assert.Equal("""{"error":"x","message":"More > फ़ाइल \"1\".zip"}""", ReadableJson.Write(AgentReply.Failed("x", "More > फ़ाइल \"1\".zip")));

    [Fact]
    public async Task Nonsense_on_the_pipe_does_not_stop_pdm_from_listening()
    {
        foreach (byte[] nonsense in (byte[][])[[], "not json\n"u8.ToArray(), "null\n"u8.ToArray(), [.. new byte[40_000], (byte)'\n']])
        {
            await using var pipe = new NamedPipeClientStream(".", _pipe, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(5000);
            try
            {
                await pipe.WriteAsync(nonsense);
            }
            catch (IOException)
            {
                // PDM hangs up once it is too long.
            }
        }

        Assert.Null((await new PdmClient(_key, _pipe, connectTimeout: Patient).SendAsync(new AgentRequest { Action = AgentAction.List }, default)).Error);
    }

    [Fact]
    public void Every_tool_says_what_it_does_to_the_pc()
    {
        McpServerPrimitiveCollection<McpServerTool> tools = McpTools.Create(new PdmClient(_key, _pipe));

        Assert.Equal(
            ["add_download", "cancel_download", "check_link", "get_download", "list_downloads", "pause_download", "resume_download"],
            tools.Select(t => t.ProtocolTool.Name).Order(StringComparer.Ordinal));
        Assert.All(tools, tool =>
        {
            Assert.False(string.IsNullOrEmpty(tool.ProtocolTool.Title));
            Assert.NotNull(tool.ProtocolTool.Annotations!.ReadOnlyHint);
            Assert.NotNull(tool.ProtocolTool.Annotations.DestructiveHint);
            Assert.False(tool.ProtocolTool.InputSchema.GetProperty("properties").TryGetProperty("token", out _));
        });
        Assert.True(tools["check_link"].ProtocolTool.Annotations!.ReadOnlyHint);
        Assert.True(tools["cancel_download"].ProtocolTool.Annotations!.DestructiveHint);
        Assert.Equal(["link"], tools["add_download"].ProtocolTool.InputSchema.GetProperty("required")
            .EnumerateArray().Select(e => e.GetString()));
    }

    private async Task<(int Code, string Output, string Errors)> RunAsync(params string[] args)
    {
        var output = new StringWriter();
        var errors = new StringWriter();
        int code = await new CommandLine(new PdmClient(_key, _pipe, connectTimeout: Patient), output, errors).RunAsync(args, default);
        return (code, output.ToString(), errors.ToString());
    }
}
