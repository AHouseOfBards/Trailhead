using System.Net;
using System.Net.Sockets;

namespace Jellyfin.Plugin.Trailhead.Network;

/// <summary>
/// The one place Trailhead's sockets get their "every address" binding from. A seam for tests only: a socket bound
/// to every address makes Windows Firewall ask the person at the screen about the test program, once for every new
/// build folder. The test assembly switches to loopback and watches every bind; production never changes it.
/// </summary>
internal static class BindAddresses
{
    private static volatile bool _loopbackOnly;
    private static Action<IPAddress>? _watch;

    /// <summary>Tests only: binds use loopback instead of every address, and each bind is shown to <paramref name="watch"/>.</summary>
    internal static void UseLoopbackForTests(Action<IPAddress> watch)
    {
        _watch = watch;
        _loopbackOnly = true;
    }

    internal static bool LoopbackOnly => _loopbackOnly;

    /// <summary>Every address of the family, or loopback under test.</summary>
    internal static IPAddress Wildcard(AddressFamily family)
    {
        var v6 = family == AddressFamily.InterNetworkV6;
        if (_loopbackOnly)
        {
            return v6 ? IPAddress.IPv6Loopback : IPAddress.Loopback;
        }

        return v6 ? IPAddress.IPv6Any : IPAddress.Any;
    }

    /// <summary>Called with the address just before each bind, so the tests' guard sees it.</summary>
    internal static IPAddress Seen(IPAddress address)
    {
        _watch?.Invoke(address);
        return address;
    }
}
