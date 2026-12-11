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

    internal TimeProvider Time { get; init; } = TimeProvider.System;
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
    IReadOnlyList<string> Warnings,
    bool JournalDamaged,
    string? RouterOutcome = null,
    string? FirewallOutcome = null)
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
        var router = host.Length == 0 || keep ? null : new RouterValues(port, edgePort, lan?.ToString(), "TCP");
        var check = position?.Check;
        string? docker = null;
        if (check?.IsDocker == true && edgePort is { } ep)
        {
            docker = FirewallCommands.DockerPorts(ep, check.BindLowPorts);
        }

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
            WarningsFor(check, notes, port, keep),
            Try(inputs.JournalDamaged),
            notes.GetValueOrDefault(NoteKeys.Router),
            notes.GetValueOrDefault(NoteKeys.Firewall));
    }

    /// <summary>The warnings the page shows, as codes, from the check and the router step.</summary>
    internal static IReadOnlyList<string> WarningsFor(CheckFacts? check, IReadOnlyDictionary<string, string> notes, int port, bool keep)
    {
        var list = new List<string>();
        if (check is not null)
        {
            if (check.AdminWithoutPassword == true)
            {
                list.Add("admin_without_password");
            }

            // Gone once the admin's "Allow Trailhead on this network" added the rule (T47); a command shown isn't proof.
            if (check.WindowsProfile == nameof(NetworkProfile.Public) && notes.GetValueOrDefault(NoteKeys.PublicFirewall) != nameof(Jellyfin.Plugin.Trailhead.Network.FirewallOutcome.Added))
            {
                list.Add("windows_public_network");
            }

            if (check.Nat == nameof(NatKind.DoubleNat))
            {
                list.Add("double_nat");
            }

            if (check.Ports.FirstOrDefault(p => p.Port == 8443) is { Free: false })
            {
                list.Add("port_8443_taken");
            }

            if (check.ProxySigns.Contains(ProxySigns.UntrustedProxy))
            {
                list.Add("untrusted_proxy");
            }

            if (!keep && check.ProxySigns.Contains(ProxySigns.PublishedUrl))
            {
                list.Add("admin_published_url");
            }
        }

        if (!keep && port != 443)
        {
            list.Add(notes.ContainsKey(NoteKeys.IspPort) && notes[NoteKeys.IspPort] != "tried" ? "isp_blocks_443" : "unusual_port");
        }

        if (notes.GetValueOrDefault(NoteKeys.Router) == nameof(Jellyfin.Plugin.Trailhead.Router.MapOutcome.MappedWithLease))
        {
            list.Add("router_lease");
        }

        if (notes.GetValueOrDefault(NoteKeys.Router) is { } r && r.StartsWith("manual_", StringComparison.Ordinal))
        {
            list.Add("router_manual");
        }

        return list;
    }
}
