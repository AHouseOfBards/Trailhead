using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller;
using Microsoft.Extensions.DependencyInjection;
using Protocols = Jellyfin.Plugin.Trailhead.Router.Protocols;

namespace Jellyfin.Plugin.Trailhead.Settings;

/// <summary>
/// Jellyfin's own ports on this server. <see cref="Listening"/> is what it listens on here, which is what "Close these"
/// matches a forward's inside port against. <see cref="All"/> adds the public ports from its settings; no plugin is
/// given any of them.
/// </summary>
internal sealed record JellyfinPortList(IReadOnlyList<(string Protocol, int Port)> Listening, IReadOnlyList<int> PublicTcp)
{
    internal IReadOnlyList<(string Protocol, int Port)> All
        => Listening.Concat(PublicTcp.Select(p => (Protocols.Tcp, p))).Distinct().ToList();
}

/// <summary>
/// Jellyfin's own ports, read from its live settings: never opened for a plugin, and what "Close these" looks for (T48,
/// T51). The one source for both. A fixed 8096 missed an admin who had moved Jellyfin, and called another program's
/// 8096 Jellyfin's (M6 review #2).
/// </summary>
/// <remarks>
/// From jellyfin at v12.4: <c>InternalHttpPort</c>, <c>InternalHttpsPort</c>, <c>PublicHttpPort</c> and
/// <c>PublicHttpsPort</c> are the admin's settings (MediaBrowser.Common/Net/NetworkConfiguration.cs:85, :91, :97, :103).
/// Kestrel binds <c>IServerApplicationHost.HttpPort</c>/<c>HttpsPort</c>, read from the internal two at start but put
/// back to 8096/8920 when they're equal (Emby.Server.Implementations/ApplicationHost.cs:476-485), so the bound pair is
/// listed too: a changed setting waits for a restart. Nothing in the server reads the public two any more (they
/// default to 8096/8920), so they are refused to plugins but don't make a forward "Jellyfin's": with Jellyfin moved to
/// 8097, a forward to this server's 8096 is someone else's. Client discovery is UDP 7359, a constant
/// (src/Jellyfin.Networking/AutoDiscoveryHost.cs:25). UDP 1900 (SSDP, the DLNA plugin) isn't in the server any more,
/// but it is the other port community advice says never to forward, so it stays.
/// </remarks>
internal static class JellyfinOwnPorts
{
    internal const int DiscoveryPort = 7359;
    internal const int SsdpPort = 1900;

    /// <summary>Jellyfin's defaults, for when its settings can't be read.</summary>
    internal static readonly JellyfinPortList Defaults = Of(
        new[] { NetworkConfiguration.DefaultHttpPort, NetworkConfiguration.DefaultHttpsPort },
        Array.Empty<int>());

    /// <summary>The list from the given TCP ports, plus the two UDP ones. Ports outside 1-65535 are skipped.</summary>
    internal static JellyfinPortList Of(IEnumerable<int?> listening, IEnumerable<int?> publicTcp)
    {
        var list = new List<(string Protocol, int Port)>();
        foreach (var port in listening.Where(Valid))
        {
            if (!list.Contains((Protocols.Tcp, port!.Value)))
            {
                list.Add((Protocols.Tcp, port.Value));
            }
        }

        list.Add((Protocols.Udp, SsdpPort));
        list.Add((Protocols.Udp, DiscoveryPort));
        return new JellyfinPortList(list, publicTcp.Where(Valid).Select(p => p!.Value).Distinct().ToList());
    }

    internal static JellyfinPortList Of(IEnumerable<int> listening, IEnumerable<int> publicTcp)
        => Of(listening.Select(p => (int?)p), publicTcp.Select(p => (int?)p));

    internal static JellyfinPortList Of(NetworkConfiguration config, int? boundHttp, int? boundHttps)
        => Of(new[] { config.InternalHttpPort, config.InternalHttpsPort, boundHttp, boundHttps }, new int?[] { config.PublicHttpPort, config.PublicHttpsPort });

    /// <summary>Read each time it's asked, so a settings change counts at once. Any failure gives the defaults.</summary>
    internal static Func<JellyfinPortList> FromJellyfin(IServiceProvider? services)
        => () =>
        {
            try
            {
                if (services?.GetService<IConfigurationManager>() is not { } config)
                {
                    return Defaults;
                }

                var host = services.GetService<IServerApplicationHost>();
                return Of(config.GetNetworkConfiguration(), host?.HttpPort, host?.HttpsPort);
            }
            catch (Exception)
            {
                return Defaults;
            }
        };

    private static bool Valid(int? port) => port is >= 1 and <= 65535;
}
