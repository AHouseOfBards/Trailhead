using Campground.Shared.Contracts;
using Jellyfin.Plugin.Trailhead.Network;
using Jellyfin.Plugin.Trailhead.Ports;
using Jellyfin.Plugin.Trailhead.Router;
using Jellyfin.Plugin.Trailhead.Settings;
using Jellyfin.Plugin.Trailhead.TestSupport;
using Jellyfin.Plugin.Trailhead.Tests.Acme;
using Jellyfin.Plugin.Trailhead.Tests.Router;
using MediaBrowser.Common.Net;
using MediaBrowser.Model.Plugins;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Jellyfin.Plugin.Trailhead.Tests.Ports;

/// <summary>
/// The M6 security review's broker findings (orphan forwards, Jellyfin's real ports, what an approval covers, Remove,
/// caps), through the real <see cref="PortBroker"/>, the real <see cref="RouterMapper"/> and SOAP client against
/// <see cref="FakeIgd"/>, and the real <see cref="HostFirewall"/> with a recording runner.
/// </summary>
public sealed class PortBrokerSecurityTests : IAsyncLifetime
{
    private const string Program = @"C:\Program Files\Jellyfin\Server\jellyfin.exe";

    private readonly TempFolder _folder = new();
    private readonly Runner _runner = new();
    private RouterRig _router = null!;
    private Journal _journal = null!;
    private HostFirewall _firewall = null!;
    private PortBroker _broker = null!;
    private bool _auto;

    private HashSet<(string, int)> Bound { get; } = new();

    private JellyfinPortList Jellyfin { get; set; } = JellyfinOwnPorts.Defaults;

    /// <summary>Runs after each Map: lets a test change the router between ports.</summary>
    private Action<int>? AfterMap { get; set; }

    private Dictionary<string, (string Name, PluginStatus Status)> Plugins { get; } = new()
    {
        ["gametent"] = ("GameTent", PluginStatus.Active),
    };

    public async Task InitializeAsync()
    {
        _router = await RouterRig.StartAsync();
        _journal = new Journal(() => _folder.File("journal.json"), new FakeTimeProvider(), new ListLogger());
        _firewall = new HostFirewall(_folder.File("firewall.json"), _runner, () => new FirewallEnvironment(HostOs.Windows, new Privilege(true, true, true), false, LinuxFirewall.None, @"C:\Windows\system32\netsh.exe", Program), new FakeTimeProvider(), new ListLogger());
        _broker = new PortBroker(
            _folder.File("port-grants.json"),
            new PortBrokerHost
            {
                AutoApprove = () => _auto,
                SetAutoApprove = on => _auto = on,
                EdgePort = () => 8443,
                RecordedForwards = () => _router.Store.Load(),
                Map = async (port, protocol, owner, ct) =>
                {
                    var result = await _router.Mapper.MapAsync(port, port, protocol, ct, owner);
                    AfterMap?.Invoke(port);
                    return result;
                },
                ReleaseForward = (id, ct) => _router.Mapper.ReleaseAsync(id, ct),
                OpenFirewall = (id, span, ct) => _firewall.OpenSpanAsync(id, span, ct),
                CloseFirewall = (id, ct) => _firewall.CloseAsync(id, ct),
                FirewallRules = () => _firewall.Recorded,
                BoundElsewhere = (protocol, port) => Bound.Contains((protocol, port)),
                Owner = id => PluginOwners.Of(Plugins.Values, id),
                JellyfinPorts = () => Jellyfin,
                Journal = _journal,
                AnswerWithin = TimeSpan.FromSeconds(30),
            },
            new ListLogger());
    }

    public async Task DisposeAsync()
    {
        _broker.Dispose();
        await _router.DisposeAsync();
        _folder.Dispose();
    }

    private static PortRequest Udp(int first, int last, string plugin = "gametent", string purpose = "Game streaming", bool router = true, bool firewall = false)
        => new(plugin, purpose, "udp", first, last, router, firewall);

    private string Seen() => "grants: " + string.Join(",", _broker.Grants().Select(g => g.Key + ":" + g.State + ":" + g.Outcome))
        + " store: " + string.Join(",", _router.Store.Load().Select(r => r.Owner + ":" + r.ExternalPort + ":" + r.State))
        + " router: " + string.Join(",", _router.Igd.Mappings.Select(m => m.External + "/" + m.Protocol));

    // ---- #1: a forward the router took part way must stay owned until it is really gone

    [Fact]
    public async Task An_unconfirmed_forward_stays_owned_until_it_closes_and_never_outlives_revoke_and_uninstall()
    {
        _auto = true;
        _router.Igd.ReadsFail = true;

        var status = await _broker.RequestAsync(Udp(50000, 50001), CancellationToken.None);
        Assert.Equal(PortsClient.States.Failed, status.State);

        await _broker.RevokeAsync("gametent/udp/50000-50001", CancellationToken.None);
        Plugins.Clear();
        await _broker.SweepAsync(CancellationToken.None);

        // The router still can't confirm the delete, so the range is kept, with its journal entry, for the next try.
        Console.WriteLine(Seen());
        Assert.Single(_broker.Grants());
        Assert.NotNull(_journal.Find(JournalKinds.RouterMapping, "ports.gametent/udp/50000-50001"));

        _router.Igd.ReadsFail = false;
        await _broker.SweepAsync(CancellationToken.None);
        await _router.Mapper.RenewAsync(CancellationToken.None);

        Console.WriteLine(Seen());
        Assert.Empty(_router.Igd.Mappings);
        Assert.Empty(_router.Store.Load());
        Assert.Empty(_broker.Grants());
        Assert.Null(_journal.Find(JournalKinds.RouterMapping, "ports.gametent/udp/50000-50001"));
    }

    [Fact]
    public async Task A_port_that_fails_part_way_is_taken_back_with_the_ones_before_it()
    {
        _auto = true;

        // 50001's add lands but can't be read back (NotConfirmed, kept as Active under gametent); reads work again after.
        _router.Igd.OnAdd = () => _router.Igd.ReadsFail = _router.Igd.Calls.Count(c => c.Action == "AddPortMapping") >= 2;
        AfterMap = _ => _router.Igd.ReadsFail = false;

        var status = await _broker.RequestAsync(Udp(50000, 50002), CancellationToken.None);

        Console.WriteLine(Seen());
        Assert.Equal(PortsClient.States.Failed, status.State);
        Assert.Empty(_router.Store.Load());
        Assert.Empty(_router.Igd.Mappings);
        Assert.Null(_journal.Find(JournalKinds.RouterMapping, "ports.gametent/udp/50000-50002"));
    }

    [Fact]
    public async Task Revoke_closes_a_recorded_forward_of_the_plugin_that_the_grant_lost_track_of()
    {
        // As an M6 copy left it: the forward is recorded under gametent, but the grant's list of ids is empty.
        Assert.Equal(MapOutcome.Mapped, (await _router.Mapper.MapAsync(50000, 50000, "UDP", CancellationToken.None, "gametent")).Outcome);
        File.WriteAllText(_folder.File("port-grants.json"), """
            {"Grants":[{"PluginId":"gametent","Purpose":"x","Protocol":"UDP","FirstPort":50000,"LastPort":50001,"NeedsRouterForward":true,"State":"approved","Open":false,"Outcome":"router_refused","ForwardIds":[]}]}
            """);

        await _broker.RevokeAsync("gametent/udp/50000-50001", CancellationToken.None);

        Console.WriteLine(Seen());
        Assert.Empty(_router.Igd.Mappings);
        Assert.Empty(_router.Store.Load());
        Assert.Empty(_broker.Grants());
    }

    [Fact]
    public async Task A_reopen_without_a_router_keeps_what_the_last_release_left_and_revoke_closes_it()
    {
        _auto = true;
        await _broker.RequestAsync(Udp(50000, 50001), CancellationToken.None);
        Assert.Equal(2, _router.Igd.Mappings.Count);

        _router.Igd.Mode = SsdpMode.Silent;
        await _broker.ReleaseAsync(Udp(50000, 50001), CancellationToken.None);
        var reopened = await _broker.RequestAsync(Udp(50000, 50001), CancellationToken.None);
        Assert.Equal(PortsClient.States.Manual, reopened.State);

        _router.Igd.Mode = SsdpMode.All;
        await _broker.RevokeAsync("gametent/udp/50000-50001", CancellationToken.None);

        Console.WriteLine(Seen());
        Assert.Empty(_router.Igd.Mappings);
        Assert.Empty(_router.Store.Load());
        Assert.Empty(_broker.Grants());
    }

    // ---- #2: Jellyfin's real ports

    [Fact]
    public async Task Jellyfins_custom_http_port_is_never_forwarded()
    {
        // Jellyfin on 8097: held by Jellyfin's own process, so the in-use check can't see it.
        Jellyfin = JellyfinOwnPorts.Of(new NetworkConfiguration { InternalHttpPort = 8097 }, 8097, 8920);
        _auto = true;

        var status = await _broker.RequestAsync(new PortRequest("gametent", "x", "tcp", 8097, 8097, true, false), CancellationToken.None);

        Assert.Equal(PortsClient.States.Failed, status.State);
        Assert.Equal(UiText.English("ports.status." + PortCodes.JellyfinPort), status.Message);
        Assert.DoesNotContain(_router.Igd.Calls, c => c.Action == "AddPortMapping");
    }

    [Theory]
    [InlineData("tcp", 18097)]
    [InlineData("tcp", 18921)]
    [InlineData("tcp", 8931)]
    public async Task Every_port_in_Jellyfins_settings_is_refused(string protocol, int port)
    {
        Jellyfin = JellyfinOwnPorts.Of(new NetworkConfiguration { InternalHttpPort = 8097, InternalHttpsPort = 8931, PublicHttpPort = 18097, PublicHttpsPort = 18921 }, 8097, 8931);
        _auto = true;

        var status = await _broker.RequestAsync(new PortRequest("gametent", "x", protocol, port - 1, port + 1, true, false), CancellationToken.None);

        Assert.Equal(UiText.English("ports.status." + PortCodes.JellyfinPort), status.Message);
        Assert.Empty(_router.Igd.Mappings);
    }

    // ---- #3: an approval covers exactly what was approved

    [Fact]
    public async Task A_firewall_only_approval_never_becomes_a_router_forward_without_the_admin()
    {
        var firewallOnly = Udp(50010, 50010, purpose: "LAN discovery", router: false, firewall: true);
        await _broker.RequestAsync(firewallOnly, CancellationToken.None);
        await _broker.ApproveAsync("gametent/udp/50010-50010", CancellationToken.None);
        Assert.Empty(_router.Igd.Mappings);
        await _broker.ReleaseAsync(firewallOnly, CancellationToken.None);

        var widened = firewallOnly with { NeedsRouterForward = true, Purpose = "something else" };
        var status = await _broker.RequestAsync(widened, CancellationToken.None);

        Console.WriteLine(Seen());
        Assert.Equal(PortsClient.States.Pending, status.State);
        Assert.Equal(GrantStates.Pending, Assert.Single(_broker.Grants()).State);
        Assert.Empty(_router.Igd.Mappings);
    }

    [Fact]
    public async Task A_new_purpose_on_an_open_range_closes_it_and_waits_for_the_admin()
    {
        await _broker.RequestAsync(Udp(50000, 50000), CancellationToken.None);
        await _broker.ApproveAsync("gametent/udp/50000-50000", CancellationToken.None);
        Assert.Single(_router.Igd.Mappings);

        var status = await _broker.RequestAsync(Udp(50000, 50000, purpose: "Something new"), CancellationToken.None);

        Console.WriteLine(Seen());
        Assert.Equal(PortsClient.States.Pending, status.State);
        Assert.Empty(_router.Igd.Mappings);
        Assert.Empty(_router.Store.Load());
        var grant = Assert.Single(_broker.Grants());
        Assert.Equal("Something new", grant.Purpose);
        Assert.Equal(GrantStates.Pending, grant.State);
    }

    [Fact]
    public async Task With_the_toggle_on_a_changed_request_is_checked_again_like_a_new_one()
    {
        _auto = true;
        await _broker.RequestAsync(Udp(50000, 50000), CancellationToken.None);
        Bound.Add(("UDP", 50000));

        var status = await _broker.RequestAsync(Udp(50000, 50000, firewall: true), CancellationToken.None);

        Console.WriteLine(Seen());
        Assert.Equal(UiText.English("ports.status." + PortCodes.InUse), status.Message);
        Assert.Empty(_router.Igd.Mappings);
    }

    [Fact]
    public async Task Bidi_and_format_characters_are_dropped_from_the_purpose()
    {
        await _broker.RequestAsync(Udp(50000, 50000, purpose: "game\u202Egnimaerts\u2066 x\u200By\u0007z\u2028"), CancellationToken.None);

        Assert.Equal("gamegnimaerts xyz", Assert.Single(_broker.Grants()).Purpose);
    }

    [Fact]
    public void A_purpose_is_cut_at_a_whole_character()
    {
        var text = new string('a', 79) + "\U0001F600";

        Assert.Equal(new string('a', 79), PortBroker.CleanText(text, 80));
    }

    // ---- #5: Remove keeps what it couldn't close

    [Fact]
    public async Task Remove_with_the_router_missing_keeps_the_range_still_to_close_and_the_sweep_finishes_it()
    {
        _auto = true;
        await _broker.RequestAsync(Udp(50000, 50000), CancellationToken.None);

        // Remove's router step: no router answers, so the forward stays recorded.
        _router.Igd.Mode = SsdpMode.Silent;
        await _router.Mapper.ReleaseAsync(null, CancellationToken.None);
        _broker.ForgetAll();

        Console.WriteLine(Seen());
        Assert.False(_auto);
        var kept = Assert.Single(_broker.Grants());
        Assert.True(kept.Closing);
        Assert.NotNull(_journal.Find(JournalKinds.RouterMapping, "ports.gametent/udp/50000-50000"));

        // Never reopened, even when the plugin asks again.
        _router.Igd.Mode = SsdpMode.All;
        var adds = _router.Igd.Adds;
        Assert.Equal(PortsClient.States.Failed, (await _broker.RequestAsync(Udp(50000, 50000), CancellationToken.None)).State);
        Assert.Equal(adds, _router.Igd.Adds);

        await _broker.SweepAsync(CancellationToken.None);
        await _router.Mapper.RenewAsync(CancellationToken.None);

        Assert.Empty(_broker.Grants());
        Assert.Empty(_router.Igd.Mappings);
        Assert.Equal(adds, _router.Igd.Adds);
        Assert.Null(_journal.Find(JournalKinds.RouterMapping, "ports.gametent/udp/50000-50000"));
    }

    [Fact]
    public async Task Remove_keeps_a_range_whose_firewall_rule_is_still_recorded()
    {
        _auto = true;
        _runner.Answer = c => c.Args.Contains("show") ? new ProcessResult(1, "No rules match the specified criteria.") : new ProcessResult(0, "Ok.");
        await _broker.RequestAsync(Udp(50000, 50000, router: false, firewall: true), CancellationToken.None);
        Assert.Single(_firewall.Recorded);

        _runner.Answer = c => c.Args.Contains("delete") ? new ProcessResult(1, "The requested operation requires elevation.") : new ProcessResult(0, "Ok.");
        await _firewall.CloseAllAsync(CancellationToken.None);
        _broker.ForgetAll();

        Console.WriteLine(Seen() + " rules: " + _firewall.Recorded.Count);
        Assert.True(Assert.Single(_broker.Grants()).Closing);
        Assert.NotNull(_journal.Find(JournalKinds.FirewallRule, "ports.gametent/udp/50000-50000"));
    }

    // ---- #6: caps and floors

    [Fact]
    public async Task A_plugin_gets_at_most_a_hundred_ports_across_its_ranges()
    {
        _auto = true;
        Assert.Equal(PortsClient.States.Open, (await _broker.RequestAsync(Udp(50000, 50049), CancellationToken.None)).State);

        var second = await _broker.RequestAsync(Udp(50100, 50150), CancellationToken.None);

        Console.WriteLine(Seen());
        Assert.Equal(UiText.English("ports.status." + PortCodes.TooMany), second.Message);
        Assert.Equal(50, _router.Igd.Mappings.Count);
    }

    [Theory]
    [InlineData("tcp", 3389)]
    [InlineData("tcp", 5900)]
    [InlineData("tcp", 5985)]
    [InlineData("tcp", 5986)]
    [InlineData("tcp", 22)]
    [InlineData("tcp", 445)]
    [InlineData("udp", 80)]
    [InlineData("udp", 1023)]
    public async Task System_and_remote_admin_ports_are_refused_while_nothing_listens(string protocol, int port)
    {
        _auto = true;

        var status = await _broker.RequestAsync(new PortRequest("gametent", "x", protocol, port, port, true, false), CancellationToken.None);

        Assert.Equal(UiText.English("ports.status." + PortCodes.Reserved), status.Message);
        Assert.DoesNotContain(_router.Igd.Calls, c => c.Action == "AddPortMapping");
    }

    [Fact]
    public async Task The_floor_is_1024()
    {
        _auto = true;

        var below = await _broker.RequestAsync(new PortRequest("gametent", "x", "udp", 1023, 1024, true, false), CancellationToken.None);
        var at = await _broker.RequestAsync(new PortRequest("gametent", "x", "udp", 1024, 1024, true, false), CancellationToken.None);

        Assert.Equal(UiText.English("ports.status." + PortCodes.Reserved), below.Message);
        Assert.Equal(PortsClient.States.Open, at.State);
    }

    [Fact]
    public async Task Waiting_requests_are_capped_per_plugin_and_in_all()
    {
        for (var i = 0; i < PortBroker.MaxPendingPerPlugin; i++)
        {
            Assert.Equal(PortsClient.States.Pending, (await _broker.RequestAsync(Udp(50000 + i, 50000 + i), CancellationToken.None)).State);
        }

        var one = await _broker.RequestAsync(Udp(50100, 50100), CancellationToken.None);
        Assert.Equal(UiText.English("ports.status." + PortCodes.TooManyRequests), one.Message);

        for (var p = 1; p < PortBroker.MaxPending / PortBroker.MaxPendingPerPlugin; p++)
        {
            for (var i = 0; i < PortBroker.MaxPendingPerPlugin; i++)
            {
                await _broker.RequestAsync(Udp(51000 + (p * 100) + i, 51000 + (p * 100) + i, plugin: "plugin" + p), CancellationToken.None);
            }
        }

        Assert.Equal(PortBroker.MaxPending, _broker.Grants().Count);
        var past = await _broker.RequestAsync(Udp(52000, 52000, plugin: "latecomer"), CancellationToken.None);
        Assert.Equal(UiText.English("ports.status." + PortCodes.TooManyRequests), past.Message);
        Assert.Equal(PortBroker.MaxPending, _broker.Grants().Count);
    }

    [Fact]
    public async Task A_reopen_checks_again_whether_something_else_holds_the_port()
    {
        await _broker.RequestAsync(Udp(50000, 50000), CancellationToken.None);
        await _broker.ApproveAsync("gametent/udp/50000-50000", CancellationToken.None);
        await _broker.ReleaseAsync(Udp(50000, 50000), CancellationToken.None);
        Bound.Add(("UDP", 50000));
        var adds = _router.Igd.Adds;

        var again = await _broker.RequestAsync(Udp(50000, 50000), CancellationToken.None);

        Assert.Equal(UiText.English("ports.status." + PortCodes.InUse), again.Message);
        Assert.Equal(adds, _router.Igd.Adds);
    }

    [Fact]
    public async Task The_sweep_closes_a_range_once_another_program_holds_one_of_its_ports()
    {
        _auto = true;
        await _broker.RequestAsync(Udp(50000, 50001), CancellationToken.None);

        // Only the plugin (in Jellyfin's process) uses it: left alone.
        await _broker.SweepAsync(CancellationToken.None);
        Assert.Equal(2, _router.Igd.Mappings.Count);

        Bound.Add(("UDP", 50001));
        await _broker.SweepAsync(CancellationToken.None);

        Console.WriteLine(Seen());
        Assert.Empty(_router.Igd.Mappings);
        Assert.Empty(_router.Store.Load());
        var status = await _broker.StatusAsync(Udp(50000, 50001), CancellationToken.None);
        Assert.Equal(UiText.English("ports.status." + PortCodes.InUse), status.Message);
    }

    private sealed class Runner : IProcessRunner
    {
        internal Func<CommandLine, ProcessResult> Answer { get; set; } = _ => new ProcessResult(0, string.Empty);

        public Task<ProcessResult> RunAsync(CommandLine command, CancellationToken ct) => Task.FromResult(Answer(command));
    }
}

/// <summary>Jellyfin's own ports, read from its settings (v12.4 <c>NetworkConfiguration</c>).</summary>
public sealed class JellyfinOwnPortsTests
{
    [Fact]
    public void Every_configured_port_is_listed_with_discovery()
    {
        var ports = JellyfinOwnPorts.Of(new NetworkConfiguration { InternalHttpPort = 8097, InternalHttpsPort = 8921, PublicHttpPort = 18097, PublicHttpsPort = 18921 }, 8097, 8921);

        Assert.Equal(new[] { "TCP/8097", "TCP/8921", "UDP/1900", "UDP/7359" }, ports.Listening.Select(p => p.Protocol + "/" + p.Port));
        Assert.Equal(
            new[] { "TCP/18097", "TCP/18921", "TCP/8097", "TCP/8921", "UDP/1900", "UDP/7359" },
            ports.All.Select(p => p.Protocol + "/" + p.Port).OrderBy(s => s, StringComparer.Ordinal));
    }

    [Fact]
    public void Nothing_readable_gives_Jellyfins_defaults()
    {
        Assert.Same(JellyfinOwnPorts.Defaults, JellyfinOwnPorts.FromJellyfin(null)());
        Assert.Same(JellyfinOwnPorts.Defaults, JellyfinOwnPorts.FromJellyfin(new Throwing())());
        Assert.Contains((Protocols.Tcp, 8096), JellyfinOwnPorts.Defaults.Listening);
    }

    private sealed class Throwing : IServiceProvider
    {
        public object? GetService(Type serviceType) => throw new InvalidOperationException("not built");
    }
}
