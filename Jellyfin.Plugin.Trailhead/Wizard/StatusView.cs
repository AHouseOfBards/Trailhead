using System.Globalization;
using System.Net;
using Jellyfin.Plugin.Trailhead.Configuration;
using Jellyfin.Plugin.Trailhead.Health;
using Jellyfin.Plugin.Trailhead.Network;
using Jellyfin.Plugin.Trailhead.Settings;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Trailhead.Wizard;

/// <summary>What the status page is built from. Each may throw; that part is then left out.</summary>
internal sealed class StatusInputs
{
    internal required Func<PluginConfiguration> Config { get; init; }

    internal required Func<HealthReport?> Health { get; init; }

    internal required Func<HealthReport?, bool> Stale { get; init; }

    internal required Func<DateTime?> StoredExpiry { get; init; }

    internal required Func<int?> EdgePort { get; init; }

    internal required Func<IPAddress?> LanAddress { get; init; }

    internal required Func<IReadOnlyList<DriftItem>> Drift { get; init; }

    internal required Func<bool> JournalDamaged { get; init; }

    /// <summary>What the "Needs attention" box needs besides setup's record. Null: only setup's own items.</summary>
    internal Func<AttentionFacts>? Attention { get; init; }

    /// <summary>An admin prompt for a firewall rule is up on the server's screen right now.</summary>
    internal Func<bool>? FirewallPrompting { get; init; }

    internal TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>The Let's Encrypt the certificates come from. Staging puts a small "test certificates" note on the page.</summary>
    internal Acme.LetsEncrypt Ca { get; init; } = Acme.LetsEncrypt.ForThisBuild;
}

/// <summary>The forward to copy (RASA's recovery file): for when the router is replaced or reset.</summary>
internal sealed record RouterValues(int ExternalPort, int? InternalPort, string? ServerAddress, string Protocol);

internal sealed record DriftView(string Key, string State);

/// <summary>The status page's data. Codes and values only; the page has the words.</summary>
internal sealed record StatusView(
    string? Address,
    string? EndState,
    string? EndReason,
    DateTimeOffset? CertificateExpires,
    string CertificateSource,
    DateTimeOffset? LastHealth,
    int? LastHealthAgeSeconds,
    bool HealthStale,
    string? Overall,
    RouterValues? Router,
    string? DockerPorts,
    string? FirewallCommand,
    IReadOnlyList<DriftView> Drift,
    IReadOnlyList<AttentionItem> Attention,
    bool JournalDamaged,
    string? RouterOutcome = null,
    string? FirewallOutcome = null,
    bool ShowPublicNote = false,
    Health.UpdateStatus? Update = null,
    bool OutsideCheckAllowed = true,
    bool UpdateCheckAllowed = true,
    FirewallSteps? FirewallSteps = null,
    bool FirewallPrompting = false,
    bool TestCertificates = false,
    DateTimeOffset? EndAt = null)
{
    internal static StatusView From(StatusInputs inputs, SetupRunner runner, ILogger logger)
    {
        T? Try<T>(Func<T> read)
        {
            try
            {
                return read();
            }
            catch (Exception e)
            {
                logger.LogInformation("Trailhead's status page couldn't read a part ({Error}).", e.GetType().Name);
                return default;
            }
        }

        var config = Try(inputs.Config) ?? new PluginConfiguration();
        var host = (config.Hostname ?? string.Empty).Trim().TrimEnd('.');
        var position = Try(runner.Progress.Read);
        var notes = Try(runner.Progress.ReadNotes) ?? new Dictionary<string, string>();
        var port = Try(() => runner.OutsidePort);
        if (port == 0)
        {
            port = 443;
        }

        var address = host.Length == 0 ? null : "https://" + host + (port == 443 ? string.Empty : ":" + port.ToString(CultureInfo.InvariantCulture));

        var report = Try(inputs.Health);
        var now = inputs.Time.GetUtcNow();
        DateTimeOffset? expires = null;
        var source = "none";
        if (report?.Checks.FirstOrDefault(c => c.Id == CheckIds.Certificate)?.Facts is { } facts && facts.TryGetValue("expires", out var served)
            && DateTimeOffset.TryParse(served, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var servedAt))
        {
            expires = servedAt;
            source = "served";
        }
        else if (Try(inputs.StoredExpiry) is { } stored)
        {
            expires = new DateTimeOffset(DateTime.SpecifyKind(stored, DateTimeKind.Utc));
            source = "stored";
        }

        var edgePort = Try(inputs.EdgePort);
        var lan = Try(inputs.LanAddress);
        var keep = config.KeepMyProxy;
        // One source of truth: the address the forward goes to, when Trailhead has one; else the mapper's own pick.
        var server = Try(() => runner.ForwardClient) ?? lan?.ToString();
        var router = host.Length == 0 || keep ? null : new RouterValues(port, edgePort, server, "TCP");
        var check = position?.Check;
        string? docker = null;
        if (check?.IsDocker == true && edgePort is { } ep)
        {
            docker = FirewallCommands.DockerPorts(ep, check.BindLowPorts);
        }

        var attention = (inputs.Attention is { } attentionFacts ? Try(attentionFacts) : null) ?? new AttentionFacts();
        var drift = (Try(inputs.Drift) ?? Array.Empty<DriftItem>()).Select(d => new DriftView(d.Key, d.State.ToString())).ToList();
        return new StatusView(
            address,
            position?.Outcome?.State,
            position?.Outcome?.Reason,
            expires,
            source,
            report?.CheckedAt,
            report is null ? null : (int)Math.Max(0, (now - report.CheckedAt).TotalSeconds),
            Try(() => inputs.Stale(report)),
            report?.Overall,
            router,
            docker,
            notes.GetValueOrDefault(NoteKeys.FirewallCommand),
            drift,
            Wizard.Attention.Visible(Wizard.Attention.Build(check, notes, port, keep, attention), config.Dismissed),
            Try(inputs.JournalDamaged),
            notes.GetValueOrDefault(NoteKeys.Router),
            notes.GetValueOrDefault(NoteKeys.Firewall),
            address is not null && !config.PublicNoteSeen,
            attention.Update,
            config.OutsideCheckAllowed,
            config.UpdateCheckAllowed,
            notes.GetValueOrDefault(NoteKeys.FirewallSteps) is { } steps ? Try(() => System.Text.Json.JsonSerializer.Deserialize<FirewallSteps>(steps)) : null,
            inputs.FirewallPrompting is { } prompting && Try(prompting),
            !inputs.Ca.IsProduction,
            position?.Outcome?.At);
    }
}
