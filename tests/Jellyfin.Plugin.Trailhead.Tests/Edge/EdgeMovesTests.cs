using System.Net;
using System.Net.NetworkInformation;
using Campground.Shared.Registry;
using Campground.Shared.Storage;
using Jellyfin.Plugin.Trailhead.Network;
using Jellyfin.Plugin.Trailhead.Router;
using Jellyfin.Plugin.Trailhead.TestSupport;
using Jellyfin.Plugin.Trailhead.Tests.Acme;
using Jellyfin.Plugin.Trailhead.Wizard;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Jellyfin.Plugin.Trailhead.Tests.Edge;

/// <summary>
/// Edge had to take another port at start (another program got its old one first). The router forward and the
/// firewall rule must follow it. Run through the real EdgeService and its port table, the real RouterServices,
/// RouterMapper and finder against a FakeIgd, and HostFirewall over a fake netsh and a fake firewall API.
/// </summary>
[Collection(RegistryCollection.Name)]
public sealed class EdgeMovesTests : IAsyncLifetime
{
    private const string Program = @"C:\Program Files\Jellyfin\Server\jellyfin.exe";
    private const string Netsh = @"C:\Windows\system32\netsh.exe";
    private const string Lan = "192.168.1.50";

    private readonly TempFolder _folder = new();
    private readonly HttpClient _http = new();
    private readonly WindowsFirewall _windows = new();
    private EdgeRig _rig = null!;
    private FakeIgd _igd = null!;
    private RouterServices _router = null!;
    private int[] _ports = Array.Empty<int>();

    public async Task InitializeAsync()
    {
        CampgroundPaths.OverrideForTests(_folder.File("campground"));
        _rig = await EdgeRig.StartAsync();
        _igd = await FakeIgd.StartAsync();
        _ports = FreePorts.Take(2);
    }

    public async Task DisposeAsync()
    {
        _router?.Dispose();
        await _rig.DisposeAsync();
        await _igd.DisposeAsync();
        _http.Dispose();
        _folder.Dispose();
        CampgroundLifetime.ResetForTests();
    }

    private void Router(bool elevated, bool desktop = true)
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero));
        _igd.Clock = () => time.GetUtcNow();
        _router = new RouterServices(new ListLogger(), new RouterOverrides
        {
            DataFolder = _folder.Path,
            Finder = new OnLan(new RouterFinder(_http, () => new[] { _igd.Plan }, TimeSpan.FromMilliseconds(700))),
            View = new View(),
            Time = time,
            RouterLock = new SemaphoreSlim(1, 1),
            Runner = _windows,
            Elevated = _windows,
            Rules = _windows,
            Firewall = () => new FirewallEnvironment(HostOs.Windows, new Privilege(elevated, elevated, true), false, LinuxFirewall.None, Netsh, Program, desktop),
            EdgePort = _rig.Ports.EdgePort,
        });
    }

    /// <summary>What setup leaves: Edge on the first port, 443 forwarded to it, and the firewall rule for it.</summary>
    private async Task SetUpOnFirstPortAsync()
    {
        _rig.Ports.ReserveEdge(_ports[0]);
        var mapped = await _router.Mapper.MapAsync(443, _ports[0], "TCP", CancellationToken.None);
        Assert.Equal(MapOutcome.Mapped, mapped.Outcome);
        _windows.Rules["Trailhead edge"] = _ports[0];
        await _router.Firewall.OpenAsync("edge", _ports[0], false, CancellationToken.None);
        Assert.Equal(_ports[0], Assert.Single(_router.Firewall.Recorded).Port);
    }

    /// <summary>A reboot where another program takes the first port before Jellyfin: Edge binds the second.</summary>
    private async Task<System.Net.Sockets.Socket> RebootWithFirstPortTakenAsync()
    {
        var squatter = FreePorts.Hold(_ports[0]);
        var edge = await _rig.StartEdgeAsync(_rig.Options(_ports));
        Assert.Equal(_ports[1], edge.Port);
        Assert.Equal(_ports[1], _rig.Ports.EdgePort());
        return squatter;
    }

    private FakeMapping Mapping443() => Assert.Single(_igd.Mappings, m => m.External == 443);

    [Fact]
    public async Task The_lease_run_moves_the_router_forward_and_the_firewall_rule_to_Edges_new_port()
    {
        Router(elevated: true);
        await SetUpOnFirstPortAsync();
        using var squatter = await RebootWithFirstPortTakenAsync();
        Assert.Equal(_ports[1], _router.EdgeMovedTo());

        await _router.RenewAsync(CancellationToken.None);

        var mapping = Mapping443();
        Assert.Equal(_ports[1], mapping.Internal);
        Assert.Equal(Lan, mapping.Client);
        Assert.DoesNotContain(_igd.Mappings, m => m.Internal == _ports[0]);
        var record = Assert.Single(_router.RecordedForwards());
        Assert.Equal(443, record.ExternalPort);
        Assert.Equal(_ports[1], record.InternalPort);
        Assert.Null(record.MovedFrom);
        Assert.Equal(_ports[1], _windows.Rules["Trailhead edge"]);
        var rule = Assert.Single(_router.Firewall.Recorded);
        Assert.Equal(_ports[1], rule.Port);
        Assert.Equal(0, rule.MovingTo);
        Assert.Null(_router.EdgeMovedTo());

        // Nothing else holds a copy: the guide, the status page and the broker read the same table.
        Assert.Equal(_ports[1], _rig.Ports.EdgePort());
    }

    [Fact]
    public async Task The_forward_is_recorded_with_both_ports_before_the_router_is_asked()
    {
        Router(elevated: true);
        await SetUpOnFirstPortAsync();
        using var squatter = await RebootWithFirstPortTakenAsync();
        ForwardRecord? seenAtDelete = null;
        _igd.OnDelete = () => seenAtDelete = _router.RecordedForwards().Single();

        await _router.RenewAsync(CancellationToken.None);

        Assert.NotNull(seenAtDelete);
        Assert.Equal(_ports[1], seenAtDelete!.InternalPort);
        Assert.Equal(_ports[0], seenAtDelete.MovedFrom);
    }

    [Fact]
    public async Task A_router_that_refuses_the_change_raises_one_attention_item_with_Retry_and_Retry_fixes_it()
    {
        Router(elevated: true);
        await SetUpOnFirstPortAsync();
        using var squatter = await RebootWithFirstPortTakenAsync();
        _igd.DeleteRefusedWith = 501;

        var reports = await _router.RenewAsync(CancellationToken.None);

        var report = Assert.Single(reports);
        Assert.True(report.Fault);
        Assert.Equal(_ports[0], Mapping443().Internal);
        Assert.Equal(_ports[1], _router.EdgeMovedTo());
        var items = Attention.Build(null, new Dictionary<string, string>(), 443, false, new AttentionFacts { EdgeMovedTo = _router.EdgeMovedTo() });
        var item = Assert.Single(items, i => i.Id == "edge_moved");
        Assert.Same(item, items[0]);
        Assert.Equal(AttentionFixes.FollowEdge, item.Fix);
        Assert.Equal(_ports[1].ToString(System.Globalization.CultureInfo.InvariantCulture), item.Values!["port"]);

        _igd.DeleteRefusedWith = null;
        var retried = await _router.FollowAsync(true, CancellationToken.None);

        Assert.False(Assert.Single(retried.Forwards).Fault);
        Assert.Equal(_ports[1], Mapping443().Internal);
        Assert.Null(_router.EdgeMovedTo());
        Assert.DoesNotContain(Attention.Build(null, new Dictionary<string, string>(), 443, false, new AttentionFacts { EdgeMovedTo = _router.EdgeMovedTo() }), i => i.Id == "edge_moved");
    }

    [Fact]
    public async Task Without_admin_rights_the_lease_run_never_prompts_and_Retry_moves_the_rule_with_one_prompt()
    {
        Router(elevated: false);
        await SetUpOnFirstPortAsync();
        using var squatter = await RebootWithFirstPortTakenAsync();

        var background = await _router.FollowAsync(false, CancellationToken.None);

        Assert.Empty(_windows.Asked);
        Assert.Equal(FirewallOutcome.Manual, Assert.Single(background.Firewall).Outcome);
        Assert.Equal(_ports[1], Mapping443().Internal);
        Assert.Equal(_ports[0], _windows.Rules["Trailhead edge"]);
        Assert.Equal(_ports[1], Assert.Single(_router.Firewall.Recorded).MovingTo);
        Assert.Equal(_ports[1], _router.EdgeMovedTo());

        var retried = await _router.FollowAsync(true, CancellationToken.None);

        var asked = Assert.Single(_windows.Asked);
        Assert.Equal(new[] { "advfirewall", "firewall", "set", "rule", "name=Trailhead edge", "dir=in", "new", "localport=" + _ports[1] }, asked.Args);
        Assert.Equal(FirewallOutcome.Added, Assert.Single(retried.Firewall).Outcome);
        Assert.Equal(_ports[1], _windows.Rules["Trailhead edge"]);
        Assert.Null(_router.EdgeMovedTo());
    }

    [Fact]
    public async Task A_declined_prompt_keeps_the_item_and_Remove_still_deletes_the_rule_by_its_name()
    {
        Router(elevated: false);
        await SetUpOnFirstPortAsync();
        using var squatter = await RebootWithFirstPortTakenAsync();
        _windows.Decline = true;

        var retried = await _router.FollowAsync(true, CancellationToken.None);

        Assert.Equal(FirewallOutcome.Declined, Assert.Single(retried.Firewall).Outcome);
        Assert.Equal(_ports[1], _router.EdgeMovedTo());

        _windows.Decline = false;
        await _router.Firewall.CloseAllAsync(CancellationToken.None);

        Assert.Empty(_windows.Rules);
        Assert.Contains(_windows.Asked, c => c.Args.SequenceEqual(new[] { "advfirewall", "firewall", "delete", "rule", "name=Trailhead edge", "dir=in" }));
        Assert.Empty(_router.Firewall.Recorded);
    }

    [Fact]
    public async Task A_move_cut_off_after_it_was_recorded_is_still_released_by_Remove()
    {
        Router(elevated: true);
        await SetUpOnFirstPortAsync();
        var record = Assert.Single(_router.RecordedForwards());
        new ForwardsStore(Path.Combine(_folder.Path, "forwards.json")).Put(record with { InternalPort = _ports[1], MovedFrom = _ports[0] });

        var released = await _router.Mapper.ReleaseAsync(null, CancellationToken.None);

        Assert.Equal(ForwardOutcome.Released, Assert.Single(released).Outcome);
        Assert.Empty(_igd.Mappings);
        Assert.Empty(_router.RecordedForwards());
    }

    [Fact]
    public async Task With_Edge_on_its_recorded_port_the_lease_run_moves_nothing()
    {
        Router(elevated: true);
        await SetUpOnFirstPortAsync();
        await _rig.StartEdgeAsync(_rig.Options(_ports));
        Assert.Equal(_ports[0], _rig.Ports.EdgePort());

        await _router.RenewAsync(CancellationToken.None);

        Assert.Equal(0, _igd.Deletes);
        Assert.Equal(_ports[0], Mapping443().Internal);
        Assert.DoesNotContain(_windows.Ran, c => c.Args.Contains("set"));
        Assert.Null(_router.EdgeMovedTo());
    }

    /// <summary>netsh, the admin prompt and the firewall API over one table of Trailhead's rules (name to port).</summary>
    private sealed class WindowsFirewall : IProcessRunner, IElevatedRunner, IWindowsRuleSource
    {
        internal Dictionary<string, int> Rules { get; } = new(StringComparer.Ordinal);

        internal List<CommandLine> Ran { get; } = new();

        internal List<CommandLine> Asked { get; } = new();

        internal bool Decline { get; set; }

        public Task<ProcessResult> RunAsync(CommandLine command, CancellationToken ct)
        {
            Ran.Add(command);
            return Task.FromResult(Apply(command));
        }

        public Task<ElevatedResult> RunElevatedAsync(CommandLine command, string? prompter, CancellationToken ct)
        {
            Asked.Add(command);
            if (Decline)
            {
                return Task.FromResult(new ElevatedResult(PromptOutcome.Declined));
            }

            Apply(command);
            return Task.FromResult(new ElevatedResult(PromptOutcome.Ran));
        }

        public Task<IReadOnlyList<WindowsRule>?> ReadAsync(CancellationToken ct)
            => Task.FromResult<IReadOnlyList<WindowsRule>?>(Rules.Select(r => new WindowsRule(r.Key, true, 1, 1, 6, 3, Program, r.Value.ToString(System.Globalization.CultureInfo.InvariantCulture))).ToList());

        private ProcessResult Apply(CommandLine c)
        {
            string Value(string key) => c.Args.LastOrDefault(a => a.StartsWith(key + "=", StringComparison.Ordinal))?[(key.Length + 1)..] ?? string.Empty;
            var name = Value("name");
            switch (c.Args[2])
            {
                case "show":
                    return new ProcessResult(Rules.ContainsKey(name) ? 0 : 1, string.Empty);
                case "add":
                    Rules[name] = int.Parse(Value("localport"), System.Globalization.CultureInfo.InvariantCulture);
                    return new ProcessResult(0, "Ok.");
                case "set":
                    if (!Rules.ContainsKey(name))
                    {
                        return new ProcessResult(1, string.Empty);
                    }

                    Rules[name] = int.Parse(Value("localport"), System.Globalization.CultureInfo.InvariantCulture);
                    return new ProcessResult(0, "Ok.");
                case "delete":
                    var port = Value("localport");
                    if (Rules.TryGetValue(name, out var held) && (port.Length == 0 || port == held.ToString(System.Globalization.CultureInfo.InvariantCulture)))
                    {
                        Rules.Remove(name);
                        return new ProcessResult(0, "Ok.");
                    }

                    return new ProcessResult(1, "No rules match the specified criteria.");
                default:
                    return new ProcessResult(1, string.Empty);
            }
        }
    }

    private sealed class OnLan : IRouterFinder
    {
        private readonly IRouterFinder _inner;

        internal OnLan(IRouterFinder inner) => _inner = inner;

        public async Task<RouterSearchResult> FindAsync(CancellationToken ct)
        {
            var found = await _inner.FindAsync(ct);
            return found.Device is null ? found : found with { Device = found.Device with { Address = IPAddress.Parse("192.168.1.1") } };
        }
    }

    private sealed class View : INetworkView
    {
        public IReadOnlyList<Nic> Interfaces() => new[]
        {
            new Nic("{b}", "Ethernet", "Realtek", NetworkInterfaceType.Ethernet, true, new[] { new NicAddress(IPAddress.Parse(Lan), 24) }, new[] { IPAddress.Parse("192.168.1.1") }),
        };
    }
}
