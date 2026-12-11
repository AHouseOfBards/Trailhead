using System.Text.Json;
using Jellyfin.Plugin.Trailhead.Configuration;
using Jellyfin.Plugin.Trailhead.Network;
using Jellyfin.Plugin.Trailhead.Router;
using Jellyfin.Plugin.Trailhead.Settings;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Trailhead.Wizard;

/// <summary>The parts of Remove, in the order they run (T11).</summary>
internal static class RemoveParts
{
    internal const string Router = "router";
    internal const string Firewall = "firewall";
    internal const string Settings = "settings";
    internal const string Listener = "listener";
    internal const string Name = "name";
    internal const string Certificate = "certificate";
    internal const string Setup = "setup";
    internal const string Restart = "restart";
}

/// <summary>How one part of Remove went. Codes only.</summary>
internal static class PartOutcomes
{
    internal const string Done = "done";
    internal const string Nothing = "nothing_to_do";
    internal const string Partly = "partly";
    internal const string Failed = "failed";
    internal const string Kept = "kept";
    internal const string NotOurs = "not_ours";
    internal const string Skipped = "skipped";
}

/// <summary>One part's result, with an item per thing it touched (a forward, a setting...).</summary>
internal sealed record RemovePart(string Part, string Outcome, IReadOnlyList<RemoveItem> Items);

internal sealed record RemoveItem(string Id, string What, string Outcome, string? Detail = null);

/// <summary>A Jellyfin setting Remove would put back, shown first so the admin can keep any (T11).</summary>
internal sealed record SettingToRestore(string Id, string Key, JsonElement? Before, JsonElement? Written, DateTimeOffset At);

/// <summary>What Remove would do, before it does it.</summary>
internal sealed record RemovePlan(
    IReadOnlyList<SettingToRestore> Settings,
    IReadOnlyList<ForwardRecord> Forwards,
    IReadOnlyList<FirewallRecord> FirewallRules,
    string? Name,
    bool DeletesName,
    bool HasCertificate,
    bool RestartNeeded);

/// <summary>What Remove reaches. Each function may throw: that part then fails and the rest still run.</summary>
internal sealed class RemoveEnvironment
{
    internal required Func<PluginConfiguration> Config { get; init; }

    internal required Action<Action<PluginConfiguration>> UpdateConfig { get; init; }

    internal required Journal Journal { get; init; }

    internal required SetupProgress Progress { get; init; }

    internal required Func<IReadOnlyList<ForwardRecord>> Forwards { get; init; }

    internal required Func<CancellationToken, Task<IReadOnlyList<ForwardReport>>> ReleaseForwards { get; init; }

    internal required Func<IReadOnlyList<FirewallRecord>> FirewallRules { get; init; }

    internal required Func<CancellationToken, Task<IReadOnlyList<FirewallResult>>> CloseFirewall { get; init; }

    internal required Func<IReadOnlyCollection<string>, CancellationToken, Task<IReadOnlyList<RestoreResult>>> RestoreSettings { get; init; }

    internal required Func<CancellationToken, Task> StopEdge { get; init; }

    /// <summary>Jellyfin's saved PublishedServerUriBySubnet entries, read after the settings step.</summary>
    internal required Func<IReadOnlyList<string>> PublishedUrls { get; init; }

    /// <summary>Deletes a Dynu name made by Trailhead: the sealed key, the name. Returns an outcome code.</summary>
    internal required Func<string, string, CancellationToken, Task<string>> DeleteName { get; init; }

    /// <summary>
    /// The DNS lock the address sync holds (<c>trailhead.locks/dns</c>). The Name step takes it, so a sync can't see
    /// the name gone part way and claim it again (T52) after Remove deleted it.
    /// </summary>
    internal SemaphoreSlim? DnsLock { get; init; }

    internal required Func<bool> HasCertificate { get; init; }

    internal required Action DeleteCertificate { get; init; }

    internal required Jellyfin.Plugin.Trailhead.Settings.IJellyfinRestart Restart { get; init; }
}

/// <summary>
/// Remove (T11), and the same undo from the uninstall hook (T24). The order is the safety: the router forwards and
/// firewall rules go first, so outside traffic stops before Jellyfin stops trusting Edge; then Jellyfin's settings
/// come back from the journal (minus the ones the admin keeps), Edge stops and gives its port back, the Dynu name goes
/// only if Trailhead made it, the certificate goes if asked, and Jellyfin restarts (T29) to take Known proxies out of
/// effect. Every part reports its own result, and a part that fails doesn't stop the ones after it.
/// </summary>
internal sealed class Remover
{
    // A sync is a lookup plus a few Dynu calls, each with its own timeout; two minutes is well past one.
    private static readonly TimeSpan DnsLockWait = TimeSpan.FromMinutes(2);

    private readonly RemoveEnvironment _env;
    private readonly ILogger _logger;

    internal Remover(RemoveEnvironment env, ILogger logger)
    {
        _env = env;
        _logger = logger;
    }

    internal RemovePlan Plan()
    {
        var config = _env.Config();
        var settings = Try(() => _env.Journal.Entries().Where(e => e.Kind == JournalKinds.JellyfinSetting)
            .Select(e => new SettingToRestore(e.Id, e.Key, e.Before, e.Written, e.At)).ToList(), new List<SettingToRestore>());
        var name = NameToDelete(config, out var deletes);
        return new RemovePlan(
            settings,
            Try(() => _env.Forwards().ToList(), new List<ForwardRecord>()),
            Try(() => _env.FirewallRules().ToList(), new List<FirewallRecord>()),
            name,
            deletes,
            Try(_env.HasCertificate, false),
            settings.Count > 0);
    }

    /// <summary>
    /// Runs Remove. <paramref name="keep"/> are journal ids of Jellyfin settings to leave as they are now (their
    /// entries are dropped, so Trailhead stops watching them). With <paramref name="restart"/> false (uninstall), what
    /// still needs a restart is logged instead. Never throws.
    /// </summary>
    internal async Task<IReadOnlyList<RemovePart>> RunAsync(IReadOnlyCollection<string> keep, bool deleteCertificate, bool restart, CancellationToken ct)
    {
        var parts = new List<RemovePart>();
        var config = Try(_env.Config, new PluginConfiguration());

        parts.Add(await PartAsync(RemoveParts.Router, async () =>
        {
            var reports = await _env.ReleaseForwards(ct).ConfigureAwait(false);
            var items = reports.Select(r => new RemoveItem(r.Record.Id, r.Record.ExternalPort + "/" + r.Record.Protocol, r.Outcome.ToString())).ToList();
            var left = reports.Count(r => r.Outcome is not (ForwardOutcome.Released or ForwardOutcome.LeftAlone));
            return (Outcome(items.Count, left), items);
        }).ConfigureAwait(false));

        parts.Add(await PartAsync(RemoveParts.Firewall, async () =>
        {
            var results = await _env.CloseFirewall(ct).ConfigureAwait(false);
            var items = results.Select(r => new RemoveItem(r.RuleName, r.RuleName, r.Outcome.ToString(), r.Command)).ToList();
            var left = results.Count(r => r.Outcome != FirewallOutcome.Removed);
            return (Outcome(items.Count, left), items);
        }).ConfigureAwait(false));

        var restored = false;
        parts.Add(await PartAsync(RemoveParts.Settings, async () =>
        {
            var entries = _env.Journal.Entries().Where(e => e.Kind == JournalKinds.JellyfinSetting).ToList();
            var kept = entries.Where(e => keep.Contains(e.Id)).ToList();
            var undo = entries.Where(e => !keep.Contains(e.Id)).Select(e => e.Id).ToList();
            var items = new List<RemoveItem>();
            if (undo.Count > 0)
            {
                var results = await _env.RestoreSettings(undo, ct).ConfigureAwait(false);
                items.AddRange(results.Select(r => new RemoveItem(r.Id, r.Key, r.Outcome.ToString(), r.Problem)));
                restored = results.Any(r => r.Outcome == RestoreOutcome.Restored);
            }

            // Kept means the admin's from now on: the entry goes, so drift and a later Remove leave it alone.
            _env.Journal.Remove(kept.Select(e => e.Id));
            items.AddRange(kept.Select(e => new RemoveItem(e.Id, e.Key, PartOutcomes.Kept)));
            var left = items.Count(i => i.Outcome is not (nameof(RestoreOutcome.Restored) or nameof(RestoreOutcome.AlreadyBefore) or PartOutcomes.Kept));
            return (Outcome(items.Count, left), items);
        }).ConfigureAwait(false));

        parts.Add(await PartAsync(RemoveParts.Listener, async () =>
        {
            await _env.StopEdge(ct).ConfigureAwait(false);
            return (PartOutcomes.Done, new List<RemoveItem>());
        }).ConfigureAwait(false));

        var nameLeft = false;
        parts.Add(await PartAsync(RemoveParts.Name, async () =>
        {
            var name = NameToDelete(config, out var deletes);
            if (name is null)
            {
                return (PartOutcomes.Nothing, new List<RemoveItem>());
            }

            if (!deletes)
            {
                // A name the admin made in Dynu's panel is theirs (T11): never deleted.
                return (PartOutcomes.NotOurs, new List<RemoveItem> { new(name, name, PartOutcomes.NotOurs) });
            }

            // Left until proven gone: a throw below must not let the Setup step forget a name still on Dynu.
            nameLeft = true;
            if (StillPublished(_env.PublishedUrls(), name))
            {
                // The admin kept Trailhead's published URL, or the restore left it. Deleting the name would let anyone
                // claim it, get a certificate, and receive the clients Jellyfin sends there. Kept for a later Remove.
                return (PartOutcomes.Kept, new List<RemoveItem> { new(name, name, PartOutcomes.Kept, "still_published") });
            }

            // Under the address sync's lock, and with the name cleared before it is deleted: a sync part way through
            // used to find the name gone, see it was Trailhead's, and claim it again (T52) just as Remove forgot it.
            // A sync that can't be waited out leaves the name for a later Remove rather than racing it.
            var dns = _env.DnsLock;
            if (dns is not null && !await dns.WaitAsync(DnsLockWait, ct).ConfigureAwait(false))
            {
                return (PartOutcomes.Failed, new List<RemoveItem> { new(name, name, NameDeleteOutcomes.Busy) });
            }

            try
            {
                _env.UpdateConfig(c =>
                {
                    c.Hostname = string.Empty;
                    c.PendingName = string.Empty;
                });
                var outcome = await _env.DeleteName(config.DynuKey, name, ct).ConfigureAwait(false);
                nameLeft = outcome is not (NameDeleteOutcomes.Deleted or NameDeleteOutcomes.AlreadyGone);
                return (nameLeft ? PartOutcomes.Failed : PartOutcomes.Done, new List<RemoveItem> { new(name, name, outcome) });
            }
            finally
            {
                dns?.Release();
            }
        }).ConfigureAwait(false));

        parts.Add(await PartAsync(RemoveParts.Certificate, () =>
        {
            if (!_env.HasCertificate())
            {
                return Task.FromResult((PartOutcomes.Nothing, new List<RemoveItem>()));
            }

            if (!deleteCertificate)
            {
                return Task.FromResult((PartOutcomes.Kept, new List<RemoveItem>()));
            }

            _env.DeleteCertificate();
            return Task.FromResult((PartOutcomes.Done, new List<RemoveItem>()));
        }).ConfigureAwait(false));

        parts.Add(await PartAsync(RemoveParts.Setup, () =>
        {
            // The name and the proxy choice go, so Edge stays off after the restart. A name Trailhead made whose delete
            // failed keeps its record and the key, so the next Remove can try again; nothing else will use them.
            _env.UpdateConfig(c =>
            {
                c.Hostname = string.Empty;
                c.PendingName = string.Empty;
                c.KeepMyProxy = false;
                if (!nameLeft)
                {
                    c.NameCreatedByTrailhead = string.Empty;
                    c.DynuKey = string.Empty;
                }
            });
            _env.Progress.Clear();
            return Task.FromResult((PartOutcomes.Done, new List<RemoveItem>()));
        }).ConfigureAwait(false));

        if (restart && restored)
        {
            parts.Add(await PartAsync(RemoveParts.Restart, () =>
                Task.FromResult((_env.Restart.Restart() ? PartOutcomes.Done : PartOutcomes.Failed, new List<RemoveItem>()))).ConfigureAwait(false));
        }
        else if (restored)
        {
            _logger.LogWarning("Trailhead put Jellyfin's network settings back; Jellyfin keeps trusting its old proxy address until it restarts.");
            parts.Add(new RemovePart(RemoveParts.Restart, PartOutcomes.Skipped, Array.Empty<RemoveItem>()));
        }

        foreach (var p in parts)
        {
            _logger.LogInformation("Trailhead's Remove: {Part} {Outcome}.", p.Part, p.Outcome);
        }

        return parts;
    }

    // Only a name Trailhead made, and only the one in use (or, after a Remove whose delete failed, the one left).
    private static string? NameToDelete(PluginConfiguration config, out bool deletes)
    {
        var host = (config.Hostname ?? string.Empty).Trim().TrimEnd('.');
        var made = (config.NameCreatedByTrailhead ?? string.Empty).Trim().TrimEnd('.');
        if (host.Length == 0)
        {
            deletes = made.Length > 0;
            return made.Length > 0 ? made : null;
        }

        deletes = string.Equals(host, made, StringComparison.OrdinalIgnoreCase);
        return host;
    }

    // Any entry (external=, all= or a subnet) whose URL's host is the name.
    private static bool StillPublished(IReadOnlyList<string> entries, string name) => entries.Any(e =>
    {
        var eq = e.IndexOf('=', StringComparison.Ordinal);
        var value = (eq < 0 ? e : e[(eq + 1)..]).Trim();
        if (!value.Contains("://", StringComparison.Ordinal))
        {
            value = "https://" + value;
        }

        return Uri.TryCreate(value, UriKind.Absolute, out var uri) && string.Equals(uri.Host.TrimEnd('.'), name, StringComparison.OrdinalIgnoreCase);
    });

    private static string Outcome(int count, int left) => count == 0 ? PartOutcomes.Nothing : left == 0 ? PartOutcomes.Done : left == count ? PartOutcomes.Failed : PartOutcomes.Partly;

    private async Task<RemovePart> PartAsync(string part, Func<Task<(string Outcome, List<RemoveItem> Items)>> work)
    {
        try
        {
            var (outcome, items) = await work().ConfigureAwait(false);
            return new RemovePart(part, outcome, items);
        }
        catch (Exception e)
        {
            // The type only. One part failing never stops the rest.
            _logger.LogWarning("Trailhead's Remove couldn't finish {Part} ({Error})", part, e.GetType().Name);
            return new RemovePart(part, PartOutcomes.Failed, Array.Empty<RemoveItem>());
        }
    }

    private T Try<T>(Func<T> read, T fallback)
    {
        try
        {
            return read();
        }
        catch (Exception e)
        {
            _logger.LogInformation("Trailhead couldn't read part of what Remove would do ({Error}).", e.GetType().Name);
            return fallback;
        }
    }
}

/// <summary>What deleting the Dynu name gave.</summary>
internal static class NameDeleteOutcomes
{
    internal const string Deleted = "deleted";
    internal const string AlreadyGone = "already_gone";
    internal const string KeyUnavailable = "key_unavailable";

    /// <summary>The address sync held the DNS lock too long; the name is left for a later Remove.</summary>
    internal const string Busy = "busy";
    internal const string Failed = "failed";
}
