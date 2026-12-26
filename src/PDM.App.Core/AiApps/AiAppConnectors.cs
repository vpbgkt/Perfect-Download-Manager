using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PDM.AgentProtocol;
using PDM.Platform;

namespace PDM.App.AiApps;

/// <summary>An AI app could not be connected. The message is for the user.</summary>
public sealed class AiAppConnectException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Writes PDM into one AI app's own settings, and takes it out again.</summary>
public abstract class AiAppConnector(string id, string name, string afterConnect)
{
    /// <summary>What the entry is called in the AI app.</summary>
    protected const string EntryName = "perfectdm";

    public string Id { get; } = id;
    public string Name { get; } = name;

    /// <summary>What the user has to do before the app sees the change.</summary>
    public string AfterConnect { get; } = afterConnect;

    /// <summary>Whether the app is on this PC.</summary>
    public abstract bool IsInstalled { get; }

    /// <exception cref="AiAppConnectException">The app's settings could not be changed.</exception>
    public abstract Task ConnectAsync(string helper, string key);

    /// <exception cref="AiAppConnectException">The app's settings could not be changed.</exception>
    public abstract Task DisconnectAsync();

    /// <summary>Replaces a settings file in one step, so the app never reads half of it.</summary>
    protected static void WriteSettings(string path, string text)
    {
        try
        {
            // Some people keep their settings elsewhere and link to them. Replace the file, not the link.
            string target = File.Exists(path)
                ? File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName ?? path
                : path;
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            string temporary = target + ".pdm.tmp";
            File.WriteAllText(temporary, text, new UTF8Encoding(false));
            File.Move(temporary, target, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new AiAppConnectException($"PDM could not change {path}: {ex.Message}", ex);
        }
    }

    protected static string? ReadSettings(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new AiAppConnectException($"PDM could not read {path}: {ex.Message}", ex);
        }
    }

    /// <summary>The apps PDM can connect by itself.</summary>
    /// <param name="helperFolder">Where the AI pack is, for the command line.</param>
    /// <param name="userPath">The user's Path, or null to leave the command line out.</param>
    public static IReadOnlyList<AiAppConnector> CreateAll(string helperFolder, IUserPath? userPath)
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string packages = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Packages");

        var all = new List<AiAppConnector>
        {
            new JsonAppConnector("claude-desktop", "Claude Desktop",
                "Quit Claude from the notification area and open it again.",
                () => ClaudeDesktopFiles(roaming, packages), "mcpServers"),
            new ClaudeCodeConnector(home),
            new CodexConnector(Path.Combine(home, ".codex")),
            new JsonAppConnector("cursor", "Cursor", "Cursor picks it up by itself. If not, restart Cursor.",
                () => IfFolder(Path.Combine(home, ".cursor"), "mcp.json"), "mcpServers"),
            new JsonAppConnector("vscode", "VS Code", "In VS Code, start perfectdm when it asks whether you trust it.",
                () => IfFolder(Path.Combine(roaming, "Code", "User"), "mcp.json"), "servers", addType: true)
        };
        if (userPath is not null)
        {
            all.Add(new CommandLineConnector(helperFolder, userPath));
        }

        return all;
    }

    private static IEnumerable<string> IfFolder(string folder, string file) =>
        Directory.Exists(folder) ? [Path.Combine(folder, file)] : [];

    /// <summary>
    /// The Microsoft Store build of Claude keeps its own copy of the settings folder and does not look at the
    /// ordinary one, so both get the entry when both exist.
    /// </summary>
    private static IEnumerable<string> ClaudeDesktopFiles(string roaming, string packages)
    {
        const string file = "claude_desktop_config.json";
        IEnumerable<string> store = Directory.Exists(packages)
            ? Directory.EnumerateDirectories(packages, "Claude_*")
                .Select(package => Path.Combine(package, "LocalCache", "Roaming", "Claude", file))
            : [];
        return IfFolder(Path.Combine(roaming, "Claude"), file).Concat(store);
    }
}

/// <summary>An app whose settings are a JSON file with a list of MCP servers.</summary>
internal sealed class JsonAppConnector(
    string id, string name, string afterConnect, Func<IEnumerable<string>> files, string section, bool addType = false)
    : AiAppConnector(id, name, afterConnect)
{
    public override bool IsInstalled => files().Any();

    public override Task ConnectAsync(string helper, string key) => ChangeAsync(root =>
    {
        JsonNode? existing = root[section];
        if (existing is not (null or JsonObject))
        {
            throw new AiAppConnectException($"{Name}'s settings look different than expected, so PDM did not change them.");
        }

        if (existing is not JsonObject servers)
        {
            servers = [];
            root[section] = servers;
        }

        servers[EntryName] = Entry(helper, key, addType);
        return true;
    });

    public override Task DisconnectAsync() =>
        ChangeAsync(root => root[section] is JsonObject servers && servers.Remove(EntryName));

    /// <summary>The entry itself, also shown to the user for apps PDM cannot connect by itself.</summary>
    internal static JsonObject Entry(string helper, string key, bool addType)
    {
        var entry = new JsonObject();
        if (addType)
        {
            entry["type"] = "stdio";
        }

        entry["command"] = helper;
        entry["args"] = new JsonArray((JsonNode)"mcp");
        entry["env"] = new JsonObject { [AgentPipe.KeyVariable] = key };
        return entry;
    }

    internal static string Write(JsonNode node)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions
               {
                   Indented = true,
                   Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping // keep the user's text as it was
               }))
        {
            node.WriteTo(writer);
        }

        return Encoding.UTF8.GetString(stream.ToArray()) + "\n";
    }

    private Task ChangeAsync(Func<JsonObject, bool> change)
    {
        // Read and change every file before writing any, so a problem with one leaves all as they were.
        var changed = new List<(string Path, string Text)>();
        foreach (string path in files())
        {
            string? text = ReadSettings(path);
            JsonObject root;
            try
            {
                root = string.IsNullOrWhiteSpace(text)
                    ? []
                    : JsonNode.Parse(text) as JsonObject ?? throw new JsonException("Not an object.");
            }
            catch (JsonException ex)
            {
                // Comments, or a mistake the app forgives. Rewriting the file would lose them.
                throw new AiAppConnectException(
                    $"PDM cannot change {path} without losing something in it. " +
                    "Use \"Another app\" and paste the text into that file.", ex);
            }

            if (change(root))
            {
                changed.Add((path, Write(root)));
            }
        }

        foreach ((string path, string text) in changed)
        {
            WriteSettings(path, text);
        }

        return Task.CompletedTask;
    }
}

/// <summary>Codex keeps its settings in TOML. PDM only ever touches its own tables in it.</summary>
internal sealed partial class CodexConnector(string folder)
    : AiAppConnector("codex", "Codex", "Start a new Codex session.")
{
    private string FilePath => Path.Combine(folder, "config.toml");

    public override bool IsInstalled => Directory.Exists(folder);

    public override Task ConnectAsync(string helper, string key)
    {
        string text = ReadSettings(FilePath) ?? string.Empty;
        if (InlineServers().IsMatch(text))
        {
            throw new AiAppConnectException(
                $"PDM cannot change {FilePath} safely. Run \"codex mcp add\" yourself, or use \"Another app\".");
        }

        WriteSettings(FilePath, Add(text, helper, key));
        return Task.CompletedTask;
    }

    public override Task DisconnectAsync()
    {
        if (ReadSettings(FilePath) is { } text && Remove(text) is var without && without != text)
        {
            WriteSettings(FilePath, without);
        }

        return Task.CompletedTask;
    }

    internal static string Add(string text, string helper, string key)
    {
        string before = Remove(text).TrimEnd();
        return (before.Length == 0 ? string.Empty : before + "\n\n") +
               $"""
               [mcp_servers.{EntryName}]
               command = {Quote(helper)}
               args = ["mcp"]
               tool_timeout_sec = 90

               [mcp_servers.{EntryName}.env]
               {AgentPipe.KeyVariable} = {Quote(key)}

               """.ReplaceLineEndings("\n");
    }

    internal static string Remove(string text)
    {
        var kept = new StringBuilder(text.Length);
        bool ours = false;
        foreach (string line in LinesWithEndings().Matches(text).Select(m => m.Value))
        {
            if (line.TrimStart().StartsWith('['))
            {
                ours = OurTable().IsMatch(line);
            }

            if (!ours)
            {
                kept.Append(line);
            }
        }

        return kept.ToString();
    }

    private static string Quote(string value) =>
        "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    [GeneratedRegex(@"[^\n]*\n|[^\n]+$")]
    private static partial Regex LinesWithEndings();

    [GeneratedRegex(@"^\s*\[\s*mcp_servers\s*\.\s*(perfectdm|""perfectdm""|'perfectdm')\s*[.\]]")]
    private static partial Regex OurTable();

    [GeneratedRegex(@"^\s*mcp_servers\s*=", RegexOptions.Multiline)]
    private static partial Regex InlineServers();
}

/// <summary>
/// Claude Code rewrites its settings file all the time, so PDM changes them with Claude Code's own command
/// instead of editing the file under it.
/// </summary>
internal sealed class ClaudeCodeConnector(string home)
    : AiAppConnector("claude-code", "Claude Code", "Start a new Claude Code session.")
{
    public override bool IsInstalled =>
        Directory.Exists(Path.Combine(home, ".claude")) || FindProgram() is not null;

    public override async Task ConnectAsync(string helper, string key)
    {
        string program = FindProgram() ?? throw new AiAppConnectException(
            "PDM did not find the claude command. Use \"Another app\", which also gives you the command for Claude Code.");

        // "mcp add" refuses a name that is already there.
        await RunAsync(program, RemoveArguments).ConfigureAwait(false);
        (int code, string output) = await RunAsync(program, AddArguments(helper, key)).ConfigureAwait(false);
        if (code != 0)
        {
            throw new AiAppConnectException($"Claude Code did not accept the connection: {AiAppRules.Clean(output)}");
        }
    }

    public override async Task DisconnectAsync()
    {
        if (FindProgram() is { } program)
        {
            await RunAsync(program, RemoveArguments).ConfigureAwait(false);
        }
    }

    internal static string[] AddArguments(string helper, string key) =>
        ["mcp", "add", "--scope", "user", EntryName, "--env", $"{AgentPipe.KeyVariable}={key}", "--", helper, "mcp"];

    private static readonly string[] RemoveArguments = ["mcp", "remove", "--scope", "user", EntryName];

    /// <summary>
    /// The native claude.exe, or the one inside the VS Code extension, which shares its settings. Not the
    /// claude.cmd that npm makes: a batch file reads its arguments by other rules, which a path with special
    /// characters could break out of.
    /// </summary>
    private string? FindProgram() =>
        (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator)
        .Where(Path.IsPathFullyQualified)
        .Append(Path.Combine(home, ".local", "bin"))
        .Concat(ExtensionFolders())
        .Select(folder => Path.Combine(folder, "claude.exe"))
        .FirstOrDefault(File.Exists);

    private IEnumerable<string> ExtensionFolders()
    {
        string extensions = Path.Combine(home, ".vscode", "extensions");
        return Directory.Exists(extensions)
            ? new DirectoryInfo(extensions).EnumerateDirectories("anthropic.claude-code-*")
                .OrderByDescending(folder => folder.LastWriteTimeUtc)
                .Select(folder => Path.Combine(folder.FullName, "resources", "native-binary"))
            : [];
    }

    private static async Task<(int Code, string Output)> RunAsync(string program, string[] arguments)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(program, arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            })!;
            process.StandardInput.Close();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            Task<string> output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            Task<string> errors = process.StandardError.ReadToEndAsync(timeout.Token);
            try
            {
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                return (process.ExitCode, await errors.ConfigureAwait(false) + await output.ConfigureAwait(false));
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                throw new AiAppConnectException("Claude Code did not answer. Try again.");
            }
        }
        catch (Win32Exception ex)
        {
            throw new AiAppConnectException($"PDM could not run Claude Code: {ex.Message}", ex);
        }
    }
}

/// <summary>Lets the user, and agents that prefer a command over MCP, run perfectdm in a terminal.</summary>
internal sealed class CommandLineConnector(string helperFolder, IUserPath userPath)
    : AiAppConnector("command-line", "Command line", "Open a new terminal and run: perfectdm help")
{
    public override bool IsInstalled => true;

    public override Task ConnectAsync(string helper, string key)
    {
        WriteSettings(Path.Combine(helperFolder, AgentPipe.CommandLineKeyFile), key);
        return ChangePathAsync(() => userPath.Add(helperFolder));
    }

    public override Task DisconnectAsync()
    {
        try
        {
            File.Delete(Path.Combine(helperFolder, AgentPipe.CommandLineKeyFile));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The key no longer opens anything.
        }

        return ChangePathAsync(() => userPath.Remove(helperFolder));
    }

    private static Task ChangePathAsync(Action change)
    {
        try
        {
            change();
            return Task.CompletedTask;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            throw new AiAppConnectException($"PDM could not add the command to your Path: {ex.Message}", ex);
        }
    }
}
