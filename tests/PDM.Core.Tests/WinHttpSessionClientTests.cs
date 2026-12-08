using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using PDM.Core.Models;
using PDM.Core.Net;

namespace PDM.Core.Tests;

/// <summary>
/// The shipping HTTP stack (WinHTTP) with a download's cookie jar, against a real loopback server. The
/// in-process tests cannot cover this: it is the handler, not PDM's code, that applies the jar, and the
/// property that matters is that it re-scopes cookies on every redirect hop, so a site's sign-in never
/// follows a redirect to another host (a CDN, S3, anyone). Windows only; a no-op elsewhere.
/// </summary>
public sealed class WinHttpSessionClientTests
{
    [Fact]
    public async Task SessionClient_SendsASitesCookieOnlyToThatSite_AcrossARedirect()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var server = new LoopbackServer();
        int port = server.Port;
        server.Respond = path => path == "/start"
            ? $"HTTP/1.1 302 Found\r\nLocation: http://127.0.0.1:{port}/file\r\n" +
              "Set-Cookie: hop=1; Path=/\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"
            : "HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nContent-Length: 4\r\n" +
              "Connection: close\r\n\r\nDATA";

        CookieContainer jar = SessionCookies.CreateContainer(new[]
        {
            new BrowserCookie { Name = "sid", Value = "secret", Domain = "localhost", HostOnly = true, Path = "/" }
        });

        using var provider = new HttpClientProvider();
        using HttpClient client = provider.CreateClient(jar, userAgent: null);
        using HttpResponseMessage response = await client.GetAsync($"http://localhost:{port}/start");

        Assert.Equal("DATA", await response.Content.ReadAsStringAsync());
        LoopbackRequest[] requests = server.Requests.ToArray();
        Assert.Equal(2, requests.Length);

        Assert.Equal("/start", requests[0].Path);
        Assert.Contains("sid=secret", requests[0].Cookie);

        // Same server, different host name: the redirect must not carry localhost's cookies.
        Assert.Equal("/file", requests[1].Path);
        Assert.Null(requests[1].Cookie);

        // The cookie the first host set is kept, for that host only.
        Assert.Contains("hop=1", jar.GetCookieHeader(new Uri($"http://localhost:{port}/")));
        Assert.DoesNotContain("hop=1", jar.GetCookieHeader(new Uri($"http://127.0.0.1:{port}/")));
    }

    [Fact]
    public async Task SessionClient_KeepsPdmsUserAgent_UnlessTheBrowsersIsAskedFor()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var server = new LoopbackServer
        {
            Respond = _ => "HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok"
        };
        var jar = new CookieContainer();
        using var provider = new HttpClientProvider();

        using (HttpClient own = provider.CreateClient(jar, userAgent: null))
        {
            (await own.GetAsync($"http://127.0.0.1:{server.Port}/a")).Dispose();
        }

        const string browser = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/140.0.0.0 Safari/537.36";
        using (HttpClient asBrowser = provider.CreateClient(jar, browser))
        {
            (await asBrowser.GetAsync($"http://127.0.0.1:{server.Port}/b")).Dispose();
        }

        LoopbackRequest[] requests = server.Requests.ToArray();
        Assert.Equal(HttpClientProvider.DefaultUserAgent, requests[0].UserAgent);
        Assert.Equal(browser, requests[1].UserAgent);
    }

    private sealed record LoopbackRequest(string Path, string? Cookie, string? UserAgent);

    /// <summary>A minimal HTTP/1.1 server on 127.0.0.1: one request per connection, canned responses.</summary>
    private sealed class LoopbackServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _cts = new();

        public LoopbackServer()
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = Task.Run(AcceptLoopAsync);
        }

        public int Port { get; }

        public Func<string, string> Respond { get; set; } = _ => "HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\n\r\n";

        public ConcurrentQueue<LoopbackRequest> Requests { get; } = new();

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_cts.Token);
                }
                catch (Exception)
                {
                    return;
                }

                _ = Task.Run(() => HandleAsync(client));
            }
        }

        private async Task HandleAsync(TcpClient client)
        {
            using (client)
            {
                NetworkStream stream = client.GetStream();
                var buffer = new byte[8192];
                var received = new StringBuilder();
                while (!received.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
                {
                    int n = await stream.ReadAsync(buffer);
                    if (n == 0)
                    {
                        return;
                    }

                    received.Append(Encoding.ASCII.GetString(buffer, 0, n));
                }

                string[] lines = received.ToString().Split("\r\n");
                string path = lines[0].Split(' ')[1];
                string? Header(string name) => lines
                    .Skip(1)
                    .Where(l => l.StartsWith(name + ":", StringComparison.OrdinalIgnoreCase))
                    .Select(l => l[(name.Length + 1)..].Trim())
                    .FirstOrDefault();

                Requests.Enqueue(new LoopbackRequest(path, Header("Cookie"), Header("User-Agent")));

                byte[] response = Encoding.ASCII.GetBytes(Respond(path));
                await stream.WriteAsync(response);
                await stream.FlushAsync();
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            _listener.Stop();
            _cts.Dispose();
        }
    }
}
