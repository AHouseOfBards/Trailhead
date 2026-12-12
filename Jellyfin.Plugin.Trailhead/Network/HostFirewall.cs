using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Campground.Shared.Storage;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Trailhead.Network;

/// <summary>A program and its arguments, kept apart: arguments go to the OS as a list, never through a shell string.</summary>
internal sealed record CommandLine(string File, IReadOnlyList<string> Args);

internal sealed record ProcessResult(int ExitCode, string Output);

/// <summary>Runs a built-in OS tool. A seam: tests check the arguments and never add a real rule.</summary>
internal interface IProcessRunner
{
    Task<ProcessResult> RunAsync(CommandLine command, CancellationToken ct);
}

internal sealed class SystemProcessRunner : IProcessRunner
{
    internal static readonly SystemProcessRunner Instance = new();

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);
    private const int MaxOutput = 64 * 1024;

    public Task<ProcessResult> RunAsync(CommandLine command, CancellationToken ct) => RunAsync(command, ct, Timeout);

    internal async Task<ProcessResult> RunAsync(CommandLine command, CancellationToken ct, TimeSpan limit)
    {
        var start = new ProcessStartInfo(command.File)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
        };
        foreach (var a in command.Args)
        {
            start.ArgumentList.Add(a);
        }

        using var process = Process.Start(start) ?? throw new InvalidOperationException("The program didn't start.");
        process.StandardInput.Close();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(limit);
        var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
            }

            throw;
        }

        var text = (await stdout.ConfigureAwait(false)) + (await stderr.ConfigureAwait(false));
        return new ProcessResult(process.ExitCode, text.Length > MaxOutput ? text[..MaxOutput] : text);
    }
}

internal enum PromptOutcome
{
    /// <summary>The admin approved and the program ran. On Windows its exit code isn't seen: read the rule back.</summary>
    Ran,

    /// <summary>The admin said no, or left the prompt until it timed out.</summary>
    Declined,

    /// <summary>No prompt can appear here.</summary>
    Unavailable,
}

internal sealed record ElevatedResult(PromptOutcome Outcome, int ExitCode = -1, string Output = "");

/// <summary>Runs a firewall tool through the system's admin prompt (UAC, pkexec). A seam: tests never show one.</summary>
internal interface IElevatedRunner
{
    Task<ElevatedResult> RunElevatedAsync(CommandLine command, string? prompter, CancellationToken ct);
}

/// <summary>For anything that isn't the real server: there is no prompt.</summary>
internal sealed class NoPrompt : IElevatedRunner
{
    internal static readonly NoPrompt Instance = new();

    public Task<ElevatedResult> RunElevatedAsync(CommandLine command, string? prompter, CancellationToken ct) => Task.FromResult(new ElevatedResult(PromptOutcome.Unavailable));
}

internal sealed class SystemElevatedRunner : IElevatedRunner
{
    internal static readonly SystemElevatedRunner Instance = new();

    // Long enough to walk to the server and read the prompt. UAC itself never times out, so this is ours.
    private static readonly TimeSpan Wait = TimeSpan.FromMinutes(2);

    private const int Cancelled = 1223;

    public async Task<ElevatedResult> RunElevatedAsync(CommandLine command, string? prompter, CancellationToken ct)
    {
        if (OperatingSystem.IsWindows())
        {
            return await WindowsAsync(command, ct).ConfigureAwait(false);
        }

        if (prompter is null)
        {
            return new ElevatedResult(PromptOutcome.Unavailable);
        }

        // pkexec answers 126 when the dialog is dismissed and 127 when the password is refused.
        var args = new List<string> { command.File };
        args.AddRange(command.Args);
        var result = await SystemProcessRunner.Instance.RunAsync(new CommandLine(prompter, args), ct, Wait).ConfigureAwait(false);
        return result.ExitCode is 126 or 127
            ? new ElevatedResult(PromptOutcome.Declined, result.ExitCode, result.Output)
            : new ElevatedResult(PromptOutcome.Ran, result.ExitCode, result.Output);
    }

    private static async Task<ElevatedResult> WindowsAsync(CommandLine command, CancellationToken ct)
    {
        // runas needs the shell, and an elevated child can't hand its output to an unelevated parent, so nothing is
        // redirected: the caller reads the rule back instead.
        var start = new ProcessStartInfo(command.File)
        {
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden,
        };
        foreach (var a in command.Args)
        {
            start.ArgumentList.Add(a);
        }

        // Process.Start blocks until the prompt is answered, so it runs on its own thread and is waited on with a limit.
        var run = Task.Run(
            () =>
            {
                try
                {
                    using var process = Process.Start(start);
                    if (process is null)
                    {
                        return new ElevatedResult(PromptOutcome.Unavailable);
                    }

                    process.WaitForExit((int)Wait.TotalMilliseconds);
                    return new ElevatedResult(PromptOutcome.Ran, process.HasExited ? process.ExitCode : -1);
                }
                catch (System.ComponentModel.Win32Exception e) when (e.NativeErrorCode == Cancelled)
                {
                    return new ElevatedResult(PromptOutcome.Declined);
                }
                catch (System.ComponentModel.Win32Exception)
                {
                    return new ElevatedResult(PromptOutcome.Unavailable);
                }
            },
            CancellationToken.None);
        try
        {
            return await run.WaitAsync(Wait, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return new ElevatedResult(PromptOutcome.Declined);
        }
    }
}

internal enum HostOs
{
    Other,
    Windows,
    Linux,
}

internal enum LinuxFirewall
{
    None,
    Ufw,
    Firewalld,
}

/// <summary>What decides how a rule is made. Detected once per call; a test builds any combination.</summary>
/// <param name="Tool">The firewall program's full path in a system folder, or null (never a writable path).</param>
/// <param name="CanPrompt">An admin prompt can appear on this server's screen: Windows in a desktop session, or Linux with a desktop and pkexec.</param>
/// <param name="Prompter">pkexec's path on Linux; null on Windows (UAC needs no program).</param>
internal sealed record FirewallEnvironment(HostOs Os, Privilege Privilege, bool InDocker, LinuxFirewall Linux, string? Tool, string ProgramPath, bool CanPrompt = false, string? Prompter = null);

/// <summary>
/// What the page needs to write click-by-click steps for one rule: the tool, the rule's name, the ports, the program
/// and the profiles. The page has the words.
/// </summary>
internal sealed record FirewallSteps(string Kind, bool Add, string Name, string Ports, string Protocol, string Program, string Profiles);

/// <summary>An inbound block rule for Jellyfin's program (Windows' first-run popup, Cancel pressed). Kept to put back on Remove.</summary>
internal sealed record BlockRule(string Name, string Protocol, string Profiles, string Program);

internal enum FirewallOutcome
{
    /// <summary>Trailhead added the rule (or found its own rule by name) and recorded it.</summary>
    Added,

    /// <summary>The port was already open by a rule that isn't Trailhead's. Not recorded, so Remove leaves it.</summary>
    AlreadyOpen,

    /// <summary>No host firewall is active (Linux without ufw or firewalld).</summary>
    NothingNeeded,

    /// <summary>
    /// Trailhead may not change the firewall and no admin prompt can appear: <see cref="FirewallResult.Steps"/> says how
    /// by hand. On Linux <see cref="FirewallResult.Command"/> also carries the exact command for server admins.
    /// </summary>
    Manual,

    /// <summary>The admin prompt appeared and was declined or left to time out. Steps as for <see cref="Manual"/>.</summary>
    Declined,

    /// <summary>In Docker the host side is the compose <c>ports:</c> entry, in <see cref="FirewallResult.Command"/>.</summary>
    Docker,

    /// <summary>Removed (or already gone) and taken off the list.</summary>
    Removed,

    /// <summary>The tool said no. The rule wasn't recorded (open) or stays recorded (close).</summary>
    Failed,
}

internal sealed record FirewallResult(FirewallOutcome Outcome, string RuleName, string? Command = null, FirewallSteps? Steps = null);

internal static class FirewallKinds
{
    internal const string Netsh = "netsh";
    internal const string Ufw = "ufw";
    internal const string Firewalld = "firewalld";
}

/// <param name="State">"active" once the tool said yes; "pending" just before it is asked; "shown" when the admin was given the command.</param>
/// <param name="LastPort">The end of a ports.v1 range; 0 for one port (every rule made before port ranges existed).</param>
/// <param name="MovingTo">The port the rule is being moved to (Edge had to take another port), written before the
/// tool is asked; 0 when it isn't moving. While set, the rule may be on either port, so Remove deletes it by name.</param>
internal sealed record FirewallRecord(string Id, string Name, string Kind, int Port, string Protocol, string Program, string State, DateTimeOffset RecordedAt, int LastPort = 0, int MovingTo = 0)
{
    internal PortSpan Span => new(Protocol, Port, LastPort == 0 ? Port : LastPort);
}

/// <summary>A protocol and an inclusive port range, written the way each firewall tool wants it. Checked when made.</summary>
internal sealed record PortSpan
{
    internal PortSpan(string protocol, int first, int last)
    {
        Protocol = protocol.ToUpperInvariant() is "TCP" or "UDP" ? protocol.ToUpperInvariant() : throw new ArgumentException("Protocol must be TCP or UDP.", nameof(protocol));
        if (first is < 1 or > 65535 || last is < 1 or > 65535 || last < first)
        {
            throw new ArgumentOutOfRangeException(nameof(first), "A port range is 1 to 65535, first to last.");
        }

        First = first;
        Last = last;
    }

    internal string Protocol { get; }

    internal int First { get; }

    internal int Last { get; }

    internal string Netsh => First == Last ? N(First) : N(First) + "-" + N(Last);

    internal string Ufw => (First == Last ? N(First) : N(First) + ":" + N(Last)) + "/" + Protocol.ToLowerInvariant();

    internal string Firewalld => (First == Last ? N(First) : N(First) + "-" + N(Last)) + "/" + Protocol.ToLowerInvariant();

    internal static PortSpan Tcp(int port) => new("TCP", port, port);

    private static string N(int port) => port.ToString(CultureInfo.InvariantCulture);
}

internal sealed class FirewallFile
{
    public List<FirewallRecord> Rules { get; set; } = new();

    /// <summary>Windows block rules for Jellyfin that Trailhead removed on the admin's press, to put back on Remove.</summary>
    public List<BlockRule> RemovedBlocks { get; set; } = new();
}

/// <summary>
/// The commands, built as argument lists. Windows: <c>netsh advfirewall firewall</c>, inbound TCP, scoped to
/// Jellyfin's program and the port, profiles Private and Domain (a Public network is reported, and gets its own
/// rule only when the admin presses "Allow Trailhead on this network").
/// Linux: ufw (the rule carries the name as its comment) or firewalld (a port has no name there, so the name lives
/// only in Trailhead's list, and a port that was already open is never recorded as ours).
/// </summary>
internal static partial class FirewallCommands
{
    internal static string RuleName(string id) => "Trailhead " + id;

    [GeneratedRegex("^[A-Za-z0-9-]{1,40}$")]
    private static partial Regex IdPattern();

    internal static void CheckId(string id)
    {
        if (!IdPattern().IsMatch(id))
        {
            throw new ArgumentException("A rule id is 1 to 40 letters, digits or hyphens.", nameof(id));
        }
    }

    internal static void CheckProgram(string program)
    {
        // A quote would end the value in the command shown to the admin. No Windows path has one.
        if (program.Length == 0 || program.Contains('"', StringComparison.Ordinal) || program.Contains('\n', StringComparison.Ordinal) || program.Contains('\r', StringComparison.Ordinal))
        {
            throw new ArgumentException("The program path can't be used in a firewall rule.", nameof(program));
        }
    }

    internal static string Netsh(string systemDirectory) => Path.Combine(systemDirectory, "netsh.exe");

    /// <summary>The profiles Trailhead's usual rule covers.</summary>
    internal const string PrivateProfiles = "private,domain";

    /// <summary>
    /// the admin pressed "Allow Trailhead on this network" on a network Windows calls Public. A separate rule, so
    /// the usual one never widens by itself and Remove deletes each by its own name.
    /// </summary>
    internal const string PublicProfile = "public";

    internal static CommandLine WindowsAdd(string netsh, string name, int port, string program, string profiles = PrivateProfiles)
        => WindowsAdd(netsh, name, PortSpan.Tcp(port), program, profiles);

    internal static CommandLine WindowsAdd(string netsh, string name, PortSpan span, string program, string profiles = PrivateProfiles) => new(netsh, new[]
    {
        "advfirewall", "firewall", "add", "rule",
        "name=" + name, "dir=in", "action=allow", "protocol=" + span.Protocol, "localport=" + span.Netsh, "program=" + program,
        "profile=" + Profiles(profiles), "enable=yes",
    });

    internal static CommandLine WindowsDelete(string netsh, string name, int port, string program) => WindowsDelete(netsh, name, PortSpan.Tcp(port), program);

    internal static CommandLine WindowsDelete(string netsh, string name, PortSpan span, string program) => new(netsh, new[]
    {
        "advfirewall", "firewall", "delete", "rule", "name=" + name, "dir=in", "protocol=" + span.Protocol, "localport=" + span.Netsh, "program=" + program,
    });

    internal static CommandLine WindowsShow(string netsh, string name) => new(netsh, new[] { "advfirewall", "firewall", "show", "rule", "name=" + name });

    /// <summary>Moves Trailhead's own rule (found by its name) to another port: one command, so one admin prompt.</summary>
    internal static CommandLine WindowsSetPort(string netsh, string name, int port) => new(netsh, new[]
    {
        "advfirewall", "firewall", "set", "rule", "name=" + name, "dir=in", "new", "localport=" + Port(port),
    });

    /// <summary>A rule part way through a move may hold either port, so it is deleted by its name, which is Trailhead's alone.</summary>
    internal static CommandLine WindowsDeleteNamed(string netsh, string name) => new(netsh, new[] { "advfirewall", "firewall", "delete", "rule", "name=" + name, "dir=in" });

    /// <summary>Every inbound rule, verbose so the program is listed. Read-only, needs no admin.</summary>
    internal static CommandLine WindowsShowInbound(string netsh) => new(netsh, new[] { "advfirewall", "firewall", "show", "rule", "name=all", "dir=in", "verbose" });

    // delete has no action= filter, so the protocol and profiles narrow it to the block rule: Windows' popup makes
    // the allow rules for the other profiles under the same name.
    internal static CommandLine WindowsDeleteBlock(string netsh, BlockRule rule) => new(netsh, BlockFilter("delete", rule));

    internal static CommandLine WindowsAddBlock(string netsh, BlockRule rule) => new(netsh, new[]
    {
        "advfirewall", "firewall", "add", "rule", "name=" + rule.Name, "dir=in", "action=block", "program=" + rule.Program,
        "protocol=" + rule.Protocol, "profile=" + rule.Profiles, "enable=yes",
    });

    private static string[] BlockFilter(string verb, BlockRule rule)
    {
        var args = new List<string> { "advfirewall", "firewall", verb, "rule", "name=" + rule.Name, "dir=in", "program=" + rule.Program, "profile=" + rule.Profiles };
        if (rule.Protocol != "any")
        {
            args.Add("protocol=" + rule.Protocol);
        }

        return args.ToArray();
    }

    /// <summary>
    /// The enabled inbound block rules for <paramref name="program"/>, from the firewall API's numbers. The profiles
    /// are written in the order netsh's <c>profile=</c> takes them.
    /// </summary>
    internal static IReadOnlyList<BlockRule> Blocks(IEnumerable<WindowsRule> rules, string program)
    {
        var found = new List<BlockRule>();
        var wanted = Normalise(program);
        if (wanted.Length == 0)
        {
            return found;
        }

        foreach (var r in rules)
        {
            if (!r.Enabled || r.Direction != ComWindowsRules.DirectionIn || r.Action != ComWindowsRules.ActionBlock
                || r.Name.Length == 0 || r.Name.Contains('"', StringComparison.Ordinal)
                || r.Program is not { } path || Normalise(path) != wanted)
            {
                continue;
            }

            var protocol = r.Protocol switch
            {
                ComWindowsRules.ProtocolTcp => "TCP",
                ComWindowsRules.ProtocolUdp => "UDP",
                _ => "any",
            };
            var names = new List<string>();
            if ((r.Profiles & ComWindowsRules.ProfileDomain) != 0)
            {
                names.Add("domain");
            }

            if ((r.Profiles & ComWindowsRules.ProfilePrivate) != 0)
            {
                names.Add("private");
            }

            if ((r.Profiles & ComWindowsRules.ProfilePublic) != 0)
            {
                names.Add("public");
            }

            var rule = new BlockRule(r.Name, protocol, names.Count == 0 ? "any" : string.Join(',', names), path);
            if (!found.Contains(rule))
            {
                found.Add(rule);
            }
        }

        return found;
    }

    /// <summary>
    /// The enabled inbound block rules for <paramref name="program"/> in <c>show rule ... verbose</c> output. Rules are
    /// blocks of "Key: value" lines split by blank lines; values can hold colons (C:\...), so a line splits at its first
    /// colon only. Keys and values are in the display language, so this finds nothing on a non-English Windows; it is
    /// kept only as the test seam's reader (a fake netsh) and production reads the firewall API (<see cref="Blocks"/>).
    /// </summary>
    internal static IReadOnlyList<BlockRule> ParseBlocks(string output, string program)
    {
        var found = new List<BlockRule>();
        var wanted = Normalise(program);
        if (wanted.Length == 0)
        {
            return found;
        }

        var block = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        void Flush()
        {
            if (block.TryGetValue("Rule Name", out var name) && name.Length > 0
                && block.GetValueOrDefault("Enabled", string.Empty).Equals("Yes", StringComparison.OrdinalIgnoreCase)
                && block.GetValueOrDefault("Direction", string.Empty).Equals("In", StringComparison.OrdinalIgnoreCase)
                && block.GetValueOrDefault("Action", string.Empty).Equals("Block", StringComparison.OrdinalIgnoreCase)
                && Normalise(block.GetValueOrDefault("Program", string.Empty)) == wanted
                && !name.Contains('"', StringComparison.Ordinal))
            {
                var protocol = block.GetValueOrDefault("Protocol", "Any").ToUpperInvariant() switch
                {
                    "TCP" => "TCP",
                    "UDP" => "UDP",
                    _ => "any",
                };
                var profiles = string.Join(',', block.GetValueOrDefault("Profiles", string.Empty)
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(p => p.ToLowerInvariant())
                    .Where(p => p is "domain" or "private" or "public"));
                var rule = new BlockRule(name, protocol, profiles.Length == 0 ? "any" : profiles, block["Program"]);
                if (!found.Contains(rule))
                {
                    found.Add(rule);
                }
            }

            block.Clear();
        }

        foreach (var raw in output.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Trim().Length == 0)
            {
                Flush();
                continue;
            }

            var colon = line.IndexOf(':', StringComparison.Ordinal);
            if (colon <= 0)
            {
                continue;
            }

            var key = line[..colon].Trim();
            if (key.Equals("Rule Name", StringComparison.OrdinalIgnoreCase))
            {
                // A new rule can start without a blank line in between.
                Flush();
            }

            block[key] = line[(colon + 1)..].Trim();
        }

        Flush();
        return found;
    }

    private static string Normalise(string path)
    {
        var expanded = Environment.ExpandEnvironmentVariables(path.Trim().Trim('"'));
        return expanded.Replace('/', '\\').ToUpperInvariant();
    }

    /// <summary>ufw's own list; needs root, like every ufw command.</summary>
    internal static CommandLine UfwStatus(string ufw) => new(ufw, new[] { "status" });

    /// <summary>
    /// Whether <c>ufw status</c> already holds an allow rule for exactly this port and protocol from anywhere, and whose
    /// it is. Null: none. "ours": it carries our name as its comment.
    /// </summary>
    internal static string? UfwExisting(string status, PortSpan span, string name)
    {
        foreach (var raw in status.Split('\n'))
        {
            var line = raw.Trim();
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 3 && parts[0] == span.Ufw && parts[1] == "ALLOW" && (parts[2] == "Anywhere" || parts[2] == "IN"))
            {
                return line.EndsWith("# " + name, StringComparison.Ordinal) ? "ours" : "admin";
            }
        }

        return null;
    }

    internal static CommandLine UfwAdd(string ufw, string name, int port) => UfwAdd(ufw, name, PortSpan.Tcp(port));

    internal static CommandLine UfwAdd(string ufw, string name, PortSpan span) => new(ufw, new[] { "allow", span.Ufw, "comment", name });

    internal static CommandLine UfwDelete(string ufw, int port) => UfwDelete(ufw, PortSpan.Tcp(port));

    internal static CommandLine UfwDelete(string ufw, PortSpan span) => new(ufw, new[] { "delete", "allow", span.Ufw });

    internal static CommandLine FirewalldQuery(string tool, int port) => FirewalldQuery(tool, PortSpan.Tcp(port));

    internal static CommandLine FirewalldQuery(string tool, PortSpan span) => new(tool, new[] { "--query-port=" + span.Firewalld });

    internal static CommandLine[] FirewalldAdd(string tool, int port) => FirewalldAdd(tool, PortSpan.Tcp(port));

    // Permanent and runtime separately: a --reload would also drop every other runtime-only rule on the machine.
    internal static CommandLine[] FirewalldAdd(string tool, PortSpan span) => new[]
    {
        new CommandLine(tool, new[] { "--permanent", "--add-port=" + span.Firewalld }),
        new CommandLine(tool, new[] { "--add-port=" + span.Firewalld }),
    };

    internal static CommandLine[] FirewalldRemove(string tool, int port) => FirewalldRemove(tool, PortSpan.Tcp(port));

    internal static CommandLine[] FirewalldRemove(string tool, PortSpan span) => new[]
    {
        new CommandLine(tool, new[] { "--permanent", "--remove-port=" + span.Firewalld }),
        new CommandLine(tool, new[] { "--remove-port=" + span.Firewalld }),
    };

    /// <summary>The command an admin types, as one line. Windows: in an administrator prompt. Linux: with sudo.</summary>
    internal static string ForAdmin(string kind, bool add, string name, int port, string program, string profiles = PrivateProfiles)
        => ForAdmin(kind, add, name, PortSpan.Tcp(port), program, profiles);

    internal static string ForAdmin(string kind, bool add, string name, PortSpan span, string program, string profiles = PrivateProfiles) => kind switch
    {
        FirewallKinds.Netsh => add
            ? $"netsh advfirewall firewall add rule name=\"{name}\" dir=in action=allow protocol={span.Protocol} localport={span.Netsh} program=\"{program}\" profile={Profiles(profiles)} enable=yes"
            : $"netsh advfirewall firewall delete rule name=\"{name}\" dir=in protocol={span.Protocol} localport={span.Netsh} program=\"{program}\"",
        FirewallKinds.Ufw => add
            ? $"sudo ufw allow {span.Ufw} comment '{name}'"
            : $"sudo ufw delete allow {span.Ufw}",
        _ => add
            ? $"sudo firewall-cmd --permanent --add-port={span.Firewalld} && sudo firewall-cmd --add-port={span.Firewalld}"
            : $"sudo firewall-cmd --permanent --remove-port={span.Firewalld} && sudo firewall-cmd --remove-port={span.Firewalld}",
    };

    /// <summary>The compose <c>ports:</c> entry for a plugin's range (ports.v1).</summary>
    internal static string DockerPorts(PortSpan span)
    {
        var range = span.First == span.Last ? Port(span.First) : Port(span.First) + "-" + Port(span.Last);
        return "ports:\n  - \"" + range + ":" + range + "/" + span.Protocol.ToLowerInvariant() + "\"\n";
    }

    /// <summary>The compose <c>ports:</c> entries: host 443 to the container's port when asked, and the port to itself.</summary>
    internal static string DockerPorts(int port, bool alsoHost443)
    {
        var text = new StringBuilder("ports:\n");
        if (alsoHost443)
        {
            text.Append("  - \"443:").Append(Port(port)).Append("\"\n");
        }

        text.Append("  - \"").Append(Port(port)).Append(':').Append(Port(port)).Append("\"\n");
        return text.ToString();
    }

    // Only the two values above: a profile list is never built from anything else.
    private static string Profiles(string profiles) => profiles is PrivateProfiles or PublicProfile
        ? profiles
        : throw new ArgumentException("Not a profile list Trailhead uses.", nameof(profiles));

    private static string Port(int port) => port is >= 1 and <= 65535
        ? port.ToString(CultureInfo.InvariantCulture)
        : throw new ArgumentOutOfRangeException(nameof(port), "A port is 1 to 65535.");
}

/// <summary>
/// Host firewall rules for Trailhead's ports. Every rule it adds is recorded first, named
/// <c>Trailhead &lt;id&gt;</c>, and removed on Remove. A rule the admin made from Trailhead's command is found by that
/// name and treated the same way. Nothing here ever asks anyone to run a program from a writable path.
/// </summary>
internal sealed class HostFirewall
{
    private readonly AtomicJsonFile _file;
    private readonly IProcessRunner _runner;
    private readonly Func<FirewallEnvironment> _environment;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly IElevatedRunner _elevated;
    private readonly IWindowsRuleSource? _rules;
    private int _prompting;

    /// <param name="elevated">The admin prompt. Left out, there is none, so no test can ever show a real one.</param>
    /// <param name="rules">
    /// Where Windows' rules are read for the block-rule check. Production passes the firewall API. Left out, the rules
    /// come from netsh through <paramref name="runner"/>, so a test's fake netsh stays the one source.
    /// </param>
    internal HostFirewall(string path, IProcessRunner runner, Func<FirewallEnvironment> environment, TimeProvider time, ILogger logger, IElevatedRunner? elevated = null, IWindowsRuleSource? rules = null)
    {
        _file = new AtomicJsonFile(path);
        _runner = runner;
        _rules = rules;
        _elevated = elevated ?? NoPrompt.Instance;
        _environment = environment;
        _time = time;
        _logger = logger;
    }

    internal IReadOnlyList<FirewallRecord> Recorded => _file.Load<FirewallFile>()?.Rules ?? new List<FirewallRecord>();

    /// <summary>What this machine is, for <see cref="FirewallEnvironment"/>. Tool paths only in root-owned system folders.</summary>
    internal static FirewallEnvironment Detect(IFileProbe files, IReadOnlyList<Nic> nics)
    {
        var privilege = Elevation.Current(files);
        var program = Environment.ProcessPath ?? string.Empty;
        var docker = ContainerCheck.InContainer(files);
        if (OperatingSystem.IsWindows())
        {
            return new FirewallEnvironment(HostOs.Windows, privilege, docker, LinuxFirewall.None, FirewallCommands.Netsh(Environment.SystemDirectory), program, WindowsDesktop());
        }

        if (!OperatingSystem.IsLinux())
        {
            return new FirewallEnvironment(HostOs.Other, privilege, docker, LinuxFirewall.None, null, program);
        }

        // pkexec needs a desktop to show its dialog on; a headless server gets the steps instead.
        var desktop = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));
        var pkexec = desktop ? new[] { "/usr/bin/pkexec", "/bin/pkexec" }.FirstOrDefault(files.Exists) : null;

        var ufwOn = (files.ReadText("/etc/ufw/ufw.conf") ?? string.Empty).Split('\n').Any(l => l.Trim() is "ENABLED=yes" or "ENABLED=\"yes\"");
        var ufw = new[] { "/usr/sbin/ufw", "/sbin/ufw" }.FirstOrDefault(files.Exists);
        if (ufwOn && ufw is not null)
        {
            return new FirewallEnvironment(HostOs.Linux, privilege, docker, LinuxFirewall.Ufw, ufw, program, pkexec is not null, pkexec);
        }

        var tool = new[] { "/usr/bin/firewall-cmd", "/bin/firewall-cmd", "/usr/sbin/firewall-cmd" }.FirstOrDefault(files.Exists);
        if (tool is not null && FirewalldRunning(files))
        {
            return new FirewallEnvironment(HostOs.Linux, privilege, docker, LinuxFirewall.Firewalld, tool, program, pkexec is not null, pkexec);
        }

        return new FirewallEnvironment(HostOs.Linux, privilege, docker, LinuxFirewall.None, null, program);
    }

    // A service runs in session 0, where a UAC prompt has no screen to appear on.
    private static bool WindowsDesktop()
    {
        try
        {
            using var self = Process.GetCurrentProcess();
            return Environment.UserInteractive && self.SessionId != 0;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static bool FirewalldRunning(IFileProbe files)
    {
        foreach (var pidFile in new[] { "/run/firewalld.pid", "/var/run/firewalld.pid" })
        {
            var pid = files.ReadText(pidFile)?.Trim();
            if (!string.IsNullOrEmpty(pid) && int.TryParse(pid, NumberStyles.None, CultureInfo.InvariantCulture, out _) && files.Exists("/proc/" + pid + "/status"))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>True while an admin prompt is up on the server's screen, so the page can say "Approve the prompt on the server".</summary>
    internal bool Prompting => Volatile.Read(ref _prompting) > 0;

    /// <summary>Opens <paramref name="port"/> (TCP) for Jellyfin. <paramref name="alsoHost443"/> only shapes the Docker line.</summary>
    internal async Task<FirewallResult> OpenAsync(string id, int port, bool alsoHost443, CancellationToken ct)
    {
        FirewallCommands.CheckId(id);
        var env = _environment();
        if (env.InDocker)
        {
            return new FirewallResult(FirewallOutcome.Docker, FirewallCommands.RuleName(id), FirewallCommands.DockerPorts(port, alsoHost443));
        }

        return await OpenRuleAsync(env, id, PortSpan.Tcp(port), FirewallCommands.PrivateProfiles, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// A ports.v1 range for another plugin: the same rules as Trailhead's own (recorded first, named, Jellyfin's program
    /// only on Windows, the admin prompt or steps when not allowed), for TCP or UDP and a range. Private and Domain
    /// only: a Public network is never opened for a plugin.
    /// </summary>
    internal async Task<FirewallResult> OpenSpanAsync(string id, PortSpan span, CancellationToken ct)
    {
        FirewallCommands.CheckId(id);
        var env = _environment();
        if (env.InDocker)
        {
            return new FirewallResult(FirewallOutcome.Docker, FirewallCommands.RuleName(id), FirewallCommands.DockerPorts(span));
        }

        return await OpenRuleAsync(env, id, span, FirewallCommands.PrivateProfiles, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// adds Trailhead's rule for the Public profile too, as its own rule <c>Trailhead &lt;id&gt;</c>, for Jellyfin's
    /// program and <paramref name="port"/> only. Windows only, and only when the admin pressed the button: a Public
    /// network is never opened silently.
    /// </summary>
    internal async Task<FirewallResult> OpenOnPublicAsync(string id, int port, CancellationToken ct)
    {
        FirewallCommands.CheckId(id);
        var env = _environment();
        if (env.InDocker || env.Os != HostOs.Windows || env.Tool is null)
        {
            return new FirewallResult(FirewallOutcome.NothingNeeded, FirewallCommands.RuleName(id));
        }

        return await OpenRuleAsync(env, id, PortSpan.Tcp(port), FirewallCommands.PublicProfile, ct).ConfigureAwait(false);
    }

    private async Task<FirewallResult> OpenRuleAsync(FirewallEnvironment env, string id, PortSpan span, string profiles, CancellationToken ct)
    {
        var name = FirewallCommands.RuleName(id);
        var last = span.Last == span.First ? 0 : span.Last;
        FirewallRecord Record(string kind, string state) => new(id, name, kind, span.First, span.Protocol, env.ProgramPath, state, Now, last);
        switch (env.Os)
        {
            case HostOs.Windows when env.Tool is { } netsh:
                FirewallCommands.CheckProgram(env.ProgramPath);
                if (await SucceedsAsync(FirewallCommands.WindowsShow(netsh, name), ct).ConfigureAwait(false))
                {
                    // Ours by its name: the admin followed Trailhead's steps, or an earlier run added it.
                    Put(Record(FirewallKinds.Netsh, "active"));
                    return new FirewallResult(FirewallOutcome.Added, name);
                }

                var add = new[] { FirewallCommands.WindowsAdd(netsh, name, span, env.ProgramPath, profiles) };
                return env.Privilege.Elevated
                    ? await AddAsync(Record(FirewallKinds.Netsh, "pending"), add, ct, profiles).ConfigureAwait(false)
                    : await AskAsync(env, Record(FirewallKinds.Netsh, "pending"), add, profiles, ct).ConfigureAwait(false);

            case HostOs.Linux when env.Linux == LinuxFirewall.Ufw && env.Tool is { } ufw:
                var ufwAdd = new[] { FirewallCommands.UfwAdd(ufw, name, span) };
                if (!env.Privilege.NetAdmin)
                {
                    return await AskAsync(env, Record(FirewallKinds.Ufw, "pending"), ufwAdd, profiles, ct).ConfigureAwait(false);
                }

                // Look before adding: ufw would put our comment on the admin's identical rule, and its delete matches
                // by rule, not comment, so Remove would then take the admin's own rule away.
                var status = await RunAsync(FirewallCommands.UfwStatus(ufw), ct).ConfigureAwait(false);
                switch (status.ExitCode == 0 ? FirewallCommands.UfwExisting(status.Output, span, name) : null)
                {
                    case "admin":
                        return new FirewallResult(FirewallOutcome.AlreadyOpen, name);
                    case "ours":
                        Put(Record(FirewallKinds.Ufw, "active"));
                        return new FirewallResult(FirewallOutcome.Added, name);
                }

                return await AddAsync(Record(FirewallKinds.Ufw, "pending"), ufwAdd, ct).ConfigureAwait(false);

            case HostOs.Linux when env.Linux == LinuxFirewall.Firewalld && env.Tool is { } fwd:
                if (await SucceedsAsync(FirewallCommands.FirewalldQuery(fwd, span), ct).ConfigureAwait(false))
                {
                    return new FirewallResult(FirewallOutcome.AlreadyOpen, name);
                }

                return env.Privilege.NetAdmin
                    ? await AddAsync(Record(FirewallKinds.Firewalld, "pending"), FirewallCommands.FirewalldAdd(fwd, span), ct).ConfigureAwait(false)
                    : await AskAsync(env, Record(FirewallKinds.Firewalld, "pending"), FirewallCommands.FirewalldAdd(fwd, span), profiles, ct).ConfigureAwait(false);

            default:
                return new FirewallResult(FirewallOutcome.NothingNeeded, name);
        }
    }

    /// <summary>
    /// The rule needs an admin. Asks through the system's prompt when one can appear on the server, and decides from
    /// the rule itself afterwards; otherwise records it as shown and hands back the steps (and, on Linux, the command).
    /// </summary>
    private async Task<FirewallResult> AskAsync(FirewallEnvironment env, FirewallRecord pending, IReadOnlyList<CommandLine> commands, string profiles, CancellationToken ct)
    {
        var steps = StepsFor(pending, true, profiles);
        var command = pending.Kind == FirewallKinds.Netsh ? null : FirewallCommands.ForAdmin(pending.Kind, true, pending.Name, pending.Span, pending.Program, profiles);
        if (!env.CanPrompt)
        {
            Put(pending with { State = "shown" });
            return new FirewallResult(FirewallOutcome.Manual, pending.Name, command, steps);
        }

        // Recorded first: an approved prompt whose answer is lost still leaves a rule Remove looks for.
        Put(pending);
        var ok = true;
        var declined = false;
        var output = new StringBuilder();
        foreach (var c in commands)
        {
            var r = await ElevateAsync(env, c, ct).ConfigureAwait(false);
            if (r.Outcome != PromptOutcome.Ran)
            {
                ok = false;
                declined = r.Outcome == PromptOutcome.Declined;
                break;
            }

            output.Append(r.Output);
            if (pending.Kind != FirewallKinds.Netsh && r.ExitCode != 0)
            {
                ok = false;
                break;
            }
        }

        var text = output.ToString();
        if (ok && ((pending.Kind == FirewallKinds.Ufw && AdminsUfwRule(text)) || (pending.Kind == FirewallKinds.Firewalld && text.Contains("ALREADY_ENABLED", StringComparison.Ordinal))))
        {
            Forget(pending);
            return new FirewallResult(FirewallOutcome.AlreadyOpen, pending.Name);
        }

        // An elevated netsh can't hand its answer to an unelevated Jellyfin, so the rule itself is the answer.
        var present = pending.Kind == FirewallKinds.Netsh && env.Tool is { } netsh
            ? await SucceedsAsync(FirewallCommands.WindowsShow(netsh, pending.Name), ct).ConfigureAwait(false)
            : ok;
        if (present)
        {
            Put(pending with { State = "active" });
            _logger.LogInformation("Trailhead added the firewall rule {Name} for port {Port} through the admin prompt.", pending.Name, pending.Port);
            return new FirewallResult(FirewallOutcome.Added, pending.Name);
        }

        Put(pending with { State = "shown" });
        return new FirewallResult(declined ? FirewallOutcome.Declined : FirewallOutcome.Manual, pending.Name, command, steps);
    }

    private static FirewallSteps StepsFor(FirewallRecord record, bool add, string profiles)
    {
        var kind = record.Kind switch
        {
            FirewallKinds.Netsh => "windows",
            FirewallKinds.Ufw => "ufw",
            _ => "firewalld",
        };
        var span = record.Span;
        var ports = span.First == span.Last
            ? span.First.ToString(CultureInfo.InvariantCulture)
            : span.First.ToString(CultureInfo.InvariantCulture) + "-" + span.Last.ToString(CultureInfo.InvariantCulture);
        return new FirewallSteps(kind, add, record.Name, ports, span.Protocol, record.Program, profiles);
    }

    /// <summary>Removes one recorded rule. Without the right to, asks through the admin prompt, or hands back steps and keeps the record.</summary>
    internal async Task<FirewallResult> CloseAsync(string id, CancellationToken ct)
    {
        var record = Recorded.FirstOrDefault(r => r.Id == id);
        if (record is null)
        {
            return new FirewallResult(FirewallOutcome.Removed, FirewallCommands.RuleName(id));
        }

        var env = _environment();
        var command = FirewallCommands.ForAdmin(record.Kind, false, record.Name, record.Span, record.Program);
        var steps = StepsFor(record, false, FirewallCommands.PrivateProfiles);
        switch (record.Kind)
        {
            case FirewallKinds.Netsh when env.Os == HostOs.Windows && env.Tool is { } netsh:
                if (!await SucceedsAsync(FirewallCommands.WindowsShow(netsh, record.Name), ct).ConfigureAwait(false))
                {
                    // Gone already (or never added from the steps shown): nothing left of ours.
                    return Forget(record);
                }

                var delete = record.MovingTo != 0
                    ? FirewallCommands.WindowsDeleteNamed(netsh, record.Name)
                    : FirewallCommands.WindowsDelete(netsh, record.Name, record.Span, record.Program);
                if (env.Privilege.Elevated)
                {
                    return await RemoveAsync(record, new[] { delete }, ct).ConfigureAwait(false);
                }

                if (!env.CanPrompt)
                {
                    return new FirewallResult(FirewallOutcome.Manual, record.Name, null, steps);
                }

                var asked = await ElevateAsync(env, delete, ct).ConfigureAwait(false);
                if (!await SucceedsAsync(FirewallCommands.WindowsShow(netsh, record.Name), ct).ConfigureAwait(false))
                {
                    _logger.LogInformation("Trailhead removed the firewall rule {Name} through the admin prompt.", record.Name);
                    return Forget(record);
                }

                return new FirewallResult(asked.Outcome == PromptOutcome.Declined ? FirewallOutcome.Declined : FirewallOutcome.Manual, record.Name, null, steps);

            case FirewallKinds.Ufw when env.Tool is { } ufw && env.Linux == LinuxFirewall.Ufw:
                return await CloseLinuxAsync(env, record, new[] { FirewallCommands.UfwDelete(ufw, record.Span) }, command, steps, ct).ConfigureAwait(false);

            case FirewallKinds.Firewalld when env.Tool is { } fwd && env.Linux == LinuxFirewall.Firewalld:
                return await CloseLinuxAsync(env, record, FirewallCommands.FirewalldRemove(fwd, record.Span), command, steps, ct).ConfigureAwait(false);

            default:
                // The firewall it was made in isn't there any more (ufw switched off, moved machine): say how by hand.
                return new FirewallResult(FirewallOutcome.Manual, record.Name, record.Kind == FirewallKinds.Netsh ? null : command, steps);
        }
    }

    private async Task<FirewallResult> CloseLinuxAsync(FirewallEnvironment env, FirewallRecord record, IReadOnlyList<CommandLine> commands, string command, FirewallSteps steps, CancellationToken ct)
    {
        if (record.State == "shown")
        {
            // ufw won't list rules without root, so a rule the admin may have added can't be checked for.
            return new FirewallResult(FirewallOutcome.Manual, record.Name, command, steps);
        }

        if (env.Privilege.NetAdmin)
        {
            return await RemoveAsync(record, commands, ct).ConfigureAwait(false);
        }

        if (!env.CanPrompt)
        {
            return new FirewallResult(FirewallOutcome.Manual, record.Name, command, steps);
        }

        foreach (var c in commands)
        {
            var r = await ElevateAsync(env, c, ct).ConfigureAwait(false);
            if (r.Outcome != PromptOutcome.Ran || (r.ExitCode != 0 && !Gone(r.Output)))
            {
                return new FirewallResult(r.Outcome == PromptOutcome.Declined ? FirewallOutcome.Declined : FirewallOutcome.Manual, record.Name, command, steps);
            }
        }

        _logger.LogInformation("Trailhead removed the firewall rule {Name} through the admin prompt.", record.Name);
        return Forget(record);
    }

    /// <summary>
    /// Moves Trailhead's rule <paramref name="id"/> to <paramref name="port"/>, when Edge had to take another port.
    /// Null when there is no such rule or it is already there. Recorded first (<see cref="FirewallRecord.MovingTo"/>).
    /// With the right to, it is done at once; otherwise only when <paramref name="mayPrompt"/> (the admin pressed a
    /// button), through the admin prompt. A background run never shows a prompt nobody asked for: it hands back
    /// <see cref="FirewallOutcome.Manual"/>, and the status page offers the button.
    /// </summary>
    internal async Task<FirewallResult?> MoveAsync(string id, int port, bool mayPrompt, string profiles, CancellationToken ct)
    {
        var record = Recorded.FirstOrDefault(r => r.Id == id);
        if (record is null || (record.Port == port && record.LastPort == 0 && record.MovingTo == 0))
        {
            return null;
        }

        var env = _environment();
        if (env.InDocker)
        {
            return null;
        }

        var moved = record with { Port = port, LastPort = 0, MovingTo = 0 };
        var steps = StepsFor(moved, true, profiles);
        switch (record.Kind)
        {
            case FirewallKinds.Netsh when env.Os == HostOs.Windows && env.Tool is { } netsh:
                if (!await SucceedsAsync(FirewallCommands.WindowsShow(netsh, record.Name), ct).ConfigureAwait(false))
                {
                    // Never added (the admin was shown the steps and didn't follow them): nothing to move, so it is
                    // opened on the new port the usual way, or the steps now name the new port.
                    if (env.Privilege.Elevated || (mayPrompt && env.CanPrompt))
                    {
                        Forget(record);
                        return await OpenRuleAsync(env, id, PortSpan.Tcp(port), profiles, ct).ConfigureAwait(false);
                    }

                    Put(moved with { State = "shown" });
                    return new FirewallResult(FirewallOutcome.Manual, record.Name, null, steps);
                }

                Put(record with { MovingTo = port });
                var set = FirewallCommands.WindowsSetPort(netsh, record.Name, port);
                var declined = false;
                bool ran;
                if (env.Privilege.Elevated)
                {
                    ran = await SucceedsAsync(set, ct).ConfigureAwait(false);
                }
                else if (mayPrompt && env.CanPrompt)
                {
                    var asked = await ElevateAsync(env, set, ct).ConfigureAwait(false);
                    declined = asked.Outcome == PromptOutcome.Declined;
                    ran = asked.Outcome == PromptOutcome.Ran;
                }
                else
                {
                    return new FirewallResult(FirewallOutcome.Manual, record.Name, null, steps);
                }

                // Read back from the firewall itself where it can be (an elevated netsh can't hand its answer to an
                // unelevated Jellyfin); the test seam without a rule reader has only the run's own answer.
                var confirmed = _rules is null ? ran : await HasPortAsync(record.Name, port, ct).ConfigureAwait(false);
                if (!confirmed)
                {
                    return new FirewallResult(declined ? FirewallOutcome.Declined : FirewallOutcome.Manual, record.Name, null, steps);
                }

                Put(moved with { State = "active" });
                _logger.LogInformation("Trailhead moved the firewall rule {Name} to port {Port}.", record.Name, port);
                return new FirewallResult(FirewallOutcome.Added, record.Name);

            case FirewallKinds.Ufw or FirewallKinds.Firewalld when env.Os == HostOs.Linux:
                if (!env.Privilege.NetAdmin && !(mayPrompt && env.CanPrompt))
                {
                    Put(record with { MovingTo = port });
                    var command = FirewallCommands.ForAdmin(record.Kind, true, record.Name, moved.Span, record.Program, profiles);
                    return new FirewallResult(FirewallOutcome.Manual, record.Name, command, steps);
                }

                // No "change port" here: the old rule goes and the new one comes, each the usual way.
                var closed = await CloseAsync(id, ct).ConfigureAwait(false);
                if (closed.Outcome != FirewallOutcome.Removed)
                {
                    return closed;
                }

                return await OpenRuleAsync(env, id, PortSpan.Tcp(port), profiles, ct).ConfigureAwait(false);

            default:
                return null;
        }
    }

    private async Task<bool> HasPortAsync(string name, int port, CancellationToken ct)
    {
        var rules = await _rules!.ReadAsync(ct).ConfigureAwait(false);
        var wanted = port.ToString(CultureInfo.InvariantCulture);
        return rules is not null
            && rules.Any(r => r.Name == name && r.Direction == ComWindowsRules.DirectionIn)
            && rules.Where(r => r.Name == name && r.Direction == ComWindowsRules.DirectionIn).All(r => string.Equals(r.LocalPorts?.Trim(), wanted, StringComparison.Ordinal));
    }

    internal async Task<IReadOnlyList<FirewallResult>> CloseAllAsync(CancellationToken ct)
    {
        var results = new List<FirewallResult>();
        foreach (var r in Recorded)
        {
            results.Add(await CloseAsync(r.Id, ct).ConfigureAwait(false));
        }

        if (RemovedBlocks.Count > 0)
        {
            results.Add(await RestoreBlocksAsync(ct).ConfigureAwait(false));
        }

        return results;
    }

    /// <summary>The block rules Trailhead removed and Remove is to put back.</summary>
    internal IReadOnlyList<BlockRule> RemovedBlocks => Load().RemovedBlocks;

    /// <summary>
    /// Enabled inbound block rules for Jellyfin's program (Windows made them when someone pressed Cancel on its first
    /// popup). A block rule beats Trailhead's allow rule. Read-only; empty off Windows, in Docker, or on any error.
    /// </summary>
    internal async Task<IReadOnlyList<BlockRule>> BlockRulesAsync(CancellationToken ct)
    {
        var env = _environment();
        if (env.InDocker || env.Os != HostOs.Windows || env.Tool is not { } netsh || env.ProgramPath.Length == 0)
        {
            return Array.Empty<BlockRule>();
        }

        if (_rules is not null)
        {
            var rules = await _rules.ReadAsync(ct).ConfigureAwait(false);
            return rules is null ? Array.Empty<BlockRule>() : FirewallCommands.Blocks(rules, env.ProgramPath);
        }

        var result = await RunAsync(FirewallCommands.WindowsShowInbound(netsh), ct).ConfigureAwait(false);
        return result.ExitCode == 0 ? FirewallCommands.ParseBlocks(result.Output, env.ProgramPath) : Array.Empty<BlockRule>();
    }

    /// <summary>
    /// The "Windows is blocking Jellyfin" fix: deletes those block rules, elevated, through the admin prompt, or hands
    /// back steps. Each is recorded before it is deleted, so Remove can put it back.
    /// </summary>
    internal async Task<FirewallResult> RemoveBlocksAsync(CancellationToken ct)
    {
        const string Name = "Jellyfin block rules";
        var blocks = await BlockRulesAsync(ct).ConfigureAwait(false);
        var env = _environment();
        if (blocks.Count == 0 || env.Tool is not { } netsh)
        {
            return new FirewallResult(FirewallOutcome.Removed, Name);
        }

        var steps = new FirewallSteps("windows-blocks", false, string.Join(", ", blocks.Select(b => b.Name).Distinct(StringComparer.Ordinal)), string.Empty, string.Empty, env.ProgramPath, string.Empty);
        if (!env.Privilege.Elevated && !env.CanPrompt)
        {
            return new FirewallResult(FirewallOutcome.Manual, Name, null, steps);
        }

        SaveBlocks(RemovedBlocks.Union(blocks).ToList());
        var declined = false;
        // One delete per name and profiles, without the protocol when both are blocked: one prompt, not two.
        foreach (var group in blocks.GroupBy(b => (b.Name, b.Profiles, Program: b.Program.ToUpperInvariant())))
        {
            var filter = group.Count() > 1 ? group.First() with { Protocol = "any" } : group.First();
            var delete = FirewallCommands.WindowsDeleteBlock(netsh, filter);
            if (env.Privilege.Elevated)
            {
                await RunAsync(delete, ct).ConfigureAwait(false);
            }
            else if ((await ElevateAsync(env, delete, ct).ConfigureAwait(false)).Outcome != PromptOutcome.Ran)
            {
                declined = true;
                break;
            }
        }

        // Decided from what is left, not from what was run: a rule still there isn't recorded as removed.
        var left = await BlockRulesAsync(ct).ConfigureAwait(false);
        SaveBlocks(RemovedBlocks.Where(b => !left.Contains(b)).ToList());
        if (left.Count == 0)
        {
            _logger.LogInformation("Trailhead removed {Count} Windows Firewall rules that blocked Jellyfin.", blocks.Count);
            return new FirewallResult(FirewallOutcome.Removed, Name);
        }

        return new FirewallResult(declined ? FirewallOutcome.Declined : FirewallOutcome.Manual, Name, null, steps);
    }

    private async Task<FirewallResult> RestoreBlocksAsync(CancellationToken ct)
    {
        const string Name = "Jellyfin block rules";
        var env = _environment();
        if (env.Os != HostOs.Windows || env.Tool is not { } netsh)
        {
            return new FirewallResult(FirewallOutcome.Manual, Name);
        }

        var present = await BlockRulesAsync(ct).ConfigureAwait(false);
        foreach (var rule in RemovedBlocks.Where(b => !present.Contains(b)))
        {
            var add = FirewallCommands.WindowsAddBlock(netsh, rule);
            if (env.Privilege.Elevated)
            {
                await RunAsync(add, ct).ConfigureAwait(false);
            }
            else if (env.CanPrompt)
            {
                await ElevateAsync(env, add, ct).ConfigureAwait(false);
            }
        }

        present = await BlockRulesAsync(ct).ConfigureAwait(false);
        var still = RemovedBlocks.Where(b => !present.Contains(b)).ToList();
        SaveBlocks(still);
        return still.Count == 0
            ? new FirewallResult(FirewallOutcome.Removed, Name)
            : new FirewallResult(FirewallOutcome.Manual, Name, null, new FirewallSteps("windows-blocks-restore", true, string.Join(", ", still.Select(b => b.Name).Distinct(StringComparer.Ordinal)), string.Empty, string.Empty, env.ProgramPath, string.Empty));
    }

    private async Task<ElevatedResult> ElevateAsync(FirewallEnvironment env, CommandLine command, CancellationToken ct)
    {
        Interlocked.Increment(ref _prompting);
        try
        {
            return await _elevated.RunElevatedAsync(command, env.Prompter, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException || (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            _logger.LogWarning("Trailhead couldn't show the admin prompt ({Error}).", e.GetType().Name);
            return new ElevatedResult(PromptOutcome.Unavailable);
        }
        finally
        {
            Interlocked.Decrement(ref _prompting);
        }
    }

    // ufw's set_rule (src/backend_iptables.py, trunk) answers "Skipping adding existing rule" for an identical
    // rule, and "Rule updated" when only the comment differs, having put our comment on the admin's rule.
    // Either way the rule was the admin's, so it isn't recorded and Remove leaves it. Unless ufw also says
    // "Rule added": with IPv6 on it skips the admin's v4 rule and adds a v6 one, and that one is ours.
    private static bool AdminsUfwRule(string output)
        => !output.Contains("Rule added", StringComparison.OrdinalIgnoreCase)
           && (output.Contains("Skipping adding existing rule", StringComparison.OrdinalIgnoreCase) || output.Contains("Rule updated", StringComparison.OrdinalIgnoreCase));

    private static bool Gone(string output)
        => output.Contains("No rules match", StringComparison.OrdinalIgnoreCase)
           || output.Contains("Could not delete non-existent rule", StringComparison.OrdinalIgnoreCase)
           || output.Contains("NOT_ENABLED", StringComparison.Ordinal);

    private async Task<FirewallResult> AddAsync(FirewallRecord pending, IReadOnlyList<CommandLine> commands, CancellationToken ct, string profiles = FirewallCommands.PrivateProfiles)
    {
        // Recorded first: if Jellyfin stops mid-way, Remove still knows to look for it.
        Put(pending);
        for (var i = 0; i < commands.Count; i++)
        {
            var result = await RunAsync(commands[i], ct).ConfigureAwait(false);
            if (pending.Kind == FirewallKinds.Ufw && AdminsUfwRule(result.Output))
            {
                // The admin's own rule already allows it. Not ours, so Remove must not delete it.
                Forget(pending);
                return new FirewallResult(FirewallOutcome.AlreadyOpen, pending.Name);
            }

            if (result.ExitCode != 0)
            {
                _logger.LogWarning("Trailhead couldn't add the firewall rule {Name} (exit code {Code}).", pending.Name, result.ExitCode);
                var failed = new FirewallResult(FirewallOutcome.Failed, pending.Name, LinuxOnly(pending.Kind, FirewallCommands.ForAdmin(pending.Kind, true, pending.Name, pending.Span, pending.Program, profiles)), StepsFor(pending, true, profiles));
                if (i == 0)
                {
                    // Nothing was made: the first command is the one that persists.
                    Forget(pending);
                    return failed;
                }

                // firewalld's permanent rule is in, the runtime one isn't, and the port opens at the next reload.
                // Forgetting it left a rule Remove never closed. Take it back now; if that fails too, the record stays
                // so Remove tries again.
                var partial = pending with { State = "partial" };
                Put(partial);
                if (pending.Kind == FirewallKinds.Firewalld)
                {
                    await RemoveAsync(partial, FirewallCommands.FirewalldRemove(commands[0].File, pending.Span), ct).ConfigureAwait(false);
                }

                return failed;
            }
        }

        Put(pending with { State = "active" });
        _logger.LogInformation("Trailhead added the firewall rule {Name} for port {Port}.", pending.Name, pending.Port);
        return new FirewallResult(FirewallOutcome.Added, pending.Name);
    }

    private async Task<FirewallResult> RemoveAsync(FirewallRecord record, IReadOnlyList<CommandLine> commands, CancellationToken ct)
    {
        foreach (var command in commands)
        {
            var result = await RunAsync(command, ct).ConfigureAwait(false);
            if (result.ExitCode != 0 && !Gone(result.Output))
            {
                _logger.LogWarning("Trailhead couldn't remove the firewall rule {Name} (exit code {Code}).", record.Name, result.ExitCode);
                return new FirewallResult(FirewallOutcome.Failed, record.Name, LinuxOnly(record.Kind, FirewallCommands.ForAdmin(record.Kind, false, record.Name, record.Span, record.Program)), StepsFor(record, false, FirewallCommands.PrivateProfiles));
            }
        }

        _logger.LogInformation("Trailhead removed the firewall rule {Name}.", record.Name);
        return Forget(record);
    }

    // Windows users get steps, never a command to paste; the exact command is for Linux server admins only.
    private static string? LinuxOnly(string kind, string command) => kind == FirewallKinds.Netsh ? null : command;

    private FirewallFile Load() => _file.Load<FirewallFile>() ?? new FirewallFile();

    private FirewallResult Forget(FirewallRecord record)
    {
        var file = Load();
        file.Rules = file.Rules.Where(r => r.Id != record.Id).ToList();
        _file.Save(file);
        return new FirewallResult(FirewallOutcome.Removed, record.Name);
    }

    private void Put(FirewallRecord record)
    {
        var file = Load();
        file.Rules = file.Rules.Where(r => r.Id != record.Id).ToList();
        file.Rules.Add(record);
        _file.Save(file);
    }

    private void SaveBlocks(List<BlockRule> blocks)
    {
        var file = Load();
        file.RemovedBlocks = blocks;
        _file.Save(file);
    }

    private async Task<bool> SucceedsAsync(CommandLine command, CancellationToken ct)
        => (await RunAsync(command, ct).ConfigureAwait(false)).ExitCode == 0;

    private async Task<ProcessResult> RunAsync(CommandLine command, CancellationToken ct)
    {
        try
        {
            return await _runner.RunAsync(command, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException || (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            _logger.LogWarning("Trailhead couldn't run the firewall tool ({Error}).", e.GetType().Name);
            return new ProcessResult(-1, string.Empty);
        }
    }

    private DateTimeOffset Now => _time.GetUtcNow();
}
