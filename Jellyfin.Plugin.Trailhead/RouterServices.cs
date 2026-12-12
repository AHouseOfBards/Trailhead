using Campground.Shared.Registry;
using Campground.Shared.Storage;
using Jellyfin.Plugin.Trailhead.Network;
using Jellyfin.Plugin.Trailhead.Router;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Trailhead;

/// <summary>What a test may change about how the router side reaches the world. A user can't set any of it.</summary>
internal sealed class RouterOverrides
{
    internal string? DataFolder { get; init; }

    internal IRouterFinder? Finder { get; init; }

    internal INetworkView? View { get; init; }

    internal IFileProbe? Files { get; init; }

    internal IPublicAddressLookup? PublicLookup { get; init; }

    /// <summary>The handler under the router's HTTP client (description and SOAP).</summary>
    internal HttpMessageHandler? RouterHandler { get; init; }

    internal TimeProvider? Time { get; init; }

    internal SemaphoreSlim? RouterLock { get; init; }

    internal IProcessRunner? Runner { get; init; }

    internal Func<FirewallEnvironment>? Firewall { get; init; }

    /// <summary>The admin prompt. Production uses UAC or pkexec only when <see cref="Runner"/> is also the real one.</summary>
    internal IElevatedRunner? Elevated { get; init; }

    /// <summary>
    /// Edge's port, from the one port table (<see cref="Edge.PortTable"/>). Trailhead's forwards and firewall rules
    /// follow it; nothing else keeps a copy of it to drift.
    /// </summary>
    internal Func<int?>? EdgePort { get; init; }

    /// <summary>Windows' firewall rules. Production reads the firewall API only when <see cref="Runner"/> is also the real one.</summary>
    internal IWindowsRuleSource? Rules { get; init; }

    internal TimeSpan? SearchWindow { get; init; }

    /// <summary>Jellyfin's own ports. Production reads them live from Jellyfin (<see cref="Settings.JellyfinOwnPorts"/>).</summary>
    internal Func<Settings.JellyfinPortList>? JellyfinPorts { get; init; }
}

/// <summary>A lease run that also moved Trailhead's forwards and firewall rules after Edge's port.</summary>
internal sealed record EdgeFollowResult(IReadOnlyList<ForwardReport> Forwards, IReadOnlyList<FirewallResult> Firewall);

/// <summary>The last lease run and when it finished. In memory only.</summary>
internal sealed record LastLeaseRun(IReadOnlyList<ForwardReport> Forwards, DateTimeOffset At);

/// <summary>
/// The router side for this Jellyfin's lifetime: the probe, the mapper over the recorded-forwards list, and the host
/// firewall. Built on first use, never at construction, so a broken network can't stop Jellyfin starting.
/// </summary>
public sealed class RouterServices : IDisposable
{
    private static readonly TimeSpan DefaultSearchWindow = TimeSpan.FromSeconds(3);

    private readonly ILogger _logger;
    private readonly RouterOverrides _overrides;
    private readonly IApplicationPaths? _paths;
    private readonly CancellationTokenSource _stopping = new();
    private readonly object _gate = new();
    private HttpClient? _http;
    private PublicAddressLookup? _ownLookup;
    private RouterMapper? _mapper;
    private NetworkProbe? _probe;
    private HostFirewall? _firewall;
    private LastLeaseRun? _last;
    private bool _disposed;

    public RouterServices(IApplicationPaths applicationPaths, ILogger<RouterServices> logger, IServiceProvider services)
        : this(logger, new RouterOverrides { JellyfinPorts = Settings.JellyfinOwnPorts.FromJellyfin(services), EdgePort = () => services.GetService(typeof(Edge.PortTable)) is Edge.PortTable table ? table.EdgePort() : null }, applicationPaths)
    {
    }

    internal RouterServices(ILogger logger, RouterOverrides overrides, IApplicationPaths? paths = null)
    {
        _logger = logger;
        _overrides = overrides;
        _paths = paths;
    }

    /// <summary>Whether anything has been built yet. For tests: construction must do no work.</summary>
    internal bool Built
    {
        get
        {
            lock (_gate)
            {
                return _http is not null;
            }
        }
    }

    internal RouterMapper Mapper
    {
        get
        {
            lock (_gate)
            {
                Ready();
                return _mapper ??= new RouterMapper(Finder(), LanFor, Client, new ForwardsStore(Path.Combine(Folder(), "forwards.json")), Time, RouterLock(), _logger) { JellyfinPorts = JellyfinPorts };
            }
        }
    }

    internal NetworkProbe Probe
    {
        get
        {
            lock (_gate)
            {
                Ready();
                return _probe ??= new NetworkProbe(Finder(), _overrides.PublicLookup ?? (_ownLookup ??= new PublicAddressLookup()), View, Files, Client, _logger) { JellyfinPorts = JellyfinPorts };
            }
        }
    }

    /// <summary>The public-address lookup the probe uses (per family, pinned, with fallbacks). The address sync shares it.</summary>
    internal IPublicAddressLookup PublicLookup
    {
        get
        {
            lock (_gate)
            {
                if (_disposed)
                {
                    throw new OperationCanceledException();
                }

                return _overrides.PublicLookup ?? (_ownLookup ??= new PublicAddressLookup());
            }
        }
    }

    /// <summary>
    /// The router's own WAN address, asked fresh (a search, then GetExternalIPAddress: both reads). Null when no
    /// router answers or it has no WAN address yet. The address sync publishes this when it is public.
    /// </summary>
    internal async Task<System.Net.IPAddress?> RouterWanAsync(CancellationToken ct)
    {
        IRouterFinder finder;
        lock (_gate)
        {
            Ready();
            finder = Finder();
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _stopping.Token);
        var found = await finder.FindAsync(linked.Token).ConfigureAwait(false);
        return found.Device is { } device ? await Client(device.Service).GetExternalAddressAsync(linked.Token).ConfigureAwait(false) : null;
    }

    /// <summary>Jellyfin's own ports here, read live. The broker's refusal and "Close these" both use this one list.</summary>
    internal Func<Settings.JellyfinPortList> JellyfinPorts => _overrides.JellyfinPorts ?? (() => Settings.JellyfinOwnPorts.Defaults);

    /// <summary>The recorded forwards, read from the file; nothing is asked of the router.</summary>
    internal IReadOnlyList<ForwardRecord> RecordedForwards() => new ForwardsStore(Path.Combine(Folder(), "forwards.json")).Load();

    internal HostFirewall Firewall
    {
        get
        {
            lock (_gate)
            {
                Ready();
                return _firewall ??= new HostFirewall(
                    Path.Combine(Folder(), "firewall.json"),
                    _overrides.Runner ?? SystemProcessRunner.Instance,
                    _overrides.Firewall ?? (() => HostFirewall.Detect(Files, View.Interfaces())),
                    Time,
                    _logger,
                    _overrides.Elevated ?? (_overrides.Runner is null ? SystemElevatedRunner.Instance : NoPrompt.Instance),
                    _overrides.Rules ?? (_overrides.Runner is null ? ComWindowsRules.Instance : null));
            }
        }
    }

    internal LastLeaseRun? LastRun => Volatile.Read(ref _last);

    /// <summary>The lease task's work. Never throws except <see cref="OperationCanceledException"/>.</summary>
    internal async Task<IReadOnlyList<ForwardReport>> RenewAsync(CancellationToken ct)
        => (await FollowAsync(false, ct).ConfigureAwait(false)).Forwards;

    /// <summary>
    /// The lease run, with Trailhead's forwards and firewall rules moved to Edge's port when Edge had to take another
    /// one. <paramref name="mayPrompt"/>: the admin pressed Retry, so the admin prompt may appear for the firewall.
    /// Never throws except <see cref="OperationCanceledException"/>.
    /// </summary>
    internal async Task<EdgeFollowResult> FollowAsync(bool mayPrompt, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _stopping.Token);
        var edgePort = ReadEdgePort();
        var reports = await Mapper.RenewAsync(linked.Token, edgePort).ConfigureAwait(false);
        Volatile.Write(ref _last, new LastLeaseRun(reports, Time.GetUtcNow()));

        var firewall = new List<FirewallResult>();
        if (edgePort is { } port)
        {
            foreach (var (id, profiles) in new[] { ("edge", FirewallCommands.PrivateProfiles), ("edge-public", FirewallCommands.PublicProfile) })
            {
                try
                {
                    if (await Firewall.MoveAsync(id, port, mayPrompt, profiles, linked.Token).ConfigureAwait(false) is { } moved)
                    {
                        firewall.Add(moved);
                    }
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    _logger.LogWarning("Trailhead couldn't move its firewall rule to the listener's port ({Error}).", e.GetType().Name);
                    firewall.Add(new FirewallResult(FirewallOutcome.Failed, FirewallCommands.RuleName(id)));
                }
            }
        }

        return new EdgeFollowResult(reports, firewall);
    }

    /// <summary>
    /// The port Edge had to move to, while one of Trailhead's own forwards or firewall rules still names another (or
    /// is part way through moving). Null when everything follows Edge, or Edge has no port.
    /// </summary>
    internal int? EdgeMovedTo()
    {
        if (ReadEdgePort() is not { } port)
        {
            return null;
        }

        var forwards = RecordedForwards().Any(f => f.Owner == RouterMapper.TrailheadOwner && f.State != ForwardStates.Closing && (f.InternalPort != port || f.MovedFrom is not null));
        var rules = Firewall.Recorded.Any(r => r.Id is "edge" or "edge-public" && (r.Port != port || r.MovingTo != 0));
        return forwards || rules ? port : null;
    }

    private int? ReadEdgePort()
    {
        try
        {
            return _overrides.EdgePort?.Invoke();
        }
        catch (Exception e)
        {
            _logger.LogWarning("Trailhead couldn't read its listener's port ({Error}).", e.GetType().Name);
            return null;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _stopping.Cancel();
            _http?.Dispose();
            _ownLookup?.Dispose();
        }
    }

    private TimeProvider Time => _overrides.Time ?? TimeProvider.System;

    private INetworkView View => _overrides.View ?? SystemNetworkView.Instance;

    private IFileProbe Files => _overrides.Files ?? SystemFileProbe.Instance;

    private void Ready()
    {
        if (_disposed)
        {
            throw new OperationCanceledException();
        }

        _http ??= new HttpClient(_overrides.RouterHandler ?? new SocketsHttpHandler
        {
            // The router is on the LAN: a system proxy would send the SOAP calls to the internet instead.
            UseProxy = false,
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            PooledConnectionLifetime = TimeSpan.FromMinutes(1),
        })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
    }

    private IRouterFinder Finder()
        => _overrides.Finder ?? new RouterFinder(_http!, () => RouterFinder.SystemPlans(View), _overrides.SearchWindow ?? DefaultSearchWindow);

    private IgdClient Client(IgdService service) => new(_http!, service);

    private System.Net.IPAddress? LanFor(System.Net.IPAddress router) => LanAddressPicker.Pick(router, View.Interfaces());

    private string Folder()
    {
        if (_overrides.DataFolder is { } folder)
        {
            return folder;
        }

        if (_paths is not null)
        {
            CampgroundPaths.Initialize(_paths);
        }

        return CampgroundPaths.ForPlugin("trailhead");
    }

    // One lock for the router in the whole process, found through the Campground registry. Jellyfin 12 restarts in
    // the same process, and a lock held in this object would let an old copy's task and the new copy's wizard both
    // reach the router at once (FieldGuide hit this).
    private SemaphoreSlim RouterLock()
        => _overrides.RouterLock ?? (SemaphoreSlim)CampgroundRegistry.Section("trailhead.locks").GetOrAdd("router", _ => new SemaphoreSlim(1, 1));
}
