using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.Trailhead.Router.Guide;

/// <summary>Where the router's settings page answered, and what it called itself there (or null).</summary>
internal sealed record RouterBannerResult(string AdminUrl, string? Banner);

/// <summary>
/// Reads the router's own web server to learn what it is and where its settings page is, ported from RASA's
/// <c>internal/probe/banner.go</c>. This is the tier the catalogue uses when UPnP is off and the router reports no
/// maker at all. Best effort throughout: no admin page, a refusal, or silence all mean "no banner", never an error.
/// </summary>
internal static partial class RouterBanner
{
    /// <summary>A login page is a few kilobytes; anything much larger isn't a page whose title names a router.</summary>
    internal const int MaxBody = 128 * 1024;

    /// <summary>A product name; more than this isn't one.</summary>
    internal const int MaxBanner = 200;

    /// <summary>The whole read, every address at once. It runs behind a step the admin is waiting on.</summary>
    internal static readonly TimeSpan Budget = TimeSpan.FromSeconds(4);

    // A same-host redirect to the login page is common (/ to /login.html, http to https). Two is plenty.
    private const int MaxRedirects = 2;

    /// <summary>
    /// Where routers put their settings page: a fixed handful of addresses on the gateway only, not a scan. 80 and 443
    /// alone weren't enough the first time RASA met real hardware: a Verizon router answered on https 450.
    /// </summary>
    internal static readonly IReadOnlyList<(string Scheme, int Port)> AdminPorts = new[]
    {
        ("http", 80),
        ("https", 443),
        // Verizon Fios routers (CR1000A, G3100), confirmed on a real one by RASA.
        ("https", 450),
        // Synology Router Manager: 8000 plain and 8001 secure by default
        // (https://kb.synology.com/en-eu/SRM/tutorial/What_network_ports_are_used_by_SRM_services).
        ("http", 8000),
        ("https", 8001),
        // ASUSWRT serves https on 8443 by default (https://www.asus.com/support/faq/1045854/).
        ("https", 8443),
        // A common plain alternate on ISP and prosumer gear.
        ("http", 8080),
    };

    /// <summary>
    /// A client fit for this read: no proxy (the router is on the LAN), no automatic redirects (one to another host
    /// would send the request off the LAN), and any certificate accepted, because router admin certificates are
    /// self-signed without exception. Nothing is sent (no credentials, no query) and the answer is only matched
    /// against menu paths, so the worst a forged answer can do is pick the wrong guide on a page that offers a picker.
    /// </summary>
    internal static HttpClient CreateClient() => new(new SocketsHttpHandler
    {
        UseProxy = false,
        AllowAutoRedirect = false,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(2),
        MaxResponseHeadersLength = 32,
        PooledConnectionLifetime = TimeSpan.FromSeconds(30),
        SslOptions = { RemoteCertificateValidationCallback = (_, _, _, _) => true },
    })
    {
        Timeout = Timeout.InfiniteTimeSpan,
    };

    /// <summary>Asks the gateway's admin addresses at once. Null when none answered at all.</summary>
    internal static Task<RouterBannerResult?> ReadAsync(HttpClient http, IPAddress gateway, CancellationToken ct)
        => ReadAsync(http, Candidates(gateway), Budget, ct);

    internal static IReadOnlyList<Uri> Candidates(IPAddress gateway)
        => AdminPorts.Select(p => new UriBuilder(p.Scheme, gateway.ToString(), p.Port, "/").Uri).ToList();

    /// <summary>
    /// Raced, not tried in turn: in turn, the first address can spend the whole budget. RASA's first real network had
    /// a gateway that took 3.8 s to answer http. Every address is the same device, so the first that names it wins.
    /// When some answered but none named itself, the first in <paramref name="candidates"/> order that answered gives
    /// the address, with no banner.
    /// </summary>
    internal static async Task<RouterBannerResult?> ReadAsync(HttpClient http, IReadOnlyList<Uri> candidates, TimeSpan budget, CancellationToken ct)
    {
        if (candidates.Count == 0)
        {
            return null;
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(budget);
        var tasks = candidates.Select(u => FetchAsync(http, u, cts.Token)).ToList();
        var pending = tasks.ToList();
        while (pending.Count > 0)
        {
            var done = await Task.WhenAny(pending).ConfigureAwait(false);
            pending.Remove(done);
            if (await done.ConfigureAwait(false) is { Banner: not null } named)
            {
                await cts.CancelAsync().ConfigureAwait(false);
                return named;
            }
        }

        ct.ThrowIfCancellationRequested();
        foreach (var task in tasks)
        {
            if (task.Result is { } answered)
            {
                return answered;
            }
        }

        return null;
    }

    /// <summary>Collapses whitespace, drops control characters and caps the length, so a banner is safe to log and show.</summary>
    internal static string Clean(string text)
    {
        var b = new StringBuilder(Math.Min(text.Length, MaxBanner));
        var space = true;
        foreach (var r in text.EnumerateRunes())
        {
            if (Rune.IsWhiteSpace(r))
            {
                if (!space)
                {
                    b.Append(' ');
                    space = true;
                }

                continue;
            }

            if (Rune.IsControl(r) || Rune.GetUnicodeCategory(r) is System.Globalization.UnicodeCategory.Format or System.Globalization.UnicodeCategory.Surrogate or System.Globalization.UnicodeCategory.PrivateUse or System.Globalization.UnicodeCategory.OtherNotAssigned)
            {
                continue;
            }

            b.Append(r.ToString());
            space = false;
        }

        var cleaned = b.ToString().Trim();
        if (cleaned.EnumerateRunes().Count() > MaxBanner)
        {
            // Cut on a rune boundary: half the catalogue's routers answer in a language other than English.
            cleaned = string.Concat(cleaned.EnumerateRunes().Take(MaxBanner).Select(r => r.ToString())).Trim();
        }

        return cleaned;
    }

    // Never throws: every failure is "this address said nothing".
    private static async Task<RouterBannerResult?> FetchAsync(HttpClient http, Uri url, CancellationToken ct)
    {
        try
        {
            var parts = new List<string>();
            var at = url;
            for (var hop = 0; ; hop++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, at);
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

                // The status isn't checked: a 401 whose realm is "FRITZ!Box" and a 403 login page both name the router.
                if (response.Headers.Server.Count > 0)
                {
                    parts.Add(response.Headers.Server.ToString());
                }

                // Basic-auth realms are often the model name and nothing else.
                foreach (var auth in response.Headers.WwwAuthenticate)
                {
                    parts.Add(auth.ToString());
                }

                var status = (int)response.StatusCode;
                if (status is >= 300 and < 400 && hop < MaxRedirects && response.Headers.Location is { } location)
                {
                    var next = location.IsAbsoluteUri ? location : new Uri(at, location);
                    // Followed only on the same device: a redirect elsewhere would carry the request off the LAN.
                    if ((next.Scheme == Uri.UriSchemeHttp || next.Scheme == Uri.UriSchemeHttps)
                        && string.Equals(next.IdnHost, url.IdnHost, StringComparison.OrdinalIgnoreCase))
                    {
                        at = next;
                        continue;
                    }
                }

                var title = await TitleAsync(response, ct).ConfigureAwait(false);
                if (title is not null)
                {
                    parts.Add(WebUtility.HtmlDecode(title));
                }

                var banner = Clean(string.Join(' ', parts));
                var root = new UriBuilder(at.Scheme, at.Host, at.Port, "/").Uri.ToString();
                return new RouterBannerResult(root, banner.Length == 0 ? null : banner);
            }
        }
        catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException or InvalidOperationException or UriFormatException or System.Security.Authentication.AuthenticationException)
        {
            return null;
        }
    }

    private static async Task<string?> TitleAsync(HttpResponseMessage response, CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var buffer = new byte[MaxBody];
        var read = 0;
        while (read < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(read), ct).ConfigureAwait(false);
            if (n == 0)
            {
                break;
            }

            read += n;
        }

        var body = Encoding.UTF8.GetString(buffer, 0, read);
        try
        {
            var m = TitlePattern().Match(body);
            return m.Success ? m.Groups[1].Value : null;
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
    }

    [GeneratedRegex(@"<title[^>]*>(.*?)</title>", RegexOptions.IgnoreCase | RegexOptions.Singleline, matchTimeoutMilliseconds: 200)]
    private static partial Regex TitlePattern();
}
