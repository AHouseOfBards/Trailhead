using System.Net;
using Jellyfin.Plugin.Trailhead.Edge;
using Jellyfin.Plugin.Trailhead.Health;
using Jellyfin.Plugin.Trailhead.Tests.Edge;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Jellyfin.Plugin.Trailhead.Tests.Health;

/// <summary>
/// The phone test through a real Edge (Kestrel, TLS, the real pipeline). Clients come from different loopback source
/// addresses; <c>127.0.0.9</c> stands for a phone on the home Wi-Fi and the rest for a phone outside.
/// </summary>
[Collection(RegistryCollection.Name)]
public sealed class PhoneTestTests : IAsyncLifetime
{
    private static readonly IPAddress HomePhone = IPAddress.Parse("127.0.0.9");

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero));
    private EdgeRig _rig = null!;
    private PhoneTest _phone = null!;

    public async Task InitializeAsync()
    {
        _rig = await EdgeRig.StartAsync();
        _phone = new PhoneTest(_time);
        _rig.Phone = _phone;
        _rig.Watch = new PublicAddressWatch(_time);
        _rig.IsHome = ip => ip.Equals(HomePhone);
    }

    public async Task DisposeAsync() => await _rig.DisposeAsync();

    private async Task<(HttpStatusCode Status, string Body)> OpenAsync(string path, string from = "127.0.0.5")
    {
        using var client = _rig.Client(from);
        using var response = await client.Http.GetAsync(path);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private bool JellyfinSaw(string fragment) => _rig.Jellyfin.All.Any(s => s.PathAndQuery.Contains(fragment, StringComparison.OrdinalIgnoreCase));

    // The owner's 0.9.6 log: check-host nodes asked for a live token said "Connection reset by peer". Over a raw
    // socket with Connection: close, Edge never closed the connection and reset it seconds later, and the answer was
    // lost with it. Kestrel also has no words for 299, so the status line ended "299 " with nothing after it.
    [Fact]
    public async Task A_live_check_token_with_Connection_close_gets_its_whole_answer_and_a_clean_close()
    {
        await _rig.StartEdgeAsync();
        var token = _phone.CreateCheckToken();

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var live = await RawTls.SendAsync(_rig.Port, "GET " + PhoneTest.CheckPrefix + token + " HTTP/1.1\r\nHost: trailhead-test.example.com\r\nConnection: close\r\n\r\n");
        var took = clock.Elapsed;
        var dead = await RawTls.SendAsync(_rig.Port, "GET " + PhoneTest.CheckPrefix + new string('b', 32) + " HTTP/1.1\r\nHost: trailhead-test.example.com\r\nConnection: close\r\n\r\n");

        Assert.StartsWith("HTTP/1.1 299 Trailhead\r\n", live, StringComparison.Ordinal);
        Assert.EndsWith("\r\n\r\n", live, StringComparison.Ordinal);
        // Closed by Edge, not by the client giving up after 10 seconds.
        Assert.True(took < TimeSpan.FromSeconds(4), "Edge didn't close the connection: " + took);
        Assert.StartsWith("HTTP/1.1 404 Not Found\r\n", dead, StringComparison.Ordinal);
    }

    [Fact]
    public async Task With_no_link_made_every_phone_path_is_a_404_and_never_reaches_Jellyfin()
    {
        await _rig.StartEdgeAsync();
        Assert.True(_rig.Service!.Gate.IsOpen);

        var (status, _) = await OpenAsync("/.trailhead/phone/" + new string('a', 32));

        Assert.Equal(HttpStatusCode.NotFound, status);
        Assert.Equal(PhoneTestStatus.None, _phone.State.Status);
        Assert.False(JellyfinSaw(".trailhead"));
    }

    // The outside checker's token through the real listener. Nothing ran this end to end; on the owner's server every
    // check of the token timed out while the same port answered other paths.
    [Fact]
    public async Task A_live_check_token_is_answered_299_and_the_response_ends()
    {
        await _rig.StartEdgeAsync();
        var token = _phone.CreateCheckToken();
        using var client = _rig.Client("127.0.0.5");
        using var request = new HttpRequestMessage(HttpMethod.Get, PhoneTest.CheckPrefix + token);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var response = await client.Http.SendAsync(request, HttpCompletionOption.ResponseContentRead, cts.Token);

        Assert.Equal(PhoneTest.CheckStatus, (int)response.StatusCode);
        Assert.Equal(0, response.Content.Headers.ContentLength);
        Assert.False(JellyfinSaw(".trailhead"));
    }

    [Fact]
    public async Task A_link_opened_from_outside_works_once()
    {
        await _rig.StartEdgeAsync();
        var token = _phone.Create();

        var first = await OpenAsync("/.trailhead/phone/" + token.Token);
        var second = await OpenAsync("/.trailhead/phone/" + token.Token);

        Assert.Equal(HttpStatusCode.OK, first.Status);
        Assert.Contains("It works", first.Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, second.Status);
        var state = _phone.State;
        Assert.Equal(PhoneTestStatus.Passed, state.Status);
        Assert.Equal("IPv4", state.Family);
        Assert.False(JellyfinSaw(".trailhead"));
    }

    [Theory]
    [InlineData("phone.example.org:10443", 10443)]
    [InlineData("phone.example.org", 443)]
    public async Task A_pass_records_the_outside_port_the_phone_asked_for(string host, int port)
    {
        await _rig.StartEdgeAsync();
        var token = _phone.Create();
        using var client = _rig.Client("127.0.0.5");
        using var request = new HttpRequestMessage(HttpMethod.Get, "/.trailhead/phone/" + token.Token);
        request.Headers.Host = host;

        using var response = await client.Http.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal((PhoneTestStatus.Passed, port), (_phone.State.Status, _phone.State.Port));
    }

    [Fact]
    public async Task The_link_is_kept_for_the_QR_code_only_while_it_is_live()
    {
        await _rig.StartEdgeAsync();
        Assert.Null(_phone.CurrentUrl);

        var token = _phone.CreateAt("https://phone.example.org:10443");
        Assert.Equal("https://phone.example.org:10443/.trailhead/phone/" + token.Token, token.Url);
        Assert.Equal(token.Url, _phone.CurrentUrl);

        await OpenAsync("/.trailhead/phone/" + token.Token, HomePhone.ToString());
        Assert.Equal(token.Url, _phone.CurrentUrl);

        await OpenAsync("/.trailhead/phone/" + token.Token);
        Assert.Null(_phone.CurrentUrl);

        _phone.CreateAt("https://phone.example.org");
        _time.Advance(TimeSpan.FromMinutes(15));
        Assert.Null(_phone.CurrentUrl);
    }

    [Fact]
    public async Task A_link_expires_after_fifteen_minutes()
    {
        await _rig.StartEdgeAsync();
        var token = _phone.Create();
        _time.Advance(TimeSpan.FromMinutes(15));

        var (status, _) = await OpenAsync("/.trailhead/phone/" + token.Token);

        Assert.Equal(HttpStatusCode.NotFound, status);
        Assert.Equal(PhoneTestStatus.Expired, _phone.State.Status);
    }

    [Fact]
    public async Task A_link_just_inside_fifteen_minutes_still_works()
    {
        await _rig.StartEdgeAsync();
        var token = _phone.Create();
        _time.Advance(TimeSpan.FromMinutes(15) - TimeSpan.FromSeconds(1));

        var (status, _) = await OpenAsync("/.trailhead/phone/" + token.Token);

        Assert.Equal(HttpStatusCode.OK, status);
    }

    [Theory]
    [InlineData("/.trailhead/phone/0123456789abcdef0123456789abcdef")]
    [InlineData("/.trailhead/phone/")]
    [InlineData("/.trailhead/")]
    [InlineData("/.trailhead/other")]
    [InlineData("/.TRAILHEAD/phone/x")]
    public async Task A_wrong_token_or_any_other_path_there_is_a_404_and_never_reaches_Jellyfin(string path)
    {
        await _rig.StartEdgeAsync();
        var token = _phone.Create();

        var (status, _) = await OpenAsync(path);

        Assert.Equal(HttpStatusCode.NotFound, status);
        Assert.False(JellyfinSaw(".trailhead"));
        Assert.Equal(PhoneTestStatus.Waiting, _phone.State.Status);

        // The real token is still live: a wrong guess didn't use it up.
        Assert.Equal(HttpStatusCode.OK, (await OpenAsync("/.trailhead/phone/" + token.Token)).Status);
    }

    [Fact]
    public async Task A_new_link_retires_the_one_before()
    {
        await _rig.StartEdgeAsync();
        var old = _phone.Create();
        var current = _phone.Create();

        Assert.Equal(HttpStatusCode.NotFound, (await OpenAsync("/.trailhead/phone/" + old.Token)).Status);
        Assert.Equal(HttpStatusCode.OK, (await OpenAsync("/.trailhead/phone/" + current.Token)).Status);
    }

    [Fact]
    public async Task A_hit_from_home_is_not_proof_and_leaves_the_link_live_for_the_phone_on_mobile_data()
    {
        await _rig.StartEdgeAsync();
        var token = _phone.Create();

        var home = await OpenAsync("/.trailhead/phone/" + token.Token, from: HomePhone.ToString());

        Assert.Equal(HttpStatusCode.OK, home.Status);
        Assert.DoesNotContain("It works", home.Body, StringComparison.Ordinal);
        Assert.Contains("Wi-Fi", home.Body, StringComparison.Ordinal);
        Assert.Equal(PhoneTestStatus.FromHome, _phone.State.Status);

        var outside = await OpenAsync("/.trailhead/phone/" + token.Token);
        Assert.Equal(HttpStatusCode.OK, outside.Status);
        Assert.Equal(PhoneTestStatus.Passed, _phone.State.Status);
    }

    [Fact]
    public async Task A_hit_from_our_own_public_address_is_home_and_is_counted_as_hairpin()
    {
        _rig.IsHome = _ => false;
        _rig.Watch!.SetOwn(IPAddress.Parse("127.0.0.7"));
        await _rig.StartEdgeAsync();
        var token = _phone.Create();

        var (status, body) = await OpenAsync("/.trailhead/phone/" + token.Token, from: "127.0.0.7");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.DoesNotContain("It works", body, StringComparison.Ordinal);
        Assert.Equal(PhoneTestStatus.FromHome, _phone.State.Status);
        Assert.True(_rig.Watch.Count >= 1);
        Assert.NotNull(_rig.Watch.LastSeen);
    }

    [Fact]
    public async Task With_the_gate_shut_the_phone_path_gets_the_503_and_the_link_stays_unused()
    {
        // Jellyfin's live options trust nobody, so the gate stays shut (not_trusted).
        _rig.Live = () => new ForwardedHeadersOptions();
        await _rig.StartEdgeAsync();
        Assert.False(_rig.Service!.Gate.IsOpen);
        var token = _phone.Create();

        var (status, _) = await OpenAsync("/.trailhead/phone/" + token.Token);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
        Assert.Equal(PhoneTestStatus.Waiting, _phone.State.Status);
    }

    [Fact]
    public async Task Edge_with_no_home_rule_given_treats_every_hit_as_home()
    {
        _rig.IsHome = null;
        await _rig.StartEdgeAsync();
        var token = _phone.Create();

        await OpenAsync("/.trailhead/phone/" + token.Token);

        Assert.Equal(PhoneTestStatus.FromHome, _phone.State.Status);
    }

    [Theory]
    [InlineData("10.1.2.3", false, true)]
    [InlineData("192.168.1.20", false, true)]
    [InlineData("100.64.0.9", false, true)]
    [InlineData("fd00::1", false, true)]
    [InlineData("::ffff:192.168.1.20", false, true)]
    [InlineData("203.0.113.5", false, false)]
    [InlineData("203.0.113.5", true, true)]
    [InlineData("2001:db8::5", false, false)]
    public void The_home_rule_is_Jellyfins_LAN_plus_every_address_that_is_not_public(string address, bool jellyfinLocal, bool home)
    {
        var rule = EdgeService.HomeRule(_ => jellyfinLocal);

        Assert.Equal(home, rule(IPAddress.Parse(address)));
    }
}
