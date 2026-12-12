using Jellyfin.Plugin.Trailhead.Edge;
using Jellyfin.Plugin.Trailhead.Health;
using Jellyfin.Plugin.Trailhead.Router;
using Xunit;

namespace Jellyfin.Plugin.Trailhead.Tests.Health;

/// <summary>T59/T60: the health run setup starts at its end, and "another server answers" in the health run.</summary>
public sealed class HealthAfterSetupTests : IDisposable
{
    private readonly HealthRig _rig = new();

    public void Dispose() => _rig.Dispose();

    private static ForwardRecord Forward(int external = 443) => new("f1", RouterMapper.TrailheadOwner, "TCP", external, 8443, "192.168.1.10", ForwardStates.Active, 0, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);

    [Fact]
    public async Task Setups_own_answer_replaces_the_one_from_before_setup_and_the_checker_is_not_asked_again()
    {
        // Before setup: the daily check said nobody could connect.
        _rig.Outside.Answer = new OutsideResult(OutsideState.NotReachable, "timeout");
        Assert.Equal("not_reachable", _rig.Check(await _rig.Service.RunAsync(CancellationToken.None, askOutside: true), CheckIds.Outside).Code);
        var asked = _rig.Outside.Calls;
        _rig.Advance(TimeSpan.FromMinutes(29));

        var report = await _rig.Service.RunAsync(CancellationToken.None, known: new OutsideResult(OutsideState.Working, "trailhead"));

        Assert.Equal("working", _rig.Check(report, CheckIds.Outside).Code);
        Assert.Equal(asked, _rig.Outside.Calls);
        Assert.Equal(_rig.Time.GetUtcNow(), report.CheckedAt);

        // And it counts as the day's run: the next ten-minute run keeps it.
        _rig.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal("working", _rig.Check(await _rig.RunAsync(), CheckIds.Outside).Code);
        Assert.Equal(asked, _rig.Outside.Calls);
    }

    [Fact]
    public async Task Setup_that_never_checked_from_outside_clears_the_old_answer_too()
    {
        _rig.Outside.Answer = new OutsideResult(OutsideState.NotReachable, "timeout");
        await _rig.Service.RunAsync(CancellationToken.None, askOutside: true);

        var report = await _rig.Service.RunAsync(CancellationToken.None, known: new OutsideResult(OutsideState.NotChecked, "not_run"));

        Assert.Equal("not_checked", _rig.Check(report, CheckIds.Outside).Code);
    }

    [Fact]
    public async Task Another_server_answering_is_a_problem_naming_the_port()
    {
        _rig.Forwards.Add(Forward());
        _rig.Outside.Answer = new OutsideResult(OutsideState.OtherServer, "http_404");

        var check = _rig.Check(await _rig.Service.RunAsync(CancellationToken.None, askOutside: true), CheckIds.Outside);

        Assert.Equal(CheckState.Problem, check.State);
        Assert.Equal("other_server", check.Code);
        Assert.Equal("443", check.Facts!["port"]);
        Assert.Contains(_rig.Log.Entries, e => e.Text.Contains("outside check of port 443: OtherServer (http_404)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task With_the_gate_shut_a_strange_answer_is_Trailheads_own_refusal_not_another_server()
    {
        _rig.Forwards.Add(Forward());
        _rig.Gate = new GateState(false, GateReasons.NotTrusted, _rig.Time.GetUtcNow());
        _rig.Outside.Answer = new OutsideResult(OutsideState.OtherServer, "http_503");

        var check = _rig.Check(await _rig.Service.RunAsync(CancellationToken.None, askOutside: true), CheckIds.Outside);

        Assert.NotEqual("other_server", check.Code);
        Assert.NotEqual(CheckState.Problem, check.State);
    }
}
