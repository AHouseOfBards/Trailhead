using System.Net;
using Jellyfin.Plugin.Trailhead.Configuration;
using Jellyfin.Plugin.Trailhead.Dns;
using Jellyfin.Plugin.Trailhead.Edge;
using Jellyfin.Plugin.Trailhead.Health;
using Jellyfin.Plugin.Trailhead.Network;
using Jellyfin.Plugin.Trailhead.Router;
using Jellyfin.Plugin.Trailhead.Settings;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Trailhead.Wizard;

/// <summary>Something live on the server, shown before the restart. Never waited for.</summary>
/// <param name="Kind">"playback" for Jellyfin playback, else the activity's kind ("background" is safe to restart).</param>
internal sealed record LiveItem(string Kind, string? Who, string? What, string? Source, bool SafeToRestart);

/// <summary>Where the runner is now, for the page. In memory; the record in setup.json is what survives.</summary>
internal static class RunnerStates
{
    internal const string Idle = "idle";
    internal const string Running = "running";
    internal const string Waiting = "waiting";
    internal const string Restarting = "restarting";
    internal const string Finished = "finished";
}

/// <summary>The questions the runner can stop and ask (answered with <c>POST /Trailhead/setup/answer</c>).</summary>
internal static class Questions
{
    internal const string Proxy = "proxy";
    internal const string AdminWarning = "admin_warning";
    internal const string DockerSubnet = "docker_subnet";
}

/// <summary>Why setup stopped. Codes; the page has the words.</summary>
internal static class StopReasons
{
    internal const string NotSetUp = "not_set_up";
    internal const string JournalDamaged = "journal_damaged";
    internal const string Cgnat = "cgnat";
    internal const string CheckFailed = "check_failed";
    internal const string AddressFailed = "address_failed";
    internal const string CertificateNotSetUp = "certificate_not_set_up";
    internal const string CertificateFailed = "certificate_failed";
    internal const string NoForwardingAddress = "no_forwarding_address";
    internal const string SettingsFailed = "settings_failed";
    internal const string RestartFailed = "restart_failed";
    internal const string GateClosed = "gate_closed";
    internal const string NoEdgePort = "no_edge_port";
    internal const string Failed = "failed";
}

/// <summary>Why a "works at home" end isn't "working" yet.</summary>
internal static class HomeReasons
{
    internal const string RouterLater = "router_later";
    internal const string NotProven = "not_proven";
    internal const string NotReachable = "not_reachable";

    /// <summary>Another server answers on the outside port, and Trailhead's own port didn't work either (or couldn't be tried).</summary>
    internal const string PortTaken = "port_taken";

    /// <summary>Another server has the outside port; Trailhead's own port is forwarded, and the router hasn't opened it yet.</summary>
    internal const string RouterWaiting = "router_waiting";
}

/// <summary>What "Use Trailhead's own port" did. Codes the page looks up.</summary>
internal static class MovePortOutcomes
{
    /// <summary>The outside port is now Trailhead's own, proven from outside, and the address carries it.</summary>
    internal const string Moved = "moved";

    /// <summary>Checked again: Trailhead answers on the port it has, so nothing moved.</summary>
    internal const string NotTaken = "not_taken";

    /// <summary>Another server still has the port, and Trailhead's own port didn't work from outside either.</summary>
    internal const string Failed = "failed";

    /// <summary>The outside check is off or didn't answer, so there's nothing to go on.</summary>
    internal const string CouldNotCheck = "could_not_check";

    /// <summary>A run is going; try again when it stops.</summary>
    internal const string Running = "running";

    /// <summary>Remove is running.</summary>
    internal const string RemoveRunning = "remove_running";

    /// <summary>The page's move has started in the background; the page asks how it went.</summary>
    internal const string Started = "started";

    /// <summary>Trailhead's own port is forwarded and the router hasn't opened it yet; the health run checks again.</summary>
    internal const string Waiting = "waiting";
}

/// <summary>Notes the router and outside steps leave for the status page, in setup.json.</summary>
internal static class NoteKeys
{
    internal const string Router = "router";
    internal const string Firewall = "firewall";
    internal const string FirewallCommand = "firewall_command";

    /// <summary>The click-by-click steps for the setup rule, as JSON, when neither Trailhead nor the admin prompt could add it.</summary>
    internal const string FirewallSteps = "firewall_steps";
    internal const string IspPort = "isp_port";

    /// <summary>The id of the 10443 forward mapped for a phone-test retry, while that retry is open.</summary>
    internal const string IspTrial = "isp_trial";

    /// <summary>The outside port another server on the network answers on, once Trailhead has moved off it.</summary>
    internal const string PortTaken = "port_taken";

    /// <summary>
    /// While Trailhead waits for the router to open its own port: the taken outside port. With
    /// <see cref="PortWaitingSince"/>, when the wait began.
    /// </summary>
    internal const string PortWaiting = "port_waiting";

    internal const string PortWaitingSince = "port_waiting_since";

    /// <summary>What "Allow Trailhead on this network" did: a <see cref="FirewallOutcome"/> by name.</summary>
    internal const string PublicFirewall = "public_firewall";
}

/// <summary>What "it didn't work from my phone" did. Codes the page looks up.</summary>
internal static class PhoneRetryOutcomes
{
    /// <summary>Port 10443 is mapped; the page makes a new phone-test link on it.</summary>
    internal const string Trying = "trying";

    /// <summary>The 10443 try failed too, so it was released. Setup ends "not reachable".</summary>
    internal const string Released = "released";

    /// <summary>The one try was already used.</summary>
    internal const string AlreadyTried = "already_tried";

    /// <summary>No forward of Trailhead's for 443 (a hand-made or Docker forward): nothing to try from here.</summary>
    internal const string NoForward = "no_forward";

    /// <summary>The router wouldn't map 10443.</summary>
    internal const string MapFailed = "map_failed";

    /// <summary>Setup isn't at "works at home" waiting on proof, or the phone test already passed.</summary>
    internal const string NotNow = "not_now";

    /// <summary>A run is going; try again when it stops.</summary>
    internal const string Running = "running";
}

/// <summary>The answer to "it didn't work from my phone".</summary>
internal sealed record PhoneRetry(string Outcome, int? Port);

/// <summary>What the runner shows the page: the record's view plus what is happening right now.</summary>
internal sealed record RunnerSnapshot(
    string State,
    string? Step,
    string? Question,
    string? Next,
    string? LastSafe,
    SetupOutcome? Outcome,
    CertificateProgress? Certificate,
    IReadOnlyList<LiveItem>? Live);

/// <summary>The certificate step's progress (a two-minute wait mustn't look like a hang).</summary>
internal sealed record CertificateProgress(DateTimeOffset StartedAt, int ElapsedSeconds, DnsWaitRound? Nameservers);

/// <summary>
/// Everything the runner reaches outside itself, as functions so each test can put a fake or the real thing behind
/// each one (FakeIgd behind the router, FakeJellyfinConfig behind the network settings). Every one may throw.
/// </summary>
internal sealed class RunnerEnvironment
{
    internal required Func<PluginConfiguration> Config { get; init; }

    internal required Action<Action<PluginConfiguration>> UpdateConfig { get; init; }

    internal required SetupProgress Progress { get; init; }

    internal required Journal Journal { get; init; }

    internal required Func<CancellationToken, Task<ProbeReport>> Probe { get; init; }

    internal required CheckInputs CheckInputs { get; init; }

    /// <summary>One address sync: the same <see cref="Health.AddressSync"/> the ten-minute task runs, under its DNS lock.</summary>
    internal required Func<CancellationToken, Task<Health.SyncStatus>> SyncAddress { get; init; }

    /// <summary>True when the store has a certificate for the name that is good for more than a day.</summary>
    internal required Func<string, bool> HasUsableCertificate { get; init; }

    internal required Func<CancellationToken, Task<RenewalReport>> RenewCertificate { get; init; }

    internal required Func<CancellationToken, Task> StartEdge { get; init; }

    /// <summary>Whether Edge is serving after <see cref="StartEdge"/>, and why not. Null: not known (tests that don't care).</summary>
    internal Func<bool>? EdgeRunning { get; init; }

    internal Func<string?>? EdgeNotRunning { get; init; }

    internal required Func<int?> EdgePort { get; init; }

    /// <summary>The gate now; null when Edge isn't running.</summary>
    internal required Func<CancellationToken, Task<GateState?>> CheckGate { get; init; }

    internal required Func<IPAddress?> Forwarding { get; init; }

    internal required Func<NetworkPlan, CancellationToken, Task<IReadOnlyList<SettingResult>>> ApplyNetwork { get; init; }

    internal required Func<string, NetworkPlan, CancellationToken, Task<SettingResult>> ApplyOne { get; init; }

    internal required IJellyfinRestart Restart { get; init; }

    internal required Func<IReadOnlyList<LiveItem>> Live { get; init; }

    internal required Func<int, int, CancellationToken, Task<MapResult>> Map { get; init; }

    internal required Func<string, CancellationToken, Task<IReadOnlyList<ForwardReport>>> Release { get; init; }

    internal required Func<IReadOnlyList<ForwardRecord>> Forwards { get; init; }

    internal required Func<int, bool, CancellationToken, Task<FirewallResult>> OpenFirewall { get; init; }

    internal required IOutsideCheck Outside { get; init; }

    internal required Func<PhoneTestState?> Phone { get; init; }

    /// <summary>
    /// A health run once setup has ended, given what setup's own outside check found, so the status page never shows
    /// a result from before setup. Null: none (tests that don't care). May throw; a failure is logged and setup's end stands.
    /// </summary>
    internal Func<OutsideResult, CancellationToken, Task>? Ended { get; init; }

    internal TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>How long the gate may take to open after the restart.</summary>
    internal TimeSpan GateTimeout { get; init; } = TimeSpan.FromMinutes(3);

    internal TimeSpan GatePoll { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>How long "Jellyfin restarts now" and the live list stay on the page before the restart.</summary>
    internal TimeSpan RestartNotice { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How long a new forward of Trailhead's own port gets before each further outside check of it. The owner's
    /// router took longer than one check: 8443 timed out 26 s after the map, both forwards went, and 8443 answered
    /// from outside a little later.
    /// </summary>
    internal TimeSpan NewForwardWait { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>Outside checks of a new forward before Trailhead stops checking at once and waits for the router.</summary>
    internal int NewForwardChecks { get; init; } = 3;

    /// <summary>
    /// How long Trailhead keeps its own port forwarded while the router hasn't opened it, checked again at each health
    /// run, before it gives up and removes the forward. The owner's router answered on 8443 minutes after the map,
    /// long after setup had removed it (owner's choice: keep it and check again, about half an hour).
    /// </summary>
    internal TimeSpan RouterWaitFor { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>For the interruption test: called after each step is recorded; a throw there is an interruption.</summary>
    internal Action<SetupStep>? AfterStep { get; init; }
}

/// <summary>
/// Runs setup after the name, one step at a time, each idempotent, recording each in
/// <see cref="SetupProgress"/> before the next starts. One run at a time: a second caller gets the running one's
/// state. It never throws to its caller and never leaves an exception on a task (fail open): any error stops setup
/// with a reason, and Jellyfin runs on.
/// </summary>
/// <remarks>
/// The order is the safety. The router forward is asked for only after the gate has passed, and the gate
/// only passes once Known proxies is in effect after the restart, so a half-finished setup never opens Edge to the
/// outside. "Done" needs proof: the outside check's token or a phone test from outside, else "works at home".
/// </remarks>
internal sealed class SetupRunner : IDisposable
{
    internal const int IspPort = 10443;

    private readonly RunnerEnvironment _env;
    private readonly ILogger _logger;
    private readonly object _gate = new();
    private readonly CancellationTokenSource _stopping = new();
    private Task? _run;
    private string _state = RunnerStates.Idle;
    private SetupStep? _step;
    private string? _question;
    private DateTimeOffset? _certificateStarted;
    private IReadOnlyList<LiveItem>? _live;
    private OutsideResult? _outside;

    internal SetupRunner(RunnerEnvironment env, ILogger logger)
    {
        _env = env;
        _logger = logger;
    }

    /// <summary>The run in progress, or the last one, for tests to wait on.</summary>
    internal Task Current
    {
        get
        {
            lock (_gate)
            {
                return _run ?? Task.CompletedTask;
            }
        }
    }

    internal bool IsRunning
    {
        get
        {
            lock (_gate)
            {
                return _run is { IsCompleted: false };
            }
        }
    }

    /// <summary>Starts a run, or joins the one going. Returns at once with the state.</summary>
    internal RunnerSnapshot Start()
    {
        lock (_gate)
        {
            if (_run is not { IsCompleted: false } && !_stopping.IsCancellationRequested)
            {
                _state = RunnerStates.Running;
                _question = null;
                _run = Task.Run(RunAsync);
            }
        }

        return Snapshot();
    }

    /// <summary>Starts a run and waits for it to stop (tests, the resume after a restart).</summary>
    internal async Task<RunnerSnapshot> RunToStopAsync()
    {
        Start();
        await Current.ConfigureAwait(false);
        return Snapshot();
    }

    internal RunnerSnapshot Snapshot()
    {
        SetupPosition? position = null;
        try
        {
            position = _env.Progress.Read();
        }
        catch (Exception e)
        {
            _logger.LogWarning("Trailhead couldn't read its setup progress ({Error})", e.GetType().Name);
        }

        lock (_gate)
        {
            CertificateProgress? cert = null;
            if (_state == RunnerStates.Running && _step == SetupStep.Certificate && _certificateStarted is { } started)
            {
                var round = DnsWaitProgress.Latest is { } r && r.At >= started ? r : null;
                cert = new CertificateProgress(started, (int)(_env.Time.GetUtcNow() - started).TotalSeconds, round);
            }

            return new RunnerSnapshot(
                _state,
                _step?.ToString(),
                _question,
                position?.Next.ToString(),
                position?.LastSafe?.ToString(),
                position?.Outcome,
                cert,
                _live);
        }
    }

    public void Dispose()
    {
        _stopping.Cancel();
    }

    private async Task RunAsync()
    {
        _outside = null;
        await RunCoreAsync().ConfigureAwait(false);
        await EndedAsync().ConfigureAwait(false);
    }

    // After a run that ended (not one waiting on a question or a restart): a health run with setup's own outside
    // answer. Without it the page kept the health result from before setup, "not set up" in every line, until the
    // ten-minute task came round, and that task's first run is an hour after Jellyfin starts.
    private async Task EndedAsync()
    {
        if (_env.Ended is not { } ended)
        {
            return;
        }

        lock (_gate)
        {
            if (_state != RunnerStates.Finished)
            {
                return;
            }
        }

        try
        {
            await ended(_outside ?? new OutsideResult(OutsideState.NotChecked, "not_run"), _stopping.Token).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            _logger.LogInformation("Trailhead's health run after setup didn't finish ({Error})", e.GetType().Name);
        }
    }

    private async Task RunCoreAsync()
    {
        var ct = _stopping.Token;
        try
        {
            _env.Progress.SetOutcome(null);
            for (var guard = 0; guard < 32; guard++)
            {
                var position = _env.Progress.Read();
                if (!position.Done.Contains(SetupStep.Key) || !position.Done.Contains(SetupStep.Name))
                {
                    Stop(StopReasons.NotSetUp);
                    return;
                }

                if (position.Next == SetupStep.Done)
                {
                    Finish(EndStates.Working, null);
                    return;
                }

                SetStep(position.Next);
                var go = await RunStepAsync(position, ct).ConfigureAwait(false);
                if (!go)
                {
                    return;
                }

                _env.AfterStep?.Invoke(position.Next);
            }

            // Every step either records itself or stops; going round this often means one did neither.
            Stop(StopReasons.Failed);
        }
        catch (OperationCanceledException)
        {
            SetState(RunnerStates.Idle);
        }
        catch (Exception e)
        {
            // The type only: an exception's text can carry anything.
            _logger.LogWarning("Trailhead's setup stopped at {Step} ({Error})", _step, e.GetType().Name);
            Stop(StopReasons.Failed);
        }
    }

    // One step. True: it is recorded, go on. False: the run stops here (a question, an end, a stop or the restart).
    private async Task<bool> RunStepAsync(SetupPosition position, CancellationToken ct)
    {
        var answers = position.Answers;
        var facts = position.Check;
        var keep = facts is not null && facts.HasProxy && answers.Proxy is ProxyChoices.Keep or ProxyChoices.Trust;
        switch (position.Next)
        {
            case SetupStep.Key:
            case SetupStep.Name:
                Stop(StopReasons.NotSetUp);
                return false;

            case SetupStep.Check:
                return await CheckAsync(ct).ConfigureAwait(false);

            case SetupStep.AdminWarning:
                if (facts is null)
                {
                    _env.Progress.Unmark(SetupStep.Check);
                    return true;
                }

                // Trust is an answer about one address. If the check now names another (or none was confirmed), the
                // admin hasn't approved this one, so ask again rather than trust it.
                if (facts.HasProxy && (!ProxyChoices.IsKnown(answers.Proxy) || (answers.Proxy == ProxyChoices.Trust && ConfirmedProxy(facts, answers) is null)))
                {
                    Ask(Questions.Proxy);
                    return false;
                }

                if (facts.AdminWithoutPassword == true && !answers.AdminWarningSeen)
                {
                    Ask(Questions.AdminWarning);
                    return false;
                }

                KeepProxySetting(keep);
                _env.Progress.MarkDone(SetupStep.AdminWarning);
                return true;

            case SetupStep.Certificate:
                return await CertificateAsync(keep, ct).ConfigureAwait(false);

            case SetupStep.JellyfinSettings:
                return await SettingsAsync(facts, answers, ct).ConfigureAwait(false);

            case SetupStep.Restart:
                if (keep && answers.Proxy != ProxyChoices.Trust)
                {
                    _env.Progress.MarkDone(SetupStep.Restart);
                    return true;
                }

                return await RestartAsync(ct).ConfigureAwait(false);

            case SetupStep.Gate:
                if (keep)
                {
                    _env.Progress.MarkDone(SetupStep.Gate);
                    return true;
                }

                return await GateAsync(ct).ConfigureAwait(false);

            case SetupStep.Router:
                if (keep)
                {
                    _env.Progress.MarkDone(SetupStep.Router);
                    return true;
                }

                return await RouterAsync(facts, answers, ct).ConfigureAwait(false);

            case SetupStep.OutsideCheck:
                if (keep)
                {
                    // The admin's proxy is theirs to open. Trailhead claims nothing about it.
                    _env.Progress.MarkDone(SetupStep.OutsideCheck);
                    Finish(EndStates.ProxyKept, null);
                    return false;
                }

                return await OutsideAsync(ct).ConfigureAwait(false);

            default:
                Finish(EndStates.Working, null);
                return false;
        }
    }

    private async Task<bool> CheckAsync(CancellationToken ct)
    {
        ProbeReport probe;
        try
        {
            probe = await _env.Probe(ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _logger.LogWarning("Trailhead's network check failed ({Error})", e.GetType().Name);
            Stop(StopReasons.CheckFailed);
            return false;
        }

        var facts = SetupCheck.Build(probe, _env.CheckInputs, _env.Time.GetUtcNow(), _logger);
        _env.Progress.SaveCheck(facts);

        // Behind CGNAT only an IPv6 path could work, and none can be proven yet (no outside IPv6 test yet),
        // so setup stops with the guidance and claims nothing more.
        if (facts.IsCgnat)
        {
            _logger.LogInformation("Trailhead stopped setup: this server is behind carrier-grade NAT, so nothing outside can reach it.");
            Stop(StopReasons.Cgnat);
            return false;
        }

        // The name gets its address here. Setup used to leave that to the ten-minute task, whose first run comes an
        // hour after Jellyfin starts (and setup's own restart starts that hour again), so the outside check asked
        // about a name with no address and failed. Done this early so DNS has the certificate step to catch up.
        if (!await SyncAddressAsync(ct).ConfigureAwait(false))
        {
            return false;
        }

        _env.Progress.MarkDone(SetupStep.Check);
        return true;
    }

    private async Task<bool> SyncAddressAsync(CancellationToken ct)
    {
        Health.SyncStatus status;
        try
        {
            status = await _env.SyncAddress(ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _logger.LogWarning("Trailhead couldn't point its name at this server ({Error})", e.GetType().Name);
            Stop(StopReasons.AddressFailed);
            return false;
        }

        // NotSetUp counts as a failure too: an outside check on a name without an address can only fail.
        if (status.Outcome is not (Health.SyncOutcome.Updated or Health.SyncOutcome.Unchanged or Health.SyncOutcome.KeptRouterAddress))
        {
            _logger.LogInformation("Trailhead stopped setup: its name couldn't be pointed at this server ({Outcome}).", status.Outcome);
            Stop(StopReasons.AddressFailed);
            return false;
        }

        return true;
    }

    private async Task<bool> CertificateAsync(bool keep, CancellationToken ct)
    {
        var host = Hostname();
        lock (_gate)
        {
            _certificateStarted = _env.Time.GetUtcNow();
        }

        if (!_env.HasUsableCertificate(host))
        {
            var report = await _env.RenewCertificate(ct).ConfigureAwait(false);
            if (report.State == RenewalState.NotSetUp)
            {
                Stop(StopReasons.CertificateNotSetUp);
                return false;
            }

            if (report.Result?.Outcome is not (Acme.ReconcileOutcome.Issued or Acme.ReconcileOutcome.UpToDate) || !_env.HasUsableCertificate(host))
            {
                _logger.LogInformation("Trailhead's certificate step didn't get a certificate ({Outcome}).", report.Result?.Outcome.ToString() ?? report.State.ToString());

                // The wait for the DNS record is the step's long part, so a stop there says whether the name servers
                // didn't answer from this network or didn't have the record.
                Stop(StopReasons.CertificateFailed, report.Result?.DnsCause switch
                {
                    Dns.DnsWaitCause.Unreachable => "dns_unreachable",
                    Dns.DnsWaitCause.Missing => "dns_missing",
                    _ => null,
                });
                return false;
            }
        }

        if (!keep)
        {
            // Edge starts with the certificate and still turns outside traffic away: the gate is shut.
            await _env.StartEdge(ct).ConfigureAwait(false);
            if (!EdgeIsRunning())
            {
                // Stopped here, before Jellyfin's settings are written and Jellyfin restarts: going on cost a restart
                // that cut playback and then three minutes of "checking" that never named the real reason.
                Stop(StopReasons.NoEdgePort, EdgeReason());
                return false;
            }
        }

        _env.Progress.MarkDone(SetupStep.Certificate);
        return true;
    }

    private async Task<bool> SettingsAsync(CheckFacts? facts, SetupAnswers answers, CancellationToken ct)
    {
        if (_env.Journal.DamagedFile is not null)
        {
            Stop(StopReasons.JournalDamaged);
            return false;
        }

        if (facts is not null && facts.HasProxy && answers.Proxy is ProxyChoices.Keep or ProxyChoices.Trust)
        {
            if (answers.Proxy == ProxyChoices.Trust && ConfirmedProxy(facts, answers) is { } proxy)
            {
                // The one Jellyfin setting Keep my proxy may change, and only the address the admin confirmed.
                var trust = await _env.ApplyOne(NetworkKeys.KnownProxies, new NetworkPlan(proxy, Hostname()), ct).ConfigureAwait(false);
                if (trust.Outcome == SettingOutcome.Failed)
                {
                    Stop(StopReasons.SettingsFailed, trust.Problem);
                    return false;
                }
            }

            _env.Progress.MarkDone(SetupStep.JellyfinSettings);
            return true;
        }

        if (facts?.IsDocker == true && answers.DockerSubnet is null)
        {
            Ask(Questions.DockerSubnet);
            return false;
        }

        if (_env.Forwarding() is not { } forwarding)
        {
            Stop(StopReasons.NoForwardingAddress);
            return false;
        }

        var plan = new NetworkPlan(forwarding, Hostname(), ExternalPort(), string.IsNullOrWhiteSpace(answers.DockerSubnet) ? null : answers.DockerSubnet);
        var results = await _env.ApplyNetwork(plan, ct).ConfigureAwait(false);
        if (results.FirstOrDefault(r => r.Outcome == SettingOutcome.Failed) is { } failed)
        {
            _logger.LogWarning("Trailhead stopped setup: Jellyfin's {Setting} couldn't be written ({Problem}).", failed.Key, failed.Problem);
            Stop(StopReasons.SettingsFailed, failed.Problem);
            return false;
        }

        foreach (var r in results.Where(r => r.Outcome == SettingOutcome.Conflict))
        {
            _logger.LogInformation("Trailhead left Jellyfin's {Setting} as the admin had it ({Problem}).", r.Key, r.Problem);
        }

        _env.Progress.MarkDone(SetupStep.JellyfinSettings);
        return true;
    }

    private async Task<bool> RestartAsync(CancellationToken ct)
    {
        IReadOnlyList<LiveItem> live;
        try
        {
            live = _env.Live();
        }
        catch (Exception e)
        {
            _logger.LogInformation("Trailhead couldn't list what is playing before the restart ({Error}).", e.GetType().Name);
            live = Array.Empty<LiveItem>();
        }

        lock (_gate)
        {
            _live = live;
            _state = RunnerStates.Restarting;
        }

        // No choice, but not without a word. The page shows the list for this long first.
        await Task.Delay(_env.RestartNotice, _env.Time, ct).ConfigureAwait(false);

        // Recorded before asking, so a restart the admin does by hand (if this one can't be asked) counts too.
        _env.Progress.RestartAsked();
        if (!_env.Restart.Restart())
        {
            Stop(StopReasons.RestartFailed);
            return false;
        }

        return false;
    }

    private async Task<bool> GateAsync(CancellationToken ct)
    {
        await _env.StartEdge(ct).ConfigureAwait(false);
        var deadline = _env.Time.GetUtcNow() + _env.GateTimeout;
        string reason = GateReasons.Checking;
        while (true)
        {
            var state = await _env.CheckGate(ct).ConfigureAwait(false);
            if (state is { IsOpen: true })
            {
                _env.Progress.MarkDone(SetupStep.Gate);
                return true;
            }

            if (state is null && !EdgeIsRunning())
            {
                Stop(StopReasons.NoEdgePort, EdgeReason());
                return false;
            }

            reason = state?.Reason ?? reason;
            if (_env.Time.GetUtcNow() >= deadline)
            {
                _logger.LogWarning("Trailhead stopped setup: its listener's checks didn't pass ({Reason}).", reason);
                Stop(StopReasons.GateClosed, reason);
                return false;
            }

            await Task.Delay(_env.GatePoll, _env.Time, ct).ConfigureAwait(false);
        }
    }

    private async Task<bool> RouterAsync(CheckFacts? facts, SetupAnswers answers, CancellationToken ct)
    {
        if (answers.FinishRouterLater)
        {
            // Name, certificate and Jellyfin's settings stay; nothing opens. Never shown as done.
            Finish(EndStates.WorksAtHomeOnly, HomeReasons.RouterLater);
            return false;
        }

        if (_env.EdgePort() is not { } edgePort)
        {
            Stop(StopReasons.NoEdgePort);
            return false;
        }

        string routerNote;
        if (facts?.IsDocker == true)
        {
            // From a bridge container the router's UPnP can't be reached; the admin publishes the port.
            routerNote = "docker";
        }
        else
        {
            var map = await _env.Map(443, edgePort, ct).ConfigureAwait(false);
            routerNote = map.Outcome switch
            {
                MapOutcome.Mapped or MapOutcome.MappedWithLease or MapOutcome.Remapped or MapOutcome.AlreadyForwarded => map.Outcome.ToString(),
                _ => "manual_" + map.Outcome,
            };
            _logger.LogInformation("Trailhead's router step: {Outcome}.", map.Outcome);
        }

        var firewall = await _env.OpenFirewall(edgePort, facts?.BindLowPorts == true, ct).ConfigureAwait(false);
        SetNotes(n =>
        {
            n[NoteKeys.Router] = routerNote;
            NoteFirewall(n, firewall);
        });

        // One source of truth: the published URL carries the port the recorded forward says the outside uses.
        if (!await PublishPortAsync(ct).ConfigureAwait(false))
        {
            return false;
        }

        _env.Progress.MarkDone(SetupStep.Router);
        return true;
    }

    /// <summary>The setup rule's outcome, and the command or steps the page shows when it isn't in.</summary>
    internal static void NoteFirewall(Dictionary<string, string> n, FirewallResult firewall)
    {
        n[NoteKeys.Firewall] = firewall.Outcome.ToString();
        if (firewall.Command is { } command)
        {
            n[NoteKeys.FirewallCommand] = command;
        }
        else
        {
            n.Remove(NoteKeys.FirewallCommand);
        }

        if (firewall.Steps is { } steps && firewall.Outcome is not FirewallOutcome.Added and not FirewallOutcome.AlreadyOpen)
        {
            n[NoteKeys.FirewallSteps] = System.Text.Json.JsonSerializer.Serialize(steps);
        }
        else
        {
            n.Remove(NoteKeys.FirewallSteps);
        }
    }

    private async Task<bool> OutsideAsync(CancellationToken ct)
    {
        var trial = TrialForward();
        if (_env.Phone() is { Status: PhoneTestStatus.Passed } phone)
        {
            if (trial is not null)
            {
                if (phone.Port == trial.ExternalPort)
                {
                    // The phone came in on 10443 after failing on 443: the provider blocks 443. Same switch as the
                    // outside-check retry below: 443's forward goes, and the published URL carries the port.
                    _logger.LogInformation("Trailhead's phone test passed on port {Port}; the internet provider seems to block 443.", trial.ExternalPort);
                    if (_env.Forwards().FirstOrDefault(f => f.Owner == RouterMapper.TrailheadOwner && f.ExternalPort == 443 && f.State == ForwardStates.Active) is { } old)
                    {
                        await _env.Release(old.Id, ct).ConfigureAwait(false);
                    }

                    SetNotes(n =>
                    {
                        n[NoteKeys.IspPort] = trial.ExternalPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
                        n.Remove(NoteKeys.IspTrial);
                    });
                    if (!await PublishPortAsync(ct).ConfigureAwait(false))
                    {
                        return false;
                    }

                    return Proven();
                }

                // It passed on 443 after all: the try on 10443 wasn't needed, so it goes.
                await ReleaseTrialAsync(trial, ct).ConfigureAwait(false);
            }

            return Proven();
        }

        if (trial is not null)
        {
            // A try nobody proved: an unused port is removed.
            await ReleaseTrialAsync(trial, ct).ConfigureAwait(false);
        }

        var host = Hostname();
        var port = ExternalPort();
        var first = await CheckOutsideAsync(host, port, ct).ConfigureAwait(false);
        if (first.State == OutsideState.Working)
        {
            return Proven();
        }

        if (first.State == OutsideState.OtherServer)
        {
            // Another server has the port (a forward the admin made to another machine wins over ours on some
            // routers, and the router still reads ours back). Trailhead moves to its own port rather than fight.
            switch (await MoveOffTakenPortAsync(host, ct).ConfigureAwait(false))
            {
                case MoveResult.Stopped:
                    return false;
                case MoveResult.Moved:
                    return Proven();
                case MoveResult.Waiting:
                    Finish(EndStates.WorksAtHomeOnly, HomeReasons.RouterWaiting);
                    return false;
                default:
                    Finish(EndStates.WorksAtHomeOnly, HomeReasons.PortTaken);
                    return false;
            }
        }

        // Only when our mapping of 443 reads back right and the outside says 443 is blocked, try one unusual
        // port, once. Never cycles, and the one it tries is removed if it doesn't help.
        var ours443 = _env.Forwards().FirstOrDefault(f => f.Owner == RouterMapper.TrailheadOwner && f.ExternalPort == 443 && f.State == ForwardStates.Active);
        if (first.State == OutsideState.NotReachable && ours443 is not null && Notes().GetValueOrDefault(NoteKeys.IspPort) is null && _env.EdgePort() is { } edgePort)
        {
            SetNotes(n => n[NoteKeys.IspPort] = "tried");
            var map = await _env.Map(IspPort, edgePort, ct).ConfigureAwait(false);
            var tried = map.Forward;
            if (map.Outcome is MapOutcome.Mapped or MapOutcome.MappedWithLease && tried is not null)
            {
                var second = await CheckOutsideAsync(host, IspPort, ct).ConfigureAwait(false);
                if (second.State == OutsideState.Working)
                {
                    _logger.LogInformation("Trailhead found the internet provider blocks port 443; the address now uses port {Port}.", IspPort);
                    await _env.Release(ours443.Id, ct).ConfigureAwait(false);
                    SetNotes(n => n[NoteKeys.IspPort] = IspPort.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    if (!await PublishPortAsync(ct).ConfigureAwait(false))
                    {
                        return false;
                    }

                    return Proven();
                }

                await _env.Release(tried.Id, ct).ConfigureAwait(false);
            }
            else if (tried is not null)
            {
                await _env.Release(tried.Id, ct).ConfigureAwait(false);
            }

            Finish(EndStates.WorksAtHomeOnly, HomeReasons.NotReachable);
            return false;
        }

        Finish(EndStates.WorksAtHomeOnly, first.State == OutsideState.NotReachable ? HomeReasons.NotReachable : HomeReasons.NotProven);
        return false;
    }

    /// <summary>The address Trust my proxy would add, as the page shows it, or null when there's nothing to trust.</summary>
    internal IPAddress? OfferedProxy()
        => _env.Config().KeepMyProxy && _env.Progress.Read().Check?.UntrustedProxy is { } text && IPAddress.TryParse(text, out var proxy) ? proxy : null;

    /// <summary>
    /// Trust my proxy, from the status page, for the one address the admin confirmed. Null when there's nothing to
    /// trust, the offered address is another one, or a run owns the settings.
    /// </summary>
    internal async Task<SettingResult?> TrustProxyAsync(IPAddress confirmed, CancellationToken ct)
    {
        // The fix button for "a proxy left untrusted": Trust my proxy after setup, the same one journalled
        // Known-proxies entry, and only under Keep my proxy, where Known proxies isn't Trailhead's own.
        var position = _env.Progress.Read();
        if (IsRunning || OfferedProxy() is not { } proxy || !proxy.Equals(confirmed) || position.Check is null)
        {
            return null;
        }

        var result = await _env.ApplyOne(NetworkKeys.KnownProxies, new NetworkPlan(proxy, Hostname()), ct).ConfigureAwait(false);
        if (result.Outcome != SettingOutcome.Failed)
        {
            _env.Progress.Answer(a =>
            {
                a.Proxy = ProxyChoices.Trust;
                a.ProxyAddress = proxy.ToString();
            });
            var check = _env.Progress.Read().Check ?? position.Check;
            check.ProxySigns.Remove(ProxySigns.UntrustedProxy);
            _env.Progress.SaveCheck(check);
        }

        return result;
    }

    /// <summary>
    /// "Put it back" for one drifted setting: the same journalled write setup made, with today's plan. Null when
    /// the key isn't one Trailhead journalled, or while a run owns the settings.
    /// </summary>
    internal async Task<SettingResult?> PutBackAsync(string key, CancellationToken ct)
    {
        if (IsRunning || _env.Journal.Find(JournalKinds.JellyfinSetting, key) is null)
        {
            return null;
        }

        var position = _env.Progress.Read();
        var config = _env.Config();
        IPAddress? forwarding;
        if (config.KeepMyProxy)
        {
            // With Keep my proxy the only setting Trailhead wrote is the proxy's own Known-proxies entry.
            // The address the admin confirmed; setups from before that was kept fall back to the check's.
            forwarding = (position.Answers.ProxyAddress ?? position.Check?.UntrustedProxy) is { } text && IPAddress.TryParse(text, out var proxy) ? proxy : null;
        }
        else
        {
            forwarding = _env.Forwarding();
        }

        if (forwarding is null)
        {
            return new SettingResult(key, SettingOutcome.Failed, SettingProblems.InvalidPlan);
        }

        var subnet = string.IsNullOrWhiteSpace(position.Answers.DockerSubnet) ? null : position.Answers.DockerSubnet;
        return await _env.ApplyOne(key, new NetworkPlan(forwarding, Hostname(), ExternalPort(), subnet), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// "It didn't work from my phone": the phone test is the only proof when the outside checker is off, so a
    /// phone that can't connect starts the same single try of port 10443 the outside check would. Only once, only with
    /// Trailhead's own 443 forward in place, and a second press releases the try. Never throws.
    /// </summary>
    internal async Task<PhoneRetry> PhoneFailedAsync()
    {
        Task<PhoneRetry> work;
        lock (_gate)
        {
            if (_run is { IsCompleted: false } || _stopping.IsCancellationRequested)
            {
                return new PhoneRetry(PhoneRetryOutcomes.Running, null);
            }

            work = Task.Run(() => PhoneFailedCoreAsync(_stopping.Token));
            _run = work;
        }

        try
        {
            return await work.ConfigureAwait(false);
        }
        catch (Exception e)
        {
            _logger.LogWarning("Trailhead's phone-test retry failed ({Error})", e.GetType().Name);
            return new PhoneRetry(PhoneRetryOutcomes.MapFailed, null);
        }
    }

    /// <summary>The outside port of the open 10443 try, or null.</summary>
    internal int? TrialPort
    {
        get
        {
            try
            {
                return TrialForward()?.ExternalPort;
            }
            catch (Exception)
            {
                return null;
            }
        }
    }

    private async Task<PhoneRetry> PhoneFailedCoreAsync(CancellationToken ct)
    {
        var outcome = _env.Progress.Read().Outcome;
        if (outcome is null || outcome.State != EndStates.WorksAtHomeOnly || outcome.Reason == HomeReasons.RouterLater
            || _env.Phone() is { Status: PhoneTestStatus.Passed })
        {
            return new PhoneRetry(PhoneRetryOutcomes.NotNow, null);
        }

        if (TrialForward() is { } trial)
        {
            await ReleaseTrialAsync(trial, ct).ConfigureAwait(false);
            Finish(EndStates.WorksAtHomeOnly, HomeReasons.NotReachable);
            return new PhoneRetry(PhoneRetryOutcomes.Released, null);
        }

        if (Notes().ContainsKey(NoteKeys.IspPort))
        {
            return new PhoneRetry(PhoneRetryOutcomes.AlreadyTried, null);
        }

        var ours443 = _env.Forwards().FirstOrDefault(f => f.Owner == RouterMapper.TrailheadOwner && f.ExternalPort == 443 && f.State == ForwardStates.Active);
        if (ours443 is null || _env.EdgePort() is not { } edgePort)
        {
            return new PhoneRetry(PhoneRetryOutcomes.NoForward, null);
        }

        // Recorded before the router is asked, so the one try stays one even if Jellyfin stops half way.
        SetNotes(n => n[NoteKeys.IspPort] = "tried");
        var map = await _env.Map(IspPort, edgePort, ct).ConfigureAwait(false);
        if (map.Outcome is MapOutcome.Mapped or MapOutcome.MappedWithLease && map.Forward is { } forward)
        {
            SetNotes(n => n[NoteKeys.IspTrial] = forward.Id);
            _logger.LogInformation("Trailhead mapped port {Port} for a second phone test.", IspPort);
            return new PhoneRetry(PhoneRetryOutcomes.Trying, IspPort);
        }

        if (map.Forward is { } partial)
        {
            await _env.Release(partial.Id, ct).ConfigureAwait(false);
        }

        return new PhoneRetry(PhoneRetryOutcomes.MapFailed, null);
    }

    private ForwardRecord? TrialForward()
    {
        if (Notes().GetValueOrDefault(NoteKeys.IspTrial) is not { } id)
        {
            return null;
        }

        return _env.Forwards().FirstOrDefault(f => f.Id == id && f.Owner == RouterMapper.TrailheadOwner && f.State == ForwardStates.Active);
    }

    private async Task ReleaseTrialAsync(ForwardRecord trial, CancellationToken ct)
    {
        await _env.Release(trial.Id, ct).ConfigureAwait(false);
        SetNotes(n => n.Remove(NoteKeys.IspTrial));
        _logger.LogInformation("Trailhead released the port {Port} it tried.", trial.ExternalPort);
    }

    /// <summary>The LAN address Trailhead's active forward goes to, or null without one. Never throws.</summary>
    internal string? ForwardClient
    {
        get
        {
            try
            {
                return OurForward()?.InternalClient is { Length: > 0 } client ? client : null;
            }
            catch (Exception)
            {
                return null;
            }
        }
    }

    /// <summary>The port the outside reaches now (one source of truth with the health run).</summary>
    internal int OutsidePort => ExternalPort();

    internal SetupProgress Progress => _env.Progress;

    // Every outside answer is kept for the health run after setup and logged: 0.9.1 logged nothing, so a "port
    // open" that was really another server left no trace in the diagnostics.
    private async Task<OutsideResult> CheckOutsideAsync(string host, int port, CancellationToken ct)
    {
        var result = await _env.Outside.CheckAsync(host, port, ct).ConfigureAwait(false);
        _outside = result;
        _logger.LogInformation("Trailhead's outside check of port {Port}: {State} ({Reason:l}).", port, result.State, result.Reason ?? "none");
        return result;
    }

    private enum MoveResult
    {
        Moved,
        NotMoved,
        Waiting,
        Stopped,
    }

    /// <summary>
    /// Another server answers on Trailhead's outside port: forward Trailhead's own Edge port (outside = inside, e.g.
    /// 8443) and check it from outside. Proven: the address carries the new port, and a note says which port was
    /// taken. Mapped but not answering yet: the forward stays and Trailhead waits for the router (see
    /// <see cref="RunnerEnvironment.RouterWaitFor"/>). Mapped and another server answers there too, or not mapped:
    /// the new forward goes. Trailhead's old forward goes either way, since the check showed it reaches another
    /// server. Only Trailhead's own forwards are ever touched.
    /// </summary>
    private async Task<MoveResult> MoveOffTakenPortAsync(string host, CancellationToken ct, bool asked = false)
    {
        var taken = OurForward();
        var takenPort = taken?.ExternalPort ?? ExternalPort();
        // Without a forward of its own on the taken port (a move that didn't prove itself released both), only the
        // admin's press may ask for a new one: the button is the asking. Before, the press found nothing to move and
        // the page could only say the move failed, again and again.
        if ((taken is null && !asked) || _env.EdgePort() is not { } edgePort || takenPort == edgePort)
        {
            // A forward the admin made, or Docker's: not Trailhead's to change.
            _logger.LogInformation("Another server answers on port {Port}, and Trailhead has no forward of its own it could move.", takenPort);
            return MoveResult.NotMoved;
        }

        var map = await _env.Map(edgePort, edgePort, ct).ConfigureAwait(false);
        var tried = map.Outcome is MapOutcome.Mapped or MapOutcome.MappedWithLease ? map.Forward : null;
        var proven = false;
        var otherThere = false;
        if (tried is not null)
        {
            for (var i = 0; i < Math.Max(1, _env.NewForwardChecks) && !proven && !otherThere; i++)
            {
                if (i > 0)
                {
                    await Task.Delay(_env.NewForwardWait, _env.Time, ct).ConfigureAwait(false);
                }

                var answer = await CheckOutsideAsync(host, edgePort, ct).ConfigureAwait(false);
                proven = answer.State == OutsideState.Working;

                // Something else answered there: waiting won't make it Trailhead.
                otherThere = answer.State == OutsideState.OtherServer;
            }
        }

        if (taken is not null && taken.Id != tried?.Id)
        {
            await _env.Release(taken.Id, ct).ConfigureAwait(false);
        }

        if (proven)
        {
            return await ProvenMoveAsync(takenPort, edgePort, ct).ConfigureAwait(false);
        }

        if (tried is not null && !otherThere)
        {
            var since = _env.Time.GetUtcNow().ToString("O", System.Globalization.CultureInfo.InvariantCulture);
            SetNotes(n =>
            {
                n[NoteKeys.PortWaiting] = takenPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
                n[NoteKeys.PortWaitingSince] = since;
            });
            _logger.LogInformation("Another server answers on port {Port}; Trailhead's own port {Edge} doesn't answer from outside yet, so its forward stays and Trailhead checks again at the next health run.", takenPort, edgePort);
            return MoveResult.Waiting;
        }

        if (tried is not null)
        {
            await _env.Release(tried.Id, ct).ConfigureAwait(false);
        }

        _logger.LogInformation("Another server answers on port {Port}, and Trailhead's own port {Edge} didn't work from outside either.", takenPort, edgePort);
        return MoveResult.NotMoved;
    }

    private async Task<MoveResult> ProvenMoveAsync(int takenPort, int edgePort, CancellationToken ct)
    {
        _logger.LogInformation("Another server answers on port {Port}, so Trailhead now uses port {Edge}.", takenPort, edgePort);
        SetNotes(n =>
        {
            n[NoteKeys.PortTaken] = takenPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
            n.Remove(NoteKeys.PortWaiting);
            n.Remove(NoteKeys.PortWaitingSince);
        });
        return await PublishPortAsync(ct).ConfigureAwait(false) ? MoveResult.Moved : MoveResult.Stopped;
    }

    /// <summary>True while Trailhead's own port is forwarded and it waits for the router to open it.</summary>
    internal bool MoveWaiting
    {
        get
        {
            try
            {
                return Notes().ContainsKey(NoteKeys.PortWaiting);
            }
            catch (Exception)
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Moves off a port another server answers on, as setup would. From the page ("Use port 8443") it checks the
    /// port again first. From the health run, <paramref name="known"/> is the answer that run just had: no second
    /// check, and no health run after it (the caller is one). While Trailhead waits for the router, this is the check
    /// again: proven finishes the move, too long or another server there gives up. Never throws.
    /// </summary>
    internal async Task<string> MovePortAsync(OutsideResult? known = null)
    {
        Task<string> work;
        lock (_gate)
        {
            if (_run is { IsCompleted: false } || _stopping.IsCancellationRequested)
            {
                return MovePortOutcomes.Running;
            }

            _moving = true;
            work = Task.Run(() => MovePortCoreAsync(known, _stopping.Token));
            _run = work;
        }

        var outcome = MovePortOutcomes.Failed;
        try
        {
            outcome = await work.ConfigureAwait(false);
            return outcome;
        }
        catch (Exception e)
        {
            _logger.LogWarning("Trailhead couldn't move to its own port ({Error})", e.GetType().Name);
            return outcome;
        }
        finally
        {
            _lastMove = outcome;
            _moving = false;
        }
    }

    private volatile bool _moving;
    private volatile string? _lastMove;

    /// <summary>
    /// True while a move runs, from the page or from the health run. The page asks, so a reload mid-move shows the
    /// move going on and doesn't offer the button again (owner's test: after a reload it offered "Use port 8443"
    /// while the move it had started was still running).
    /// </summary>
    internal bool MoveRunning => _moving;

    /// <summary>How the last move since Jellyfin started ended, whoever started it. Null: none yet.</summary>
    internal string? LastMoveOutcome => _lastMove;

    private async Task<string> MovePortCoreAsync(OutsideResult? known, CancellationToken ct)
    {
        _outside = known;
        var host = Hostname();
        var now = known ?? await CheckOutsideAsync(host, ExternalPort(), ct).ConfigureAwait(false);
        var outcome = Notes().TryGetValue(NoteKeys.PortWaiting, out var waitingFor)
            ? await WaitedAsync(waitingFor, now, ct).ConfigureAwait(false)
            : await MoveCoreAsync(host, now, known is null, ct).ConfigureAwait(false);

        if (known is null && outcome != MovePortOutcomes.CouldNotCheck)
        {
            await EndedAsync().ConfigureAwait(false);
        }

        return outcome;
    }

    private async Task<string> MoveCoreAsync(string host, OutsideResult now, bool asked, CancellationToken ct)
    {
        if (now.State == OutsideState.Working)
        {
            Proven();
            return MovePortOutcomes.NotTaken;
        }

        if (now.State != OutsideState.OtherServer)
        {
            return MovePortOutcomes.CouldNotCheck;
        }

        switch (await MoveOffTakenPortAsync(host, ct, asked).ConfigureAwait(false))
        {
            case MoveResult.Moved:
                Proven();
                return MovePortOutcomes.Moved;
            case MoveResult.Waiting:
                Finish(EndStates.WorksAtHomeOnly, HomeReasons.RouterWaiting);
                return MovePortOutcomes.Waiting;
            case MoveResult.NotMoved:
                Finish(EndStates.WorksAtHomeOnly, HomeReasons.PortTaken);
                return MovePortOutcomes.Failed;
            default:
                return MovePortOutcomes.Failed;
        }
    }

    // The check again while Trailhead waits for the router: `now` is the answer on its own port (the forward it keeps
    // is its active one, so the outside port is that one).
    private async Task<string> WaitedAsync(string waitingFor, OutsideResult now, CancellationToken ct)
    {
        var edgePort = _env.EdgePort() ?? ExternalPort();
        var takenPort = int.TryParse(waitingFor, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var p) ? p : 443;
        if (now.State == OutsideState.Working)
        {
            if (await ProvenMoveAsync(takenPort, edgePort, ct).ConfigureAwait(false) != MoveResult.Moved)
            {
                return MovePortOutcomes.Failed;
            }

            Proven();
            return MovePortOutcomes.Moved;
        }

        var since = Notes().TryGetValue(NoteKeys.PortWaitingSince, out var text)
            && DateTimeOffset.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var s) ? s : DateTimeOffset.MinValue;
        var waited = _env.Time.GetUtcNow() - since;
        if (now.State != OutsideState.OtherServer && waited < _env.RouterWaitFor)
        {
            return now.State == OutsideState.NotReachable ? MovePortOutcomes.Waiting : MovePortOutcomes.CouldNotCheck;
        }

        // Too long, or another server answers on Trailhead's own port too: the forward goes.
        foreach (var f in _env.Forwards().Where(f => f.Owner == RouterMapper.TrailheadOwner && f.ExternalPort == edgePort && f.State == ForwardStates.Active).ToList())
        {
            await _env.Release(f.Id, ct).ConfigureAwait(false);
        }

        SetNotes(n =>
        {
            n.Remove(NoteKeys.PortWaiting);
            n.Remove(NoteKeys.PortWaitingSince);
        });
        _logger.LogInformation("Trailhead's own port {Edge} still didn't answer from outside after {Minutes} minutes, so its forward is gone.", edgePort, (int)waited.TotalMinutes);
        Finish(EndStates.WorksAtHomeOnly, HomeReasons.PortTaken);
        return MovePortOutcomes.Failed;
    }

    private ForwardRecord? OurForward()
    {
        var port = ExternalPort();
        return _env.Forwards().FirstOrDefault(f => f.Owner == RouterMapper.TrailheadOwner && f.ExternalPort == port && f.State == ForwardStates.Active);
    }

    private bool Proven()
    {
        if (_outside is not { State: OutsideState.Working })
        {
            // Proven by the phone test: its pass is the outside answer the health run gets.
            _outside = new OutsideResult(OutsideState.Working, "phone");
        }

        _env.Progress.MarkDone(SetupStep.OutsideCheck);
        _env.Progress.MarkDone(SetupStep.Done);
        Finish(EndStates.Working, null);
        return false;
    }

    // The published URL must say the port outside clients use. Written only when it would change.
    private async Task<bool> PublishPortAsync(CancellationToken ct)
    {
        if (_env.Forwarding() is not { } forwarding)
        {
            return true;
        }

        var result = await _env.ApplyOne(NetworkKeys.PublishedServerUri, new NetworkPlan(forwarding, Hostname(), ExternalPort()), ct).ConfigureAwait(false);
        if (result.Outcome == SettingOutcome.Failed)
        {
            Stop(StopReasons.SettingsFailed, result.Problem);
            return false;
        }

        return true;
    }

    /// <summary>The port the outside reaches: Trailhead's active forward's, else 443 (the same rule as the health run).</summary>
    private int ExternalPort()
    {
        try
        {
            return _env.Forwards().FirstOrDefault(f => f.Owner == RouterMapper.TrailheadOwner && f.State == ForwardStates.Active)?.ExternalPort ?? 443;
        }
        catch (Exception)
        {
            return 443;
        }
    }

    private void KeepProxySetting(bool keep)
    {
        if (_env.Config().KeepMyProxy != keep)
        {
            _env.UpdateConfig(c => c.KeepMyProxy = keep);
        }
    }

    private string Hostname() => (_env.Config().Hostname ?? string.Empty).Trim().TrimEnd('.');

    private Dictionary<string, string> Notes() => _env.Progress.ReadNotes();

    private void SetNotes(Action<Dictionary<string, string>> change) => _env.Progress.ChangeNotes(change);

    private void SetStep(SetupStep step)
    {
        lock (_gate)
        {
            _step = step;
            _state = RunnerStates.Running;
            _question = null;
            if (step != SetupStep.Certificate)
            {
                _certificateStarted = null;
            }

            if (step != SetupStep.Restart)
            {
                _live = null;
            }
        }
    }

    private void SetState(string state)
    {
        lock (_gate)
        {
            _state = state;
        }
    }

    /// <summary>The proxy to trust: the check's offer, only when it is the very address the admin confirmed.</summary>
    internal static IPAddress? ConfirmedProxy(CheckFacts facts, SetupAnswers answers)
        => facts.UntrustedProxy is { } offered && IPAddress.TryParse(offered, out var proxy)
           && answers.ProxyAddress is { } confirmed && IPAddress.TryParse(confirmed, out var said) && proxy.Equals(said)
            ? proxy
            : null;

    private void Ask(string question)
    {
        lock (_gate)
        {
            _state = RunnerStates.Waiting;
            _question = question;
        }
    }

    private bool EdgeIsRunning() => _env.EdgeRunning?.Invoke() ?? true;

    private string? EdgeReason()
    {
        var reason = _env.EdgeNotRunning?.Invoke();
        return string.IsNullOrEmpty(reason) ? null : reason;
    }

    private void Stop(string reason, string? detail = null)
    {
        Record(EndStates.Stopped, detail is null ? reason : reason + ":" + detail);
    }

    private void Finish(string end, string? reason) => Record(end, reason);

    private void Record(string end, string? reason)
    {
        try
        {
            _env.Progress.SetOutcome(new SetupOutcome { State = end, Reason = reason, At = _env.Time.GetUtcNow() });
        }
        catch (Exception e)
        {
            _logger.LogWarning("Trailhead couldn't record how setup ended ({Error})", e.GetType().Name);
        }

        lock (_gate)
        {
            _state = RunnerStates.Finished;
            _question = null;
        }
    }
}
