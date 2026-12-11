using System.Net;
using System.Net.NetworkInformation;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.Trailhead.Router.Guide;

/// <summary>What the operating system says about where an address came from. A seam, so tests run on any OS.</summary>
internal interface IAddressOrigins
{
    bool IsWindows { get; }

    /// <summary>Windows: the address's prefix origin, or null when the address isn't on this machine.</summary>
    PrefixOrigin? WindowsOrigin(IPAddress address);

    /// <summary>Linux: the text of each DHCP lease file found, bounded in number and size.</summary>
    IEnumerable<string> LeaseFiles();
}

/// <summary>
/// Whether this server's address is leased from the router, which decides whether the guide includes the reservation
/// step. Ported from RASA's <c>probe/dhcp_*.go</c>, without its child processes: RASA ran PowerShell on Windows and
/// <c>ip</c> on Linux, and .NET reads the Windows answer directly.
/// </summary>
internal static partial class DhcpLease
{
    /// <summary>True: leased. False: set by hand. Null: unknown; callers show the reservation step, since it costs nothing.</summary>
    internal static bool? IsLeased(IPAddress local) => IsLeased(local, SystemAddressOrigins.Instance);

    internal static bool? IsLeased(IPAddress local, IAddressOrigins os)
    {
        try
        {
            if (os.IsWindows)
            {
                return os.WindowsOrigin(local) switch
                {
                    PrefixOrigin.Dhcp => true,
                    PrefixOrigin.Manual => false,
                    _ => null,
                };
            }

            // Linux has no single authority. A lease file naming the address is strong evidence; its absence proves
            // nothing (a static address and an unknown DHCP client look the same), so that is "unknown", not "static".
            var text = local.ToString();
            foreach (var file in os.LeaseFiles())
            {
                if (Names(file, text))
                {
                    return true;
                }
            }

            return null;
        }
        catch (Exception e) when (e is NetworkInformationException or PlatformNotSupportedException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // A whole address, not a prefix of a longer one: 192.168.1.5 must not match 192.168.1.50.
    private static bool Names(string file, string address)
    {
        foreach (Match m in AddressLike().Matches(file))
        {
            if (m.Value == address)
            {
                return true;
            }
        }

        return false;
    }

    [GeneratedRegex(@"(?<![0-9A-Fa-f:.])[0-9A-Fa-f:.]+(?![0-9A-Fa-f:.])", RegexOptions.None, matchTimeoutMilliseconds: 500)]
    private static partial Regex AddressLike();
}

internal sealed class SystemAddressOrigins : IAddressOrigins
{
    internal static readonly SystemAddressOrigins Instance = new();

    // dhclient, dhcpcd, NetworkManager's internal client and systemd-networkd.
    private static readonly string[] LeaseFolders = { "/var/lib/dhcp", "/var/lib/dhclient", "/var/lib/dhcpcd", "/var/lib/NetworkManager", "/run/systemd/netif/leases" };

    private const int MaxFiles = 64;
    private const int MaxFileBytes = 256 * 1024;

    public bool IsWindows => OperatingSystem.IsWindows();

    public PrefixOrigin? WindowsOrigin(IPAddress address)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
            {
                if (unicast.Address.Equals(address))
                {
                    return unicast.PrefixOrigin;
                }
            }
        }

        return null;
    }

    public IEnumerable<string> LeaseFiles()
    {
        var seen = 0;
        foreach (var folder in LeaseFolders)
        {
            if (!Directory.Exists(folder))
            {
                continue;
            }

            foreach (var path in Directory.EnumerateFiles(folder))
            {
                if (++seen > MaxFiles)
                {
                    yield break;
                }

                string? text;
                try
                {
                    var info = new FileInfo(path);
                    text = info.Length <= MaxFileBytes ? File.ReadAllText(path) : null;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    text = null;
                }

                if (text is not null)
                {
                    yield return text;
                }
            }
        }
    }
}
