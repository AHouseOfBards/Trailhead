using System.Text.Json;
using Campground.Shared.Storage;
using Jellyfin.Plugin.Trailhead.Configuration;

namespace Jellyfin.Plugin.Trailhead.Settings;

/// <summary>
/// The setup steps, in order (03 §3). The names are stored, not the numbers, so a step can be put between two others
/// (Check came in M5), but never renamed.
/// </summary>
internal enum SetupStep
{
    Key,
    Name,

    /// <summary>Step 1, the network check. It runs after the name because the page asks for the key and the name first (M0).</summary>
    Check,
    AdminWarning,
    Certificate,
    JellyfinSettings,
    Restart,
    Gate,
    Router,
    OutsideCheck,
    Done,
}

/// <summary>Answers the admin gave, so a continued setup doesn't ask again (T39).</summary>
internal sealed class SetupAnswers
{
    /// <summary>The home subnet the admin confirmed for Docker (03 §2b), or null when none was asked or given.</summary>
    public string? DockerSubnet { get; set; }

    /// <summary>The admin chose "Finish the router later" (T38).</summary>
    public bool FinishRouterLater { get; set; }

    /// <summary>What to do about a reverse proxy the check found (T31, T40): <see cref="ProxyChoices"/>, or null when not asked.</summary>
    public string? Proxy { get; set; }

    /// <summary>
    /// With <see cref="ProxyChoices.Trust"/>: the one address the admin saw on the button and confirmed. Setup trusts
    /// it only while the check still names the same address; any other answer asks again.
    /// </summary>
    public string? ProxyAddress { get; set; }

    /// <summary>The admin has seen the "an administrator has no password" warning (T7). It never blocks more than that.</summary>
    public bool AdminWarningSeen { get; set; }
}

/// <summary>The answers to "you already have a reverse proxy".</summary>
internal static class ProxyChoices
{
    /// <summary>Keep my proxy (T31): no Edge, no router change, no Jellyfin network setting.</summary>
    internal const string Keep = "keep";

    /// <summary>Keep my proxy, and add its address to Known proxies (T40), with the restart.</summary>
    internal const string Trust = "trust";

    /// <summary>Full Trailhead anyway, every old value journalled.</summary>
    internal const string Full = "full";

    internal static bool IsKnown(string? choice) => choice is Keep or Trust or Full;
}

/// <summary>How setup ended, or why it stopped. Null while it has neither.</summary>
internal sealed class SetupOutcome
{
    /// <summary>One of <see cref="EndStates"/>.</summary>
    public string State { get; set; } = string.Empty;

    /// <summary>A code saying why (for <c>stopped</c> and <c>works_at_home</c>), never free text.</summary>
    public string? Reason { get; set; }

    public DateTimeOffset At { get; set; }
}

/// <summary>Setup's end states (B4: never "done" without proof).</summary>
internal static class EndStates
{
    /// <summary>Proven from outside: the outside check's token or the phone test came back.</summary>
    internal const string Working = "working";

    /// <summary>Set up for home use; outside access isn't proven (router later, or no proof yet).</summary>
    internal const string WorksAtHomeOnly = "works_at_home";

    /// <summary>The admin kept their own reverse proxy (T31). Trailhead's listener, router step and settings stay out.</summary>
    internal const string ProxyKept = "proxy_kept";

    /// <summary>Stopped, with a reason; Continue tries the step again.</summary>
    internal const string Stopped = "stopped";
}

internal sealed class SetupRecord
{
    public List<string> Done { get; set; } = new();

    public SetupAnswers Answers { get; set; } = new();

    /// <summary>The network check's result (step 1). Kinds and choices only; the one address it holds is a proxy's.</summary>
    public Wizard.CheckFacts? Check { get; set; }

    public SetupOutcome? Outcome { get; set; }

    /// <summary>
    /// Set with <see cref="SetupProgress.RestartAsked"/>: the runner goes on by itself once Jellyfin is back (T29, T39).
    /// Cleared when that run starts, so a crash loop can't keep starting it.
    /// </summary>
    public bool ContinueAfterRestart { get; set; }

    /// <summary>What the router and outside steps left for the status page (codes, the firewall command).</summary>
    public Dictionary<string, string> Notes { get; set; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Set when setup asks Jellyfin to restart: the id of the running copy of this service. A different copy reading
    /// it later means the restart has happened.
    /// </summary>
    public string? RestartAskedBy { get; set; }
}

/// <summary>Where setup is: the steps done, the step to continue at, and the answers given.</summary>
internal sealed record SetupPosition(IReadOnlySet<SetupStep> Done, SetupStep Next, SetupStep? LastSafe, SetupAnswers Answers)
{
    internal Wizard.CheckFacts? Check { get; init; }

    internal SetupOutcome? Outcome { get; init; }

    internal bool ContinueAfterRestart { get; init; }

    /// <summary>True once anything past the name has been recorded: a run has started.</summary>
    internal bool Started { get; init; }
}

/// <summary>
/// A small record of how far setup got (T39), so it continues from its last safe point after a closed page, a
/// restart or a crash. Each step is idempotent and does its own checking; this only says where to pick up. The record
/// is <c>…/campground/trailhead/setup.json</c>, made on the first step that's recorded, never at startup.
/// </summary>
/// <remarks>
/// The Dynu key and the name were saved before this record existed, so those two are read from the configuration as
/// well: an install that had them before this version continues at the step after.
/// </remarks>
internal sealed class SetupProgress
{
    private static readonly object Gate = new();

    private readonly Func<string> _path;
    private readonly Func<PluginConfiguration> _config;

    // One per copy of the service. Jellyfin's in-process restart builds new singletons, so a new id means a new start.
    private readonly string _instance = Guid.NewGuid().ToString("N");

    internal SetupProgress(Func<string> path, Func<PluginConfiguration> config)
    {
        _path = path;
        _config = config;
    }

    internal SetupPosition Read()
    {
        lock (Gate)
        {
            return Position(Load());
        }
    }

    /// <summary>Marks a step done. Marking it again changes nothing.</summary>
    internal SetupPosition MarkDone(SetupStep step)
    {
        lock (Gate)
        {
            var record = Load();
            if (!record.Done.Contains(step.ToString()))
            {
                record.Done.Add(step.ToString());
                Save(record);
            }

            return Position(record);
        }
    }

    /// <summary>Records that Jellyfin is about to restart for setup. The Restart step counts as done once a new start reads this.</summary>
    internal void RestartAsked()
    {
        lock (Gate)
        {
            var record = Load();
            record.RestartAskedBy = _instance;
            record.ContinueAfterRestart = true;
            Save(record);
        }
    }

    /// <summary>Takes the "go on after the restart" flag: true once, then cleared on disk.</summary>
    internal bool TakeContinueAfterRestart()
    {
        lock (Gate)
        {
            var record = Load();
            if (!record.ContinueAfterRestart)
            {
                return false;
            }

            record.ContinueAfterRestart = false;
            Save(record);
            return true;
        }
    }

    /// <summary>Forgets that a step was done, so it runs again (the restart after Trust my proxy, a new check).</summary>
    internal SetupPosition Unmark(params SetupStep[] steps)
    {
        lock (Gate)
        {
            var record = Load();
            var names = steps.Select(s => s.ToString()).ToHashSet(StringComparer.Ordinal);
            if (record.Done.RemoveAll(names.Contains) > 0 || (steps.Contains(SetupStep.Restart) && record.RestartAskedBy is not null))
            {
                if (steps.Contains(SetupStep.Restart))
                {
                    record.RestartAskedBy = null;
                }

                Save(record);
            }

            return Position(record);
        }
    }

    internal SetupPosition SaveCheck(Wizard.CheckFacts facts)
    {
        lock (Gate)
        {
            var record = Load();
            record.Check = facts;
            Save(record);
            return Position(record);
        }
    }

    internal Dictionary<string, string> ReadNotes()
    {
        lock (Gate)
        {
            return new Dictionary<string, string>(Load().Notes ?? new Dictionary<string, string>(), StringComparer.Ordinal);
        }
    }

    internal void ChangeNotes(Action<Dictionary<string, string>> change)
    {
        lock (Gate)
        {
            var record = Load();
            record.Notes ??= new Dictionary<string, string>(StringComparer.Ordinal);
            change(record.Notes);
            Save(record);
        }
    }

    /// <summary>Records how setup ended or why it stopped; null clears it (a run going again).</summary>
    internal void SetOutcome(SetupOutcome? outcome)
    {
        lock (Gate)
        {
            var record = Load();
            if (outcome is null && record.Outcome is null)
            {
                return;
            }

            record.Outcome = outcome;
            Save(record);
        }
    }

    internal SetupPosition Answer(Action<SetupAnswers> change)
    {
        lock (Gate)
        {
            var record = Load();
            change(record.Answers);
            Save(record);
            return Position(record);
        }
    }

    /// <summary>Forgets the whole record (after Remove).</summary>
    internal void Clear()
    {
        lock (Gate)
        {
            new AtomicJsonFile(_path()).Delete();
        }
    }

    private SetupPosition Position(SetupRecord record)
    {
        var done = new HashSet<SetupStep>();
        foreach (var name in record.Done)
        {
            // A step name from a newer Trailhead is kept in the file and ignored here.
            if (Enum.TryParse<SetupStep>(name, out var step) && Enum.IsDefined(step))
            {
                done.Add(step);
            }
        }

        PluginConfiguration? config = null;
        try
        {
            config = _config();
        }
        catch (Exception)
        {
            // No configuration to read: the record alone says where setup is.
        }

        if (!string.IsNullOrWhiteSpace(config?.DynuKey))
        {
            done.Add(SetupStep.Key);
        }

        if (!string.IsNullOrWhiteSpace(config?.Hostname))
        {
            done.Add(SetupStep.Name);
        }

        if (record.RestartAskedBy is { } asker && asker != _instance)
        {
            done.Add(SetupStep.Restart);
        }

        // Continue at the first step not done. The last safe point is the step before it: everything up to there is done.
        var next = Enum.GetValues<SetupStep>().FirstOrDefault(s => !done.Contains(s), SetupStep.Done);
        SetupStep? lastSafe = next == SetupStep.Key ? null : next - 1;
        return new SetupPosition(done, next, lastSafe, Copy(record.Answers))
        {
            Check = record.Check,
            Outcome = record.Outcome,
            ContinueAfterRestart = record.ContinueAfterRestart,
            Started = record.Done.Count > 0 || record.Check is not null || record.Outcome is not null,
        };
    }

    private static SetupAnswers Copy(SetupAnswers a) => new()
    {
        DockerSubnet = a.DockerSubnet,
        FinishRouterLater = a.FinishRouterLater,
        Proxy = a.Proxy,
        ProxyAddress = a.ProxyAddress,
        AdminWarningSeen = a.AdminWarningSeen,
    };

    private SetupRecord Load()
    {
        var file = new AtomicJsonFile(_path());
        try
        {
            return file.Load<SetupRecord>() ?? new SetupRecord();
        }
        catch (JsonException)
        {
            // Unreadable progress costs nothing but a question asked again: every step checks for itself.
            return new SetupRecord();
        }
    }

    private void Save(SetupRecord record) => new AtomicJsonFile(_path()).Save(record);
}
