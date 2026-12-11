using System.Diagnostics;
using System.Net;
using System.Text;
using Campground.Shared.Registry;
using Jellyfin.Plugin.Trailhead.Edge;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Jellyfin.Plugin.Trailhead.Tests.Edge;

/// <summary>The login throttle (T7): failures slow down, nobody is locked out, other users on one address go free, a success clears.</summary>
public sealed class LoginThrottleTests
{
    private static readonly IPAddress Home = IPAddress.Parse("198.51.100.7");
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero));

    private LoginThrottle Throttle(ThrottleOptions? options = null) => new(options ?? new ThrottleOptions(), _time);

    // One try: wait it out (on the fake clock), then finish it.
    private static TimeSpan Try(LoginThrottle throttle, FakeTimeProvider time, IPAddress from, string user, SignInOutcome outcome)
    {
        var ticket = throttle.Enter(from, user);
        Assert.False(ticket.IsRefused);
        time.Advance(ticket.Wait);
        ticket.Finish(outcome);
        return ticket.Wait;
    }

    [Fact]
    public void Failures_past_the_free_ones_wait_longer_each_time_up_to_the_ceiling()
    {
        var throttle = Throttle();

        var waits = Enumerable.Range(0, 10).Select(_ => Try(throttle, _time, Home, "alice", SignInOutcome.Failure).TotalSeconds).ToArray();

        Assert.Equal(new double[] { 0, 0, 0, 1, 2, 4, 8, 16, 30, 30 }, waits);
    }

    [Fact]
    public void Slowed_is_never_refused_one_try_at_a_time_and_the_right_password_still_gets_in()
    {
        var throttle = Throttle();
        for (var i = 0; i < 40; i++)
        {
            Try(throttle, _time, Home, "alice", SignInOutcome.Failure);
        }

        var ticket = throttle.Enter(Home, "alice");

        Assert.False(ticket.IsRefused);
        Assert.Equal(TimeSpan.FromSeconds(30), ticket.Wait);
    }

    [Fact]
    public void Another_user_on_the_same_address_isnt_slowed_by_someone_elses_failures()
    {
        var throttle = Throttle();
        for (var i = 0; i < 8; i++)
        {
            Try(throttle, _time, Home, "alice", SignInOutcome.Failure);
        }

        Assert.Equal(TimeSpan.Zero, throttle.Enter(Home, "bob").Wait);
    }

    [Fact]
    public void A_success_clears_that_pair()
    {
        var throttle = Throttle();
        for (var i = 0; i < 5; i++)
        {
            Try(throttle, _time, Home, "alice", SignInOutcome.Failure);
        }

        Try(throttle, _time, Home, "alice", SignInOutcome.Success);

        Assert.Equal(TimeSpan.Zero, Try(throttle, _time, Home, "alice", SignInOutcome.Failure));
    }

    [Fact]
    public void Names_are_compared_without_case_or_spaces()
    {
        var throttle = Throttle();
        for (var i = 0; i < 4; i++)
        {
            Try(throttle, _time, Home, i % 2 == 0 ? "Alice" : " alice ", SignInOutcome.Failure);
        }

        Assert.True(throttle.Enter(Home, "ALICE").Wait > TimeSpan.Zero);
    }

    [Fact]
    public void The_address_ceiling_slows_a_guesser_who_tries_many_names()
    {
        var throttle = Throttle(new ThrottleOptions { FreePerAddress = 5 });
        for (var i = 0; i < 5; i++)
        {
            Try(throttle, _time, Home, "user" + i, SignInOutcome.Failure);
        }

        Assert.True(throttle.Enter(Home, "brand-new-name").Wait > TimeSpan.Zero);
        Assert.Equal(TimeSpan.Zero, throttle.Enter(IPAddress.Parse("198.51.100.8"), "brand-new-name").Wait);
    }

    [Fact]
    public void An_IPv6_home_counts_as_one_by_its_64()
    {
        var throttle = Throttle();
        for (var i = 1; i <= 4; i++)
        {
            Try(throttle, _time, IPAddress.Parse("2001:db8:1:2::" + i), "alice", SignInOutcome.Failure);
        }

        Assert.True(throttle.Enter(IPAddress.Parse("2001:db8:1:2:ffff::9"), "alice").Wait > TimeSpan.Zero);
        Assert.Equal(TimeSpan.Zero, throttle.Enter(IPAddress.Parse("2001:db8:1:3::1"), "alice").Wait);
        Assert.Equal("2001:db8:1:2::/64", LoginThrottle.AddressKey(IPAddress.Parse("2001:db8:1:2:aaaa:bbbb:cccc:dddd")));
        Assert.Equal("198.51.100.7", LoginThrottle.AddressKey(IPAddress.Parse("::ffff:198.51.100.7")));
    }

    [Fact]
    public void Tries_in_flight_count_so_a_burst_cant_all_go_at_once_and_none_waits_past_the_ceiling()
    {
        var throttle = Throttle();
        for (var i = 0; i < 3; i++)
        {
            Try(throttle, _time, Home, "alice", SignInOutcome.Failure);
        }

        var burst = Enumerable.Range(0, 6).Select(_ => throttle.Enter(Home, "alice")).ToList();

        Assert.All(burst, t => Assert.False(t.IsRefused));
        Assert.Equal(new double[] { 1, 3, 7, 15, 30, 30 }, burst.Select(t => t.Wait.TotalSeconds).ToArray());
    }

    [Fact]
    public void A_busy_address_slows_a_new_name_but_never_refuses_it()
    {
        // A guesser on a shared (CGNAT) address: 21 failures over 21 names, then 16 tries kept in flight.
        var throttle = Throttle();
        for (var i = 1; i <= 21; i++)
        {
            Try(throttle, _time, Home, "n" + i, SignInOutcome.Failure);
        }

        var held = Enumerable.Range(1, 16).Select(i => throttle.Enter(Home, "g" + i)).ToList();
        Assert.All(held, t => Assert.False(t.IsRefused));

        var alice = throttle.Enter(Home, "alice");

        Assert.False(alice.IsRefused);
        Assert.True(alice.Wait <= TimeSpan.FromSeconds(30), "alice would wait " + alice.Wait);
    }

    [Fact]
    public void Past_the_total_cap_a_try_is_refused_and_one_finishing_makes_room()
    {
        var throttle = Throttle(new ThrottleOptions { MaxWaitingTotal = 3 });
        var held = Enumerable.Range(1, 3).Select(i => throttle.Enter(IPAddress.Parse("198.51.100." + i), "alice")).ToList();
        Assert.All(held, t => Assert.False(t.IsRefused));

        var fourth = throttle.Enter(IPAddress.Parse("203.0.113.9"), "bob");
        held[0].Finish(SignInOutcome.Neither);
        held[0].Finish(SignInOutcome.Neither);
        var fifth = throttle.Enter(IPAddress.Parse("203.0.113.9"), "bob");
        var sixth = throttle.Enter(IPAddress.Parse("203.0.113.10"), "carol");

        Assert.True(fourth.IsRefused);
        Assert.True(fourth.Wait >= TimeSpan.FromSeconds(1));
        Assert.False(fifth.IsRefused);
        Assert.True(sixth.IsRefused, "a ticket finished twice made room twice");
    }

    [Fact]
    public void A_try_that_was_neither_doesnt_count_as_a_failure()
    {
        var throttle = Throttle();
        for (var i = 0; i < 5; i++)
        {
            Try(throttle, _time, Home, "alice", SignInOutcome.Neither);
        }

        Assert.Equal(TimeSpan.Zero, throttle.Enter(Home, "alice").Wait);
    }

    [Fact]
    public void An_idle_key_is_forgotten()
    {
        var throttle = Throttle();
        for (var i = 0; i < 6; i++)
        {
            Try(throttle, _time, Home, "alice", SignInOutcome.Failure);
        }

        _time.Advance(TimeSpan.FromMinutes(31));

        Assert.Equal(TimeSpan.Zero, throttle.Enter(Home, "alice").Wait);
    }

    [Fact]
    public void At_the_key_cap_a_slowed_key_is_kept_and_a_quiet_one_goes()
    {
        var throttle = Throttle(new ThrottleOptions { MaxKeys = 2 });
        for (var i = 0; i < 4; i++)
        {
            Try(throttle, _time, Home, "alice", SignInOutcome.Failure);
        }

        Try(throttle, _time, Home, "bob", SignInOutcome.Neither);
        Try(throttle, _time, Home, "carol", SignInOutcome.Neither);

        Assert.True(throttle.Enter(Home, "alice").Wait > TimeSpan.Zero);
        Assert.Equal(2, throttle.PairCount);
    }

    [Theory]
    [InlineData("POST", "/Users/AuthenticateByName", "", "ByName")]
    [InlineData("POST", "/users/authenticatebyname/", "", "ByName")]
    [InlineData("POST", "/jf/Users/AuthenticateByName", "/jf", "ByName")]
    [InlineData("POST", "/Users/AuthenticateWithQuickConnect", "", "QuickConnect")]
    [InlineData("POST", "/Users/0f2c4a0e5b6d4c8f9a1b2c3d4e5f6a7b/Authenticate", "", "ById")]
    [InlineData("GET", "/Users/AuthenticateByName", "", "None")]
    [InlineData("POST", "/Users/Me", "", "None")]
    [InlineData("POST", "/QuickConnect/Initiate", "", "None")]
    [InlineData("POST", "/Users/ForgotPassword/Pin", "", "Pin")]
    [InlineData("POST", "/jf/users/forgotpassword/pin/", "/jf", "Pin")]
    [InlineData("POST", "/Users/ForgotPassword", "", "None")]
    [InlineData("GET", "/Users/ForgotPassword/Pin", "", "None")]
    public void The_routes_are_Jellyfins_sign_in_routes(string method, string path, string baseUrl, string expected)
    {
        Assert.Equal(expected, SignInRoutes.Match(method, path, baseUrl, out _).ToString());
    }

    [Fact]
    public void The_obsolete_id_route_keys_one_user_whatever_way_the_id_is_written()
    {
        // Jellyfin binds the id as a Guid (UserController.cs:178-186, v12.4), so all four forms are the same user.
        var forms = new[]
        {
            "0f2c4a0e5b6d4c8f9a1b2c3d4e5f6a7b",
            "0F2C4A0E-5B6D-4C8F-9A1B-2C3D4E5F6A7B",
            "{0f2c4a0e-5b6d-4c8f-9a1b-2c3d4e5f6a7b}",
            "(0f2c4a0e-5b6d-4c8f-9a1b-2c3d4e5f6a7b)",
        };

        var ids = forms.Select(f =>
        {
            Assert.Equal(SignInRoute.ById, SignInRoutes.Match("POST", "/Users/" + f + "/Authenticate", string.Empty, out var id));
            return id;
        }).ToList();

        Assert.All(ids, id => Assert.Equal("0f2c4a0e5b6d4c8f9a1b2c3d4e5f6a7b", id));
    }

    [Theory]
    [InlineData(200, "Success")]
    [InlineData(401, "Failure")]
    [InlineData(403, "Failure")]
    [InlineData(404, "Failure")]
    [InlineData(400, "Neither")]
    [InlineData(500, "Neither")]
    public void Jellyfins_answers_mean_what_they_mean(int status, string expected)
    {
        Assert.Equal(expected, SignInRoutes.Outcome(status).ToString());
    }
}

/// <summary>The throttle in Edge's real pipeline, against a stand-in Jellyfin that says 401 to a wrong password.</summary>
[Collection(RegistryCollection.Name)]
public sealed class LoginThrottlePipelineTests : IAsyncLifetime
{
    private static readonly TimeSpan Step = TimeSpan.FromMilliseconds(400);
    private EdgeRig _rig = null!;

    public async Task InitializeAsync()
    {
        _rig = await EdgeRig.StartAsync();
        await _rig.StartEdgeAsync(_rig.Options(throttle: new ThrottleOptions { FreePerPair = 2, FirstDelay = Step, MaxDelay = TimeSpan.FromSeconds(2) }));
        Assert.True(_rig.Service!.Gate.IsOpen, _rig.Service.Gate.Reason);
    }

    public async Task DisposeAsync()
    {
        await _rig.DisposeAsync();
        CampgroundLifetime.ResetForTests();
    }

    private async Task<(HttpResponseMessage Response, TimeSpan Took)> SignInAsync(EdgeClient client, string user, string pw)
    {
        var clock = Stopwatch.StartNew();
        var response = await client.Http.PostAsync("Users/AuthenticateByName", new StringContent("{\"Username\":\"" + user + "\",\"Pw\":\"" + pw + "\"}", Encoding.UTF8, "application/json"));
        return (response, clock.Elapsed);
    }

    [Fact]
    public async Task Failures_slow_down_other_users_go_straight_through_and_a_success_clears()
    {
        using var client = _rig.Client("127.0.0.7");
        for (var i = 0; i < 2; i++)
        {
            var (r, _) = await SignInAsync(client, "alice", "wrong");
            Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
        }

        // Two free failures, then each next try waits: Step, then twice that.
        var (third, slow) = await SignInAsync(client, "alice", "wrong");
        var (bob, bobTook) = await SignInAsync(client, "bob", "wrong");
        var (right, slower) = await SignInAsync(client, "alice", "right");
        var (afterSuccess, afterTook) = await SignInAsync(client, "alice", "wrong");

        Assert.Equal(HttpStatusCode.Unauthorized, third.StatusCode);
        Assert.True(slow >= Step - TimeSpan.FromMilliseconds(50), "the third try waited only " + slow);
        Assert.True(bobTook < Step, "bob waited " + bobTook);
        Assert.Equal(HttpStatusCode.OK, right.StatusCode);
        Assert.True(slower >= (2 * Step) - TimeSpan.FromMilliseconds(50), "the fourth try waited only " + slower);
        Assert.True(afterTook < Step, "after a success alice still waited " + afterTook);
        Assert.Equal(6, _rig.Jellyfin.SignIns);

        // The body still reached Jellyfin whole after Edge read the name from it.
        Assert.Equal(HttpStatusCode.Unauthorized, afterSuccess.StatusCode);
    }

    [Fact]
    public async Task Decoy_names_before_the_real_one_dont_give_each_try_a_fresh_key()
    {
        // Jellyfin's binder takes the last "username" (System.Text.Json, case-insensitive); Edge must not key on a decoy.
        using var client = _rig.Client("127.0.0.8");
        var took = new List<TimeSpan>();
        for (var i = 1; i <= 4; i++)
        {
            var body = "{\"Username\":\"decoy" + i + "\",\"Pw\":\"wrong\",\"username\":\"admin\"}";
            var clock = Stopwatch.StartNew();
            var r = await client.Http.PostAsync("Users/AuthenticateByName", new StringContent(body, Encoding.UTF8, "application/json"));
            took.Add(clock.Elapsed);
            Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
        }

        // Two free failures, then each try waits.
        Assert.True(took[2] >= Step - TimeSpan.FromMilliseconds(50), "the third try waited only " + took[2]);
        Assert.True(took[3] >= Step - TimeSpan.FromMilliseconds(50), "the fourth try waited only " + took[3]);
    }

    [Fact]
    public async Task A_refusal_still_counts_when_the_client_drops_while_it_is_copied()
    {
        var from = IPAddress.Parse("127.0.0.9");
        var client = _rig.Client(from.ToString());
        using (var request = new HttpRequestMessage(HttpMethod.Post, "Users/AuthenticateByName") { Content = new StringContent("{\"Username\":\"victim\",\"Pw\":\"stall\"}", Encoding.UTF8, "application/json") })
        using (var response = await client.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        // Gone mid-body: the connection is closed under the copy.
        client.Dispose();

        var clock = Stopwatch.StartNew();
        while (_rig.Service!.Throttle.FailuresFor(from, "victim") == 0 && clock.Elapsed < TimeSpan.FromSeconds(15))
        {
            await Task.Delay(50);
        }

        Assert.Equal(1, _rig.Service.Throttle.FailuresFor(from, "victim"));
    }
}
