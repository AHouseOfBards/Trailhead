using System.Text.Json;

namespace Jellyfin.Plugin.Trailhead.Router.Guide;

/// <summary>What the probe learned about the router. Any of it may be missing.</summary>
/// <param name="Manufacturer">The manufacturer the router reports over UPnP.</param>
/// <param name="ModelName">The model name it reports over UPnP.</param>
/// <param name="Banner">The admin page title or <c>Server</c> header (<see cref="RouterBanner"/>).</param>
/// <param name="GatewayMac">The gateway's hardware address, in any common format.</param>
internal sealed record RouterIdentity(string? Manufacturer, string? ModelName, string? Banner, string? GatewayMac);

/// <summary>How an entry is recognised. Every list holds case-insensitive substrings, except OUI.</summary>
internal sealed record RouterMatch(
    IReadOnlyList<string> Model,
    IReadOnlyList<string> Vendor,
    IReadOnlyList<string> Banner,
    IReadOnlyList<string> Oui);

/// <summary>One router's menu path and notes, as data from <c>routers.json</c>.</summary>
internal sealed record RouterEntry(
    string Key,
    string Name,
    RouterMatch Match,
    string Path,
    string? Note,
    string? ReservationPath,
    string Source,
    bool App,
    bool NoInbound)
{
    internal bool IsGeneric => Key == RouterCatalog.GenericKey;
}

/// <summary>
/// The router catalogue, ported from RASA's <c>internal/routerguide</c>. It ships in the plugin and is never fetched
/// at run time: RASA allowed a newer copy to be downloaded, which would let something unsigned change what the admin
/// is told to type into their router.
/// </summary>
internal sealed class RouterCatalog
{
    internal const string GenericKey = "_default";

    private const string ResourceName = "Trailhead.routers.json";

    // PublicationOnly: a load that fails throws on every call rather than caching the failure for good.
    private static readonly Lazy<RouterCatalog> EmbeddedCatalog = new(LoadEmbedded, LazyThreadSafetyMode.PublicationOnly);

    // Entries in key order, so two runs on the same hardware never pick different instructions.
    private readonly List<RouterEntry> _entries;

    private RouterCatalog(List<RouterEntry> entries)
    {
        _entries = entries;
        Generic = entries.Single(e => e.IsGeneric);
    }

    internal RouterEntry Generic { get; }

    internal static RouterCatalog Embedded() => EmbeddedCatalog.Value;

    /// <summary>
    /// Parses a catalogue. Refuses one with no generic entry, an entry with no name, path or source, or any field
    /// for switching automatic port opening on (T46).
    /// </summary>
    internal static RouterCatalog Load(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("The router catalogue isn't a JSON object.");
        }

        var entries = new List<RouterEntry>();
        foreach (var property in doc.RootElement.EnumerateObject())
        {
            // Keys starting with an underscore are notes for contributors, except the generic entry.
            if (property.Name.StartsWith('_') && property.Name != GenericKey)
            {
                continue;
            }

            entries.Add(ReadEntry(property.Name, property.Value));
        }

        if (!entries.Any(e => e.IsGeneric))
        {
            throw new InvalidDataException("The router catalogue has no generic entry.");
        }

        entries.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
        return new RouterCatalog(entries);
    }

    /// <summary>Every recognised router, by name, for the "Which router do you have?" picker. Not the generic one.</summary>
    internal IReadOnlyList<RouterEntry> All()
        => _entries.Where(e => !e.IsGeneric).OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ToList();

    internal RouterEntry? Lookup(string key) => _entries.FirstOrDefault(e => e.Key == key);

    /// <summary>
    /// The best entry for a router, most reliable signal first; the generic entry when nothing matches. A wrong match
    /// is worse than the generic entry, because it sends someone looking for a menu their router doesn't have.
    /// </summary>
    internal RouterEntry Match(RouterIdentity id)
    {
        // Sub-brands first: a Deco reports TP-Link as its maker, and the vendor tier would give it the Archer path.
        return MatchBy(id.ModelName, m => m.Model)
            ?? MatchBy(id.Manufacturer, m => m.Vendor)
            ?? MatchBy(id.Banner, m => m.Banner)
            // A model like "Archer AX55" names no maker but is plainly TP-Link; product lines sit in the banner list.
            ?? MatchBy(id.ModelName, m => m.Vendor.Concat(m.Banner))
            ?? MatchOui(id.GatewayMac)
            ?? Generic;
    }

    /// <summary>The first three octets, lowercase and colon-separated, or empty when it isn't a MAC.</summary>
    internal static string NormaliseOui(string? mac)
    {
        if (string.IsNullOrWhiteSpace(mac))
        {
            return string.Empty;
        }

        var parts = mac.Trim().Replace('-', ':').ToLowerInvariant().Split(':');
        if (parts.Length < 3 || parts.Take(3).Any(p => p.Length != 2 || !p.All(Uri.IsHexDigit)))
        {
            return string.Empty;
        }

        return string.Join(':', parts.Take(3));
    }

    private RouterEntry? MatchBy(string? have, Func<RouterMatch, IEnumerable<string>> needles)
    {
        var h = have?.Trim();
        if (string.IsNullOrEmpty(h))
        {
            return null;
        }

        foreach (var entry in _entries)
        {
            if (entry.IsGeneric)
            {
                continue;
            }

            foreach (var needle in needles(entry.Match))
            {
                var n = needle.Trim();
                if (n.Length > 0 && h.Contains(n, StringComparison.OrdinalIgnoreCase))
                {
                    return entry;
                }
            }
        }

        return null;
    }

    private RouterEntry? MatchOui(string? mac)
    {
        var oui = NormaliseOui(mac);
        if (oui.Length == 0)
        {
            return null;
        }

        return _entries.FirstOrDefault(e => !e.IsGeneric && e.Match.Oui.Any(o => NormaliseOui(o) == oui));
    }

    private static RouterEntry ReadEntry(string key, JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException($"Router '{key}' isn't an object.");
        }

        foreach (var field in e.EnumerateObject())
        {
            // T46: Trailhead never tells anyone to turn automatic port opening on. RASA's catalogue had these fields;
            // refusing them here keeps a later pull request from quietly bringing the advice back.
            if (field.Name.StartsWith("upnp", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"Router '{key}' has '{field.Name}'; Trailhead never tells anyone to turn UPnP on.");
            }
        }

        var name = Text(e, "name") ?? key;
        var path = Text(e, "path");
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new InvalidDataException($"Router '{key}' has no menu path.");
        }

        var source = Text(e, "source") ?? string.Empty;
        if (key != GenericKey && string.IsNullOrWhiteSpace(source))
        {
            // An entry nobody checked reads as confidently as one somebody did; it isn't shipped.
            throw new InvalidDataException($"Router '{key}' doesn't say where its menu path was checked.");
        }

        var match = e.TryGetProperty("match", out var m) && m.ValueKind == JsonValueKind.Object
            ? new RouterMatch(List(m, "model"), List(m, "vendor"), List(m, "banner"), List(m, "oui"))
            : new RouterMatch(Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>());
        if (key != GenericKey && match.Model.Count + match.Vendor.Count + match.Banner.Count + match.Oui.Count == 0)
        {
            throw new InvalidDataException($"Router '{key}' has nothing to match it by.");
        }

        return new RouterEntry(key, name, match, path, Text(e, "note"), Text(e, "reservationPath"), source, Flag(e, "app"), Flag(e, "noInbound"));
    }

    private static string? Text(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool Flag(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    private static IReadOnlyList<string> List(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList()
            : Array.Empty<string>();

    private static RouterCatalog LoadEmbedded()
    {
        using var stream = typeof(RouterCatalog).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidDataException("The router catalogue isn't in the plugin.");
        using var reader = new StreamReader(stream);
        return Load(reader.ReadToEnd());
    }
}
