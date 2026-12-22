using Campground.Shared.Registry;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Trailhead;

/// <summary>
/// Joins Trailhead to Campground when the host starts: registers with the host's lifetime, so everything Trailhead
/// puts in the shared registry is withdrawn on Jellyfin 12's in-process restart, then announces itself.
/// </summary>
/// <remarks>
/// Trailhead injects no scripts, so no startup filter calls <see cref="CampgroundLifetime.Register"/> for it
/// (Edge's row in the Campground registry). The announcement comes after Register, not from the plugin constructor: a record
/// written before Register goes unstamped and outlives the host that wrote it.
/// </remarks>
internal sealed class CampgroundPresence : IHostedService
{
    private readonly IHostApplicationLifetime _lifetime;
    private readonly ILogger<CampgroundPresence> _logger;

    public CampgroundPresence(IHostApplicationLifetime lifetime, ILogger<CampgroundPresence> logger)
    {
        _lifetime = lifetime;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        // One line a log reader can't miss: a staging build serves certificates no browser trusts.
        var ca = Acme.LetsEncrypt.ForThisBuild;
        // Two fixed sentences, not "{Ca}{Note}": Jellyfin's log quotes every string value, so an empty note printed
        // as "production""" (seen in a diagnostics zip from 0.9.6).
        var version = typeof(CampgroundPresence).Assembly.GetName().Version?.ToString(3);
        if (ca.IsProduction)
        {
            _logger.LogInformation("Trailhead {Version} gets its certificates from Let's Encrypt.", version);
        }
        else
        {
            _logger.LogInformation("Trailhead {Version} gets test certificates from Let's Encrypt's staging service. Browsers won't trust them.", version);
        }

        try
        {
            CampgroundLifetime.Register(PluginIds.Trailhead, _lifetime);
            PluginRegistry.Announce(
                PluginIds.Trailhead,
                "Trailhead",
                typeof(CampgroundPresence).Assembly.GetName().Version?.ToString() ?? "0.0.0.0",
                Array.Empty<string>(),
                () => new PluginStatus(Enabled: true, EmergencyDisabled: false));
        }
        catch (Exception ex)
        {
            // Fail open: without the registry, other plugins see Trailhead as missing and use their own paths.
            _logger.LogWarning(ex, "Trailhead couldn't join Campground; other plugins will treat it as not installed");
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
