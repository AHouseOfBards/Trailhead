using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Jellyfin.Plugin.Trailhead.Router.Guide;
using Xunit;

namespace Jellyfin.Plugin.Trailhead.Tests.Router.Guide;

/// <summary>The banner read against real sockets: a raw HTTP (and TLS) server on loopback, not a mocked handler.</summary>
public class RouterBannerTests
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(3);

    [Fact]
    public async Task The_title_and_Server_header_name_the_router()
    {
        await using var s = RawServer.Start(_ => Response("200 OK", "Server: lighttpd\r\n", "<html><head><title>\n  FRITZ!Box\t7590 </title></head></html>"));
        using var http = RouterBanner.CreateClient();
        var r = await RouterBanner.ReadAsync(http, new[] { s.Url("http") }, Budget, CancellationToken.None);
        Assert.NotNull(r);
        Assert.Equal("lighttpd FRITZ!Box 7590", r!.Banner);
        Assert.Equal(s.Url("http").ToString(), r.AdminUrl);
        Assert.Equal("fritzbox", RouterCatalog.Embedded().Match(new RouterIdentity(null, null, r.Banner, null)).Key);
    }

    [Fact]
    public async Task A_401_realm_names_the_router_too()
    {
        await using var s = RawServer.Start(_ => Response("401 Unauthorized", "WWW-Authenticate: Basic realm=\"NETGEAR R7000\"\r\n", ""));
        using var http = RouterBanner.CreateClient();
        var r = await RouterBanner.ReadAsync(http, new[] { s.Url("http") }, Budget, CancellationToken.None);
        Assert.Contains("NETGEAR R7000", r?.Banner, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_self_signed_https_admin_page_is_read_and_its_address_kept()
    {
        // Verizon answers on https 450 with a self-signed certificate. The guide's step one must carry that address.
        using var cert = SelfSigned();
        await using var s = RawServer.Start(_ => Response("200 OK", "", "<title>Verizon Router</title>"), cert);
        using var http = RouterBanner.CreateClient();
        var r = await RouterBanner.ReadAsync(http, new[] { s.Url("https") }, Budget, CancellationToken.None);
        Assert.NotNull(r);
        Assert.Equal("Verizon Router", r!.Banner);
        Assert.StartsWith("https://127.0.0.1:", r.AdminUrl, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_address_that_names_the_router_wins_over_an_earlier_one_that_does_not()
    {
        await using var quiet = RawServer.Start(_ => Response("200 OK", "", "<p>hello</p>"));
        await using var named = RawServer.Start(_ => Response("200 OK", "", "<title>ASUS RT-AX88U</title>"));
        using var http = RouterBanner.CreateClient();
        var r = await RouterBanner.ReadAsync(http, new[] { quiet.Url("http"), named.Url("http") }, Budget, CancellationToken.None);
        Assert.Equal("ASUS RT-AX88U", r?.Banner);
        Assert.Equal(named.Url("http").ToString(), r?.AdminUrl);
    }

    [Fact]
    public async Task An_answer_with_no_name_still_gives_the_admin_address()
    {
        await using var quiet = RawServer.Start(_ => Response("200 OK", "", "<p>hello</p>"));
        using var http = RouterBanner.CreateClient();
        var r = await RouterBanner.ReadAsync(http, new[] { ClosedPort(), quiet.Url("http") }, Budget, CancellationToken.None);
        Assert.NotNull(r);
        Assert.Null(r!.Banner);
        Assert.Equal(quiet.Url("http").ToString(), r.AdminUrl);
    }

    [Fact]
    public async Task Nothing_listening_gives_null_not_an_error()
    {
        using var http = RouterBanner.CreateClient();
        Assert.Null(await RouterBanner.ReadAsync(http, new[] { ClosedPort() }, Budget, CancellationToken.None));
        Assert.Null(await RouterBanner.ReadAsync(http, Array.Empty<Uri>(), Budget, CancellationToken.None));
    }

    [Fact]
    public async Task A_router_that_never_answers_costs_the_budget_and_no_more()
    {
        await using var silent = RawServer.Start(_ => null);
        using var http = RouterBanner.CreateClient();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var r = await RouterBanner.ReadAsync(http, new[] { silent.Url("http") }, TimeSpan.FromMilliseconds(500), CancellationToken.None);
        Assert.Null(r);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), $"took {watch.Elapsed}");
    }

    [Fact]
    public async Task A_redirect_on_the_same_device_is_followed_and_one_to_another_host_is_not()
    {
        await using var target = RawServer.Start(_ => Response("200 OK", "", "<title>Linksys Smart Wi-Fi</title>"));
        // Same host (127.0.0.1), another port: followed, and the admin address is where the page really is.
        await using var same = RawServer.Start(_ => Response("302 Found", $"Location: {target.Url("http")}login.html\r\n", ""));
        using var http = RouterBanner.CreateClient();
        var r = await RouterBanner.ReadAsync(http, new[] { same.Url("http") }, Budget, CancellationToken.None);
        Assert.Equal("Linksys Smart Wi-Fi", r?.Banner);
        Assert.Equal(target.Url("http").ToString(), r?.AdminUrl);

        // Another host (127.0.0.2, a real listener that would answer): not followed, so nothing leaves the LAN.
        var otherHits = 0;
        await using var other = RawServer.Start(
            _ =>
            {
                Interlocked.Increment(ref otherHits);
                return Response("200 OK", "", "<title>Somewhere else</title>");
            },
            address: IPAddress.Parse("127.0.0.2"));
        await using var elsewhere = RawServer.Start(_ => Response("302 Found", $"Location: {other.Url("http")}\r\n", ""));
        var r2 = await RouterBanner.ReadAsync(http, new[] { elsewhere.Url("http") }, Budget, CancellationToken.None);
        Assert.Null(r2?.Banner);
        Assert.Equal(elsewhere.Url("http").ToString(), r2?.AdminUrl);
        Assert.Equal(0, Volatile.Read(ref otherHits));
    }

    [Fact]
    public async Task Only_the_first_128_KiB_of_a_body_is_read()
    {
        var huge = new string('x', 128 * 1024) + "<title>Too late</title>";
        await using var s = RawServer.Start(_ => Response("200 OK", "", huge));
        using var http = RouterBanner.CreateClient();
        var r = await RouterBanner.ReadAsync(http, new[] { s.Url("http") }, Budget, CancellationToken.None);
        Assert.NotNull(r);
        Assert.Null(r!.Banner);
    }

    [Fact]
    public void A_banner_is_cleaned_before_it_is_logged_or_shown()
    {
        Assert.Equal("FRITZ!Box 7590", RouterBanner.Clean("  FRITZ!Box\u0007\r\n 7590​ "));
        Assert.Equal(RouterBanner.MaxBanner, RouterBanner.Clean(new string('é', 500)).Length);
        Assert.Equal(string.Empty, RouterBanner.Clean(" \t\r\n"));
    }

    [Fact]
    public void The_candidates_are_the_gateway_only_on_the_known_admin_ports()
    {
        var urls = RouterBanner.Candidates(IPAddress.Parse("192.168.1.1"));
        Assert.Equal(RouterBanner.AdminPorts.Count, urls.Count);
        Assert.All(urls, u => Assert.Equal("192.168.1.1", u.Host));
        Assert.Contains(new Uri("https://192.168.1.1:450/"), urls);
        Assert.Contains(new Uri("http://192.168.1.1/"), urls);
    }

    private static byte[]? Response(string status, string headers, string body)
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        var head = $"HTTP/1.1 {status}\r\n{headers}Content-Type: text/html\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n";
        return Encoding.ASCII.GetBytes(head).Concat(bytes).ToArray();
    }

    private static Uri ClosedPort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return new Uri($"http://127.0.0.1:{port}/");
    }

    private static X509Certificate2 SelfSigned()
    {
        using var key = RSA.Create(2048);
        var req = new CertificateRequest("CN=router.local", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pfx), null);
    }

    /// <summary>Answers every connection with the bytes <c>respond</c> gives, or holds it open and silent on null.</summary>
    private sealed class RawServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _stop = new();
        private readonly Func<string, byte[]?> _respond;
        private readonly X509Certificate2? _cert;
        private readonly Task _loop;

        private RawServer(Func<string, byte[]?> respond, X509Certificate2? cert, IPAddress? address)
        {
            _respond = respond;
            _cert = cert;
            _listener = new TcpListener(address ?? IPAddress.Loopback, 0);
            _listener.Start();
            _loop = Task.Run(LoopAsync);
        }

        internal int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        internal static RawServer Start(Func<string, byte[]?> respond, X509Certificate2? cert = null, IPAddress? address = null) => new(respond, cert, address);

        internal Uri Url(string scheme) => new($"{scheme}://{((IPEndPoint)_listener.LocalEndpoint).Address}:{Port}/");

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _listener.Stop();
            try
            {
                await _loop.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Stopping.
            }

            _stop.Dispose();
        }

        private async Task LoopAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    return;
                }

                _ = Task.Run(() => ServeAsync(client));
            }
        }

        private async Task ServeAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    Stream stream = client.GetStream();
                    if (_cert is not null)
                    {
                        var ssl = new SslStream(stream);
                        await ssl.AuthenticateAsServerAsync(_cert).ConfigureAwait(false);
                        stream = ssl;
                    }

                    var request = await ReadHeadAsync(stream).ConfigureAwait(false);
                    var answer = _respond(request);
                    if (answer is null)
                    {
                        await Task.Delay(Timeout.Infinite, _stop.Token).ConfigureAwait(false);
                        return;
                    }

                    await stream.WriteAsync(answer, _stop.Token).ConfigureAwait(false);
                    await stream.FlushAsync(_stop.Token).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // The client went away; that's its business.
                }
            }
        }

        private async Task<string> ReadHeadAsync(Stream stream)
        {
            var buffer = new byte[8192];
            var read = 0;
            while (read < buffer.Length)
            {
                var n = await stream.ReadAsync(buffer.AsMemory(read), _stop.Token).ConfigureAwait(false);
                if (n == 0)
                {
                    break;
                }

                read += n;
                if (Encoding.ASCII.GetString(buffer, 0, read).Contains("\r\n\r\n", StringComparison.Ordinal))
                {
                    break;
                }
            }

            return Encoding.ASCII.GetString(buffer, 0, read);
        }
    }
}
