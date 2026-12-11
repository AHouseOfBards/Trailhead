using Jellyfin.Plugin.Trailhead.Dns;
using Jellyfin.Plugin.Trailhead.Network;
using Jellyfin.Plugin.Trailhead.Router;
using Jellyfin.Plugin.Trailhead.Settings;
using Jellyfin.Plugin.Trailhead.Tests.Acme;
using Jellyfin.Plugin.Trailhead.TestSupport;
using Jellyfin.Plugin.Trailhead.Wizard;
using MediaBrowser.Common.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Trailhead.Tests.Wizard;

/// <summary>Remove (T11) after a real run: the order of the parts, the keep-list, the name rule, partial failure.</summary>
public sealed class RemoverTests
{
    private sealed class Calls
    {
        internal List<string> Order { get; } = new();

        internal List<string> NamesDeleted { get; } = new();

        internal bool FirewallThrows { get; set; }

        internal bool CertificateThere { get; set; } = true;

        internal string? HostnameAtDelete { get; set; }
    }

    private static Remover Make(RunnerRig rig, Calls calls, SemaphoreSlim? dnsLock = null)
        => new(
            new RemoveEnvironment
            {
                DnsLock = dnsLock,
                Config = () => rig.Config,
                UpdateConfig = change => change(rig.Config),
                Journal = rig.Network.Journal,
                Progress = rig.Progress,
                Forwards = () => rig.Router.Store.Load(),
                ReleaseForwards = async ct =>
                {
                    calls.Order.Add("router");
                    return await rig.Router.Mapper.ReleaseAsync(null, ct);
                },
                FirewallRules = () => Array.Empty<FirewallRecord>(),
                CloseFirewall = _ =>
                {
                    calls.Order.Add("firewall");
                    return calls.FirewallThrows
                        ? throw new InvalidOperationException("netsh broke")
                        : Task.FromResult<IReadOnlyList<FirewallResult>>(new[] { new FirewallResult(FirewallOutcome.Removed, "Trailhead edge") });
                },
                RestoreSettings = async (ids, ct) =>
                {
                    calls.Order.Add("settings");
                    return await rig.Network.Network.RestoreAsync(ids, false, ct);
                },
                PublishedUrls = rig.Network.Network.PublishedUrls,
                StopEdge = _ =>
                {
                    calls.Order.Add("listener");
                    return Task.CompletedTask;
                },
                DeleteName = (_, name, _) =>
                {
                    calls.HostnameAtDelete = rig.Config.Hostname;
                    calls.Order.Add("name");
                    calls.NamesDeleted.Add(name);
                    return Task.FromResult(NameDeleteOutcomes.Deleted);
                },
                HasCertificate = () => calls.CertificateThere,
                DeleteCertificate = () =>
                {
                    calls.Order.Add("certificate");
                    calls.CertificateThere = false;
                },
                Restart = rig.Restart,
            },
            rig.Log);

    private static async Task<(RunnerRig Rig, string OriginalXml)> SetUpAsync()
    {
        var rig = await RunnerRig.StartAsync();
        var original = File.ReadAllText(rig.Network.Config.NetworkFile);
        rig.Outside.ByPort[443] = Jellyfin.Plugin.Trailhead.Health.OutsideState.Working;
        await rig.RunThroughAsync();
        Assert.Single(rig.Router.Igd.Mappings);
        return (rig, original);
    }

    [Fact]
    public async Task Remove_takes_the_router_forward_away_before_Jellyfins_trust_and_puts_everything_back()
    {
        var (rig, original) = await SetUpAsync();
        await using var _ = rig;
        rig.Config.NameCreatedByTrailhead = RunnerRig.Host;
        var calls = new Calls();
        var restartsBefore = rig.Restart.Count;

        var parts = await Make(rig, calls).RunAsync(Array.Empty<string>(), deleteCertificate: true, restart: true, CancellationToken.None);

        Assert.Equal(new[] { "router", "firewall", "settings", "listener", "name", "certificate" }, calls.Order);
        Assert.Empty(rig.Router.Igd.Mappings);
        Assert.Empty(rig.Router.Store.Load());
        Assert.Equal(original, File.ReadAllText(rig.Network.Config.NetworkFile));
        Assert.Empty(rig.Network.Journal.Entries());
        Assert.Equal(new[] { RunnerRig.Host }, calls.NamesDeleted);
        Assert.Equal(restartsBefore + 1, rig.Restart.Count);
        Assert.Equal(string.Empty, rig.Config.Hostname);
        Assert.Equal(string.Empty, rig.Config.DynuKey);
        Assert.False(rig.Progress.Read().Started);
        Assert.All(parts, p => Assert.Contains(p.Outcome, new[] { PartOutcomes.Done, PartOutcomes.Nothing }));
    }

    [Fact]
    public async Task A_name_the_admin_made_is_never_deleted()
    {
        var (rig, _) = await SetUpAsync();
        await using var __ = rig;
        rig.Config.NameCreatedByTrailhead = string.Empty;
        var calls = new Calls();

        var parts = await Make(rig, calls).RunAsync(Array.Empty<string>(), true, true, CancellationToken.None);

        Assert.Empty(calls.NamesDeleted);
        Assert.Equal(PartOutcomes.NotOurs, parts.Single(p => p.Part == RemoveParts.Name).Outcome);
    }

    [Fact]
    public async Task A_setting_on_the_keep_list_stays_as_it_is_and_leaves_the_journal()
    {
        var (rig, _) = await SetUpAsync();
        await using var __ = rig;
        var published = rig.Network.Journal.Find(JournalKinds.JellyfinSetting, NetworkKeys.PublishedServerUri)!;
        var calls = new Calls();

        var parts = await Make(rig, calls).RunAsync(new[] { published.Id }, true, true, CancellationToken.None);

        var xml = rig.Network.Config.ReadFile();
        Assert.Contains("external=https://" + RunnerRig.Host, xml.PublishedServerUriBySubnet);
        Assert.DoesNotContain("127.0.0.1", xml.KnownProxies);
        Assert.Empty(rig.Network.Journal.Entries());
        Assert.Contains(parts.Single(p => p.Part == RemoveParts.Settings).Items, i => i.Id == published.Id && i.Outcome == PartOutcomes.Kept);
    }

    [Fact]
    public async Task Trailheads_name_is_not_deleted_while_Jellyfin_still_publishes_a_url_on_it()
    {
        var (rig, _) = await SetUpAsync();
        await using var __ = rig;
        rig.Config.NameCreatedByTrailhead = RunnerRig.Host;
        var published = rig.Network.Journal.Find(JournalKinds.JellyfinSetting, NetworkKeys.PublishedServerUri)!;
        var calls = new Calls();

        // Kept: Jellyfin goes on sending clients to https://<name>. Deleting the name would free it for anyone to claim.
        var parts = await Make(rig, calls).RunAsync(new[] { published.Id }, true, true, CancellationToken.None);

        Assert.Contains("external=https://" + RunnerRig.Host, rig.Network.Config.ReadFile().PublishedServerUriBySubnet);
        Assert.Empty(calls.NamesDeleted);
        var name = parts.Single(p => p.Part == RemoveParts.Name);
        Assert.Equal(PartOutcomes.Kept, name.Outcome);
        Assert.Equal(RunnerRig.Host, rig.Config.NameCreatedByTrailhead);

        // Once the URL is gone, the next Remove deletes it.
        var xml = rig.Network.Config.ReadFile();
        xml.PublishedServerUriBySubnet = Array.Empty<string>();
        rig.Network.Config.SaveConfiguration("network", xml);
        await Make(rig, calls).RunAsync(Array.Empty<string>(), true, true, CancellationToken.None);
        Assert.Equal(new[] { RunnerRig.Host }, calls.NamesDeleted);
    }

    [Fact]
    public async Task The_name_is_deleted_under_the_dns_lock_and_only_once_the_sync_has_let_go_of_it()
    {
        var (rig, _) = await SetUpAsync();
        await using var __ = rig;
        rig.Config.NameCreatedByTrailhead = RunnerRig.Host;
        var calls = new Calls();
        using var dns = new SemaphoreSlim(1, 1);

        // A sync is running: it holds the lock.
        await dns.WaitAsync();
        var remove = Make(rig, calls, dns).RunAsync(Array.Empty<string>(), true, true, CancellationToken.None);
        await Task.Delay(500);
        Assert.Empty(calls.NamesDeleted);
        Assert.False(remove.IsCompleted);

        dns.Release();
        await remove.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(new[] { RunnerRig.Host }, calls.NamesDeleted);

        // The name was already cleared when it was deleted, so a sync that ran next saw nothing to claim again.
        Assert.Equal(string.Empty, calls.HostnameAtDelete);
        Assert.Equal(1, dns.CurrentCount);
    }

    [Fact]
    public async Task A_part_that_fails_is_reported_and_the_rest_still_run()
    {
        var (rig, original) = await SetUpAsync();
        await using var _ = rig;
        var calls = new Calls { FirewallThrows = true };

        var parts = await Make(rig, calls).RunAsync(Array.Empty<string>(), true, true, CancellationToken.None);

        Assert.Equal(PartOutcomes.Failed, parts.Single(p => p.Part == RemoveParts.Firewall).Outcome);
        Assert.Equal(PartOutcomes.Done, parts.Single(p => p.Part == RemoveParts.Settings).Outcome);
        Assert.Equal(original, File.ReadAllText(rig.Network.Config.NetworkFile));
        Assert.DoesNotContain("netsh broke", rig.Log.All, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_certificate_is_kept_when_asked_and_the_plan_shows_what_would_go()
    {
        var (rig, _) = await SetUpAsync();
        await using var __ = rig;
        var calls = new Calls();
        var remover = Make(rig, calls);

        var plan = remover.Plan();
        Assert.Equal(new[] { NetworkKeys.KnownProxies, NetworkKeys.PublishedServerUri }, plan.Settings.Select(s => s.Key));
        Assert.Single(plan.Forwards);
        Assert.Equal(RunnerRig.Host, plan.Name);
        Assert.False(plan.DeletesName);
        Assert.True(plan.RestartNeeded);

        var parts = await remover.RunAsync(Array.Empty<string>(), deleteCertificate: false, restart: true, CancellationToken.None);
        Assert.Equal(PartOutcomes.Kept, parts.Single(p => p.Part == RemoveParts.Certificate).Outcome);
        Assert.True(calls.CertificateThere);
    }

    [Fact]
    public async Task Uninstall_runs_the_undo_without_a_restart()
    {
        var (rig, original) = await SetUpAsync();
        await using var _ = rig;
        var restarts = rig.Restart.Count;
        var remover = Make(rig, new Calls());
        UninstallHook.Set(ct => remover.RunAsync(Array.Empty<string>(), true, false, ct), rig.Log);
        try
        {
            var parts = UninstallHook.Uninstalling(TimeSpan.FromSeconds(30));

            Assert.NotNull(parts);
            Assert.Equal(restarts, rig.Restart.Count);
            Assert.Equal(PartOutcomes.Skipped, parts!.Single(p => p.Part == RemoveParts.Restart).Outcome);
            Assert.Equal(original, File.ReadAllText(rig.Network.Config.NetworkFile));
            Assert.Contains("Restart Jellyfin", rig.Log.All, StringComparison.Ordinal);
        }
        finally
        {
            UninstallHook.Clear();
        }
    }

    [Fact]
    public async Task With_no_hook_the_uninstall_undo_reports_nothing_done()
    {
        UninstallHook.Clear();
        Assert.Null(UninstallHook.Uninstalling(TimeSpan.FromSeconds(1)));
        await Task.CompletedTask;
    }

    [Fact]
    public async Task The_Dynu_name_is_deleted_through_the_API_and_a_second_delete_finds_it_gone()
    {
        await using var dynu = await FakeDynu.StartAsync();
        dynu.AddDomain("mine.freeddns.org");
        dynu.AddDomain("other.freeddns.org");
        using var client = DynuClient.Create(FakeDynu.Key, NullLogger.Instance, TimeProvider.System, dynu.BaseUrl);

        var first = await NameDeletion.DeleteAsync(client, "mine.freeddns.org", CancellationToken.None);
        var second = await NameDeletion.DeleteAsync(client, "mine.freeddns.org", CancellationToken.None);

        Assert.Equal(NameDeleteOutcomes.Deleted, first);
        Assert.Equal(NameDeleteOutcomes.AlreadyGone, second);
        Assert.Single(dynu.Requests, r => r.Method == "DELETE");
        Assert.Equal(new[] { "other.freeddns.org" }, (await client.ListDomainsAsync(CancellationToken.None)).Select(d => d.Name));
    }
}
