using System.Net;
using Jellyfin.Plugin.Trailhead.Network;
using Jellyfin.Plugin.Trailhead.Router;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Trailhead.Wizard;

/// <summary>Signs that a reverse proxy already fronts this Jellyfin. Codes the page looks up.</summary>
internal static class ProxySigns
{
    /// <summary>Known proxies has an entry Trailhead didn't write.</summary>
    internal const string KnownProxies = "known_proxies";

    /// <summary>An <c>external=</c> or <c>all=</c> published URL the admin set.</summary>
    internal const string PublishedUrl = "published_url";

    /// <summary>Forwarded headers arrived from an address Jellyfin trusts.</summary>
    internal const string ForwardedHeaders = "forwarded_headers";

    /// <summary>Forwarded headers arrived from an address Jellyfin doesn't trust.</summary>
    internal const string UntrustedProxy = "untrusted_proxy";

    /// <summary>The router already sends outside 443 to this host, by a forward that isn't in Trailhead's list.</summary>
    internal const string Router443 = "router_443";
}

/// <summary>One port the check looked at: free, or who holds it when that can be told.</summary>
internal sealed record CheckedPort(int Port, bool Free, string? Holder);

/// <summary>
/// Setup step 1's result, kept in setup.json so a continued setup doesn't probe again for its decisions. Kinds,
/// counts and choices only: no public or LAN address. The one exception is <see cref="UntrustedProxy"/>, the admin's
/// own proxy's address, which "Trust my proxy" writes to Known proxies and so has to keep.
/// </summary>
internal sealed class CheckFacts
{
    public DateTimeOffset CheckedAt { get; set; }

    /// <summary><see cref="NatKind"/> by name.</summary>
    public string Nat { get; set; } = nameof(NatKind.Unknown);

    /// <summary><see cref="RouterStatus"/> by name.</summary>
    public string Router { get; set; } = nameof(RouterStatus.NoReply);

    public string RouterMaker { get; set; } = string.Empty;

    public string RouterModel { get; set; } = string.Empty;

    public bool LanAddressFound { get; set; }

    public bool PublicV4Found { get; set; }

    public bool PublicV6Found { get; set; }

    /// <summary><see cref="ContainerNetwork"/> by name.</summary>
    public string Container { get; set; } = nameof(ContainerNetwork.Unknown);

    /// <summary><see cref="NetworkProfile"/> by name.</summary>
    public string WindowsProfile { get; set; } = nameof(NetworkProfile.Unknown);

    public bool Elevated { get; set; }

    /// <summary>
    /// Windows calls this network Public, which Trailhead's rule doesn't cover. The page offers one button that adds
    /// the rule to the Public profile too (or shows the command when Trailhead isn't elevated); it never advises
    /// switching the network to Private.
    /// </summary>
    public bool CanAllowOnPublic { get; set; }

    public bool BindLowPorts { get; set; }

    public List<CheckedPort> Ports { get; set; } = new();

    public List<string> ProxySigns { get; set; } = new();

    /// <summary>The address forwarded headers came from that Jellyfin doesn't trust, or null.</summary>
    public string? UntrustedProxy { get; set; }

    /// <summary>True: an administrator has no password. Null: couldn't be told.</summary>
    public bool? AdminWithoutPassword { get; set; }

    /// <summary>
    /// Which administrators have no password, as a short one-way hash of their sorted ids (null when none or unknown).
    /// The attention item is fingerprinted by it, so dismissing one known account doesn't hide the next.
    /// </summary>
    public string? PasswordlessAdmins { get; set; }

    /// <summary>The router's forwards of Jellyfin's own ports to this host that aren't Trailhead's. "Close these" removes them.</summary>
    public List<OldForward> OldForwards { get; set; } = new();

    internal bool IsDocker => Container == nameof(ContainerNetwork.Bridge);

    /// <summary>
    /// A setup.json saved before Mismatch existed may say Cgnat for a public WAN websites didn't see. That run stopped
    /// at the check, and "Check again" runs the check afresh, so the old word is never acted on twice.
    /// </summary>
    internal bool IsCgnat => Nat == nameof(NatKind.Cgnat);

    /// <summary>The router's WAN is public but websites saw another address: usually a VPN on this server.</summary>
    internal bool OutsideViewDiffers => Nat == nameof(NatKind.Mismatch);

    internal bool RouterFound => Router == nameof(RouterStatus.Found);

    internal bool HasProxy => ProxySigns.Count > 0;
}

/// <summary>What the check reads besides the probe. Each part may throw; the check then says "couldn't tell" for it.</summary>
internal sealed class CheckInputs
{
    /// <summary>Known proxies as saved, minus the ones Trailhead's journal says it wrote.</summary>
    internal required Func<IReadOnlyList<string>> AdminKnownProxies { get; init; }

    /// <summary>The <c>external=</c>/<c>all=</c> published URLs that aren't Trailhead's.</summary>
    internal required Func<IReadOnlyList<string>> AdminPublishedUrls { get; init; }

    /// <summary>Addresses that sent forwarded headers recently, each with whether Jellyfin's live options trust it.</summary>
    internal required Func<IReadOnlyList<(IPAddress Source, bool Trusted, long Count)>> Forwarders { get; init; }

    /// <summary>The ids of enabled administrators without a password; null when the users can't be read.</summary>
    internal required Func<IReadOnlyCollection<string>?> PasswordlessAdmins { get; init; }

    /// <summary>
    /// The outside ports of Trailhead's own recorded forwards. A 443 mapping to this host that is in it is ours (a
    /// continued or repeated setup), not the admin's proxy.
    /// </summary>
    internal Func<IReadOnlyList<int>> OurForwardPorts { get; init; } = () => Array.Empty<int>();
}

/// <summary>Turns the probe and the inputs into <see cref="CheckFacts"/>, with one plain log line per decision.</summary>
internal static class SetupCheck
{
    internal static CheckFacts Build(ProbeReport probe, CheckInputs inputs, DateTimeOffset now, ILogger logger)
    {
        var facts = new CheckFacts
        {
            CheckedAt = now,
            Nat = probe.Nat.ToString(),
            Router = probe.Router.ToString(),
            RouterMaker = Short(probe.RouterMaker),
            RouterModel = Short(probe.RouterModel),
            LanAddressFound = probe.LanAddress is not null,
            PublicV4Found = probe.Public.V4 is not null,
            PublicV6Found = probe.Public.V6 is not null,
            Container = probe.Container.ToString(),
            WindowsProfile = probe.WindowsProfile.ToString(),
            Elevated = probe.Privilege.Elevated,
            CanAllowOnPublic = probe.WindowsProfile == NetworkProfile.Public,
            BindLowPorts = probe.Privilege.BindLowPorts,
            Ports = probe.Ports.Select(p => new CheckedPort(p.Port, p.Free, Short(p.Holder))).ToList(),
        };

        if (Try(inputs.AdminKnownProxies, logger, "Known proxies") is { Count: > 0 })
        {
            facts.ProxySigns.Add(ProxySigns.KnownProxies);
            logger.LogInformation("Trailhead's check: Known proxies already has an entry of the admin's, so a reverse proxy may front this server.");
        }

        if (Try(inputs.AdminPublishedUrls, logger, "published URL") is { Count: > 0 })
        {
            facts.ProxySigns.Add(ProxySigns.PublishedUrl);
            logger.LogInformation("Trailhead's check: the admin has set an outside published URL, so remote access may already be set up another way.");
        }

        var forwarders = Try(inputs.Forwarders, logger, "forwarded headers") ?? Array.Empty<(IPAddress, bool, long)>();
        if (ProxyCandidate(forwarders) is { } untrusted)
        {
            facts.ProxySigns.Add(ProxySigns.UntrustedProxy);
            facts.UntrustedProxy = untrusted.ToString();
            logger.LogInformation("Trailhead's check: forwarded headers arrive steadily from a home address Jellyfin doesn't trust, so remote viewers may count as home.");
        }
        else if (forwarders.Any(f => !f.Trusted))
        {
            // Not offered: one request, or a public or loopback source, is anyone's to send. One header from the
            // internet used to become a Known proxy at the admin's press.
            logger.LogInformation("Trailhead's check: forwarded headers came from an address Jellyfin doesn't trust, but not steadily from a home address, so it isn't offered as a proxy.");
        }
        else if (forwarders.Count > 0)
        {
            facts.ProxySigns.Add(ProxySigns.ForwardedHeaders);
            logger.LogInformation("Trailhead's check: forwarded headers arrive from a proxy Jellyfin trusts.");
        }

        if (probe.Mapping443 is { Enabled: true } m && probe.LanAddress is { } lan
            && IPAddress.TryParse(m.InternalClient, out var client) && client.Equals(lan)
            && !(Try(inputs.OurForwardPorts, logger, "Trailhead's forwards") ?? Array.Empty<int>()).Contains(443))
        {
            // When Trailhead's own list can't be read the mapping counts as someone else's: the admin is then asked,
            // and the default answer (Keep my proxy) changes nothing.
            facts.ProxySigns.Add(ProxySigns.Router443);
            logger.LogInformation("Trailhead's check: the router already forwards port 443 to this server, so a reverse proxy may already take outside traffic.");
        }

        if (probe.OldForwards is { Count: > 0 } old)
        {
            var ours = Try(inputs.OurForwardPorts, logger, "Trailhead's forwards") ?? Array.Empty<int>();
            facts.OldForwards = old.Where(m => !ours.Contains(m.ExternalPort))
                .Select(m => new OldForward(m.ExternalPort, m.Protocol, m.InternalPort, probe.RouterId))
                .Distinct()
                .ToList();
            if (facts.OldForwards.Count > 0)
            {
                logger.LogInformation("Trailhead's check: the router forwards {Count} of Jellyfin's own ports to this server; the page offers to close them.", facts.OldForwards.Count);
            }
        }

        try
        {
            var ids = inputs.PasswordlessAdmins();
            facts.AdminWithoutPassword = ids is null ? null : ids.Count > 0;
            facts.PasswordlessAdmins = ids is { Count: > 0 } ? AdminSetHash(ids) : null;
        }
        catch (Exception e)
        {
            logger.LogInformation("Trailhead's check couldn't read the users ({Error}).", e.GetType().Name);
            facts.AdminWithoutPassword = null;
        }

        if (facts.AdminWithoutPassword == true)
        {
            logger.LogInformation("Trailhead's check: an administrator has no password; the page warns before anything opens.");
        }

        logger.LogInformation("Trailhead's check: {Decision}.", Decision(facts));
        return facts;
    }

    /// <summary>Requests a forwarder must have sent in the watch's window before it is offered as the admin's proxy.</summary>
    internal const long MinProxyRequests = 5;

    /// <summary>
    /// The untrusted forwarder to offer for Trust my proxy, or null: only a private home address (10/8, 172.16/12,
    /// 192.168/16, fc00::/7) seen at least <see cref="MinProxyRequests"/> times, and of those the one seen most.
    /// </summary>
    /// <remarks>
    /// The latest sender used to win, so one request from any device (or from the internet through an old 8096
    /// forward) chose what Jellyfin would trust. A public address is never offered: a proxy on the internet is typed
    /// into Known proxies by hand. Loopback isn't either, since trusting 127.0.0.1 trusts every local process; nor are
    /// CGNAT's 100.64/10 and link-local, which aren't where a home proxy lives.
    /// </remarks>
    internal static IPAddress? ProxyCandidate(IEnumerable<(IPAddress Source, bool Trusted, long Count)> forwarders)
        => forwarders.Where(f => !f.Trusted && f.Count >= MinProxyRequests && IsHomeAddress(f.Source))
            .OrderByDescending(f => f.Count)
            .Select(f => f.Source)
            .FirstOrDefault();

    internal static bool IsHomeAddress(IPAddress address)
    {
        var a = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        var b = a.GetAddressBytes();
        return a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
            ? b[0] == 10 || (b[0] == 172 && (b[1] & 0xF0) == 16) || (b[0] == 192 && b[1] == 168)
            : (b[0] & 0xFE) == 0xFC;
    }

    /// <summary>Order-free and one way: the setup record and the dismissed list hold no account id.</summary>
    internal static string AdminSetHash(IEnumerable<string> ids)
        => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(string.Join('\n', ids.Order(StringComparer.Ordinal)))))[..12].ToLowerInvariant();

    /// <summary>The check's verdict on the network, as a code (and the log's reason line).</summary>
    internal static string Decision(CheckFacts facts) => facts.Nat switch
    {
        nameof(NatKind.Cgnat) => "cgnat",
        nameof(NatKind.DoubleNat) => "double_nat",
        nameof(NatKind.Direct) => "direct",
        nameof(NatKind.Mismatch) => "outside_view_differs",
        _ => facts.RouterFound ? "router_no_wan" : "no_router",
    };

    // Router text can be anything and long; the page shows it, so it is cut short and kept printable.
    private static string Short(string? text)
    {
        var t = new string((text ?? string.Empty).Where(c => !char.IsControl(c)).ToArray()).Trim();
        return t.Length <= 64 ? t : t[..64];
    }

    private static T? Try<T>(Func<T> read, ILogger logger, string what)
        where T : class
    {
        try
        {
            return read();
        }
        catch (Exception e)
        {
            logger.LogInformation("Trailhead's check couldn't read {What} ({Error}).", what, e.GetType().Name);
            return null;
        }
    }
}
