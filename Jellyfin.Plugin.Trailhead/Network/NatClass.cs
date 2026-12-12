using System.Net;
using System.Net.Sockets;

namespace Jellyfin.Plugin.Trailhead.Network;

internal enum NatKind
{
    /// <summary>No router answer (or no WAN address yet), so nothing can be said. The outside check decides.</summary>
    Unknown,

    /// <summary>The router's WAN address is the one the outside world sees: a forward on this router is enough.</summary>
    Direct,

    /// <summary>The router's WAN address is private: a second router in front, usually fixable.</summary>
    DoubleNat,

    /// <summary>The router's WAN is in 100.64.0.0/10: the carrier's NAT.</summary>
    Cgnat,

    /// <summary>
    /// The router's WAN is public but the address services see another one, usually a VPN on this server. The
    /// router's address is still the one the forward lives on, so setup goes on and the outside check decides.
    /// </summary>
    Mismatch,
}

/// <summary>
/// Double NAT versus CGNAT. RASA's rule was "WAN ≠ observed means CGNAT", which sent fixable double-NAT setups (an ISP modem-router in
/// front) to the CGNAT dead end. Some carriers use private ranges for CGNAT too, so DoubleNat is a likely reason, not a
/// promise; the outside check has the last word.
/// </summary>
internal static class NatClassifier
{
    internal static NatKind Classify(IPAddress? routerWan, IPAddress? observedV4)
    {
        if (routerWan is null || routerWan.AddressFamily != AddressFamily.InterNetwork)
        {
            return NatKind.Unknown;
        }

        var b = routerWan.GetAddressBytes();
        if (b[0] == 100 && (b[1] & 0xC0) == 64)
        {
            return NatKind.Cgnat;
        }

        if (b[0] == 10 || (b[0] == 172 && (b[1] & 0xF0) == 16) || (b[0] == 192 && b[1] == 168))
        {
            return NatKind.DoubleNat;
        }

        // 0.0.0.0, link-local and the like: the router has no real WAN address to compare.
        if (!PublishedAddress.IsRouterAddress(routerWan))
        {
            return NatKind.Unknown;
        }

        if (observedV4 is null)
        {
            return NatKind.Unknown;
        }

        // A public WAN that websites don't see used to count as CGNAT and stop setup. On a home server running a
        // VPN app the services see the VPN's exit while the router's forward works, so that stop was wrong.
        return routerWan.Equals(observedV4) ? NatKind.Direct : NatKind.Mismatch;
    }
}

/// <summary>
/// Which IPv4 address Trailhead publishes for its name. One rule for every caller: the router's own WAN address when
/// it is public (that is where the forward lives), else what the address services see.
/// </summary>
internal static class PublishedAddress
{
    /// <summary>A router WAN address the name can point at: IPv4 and public (so not CGNAT's 100.64/10 or a private range).</summary>
    internal static bool IsRouterAddress(IPAddress? wan)
        => wan is { AddressFamily: AddressFamily.InterNetwork } && PublicAddressLookup.IsPublic(wan);

    /// <summary>
    /// The address to publish. The lookup alone used to decide, and with a VPN on the server it named the VPN's exit,
    /// where no forward of ours exists.
    /// </summary>
    internal static IPAddress? Choose(IPAddress? routerWan, IPAddress? lookupV4)
        => IsRouterAddress(routerWan) ? routerWan : lookupV4;
}
