using System.Net;
using Jellyfin.Plugin.Trailhead.Edge;
using Jellyfin.Plugin.Trailhead.Health;
using Jellyfin.Plugin.Trailhead.Network;
using Jellyfin.Plugin.Trailhead.Router;
using Jellyfin.Plugin.Trailhead.Settings;
using Jellyfin.Plugin.Trailhead.Wizard;
using MediaBrowser.Common.Net;
using Xunit;

namespace Jellyfin.Plugin.Trailhead.Tests.Wizard;

/// <summary>The setup runner, end to end over the real settings, journal, progress and router (FakeIgd) code.</summary>
public sealed class SetupRunnerTests
{
    private static async Task<RunnerRig> ProvenRig()
    {
        var rig = await RunnerRig.StartAsync();
        rig.Outside.ByPort[443] = OutsideState.Working;
        return rig;
    }

    [Fact]
    public async Task An_uninterrupted_run_restarts_once_continues_after_it_and_ends_working_only_with_proof()
    {
        await using var rig = await ProvenRig();

        var first = await rig.RunAsync();
        Assert.Equal(RunnerStates.Restarting, first.State);
        Assert.NotNull(first.Live);
        Assert.Equal(1, rig.Restart.Count);
        Assert.Empty(rig.Router.Igd.Mappings);

        rig.NewStart();
        var end = await rig.RunAsync();

        Assert.Equal(EndStates.Working, end.Outcome?.State);
        Assert.Equal(1, rig.Restart.Count);
        Assert.Equal(1, rig.CertificateOrders);
        var m = Assert.Single(rig.Router.Igd.Mappings);
        Assert.Equal((443, 8443), (m.External, m.Internal));
        var xml = rig.Network.Config.ReadFile();
        Assert.Contains("127.0.0.1", xml.KnownProxies);
        Assert.Contains("external=https://" + RunnerRig.Host, xml.PublishedServerUriBySubnet);
        Assert.True(xml.EnableRemoteAccess);
    }

    public static TheoryData<string> Steps() => new()
    {
        nameof(SetupStep.Check),
        nameof(SetupStep.AdminWarning),
        nameof(SetupStep.Certificate),
        nameof(SetupStep.JellyfinSettings),
        nameof(SetupStep.Gate),
        nameof(SetupStep.Router),
    };

    [Theory]
    [MemberData(nameof(Steps))]
    public async Task Interrupted_after_any_step_and_started_again_ends_exactly_as_an_uninterrupted_run(string stepName)
    {
        await using var clean = await ProvenRig();
        await clean.RunThroughAsync();
        var expected = clean.Footprint();

        await using var rig = await ProvenRig();
        var step = Enum.Parse<SetupStep>(stepName);
        var interrupted = false;
        rig.AfterStep = s =>
        {
            if (s == step && !interrupted)
            {
                interrupted = true;
                throw new InvalidOperationException("Jellyfin went away");
            }
        };

        var snap = await rig.RunThroughAsync();
        Assert.True(interrupted, "the interruption never happened at " + step);
        Assert.Equal(EndStates.Stopped, snap.Outcome?.State);

        // As if Jellyfin had crashed there and the admin pressed Continue on a new start.
        rig.NewStart();
        await rig.RunThroughAsync();

        Assert.Contains("journal:JellyfinSetting", expected);
        Assert.Equal(expected, rig.Footprint());
        Assert.Equal(1, rig.CertificateOrders);
        Assert.Equal(1, rig.Restart.Count);
        Assert.Equal(1, rig.Router.Igd.Adds);
    }

    [Fact]
    public async Task Behind_CGNAT_setup_stops_and_claims_nothing_more()
    {
        await using var rig = await ProvenRig();
        rig.Nat = NatKind.Cgnat;
        var before = File.ReadAllText(rig.Network.Config.NetworkFile);

        var snap = await rig.RunThroughAsync();

        Assert.Equal(EndStates.Stopped, snap.Outcome?.State);
        Assert.Equal(StopReasons.Cgnat, snap.Outcome?.Reason);
        Assert.Equal(0, rig.CertificateOrders);
        Assert.Equal(0, rig.Restart.Count);
        Assert.Empty(rig.Network.Journal.Entries());
        Assert.Empty(rig.Router.Igd.Calls);
        Assert.Equal(before, File.ReadAllText(rig.Network.Config.NetworkFile));
    }

    [Fact]
    public async Task When_the_listener_cannot_start_setup_stops_with_its_reason_before_any_setting_or_restart()
    {
        await using var rig = await ProvenRig();
        rig.EdgeFails = true;
        var before = File.ReadAllText(rig.Network.Config.NetworkFile);

        var snap = await rig.RunThroughAsync();

        Assert.Equal(EndStates.Stopped, snap.Outcome?.State);
        Assert.Equal(StopReasons.NoEdgePort + ":no_free_port", snap.Outcome?.Reason);
        Assert.Equal(0, rig.Restart.Count);
        Assert.Equal(before, File.ReadAllText(rig.Network.Config.NetworkFile));
    }

    [Fact]
    public async Task A_VPN_on_the_server_is_not_CGNAT_setup_goes_on_and_the_name_gets_the_routers_address()
    {
        // The owner's test server: the router (FakeIgd, through the real probe) has a public WAN, and the address
        // services see the VPN's exit. Setup stopped here with the CGNAT message.
        await using var rig = await ProvenRig();
        rig.UseRealRouter = true;
        rig.Router.Igd.WanAddress = "203.0.113.7";
        rig.Lookup.V4 = IPAddress.Parse("198.51.100.99");
        var heldAtCheck = new List<string>();
        rig.Outside.During = () => heldAtCheck.Add(rig.HeldV4);

        var snap = await rig.RunThroughAsync();

        Assert.Equal(EndStates.Working, snap.Outcome?.State);
        Assert.Equal("Mismatch", rig.Progress.Read().Check?.Nat);
        Assert.Equal(new[] { "203.0.113.7" }, heldAtCheck);
        Assert.DoesNotContain(rig.Dynu.Updates, u => u.Contains("198.51.100.99", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Setup_points_the_name_at_this_server_itself_before_the_outside_check()
    {
        // Setup used to leave this to the ten-minute task, whose first run is an hour after Jellyfin starts, so the
        // outside check asked about a name with no address.
        await using var rig = await ProvenRig();
        var heldAtCheck = new List<string>();
        rig.Outside.During = () => heldAtCheck.Add(rig.HeldV4);

        var snap = await rig.RunThroughAsync();

        Assert.Equal(EndStates.Working, snap.Outcome?.State);
        Assert.Equal(new[] { "203.0.113.7" }, heldAtCheck);
    }

    [Fact]
    public async Task When_the_name_cannot_get_an_address_setup_stops_before_the_certificate_and_never_asks_outside()
    {
        await using var rig = await ProvenRig();
        rig.RouterWan = null;
        rig.Lookup.V4 = null;

        var snap = await rig.RunThroughAsync();

        Assert.Equal(EndStates.Stopped, snap.Outcome?.State);
        Assert.Equal(StopReasons.AddressFailed, snap.Outcome?.Reason);
        Assert.Equal(0, rig.CertificateOrders);
        Assert.Equal(0, rig.Restart.Count);
        Assert.Empty(rig.Outside.Asked);
        Assert.Empty(rig.Router.Igd.Calls);
    }

    [Fact]
    public void A_setup_record_saved_with_the_old_Cgnat_word_still_loads_as_CGNAT()
    {
        var facts = System.Text.Json.JsonSerializer.Deserialize<CheckFacts>("{\"Nat\":\"Cgnat\",\"Router\":\"Found\"}")!;

        Assert.True(facts.IsCgnat);
        Assert.False(facts.OutsideViewDiffers);
        Assert.Equal("cgnat", SetupCheck.Decision(facts));
    }

    [Fact]
    public async Task Double_NAT_is_not_CGNAT_and_setup_goes_on()
    {
        await using var rig = await ProvenRig();
        rig.Nat = NatKind.DoubleNat;

        var snap = await rig.RunThroughAsync();

        Assert.Equal(EndStates.Working, snap.Outcome?.State);
    }

    [Fact]
    public async Task A_stopped_run_shows_no_certificate_progress()
    {
        // ts1 showed "getting a certificate" under a stop: the progress outlived the step.
        await using var rig = await ProvenRig();
        rig.CertificateOrderFails = true;

        var snap = await rig.RunThroughAsync();

        Assert.Equal(StopReasons.CertificateFailed, snap.Outcome?.Reason);
        Assert.Null(snap.Certificate);
    }

    [Theory]
    [InlineData(nameof(Jellyfin.Plugin.Trailhead.Dns.DnsWaitCause.Unreachable), "certificate_failed:dns_unreachable")]
    [InlineData(nameof(Jellyfin.Plugin.Trailhead.Dns.DnsWaitCause.Missing), "certificate_failed:dns_missing")]
    [InlineData(nameof(Jellyfin.Plugin.Trailhead.Dns.DnsWaitCause.NoServers), "certificate_failed")]
    public async Task A_DNS_wait_that_gave_up_says_whether_the_servers_did_not_answer_or_did_not_have_it(string cause, string reason)
    {
        await using var rig = await ProvenRig();
        rig.CertificateOrderFails = true;
        rig.CertificateDnsCause = Enum.Parse<Jellyfin.Plugin.Trailhead.Dns.DnsWaitCause>(cause);

        var snap = await rig.RunThroughAsync();

        Assert.Equal(reason, snap.Outcome?.Reason);
    }

    [Theory]
    [InlineData(nameof(OutsideState.NotChecked), HomeReasons.NotProven)]
    [InlineData(nameof(OutsideState.CouldNotCheck), HomeReasons.NotProven)]
    [InlineData(nameof(OutsideState.PortOpen), HomeReasons.NotProven)]
    public async Task Without_proof_from_outside_it_is_never_working(string answerName, string reason)
    {
        await using var rig = await RunnerRig.StartAsync();
        rig.Outside.ByPort[443] = Enum.Parse<OutsideState>(answerName);

        var snap = await rig.RunThroughAsync();

        Assert.Equal(EndStates.WorksAtHomeOnly, snap.Outcome?.State);
        Assert.Equal(reason, snap.Outcome?.Reason);
        Assert.DoesNotContain(SetupStep.OutsideCheck, rig.Progress.Read().Done);
    }

    [Fact]
    public async Task A_phone_test_passed_from_outside_is_proof()
    {
        await using var rig = await RunnerRig.StartAsync();
        rig.Phone = new PhoneTestState(PhoneTestStatus.Passed, null, DateTimeOffset.UtcNow, "IPv4");

        var snap = await rig.RunThroughAsync();

        Assert.Equal(EndStates.Working, snap.Outcome?.State);
    }

    [Fact]
    public async Task A_phone_test_from_home_is_not_proof()
    {
        await using var rig = await RunnerRig.StartAsync();
        rig.Phone = new PhoneTestState(PhoneTestStatus.FromHome, null, DateTimeOffset.UtcNow, "IPv4");

        var snap = await rig.RunThroughAsync();

        Assert.Equal(EndStates.WorksAtHomeOnly, snap.Outcome?.State);
    }

    [Fact]
    public async Task Finish_the_router_later_ends_works_at_home_and_touches_no_router()
    {
        await using var rig = await ProvenRig();
        rig.Progress.Answer(a => a.FinishRouterLater = true);

        var snap = await rig.RunThroughAsync();

        Assert.Equal(EndStates.WorksAtHomeOnly, snap.Outcome?.State);
        Assert.Equal(HomeReasons.RouterLater, snap.Outcome?.Reason);
        Assert.Empty(rig.Router.Igd.Calls);
        Assert.Equal(0, rig.FirewallOpens);

        // Changing the answer and continuing does the router step then.
        rig.Progress.Answer(a => a.FinishRouterLater = false);
        var later = await rig.RunAsync();
        Assert.Equal(EndStates.Working, later.Outcome?.State);
        Assert.Single(rig.Router.Igd.Mappings);
    }

    [Fact]
    public async Task The_router_is_asked_only_after_the_gate_passed()
    {
        await using var rig = await ProvenRig();
        rig.Restart.Refuse = true;

        var snap = await rig.RunThroughAsync();

        // No restart, so Known proxies isn't in effect, so the gate stays shut and no forward is made.
        Assert.Equal(StopReasons.RestartFailed, snap.Outcome?.Reason);
        Assert.Empty(rig.Router.Igd.Calls);
    }

    [Fact]
    public async Task A_gate_that_never_opens_stops_setup_before_the_router()
    {
        await using var rig = await ProvenRig();
        await rig.RunAsync();

        // The self-test keeps failing after the restart (an admin bound Jellyfin elsewhere, say).
        rig.GateShut = true;
        rig.NewStart();
        var snap = await rig.RunAsync();

        Assert.Equal(EndStates.Stopped, snap.Outcome?.State);
        Assert.StartsWith(StopReasons.GateClosed, snap.Outcome?.Reason);
        Assert.Empty(rig.Router.Igd.Calls);
    }

    [Fact]
    public async Task ISP_blocking_443_tries_10443_once_and_keeps_it_only_if_it_works()
    {
        await using var rig = await RunnerRig.StartAsync();
        rig.Outside.ByPort[443] = OutsideState.NotReachable;
        rig.Outside.ByPort[SetupRunner.IspPort] = OutsideState.Working;

        var snap = await rig.RunThroughAsync();

        Assert.Equal(EndStates.Working, snap.Outcome?.State);
        var m = Assert.Single(rig.Router.Igd.Mappings);
        Assert.Equal((SetupRunner.IspPort, 8443), (m.External, m.Internal));
        Assert.Equal(SetupRunner.IspPort, Assert.Single(rig.Router.Store.Load()).ExternalPort);
        Assert.Contains("external=https://" + RunnerRig.Host + ":10443", rig.Network.Config.ReadFile().PublishedServerUriBySubnet);
        Assert.Equal(new[] { 443, SetupRunner.IspPort }, rig.Outside.Asked);
    }

    [Fact]
    public async Task ISP_retry_that_also_fails_removes_its_mapping_and_never_tries_another()
    {
        await using var rig = await RunnerRig.StartAsync();
        rig.Outside.ByPort[443] = OutsideState.NotReachable;
        rig.Outside.ByPort[SetupRunner.IspPort] = OutsideState.NotReachable;

        var snap = await rig.RunThroughAsync();
        var again = await rig.RunAsync();

        Assert.Equal(EndStates.WorksAtHomeOnly, snap.Outcome?.State);
        Assert.Equal(HomeReasons.NotReachable, again.Outcome?.Reason);
        var m = Assert.Single(rig.Router.Igd.Mappings);
        Assert.Equal(443, m.External);
        Assert.Equal(1, rig.Outside.Asked.Count(p => p == SetupRunner.IspPort));
    }

    [Fact]
    public async Task Phone_failed_tries_10443_once_and_a_phone_pass_on_10443_switches_the_address_to_it()
    {
        await using var rig = await RunnerRig.StartAsync();
        var first = await rig.RunThroughAsync();
        Assert.Equal(HomeReasons.NotProven, first.Outcome?.Reason);

        var retry = await rig.Runner.PhoneFailedAsync();

        Assert.Equal(new PhoneRetry(PhoneRetryOutcomes.Trying, SetupRunner.IspPort), retry);
        Assert.Equal(new[] { 443, SetupRunner.IspPort }, rig.Router.Igd.Mappings.Select(m => m.External).OrderBy(p => p).ToArray());
        Assert.Equal(SetupRunner.IspPort, rig.Runner.TrialPort);

        // The phone comes in on 10443 this time.
        rig.Phone = new PhoneTestState(PhoneTestStatus.Passed, null, DateTimeOffset.UtcNow, "IPv4", SetupRunner.IspPort);
        var done = await rig.RunAsync();

        Assert.Equal(EndStates.Working, done.Outcome?.State);
        var m = Assert.Single(rig.Router.Igd.Mappings);
        Assert.Equal((SetupRunner.IspPort, 8443), (m.External, m.Internal));
        Assert.Contains("external=https://" + RunnerRig.Host + ":10443", rig.Network.Config.ReadFile().PublishedServerUriBySubnet);
        Assert.Null(rig.Runner.TrialPort);
    }

    [Fact]
    public async Task Phone_failed_twice_releases_the_10443_try_and_never_tries_again()
    {
        await using var rig = await RunnerRig.StartAsync();
        await rig.RunThroughAsync();

        var trying = await rig.Runner.PhoneFailedAsync();
        var released = await rig.Runner.PhoneFailedAsync();
        var third = await rig.Runner.PhoneFailedAsync();

        Assert.Equal(PhoneRetryOutcomes.Trying, trying.Outcome);
        Assert.Equal(PhoneRetryOutcomes.Released, released.Outcome);
        Assert.Equal(PhoneRetryOutcomes.AlreadyTried, third.Outcome);
        Assert.Equal(443, Assert.Single(rig.Router.Igd.Mappings).External);
        Assert.Equal(1, rig.Router.Igd.Calls.Count(c => c.Action == "AddPortMapping" && c.Args["NewExternalPort"] == "10443"));
        var outcome = rig.Progress.Read().Outcome;
        Assert.Equal((EndStates.WorksAtHomeOnly, HomeReasons.NotReachable), (outcome?.State, outcome?.Reason));
    }

    [Fact]
    public async Task A_phone_pass_on_443_during_the_try_keeps_443_and_releases_10443()
    {
        await using var rig = await RunnerRig.StartAsync();
        await rig.RunThroughAsync();
        await rig.Runner.PhoneFailedAsync();

        rig.Phone = new PhoneTestState(PhoneTestStatus.Passed, null, DateTimeOffset.UtcNow, "IPv4", 443);
        var done = await rig.RunAsync();

        Assert.Equal(EndStates.Working, done.Outcome?.State);
        Assert.Equal(443, Assert.Single(rig.Router.Igd.Mappings).External);
        Assert.DoesNotContain(rig.Network.Config.ReadFile().PublishedServerUriBySubnet, u => u.Contains(":10443", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_try_nobody_proved_is_released_when_setup_continues()
    {
        await using var rig = await RunnerRig.StartAsync();
        await rig.RunThroughAsync();
        await rig.Runner.PhoneFailedAsync();

        var again = await rig.RunAsync();

        Assert.Equal(EndStates.WorksAtHomeOnly, again.Outcome?.State);
        Assert.Equal(443, Assert.Single(rig.Router.Igd.Mappings).External);
        Assert.Null(rig.Runner.TrialPort);
    }

    [Fact]
    public async Task Phone_failed_does_nothing_without_Trailheads_own_443_forward_or_outside_works_at_home()
    {
        await using var later = await ProvenRig();
        later.Progress.Answer(a => a.FinishRouterLater = true);
        await later.RunThroughAsync();
        Assert.Equal(PhoneRetryOutcomes.NotNow, (await later.Runner.PhoneFailedAsync()).Outcome);

        await using var docker = await RunnerRig.StartAsync();
        docker.Container = ContainerNetwork.Bridge;
        docker.Progress.Answer(a => a.DockerSubnet = string.Empty);
        await docker.RunThroughAsync();
        Assert.Equal(PhoneRetryOutcomes.NoForward, (await docker.Runner.PhoneFailedAsync()).Outcome);

        Assert.Empty(later.Router.Igd.Calls);
        Assert.DoesNotContain(docker.Router.Igd.Calls, c => c.Action == "AddPortMapping");
    }

    [Fact]
    public async Task Phone_failed_after_a_pass_changes_nothing()
    {
        await using var rig = await RunnerRig.StartAsync();
        await rig.RunThroughAsync();
        rig.Phone = new PhoneTestState(PhoneTestStatus.Passed, null, DateTimeOffset.UtcNow, "IPv4", 443);

        var retry = await rig.Runner.PhoneFailedAsync();

        Assert.Equal(PhoneRetryOutcomes.NotNow, retry.Outcome);
        Assert.Equal(443, Assert.Single(rig.Router.Igd.Mappings).External);
    }

    [Fact]
    public async Task Keep_my_proxy_changes_no_setting_no_router_and_starts_no_listener()
    {
        await using var rig = await ProvenRig();
        rig.AdminProxies.Add("192.168.1.2");
        var before = File.ReadAllText(rig.Network.Config.NetworkFile);

        var asked = await rig.RunAsync();
        Assert.Equal(RunnerStates.Waiting, asked.State);
        Assert.Equal(Questions.Proxy, asked.Question);

        rig.Progress.Answer(a => a.Proxy = ProxyChoices.Keep);
        var snap = await rig.RunThroughAsync();

        Assert.Equal(EndStates.ProxyKept, snap.Outcome?.State);
        Assert.True(rig.Config.KeepMyProxy);
        Assert.Equal(before, File.ReadAllText(rig.Network.Config.NetworkFile));
        Assert.Empty(rig.Network.Journal.Entries());
        Assert.Empty(rig.Router.Igd.Calls);
        Assert.Equal(0, rig.Restart.Count);
        Assert.Equal(0, rig.EdgeStarts);
        Assert.Equal(0, rig.FirewallOpens);
    }

    [Fact]
    public async Task Trust_my_proxy_journals_the_one_address_and_restarts()
    {
        await using var rig = await ProvenRig();
        rig.Forwarders.Add((IPAddress.Parse("192.168.1.2"), false, 50));

        await rig.RunAsync();
        rig.Progress.Answer(a => { a.Proxy = ProxyChoices.Trust; a.ProxyAddress = "192.168.1.2"; });
        var snap = await rig.RunThroughAsync();

        Assert.Equal(EndStates.ProxyKept, snap.Outcome?.State);
        Assert.Equal(1, rig.Restart.Count);
        Assert.Equal(new[] { "192.168.1.2" }, rig.Network.Config.ReadFile().KnownProxies);
        var entry = Assert.Single(rig.Network.Journal.Entries());
        Assert.Equal(NetworkKeys.KnownProxies, entry.Key);
        Assert.Empty(rig.Router.Igd.Calls);
        Assert.Equal(0, rig.EdgeStarts);
    }

    [Fact]
    public async Task The_admin_warning_waits_once_for_an_answer_then_goes_on()
    {
        await using var rig = await ProvenRig();
        rig.AdminWithoutPassword = true;

        var asked = await rig.RunAsync();
        Assert.Equal(Questions.AdminWarning, asked.Question);
        Assert.Equal(0, rig.CertificateOrders);

        rig.Progress.Answer(a => a.AdminWarningSeen = true);
        var snap = await rig.RunThroughAsync();
        Assert.Equal(EndStates.Working, snap.Outcome?.State);
    }

    [Fact]
    public async Task Docker_asks_for_the_home_subnet_and_writes_it_only_once_confirmed()
    {
        await using var rig = await ProvenRig();
        rig.Container = ContainerNetwork.Bridge;

        var asked = await rig.RunAsync();
        Assert.Equal(Questions.DockerSubnet, asked.Question);
        Assert.Empty(rig.Network.Config.ReadFile().LocalNetworkSubnets);

        rig.Progress.Answer(a => a.DockerSubnet = "192.168.1.0/24");
        var snap = await rig.RunThroughAsync();

        Assert.Equal(new[] { "192.168.1.0/24" }, rig.Network.Config.ReadFile().LocalNetworkSubnets);

        // From a bridge the router can't be asked; the admin publishes the port.
        Assert.Empty(rig.Router.Igd.Calls);
        Assert.Equal("docker", rig.Progress.ReadNotes()[NoteKeys.Router]);
        Assert.Equal(EndStates.Working, snap.Outcome?.State);
    }

    [Fact]
    public async Task A_second_caller_gets_the_running_ones_state_and_no_second_run()
    {
        await using var rig = await ProvenRig();
        var gate = new TaskCompletionSource();
        rig.AfterStep = s =>
        {
            if (s == SetupStep.Check)
            {
                gate.Task.Wait();
            }
        };

        var first = rig.Runner.Start();
        var second = rig.Runner.Start();
        var running = rig.Runner.Current;
        Assert.Equal(RunnerStates.Running, second.State);
        Assert.True(rig.Runner.IsRunning);
        gate.SetResult();
        await running;

        Assert.Same(running, rig.Runner.Current);
        Assert.Equal(RunnerStates.Running, first.State);
    }

    [Fact]
    public async Task With_no_key_or_name_it_stops_rather_than_passing()
    {
        await using var rig = await ProvenRig();
        rig.Config.Hostname = string.Empty;

        var snap = await rig.RunAsync();

        Assert.Equal(EndStates.Stopped, snap.Outcome?.State);
        Assert.Equal(StopReasons.NotSetUp, snap.Outcome?.Reason);
        Assert.Empty(rig.Router.Igd.Calls);
    }

    [Fact]
    public async Task A_probe_that_breaks_stops_setup_at_the_check()
    {
        await using var rig = await ProvenRig();
        rig.ProbeThrows = true;

        var snap = await rig.RunAsync();

        Assert.Equal(StopReasons.CheckFailed, snap.Outcome?.Reason);
        Assert.DoesNotContain(SetupStep.Check, rig.Progress.Read().Done);
        Assert.Contains("InvalidOperationException", rig.Log.All, StringComparison.Ordinal);
        Assert.DoesNotContain("probe broke", rig.Log.All, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Put_it_back_rewrites_a_drifted_setting_and_refuses_one_never_journalled()
    {
        await using var rig = await ProvenRig();
        await rig.RunThroughAsync();
        var xml = rig.Network.Config.ReadFile();
        xml.PublishedServerUriBySubnet = Array.Empty<string>();
        rig.Network.Config.SaveConfiguration("network", xml);

        var put = await rig.Runner.PutBackAsync(NetworkKeys.PublishedServerUri, CancellationToken.None);
        var none = await rig.Runner.PutBackAsync(NetworkKeys.LocalNetworkSubnets, CancellationToken.None);

        Assert.Equal(SettingOutcome.Written, put?.Outcome);
        Assert.Contains("external=https://" + RunnerRig.Host, rig.Network.Config.ReadFile().PublishedServerUriBySubnet);
        Assert.Null(none);
    }
}
