using Jellyfin.Plugin.Trailhead.Network;
using Jellyfin.Plugin.Trailhead.Router;
using Jellyfin.Plugin.Trailhead.Tests.Acme;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Jellyfin.Plugin.Trailhead.Tests.Network;

/// <summary>
/// A probe part that fails decides what setup does next (no router, no outside address), so the reason has to reach
/// the log a user sends. At Debug it was invisible, the same way a nameserver's SERVFAIL was.
/// </summary>
public class ProbeLoggingTests
{
    [Fact]
    public async Task A_failed_part_is_logged_where_the_diagnostics_can_see_it()
    {
        var log = new ListLogger();
        var probe = new NetworkProbe(new ThrowingFinder(), new ThrowingLookup(), new NoInterfaces(), new NoFiles(), _ => throw new InvalidOperationException(), log);

        await probe.RunAsync(Array.Empty<int>(), CancellationToken.None);

        var failures = log.Entries.Where(e => e.Text.Contains("check failed", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(failures);
        Assert.Contains(failures, e => e.Text.Contains("router search", StringComparison.Ordinal));
        Assert.Contains(failures, e => e.Text.Contains("public address", StringComparison.Ordinal));
        Assert.All(failures, e => Assert.True(e.Level >= LogLevel.Information, e.Level + ": " + e.Text));
    }

    private sealed class ThrowingFinder : IRouterFinder
    {
        public Task<RouterSearchResult> FindAsync(CancellationToken ct) => throw new TimeoutException();
    }

    private sealed class ThrowingLookup : IPublicAddressLookup
    {
        public Task<PublicAddresses> LookupAsync(CancellationToken ct) => throw new HttpRequestException();
    }

    private sealed class NoInterfaces : INetworkView
    {
        public IReadOnlyList<Nic> Interfaces() => Array.Empty<Nic>();
    }

    private sealed class NoFiles : IFileProbe
    {
        public bool Exists(string path) => false;

        public string? ReadText(string path) => null;
    }
}
