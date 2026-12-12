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
using Jellyfin.Plugin.Trailhead.Router;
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

/// <summary>Deletes a Dynu name by its text: finds its id on the account, then deletes it.</summary>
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
/// The uninstall hook's way in. <c>Plugin.OnUninstalling</c> is called on the uninstall request's thread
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
/// construction: do no harm (a)). Also the hosted service that continues setup after its own restart and
/// leaves the uninstall undo.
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
    /// The "Allow Trailhead on this network" button: Trailhead's rule for the Public profile too, for the listener's port. Null when the listener has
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

    /// <summary>True while an admin prompt is up on the server; a second press would stack another behind it.</summary>
    internal bool FirewallPrompting => _statusFactory?.Invoke().FirewallPrompting is { } prompting
        ? prompting()
        : _services?.GetService<RouterServices>()?.Firewall.Prompting == true;

    /// <summary>"Try again" for setup's own firewall rule: the admin prompt again, or the steps again. Null before the listener has a port.</summary>
    internal async Task<FirewallResult?> RetryFirewallAsync(CancellationToken ct)
    {
        var sp = _services!;
        if (sp.GetRequiredService<PortTable>().EdgePort() is not { } port)
        {
            return null;
        }

        var low = Runner.Progress.Read()?.Check?.BindLowPorts == true;
        var firewall = sp.GetRequiredService<RouterServices>().Firewall;

        // A rule on Edge's old port is found by its name and would count as in place; it is moved instead.
        var result = await firewall.MoveAsync("edge", port, true, FirewallCommands.PrivateProfiles, ct).ConfigureAwait(false)
            ?? await firewall.OpenAsync("edge", port, low, ct).ConfigureAwait(false);
        Runner.Progress.ChangeNotes(n => SetupRunner.NoteFirewall(n, result));
        return result;
    }

    /// <summary>
    /// Retry for "Remote access stopped: Trailhead had to move to port N": the router forward and the firewall rule
    /// follow Edge's port now, with the admin prompt if the firewall needs it.
    /// </summary>
    internal Task<EdgeFollowResult> FollowEdgeAsync(CancellationToken ct)
        => _services!.GetRequiredService<RouterServices>().FollowAsync(true, ct);

    /// <summary>Edge's port while something of Trailhead's still names another; null when all follow it.</summary>
    internal int? EdgeMovedTo() => _services!.GetRequiredService<RouterServices>().EdgeMovedTo();

    /// <summary>The "Windows is blocking Jellyfin" fix.</summary>
    internal async Task<FirewallResult> RemoveBlocksAsync(CancellationToken ct)
    {
        var result = await _services!.GetRequiredService<RouterServices>().Firewall.RemoveBlocksAsync(ct).ConfigureAwait(false);
        lock (_blocksGate)
        {
            _blocks = null;
        }

        return result;
    }

    /// <summary>
    /// Held while Remove runs, and for the moment setup is started. Without it a double-clicked Remove ran twice, and a
    /// Start during Remove could map a forward or write a setting that only the journal knew about afterwards.
    /// </summary>
    internal SemaphoreSlim RemoveGate { get; } = new(1, 1);

    /// <summary>The health run's move off a port another server answers on. Never while Remove runs.</summary>
    internal async Task<string> MovePortFromHealthAsync(Health.OutsideResult known)
    {
        if (!await RemoveGate.WaitAsync(0).ConfigureAwait(false))
        {
            return MovePortOutcomes.Running;
        }

        try
        {
            return await Runner.MovePortAsync(known).ConfigureAwait(false);
        }
        finally
        {
            RemoveGate.Release();
        }
    }

    private readonly object _pageMoveGate = new();
    private bool _pageMoveRunning;
    private string? _pageMoveOutcome;

    /// <summary>
    /// "Use port {edge}" from the page, started in the background. The move checks from outside up to four times and
    /// maps a port, a few minutes at worst, too long to hold one request with nothing on screen. The page asks
    /// <see cref="PageMove"/> instead.
    /// </summary>
    internal async Task<string> StartPageMoveAsync()
    {
        // A second press (another tab, or a reload mid-move) joins the move under way. Asked after the runner, it was
        // told setup was running, because the move holds the runner too.
        if (PageMove.Running)
        {
            return MovePortOutcomes.Started;
        }

        if (Runner.IsRunning)
        {
            return MovePortOutcomes.Running;
        }

        if (!await RemoveGate.WaitAsync(0).ConfigureAwait(false))
        {
            return MovePortOutcomes.RemoveRunning;
        }

        lock (_pageMoveGate)
        {
            _pageMoveRunning = true;
            _pageMoveOutcome = null;
        }

        _ = Task.Run(async () =>
        {
            var outcome = MovePortOutcomes.Failed;
            try
            {
                outcome = await Runner.MovePortAsync().ConfigureAwait(false);
            }
            catch (Exception e)
            {
                // MovePortAsync doesn't throw; this is for a fault around it, so the page never waits forever.
                _logger.LogWarning("Trailhead's move to its own port failed unexpectedly ({Error})", e.GetType().Name);
            }
            finally
            {
                RemoveGate.Release();
                lock (_pageMoveGate)
                {
                    _pageMoveRunning = false;
                    _pageMoveOutcome = outcome;
                }
            }
        });

        return MovePortOutcomes.Started;
    }

    /// <summary>
    /// A move off a taken port, the page's or the health run's: still going, and how the last one ended (null before
    /// any). The health run's counts too: pressed during it, the page was told setup was running.
    /// </summary>
    internal (bool Running, string? Outcome) PageMove
    {
        get
        {
            bool running;
            string? outcome;
            lock (_pageMoveGate)
            {
                running = _pageMoveRunning;
                outcome = _pageMoveOutcome;
            }

            try
            {
                var runner = Runner;
                return (running || runner.MoveRunning, runner.LastMoveOutcome ?? outcome);
            }
            catch (Exception)
            {
                return (running, outcome);
            }
        }
    }

    private readonly object _blocksGate = new();
    private (IReadOnlyList<string> Names, DateTimeOffset At)? _blocks;
    private Task? _blocksRefresh;

    /// <summary>
    /// The block rules' names for the attention box. netsh's full list takes a moment, so it is read at most every
    /// five minutes, in the background; only the first read waits for it, and only briefly.
    /// </summary>
    private IReadOnlyList<string> BlockNames(HostFirewall firewall)
    {
        Task? wait = null;
        lock (_blocksGate)
        {
            if (_blocks is { } known && DateTimeOffset.UtcNow - known.At < TimeSpan.FromMinutes(5))
            {
                return known.Names;
            }

            if (_blocksRefresh is null || _blocksRefresh.IsCompleted)
            {
                _blocksRefresh = Task.Run(async () =>
                {
                    try
                    {
                        var found = await firewall.BlockRulesAsync(CancellationToken.None).ConfigureAwait(false);
                        lock (_blocksGate)
                        {
                            _blocks = (found.Select(b => b.Name).ToList(), DateTimeOffset.UtcNow);
                        }
                    }
                    catch (Exception e)
                    {
                        _logger.LogInformation("Trailhead couldn't read Windows Firewall's rules ({Error}).", e.GetType().Name);
                    }
                });
            }

            if (_blocks is null)
            {
                wait = _blocksRefresh;
            }
        }

        wait?.Wait(TimeSpan.FromSeconds(5));
        lock (_blocksGate)
        {
            return _blocks?.Names ?? Array.Empty<string>();
        }
    }

    internal Journal Journal => _journal ?? _services!.GetRequiredService<Journal>();

    private (DateTimeOffset At, Router.Guide.RouterBannerResult? Banner)? _banner;

    /// <summary>For tests: the router's admin page answer, in place of asking the gateway.</summary>
    internal Func<CancellationToken, Task<Router.Guide.RouterBannerResult?>>? BannerOverride { get; init; }

    /// <summary>
    /// The router guide for the manual step and the status page: the matched entry, or the one the admin picked
    /// from "Which router do you have?", with this server's values filled in. Under Docker's bridge network the
    /// gateway is Docker's, so nothing is matched and the picker comes first.
    /// </summary>
    internal async Task<object> RouterGuideAsync(string? pick, CancellationToken ct)
    {
        var catalog = Router.Guide.RouterCatalog.Embedded();
        var status = Status();
        var check = Runner.Progress.Read().Check;
        var docker = check?.IsDocker == true;
        var banner = docker ? null : await BannerAsync(ct).ConfigureAwait(false);
        Router.Guide.RouterEntry entry;
        var matched = false;
        if (!string.IsNullOrWhiteSpace(pick) && catalog.Lookup(pick.Trim()) is { } picked)
        {
            entry = picked;
        }
        else if (docker)
        {
            entry = catalog.Generic;
        }
        else
        {
            entry = catalog.Match(new Router.Guide.RouterIdentity(check?.RouterMaker, check?.RouterModel, banner?.Banner, null));
            matched = !entry.IsGeneric;
        }

        var server = status.Router?.ServerAddress;
        var leased = server is not null && IPAddress.TryParse(server, out var lan)
            ? Router.Guide.DhcpLease.IsLeased(lan) ?? true
            : true;
        var values = new Router.Guide.GuideValues(
            banner?.AdminUrl ?? string.Empty,
            server ?? string.Empty,
            status.Router?.ExternalPort ?? 443,
            status.Router?.InternalPort ?? EdgeOptions.DefaultPorts[0],
            "TCP",
            leased);
        return new
        {
            Guide = Router.Guide.RouterGuides.Build(entry, values),
            Matched = matched,
            Choices = catalog.All().Select(e => new { e.Key, e.Name }).ToList(),
        };
    }

    // The admin page is asked at most every ten minutes: the guide is opened and reopened while someone is at the router.
    private async Task<Router.Guide.RouterBannerResult?> BannerAsync(CancellationToken ct)
    {
        if (_banner is { } cached && DateTimeOffset.UtcNow - cached.At < TimeSpan.FromMinutes(10))
        {
            return cached.Banner;
        }

        Router.Guide.RouterBannerResult? found = null;
        try
        {
            if (BannerOverride is { } fake)
            {
                found = await fake(ct).ConfigureAwait(false);
            }
            else
            {
                var nics = SystemNetworkView.Instance.Interfaces();
                if (LanAddressPicker.HomeRouter(nics) is { } gateway)
                {
                    using var http = Router.Guide.RouterBanner.CreateClient();
                    found = await Router.Guide.RouterBanner.ReadAsync(http, gateway, ct).ConfigureAwait(false);
                }
            }
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogInformation("Trailhead couldn't read the router's admin page ({Error}).", e.GetType().Name);
        }

        _banner = (DateTimeOffset.UtcNow, found);
        return found;
    }

    /// <summary>"Download diagnostics": the zip. Secrets always removed; the name and public addresses unless shown.</summary>
    internal byte[] Diagnostics(bool showAddresses)
        => Jellyfin.Plugin.Trailhead.Diagnostics.DiagnosticsBundle.Build(DiagnosticsInputsOverride ?? BuildDiagnosticsInputs(), showAddresses);

    /// <summary>For tests.</summary>
    internal Jellyfin.Plugin.Trailhead.Diagnostics.DiagnosticsInputs? DiagnosticsInputsOverride { get; init; }

    private Jellyfin.Plugin.Trailhead.Diagnostics.DiagnosticsInputs BuildDiagnosticsInputs()
    {
        var sp = _services!;
        var options = new System.Text.Json.JsonSerializerOptions { WriteIndented = true };
        string Json(object? value) => System.Text.Json.JsonSerializer.Serialize(value, options);
        var health = sp.GetRequiredService<HealthServices>();
        var router = sp.GetRequiredService<RouterServices>();
        var identity = sp.GetService<EdgeIdentity>();
        var paths = sp.GetRequiredService<IApplicationPaths>();
        return new Jellyfin.Plugin.Trailhead.Diagnostics.DiagnosticsInputs
        {
            LogFiles = () => new DirectoryInfo(paths.LogDirectoryPath).GetFiles("log_*.log").OrderByDescending(f => f.LastWriteTimeUtc).Take(5).Select(f => f.FullName).ToList(),
            Documents = new (string, Func<string?>)[]
            {
                ("status", () => Json(Status())),
                ("health", () => Json(health.Health.Last)),
                ("settings", () =>
                {
                    var c = ConfigGate.Read();
                    c.DynuKey = c.DynuKey.Length == 0 ? string.Empty : Jellyfin.Plugin.Trailhead.Diagnostics.DiagnosticsBundle.Secret;
                    return Json(c);
                }),
                ("journal", () => Json(Journal.Entries())),
                ("setup", () => Json(new { Position = Runner.Progress.Read(), Notes = Runner.Progress.ReadNotes() })),
                ("forwards", () => Json(router.RecordedForwards())),
                ("firewall", () => Json(router.Firewall.Recorded)),
                ("ports", () => Json(sp.GetService<Ports.PortsServices>()?.Broker.Grants())),
                ("update", () => Json(health.Updates.Status())),
            },
            Secrets = () =>
            {
                var c = ConfigGate.Read();
                var list = new List<string> { c.DynuKey };
                if (new DynuKey(SecretBox.ForPurpose("trailhead")).TryOpen(c.DynuKey, out var plain) && plain is not null)
                {
                    list.Add(plain);
                }

                if (identity is not null)
                {
                    list.Add(identity.Marker);
                    list.Add(identity.ProbeToken);
                }

                return list;
            },
            Names = () =>
            {
                var c = ConfigGate.Read();
                var list = new List<string> { c.Hostname, c.NameCreatedByTrailhead, c.PendingName };
                if (sp.GetService<PublicAddressWatch>()?.Own is { } own)
                {
                    list.Add(own.ToString());
                }

                return list;
            },
            About = () => AboutText(
                sp.GetService<MediaBrowser.Controller.IServerApplicationHost>()?.ApplicationVersionString,
                sp.GetService<CertificateServices>()?.Ca ?? Acme.LetsEncrypt.ForThisBuild,
                DateTimeOffset.UtcNow),
        };
    }

    /// <summary>The diagnostics zip's about.txt. Says which Let's Encrypt the build asks, since a staging build serves certificates no browser trusts.</summary>
    internal static string AboutText(string? jellyfinVersion, Acme.LetsEncrypt ca, DateTimeOffset made)
        => "Trailhead " + typeof(WizardServices).Assembly.GetName().Version
            + "\nJellyfin " + jellyfinVersion
            + "\nLet's Encrypt: " + ca.Name + (ca.IsProduction ? string.Empty : " (test certificates)")
            + "\nMade " + made.ToString("u", System.Globalization.CultureInfo.InvariantCulture) + "\n";

    /// <summary>For tests: the router's close of old forwards.</summary>
    internal Func<IReadOnlyList<OldForward>, CancellationToken, Task<IReadOnlyList<OldForwardResult>>>? CloseOldOverride { get; init; }

    /// <summary>For tests: the router's release of the forwards still to close.</summary>
    internal Func<CancellationToken, Task<IReadOnlyList<ForwardReport>>>? CloseLeftOverride { get; init; }

    /// <summary>"Try again" for forwards still to close: releases only those, each only on its own router.</summary>
    internal Task<IReadOnlyList<ForwardReport>> CloseLeftForwardsAsync(CancellationToken ct)
        => CloseLeftOverride is { } fake ? fake(ct) : _services!.GetRequiredService<RouterServices>().Mapper.ReleaseLeftAsync(ct);

    /// <summary>
    /// "Close these": removes the old forwards of Jellyfin's own ports that the check listed, and no others. The
    /// list comes from setup's own record, never from the request, so the page can't name a mapping to delete. What
    /// was closed, or is gone, or now goes elsewhere, leaves the list; a failure stays so it can be tried again.
    /// </summary>
    internal async Task<IReadOnlyList<OldForwardResult>> CloseOldForwardsAsync(CancellationToken ct)
    {
        var check = Runner.Progress.Read().Check;
        if (check is null || check.OldForwards.Count == 0)
        {
            return Array.Empty<OldForwardResult>();
        }

        var listed = check.OldForwards.ToList();
        var results = CloseOldOverride is { } fake
            ? await fake(listed, ct).ConfigureAwait(false)
            : await _services!.GetRequiredService<RouterServices>().Mapper.CloseOldForwardsAsync(listed, ct).ConfigureAwait(false);
        var settled = results.Where(r => r.Outcome is OldForwardOutcomes.Closed or OldForwardOutcomes.Gone or OldForwardOutcomes.Kept).Select(r => r.Forward).ToHashSet();
        var latest = Runner.Progress.Read().Check ?? check;
        latest.OldForwards = latest.OldForwards.Where(f => !settled.Contains(f)).ToList();
        Runner.Progress.SaveCheck(latest);
        return results;
    }

    /// <summary>Restarts Jellyfin, for a saved setting that needs it. The page asks with a button; nothing restarts on its own.</summary>
    internal bool Restart() => (_restart ?? _services!.GetRequiredService<IJellyfinRestart>()).Restart();

    /// <summary>For tests.</summary>
    internal IJellyfinRestart? RestartOverride { init => _restart = value; }

    private IJellyfinRestart? _restart;

    /// <summary>The status page's data. Each part that can't be read is left out, never guessed.</summary>
    internal StatusView Status(bool bonfirePinLogin = false)
    {
        var inputs = _statusFactory?.Invoke() ?? BuildStatusInputs(bonfirePinLogin);
        return StatusView.From(inputs, Runner, _logger);
    }

    /// <summary>
    /// True only when Bonfire is installed and answers that PIN login from anywhere is on. No Bonfire, an older one,
    /// a disabled or slow one: false, and nothing is shown (null means "don't know", not "off"). Never throws.
    /// </summary>
    internal static async Task<bool> BonfirePinLoginAsync(Func<bool> bonfireInstalled, Func<CancellationToken, Task<Campground.Shared.Contracts.SignInPolicy?>> ask, CancellationToken ct)
    {
        try
        {
            if (!bonfireInstalled())
            {
                return false;
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            var policy = await ask(timeout.Token).ConfigureAwait(false);
            return policy?.PinLoginFromAnywhere == true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Other plugins' routes that answer without signing in, from the shared <c>AnonymousRouteAudit</c>.
    /// It blocks nothing. Left out: Trailhead's own Edge echo, which answers 404 to anything but Edge's marked self-test,
    /// and the shared <c>/Campground/runtime.js</c>, a script anyone can read on GitHub. Listing those put a box on every
    /// install that no admin could act on.
    /// </summary>
    internal static IReadOnlyList<string> AnonymousRoutes(IEnumerable<System.Reflection.Assembly> pluginAssemblies)
    {
        var list = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var assembly in pluginAssemblies.Distinct().Where(a => a != typeof(WizardServices).Assembly))
        {
            try
            {
                foreach (var route in Campground.Shared.Security.AnonymousRouteAudit.Find(assembly))
                {
                    list.Add("/" + route.Route.TrimStart('/'));
                }
            }
            catch (Exception e) when (e is System.Reflection.ReflectionTypeLoadException or TypeLoadException or FileNotFoundException or NotSupportedException)
            {
                // A plugin whose types can't all be read is left out rather than guessed at.
            }
        }

        return list.ToList();
    }

    // Plugins load once per Jellyfin start, so the audit runs once per copy of Trailhead.
    private IReadOnlyList<string>? _anonymous;

    private IReadOnlyList<string> AnonymousRoutesNow(IServiceProvider sp)
    {
        if (_anonymous is { } done)
        {
            return done;
        }

        var assemblies = (sp.GetService<MediaBrowser.Common.Plugins.IPluginManager>()?.Plugins ?? Array.Empty<MediaBrowser.Common.Plugins.LocalPlugin>())
            .Select(p => p.Instance?.GetType().Assembly)
            .OfType<System.Reflection.Assembly>();
        return _anonymous = AnonymousRoutes(assemblies);
    }

    private StatusInputs BuildStatusInputs(bool bonfirePinLogin)
    {
        var sp = _services!;
        var certificates = sp.GetRequiredService<CertificateServices>();
        var health = sp.GetRequiredService<HealthServices>();
        var ports = sp.GetRequiredService<PortTable>();
        var network = sp.GetRequiredService<JellyfinNetwork>();
        var router = sp.GetRequiredService<RouterServices>();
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
            LanAddress = () => LanAddressPicker.HomeAddress(SystemNetworkView.Instance.Interfaces()),
            Drift = network.CheckDrift,
            JournalDamaged = () => Journal.DamagedFile is not null,
            Time = TimeProvider.System,
            Ca = certificates.Ca,
            FirewallPrompting = () => router.Firewall.Prompting,
            Attention = () => new AttentionFacts
            {
                WindowsBlocks = BlockNames(router.Firewall),
                EdgeMovedTo = router.EdgeMovedTo(),
                Update = health.Updates.Status(),
                AnonymousRoutes = AnonymousRoutesNow(sp),
                BonfirePinLogin = bonfirePinLogin,
                Hairpin = health.Health.Last?.Hairpin,
                Sync = health.Sync.Last?.Outcome,
                StillToClose = router.RecordedForwards().Where(f => f.State == ForwardStates.Closing).Select(f => f.ExternalPort.ToString(System.Globalization.CultureInfo.InvariantCulture) + "/" + f.Protocol).ToList(),

                // Trailhead's own working forward meeting another device is health's to report; this is for the rest.
                OtherRouter = router.LastRun?.Forwards.Any(r => r.Outcome == ForwardOutcome.OtherRouter
                    && !(r.Record.Owner == Router.RouterMapper.TrailheadOwner && r.Record.State != ForwardStates.Closing)) == true,
            },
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
    /// Continues setup when the last run asked for this restart. Only then: a server where setup never ran, or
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
                if (RemoveGate.Wait(TimeSpan.FromSeconds(5)))
                {
                    try
                    {
                        Runner.Start();
                    }
                    finally
                    {
                        RemoveGate.Release();
                    }
                }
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
        var phone = sp.GetService<PhoneTest>();
        var checkHost = _checkHost = new CheckHostClient(null, _logger, checkToken: () => phone?.CreateCheckToken());
        return new SetupRunner(
            new RunnerEnvironment
            {
                Config = ConfigGate.Read,
                UpdateConfig = change => ConfigGate.Update(change),
                Progress = sp.GetRequiredService<SetupProgress>(),
                Journal = sp.GetRequiredService<Journal>(),
                Probe = ct => router.Probe.RunAsync(new[] { EdgeOptions.DefaultPorts[0], 443 }, ct),
                SyncAddress = ct => health.Sync.RunAsync(ct),
                CheckInputs = new CheckInputs
                {
                    AdminKnownProxies = network.AdminKnownProxies,
                    AdminPublishedUrls = network.AdminOutsideUrls,
                    Forwarders = () => ForwardedHeaderWatch.Shared.Recent(TimeSpan.FromHours(1))
                        .Select(s => (s.Source, LiveTrust.Trusts(live?.Value, s.Source), s.Count)).ToList(),
                    PasswordlessAdmins = () => PasswordlessAdmins(sp.GetService<IUserManager>()),
                    OurForwardPorts = () => router.RecordedForwards().Where(f => f.Owner == Router.RouterMapper.TrailheadOwner).Select(f => f.ExternalPort).ToList(),
                },
                HasUsableCertificate = host => Usable(certificates, host),
                RenewCertificate = certificates.RenewAsync,
                StartEdge = ct => sp.GetService<EdgeService>()?.EnsureStartedAsync(ct) ?? Task.CompletedTask,
                EdgeRunning = () => sp.GetService<EdgeService>() is { IsRunning: true },
                EdgeNotRunning = () => sp.GetService<EdgeService>()?.NotRunningReason,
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
                Ended = (result, ct) => health.Health.RunAsync(ct, known: result),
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
                CloseFirewall = async ct =>
                {
                    var closed = await router.Firewall.CloseAllAsync(ct).ConfigureAwait(false);

                    // Every plugin range's forwards and rules went with the lists above; the approvals and the toggle go too,
                    // so nothing reopens a port after Remove.
                    sp.GetService<Ports.PortsServices>()?.Broker.ForgetAll();
                    return closed;
                },
                RestoreSettings = (ids, ct) => network.RestoreAsync(ids, force: false, ct),
                PublishedUrls = network.PublishedUrls,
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
                // The same one the address sync holds (HealthServices).
                DnsLock = (SemaphoreSlim)Campground.Shared.Registry.CampgroundRegistry.Section("trailhead.locks").GetOrAdd("dns", _ => new SemaphoreSlim(1, 1)),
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
    /// By Jellyfin's own test for "has a password" (Emby.Server.Implementations/ApplicationHost.cs:451, v12.4).
    /// Disabled accounts can't sign in, and an account on another sign-in provider (LDAP, SSO) has no local password by
    /// design, so neither is warned about.
    /// </summary>
    internal static IReadOnlyCollection<string>? PasswordlessAdmins(IUserManager? users)
    {
        if (users is null)
        {
            return null;
        }

        return users.GetUsers().Where(u => u.HasPermission(PermissionKind.IsAdministrator)
            && !u.HasPermission(PermissionKind.IsDisabled)
            && string.IsNullOrEmpty(u.Password)
            && (u.AuthenticationProviderId ?? string.Empty).EndsWith("DefaultAuthenticationProvider", StringComparison.Ordinal))
            .Select(u => u.Id.ToString("N", System.Globalization.CultureInfo.InvariantCulture)).ToList();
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
    // restart. Activities with no user (FieldGuide's rebuild, a download) are safe to restart (FieldGuide hit this).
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
