using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using PDM.AgentProtocol;

namespace PDM.Agent;

/// <summary>Passes one request to PDM and returns its answer, starting PDM first when it is not running.</summary>
internal sealed class PdmClient(
    string? key, string pipeName = AgentPipe.Name, string? helperFolder = null, TimeSpan? connectTimeout = null)
{
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(30);
    private readonly TimeSpan _connectTimeout = connectTimeout ?? TimeSpan.FromMilliseconds(500);
    private readonly string _helperFolder = helperFolder ?? AppContext.BaseDirectory;

    public async Task<AgentReply> SendAsync(AgentRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return AgentReply.Failed(AgentError.NotConnected,
                "This app is not connected to PDM. In PDM, open AI apps and choose Connect.");
        }

        request.Key = key;
        try
        {
            await using NamedPipeClientStream? pipe = await ConnectAsync(cancellationToken).ConfigureAwait(false);
            if (pipe is null)
            {
                return AgentReply.Failed(AgentError.PdmNotRunning,
                    "Perfect Download Manager is not running, or AI apps are switched off in it. " +
                    "Ask the user to open PDM and check AI apps.");
            }

            byte[] line = JsonSerializer.SerializeToUtf8Bytes(request, AgentJsonContext.Default.AgentRequest);
            await pipe.WriteAsync(line, cancellationToken).ConfigureAwait(false);
            await pipe.WriteAsync("\n"u8.ToArray(), cancellationToken).ConfigureAwait(false);

            using var reader = new StreamReader(pipe, Encoding.UTF8);
            string? answer = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (answer is not null &&
                JsonSerializer.Deserialize(answer, AgentJsonContext.Default.AgentReply) is { } reply)
            {
                return reply;
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            // PDM closed while answering. Reported below, like an answer that never came.
        }

        return AgentReply.Failed(AgentError.PdmNotRunning, "PDM closed before it answered. Try again.");
    }

    private async Task<NamedPipeClientStream?> ConnectAsync(CancellationToken cancellationToken)
    {
        if (await TryConnectAsync(cancellationToken).ConfigureAwait(false) is { } running)
        {
            return running;
        }

        if (!TryStartPdm())
        {
            return null;
        }

        long started = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(started) < StartTimeout)
        {
            if (await TryConnectAsync(cancellationToken).ConfigureAwait(false) is { } pipe)
            {
                return pipe;
            }

            await Task.Delay(300, cancellationToken).ConfigureAwait(false);
        }

        return null;
    }

    private async Task<NamedPipeClientStream?> TryConnectAsync(CancellationToken cancellationToken)
    {
        // CurrentUserOnly also refuses a pipe that another user created under this name to collect keys.
        var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            await pipe.ConnectAsync(_connectTimeout, cancellationToken).ConfigureAwait(false);
            return pipe;
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            return null;
        }
    }

    /// <summary>Starts PDM in the notification area, as the browser extension's helper does.</summary>
    private bool TryStartPdm()
    {
        try
        {
            string path = File.ReadAllText(Path.Combine(_helperFolder, AgentPipe.AppPathFile)).Trim();
            if (!Path.IsPathFullyQualified(path) || !File.Exists(path))
            {
                return false;
            }

            // Through the shell, so PDM does not inherit this program's output: that carries MCP messages.
            Process.Start(new ProcessStartInfo(path, "--background") { UseShellExecute = true })?.Dispose();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            return false;
        }
    }
}
