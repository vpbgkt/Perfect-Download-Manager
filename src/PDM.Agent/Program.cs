using System.Reflection;
using System.Text;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using PDM.Agent;
using PDM.AgentProtocol;

string version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.0.0";
string command = args.Length == 0 ? "help" : args[0];
switch (command)
{
    case "help" or "--help" or "-h" or "/?":
        Console.WriteLine(CommandLine.Help);
        return CommandLine.Success;

    case "version" or "--version":
        Console.WriteLine(version);
        return CommandLine.Success;

    case "mcp":
        var pdm = new PdmClient(Environment.GetEnvironmentVariable(AgentPipe.KeyVariable));
        var options = new McpServerOptions
        {
            ServerInfo = new Implementation { Name = "perfectdm", Title = "Perfect Download Manager", Version = version },
            ServerInstructions = McpTools.Instructions,
            ToolCollection = McpTools.Create(pdm)
        };
        await using (var server = McpServer.Create(new StdioServerTransport("perfectdm"), options))
        {
            await server.RunAsync();
        }

        return CommandLine.Success;

    default:
        Console.OutputEncoding = new UTF8Encoding(false);
        using (var stop = new CancellationTokenSource())
        {
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                stop.Cancel();
            };
            try
            {
                return await new CommandLine(new PdmClient(FindKey()), Console.Out, Console.Error)
                    .RunAsync(args, stop.Token);
            }
            catch (OperationCanceledException)
            {
                return CommandLine.Failure; // Ctrl+C. The download goes on in PDM.
            }
        }
}

// An AI app that runs the command passes its own key; a terminal uses the one PDM saved for it.
static string? FindKey()
{
    if (Environment.GetEnvironmentVariable(AgentPipe.KeyVariable) is { Length: > 0 } key)
    {
        return key;
    }

    try
    {
        return File.ReadAllText(Path.Combine(AppContext.BaseDirectory, AgentPipe.CommandLineKeyFile)).Trim();
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
        return null;
    }
}
