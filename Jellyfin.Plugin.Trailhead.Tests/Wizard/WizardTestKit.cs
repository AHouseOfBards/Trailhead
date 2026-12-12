using System.Net;
using System.Text.Json;
using Jellyfin.Plugin.Trailhead.Acme;
using Jellyfin.Plugin.Trailhead.Configuration;
using Jellyfin.Plugin.Trailhead.Edge;
using Jellyfin.Plugin.Trailhead.Health;
using Jellyfin.Plugin.Trailhead.Network;
using Jellyfin.Plugin.Trailhead.Router;
using Jellyfin.Plugin.Trailhead.Settings;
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

    public Task<OutsideResult> CheckAsync(string host, int port, CancellationToken ct)
    {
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

    private RunnerRig(RouterRig router, NetworkConfiguration start)
    {
        Router = router;
        Network = new NetworkRig(start);
        Config = new PluginConfiguration { DynuKey = "cg1:sealed", Hostname = Host };
        Progress = NewProgress();
        Runner = NewRunner();
    }

    internal RouterRig Router { get; }

    internal NetworkRig Network { get; }

    internal PluginConfiguration Config { get; }

    internal SetupProgress Progress { get; private set; }

    internal SetupRunner Runner { get; private set; }

    internal ListLogger Log { get; } = new();

    internal CountingRestart Restart { get; } = new();

    internal ScriptedOutside Outside { get; } = new();

    internal PhoneTestState? Phone { get; set; }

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
        => new(await RouterRig.StartAsync(), start ?? new NetworkConfiguration());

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
        Network.Dispose();
        _folder.Dispose();
    }

    private static string Json(JsonElement? e) => e is { } v ? v.GetRawText() : "null";

    private SetupProgress NewProgress() => new(() => _folder.File("setup.json"), () => Config);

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
                Probe = _ => ProbeThrows
                    ? throw new InvalidOperationException("probe broke")
                    : Task.FromResult(new ProbeReport(
                        RouterStatus.Found, "FakeRouter Inc.", "FR-1000", null, IPAddress.Parse(RouterRig.Lan), IPAddress.Parse("203.0.113.7"),
                        new PublicAddresses(IPAddress.Parse("203.0.113.7"), null), Nat, Container, Profile, new Privilege(false, false, false),
                        new[] { new PortState(8443, true, null, null), new PortState(443, true, null, null) })),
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
                RestartNotice = TimeSpan.Zero,
                GateTimeout = TimeSpan.FromMilliseconds(300),
                GatePoll = TimeSpan.FromMilliseconds(20),
                AfterStep = s => AfterStep?.Invoke(s),
            },
            Log);
    }

    // The gate: open only once Known proxies holds the forwarding address and a restart has put it in effect.
    internal bool GateShut { get; set; }

    private bool GateOpen() => !GateShut && Restarted && Network.Config.ReadFile().KnownProxies.Contains("127.0.0.1");
}
