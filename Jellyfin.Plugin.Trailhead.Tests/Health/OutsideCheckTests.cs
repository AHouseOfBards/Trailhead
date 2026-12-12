using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Jellyfin.Plugin.Trailhead.Edge;
using Jellyfin.Plugin.Trailhead.Health;
using Jellyfin.Plugin.Trailhead.Tests.Acme;
using Jellyfin.Plugin.Trailhead.Tests.Edge;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Jellyfin.Plugin.Trailhead.Tests.Health;

/// <summary>A checker that counts what it is asked. It answers <see cref="Answer"/>.</summary>
internal sealed class CountingCheck : IOutsideCheck
{
    internal int Calls;

    internal OutsideResult Answer { get; set; } = new(OutsideState.PortOpen, "connected");

    /// <summary>Runs inside the check, to hold a run open.</summary>
    internal Action? During { get; set; }

    public Task<OutsideResult> CheckAsync(string host, int port, CancellationToken ct)
    {
        Interlocked.Increment(ref Calls);
        During?.Invoke();
        return Task.FromResult(Answer);
    }
}

/// <summary>
/// check-host.net's two routes on a real Kestrel, answering the shapes read from the live API on 2026-12-12. With
/// <see cref="Live"/> on, <c>/check-http</c> does what a node does: a real HTTPS GET of the URL it was given (to
/// 127.0.0.1 at that URL's port, the certificate not checked, as check-host doesn't), and reports the status code.
/// </summary>
internal sealed class FakeCheckHost : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly ConcurrentDictionary<string, string> _live = new();

    private FakeCheckHost(WebApplication app, Uri baseUrl)
    {
        _app = app;
        BaseUrl = baseUrl;
    }

    internal Uri BaseUrl { get; }

    internal ConcurrentQueue<string> Seen { get; } = new();

    internal ConcurrentQueue<string> Agents { get; } = new();

    /// <summary>The check-result bodies, one per poll; the last one repeats. Unused with <see cref="Live"/>.</summary>
    internal List<string> Results { get; } = new();

    internal string Start { get; set; } = "{\"ok\":1,\"request_id\":\"806dfb\",\"permanent_link\":\"https://check-host.net/check-report/806dfb\",\"nodes\":{}}";

    /// <summary>Each check is a real request to the URL, from two "nodes".</summary>
    internal bool Live { get; set; }

    private int _polls;

    internal static async Task<FakeCheckHost> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        FakeCheckHost? fake = null;
        app.Run(ctx => fake!.HandleAsync(ctx));
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        fake = new FakeCheckHost(app, new Uri(address.TrimEnd('/') + "/"));
        return fake;
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }

    private async Task HandleAsync(HttpContext ctx)
    {
        Seen.Enqueue(ctx.Request.Path + ctx.Request.QueryString);
        Agents.Enqueue(ctx.Request.Headers.UserAgent.ToString());
        ctx.Response.ContentType = "application/json";
        if (ctx.Request.Path.StartsWithSegments("/check-http"))
        {
            if (Live)
            {
                var id = Guid.NewGuid().ToString("N")[..12];
                _live[id] = await NodeAsync(ctx.Request.Query["host"].ToString());
                await ctx.Response.WriteAsync("{\"ok\":1,\"request_id\":\"" + id + "\",\"nodes\":{}}");
                return;
            }

            await ctx.Response.WriteAsync(Start);
            return;
        }

        if (ctx.Request.Path.StartsWithSegments("/check-result"))
        {
            var id = ctx.Request.Path.Value!.Split('/').Last();
            if (Live)
            {
                await ctx.Response.WriteAsync(_live.TryGetValue(id, out var r) ? r : "{}");
                return;
            }

            var i = Math.Min(Interlocked.Increment(ref _polls) - 1, Results.Count - 1);
            await ctx.Response.WriteAsync(i < 0 ? "{}" : Results[i]);
            return;
        }

        ctx.Response.StatusCode = 404;
    }

    // One node's entry, as check-host writes it: [[ok, seconds, message, code or null, address]].
    private static async Task<string> NodeAsync(string url)
    {
        string entry;
        try
        {
            var target = new Uri(url);
            using var handler = new SocketsHttpHandler
            {
                ConnectCallback = async (_, ct) =>
                {
                    var s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                    await s.ConnectAsync(new IPEndPoint(IPAddress.Loopback, target.Port), ct);
                    return new NetworkStream(s, ownsSocket: true);
                },
                SslOptions = { RemoteCertificateValidationCallback = (_, _, _, _) => true },
                AllowAutoRedirect = false,
            };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
            using var response = await http.GetAsync(target);
            var code = (int)response.StatusCode;
            entry = "[" + (code < 400 ? 1 : 0) + ",0.01,\"" + response.ReasonPhrase + "\",\"" + code.ToString(CultureInfo.InvariantCulture) + "\",\"203.0.113.7\"]";
        }
        catch (HttpRequestException e) when (e.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionRefused })
        {
            entry = "[0,0.01,\"Connection refused\",null,\"203.0.113.7\"]";
        }
        catch (Exception)
        {
            entry = "[0,0.01,\"Connection timed out\",null,\"203.0.113.7\"]";
        }

        return "{\"us1.node.check-host.net\":[" + entry + "],\"de1.node.check-host.net\":[" + entry + "]}";
    }
}

/// <summary>Another web server on the port: a real TLS Kestrel with a certificate of its own, like the owner's nginx.</summary>
internal sealed class OtherServer : IAsyncDisposable
{
    private readonly WebApplication _app;

    private OtherServer(WebApplication app, int port)
    {
        _app = app;
        Port = port;
    }

    internal int Port { get; }

    internal static async Task<OtherServer> StartAsync(int status)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        var cert = EdgeCerts.Make("other-site.example.net");
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0, l => l.UseHttps(cert.Leaf)));
        var app = builder.Build();
        app.Run(ctx =>
        {
            ctx.Response.StatusCode = status;
            return Task.CompletedTask;
        });
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return new OtherServer(app, new Uri(address).Port);
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}

[Collection(RegistryCollection.Name)]
public sealed class OutsideCheckTests
{
    [Fact]
    public void The_outside_check_ships_on_and_the_admin_setting_is_the_opt_out()
    {
        Assert.True(OutsideCheckSwitch.CheckHostTermsConfirmed);
        Assert.True(new Configuration.PluginConfiguration().OutsideCheckAllowed);
    }

    [Fact]
    public async Task On_by_default_the_checker_is_asked()
    {
        var inner = new CountingCheck();
        var config = new Configuration.PluginConfiguration();
        var check = new OutsideCheckSwitch(inner, () => config.OutsideCheckAllowed);

        var result = await check.CheckAsync("trailhead-test.example.com", 443, CancellationToken.None);

        Assert.Equal(OutsideState.PortOpen, result.State);
        Assert.Equal(1, inner.Calls);
    }

    [Fact]
    public async Task The_admin_opting_out_means_nothing_leaves_the_server()
    {
        var inner = new CountingCheck();
        var config = new Configuration.PluginConfiguration { OutsideCheckAllowed = false };
        var check = new OutsideCheckSwitch(inner, () => config.OutsideCheckAllowed);

        var result = await check.CheckAsync("trailhead-test.example.com", 443, CancellationToken.None);

        Assert.Equal(OutsideState.NotChecked, result.State);
        Assert.Equal(0, inner.Calls);
    }

    [Fact]
    public async Task The_owner_switch_off_still_stops_it_whatever_the_admin_chose()
    {
        var inner = new CountingCheck();
        var check = new OutsideCheckSwitch(inner, () => true, termsConfirmed: false);

        Assert.Equal(OutsideState.NotChecked, (await check.CheckAsync("trailhead-test.example.com", 443, CancellationToken.None)).State);
        Assert.Equal(0, inner.Calls);
    }

    private static readonly string Token = new('a', 32);

    private static async Task<OutsideResult> AgainstFakeAsync(FakeCheckHost fake, int port = 443, Func<string?>? token = null, ListLogger? log = null)
    {
        using var client = new CheckHostClient(new HttpClient(), log ?? new ListLogger(),baseUrl: fake.BaseUrl, pollEvery: TimeSpan.FromMilliseconds(5), pollFor: TimeSpan.FromMilliseconds(400), checkToken: token ?? (() => Token));
        return await client.CheckAsync("trailhead-test.example.com", port, CancellationToken.None);
    }

    [Fact]
    public async Task Each_check_asks_three_nodes_for_Trailheads_own_path_and_names_Trailhead_in_the_user_agent()
    {
        await using var fake = await FakeCheckHost.StartAsync();
        fake.Results.Add("{\"us1.node.check-host.net\":[[1,0.4,\"Unknown\",\"299\",\"203.0.113.7\"]]}");

        Assert.Equal(OutsideState.Working, (await AgainstFakeAsync(fake)).State);

        var start = Assert.Single(fake.Seen, s => s.StartsWith("/check-http", StringComparison.Ordinal));
        Assert.Equal("/check-http?host=" + Uri.EscapeDataString("https://trailhead-test.example.com/.trailhead/check/" + Token) + "&max_nodes=3", start);
        Assert.NotEmpty(fake.Agents);
        Assert.All(fake.Agents, a => Assert.StartsWith("Trailhead/", a, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_port_other_than_443_is_in_the_url()
    {
        await using var fake = await FakeCheckHost.StartAsync();
        fake.Results.Add("{\"a\":[[1,0.4,\"Unknown\",\"299\",\"203.0.113.7\"]]}");

        await AgainstFakeAsync(fake, 8443);

        Assert.Contains(fake.Seen, s => s.Contains(Uri.EscapeDataString("https://trailhead-test.example.com:8443/.trailhead/check/"), StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("200")]
    [InlineData("404")]
    [InlineData("301")]
    [InlineData("503")]
    public async Task Any_other_status_code_is_another_server_never_working(string code)
    {
        await using var fake = await FakeCheckHost.StartAsync();
        fake.Results.Add("{\"a\":[[0,0.3,\"Whatever\",\"" + code + "\",\"203.0.113.7\"]],\"b\":[[0,0.1,\"Connection timed out\",null,\"203.0.113.7\"]]}");

        var result = await AgainstFakeAsync(fake);

        Assert.Equal(OutsideState.OtherServer, result.State);
        Assert.Equal("http_" + code, result.Reason);
    }

    // Read live on 2026-12-12: de1 sent its status codes as numbers (302, 404), the other nodes as strings. Until 0.9.6
    // a number was read as no code at all, so Trailhead's own 299 from such a node counted as a timeout.
    [Theory]
    [InlineData(299, "Working", "trailhead")]
    [InlineData(404, "OtherServer", "http_404")]
    [InlineData(302, "OtherServer", "http_302")]
    public async Task A_status_code_sent_as_a_number_counts_the_same_as_one_sent_as_a_string(int code, string state, string reason)
    {
        await using var fake = await FakeCheckHost.StartAsync();
        fake.Results.Add("{\"de1.node.check-host.net\":[[0,0.3,\"Whatever\"," + code + ",\"203.0.113.7\"]],\"b\":[[0,10,\"Connection timed out\",null,\"203.0.113.7\"]]}");

        var result = await AgainstFakeAsync(fake);

        Assert.Equal((state, reason), (result.State.ToString(), result.Reason));
    }

    [Fact]
    public async Task An_answer_that_isnt_Trailheads_logs_what_each_node_saw_and_never_the_address()
    {
        await using var fake = await FakeCheckHost.StartAsync();
        fake.Results.Add("{\"de1.node.check-host.net\":[[0,10,\"Connection timed out\",null,\"203.0.113.7\"]],\"fr2.node.check-host.net\":[[0,0.2,\"Not Found\",\"404\",\"203.0.113.7\"]]}");
        var log = new ListLogger();

        await AgainstFakeAsync(fake, 8443, log: log);

        var line = Assert.Single(log.Entries.Select(e => e.Text), m => m.Contains("outside check", StringComparison.Ordinal));
        Assert.Contains("8443", line, StringComparison.Ordinal);
        Assert.Contains("806dfb", line, StringComparison.Ordinal);
        Assert.Contains("de1: Connection timed out", line, StringComparison.Ordinal);
        Assert.Contains("fr2: 404", line, StringComparison.Ordinal);
        Assert.DoesNotContain("203.0.113.7", log.All, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Trailheads_answer_logs_nothing()
    {
        await using var fake = await FakeCheckHost.StartAsync();
        fake.Results.Add("{\"a\":[[1,0.4,\"Unknown\",\"299\",\"203.0.113.7\"]]}");
        var log = new ListLogger();

        Assert.Equal(OutsideState.Working, (await AgainstFakeAsync(fake, log: log)).State);
        Assert.DoesNotContain(log.Entries, e => e.Text.Contains("outside check", StringComparison.Ordinal));
    }

    [Fact]
    public async Task One_node_with_Trailheads_answer_is_proof_whatever_the_others_saw()
    {
        await using var fake = await FakeCheckHost.StartAsync();
        fake.Results.Add("{\"a\":[[0,0.3,\"Connection reset by peer\",null,\"203.0.113.7\"]],\"b\":null}");
        fake.Results.Add("{\"a\":[[0,0.3,\"Connection reset by peer\",null,\"203.0.113.7\"]],\"b\":[[1,0.4,\"Unknown\",\"299\",\"203.0.113.7\"]]}");

        Assert.Equal(OutsideState.Working, (await AgainstFakeAsync(fake)).State);
    }

    [Fact]
    public async Task Every_node_failing_is_not_reachable_once_all_have_answered()
    {
        await using var fake = await FakeCheckHost.StartAsync();
        fake.Results.Add("{\"a\":[[0,10,\"Connection timed out\",null,\"203.0.113.7\"]],\"b\":null}");
        fake.Results.Add("{\"a\":[[0,10,\"Connection timed out\",null,\"203.0.113.7\"]],\"b\":[[0,0.1,\"Connection refused\",null,\"203.0.113.7\"]]}");

        var result = await AgainstFakeAsync(fake);

        Assert.Equal(OutsideState.NotReachable, result.State);
        Assert.Equal("refused", result.Reason);
    }

    [Fact]
    public async Task Nodes_that_never_finish_are_could_not_check()
    {
        await using var fake = await FakeCheckHost.StartAsync();
        fake.Results.Add("{\"a\":null,\"b\":null}");

        Assert.Equal(OutsideState.CouldNotCheck, (await AgainstFakeAsync(fake)).State);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("not json")]
    [InlineData("{\"ok\":1,\"request_id\":\"../x\"}")]
    public async Task A_start_answer_without_a_usable_request_id_is_could_not_check(string start)
    {
        await using var fake = await FakeCheckHost.StartAsync();
        fake.Start = start;

        Assert.Equal(OutsideState.CouldNotCheck, (await AgainstFakeAsync(fake)).State);
        Assert.DoesNotContain(fake.Seen, s => s.StartsWith("/check-result", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_empty_result_is_never_read_as_a_pass()
    {
        Assert.Null(CheckHostClient.Read(null));
        using var empty = System.Text.Json.JsonDocument.Parse("{}");
        Assert.Null(CheckHostClient.Read(empty));
        await using var fake = await FakeCheckHost.StartAsync();
        Assert.Equal(OutsideState.CouldNotCheck, (await AgainstFakeAsync(fake)).State);
    }

    [Fact]
    public async Task Without_a_listener_to_answer_the_token_nothing_is_asked()
    {
        await using var fake = await FakeCheckHost.StartAsync();

        var result = await AgainstFakeAsync(fake, token: () => null);

        Assert.Equal(OutsideState.CouldNotCheck, result.State);
        Assert.Empty(fake.Seen);
    }

    // The real path, end to end: the checker's real request, the real Edge (Kestrel, TLS, gate, PhoneTest) on one
    // port and another TLS server on another, and the real CheckHostClient reading what came back.
    private static async Task<OutsideResult> LiveAsync(FakeCheckHost fake, int port, Func<string?> token)
    {
        using var client = new CheckHostClient(new HttpClient(), new ListLogger(), baseUrl: fake.BaseUrl, pollEvery: TimeSpan.FromMilliseconds(5), pollFor: TimeSpan.FromSeconds(5), checkToken: token);
        return await client.CheckAsync("trailhead-test.example.com", port, CancellationToken.None);
    }

    [Fact]
    public async Task Trailheads_listener_answering_its_token_is_working()
    {
        await using var rig = await EdgeRig.StartAsync();
        var phone = new PhoneTest();
        rig.Phone = phone;
        await rig.StartEdgeAsync();
        Assert.True(rig.Service!.Gate.IsOpen);
        await using var fake = await FakeCheckHost.StartAsync();
        fake.Live = true;

        var result = await LiveAsync(fake, rig.Port, phone.CreateCheckToken);

        Assert.Equal(OutsideState.Working, result.State);
        Assert.DoesNotContain(rig.Jellyfin.All, s => s.PathAndQuery.Contains(".trailhead", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_token_Trailhead_did_not_make_is_not_working_even_on_its_own_listener()
    {
        await using var rig = await EdgeRig.StartAsync();
        var phone = new PhoneTest();
        rig.Phone = phone;
        await rig.StartEdgeAsync();
        await using var fake = await FakeCheckHost.StartAsync();
        fake.Live = true;

        var result = await LiveAsync(fake, rig.Port, () => new string('b', 32));

        Assert.NotEqual(OutsideState.Working, result.State);
    }

    [Theory]
    [InlineData(200)]
    [InlineData(404)]
    [InlineData(302)]
    public async Task Another_TLS_server_on_the_port_is_another_server(int status)
    {
        await using var other = await OtherServer.StartAsync(status);
        await using var fake = await FakeCheckHost.StartAsync();
        fake.Live = true;
        var phone = new PhoneTest();

        var result = await LiveAsync(fake, other.Port, phone.CreateCheckToken);

        Assert.Equal(OutsideState.OtherServer, result.State);
        Assert.Equal("http_" + status, result.Reason);
    }

    [Fact]
    public async Task Nothing_on_the_port_is_not_reachable()
    {
        var port = FreePorts.Take(1)[0];
        await using var fake = await FakeCheckHost.StartAsync();
        fake.Live = true;

        var result = await LiveAsync(fake, port, new PhoneTest().CreateCheckToken);

        Assert.Equal(OutsideState.NotReachable, result.State);
    }

    [Fact]
    public void A_check_token_lapses_and_is_never_a_phone_token()
    {
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.UnixEpoch);
        var phone = new PhoneTest(time);
        var token = phone.CreateCheckToken();

        Assert.True(phone.IsCheckToken(token));
        Assert.False(phone.Hit(token, IPAddress.Parse("198.51.100.4"), fromHome: false));
        time.Advance(PhoneTest.CheckLifetime);
        Assert.False(phone.IsCheckToken(token));
    }
}
