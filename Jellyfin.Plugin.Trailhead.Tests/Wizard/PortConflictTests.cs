using Jellyfin.Plugin.Trailhead.Health;
using Jellyfin.Plugin.Trailhead.Router;
using Jellyfin.Plugin.Trailhead.Settings;
using Jellyfin.Plugin.Trailhead.Wizard;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Jellyfin.Plugin.Trailhead.Tests.Wizard;

/// <summary>
/// T59: another server on the network answers on Trailhead's outside port. The runner over the real mapper on
/// FakeIgd, the real network settings and progress files; the outside checker is scripted per port.
/// </summary>
public sealed class PortConflictTests
{
    // The real health run over the rig's files: its forwards, its progress, its checker, the runner's move.
    private static HealthService HealthOver(RunnerRig rig, Jellyfin.Plugin.Trailhead.Tests.Acme.TempFolder folder, bool canMove = true) => new(
        new HealthEnvironment
        {
            Config = () => rig.Config,
            HasCertificate = () => false,
            Edge = () => null,
            Gate = () => new Jellyfin.Plugin.Trailhead.Edge.GateState(true, Jellyfin.Plugin.Trailhead.Edge.GateReasons.Open, DateTimeOffset.UtcNow),
            StoredThumbprint = () => null,
            Drift = rig.Network.Network.CheckDrift,
            Forwards = () => rig.Router.Store.Load(),
            Leases = () => null,
            Sync = () => null,
            Outside = rig.Outside,
            MovePort = canMove ? (result, _) => rig.Runner.MovePortAsync(result) : null,
            MoveWaiting = () => rig.Runner.MoveWaiting,
            Alerts = new Jellyfin.Plugin.Trailhead.Tests.Health.RecordingSink(),
            Folder = () => folder.Path,
            HashKey = new byte[32],
        },
        rig.Log);

    // The owner's server after 0.9.1: setup ended "works at home, not proven" (the TCP check said "port open" when
    // it was the owner's nginx), Trailhead's 443 forward in place, and the last health run's outside answer from the
    // TCP check, half an hour old. After the update the next ten-minute run must fix it with nothing pressed.
    [Fact]
    public async Task A_server_set_up_with_0_9_1_moves_itself_at_the_next_health_run()
    {
        await using var rig = await RunnerRig.StartAsync();
        using var folder = new Jellyfin.Plugin.Trailhead.Tests.Acme.TempFolder();
        rig.Outside.ByPort[443] = OutsideState.PortOpen;
        await rig.RunThroughAsync();
        Assert.Equal((EndStates.WorksAtHomeOnly, HomeReasons.NotProven), (rig.Progress.Read().Outcome?.State, rig.Progress.Read().Outcome?.Reason));
        Assert.Equal(443, Assert.Single(rig.Router.Store.Load()).ExternalPort);
        var old = new HealthReport(DateTimeOffset.UtcNow.AddMinutes(-30), Overall.Ok, new[]
        {
            new HealthCheck(CheckIds.Outside, CheckState.Ok, "port_open", null, false, new Dictionary<string, string> { ["ran"] = DateTimeOffset.UtcNow.AddMinutes(-30).ToString("O", System.Globalization.CultureInfo.InvariantCulture) }),
        }, null, null, null);
        new Campground.Shared.Storage.AtomicJsonFile(folder.File("health.json")).Save(old);

        // The update: a new start over the same files, and the world as it is (nginx has 443 outside).
        rig.NewStart();
        rig.Outside.Asked.Clear();
        rig.Outside.ByPort[443] = OutsideState.OtherServer;
        rig.Outside.ByPort[8443] = OutsideState.Working;
        using var health = HealthOver(rig, folder);
        var report = await health.RunAsync(CancellationToken.None);

        Assert.Equal(new[] { 443, 8443 }, rig.Outside.Asked);
        Assert.Equal("working", report.Checks.Single(c => c.Id == CheckIds.Outside).Code);
        Assert.Equal(EndStates.Working, rig.Progress.Read().Outcome?.State);
        var f = Assert.Single(rig.Router.Store.Load(), r => r.State == ForwardStates.Active);
        Assert.Equal((8443, 8443), (f.ExternalPort, f.InternalPort));
        Assert.Equal(8443, Assert.Single(rig.Router.Igd.Mappings).External);
        Assert.Contains("external=https://" + RunnerRig.Host + ":8443", rig.Network.Config.ReadFile().PublishedServerUriBySubnet);
        var view = StatusFor(rig, null);
        Assert.Equal("https://" + RunnerRig.Host + ":8443", view.Address);
        Assert.Contains(view.Attention, a => a.Id == "port_taken");

        // And the run after that keeps the answer for the day: no third check.
        await health.RunAsync(CancellationToken.None);
        Assert.Equal(2, rig.Outside.Asked.Count);
    }

    [Fact]
    public async Task The_health_run_moves_only_Trailheads_own_forward_and_otherwise_says_so()
    {
        await using var rig = await RunnerRig.StartAsync();
        using var folder = new Jellyfin.Plugin.Trailhead.Tests.Acme.TempFolder();
        rig.Progress.Answer(a => a.FinishRouterLater = true);
        await rig.RunThroughAsync();
        rig.Outside.ByPort[443] = OutsideState.OtherServer;
        rig.Outside.ByPort[8443] = OutsideState.Working;
        using var health = HealthOver(rig, folder);

        var check = (await health.RunAsync(CancellationToken.None, askOutside: true)).Checks.Single(c => c.Id == CheckIds.Outside);

        Assert.Equal(("other_server", CheckState.Problem), (check.Code, check.State));
        Assert.Equal(new[] { 443 }, rig.Outside.Asked);
        Assert.Empty(rig.Router.Igd.Mappings);
        Assert.Equal(HomeReasons.RouterLater, rig.Progress.Read().Outcome?.Reason);
    }

    [Fact]
    public async Task Another_server_on_443_moves_Trailhead_to_its_own_port_and_the_address_carries_it()
    {
        await using var rig = await RunnerRig.StartAsync();
        rig.Outside.ByPort[443] = OutsideState.OtherServer;
        rig.Outside.ByPort[8443] = OutsideState.Working;

        var snap = await rig.RunThroughAsync();

        Assert.Equal(EndStates.Working, snap.Outcome?.State);
        Assert.Equal(new[] { 443, 8443 }, rig.Outside.Asked);
        var m = Assert.Single(rig.Router.Igd.Mappings);
        Assert.Equal((8443, 8443), (m.External, m.Internal));
        var f = Assert.Single(rig.Router.Store.Load());
        Assert.Equal((8443, ForwardStates.Active), (f.ExternalPort, f.State));
        Assert.Contains("external=https://" + RunnerRig.Host + ":8443", rig.Network.Config.ReadFile().PublishedServerUriBySubnet);
        Assert.Equal("443", rig.Progress.ReadNotes()[NoteKeys.PortTaken]);
        Assert.Equal(8443, rig.Runner.OutsidePort);
    }

    [Fact]
    public async Task When_another_server_answers_on_its_own_port_too_both_of_its_forwards_go_and_setup_says_why()
    {
        await using var rig = await RunnerRig.StartAsync();
        rig.Outside.ByPort[443] = OutsideState.OtherServer;
        rig.Outside.ByPort[8443] = OutsideState.OtherServer;

        var snap = await rig.RunThroughAsync();

        Assert.Equal(EndStates.WorksAtHomeOnly, snap.Outcome?.State);
        Assert.Equal(HomeReasons.PortTaken, snap.Outcome?.Reason);
        Assert.Equal(1, rig.Outside.Asked.Count(p => p == 8443));
        Assert.Empty(rig.Router.Igd.Mappings);
        Assert.DoesNotContain(rig.Router.Store.Load(), r => r.State == ForwardStates.Active);
        Assert.False(rig.Progress.ReadNotes().ContainsKey(NoteKeys.PortTaken));
        Assert.False(rig.Runner.MoveWaiting);
    }

    // The owner's router: 8443 timed out 26 s after the map, both forwards went, and 8443 answered from outside soon after.
    [Fact]
    public async Task A_new_forward_gets_more_than_one_outside_check_before_it_counts_as_not_working()
    {
        await using var rig = await RunnerRig.StartAsync();
        rig.Outside.ByPort[443] = OutsideState.OtherServer;
        rig.Outside.ByPort[8443] = OutsideState.NotReachable;
        rig.Outside.During = () =>
        {
            if (rig.Outside.Asked.Count(p => p == 8443) == 1)
            {
                rig.Outside.ByPort[8443] = OutsideState.Working;
            }
        };

        var snap = await rig.RunThroughAsync();

        Assert.Equal(2, rig.Outside.Asked.Count(p => p == 8443));
        Assert.Equal(EndStates.Working, snap.Outcome?.State);
        Assert.Equal(8443, Assert.Single(rig.Router.Store.Load(), r => r.State == ForwardStates.Active).ExternalPort);
    }

    // 0.9.4 on the owner's router: three checks over 70 s all timed out, the forward went, and 8443 answered from six
    // countries a few minutes later. Owner's choice: keep the forward and check again.
    [Fact]
    public async Task A_new_forward_that_does_not_answer_yet_stays_and_setup_says_it_waits_for_the_router()
    {
        await using var rig = await RunnerRig.StartAsync();
        rig.Outside.ByPort[443] = OutsideState.OtherServer;
        rig.Outside.ByPort[8443] = OutsideState.NotReachable;

        var snap = await rig.RunThroughAsync();

        Assert.Equal(3, rig.Outside.Asked.Count(p => p == 8443));
        Assert.Equal((EndStates.WorksAtHomeOnly, HomeReasons.RouterWaiting), (snap.Outcome?.State, snap.Outcome?.Reason));
        Assert.Equal(8443, Assert.Single(rig.Router.Igd.Mappings).External);
        Assert.Equal(8443, Assert.Single(rig.Router.Store.Load(), r => r.State == ForwardStates.Active).ExternalPort);
        Assert.True(rig.Runner.MoveWaiting);
        // Not proven, so the published address doesn't carry the port yet.
        Assert.DoesNotContain(rig.Network.Config.ReadFile().PublishedServerUriBySubnet, u => u.Contains(":8443", StringComparison.Ordinal));
    }

    [Fact]
    public async Task While_it_waits_each_health_run_asks_outside_and_the_first_answer_from_Trailhead_finishes_the_move()
    {
        await using var rig = await RunnerRig.StartAsync();
        using var folder = new Jellyfin.Plugin.Trailhead.Tests.Acme.TempFolder();
        rig.Outside.ByPort[443] = OutsideState.OtherServer;
        rig.Outside.ByPort[8443] = OutsideState.NotReachable;
        await rig.RunThroughAsync();
        using var health = HealthOver(rig, folder);
        rig.Outside.Asked.Clear();

        // Ten minutes on: still nothing. The run asks anyway (not once a day) and keeps waiting.
        var first = await health.RunAsync(CancellationToken.None);
        Assert.Equal(new[] { 8443 }, rig.Outside.Asked);
        Assert.Equal("router_waiting", first.Checks.Single(c => c.Id == CheckIds.Outside).Code);
        Assert.True(rig.Runner.MoveWaiting);
        Assert.Equal(8443, Assert.Single(rig.Router.Igd.Mappings).External);

        // The router has opened it.
        rig.Outside.ByPort[8443] = OutsideState.Working;
        var second = await health.RunAsync(CancellationToken.None);

        Assert.Equal(new[] { 8443, 8443 }, rig.Outside.Asked);
        Assert.Equal("working", second.Checks.Single(c => c.Id == CheckIds.Outside).Code);
        Assert.False(rig.Runner.MoveWaiting);
        Assert.Equal(EndStates.Working, rig.Progress.Read().Outcome?.State);
        Assert.Equal("443", rig.Progress.ReadNotes()[NoteKeys.PortTaken]);
        Assert.Contains("external=https://" + RunnerRig.Host + ":8443", rig.Network.Config.ReadFile().PublishedServerUriBySubnet);

        // Moved: back to once a day.
        await health.RunAsync(CancellationToken.None);
        Assert.Equal(2, rig.Outside.Asked.Count);
    }

    [Fact]
    public async Task After_half_an_hour_without_an_answer_the_forward_goes_and_the_page_offers_the_button_again()
    {
        await using var rig = await RunnerRig.StartAsync();
        using var folder = new Jellyfin.Plugin.Trailhead.Tests.Acme.TempFolder();
        rig.Outside.ByPort[443] = OutsideState.OtherServer;
        rig.Outside.ByPort[8443] = OutsideState.NotReachable;
        await rig.RunThroughAsync();
        Assert.True(rig.Runner.MoveWaiting);
        rig.Progress.ChangeNotes(n => n[NoteKeys.PortWaitingSince] = DateTimeOffset.UtcNow.AddMinutes(-31).ToString("O", System.Globalization.CultureInfo.InvariantCulture));
        using var health = HealthOver(rig, folder);

        await health.RunAsync(CancellationToken.None);

        Assert.False(rig.Runner.MoveWaiting);
        Assert.Empty(rig.Router.Igd.Mappings);
        Assert.DoesNotContain(rig.Router.Store.Load(), r => r.State == ForwardStates.Active);
        Assert.Equal((EndStates.WorksAtHomeOnly, HomeReasons.PortTaken), (rig.Progress.Read().Outcome?.State, rig.Progress.Read().Outcome?.Reason));
    }

    [Fact]
    public async Task Another_server_answering_on_its_own_port_while_it_waits_ends_the_wait_at_once()
    {
        await using var rig = await RunnerRig.StartAsync();
        rig.Outside.ByPort[443] = OutsideState.OtherServer;
        rig.Outside.ByPort[8443] = OutsideState.NotReachable;
        await rig.RunThroughAsync();
        Assert.True(rig.Runner.MoveWaiting);

        rig.Outside.ByPort[8443] = OutsideState.OtherServer;
        Assert.Equal(MovePortOutcomes.Failed, await rig.Runner.MovePortAsync());

        Assert.False(rig.Runner.MoveWaiting);
        Assert.Empty(rig.Router.Igd.Mappings);
    }

    // The owner's 0.9.2 and 0.9.3 presses: the move had released both forwards, so each press found "no forward of
    // its own it could move" and the page could only say it failed.
    [Fact]
    public async Task After_a_move_released_both_forwards_the_press_asks_for_a_new_one_but_the_health_run_does_not()
    {
        await using var rig = await RunnerRig.StartAsync();
        rig.Outside.ByPort[443] = OutsideState.OtherServer;
        rig.Outside.ByPort[8443] = OutsideState.OtherServer;
        await rig.RunThroughAsync();
        Assert.Empty(rig.Router.Igd.Mappings);

        rig.Outside.ByPort[8443] = OutsideState.Working;
        Assert.Equal(MovePortOutcomes.Failed, await rig.Runner.MovePortAsync(new OutsideResult(OutsideState.OtherServer, "http_404")));
        Assert.Empty(rig.Router.Igd.Mappings);

        Assert.Equal(MovePortOutcomes.Moved, await rig.Runner.MovePortAsync());
        Assert.Equal(8443, Assert.Single(rig.Router.Igd.Mappings).External);
        Assert.Contains("external=https://" + RunnerRig.Host + ":8443", rig.Network.Config.ReadFile().PublishedServerUriBySubnet);
        Assert.Equal(EndStates.Working, rig.Progress.Read().Outcome?.State);
    }

    [Fact]
    public async Task The_move_never_touches_a_forward_Trailhead_did_not_make()
    {
        await using var rig = await RunnerRig.StartAsync();
        rig.Router.Igd.Seed(80, 80, "192.168.1.77", "the other server");
        rig.Outside.ByPort[443] = OutsideState.OtherServer;
        rig.Outside.ByPort[8443] = OutsideState.Working;

        await rig.RunThroughAsync();

        Assert.Contains(rig.Router.Igd.Mappings, m => m.External == 80 && m.Client == "192.168.1.77");
        Assert.DoesNotContain(rig.Router.Igd.Calls, c => c.Action == "DeletePortMapping" && c.Args.GetValueOrDefault("NewExternalPort") == "80");
    }

    [Fact]
    public async Task A_port_that_is_only_open_is_never_moved_off()
    {
        await using var rig = await RunnerRig.StartAsync();
        rig.Outside.ByPort[443] = OutsideState.PortOpen;

        var snap = await rig.RunThroughAsync();

        Assert.Equal(HomeReasons.NotProven, snap.Outcome?.Reason);
        Assert.Equal(443, Assert.Single(rig.Router.Igd.Mappings).External);
        Assert.Equal(new[] { 443 }, rig.Outside.Asked);
    }

    [Fact]
    public async Task Each_outside_answer_is_logged_with_its_port_and_what_answered()
    {
        await using var rig = await RunnerRig.StartAsync();
        rig.Outside.ByPort[443] = OutsideState.OtherServer;
        rig.Outside.ByPort[8443] = OutsideState.Working;

        await rig.RunThroughAsync();

        Assert.Contains(rig.Log.Entries, e => e.Level == LogLevel.Information && e.Text.Contains("outside check of port 443: OtherServer", StringComparison.Ordinal));
        Assert.Contains(rig.Log.Entries, e => e.Level == LogLevel.Information && e.Text.Contains("outside check of port 8443: Working", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Health_runs_once_when_setup_ends_with_setups_own_outside_answer()
    {
        await using var rig = await RunnerRig.StartAsync();
        rig.Outside.ByPort[443] = OutsideState.Working;

        await rig.RunThroughAsync();

        Assert.Equal(OutsideState.Working, Assert.Single(rig.Ended).State);
    }

    [Fact]
    public async Task Health_runs_at_the_end_even_when_the_outside_check_never_ran_and_never_on_a_restart()
    {
        await using var rig = await RunnerRig.StartAsync();
        rig.Progress.Answer(a => a.FinishRouterLater = true);

        // The first run stops at the restart: no health run there, the page shows the run's progress.
        var first = await rig.RunAsync();
        Assert.Equal(RunnerStates.Restarting, first.State);
        Assert.Empty(rig.Ended);

        rig.NewStart();
        await rig.RunThroughAsync();

        Assert.Equal(OutsideState.NotChecked, Assert.Single(rig.Ended).State);
    }

    [Fact]
    public async Task Use_its_own_port_from_the_page_moves_only_when_another_server_still_answers()
    {
        await using var rig = await RunnerRig.StartAsync();
        rig.Outside.ByPort[443] = OutsideState.Working;
        await rig.RunThroughAsync();
        rig.Ended.Clear();

        // Later the admin's own forward of 443 to another machine wins.
        rig.Outside.ByPort[443] = OutsideState.OtherServer;
        rig.Outside.ByPort[8443] = OutsideState.Working;
        var outcome = await rig.Runner.MovePortAsync();

        Assert.Equal(MovePortOutcomes.Moved, outcome);
        Assert.Equal(8443, Assert.Single(rig.Router.Store.Load(), r => r.State == ForwardStates.Active).ExternalPort);
        Assert.Contains("external=https://" + RunnerRig.Host + ":8443", rig.Network.Config.ReadFile().PublishedServerUriBySubnet);
        Assert.Equal(EndStates.Working, rig.Progress.Read().Outcome?.State);
        Assert.Equal(OutsideState.Working, Assert.Single(rig.Ended).State);

        // Pressed again, Trailhead answers on 8443 now: nothing moves.
        Assert.Equal(MovePortOutcomes.NotTaken, await rig.Runner.MovePortAsync());
        Assert.Equal(8443, Assert.Single(rig.Router.Igd.Mappings).External);
    }

    private static StatusView StatusFor(RunnerRig rig, string? lan) => StatusView.From(
        new StatusInputs
        {
            Config = () => rig.Config,
            Health = () => null,
            Stale = _ => false,
            StoredExpiry = () => null,
            EdgePort = () => 8443,
            LanAddress = () => lan is null ? null : System.Net.IPAddress.Parse(lan),
            Drift = rig.Network.Network.CheckDrift,
            JournalDamaged = () => false,
        },
        rig.Runner,
        Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);

    [Fact]
    public async Task The_status_page_names_the_server_the_forward_goes_to_not_another_adapters_address()
    {
        await using var rig = await RunnerRig.StartAsync();
        rig.Outside.ByPort[443] = OutsideState.Working;
        await rig.RunThroughAsync();

        // A VPN adapter's address is what the old pick found; the forward went to the LAN address.
        var view = StatusFor(rig, "10.5.0.2");

        Assert.Equal(Router.RouterRig.Lan, Assert.Single(rig.Router.Store.Load()).InternalClient);
        Assert.Equal(Router.RouterRig.Lan, view.Router?.ServerAddress);
    }

    [Fact]
    public async Task Without_a_forward_the_status_page_uses_the_mappers_pick()
    {
        await using var rig = await RunnerRig.StartAsync();
        rig.Progress.Answer(a => a.FinishRouterLater = true);
        await rig.RunThroughAsync();

        Assert.Equal("192.168.1.60", StatusFor(rig, "192.168.1.60").Router?.ServerAddress);
    }

    [Fact]
    public async Task After_the_move_the_status_page_has_the_port_in_the_address_and_says_which_port_was_taken()
    {
        await using var rig = await RunnerRig.StartAsync();
        rig.Outside.ByPort[443] = OutsideState.OtherServer;
        rig.Outside.ByPort[8443] = OutsideState.Working;
        await rig.RunThroughAsync();

        var view = StatusFor(rig, null);

        Assert.Equal("https://" + RunnerRig.Host + ":8443", view.Address);
        var said = Assert.Single(view.Attention, a => a.Id == "port_taken");
        Assert.Equal(("443", "8443"), (said.Values!["taken"], said.Values["port"]));
        Assert.DoesNotContain(view.Attention, a => a.Id == "unusual_port");
        Assert.Equal(8443, view.Router?.ExternalPort);
        Assert.NotNull(view.EndAt);
    }

    [Fact]
    public async Task Use_its_own_port_does_nothing_when_the_check_cannot_say()
    {
        await using var rig = await RunnerRig.StartAsync();
        rig.Outside.ByPort[443] = OutsideState.Working;
        await rig.RunThroughAsync();
        rig.Outside.ByPort[443] = OutsideState.NotChecked;

        Assert.Equal(MovePortOutcomes.CouldNotCheck, await rig.Runner.MovePortAsync());
        Assert.Equal(443, Assert.Single(rig.Router.Igd.Mappings).External);
    }
}
