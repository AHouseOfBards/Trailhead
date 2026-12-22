using System.Collections.Concurrent;
using Jellyfin.Plugin.Trailhead.Health;
using Jellyfin.Plugin.Trailhead.Tests.Acme;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Jellyfin.Plugin.Trailhead.Tests.Health;

/// <summary>GitHub's latest-release route on a real Kestrel, answering what the test sets.</summary>
internal sealed class FakeGitHub : IAsyncDisposable
{
    private readonly WebApplication _app;

    private FakeGitHub(WebApplication app, Uri api)
    {
        _app = app;
        Api = api;
    }

    internal Uri Api { get; }

    internal ConcurrentQueue<string> Agents { get; } = new();

    internal int Calls => Agents.Count;

    internal int Status { get; set; } = 200;

    internal string Body { get; set; } = Release("v12.5.0");

    internal static string Release(string tag, bool prerelease = false, bool draft = false, string url = "https://github.com/jellyfin/jellyfin/releases/tag/v12.5.0")
        => "{\"tag_name\":\"" + tag + "\",\"prerelease\":" + (prerelease ? "true" : "false") + ",\"draft\":" + (draft ? "true" : "false") + ",\"html_url\":\"" + url + "\"}";

    internal static async Task<FakeGitHub> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        FakeGitHub? fake = null;
        app.Run(async ctx =>
        {
            fake!.Agents.Enqueue(ctx.Request.Headers.UserAgent.ToString());
            ctx.Response.StatusCode = fake.Status;
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync(fake.Body);
        });
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        fake = new FakeGitHub(app, new Uri(address.TrimEnd('/') + "/repos/jellyfin/jellyfin/releases/latest"));
        return fake;
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}

public sealed class UpdateCheckTests : IAsyncLifetime
{
    private readonly TempFolder _folder = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 11, 12, 0, 0, TimeSpan.Zero));
    private readonly HttpClient _http = new();
    private FakeGitHub _github = null!;

    private bool Allowed { get; set; } = true;

    private bool InDocker { get; set; }

    private Version Running { get; set; } = new(12, 4, 0);

    public async Task InitializeAsync() => _github = await FakeGitHub.StartAsync();

    public async Task DisposeAsync()
    {
        await _github.DisposeAsync();
        _http.Dispose();
        _folder.Dispose();
    }

    private UpdateCheck Make() => new(_folder.File("update-check.json"), () => Running, () => Allowed, () => InDocker, new ListLogger(), _http, _github.Api, _time);

    [Fact]
    public async Task A_newer_release_is_newer_with_GitHubs_link_and_Trailhead_names_itself()
    {
        using var check = Make();

        var status = await check.RunAsync(CancellationToken.None);

        Assert.True(status.Newer);
        Assert.Equal("12.5.0", status.Latest);
        Assert.Equal("12.4.0", status.Running);
        Assert.Equal("https://github.com/jellyfin/jellyfin/releases/tag/v12.5.0", status.ReleaseUrl);
        Assert.Null(status.DockerImage);
        Assert.StartsWith("Trailhead/", Assert.Single(_github.Agents), StringComparison.Ordinal);
    }

    [Fact]
    public async Task GitHub_is_asked_at_most_once_a_day_and_the_answer_survives_a_restart()
    {
        using (var first = Make())
        {
            await first.RunAsync(CancellationToken.None);
            _time.Advance(TimeSpan.FromMinutes(10));
            await first.RunAsync(CancellationToken.None);
        }

        using var again = Make();
        _time.Advance(TimeSpan.FromHours(5));
        Assert.True((await again.RunAsync(CancellationToken.None)).Newer);
        Assert.Equal(1, _github.Calls);

        _time.Advance(UpdateCheck.Every);
        await again.RunAsync(CancellationToken.None);
        Assert.Equal(2, _github.Calls);
    }

    [Fact]
    public async Task Opted_out_nothing_is_asked_and_nothing_is_shown()
    {
        Allowed = false;
        using var check = Make();

        var status = await check.RunAsync(CancellationToken.None);

        Assert.Equal(0, _github.Calls);
        Assert.False(status.Enabled);
        Assert.False(status.Newer);
        Assert.Null(status.Latest);
    }

    [Fact]
    public async Task The_same_version_or_an_older_one_is_not_newer()
    {
        _github.Body = FakeGitHub.Release("v12.4.0");
        using var check = Make();

        Assert.False((await check.RunAsync(CancellationToken.None)).Newer);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Prereleases_and_drafts_are_ignored(bool prerelease, bool draft)
    {
        _github.Body = FakeGitHub.Release("v13.0.0", prerelease, draft);
        using var check = Make();

        var status = await check.RunAsync(CancellationToken.None);

        Assert.False(status.Newer);
        Assert.Null(status.Latest);
    }

    [Fact]
    public async Task In_Docker_the_image_to_pull_is_given()
    {
        InDocker = true;
        using var check = Make();

        Assert.Equal("jellyfin/jellyfin:12.5.0", (await check.RunAsync(CancellationToken.None)).DockerImage);
    }

    [Theory]
    [InlineData("http://github.com/jellyfin/jellyfin/releases/tag/v12.5.0")]
    [InlineData("https://evil.example/jellyfin")]
    [InlineData("javascript:alert(1)")]
    public async Task Only_an_https_github_link_is_passed_on(string url)
    {
        _github.Body = FakeGitHub.Release("v12.5.0", url: url);
        using var check = Make();

        var status = await check.RunAsync(CancellationToken.None);

        Assert.True(status.Newer);
        Assert.Null(status.ReleaseUrl);
    }

    [Theory]
    [InlineData(500, "{}")]
    [InlineData(200, "not json")]
    [InlineData(200, "")]
    [InlineData(200, "{\"tag_name\":\"v12.5.0-rc1\"}")]
    [InlineData(200, "{\"tag_name\":\"<b>12</b>\"}")]
    public async Task A_bad_or_empty_answer_is_quiet_and_never_newer(int code, string body)
    {
        _github.Status = code;
        _github.Body = body;
        using var check = Make();

        var status = await check.RunAsync(CancellationToken.None);

        Assert.False(status.Newer);
        Assert.Null(status.Latest);
    }

    [Fact]
    public async Task Offline_it_is_quiet_and_tries_again_no_sooner_than_an_hour()
    {
        await _github.DisposeAsync();
        using var check = new UpdateCheck(_folder.File("update-check.json"), () => Running, () => Allowed, () => InDocker, new ListLogger(), _http, _github.Api, _time);

        var status = await check.RunAsync(CancellationToken.None);
        Assert.False(status.Newer);

        // Back online: ten minutes later it doesn't ask yet; an hour later it does.
        _github = await FakeGitHub.StartAsync();
        using var later = new UpdateCheck(_folder.File("update-check.json"), () => Running, () => Allowed, () => InDocker, new ListLogger(), _http, _github.Api, _time);
        _time.Advance(TimeSpan.FromMinutes(10));
        await later.RunAsync(CancellationToken.None);
        Assert.Equal(0, _github.Calls);

        _time.Advance(TimeSpan.FromHours(1));
        Assert.True((await later.RunAsync(CancellationToken.None)).Newer);
        Assert.Equal(1, _github.Calls);
    }
}
