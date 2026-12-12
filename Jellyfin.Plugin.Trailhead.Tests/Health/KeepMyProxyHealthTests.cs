using Jellyfin.Plugin.Trailhead.Health;
using Xunit;

namespace Jellyfin.Plugin.Trailhead.Tests.Health;

/// <summary>
/// With "Keep my proxy" Trailhead's listener stays off on purpose while setup still gets a certificate. Health must
/// not call that a problem, try to repair it, or raise an activity-log alert that never clears.
/// </summary>
public sealed class KeepMyProxyHealthTests : IDisposable
{
    private readonly HealthRig _rig = new();

    public void Dispose() => _rig.Dispose();

    [Fact]
    public async Task Keep_my_proxy_reports_the_listener_off_and_never_alerts()
    {
        _rig.Config.KeepMyProxy = true;
        _rig.HasCertificate = true;
        _rig.EdgeAt = null;
        _rig.Gate = null;
        _rig.Stored = "AB";

        await _rig.RunAsync();
        _rig.Advance(TimeSpan.FromMinutes(20));
        _rig.Restart();
        var report = await _rig.RunAsync();

        Assert.Equal(
            ("proxy_kept", CheckState.Off, "proxy_kept", CheckState.Off),
            (_rig.Check(report, CheckIds.Certificate).Code, _rig.Check(report, CheckIds.Certificate).State, _rig.Check(report, CheckIds.Listener).Code, _rig.Check(report, CheckIds.Listener).State));
        Assert.NotEqual("problem", report.Overall);
        Assert.Empty(_rig.Sink.All);
    }
}
