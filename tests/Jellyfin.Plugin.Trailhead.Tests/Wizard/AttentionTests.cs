using System.Text.Json;
using Campground.Shared.Contracts;
using Jellyfin.Plugin.Trailhead.Health;
using Jellyfin.Plugin.Trailhead.Router;
using Jellyfin.Plugin.Trailhead.Wizard;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace Jellyfin.Plugin.Trailhead.Tests.Wizard;

/// <summary>Another plugin's controller that answers without signing in. [NonController] keeps MVC from serving it in other tests.</summary>
[NonController]
[Route("OtherPlugin")]
public class OtherPluginOpenController : ControllerBase
{
    [HttpGet("Open")]
    public IActionResult Open() => Ok();
}

/// <summary>The "Needs attention" box's items and what feeds them.</summary>
public sealed class AttentionTests
{
    private static readonly IReadOnlyDictionary<string, string> NoNotes = new Dictionary<string, string>();

    private static UpdateStatus Update(bool newer, string? image = null) => new(true, "12.4.0", "12.5.0", newer, DateTimeOffset.UnixEpoch, "https://github.com/jellyfin/jellyfin/releases/tag/v12.5.0", image);

    [Fact]
    public void Nothing_wrong_means_an_empty_box()
        => Assert.Empty(Attention.Build(new CheckFacts(), NoNotes, 443, keep: false, new AttentionFacts()));

    [Fact]
    public void A_newer_Jellyfin_is_an_item_with_the_versions_and_the_image_in_Docker()
    {
        var item = Assert.Single(Attention.Build(null, NoNotes, 443, false, new AttentionFacts { Update = Update(true, "jellyfin/jellyfin:12.5.0") }));

        Assert.Equal("jellyfin_update", item.Id);
        Assert.Equal("12.5.0", item.Values!["latest"]);
        Assert.Equal("12.4.0", item.Values["running"]);
        Assert.Equal("jellyfin/jellyfin:12.5.0", item.Values["image"]);
        Assert.Empty(Attention.Build(null, NoNotes, 443, false, new AttentionFacts { Update = Update(false) }));
    }

    [Fact]
    public void Windows_blocking_Jellyfin_comes_first_once_with_a_fix_and_the_rule_names()
    {
        var items = Attention.Build(null, NoNotes, 443, false, new AttentionFacts
        {
            Update = Update(true),
            WindowsBlocks = new[] { "jellyfin.exe", "jellyfin.exe", "Jellyfin Server" },
        });

        Assert.Equal(new[] { "windows_blocking", "jellyfin_update" }, items.Select(i => i.Id));
        Assert.Equal(AttentionFixes.RemoveBlocks, items[0].Fix);
        Assert.Equal("Jellyfin Server, jellyfin.exe", items[0].Values!["names"]);
    }

    [Fact]
    public void Every_item_has_its_words_in_the_English_table()
    {
        var check = new CheckFacts
        {
            AdminWithoutPassword = true,
            ProxySigns = { ProxySigns.UntrustedProxy, ProxySigns.PublishedUrl },
            UntrustedProxy = "192.168.1.9",
            WindowsProfile = "Public",
            OldForwards = { new OldForward(8096, "TCP", 8096) },
            Nat = "DoubleNat",
        };
        var facts = new AttentionFacts
        {
            Update = Update(true),
            BonfirePinLogin = true,
            Sync = SyncOutcome.NameTaken,
            AnonymousRoutes = new[] { "/OtherPlugin/Open" },
            StillToClose = new[] { "443/TCP" },
            OtherRouter = true,
            WindowsBlocks = new[] { "jellyfin.exe" },
        };

        var items = Attention.Build(check, NoNotes, 8443, keep: false, facts).Concat(Attention.Build(check, NoNotes, 443, keep: true, facts)).ToList();

        Assert.True(items.Count >= 10);
        using var table = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "Jellyfin.Plugin.Trailhead", "Web", "i18n", "en.json")));
        foreach (var id in items.Select(i => i.Id).Distinct())
        {
            Assert.True(table.RootElement.TryGetProperty("attention." + id, out _), "missing attention." + id);
        }
    }

    [Fact]
    public void Dismissing_one_passwordless_admin_doesnt_hide_a_second_one()
    {
        CheckFacts Check(params string[] ids)
        {
            var probe = new Jellyfin.Plugin.Trailhead.Network.ProbeReport(RouterStatus.Found, "m", "x", null, null, null, new Jellyfin.Plugin.Trailhead.Network.PublicAddresses(null, null), Jellyfin.Plugin.Trailhead.Network.NatKind.Direct, Jellyfin.Plugin.Trailhead.Network.ContainerNetwork.None, Jellyfin.Plugin.Trailhead.Network.NetworkProfile.Private, new Jellyfin.Plugin.Trailhead.Network.Privilege(false, false, false), Array.Empty<Jellyfin.Plugin.Trailhead.Network.PortState>());
            return SetupCheck.Build(probe, new CheckInputs
            {
                AdminKnownProxies = () => Array.Empty<string>(),
                AdminPublishedUrls = () => Array.Empty<string>(),
                Forwarders = () => Array.Empty<(System.Net.IPAddress, bool, long)>(),
                PasswordlessAdmins = () => ids,
            }, DateTimeOffset.UtcNow, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        }

        var one = Check("kiosk");
        Assert.True(one.AdminWithoutPassword);
        var item = Assert.Single(Attention.Build(one, NoNotes, 443, false, new AttentionFacts()), i => i.Id == "admin_without_password");
        var dismissed = Attention.Dismiss(null, item.Id, item.Fingerprint);
        Assert.DoesNotContain(Attention.Visible(Attention.Build(Check("kiosk"), NoNotes, 443, false, new AttentionFacts()), dismissed), i => i.Id == "admin_without_password");

        var visible = Attention.Visible(Attention.Build(Check("newadmin", "kiosk"), NoNotes, 443, false, new AttentionFacts()), dismissed);

        Assert.Contains(visible, i => i.Id == "admin_without_password");
        Assert.False(Check().AdminWithoutPassword);
    }

    [Fact]
    public void Forwards_still_to_close_are_one_item_with_a_try_again_button()
    {
        var item = Assert.Single(Attention.Build(null, NoNotes, 443, false, new AttentionFacts { StillToClose = new[] { "5000/UDP", "443/TCP" } }));

        Assert.Equal("forwards_to_close", item.Id);
        Assert.Equal(AttentionFixes.CloseLeftForwards, item.Fix);
        Assert.Equal("443/TCP, 5000/UDP", item.Values!["ports"]);
    }

    [Fact]
    public void The_trust_button_is_offered_only_under_Keep_my_proxy()
    {
        var check = new CheckFacts { ProxySigns = { ProxySigns.UntrustedProxy }, UntrustedProxy = "192.168.1.9" };

        Assert.Equal(AttentionFixes.TrustProxy, Assert.Single(Attention.Build(check, NoNotes, 443, keep: true, new AttentionFacts())).Fix);
        Assert.Null(Assert.Single(Attention.Build(check, NoNotes, 443, keep: false, new AttentionFacts())).Fix);
    }

    [Fact]
    public void A_dismissal_replaces_the_items_older_one_and_the_list_stays_short()
    {
        var list = Attention.Dismiss(null, "old_forwards", "aaa");
        list = Attention.Dismiss(list, "old_forwards", "bbb");
        Assert.Equal(new[] { "old_forwards:bbb" }, list);

        for (var i = 0; i < 100; i++)
        {
            list = Attention.Dismiss(list, "item_" + i, "f");
        }

        Assert.Equal(64, list.Length);
        Assert.Contains("item_99:f", list);
    }

    [Fact]
    public async Task Bonfire_not_installed_is_never_asked()
    {
        var asked = 0;
        var on = await WizardServices.BonfirePinLoginAsync(() => false, _ => { asked++; return Task.FromResult<SignInPolicy?>(new SignInPolicy(true)); }, CancellationToken.None);

        Assert.False(on);
        Assert.Equal(0, asked);
    }

    [Fact]
    public async Task Bonfire_saying_PIN_login_from_anywhere_is_on_is_the_only_yes()
    {
        Assert.True(await WizardServices.BonfirePinLoginAsync(() => true, _ => Task.FromResult<SignInPolicy?>(new SignInPolicy(true)), CancellationToken.None));
        Assert.False(await WizardServices.BonfirePinLoginAsync(() => true, _ => Task.FromResult<SignInPolicy?>(new SignInPolicy(false)), CancellationToken.None));
        Assert.False(await WizardServices.BonfirePinLoginAsync(() => true, _ => Task.FromResult<SignInPolicy?>(null), CancellationToken.None));
        Assert.False(await WizardServices.BonfirePinLoginAsync(() => true, _ => throw new InvalidOperationException("old Bonfire"), CancellationToken.None));
    }

    [Fact]
    public async Task A_Bonfire_that_doesnt_answer_in_three_seconds_is_no()
    {
        var started = DateTime.UtcNow;
        var on = await WizardServices.BonfirePinLoginAsync(() => true, async ct =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
            return new SignInPolicy(true);
        }, CancellationToken.None);

        Assert.False(on);
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void Another_plugins_open_route_is_listed_and_Trailheads_own_gated_echo_is_not()
    {
        var routes = WizardServices.AnonymousRoutes(new[] { typeof(WizardServices).Assembly, typeof(AttentionTests).Assembly });

        Assert.Contains("/OtherPlugin/Open", routes);
        Assert.DoesNotContain(routes, r => r.StartsWith("/Trailhead", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Trailhead_alone_gives_nothing_to_report()
        => Assert.Empty(WizardServices.AnonymousRoutes(new[] { typeof(WizardServices).Assembly }));
}
