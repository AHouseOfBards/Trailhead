using Jellyfin.Plugin.Trailhead.Network;
using Jellyfin.Plugin.Trailhead.Tests.Acme;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Jellyfin.Plugin.Trailhead.Tests.Network;

/// <summary>
/// The firewall rules' commands and records. A recording runner stands in for the OS tool, so no real rule is ever
/// added on the machine running the tests.
/// </summary>
public sealed class HostFirewallTests : IDisposable
{
    private const string Program = @"C:\Program Files\Jellyfin\Server\jellyfin.exe";
    private const string Netsh = @"C:\Windows\system32\netsh.exe";

    private readonly TempFolder _folder = new();
    private readonly Runner _runner = new();

    public void Dispose() => _folder.Dispose();

    private sealed class Runner : IProcessRunner
    {
        internal List<CommandLine> Ran { get; } = new();

        /// <summary>Answers by the command's first distinguishing word; default exit 0.</summary>
        internal Func<CommandLine, ProcessResult> Answer { get; set; } = _ => new ProcessResult(0, string.Empty);

        internal Action? OnRun { get; set; }

        public Task<ProcessResult> RunAsync(CommandLine command, CancellationToken ct)
        {
            OnRun?.Invoke();
            Ran.Add(command);
            return Task.FromResult(Answer(command));
        }
    }

    private HostFirewall Make(FirewallEnvironment env) => new(_folder.File("firewall.json"), _runner, () => env, new FakeTimeProvider(), new ListLogger());

    private static FirewallEnvironment Windows(bool elevated) => new(HostOs.Windows, new Privilege(elevated, elevated, true), false, LinuxFirewall.None, Netsh, Program);

    private static FirewallEnvironment Linux(LinuxFirewall kind, bool root, string tool) => new(HostOs.Linux, new Privilege(root, root, root), false, kind, tool, "/usr/lib/jellyfin/bin/jellyfin");

    private static ProcessResult NotFound(CommandLine c) => c.Args.Contains("show") ? new ProcessResult(1, "No rules match the specified criteria.") : new ProcessResult(0, "Ok.");

    [Fact]
    public async Task Elevated_Windows_adds_a_named_rule_scoped_to_Jellyfin_and_the_port_for_Private_and_Domain_only()
    {
        _runner.Answer = NotFound;
        var firewall = Make(Windows(true));

        var result = await firewall.OpenAsync("8443", 8443, true, CancellationToken.None);

        Assert.Equal(FirewallOutcome.Added, result.Outcome);
        Assert.Equal("Trailhead 8443", result.RuleName);
        var add = _runner.Ran.Last();
        Assert.Equal(Netsh, add.File);
        Assert.Equal(
            new[] { "advfirewall", "firewall", "add", "rule", "name=Trailhead 8443", "dir=in", "action=allow", "protocol=TCP", "localport=8443", "program=" + Program, "profile=private,domain", "enable=yes" },
            add.Args);
        var record = Assert.Single(firewall.Recorded);
        Assert.Equal(("Trailhead 8443", "netsh", 8443, "active"), (record.Name, record.Kind, record.Port, record.State));
    }

    [Fact]
    public async Task Allow_on_Public_adds_its_own_rule_for_the_Public_profile_only_and_leaves_the_usual_one_alone()
    {
        _runner.Answer = NotFound;
        var firewall = Make(Windows(true));
        await firewall.OpenAsync("edge", 8443, false, CancellationToken.None);

        var result = await firewall.OpenOnPublicAsync("edge-public", 8443, CancellationToken.None);

        Assert.Equal(FirewallOutcome.Added, result.Outcome);
        var adds = _runner.Ran.Where(c => c.Args.Contains("add")).ToList();
        Assert.Equal(2, adds.Count);
        Assert.Equal(
            new[] { "advfirewall", "firewall", "add", "rule", "name=Trailhead edge-public", "dir=in", "action=allow", "protocol=TCP", "localport=8443", "program=" + Program, "profile=public", "enable=yes" },
            adds[1].Args);
        Assert.Contains("profile=private,domain", adds[0].Args);
        Assert.Equal(new[] { "Trailhead edge", "Trailhead edge-public" }, firewall.Recorded.Select(r => r.Name).ToArray());
    }

    [Fact]
    public async Task Not_elevated_without_a_desktop_gives_the_Public_steps_and_no_command_and_runs_nothing_but_show()
    {
        _runner.Answer = NotFound;
        var firewall = Make(Windows(false));

        var result = await firewall.OpenOnPublicAsync("edge-public", 8443, CancellationToken.None);

        Assert.Equal(FirewallOutcome.Manual, result.Outcome);
        Assert.Null(result.Command);
        Assert.Equal(new FirewallSteps("windows", true, "Trailhead edge-public", "8443", "TCP", Program, "public"), result.Steps);
        Assert.All(_runner.Ran, c => Assert.Contains("show", c.Args));
        Assert.Equal("shown", Assert.Single(firewall.Recorded).State);
    }

    [Fact]
    public async Task A_failed_Public_add_hands_back_the_Public_command_not_the_Private_one()
    {
        _runner.Answer = c => c.Args.Contains("show") ? new ProcessResult(1, "No rules match.") : new ProcessResult(1, "Access denied.");
        var firewall = Make(Windows(true));

        var result = await firewall.OpenOnPublicAsync("edge-public", 8443, CancellationToken.None);

        Assert.Equal(FirewallOutcome.Failed, result.Outcome);
        Assert.Null(result.Command);
        Assert.Equal("public", result.Steps?.Profiles);
        Assert.Empty(firewall.Recorded);
    }

    [Fact]
    public async Task Remove_deletes_the_Public_rule_too()
    {
        _runner.Answer = NotFound;
        var firewall = Make(Windows(true));
        await firewall.OpenAsync("edge", 8443, false, CancellationToken.None);
        await firewall.OpenOnPublicAsync("edge-public", 8443, CancellationToken.None);

        // The rules are there now, so show finds them.
        _runner.Answer = _ => new ProcessResult(0, "Ok.");
        var closed = await firewall.CloseAllAsync(CancellationToken.None);

        Assert.Equal(new[] { FirewallOutcome.Removed, FirewallOutcome.Removed }, closed.Select(c => c.Outcome).ToArray());
        Assert.Contains(_runner.Ran, c => c.Args.Contains("delete") && c.Args.Contains("name=Trailhead edge-public"));
        Assert.Empty(firewall.Recorded);
    }

    [Fact]
    public async Task Off_Windows_and_in_Docker_allow_on_Public_does_nothing()
    {
        var linux = await Make(Linux(LinuxFirewall.Ufw, true, "/usr/sbin/ufw")).OpenOnPublicAsync("edge-public", 8443, CancellationToken.None);
        var docker = await Make(Windows(true) with { InDocker = true }).OpenOnPublicAsync("edge-public", 8443, CancellationToken.None);

        Assert.Equal(FirewallOutcome.NothingNeeded, linux.Outcome);
        Assert.Equal(FirewallOutcome.NothingNeeded, docker.Outcome);
        Assert.Empty(_runner.Ran);
    }

    [Fact]
    public void A_profile_list_other_than_Trailheads_two_is_refused()
    {
        Assert.Throws<ArgumentException>(() => FirewallCommands.WindowsAdd(Netsh, "Trailhead x", 8443, Program, "any"));
        Assert.Throws<ArgumentException>(() => FirewallCommands.ForAdmin(FirewallKinds.Netsh, true, "Trailhead x", 8443, Program, "public,private"));
    }

    [Fact]
    public async Task The_rule_is_recorded_before_netsh_is_run()
    {
        _runner.Answer = NotFound;
        var firewall = Make(Windows(true));
        var seen = new List<IReadOnlyList<FirewallRecord>>();
        _runner.OnRun = () => seen.Add(firewall.Recorded);

        await firewall.OpenAsync("8443", 8443, true, CancellationToken.None);

        // show (nothing recorded yet), then add (pending already on disk).
        Assert.Empty(seen[0]);
        Assert.Equal("pending", Assert.Single(seen[1]).State);
    }

    [Fact]
    public async Task Not_elevated_Windows_without_a_desktop_runs_nothing_but_show_and_returns_steps_not_a_command()
    {
        _runner.Answer = NotFound;
        var firewall = Make(Windows(false));

        var result = await firewall.OpenAsync("8443", 8443, true, CancellationToken.None);

        Assert.Equal(FirewallOutcome.Manual, result.Outcome);
        Assert.Null(result.Command);
        Assert.Equal(new FirewallSteps("windows", true, "Trailhead 8443", "8443", "TCP", Program, "private,domain"), result.Steps);
        Assert.All(_runner.Ran, c => Assert.Contains("show", c.Args));
        Assert.Equal("shown", Assert.Single(firewall.Recorded).State);
    }

    [Fact]
    public async Task A_rule_the_admin_added_from_the_command_is_found_by_name_and_removed_on_close()
    {
        var firewall = Make(Windows(true));

        var open = await firewall.OpenAsync("8443", 8443, true, CancellationToken.None);
        var close = await firewall.CloseAsync("8443", CancellationToken.None);

        Assert.Equal(FirewallOutcome.Added, open.Outcome);
        Assert.DoesNotContain(_runner.Ran, c => c.Args.Contains("add"));
        Assert.Equal(FirewallOutcome.Removed, close.Outcome);
        Assert.Equal(
            new[] { "advfirewall", "firewall", "delete", "rule", "name=Trailhead 8443", "dir=in", "protocol=TCP", "localport=8443", "program=" + Program },
            _runner.Ran.Last().Args);
        Assert.Empty(firewall.Recorded);
    }

    [Fact]
    public async Task A_failed_netsh_add_is_not_recorded_and_hands_back_the_command()
    {
        _runner.Answer = c => c.Args.Contains("show") ? new ProcessResult(1, "No rules match") : new ProcessResult(1, "The requested operation requires elevation.");
        var firewall = Make(Windows(true));

        var result = await firewall.OpenAsync("8443", 8443, true, CancellationToken.None);

        Assert.Equal(FirewallOutcome.Failed, result.Outcome);
        Assert.Null(result.Command);
        Assert.NotNull(result.Steps);
        Assert.Empty(firewall.Recorded);
    }

    [Fact]
    public async Task Closing_a_rule_that_was_never_recorded_runs_nothing()
    {
        var firewall = Make(Windows(true));

        var result = await firewall.CloseAsync("someone-elses", CancellationToken.None);

        Assert.Equal(FirewallOutcome.Removed, result.Outcome);
        Assert.Empty(_runner.Ran);
    }

    [Fact]
    public async Task Not_elevated_close_of_a_present_rule_returns_the_delete_command_and_keeps_the_record()
    {
        _runner.Answer = c => new ProcessResult(c.Args.Contains("show") ? 0 : 1, string.Empty);
        var firewall = Make(Windows(false));
        await firewall.OpenAsync("8443", 8443, true, CancellationToken.None);

        var result = await firewall.CloseAsync("8443", CancellationToken.None);

        Assert.Equal(FirewallOutcome.Manual, result.Outcome);
        Assert.Null(result.Command);
        Assert.Equal((false, "Trailhead 8443"), (result.Steps!.Add, result.Steps.Name));
        Assert.Single(firewall.Recorded);
        Assert.DoesNotContain(_runner.Ran, c => c.Args.Contains("delete"));
    }

    [Fact]
    public async Task Ufw_as_root_adds_the_rule_with_the_name_as_its_comment()
    {
        var firewall = Make(Linux(LinuxFirewall.Ufw, true, "/usr/sbin/ufw"));

        var result = await firewall.OpenAsync("8443", 8443, true, CancellationToken.None);

        Assert.Equal(FirewallOutcome.Added, result.Outcome);
        Assert.Equal(2, _runner.Ran.Count);
        Assert.Equal(new[] { "status" }, _runner.Ran[0].Args);
        var run = _runner.Ran[1];
        Assert.Equal("/usr/sbin/ufw", run.File);
        Assert.Equal(new[] { "allow", "8443/tcp", "comment", "Trailhead 8443" }, run.Args);
    }

    [Fact]
    public async Task A_port_ufw_already_allowed_is_the_admins_and_is_never_recorded_or_removed()
    {
        _runner.Answer = _ => new ProcessResult(0, "Skipping adding existing rule");
        var firewall = Make(Linux(LinuxFirewall.Ufw, true, "/usr/sbin/ufw"));

        var result = await firewall.OpenAsync("8443", 8443, true, CancellationToken.None);
        await firewall.CloseAllAsync(CancellationToken.None);

        Assert.Equal(FirewallOutcome.AlreadyOpen, result.Outcome);
        Assert.Empty(firewall.Recorded);
        Assert.DoesNotContain(_runner.Ran, c => c.Args.Contains("delete"));
    }

    [Fact]
    public async Task A_ufw_rule_that_was_only_updated_was_the_admins_and_is_not_recorded()
    {
        // ufw matches a rule that differs only in its comment, and updates it rather than adding one.
        _runner.Answer = _ => new ProcessResult(0, "Rule updated\nRule updated (v6)");
        var firewall = Make(Linux(LinuxFirewall.Ufw, true, "/usr/sbin/ufw"));

        var result = await firewall.OpenAsync("8443", 8443, true, CancellationToken.None);

        Assert.Equal(FirewallOutcome.AlreadyOpen, result.Outcome);
        Assert.Empty(firewall.Recorded);
    }

    [Fact]
    public async Task Ufw_without_root_returns_the_sudo_line()
    {
        var firewall = Make(Linux(LinuxFirewall.Ufw, false, "/usr/sbin/ufw"));

        var result = await firewall.OpenAsync("8443", 8443, true, CancellationToken.None);

        Assert.Equal(FirewallOutcome.Manual, result.Outcome);
        Assert.Equal("sudo ufw allow 8443/tcp comment 'Trailhead 8443'", result.Command);
        Assert.Empty(_runner.Ran);
    }

    [Fact]
    public async Task Firewalld_adds_permanent_and_runtime_without_a_reload_and_leaves_an_open_port_alone()
    {
        var firewall = Make(Linux(LinuxFirewall.Firewalld, true, "/usr/bin/firewall-cmd"));
        _runner.Answer = c => new ProcessResult(c.Args[0].StartsWith("--query", StringComparison.Ordinal) ? 1 : 0, string.Empty);

        var added = await firewall.OpenAsync("8443", 8443, true, CancellationToken.None);

        Assert.Equal(FirewallOutcome.Added, added.Outcome);
        Assert.Equal(
            new[] { "--query-port=8443/tcp", "--permanent --add-port=8443/tcp", "--add-port=8443/tcp" },
            _runner.Ran.Select(c => string.Join(' ', c.Args)));
        Assert.DoesNotContain(_runner.Ran, c => c.Args.Contains("--reload"));

        _runner.Ran.Clear();
        _runner.Answer = _ => new ProcessResult(0, "yes");
        var open = await firewall.OpenAsync("9443", 9443, false, CancellationToken.None);
        Assert.Equal(FirewallOutcome.AlreadyOpen, open.Outcome);
        Assert.DoesNotContain(firewall.Recorded, r => r.Port == 9443);
    }

    [Fact]
    public async Task Firewalld_whose_runtime_add_fails_takes_the_permanent_rule_back_or_keeps_it_for_Remove()
    {
        var firewall = Make(Linux(LinuxFirewall.Firewalld, true, "/usr/bin/firewall-cmd"));
        var removeWorks = false;
        _runner.Answer = c => string.Join(' ', c.Args) switch
        {
            var a when a.StartsWith("--query", StringComparison.Ordinal) => new ProcessResult(1, string.Empty),
            "--permanent --add-port=8443/tcp" => new ProcessResult(0, "success"),
            "--add-port=8443/tcp" => new ProcessResult(1, "Error: something"),
            var a when a.Contains("--remove-port", StringComparison.Ordinal) => new ProcessResult(removeWorks ? 0 : 1, string.Empty),
            _ => new ProcessResult(0, string.Empty),
        };

        var result = await firewall.OpenAsync("8443", 8443, true, CancellationToken.None);

        // The permanent rule is in place and would open the port at the next reload, so it can't be forgotten.
        Assert.Equal(FirewallOutcome.Failed, result.Outcome);
        Assert.Contains(_runner.Ran, c => string.Join(' ', c.Args) == "--permanent --remove-port=8443/tcp");
        Assert.Equal("partial", Assert.Single(firewall.Recorded).State);

        removeWorks = true;
        _runner.Ran.Clear();
        await firewall.CloseAllAsync(CancellationToken.None);
        Assert.Contains(_runner.Ran, c => string.Join(' ', c.Args) == "--permanent --remove-port=8443/tcp");
        Assert.Empty(firewall.Recorded);
    }

    [Fact]
    public async Task Firewalld_range_whose_runtime_add_fails_is_taken_back_at_once_when_it_can_be()
    {
        var firewall = Make(Linux(LinuxFirewall.Firewalld, true, "/usr/bin/firewall-cmd"));
        _runner.Answer = c => string.Join(' ', c.Args) switch
        {
            var a when a.StartsWith("--query", StringComparison.Ordinal) => new ProcessResult(1, string.Empty),
            "--add-port=50000-50002/udp" => new ProcessResult(1, "Error: something"),
            _ => new ProcessResult(0, "success"),
        };

        var result = await firewall.OpenSpanAsync("plugin-x", new PortSpan("udp", 50000, 50002), CancellationToken.None);

        Assert.Equal(FirewallOutcome.Failed, result.Outcome);
        Assert.Contains(_runner.Ran, c => string.Join(' ', c.Args) == "--permanent --remove-port=50000-50002/udp");
        Assert.Empty(firewall.Recorded);
    }

    [Fact]
    public async Task A_ufw_v6_rule_added_beside_the_admins_v4_rule_is_ours_and_Remove_closes_it()
    {
        // With IPv6 on, ufw skips the v4 rule the admin already had and adds the v6 one.
        _runner.Answer = c => c.Args.Contains("delete") ? new ProcessResult(0, "Rule deleted") : new ProcessResult(0, "Skipping adding existing rule\nRule added (v6)");
        var firewall = Make(Linux(LinuxFirewall.Ufw, true, "/usr/sbin/ufw"));

        var result = await firewall.OpenAsync("8443", 8443, true, CancellationToken.None);

        Assert.Equal(FirewallOutcome.Added, result.Outcome);
        Assert.Equal("active", Assert.Single(firewall.Recorded).State);
        await firewall.CloseAllAsync(CancellationToken.None);
        Assert.Contains(_runner.Ran, c => c.Args.SequenceEqual(new[] { "delete", "allow", "8443/tcp" }));
        Assert.Empty(firewall.Recorded);
    }

    [Fact]
    public async Task Linux_with_no_firewall_needs_nothing()
    {
        var firewall = Make(Linux(LinuxFirewall.None, true, string.Empty) with { Tool = null });

        var result = await firewall.OpenAsync("8443", 8443, true, CancellationToken.None);

        Assert.Equal(FirewallOutcome.NothingNeeded, result.Outcome);
        Assert.Empty(_runner.Ran);
    }

    [Fact]
    public async Task Docker_returns_the_ports_lines_host_443_and_8443_to_the_containers_8443()
    {
        var firewall = Make(Linux(LinuxFirewall.Ufw, true, "/usr/sbin/ufw") with { InDocker = true });

        var result = await firewall.OpenAsync("8443", 8443, true, CancellationToken.None);

        Assert.Equal(FirewallOutcome.Docker, result.Outcome);
        Assert.Equal("ports:\n  - \"443:8443\"\n  - \"8443:8443\"\n", result.Command);
        Assert.Empty(_runner.Ran);
    }

    [Theory]
    [InlineData("")]
    [InlineData("8443 dir=out")]
    [InlineData("a\"b")]
    [InlineData("name=x")]
    public async Task A_rule_id_that_could_change_the_command_is_refused(string id)
    {
        var firewall = Make(Windows(true));

        await Assert.ThrowsAsync<ArgumentException>(() => firewall.OpenAsync(id, 8443, true, CancellationToken.None));
        Assert.Empty(_runner.Ran);
    }

    [Fact]
    public async Task A_program_path_with_a_quote_is_refused()
    {
        var firewall = Make(Windows(true) with { ProgramPath = "C:\\x\" dir=out \"y.exe" });

        await Assert.ThrowsAsync<ArgumentException>(() => firewall.OpenAsync("8443", 8443, true, CancellationToken.None));
        Assert.Empty(_runner.Ran);
    }

    [Fact]
    public void The_netsh_used_is_the_one_in_the_system_folder()
    {
        Assert.Equal(Path.Combine(Environment.SystemDirectory, "netsh.exe"), FirewallCommands.Netsh(Environment.SystemDirectory));
    }

    private static readonly PortSpan Game = new("udp", 50000, 50002);

    [Fact]
    public async Task A_plugins_range_on_Windows_is_one_rule_for_the_range_and_protocol_scoped_to_Jellyfin_and_closes_the_same()
    {
        _runner.Answer = NotFound;
        var firewall = Make(Windows(true));

        var result = await firewall.OpenSpanAsync("gametent-udp-50000-50002", Game, CancellationToken.None);

        Assert.Equal(FirewallOutcome.Added, result.Outcome);
        var add = _runner.Ran.Last();
        Assert.Equal(
            new[] { "advfirewall", "firewall", "add", "rule", "name=Trailhead gametent-udp-50000-50002", "dir=in", "action=allow", "protocol=UDP", "localport=50000-50002", "program=" + Program, "profile=private,domain", "enable=yes" },
            add.Args);
        var record = Assert.Single(firewall.Recorded);
        Assert.Equal((50000, 50002, "UDP"), (record.Port, record.LastPort, record.Protocol));

        _runner.Ran.Clear();
        _runner.Answer = _ => new ProcessResult(0, "Deleted 1 rule(s).");
        await firewall.CloseAsync("gametent-udp-50000-50002", CancellationToken.None);
        var delete = Assert.Single(_runner.Ran, c => c.Args.Contains("delete"));
        Assert.Contains("localport=50000-50002", delete.Args);
        Assert.Contains("protocol=UDP", delete.Args);
        Assert.Empty(firewall.Recorded);
    }

    [Fact]
    public async Task A_range_on_ufw_and_firewalld_uses_each_tools_range_form()
    {
        var ufw = Make(Linux(LinuxFirewall.Ufw, true, "/usr/sbin/ufw"));
        await ufw.OpenSpanAsync("gametent-udp-50000-50002", Game, CancellationToken.None);
        Assert.Equal(new[] { "allow", "50000:50002/udp", "comment", "Trailhead gametent-udp-50000-50002" }, _runner.Ran.Last().Args);
        _runner.Ran.Clear();
        await ufw.CloseAsync("gametent-udp-50000-50002", CancellationToken.None);
        Assert.Equal(new[] { "delete", "allow", "50000:50002/udp" }, Assert.Single(_runner.Ran).Args);

        _runner.Ran.Clear();
        File.Delete(_folder.File("firewall.json"));
        var fwd = Make(Linux(LinuxFirewall.Firewalld, true, "/usr/bin/firewall-cmd"));
        _runner.Answer = c => new ProcessResult(c.Args[0].StartsWith("--query", StringComparison.Ordinal) ? 1 : 0, string.Empty);
        await fwd.OpenSpanAsync("gametent-udp-50000-50002", Game, CancellationToken.None);
        Assert.Equal(
            new[] { "--query-port=50000-50002/udp", "--permanent --add-port=50000-50002/udp", "--add-port=50000-50002/udp" },
            _runner.Ran.Select(c => string.Join(' ', c.Args)));
    }

    [Fact]
    public async Task A_range_in_Docker_is_the_compose_lines_and_nothing_runs()
    {
        var firewall = Make(Linux(LinuxFirewall.Ufw, true, "/usr/sbin/ufw") with { InDocker = true });

        var result = await firewall.OpenSpanAsync("gametent-udp-50000-50002", Game, CancellationToken.None);

        Assert.Equal(FirewallOutcome.Docker, result.Outcome);
        Assert.Equal("ports:\n  - \"50000-50002:50000-50002/udp\"\n", result.Command);
        Assert.Empty(_runner.Ran);
    }

    [Theory]
    [InlineData("icmp", 1, 1)]
    [InlineData("udp", 0, 10)]
    [InlineData("udp", 10, 9)]
    [InlineData("tcp", 65535, 65536)]
    public void A_range_that_isnt_one_is_refused_before_any_command_is_built(string protocol, int first, int last)
        => Assert.ThrowsAny<ArgumentException>(() => new PortSpan(protocol, first, last));
}
