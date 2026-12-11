using System.Net;
using System.Security.Cryptography.X509Certificates;
using Campground.Shared.Security;
using Campground.Shared.Storage;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Trailhead.Acme;
using Jellyfin.Plugin.Trailhead.Configuration;
using Jellyfin.Plugin.Trailhead.Dns;
using Jellyfin.Plugin.Trailhead.Edge;
using Jellyfin.Plugin.Trailhead.Health;
using Jellyfin.Plugin.Trailhead.Network;
using Jellyfin.Plugin.Trailhead.Settings;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Jellyfin.Plugin.Trailhead.Wizard;

/// <summary>Deletes a Dynu name by its text: finds its id on the account, then deletes it (T11).</summary>
internal static class NameDeletion
{
    internal static async Task<string> DeleteAsync(DynuClient dynu, string name, CancellationToken ct)
    {
        var domains = await dynu.ListDomainsAsync(ct).ConfigureAwait(false);
        var found = domains.FirstOrDefault(d => string.Equals(d.Name.TrimEnd('.'), name, StringComparison.OrdinalIgnoreCase));
        if (found is null)
        {
            return NameDeleteOutcomes.AlreadyGone;
        }

        await dynu.DeleteDomainAsync(found.Id, ct).ConfigureAwait(false);
        return NameDeleteOutcomes.Deleted;
    }
}

/// <summary>
/// The uninstall hook's way in (T24). <c>Plugin.OnUninstalling</c> is called on the uninstall request's thread
/// (Emby.Server.Implementations/Updates/InstallationManager.cs:401, v12.4) and the plugin instance has no service
/// provider, so the running services leave their undo here when they start.
/// </summary>
internal static class UninstallHook
{
    private static (Func<CancellationToken, Task<IReadOnlyList<RemovePart>>> Undo, ILogger Logger)? _hook;

    internal static void Set(Func<CancellationToken, Task<IReadOnlyList<RemovePart>>> undo, ILogger logger) => _hook = (undo, logger);

    internal static void Clear() => _hook = null;

    /// <summary>
    /// Runs the full undo and waits for it, at most <paramref name="limit"/>, then logs what is left. Jellyfin can't be
    /// restarted from here, so Known proxies stays in effect until the restart Jellyfin asks for after an uninstall;
    /// whatever couldn't be undone stays in the journal and the forwards list, where a reinstalled Trailhead's Remove
    /// finds it. Never throws.
    /// </summary>
    internal static IReadOnlyList<RemovePart>? Uninstalling(TimeSpan limit)
    {
        if (_hook is not { } hook)
        {
            return null;
        }

        IReadOnlyList<RemovePart>? parts = null;
        try
        {
            using var cts = new CancellationTokenSource(limit);

            // On a pool thread: the request thread may have a context that would deadlock a blocking wait.
            var task = Task.Run(() => hook.Undo(cts.Token));
            parts = task.Wait(limit) ? task.Result : null;
        }
        catch (Exception e)
        {
            hook.Logger.LogWarning("Trailhead's uninstall undo failed ({Error})", e.GetType().Name);
        }

        if (parts is null)
        {
            hook.Logger.LogWarning("Trailhead was uninstalled before its undo finished. Its journal is kept: reinstall Trailhead and use Remove to finish, then restart Jellyfin.");
            return null;
        }

        var left = parts.Where(p => p.Outcome is PartOutcomes.Failed or PartOutcomes.Partly).Select(p => p.Part).ToList();
        if (left.Count == 0)
        {
            hook.Logger.LogWarning("Trailhead was uninstalled and undid its changes. Restart Jellyfin so it stops trusting Trailhead's proxy address.");
        }
        else
        {
            hook.Logger.LogWarning("Trailhead was uninstalled but couldn't undo: {Left}. They are kept in its journal: reinstall Trailhead and use Remove to finish, then restart Jellyfin.", string.Join(", ", left));
        }

        return parts;
    }
}

/// <summary>
/// The setup runner and Remove for this Jellyfin's lifetime, built from Jellyfin's services on first use (nothing at
/// construction: do no harm (a)). Also the hosted service that continues setup after its own restart (T29, T39) and
/// leaves the uninstall undo (T24).
/// </summary>
public sealed class WizardServices : IHostedService, IDisposable
{
    private readonly IServiceProvider? _services;
    private readonly ILogger _logger;
    private readonly object _gate = new();
    private readonly Func<SetupRunner>? _runnerFactory;
    private readonly Func<Remover>? _removerFactory;
    private SetupRunner? _runner;
    private Remover? _remover;
    private CheckHostClient? _checkHost;
    private bool _disposed;

    public WizardServices(IServiceProvider services, ILogger<WizardServices> logger)
    {
        _services = services;
        _logger = logger;
    }

    /// <summary>For tests: the parts made elsewhere.</summary>
    internal WizardServices(ILogger logger, Func<SetupRunner> runner, Func<Remover> remover, Journal? journal = null, Func<StatusInputs>? status = null, Func<CancellationToken, Task<FirewallResult?>>? allowOnPublic = null)
    {
        _logger = logger;
        _runnerFactory = runner;
        _removerFactory = remover;
        _journal = journal;
        _statusFactory = status;
        _allowOnPublic = allowOnPublic;
    }

    private readonly Journal? _journal;
    private readonly Func<StatusInputs>? _statusFactory;
    private readonly Func<CancellationToken, Task<FirewallResult?>>? _allowOnPublic;

    /// <summary>
    /// T47's button: Trailhead's rule for the Public profile too, for the listener's port. Null when the listener has
    /// no port yet. The outcome is noted for the status page, so the Public warning goes once the rule is in.
    /// </summary>
    internal async Task<FirewallResult?> AllowOnPublicAsync(CancellationToken ct)
    {
        FirewallResult? result;
        if (_allowOnPublic is { } fake)
        {
            result = await fake(ct).ConfigureAwait(false);
        }
        else
        {
            var sp = _services!;
            var ports = sp.GetRequiredService<PortTable>();
            if (ports.EdgePort() is not { } port)
            {
                return null;
            }

            result = await sp.GetRequiredService<RouterServices>().Firewall.OpenOnPublicAsync("edge-public", port, ct).ConfigureAwait(false);
        }

        if (result is not null)
        {
            var outcome = result.Outcome.ToString();
            Runner.Progress.ChangeNotes(n => n[NoteKeys.PublicFirewall] = outcome);
        }

        return result;
    }

    internal Journal Journal => _journal ?? _services!.GetRequiredService<Journal>();

    /// <summary>The status page's data (03 §3 step 10). Each part that can't be read is left out, never guessed.</summary>
    internal StatusView Status()
    {
        var inputs = _statusFactory?.Invoke() ?? BuildStatusInputs();
        return StatusView.From(inputs, Runner, _logger);
    }

    private StatusInputs BuildStatusInputs()
    {
        var sp = _services!;
        var certificates = sp.GetRequiredService<CertificateServices>();
        var health = sp.GetRequiredService<HealthServices>();
        var ports = sp.GetRequiredService<PortTable>();
        var network = sp.GetRequiredService<JellyfinNetwork>();
        return new StatusInputs
        {
            Config = ConfigGate.Read,
            Health = () => health.Health.Last,
            Stale = r => health.Health.IsStale(r),
            StoredExpiry = () =>
            {
                var stored = certificates.LoadServing();
                return stored?.Leaf.NotAfter.ToUniversalTime();
            },
            EdgePort = ports.EdgePort,
            LanAddress = () =>
            {
                var nics = SystemNetworkView.Instance.Interfaces();
                var gateway = nics.Where(n => n.Up).SelectMany(n => n.Gateways).FirstOrDefault(g => g.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork);
                return LanAddressPicker.Pick(gateway, nics);
            },
            Drift = network.CheckDrift,
            JournalDamaged = () => Journal.DamagedFile is not null,
            Time = TimeProvider.System,
        };
    }

    /// <summary>Whether anything has been built yet. For tests: construction must do no work.</summary>
    internal bool Built
    {
        get
        {
            lock (_gate)
            {
                return _runner is not null || _remover is not null;
            }
        }
    }

    internal SetupRunner Runner
    {
        get
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                return _runner ??= _runnerFactory?.Invoke() ?? BuildRunner();
            }
        }
    }

    internal Remover Remover
    {
        get
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                return _remover ??= _removerFactory?.Invoke() ?? BuildRemover();
            }
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            UninstallHook.Set(ct => Remover.RunAsync(Array.Empty<string>(), deleteCertificate: true, restart: false, ct), _logger);
            if (_services?.GetService<IHostApplicationLifetime>() is { } lifetime)
            {
                lifetime.ApplicationStarted.Register(() => _ = Task.Run(ResumeAfterRestart));
            }
        }
        catch (Exception e)
        {
            _logger.LogWarning("Trailhead's setup couldn't hook into Jellyfin's start ({Error})", e.GetType().Name);
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _runner?.Dispose();
            _checkHost?.Dispose();
        }
    }

    /// <summary>
    /// Continues setup when the last run asked for this restart (T29). Only then: a server where setup never ran, or
    /// one whose admin stopped it, reads nothing past the plugin's own settings (do no harm (a)).
    /// </summary>
    internal void ResumeAfterRestart()
    {
        try
        {
            if (string.IsNullOrWhiteSpace(ConfigGate.Read().Hostname))
            {
                return;
            }

            var progress = _services!.GetRequiredService<SetupProgress>();
            if (progress.TakeContinueAfterRestart())
            {
                _logger.LogInformation("Trailhead is continuing setup after Jellyfin's restart.");
                Runner.Start();
            }
        }
        catch (Exception e)
        {
            _logger.LogWarning("Trailhead couldn't continue setup after the restart ({Error})", e.GetType().Name);
        }
    }

    private SetupRunner BuildRunner()
    {
        var sp = _services!;
        var certificates = sp.GetRequiredService<CertificateServices>();
        var router = sp.GetRequiredService<RouterServices>();
        var health = sp.GetRequiredService<HealthServices>();
        var network = sp.GetRequiredService<JellyfinNetwork>();
        var ports = sp.GetRequiredService<PortTable>();
        var jellyfinNet = sp.GetService<INetworkManager>();
        var jellyfinConfig = sp.GetService<IConfigurationManager>();
        var live = sp.GetService<IOptions<ForwardedHeadersOptions>>();
        var checkHost = _checkHost = new CheckHostClient(null, _logger);
        return new SetupRunner(
            new RunnerEnvironment
            {
                Config = ConfigGate.Read,
                UpdateConfig = change => ConfigGate.Update(change),
                Progress = sp.GetRequiredService<SetupProgress>(),
                Journal = sp.GetRequiredService<Journal>(),
                Probe = ct => router.Probe.RunAsync(new[] { EdgeOptions.DefaultPorts[0], 443 }, ct),
                CheckInputs = new CheckInputs
                {
                    AdminKnownProxies = network.AdminKnownProxies,
                    AdminPublishedUrls = network.AdminOutsideUrls,
                    Forwarders = () => ForwardedHeaderWatch.Shared.Recent(TimeSpan.FromHours(1))
                        .Select(s => (s.Source, LiveTrust.Trusts(live?.Value, s.Source))).ToList(),
                    AdminWithoutPassword = () => AdminWithoutPassword(sp.GetService<IUserManager>()),
                    OurForwardPorts = () => router.RecordedForwards().Where(f => f.Owner == Router.RouterMapper.TrailheadOwner).Select(f => f.ExternalPort).ToList(),
                },
                HasUsableCertificate = host => Usable(certificates, host),
                RenewCertificate = certificates.RenewAsync,
                StartEdge = ct => sp.GetService<EdgeService>()?.EnsureStartedAsync(ct) ?? Task.CompletedTask,
                EdgePort = ports.EdgePort,
                CheckGate = async ct => sp.GetService<EdgeService>() is { IsRunning: true } e ? await e.CheckGateAsync(ct).ConfigureAwait(false) : null,
                Forwarding = () => jellyfinNet is null || jellyfinConfig is null ? null : ForwardingAddress.Current(jellyfinNet, jellyfinConfig),
                ApplyNetwork = network.ApplyAsync,
                ApplyOne = network.ApplyOneAsync,
                Restart = sp.GetRequiredService<IJellyfinRestart>(),
                Live = () => LiveNow(sp),
                Map = (external, internalPort, ct) => router.Mapper.MapAsync(external, internalPort, "TCP", ct),
                Release = (id, ct) => router.Mapper.ReleaseAsync(id, ct),
                Forwards = router.RecordedForwards,
                OpenFirewall = (port, also443, ct) => router.Firewall.OpenAsync("edge", port, also443, ct),
                Outside = new OutsideCheckSwitch(checkHost, () => ConfigGate.Read().OutsideCheckAllowed),
                Phone = () => health.Phone.State,
            },
            _logger);
    }

    private Remover BuildRemover()
    {
        var sp = _services!;
        var certificates = sp.GetRequiredService<CertificateServices>();
        var router = sp.GetRequiredService<RouterServices>();
        var network = sp.GetRequiredService<JellyfinNetwork>();
        return new Remover(
            new RemoveEnvironment
            {
                Config = ConfigGate.Read,
                UpdateConfig = change => ConfigGate.Update(change),
                Journal = sp.GetRequiredService<Journal>(),
                Progress = sp.GetRequiredService<SetupProgress>(),
                Forwards = router.RecordedForwards,
                ReleaseForwards = ct => router.Mapper.ReleaseAsync(null, ct),
                FirewallRules = () => router.Firewall.Recorded,
                CloseFirewall = router.Firewall.CloseAllAsync,
                RestoreSettings = (ids, ct) => network.RestoreAsync(ids, force: false, ct),
                StopEdge = async _ =>
                {
                    if (sp.GetService<EdgeService>() is { } edge)
                    {
                        await edge.StopForRemoveAsync().ConfigureAwait(false);
                    }
                    else
                    {
                        sp.GetRequiredService<PortTable>().ReleaseEdge();
                    }
                },
                DeleteName = async (sealedKey, name, ct) =>
                {
                    if (!new DynuKey(SecretBox.ForPurpose("trailhead")).TryOpen(sealedKey, out var key))
                    {
                        return NameDeleteOutcomes.KeyUnavailable;
                    }

                    using var dynu = DynuClient.Create(key!, _logger, TimeProvider.System);
                    return await NameDeletion.DeleteAsync(dynu, name, ct).ConfigureAwait(false);
                },
                HasCertificate = () => CertificateStore.HasCurrent(certificates.CertificateFolder()),
                DeleteCertificate = () => DeleteFolder(certificates.CertificateFolder()),
                Restart = sp.GetRequiredService<IJellyfinRestart>(),
            },
            _logger);
    }

    /// <summary>
    /// T7, by Jellyfin's own test for "has a password" (Emby.Server.Implementations/ApplicationHost.cs:451, v12.4).
    /// Disabled accounts can't sign in, and an account on another sign-in provider (LDAP, SSO) has no local password by
    /// design, so neither is warned about.
    /// </summary>
    internal static bool? AdminWithoutPassword(IUserManager? users)
    {
        if (users is null)
        {
            return null;
        }

        return users.GetUsers().Any(u => u.HasPermission(PermissionKind.IsAdministrator)
            && !u.HasPermission(PermissionKind.IsDisabled)
            && string.IsNullOrEmpty(u.Password)
            && (u.AuthenticationProviderId ?? string.Empty).EndsWith("DefaultAuthenticationProvider", StringComparison.Ordinal));
    }

    /// <summary>A stored certificate for <paramref name="host"/> that is good for more than a day.</summary>
    internal static bool Usable(CertificateServices certificates, string host)
    {
        var folder = certificates.CertificateFolder();
        if (host.Length == 0 || !CertificateStore.HasCurrent(folder))
        {
            return false;
        }

        var stored = new CertificateStore(folder, TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance).Load();
        if (stored is null)
        {
            return false;
        }

        try
        {
            return stored.Leaf.NotAfter.ToUniversalTime() > DateTime.UtcNow.AddDays(1) && stored.Leaf.MatchesHostname(host);
        }
        finally
        {
            foreach (var c in stored.Chain)
            {
                c.Dispose();
            }

            stored.Leaf.Dispose();
        }
    }

    // Jellyfin playback (ISessionManager) and the Campground activities (shared Sessions.ListActivities), before the
    // restart. Activities with no user (FieldGuide's rebuild, a download) are safe to restart (FieldGuide, #17).
    private static List<LiveItem> LiveNow(IServiceProvider sp)
    {
        var list = new List<LiveItem>();
        if (sp.GetService<ISessionManager>() is { } sessions)
        {
            foreach (var s in sessions.Sessions.Where(s => s.NowPlayingItem is not null))
            {
                list.Add(new LiveItem("playback", s.UserName, s.NowPlayingItem.Name, s.Client, false));
            }
        }

        var users = sp.GetService<IUserManager>();
        foreach (var a in Campground.Shared.Contracts.Sessions.ListActivities())
        {
            var who = a.UserId is { } id ? users?.GetUserById(id)?.Username : null;
            list.Add(new LiveItem(a.Kind, who, a.Title, a.PluginId, a.UserId is null));
        }

        return list;
    }

    private static void DeleteFolder(string folder)
    {
        if (Directory.Exists(folder))
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
