using Campground.Shared.Contracts;
using Jellyfin.Plugin.Trailhead.Network;
using Jellyfin.Plugin.Trailhead.Ports;
using Jellyfin.Plugin.Trailhead.Router;
using Jellyfin.Plugin.Trailhead.Settings;
using Jellyfin.Plugin.Trailhead.TestSupport;
using Jellyfin.Plugin.Trailhead.Tests.Acme;
using Jellyfin.Plugin.Trailhead.Tests.Router;
using MediaBrowser.Model.Plugins;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Jellyfin.Plugin.Trailhead.Tests.Ports;

/// <summary>
/// ports.v1 through the real <see cref="RouterMapper"/> and SOAP client against a <see cref="FakeIgd"/>, and the real
/// <see cref="HostFirewall"/> with a recording runner (no rule is ever added on the test machine).
/// </summary>
public sealed class PortBrokerTests : IAsyncLifetime
{
    private const string Program = @"C:\Program Files\Jellyfin\Server\jellyfin.exe";

    private readonly TempFolder _folder = new();
    private readonly Runner _runner = new();
    private RouterRig _router = null!;
    private Journal _journal = null!;
    private HostFirewall _firewall = null!;
    private PortBroker _broker = null!;

    private bool Auto { get; set; }

    private int? EdgePort { get; set; } = 8443;

    private bool ForwardsUnreadable { get; set; }

    private HashSet<(string, int)> Bound { get; } = new();

    private Dictionary<string, (string Name, PluginStatus Status)> Plugins { get; } = new()
    {
        ["gametent"] = ("GameTent", PluginStatus.Active),
    };

    public async Task InitializeAsync()
    {
        _router = await RouterRig.StartAsync();
        _journal = new Journal(() => _folder.File("journal.json"), new FakeTimeProvider(), new ListLogger());
        _firewall = new HostFirewall(_folder.File("firewall.json"), _runner, () => new FirewallEnvironment(HostOs.Windows, new Privilege(true, true, true), false, LinuxFirewall.None, @"C:\Windows\system32\netsh.exe", Program), new FakeTimeProvider(), new ListLogger());
        _broker = Make();
    }

    public async Task DisposeAsync()
    {
        _broker.Dispose();
        await _router.DisposeAsync();
        _folder.Dispose();
    }

    private PortBroker Make() => new(
        _folder.File("port-grants.json"),
        new PortBrokerHost
        {
            AutoApprove = () => Auto,
            SetAutoApprove = on => Auto = on,
            EdgePort = () => EdgePort,
            RecordedForwards = () => ForwardsUnreadable ? throw new IOException("forwards.json is damaged") : _router.Store.Load(),
            Map = (port, protocol, owner, ct) => _router.Mapper.MapAsync(port, port, protocol, ct, owner),
            ReleaseForward = (id, ct) => _router.Mapper.ReleaseAsync(id, ct),
            OpenFirewall = (id, span, ct) => _firewall.OpenSpanAsync(id, span, ct),
            CloseFirewall = (id, ct) => _firewall.CloseAsync(id, ct),
            FirewallRules = () => _firewall.Recorded,
            BoundElsewhere = (protocol, port) => Bound.Contains((protocol, port)),
            Owner = id => PluginOwners.Of(Plugins.Values, id),
            Journal = _journal,
            AnswerWithin = TimeSpan.FromSeconds(30),
        },
        new ListLogger());

    private static PortRequest Udp(int first, int last, string plugin = "gametent", bool firewall = false)
        => new(plugin, "Game streaming", "udp", first, last, NeedsRouterForward: true, NeedsHostFirewall: firewall);

    [Fact]
    public async Task With_the_toggle_off_a_request_waits_and_the_router_is_never_asked()
    {
        var status = await _broker.RequestAsync(Udp(50000, 50002), CancellationToken.None);

        Assert.Equal(PortsClient.States.Pending, status.State);
        Assert.Empty(_router.Igd.Mappings);
        Assert.DoesNotContain(_router.Igd.Calls, c => c.Action == "AddPortMapping");
        Assert.Equal(GrantStates.Pending, Assert.Single(_broker.Grants()).State);
    }

    [Fact]
    public async Task With_the_toggle_on_a_range_opens_one_forward_per_port_recorded_under_the_plugin_and_journalled()
    {
        Auto = true;

        var status = await _broker.RequestAsync(Udp(50000, 50002), CancellationToken.None);

        Assert.Equal(PortsClient.States.Open, status.State);
        Assert.Equal(new[] { 50000, 50001, 50002 }, _router.Igd.Mappings.Where(m => m.Protocol == "UDP").Select(m => m.External).Order());
        Assert.All(_router.Igd.Mappings, m => Assert.Equal(m.External, m.Internal));
        var recorded = _router.Store.Load();
        Assert.Equal(3, recorded.Count);
        Assert.All(recorded, r => Assert.Equal("gametent", r.Owner));
        Assert.NotNull(_journal.Find(JournalKinds.RouterMapping, "ports.gametent/udp/50000-50002"));
    }

    [Fact]
    public async Task An_approval_lasts_a_reopen_with_the_toggle_off_needs_nobody()
    {
        await _broker.RequestAsync(Udp(50000, 50001), CancellationToken.None);
        var (grant, refused) = await _broker.ApproveAsync("gametent/udp/50000-50001", CancellationToken.None);
        Assert.Null(refused);
        Assert.True(grant!.Open);

        await _broker.ReleaseAsync(Udp(50000, 50001), CancellationToken.None);
        Assert.Empty(_router.Igd.Mappings);

        // A new copy of the broker (Jellyfin restarted), toggle still off.
        _broker.Dispose();
        _broker = Make();
        var again = await _broker.RequestAsync(Udp(50000, 50001), CancellationToken.None);

        Assert.Equal(PortsClient.States.Open, again.State);
        Assert.Equal(2, _router.Igd.Mappings.Count);
    }

    [Fact]
    public async Task Revoke_closes_the_forwards_and_drops_the_approval()
    {
        Auto = true;
        await _broker.RequestAsync(Udp(50000, 50001), CancellationToken.None);
        Auto = false;

        await _broker.RevokeAsync("gametent/udp/50000-50001", CancellationToken.None);

        Assert.Empty(_router.Igd.Mappings);
        Assert.Empty(_router.Store.Load());
        Assert.Empty(_broker.Grants());
        Assert.Null(_journal.Find(JournalKinds.RouterMapping, "ports.gametent/udp/50000-50001"));
        Assert.Equal(PortsClient.States.Pending, (await _broker.RequestAsync(Udp(50000, 50001), CancellationToken.None)).State);
    }

    [Theory]
    [InlineData(PluginStatus.Disabled, true)]
    [InlineData(PluginStatus.Malfunctioned, true)]
    [InlineData(PluginStatus.Deleted, false)]
    public async Task A_disabled_plugin_loses_its_forwards_and_an_uninstalled_one_its_approval_too(PluginStatus status, bool approvalKept)
    {
        Auto = true;
        await _broker.RequestAsync(Udp(50000, 50001), CancellationToken.None);
        Assert.Equal(2, _router.Igd.Mappings.Count);

        Plugins["gametent"] = ("GameTent", status);
        await _broker.SweepAsync(CancellationToken.None);

        Assert.Empty(_router.Igd.Mappings);
        Assert.Empty(_router.Store.Load());
        Assert.Equal(approvalKept, _broker.Grants().Any());
    }

    [Fact]
    public async Task A_plugin_missing_from_Jellyfins_list_is_uninstalled()
    {
        Auto = true;
        await _broker.RequestAsync(Udp(50000, 50000), CancellationToken.None);
        Plugins.Clear();

        await _broker.SweepAsync(CancellationToken.None);

        Assert.Empty(_router.Igd.Mappings);
        Assert.Empty(_broker.Grants());
    }

    [Fact]
    public async Task A_running_plugin_keeps_its_forwards_through_a_sweep()
    {
        Auto = true;
        await _broker.RequestAsync(Udp(50000, 50001), CancellationToken.None);

        await _broker.SweepAsync(CancellationToken.None);

        Assert.Equal(2, _router.Igd.Mappings.Count);
    }

    [Fact]
    public async Task A_forward_list_that_cant_be_read_counts_as_taken_and_nothing_opens()
    {
        Auto = true;
        ForwardsUnreadable = true;

        var status = await _broker.RequestAsync(Udp(50000, 50001), CancellationToken.None);

        Assert.Equal(PortsClient.States.Failed, status.State);
        Assert.DoesNotContain(_router.Igd.Calls, c => c.Action == "AddPortMapping");
        Assert.Empty(_broker.Grants());
    }

    [Fact]
    public async Task A_plugins_own_forwards_left_from_a_release_the_router_missed_dont_block_its_reopen()
    {
        Auto = true;
        await _broker.RequestAsync(Udp(50000, 50001), CancellationToken.None);

        // The router doesn't answer the release, so the forwards stay in the list, still gametent's.
        _router.Igd.Mode = SsdpMode.Silent;
        await _broker.ReleaseAsync(Udp(50000, 50001), CancellationToken.None);
        Assert.Contains(_router.Store.Load(), r => r.Owner == "gametent");

        _router.Igd.Mode = SsdpMode.All;
        var again = await _broker.RequestAsync(Udp(50000, 50001), CancellationToken.None);

        Assert.Equal(PortsClient.States.Open, again.State);
        Assert.All(_router.Store.Load(), r => Assert.Equal("gametent", r.Owner));
    }

    [Theory]
    [InlineData("udp", 7350, 7360, PortCodes.JellyfinPort)]
    [InlineData("tcp", 8090, 8100, PortCodes.JellyfinPort)]
    [InlineData("tcp", 440, 450, PortCodes.TrailheadPort)]
    [InlineData("tcp", 10443, 10443, PortCodes.TrailheadPort)]
    [InlineData("tcp", 8440, 8450, PortCodes.TrailheadPort)]
    public async Task Ranges_over_Jellyfins_or_Trailheads_own_ports_are_refused_before_the_router_is_asked(string protocol, int first, int last, string code)
    {
        Auto = true;

        var status = await _broker.RequestAsync(new PortRequest("gametent", "x", protocol, first, last, true, false), CancellationToken.None);

        Assert.Equal(PortsClient.States.Failed, status.State);
        Assert.Equal(UiText.English("ports.status." + code), status.Message);
        Assert.DoesNotContain(_router.Igd.Calls, c => c.Action == "AddPortMapping");
    }

    [Fact]
    public async Task A_range_over_another_plugins_approved_range_is_refused_even_while_that_one_is_closed()
    {
        Plugins["cleanstream"] = ("CleanStream", PluginStatus.Active);
        await _broker.RequestAsync(Udp(50000, 50010), CancellationToken.None);
        await _broker.ApproveAsync("gametent/udp/50000-50010", CancellationToken.None);
        await _broker.ReleaseAsync(Udp(50000, 50010), CancellationToken.None);
        Assert.Empty(_router.Igd.Mappings);
        Auto = true;
        var addsBefore = _router.Igd.Adds;

        var status = await _broker.RequestAsync(Udp(50005, 50020, plugin: "cleanstream"), CancellationToken.None);

        Assert.Equal(UiText.English("ports.status." + PortCodes.Overlap), status.Message);
        Assert.Equal(addsBefore, _router.Igd.Adds);
    }

    [Fact]
    public async Task A_port_something_else_holds_here_is_refused()
    {
        Auto = true;
        Bound.Add(("UDP", 50001));

        var status = await _broker.RequestAsync(Udp(50000, 50002), CancellationToken.None);

        Assert.Equal(UiText.English("ports.status." + PortCodes.InUse), status.Message);
        Assert.Empty(_router.Igd.Mappings);
    }

    [Fact]
    public async Task A_mapping_that_isnt_ours_is_never_touched_and_the_range_is_rolled_back()
    {
        Auto = true;
        _router.Igd.Seed(50001, 50001, "192.168.1.99", "Someone's console", protocol: "UDP");

        var status = await _broker.RequestAsync(Udp(50000, 50002), CancellationToken.None);

        Assert.Equal(PortsClient.States.Failed, status.State);
        var left = Assert.Single(_router.Igd.Mappings);
        Assert.Equal("192.168.1.99", left.Client);
        Assert.Empty(_router.Store.Load());
        Assert.DoesNotContain(_router.Igd.Calls, c => c.Action == "DeletePortMapping" && c.Args["NewExternalPort"] == "50001");
    }

    [Fact]
    public async Task Trailheads_own_forward_is_never_taken_by_a_plugin()
    {
        await _router.Mapper.MapAsync(443, 8443, "TCP", CancellationToken.None);
        EdgePort = null;
        Auto = true;

        var status = await _broker.RequestAsync(new PortRequest("gametent", "x", "tcp", 440, 445, true, false), CancellationToken.None);

        Assert.Equal(PortsClient.States.Failed, status.State);
        Assert.Equal(RouterMapper.TrailheadOwner, Assert.Single(_router.Store.Load()).Owner);
    }

    [Fact]
    public async Task The_firewall_rule_is_named_scoped_to_Jellyfin_and_the_range_and_goes_with_the_revoke()
    {
        Auto = true;
        _runner.Answer = c => c.Args.Contains("show") ? new ProcessResult(1, "No rules match the specified criteria.") : new ProcessResult(0, "Ok.");

        await _broker.RequestAsync(Udp(50000, 50009, firewall: true), CancellationToken.None);

        var add = _runner.Ran.Single(c => c.Args.Contains("add"));
        Assert.Contains("protocol=UDP", add.Args);
        Assert.Contains("localport=50000-50009", add.Args);
        Assert.Contains("program=" + Program, add.Args);
        Assert.Contains("profile=private,domain", add.Args);
        Assert.Single(_firewall.Recorded);

        _runner.Answer = _ => new ProcessResult(0, "Ok.");
        await _broker.RevokeAsync("gametent/udp/50000-50009", CancellationToken.None);
        Assert.Contains(_runner.Ran, c => c.Args.Contains("delete") && c.Args.Contains("localport=50000-50009"));
        Assert.Empty(_firewall.Recorded);
    }

    [Fact]
    public async Task Without_a_router_the_answer_is_manual_with_the_steps()
    {
        Auto = true;
        _router.LanAddress = null;

        var status = await _broker.RequestAsync(Udp(50000, 50000), CancellationToken.None);

        Assert.Equal(PortsClient.States.Manual, status.State);
        Assert.Contains("50000", status.ManualInstructions, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_damaged_journal_opens_nothing()
    {
        File.WriteAllText(_folder.File("journal.json"), "{ not json");
        Auto = true;

        var status = await _broker.RequestAsync(Udp(50000, 50000), CancellationToken.None);

        Assert.NotEqual(PortsClient.States.Open, status.State);
        Assert.Empty(_router.Igd.Mappings);
    }

    [Theory]
    [InlineData("", "udp", 50000, 50000)]
    [InlineData("game tent", "udp", 50000, 50000)]
    [InlineData("gametent", "icmp", 50000, 50000)]
    [InlineData("gametent", "udp", 0, 10)]
    [InlineData("gametent", "udp", 50010, 50000)]
    [InlineData("gametent", "udp", 50000, 50100)]
    public async Task A_request_that_isnt_usable_is_refused_and_nothing_is_kept(string plugin, string protocol, int first, int last)
    {
        Auto = true;

        var status = await _broker.RequestAsync(new PortRequest(plugin, "x", protocol, first, last, true, true), CancellationToken.None);

        Assert.Equal(PortsClient.States.Failed, status.State);
        Assert.Empty(_broker.Grants());
        Assert.DoesNotContain(_router.Igd.Calls, c => c.Action == "AddPortMapping");
    }

    [Fact]
    public async Task Forget_all_after_Remove_leaves_no_approval_and_the_toggle_off()
    {
        Auto = true;
        await _broker.RequestAsync(Udp(50000, 50000), CancellationToken.None);
        await _router.Mapper.ReleaseAsync(null, CancellationToken.None);

        _broker.ForgetAll();

        Assert.False(Auto);
        Assert.Empty(_broker.Grants());
        Assert.Equal(PortsClient.States.Pending, (await _broker.RequestAsync(Udp(50000, 50000), CancellationToken.None)).State);
        Assert.Empty(_router.Igd.Mappings);
    }

    private sealed class Runner : IProcessRunner
    {
        internal List<CommandLine> Ran { get; } = new();

        internal Func<CommandLine, ProcessResult> Answer { get; set; } = _ => new ProcessResult(0, string.Empty);

        public Task<ProcessResult> RunAsync(CommandLine command, CancellationToken ct)
        {
            Ran.Add(command);
            return Task.FromResult(Answer(command));
        }
    }
}

public sealed class PluginOwnersTests
{
    [Fact]
    public void An_empty_plugin_list_means_gone()
        => Assert.Equal(OwnerState.Gone, PluginOwners.Of(Array.Empty<(string, PluginStatus)>(), "gametent"));

    [Theory]
    [InlineData(PluginStatus.Active, "Running")]
    [InlineData(PluginStatus.Restart, "Running")]
    [InlineData(PluginStatus.Disabled, "Stopped")]
    [InlineData(PluginStatus.NotSupported, "Stopped")]
    [InlineData(PluginStatus.Deleted, "Gone")]
    public void The_state_follows_Jellyfins_manifest(PluginStatus status, string expected)
        => Assert.Equal(expected, PluginOwners.Of(new[] { ("GameTent", status) }, "gametent").ToString());

    [Fact]
    public void A_superseded_copy_beside_an_active_one_is_running()
        => Assert.Equal(OwnerState.Running, PluginOwners.Of(new[] { ("GameTent", PluginStatus.Superseded), ("GameTent", PluginStatus.Active) }, "gametent"));
}
