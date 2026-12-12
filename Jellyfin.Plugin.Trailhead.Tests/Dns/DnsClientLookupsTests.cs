using System.Net;
using Jellyfin.Plugin.Trailhead.Dns;
using Jellyfin.Plugin.Trailhead.Tests.Acme;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Jellyfin.Plugin.Trailhead.Tests.Dns;

/// <summary>
/// The waiter on the real DnsClient code, against a DNS server of our own on a UDP socket and a TCP listener, and the
/// real DNS-over-HTTPS client against a fake Cloudflare and Google on Kestrel.
/// </summary>
public sealed class DnsClientLookupsTests : IAsyncLifetime
{
    private const string Host = "_acme-challenge.home.example.org";
    private const string Value = "the-value";

    // Small steps: each question's own limit runs on the fake clock, so big steps would time out real answers.
    private static readonly TimeSpan Step = TimeSpan.FromMilliseconds(250);

    private readonly FakeDnsServer _dns = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 14, 12, 0, 0, TimeSpan.Zero));
    private readonly ListLogger _log = new();
    private FakeDoh _doh = null!;

    public async Task InitializeAsync() => _doh = await FakeDoh.StartAsync();

    public async Task DisposeAsync()
    {
        _dns.Dispose();
        await _doh.DisposeAsync();
    }

    private AuthoritativeDnsWaiter Waiter(IReadOnlyList<IPEndPoint>? fixedServers = null, bool discover = false)
        => AuthoritativeDnsWaiter.Create(
            _log,
            _time,
            new DnsWaitOptions
            {
                QueryTimeout = TimeSpan.FromSeconds(2),
                PublicQueryTimeout = TimeSpan.FromMinutes(5),
                Timeout = TimeSpan.FromSeconds(30),
                NameServerPort = _dns.Endpoint.Port,
                DiscoveryServers = discover ? new[] { _dns.Endpoint } : null,
                PublicResolvers = _doh.Resolvers,
            },
            fixedServers);

    private Task WaitAsync() => Clock.PumpAsync(Waiter(new[] { _dns.Endpoint }).WaitAsync(Host, Value, CancellationToken.None), _time, Step);

    [Fact]
    public async Task It_asks_the_server_itself_with_recursion_off_and_sees_the_value()
    {
        _dns.Txt[Host] = new[] { "unrelated", Value };

        await Clock.WithinAsync(Waiter(new[] { _dns.Endpoint }).WaitAsync(Host, Value, CancellationToken.None), 15);

        Assert.Contains(_dns.Queries, q => q is { Type: 16, Name: Host });
        Assert.All(_dns.Queries.Where(q => q.Type == 16), q => Assert.False(q.RecursionDesired));
        Assert.Empty(_doh.Seen);
    }

    [Fact]
    public async Task It_finds_the_nameservers_then_asks_each_of_them_and_never_with_recursion()
    {
        _dns.Ns["home.example.org"] = new[] { "ns1.test.example" };
        _dns.A["ns1.test.example"] = IPAddress.Loopback;
        _dns.Txt[Host] = new[] { Value };

        // Discovery and the TXT question both land on the fake, which is the zone's one nameserver here.
        await Clock.WithinAsync(Waiter(discover: true).WaitAsync(Host, Value, CancellationToken.None), 15);

        Assert.Contains(_dns.Queries, q => q is { Type: 2, Name: "home.example.org" });
        Assert.Contains(_dns.Queries, q => q is { Type: 1, Name: "ns1.test.example" });
        Assert.All(_dns.Queries.Where(q => q.Type == 16), q => Assert.False(q.RecursionDesired));
    }

    [Fact]
    public async Task A_network_that_fails_questions_with_recursion_off_over_UDP_is_asked_over_TCP()
    {
        // The owner's router: SERVFAIL for every UDP question with recursion off, while TCP gets through.
        _dns.Txt[Host] = new[] { Value };
        _dns.UdpNoRecursion = FakeReply.ServFail;

        await Clock.WithinAsync(Waiter(new[] { _dns.Endpoint }).WaitAsync(Host, Value, CancellationToken.None), 15);

        Assert.Contains(_dns.Queries, q => q is { Type: 16, Tcp: true, RecursionDesired: false });
    }

    [Fact]
    public async Task A_network_that_drops_UDP_is_asked_over_TCP()
    {
        _dns.Txt[Host] = new[] { Value };
        _dns.UdpNoRecursion = FakeReply.Drop;

        await WaitAsync();

        Assert.Contains(_dns.Queries, q => q is { Type: 16, Tcp: true });
    }

    [Fact]
    public async Task When_both_transports_fail_public_DNS_over_HTTPS_stands_in_with_only_the_challenge_name_sent()
    {
        _dns.Txt[Host] = new[] { Value };
        _dns.UdpNoRecursion = FakeReply.ServFail;
        _dns.Tcp = FakeReply.ServFail;
        _doh.Cloudflare[Host] = new[] { Value };
        _doh.Google[Host] = new[] { Value };
        var started = _time.GetUtcNow();

        await WaitAsync();

        // Round 2 at 5 s, then the extra minute.
        Assert.InRange(_time.GetUtcNow() - started, TimeSpan.FromSeconds(65), TimeSpan.FromSeconds(67));
        var seen = _doh.Seen.ToList();
        Assert.Contains(seen, s => s.Url == "/cloudflare?name=" + Host + "&type=TXT");
        Assert.Contains(seen, s => s.Url == "/google?name=" + Host + "&type=TXT&edns_client_subnet=0.0.0.0/0");
        Assert.All(seen, s => Assert.Equal("application/dns-json", s.Accept));
    }

    [Fact]
    public async Task An_answer_relayed_by_a_resolver_in_the_way_is_not_the_server_s_own_and_public_DNS_stands_in()
    {
        // Something in the way answers both transports from its own resolver: the value, but without AA.
        _dns.Txt[Host] = new[] { Value };
        _dns.UdpNoRecursion = FakeReply.Relayed;
        _dns.Tcp = FakeReply.Relayed;
        _doh.Cloudflare[Host] = new[] { Value };
        _doh.Google[Host] = new[] { Value };

        await WaitAsync();

        Assert.NotEmpty(_doh.Seen);
        Assert.Contains(_log.Entries, e => e.Text.Contains("checked through public DNS", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Public_DNS_that_has_nothing_does_not_pass_and_the_stop_says_the_servers_did_not_answer()
    {
        _dns.Txt[Host] = new[] { Value };
        _dns.UdpNoRecursion = FakeReply.ServFail;
        _dns.Tcp = FakeReply.Refused;

        var error = await Assert.ThrowsAsync<DnsWaitException>(WaitAsync);

        Assert.Equal(DnsWaitCause.Unreachable, error.Cause);
        Assert.Contains("0 of 1", error.Message);
        Assert.Contains("public DNS didn't see it either", error.Message);
        Assert.NotEmpty(_doh.Seen);
    }

    [Fact]
    public async Task Public_DNS_answering_SERVFAIL_does_not_pass()
    {
        _dns.Txt[Host] = new[] { Value };
        _dns.UdpNoRecursion = FakeReply.ServFail;
        _dns.Tcp = FakeReply.ServFail;
        _doh.Cloudflare[Host] = new[] { Value };
        _doh.Google[Host] = new[] { Value };
        _doh.Status = 2;

        var error = await Assert.ThrowsAsync<DnsWaitException>(WaitAsync);

        Assert.Equal(DnsWaitCause.Unreachable, error.Cause);
    }

    [Fact]
    public async Task A_value_that_is_not_there_yet_is_not_visible_and_public_DNS_is_never_asked()
    {
        _dns.Txt[Host] = new[] { "other" };
        _doh.Cloudflare[Host] = new[] { Value };
        _doh.Google[Host] = new[] { Value };

        var error = await Assert.ThrowsAsync<DnsWaitException>(WaitAsync);

        Assert.Contains("0 of 1", error.Message);
        Assert.Equal(DnsWaitCause.Missing, error.Cause);
        Assert.Contains("1 answered without it", error.Message);
        Assert.Empty(_doh.Seen);
    }

    [Fact]
    public async Task A_zone_with_no_NS_records_anywhere_fails_instead_of_asking_the_system_resolver()
    {
        var error = await Assert.ThrowsAsync<DnsWaitException>(() => Waiter(discover: true).WaitAsync(Host, Value, CancellationToken.None));

        Assert.Contains("No authoritative nameservers", error.Message);
        Assert.DoesNotContain(_dns.Queries, q => q.Type == 16);
        Assert.Empty(_doh.Seen);
    }
}
