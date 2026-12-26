using System.Net;
using PDM.Core.Net;
using Xunit;

namespace PDM.Core.Tests;

public sealed class PublicOnlyTests
{
    [Theory]
    [InlineData("8.8.8.8", true)]
    [InlineData("100.63.255.255", true)]
    [InlineData("172.32.0.1", true)]
    [InlineData("198.18.0.7", true)] // stand-in address of VPN and proxy tools
    [InlineData("2606:4700::1111", true)]
    [InlineData("64:ff9b::808:808", true)]
    [InlineData("0.0.0.0", false)]
    [InlineData("10.0.0.1", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("127.0.0.1", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("172.16.0.1", false)]
    [InlineData("172.31.255.255", false)]
    [InlineData("192.168.1.1", false)]
    [InlineData("224.0.0.1", false)]
    [InlineData("255.255.255.255", false)]
    [InlineData("::", false)]
    [InlineData("::1", false)]
    [InlineData("::ffff:127.0.0.1", false)]
    [InlineData("::ffff:192.168.0.1", false)]
    [InlineData("64:ff9b::7f00:1", false)]
    [InlineData("2002:7f00:1::", false)]
    [InlineData("fc00::1", false)]
    [InlineData("fe80::1", false)]
    [InlineData("ff02::1", false)]
    public void Tells_the_internet_from_the_home_network(string address, bool expected) =>
        Assert.Equal(expected, PublicAddress.IsPublic(IPAddress.Parse(address)));

    [Theory]
    [InlineData("http://localhost:8080/a")]
    [InlineData("https://127.0.0.1/a")]
    [InlineData("http://2130706433/a")]   // 127.0.0.1 as one number
    [InlineData("http://0x7f.1/a")]       // and in hex
    [InlineData("http://[::1]/a")]
    [InlineData("https://router.example/a")]
    [InlineData("https://mixed.example/a")]
    public async Task Refuses_a_link_to_this_pc_or_the_home_network(string link)
    {
        var inner = new Hops();
        using HttpClient client = Client(inner);

        await Assert.ThrowsAsync<LinkNotAllowedException>(() => client.GetAsync(link));
        Assert.Empty(inner.Requests);
    }

    [Theory]
    [InlineData("https://127.0.0.1/secret")]
    [InlineData("https://router.example/reboot")]
    public async Task Refuses_a_public_link_that_redirects_to_the_home_network(string target)
    {
        var inner = new Hops
        {
            ["https://files.example/a"] = "https://cdn.example/b",
            ["https://cdn.example/b"] = target
        };
        using HttpClient client = Client(inner);

        await Assert.ThrowsAsync<LinkNotAllowedException>(() => client.GetAsync("https://files.example/a"));
        Assert.Equal(["https://files.example/a", "https://cdn.example/b"], inner.Requests);
    }

    [Fact]
    public async Task Follows_public_redirects_and_reports_the_final_address()
    {
        var inner = new Hops
        {
            ["https://files.example/a?x=1"] = "/b%2Fc", // relative, with an escape that must survive
        };
        using HttpClient client = Client(inner);
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://files.example/a?x=1");
        request.Headers.Range = new(0, 0);

        using HttpResponseMessage response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("https://files.example/b%2Fc", response.RequestMessage!.RequestUri!.AbsoluteUri);
        Assert.Equal(["bytes=0-0", "bytes=0-0"], inner.Ranges);
    }

    [Fact]
    public async Task Does_not_follow_https_to_http_and_stops_a_redirect_loop()
    {
        var inner = new Hops
        {
            ["https://files.example/a"] = "http://files.example/a",
            ["https://files.example/loop"] = "https://files.example/loop"
        };
        using HttpClient client = Client(inner);

        using HttpResponseMessage response = await client.GetAsync("https://files.example/a");
        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync("https://files.example/loop"));
    }

    [Fact]
    public async Task Plain_http_checks_the_address_it_really_connects_to()
    {
        // The name is public when checked and this PC a moment later (DNS rebinding).
        int lookups = 0;
        using var client = new HttpClient(new PublicOnlyHandler(new Hops(), plain: null, (_, _) =>
            Task.FromResult<IPAddress[]>([IPAddress.Parse(++lookups == 1 ? "93.184.216.34" : "127.0.0.1")])));

        Exception ex = await Assert.ThrowsAnyAsync<Exception>(() => client.GetAsync("http://rebind.example/"));

        Assert.True(ex is LinkNotAllowedException || ex.InnerException is LinkNotAllowedException, ex.ToString());
        Assert.Equal(2, lookups);
    }

    [Fact]
    public async Task The_real_client_refuses_this_pc()
    {
        using var provider = new HttpClientProvider();
        await Assert.ThrowsAsync<LinkNotAllowedException>(() => provider.PublicOnlyClient.GetAsync("http://localhost:1/"));
        await Assert.ThrowsAsync<LinkNotAllowedException>(() => provider.PublicOnlyClient.GetAsync("https://localhost:1/"));
    }

    private static HttpClient Client(Hops inner) => new(new PublicOnlyHandler(inner, inner, (host, _) =>
        Task.FromResult<IPAddress[]>(host switch
        {
            "localhost" => [IPAddress.IPv6Loopback, IPAddress.Loopback],
            "router.example" => [IPAddress.Parse("192.168.1.1")],
            "mixed.example" => [IPAddress.Parse("93.184.216.34"), IPAddress.Parse("10.0.0.5")],
            _ => [IPAddress.Parse("93.184.216.34")]
        })));

    /// <summary>Answers with a redirect for the links it was given and with 200 for every other one.</summary>
    private sealed class Hops : HttpMessageHandler
    {
        private readonly Dictionary<string, string> _redirects = [];

        public List<string> Requests { get; } = [];
        public List<string> Ranges { get; } = [];

        public string this[string from] { set => _redirects[from] = value; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string uri = request.RequestUri!.AbsoluteUri;
            Requests.Add(uri);
            Ranges.Add(request.Headers.Range?.ToString() ?? "");
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1]) };
            if (_redirects.TryGetValue(uri, out string? to))
            {
                response.StatusCode = HttpStatusCode.Found;
                response.Headers.Location = new Uri(to, UriKind.RelativeOrAbsolute);
            }

            return Task.FromResult(response);
        }
    }
}
