using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PDM.AgentProtocol;

/// <summary>Names and limits both sides rely on.</summary>
public static class AgentPipe
{
    /// <summary>The per-user pipe PDM listens on while AI apps are switched on.</summary>
    public const string Name = "PDM.AiApps";

    /// <summary>Raised when a change would confuse the other side. PDM answers an unknown one with an error.</summary>
    public const int Version = 1;

    /// <summary>Longest request PDM reads.</summary>
    public const int MaxRequestBytes = 32 * 1024;

    /// <summary>Longest PDM holds a request open. AI apps give up on a tool after about a minute.</summary>
    public const int MaxWaitSeconds = 45;

    /// <summary>Environment variable that carries the key PDM gave the AI app.</summary>
    public const string KeyVariable = "PERFECTDM_KEY";

    /// <summary>
    /// File next to the helper that says where PDM is, so the helper can start it. Written by PDM.
    /// </summary>
    public const string AppPathFile = "pdm-path.txt";

    /// <summary>File next to the helper with the key for use from a command line.</summary>
    public const string CommandLineKeyFile = "command-line.key";
}

/// <summary>What the helper can ask for.</summary>
public static class AgentAction
{
    public const string Check = "check";
    public const string Add = "add";
    public const string List = "list";
    public const string Get = "get";
    public const string Pause = "pause";
    public const string Resume = "resume";
    public const string Cancel = "cancel";
}

/// <summary>One request, sent as one line of JSON. Each connection carries one request.</summary>
public sealed class AgentRequest
{
    public int Version { get; set; } = AgentPipe.Version;

    /// <summary>The key PDM gave this AI app. PDM knows the app by it and trusts no name it is told.</summary>
    public string? Key { get; set; }

    /// <summary>One of <see cref="AgentAction"/>.</summary>
    public string? Action { get; set; }

    public string? Link { get; set; }
    public string? FileName { get; set; }
    public string? Folder { get; set; }
    public string? Sha256 { get; set; }
    public string? Id { get; set; }

    /// <summary>How long PDM may hold the answer back while nothing changes.</summary>
    public int WaitSeconds { get; set; }
}

/// <summary>Why a request was refused. Stable words an AI or a script can act on.</summary>
public static class AgentError
{
    public const string PdmNotRunning = "pdm_not_running";
    public const string NotConnected = "not_connected";
    public const string Outdated = "outdated";
    public const string BadRequest = "bad_request";
    public const string LinkNotAllowed = "link_not_allowed";
    public const string FolderNotAllowed = "folder_not_allowed";
    public const string WebPage = "web_page";
    public const string LinkFailed = "link_failed";
    public const string NotFound = "not_found";
    public const string TooMany = "too_many_requests";
    public const string NotPossible = "not_possible";
}

/// <summary>PDM's answer, one line of JSON.</summary>
public sealed class AgentReply
{
    /// <summary>One of <see cref="AgentError"/>, or null when the request was carried out.</summary>
    public string? Error { get; set; }

    /// <summary>A sentence to go with <see cref="Error"/>, safe to show to an AI.</summary>
    public string? Message { get; set; }

    public AgentLink? Link { get; set; }
    public AgentDownload? Download { get; set; }
    public List<AgentDownload>? Downloads { get; set; }

    public static AgentReply Failed(string error, string message) => new() { Error = error, Message = message };
}

/// <summary>What a link leads to.</summary>
public sealed class AgentLink
{
    public required string FileName { get; set; }
    public required string Site { get; set; }
    public long? SizeBytes { get; set; }
    public string? ContentType { get; set; }

    /// <summary>True for programs and scripts, which PDM always asks the user about.</summary>
    public bool IsProgram { get; set; }
}

/// <summary>The states of a download as an AI app sees them.</summary>
public static class AgentStatus
{
    public const string WaitingForUser = "waiting_for_user";
    public const string Declined = "declined";
    public const string Queued = "queued";
    public const string Downloading = "downloading";
    public const string Checking = "checking";
    public const string Paused = "paused";
    public const string Completed = "completed";
    public const string Failed = "failed";
    public const string Canceled = "canceled";

    /// <summary>True when nothing more happens unless somebody asks for it.</summary>
    public static bool IsFinal(string status) => status is Declined or Completed or Failed or Canceled;
}

/// <summary>
/// A download this AI app asked for. Holds no full link, and a folder only when the app named it or the
/// user lets the app use it.
/// </summary>
public sealed class AgentDownload
{
    public required string Id { get; set; }
    public required string FileName { get; set; }
    public required string Site { get; set; }

    /// <summary>One of <see cref="AgentStatus"/>.</summary>
    public required string Status { get; set; }

    /// <summary>A sentence about the status, when there is something to add.</summary>
    public string? Message { get; set; }

    public long? SizeBytes { get; set; }
    public long DownloadedBytes { get; set; }
    public double? Percent { get; set; }
    public long? BytesPerSecond { get; set; }

    /// <summary>"matches", "does_not_match", or null when no checksum was given or the file is not finished.</summary>
    public string? Checksum { get; set; }

    /// <summary>The finished file, when this app may know the folder.</summary>
    public string? SavedTo { get; set; }
}

/// <summary>Compile-time JSON metadata, required for NativeAOT.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(AgentRequest))]
[JsonSerializable(typeof(AgentReply))]
[JsonSerializable(typeof(AgentLink))]
[JsonSerializable(typeof(AgentDownload))]
[JsonSerializable(typeof(List<AgentDownload>))]
public sealed partial class AgentJsonContext : JsonSerializerContext;

/// <summary>Writes a reply for an AI or a person to read.</summary>
public static class ReadableJson
{
    // Letters stay as they are instead of becoming \u codes, so a Hindi file name can be read. Not for
    // putting into a web page, which nothing here does.
    private static readonly AgentJsonContext Context = new(new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    });

    public static string Write(AgentReply reply) => JsonSerializer.Serialize(reply, Context.AgentReply);
}
