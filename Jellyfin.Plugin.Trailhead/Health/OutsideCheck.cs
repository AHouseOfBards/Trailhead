using System.Globalization;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Trailhead.Health;

/// <summary>What a check from outside found. Only <see cref="Working"/> means proven.</summary>
internal enum OutsideState
{
    /// <summary>No check ran: it is switched off, or nothing is set up to check.</summary>
    NotChecked,

    /// <summary>Positive proof: Trailhead's listener answered our own token from outside.</summary>
    Working,

    /// <summary>Something outside connected to the port. Not proof: an ISP filter or the router's own page can accept a connection too.</summary>
    PortOpen,

    /// <summary>A web server answered from outside, and it wasn't Trailhead: the port goes to another server.</summary>
    OtherServer,

    /// <summary>Every outside node failed to connect.</summary>
    NotReachable,

    /// <summary>The checker didn't give an answer that decides anything.</summary>
    CouldNotCheck,
}

/// <summary>An outside check's answer. <paramref name="Reason"/> is a code (<c>timeout</c>, <c>refused</c>…), never the checker's text.</summary>
internal sealed record OutsideResult(OutsideState State, string? Reason = null);

/// <summary>Asks something on the internet whether <c>host:port</c> answers.</summary>
internal interface IOutsideCheck
{
    /// <summary>Never throws except <see cref="OperationCanceledException"/> for <paramref name="ct"/>.</summary>
    Task<OutsideResult> CheckAsync(string host, int port, CancellationToken ct);
}

/// <summary>
/// The switch in front of the third-party checker. Two things must both be on: the owner's constant and the
/// admin's own setting (on by default, the opt-out). With either off, the answer is <see cref="OutsideState.NotChecked"/>
/// and nothing leaves the server: the checker keeps a public report page with the hostname for every check.
/// </summary>
internal sealed class OutsideCheckSwitch : IOutsideCheck
{
    /// <summary>
    /// On by default, used gently: setup's outside-check step, "Run checks now", and at most once a
    /// day from the health task. The owner flips it; nothing else may.
    /// </summary>
    internal const bool CheckHostTermsConfirmed = true;

    private readonly IOutsideCheck _inner;
    private readonly Func<bool> _allowed;
    private readonly bool _termsConfirmed;

    internal OutsideCheckSwitch(IOutsideCheck inner, Func<bool> allowedByAdmin, bool termsConfirmed = CheckHostTermsConfirmed)
    {
        _inner = inner;
        _allowed = allowedByAdmin;
        _termsConfirmed = termsConfirmed;
    }

    /// <summary>Both switches on.</summary>
    internal bool Enabled
    {
        get
        {
            try
            {
                return _termsConfirmed && _allowed();
            }
            catch (Exception)
            {
                return false;
            }
        }
    }

    public async Task<OutsideResult> CheckAsync(string host, int port, CancellationToken ct)
    {
        if (!Enabled)
        {
            return new OutsideResult(OutsideState.NotChecked, "switched_off");
        }

        try
        {
            return await _inner.CheckAsync(host, port, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return new OutsideResult(OutsideState.CouldNotCheck, "checker_failed");
        }
    }
}

/// <summary>
/// check-host.net's HTTP check (https://check-host.net/about/api): <c>GET /check-http?host=https://name:port/path&amp;max_nodes=N</c>
/// with <c>Accept: application/json</c> answers a <c>request_id</c>; <c>GET /check-result/{id}</c> then answers, per
/// node, <c>null</c> while it is still checking, else <c>[[ok, seconds, "message", "status code" or null, "address"]]</c>.
/// Read live on 2026-12-12: <c>[[0,0.30,"Not Found","404","…"]]</c>, <c>[[1,0.40,"Unknown","299","…"]]</c>, and
/// <c>[[0,1.52,"Connection reset by peer",null,"…"]]</c>. It doesn't check the certificate (a wrong-name site
/// answered 200) and it reports only the status code, never the body.
/// </summary>
/// <remarks>
/// It used the TCP check until 0.9.1. A connect can't tell whose server answered, and on the owner's network outside
/// 443 went to another machine's nginx: the check said "port open" and Trailhead believed it had 443. Now it asks for
/// <c>/.trailhead/check/{token}</c>, which only Trailhead's listener answers, with the unusual status
/// <see cref="Edge.PhoneTest.CheckStatus"/>. A plain 200 wouldn't do: a catch-all server answers 200 to any path.
/// </remarks>
internal sealed class CheckHostClient : IOutsideCheck, IDisposable
{
    internal static readonly Uri DefaultBase = new("https://check-host.net/");

    /// <summary>Every request names Trailhead and its version, so the checker's operator can tell who is asking.</summary>
    internal static readonly string UserAgent = "Trailhead/" + (typeof(CheckHostClient).Assembly.GetName().Version?.ToString(3) ?? "0.0.0") + " (Jellyfin plugin; +https://github.com/AHouseOfBards/Trailhead)";

    private const int MaxBody = 64 * 1024;

    private readonly HttpClient _http;
    private readonly bool _owns;
    private readonly Uri _base;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly TimeSpan _pollEvery;
    private readonly TimeSpan _pollFor;
    private readonly Func<string?> _checkToken;

    /// <param name="checkToken">Makes a token Trailhead's listener answers for a few minutes (<see cref="Edge.PhoneTest.CreateCheckToken"/>); null when there's no listener to ask.</param>
    internal CheckHostClient(HttpClient? http, ILogger logger, TimeProvider? time = null, Uri? baseUrl = null, TimeSpan? pollEvery = null, TimeSpan? pollFor = null, Func<string?>? checkToken = null)
    {
        _checkToken = checkToken ?? (() => null);
        _owns = http is null;
        _http = http ?? new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(10) }) { Timeout = TimeSpan.FromSeconds(20) };
        _base = baseUrl ?? DefaultBase;
        _time = time ?? TimeProvider.System;
        _logger = logger;
        _pollEvery = pollEvery ?? TimeSpan.FromSeconds(2);
        _pollFor = pollFor ?? TimeSpan.FromSeconds(30);
    }

    public async Task<OutsideResult> CheckAsync(string host, int port, CancellationToken ct)
    {
        try
        {
            if (_checkToken() is not { Length: > 0 } token)
            {
                // Without Trailhead's listener nothing could answer the token, so a check could only mislead.
                return new OutsideResult(OutsideState.CouldNotCheck, "no_listener");
            }

            var url = "https://" + host + (port == 443 ? string.Empty : ":" + port.ToString(CultureInfo.InvariantCulture)) + Edge.PhoneTest.CheckPrefix + token;
            string? id;
            using (var start = await GetAsync("check-http?host=" + Uri.EscapeDataString(url) + "&max_nodes=3", ct).ConfigureAwait(false))
            {
                id = start is { RootElement.ValueKind: JsonValueKind.Object } && start.RootElement.TryGetProperty("request_id", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null;
            }

            if (string.IsNullOrEmpty(id) || !id.All(char.IsAsciiLetterOrDigit))
            {
                return new OutsideResult(OutsideState.CouldNotCheck, "no_request");
            }

            var until = _time.GetUtcNow() + _pollFor;
            while (true)
            {
                await Task.Delay(_pollEvery, _time, ct).ConfigureAwait(false);
                using var result = await GetAsync("check-result/" + id, ct).ConfigureAwait(false);
                var verdict = Read(result);
                if (verdict is not null || _time.GetUtcNow() >= until)
                {
                    verdict ??= new OutsideResult(OutsideState.CouldNotCheck, "no_answer");
                    if (verdict.State != OutsideState.Working)
                    {
                        // The owner's 0.9.5 server saw only timeouts while checks made by hand got through; the log
                        // had nothing to tell them apart. The request id is check-host's public record of the check.
                        _logger.LogInformation("The outside check of port {Port} answered {Reason} (check-host {Id}: {Nodes})", port, verdict.Reason, id, Nodes(result));
                    }

                    return verdict;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            _logger.LogInformation("The outside check didn't answer ({Error})", e.GetType().Name);
            return new OutsideResult(OutsideState.CouldNotCheck, "checker_failed");
        }
    }

    /// <summary>
    /// The verdict once a node got Trailhead's answer, or every node has answered; null while any is still checking.
    /// Trailhead's status from any node is proof. Any other status code means another web server has the port
    /// (<c>http_404</c> and so on in the reason). Only errors (no status code) is "not reachable".
    /// </summary>
    internal static OutsideResult? Read(JsonDocument? doc)
    {
        if (doc is null || doc.RootElement.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var nodes = 0;
        var pending = 0;
        var timeouts = 0;
        var refused = 0;
        string? other = null;
        foreach (var node in doc.RootElement.EnumerateObject())
        {
            nodes++;
            var v = node.Value;
            if (v.ValueKind == JsonValueKind.Null)
            {
                pending++;
                continue;
            }

            if (v.ValueKind != JsonValueKind.Array || v.GetArrayLength() == 0 || v[0].ValueKind != JsonValueKind.Array || v[0].GetArrayLength() < 4)
            {
                continue;
            }

            var entry = v[0];
            var code = Code(entry[3]);
            if (code == Edge.PhoneTest.CheckStatus)
            {
                return new OutsideResult(OutsideState.Working, "trailhead");
            }

            if (code is { } status)
            {
                other ??= "http_" + status.ToString(CultureInfo.InvariantCulture);
                continue;
            }

            var text = entry[2].ValueKind == JsonValueKind.String ? entry[2].GetString() ?? string.Empty : string.Empty;
            if (text.Contains("refused", StringComparison.OrdinalIgnoreCase))
            {
                refused++;
            }
            else
            {
                timeouts++;
            }
        }

        if (nodes == 0 || pending > 0)
        {
            return null;
        }

        if (other is not null)
        {
            return new OutsideResult(OutsideState.OtherServer, other);
        }

        if (refused + timeouts == 0)
        {
            return new OutsideResult(OutsideState.CouldNotCheck, "no_answer");
        }

        return new OutsideResult(OutsideState.NotReachable, refused > 0 ? "refused" : "timeout");
    }

    /// <summary>
    /// A node's status code. Most nodes send it as a string ("404"), but some send a number (404): read live on
    /// 2026-12-12, de1 answered 302 and 404 as numbers. Only the string was read until 0.9.6, so a node that got
    /// Trailhead's 299 as a number was counted as a timeout.
    /// </summary>
    private static int? Code(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String when int.TryParse(value.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var c) => c,
        JsonValueKind.Number when value.TryGetInt32(out var n) && n >= 0 => n,
        _ => null,
    };

    /// <summary>
    /// What each node said, for the log when the answer isn't Trailhead's: "de1: 404; fr2: Connection timed out".
    /// Never the address at the end of each entry: that is the server's public IP.
    /// </summary>
    internal static string Nodes(JsonDocument? doc)
    {
        if (doc is null || doc.RootElement.ValueKind != JsonValueKind.Object)
        {
            return string.Empty;
        }

        var parts = new List<string>();
        foreach (var node in doc.RootElement.EnumerateObject())
        {
            var name = node.Name.Split('.')[0];
            var v = node.Value;
            if (v.ValueKind != JsonValueKind.Array || v.GetArrayLength() == 0 || v[0].ValueKind != JsonValueKind.Array || v[0].GetArrayLength() < 4)
            {
                parts.Add(name + ": none");
                continue;
            }

            var said = Code(v[0][3]) is { } code
                ? code.ToString(CultureInfo.InvariantCulture)
                : v[0][2].ValueKind == JsonValueKind.String ? v[0][2].GetString() ?? string.Empty : string.Empty;
            parts.Add(name + ": " + (said.Length > 80 ? said[..80] : said));
        }

        return string.Join("; ", parts);
    }

    public void Dispose()
    {
        if (_owns)
        {
            _http.Dispose();
        }
    }

    private async Task<JsonDocument?> GetAsync(string path, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(_base, path));
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.UserAgent.ParseAdd(UserAgent);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.OK)
        {
            return null;
        }

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > MaxBody)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        try
        {
            return JsonDocument.Parse(buffer.ToArray());
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
