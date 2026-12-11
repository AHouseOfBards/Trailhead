using Campground.Shared.Contracts;
using Campground.Shared.Storage;
using Jellyfin.Plugin.Trailhead.Edge;
using Jellyfin.Plugin.Trailhead.Network;
using Jellyfin.Plugin.Trailhead.Settings;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Trailhead.Ports;

/// <summary>Reads Jellyfin's plugin list for <see cref="PortBroker"/> (T28).</summary>
internal static class PluginOwners
{
    /// <summary>
    /// A Campground id is the plugin's name in lower case ("gametent" for GameTent). Jellyfin keeps a disabled plugin's
    /// state in its manifest at once (<c>PluginManager.DisablePlugin</c> → <c>ChangePluginState</c>,
    /// Emby.Server.Implementations/Plugins/PluginManager.cs:340 and :564, v12.4), takes an uninstalled one out of the
    /// list, or marks it <c>Deleted</c> when the files can't go yet (:274). <c>Restart</c> is a memory-only state for a
    /// copy that loads at the next start (MediaBrowser.Model/Plugins/PluginStatus.cs), so it counts as running.
    /// </summary>
    internal static OwnerState Of(IEnumerable<(string Name, PluginStatus Status)> plugins, string pluginId)
    {
        var matches = plugins.Where(p => Simple(p.Name) == pluginId).ToList();
        if (matches.Count == 0 || matches.All(p => p.Status == PluginStatus.Deleted))
        {
            return OwnerState.Gone;
        }

        return matches.Any(p => p.Status is PluginStatus.Active or PluginStatus.Restart) ? OwnerState.Running : OwnerState.Stopped;
    }

    private static string Simple(string? name) => new((name ?? string.Empty).Where(char.IsAsciiLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
}

/// <summary>
/// The port broker for this Jellyfin's lifetime. Built on first use. Its hosted service offers <c>ports.v1</c> once the
/// host has started and sweeps for gone plugins then and every ten minutes; nothing is read or made before that.
/// </summary>
public sealed class PortsServices : IHostedService, IDisposable
{
    internal static readonly TimeSpan SweepEvery = TimeSpan.FromMinutes(10);

    private readonly IServiceProvider? _services;
    private readonly ILogger _logger;
    private readonly object _gate = new();
    private readonly CancellationTokenSource _stopping = new();
    private PortBroker? _broker;
    private Task? _loop;
    private bool _disposed;

    public PortsServices(IServiceProvider services, ILogger<PortsServices> logger)
    {
        _services = services;
        _logger = logger;
    }

    /// <summary>For tests: the broker made elsewhere, on first use.</summary>
    internal PortsServices(Func<PortBroker> broker, ILogger logger)
    {
        _factory = broker;
        _logger = logger;
    }

    private readonly Func<PortBroker>? _factory;

    internal PortBroker Broker
    {
        get
        {
            lock (_gate)
            {
                return _broker ??= _factory?.Invoke() ?? Build(_services!);
            }
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            PortsClient.Provide(
                Campground.Shared.Registry.PluginIds.Trailhead,
                0,
                (r, ct) => Broker.RequestAsync(r, ct),
                (r, ct) => Broker.ReleaseAsync(r, ct),
                (r, ct) => Broker.StatusAsync(r, ct));
            if (_services?.GetService<IHostApplicationLifetime>() is { } lifetime)
            {
                lifetime.ApplicationStarted.Register(() => _loop = Task.Run(() => LoopAsync(_stopping.Token)));
            }
        }
        catch (Exception e)
        {
            // Fail open: other plugins then fall back to their manual instructions.
            _logger.LogWarning("Trailhead couldn't offer port forwards to other plugins ({Error})", e.GetType().Name);
        }

        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _stopping.Cancel();
        if (_loop is { } loop)
        {
            try
            {
                await loop.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Stopping: a sweep that didn't finish runs again at the next start.
            }
        }
    }

    // Registered as itself and as a hosted service, so the container may dispose it twice.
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
            _broker?.Dispose();
        }
    }

    internal async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                // Only when something was ever asked for: an install nobody uses reads no file and asks no router.
                if (HasGrants())
                {
                    await Broker.SweepAsync(ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                _logger.LogWarning("Trailhead's check of plugins holding ports failed ({Error}).", e.GetType().Name);
            }

            try
            {
                await Task.Delay(SweepEvery, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private bool HasGrants()
    {
        lock (_gate)
        {
            if (_broker is not null)
            {
                return _broker.Grants().Count > 0;
            }
        }

        if (_services?.GetService<IApplicationPaths>() is not { } paths)
        {
            return false;
        }

        // Looked for where it would be, without making the folder: nothing is made on disk until a plugin asks.
        var file = Path.Combine(paths.DataPath, "campground", "trailhead", "port-grants.json");
        return File.Exists(file) && Broker.Grants().Count > 0;
    }

    private PortBroker Build(IServiceProvider sp)
    {
        var paths = sp.GetRequiredService<IApplicationPaths>();
        CampgroundPaths.Initialize(paths);
        var router = sp.GetRequiredService<RouterServices>();
        var table = sp.GetRequiredService<PortTable>();
        var plugins = sp.GetService<IPluginManager>();
        return new PortBroker(
            Path.Combine(CampgroundPaths.ForPlugin("trailhead"), "port-grants.json"),
            new PortBrokerHost
            {
                AutoApprove = () => ConfigGate.Read().OpenPortsWithoutAsking,
                SetAutoApprove = on => ConfigGate.Update(c => c.OpenPortsWithoutAsking = on),
                EdgePort = table.EdgePort,
                RecordedForwards = router.RecordedForwards,
                Map = (port, protocol, owner, ct) => router.Mapper.MapAsync(port, port, protocol, ct, owner),
                ReleaseForward = (id, ct) => router.Mapper.ReleaseAsync(id, ct),
                OpenFirewall = (id, span, ct) => router.Firewall.OpenSpanAsync(id, span, ct),
                CloseFirewall = (id, ct) => router.Firewall.CloseAsync(id, ct),
                FirewallRules = () => router.Firewall.Recorded,
                BoundElsewhere = (protocol, port) =>
                {
                    var (held, pid) = PortHolder.Holder(protocol, port);
                    return held && pid != Environment.ProcessId;
                },
                Owner = id => plugins is null
                    ? OwnerState.Running
                    : PluginOwners.Of(plugins.Plugins.Select(p => (p.Name, p.Manifest.Status)), id),
                JellyfinPorts = router.JellyfinPorts,
                Journal = sp.GetRequiredService<Journal>(),
            },
            _logger);
    }
}
