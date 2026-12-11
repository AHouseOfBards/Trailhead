using System.Globalization;
using System.Net;
using System.Text.Json;
using Campground.Shared.Storage;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Trailhead.Health;

/// <summary>What the last look at Jellyfin's releases found. Saved in update-check.json.</summary>
/// <param name="Latest">The newest release's version ("12.4.1"), or null when GitHub hasn't answered yet.</param>
/// <param name="TriedAt">The last time GitHub was asked, answered or not: offline, the ten-minute task would otherwise ask every run.</param>
internal sealed record UpdateState(DateTimeOffset? CheckedAt, string? Latest, string? ReleaseUrl, DateTimeOffset? TriedAt = null);

/// <summary>For the status page: the running version, and the newer one when there is one.</summary>
internal sealed record UpdateStatus(bool Enabled, string Running, string? Latest, bool Newer, DateTimeOffset? CheckedAt, string? ReleaseUrl, string? DockerImage);

/// <summary>
/// Is there a newer Jellyfin (T35, T49)? Jellyfin has no check of its own: <c>SystemInfo.HasUpdateAvailable</c> is
/// <c>[Obsolete("This should be handled by the package manager")]</c> (MediaBrowser.Model/System/SystemInfo.cs:133,
/// v12.4). So this asks GitHub's releases API for <c>jellyfin/jellyfin</c>, at most once a day, and only while the
/// admin allows it. <c>/releases/latest</c> leaves out drafts and pre-releases. Offline, it says nothing and keeps the
/// last answer: a server with no internet has bigger news than an update.
/// </summary>
internal sealed class UpdateCheck : IDisposable
{
    internal static readonly Uri DefaultApi = new("https://api.github.com/repos/jellyfin/jellyfin/releases/latest");

    internal static readonly TimeSpan Every = TimeSpan.FromHours(24);

    /// <summary>After a try that got no usable answer.</summary>
    internal static readonly TimeSpan RetryAfter = TimeSpan.FromHours(1);

    private const int MaxBody = 256 * 1024;

    private readonly HttpClient _http;
    private readonly bool _owns;
    private readonly Uri _api;
    private readonly AtomicJsonFile _file;
    private readonly Func<Version> _running;
    private readonly Func<bool> _allowed;
    private readonly Func<bool> _inDocker;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    internal UpdateCheck(string statePath, Func<Version> running, Func<bool> allowed, Func<bool> inDocker, ILogger logger, HttpClient? http = null, Uri? api = null, TimeProvider? time = null)
    {
        _owns = http is null;
        _http = http ?? new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(10) }) { Timeout = TimeSpan.FromSeconds(20) };
        _api = api ?? DefaultApi;
        _file = new AtomicJsonFile(statePath);
        _running = running;
        _allowed = allowed;
        _inDocker = inDocker;
        _time = time ?? TimeProvider.System;
        _logger = logger;
    }

    /// <summary>The saved answer, without asking anyone.</summary>
    internal UpdateStatus Status()
    {
        var enabled = Safe(_allowed, false);
        var running = Short(Safe(_running, new Version(0, 0)));
        var state = enabled ? Load() : null;
        var newer = state?.Latest is { } latest && Version.TryParse(latest, out var l) && Version.TryParse(running, out var r) && l > r;
        return new UpdateStatus(
            enabled,
            running,
            state?.Latest,
            newer,
            state?.CheckedAt,
            newer ? state?.ReleaseUrl : null,
            newer && Safe(_inDocker, false) ? "jellyfin/jellyfin:" + state!.Latest : null);
    }

    /// <summary>Asks GitHub if the last answer is a day old, then returns <see cref="Status"/>. Never throws except on cancellation.</summary>
    internal async Task<UpdateStatus> RunAsync(CancellationToken ct)
    {
        if (!Safe(_allowed, false))
        {
            return Status();
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var last = Load();
            var now = _time.GetUtcNow();
            if ((last?.CheckedAt is { } at && now - at < Every && now >= at) || (last?.TriedAt is { } tried && now - tried < RetryAfter && now >= tried))
            {
                return Status();
            }

            var latest = await AskAsync(ct).ConfigureAwait(false);
            if (latest is not null)
            {
                Save(new UpdateState(now, latest.Value.Version, latest.Value.Url, now));
            }
            else
            {
                Save(new UpdateState(last?.CheckedAt, last?.Latest, last?.ReleaseUrl, now));
            }
        }
        finally
        {
            _gate.Release();
        }

        return Status();
    }

    public void Dispose()
    {
        _gate.Dispose();
        if (_owns)
        {
            _http.Dispose();
        }
    }

    /// <summary>"v12.4.1" or "12.4.1" to a version with three parts; anything else (a pre-release suffix) is null.</summary>
    internal static string? ParseTag(string? tag)
    {
        var t = (tag ?? string.Empty).Trim();
        if (t.StartsWith('v') || t.StartsWith('V'))
        {
            t = t[1..];
        }

        return t.Length is > 0 and <= 32 && t.All(c => char.IsAsciiDigit(c) || c == '.') && Version.TryParse(t, out var v) ? Short(v) : null;
    }

    private async Task<(string Version, string? Url)?> AskAsync(CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, _api);
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            request.Headers.UserAgent.ParseAdd(CheckHostClient.UserAgent);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                _logger.LogDebug("GitHub answered Trailhead's update check with HTTP {Status}.", (int)response.StatusCode);
                return null;
            }

            var raw = await ReadCappedAsync(response.Content, ct).ConfigureAwait(false);
            if (raw is null)
            {
                return null;
            }

            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("tag_name", out var tag) || tag.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            if ((root.TryGetProperty("draft", out var d) && d.ValueKind == JsonValueKind.True) || (root.TryGetProperty("prerelease", out var p) && p.ValueKind == JsonValueKind.True))
            {
                return null;
            }

            if (ParseTag(tag.GetString()) is not { } version)
            {
                return null;
            }

            // Only GitHub's own release page is passed to the page as a link.
            var url = root.TryGetProperty("html_url", out var u) && u.ValueKind == JsonValueKind.String
                && Uri.TryCreate(u.GetString(), UriKind.Absolute, out var link) && link.Scheme == Uri.UriSchemeHttps && link.Host == "github.com"
                ? link.ToString()
                : null;
            return (version, url);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or OperationCanceledException or IOException or InvalidDataException)
        {
            // Offline or GitHub unreachable: quiet, and the last answer stands.
            _logger.LogDebug("Trailhead's update check couldn't reach GitHub ({Error}).", e.GetType().Name);
            return null;
        }
    }

    private static async Task<byte[]?> ReadCappedAsync(HttpContent content, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > MaxBody)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private static string Short(Version v)
        => string.Create(CultureInfo.InvariantCulture, $"{v.Major}.{Math.Max(0, v.Minor)}.{Math.Max(0, v.Build)}");

    private UpdateState? Load()
    {
        try
        {
            return _file.Load<UpdateState>();
        }
        catch (Exception e) when (e is JsonException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private void Save(UpdateState state)
    {
        try
        {
            _file.Save(state);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _logger.LogInformation("Trailhead couldn't save its update check ({Error}).", e.GetType().Name);
        }
    }

    private T Safe<T>(Func<T> read, T fallback)
    {
        try
        {
            return read();
        }
        catch (Exception)
        {
            return fallback;
        }
    }
}
