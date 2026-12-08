using System.Net;
using System.Text.Json;
using PDM.Core.Models;
using PDM.Core.Net;
using PDM.Core.Serialization;

namespace PDM.Core.Tests;

/// <summary>
/// The browser sign-in model: what is accepted from the extension, and how cookies are scoped. Scoping is
/// the security property: a site's sign-in must only ever be sent where the browser itself would send it.
/// </summary>
public sealed class BrowserSessionTests
{
    private static BrowserCookie Cookie(
        string name, string value, string domain,
        bool hostOnly = false, bool secure = false, double? expires = null, string path = "/") => new()
    {
        Name = name,
        Value = value,
        Domain = domain,
        HostOnly = hostOnly,
        Secure = secure,
        Expires = expires,
        Path = path
    };

    private static double InOneHour() => DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds();

    [Fact]
    public void DomainCookie_GoesToTheDomainAndItsSubdomains_AndNowhereElse()
    {
        CookieContainer jar = SessionCookies.CreateContainer(new[] { Cookie("SID", "1", ".example.com") });

        Assert.Equal("SID=1", jar.GetCookieHeader(new Uri("https://example.com/")));
        Assert.Equal("SID=1", jar.GetCookieHeader(new Uri("https://drive.example.com/file")));
        Assert.Equal(string.Empty, jar.GetCookieHeader(new Uri("https://example.org/")));
        Assert.Equal(string.Empty, jar.GetCookieHeader(new Uri("https://notexample.com/")));
        Assert.Equal(string.Empty, jar.GetCookieHeader(new Uri("https://bucket.s3.amazonaws.com/file")));
    }

    [Fact]
    public void HostOnlyCookie_GoesOnlyToItsHost()
    {
        CookieContainer jar = SessionCookies.CreateContainer(
            new[] { Cookie("dl", "2", "files.example.com", hostOnly: true) });

        Assert.Equal("dl=2", jar.GetCookieHeader(new Uri("https://files.example.com/x")));
        Assert.Equal(string.Empty, jar.GetCookieHeader(new Uri("https://example.com/")));
        Assert.Equal(string.Empty, jar.GetCookieHeader(new Uri("https://other.example.com/")));
    }

    [Fact]
    public void SecureCookie_IsNotSentOverPlainHttp()
    {
        CookieContainer jar = SessionCookies.CreateContainer(new[] { Cookie("S", "1", ".example.com", secure: true) });

        Assert.Equal("S=1", jar.GetCookieHeader(new Uri("https://example.com/")));
        Assert.Equal(string.Empty, jar.GetCookieHeader(new Uri("http://example.com/")));
    }

    [Fact]
    public void PathCookie_IsOnlySentUnderItsPath()
    {
        CookieContainer jar = SessionCookies.CreateContainer(
            new[] { Cookie("P", "1", ".example.com", path: "/private") });

        Assert.Equal("P=1", jar.GetCookieHeader(new Uri("https://example.com/private/file.zip")));
        Assert.Equal(string.Empty, jar.GetCookieHeader(new Uri("https://example.com/public/file.zip")));
    }

    [Fact]
    public void ExpiredAndUnrepresentableCookies_AreSkippedAndCounted()
    {
        double past = DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeSeconds();
        CookieContainer jar = SessionCookies.CreateContainer(new[]
        {
            Cookie("old", "1", ".example.com", expires: past),
            Cookie("bad", "a;b", ".example.com"),
            Cookie("", "1", ".example.com"),
            Cookie("ok", "1", ".example.com", expires: InOneHour()),
            // Browsers report "never" as a far-future date; it must not overflow.
            Cookie("forever", "1", ".example.com", expires: 1e14)
        }, out int skipped);

        Assert.Equal(3, skipped);
        string header = jar.GetCookieHeader(new Uri("https://example.com/"));
        Assert.Contains("ok=1", header);
        Assert.Contains("forever=1", header);
        Assert.DoesNotContain("old=", header);
    }

    [Fact]
    public void ManyCookiesForOneSite_AreAllKept()
    {
        // CookieContainer's default is 20 per domain; a signed-in Google account holds more than that.
        var cookies = Enumerable.Range(0, 60).Select(i => Cookie("c" + i, "v", ".example.com")).ToList();
        CookieContainer jar = SessionCookies.CreateContainer(cookies);

        Assert.Equal(60, jar.GetCookies(new Uri("https://example.com/")).Count);
    }

    [Fact]
    public void Snapshot_RoundTripsScopeAndExpiry_AndPicksUpCookiesTheServerSet()
    {
        double expires = InOneHour();
        CookieContainer jar = SessionCookies.CreateContainer(new[]
        {
            Cookie("SID", "1", ".example.com", secure: true, expires: expires),
            Cookie("dl", "2", "files.example.com", hostOnly: true)
        });
        jar.SetCookies(new Uri("https://files.example.com/x"), "rot=3; Path=/");

        List<BrowserCookie> snapshot = SessionCookies.Snapshot(jar);

        BrowserCookie sid = Assert.Single(snapshot, c => c.Name == "SID");
        Assert.Equal(".example.com", sid.Domain);
        Assert.False(sid.HostOnly);
        Assert.True(sid.Secure);
        Assert.NotNull(sid.Expires);
        Assert.InRange(sid.Expires!.Value, expires - 1, expires + 1);

        BrowserCookie dl = Assert.Single(snapshot, c => c.Name == "dl");
        Assert.True(dl.HostOnly);
        Assert.Null(dl.Expires);

        Assert.Single(snapshot, c => c.Name == "rot" && c.Value == "3");

        // A container rebuilt from the snapshot scopes cookies the same way.
        CookieContainer again = SessionCookies.CreateContainer(snapshot);
        Assert.Contains("dl=2", again.GetCookieHeader(new Uri("https://files.example.com/")));
        Assert.DoesNotContain("dl=2", again.GetCookieHeader(new Uri("https://example.com/")));
    }

    [Fact]
    public void FromCapture_KeepsWellFormedCookies_AndRejectsHeaderInjection()
    {
        BrowserSession? session = BrowserSession.FromCapture(new[]
        {
            Cookie("good", "1", ".example.com"),
            Cookie("crlf", "1\r\nX-Evil: 1", ".example.com"),
            Cookie("nodomain", "1", ""),
            Cookie(" ", "1", ".example.com")
        }, "Mozilla/5.0 (Windows NT 10.0)");

        Assert.NotNull(session);
        Assert.Equal("good", Assert.Single(session!.Cookies).Name);
        Assert.Equal("Mozilla/5.0 (Windows NT 10.0)", session.UserAgent);
        Assert.False(session.SendUserAgent);
    }

    [Fact]
    public void FromCapture_DropsAnUnsafeUserAgent_AndReturnsNullWithoutCookies()
    {
        BrowserSession? session = BrowserSession.FromCapture(
            new[] { Cookie("good", "1", ".example.com") }, "Mozilla\r\nX-Evil: 1");
        Assert.Null(session!.UserAgent);

        Assert.Null(BrowserSession.FromCapture(null, "Mozilla/5.0"));
        Assert.Null(BrowserSession.FromCapture(Array.Empty<BrowserCookie>(), "Mozilla/5.0"));
    }

    [Fact]
    public void FromCapture_CapsTheNumberOfCookies()
    {
        var many = Enumerable.Range(0, BrowserSession.MaxCookies + 50)
            .Select(i => Cookie("c" + i, "v", ".example.com"));

        Assert.Equal(BrowserSession.MaxCookies, BrowserSession.FromCapture(many, null)!.Cookies.Count);
    }

    [Fact]
    public void ExtensionPayload_DeserializesIntoASession()
    {
        // Exactly what background.js posts through the native host and pipe.
        const string json = """
            {"url":"https://drive.example.com/uc?id=1","referrer":"https://drive.example.com/","filename":"a.zip",
             "cookies":[{"name":"SID","value":"abc","domain":".example.com","path":"/","secure":true,
                         "httpOnly":true,"hostOnly":false,"expires":2000000000},
                        {"name":"dl","value":"x","domain":"drive.example.com","path":"/","secure":true,
                         "httpOnly":false,"hostOnly":true,"expires":null}],
             "userAgent":"Mozilla/5.0 Test"}
            """;

        DownloadRequest request = JsonSerializer.Deserialize(json, PdmCoreJsonContext.Default.DownloadRequest)!;
        BrowserSession session = request.ToBrowserSession()!;

        Assert.Equal(2, session.Cookies.Count);
        Assert.Equal("Mozilla/5.0 Test", session.UserAgent);
        BrowserCookie sid = session.Cookies[0];
        Assert.Equal(".example.com", sid.Domain);
        Assert.True(sid.HttpOnly);
        Assert.Equal(2000000000, sid.Expires);
    }

    [Fact]
    public void OlderExtensionPayload_WithoutCookies_HasNoSession()
    {
        const string json = """{"url":"https://example.com/a.zip","referrer":"","filename":"a.zip"}""";
        DownloadRequest request = JsonSerializer.Deserialize(json, PdmCoreJsonContext.Default.DownloadRequest)!;

        Assert.Null(request.ToBrowserSession());
    }

    [Fact]
    public void Session_RoundTripsThroughJson_ForTheEncryptedStore()
    {
        var session = new BrowserSession
        {
            Cookies = { Cookie("SID", "1", ".example.com", secure: true, expires: 2000000000) },
            UserAgent = "Mozilla/5.0",
            SendUserAgent = true
        };

        byte[] data = JsonSerializer.SerializeToUtf8Bytes(session, PdmCoreJsonContext.Default.BrowserSession);
        BrowserSession back = JsonSerializer.Deserialize(data, PdmCoreJsonContext.Default.BrowserSession)!;

        Assert.True(back.SendUserAgent);
        Assert.Equal("Mozilla/5.0", back.UserAgent);
        Assert.Equal("SID", Assert.Single(back.Cookies).Name);
        Assert.Equal(session.CapturedUtc, back.CapturedUtc);
    }
}
