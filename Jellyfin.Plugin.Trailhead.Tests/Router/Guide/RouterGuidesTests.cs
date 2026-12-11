using Jellyfin.Plugin.Trailhead.Router.Guide;
using Xunit;
using Keys = Jellyfin.Plugin.Trailhead.Router.Guide.RouterGuides.StepKeys;
using Fields = Jellyfin.Plugin.Trailhead.Router.Guide.RouterGuides.FieldKeys;

namespace Jellyfin.Plugin.Trailhead.Tests.Router.Guide;

public class RouterGuidesTests
{
    private static RouterCatalog Catalog => RouterCatalog.Embedded();

    private static RouterEntry Asus => Catalog.Lookup("asus")!;

    private static GuideValues Values(bool leased, string adminUrl = "https://192.168.1.1:8443/")
        => new(adminUrl, "192.168.1.10", 443, 8443, "TCP", leased);

    private static string Field(RouterGuide g, string key) => g.Fields.Single(f => f.Key == key).Value;

    [Fact]
    public void The_fields_carry_both_ports_and_they_differ()
    {
        // 03 §3a: external 443 goes to Edge's port. RASA had one Port for both; a guide built that way makes a dead forward.
        var g = RouterGuides.Build(Asus, Values(false));
        Assert.Equal("443", Field(g, Fields.ExternalPort));
        Assert.Equal("8443", Field(g, Fields.InternalPort));
        Assert.NotEqual(Field(g, Fields.ExternalPort), Field(g, Fields.InternalPort));
        Assert.Equal("TCP", Field(g, Fields.Protocol));
        Assert.Equal("192.168.1.10", Field(g, Fields.Device));
        Assert.Equal(RouterGuides.ServiceName, Field(g, Fields.Service));
        Assert.All(g.Fields, f => Assert.False(string.IsNullOrWhiteSpace(f.Value), f.Key));
    }

    [Fact]
    public void The_T33_port_reaches_the_external_field()
    {
        var g = RouterGuides.Build(Asus, Values(false) with { ExternalPort = 10443 });
        Assert.Equal("10443", Field(g, Fields.ExternalPort));
        Assert.Equal("8443", Field(g, Fields.InternalPort));
    }

    [Fact]
    public void The_reservation_step_appears_only_when_the_address_is_leased()
    {
        var leased = RouterGuides.Build(Asus, Values(true));
        var step = Assert.Single(leased.Steps, s => s.Key == Keys.Reserve);
        Assert.Equal(Asus.ReservationPath, step.Values["where"]);

        var fixedAddress = RouterGuides.Build(Asus, Values(false));
        Assert.DoesNotContain(fixedAddress.Steps, s => s.Key is Keys.Reserve or Keys.ReserveGeneric);
    }

    [Fact]
    public void A_reservation_with_no_known_menu_still_gets_a_step()
    {
        var bare = RouterCatalog.Load("""{"acme":{"name":"Acme","match":{"vendor":["Acme"]},"path":"Somewhere","source":"s"},"_default":{"name":"Your router","path":"y"}}""");
        var g = RouterGuides.Build(bare.Lookup("acme")!, Values(true));
        Assert.Contains(g.Steps, s => s.Key == Keys.ReserveGeneric);
    }

    [Fact]
    public void Step_one_opens_the_address_the_router_answered_on()
    {
        var g = RouterGuides.Build(Catalog.Generic, Values(false, "https://192.168.1.1:450/"));
        Assert.Equal(Keys.Open, g.Steps[0].Key);
        Assert.Equal("https://192.168.1.1:450/", g.Steps[0].Values["url"]);
    }

    [Fact]
    public void With_no_known_address_step_one_guesses_nothing()
    {
        // RASA fell back to http://<gateway>, wrong for every router not on port 80.
        var g = RouterGuides.Build(Catalog.Generic, Values(false, ""));
        Assert.Equal(Keys.OpenUnknown, g.Steps[0].Key);
        Assert.Empty(g.Steps[0].Values);
        Assert.DoesNotContain(g.Steps, s => s.Values.Values.Any(v => v.StartsWith("http", StringComparison.Ordinal)));
    }

    [Fact]
    public void An_app_only_router_skips_the_open_this_address_step()
    {
        var g = RouterGuides.Build(Catalog.Lookup("eero")!, Values(false));
        Assert.DoesNotContain(g.Steps, s => s.Key is Keys.Open or Keys.OpenUnknown);
        Assert.Equal(Keys.Path, g.Steps[0].Key);
    }

    [Fact]
    public void Every_guide_ends_with_the_check()
    {
        foreach (var e in Catalog.All().Append(Catalog.Generic))
        {
            foreach (var leased in new[] { true, false })
            {
                var g = RouterGuides.Build(e, Values(leased));
                Assert.Equal(Keys.Check, g.Steps[^1].Key);
                Assert.Contains(g.Steps, s => s.Key == Keys.Path && s.Values["path"] == e.Path);
            }
        }
    }

    [Fact]
    public void The_generic_entry_is_flagged_and_a_recognised_one_is_not()
    {
        Assert.True(RouterGuides.Build(Catalog.Match(new RouterIdentity("Nope", null, null, null)), Values(false)).IsGeneric);
        Assert.False(RouterGuides.Build(Catalog.Match(new RouterIdentity("NETGEAR", null, null, null)), Values(false)).IsGeneric);
    }

    [Fact]
    public void A_line_with_no_inbound_forwarding_gets_no_menu_and_no_fields()
    {
        var c = RouterCatalog.Load("""{"sat":{"name":"Sat","noInbound":true,"match":{"vendor":["Sat"]},"path":"Nowhere","source":"s"},"_default":{"name":"Your router","path":"y"}}""");
        var g = RouterGuides.Build(c.Lookup("sat")!, Values(true));
        Assert.True(g.NoInbound);
        Assert.Empty(g.Fields);
        Assert.Equal(Keys.NoInbound, Assert.Single(g.Steps).Key);
    }

    [Fact]
    public void Steps_and_notes_carry_no_jargon()
    {
        foreach (var e in Catalog.All())
        {
            var g = RouterGuides.Build(e, Values(true));
            var all = string.Join(' ', g.Steps.SelectMany(s => s.Values.Values)) + " " + g.Note;
            foreach (var banned in new[] { "UPnP", "IGD", "SOAP", "NAT-PMP", "SSDP" })
            {
                Assert.DoesNotContain(banned, all, StringComparison.Ordinal);
            }
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(65536)]
    public void A_port_out_of_range_is_refused(int port)
        => Assert.Throws<ArgumentOutOfRangeException>(() => RouterGuides.Build(Asus, Values(false) with { InternalPort = port }));

    [Fact]
    public void A_protocol_other_than_TCP_or_UDP_is_refused()
    {
        Assert.Equal("UDP", Field(RouterGuides.Build(Asus, Values(false) with { Protocol = "udp" }), Fields.Protocol));
        Assert.Throws<ArgumentException>(() => RouterGuides.Build(Asus, Values(false) with { Protocol = "tcp; rm" }));
    }
}
