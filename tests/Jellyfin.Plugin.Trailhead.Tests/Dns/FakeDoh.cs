using System.Collections.Concurrent;
using Jellyfin.Plugin.Trailhead.Dns;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Trailhead.Tests.Dns;

/// <summary>
/// Cloudflare's and Google's DNS-over-HTTPS JSON APIs on a real Kestrel, at /cloudflare and /google. Each answers its
/// own TXT form, as seen live: Cloudflare quotes the text, Google doesn't.
/// </summary>
internal sealed class FakeDoh : IAsyncDisposable
{
    private readonly WebApplication _app;

    private FakeDoh(WebApplication app, Uri baseUrl)
    {
        _app = app;
        BaseUrl = baseUrl;
    }

    internal Uri BaseUrl { get; }

    /// <summary>Path and query of every request, with its Accept header.</summary>
    internal ConcurrentQueue<(string Url, string Accept)> Seen { get; } = new();

    /// <summary>The TXT values each resolver sees, by name. A name missing from it is "no such name".</summary>
    internal ConcurrentDictionary<string, string[]> Cloudflare { get; } = new(StringComparer.OrdinalIgnoreCase);

    internal ConcurrentDictionary<string, string[]> Google { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The DNS status every answer carries; 2 is SERVFAIL.</summary>
    internal int Status { get; set; }

    internal IReadOnlyList<PublicResolver> Resolvers => new[]
    {
        new PublicResolver("Cloudflare", new Uri(BaseUrl, "cloudflare")),
        new PublicResolver("Google", new Uri(BaseUrl, "google"), "&edns_client_subnet=0.0.0.0/0"),
    };

    internal static async Task<FakeDoh> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        FakeDoh? fake = null;
        app.Run(ctx => fake!.HandleAsync(ctx));
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        fake = new FakeDoh(app, new Uri(address.TrimEnd('/') + "/"));
        return fake;
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }

    private static string Json(string s) => System.Text.Json.JsonSerializer.Serialize(s);

    private async Task HandleAsync(HttpContext ctx)
    {
        Seen.Enqueue((ctx.Request.Path + ctx.Request.QueryString, ctx.Request.Headers.Accept.ToString()));
        var cloudflare = ctx.Request.Path.StartsWithSegments("/cloudflare");
        if (!cloudflare && !ctx.Request.Path.StartsWithSegments("/google"))
        {
            ctx.Response.StatusCode = 404;
            return;
        }

        var name = ctx.Request.Query["name"].ToString();
        var table = cloudflare ? Cloudflare : Google;
        var owner = cloudflare ? name : name + ".";
        var status = Status != 0 ? Status : table.ContainsKey(name) ? 0 : 3;
        var answers = Status == 0 && table.TryGetValue(name, out var values)
            ? string.Join(",", values.Select(v => "{\"name\":" + Json(owner) + ",\"type\":16,\"TTL\":120,\"data\":" + Json(cloudflare ? "\"" + v + "\"" : v) + "}"))
            : null;
        var body = "{\"Status\":" + status + ",\"TC\":false,\"RD\":true,\"RA\":true,\"AD\":false,\"CD\":false,\"Question\":[{\"name\":" + Json(owner) + ",\"type\":16}]"
            + (answers is null ? string.Empty : ",\"Answer\":[" + answers + "]") + "}";
        ctx.Response.ContentType = cloudflare ? "application/dns-json" : "application/json";
        await ctx.Response.WriteAsync(body);
    }
}
