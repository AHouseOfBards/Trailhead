using System.Text.Json;
using Jellyfin.Plugin.Trailhead.Router.Guide;
using Xunit;

namespace Jellyfin.Plugin.Trailhead.Tests.Router.Guide;

/// <summary>RASA's routerguide tests, ported, plus the plugin's own rules (no automatic-port-opening advice, sub-brands).</summary>
public class RouterCatalogTests
{
    private static RouterCatalog Catalog => RouterCatalog.Embedded();

    private static IEnumerable<RouterEntry> Everything => Catalog.All().Append(Catalog.Generic);

    [Fact]
    public void The_embedded_catalogue_loads_and_every_entry_can_be_used()
    {
        Assert.True(Catalog.All().Count >= 20, $"only {Catalog.All().Count} routers");
        foreach (var e in Everything)
        {
            Assert.False(string.IsNullOrWhiteSpace(e.Name), e.Key + ": no name");
            Assert.False(string.IsNullOrWhiteSpace(e.Path), e.Key + ": no path");
        }
    }

    [Fact]
    public void Contributor_notes_are_not_loaded_as_a_router()
        => Assert.Null(Catalog.Lookup("_comment"));

    [Theory]
    [InlineData("")]
    [InlineData("{}")]
    [InlineData("{not json")]
    [InlineData("[]")]
    [InlineData("{\"_comment\":[\"x\"]}")]
    public void An_empty_or_broken_catalogue_does_not_load(string json)
        => Assert.ThrowsAny<Exception>(() => RouterCatalog.Load(json));

    [Fact]
    public void A_catalogue_without_the_generic_entry_is_refused()
        => Assert.Throws<InvalidDataException>(() => RouterCatalog.Load("{\"asus\":{\"name\":\"ASUS\",\"match\":{\"vendor\":[\"ASUS\"]},\"path\":\"x\",\"source\":\"s\"}}"));

    [Fact]
    public void An_entry_without_a_source_is_refused_not_shipped()
    {
        var ex = Assert.Throws<InvalidDataException>(() => RouterCatalog.Load(
            "{\"acme\":{\"name\":\"Acme\",\"match\":{\"vendor\":[\"Acme\"]},\"path\":\"x\"},\"_default\":{\"name\":\"Your router\",\"path\":\"y\"}}"));
        Assert.Contains("acme", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("upnpPath")]
    [InlineData("upnpSource")]
    [InlineData("UPnPPath")]
    public void T46_a_field_for_turning_UPnP_on_is_refused(string field)
        => Assert.Throws<InvalidDataException>(() => RouterCatalog.Load(
            "{\"acme\":{\"name\":\"Acme\",\"match\":{\"vendor\":[\"Acme\"]},\"path\":\"x\",\"source\":\"s\",\"" + field + "\":\"Advanced → UPnP\"},\"_default\":{\"name\":\"Your router\",\"path\":\"y\"}}"));

    [Fact]
    public void T46_no_entry_says_anything_about_UPnP()
    {
        // The raw file too, so a field the loader doesn't know can't carry the advice past it.
        using var stream = typeof(RouterCatalog).Assembly.GetManifestResourceStream("Trailhead.routers.json");
        Assert.NotNull(stream);
        using var doc = JsonDocument.Parse(stream!);
        var entries = doc.RootElement.EnumerateObject().Where(p => p.Name != "_comment").ToList();
        Assert.NotEmpty(entries);
        foreach (var p in entries)
        {
            Assert.DoesNotContain("upnp", p.Value.GetRawText(), StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void Match_by_the_UPnP_manufacturer()
        => Assert.Equal("ASUS", Catalog.Match(new RouterIdentity("ASUSTeK Computer Inc.", null, null, null)).Name);

    [Fact]
    public void Match_by_banner_when_UPnP_is_off()
        => Assert.Equal("fritzbox", Catalog.Match(new RouterIdentity(null, null, "FRITZ!Box 7590 - Login", null)).Key);

    [Fact]
    public void Match_by_model_when_the_manufacturer_is_blank()
        => Assert.Equal("tplink", Catalog.Match(new RouterIdentity(null, "Archer AX55", null, null)).Key);

    [Theory]
    [InlineData("netgear")]
    [InlineData("NETGEAR Inc")]
    public void Matching_ignores_case(string vendor)
        => Assert.Equal("netgear", Catalog.Match(new RouterIdentity(vendor, null, null, null)).Key);

    [Fact]
    public void An_unknown_router_gets_the_generic_entry_with_a_path()
    {
        var e = Catalog.Match(new RouterIdentity("Some Obscure Brand", null, null, null));
        Assert.True(e.IsGeneric);
        Assert.False(string.IsNullOrWhiteSpace(e.Path));
    }

    [Fact]
    public void An_empty_identity_gets_the_generic_entry()
    {
        Assert.True(Catalog.Match(new RouterIdentity(null, null, null, null)).IsGeneric);
        Assert.True(Catalog.Match(new RouterIdentity("", " ", "", "")).IsGeneric);
    }

    [Fact]
    public void Matching_is_deterministic()
    {
        var id = new RouterIdentity("ASUSTeK Computer Inc.", null, null, null);
        var first = Catalog.Match(id).Key;
        for (var i = 0; i < 50; i++)
        {
            Assert.Equal(first, Catalog.Match(id).Key);
        }
    }

    [Theory]
    [InlineData("00:1F:C6:AA:BB:CC", "00:1f:c6")]
    [InlineData("00-1f-c6-aa-bb-cc", "00:1f:c6")]
    [InlineData("00:1f:c6", "00:1f:c6")]
    [InlineData("garbage", "")]
    [InlineData("", "")]
    [InlineData("00:1", "")]
    [InlineData("zz:1f:c6", "")]
    public void Oui_is_normalised(string mac, string want)
        => Assert.Equal(want, RouterCatalog.NormaliseOui(mac));

    [Fact]
    public void Oui_matches_when_nothing_better_does_and_vendor_wins_over_it()
    {
        var c = RouterCatalog.Load("""
            {
              "byoui":    {"name":"ByOUI","match":{"oui":["00:1F:C6"]},"path":"a","source":"s"},
              "byvendor": {"name":"ByVendor","match":{"vendor":["Netgear"]},"path":"b","source":"s"},
              "_default": {"name":"Your router","match":{},"path":"c"}
            }
            """);
        Assert.Equal("byoui", c.Match(new RouterIdentity(null, null, null, "00-1f-c6-11-22-33")).Key);
        Assert.Equal("byvendor", c.Match(new RouterIdentity("Netgear", null, null, "00:1f:c6:11:22:33")).Key);
    }

    [Theory]
    [InlineData("TP-Link", "Deco X55")]
    [InlineData("TP-LINK Technologies", "Deco M5")]
    public void A_Deco_gets_the_Deco_app_path_not_the_Archer_web_path(string vendor, string model)
    {
        // A sub-brand with different screens is matched on its model before its parent's vendor.
        var e = Catalog.Match(new RouterIdentity(vendor, model, null, null));
        Assert.Equal("tplink-deco", e.Key);
        Assert.True(e.App);
        Assert.Equal("tplink", Catalog.Match(new RouterIdentity(vendor, "Archer AX55", null, null)).Key);
    }

    [Fact]
    public void ISP_gateways_match_their_own_hardware_only()
    {
        var cases = new (RouterIdentity Id, string Want)[]
        {
            (new(Manufacturer: "Comcast", null, null, null), "Xfinity (Comcast)"),
            (new(null, null, Banner: "XB8", null), "Xfinity (Comcast)"),
            (new(null, null, "BGW320-505", null), "AT&T"),
            (new("Charter", null, null, null), "Spectrum (Charter)"),
            (new(null, null, "BT Smart Hub", null), "BT Hub"),
            (new(null, null, "BT Home Hub 5", null), "BT Hub"),
            (new(null, null, "Bell Home Hub", null), "Bell Home Hub"),
            (new("Orange", null, null, null), "Orange Livebox"),
            (new(null, null, "Freebox Server", null), "Freebox"),
            (new("Telstra", null, null, null), "Telstra Smart Modem"),
            (new("Rogers", null, null, null), "Rogers Ignite"),
            (new("Virgin Media", null, null, null), "Virgin Media Hub"),
            (new(null, null, "Sky Hub", null), "Sky Hub"),
            (new("Verizon", null, null, null), "Verizon (Fios)"),
            (new("Actiontec", null, null, null), "Verizon (Fios)"),
        };
        foreach (var (id, want) in cases)
        {
            Assert.True(want == Catalog.Match(id).Name, $"{id} matched {Catalog.Match(id).Name}, want {want}");
        }
    }

    [Theory]
    [InlineData("Sagemcom")]
    [InlineData("Technicolor")]
    [InlineData("Vantiva")]
    [InlineData("Arris")]
    [InlineData("Hitron")]
    [InlineData("Humax")]
    [InlineData("Askey")]
    [InlineData("Bouygues")]
    [InlineData("SFR")]
    [InlineData("Movistar")]
    [InlineData("TIM")]
    [InlineData("Telekom")]
    [InlineData("Speedport")]
    [InlineData("Vodafone")]
    [InlineData("Ziggo")]
    [InlineData("KPN")]
    [InlineData("Telia")]
    [InlineData("TalkTalk")]
    [InlineData("Plusnet")]
    [InlineData("Telus")]
    [InlineData("Optus")]
    [InlineData("D-Link")]
    [InlineData("ZyXEL")]
    [InlineData("Huawei")]
    [InlineData("Xiaomi")]
    [InlineData("Tenda")]
    [InlineData("Amazon")]
    [InlineData("Skyworth")]
    public void Rebadged_and_foreign_hardware_falls_back_to_the_generic_guide(string brand)
    {
        // The maker of an ISP box says nothing about whose menus the customer sees.
        foreach (var id in new[] { new RouterIdentity(brand, null, null, null), new RouterIdentity(null, null, brand, null), new RouterIdentity(null, brand, null, null) })
        {
            var e = Catalog.Match(id);
            Assert.True(e.IsGeneric, $"{id} matched {e.Name}; it must fall back");
            Assert.False(string.IsNullOrWhiteSpace(e.Path));
            Assert.False(string.IsNullOrWhiteSpace(e.ReservationPath));
        }
    }

    [Fact]
    public void Every_entry_names_where_it_was_verified()
    {
        foreach (var e in Catalog.All())
        {
            Assert.False(string.IsNullOrWhiteSpace(e.Source), e.Key + " has no source");
        }
    }

    [Fact]
    public void Notes_stay_short_and_nothing_the_user_reads_has_an_em_dash()
    {
        foreach (var e in Everything)
        {
            Assert.True((e.Note ?? string.Empty).Length < 300, $"{e.Key}: note is {e.Note?.Length} characters");
            foreach (var text in new[] { e.Name, e.Path, e.Note, e.ReservationPath })
            {
                Assert.DoesNotContain("—", text ?? string.Empty, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public void Notes_never_say_the_two_ports_are_the_same()
    {
        // RASA forwarded one port to itself; Trailhead's internal port differs from 443, so "the same number" is wrong.
        foreach (var e in Everything)
        {
            var note = (e.Note ?? string.Empty).ToLowerInvariant();
            Assert.DoesNotContain("the port below", note, StringComparison.Ordinal);
            Assert.DoesNotContain("both the port", note, StringComparison.Ordinal);
            Assert.DoesNotContain("are both", note, StringComparison.Ordinal);
            Assert.DoesNotContain("start and end ports with the same", note, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Paths_read_as_noun_phrases_and_carry_no_admin_address()
    {
        var verbs = new[] { "look", "go", "open", "find", "click", "navigate", "check" };
        foreach (var e in Everything)
        {
            Assert.DoesNotContain("http", e.Path, StringComparison.OrdinalIgnoreCase);
            foreach (var text in new[] { e.Path, e.ReservationPath })
            {
                if (string.IsNullOrWhiteSpace(text))
                {
                    continue;
                }

                var first = text.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0].ToLowerInvariant();
                Assert.DoesNotContain(first, verbs);
            }
        }
    }

    [Theory]
    [InlineData("asus")]
    [InlineData("tplink")]
    [InlineData("netgear")]
    [InlineData("fritzbox")]
    [InlineData("linksys")]
    [InlineData("ubiquiti")]
    [InlineData("verizon")]
    [InlineData("xfinity")]
    [InlineData("google")]
    [InlineData("sky")]
    public void Entries_whose_vendor_moved_the_page_name_the_old_one(string key)
    {
        var e = Catalog.Lookup(key);
        Assert.NotNull(e);
        Assert.Contains("older", e!.Note ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void The_generic_name_starts_with_a_capital()
        => Assert.True(char.IsUpper(Catalog.Generic.Name[0]));

    [Fact]
    public void All_lists_every_router_but_the_generic_one_in_name_order()
    {
        var all = Catalog.All();
        Assert.DoesNotContain(all, e => e.IsGeneric);
        Assert.Equal(all.OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase).Select(e => e.Key), all.Select(e => e.Key));
        Assert.All(all, e => Assert.False(string.IsNullOrEmpty(e.Key)));
    }

    [Fact]
    public void Lookup_finds_and_refuses()
    {
        Assert.Equal("TP-Link", Catalog.Lookup("tplink")?.Name);
        Assert.Null(Catalog.Lookup("nosuchrouter"));
    }
}
