using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Jellyfin.Plugin.Trailhead.Network;

/// <summary>
/// One Windows Firewall rule as the firewall API holds it: numbers and names, never words in the display language.
/// The numbers are the API's own (NET_FW_RULE_DIRECTION, NET_FW_ACTION, IANA protocol numbers, NET_FW_PROFILE_TYPE2).
/// </summary>
internal sealed record WindowsRule(string Name, bool Enabled, int Direction, int Action, int Protocol, int Profiles, string? Program, string? LocalPorts = null);

/// <summary>Reads the inbound rules. Null means "couldn't tell", and nothing is shown.</summary>
internal interface IWindowsRuleSource
{
    Task<IReadOnlyList<WindowsRule>?> ReadAsync(CancellationToken ct);
}

/// <summary>
/// The Windows Firewall API (<c>HNetCfg.FwPolicy2</c>, <c>INetFwPolicy2.Rules</c>), late-bound. Reading needs no admin.
/// Before this, the block rules came from <c>netsh advfirewall firewall show rule name=all verbose</c>, whose keys and
/// values are in the display language: on a German Windows "Regelname:" and "Blockieren" matched nothing, so a server
/// that Windows was blocking showed no warning at all.
/// </summary>
internal sealed class ComWindowsRules : IWindowsRuleSource
{
    internal static readonly ComWindowsRules Instance = new();

    internal const int DirectionIn = 1;
    internal const int ActionBlock = 0;
    internal const int ProtocolTcp = 6;
    internal const int ProtocolUdp = 17;
    internal const int ProfileDomain = 1;
    internal const int ProfilePrivate = 2;
    internal const int ProfilePublic = 4;

    public Task<IReadOnlyList<WindowsRule>?> ReadAsync(CancellationToken ct)
    {
        // A few thousand rules take a moment over COM: off the caller's thread.
        return Task.Run(() => OperatingSystem.IsWindows() ? Read() : null, ct);
    }

    [SupportedOSPlatform("windows")]
    private static IReadOnlyList<WindowsRule>? Read()
    {
        object? policy = null;
        try
        {
            var type = Type.GetTypeFromProgID("HNetCfg.FwPolicy2", throwOnError: false);
            if (type is null)
            {
                return null;
            }

            policy = Activator.CreateInstance(type);
            if (policy is null)
            {
                return null;
            }

            dynamic fw = policy;
            var found = new List<WindowsRule>();
            foreach (dynamic rule in fw.Rules)
            {
                try
                {
                    found.Add(new WindowsRule(
                        (string?)rule.Name ?? string.Empty,
                        (bool)rule.Enabled,
                        (int)rule.Direction,
                        (int)rule.Action,
                        (int)rule.Protocol,
                        (int)rule.Profiles,
                        (string?)rule.ApplicationName,
                        (string?)rule.LocalPorts));
                }
                finally
                {
                    Marshal.FinalReleaseComObject(rule);
                }
            }

            return found;
        }
        catch (Exception)
        {
            // No firewall service, a policy that refuses, a COM fault: unknown, so no warning rather than a wrong one.
            return null;
        }
        finally
        {
            if (policy is not null && Marshal.IsComObject(policy))
            {
                Marshal.FinalReleaseComObject(policy);
            }
        }
    }
}
