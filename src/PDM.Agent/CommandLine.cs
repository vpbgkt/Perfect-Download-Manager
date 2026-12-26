using System.Globalization;
using PDM.AgentProtocol;

namespace PDM.Agent;

/// <summary>perfectdm as a command, for scripts and for coding agents that prefer one over MCP.</summary>
internal sealed class CommandLine(PdmClient pdm, TextWriter output, TextWriter errors)
{
    public const int Success = 0;
    public const int Failure = 1;
    public const int Usage = 2;

    public const string Help = """
        perfectdm - download files with Perfect Download Manager

          perfectdm add <link> [--sha256 <hex>] [--folder <path>] [--name <file name>] [--wait]
          perfectdm check <link>
          perfectdm list
          perfectdm status <id> [--wait]
          perfectdm pause | resume | cancel <id>
          perfectdm mcp            for AI apps: speaks MCP on standard input and output

        --wait   stay until the download is finished; the exit code is 0 only when the file is saved
        --json   print PDM's answer as JSON

        PDM asks you before a download starts. To use this command, choose Connect next to
        "Command line" in PDM under More > AI apps.
        """;

    private bool _json;
    private bool _wait;

    public async Task<int> RunAsync(string[] args, CancellationToken cancellationToken)
    {
        if (!TryParse(args, out AgentRequest request, out string? problem))
        {
            await errors.WriteLineAsync(problem).ConfigureAwait(false);
            await errors.WriteLineAsync("Run perfectdm help to see the commands.").ConfigureAwait(false);
            return Usage;
        }

        AgentReply reply = await pdm.SendAsync(request, cancellationToken).ConfigureAwait(false);
        while (_wait && reply.Download is { } waiting && !AgentStatus.IsFinal(waiting.Status) &&
               waiting.Status != AgentStatus.Paused)
        {
            await errors.WriteLineAsync(Describe(waiting)).ConfigureAwait(false);
            reply = await pdm.SendAsync(new AgentRequest
            {
                Action = AgentAction.Get, Id = waiting.Id, WaitSeconds = AgentPipe.MaxWaitSeconds
            }, cancellationToken).ConfigureAwait(false);
        }

        await PrintAsync(reply).ConfigureAwait(false);
        if (reply.Error is not null)
        {
            return Failure;
        }

        return reply.Download is not { } download ||
               (_wait ? download.Status == AgentStatus.Completed
                      : download.Status is not (AgentStatus.Declined or AgentStatus.Failed))
            ? Success
            : Failure;
    }

    /// <summary>Reads the arguments into a request.</summary>
    internal bool TryParse(string[] args, out AgentRequest request, out string? problem)
    {
        request = new AgentRequest();
        problem = null;
        string? operand = null;
        for (int i = 1; i < args.Length; i++)
        {
            string arg = args[i];
            switch (arg)
            {
                case "--json":
                    _json = true;
                    break;
                case "--wait":
                    _wait = true;
                    break;
                case "--sha256" or "--folder" or "--name":
                    if (args[0] != "add")
                    {
                        problem = $"{arg} only works with add.";
                        return false;
                    }

                    if (++i >= args.Length)
                    {
                        problem = $"{arg} needs a value.";
                        return false;
                    }

                    switch (arg)
                    {
                        case "--sha256": request.Sha256 = args[i]; break;
                        case "--folder": request.Folder = Path.GetFullPath(args[i]); break;
                        default: request.FileName = args[i]; break;
                    }

                    break;
                default:
                    if (arg.StartsWith('-') || operand is not null)
                    {
                        problem = $"Unexpected: {arg}";
                        return false;
                    }

                    operand = arg;
                    break;
            }
        }

        switch (args[0])
        {
            case "add":
                request.Action = AgentAction.Add;
                request.Link = operand;

                // Without --wait the command still stays for the answer, as a person expects of a command.
                request.WaitSeconds = AgentPipe.MaxWaitSeconds;
                break;
            case "check":
                request.Action = AgentAction.Check;
                request.Link = operand;
                break;
            case "list":
                request.Action = AgentAction.List;
                return operand is null || Fail($"Unexpected: {operand}", out problem);
            case "status":
                request.Action = AgentAction.Get;
                request.Id = operand;
                break;
            case "pause" or "resume" or "cancel":
                request.Action = args[0];
                request.Id = operand;
                break;
            default:
                return Fail($"Unknown command: {args[0]}", out problem);
        }

        return operand is not null || Fail(
            args[0] is "add" or "check" ? $"{args[0]} needs a link." : $"{args[0]} needs an id.", out problem);
    }

    private static bool Fail(string text, out string? problem)
    {
        problem = text;
        return false;
    }

    private async Task PrintAsync(AgentReply reply)
    {
        if (_json)
        {
            await output.WriteLineAsync(ReadableJson.Write(reply)).ConfigureAwait(false);
            return;
        }

        if (reply.Error is not null)
        {
            await errors.WriteLineAsync(reply.Message ?? reply.Error).ConfigureAwait(false);
        }
        else if (reply.Link is { } link)
        {
            await output.WriteLineAsync($"{link.FileName}  {Size(link.SizeBytes)}  from {link.Site}").ConfigureAwait(false);
        }
        else if (reply.Download is { } download)
        {
            await output.WriteLineAsync(Describe(download)).ConfigureAwait(false);
        }
        else if (reply.Downloads is { Count: > 0 } downloads)
        {
            foreach (AgentDownload item in downloads)
            {
                await output.WriteLineAsync(Describe(item)).ConfigureAwait(false);
            }
        }
        else
        {
            await output.WriteLineAsync("No downloads.").ConfigureAwait(false);
        }
    }

    private static string Describe(AgentDownload d)
    {
        string status = d.Status.Replace('_', ' ');
        string progress = d is { Status: AgentStatus.Downloading, Percent: { } percent }
            ? string.Create(CultureInfo.InvariantCulture, $" {percent:0.#}%")
            : string.Empty;
        string tail = d.SavedTo is not null ? $"  {d.SavedTo}" : d.Message is not null ? $"  {d.Message}" : string.Empty;
        return $"{d.Id}  {status}{progress}  {d.FileName}  {Size(d.SizeBytes)}{tail}";
    }

    private static string Size(long? bytes)
    {
        if (bytes is not { } value)
        {
            return "size unknown";
        }

        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double size = value;
        int unit = 0;
        while (size >= 1024 && unit < units.Length - 1)
        {
            size /= 1024;
            unit++;
        }

        return string.Create(CultureInfo.InvariantCulture, $"{size:0.#} {units[unit]}");
    }
}
