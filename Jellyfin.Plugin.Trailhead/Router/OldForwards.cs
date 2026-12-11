using System.Net;

namespace Jellyfin.Plugin.Trailhead.Router;

/// <summary>One forward of a Jellyfin port the check found. No address: it points at this machine, which is what made it old.</summary>
/// <param name="Router">The router it was read from (<see cref="IgdDevice.Identity"/>); "Close these" acts only there.</param>
internal sealed record OldForward(int ExternalPort, string Protocol, int InternalPort, string? Router = null);

internal static class OldForwardOutcomes
{
    internal const string Closed = "closed";

    /// <summary>Not on the router any more. Nothing to do.</summary>
    internal const string Gone = "gone";

    /// <summary>The port now goes elsewhere, or became one of Trailhead's own. Left alone.</summary>
    internal const string Kept = "kept";

    internal const string Failed = "failed";

    internal const string NoRouter = "no_router";

    /// <summary>A different device answered than the router the check read it from. Nothing was deleted.</summary>
    internal const string OtherRouter = "other_router";
}

internal sealed record OldForwardResult(OldForward Forward, string Outcome);

/// <summary>
/// Forwards of Jellyfin's own ports (8096 and 8920 TCP, 1900 and 7359 UDP) that point at this server (T48, T51). Plain
/// HTTP on 8096 to the internet, and the discovery ports, are what community advice says never to forward. Found by
/// the internal port, so an outside 12345 sent to 8096 counts too.
/// </summary>
internal static class OldForwards
{
    /// <summary>The router's table is read this far at most: a home router keeps a few dozen, and a broken one may never end.</summary>
    internal const int MaxEntries = 256;

    internal static readonly IReadOnlyList<(string Protocol, int Port)> JellyfinPorts = new[]
    {
        (Protocols.Tcp, 8096), (Protocols.Tcp, 8920), (Protocols.Udp, 1900), (Protocols.Udp, 7359),
    };

    /// <summary>A Jellyfin port, to <paramref name="lan"/>, that isn't in Trailhead's own list.</summary>
    internal static bool IsOld(PortMapping m, IPAddress lan, IReadOnlyList<ForwardRecord> ours)
        => JellyfinPorts.Contains((m.Protocol.ToUpperInvariant(), m.InternalPort))
           && IPAddress.TryParse(m.InternalClient, out var client) && client.Equals(lan)
           && !ours.Any(r => r.ExternalPort == m.ExternalPort && string.Equals(r.Protocol, m.Protocol, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Reads the table by index. A router that can't list it (some answer 401 or 501 to the first index) is asked for the
    /// four ports by number instead, which finds the usual same-port forwards.
    /// </summary>
    internal static async Task<IReadOnlyList<PortMapping>> FindAsync(IgdClient client, IPAddress lan, IReadOnlyList<ForwardRecord> ours, CancellationToken ct)
    {
        var found = new List<PortMapping>();
        var listed = false;
        try
        {
            for (var i = 0; i < MaxEntries; i++)
            {
                var m = await client.GetByIndexAsync(i, ct).ConfigureAwait(false);
                if (m is null)
                {
                    break;
                }

                listed = true;
                if (IsOld(m, lan, ours))
                {
                    found.Add(m);
                }
            }
        }
        catch (Exception e) when (e is UpnpException or HttpRequestException or FormatException or InvalidDataException || (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            // A listing that stops with an error keeps what it found; asking by number below may add the rest.
            listed = false;
        }

        if (listed)
        {
            return found;
        }

        foreach (var (protocol, port) in JellyfinPorts)
        {
            if (found.Any(f => f.ExternalPort == port && f.Protocol == protocol))
            {
                continue;
            }

            try
            {
                if (await client.GetAsync(port, protocol, ct).ConfigureAwait(false) is { } m && IsOld(m, lan, ours))
                {
                    found.Add(m);
                }
            }
            catch (Exception e) when (e is UpnpException or HttpRequestException or FormatException or InvalidDataException || (e is OperationCanceledException && !ct.IsCancellationRequested))
            {
            }
        }

        return found;
    }
}
