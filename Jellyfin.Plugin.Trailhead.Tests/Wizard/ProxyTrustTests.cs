using System.Net;
using Jellyfin.Plugin.Trailhead.Health;
using Jellyfin.Plugin.Trailhead.Network;
using Jellyfin.Plugin.Trailhead.Router;
using Jellyfin.Plugin.Trailhead.Settings;
using Jellyfin.Plugin.Trailhead.Wizard;
using Xunit;

namespace Jellyfin.Plugin.Trailhead.Tests.Wizard;

/// <summary>
/// Trust my proxy (T40): which forwarder the check offers, and that setup trusts only the address the admin confirmed.
/// One request with X-Forwarded-For used to be enough to pick the address Jellyfin would trust.
/// </summary>
public sealed class ProxyTrustTests
{
    private static CheckFacts Check(params (string Source, bool Trusted, long Count)[] forwarders)
    {
        var probe = new ProbeReport(RouterStatus.Found, "m", "x", null, null, null, new PublicAddresses(null, null), NatKind.Direct, ContainerNetwork.None, NetworkProfile.Private, new Privilege(false, false, false), Array.Empty<PortState>());
        return SetupCheck.Build(probe, new CheckInputs
        {
            AdminKnownProxies = () => Array.Empty<string>(),
            AdminPublishedUrls = () => Array.Empty<string>(),
            Forwarders = () => forwarders.Select(f => (IPAddress.Parse(f.Source), f.Trusted, f.Count)).ToList(),
            PasswordlessAdmins = () => Array.Empty<string>(),
        }, DateTimeOffset.UtcNow, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
    }

    [Fact]
    public void The_forwarder_seen_most_is_offered_not_the_latest()
    {
        // Most recent first, as the watch lists them: one request from .66 a second after 500 from the real proxy.
        var facts = Check(("192.168.1.66", false, 1), ("192.168.1.2", false, 500));

        Assert.Contains(ProxySigns.UntrustedProxy, facts.ProxySigns);
        Assert.Equal("192.168.1.2", facts.UntrustedProxy);

        // Two that both qualify: still the one seen most, not the latest.
        Assert.Equal("192.168.1.2", Check(("192.168.1.66", false, 10), ("192.168.1.2", false, 500)).UntrustedProxy);
    }

    [Fact]
    public async Task The_status_page_trust_writes_nothing_for_an_address_other_than_the_offered_one()
    {
        await using var rig = await RunnerRig.StartAsync();
        rig.Config.KeepMyProxy = true;
        rig.Progress.SaveCheck(new CheckFacts { ProxySigns = { ProxySigns.UntrustedProxy }, UntrustedProxy = "192.168.1.2" });

        Assert.Null(await rig.Runner.TrustProxyAsync(IPAddress.Parse("192.168.1.66"), CancellationToken.None));
        Assert.Empty(rig.Network.Journal.Entries());

        var done = await rig.Runner.TrustProxyAsync(IPAddress.Parse("192.168.1.2"), CancellationToken.None);
        Assert.NotNull(done);
        Assert.Equal("192.168.1.2", rig.Progress.Read().Answers.ProxyAddress);
    }

    [Fact]
    public void A_source_seen_only_a_few_times_is_never_offered()
    {
        var facts = Check(("192.168.1.66", false, 1));

        Assert.DoesNotContain(ProxySigns.UntrustedProxy, facts.ProxySigns);
        Assert.Null(facts.UntrustedProxy);
    }

    [Theory]
    [InlineData("203.0.113.7")]
    [InlineData("1.1.1.1")]
    [InlineData("2001:db8:1::5")]
    [InlineData("127.0.0.1")]
    public void A_public_or_loopback_source_is_never_offered_however_often_it_was_seen(string source)
    {
        var facts = Check((source, false, 500));

        Assert.DoesNotContain(ProxySigns.UntrustedProxy, facts.ProxySigns);
        Assert.Null(facts.UntrustedProxy);
    }

    [Theory]
    [InlineData("10.1.2.3")]
    [InlineData("172.16.0.9")]
    [InlineData("fd00::9")]
    public void A_private_lan_proxy_seen_steadily_is_offered(string source)
    {
        var facts = Check((source, false, 20));

        Assert.Equal(IPAddress.Parse(source).ToString(), facts.UntrustedProxy);
    }

    [Fact]
    public void The_watch_starts_empty_each_time_it_is_armed()
    {
        var watch = new ForwardedHeaderWatch();
        watch.Arm();
        watch.Observe(IPAddress.Parse("192.168.1.66"), "1.1.1.1", null, null);
        watch.Disarm();
        watch.Arm();

        Assert.Empty(watch.Recent(TimeSpan.FromHours(1)));
    }

    [Fact]
    public async Task Setup_trusts_nothing_when_the_confirmed_address_isnt_the_one_the_check_found()
    {
        await using var rig = await RunnerRig.StartAsync();
        rig.Outside.ByPort[443] = OutsideState.Working;
        rig.Forwarders.Add((IPAddress.Parse("192.168.1.2"), false, 50));

        await rig.RunAsync();
        rig.Progress.Answer(a =>
        {
            a.Proxy = ProxyChoices.Trust;
            a.ProxyAddress = "192.168.1.66";
        });
        var snap = await rig.RunThroughAsync();

        Assert.Equal(Questions.Proxy, snap.Question);
        Assert.Empty(rig.Network.Config.ReadFile().KnownProxies ?? Array.Empty<string>());
        Assert.Empty(rig.Network.Journal.Entries());
        Assert.Equal(0, rig.Restart.Count);
    }

    [Fact]
    public async Task Trust_with_no_confirmed_address_trusts_nothing()
    {
        await using var rig = await RunnerRig.StartAsync();
        rig.Outside.ByPort[443] = OutsideState.Working;
        rig.Forwarders.Add((IPAddress.Parse("192.168.1.2"), false, 50));

        await rig.RunAsync();
        rig.Progress.Answer(a => a.Proxy = ProxyChoices.Trust);
        var snap = await rig.RunThroughAsync();

        Assert.Equal(Questions.Proxy, snap.Question);
        Assert.Empty(rig.Network.Journal.Entries());
    }
}
