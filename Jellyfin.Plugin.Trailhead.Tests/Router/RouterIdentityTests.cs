using System.Net;
using Jellyfin.Plugin.Trailhead.Router;
using Jellyfin.Plugin.Trailhead.TestSupport;
using Xunit;

namespace Jellyfin.Plugin.Trailhead.Tests.Router;

/// <summary>
/// A forward belongs to the router it was made on (security review 1 #3). Two fake IGDs on the LAN: the forward is made
/// on A, then B answers the search. Nothing is renewed, released or closed on B, and nothing is forgotten on B's word.
/// </summary>
public sealed class RouterIdentityTests
{
    [Fact]
    public async Task Release_when_another_router_answers_keeps_the_record_and_deletes_nothing()
    {
        await using var two = await TwoRouters.StartAsync();
        await two.Mapper.MapAsync(443, 8443, "TCP", CancellationToken.None);
        two.Answering = two.B;

        var report = Assert.Single(await two.Mapper.ReleaseAsync(null, CancellationToken.None));

        Assert.Equal("OtherRouter", report.Outcome.ToString());
        Assert.True(report.Fault);
        Assert.Single(two.Rig.Store.Load());
        Assert.Equal(0, two.B.Igd.Deletes);
        Assert.Single(two.Rig.Igd.Mappings);
    }

    [Fact]
    public async Task Renew_when_another_router_answers_adds_nothing_there()
    {
        await using var two = await TwoRouters.StartAsync();
        await two.Mapper.MapAsync(443, 8443, "TCP", CancellationToken.None);
        two.Answering = two.B;

        var report = Assert.Single(await two.Mapper.RenewAsync(CancellationToken.None));

        Assert.Equal("OtherRouter", report.Outcome.ToString());
        Assert.Equal(0, two.B.Igd.Adds);
        Assert.Empty(two.B.Igd.Mappings);
        Assert.Single(two.Rig.Store.Load());
    }

    [Fact]
    public async Task Back_on_its_own_router_the_forward_is_released_there()
    {
        await using var two = await TwoRouters.StartAsync();
        await two.Mapper.MapAsync(443, 8443, "TCP", CancellationToken.None);
        two.Answering = two.B;
        await two.Mapper.ReleaseAsync(null, CancellationToken.None);
        two.Answering = two.A;

        var report = Assert.Single(await two.Mapper.RenewAsync(CancellationToken.None));

        Assert.Equal(ForwardOutcome.Released, report.Outcome);
        Assert.Empty(two.Rig.Igd.Mappings);
        Assert.Empty(two.Rig.Store.Load());
    }

    [Fact]
    public async Task A_plugin_forward_is_tied_to_its_router_too()
    {
        await using var two = await TwoRouters.StartAsync();
        await two.Mapper.MapAsync(5000, 5000, "UDP", CancellationToken.None, owner: "plugin.example");
        two.Answering = two.B;

        var renew = Assert.Single(await two.Mapper.RenewAsync(CancellationToken.None));
        var release = Assert.Single(await two.Mapper.ReleaseAsync(null, CancellationToken.None));

        Assert.Equal("OtherRouter", renew.Outcome.ToString());
        Assert.Equal("OtherRouter", release.Outcome.ToString());
        Assert.Equal(0, two.B.Igd.Adds);
        Assert.Single(two.Rig.Store.Load());
    }

    [Fact]
    public async Task Setup_on_a_new_router_keeps_the_old_routers_forward_as_still_to_close()
    {
        await using var two = await TwoRouters.StartAsync();
        await two.Mapper.MapAsync(443, 8443, "TCP", CancellationToken.None);
        two.Answering = two.B;

        var result = await two.Mapper.MapAsync(443, 8443, "TCP", CancellationToken.None);

        Assert.Equal(MapOutcome.Mapped, result.Outcome);
        var records = two.Rig.Store.Load();
        Assert.Equal(2, records.Count);
        Assert.Contains(records, r => r.State == ForwardStates.Closing && r.Router == two.A.Identity);
        Assert.Contains(records, r => r.State == ForwardStates.Active && r.Router == two.B.Identity);

        // The lease run on B keeps B's and leaves A's alone; nothing of A's is forgotten.
        var reports = await two.Mapper.RenewAsync(CancellationToken.None);
        Assert.Contains(reports, r => r.Outcome == ForwardOutcome.OtherRouter);
        Assert.Contains(reports, r => r.Outcome == ForwardOutcome.Ok);
        Assert.Single(two.Rig.Igd.Mappings);
    }

    [Fact]
    public async Task Close_these_against_another_router_deletes_nothing()
    {
        await using var two = await TwoRouters.StartAsync();
        two.Rig.Igd.Seed(8096, 8096, RouterRig.Lan, "Jellyfin");
        two.B.Igd.Seed(8096, 8096, RouterRig.Lan, "Jellyfin");
        var listedOnA = new OldForward(8096, "TCP", 8096, two.A.Identity);
        two.Answering = two.B;

        var result = Assert.Single(await two.Mapper.CloseOldForwardsAsync(new[] { listedOnA }, CancellationToken.None));

        Assert.Equal(OldForwardOutcomes.OtherRouter, result.Outcome);
        Assert.Equal(0, two.B.Igd.Deletes);
        Assert.Single(two.B.Igd.Mappings);
    }

    [Fact]
    public async Task Close_these_on_the_router_it_was_listed_from_still_closes()
    {
        await using var two = await TwoRouters.StartAsync();
        two.Rig.Igd.Seed(8096, 8096, RouterRig.Lan, "Jellyfin");

        var result = Assert.Single(await two.Mapper.CloseOldForwardsAsync(new[] { new OldForward(8096, "TCP", 8096, two.A.Identity) }, CancellationToken.None));

        Assert.Equal(OldForwardOutcomes.Closed, result.Outcome);
        Assert.Empty(two.Rig.Igd.Mappings);
    }

    [Fact]
    public async Task A_record_from_before_the_router_was_kept_adopts_the_router_that_holds_it()
    {
        await using var two = await TwoRouters.StartAsync();
        two.Rig.Igd.Seed(443, 8443, RouterRig.Lan, IgdClient.Description);
        two.Rig.Store.Put(Legacy());

        var report = Assert.Single(await two.Mapper.RenewAsync(CancellationToken.None));

        Assert.Equal(ForwardOutcome.Ok, report.Outcome);
        Assert.Equal(two.A.Identity, Assert.Single(two.Rig.Store.Load()).Router);
    }

    [Fact]
    public async Task A_record_from_before_the_router_was_kept_is_never_added_on_a_device_that_holds_nothing()
    {
        await using var two = await TwoRouters.StartAsync();
        two.Rig.Store.Put(Legacy());
        two.Answering = two.B;

        var renew = Assert.Single(await two.Mapper.RenewAsync(CancellationToken.None));
        var release = Assert.Single(await two.Mapper.ReleaseAsync(null, CancellationToken.None));

        Assert.Equal("OtherRouter", renew.Outcome.ToString());
        Assert.Equal("OtherRouter", release.Outcome.ToString());
        Assert.Equal(0, two.B.Igd.Adds);
        Assert.Single(two.Rig.Store.Load());
    }

    [Fact]
    public async Task The_search_prefers_the_os_gateway_over_a_device_that_answers_first()
    {
        // B answers at once from 127.0.0.2; A, the gateway, a moment later. The old search stopped at B.
        await using var a = await FakeIgd.StartAsync();
        await using var b = await FakeIgd.StartAsync(IPAddress.Parse("127.0.0.2"), IPAddress.Parse("127.0.0.2"));
        a.AnswerDelay = TimeSpan.FromMilliseconds(250);
        using var http = new HttpClient();
        var plan = new SearchPlan(IPAddress.Loopback, new[] { b.Ssdp, a.Ssdp }, new[] { IPAddress.Loopback });
        var finder = new RouterFinder(http, () => new[] { plan }, TimeSpan.FromMilliseconds(1500));

        var found = await finder.FindAsync(CancellationToken.None);

        Assert.Equal(RouterStatus.Found, found.Status);
        Assert.Equal(IPAddress.Loopback, found.Device!.Address);
        Assert.Equal(a.Udn, found.Device.Udn);
    }

    [Fact]
    public async Task The_identity_is_the_udn_and_survives_a_router_restart()
    {
        await using var rig = await RouterRig.StartAsync();
        var before = (await rig.Finder.FindAsync(CancellationToken.None)).Device!;
        rig.Igd.Restart();
        var after = (await rig.Finder.FindAsync(CancellationToken.None)).Device!;

        Assert.NotEqual(before.Service.ControlUrl, after.Service.ControlUrl);
        Assert.Equal(rig.Igd.Udn, before.Identity);
        Assert.Equal(before.Identity, after.Identity);
    }

    [Fact]
    public async Task Without_a_udn_the_identity_is_the_address_and_control_url()
    {
        await using var rig = await RouterRig.StartAsync();
        rig.Igd.Udn = string.Empty;

        var device = (await rig.Finder.FindAsync(CancellationToken.None)).Device!;

        Assert.Equal("127.0.0.1 " + device.Service.ControlUrl.AbsoluteUri, device.Identity);
    }

    private static ForwardRecord Legacy()
        => new("legacy1", RouterMapper.TrailheadOwner, "TCP", 443, 8443, RouterRig.Lan, ForwardStates.Active, 0, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);

    /// <summary>A rig whose mapper's finder can be pointed at router A (the rig's own) or router B.</summary>
    private sealed class TwoRouters : IAsyncDisposable, IRouterFinder
    {
        private TwoRouters(RouterRig rig, FakeIgd b)
        {
            Rig = rig;
            A = new Side(rig.Igd, rig.Finder);
            B = new Side(b, new RouterFinder(rig.Http, () => new[] { b.Plan }, TimeSpan.FromMilliseconds(700)));
            b.Clock = () => rig.Time.GetUtcNow();
            Answering = A;
            Mapper = new RouterMapper(this, _ => rig.LanAddress, s => new IgdClient(rig.Http, s), rig.Store, rig.Time, new SemaphoreSlim(1, 1), rig.Log);
        }

        internal RouterRig Rig { get; }

        internal Side A { get; }

        internal Side B { get; }

        internal Side Answering { get; set; }

        internal RouterMapper Mapper { get; }

        internal static async Task<TwoRouters> StartAsync()
            => new(await RouterRig.StartAsync(), await FakeIgd.StartAsync());

        public Task<RouterSearchResult> FindAsync(CancellationToken ct) => Answering.Finder.FindAsync(ct);

        public async ValueTask DisposeAsync()
        {
            await B.Igd.DisposeAsync();
            await Rig.DisposeAsync();
        }

        internal sealed record Side(FakeIgd Igd, RouterFinder Finder)
        {
            internal string Identity => Igd.Udn;
        }
    }
}
