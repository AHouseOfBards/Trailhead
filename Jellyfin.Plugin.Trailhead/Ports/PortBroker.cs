using System.Globalization;
using System.Text;
using System.Text.Json;
using Campground.Shared.Contracts;
using Campground.Shared.Storage;
using Jellyfin.Plugin.Trailhead.Network;
using Jellyfin.Plugin.Trailhead.Router;
using Jellyfin.Plugin.Trailhead.Settings;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Trailhead.Ports;

/// <summary>Whether a plugin that holds ports is still there to use them.</summary>
internal enum OwnerState
{
    /// <summary>Installed and enabled (or waiting for the restart that loads it).</summary>
    Running,

    /// <summary>Installed but not running: disabled, failed to load, unsupported or superseded. Its forwards close; its approval stays.</summary>
    Stopped,

    /// <summary>Not installed, or marked for deletion. Forwards close and the approval goes.</summary>
    Gone,
}

internal static class GrantStates
{
    internal const string Pending = "pending";
    internal const string Approved = "approved";
}

/// <summary>Why a request was turned away, or how an open went. Codes; the page and the message have the words.</summary>
internal static class PortCodes
{
    internal const string BadRequest = "bad_request";
    internal const string TooMany = "too_many_ports";
    internal const string TooManyRequests = "too_many_requests";
    internal const string Reserved = "reserved_port";
    internal const string JellyfinPort = "jellyfin_port";
    internal const string TrailheadPort = "trailhead_port";
    internal const string Overlap = "overlap";
    internal const string InUse = "port_in_use";
    internal const string PluginGone = "plugin_gone";
    internal const string Journal = "journal_unavailable";
    internal const string Open = "open";
    internal const string Manual = "manual";
    internal const string RouterRefused = "router_refused";
    internal const string Waiting = "waiting";
    internal const string Closed = "closed";
}

/// <summary>One plugin's range: asked for, and maybe approved and open. Kept in port-grants.json.</summary>
internal sealed class PortGrant
{
    public string PluginId { get; set; } = string.Empty;

    public string Purpose { get; set; } = string.Empty;

    public string Protocol { get; set; } = Protocols.Tcp;

    public int FirstPort { get; set; }

    public int LastPort { get; set; }

    public bool NeedsRouterForward { get; set; }

    public bool NeedsHostFirewall { get; set; }

    public string State { get; set; } = GrantStates.Pending;

    public bool Open { get; set; }

    /// <summary>The last open's result (<see cref="PortCodes"/>).</summary>
    public string Outcome { get; set; } = PortCodes.Waiting;

    /// <summary>The firewall command or Docker line to show, when Trailhead couldn't add the rule itself.</summary>
    public string? Command { get; set; }

    /// <summary>Click-by-click steps for the firewall rule when the admin prompt couldn't add it.</summary>
    public FirewallSteps? Steps { get; set; }

    public List<string> ForwardIds { get; set; } = new();

    public string? FirewallId { get; set; }

    public DateTimeOffset RequestedAt { get; set; }

    public DateTimeOffset? ApprovedAt { get; set; }

    /// <summary>
    /// Remove asked for it to go but its router or firewall step failed: it is never reopened, and the sweep, Revoke and
    /// the next Remove try again until it's gone.
    /// </summary>
    public bool Closing { get; set; }

    internal int Count => LastPort - FirstPort + 1;

    internal string Key => PortBroker.KeyOf(PluginId, Protocol, FirstPort, LastPort);
}

internal sealed class PortGrantsFile
{
    public List<PortGrant> Grants { get; set; } = new();
}

/// <summary>What the broker reaches outside itself. Each part may throw; the broker then reports a failure.</summary>
internal sealed class PortBrokerHost
{
    /// <summary>The "Open ports for Campground plugins without asking" toggle. Off by default.</summary>
    internal required Func<bool> AutoApprove { get; init; }

    internal required Action<bool> SetAutoApprove { get; init; }

    internal required Func<int?> EdgePort { get; init; }

    internal required Func<IReadOnlyList<ForwardRecord>> RecordedForwards { get; init; }

    /// <summary>Maps one port, external = internal, recorded under the plugin's id.</summary>
    internal required Func<int, string, string, CancellationToken, Task<MapResult>> Map { get; init; }

    internal required Func<string, CancellationToken, Task<IReadOnlyList<ForwardReport>>> ReleaseForward { get; init; }

    internal required Func<string, PortSpan, CancellationToken, Task<FirewallResult>> OpenFirewall { get; init; }

    internal required Func<string, CancellationToken, Task<FirewallResult>> CloseFirewall { get; init; }

    internal required Func<IReadOnlyList<FirewallRecord>> FirewallRules { get; init; }

    /// <summary>True when something other than Jellyfin's process holds the port here (or it can't be told who).</summary>
    internal required Func<string, int, bool> BoundElsewhere { get; init; }

    internal required Func<string, OwnerState> Owner { get; init; }

    /// <summary>Jellyfin's own ports here, read live (<see cref="JellyfinOwnPorts"/>). Its defaults when it throws.</summary>
    internal Func<JellyfinPortList> JellyfinPorts { get; init; } = () => JellyfinOwnPorts.Defaults;

    internal required Journal Journal { get; init; }

    internal TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>How long a request waits for its ports to open before answering "pending" and carrying on alone.</summary>
    internal TimeSpan AnswerWithin { get; init; } = TimeSpan.FromSeconds(8);
}

/// <summary>
/// <c>campground.ports.v1</c>. A request waits as pending until an admin approves it on Trailhead's
/// page, unless the toggle is on or the same range was approved before. An open range is a router forward per port
/// (through <see cref="RouterMapper"/>, so it is in the recorded list and renewed with Trailhead's own) and, when asked,
/// a host firewall rule. Ranges that overlap Trailhead's listener, Jellyfin's own ports, another approved range or a
/// port something else holds here are refused before the router is asked. Forwards close when the plugin is disabled
/// or uninstalled, judged by Jellyfin's plugin list, never by a silence timer.
/// </summary>
internal sealed class PortBroker : IDisposable
{
    /// <summary>
    /// The widest range one request may hold. Each port is its own router mapping with a read-back, renewed by the lease
    /// task; a WebRTC range of a few dozen fits, and a thousand would keep the router busy for minutes.
    /// </summary>
    internal const int MaxRange = 100;

    /// <summary>
    /// All of one plugin's ranges together. Per request alone, successive requests (1-100, 101-200, ...) could forward
    /// nearly every port here with the toggle on.
    /// </summary>
    internal const int MaxPortsPerPlugin = 100;

    /// <summary>
    /// Requests waiting for the admin: per plugin, and in all. A plugin needs a handful at most; past this the list on the
    /// page stops being something an admin can read, and port-grants.json would grow without end.
    /// </summary>
    internal const int MaxPendingPerPlugin = 10;

    internal const int MaxPending = 50;

    /// <summary>Below this are the system's well-known ports, never a plugin's.</summary>
    internal const int FirstPluginPort = 1024;

    /// <summary>
    /// Remote-admin ports, refused even while nothing listens: one approved while the service is stopped is on the
    /// internet the day it's switched on. 22 and 23 are below 1024 already; they're listed so the list reads whole.
    /// </summary>
    internal static readonly IReadOnlyList<int> RemoteAdminPorts = new[] { 22, 23, 135, 139, 445, 3389, 5900, 5985, 5986 };

    /// <summary>Outside ports Trailhead may use for itself (443, and the one retry port), beside Edge's own port.</summary>
    internal static readonly IReadOnlyList<int> TrailheadOutsidePorts = new[] { 443, 10443 };

    private readonly AtomicJsonFile _file;
    private readonly PortBrokerHost _host;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _stopping = new();

    internal PortBroker(string path, PortBrokerHost host, ILogger logger)
    {
        _file = new AtomicJsonFile(path);
        _host = host;
        _logger = logger;
    }

    internal static string KeyOf(string pluginId, string protocol, int first, int last)
        => string.Create(CultureInfo.InvariantCulture, $"{pluginId}/{protocol.ToLowerInvariant()}/{first}-{last}");

    internal IReadOnlyList<PortGrant> Grants() => Load().Grants;

    internal bool AutoApprove => _host.AutoApprove();

    /// <summary>The capability's <c>request</c>. Never throws.</summary>
    internal async Task<PortStatus> RequestAsync(PortRequest request, CancellationToken ct)
    {
        try
        {
            if (Normalise(request) is not { } r)
            {
                return Status(PortsClient.States.Failed, PortCodes.BadRequest, null);
            }

            // An approval covers exactly what the admin saw: the range, router or not, firewall or not, and the purpose
            //. Taking the newest request's needs on an approved range let a firewall-only approval reopen as a
            // router forward with nobody asked. A changed request closes what the old one opened first.
            if (await ChangedSinceApprovalAsync(r, ct).ConfigureAwait(false))
            {
                await CloseAsync(r.Key, forget: false, CancellationToken.None).ConfigureAwait(false);
            }

            Task<PortGrant>? opening = null;
            PortGrant grant;
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var doc = Load();
                var existing = doc.Grants.FirstOrDefault(g => g.Key == r.Key);
                if (existing is { Closing: true })
                {
                    return Status(PortsClient.States.Failed, PortCodes.Closed, null);
                }

                var auto = Try(_host.AutoApprove, false);
                var changed = existing is not null && !SameAsked(existing, r);
                if (changed)
                {
                    _logger.LogInformation("{Plugin} changed what it asks of {Protocol} {Range}, so it waits for approval again.", r.PluginId, r.Protocol, Range(r));
                    if (LeftOver(existing!))
                    {
                        // Its close failed: kept, so Revoke, the sweep and Remove can still find what's left.
                        existing!.Purpose = r.Purpose;
                        existing.NeedsRouterForward = r.NeedsRouterForward;
                        existing.NeedsHostFirewall = r.NeedsHostFirewall;
                        existing.State = GrantStates.Pending;
                        existing.ApprovedAt = null;
                    }
                    else
                    {
                        doc.Grants.Remove(existing!);
                        existing = null;
                    }
                }

                if ((existing is null || changed) && (Limit(doc, existing ?? r, auto) ?? Refusal(doc, existing ?? r, checkLocal: true)) is { } refused)
                {
                    _logger.LogInformation("Trailhead turned away {Plugin}'s request for {Protocol} {Range} ({Reason}).", r.PluginId, r.Protocol, Range(r), refused);
                    if (changed)
                    {
                        Save(doc);
                    }

                    return Status(PortsClient.States.Failed, refused, null);
                }

                if (existing is null)
                {
                    existing = r;
                    existing.RequestedAt = _host.Time.GetUtcNow();
                    doc.Grants.Add(existing);
                }

                if (existing.State != GrantStates.Approved && auto)
                {
                    existing.State = GrantStates.Approved;
                    existing.ApprovedAt = _host.Time.GetUtcNow();
                }

                Save(doc);
                grant = existing;
                if (NeedsOpening(grant))
                {
                    opening = Task.Run(() => OpenAsync(r.Key, _stopping.Token), CancellationToken.None);
                }
            }
            finally
            {
                _gate.Release();
            }

            if (opening is null)
            {
                return StatusOf(grant);
            }

            // The caller gives up after ten seconds (PortsClient), and a range can take longer. The open goes on either
            // way; the plugin asks for status later.
            var done = await Task.WhenAny(opening, Task.Delay(_host.AnswerWithin, ct)).ConfigureAwait(false);
            return done == opening ? StatusOf(await opening.ConfigureAwait(false)) : Status(PortsClient.States.Pending, PortCodes.Waiting, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return Status(PortsClient.States.Pending, PortCodes.Waiting, null);
        }
        catch (Exception e)
        {
            _logger.LogWarning("Trailhead's port request failed ({Error}).", e.GetType().Name);
            return Status(PortsClient.States.Failed, PortCodes.RouterRefused, null);
        }
    }

    /// <summary>The capability's <c>status</c>. Never throws.</summary>
    internal Task<PortStatus> StatusAsync(PortRequest request, CancellationToken ct)
    {
        try
        {
            if (Normalise(request) is not { } r)
            {
                return Task.FromResult(Status(PortsClient.States.Failed, PortCodes.BadRequest, null));
            }

            var grant = Load().Grants.FirstOrDefault(g => g.Key == r.Key);
            return Task.FromResult(grant is null ? Status(PortsClient.States.Failed, PortCodes.Closed, null) : StatusOf(grant));
        }
        catch (Exception e)
        {
            _logger.LogWarning("Trailhead's port status failed ({Error}).", e.GetType().Name);
            return Task.FromResult(Status(PortsClient.States.Failed, PortCodes.RouterRefused, null));
        }
    }

    /// <summary>
    /// The capability's <c>release</c>: the plugin is done with its range for now. The forwards close; the approval stays,
    /// so asking again reopens without the admin. Never throws.
    /// </summary>
    internal async Task<PortStatus> ReleaseAsync(PortRequest request, CancellationToken ct)
    {
        try
        {
            if (Normalise(request) is not { } r)
            {
                return Status(PortsClient.States.Failed, PortCodes.BadRequest, null);
            }

            var grant = await CloseAsync(r.Key, forget: false, CancellationToken.None).ConfigureAwait(false);
            return grant is null ? Status(PortsClient.States.Failed, PortCodes.Closed, null) : Status(PortsClient.States.Pending, PortCodes.Closed, null);
        }
        catch (Exception e)
        {
            _logger.LogWarning("Trailhead's port release failed ({Error}).", e.GetType().Name);
            return Status(PortsClient.States.Failed, PortCodes.RouterRefused, null);
        }
    }

    /// <summary>The admin approved a pending range on the page. Opens it now. Null when there is no such range.</summary>
    internal async Task<(PortGrant? Grant, string? Refused)> ApproveAsync(string key, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var doc = Load();
            var grant = doc.Grants.FirstOrDefault(g => g.Key == key);
            if (grant is null)
            {
                return (null, null);
            }

            if (Try(() => _host.Owner(grant.PluginId), OwnerState.Gone) != OwnerState.Running)
            {
                return (grant, PortCodes.PluginGone);
            }

            if (grant.State != GrantStates.Approved)
            {
                if (Refusal(doc, grant, checkLocal: true) is { } refused)
                {
                    return (grant, refused);
                }

                grant.State = GrantStates.Approved;
                grant.ApprovedAt = _host.Time.GetUtcNow();
                Save(doc);
            }
        }
        finally
        {
            _gate.Release();
        }

        return (await OpenAsync(key, ct).ConfigureAwait(false), null);
    }

    /// <summary>The admin revoked a range: its forwards and rule close, and the approval goes.</summary>
    internal Task<PortGrant?> RevokeAsync(string key, CancellationToken ct) => CloseAsync(key, forget: true, ct);

    internal void SetAutoApprove(bool on)
    {
        _host.SetAutoApprove(on);
        _logger.LogInformation("Trailhead will {What} plugins' port requests.", on ? "open without asking for" : "ask the admin about");
    }

    /// <summary>
    /// Closes the ranges of plugins that are disabled (approval kept) or gone (approval dropped), from Jellyfin's
    /// plugin list. Run at start and on a schedule. Never throws except on cancellation.
    /// </summary>
    internal async Task SweepAsync(CancellationToken ct)
    {
        IReadOnlyList<PortGrant> grants;
        try
        {
            grants = Load().Grants;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _logger.LogWarning("Trailhead couldn't read its port list ({Error}).", e.GetType().Name);
            return;
        }

        foreach (var grant in grants)
        {
            if (grant.Closing)
            {
                await SweepOneAsync(grant.Key, forget: true, PortCodes.Closed, ct).ConfigureAwait(false);
                continue;
            }

            var state = Try(() => _host.Owner(grant.PluginId), OwnerState.Running);
            if (state == OwnerState.Running)
            {
                // Something else may have started on a port since it opened (sshd, a game server). The check at request
                // time alone left that program on the internet behind the plugin's forward.
                if (grant.Open && grant.State == GrantStates.Approved && HeldElsewhere(grant))
                {
                    _logger.LogInformation("Trailhead is closing {Plugin}'s {Protocol} {Range}: another program here is using a port in it now.", grant.PluginId, grant.Protocol, Range(grant));
                    await SweepOneAsync(grant.Key, forget: false, PortCodes.InUse, ct).ConfigureAwait(false);
                }

                continue;
            }

            if (state == OwnerState.Stopped && !grant.Open)
            {
                continue;
            }

            _logger.LogInformation("Trailhead is closing {Plugin}'s ports: the plugin is {State}.", grant.PluginId, state == OwnerState.Gone ? "uninstalled" : "not running");
            await SweepOneAsync(grant.Key, forget: state == OwnerState.Gone, PortCodes.Closed, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// After Remove has released every recorded forward and rule: every approval goes and the toggle goes off, so
    /// Trailhead leaves nothing behind that would open a port later. A range whose forward or rule is still recorded
    /// (the router or firewall step failed) is kept as still to close, with its journal entries: forgetting it left
    /// forwards the lease task renewed and nothing would ever close.
    /// </summary>
    internal void ForgetAll()
    {
        _gate.Wait();
        try
        {
            var doc = Load();
            var records = Try<IReadOnlyList<ForwardRecord>?>(_host.RecordedForwards, null);
            var rules = Try<IReadOnlyList<FirewallRecord>?>(_host.FirewallRules, null);
            var kept = new List<PortGrant>();
            foreach (var grant in doc.Grants)
            {
                // A list that can't be read might still hold them: kept, not forgotten.
                var forwards = records is null
                    ? grant.ForwardIds
                    : records.Where(f => grant.ForwardIds.Contains(f.Id) || Covers(grant, f)).Select(f => f.Id).ToList();
                var rule = grant.FirewallId is { } id && (rules is null || rules.Any(x => x.Id == id)) ? id : null;
                if (forwards.Count == 0 && rule is null)
                {
                    RemoveJournal(grant);
                    continue;
                }

                grant.ForwardIds = forwards;
                grant.FirewallId = rule;
                grant.Open = forwards.Count > 0;
                grant.Outcome = PortCodes.Closed;
                grant.Closing = true;
                kept.Add(grant);
            }

            _file.Save(new PortGrantsFile { Grants = kept });
            Try(() =>
            {
                _host.SetAutoApprove(false);
                return true;
            }, false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        _stopping.Cancel();
        _stopping.Dispose();
        _gate.Dispose();
    }

    private async Task<PortGrant> OpenAsync(string key, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var doc = Load();
            var grant = doc.Grants.First(g => g.Key == key);
            if (!NeedsOpening(grant))
            {
                return grant;
            }

            // Checked again now, the port holders too: an approval can be days old. A plugin's own listener is in
            // Jellyfin's process, which BoundElsewhere doesn't count, so the plugin never blocks itself.
            if (Refusal(doc, grant, checkLocal: true) is { } refused)
            {
                grant.Outcome = refused;
                Save(doc);
                return grant;
            }

            // Record before you change: the undo journal first, so Remove and a crash both know what to look for.
            try
            {
                var written = JsonSerializer.SerializeToElement(new { grant.PluginId, grant.Protocol, grant.FirstPort, grant.LastPort });
                if (grant.NeedsRouterForward)
                {
                    _host.Journal.Record(JournalKinds.RouterMapping, "ports." + key, null, written);
                }

                if (grant.NeedsHostFirewall)
                {
                    _host.Journal.Record(JournalKinds.FirewallRule, "ports." + key, null, written);
                }
            }
            catch (JournalUnavailableException)
            {
                grant.Outcome = PortCodes.Journal;
                Save(doc);
                return grant;
            }

            var outcome = PortCodes.Open;
            grant.Command = null;
            grant.Steps = null;
            if (grant.NeedsRouterForward)
            {
                outcome = await MapRangeAsync(doc, grant, ct).ConfigureAwait(false);
            }

            if (outcome != PortCodes.RouterRefused && grant.NeedsHostFirewall)
            {
                var id = RuleId(grant);
                var rule = await _host.OpenFirewall(id, new PortSpan(grant.Protocol, grant.FirstPort, grant.LastPort), ct).ConfigureAwait(false);
                grant.FirewallId = id;
                if (rule.Outcome is FirewallOutcome.Manual or FirewallOutcome.Declined or FirewallOutcome.Docker or FirewallOutcome.Failed)
                {
                    grant.Command = rule.Command;
                    grant.Steps = rule.Steps;
                    outcome = PortCodes.Manual;
                }
            }

            grant.Outcome = outcome;
            grant.Open = outcome is PortCodes.Open or PortCodes.Manual;
            if (!grant.Open && !LeftOver(grant))
            {
                RemoveJournal(grant);
            }

            Save(doc);
            _logger.LogInformation("Trailhead opened {Plugin}'s {Protocol} {Range}: {Outcome}.", grant.PluginId, grant.Protocol, Range(grant), outcome);
            return grant;
        }
        finally
        {
            _gate.Release();
        }
    }

    // One mapping per port. A range half open is worse than none (the plugin can't use it and the admin can't tell), so
    // a refusal part way takes back the ones already made, and the port that failed: an add the router took but
    // couldn't read back is kept in the forwards list under the plugin's name, and dropping it there left a forward
    // that nothing would close and the lease task renewed.
    private async Task<string> MapRangeAsync(PortGrantsFile doc, PortGrant grant, CancellationToken ct)
    {
        // A reopen keeps what an earlier release couldn't take back; replacing the list lost those ids.
        var made = new List<string>(grant.ForwardIds);
        var manual = false;
        for (var port = grant.FirstPort; port <= grant.LastPort; port++)
        {
            var result = await _host.Map(port, grant.Protocol, grant.PluginId, ct).ConfigureAwait(false);
            switch (result.Outcome)
            {
                case MapOutcome.Mapped or MapOutcome.MappedWithLease:
                    if (result.Forward is { } f && !made.Contains(f.Id))
                    {
                        made.Add(f.Id);
                    }

                    break;
                case MapOutcome.AlreadyForwarded:
                    // The admin forwarded it by hand already; nothing of ours to keep or later delete.
                    break;
                case MapOutcome.NoRouter or MapOutcome.NoLanAddress:
                    manual = true;
                    break;
                default:
                    if (result.Forward is { } kept && !made.Contains(kept.Id))
                    {
                        made.Add(kept.Id);
                    }

                    grant.ForwardIds = await ReleaseAllAsync(doc, grant, made, CancellationToken.None).ConfigureAwait(false);
                    return PortCodes.RouterRefused;
            }

            if (manual)
            {
                break;
            }
        }

        grant.ForwardIds = made;
        return manual ? PortCodes.Manual : PortCodes.Open;
    }

    private async Task<PortGrant?> CloseAsync(string key, bool forget, CancellationToken ct, string outcome = PortCodes.Closed)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var doc = Load();
            var grant = doc.Grants.FirstOrDefault(g => g.Key == key);
            if (grant is null)
            {
                return null;
            }

            // Every recorded forward of this plugin in the range, not just the ids the grant kept: an id lost on the way
            // (a failed open, an older copy) still closes here.
            var left = await ReleaseAllAsync(doc, grant, grant.ForwardIds, ct).ConfigureAwait(false);

            if (grant.FirewallId is { } rule)
            {
                var closed = await _host.CloseFirewall(rule, ct).ConfigureAwait(false);
                grant.Command = closed.Outcome == FirewallOutcome.Removed ? null : closed.Command;
                grant.Steps = closed.Outcome == FirewallOutcome.Removed ? null : closed.Steps;
                if (closed.Outcome == FirewallOutcome.Removed)
                {
                    grant.FirewallId = null;
                }
            }

            grant.ForwardIds = left;
            grant.Open = left.Count > 0;
            grant.Outcome = outcome;
            if (!LeftOver(grant))
            {
                RemoveJournal(grant);
            }

            if ((forget || grant.Closing) && !LeftOver(grant))
            {
                doc.Grants.Remove(grant);
            }

            Save(doc);
            return grant;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task SweepOneAsync(string key, bool forget, string outcome, CancellationToken ct)
    {
        try
        {
            await CloseAsync(key, forget, ct, outcome).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _logger.LogWarning("Trailhead couldn't close a plugin's ports ({Error}).", e.GetType().Name);
        }
    }

    /// <summary>
    /// Releases <paramref name="ids"/> and every recorded forward of the grant's plugin in its range. Returns the ids
    /// still recorded after: the ones the router didn't let go, or all of them when the list can't be read.
    /// </summary>
    private async Task<List<string>> ReleaseAllAsync(PortGrantsFile doc, PortGrant grant, IEnumerable<string> ids, CancellationToken ct)
    {
        var all = ids.Where(id => !string.IsNullOrEmpty(id)).Distinct().ToList();
        foreach (var record in OwnedRecords(doc, grant) ?? Array.Empty<ForwardRecord>())
        {
            if (!all.Contains(record.Id))
            {
                all.Add(record.Id);
            }
        }

        var left = new List<string>();
        foreach (var id in all)
        {
            try
            {
                // Never null here: a null id is "every forward" to the mapper.
                var reports = await _host.ReleaseForward(id, ct).ConfigureAwait(false);
                if (reports.Any(r => r.Outcome is not (ForwardOutcome.Released or ForwardOutcome.LeftAlone)))
                {
                    left.Add(id);
                }
            }
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _logger.LogInformation("Trailhead couldn't release a plugin's forward ({Error}).", e.GetType().Name);
                left.Add(id);
            }
        }

        if (OwnedRecords(doc, grant) is not { } after)
        {
            return all;
        }

        foreach (var record in after)
        {
            if (!left.Contains(record.Id))
            {
                left.Add(record.Id);
            }
        }

        return left;
    }

    /// <summary>
    /// The recorded forwards that are this grant's: its plugin's, its protocol, in its range, and not inside another
    /// approved range of the same plugin. Null when the list can't be read.
    /// </summary>
    private IReadOnlyList<ForwardRecord>? OwnedRecords(PortGrantsFile doc, PortGrant grant)
    {
        var records = Try<IReadOnlyList<ForwardRecord>?>(_host.RecordedForwards, null);
        return records?
            .Where(f => Covers(grant, f) && !doc.Grants.Any(g => g.Key != grant.Key && g.State == GrantStates.Approved && Covers(g, f)))
            .ToList();
    }

    private static bool Covers(PortGrant g, ForwardRecord f)
        => string.Equals(f.Owner, g.PluginId, StringComparison.Ordinal)
           && string.Equals(f.Protocol, g.Protocol, StringComparison.OrdinalIgnoreCase)
           && f.ExternalPort >= g.FirstPort && f.ExternalPort <= g.LastPort;

    /// <summary>A forward or a firewall rule of this grant's is still recorded, so its journal entry stays.</summary>
    private static bool LeftOver(PortGrant g) => g.ForwardIds.Count > 0 || g.FirewallId is not null;

    private static bool SameAsked(PortGrant g, PortGrant r)
        => g.NeedsRouterForward == r.NeedsRouterForward && g.NeedsHostFirewall == r.NeedsHostFirewall
           && string.Equals(g.Purpose, r.Purpose, StringComparison.Ordinal);

    private async Task<bool> ChangedSinceApprovalAsync(PortGrant r, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return Load().Grants.FirstOrDefault(g => g.Key == r.Key) is { State: GrantStates.Approved, Closing: false } g && !SameAsked(g, r);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>A new request past the caps, or null. The total counts every range the plugin holds or waits for.</summary>
    private static string? Limit(PortGrantsFile doc, PortGrant r, bool auto)
    {
        var others = doc.Grants.Where(g => g.Key != r.Key).ToList();
        if (others.Where(g => g.PluginId == r.PluginId).Sum(g => g.Count) + r.Count > MaxPortsPerPlugin)
        {
            return PortCodes.TooMany;
        }

        var waiting = others.Where(g => g.State != GrantStates.Approved).ToList();
        if (!auto && (waiting.Count(g => g.PluginId == r.PluginId) >= MaxPendingPerPlugin || waiting.Count >= MaxPending))
        {
            return PortCodes.TooManyRequests;
        }

        return null;
    }

    // Unknown counts as held, as at request time.
    private bool HeldElsewhere(PortGrant g)
    {
        for (var port = g.FirstPort; port <= g.LastPort; port++)
        {
            var p = port;
            if (Try(() => _host.BoundElsewhere(g.Protocol, p), true))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Why <paramref name="r"/> can't be granted, or null. Nothing is asked of the router to decide.</summary>
    private string? Refusal(PortGrantsFile doc, PortGrant r, bool checkLocal)
    {
        var tcp = r.Protocol == Protocols.Tcp;
        bool Within(int port) => port >= r.FirstPort && port <= r.LastPort;

        // Jellyfin's real ports, from its settings: its own listener is in this process, so the in-use check below
        // never sees it, and a fixed 8096 let a plugin forward Jellyfin's plain HTTP when it ran elsewhere.
        if (Try(_host.JellyfinPorts, JellyfinOwnPorts.Defaults).All.Any(j => string.Equals(j.Protocol, r.Protocol, StringComparison.OrdinalIgnoreCase) && Within(j.Port)))
        {
            return PortCodes.JellyfinPort;
        }

        // Trailhead's own: the listener's port and the outside ports it may use, whether or not they're open right now.
        if (tcp && (TrailheadOutsidePorts.Any(Within) || (Try(_host.EdgePort, null) is { } edge && Within(edge))))
        {
            return PortCodes.TrailheadPort;
        }

        if (r.FirstPort < FirstPluginPort || RemoteAdminPorts.Any(Within))
        {
            return PortCodes.Reserved;
        }

        // Unknown counts as taken: a forward list that can't be read might hold anything.
        var recorded = Try<IReadOnlyList<ForwardRecord>?>(_host.RecordedForwards, null);
        if (recorded is null || recorded.Any(f => f.Protocol == r.Protocol && Within(f.ExternalPort) && !string.Equals(f.Owner, r.PluginId, StringComparison.Ordinal)))
        {
            return PortCodes.Overlap;
        }

        // Approved ranges stay reserved while their plugin isn't listening.
        if (doc.Grants.Any(g => g.Key != r.Key && g.State == GrantStates.Approved && g.Protocol == r.Protocol && g.FirstPort <= r.LastPort && r.FirstPort <= g.LastPort))
        {
            return PortCodes.Overlap;
        }

        if (checkLocal)
        {
            for (var port = r.FirstPort; port <= r.LastPort; port++)
            {
                if (Try(() => _host.BoundElsewhere(r.Protocol, port), true))
                {
                    return PortCodes.InUse;
                }
            }
        }

        return null;
    }

    // A release the router missed leaves Open set (its forwards are still recorded) with the outcome closed. Such a
    // grant is opened again on the next request; skipping it left the plugin waiting for good.
    private static bool NeedsOpening(PortGrant g)
        => g.State == GrantStates.Approved && !g.Closing && (!g.Open || g.Outcome == PortCodes.Closed);

    private PortStatus StatusOf(PortGrant g)
    {
        if (g.State != GrantStates.Approved)
        {
            return Status(PortsClient.States.Pending, PortCodes.Waiting, null);
        }

        return g.Outcome switch
        {
            PortCodes.Open when g.Open => Status(PortsClient.States.Open, PortCodes.Open, null),
            PortCodes.Manual => Status(PortsClient.States.Manual, PortCodes.Manual, Instructions(g)),
            PortCodes.Closed or PortCodes.Waiting => Status(PortsClient.States.Pending, g.Outcome, null),
            _ => Status(PortsClient.States.Failed, g.Outcome, Instructions(g)),
        };
    }

    private static string Instructions(PortGrant g)
    {
        var text = PortsClient.ManualInstructions(new PortRequest(g.PluginId, g.Purpose, g.Protocol, g.FirstPort, g.LastPort, g.NeedsRouterForward, g.NeedsHostFirewall));
        return g.Command is { Length: > 0 } command ? text + "\n" + command : text;
    }

    private static PortStatus Status(string state, string code, string? manual)
        => new(state, UiText.English("ports.status." + code), manual);

    private static PortGrant? Normalise(PortRequest? request)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.PluginId) || request.PluginId.Length > 64)
        {
            return null;
        }

        var id = request.PluginId.Trim().ToLowerInvariant();
        if (!id.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '.'))
        {
            return null;
        }

        string protocol;
        try
        {
            protocol = Protocols.Normalise(request.Protocol);
        }
        catch (ArgumentException)
        {
            return null;
        }

        if (request.FirstPort is < 1 or > 65535 || request.LastPort is < 1 or > 65535 || request.LastPort < request.FirstPort
            || request.LastPort - request.FirstPort + 1 > MaxRange)
        {
            return null;
        }

        var purpose = CleanText(request.Purpose, 80);
        return new PortGrant
        {
            PluginId = id,
            Purpose = purpose,
            Protocol = protocol,
            FirstPort = request.FirstPort,
            LastPort = request.LastPort,
            NeedsRouterForward = request.NeedsRouterForward,
            NeedsHostFirewall = request.NeedsHostFirewall,
        };
    }

    /// <summary>
    /// Text a plugin wrote, as the admin will read it: no control characters, and no format characters, which are where
    /// the bidi overrides and isolates (U+202A-202E, U+2066-2069) live. Dropping only controls let U+202E turn
    /// "UDP 50000 (game)" around on the approval line. Line and paragraph separators go too. Cut at a whole character.
    /// </summary>
    internal static string CleanText(string? text, int max)
    {
        var b = new StringBuilder();
        foreach (var r in (text ?? string.Empty).EnumerateRunes())
        {
            var category = Rune.GetUnicodeCategory(r);
            if (category is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator
                || r.Value is (>= 0x202A and <= 0x202E) or (>= 0x2066 and <= 0x2069))
            {
                continue;
            }

            if (b.Length + r.Utf16SequenceLength > max)
            {
                break;
            }

            b.Append(r.ToString());
        }

        return b.ToString().Trim();
    }

    // "Trailhead <id>": letters, digits and hyphens, at most 40 (FirewallCommands.CheckId).
    private static string RuleId(PortGrant g)
    {
        var name = new string(g.PluginId.Where(char.IsAsciiLetterOrDigit).Take(12).ToArray());
        return string.Create(CultureInfo.InvariantCulture, $"{name}-{g.Protocol.ToLowerInvariant()}-{g.FirstPort}-{g.LastPort}");
    }

    private void RemoveJournal(PortGrant grant)
    {
        try
        {
            var ids = new[] { JournalKinds.RouterMapping, JournalKinds.FirewallRule }
                .Select(kind => _host.Journal.Find(kind, "ports." + grant.Key)?.Id)
                .OfType<string>()
                .ToList();
            _host.Journal.Remove(ids);
        }
        catch (Exception e) when (e is IOException or JsonException or JournalUnavailableException or UnauthorizedAccessException)
        {
            _logger.LogInformation("Trailhead couldn't tidy the undo journal for a plugin's ports ({Error}).", e.GetType().Name);
        }
    }

    private static string Range(PortGrant g) => g.FirstPort == g.LastPort
        ? g.FirstPort.ToString(CultureInfo.InvariantCulture)
        : string.Create(CultureInfo.InvariantCulture, $"{g.FirstPort}-{g.LastPort}");

    private PortGrantsFile Load() => _file.Load<PortGrantsFile>() ?? new PortGrantsFile();

    private void Save(PortGrantsFile doc) => _file.Save(doc);

    private T Try<T>(Func<T> read, T fallback)
    {
        try
        {
            return read();
        }
        catch (Exception e)
        {
            _logger.LogInformation("Trailhead's port broker couldn't read a part ({Error}).", e.GetType().Name);
            return fallback;
        }
    }
}
