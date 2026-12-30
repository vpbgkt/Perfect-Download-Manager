using System.IO.Pipes;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using PDM.AgentProtocol;

namespace PDM.App.AiApps;

/// <summary>
/// Receives requests from the perfectdm helper on a pipe that only this Windows user can open. One line of
/// JSON in, one line out, then the connection closes.
/// </summary>
internal sealed class AiAppsPipeServer : IAsyncDisposable
{
    private const int MaxConnections = 32;
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(10);

    private readonly Func<AgentRequest, CancellationToken, Task<AgentReply>> _handle;
    private readonly ILogger _logger;
    private readonly string _name;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _free = new(MaxConnections, MaxConnections);
    private readonly Task _loop;

    public AiAppsPipeServer(
        Func<AgentRequest, CancellationToken, Task<AgentReply>> handle, ILogger logger, string name = AgentPipe.Name)
    {
        _handle = handle;
        _logger = logger;
        _name = name;

        // The first pipe is made here, not in the background, so an app can connect as soon as this returns,
        // also on a busy PC. If it fails, the loop reports it and tries again.
        NamedPipeServerStream? first = null;
        try
        {
            first = CreatePipe();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        _loop = Task.Run(() => AcceptAsync(first));
    }

    private NamedPipeServerStream CreatePipe() => new(_name, PipeDirection.InOut,
        NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    private async Task AcceptAsync(NamedPipeServerStream? first)
    {
        while (true) // until stopped: the wait below then throws, which also lets go of the pipe
        {
            NamedPipeServerStream? pipe = first;
            first = null;
            try
            {
                await _free.WaitAsync(_stop.Token).ConfigureAwait(false);
                try
                {
                    pipe ??= CreatePipe();
                    await pipe.WaitForConnectionAsync(_stop.Token).ConfigureAwait(false);
                }
                catch
                {
                    _free.Release();
                    throw;
                }

                _ = AnswerAsync(pipe);
            }
            catch (OperationCanceledException)
            {
                pipe?.Dispose();
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                pipe?.Dispose();
                _logger.LogWarning(ex, "The AI apps pipe had a problem; still listening.");
                await Task.Delay(500).ConfigureAwait(false);
            }
        }
    }

    private async Task AnswerAsync(NamedPipeServerStream pipe)
    {
        await using (pipe.ConfigureAwait(false))
        {
            try
            {
                if (await ReadAsync(pipe).ConfigureAwait(false) is not { } request)
                {
                    return;
                }

                AgentReply reply = await _handle(request, _stop.Token).ConfigureAwait(false);
                byte[] line = JsonSerializer.SerializeToUtf8Bytes(reply, AgentJsonContext.Default.AgentReply);
                await pipe.WriteAsync((byte[])[.. line, (byte)'\n'], _stop.Token).ConfigureAwait(false);
                await pipe.FlushAsync(_stop.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or JsonException)
            {
                // The helper left, sent something else, or PDM is closing. There is nobody to answer.
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "A request from an AI app failed.");
            }
            finally
            {
                _free.Release();
            }
        }
    }

    private async Task<AgentRequest?> ReadAsync(NamedPipeServerStream pipe)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        timeout.CancelAfter(ReadTimeout);
        byte[] buffer = new byte[AgentPipe.MaxRequestBytes];
        int length = 0;
        while (length < buffer.Length)
        {
            int read = await pipe.ReadAsync(buffer.AsMemory(length), timeout.Token).ConfigureAwait(false);
            if (read == 0)
            {
                return null;
            }

            int end = buffer.AsSpan(length, read).IndexOf((byte)'\n');
            if (end >= 0)
            {
                return JsonSerializer.Deserialize(
                    buffer.AsSpan(0, length + end), AgentJsonContext.Default.AgentRequest);
            }

            length += read;
        }

        return null; // too long to be a request
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        await _loop.ConfigureAwait(false);
    }
}
