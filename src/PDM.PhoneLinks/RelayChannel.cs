using System.Buffers;
using System.Net;
using System.Net.WebSockets;
using System.Text;

namespace PDM.PhoneLinks;

/// <summary>One live connection to the relay. A seam, so the tests can stand in for the relay.</summary>
internal interface IRelayChannel : IAsyncDisposable
{
    Task ConnectAsync(string box, string token, CancellationToken cancellationToken);

    Task SendAsync(string message, CancellationToken cancellationToken);

    /// <summary>The next message, or null when the relay closed the connection.</summary>
    Task<string?> ReceiveAsync(CancellationToken cancellationToken);
}

/// <summary>The real connection: a WebSocket to the relay in <c>relay/src/index.js</c>.</summary>
internal sealed class RelayChannel : IRelayChannel
{
    // The relay never sends more: 100 waiting links of at most 16 KB each.
    private const int MaxMessageBytes = 2 * 1024 * 1024;

    private readonly Uri _site;
    private readonly ClientWebSocket _socket = new();
    private readonly SemaphoreSlim _sending = new(1, 1);

    public RelayChannel(Uri site, IWebProxy? proxy)
    {
        _site = site;
        if (proxy is not null)
        {
            _socket.Options.Proxy = proxy;
        }

        // Keeps routers from dropping a quiet connection, and notices within a minute when the PC
        // changed networks or woke from sleep.
        _socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(40);
        _socket.Options.KeepAliveTimeout = TimeSpan.FromSeconds(20);
    }

    public Task ConnectAsync(string box, string token, CancellationToken cancellationToken)
    {
        _socket.Options.SetRequestHeader("Authorization", "Bearer " + token);
        var address = new UriBuilder(new Uri(_site, $"/relay/v1/{box}/pc"))
        {
            Scheme = _site.Scheme == Uri.UriSchemeHttp ? Uri.UriSchemeWs : Uri.UriSchemeWss
        };
        return _socket.ConnectAsync(address.Uri, cancellationToken);
    }

    public async Task SendAsync(string message, CancellationToken cancellationToken)
    {
        await _sending.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _socket.SendAsync(Encoding.UTF8.GetBytes(message), WebSocketMessageType.Text, true, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _sending.Release();
        }
    }

    public async Task<string?> ReceiveAsync(CancellationToken cancellationToken)
    {
        var buffer = new ArrayBufferWriter<byte>(4096);
        while (true)
        {
            ValueWebSocketReceiveResult part = await _socket.ReceiveAsync(buffer.GetMemory(4096), cancellationToken)
                .ConfigureAwait(false);
            if (part.MessageType == WebSocketMessageType.Close)
            {
                return null;
            }

            buffer.Advance(part.Count);
            if (buffer.WrittenCount > MaxMessageBytes)
            {
                throw new WebSocketException("The relay sent a message that is too large.");
            }

            if (part.EndOfMessage)
            {
                return Encoding.UTF8.GetString(buffer.WrittenSpan);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_socket.State == WebSocketState.Open)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try
            {
                await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, timeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException)
            {
                // Already gone.
            }
        }

        _socket.Dispose();
        _sending.Dispose();
    }
}
