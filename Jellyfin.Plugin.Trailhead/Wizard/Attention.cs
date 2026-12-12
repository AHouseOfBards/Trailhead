using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Jellyfin.Plugin.Trailhead.Health;
using Jellyfin.Plugin.Trailhead.Network;
using Jellyfin.Plugin.Trailhead.Router;

namespace Jellyfin.Plugin.Trailhead.Wizard;

/// <summary>The fix buttons the "Needs attention" box can show. Anything else is information only.</summary>
internal static class AttentionFixes
{
    internal const string TrustProxy = "trust_proxy";
    internal const string AllowPublic = "allow_public";
    internal const string CloseOldForwards = "close_old_forwards";
    internal const string CloseLeftForwards = "close_left_forwards";
    internal const string RemoveBlocks = "remove_blocks";
    internal const string FollowEdge = "follow_edge";
}

/// <summary>
/// One thing the admin should know or do. <paramref name="Fingerprint"/> changes when the thing changes (a newer
/// release, a different list), so a dismissed item comes back only then. Codes and values; the page has the words.
/// </summary>
internal sealed record AttentionItem(string Id, string Fingerprint, string? Fix = null, IReadOnlyDictionary<string, string>? Values = null);

/// <summary>What the box is built from besides setup's own record. Each part may be missing.</summary>
internal sealed class AttentionFacts
{
    internal UpdateStatus? Update { get; init; }

    /// <summary>Routes that answer without signing in as paths.</summary>
    internal IReadOnlyList<string> AnonymousRoutes { get; init; } = Array.Empty<string>();

    /// <summary>Bonfire is installed and says PIN login from anywhere is on. False or unknown: nothing shown.</summary>
    internal bool BonfirePinLogin { get; init; }

    internal HairpinHint? Hairpin { get; init; }

    /// <summary>The address sync's last outcome (a taken name reaches the admin; the rest are health's).</summary>
    internal SyncOutcome? Sync { get; init; }

    /// <summary>Router forwards still to close ("443/TCP"): a release the router didn't finish.</summary>
    internal IReadOnlyList<string> StillToClose { get; init; } = Array.Empty<string>();

    /// <summary>The last lease run met a different device than the router a forward was made on, and health doesn't say so.</summary>
    internal bool OtherRouter { get; init; }

    /// <summary>Names of enabled Windows Firewall rules that block Jellyfin's program on the way in.</summary>
    internal IReadOnlyList<string> WindowsBlocks { get; init; } = Array.Empty<string>();

    /// <summary>
    /// Edge had to move to this port and Trailhead's router forward or firewall rule doesn't follow it yet
    /// (<see cref="RouterServices.EdgeMovedTo"/>). Null when everything is on Edge's port.
    /// </summary>
    internal int? EdgeMovedTo { get; init; }
}

/// <summary>
/// The status page's one "Needs attention" box: what Trailhead can't fix, plus a button where it can. Each item
/// can be dismissed and comes back only if its fingerprint changes. Things that break remote access are health's
/// problems and alerts, not this box; drift keeps its own "Put it back" list.
/// </summary>
internal static class Attention
{
    internal const int MaxDismissed = 64;

    internal static IReadOnlyList<AttentionItem> Build(CheckFacts? check, IReadOnlyDictionary<string, string> notes, int port, bool keep, AttentionFacts facts)
    {
        var list = new List<AttentionItem>();
        if (check is not null)
        {
            if (check.AdminWithoutPassword == true)
            {
                // By which accounts: a constant hid every later passwordless administrator once one was dismissed.
                list.Add(new AttentionItem("admin_without_password", check.PasswordlessAdmins ?? "1"));
            }

            if (check.ProxySigns.Contains(ProxySigns.UntrustedProxy))
            {
                // The button is Keep my proxy's one change, so it is offered only there; with Trailhead's own
                // listener in front, Known proxies is Trailhead's and the admin's proxy is told about, not trusted.
                // The address goes on the line and the button, so the admin confirms that one address. The button
                // used to trust whatever sent the last forwarded header, unseen.
                var proxy = check.UntrustedProxy;
                list.Add(new AttentionItem(
                    "untrusted_proxy",
                    Hash(proxy ?? string.Empty),
                    keep && proxy is not null ? AttentionFixes.TrustProxy : null,
                    proxy is null ? null : new Dictionary<string, string> { ["address"] = proxy }));
            }

            // Gone once the admin's "Allow Trailhead on this network" added the rule; a command shown isn't proof.
            if (!keep && check.WindowsProfile == nameof(NetworkProfile.Public) && notes.GetValueOrDefault(NoteKeys.PublicFirewall) != nameof(FirewallOutcome.Added))
            {
                list.Add(new AttentionItem("windows_public_network", "1", AttentionFixes.AllowPublic));
            }

            if (check.OldForwards.Count > 0)
            {
                var ports = string.Join(", ", check.OldForwards.Select(f => f.ExternalPort.ToString(CultureInfo.InvariantCulture) + "/" + f.Protocol).Order(StringComparer.Ordinal));
                list.Add(new AttentionItem("old_forwards", Hash(ports), AttentionFixes.CloseOldForwards, new Dictionary<string, string> { ["ports"] = ports }));
            }

            if (check.Nat == nameof(NatKind.DoubleNat))
            {
                list.Add(new AttentionItem("double_nat", "1"));
            }

            if (check.Ports.FirstOrDefault(p => p.Port == 8443) is { Free: false })
            {
                list.Add(new AttentionItem("port_8443_taken", "1"));
            }

            if (!keep && check.ProxySigns.Contains(ProxySigns.PublishedUrl))
            {
                list.Add(new AttentionItem("admin_published_url", "1"));
            }
        }

        if (!keep && port != 443)
        {
            var values = new Dictionary<string, string> { ["port"] = port.ToString(CultureInfo.InvariantCulture) };
            string id;
            if (notes.GetValueOrDefault(NoteKeys.PortTaken) is { } taken && taken != values["port"])
            {
                // Said once, dismissable (T51): another server on the network has the usual port.
                id = "port_taken";
                values["taken"] = taken;
            }
            else
            {
                id = notes.ContainsKey(NoteKeys.IspPort) && notes[NoteKeys.IspPort] != "tried" ? "isp_blocks_443" : "unusual_port";
            }

            list.Add(new AttentionItem(id, port.ToString(CultureInfo.InvariantCulture), Values: values));
        }

        if (notes.GetValueOrDefault(NoteKeys.Router) == nameof(MapOutcome.MappedWithLease))
        {
            list.Add(new AttentionItem("router_lease", "1"));
        }

        if (facts.Update is { Newer: true, Latest: { } latest } update)
        {
            var values = new Dictionary<string, string> { ["latest"] = latest, ["running"] = update.Running };
            if (update.DockerImage is { } image)
            {
                values["image"] = image;
            }

            if (update.ReleaseUrl is { } url)
            {
                values["url"] = url;
            }

            list.Add(new AttentionItem("jellyfin_update", latest, Values: values));
        }

        if (facts.BonfirePinLogin)
        {
            list.Add(new AttentionItem("bonfire_pin_login", "on"));
        }

        if (facts.Sync == SyncOutcome.NameTaken)
        {
            list.Add(new AttentionItem("name_taken", "1"));
        }

        if (facts.WindowsBlocks.Count > 0)
        {
            // First: nothing else on the list matters while Windows turns every outside visitor away.
            var names = string.Join(", ", facts.WindowsBlocks.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));
            list.Insert(0, new AttentionItem("windows_blocking", Hash(names), AttentionFixes.RemoveBlocks, new Dictionary<string, string> { ["names"] = names }));
        }

        if (!keep && facts.EdgeMovedTo is { } moved)
        {
            // First too: outside visitors reach the old port, where Trailhead no longer listens.
            var text = moved.ToString(CultureInfo.InvariantCulture);
            list.Insert(0, new AttentionItem("edge_moved", text, AttentionFixes.FollowEdge, new Dictionary<string, string> { ["port"] = text }));
        }

        if (facts.StillToClose.Count > 0)
        {
            var ports = string.Join(", ", facts.StillToClose.Order(StringComparer.Ordinal));
            list.Add(new AttentionItem("forwards_to_close", Hash(ports), AttentionFixes.CloseLeftForwards, new Dictionary<string, string> { ["ports"] = ports }));
        }

        if (facts.OtherRouter)
        {
            list.Add(new AttentionItem("other_router", "1"));
        }

        if (facts.Hairpin is not null)
        {
            list.Add(new AttentionItem("hairpin", "1"));
        }

        if (facts.AnonymousRoutes.Count > 0)
        {
            var routes = string.Join(", ", facts.AnonymousRoutes.Order(StringComparer.Ordinal));
            list.Add(new AttentionItem("anonymous_routes", Hash(routes), Values: new Dictionary<string, string> { ["routes"] = routes }));
        }

        return list;
    }

    /// <summary>The items not dismissed at their current fingerprint.</summary>
    internal static IReadOnlyList<AttentionItem> Visible(IReadOnlyList<AttentionItem> items, IReadOnlyCollection<string>? dismissed)
    {
        var set = new HashSet<string>(dismissed ?? Array.Empty<string>(), StringComparer.Ordinal);
        return items.Where(i => !set.Contains(Key(i.Id, i.Fingerprint))).ToList();
    }

    /// <summary>The dismissed list with this item's newest fingerprint in place of any older one for it.</summary>
    internal static string[] Dismiss(IReadOnlyCollection<string>? dismissed, string id, string fingerprint)
    {
        var kept = (dismissed ?? Array.Empty<string>()).Where(d => !d.StartsWith(id + ":", StringComparison.Ordinal)).ToList();
        kept.Add(Key(id, fingerprint));
        return kept.Skip(Math.Max(0, kept.Count - MaxDismissed)).ToArray();
    }

    internal static string Key(string id, string fingerprint) => id + ":" + fingerprint;

    // Short and one way: the dismissed list sits in the plugin's XML settings and holds no address or route text.
    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..12].ToLowerInvariant();
}
