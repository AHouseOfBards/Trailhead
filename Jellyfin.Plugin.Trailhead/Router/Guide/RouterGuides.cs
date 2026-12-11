using System.Globalization;

namespace Jellyfin.Plugin.Trailhead.Router.Guide;

/// <summary>The values the admin types into the router, all known to Trailhead.</summary>
/// <param name="AdminUrl">
/// The address the router's settings page answered on (<see cref="RouterBanner"/>), or empty. Never a guessed
/// <c>http://&lt;gateway&gt;</c>: Verizon serves on https 450, Synology on 8000/8001, ASUS on 8443, and step one is
/// "open this and sign in".
/// </param>
/// <param name="ServerAddress">This server's address on the router's subnet.</param>
/// <param name="ExternalPort">The port the internet connects to (443, or the T33 port).</param>
/// <param name="InternalPort">Edge's port on this server.</param>
/// <param name="AddressLeased">This server's address is leased, so the steps include reserving it.</param>
internal sealed record GuideValues(string AdminUrl, string ServerAddress, int ExternalPort, int InternalPort, string Protocol, bool AddressLeased);

/// <summary>One labelled value to copy into the router. <see cref="Key"/> is the label's text key.</summary>
internal sealed record GuideField(string Key, string Value);

/// <summary>One step. <see cref="Key"/> is the text key; <see cref="Values"/> fill its placeholders.</summary>
internal sealed record GuideStep(string Key, IReadOnlyDictionary<string, string> Values);

/// <summary>The guide for one router with every value filled in. The text comes from Web/i18n by key.</summary>
internal sealed record RouterGuide(
    string Key,
    string Name,
    bool IsGeneric,
    bool NoInbound,
    string? Path,
    string? Note,
    string Source,
    IReadOnlyList<GuideField> Fields,
    IReadOnlyList<GuideStep> Steps);

/// <summary>Builds a <see cref="RouterGuide"/> from a catalogue entry and the values.</summary>
internal static class RouterGuides
{
    internal static class StepKeys
    {
        internal const string Open = "guide.step.open";
        internal const string OpenUnknown = "guide.step.openUnknown";
        internal const string Path = "guide.step.path";
        internal const string Add = "guide.step.add";
        internal const string Reserve = "guide.step.reserve";
        internal const string ReserveGeneric = "guide.step.reserveGeneric";
        internal const string Check = "guide.step.check";
        internal const string NoInbound = "guide.step.noInbound";
    }

    internal static class FieldKeys
    {
        internal const string Service = "guide.field.service";
        internal const string ExternalPort = "guide.field.externalPort";
        internal const string InternalPort = "guide.field.internalPort";
        internal const string Protocol = "guide.field.protocol";
        internal const string Device = "guide.field.device";
    }

    /// <summary>What the entry is called in the router, so it is recognisable a year later.</summary>
    internal const string ServiceName = "Jellyfin";

    private static readonly IReadOnlyDictionary<string, string> NoValues = new Dictionary<string, string>();

    internal static RouterGuide Build(RouterEntry entry, GuideValues values)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(values);

        if (entry.NoInbound)
        {
            // A line that can't take inbound connections: a menu path would send the admin looking for a rule that
            // can't work. The page goes to the CGNAT guidance instead.
            return new RouterGuide(entry.Key, entry.Name, entry.IsGeneric, true, null, entry.Note, entry.Source, Array.Empty<GuideField>(), new[] { new GuideStep(StepKeys.NoInbound, NoValues) });
        }

        // RASA forwarded the same port outside and in, so it had one Port. Trailhead maps 443 to Edge's port (T16),
        // and a guide showing one number for both would make a forward that goes nowhere.
        var fields = new List<GuideField>
        {
            new(FieldKeys.Service, ServiceName),
            new(FieldKeys.ExternalPort, Port(values.ExternalPort)),
            new(FieldKeys.InternalPort, Port(values.InternalPort)),
            new(FieldKeys.Protocol, Protocol(values.Protocol)),
        };
        if (!string.IsNullOrWhiteSpace(values.ServerAddress))
        {
            fields.Add(new GuideField(FieldKeys.Device, values.ServerAddress.Trim()));
        }

        var steps = new List<GuideStep>();
        if (!entry.App)
        {
            steps.Add(string.IsNullOrWhiteSpace(values.AdminUrl)
                ? new GuideStep(StepKeys.OpenUnknown, NoValues)
                : new GuideStep(StepKeys.Open, One("url", values.AdminUrl.Trim())));
        }

        steps.Add(new GuideStep(StepKeys.Path, One("path", entry.Path)));
        steps.Add(new GuideStep(StepKeys.Add, NoValues));

        // The reservation belongs in the steps, not after them: a forward to an address the router later hands to
        // another device is the most common way remote access silently dies, and the admin is already signed in.
        if (values.AddressLeased)
        {
            steps.Add(string.IsNullOrWhiteSpace(entry.ReservationPath)
                ? new GuideStep(StepKeys.ReserveGeneric, NoValues)
                : new GuideStep(StepKeys.Reserve, One("where", entry.ReservationPath)));
        }

        // Never end on "you should be all set": the last step sends the admin back to prove it.
        steps.Add(new GuideStep(StepKeys.Check, NoValues));
        return new RouterGuide(entry.Key, entry.Name, entry.IsGeneric, false, entry.Path, entry.Note, entry.Source, fields, steps);
    }

    private static IReadOnlyDictionary<string, string> One(string name, string value) => new Dictionary<string, string> { [name] = value };

    private static string Port(int port) => port is >= 1 and <= 65535
        ? port.ToString(CultureInfo.InvariantCulture)
        : throw new ArgumentOutOfRangeException(nameof(port), "A port is 1 to 65535.");

    private static string Protocol(string? protocol)
    {
        var p = string.IsNullOrWhiteSpace(protocol) ? "TCP" : protocol.Trim().ToUpperInvariant();
        return p is "TCP" or "UDP" ? p : throw new ArgumentException("The protocol is TCP or UDP.", nameof(protocol));
    }
}
