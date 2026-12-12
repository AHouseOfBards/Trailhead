namespace Jellyfin.Plugin.Trailhead.Dns;

/// <summary>Which check the wait is using, for the progress line.</summary>
internal static class DnsWaitModes
{
    /// <summary>Asking the zone's nameservers directly, as usual.</summary>
    internal const string Direct = "direct";

    /// <summary>No nameserver can be asked from this network, so public DNS over HTTPS is being asked instead.</summary>
    internal const string Public = "public";

    /// <summary>Public DNS has the record; the short extra wait before Let's Encrypt is told to look.</summary>
    internal const string PublicSeen = "public_seen";
}

/// <summary>
/// One round of the nameserver wait: how many of the zone's nameservers serve the record so far, how many couldn't be
/// asked at all, and which check is in use.
/// </summary>
internal sealed record DnsWaitRound(int Round, int Seen, int Total, DateTimeOffset At, int Unreachable = 0, string Mode = DnsWaitModes.Direct);

/// <summary>
/// The latest round of the DNS-01 wait, for the setup page's "visible on 2 of 3 nameservers", so a
/// five-minute wait doesn't look like a hang. Process-wide on purpose: the waiter is built deep inside the certificate
/// services, and threading a callback through the issuer, the challenge and the manager for one line of text would
/// change four constructors that the renewal task shares. Only counts are kept, never the name or the record.
/// </summary>
internal static class DnsWaitProgress
{
    private static DnsWaitRound? _latest;

    internal static DnsWaitRound? Latest => Volatile.Read(ref _latest);

    internal static void Report(int round, int seen, int total, int unreachable = 0, string mode = DnsWaitModes.Direct)
        => Volatile.Write(ref _latest, new DnsWaitRound(round, seen, total, DateTimeOffset.UtcNow, unreachable, mode));
}
