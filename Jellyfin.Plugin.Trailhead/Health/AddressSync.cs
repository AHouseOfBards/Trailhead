using System.Net;
using Campground.Shared.Storage;
using Jellyfin.Plugin.Trailhead.Acme;
using Jellyfin.Plugin.Trailhead.Configuration;
using Jellyfin.Plugin.Trailhead.Dns;
using Jellyfin.Plugin.Trailhead.Network;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Trailhead.Health;

/// <summary>What one address sync did. Codes, not text.</summary>
internal enum SyncOutcome
{
    /// <summary>No name or no key yet: nothing to keep in step.</summary>
    NotSetUp,

    /// <summary>Dynu's record already has this connection's address.</summary>
    Unchanged,

    /// <summary>Dynu had another address (or none), and now has this one.</summary>
    Updated,

    /// <summary>
    /// The router didn't answer, and the address Dynu holds came from it last time, so it was left alone. The lookup
    /// may be seeing a VPN's exit, and publishing that would point the name where no forward exists.
    /// </summary>
    KeptRouterAddress,

    /// <summary>None of the lookup services gave a public IPv4 address.</summary>
    NoPublicAddress,

    /// <summary>The saved name isn't on the Dynu account any more.</summary>
    NameGone,

    /// <summary>The name Trailhead made went from the account, and someone else has it now. Claiming it again failed.</summary>
    NameTaken,

    /// <summary>Dynu refused the saved key, or it can't be opened on this server.</summary>
    KeyRejected,

    /// <summary>Dynu didn't answer, or answered with an error.</summary>
    DynuFailed,
}

/// <summary>
/// The last sync, saved beside the health file so the grace window survives a restart. No address in it.
/// </summary>
/// <param name="FailingSince">When the first failure in the current run of failures happened; null while it works.</param>
/// <param name="Permanent">The failure needs the admin (key, name); it is a fault at once, not after the grace window.</param>
/// <param name="FromRouter">The address Dynu holds was last set or confirmed from the router's own WAN address. While
/// the router is quiet, such an address is kept rather than swapped for the lookup's (see <see cref="SyncOutcome.KeptRouterAddress"/>).</param>
/// <param name="OutsideDiffers">The router's public WAN and the address websites see were different at the last run
/// that had both: usually a VPN on this server. The status page then says so beside a failed outside check.</param>
internal sealed record SyncStatus(SyncOutcome Outcome, DateTimeOffset At, DateTimeOffset? FailingSince, bool Permanent, bool FromRouter = false, bool OutsideDiffers = false)
{
    internal bool Failing => IsFailure(Outcome);

    internal static bool IsFailure(SyncOutcome outcome)
        => outcome is not (SyncOutcome.NotSetUp or SyncOutcome.Unchanged or SyncOutcome.Updated or SyncOutcome.KeptRouterAddress);

    /// <summary>A failure that has outlasted <see cref="AddressSync.Grace"/>, or one that waiting can't fix.</summary>
    internal bool IsFault(DateTimeOffset now) => Failing && (Permanent || (FailingSince is { } since && now - since >= AddressSync.Grace));
}

/// <summary>
/// Keeps the name's A record on this connection's public IPv4 address (from RASA's <c>ddns</c>). It compares with
/// the record <b>Dynu holds</b>, read every run, never a copy kept here: a failed update, or a change in Dynu's web
/// panel, would otherwise never be put right. It sends IPv4 only: no AAAA goes out before an outside IPv6 test exists
///, and an AAAA the admin set stays as Dynu has it.
/// </summary>
internal sealed class AddressSync
{
    /// <summary>A failing sync is a fault only after this long.</summary>
    internal static readonly TimeSpan Grace = TimeSpan.FromHours(1);

    private readonly Func<PluginConfiguration> _config;
    private readonly Func<string, string?> _openKey;
    private readonly Func<string, DynuClient> _client;
    private readonly IPublicAddressLookup _lookup;
    private readonly AtomicJsonFile _state;
    private readonly PublicAddressWatch _watch;
    private readonly SemaphoreSlim _lock;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;

    internal AddressSync(Func<PluginConfiguration> config, Func<string, string?> openKey, Func<string, DynuClient> client, IPublicAddressLookup lookup, string statePath, PublicAddressWatch watch, SemaphoreSlim dnsLock, TimeProvider time, ILogger logger)
    {
        _config = config;
        _openKey = openKey;
        _client = client;
        _lookup = lookup;
        _state = new AtomicJsonFile(statePath);
        _watch = watch;
        _lock = dnsLock;
        _time = time;
        _logger = logger;
    }

    /// <summary>
    /// Saves a settings change (the name in doubt before a re-claim). Null: nothing is re-claimed, since the
    /// claim couldn't be recorded first.
    /// </summary>
    internal Action<Action<PluginConfiguration>>? UpdateConfig { get; init; }

    /// <summary>
    /// The router's own WAN address (GetExternalIPAddress), or null when no router answers. Required so no wiring can
    /// leave it out and quietly go back to publishing whatever the lookup sees.
    /// </summary>
    internal required Func<CancellationToken, Task<IPAddress?>> RouterWan { get; init; }

    /// <summary>The last sync as saved. Null when there has been none, or the file can't be read.</summary>
    internal SyncStatus? Last
    {
        get
        {
            try
            {
                return _state.Load<SyncStatus>();
            }
            catch (Exception)
            {
                return null;
            }
        }
    }

    /// <summary>One sync. Never throws except <see cref="OperationCanceledException"/> for <paramref name="ct"/>.</summary>
    internal async Task<SyncStatus> RunAsync(CancellationToken ct)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var before = Last;
            var run = await SyncAsync(before, ct).ConfigureAwait(false);
            var now = _time.GetUtcNow();
            var failing = SyncStatus.IsFailure(run.Outcome);
            DateTimeOffset? since = failing ? (before is { Failing: true, FailingSince: { } s } ? s : now) : null;

            // A failed run says nothing new about where the record's address came from, so the last answer stands.
            var fromRouter = failing ? before?.FromRouter == true : run.FromRouter;
            var differs = run.OutsideDiffers ?? before?.OutsideDiffers == true;
            var status = new SyncStatus(run.Outcome, now, since, failing && run.Permanent, fromRouter, differs);
            try
            {
                _state.Save(status);
            }
            catch (Exception e)
            {
                // The sync itself happened; only its grace clock is lost, so the next failure starts a new one.
                _logger.LogWarning("Trailhead couldn't save the address check's result ({Error})", e.GetType().Name);
            }

            return status;
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task<SyncRun> SyncAsync(SyncStatus? before, CancellationToken ct)
    {
        var run = new SyncRun();
        (run.Outcome, run.Permanent) = await SyncCoreAsync(before, run, ct).ConfigureAwait(false);
        return run;
    }

    private async Task<(SyncOutcome Outcome, bool Permanent)> SyncCoreAsync(SyncStatus? before, SyncRun run, CancellationToken ct)
    {
        PluginConfiguration config;
        try
        {
            config = _config();
        }
        catch (Exception e)
        {
            _logger.LogWarning("Trailhead's address check couldn't read its settings ({Error})", e.GetType().Name);
            return (SyncOutcome.DynuFailed, false);
        }

        var hostname = config.Hostname?.Trim().TrimEnd('.') ?? string.Empty;
        if (hostname.Length == 0 || string.IsNullOrWhiteSpace(config.DynuKey))
        {
            return (SyncOutcome.NotSetUp, false);
        }

        string? key;
        try
        {
            key = _openKey(config.DynuKey);
        }
        catch (Exception)
        {
            key = null;
        }

        if (key is null)
        {
            return (SyncOutcome.KeyRejected, true);
        }

        // Both at once: the router's answer decides when it has one, and the lookup is still wanted to see whether
        // websites see something else (the VPN hint) and for when the router has no public WAN to give.
        var routerTask = RouterWanAsync(ct);
        PublicAddresses found;
        try
        {
            found = await _lookup.LookupAsync(ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogInformation("Trailhead's address check couldn't look up the public address ({Error})", e.GetType().Name);
            found = new PublicAddresses(null, null);
        }

        var wan = await routerTask.ConfigureAwait(false);
        if (PublishedAddress.IsRouterAddress(wan) && found.V4 is { } seen)
        {
            run.OutsideDiffers = !seen.Equals(wan);
        }

        if (wan is null && before is { FromRouter: true })
        {
            // The router is quiet (a missed search, a reboot) and the record holds the address it gave last time.
            // The lookup's answer may be a VPN's exit, and swapping to it would break a name that works. If the WAN
            // really moved while the router stayed quiet, the outside check is what notices.
            if (before.Outcome != SyncOutcome.KeptRouterAddress)
            {
                _logger.LogInformation("Trailhead's router didn't answer, so the name keeps the address the router gave last");
            }

            run.FromRouter = true;
            return (SyncOutcome.KeptRouterAddress, false);
        }

        // Only V4 is read. V6 is never sent, whatever the lookup found.
        if (PublishedAddress.Choose(wan, found.V4) is not { } v4)
        {
            return (SyncOutcome.NoPublicAddress, false);
        }

        run.FromRouter = v4.Equals(wan);
        _watch.SetOwn(v4);
        using var dynu = _client(key);
        try
        {
            var domain = (await dynu.ListDomainsAsync(ct).ConfigureAwait(false)).FirstOrDefault(d => d.Name.Equals(hostname, StringComparison.OrdinalIgnoreCase));
            if (domain is null)
            {
                // a name Trailhead made, gone from the account, is claimed again quietly. A name the admin made in
                // Dynu's panel is theirs, and is never made again behind their back.
                if (!string.Equals(config.NameCreatedByTrailhead?.Trim().TrimEnd('.'), hostname, StringComparison.OrdinalIgnoreCase) || UpdateConfig is not { } update)
                {
                    _logger.LogWarning("Trailhead's name isn't on the Dynu account any more, so its address can't be kept up to date");
                    return (SyncOutcome.NameGone, true);
                }

                // Read again just before: the settings were read before the lookup, and Remove may have let the name
                // go since. Claiming then would leave a name on the account that nothing knows about.
                if (!StillOursToClaim(hostname))
                {
                    return (SyncOutcome.NotSetUp, false);
                }

                var (again, outcome) = await ClaimAgainAsync(dynu, hostname, update, ct).ConfigureAwait(false);
                if (again is null)
                {
                    return (outcome, outcome == SyncOutcome.NameTaken);
                }

                domain = again;
            }

            var held = await dynu.GetDomainAsync(domain.Id, ct).ConfigureAwait(false);
            if (!held.Name.Equals(hostname, StringComparison.OrdinalIgnoreCase))
            {
                // Dynu answered for another name. Writing it back under ours would be a guess.
                _logger.LogWarning("Dynu gave back a different name for Trailhead's record, so its address was left alone");
                return (SyncOutcome.DynuFailed, false);
            }

            if (v4.Equals(held.PublishedIPv4))
            {
                _logger.LogDebug("Trailhead's address is up to date on Dynu");
                return (SyncOutcome.Unchanged, false);
            }

            await dynu.UpdateIPv4Async(held, v4, ct).ConfigureAwait(false);
            _logger.LogInformation("Trailhead pointed its name at this connection's new public address");
            return (SyncOutcome.Updated, false);
        }
        catch (DynuException e) when (e.AuthRejected)
        {
            _logger.LogWarning("Dynu refused Trailhead's key during the address check");
            return (SyncOutcome.KeyRejected, true);
        }
        catch (DynuException e)
        {
            // The message is built by DynuClient from the method, path and status only.
            _logger.LogInformation("Trailhead's address check didn't finish: {Reason}", e.Message);
            return (SyncOutcome.DynuFailed, e.Kind == FailureKind.Permanent);
        }
    }

    // The live settings still name this host, and Trailhead still made it. A settings read that throws counts as no.
    private bool StillOursToClaim(string hostname)
    {
        try
        {
            var now = _config();
            static string Clean(string? s) => s?.Trim().TrimEnd('.') ?? string.Empty;
            return string.Equals(Clean(now.Hostname), hostname, StringComparison.OrdinalIgnoreCase)
                   && string.Equals(Clean(now.NameCreatedByTrailhead), hostname, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return false;
        }
    }

    // Recorded as in doubt before the create, as setup's first claim does (SetupService.ClaimLockedAsync), so a lost
    // answer still leaves the name known as Trailhead's.
    private async Task<(DynuDomain? Domain, SyncOutcome Outcome)> ClaimAgainAsync(DynuClient dynu, string hostname, Action<Action<PluginConfiguration>> update, CancellationToken ct)
    {
        try
        {
            update(c => c.PendingName = hostname);
        }
        catch (Exception e)
        {
            _logger.LogWarning("Trailhead couldn't record its name before claiming it again ({Error})", e.GetType().Name);
            return (null, SyncOutcome.NameGone);
        }

        try
        {
            var result = await dynu.CreateDomainAsync(hostname, ct).ConfigureAwait(false);
            TryUpdate(update, c => c.PendingName = string.Empty);
            _logger.LogInformation("Trailhead's name had gone from the Dynu account, so Trailhead claimed it again");
            return (result.Domain, SyncOutcome.Updated);
        }
        catch (DynuException e) when (!e.AuthRejected && e.Kind != FailureKind.Transient && e.Status == 505)
        {
            // Dynu's 505: someone else has it now (NameClaimer's mapping). Only this reaches the admin.
            TryUpdate(update, c => c.PendingName = string.Empty);
            _logger.LogWarning("Trailhead's name had gone from the Dynu account and someone else has it now");
            return (null, SyncOutcome.NameTaken);
        }
    }

    // A router that throws is a quiet router: the sync goes on with the lookup, or keeps the router's last address.
    private async Task<IPAddress?> RouterWanAsync(CancellationToken ct)
    {
        try
        {
            return await RouterWan(ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogDebug("Trailhead's address check couldn't ask the router ({Error})", e.GetType().Name);
            return null;
        }
    }

    private sealed class SyncRun
    {
        internal SyncOutcome Outcome { get; set; }

        internal bool Permanent { get; set; }

        internal bool FromRouter { get; set; }

        /// <summary>Null when this run couldn't compare (no router WAN, or no lookup answer).</summary>
        internal bool? OutsideDiffers { get; set; }
    }

    private void TryUpdate(Action<Action<PluginConfiguration>> update, Action<PluginConfiguration> change)
    {
        try
        {
            update(change);
        }
        catch (Exception e)
        {
            _logger.LogInformation("Trailhead couldn't save a setting after claiming its name again ({Error})", e.GetType().Name);
        }
    }
}
