using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Trailhead.Dns;

/// <summary>How a TXT question goes to a nameserver.</summary>
internal enum DnsTransport
{
    Udp,
    Tcp,
}

/// <summary>A nameserver's answer to a TXT question.</summary>
/// <param name="ResponseCode">The DNS response code: 0 NOERROR, 2 SERVFAIL, 3 NXDOMAIN, 5 REFUSED.</param>
/// <param name="Authoritative">The AA bit: the server answered from its own zone.</param>
/// <param name="Truncated">The TC bit: the answer didn't fit and is incomplete.</param>
/// <param name="Values">The TXT values in the answer.</param>
internal sealed record TxtAnswer(int ResponseCode, bool Authoritative, bool Truncated, IReadOnlyList<string> Values);

/// <summary>What the waiter needs from DNS. DnsClient behind it in the plugin; a fake in the decision tests.</summary>
internal interface IDnsLookups
{
    /// <summary>The names of the zone's nameservers, or none when the name is not a zone apex. Asked of the system's resolver.</summary>
    Task<IReadOnlyList<string>> LookupNsAsync(string zone, CancellationToken ct);

    /// <summary>One family's addresses for a nameserver's name. Asked of the system's resolver.</summary>
    Task<IReadOnlyList<IPAddress>> LookupAddressesAsync(string host, AddressFamily family, CancellationToken ct);

    /// <summary>One server's answer for the name's TXT, asked of that server alone with recursion off. Throws if it can't be asked.</summary>
    Task<TxtAnswer> QueryTxtAsync(IPEndPoint server, string name, DnsTransport transport, CancellationToken ct);
}

internal sealed class DnsWaitOptions
{
    internal TimeSpan Interval { get; init; } = TimeSpan.FromSeconds(5);

    // Three minutes wasn't enough on live Dynu: after a few records in a row, one record was on 1 of 6 nameservers
    // at 180 s. Waiting longer costs nothing at Let's Encrypt; giving up early costs a retry 15 minutes later.
    internal TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>The longest one nameserver gets to answer one question.</summary>
    internal TimeSpan QueryTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>The longest a public resolver gets: HTTPS needs a connection and a handshake first.</summary>
    internal TimeSpan PublicQueryTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Port of the zone's nameservers. 53; tests run a DNS server on another.</summary>
    internal int NameServerPort { get; init; } = 53;

    /// <summary>Where nameservers are looked up. Null means the system's resolver; tests point it at their own.</summary>
    internal IReadOnlyList<IPEndPoint>? DiscoveryServers { get; init; }

    /// <summary>The public resolvers for the fallback. Null means Cloudflare's and Google's; tests point it at their own.</summary>
    internal IReadOnlyList<PublicResolver>? PublicResolvers { get; init; }

    /// <summary>
    /// Count answers without the AA bit as the server's own. Only for Pebble's challtestsrv, which never sets AA
    /// (challtestsrv dns.go builds every reply with SetReply alone); Dynu's nameservers do set it.
    /// </summary>
    internal bool AcceptNonAuthoritative { get; init; }

    /// <summary>Rounds in which no nameserver can be asked before public DNS may stand in for them.</summary>
    internal int PublicAfterRounds { get; init; } = 2;

    // Once both public resolvers see the record, a minute more before Let's Encrypt looks. On live Dynu all six
    // nameservers served a new record within about a second, so a resolver seeing it means the rest are very likely
    // there too, and the minute covers a slow one. It can't cover the rare long lag (one record at 1 of 6 after 180 s);
    // nothing short can, and without the fallback this network fails every time. A failed validation costs one of 5
    // per hostname per hour, and Trailhead tries again later.
    internal TimeSpan PublicSettle { get; init; } = TimeSpan.FromSeconds(60);
}

/// <summary>
/// Waits until every authoritative nameserver of the name's zone serves the TXT value. Let's Encrypt doesn't say
/// which one it will ask, so a record that is on most of them makes validation flaky, and a failed validation counts
/// against the 5 per hostname per hour. It never asks the system resolver for the TXT: that caches, negative
/// answers included for the zone's negative TTL (1800 s in RASA's runs), so a lookup a second too early could report
/// "not there" for half an hour.
/// <para>
/// Each round asks every nameserver over UDP and over TCP at once, and the first answer that settles it counts. Some
/// routers intercept port 53 and fail questions with recursion off (the owner's answered SERVFAIL over UDP), so a
/// server counts as asked only when it answers for its own zone: the AA bit set and NOERROR or NXDOMAIN. Anything
/// else (no answer, SERVFAIL, REFUSED, AA clear, truncated) is "couldn't be asked", never "not there".
/// </para>
/// <para>
/// The limit: a box in the way that answers from its own resolver normally clears AA, and that is caught. One that
/// forged AA would make each server look like it serves the value when only the one its resolver asked does. The
/// value is new for every challenge, so it can only have come from one of the zone's servers; the risk left is Let's
/// Encrypt asking a server that lags, the same one the public fallback accepts.
/// </para>
/// <para>
/// When no nameserver can be asked at all, round after round, it asks Cloudflare's and Google's DNS over HTTPS and
/// accepts both seeing the value, then waits <see cref="DnsWaitOptions.PublicSettle"/> more. Only the challenge name
/// goes to them. They are asked only from round <see cref="DnsWaitOptions.PublicAfterRounds"/> on, and never once a
/// nameserver has answered: by then the record has been on Dynu for a few seconds, so a resolver is unlikely to cache
/// a "not there" (which would last the zone's negative TTL), and a network that reaches the servers sends nothing to
/// them. A cached old answer can't pass: every challenge has a new value. A cached "not there" only makes the wait fail.
/// </para>
/// </summary>
internal sealed class AuthoritativeDnsWaiter : IDisposable
{
    private readonly IDnsLookups _lookups;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly DnsWaitOptions _options;
    private readonly IReadOnlyList<IPEndPoint>? _fixedServers;
    private readonly IReadOnlyList<IPublicDns> _public;
    private readonly IDisposable? _owned;

    /// <param name="fixedServers">Tests' servers, used instead of finding them. An empty list is a failure, not a request to find them.</param>
    /// <param name="publicDns">The fallback resolvers. None means no fallback.</param>
    internal AuthoritativeDnsWaiter(IDnsLookups lookups, TimeProvider time, ILogger logger, DnsWaitOptions? options = null, IReadOnlyList<IPEndPoint>? fixedServers = null, IReadOnlyList<IPublicDns>? publicDns = null, IDisposable? owned = null)
    {
        _lookups = lookups;
        _time = time;
        _logger = logger;
        _options = options ?? new DnsWaitOptions();
        _fixedServers = fixedServers;
        _public = publicDns ?? Array.Empty<IPublicDns>();
        _owned = owned;
    }

    internal static AuthoritativeDnsWaiter Create(ILogger logger, TimeProvider time, DnsWaitOptions? options = null, IReadOnlyList<IPEndPoint>? fixedServers = null)
    {
        var o = options ?? new DnsWaitOptions();
        var http = DohResolver.CreateClient(o.PublicQueryTimeout);
        var resolvers = (o.PublicResolvers ?? PublicResolver.Defaults).Select(r => (IPublicDns)new DohResolver(http, r)).ToList();
        return new AuthoritativeDnsWaiter(new DnsClientLookups(o.QueryTimeout, o.DiscoveryServers), time, logger, o, fixedServers, resolvers, http);
    }

    private enum Heard
    {
        CouldNotAsk,
        NotThere,
        Serves,
    }

    public void Dispose() => _owned?.Dispose();

    internal async Task WaitAsync(string name, string value, CancellationToken ct)
    {
        var host = name.Trim().TrimEnd('.');
        var servers = _fixedServers ?? await FindServersAsync(host, ct).ConfigureAwait(false);
        if (servers.Count == 0)
        {
            // Nothing trustworthy to ask. Falling back to the system resolver would bring the caching back.
            throw new DnsWaitException(DnsWaitCause.NoServers, "No authoritative nameservers were found for " + host + ".");
        }

        var started = _time.GetTimestamp();
        var reached = false;
        for (var round = 1; ; round++)
        {
            // Public DNS only while it could still stand in (see the class comment for why not from round 1).
            var askPublic = !reached && round >= _options.PublicAfterRounds && _public.Count > 0;
            var nameservers = Task.WhenAll(servers.Select(s => AskServerAsync(s, host, value, ct)));
            var resolvers = askPublic ? Task.WhenAll(_public.Select(p => AskPublicAsync(p, host, value, ct))) : Task.FromResult(Array.Empty<bool>());
            var heard = await nameservers.ConfigureAwait(false);
            var publicSees = await resolvers.ConfigureAwait(false);

            var seen = heard.Count(h => h == Heard.Serves);
            var notThere = heard.Count(h => h == Heard.NotThere);
            var unreachable = heard.Count(h => h == Heard.CouldNotAsk);
            reached |= seen + notThere > 0;
            var blocked = !reached && round >= _options.PublicAfterRounds && _public.Count > 0;
            var publicHasIt = askPublic && publicSees.Length == _public.Count && publicSees.All(s => s);
            var mode = !blocked ? DnsWaitModes.Direct : publicHasIt ? DnsWaitModes.PublicSeen : DnsWaitModes.Public;
            DnsWaitProgress.Report(round, seen, servers.Count, unreachable, mode);
            _logger.LogDebug("DNS challenge round {Round}: {Seen} of {Total} nameservers serve the record, {Unreachable} couldn't be asked (check: {Mode}).", round, seen, servers.Count, unreachable, mode);
            if (seen == servers.Count)
            {
                _logger.LogInformation("The DNS challenge record is on all {Total} nameservers for {Name} (round {Round}).", servers.Count, host, round);
                return;
            }

            if (blocked && publicHasIt)
            {
                _logger.LogInformation(
                    "None of the {Total} nameservers for {Name} can be asked from this network, so Trailhead checked through public DNS, and {Resolvers} see the record. Waiting {Settle} s more before Let's Encrypt looks.",
                    servers.Count,
                    host,
                    string.Join(" and ", _public.Select(p => p.Name)),
                    _options.PublicSettle.TotalSeconds);
                await Task.Delay(_options.PublicSettle, _time, ct).ConfigureAwait(false);
                return;
            }

            var elapsed = _time.GetElapsedTime(started);
            if (elapsed >= _options.Timeout)
            {
                throw GiveUp(host, seen, notThere, unreachable, servers.Count, elapsed, askPublic);
            }

            var left = _options.Timeout - elapsed;
            await Task.Delay(left < _options.Interval ? left : _options.Interval, _time, ct).ConfigureAwait(false);
        }
    }

    private DnsWaitException GiveUp(string host, int seen, int notThere, int unreachable, int total, TimeSpan elapsed, bool askedPublic)
    {
        // What the user needs: did the servers not answer, or not have it? One that answered without it means the record
        // isn't everywhere; otherwise the ones missing simply couldn't be asked from here.
        var cause = notThere > 0 ? DnsWaitCause.Missing : DnsWaitCause.Unreachable;
        var why = cause == DnsWaitCause.Missing
            ? $"{notThere} answered without it"
            : askedPublic ? $"{unreachable} couldn't be asked from this network, and public DNS didn't see it either" : $"{unreachable} couldn't be asked from this network";
        var message = $"The DNS challenge record for {host} was on {seen} of {total} nameservers after {elapsed.TotalSeconds:0} s: {why}.";
        _logger.LogInformation("Trailhead stopped waiting for the DNS challenge record for {Name}: on {Seen} of {Total} nameservers after {Seconds:0} s, {NotThere} answered without it, {Unreachable} couldn't be asked.", host, seen, total, elapsed.TotalSeconds, notThere, unreachable);
        return new DnsWaitException(cause, message);
    }

    /// <summary>Asks one server over UDP and TCP at once. "Serves" from either settles it; otherwise the better of the two.</summary>
    private async Task<Heard> AskServerAsync(IPEndPoint server, string name, string value, CancellationToken ct)
    {
        using var rest = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var pending = new List<Task<Heard>>
        {
            AskAsync(server, name, value, DnsTransport.Udp, rest.Token),
            AskAsync(server, name, value, DnsTransport.Tcp, rest.Token),
        };
        var best = Heard.CouldNotAsk;
        try
        {
            while (pending.Count > 0)
            {
                var done = await Task.WhenAny(pending).ConfigureAwait(false);
                pending.Remove(done);
                var heard = await done.ConfigureAwait(false);
                best = heard > best ? heard : best;
                if (best == Heard.Serves)
                {
                    break;
                }
            }
        }
        finally
        {
            // The other question isn't needed now; stop it and let it end before the token goes away.
            await rest.CancelAsync().ConfigureAwait(false);
            try
            {
                await Task.WhenAll(pending).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Cancelled by us, so whatever it ended with says nothing about the server.
            }
        }

        return best;
    }

    private async Task<Heard> AskAsync(IPEndPoint server, string name, string value, DnsTransport transport, CancellationToken ct)
    {
        // Our own bound, through TimeProvider, besides the one inside DnsClient.
        using var limit = new CancellationTokenSource(_options.QueryTimeout + TimeSpan.FromSeconds(1), _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
        try
        {
            var answer = await _lookups.QueryTxtAsync(server, name, transport, linked.Token).ConfigureAwait(false);
            if (!(answer.Authoritative || _options.AcceptNonAuthoritative) || answer.Truncated || answer.ResponseCode is not (0 or 3))
            {
                _logger.LogDebug("A nameserver gave no answer of its own over {Transport} (code {Code}, authoritative {Authoritative}).", transport, answer.ResponseCode, answer.Authoritative);
                return Heard.CouldNotAsk;
            }

            return answer.Values.Any(v => v.Trim() == value) ? Heard.Serves : Heard.NotThere;
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            // A server that can't be asked counts as not serving it yet; the next round asks again.
            _logger.LogDebug("A nameserver could not be asked for the DNS challenge record over {Transport} ({Error}).", transport, e.GetType().Name);
            return Heard.CouldNotAsk;
        }
    }

    private async Task<bool> AskPublicAsync(IPublicDns resolver, string name, string value, CancellationToken ct)
    {
        using var limit = new CancellationTokenSource(_options.PublicQueryTimeout, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
        try
        {
            var values = await resolver.QueryTxtAsync(name, linked.Token).ConfigureAwait(false);
            return values.Any(v => v.Trim() == value);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            _logger.LogDebug("{Resolver}'s public DNS could not be asked for the DNS challenge record ({Error}).", resolver.Name, e.GetType().Name);
            return false;
        }
    }

    /// <summary>
    /// Walks up from the name to the nearest zone that has NS records (for a Dynu hostname that is the hostname itself,
    /// for a subdomain a parent), then takes each nameserver's IPv4 addresses, or its IPv6 ones when it has no IPv4.
    /// </summary>
    private async Task<IReadOnlyList<IPEndPoint>> FindServersAsync(string host, CancellationToken ct)
    {
        var labels = host.Split('.');
        for (var i = 0; i < labels.Length - 1; i++)
        {
            var zone = string.Join('.', labels[i..]);
            var found = new List<IPEndPoint>();
            try
            {
                foreach (var ns in await _lookups.LookupNsAsync(zone, ct).ConfigureAwait(false))
                {
                    var v4 = await _lookups.LookupAddressesAsync(ns, AddressFamily.InterNetwork, ct).ConfigureAwait(false);
                    var addresses = v4.Count > 0 ? v4 : await _lookups.LookupAddressesAsync(ns, AddressFamily.InterNetworkV6, ct).ConfigureAwait(false);
                    found.AddRange(addresses.Select(a => new IPEndPoint(a, _options.NameServerPort)));
                }
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                _logger.LogDebug("Looking up the nameservers of {Zone} failed ({Error}).", zone, e.GetType().Name);
                continue;
            }

            if (found.Count > 0)
            {
                return found.Distinct().ToList();
            }
        }

        return Array.Empty<IPEndPoint>();
    }
}
