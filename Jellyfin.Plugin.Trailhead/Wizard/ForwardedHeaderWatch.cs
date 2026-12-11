using System.Net;
using Campground.Shared.Contracts;
using Jellyfin.Plugin.Trailhead.Edge;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;

namespace Jellyfin.Plugin.Trailhead.Wizard;

/// <summary>A connection that sent forwarded headers: its source as Jellyfin's Kestrel saw it, and how often.</summary>
internal sealed record ForwardedSource(IPAddress Source, DateTimeOffset LastSeen, long Count);

/// <summary>
/// Notices requests that reach Jellyfin with <c>X-Forwarded-For</c>, and from where (T40: forwarded headers from an
/// address that isn't in Known proxies make every remote viewer count as home). Jellyfin's own forwarded-headers
/// middleware drops an untrusted header without a trace (Jellyfin.Server/Startup.cs:184, v12.4), so the only place to
/// see one is in front of it.
/// </summary>
/// <remarks>
/// Off until Trailhead's page or setup arms it: until then the middleware is one volatile read and a call to the next
/// one, so an installed Trailhead that nobody has opened adds nothing to a request (do no harm (a)). It only reads two
/// headers and the connection's address; it never changes a request or a response, and anything it throws is
/// swallowed. Requests that carry Edge's own marker are Edge's (its self-test before Known proxies is in effect) and
/// aren't counted. In memory only, and at most <see cref="MaxSources"/> addresses.
/// </remarks>
internal sealed class ForwardedHeaderWatch
{
    internal const int MaxSources = 16;

    private readonly object _gate = new();
    private readonly Dictionary<IPAddress, ForwardedSource> _sources = new();
    private readonly TimeProvider _time;
    private volatile bool _armed;

    internal ForwardedHeaderWatch(TimeProvider? time = null) => _time = time ?? TimeProvider.System;

    /// <summary>The one the middleware and the check share.</summary>
    internal static ForwardedHeaderWatch Shared { get; } = new();

    internal bool Armed => _armed;

    /// <summary>
    /// Starts watching. Safe to call on every page load: only the first call after being off starts from an empty
    /// list, so traffic from before the page was opened never counts.
    /// </summary>
    internal void Arm()
    {
        if (_armed)
        {
            return;
        }

        lock (_gate)
        {
            _sources.Clear();
            _armed = true;
        }
    }

    /// <summary>Stops watching.</summary>
    internal void Disarm() => _armed = false;

    /// <summary>Looks at one request. Never throws.</summary>
    internal void Observe(IPAddress? source, string? forwardedFor, string? edgeMarker, EdgeIdentity? edge)
    {
        if (!_armed || source is null || string.IsNullOrWhiteSpace(forwardedFor))
        {
            return;
        }

        try
        {
            if (edge is not null && edgeMarker is not null && edgeMarker == edge.Marker)
            {
                return;
            }

            var a = source.IsIPv4MappedToIPv6 ? source.MapToIPv4() : source;
            var now = _time.GetUtcNow();
            lock (_gate)
            {
                if (_sources.TryGetValue(a, out var seen))
                {
                    _sources[a] = seen with { LastSeen = now, Count = seen.Count + 1 };
                    return;
                }

                if (_sources.Count >= MaxSources)
                {
                    var oldest = _sources.Values.MinBy(s => s.LastSeen)!;
                    _sources.Remove(oldest.Source);
                }

                _sources[a] = new ForwardedSource(a, now, 1);
            }
        }
        catch (Exception)
        {
            // A watch must never cost Jellyfin a request.
        }
    }

    /// <summary>The sources seen within <paramref name="window"/>, most recent first.</summary>
    internal IReadOnlyList<ForwardedSource> Recent(TimeSpan window)
    {
        var since = _time.GetUtcNow() - window;
        lock (_gate)
        {
            return _sources.Values.Where(s => s.LastSeen >= since).OrderByDescending(s => s.LastSeen).ToList();
        }
    }
}

/// <summary>
/// Puts <see cref="ForwardedHeaderWatch"/> in front of Jellyfin's pipeline. A startup filter wraps Jellyfin's own
/// <c>Startup.Configure</c>, so this runs before <c>UseForwardedHeaders</c> and sees the real connection address.
/// Plugin services go into the host's own collection (Emby.Server.Implementations/ApplicationHost.cs:490-492, v12.4),
/// which is where ASP.NET Core's web host looks for startup filters.
/// </summary>
internal sealed class ForwardedHeaderFilter : IStartupFilter
{
    private readonly EdgeIdentity? _edge;
    private readonly ForwardedHeaderWatch _watch;

    public ForwardedHeaderFilter(EdgeIdentity? edge = null)
        : this(edge, ForwardedHeaderWatch.Shared)
    {
    }

    internal ForwardedHeaderFilter(EdgeIdentity? edge, ForwardedHeaderWatch watch)
    {
        _edge = edge;
        _watch = watch;
    }

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
        => app =>
        {
            var watch = _watch;
            var edge = _edge;
            app.Use((context, following) =>
            {
                if (watch.Armed)
                {
                    try
                    {
                        var headers = context.Request.Headers;
                        watch.Observe(context.Connection.RemoteIpAddress, headers["X-Forwarded-For"].FirstOrDefault(), headers[HttpsClient.EdgeMarkerHeader].FirstOrDefault(), edge);
                    }
                    catch (Exception)
                    {
                        // Never a reason for Jellyfin to fail a request.
                    }
                }

                return following(context);
            });
            next(app);
        };
}
