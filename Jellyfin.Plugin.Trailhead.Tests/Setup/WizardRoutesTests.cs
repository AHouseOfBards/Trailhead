using System.Net;
using System.Text.Json;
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
        return new WizardServices(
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
            });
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
