using Jellyfin.Plugin.Trailhead.Router;
using Jellyfin.Plugin.Trailhead.TestSupport;
using Xunit;

namespace Jellyfin.Plugin.Trailhead.Tests.Router;

/// <summary>
/// Once a release was asked for, a forward is only ever released (security review 1 #4, M6 #5), and an add the router
/// accepted but won't show is never left on the router without a record (review 1 #6).
/// </summary>
public sealed class StillToCloseTests
{
    [Fact]
    public async Task After_a_remove_with_the_router_missing_a_lost_forward_is_not_added_again()
    {
        await using var rig = await RouterRig.StartAsync();
        await rig.Mapper.MapAsync(443, 8443, "TCP", CancellationToken.None);
        rig.Igd.Mode = SsdpMode.Silent;
        var removed = Assert.Single(await rig.Mapper.ReleaseAsync(null, CancellationToken.None));
        rig.Igd.Mode = SsdpMode.All;
        rig.Igd.Restart();
        var adds = rig.Igd.Adds;

        await rig.Mapper.RenewAsync(CancellationToken.None);

        Assert.Equal(ForwardOutcome.RouterMissing, removed.Outcome);
        Assert.Equal(adds, rig.Igd.Adds);
        Assert.Empty(rig.Igd.Mappings);
    }

    [Fact]
    public async Task After_a_remove_with_the_router_missing_the_lease_run_releases_the_forward()
    {
        await using var rig = await RouterRig.StartAsync();
        rig.Igd.RefusePermanentWith = UpnpCodes.OnlyPermanentLeases;
        await rig.Mapper.MapAsync(443, 8443, "TCP", CancellationToken.None);
        rig.Igd.Mode = SsdpMode.Silent;
        await rig.Mapper.ReleaseAsync(null, CancellationToken.None);
        rig.Igd.Mode = SsdpMode.All;
        rig.Time.Advance(TimeSpan.FromDays(5)); // a lease that would have been renewed by now
        var adds = rig.Igd.Adds;

        var report = Assert.Single(await rig.Mapper.RenewAsync(CancellationToken.None));

        Assert.Equal(ForwardOutcome.Released, report.Outcome);
        Assert.Equal(adds, rig.Igd.Adds);
        Assert.Empty(rig.Igd.Mappings);
        Assert.Empty(rig.Store.Load());
    }

    [Fact]
    public async Task A_plugin_forward_left_by_remove_is_never_renewed()
    {
        await using var rig = await RouterRig.StartAsync();
        await rig.Mapper.MapAsync(5000, 5000, "UDP", CancellationToken.None, owner: "plugin.example");
        rig.Igd.Mode = SsdpMode.Silent;
        await rig.Mapper.ReleaseAsync(null, CancellationToken.None);
        rig.Igd.Mode = SsdpMode.All;
        rig.Igd.Forget(5000, "UDP");
        var adds = rig.Igd.Adds;

        await rig.Mapper.RenewAsync(CancellationToken.None);

        Assert.Equal(adds, rig.Igd.Adds);
        Assert.Empty(rig.Igd.Mappings);
    }

    [Fact]
    public async Task A_forward_still_to_close_is_kept_until_the_router_lets_it_go_and_shown_as_closing()
    {
        await using var rig = await RouterRig.StartAsync();
        await rig.Mapper.MapAsync(443, 8443, "TCP", CancellationToken.None);
        rig.Igd.Mode = SsdpMode.Silent;
        await rig.Mapper.ReleaseAsync(null, CancellationToken.None);

        Assert.Equal(ForwardStates.Closing, Assert.Single(rig.Store.Load()).State);

        rig.Igd.Mode = SsdpMode.All;
        var report = Assert.Single(await rig.Mapper.ReleaseLeftAsync(CancellationToken.None));
        Assert.Equal(ForwardOutcome.Released, report.Outcome);
        Assert.Empty(rig.Store.Load());
    }

    [Fact]
    public async Task Setting_up_again_after_remove_maps_and_renews_normally()
    {
        await using var rig = await RouterRig.StartAsync();
        await rig.Mapper.MapAsync(443, 8443, "TCP", CancellationToken.None);
        rig.Igd.Mode = SsdpMode.Silent;
        await rig.Mapper.ReleaseAsync(null, CancellationToken.None);
        rig.Igd.Mode = SsdpMode.All;

        var again = await rig.Mapper.MapAsync(443, 8443, "TCP", CancellationToken.None);
        rig.Igd.Restart();
        var renew = Assert.Single(await rig.Mapper.RenewAsync(CancellationToken.None));

        Assert.Equal(MapOutcome.Mapped, again.Outcome);
        Assert.Equal(ForwardOutcome.Readded, renew.Outcome);
        Assert.Equal(ForwardStates.Active, Assert.Single(rig.Store.Load()).State);
        Assert.Single(rig.Igd.Mappings);
    }

    [Fact]
    public async Task An_accepted_add_the_router_wont_read_back_is_deleted_before_the_record_goes()
    {
        await using var rig = await RouterRig.StartAsync();
        rig.Igd.SingleReadsEmpty = true;

        var result = await rig.Mapper.MapAsync(443, 8443, "TCP", CancellationToken.None, owner: RouterMapper.TrailheadOwner);

        Assert.Equal(MapOutcome.NotConfirmed, result.Outcome);
        Assert.True(rig.Igd.Deletes > 0);
        Assert.Empty(rig.Igd.Mappings);
        Assert.Empty(rig.Store.Load());
    }

    [Fact]
    public async Task A_plugin_port_the_router_wont_read_back_is_deleted_too()
    {
        await using var rig = await RouterRig.StartAsync();
        rig.Igd.SingleReadsEmpty = true;

        var result = await rig.Mapper.MapAsync(5000, 5000, "UDP", CancellationToken.None, owner: "plugin.example");

        Assert.Equal(MapOutcome.NotConfirmed, result.Outcome);
        Assert.Empty(rig.Igd.Mappings);
        Assert.Empty(rig.Store.Load());
    }

    [Fact]
    public async Task An_accepted_add_that_cant_be_read_back_or_deleted_stays_recorded_and_is_never_renewed()
    {
        await using var rig = await RouterRig.StartAsync();
        rig.Igd.SingleReadsEmpty = true;
        rig.Igd.DeleteRefusedWith = 501;

        await rig.Mapper.MapAsync(443, 8443, "TCP", CancellationToken.None);
        var record = Assert.Single(rig.Store.Load());
        var adds = rig.Igd.Adds;
        await rig.Mapper.RenewAsync(CancellationToken.None);

        Assert.Single(rig.Igd.Mappings);
        Assert.Equal(443, record.ExternalPort);
        Assert.Equal(adds, rig.Igd.Adds);
        Assert.Single(rig.Store.Load());

        // Once the router takes deletes again, the lease run deletes it by port, though its read still shows nothing.
        rig.Igd.DeleteRefusedWith = null;
        await rig.Mapper.RenewAsync(CancellationToken.None);
        Assert.Empty(rig.Igd.Mappings);
        Assert.Empty(rig.Store.Load());
    }
}
