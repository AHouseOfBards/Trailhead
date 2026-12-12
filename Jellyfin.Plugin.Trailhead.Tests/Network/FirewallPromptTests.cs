using Jellyfin.Plugin.Trailhead.Network;
using Jellyfin.Plugin.Trailhead.Tests.Acme;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Jellyfin.Plugin.Trailhead.Tests.Network;

/// <summary>
/// The admin prompt (UAC, pkexec), the steps when it can't appear, ufw's look-before-adding, and Windows' block rules
/// for Jellyfin. Fake runners stand in for the OS tool and the prompt: no real rule is added and no prompt is shown.
/// </summary>
public sealed class FirewallPromptTests : IDisposable
{
    private const string Program = @"C:\Program Files\Jellyfin\Server\jellyfin.exe";
    private const string Netsh = @"C:\Windows\system32\netsh.exe";
    private const string Pkexec = "/usr/bin/pkexec";

    private readonly TempFolder _folder = new();
    private readonly Tool _tool = new();
    private readonly Prompt _prompt = new();

    public void Dispose() => _folder.Dispose();

    private sealed class Tool : IProcessRunner
    {
        internal List<CommandLine> Ran { get; } = new();

        internal Func<CommandLine, ProcessResult> Answer { get; set; } = _ => new ProcessResult(0, string.Empty);

        public Task<ProcessResult> RunAsync(CommandLine command, CancellationToken ct)
        {
            Ran.Add(command);
            return Task.FromResult(Answer(command));
        }
    }

    private sealed class Prompt : IElevatedRunner
    {
        internal List<(CommandLine Command, string? Prompter)> Asked { get; } = new();

        internal Func<CommandLine, ElevatedResult> Answer { get; set; } = _ => new ElevatedResult(PromptOutcome.Ran, 0);

        internal Action? During { get; set; }

        public Task<ElevatedResult> RunElevatedAsync(CommandLine command, string? prompter, CancellationToken ct)
        {
            Asked.Add((command, prompter));
            During?.Invoke();
            return Task.FromResult(Answer(command));
        }
    }

    private HostFirewall Make(FirewallEnvironment env) => new(_folder.File("firewall.json"), _tool, () => env, new FakeTimeProvider(), new ListLogger(), _prompt);

    private static FirewallEnvironment Windows(bool elevated, bool desktop) => new(HostOs.Windows, new Privilege(elevated, elevated, true), false, LinuxFirewall.None, Netsh, Program, desktop);

    private static FirewallEnvironment Ufw(bool root, bool desktop) => new(HostOs.Linux, new Privilege(root, root, root), false, LinuxFirewall.Ufw, "/usr/sbin/ufw", "/usr/lib/jellyfin/bin/jellyfin", desktop, desktop ? Pkexec : null);

    /// <summary>A Windows machine where the show command answers by whether the named rule exists.</summary>
    private HashSet<string> WindowsRules()
    {
        var rules = new HashSet<string>(StringComparer.Ordinal);
        _tool.Answer = c => c.Args.Contains("show")
            ? new ProcessResult(rules.Contains(c.Args.First(a => a.StartsWith("name=", StringComparison.Ordinal))[5..]) ? 0 : 1, string.Empty)
            : new ProcessResult(0, "Ok.");
        return rules;
    }

    [Fact]
    public async Task Not_elevated_with_a_desktop_asks_through_the_prompt_and_decides_from_the_rule_read_back()
    {
        var rules = WindowsRules();
        _prompt.Answer = c =>
        {
            rules.Add(c.Args.First(a => a.StartsWith("name=", StringComparison.Ordinal))[5..]);
            return new ElevatedResult(PromptOutcome.Ran);
        };
        var firewall = Make(Windows(false, true));

        var result = await firewall.OpenAsync("edge", 8443, false, CancellationToken.None);

        Assert.Equal(FirewallOutcome.Added, result.Outcome);
        var asked = Assert.Single(_prompt.Asked);
        Assert.Equal(Netsh, asked.Command.File);
        Assert.Equal(
            new[] { "advfirewall", "firewall", "add", "rule", "name=Trailhead edge", "dir=in", "action=allow", "protocol=TCP", "localport=8443", "program=" + Program, "profile=private,domain", "enable=yes" },
            asked.Command.Args);
        Assert.DoesNotContain(_tool.Ran, c => c.Args.Contains("add"));
        Assert.Equal(2, _tool.Ran.Count(c => c.Args.Contains("show")));
        Assert.Equal("active", Assert.Single(firewall.Recorded).State);
    }

    [Fact]
    public async Task The_rule_is_recorded_and_the_page_told_before_the_prompt_appears()
    {
        WindowsRules();
        var firewall = Make(Windows(false, true));
        string? stateDuring = null;
        var promptingDuring = false;
        _prompt.During = () =>
        {
            stateDuring = firewall.Recorded.SingleOrDefault()?.State;
            promptingDuring = firewall.Prompting;
        };

        await firewall.OpenAsync("edge", 8443, false, CancellationToken.None);

        Assert.Equal("pending", stateDuring);
        Assert.True(promptingDuring);
        Assert.False(firewall.Prompting);
    }

    [Fact]
    public async Task A_declined_prompt_gives_steps_and_no_command_and_keeps_the_record_for_Remove()
    {
        WindowsRules();
        _prompt.Answer = _ => new ElevatedResult(PromptOutcome.Declined);
        var firewall = Make(Windows(false, true));

        var result = await firewall.OpenAsync("edge", 8443, false, CancellationToken.None);

        Assert.Equal(FirewallOutcome.Declined, result.Outcome);
        Assert.Null(result.Command);
        Assert.Equal(new FirewallSteps("windows", true, "Trailhead edge", "8443", "TCP", Program, "private,domain"), result.Steps);
        Assert.Equal("shown", Assert.Single(firewall.Recorded).State);
    }

    [Fact]
    public async Task A_prompt_that_says_ran_but_left_no_rule_is_not_called_added()
    {
        WindowsRules();
        var firewall = Make(Windows(false, true));

        var result = await firewall.OpenAsync("edge", 8443, false, CancellationToken.None);

        Assert.Equal(FirewallOutcome.Manual, result.Outcome);
        Assert.NotNull(result.Steps);
        Assert.Equal("shown", Assert.Single(firewall.Recorded).State);
    }

    [Fact]
    public async Task Without_a_desktop_no_prompt_is_tried()
    {
        WindowsRules();
        var firewall = Make(Windows(false, false));

        var result = await firewall.OpenOnPublicAsync("edge-public", 8443, CancellationToken.None);

        Assert.Equal(FirewallOutcome.Manual, result.Outcome);
        Assert.Empty(_prompt.Asked);
        Assert.Equal("public", result.Steps!.Profiles);
    }

    [Fact]
    public async Task An_elevated_service_adds_the_rule_silently_without_a_prompt()
    {
        WindowsRules();
        var firewall = Make(Windows(true, false));

        var result = await firewall.OpenAsync("edge", 8443, false, CancellationToken.None);

        Assert.Equal(FirewallOutcome.Added, result.Outcome);
        Assert.Empty(_prompt.Asked);
        Assert.Contains(_tool.Ran, c => c.Args.Contains("add"));
    }

    [Fact]
    public async Task A_plugins_range_asks_through_the_prompt_too()
    {
        var rules = WindowsRules();
        _prompt.Answer = c =>
        {
            rules.Add(c.Args.First(a => a.StartsWith("name=", StringComparison.Ordinal))[5..]);
            return new ElevatedResult(PromptOutcome.Ran);
        };
        var firewall = Make(Windows(false, true));

        var result = await firewall.OpenSpanAsync("game-udp-50000-50002", new PortSpan("UDP", 50000, 50002), CancellationToken.None);

        Assert.Equal(FirewallOutcome.Added, result.Outcome);
        Assert.Contains("localport=50000-50002", Assert.Single(_prompt.Asked).Command.Args);
    }

    [Fact]
    public async Task Close_asks_through_the_prompt_and_forgets_the_rule_once_it_is_gone()
    {
        var rules = WindowsRules();
        rules.Add("Trailhead edge");
        var firewall = Make(Windows(false, true));
        await firewall.OpenAsync("edge", 8443, false, CancellationToken.None);
        _prompt.Answer = c =>
        {
            rules.Remove(c.Args.First(a => a.StartsWith("name=", StringComparison.Ordinal))[5..]);
            return new ElevatedResult(PromptOutcome.Ran);
        };

        var result = await firewall.CloseAsync("edge", CancellationToken.None);

        Assert.Equal(FirewallOutcome.Removed, result.Outcome);
        Assert.Contains("delete", Assert.Single(_prompt.Asked).Command.Args);
        Assert.Empty(firewall.Recorded);
    }

    [Fact]
    public async Task A_declined_close_keeps_the_record_and_gives_delete_steps()
    {
        var rules = WindowsRules();
        rules.Add("Trailhead edge");
        var firewall = Make(Windows(false, true));
        await firewall.OpenAsync("edge", 8443, false, CancellationToken.None);
        _prompt.Answer = _ => new ElevatedResult(PromptOutcome.Declined);

        var result = await firewall.CloseAsync("edge", CancellationToken.None);

        Assert.Equal(FirewallOutcome.Declined, result.Outcome);
        Assert.False(result.Steps!.Add);
        Assert.Single(firewall.Recorded);
    }

    [Fact]
    public async Task Linux_without_root_and_with_a_desktop_asks_through_pkexec()
    {
        _prompt.Answer = _ => new ElevatedResult(PromptOutcome.Ran, 0, "Rule added\nRule added (v6)");
        var firewall = Make(Ufw(false, true));

        var result = await firewall.OpenAsync("edge", 8443, false, CancellationToken.None);

        Assert.Equal(FirewallOutcome.Added, result.Outcome);
        var asked = Assert.Single(_prompt.Asked);
        Assert.Equal(Pkexec, asked.Prompter);
        Assert.Equal(new[] { "allow", "8443/tcp", "comment", "Trailhead edge" }, asked.Command.Args);
        Assert.Equal("active", Assert.Single(firewall.Recorded).State);
    }

    [Fact]
    public async Task Linux_declined_pkexec_gives_steps_and_the_exact_command_for_server_admins()
    {
        _prompt.Answer = _ => new ElevatedResult(PromptOutcome.Declined, 126);
        var firewall = Make(Ufw(false, true));

        var result = await firewall.OpenAsync("edge", 8443, false, CancellationToken.None);

        Assert.Equal(FirewallOutcome.Declined, result.Outcome);
        Assert.Equal("ufw", result.Steps!.Kind);
        Assert.Equal("sudo ufw allow 8443/tcp comment 'Trailhead edge'", result.Command);
    }

    [Fact]
    public async Task Ufw_as_root_never_touches_the_admins_identical_rule_and_Remove_leaves_it()
    {
        _tool.Answer = c => c.Args[0] == "status"
            ? new ProcessResult(0, "Status: active\n\nTo                         Action      From\n--                         ------      ----\n22/tcp                     ALLOW       Anywhere\n8443/tcp                   ALLOW       Anywhere\n8443/tcp (v6)              ALLOW       Anywhere (v6)\n")
            : new ProcessResult(0, "Rule updated");
        var firewall = Make(Ufw(true, false));

        var result = await firewall.OpenAsync("edge", 8443, false, CancellationToken.None);
        await firewall.CloseAllAsync(CancellationToken.None);

        Assert.Equal(FirewallOutcome.AlreadyOpen, result.Outcome);
        Assert.DoesNotContain(_tool.Ran, c => c.Args[0] == "allow");
        Assert.DoesNotContain(_tool.Ran, c => c.Args[0] == "delete");
        Assert.Empty(firewall.Recorded);
    }

    [Fact]
    public async Task Ufw_as_root_finds_its_own_rule_by_comment_and_records_it_without_adding_again()
    {
        _tool.Answer = c => c.Args[0] == "status"
            ? new ProcessResult(0, "Status: active\n\nTo   Action   From\n8443/tcp                   ALLOW       Anywhere                   # Trailhead edge\n")
            : new ProcessResult(0, "Rule added");
        var firewall = Make(Ufw(true, false));

        var result = await firewall.OpenAsync("edge", 8443, false, CancellationToken.None);

        Assert.Equal(FirewallOutcome.Added, result.Outcome);
        Assert.DoesNotContain(_tool.Ran, c => c.Args[0] == "allow");
        Assert.Equal("active", Assert.Single(firewall.Recorded).State);
    }

    // What Windows 11 prints for `netsh advfirewall firewall show rule name=all dir=in verbose`, trimmed: the popup's
    // two block rules for Jellyfin on Public, its allow rule on Private, a disabled block, another program's block,
    // and a rule that follows without a blank line.
    private const string Inbound = "\r\nRule Name:                            jellyfin.exe\r\n----------------------------------------------------------------------\r\nDescription:                          jellyfin.exe\r\nEnabled:                              Yes\r\nDirection:                            In\r\nProfiles:                             Public\r\nGrouping:                             \r\nLocalIP:                              Any\r\nRemoteIP:                             Any\r\nProtocol:                             TCP\r\nLocalPort:                            Any\r\nRemotePort:                           Any\r\nEdge traversal:                       No\r\nProgram:                              C:\\Program Files\\Jellyfin\\Server\\jellyfin.exe\r\nInterfaceTypes:                       Any\r\nSecurity:                             NotRequired\r\nRule source:                          Local Setting\r\nAction:                               Block\r\n\r\n"
        + "Rule Name:                            jellyfin.exe\r\n----------------------------------------------------------------------\r\nEnabled:                              Yes\r\nDirection:                            In\r\nProfiles:                             Public\r\nProtocol:                             UDP\r\nProgram:                              c:\\program files\\jellyfin\\server\\JELLYFIN.EXE\r\nAction:                               Block\r\n\r\n"
        + "Rule Name:                            jellyfin.exe\r\n----------------------------------------------------------------------\r\nEnabled:                              Yes\r\nDirection:                            In\r\nProfiles:                             Private\r\nProtocol:                             TCP\r\nProgram:                              C:\\Program Files\\Jellyfin\\Server\\jellyfin.exe\r\nAction:                               Allow\r\n\r\n"
        + "Rule Name:                            Old Jellyfin\r\n----------------------------------------------------------------------\r\nEnabled:                              No\r\nDirection:                            In\r\nProfiles:                             Domain,Private,Public\r\nProtocol:                             Any\r\nProgram:                              C:\\Program Files\\Jellyfin\\Server\\jellyfin.exe\r\nAction:                               Block\r\n\r\n"
        + "Rule Name:                            Some game\r\n----------------------------------------------------------------------\r\nEnabled:                              Yes\r\nDirection:                            In\r\nProfiles:                             Domain,Private,Public\r\nProtocol:                             Any\r\nProgram:                              C:\\Games\\game.exe\r\nAction:                               Block\r\n"
        + "Rule Name:                            Jellyfin Server\r\n----------------------------------------------------------------------\r\nEnabled:                              Yes\r\nDirection:                            In\r\nProfiles:                             Domain,Private\r\nProtocol:                             Any\r\nProgram:                              C:\\Program Files\\Jellyfin\\Server\\jellyfin.exe\r\nAction:                               Block\r\nOk.\r\n";

    [Fact]
    public void Only_enabled_inbound_block_rules_for_Jellyfins_program_are_found()
    {
        var found = FirewallCommands.ParseBlocks(Inbound, Program);

        Assert.Equal(
            new[] { "jellyfin.exe|TCP|public", "jellyfin.exe|UDP|public", "Jellyfin Server|any|domain,private" },
            found.Select(b => b.Name + "|" + b.Protocol + "|" + b.Profiles));
    }

    [Fact]
    public void Nothing_in_the_output_finds_nothing()
    {
        Assert.Empty(FirewallCommands.ParseBlocks(string.Empty, Program));
        Assert.Empty(FirewallCommands.ParseBlocks(Inbound, string.Empty));
    }

    // The same popup block rule as netsh prints it on a German Windows: every key and value is translated.
    private const string InboundGerman = "\r\nRegelname:                            jellyfin.exe\r\n----------------------------------------------------------------------\r\nAktiviert:                            Ja\r\nRichtung:                             Eingehend\r\nProfile:                              Öffentlich\r\nProtokoll:                            TCP\r\nProgramm:                             C:\\Program Files\\Jellyfin\\Server\\jellyfin.exe\r\nAktion:                               Blockieren\r\nOK.\r\n";

    private sealed class Rules : IWindowsRuleSource
    {
        internal IReadOnlyList<WindowsRule>? Answer { get; set; }

        internal int Reads { get; private set; }

        public Task<IReadOnlyList<WindowsRule>?> ReadAsync(CancellationToken ct)
        {
            Reads++;
            return Task.FromResult(Answer);
        }
    }

    [Fact]
    public void Netsh_output_in_another_language_finds_nothing_which_is_why_it_is_not_read()
    {
        Assert.Empty(FirewallCommands.ParseBlocks(InboundGerman, Program));
    }

    [Fact]
    public async Task On_a_German_Windows_the_block_rules_still_come_from_the_firewall_API()
    {
        _tool.Answer = c => new ProcessResult(0, c.Args.Contains("verbose") ? InboundGerman : "OK.");
        var rules = new Rules { Answer = new[] { new WindowsRule("jellyfin.exe", true, 1, 0, 6, 4, Program) } };
        var firewall = new HostFirewall(_folder.File("firewall.json"), _tool, () => Windows(false, true), new FakeTimeProvider(), new ListLogger(), _prompt, rules);

        var found = await firewall.BlockRulesAsync(CancellationToken.None);

        var rule = Assert.Single(found);
        Assert.Equal("jellyfin.exe|TCP|public", rule.Name + "|" + rule.Protocol + "|" + rule.Profiles);
        Assert.Equal(1, rules.Reads);
        Assert.DoesNotContain(_tool.Ran, c => c.Args.Contains("verbose"));
    }

    [Fact]
    public void Only_enabled_inbound_block_rules_for_Jellyfins_program_are_taken_from_the_API()
    {
        var api = new[]
        {
            new WindowsRule("jellyfin.exe", true, 1, 0, 6, 4, Program),
            new WindowsRule("jellyfin.exe", true, 1, 0, 17, 4, @"c:\program files\jellyfin\server\JELLYFIN.EXE"),
            new WindowsRule("jellyfin.exe", true, 1, 1, 6, 2, Program),
            new WindowsRule("Old Jellyfin", false, 1, 0, 256, 7, Program),
            new WindowsRule("Outbound", true, 2, 0, 256, 7, Program),
            new WindowsRule("Some game", true, 1, 0, 256, 7, @"C:\Games\game.exe"),
            new WindowsRule("No program", true, 1, 0, 256, 7, null),
            new WindowsRule("Jellyfin Server", true, 1, 0, 256, 3, Program),
            new WindowsRule("Everywhere", true, 1, 0, 256, int.MaxValue, Program),
        };

        var found = FirewallCommands.Blocks(api, Program);

        Assert.Equal(
            new[] { "jellyfin.exe|TCP|public", "jellyfin.exe|UDP|public", "Jellyfin Server|any|domain,private", "Everywhere|any|domain,private,public" },
            found.Select(b => b.Name + "|" + b.Protocol + "|" + b.Profiles));
        Assert.Empty(FirewallCommands.Blocks(Array.Empty<WindowsRule>(), Program));
        Assert.Empty(FirewallCommands.Blocks(api, string.Empty));
    }

    [Fact]
    public async Task When_the_firewall_API_cannot_be_read_nothing_is_shown()
    {
        _tool.Answer = c => new ProcessResult(0, c.Args.Contains("verbose") ? Inbound : "Ok.");
        var firewall = new HostFirewall(_folder.File("firewall.json"), _tool, () => Windows(false, true), new FakeTimeProvider(), new ListLogger(), _prompt, new Rules());

        Assert.Empty(await firewall.BlockRulesAsync(CancellationToken.None));
    }

    /// <summary>A Windows machine whose inbound list holds <see cref="Inbound"/> until each block rule is deleted.</summary>
    private List<BlockRule> BlockingWindows()
    {
        var present = FirewallCommands.ParseBlocks(Inbound, Program).ToList();
        string Value(CommandLine c, string key) => c.Args.FirstOrDefault(a => a.StartsWith(key + "=", StringComparison.Ordinal))?[(key.Length + 1)..] ?? string.Empty;
        ProcessResult Answer(CommandLine c)
        {
            if (c.Args.Contains("verbose"))
            {
                var text = string.Join("\r\n\r\n", present.Select(b => $"Rule Name: {b.Name}\r\nEnabled: Yes\r\nDirection: In\r\nProfiles: {b.Profiles}\r\nProtocol: {b.Protocol}\r\nProgram: {b.Program}\r\nAction: Block"));
                return new ProcessResult(0, text);
            }

            if (c.Args.Contains("delete"))
            {
                var protocol = Value(c, "protocol");
                present.RemoveAll(b => b.Name == Value(c, "name") && b.Profiles == Value(c, "profile") && (protocol.Length == 0 || b.Protocol == protocol));
            }

            if (c.Args.Contains("add") && c.Args.Contains("action=block"))
            {
                present.Add(new BlockRule(Value(c, "name"), Value(c, "protocol"), Value(c, "profile"), Value(c, "program")));
            }

            return new ProcessResult(0, "Ok.");
        }

        _tool.Answer = Answer;
        _prompt.Answer = c =>
        {
            Answer(c);
            return new ElevatedResult(PromptOutcome.Ran);
        };
        return present;
    }

    [Fact]
    public async Task The_block_rules_are_removed_with_one_prompt_per_name_recorded_first_and_put_back_on_Remove()
    {
        var present = BlockingWindows();
        var firewall = Make(Windows(false, true));
        var recordedDuring = 0;
        _prompt.During = () => recordedDuring = Math.Max(recordedDuring, firewall.RemovedBlocks.Count);

        var result = await firewall.RemoveBlocksAsync(CancellationToken.None);

        Assert.Equal(FirewallOutcome.Removed, result.Outcome);
        Assert.Empty(present);
        Assert.Equal(2, _prompt.Asked.Count);
        Assert.DoesNotContain(_prompt.Asked[0].Command.Args, a => a.StartsWith("protocol=", StringComparison.Ordinal));
        Assert.Equal(3, recordedDuring);
        Assert.Equal(3, firewall.RemovedBlocks.Count);

        var removed = await firewall.CloseAllAsync(CancellationToken.None);

        Assert.Equal(FirewallOutcome.Removed, Assert.Single(removed).Outcome);
        Assert.Equal(3, present.Count);
        Assert.Empty(firewall.RemovedBlocks);
    }

    [Fact]
    public async Task A_declined_block_fix_records_nothing_and_gives_steps()
    {
        BlockingWindows();
        _prompt.Answer = _ => new ElevatedResult(PromptOutcome.Declined);
        var firewall = Make(Windows(false, true));

        var result = await firewall.RemoveBlocksAsync(CancellationToken.None);

        Assert.Equal(FirewallOutcome.Declined, result.Outcome);
        Assert.Equal("windows-blocks", result.Steps!.Kind);
        Assert.Empty(firewall.RemovedBlocks);
    }

    [Fact]
    public async Task An_elevated_service_removes_the_block_rules_without_a_prompt()
    {
        var present = BlockingWindows();
        var firewall = Make(Windows(true, false));

        var result = await firewall.RemoveBlocksAsync(CancellationToken.None);

        Assert.Equal(FirewallOutcome.Removed, result.Outcome);
        Assert.Empty(present);
        Assert.Empty(_prompt.Asked);
    }
}
