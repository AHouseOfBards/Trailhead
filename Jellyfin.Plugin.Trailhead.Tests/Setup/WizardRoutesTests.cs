using System.Net;
using System.Text.Json;
using Jellyfin.Plugin.Trailhead.Health;
using Jellyfin.Plugin.Trailhead.Network;
using Jellyfin.Plugin.Trailhead.Router;
using Jellyfin.Plugin.Trailhead.Settings;
using Jellyfin.Plugin.Trailhead.Tests.Wizard;
using Jellyfin.Plugin.Trailhead.Wizard;
using Xunit;

namespace Jellyfin.Plugin.Trailhead.Tests.Setup;

/// <summary>The wizard routes through the real ASP.NET pipeline, over a runner on the rig (auth is in ApiAuthTests).</summary>
[Collection(RegistryCollection.Name)]
public sealed class WizardRoutesTests : ApiTestBase
{
    private RunnerRig? _rig;

    private RunnerRig Rig => _rig!;

    internal override WizardServices? MakeWizard()
    {
        _rig = RunnerRig.StartAsync().GetAwaiter().GetResult();
        Own(_rig);
        return _wizard = new WizardServices(
            Log,
            () => _rig.Runner,
            () => throw new InvalidOperationException("No remover in these tests."),
            _rig.Network.Journal,
            () => new StatusInputs
            {
                Config = () => _rig.Config,
                Health = () => null,
                Stale = _ => true,
                StoredExpiry = () => new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                EdgePort = () => 8443,
                LanAddress = () => IPAddress.Parse("192.168.1.50"),
                Drift = _rig.Network.Network.CheckDrift,
                JournalDamaged = () => false,
                FirewallPrompting = () => Prompting,
            },
            _ =>
            {
                AllowOnPublicCalls++;
                return Task.FromResult(PublicResult);
            });
    }

    private WizardServices? _wizard;

    private int AllowOnPublicCalls { get; set; }

    private bool Prompting { get; set; }

    // The owner's audit of 0.9.5: a reload while the admin prompt was up offered its button again, and a press stacked
    // a second prompt behind the first.
    [Theory]
    [InlineData("Trailhead/firewall/allow-public")]
    [InlineData("Trailhead/firewall/retry")]
    [InlineData("Trailhead/firewall/remove-blocks")]
    public async Task While_an_admin_prompt_is_open_a_firewall_press_waits_for_it_rather_than_open_a_second(string route)
    {
        Rig.Profile = NetworkProfile.Public;
        Rig.Progress.SaveCheck(new CheckFacts { WindowsProfile = nameof(NetworkProfile.Public), CanAllowOnPublic = true });
        Prompting = true;

        using var response = await SendAsync(HttpMethod.Post, route);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("prompt_open", Code(response));
        Assert.Equal("The admin prompt is already open on the server. Answer it there first.", await response.Content.ReadAsStringAsync());
        Assert.Equal(0, AllowOnPublicCalls);
        using var status = await JsonAsync(await GetAsync("Trailhead/status"));
        Assert.True(status.RootElement.GetProperty("FirewallPrompting").GetBoolean());

        Prompting = false;
        using var again = await SendAsync(HttpMethod.Post, "Trailhead/firewall/allow-public");
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Equal(1, AllowOnPublicCalls);
    }

    [Fact]
    public async Task While_Remove_runs_setup_cannot_start_and_a_second_Remove_is_refused()
    {
        ConfigGate.Update(c =>
        {
            c.Hostname = RunnerRig.Host;
            c.DynuKey = "sealed";
        });
        Assert.True(_wizard!.RemoveGate.Wait(0));
        try
        {
            using var run = await SendAsync(HttpMethod.Post, "Trailhead/setup/run");
            using var remove = await SendAsync(HttpMethod.Post, "Trailhead/remove", body: "{}");

            Assert.Equal((HttpStatusCode.Conflict, "remove_running"), (run.StatusCode, run.Headers.GetValues("X-Campground-Error").Single()));
            Assert.Equal((HttpStatusCode.Conflict, "remove_running"), (remove.StatusCode, remove.Headers.GetValues("X-Campground-Error").Single()));
            Assert.False(Rig.Runner.IsRunning);
        }
        finally
        {
            _wizard.RemoveGate.Release();
        }
    }

    // The owner's 0.9.2 test: the move takes a minute or two, the POST was held all that time, and the proxy in front
    // of Jellyfin cut it, so the page said it couldn't reach Jellyfin although the move worked. The POST now only
    // starts the move, and the page asks how it went.
    [Fact]
    public async Task Use_its_own_port_answers_at_once_and_the_page_can_ask_how_the_move_ended()
    {
        Rig.Outside.ByPort[443] = OutsideState.Working;
        await Rig.RunThroughAsync();
        Rig.Outside.ByPort[443] = OutsideState.OtherServer;
        Rig.Outside.ByPort[8443] = OutsideState.Working;
        using var hold = new ManualResetEventSlim(false);
        using var checking = new ManualResetEventSlim(false);
        Rig.Outside.During = () =>
        {
            checking.Set();
            hold.Wait(TimeSpan.FromSeconds(30));
        };

        using (var start = await JsonAsync(await SendAsync(HttpMethod.Post, "Trailhead/setup/move-port")))
        {
            Assert.Equal("started", start.RootElement.GetProperty("Outcome").GetString());
        }

        Assert.True(checking.Wait(TimeSpan.FromSeconds(10)), "the move never asked the outside check");
        using (var during = await JsonAsync(await GetAsync("Trailhead/setup/move-port")))
        {
            Assert.True(during.RootElement.GetProperty("Running").GetBoolean());
            Assert.Equal(JsonValueKind.Null, during.RootElement.GetProperty("Outcome").ValueKind);
        }

        // A second press, from another tab, joins the move under way (the shared gate keeps it to one move).
        using (var again = await JsonAsync(await SendAsync(HttpMethod.Post, "Trailhead/setup/move-port")))
        {
            Assert.Equal("started", again.RootElement.GetProperty("Outcome").GetString());
        }


        hold.Set();
        string? outcome = null;
        for (var i = 0; i < 200 && outcome is null; i++)
        {
            using var state = await JsonAsync(await GetAsync("Trailhead/setup/move-port"));
            if (!state.RootElement.GetProperty("Running").GetBoolean())
            {
                outcome = state.RootElement.GetProperty("Outcome").GetString();
            }
            else
            {
                await Task.Delay(50);
            }
        }

        Assert.Equal(MovePortOutcomes.Moved, outcome);
        Assert.Equal(8443, Assert.Single(Rig.Router.Store.Load(), r => r.State == ForwardStates.Active).ExternalPort);
    }

    // The owner's test on 0.9.5: a reload mid-move offered the button again. The health run's move counts too: pressed
    // during it, the page was told setup was running.
    [Fact]
    public async Task A_move_the_health_run_started_shows_as_running_and_a_press_joins_it()
    {
        Rig.Outside.ByPort[443] = OutsideState.Working;
        await Rig.RunThroughAsync();
        Rig.Outside.ByPort[443] = OutsideState.OtherServer;
        Rig.Outside.ByPort[8443] = OutsideState.Working;
        using var hold = new ManualResetEventSlim(false);
        using var checking = new ManualResetEventSlim(false);
        Rig.Outside.During = () =>
        {
            checking.Set();
            hold.Wait(TimeSpan.FromSeconds(30));
        };

        var healthMove = _wizard!.MovePortFromHealthAsync(new OutsideResult(OutsideState.OtherServer, "http_404"));
        Assert.True(checking.Wait(TimeSpan.FromSeconds(10)), "the health run's move never checked");

        using (var during = await JsonAsync(await GetAsync("Trailhead/setup/move-port")))
        {
            Assert.True(during.RootElement.GetProperty("Running").GetBoolean());
        }

        using (var press = await JsonAsync(await SendAsync(HttpMethod.Post, "Trailhead/setup/move-port")))
        {
            Assert.Equal("started", press.RootElement.GetProperty("Outcome").GetString());
        }

        hold.Set();
        Assert.Equal(MovePortOutcomes.Moved, await healthMove);
        using var after = await JsonAsync(await GetAsync("Trailhead/setup/move-port"));
        Assert.False(after.RootElement.GetProperty("Running").GetBoolean());
        Assert.Equal(MovePortOutcomes.Moved, after.RootElement.GetProperty("Outcome").GetString());
    }

    [Fact]
    public async Task Before_any_move_the_page_hears_that_none_is_running()
    {
        using var state = await JsonAsync(await GetAsync("Trailhead/setup/move-port"));

        Assert.False(state.RootElement.GetProperty("Running").GetBoolean());
        Assert.Equal(JsonValueKind.Null, state.RootElement.GetProperty("Outcome").ValueKind);
    }

    private FirewallResult? PublicResult { get; set; } = new(FirewallOutcome.Added, "Trailhead edge-public");

    [Fact]
    public async Task Allow_on_Public_adds_the_rule_once_per_press_and_the_status_drops_the_Public_warning()
    {
        Rig.Profile = NetworkProfile.Public;
        Rig.Progress.SaveCheck(new CheckFacts { WindowsProfile = nameof(NetworkProfile.Public), CanAllowOnPublic = true });
        using (var before = await JsonAsync(await GetAsync("Trailhead/status")))
        {
            Assert.Contains("windows_public_network", before.RootElement.GetProperty("Attention").EnumerateArray().Select(w => w.GetProperty("Id").GetString()));
        }

        using var response = await SendAsync(HttpMethod.Post, "Trailhead/firewall/allow-public");
        using var doc = await JsonAsync(response);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Added", doc.RootElement.GetProperty("Outcome").GetString());
        Assert.Equal(1, AllowOnPublicCalls);
        using var after = await JsonAsync(await GetAsync("Trailhead/status"));
        Assert.DoesNotContain("windows_public_network", after.RootElement.GetProperty("Attention").EnumerateArray().Select(w => w.GetProperty("Id").GetString()));
    }

    [Fact]
    public async Task Allow_on_Public_before_the_listener_has_a_port_says_so_not_pick_a_name()
    {
        ConfigGate.Update(c => c.Hostname = RunnerRig.Host);
        PublicResult = null;

        using var response = await SendAsync(HttpMethod.Post, "Trailhead/firewall/allow-public");

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("no_listener", response.Headers.GetValues("X-Campground-Error").Single());
        Assert.Equal("Finish setup first.", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task During_the_10443_try_a_new_phone_test_link_goes_to_10443()
    {
        await Rig.RunThroughAsync();
        ConfigGate.Update(c => c.Hostname = RunnerRig.Host);

        using var retry = await JsonAsync(await SendAsync(HttpMethod.Post, "Trailhead/setup/phone-failed"));
        using var link = await JsonAsync(await SendAsync(HttpMethod.Post, "Trailhead/phone-test"));

        Assert.Equal(PhoneRetryOutcomes.Trying, retry.RootElement.GetProperty("Outcome").GetString());
        Assert.Equal(SetupRunner.IspPort, retry.RootElement.GetProperty("Port").GetInt32());
        Assert.StartsWith("https://" + RunnerRig.Host + ":10443/.trailhead/phone/", link.RootElement.GetProperty("Url").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Phone_failed_before_setup_ends_changes_nothing()
    {
        using var response = await SendAsync(HttpMethod.Post, "Trailhead/setup/phone-failed");
        using var doc = await JsonAsync(response);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(PhoneRetryOutcomes.NotNow, doc.RootElement.GetProperty("Outcome").GetString());
        Assert.Empty(Rig.Router.Igd.Calls);
    }

    [Fact]
    public async Task Run_needs_a_key_and_a_name_first()
    {
        using var response = await SendAsync(HttpMethod.Post, "Trailhead/setup/run");

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("not_set_up", Code(response));
        Assert.False(Rig.Progress.Read().Started);
    }

    [Theory]
    [InlineData("{\"Proxy\":\"sideways\"}")]
    [InlineData("{\"DockerSubnet\":\"8.8.8.0/24\"}")]
    [InlineData("not json")]
    public async Task A_bad_answer_is_a_400_and_changes_nothing(string body)
    {
        using var response = await SendAsync(HttpMethod.Post, "Trailhead/setup/answer", body: body);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Null(Rig.Progress.Read().Answers.Proxy);
        Assert.Null(Rig.Progress.Read().Answers.DockerSubnet);
    }

    [Theory]
    [InlineData("{\"Proxy\":\"trust\"}", HttpStatusCode.BadRequest, "bad_request")]
    [InlineData("{\"Proxy\":\"trust\",\"ProxyAddress\":\"not an address\"}", HttpStatusCode.BadRequest, "bad_request")]
    [InlineData("{\"Proxy\":\"trust\",\"ProxyAddress\":\"192.168.1.66\"}", HttpStatusCode.Conflict, "proxy_changed")]
    public async Task Trust_needs_the_address_the_check_offered(string body, HttpStatusCode status, string code)
    {
        Rig.Progress.SaveCheck(new CheckFacts { ProxySigns = { ProxySigns.UntrustedProxy }, UntrustedProxy = "192.168.1.2" });

        using var response = await SendAsync(HttpMethod.Post, "Trailhead/setup/answer", body: body);

        Assert.Equal(status, response.StatusCode);
        Assert.Equal(code, Code(response));
        Assert.Null(Rig.Progress.Read().Answers.Proxy);
    }

    [Fact]
    public async Task Trust_with_the_offered_address_is_kept_with_it()
    {
        Rig.Progress.SaveCheck(new CheckFacts { ProxySigns = { ProxySigns.UntrustedProxy }, UntrustedProxy = "192.168.1.2" });

        using var response = await SendAsync(HttpMethod.Post, "Trailhead/setup/answer", body: "{\"Proxy\":\"trust\",\"ProxyAddress\":\"192.168.1.2\"}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(ProxyChoices.Trust, Rig.Progress.Read().Answers.Proxy);
        Assert.Equal("192.168.1.2", Rig.Progress.Read().Answers.ProxyAddress);
    }

    [Fact]
    public async Task An_answer_is_kept_and_once_the_settings_are_written_a_proxy_answer_is_too_late()
    {
        using (var ok = await SendAsync(HttpMethod.Post, "Trailhead/setup/answer", body: "{\"Proxy\":\"keep\",\"DockerSubnet\":\"192.168.1.0/24\"}"))
        {
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        }

        Assert.Equal(ProxyChoices.Keep, Rig.Progress.Read().Answers.Proxy);
        Assert.Equal("192.168.1.0/24", Rig.Progress.Read().Answers.DockerSubnet);

        Rig.Progress.MarkDone(SetupStep.JellyfinSettings);
        using var late = await SendAsync(HttpMethod.Post, "Trailhead/setup/answer", body: "{\"Proxy\":\"full\"}");
        Assert.Equal(HttpStatusCode.Conflict, late.StatusCode);
        Assert.Equal("answer_too_late", Code(late));
        Assert.Equal(ProxyChoices.Keep, Rig.Progress.Read().Answers.Proxy);
    }

    [Fact]
    public async Task The_setup_state_carries_the_runner_and_the_status_page_its_data()
    {
        using var setup = await JsonAsync(await GetAsync("Trailhead/setup"));
        Assert.Equal(RunnerStates.Idle, setup.RootElement.GetProperty("Runner").GetProperty("State").GetString());

        using var status = await JsonAsync(await GetAsync("Trailhead/status"));
        var root = status.RootElement;
        Assert.Equal("https://" + RunnerRig.Host, root.GetProperty("Address").GetString());
        Assert.Equal("stored", root.GetProperty("CertificateSource").GetString());
        Assert.Equal(443, root.GetProperty("Router").GetProperty("ExternalPort").GetInt32());
        Assert.Equal(8443, root.GetProperty("Router").GetProperty("InternalPort").GetInt32());
        Assert.True(root.GetProperty("HealthStale").GetBoolean());
    }

    [Fact]
    public async Task Put_it_back_for_a_setting_never_journalled_is_a_404()
    {
        using var response = await SendAsync(HttpMethod.Post, "Trailhead/drift/network.KnownProxies/restore");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("not_found", Code(response));
    }

    [Fact]
    public async Task Acknowledging_an_undamaged_journal_changes_nothing()
    {
        using var response = await SendAsync(HttpMethod.Post, "Trailhead/journal/acknowledge");
        using var doc = await JsonAsync(response);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(doc.RootElement.GetProperty("Damaged").GetBoolean());
    }
}
