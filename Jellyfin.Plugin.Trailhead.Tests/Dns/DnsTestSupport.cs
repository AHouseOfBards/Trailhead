using System.Net;
using System.Net.Sockets;
using System.Text;
using Jellyfin.Plugin.Trailhead.Dns;
using Microsoft.Extensions.Time.Testing;

namespace Jellyfin.Plugin.Trailhead.Tests.Dns;

internal static class Clock
{
    /// <summary>
    /// Runs the clock while a task waits on it: a retry's backoff and the waiter's poll interval are TimeProvider delays,
    /// so they only end when the fake time moves. The real pause between steps lets the task run in between.
    /// </summary>
    internal static async Task<T> PumpAsync<T>(Task<T> task, FakeTimeProvider time, TimeSpan? step = null)
    {
        await PumpAsync((Task)task, time, step);
        return task.Result;
    }

    internal static async Task PumpAsync(Task task, FakeTimeProvider time, TimeSpan? step = null)
    {
        var giveUp = DateTime.UtcNow.AddSeconds(20);
        while (!task.IsCompleted)
        {
            if (DateTime.UtcNow > giveUp)
            {
                throw new TimeoutException("The task did not finish while the fake clock ran.");
            }

            time.Advance(step ?? TimeSpan.FromSeconds(1));
            await Task.Delay(5);
        }

        await task;
    }

    /// <summary>For a wait that should be over at once. If the code keeps waiting, the test fails instead of hanging.</summary>
    internal static async Task WithinAsync(Task task, int seconds = 5)
    {
        try
        {
            await task.WaitAsync(TimeSpan.FromSeconds(seconds));
        }
        catch (TimeoutException)
        {
            throw new Xunit.Sdk.XunitException($"The wait did not finish within {seconds} s; it should have been over at once.");
        }
    }

    internal static async Task UntilAsync(Func<bool> condition, string what)
    {
        var giveUp = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > giveUp)
            {
                throw new TimeoutException("Gave up waiting for " + what + ".");
            }

            await Task.Delay(5);
        }
    }
}

/// <summary>The waiter's DNS, answered from tables, with every call noted.</summary>
internal sealed class FakeLookups : IDnsLookups
{
    private readonly object _gate = new();
    private readonly List<string> _nsAsked = new();
    private readonly List<(IPEndPoint Server, string Name, DnsTransport Transport)> _txtAsked = new();

    internal Dictionary<string, string[]> Ns { get; } = new(StringComparer.OrdinalIgnoreCase);

    internal Dictionary<string, IPAddress[]> V4 { get; } = new(StringComparer.OrdinalIgnoreCase);

    internal Dictionary<string, IPAddress[]> V6 { get; } = new(StringComparer.OrdinalIgnoreCase);

    internal HashSet<string> NsThrows { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The TXT values each server serves, authoritatively, on both transports. A server missing from it can't be asked.</summary>
    internal Dictionary<IPEndPoint, string[]> Txt { get; } = new();

    /// <summary>One server's answer on one transport, instead of <see cref="Txt"/>.</summary>
    internal Dictionary<(IPEndPoint, DnsTransport), TxtAnswer> Answers { get; } = new();

    internal IReadOnlyList<string> NsAsked
    {
        get
        {
            lock (_gate)
            {
                return _nsAsked.ToList();
            }
        }
    }

    internal IReadOnlyList<(IPEndPoint Server, string Name, DnsTransport Transport)> TxtAsked
    {
        get
        {
            lock (_gate)
            {
                return _txtAsked.ToList();
            }
        }
    }

    public Task<IReadOnlyList<string>> LookupNsAsync(string zone, CancellationToken ct)
    {
        lock (_gate)
        {
            _nsAsked.Add(zone);
        }

        if (NsThrows.Contains(zone))
        {
            throw new InvalidOperationException("the resolver is down");
        }

        return Task.FromResult<IReadOnlyList<string>>(Ns.TryGetValue(zone, out var ns) ? ns : Array.Empty<string>());
    }

    public Task<IReadOnlyList<IPAddress>> LookupAddressesAsync(string host, AddressFamily family, CancellationToken ct)
    {
        var table = family == AddressFamily.InterNetworkV6 ? V6 : V4;
        return Task.FromResult<IReadOnlyList<IPAddress>>(table.TryGetValue(host, out var a) ? a : Array.Empty<IPAddress>());
    }

    public Task<TxtAnswer> QueryTxtAsync(IPEndPoint server, string name, DnsTransport transport, CancellationToken ct)
    {
        lock (_gate)
        {
            _txtAsked.Add((server, name, transport));
            if (Answers.TryGetValue((server, transport), out var answer))
            {
                return Task.FromResult(answer);
            }

            if (!Txt.TryGetValue(server, out var values))
            {
                throw new TimeoutException("the server did not answer");
            }

            return Task.FromResult(new TxtAnswer(0, true, false, values));
        }
    }
}

/// <summary>A public resolver answered from a list, with every question noted.</summary>
internal sealed class FakePublicDns : IPublicDns
{
    private int _asked;

    internal FakePublicDns(string name) => Name = name;

    public string Name { get; }

    /// <summary>What it sees. Null: it can't be asked.</summary>
    internal string[]? Values { get; set; }

    internal int Asked => Volatile.Read(ref _asked);

    public Task<IReadOnlyList<string>> QueryTxtAsync(string name, CancellationToken ct)
    {
        Interlocked.Increment(ref _asked);
        return Values is { } v ? Task.FromResult<IReadOnlyList<string>>(v) : throw new HttpRequestException("the resolver did not answer");
    }
}

/// <summary>How the fake DNS server answers a question on one transport.</summary>
internal enum FakeReply
{
    /// <summary>From its tables, with the authoritative-answer bit set, as a zone's own nameserver does.</summary>
    Answer,

    /// <summary>From its tables, with the authoritative-answer bit clear and recursion available: a resolver in the way.</summary>
    Relayed,

    /// <summary>SERVFAIL, as the owner's router did for questions with recursion off.</summary>
    ServFail,

    /// <summary>REFUSED.</summary>
    Refused,

    /// <summary>No answer at all.</summary>
    Drop,
}

/// <summary>
/// A DNS server on a real UDP socket and a real TCP listener (127.0.0.1, the same free port), for the DnsClient code.
/// It answers NS, A and TXT from tables and notes whether each query had the recursion-desired bit set, which the
/// waiter must leave off, and which transport it came on. Each transport can be told to misbehave.
/// </summary>
internal sealed class FakeDnsServer : IDisposable
{
    private readonly UdpClient _udp;
    private readonly TcpListener _tcp;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _udpLoop;
    private readonly Task _tcpLoop;
    private readonly object _gate = new();
    private readonly List<(string Name, int Type, bool RecursionDesired, bool Tcp)> _queries = new();

    internal FakeDnsServer()
    {
        // The TCP listener has to share the UDP socket's port, as a real nameserver does; another process can hold
        // that TCP port, so try a few.
        for (var attempt = 0; ; attempt++)
        {
            var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            var tcp = new TcpListener(IPAddress.Loopback, ((IPEndPoint)udp.Client.LocalEndPoint!).Port);
            try
            {
                tcp.Start();
                _udp = udp;
                _tcp = tcp;
                break;
            }
            catch (SocketException) when (attempt < 20)
            {
                udp.Dispose();
            }
        }

        _udpLoop = Task.Run(UdpLoopAsync);
        _tcpLoop = Task.Run(TcpLoopAsync);
    }

    internal IPEndPoint Endpoint => (IPEndPoint)_udp.Client.LocalEndPoint!;

    internal Dictionary<string, string[]> Ns { get; } = new(StringComparer.OrdinalIgnoreCase);

    internal Dictionary<string, IPAddress> A { get; } = new(StringComparer.OrdinalIgnoreCase);

    internal Dictionary<string, string[]> Txt { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>How a UDP question with recursion off is answered. Questions with it on are always answered.</summary>
    internal FakeReply UdpNoRecursion { get; set; } = FakeReply.Answer;

    /// <summary>How a TCP question is answered.</summary>
    internal FakeReply Tcp { get; set; } = FakeReply.Answer;

    internal IReadOnlyList<(string Name, int Type, bool RecursionDesired, bool Tcp)> Queries
    {
        get
        {
            lock (_gate)
            {
                return _queries.ToList();
            }
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _udp.Dispose();
        _tcp.Stop();
        try
        {
            Task.WaitAll(new[] { _udpLoop, _tcpLoop }, TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
        }
    }

    private static void Name(List<byte> to, string name)
    {
        foreach (var label in name.TrimEnd('.').Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            to.Add((byte)label.Length);
            to.AddRange(Encoding.ASCII.GetBytes(label));
        }

        to.Add(0);
    }

    /// <summary>The reply to one query, or null to stay silent.</summary>
    private byte[]? Reply(byte[] q, bool tcp)
    {
        var pos = 12;
        var labels = new List<string>();
        while (q[pos] != 0)
        {
            labels.Add(Encoding.ASCII.GetString(q, pos + 1, q[pos]));
            pos += q[pos] + 1;
        }

        pos++;
        var type = (q[pos] << 8) | q[pos + 1];
        var name = string.Join('.', labels);
        var rd = (q[2] & 0x01) != 0;
        lock (_gate)
        {
            _queries.Add((name, type, rd, tcp));
        }

        var mode = tcp ? Tcp : (rd ? FakeReply.Answer : UdpNoRecursion);
        if (mode == FakeReply.Drop)
        {
            return null;
        }

        var answers = new List<byte[]>();
        switch (type)
        {
            case 2 when Ns.TryGetValue(name, out var ns):
                foreach (var host in ns)
                {
                    var data = new List<byte>();
                    Name(data, host);
                    answers.Add(data.ToArray());
                }

                break;
            case 1 when A.TryGetValue(name, out var ip):
                answers.Add(ip.GetAddressBytes());
                break;
            case 16 when Txt.TryGetValue(name, out var txt):
                foreach (var value in txt)
                {
                    var bytes = Encoding.ASCII.GetBytes(value);
                    answers.Add(new[] { (byte)bytes.Length }.Concat(bytes).ToArray());
                }

                break;
        }

        if (mode is FakeReply.ServFail or FakeReply.Refused)
        {
            answers.Clear();
        }

        // QR, then AA for the zone's own server; a resolver in the way leaves AA clear and sets RA.
        var flags1 = (byte)((mode == FakeReply.Answer ? 0x84 : 0x80) | (q[2] & 0x01));
        var rcode = mode switch { FakeReply.ServFail => 2, FakeReply.Refused => 5, _ => 0 };
        var flags2 = (byte)((mode == FakeReply.Relayed ? 0x80 : 0) | rcode);
        var r = new List<byte> { q[0], q[1], flags1, flags2, 0, 1, (byte)(answers.Count >> 8), (byte)answers.Count, 0, 0, 0, 0 };
        r.AddRange(q.Skip(12).Take(pos + 4 - 12));
        foreach (var data in answers)
        {
            // A pointer back to the question's name, then type, class IN, TTL 1, and the data.
            r.AddRange(new byte[] { 0xC0, 0x0C, (byte)(type >> 8), (byte)type, 0, 1, 0, 0, 0, 1, (byte)(data.Length >> 8), (byte)data.Length });
            r.AddRange(data);
        }

        return r.ToArray();
    }

    private async Task UdpLoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            UdpReceiveResult received;
            try
            {
                received = await _udp.ReceiveAsync(_stop.Token);
            }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                return;
            }

            var reply = Reply(received.Buffer, tcp: false);
            if (reply is null)
            {
                continue;
            }

            try
            {
                await _udp.SendAsync(reply, received.RemoteEndPoint);
            }
            catch (Exception e) when (e is ObjectDisposedException or SocketException)
            {
                return;
            }
        }
    }

    private async Task TcpLoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _tcp.AcceptTcpClientAsync(_stop.Token);
            }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or SocketException or InvalidOperationException)
            {
                return;
            }

            _ = Task.Run(() => ServeTcpAsync(client));
        }
    }

    // DNS over TCP: each message has a two-byte length in front (RFC 1035 4.2.2).
    private async Task ServeTcpAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                var stream = client.GetStream();
                var head = new byte[2];
                await stream.ReadExactlyAsync(head, _stop.Token);
                var q = new byte[(head[0] << 8) | head[1]];
                await stream.ReadExactlyAsync(q, _stop.Token);
                var reply = Reply(q, tcp: true);
                if (reply is null)
                {
                    // Hold the connection open and say nothing, until the test ends.
                    await Task.Delay(Timeout.Infinite, _stop.Token);
                    return;
                }

                await stream.WriteAsync(new[] { (byte)(reply.Length >> 8), (byte)reply.Length }.Concat(reply).ToArray(), _stop.Token);
            }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or SocketException or IOException or EndOfStreamException)
            {
            }
        }
    }
}
