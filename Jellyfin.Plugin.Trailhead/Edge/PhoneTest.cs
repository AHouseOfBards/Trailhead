using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;

namespace Jellyfin.Plugin.Trailhead.Edge;

/// <summary>Where the phone test is. Codes the page reads.</summary>
internal enum PhoneTestStatus
{
    /// <summary>No token has been made since Jellyfin started.</summary>
    None,

    /// <summary>A token is out and nothing has used it yet.</summary>
    Waiting,

    /// <summary>The token came back, but from this server's own network: not proof (turn Wi-Fi off and try again).</summary>
    FromHome,

    /// <summary>The token came back from outside the home network. Proof that the path works.</summary>
    Passed,

    /// <summary>Fifteen minutes went by without a hit from outside.</summary>
    Expired,
}

/// <summary>The phone test as the page sees it. No address, only its family.</summary>
/// <param name="Port">The outside port the hit asked for (its Host header), so a pass during the 10443 trial is
/// known to have come in on that port and not on 443.</param>
internal sealed record PhoneTestState(PhoneTestStatus Status, DateTimeOffset? ExpiresAt, DateTimeOffset? HitAt, string? Family, int? Port = null);

/// <summary>A new token, for the admin route to hand to the page. <paramref name="Url"/> is set by <see cref="PhoneTest.CreateAt"/>.</summary>
internal sealed record PhoneTestToken(string Token, DateTimeOffset ExpiresAt, string? Url = null);

/// <summary>
/// The phone test: a one-time token the admin opens on a phone with Wi-Fi off. Edge answers it at
/// <c>/.trailhead/phone/{token}</c> on its own listener, not through a Jellyfin route, so Trailhead adds no anonymous
/// Jellyfin route for it. Only our own random token coming back counts: a connection alone could be an ISP filter or
/// the router's own page. In memory only, one token at a time, 15 minutes each.
/// </summary>
internal sealed class PhoneTest
{
    internal const string Prefix = "/.trailhead/";
    internal const string PhonePrefix = "/.trailhead/phone/";
    internal static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(15);

    /// <summary>The outside checker's path: <c>/.trailhead/check/{token}</c>.</summary>
    internal const string CheckPrefix = "/.trailhead/check/";

    /// <summary>
    /// The status Trailhead answers a live check token with. Unusual on purpose: the checker reports only the status
    /// code, and a catch-all server answers 200 (or a redirect, or 404) to any path, never 299.
    /// </summary>
    internal const int CheckStatus = 299;

    /// <summary>The words after <see cref="CheckStatus"/> on the status line, which check-host shows as the node's message.</summary>
    internal const string CheckReason = "Trailhead";

    /// <summary>How long a check token is answered: the checker's start, its nodes, and its 30-second poll.</summary>
    internal static readonly TimeSpan CheckLifetime = TimeSpan.FromMinutes(5);

    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private readonly Dictionary<string, DateTimeOffset> _checks = new(StringComparer.Ordinal);
    private byte[]? _token;
    private string? _url;
    private DateTimeOffset _expires;
    private PhoneTestState _state = new(PhoneTestStatus.None, null, null, null);

    internal PhoneTest(TimeProvider? time = null) => _time = time ?? TimeProvider.System;

    /// <summary>Makes a new token (128 random bits) and drops the one before.</summary>
    internal PhoneTestToken Create() => CreateAt(null);

    /// <summary>
    /// A new token and its link at <paramref name="origin"/> (<c>https://name[:port]</c>). The link is kept while the
    /// token is live so the QR route can draw it without the page sending it back.
    /// </summary>
    internal PhoneTestToken CreateAt(string? origin)
    {
        var bytes = RandomNumberGenerator.GetBytes(16);
        var text = Convert.ToHexString(bytes).ToLowerInvariant();
        var url = origin is null ? null : origin + PhonePrefix + text;
        lock (_gate)
        {
            _token = Encoding.ASCII.GetBytes(text);
            _url = url;
            _expires = _time.GetUtcNow() + Lifetime;
            _state = new PhoneTestState(PhoneTestStatus.Waiting, _expires, null, null);
        }

        return new PhoneTestToken(text, _expires, url);
    }

    /// <summary>
    /// A token for one outside check. Several nodes ask for it, so it isn't used up; it lapses after
    /// <see cref="CheckLifetime"/>. A few may be live at once (setup checks a second port right after the first).
    /// </summary>
    internal string CreateCheckToken()
    {
        var text = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            foreach (var old in _checks.Where(c => c.Value <= now).Select(c => c.Key).ToList())
            {
                _checks.Remove(old);
            }

            while (_checks.Count >= 4)
            {
                _checks.Remove(_checks.MinBy(c => c.Value).Key);
            }

            _checks[text] = now + CheckLifetime;
        }

        return text;
    }

    /// <summary>True when <paramref name="token"/> is a live check token.</summary>
    internal bool IsCheckToken(string token)
    {
        lock (_gate)
        {
            return _checks.TryGetValue(token, out var until) && _time.GetUtcNow() < until;
        }
    }

    /// <summary>The live token's link, or null once it is used up or expired.</summary>
    internal string? CurrentUrl
    {
        get
        {
            var status = State.Status;
            lock (_gate)
            {
                return _token is not null && status is PhoneTestStatus.Waiting or PhoneTestStatus.FromHome ? _url : null;
            }
        }
    }

    internal PhoneTestState State
    {
        get
        {
            lock (_gate)
            {
                if (_state.Status is PhoneTestStatus.Waiting or PhoneTestStatus.FromHome && _time.GetUtcNow() >= _expires)
                {
                    _token = null;
                    _state = _state with { Status = PhoneTestStatus.Expired };
                }

                return _state;
            }
        }
    }

    /// <summary>
    /// A request for <c>/.trailhead/phone/{token}</c>. True when the token is the live one. A hit from outside uses it
    /// up; a hit from home is recorded and leaves it live, so the same code still works once the phone's Wi-Fi is off.
    /// </summary>
    internal bool Hit(string token, IPAddress remote, bool fromHome, int port = 443)
    {
        lock (_gate)
        {
            if (_token is null || _time.GetUtcNow() >= _expires || token.Length != _token.Length
                || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(token), _token))
            {
                return false;
            }

            var family = (remote.IsIPv4MappedToIPv6 ? remote.MapToIPv4() : remote).AddressFamily == AddressFamily.InterNetworkV6 ? "IPv6" : "IPv4";
            if (fromHome)
            {
                _state = new PhoneTestState(PhoneTestStatus.FromHome, _expires, _time.GetUtcNow(), family, port);
                return true;
            }

            _token = null;
            _state = new PhoneTestState(PhoneTestStatus.Passed, _expires, _time.GetUtcNow(), family, port);
            return true;
        }
    }

    /// <summary>
    /// Answers anything under <c>/.trailhead/</c> on Edge. Edge calls it only once its gate has passed: before that the
    /// path to Jellyfin isn't proven, so a pass here would prove nothing about remote access.
    /// </summary>
    internal async Task HandleAsync(HttpContext ctx, IPAddress remote, bool fromHome)
    {
        var path = ctx.Request.Path.Value ?? string.Empty;
        var get = HttpMethods.IsGet(ctx.Request.Method) || HttpMethods.IsHead(ctx.Request.Method);
        ctx.Response.Headers.CacheControl = "no-store";
        if (path.StartsWith(CheckPrefix, StringComparison.Ordinal))
        {
            var check = path[CheckPrefix.Length..];
            var live = get && check.Length == 32 && check.All(char.IsAsciiHexDigitLower) && IsCheckToken(check);
            ctx.Response.StatusCode = live ? CheckStatus : StatusCodes.Status404NotFound;
            if (live && ctx.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpResponseFeature>() is { } response)
            {
                // Kestrel has no words for 299, so the status line was "HTTP/1.1 299 " with nothing after it. On the
                // owner's 0.9.6 server most check-host nodes asked for a live token said "Connection reset by peer",
                // while the same nodes read Edge's "404 Not Found" for a dead one; the missing words were the only
                // difference on the wire, and httpbin's "299 Unknown" reads fine on every node.
                response.ReasonPhrase = CheckReason;
            }

            return;
        }

        var token = path.StartsWith(PhonePrefix, StringComparison.Ordinal) ? path[PhonePrefix.Length..] : null;
        // The Host header's port is the outside port the phone asked for: a browser leaves out :443 and sends :10443.
        var port = ctx.Request.Host.Port ?? 443;
        if (!get || token is null || token.Length != 32 || !token.All(char.IsAsciiHexDigitLower) || !Hit(token, remote, fromHome, port))
        {
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        ctx.Response.StatusCode = StatusCodes.Status200OK;
        ctx.Response.ContentType = "text/html; charset=utf-8";
        ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
        ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
        ctx.Response.Headers.ContentSecurityPolicy = "default-src 'none'; style-src 'unsafe-inline'";
        var text = WebUtility.HtmlEncode(UiText.English(fromHome ? "phone.page.home" : "phone.page.works"));
        var title = WebUtility.HtmlEncode(UiText.English("phone.page.title"));
        var html = string.Format(
            CultureInfo.InvariantCulture,
            "<!doctype html><html><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width, initial-scale=1\"><title>{0}</title><style>body{{font-family:sans-serif;margin:2em;font-size:1.3em}}</style></head><body><p>{1}</p></body></html>",
            title,
            text);
        if (!HttpMethods.IsHead(ctx.Request.Method))
        {
            await ctx.Response.WriteAsync(html, ctx.RequestAborted).ConfigureAwait(false);
        }
    }
}
