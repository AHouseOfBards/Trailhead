using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using DnsClient;
using DnsClient.Protocol;

namespace Jellyfin.Plugin.Trailhead.Dns;

/// <summary>The waiter's lookups through DnsClient.</summary>
internal sealed class DnsClientLookups : IDnsLookups
{
    private readonly TimeSpan _timeout;
    private readonly LookupClient _system;
    private readonly ConcurrentDictionary<(IPEndPoint, DnsTransport), LookupClient> _perServer = new();

    internal DnsClientLookups(TimeSpan timeout, IReadOnlyList<IPEndPoint>? discoveryServers = null)
    {
        _timeout = timeout;

        // The system's nameservers (AutoResolveNameServers is on when none are given). They only find who the zone's
        // nameservers are; nothing the answer depends on is read from them.
        var options = discoveryServers is { Count: > 0 } ? new LookupClientOptions(discoveryServers.Select(s => new NameServer(s)).ToArray()) : new LookupClientOptions();
        options.UseCache = false;
        options.Timeout = timeout;
        options.Retries = 1;
        _system = new LookupClient(options);
    }

    public async Task<IReadOnlyList<string>> LookupNsAsync(string zone, CancellationToken ct)
    {
        var response = await _system.QueryAsync(zone, QueryType.NS, cancellationToken: ct).ConfigureAwait(false);
        return response.Answers.NsRecords().Select(r => r.NSDName.Value.TrimEnd('.')).ToList();
    }

    public async Task<IReadOnlyList<IPAddress>> LookupAddressesAsync(string host, AddressFamily family, CancellationToken ct)
    {
        var type = family == AddressFamily.InterNetworkV6 ? QueryType.AAAA : QueryType.A;
        var response = await _system.QueryAsync(host, type, cancellationToken: ct).ConfigureAwait(false);
        return response.Answers.OfType<AddressRecord>().Select(r => r.Address).ToList();
    }

    public async Task<TxtAnswer> QueryTxtAsync(IPEndPoint server, string name, DnsTransport transport, CancellationToken ct)
    {
        var client = _perServer.GetOrAdd((server, transport), k => new LookupClient(new LookupClientOptions(new NameServer(k.Item1))
        {
            // Recursion off and no cache: the answer has to come from that server's own zone, now.
            Recursion = false,
            UseCache = false,

            // Each transport on its own. UDP used to fall back to TCP only for a truncated answer, so a router that
            // fails recursion-off questions over UDP (SERVFAIL) left every nameserver at "not yet" for ten minutes.
            // TCP is asked every round now, so UDP doesn't fall back.
            UseTcpOnly = k.Item2 == DnsTransport.Tcp,
            UseTcpFallback = false,
            Timeout = _timeout,
            Retries = 0,

            // The waiter reads the response code itself: SERVFAIL and REFUSED mean "couldn't ask", not "not there".
            ThrowDnsErrors = false,
        }));

        var response = await client.QueryAsync(name, QueryType.TXT, cancellationToken: ct).ConfigureAwait(false);
        var header = response.Header;
        return new TxtAnswer(
            (int)header.ResponseCode,
            header.HasAuthorityAnswer,
            header.ResultTruncated,
            response.Answers.TxtRecords().Select(r => string.Concat(r.Text)).ToList());
    }
}
