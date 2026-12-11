namespace Jellyfin.Plugin.Trailhead.Dns;

/// <summary>One round of the nameserver wait: how many of the zone's nameservers serve the record so far.</summary>
internal sealed record DnsWaitRound(int Round, int Seen, int Total, DateTimeOffset At);

/// <summary>
/// The latest round of the DNS-01 wait, for the setup page's "visible on 2 of 3 nameservers" (03 §3 step 10), so a
/// five-minute wait doesn't look like a hang. Process-wide on purpose: the waiter is built deep inside the certificate
/// services, and threading a callback through the issuer, the challenge and the manager for one line of text would
/// change four constructors that the renewal task shares. Only counts are kept, never the name or the record.
/// </summary>
internal static class DnsWaitProgress
{
    private static DnsWaitRound? _latest;

    internal static DnsWaitRound? Latest => Volatile.Read(ref _latest);

    internal static void Report(int round, int seen, int total)
        => Volatile.Write(ref _latest, new DnsWaitRound(round, seen, total, DateTimeOffset.UtcNow));
}
