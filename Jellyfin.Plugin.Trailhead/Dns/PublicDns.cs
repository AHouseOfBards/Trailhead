using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Jellyfin.Plugin.Trailhead.Health;

namespace Jellyfin.Plugin.Trailhead.Dns;

/// <summary>A public resolver asked over HTTPS, for networks where the zone's nameservers can't be asked directly.</summary>
internal interface IPublicDns
{
    /// <summary>Who it is, for the log.</summary>
    string Name { get; }

    /// <summary>The TXT values the resolver sees for the name. Throws if it can't be asked or answers with an error.</summary>
    Task<IReadOnlyList<string>> QueryTxtAsync(string name, CancellationToken ct);
}

/// <summary>A public resolver's DNS-over-HTTPS JSON endpoint.</summary>
/// <param name="Name">Who it is, for the log.</param>
/// <param name="Endpoint">The JSON API's URL, without a query.</param>
/// <param name="ExtraQuery">Anything else the request carries, starting with "&amp;", or empty.</param>
internal sealed record PublicResolver(string Name, Uri Endpoint, string ExtraQuery = "")
{
    /// <summary>
    /// Cloudflare's and Google's JSON APIs. Both take <c>name</c> and <c>type</c> on a GET and answer with
    /// <c>Status</c> (the DNS response code) and <c>Answer[]</c> of <c>name</c>/<c>type</c>/<c>TTL</c>/<c>data</c>:
    /// developers.cloudflare.com/1.1.1.1/encryption/dns-over-https/make-api-requests/dns-json/ (wants
    /// <c>Accept: application/dns-json</c>) and developers.google.com/speed/public-dns/docs/doh/json. Google's
    /// <c>edns_client_subnet=0.0.0.0/0</c> keeps every part of the server's address from going on to the nameservers.
    /// </summary>
    internal static IReadOnlyList<PublicResolver> Defaults { get; } = new[]
    {
        new PublicResolver("Cloudflare", new Uri("https://cloudflare-dns.com/dns-query")),
        new PublicResolver("Google", new Uri("https://dns.google/resolve"), "&edns_client_subnet=0.0.0.0/0"),
    };
}

/// <summary>One DNS-over-HTTPS JSON resolver. Only the challenge name is sent.</summary>
internal sealed class DohResolver : IPublicDns
{
    private const int MaxBody = 64 * 1024;
    private const int TxtType = 16;

    private readonly HttpClient _http;
    private readonly PublicResolver _resolver;

    internal DohResolver(HttpClient http, PublicResolver resolver)
    {
        _http = http;
        _resolver = resolver;
    }

    public string Name => _resolver.Name;

    /// <summary>
    /// The client the resolvers share. No redirects: an answer has to come from the resolver itself. The system proxy
    /// applies, as it does for Dynu and Let's Encrypt, so a network that needs one for the internet still works; a
    /// proxy can't change what an HTTPS resolver says. The waiter bounds each question through TimeProvider.
    /// </summary>
    internal static HttpClient CreateClient(TimeSpan connectTimeout)
        => new(new SocketsHttpHandler { AllowAutoRedirect = false, ConnectTimeout = connectTimeout }, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };

    public async Task<IReadOnlyList<string>> QueryTxtAsync(string name, CancellationToken ct)
    {
        var url = new Uri(_resolver.Endpoint.AbsoluteUri + "?name=" + Uri.EscapeDataString(name) + "&type=TXT" + _resolver.ExtraQuery);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/dns-json"));
        request.Headers.UserAgent.ParseAdd(CheckHostClient.UserAgent);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.OK)
        {
            throw new HttpRequestException("The resolver answered HTTP " + ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture) + ".");
        }

        var body = await ReadCappedAsync(response.Content, ct).ConfigureAwait(false);
        return Parse(body, name);
    }

    /// <summary>The TXT values for the name in a JSON answer. Throws for a DNS error other than "no such name".</summary>
    internal static IReadOnlyList<string> Parse(byte[] body, string name)
    {
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("Status", out var status) || status.ValueKind != JsonValueKind.Number)
        {
            throw new FormatException("The resolver's answer has no DNS status.");
        }

        // 0 NOERROR and 3 NXDOMAIN are answers; SERVFAIL and the rest mean the resolver couldn't find out.
        var code = status.GetInt32();
        if (code is not (0 or 3))
        {
            throw new InvalidOperationException("The resolver answered DNS status " + code.ToString(CultureInfo.InvariantCulture) + ".");
        }

        var values = new List<string>();
        if (!root.TryGetProperty("Answer", out var answers) || answers.ValueKind != JsonValueKind.Array)
        {
            return values;
        }

        var want = name.TrimEnd('.');
        foreach (var a in answers.EnumerateArray())
        {
            if (a.ValueKind == JsonValueKind.Object
                && a.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.Number && type.GetInt32() == TxtType
                && a.TryGetProperty("name", out var owner) && owner.ValueKind == JsonValueKind.String
                && string.Equals(owner.GetString()!.TrimEnd('.'), want, StringComparison.OrdinalIgnoreCase)
                && a.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.String)
            {
                values.Add(TxtData(data.GetString()!));
            }
        }

        return values;
    }

    /// <summary>
    /// One TXT record's text. Cloudflare sends it in zone-file form, each string quoted ("\"abc\"", or "\"a\" \"b\"" for
    /// several); Google sends the bare text (both seen live, 2026-12-11). Quoted strings are joined, as DNS joins them.
    /// </summary>
    internal static string TxtData(string data)
    {
        var s = data.Trim();
        if (!s.StartsWith('"'))
        {
            return s;
        }

        var text = new StringBuilder();
        var i = 0;
        while (i < s.Length)
        {
            if (s[i] != '"')
            {
                i++;
                continue;
            }

            for (i++; i < s.Length && s[i] != '"'; i++)
            {
                if (s[i] == '\\' && i + 1 < s.Length)
                {
                    i++;
                    if (char.IsAsciiDigit(s[i]) && i + 2 < s.Length && char.IsAsciiDigit(s[i + 1]) && char.IsAsciiDigit(s[i + 2]))
                    {
                        text.Append((char)int.Parse(s.AsSpan(i, 3), NumberStyles.None, CultureInfo.InvariantCulture));
                        i += 2;
                        continue;
                    }
                }

                text.Append(s[i]);
            }

            i++;
        }

        return text.ToString();
    }

    private static async Task<byte[]> ReadCappedAsync(HttpContent content, CancellationToken ct)
    {
        var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            using var buffer = new MemoryStream();
            var chunk = new byte[8192];
            int read;
            while ((read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + read > MaxBody)
                {
                    throw new InvalidDataException("The resolver's answer is too large.");
                }

                buffer.Write(chunk, 0, read);
            }

            return buffer.ToArray();
        }
    }
}
