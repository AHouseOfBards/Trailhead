using System.Net;
using System.Text.Json;
using Jellyfin.Plugin.Trailhead.Acme;
using Jellyfin.Plugin.Trailhead.Configuration;
using Jellyfin.Plugin.Trailhead.Dns;
using Jellyfin.Plugin.Trailhead.Edge;
using Jellyfin.Plugin.Trailhead.Health;
using Jellyfin.Plugin.Trailhead.Network;
using Jellyfin.Plugin.Trailhead.Router;
using Jellyfin.Plugin.Trailhead.Settings;
using Jellyfin.Plugin.Trailhead.TestSupport;
using Jellyfin.Plugin.Trailhead.Tests.Acme;
using Jellyfin.Plugin.Trailhead.Tests.Router;
using Jellyfin.Plugin.Trailhead.Tests.Settings;
using Jellyfin.Plugin.Trailhead.Wizard;
using MediaBrowser.Common.Net;

namespace Jellyfin.Plugin.Trailhead.Tests.Wizard;

/// <summary>An outside checker that answers per port, and counts.</summary>
internal sealed class ScriptedOutside : IOutsideCheck
{
    internal Dictionary<int, OutsideState> ByPort { get; } = new();

    internal List<int> Asked { get; } = new();

    /// <summary>Runs as each check is asked, so a test can see what the world looked like then (the name's address).</summary>
    internal Action? During { get; set; }

    public Task<OutsideResult> CheckAsync(string host, int port, CancellationToken ct)
    {
        During?.Invoke();
        Asked.Add(port);
        return Task.FromResult(new OutsideResult(ByPort.GetValueOrDefault(port, OutsideState.NotChecked)));
    }
}

internal sealed class CountingRestart : IJellyfinRestart
{
    internal int Count { get; private set; }

    internal bool Refuse { get; set; }

    public bool Restart()
    {
        Count++;
        return !Refuse;
    }
}

/// <summary>
/// The runner against real parts where they matter: Jellyfin's network settings through the real
/// <see cref="JellyfinNetwork"/> on a network.xml, the real journal and progress files, and the router through the real
/// <see cref="RouterMapper"/> on <see cref="FakeIgd"/> (SSDP and SOAP on sockets). The certificate, Edge's gate, the
/// probe and the restart are fakes with counters. <see cref="NewStart"/> is a new Jellyfin start: new progress and
/// runner copies over the same files, and the restart's effect (Known proxies in effect) applied.
/// </summary>
internal sealed class RunnerRig : IAsyncDisposable
{
    internal const string Host = "trailhead-test.example.com";

    private readonly TempFolder _folder = new();

    private RunnerRig(RouterRig router, FakeDynu dynu, NetworkConfiguration start)
    {
        Router = router;
        Dynu = dynu;
        DomainId = dynu.AddDomain(Host);
        Network = new NetworkRig(start);
        Config = new PluginConfiguration { DynuKey = "cg1:sealed", Hostname = Host };
        Progress = NewProgress();
        Runner = NewRunner();
    }

    internal RouterRig Router { get; }

    /// <summary>Dynu, on a real socket, behind the real <see cref="AddressSync"/> setup runs.</summary>
    internal FakeDynu Dynu { get; }

    internal long DomainId { get; }

    /// <summary>The A record's address as Dynu holds it now; empty when there is none.</summary>
    internal string HeldV4 => Dynu.Held(DomainId)["ipv4Address"]?.GetValue<string>() ?? string.Empty;

    /// <summary>What the address services see. A VPN on the server makes it differ from the router's WAN.</summary>
    internal Jellyfin.Plugin.Trailhead.Tests.Health.FixedLookup Lookup { get; } = new() { V4 = IPAddress.Parse("203.0.113.7") };

    /// <summary>
    /// The router's WAN for the address sync. A fixed answer by default, so tests that count the router's calls
    /// still see only the mapper's; <see cref="UseRealRouter"/> asks FakeIgd instead.
    /// </summary>
    internal IPAddress? RouterWan { get; set; } = IPAddress.Parse("203.0.113.7");

    /// <summary>The real <see cref="NetworkProbe"/> and the sync's router question both go to FakeIgd.</summary>
    internal bool UseRealRouter { get; set; }

    internal NetworkRig Network { get; }

    internal PluginConfiguration Config { get; }

    internal SetupProgress Progress { get; private set; }

    internal SetupRunner Runner { get; private set; }

    internal ListLogger Log { get; } = new();

    internal CountingRestart Restart { get; } = new();

    internal ScriptedOutside Outside { get; } = new();

    internal PhoneTestState? Phone { get; set; }

    /// <summary>What each health run after setup was handed: setup's own outside answer.</summary>
    internal List<OutsideResult> Ended { get; } = new();

    internal NatKind Nat { get; set; } = NatKind.Direct;

    internal ContainerNetwork Container { get; set; } = ContainerNetwork.None;

    internal NetworkProfile Profile { get; set; } = NetworkProfile.Private;

    internal bool ProbeThrows { get; set; }

    internal List<string> AdminProxies { get; } = new();

    internal List<(IPAddress Source, bool Trusted, long Count)> Forwarders { get; } = new();

    internal bool? AdminWithoutPassword { get; set; } = false;

    internal int CertificateOrders { get; private set; }

    internal bool HasCertificate { get; set; }

    internal bool CertificateOrderFails { get; set; }

    /// <summary>Why the failed order's DNS wait gave up, when it did.</summary>
    internal Jellyfin.Plugin.Trailhead.Dns.DnsWaitCause? CertificateDnsCause { get; set; }

    internal int EdgeStarts { get; private set; }

    /// <summary>Edge couldn't start (every port taken): not running, and no gate to ask.</summary>
    internal bool EdgeFails { get; set; }

    internal int FirewallOpens { get; private set; }

    /// <summary>Jellyfin has restarted since Known proxies was written: the live options are rebuilt from the file.</summary>
    internal bool Restarted { get; private set; }

    /// <summary>Called after each recorded step; set it to interrupt.</summary>
    internal Action<SetupStep>? AfterStep { get; set; }

    internal static async Task<RunnerRig> StartAsync(NetworkConfiguration? start = null)
        => new(await RouterRig.StartAsync(), await FakeDynu.StartAsync(), start ?? new NetworkConfiguration());

    /// <summary>A new Jellyfin start: Known proxies as saved is now in effect, and new copies read the same files.</summary>
    internal void NewStart()
    {
        Runner.Dispose();
        Restarted = Restart.Count > 0 || Restarted;
        Progress = NewProgress();
        Runner = NewRunner();
    }

    internal async Task<RunnerSnapshot> RunAsync() => await Runner.RunToStopAsync();

    /// <summary>Runs, and after a restart starts again and runs on, until setup stops for good.</summary>
    internal async Task<RunnerSnapshot> RunThroughAsync(int maxStarts = 6)
    {
        var snap = await RunAsync();
        for (var i = 0; i < maxStarts && snap.State == RunnerStates.Restarting; i++)
        {
            NewStart();
            snap = await RunAsync();
        }

        return snap;
    }

    /// <summary>Everything outside the runner a run leaves behind, to compare two runs. Never empty after a full run.</summary>
    internal string Footprint()
    {
        var journal = Network.Journal.Entries().Select(e => e.Kind + "|" + e.Key + "|" + Json(e.Before) + "|" + Json(e.Written)).Order();
        var forwards = Router.Store.Load().Select(f => f.ExternalPort + "->" + f.InternalPort + ":" + f.State).Order();
        var mappings = Router.Igd.Mappings.Select(m => m.External + "->" + m.Internal).Order();
        var xml = Network.Config.ReadFile();
        return string.Join("\n", new[]
        {
            "journal:" + string.Join(";", journal),
            "forwards:" + string.Join(";", forwards),
            "mappings:" + string.Join(";", mappings),
            "proxies:" + string.Join(",", xml.KnownProxies),
            "published:" + string.Join(",", xml.PublishedServerUriBySubnet),
            "remote:" + xml.EnableRemoteAccess,
            "outcome:" + Progress.Read().Outcome?.State + "/" + Progress.Read().Outcome?.Reason,
        });
    }

    public async ValueTask DisposeAsync()
    {
        Runner.Dispose();
        await Router.DisposeAsync();
        await Dynu.DisposeAsync();
        Network.Dispose();
        _folder.Dispose();
    }

    private static string Json(JsonElement? e) => e is { } v ? v.GetRawText() : "null";

    private SetupProgress NewProgress() => new(() => _folder.File("setup.json"), () => Config);

    private readonly SemaphoreSlim _dnsLock = new(1, 1);

    /// <summary>The real address sync over FakeDynu, as the plugin wires it (one state file, one DNS lock).</summary>
    private AddressSync Sync() => new(
        () => Config,
        sealedKey => sealedKey == "cg1:sealed" ? FakeDynu.Key : null,
        key => DynuClient.Create(key, Log, TimeProvider.System, Dynu.BaseUrl, new DynuClientOptions { MaxAttempts = 2, BackoffBase = TimeSpan.FromMilliseconds(1), RequestTimeout = TimeSpan.FromSeconds(10) }),
        Lookup,
        _folder.File("address.json"),
        new PublicAddressWatch(),
        _dnsLock,
        TimeProvider.System,
        Log)
    {
        RouterWan = UseRealRouter
            ? async ct => (await Router.Finder.FindAsync(ct)).Device is { } d ? await new IgdClient(Router.Http, d.Service).GetExternalAddressAsync(ct) : null
            : _ => Task.FromResult(RouterWan),
    };

    private NetworkProbe RealProbe() => new(Router.Finder, Lookup, new NoInterfaces(), new NoFiles(), s => new IgdClient(Router.Http, s), Log);

    private sealed class NoInterfaces : INetworkView
    {
        public IReadOnlyList<Nic> Interfaces() => Array.Empty<Nic>();
    }

    private sealed class NoFiles : IFileProbe
    {
        public bool Exists(string path) => false;

        public string? ReadText(string path) => null;
    }

    private SetupRunner NewRunner()
    {
        var progress = Progress;
        return new SetupRunner(
            new RunnerEnvironment
            {
                Config = () => Config,
                UpdateConfig = change => change(Config),
                Progress = progress,
                Journal = Network.Journal,
                Probe = ct => ProbeThrows
                    ? throw new InvalidOperationException("probe broke")
                    : UseRealRouter ? RealProbe().RunAsync(new[] { 8443, 443 }, ct) : Task.FromResult(new ProbeReport(
                        RouterStatus.Found, "FakeRouter Inc.", "FR-1000", null, IPAddress.Parse(RouterRig.Lan), IPAddress.Parse("203.0.113.7"),
                        new PublicAddresses(IPAddress.Parse("203.0.113.7"), null), Nat, Container, Profile, new Privilege(false, false, false),
                        new[] { new PortState(8443, true, null, null), new PortState(443, true, null, null) })),
                SyncAddress = ct => Sync().RunAsync(ct),
                CheckInputs = new CheckInputs
                {
                    AdminKnownProxies = () => AdminProxies,
                    AdminPublishedUrls = () => Array.Empty<string>(),
                    Forwarders = () => Forwarders,
                    PasswordlessAdmins = () => AdminWithoutPassword switch { null => null, true => new[] { "admin" }, false => Array.Empty<string>() },
                },
                HasUsableCertificate = _ => HasCertificate,
                RenewCertificate = _ =>
                {
                    CertificateOrders++;
                    if (CertificateOrderFails)
                    {
                        return Task.FromResult(new RenewalReport(RenewalState.Ran, string.Empty, new ReconcileResult(ReconcileOutcome.Failed, null, null, null, CertificateDnsCause)));
                    }

                    HasCertificate = true;
                    return Task.FromResult(new RenewalReport(RenewalState.Ran, string.Empty, new ReconcileResult(ReconcileOutcome.Issued, null, null, null)));
                },
                StartEdge = _ =>
                {
                    EdgeStarts++;
                    return Task.CompletedTask;
                },
                EdgePort = () => 8443,
                EdgeRunning = () => !EdgeFails,
                EdgeNotRunning = () => EdgeFails ? "no_free_port" : string.Empty,
                CheckGate = _ => Task.FromResult<GateState?>(EdgeFails ? null : GateOpen()
                    ? new GateState(true, "open", DateTimeOffset.UtcNow)
                    : new GateState(false, GateReasons.Checking, DateTimeOffset.UtcNow)),
                Forwarding = () => IPAddress.Loopback,
                ApplyNetwork = Network.Network.ApplyAsync,
                ApplyOne = Network.Network.ApplyOneAsync,
                Restart = Restart,
                Live = () => new[] { new LiveItem("playback", "someone", "A film", "Jellyfin Web", false) },
                Map = (e, i, ct) => Router.Mapper.MapAsync(e, i, "TCP", ct),
                Release = (id, ct) => Router.Mapper.ReleaseAsync(id, ct),
                Forwards = () => Router.Store.Load(),
                OpenFirewall = (port, _, _) =>
                {
                    FirewallOpens++;
                    return Task.FromResult(new FirewallResult(FirewallOutcome.Manual, "Trailhead edge", "netsh advfirewall firewall add rule name=\"Trailhead edge\""));
                },
                Outside = Outside,
                Phone = () => Phone,
                Ended = (result, _) =>
                {
                    Ended.Add(result);
                    return Task.CompletedTask;
                },
                RestartNotice = TimeSpan.Zero,
                GateTimeout = TimeSpan.FromMilliseconds(300),
                GatePoll = TimeSpan.FromMilliseconds(20),
                NewForwardWait = TimeSpan.Zero,
                AfterStep = s => AfterStep?.Invoke(s),
            },
            Log);
    }

    // The gate: open only once Known proxies holds the forwarding address and a restart has put it in effect.
    internal bool GateShut { get; set; }

    private bool GateOpen() => !GateShut && Restarted && Network.Config.ReadFile().KnownProxies.Contains("127.0.0.1");
}
