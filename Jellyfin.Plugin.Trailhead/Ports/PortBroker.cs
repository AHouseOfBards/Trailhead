using System.Globalization;
using System.Text.Json;
using Campground.Shared.Contracts;
using Campground.Shared.Storage;
using Jellyfin.Plugin.Trailhead.Network;
using Jellyfin.Plugin.Trailhead.Router;
using Jellyfin.Plugin.Trailhead.Settings;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Trailhead.Ports;

/// <summary>Whether a plugin that holds ports is still there to use them (T28).</summary>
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

    public List<string> ForwardIds { get; set; } = new();

    public string? FirewallId { get; set; }

    public DateTimeOffset RequestedAt { get; set; }

    public DateTimeOffset? ApprovedAt { get; set; }

    internal string Key => PortBroker.KeyOf(PluginId, Protocol, FirstPort, LastPort);
}

internal sealed class PortGrantsFile
{
    public List<PortGrant> Grants { get; set; } = new();
}

/// <summary>What the broker reaches outside itself. Each part may throw; the broker then reports a failure.</summary>
internal sealed class PortBrokerHost
{
    /// <summary>The "Open ports for Campground plugins without asking" toggle (T10). Off by default.</summary>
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

    internal required Journal Journal { get; init; }

    internal TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>How long a request waits for its ports to open before answering "pending" and carrying on alone.</summary>
    internal TimeSpan AnswerWithin { get; init; } = TimeSpan.FromSeconds(8);
}

/// <summary>
/// <c>campground.ports.v1</c> (T10, T28, 03 §6). A request waits as pending until an admin approves it on Trailhead's
/// page, unless the toggle is on or the same range was approved before. An open range is a router forward per port
/// (through <see cref="RouterMapper"/>, so it is in the recorded list and renewed with Trailhead's own) and, when asked,
/// a host firewall rule. Ranges that overlap Trailhead's listener, Jellyfin's own ports, another approved range or a
/// port something else holds here are refused before the router is asked. Forwards close when the plugin is disabled
/// or uninstalled, judged by Jellyfin's plugin list, never by a silence timer (T28).
/// </summary>
internal sealed class PortBroker : IDisposable
{
    /// <summary>
    /// The widest range one request may hold. Each port is its own router mapping with a read-back, renewed by the lease
    /// task; a WebRTC range of a few dozen fits, and a thousand would keep the router busy for minutes.
    /// </summary>
    internal const int MaxRange = 100;

    /// <summary>Jellyfin's own ports, never forwarded for anyone (T48, T51).</summary>
    internal static readonly IReadOnlyList<(string Protocol, int Port)> JellyfinPorts = OldForwards.JellyfinPorts;

    /// <summary>Outside ports Trailhead may use for itself (443, and the T33 retry), beside Edge's own port.</summary>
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

            Task<PortGrant>? opening = null;
            PortGrant grant;
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var doc = Load();
                var existing = doc.Grants.FirstOrDefault(g => g.Key == r.Key);
                if (existing is null && Refusal(doc, r, checkLocal: true) is { } refused)
                {
                    _logger.LogInformation("Trailhead turned away {Plugin}'s request for {Protocol} {Range} ({Reason}).", r.PluginId, r.Protocol, Range(r), refused);
                    return Status(PortsClient.States.Failed, refused, null);
                }

                if (existing is null)
                {
                    existing = r;
                    existing.RequestedAt = _host.Time.GetUtcNow();
                    doc.Grants.Add(existing);
                }
                else
                {
                    // The plugin may say different things about what it needs; the newest request wins for those.
                    existing.Purpose = r.Purpose;
                    existing.NeedsRouterForward = r.NeedsRouterForward;
                    existing.NeedsHostFirewall = r.NeedsHostFirewall;
                }

                if (existing.State != GrantStates.Approved && Try(_host.AutoApprove, false))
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
    /// so asking again reopens without the admin (T28). Never throws.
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
    /// T28: closes the ranges of plugins that are disabled (approval kept) or gone (approval dropped), from Jellyfin's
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
            var state = Try(() => _host.Owner(grant.PluginId), OwnerState.Running);
            if (state == OwnerState.Running)
            {
                continue;
            }

            if (state == OwnerState.Stopped && !grant.Open)
            {
                continue;
            }

            _logger.LogInformation("Trailhead is closing {Plugin}'s ports: the plugin is {State}.", grant.PluginId, state == OwnerState.Gone ? "uninstalled" : "not running");
            try
            {
                await CloseAsync(grant.Key, forget: state == OwnerState.Gone, ct).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                _logger.LogWarning("Trailhead couldn't close a plugin's ports ({Error}).", e.GetType().Name);
            }
        }
    }

    /// <summary>
    /// After Remove has released every recorded forward and rule: nothing of the broker's is left open, every approval
    /// goes and the toggle goes off, so Trailhead leaves nothing behind that would open a port later.
    /// </summary>
    internal void ForgetAll()
    {
        _gate.Wait();
        try
        {
            foreach (var grant in Load().Grants)
            {
                RemoveJournal(grant);
            }

            _file.Save(new PortGrantsFile());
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

            // A range approved earlier is the plugin's own; its own listener on it is expected. Only the others count.
            if (Refusal(doc, grant, checkLocal: false) is { } refused)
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
            if (grant.NeedsRouterForward)
            {
                outcome = await MapRangeAsync(grant, ct).ConfigureAwait(false);
            }

            if (outcome != PortCodes.RouterRefused && grant.NeedsHostFirewall)
            {
                var id = RuleId(grant);
                var rule = await _host.OpenFirewall(id, new PortSpan(grant.Protocol, grant.FirstPort, grant.LastPort), ct).ConfigureAwait(false);
                grant.FirewallId = id;
                if (rule.Outcome is FirewallOutcome.Manual or FirewallOutcome.Docker or FirewallOutcome.Failed)
                {
                    grant.Command = rule.Command;
                    outcome = PortCodes.Manual;
                }
            }

            grant.Outcome = outcome;
            grant.Open = outcome is PortCodes.Open or PortCodes.Manual;
            if (!grant.Open)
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
    // a refusal part way takes back the ones already made.
    private async Task<string> MapRangeAsync(PortGrant grant, CancellationToken ct)
    {
        var made = new List<string>();
        var manual = false;
        for (var port = grant.FirstPort; port <= grant.LastPort; port++)
        {
            var result = await _host.Map(port, grant.Protocol, grant.PluginId, ct).ConfigureAwait(false);
            switch (result.Outcome)
            {
                case MapOutcome.Mapped or MapOutcome.MappedWithLease:
                    if (result.Forward is { } f)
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
                    foreach (var id in made)
                    {
                        await _host.ReleaseForward(id, CancellationToken.None).ConfigureAwait(false);
                    }

                    grant.ForwardIds.Clear();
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

    private async Task<PortGrant?> CloseAsync(string key, bool forget, CancellationToken ct)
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

            var left = new List<string>();
            foreach (var id in grant.ForwardIds)
            {
                var reports = await _host.ReleaseForward(id, ct).ConfigureAwait(false);
                if (reports.Any(r => r.Outcome is not (ForwardOutcome.Released or ForwardOutcome.LeftAlone)))
                {
                    left.Add(id);
                }
            }

            if (grant.FirewallId is { } rule)
            {
                var closed = await _host.CloseFirewall(rule, ct).ConfigureAwait(false);
                grant.Command = closed.Outcome == FirewallOutcome.Removed ? null : closed.Command;
                if (closed.Outcome == FirewallOutcome.Removed)
                {
                    grant.FirewallId = null;
                }
            }

            grant.ForwardIds = left;
            grant.Open = left.Count > 0;
            grant.Outcome = PortCodes.Closed;
            if (!grant.Open && grant.FirewallId is null)
            {
                RemoveJournal(grant);
            }

            if (forget && !grant.Open && grant.FirewallId is null)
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

    /// <summary>Why <paramref name="r"/> can't be granted, or null. Nothing is asked of the router to decide.</summary>
    private string? Refusal(PortGrantsFile doc, PortGrant r, bool checkLocal)
    {
        var tcp = r.Protocol == Protocols.Tcp;
        bool Within(int port) => port >= r.FirstPort && port <= r.LastPort;

        if (JellyfinPorts.Any(j => j.Protocol == r.Protocol && Within(j.Port)))
        {
            return PortCodes.JellyfinPort;
        }

        // Trailhead's own: the listener's port and the outside ports it may use, whether or not they're open right now.
        if (tcp && (TrailheadOutsidePorts.Any(Within) || (Try(_host.EdgePort, null) is { } edge && Within(edge))))
        {
            return PortCodes.TrailheadPort;
        }

        // Unknown counts as taken: a forward list that can't be read might hold anything.
        var recorded = Try<IReadOnlyList<ForwardRecord>?>(_host.RecordedForwards, null);
        if (recorded is null || recorded.Any(f => f.Protocol == r.Protocol && Within(f.ExternalPort) && !string.Equals(f.Owner, r.PluginId, StringComparison.Ordinal)))
        {
            return PortCodes.Overlap;
        }

        // Approved ranges stay reserved while their plugin isn't listening (03 §6).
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
        => g.State == GrantStates.Approved && (!g.Open || g.Outcome == PortCodes.Closed);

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

        var purpose = new string((request.Purpose ?? string.Empty).Where(c => !char.IsControl(c)).ToArray()).Trim();
        return new PortGrant
        {
            PluginId = id,
            Purpose = purpose.Length > 80 ? purpose[..80] : purpose,
            Protocol = protocol,
            FirstPort = request.FirstPort,
            LastPort = request.LastPort,
            NeedsRouterForward = request.NeedsRouterForward,
            NeedsHostFirewall = request.NeedsHostFirewall,
        };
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
