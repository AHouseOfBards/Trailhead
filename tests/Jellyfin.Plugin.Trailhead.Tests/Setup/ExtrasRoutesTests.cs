using System.IO.Compression;
using System.Net;
using System.Text.Json;
using Jellyfin.Plugin.Trailhead.Diagnostics;
using Jellyfin.Plugin.Trailhead.Router;
using Jellyfin.Plugin.Trailhead.Settings;
using Jellyfin.Plugin.Trailhead.Tests.Wizard;
using Jellyfin.Plugin.Trailhead.Wizard;
using Xunit;

namespace Jellyfin.Plugin.Trailhead.Tests.Setup;

/// <summary>The status-page routes through the real ASP.NET pipeline (auth for every route is in ApiAuthTests).</summary>
[Collection(RegistryCollection.Name)]
public sealed class ExtrasRoutesTests : ApiTestBase
{
    private const string Sentinel = "SENTINEL-dynu-key-7f3a9c";

    private RunnerRig? _rig;

    private RunnerRig Rig => _rig!;

    private List<IReadOnlyList<OldForward>> CloseCalls { get; } = new();

    private string CloseOutcome { get; set; } = OldForwardOutcomes.Closed;

    private int CloseLeftCalls { get; set; }

    private IReadOnlyList<ForwardReport> CloseLeftReports { get; set; } = Array.Empty<ForwardReport>();

    private sealed class CountingRestart : IJellyfinRestart
    {
        internal int Calls;

        public bool Restart()
        {
            Calls++;
            return true;
        }
    }

    private CountingRestart Restarts { get; } = new();

    private bool Prompting { get; set; }

    // Following Edge's port can open the admin prompt for the firewall rule; a second press stacked a second prompt.
    [Fact]
    public async Task While_an_admin_prompt_is_open_follow_edge_waits_for_it()
    {
        Prompting = true;

        using var response = await SendAsync(HttpMethod.Post, "Trailhead/router/follow-edge");

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("prompt_open", Code(response));
        Assert.Empty(Rig.Router.Igd.Calls);
    }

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
                Config = () => ConfigGate.Read(),
                Health = () => null,
                Stale = _ => true,
                StoredExpiry = () => new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                EdgePort = () => 8443,
                LanAddress = () => IPAddress.Parse("192.168.1.50"),
                Drift = _rig.Network.Network.CheckDrift,
                JournalDamaged = () => false,
                FirewallPrompting = () => Prompting,
            },
            _ => Task.FromResult<Jellyfin.Plugin.Trailhead.Network.FirewallResult?>(null))
        {
            CloseOldOverride = (listed, _) =>
            {
                CloseCalls.Add(listed);
                return Task.FromResult<IReadOnlyList<OldForwardResult>>(listed.Select(l => new OldForwardResult(l, CloseOutcome)).ToList());
            },
            CloseLeftOverride = _ =>
            {
                CloseLeftCalls++;
                return Task.FromResult(CloseLeftReports);
            },
            RestartOverride = Restarts,
            DiagnosticsInputsOverride = new DiagnosticsInputs
            {
                LogFiles = () => Array.Empty<string>(),
                Documents = new (string, Func<string?>)[] { ("settings", () => "{\"DynuKey\":\"" + Sentinel + "\"}") },
                Secrets = () => new[] { Sentinel },
                Names = () => Array.Empty<string>(),
                About = () => "Trailhead test",
            },
        };
    }

    private async Task<List<(string Id, string Fingerprint)>> AttentionAsync()
    {
        using var doc = await JsonAsync(await GetAsync("Trailhead/status"));
        return doc.RootElement.GetProperty("Attention").EnumerateArray()
            .Select(a => (a.GetProperty("Id").GetString()!, a.GetProperty("Fingerprint").GetString()!)).ToList();
    }

    private void Listed(params OldForward[] forwards) => Rig.Progress.SaveCheck(new CheckFacts { OldForwards = forwards.ToList() });

    [Fact]
    public async Task Close_these_closes_the_checks_list_and_ignores_whatever_the_request_names()
    {
        Listed(new OldForward(8096, "TCP", 8096), new OldForward(7359, "UDP", 7359));
        Assert.Contains(await AttentionAsync(), a => a.Id == "old_forwards");

        using var response = await PostAsync("Trailhead/router/close-old", new { Forwards = new[] { new { ExternalPort = 32400, Protocol = "TCP", InternalPort = 32400 } } });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var call = Assert.Single(CloseCalls);
        Assert.Equal(new[] { "TCP/8096", "UDP/7359" }, call.Select(f => f.Protocol + "/" + f.ExternalPort));
        Assert.DoesNotContain(await AttentionAsync(), a => a.Id == "old_forwards");

        // Nothing left to close: a second press asks the router nothing.
        using var again = await PostAsync("Trailhead/router/close-old", new { });
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Single(CloseCalls);
    }

    [Fact]
    public async Task Try_again_releases_the_forwards_still_to_close_and_says_how_many_are_left()
    {
        ForwardRecord Rec(int port) => new("r" + port, RouterMapper.TrailheadOwner, "TCP", port, port, "192.168.1.50", ForwardStates.Closing, 0, DateTimeOffset.UnixEpoch, null, null, "uuid:a");
        CloseLeftReports = new[] { new ForwardReport(Rec(443), ForwardOutcome.Released, false), new ForwardReport(Rec(5000), ForwardOutcome.OtherRouter, true) };

        using var response = await PostAsync("Trailhead/router/close-left", new { });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, CloseLeftCalls);
        using var doc = await JsonAsync(response);
        Assert.Equal(1, doc.RootElement.GetProperty("Left").GetInt32());
        Assert.Equal("OtherRouter", doc.RootElement.GetProperty("Results")[1].GetProperty("Outcome").GetString());
    }

    [Fact]
    public async Task A_forward_that_failed_to_close_stays_listed_for_another_try()
    {
        Listed(new OldForward(8096, "TCP", 8096));
        CloseOutcome = OldForwardOutcomes.Failed;

        using var response = await PostAsync("Trailhead/router/close-old", new { });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(await AttentionAsync(), a => a.Id == "old_forwards");
    }

    [Fact]
    public async Task A_dismissed_item_stays_away_until_its_fingerprint_changes()
    {
        Listed(new OldForward(8096, "TCP", 8096));
        var item = Assert.Single(await AttentionAsync(), a => a.Id == "old_forwards");

        using var response = await PostAsync("Trailhead/attention/dismiss", new { item.Id, item.Fingerprint });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.DoesNotContain(await AttentionAsync(), a => a.Id == "old_forwards");
        Assert.Contains(ConfigGate.Read().Dismissed, d => d.Contains(item.Fingerprint, StringComparison.Ordinal));

        // A new forward turns up: a different fact, so it comes back.
        Listed(new OldForward(8096, "TCP", 8096), new OldForward(8920, "TCP", 8920));
        var back = Assert.Single(await AttentionAsync(), a => a.Id == "old_forwards");
        Assert.NotEqual(item.Fingerprint, back.Fingerprint);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"Id\":\"old_forwards\"}")]
    [InlineData("{\"Id\":\"Old Forwards\",\"Fingerprint\":\"abc\"}")]
    [InlineData("{\"Id\":\"old_forwards\",\"Fingerprint\":\"<script>\"}")]
    [InlineData("not json")]
    public async Task A_bad_dismiss_is_refused_and_nothing_is_saved(string body)
    {
        using var response = await SendAsync(HttpMethod.Post, "Trailhead/attention/dismiss", body: body);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(ConfigGate.Read().Dismissed);
    }

    [Fact]
    public async Task The_public_note_is_shown_until_seen_then_never_again()
    {
        ConfigGate.Update(c => c.Hostname = RunnerRig.Host);
        using (var before = await JsonAsync(await GetAsync("Trailhead/status")))
        {
            Assert.True(before.RootElement.GetProperty("ShowPublicNote").GetBoolean());
        }

        using var response = await SendAsync(HttpMethod.Post, "Trailhead/status/public-note-seen");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var after = await JsonAsync(await GetAsync("Trailhead/status"));
        Assert.False(after.RootElement.GetProperty("ShowPublicNote").GetBoolean());
    }

    [Fact]
    public async Task The_check_opt_outs_save_and_an_empty_body_changes_nothing()
    {
        using (var empty = await PostAsync("Trailhead/settings/checks", new { }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
        }

        Assert.True(ConfigGate.Read().OutsideCheckAllowed);

        using var response = await PostAsync("Trailhead/settings/checks", new { OutsideCheckAllowed = false });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(ConfigGate.Read().OutsideCheckAllowed);
        Assert.True(ConfigGate.Read().UpdateCheckAllowed);
    }

    [Theory]
    [InlineData("{}", HttpStatusCode.BadRequest)]
    [InlineData("{\"Address\":\"192.168.1.66\"}", HttpStatusCode.Conflict)]
    public async Task Trust_my_proxy_writes_only_the_address_the_page_showed(string body, HttpStatusCode status)
    {
        Rig.Config.KeepMyProxy = true;
        Rig.Progress.SaveCheck(new CheckFacts { ProxySigns = { ProxySigns.UntrustedProxy }, UntrustedProxy = "192.168.1.2" });

        using (var response = await SendAsync(HttpMethod.Post, "Trailhead/proxy/trust", body: body))
        {
            Assert.Equal(status, response.StatusCode);
        }

        Assert.Empty(Rig.Network.Journal.Entries());

        using var ok = await PostAsync("Trailhead/proxy/trust", new { Address = "192.168.1.2" });
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal(new[] { "192.168.1.2" }, Rig.Network.Config.ReadFile().KnownProxies);
    }

    [Fact]
    public async Task Restart_restarts_once_per_press()
    {
        using var response = await SendAsync(HttpMethod.Post, "Trailhead/restart");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, Restarts.Calls);
    }

    [Fact]
    public async Task Diagnostics_is_a_zip_never_cached_and_the_key_is_not_in_it()
    {
        using var response = await GetAsync("Trailhead/diagnostics");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/zip", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("no-store", response.Headers.CacheControl?.ToString() ?? string.Empty, StringComparison.Ordinal);
        Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
        var bytes = await response.Content.ReadAsByteArrayAsync();
        using var zip = new ZipArchive(new MemoryStream(bytes));
        Assert.Contains(zip.Entries, e => e.FullName == "settings.json");
        foreach (var entry in zip.Entries)
        {
            using var reader = new StreamReader(entry.Open());
            Assert.DoesNotContain(Sentinel, await reader.ReadToEndAsync(), StringComparison.Ordinal);
        }
    }
}
