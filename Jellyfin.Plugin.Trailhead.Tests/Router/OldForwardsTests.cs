using Jellyfin.Plugin.Trailhead.Router;
using Jellyfin.Plugin.Trailhead.TestSupport;
using Jellyfin.Plugin.Trailhead.Tests.Acme;
using Xunit;

namespace Jellyfin.Plugin.Trailhead.Tests.Router;

/// <summary>
/// T51 "Close these": old forwards of Jellyfin's own ports, found and closed through the real mapper and SOAP client
/// against FakeIgd. The one place Trailhead deletes a forward it didn't make, so every other mapping must stay.
/// </summary>
public sealed class OldForwardsTests
{
    private const string OtherDevice = "192.168.1.77";

    private static void SeedTheUsualMess(FakeIgd igd)
    {
        igd.Seed(8096, 8096, RouterRig.Lan, "Jellyfin HTTP");
        igd.Seed(8920, 8920, RouterRig.Lan, "Jellyfin HTTPS");
        igd.Seed(1900, 1900, RouterRig.Lan, "DLNA", protocol: "UDP");
        igd.Seed(7359, 7359, RouterRig.Lan, "Discovery", protocol: "UDP");
        igd.Seed(12345, 8096, RouterRig.Lan, "Jellyfin on an odd port");

        // Never these: another device's Jellyfin, this server's other ports, and a UDP 8096 (not a Jellyfin port).
        igd.Seed(8097, 8096, OtherDevice, "The NAS's Jellyfin");
        igd.Seed(32400, 32400, RouterRig.Lan, "Plex");
        igd.Seed(8096, 8096, RouterRig.Lan, "Odd UDP", protocol: "UDP");
    }

    private static IReadOnlyList<OldForward> AsListed(IReadOnlyList<PortMapping> found)
        => found.Select(m => new OldForward(m.ExternalPort, m.Protocol, m.InternalPort)).ToList();

    [Fact]
    public async Task Finds_Jellyfin_ports_that_point_here_and_nothing_else()
    {
        await using var rig = await RouterRig.StartAsync();
        SeedTheUsualMess(rig.Igd);

        var found = await rig.Mapper.FindOldForwardsAsync(CancellationToken.None);

        Assert.NotNull(found);
        Assert.Equal(
            new[] { "TCP/12345", "TCP/8096", "TCP/8920", "UDP/1900", "UDP/7359" },
            found!.Select(m => m.Protocol + "/" + m.ExternalPort).OrderBy(s => s, StringComparer.Ordinal));
        Assert.Equal(0, rig.Igd.Deletes);
    }

    [Fact]
    public async Task An_empty_router_finds_nothing()
    {
        await using var rig = await RouterRig.StartAsync();

        var found = await rig.Mapper.FindOldForwardsAsync(CancellationToken.None);

        Assert.NotNull(found);
        Assert.Empty(found!);
    }

    [Fact]
    public async Task Close_deletes_exactly_the_listed_forwards_and_every_other_mapping_stays()
    {
        await using var rig = await RouterRig.StartAsync();
        SeedTheUsualMess(rig.Igd);
        var ours = await rig.Mapper.MapAsync(443, 8443, "TCP", CancellationToken.None);
        Assert.Equal(MapOutcome.Mapped, ours.Outcome);
        var before = rig.Igd.Mappings.ToList();
        var listed = AsListed((await rig.Mapper.FindOldForwardsAsync(CancellationToken.None))!);

        var results = await rig.Mapper.CloseOldForwardsAsync(listed, CancellationToken.None);

        Assert.Equal(listed.Count, results.Count);
        Assert.All(results, r => Assert.Equal(OldForwardOutcomes.Closed, r.Outcome));
        var deleted = rig.Igd.Calls.Where(c => c.Action == "DeletePortMapping").Select(c => c.Args["NewProtocol"] + "/" + c.Args["NewExternalPort"]).OrderBy(s => s, StringComparer.Ordinal);
        Assert.Equal(listed.Select(l => l.Protocol + "/" + l.ExternalPort).OrderBy(s => s, StringComparer.Ordinal), deleted);

        // Pairwise: what's left is exactly what was there minus what was listed.
        var expected = before.Where(m => !listed.Any(l => l.ExternalPort == m.External && l.Protocol == m.Protocol)).Select(m => m.Protocol + "/" + m.External + ">" + m.Client + ":" + m.Internal).OrderBy(s => s, StringComparer.Ordinal);
        var left = rig.Igd.Mappings.Select(m => m.Protocol + "/" + m.External + ">" + m.Client + ":" + m.Internal).OrderBy(s => s, StringComparer.Ordinal);
        Assert.Equal(expected, left);
        Assert.Contains(rig.Igd.Mappings, m => m is { External: 443, Internal: 8443 });
        Assert.Single(rig.Store.Load());
    }

    [Fact]
    public async Task A_listed_port_that_now_goes_to_another_device_is_kept_not_deleted()
    {
        await using var rig = await RouterRig.StartAsync();
        rig.Igd.Seed(8096, 8096, RouterRig.Lan, "Jellyfin HTTP");
        var listed = AsListed((await rig.Mapper.FindOldForwardsAsync(CancellationToken.None))!);

        // Between the page's list and the press, someone pointed the port at the NAS.
        rig.Igd.Seed(8096, 8096, OtherDevice, "NAS");
        var results = await rig.Mapper.CloseOldForwardsAsync(listed, CancellationToken.None);

        Assert.Equal(OldForwardOutcomes.Kept, Assert.Single(results).Outcome);
        Assert.Equal(0, rig.Igd.Deletes);
        Assert.Contains(rig.Igd.Mappings, m => m is { External: 8096, Client: OtherDevice });
    }

    [Fact]
    public async Task A_request_naming_a_mapping_that_isnt_old_deletes_nothing()
    {
        await using var rig = await RouterRig.StartAsync();
        rig.Igd.Seed(32400, 32400, RouterRig.Lan, "Plex");
        rig.Igd.Seed(8097, 8096, OtherDevice, "NAS");
        await rig.Mapper.MapAsync(443, 8443, "TCP", CancellationToken.None);

        var results = await rig.Mapper.CloseOldForwardsAsync(
            new[] { new OldForward(32400, "TCP", 32400), new OldForward(8097, "TCP", 8096), new OldForward(443, "TCP", 8443) },
            CancellationToken.None);

        Assert.All(results, r => Assert.Equal(OldForwardOutcomes.Kept, r.Outcome));
        Assert.Equal(0, rig.Igd.Deletes);
        Assert.Equal(3, rig.Igd.Mappings.Count);
    }

    [Fact]
    public async Task A_recorded_forward_on_a_Jellyfin_port_is_Trailheads_own_and_never_old()
    {
        await using var rig = await RouterRig.StartAsync();
        Assert.Equal(MapOutcome.Mapped, (await rig.Mapper.MapAsync(18096, 8096, "TCP", CancellationToken.None)).Outcome);

        var found = await rig.Mapper.FindOldForwardsAsync(CancellationToken.None);
        var results = await rig.Mapper.CloseOldForwardsAsync(new[] { new OldForward(18096, "TCP", 8096) }, CancellationToken.None);

        Assert.Empty(found!);
        Assert.Equal(OldForwardOutcomes.Kept, Assert.Single(results).Outcome);
        Assert.Equal(0, rig.Igd.Deletes);
    }

    [Fact]
    public async Task A_forward_already_gone_is_gone_and_nothing_is_deleted()
    {
        await using var rig = await RouterRig.StartAsync();

        var results = await rig.Mapper.CloseOldForwardsAsync(new[] { new OldForward(8096, "TCP", 8096) }, CancellationToken.None);

        Assert.Equal(OldForwardOutcomes.Gone, Assert.Single(results).Outcome);
        Assert.Equal(0, rig.Igd.Deletes);
    }

    [Fact]
    public async Task A_router_that_says_OK_and_keeps_the_forward_is_reported_failed_not_closed()
    {
        await using var rig = await RouterRig.StartAsync();
        rig.Igd.Seed(8096, 8096, RouterRig.Lan, "Jellyfin HTTP");
        rig.Igd.DeletesIgnored = true;

        var results = await rig.Mapper.CloseOldForwardsAsync(new[] { new OldForward(8096, "TCP", 8096) }, CancellationToken.None);

        Assert.Equal(OldForwardOutcomes.Failed, Assert.Single(results).Outcome);
        Assert.Equal(1, rig.Igd.Deletes);
    }

    [Fact]
    public async Task An_empty_list_closes_nothing()
    {
        await using var rig = await RouterRig.StartAsync();
        SeedTheUsualMess(rig.Igd);

        var results = await rig.Mapper.CloseOldForwardsAsync(Array.Empty<OldForward>(), CancellationToken.None);

        Assert.Empty(results);
        Assert.Equal(0, rig.Igd.Deletes);
    }

    [Fact]
    public async Task A_router_that_cant_list_its_table_is_asked_for_the_four_ports_by_number()
    {
        await using var rig = await RouterRig.StartAsync();
        rig.Igd.ListingRefused = true;
        SeedTheUsualMess(rig.Igd);

        var found = await rig.Mapper.FindOldForwardsAsync(CancellationToken.None);

        // The odd outside port can't be found without the list; the same-port ones can.
        Assert.Equal(
            new[] { "TCP/8096", "TCP/8920", "UDP/1900", "UDP/7359" },
            found!.Select(m => m.Protocol + "/" + m.ExternalPort).OrderBy(s => s, StringComparer.Ordinal));
    }

    [Fact]
    public async Task No_router_closes_nothing_and_says_so()
    {
        await using var rig = await RouterRig.StartAsync();
        rig.Igd.Mode = SsdpMode.Silent;

        var results = await rig.Mapper.CloseOldForwardsAsync(new[] { new OldForward(8096, "TCP", 8096) }, CancellationToken.None);

        Assert.Equal(OldForwardOutcomes.NoRouter, Assert.Single(results).Outcome);
        Assert.Empty(rig.Igd.Calls);
    }

    [Fact]
    public async Task Jellyfins_real_port_is_found_and_another_programs_8096_is_kept()
    {
        await using var rig = await RouterRig.StartAsync();
        var mapper = new RouterMapper(rig.Finder, _ => rig.LanAddress, s => new IgdClient(rig.Http, s), rig.Store, rig.Time, new SemaphoreSlim(1, 1), rig.Log)
        {
            // Jellyfin moved to 8097 in its settings; something else on this server has 8096.
            JellyfinPorts = () => Jellyfin.Plugin.Trailhead.Settings.JellyfinOwnPorts.Of(new MediaBrowser.Common.Net.NetworkConfiguration { InternalHttpPort = 8097 }, 8097, 8920),
        };
        rig.Igd.Seed(8097, 8097, RouterRig.Lan, "Jellyfin HTTP");
        rig.Igd.Seed(8096, 8096, RouterRig.Lan, "Another program");

        var found = await mapper.FindOldForwardsAsync(CancellationToken.None);
        var results = await mapper.CloseOldForwardsAsync(new[] { new OldForward(8096, "TCP", 8096) }, CancellationToken.None);

        Assert.Equal(new[] { "TCP/8097" }, found!.Select(m => m.Protocol + "/" + m.ExternalPort));
        Assert.Equal(OldForwardOutcomes.Kept, Assert.Single(results).Outcome);
        Assert.Contains(rig.Igd.Mappings, m => m is { External: 8096 });
    }

    [Fact]
    public void The_router_side_gets_Jellyfins_ports_from_one_place()
    {
        using var folder = new TempFolder();
        var ports = new Jellyfin.Plugin.Trailhead.Settings.JellyfinPortList(new[] { ("TCP", 8097) }, Array.Empty<int>());
        using var services = new RouterServices(new ListLogger(), new RouterOverrides { DataFolder = folder.Path, JellyfinPorts = () => ports });

        Assert.Same(ports, services.Mapper.JellyfinPorts());
        Assert.Same(ports, services.Probe.JellyfinPorts());
        Assert.Same(ports, services.JellyfinPorts());
    }
}
