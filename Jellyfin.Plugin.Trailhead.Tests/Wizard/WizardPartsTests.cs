using System.Net;
using Campground.Shared.Contracts;
using Jellyfin.Plugin.Trailhead.Api;
using Jellyfin.Plugin.Trailhead.Edge;
using Jellyfin.Plugin.Trailhead.Network;
using Jellyfin.Plugin.Trailhead.Settings;
using Jellyfin.Plugin.Trailhead.Tests.Acme;
using Jellyfin.Plugin.Trailhead.Tests.Edge;
using Jellyfin.Plugin.Trailhead.Wizard;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Jellyfin.Plugin.Trailhead.Tests.Wizard;

/// <summary>The smaller parts: the forwarded-header watch in a real pipeline, do no harm, the subnet rules, warnings.</summary>
public sealed class WizardPartsTests
{
    // A real Kestrel host with the filter registered the way the plugin registers it, in front of an app that answers.
    private static async Task<(WebApplication App, HttpClient Client)> HostAsync(ForwardedHeaderWatch watch, EdgeIdentity edge)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton<IStartupFilter>(new ForwardedHeaderFilter(edge, watch));
        var app = builder.Build();
        app.Run(ctx => ctx.Response.WriteAsync("jellyfin"));
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return (app, new HttpClient { BaseAddress = new Uri(address) });
    }

    private static HttpRequestMessage Get(string? xff = null, string? marker = null)
    {
        var m = new HttpRequestMessage(HttpMethod.Get, "/System/Info/Public");
        if (xff is not null)
        {
            m.Headers.Add("X-Forwarded-For", xff);
        }

        if (marker is not null)
        {
            m.Headers.Add(HttpsClient.EdgeMarkerHeader, marker);
        }

        return m;
    }

    [Fact]
    public async Task The_watch_sees_nothing_until_armed_then_records_the_real_source_and_never_changes_the_answer()
    {
        var watch = new ForwardedHeaderWatch();
        var edge = new EdgeIdentity();
        var (app, client) = await HostAsync(watch, edge);
        await using var _ = app;
        using var __ = client;

        var unarmed = await client.SendAsync(Get("203.0.113.9"));
        Assert.Equal("jellyfin", await unarmed.Content.ReadAsStringAsync());
        Assert.Empty(watch.Recent(TimeSpan.FromHours(1)));

        watch.Arm();
        var armed = await client.SendAsync(Get("203.0.113.9"));
        await client.SendAsync(Get("203.0.113.9", edge.Marker));
        await client.SendAsync(Get());

        Assert.Equal("jellyfin", await armed.Content.ReadAsStringAsync());
        var seen = Assert.Single(watch.Recent(TimeSpan.FromHours(1)));
        Assert.Equal(IPAddress.Loopback, seen.Source);
        Assert.Equal(1, seen.Count);
    }

    [Fact]
    public async Task Requests_with_no_forwarded_header_are_never_recorded()
    {
        var watch = new ForwardedHeaderWatch();
        watch.Arm();
        var (app, client) = await HostAsync(watch, new EdgeIdentity());
        await using var _ = app;
        using var __ = client;

        for (var i = 0; i < 5; i++)
        {
            await client.SendAsync(Get());
        }

        Assert.Empty(watch.Recent(TimeSpan.FromHours(1)));
    }

    [Fact]
    public async Task Installed_and_never_opened_the_wizard_builds_nothing_and_resumes_nothing()
    {
        var lifetime = new DrivenLifetime();
        var collection = new ServiceCollection();
        collection.AddLogging();
        collection.AddSingleton<IHostApplicationLifetime>(lifetime);
        new PluginServiceRegistrator().RegisterServices(collection, null!);
        using var provider = collection.BuildServiceProvider();
        var wizard = provider.GetRequiredService<WizardServices>();

        foreach (var h in provider.GetServices<IHostedService>())
        {
            await h.StartAsync(CancellationToken.None);
        }

        lifetime.Start();
        wizard.ResumeAfterRestart();
        await Task.Delay(200);

        Assert.False(wizard.Built);
        Assert.Contains(provider.GetServices<IStartupFilter>(), f => f is ForwardedHeaderFilter);
        UninstallHook.Clear();
    }

    [Theory]
    [InlineData("192.168.1.23", false, "192.168.1.0/24")]
    [InlineData("10.4.5.6", false, "10.4.5.0/24")]
    [InlineData("192.168.1.23", true, null)]
    [InlineData("100.64.1.2", false, null)]
    [InlineData("203.0.113.5", false, null)]
    [InlineData("fd00::5", false, null)]
    public void The_suggested_home_subnet_is_only_a_private_IPv4_browser_address_not_through_a_proxy(string remote, bool forwarded, string? expected)
    {
        Assert.Equal(expected, WizardController.SuggestSubnet(IPAddress.Parse(remote), forwarded));
    }

    [Theory]
    [InlineData("192.168.1.0/24", true, "192.168.1.0/24")]
    [InlineData("  ", true, "")]
    [InlineData("8.8.8.0/24", false, "")]
    [InlineData("192.168.1.0/31", false, "")]
    [InlineData("nonsense", false, "")]
    public void A_typed_home_subnet_must_be_private_IPv4(string text, bool ok, string normalised)
    {
        Assert.Equal(ok, WizardController.TryHomeSubnet(text, out var subnet));
        Assert.Equal(normalised, subnet);
    }

    [Fact]
    public void A_Windows_network_marked_public_offers_to_allow_the_port_there_and_never_says_switch_to_private()
    {
        var probe = new ProbeReport(Jellyfin.Plugin.Trailhead.Router.RouterStatus.Found, "m", "x", null, null, null, new PublicAddresses(null, null), NatKind.Direct, ContainerNetwork.None, NetworkProfile.Public, new Privilege(false, false, false), Array.Empty<PortState>());
        var facts = SetupCheck.Build(probe, new CheckInputs
        {
            AdminKnownProxies = () => Array.Empty<string>(),
            AdminPublishedUrls = () => Array.Empty<string>(),
            Forwarders = () => Array.Empty<(IPAddress, bool, long)>(),
            PasswordlessAdmins = () => throw new InvalidOperationException("users unreadable"),
        }, DateTimeOffset.UtcNow, new ListLogger());

        Assert.True(facts.CanAllowOnPublic);
        Assert.Null(facts.AdminWithoutPassword);
        var item = Assert.Single(Attention.Build(facts, new Dictionary<string, string>(), 443, false, new AttentionFacts()), i => i.Id == "windows_public_network");
        Assert.Equal(AttentionFixes.AllowPublic, item.Fix);
        var text = UiText.Table.Get("attention.windows_public_network", "en");
        Assert.DoesNotContain("Private in Windows", text, StringComparison.Ordinal);
    }

    [Fact]
    public void The_continue_flag_after_a_restart_is_taken_once()
    {
        using var folder = new TempFolder();
        var config = new Configuration.PluginConfiguration { DynuKey = "cg1:x", Hostname = "a.example.com" };
        var first = new SetupProgress(() => folder.File("setup.json"), () => config);
        first.RestartAsked();

        var next = new SetupProgress(() => folder.File("setup.json"), () => config);
        Assert.True(next.TakeContinueAfterRestart());
        Assert.False(new SetupProgress(() => folder.File("setup.json"), () => config).TakeContinueAfterRestart());
        Assert.Contains(SetupStep.Restart, next.Read().Done);
    }
}
