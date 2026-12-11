using System.IO.Compression;
using Jellyfin.Plugin.Trailhead.Diagnostics;
using Jellyfin.Plugin.Trailhead.Tests.Acme;
using Xunit;

namespace Jellyfin.Plugin.Trailhead.Tests.Diagnostics;

/// <summary>"Download diagnostics" (A9): what's in the zip, read back from the bytes Build returns.</summary>
public sealed class DiagnosticsBundleTests : IDisposable
{
    private const string PlainKey = "SENTINELplainDynuKey0123456789";
    private const string SealedKey = "cg1:QUJDREVGR0hJSktMTU5PUFFSU1RVVldY";
    private const string Marker = "SENTINELedgeMarker42";
    private const string Name = "trailhead-sentinel.freeddns.org";
    private const string PublicV4 = "203.0.113.77";
    private const string PublicV6 = "2001:db8:85a3::8a2e:370:7334";
    private const string LanV4 = "192.168.1.50";

    private readonly TempFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    private string Log(params string[] lines)
    {
        var path = _folder.File("log_" + Guid.NewGuid().ToString("N") + ".log");
        File.WriteAllLines(path, lines);
        return path;
    }

    private DiagnosticsInputs Inputs(IReadOnlyList<string>? logs = null, params (string, Func<string?>)[] documents) => new()
    {
        LogFiles = () => logs ?? Array.Empty<string>(),
        Documents = documents,
        Secrets = () => new[] { PlainKey, SealedKey, Marker, string.Empty, "abc" },
        Names = () => new[] { Name },
        About = () => "Trailhead 0.0.0 on Jellyfin 12.4.0",
    };

    private static Dictionary<string, string> Read(byte[] zip)
    {
        using var archive = new ZipArchive(new MemoryStream(zip));
        return archive.Entries.ToDictionary(e => e.FullName, e =>
        {
            using var reader = new StreamReader(e.Open());
            return reader.ReadToEnd();
        });
    }

    private static string All(byte[] zip) => string.Join("\n", Read(zip).Values);

    private string Everything() => Log(
        "[2026-12-11 10:00:00.000 +00:00] [INF] [12] Jellyfin.Plugin.Trailhead.Health.AddressSync: Pointed " + Name + " at " + PublicV4 + " and " + PublicV6 + " from " + LanV4,
        "[2026-12-11 10:00:01.000 +00:00] [INF] [12] Jellyfin.Plugin.Trailhead.Dns.DynuClient: sent API-Key: " + PlainKey,
        "[2026-12-11 10:00:02.000 +00:00] [INF] [12] Jellyfin.Plugin.Trailhead.Edge.EdgeService: marker " + Marker + " key " + SealedKey,
        "[2026-12-11 10:00:03.000 +00:00] [INF] [12] Jellyfin.Plugin.Trailhead.Api: Authorization: Bearer abcdefSECRETbearer",
        "[2026-12-11 10:00:04.000 +00:00] [INF] [12] Jellyfin.Plugin.Trailhead.Api: GET /Items?api_key=SECRETquery123&x=1",
        "[2026-12-11 10:00:05.000 +00:00] [INF] [12] Jellyfin.Plugin.Trailhead.Dns: header api-key: SECRETheaderKey");

    [Fact]
    public void Keys_markers_tokens_the_name_and_public_addresses_are_never_in_the_zip_by_default()
    {
        var zip = DiagnosticsBundle.Build(
            Inputs(new[] { Everything() }, ("settings", () => "{\"DynuKey\":\"" + SealedKey + "\",\"Hostname\":\"" + Name + "\"}"), ("journal", () => "{\"before\":\"cg1:T0xEc2VhbGVka2V5dmFsdWU=\"}")),
            showAddresses: false);

        var text = All(zip);
        foreach (var never in new[] { PlainKey, SealedKey, Marker, Name, PublicV4, PublicV6, "SECRETbearer", "SECRETquery123", "SECRETheaderKey", "cg1:" })
        {
            Assert.DoesNotContain(never, text, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Contains(LanV4, text, StringComparison.Ordinal);
        Assert.Contains(DiagnosticsBundle.Name, text, StringComparison.Ordinal);
        Assert.Contains(DiagnosticsBundle.PublicAddress, text, StringComparison.Ordinal);
    }

    [Fact]
    public void Ticking_the_box_leaves_the_name_and_addresses_in_and_still_no_secret()
    {
        var zip = DiagnosticsBundle.Build(Inputs(new[] { Everything() }), showAddresses: true);

        var text = All(zip);
        Assert.Contains(Name, text, StringComparison.Ordinal);
        Assert.Contains(PublicV4, text, StringComparison.Ordinal);
        Assert.Contains(PublicV6, text, StringComparison.Ordinal);
        foreach (var never in new[] { PlainKey, SealedKey, Marker, "SECRETbearer", "SECRETquery123", "SECRETheaderKey" })
        {
            Assert.DoesNotContain(never, text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Only_Trailheads_log_lines_and_their_exception_lines_are_kept()
    {
        var log = Log(
            "[2026-12-11 10:00:00.000 +00:00] [INF] [1] Emby.Server.Implementations.Library: user alice watched something",
            "[2026-12-11 10:00:01.000 +00:00] [WRN] [1] Jellyfin.Plugin.Trailhead.Router.RouterMapper: router said no",
            "System.Net.Http.HttpRequestException: refused",
            "   at Somewhere()",
            "[2026-12-11 10:00:02.000 +00:00] [INF] [1] Jellyfin.Api.Auth: bob signed in",
            "   at NotOurs()");

        var lines = Read(DiagnosticsBundle.Build(Inputs(new[] { log }), showAddresses: true))["trailhead-log.txt"].Split('\n');

        Assert.Equal(3, lines.Length);
        Assert.Contains("router said no", lines[0], StringComparison.Ordinal);
        Assert.Equal("   at Somewhere()", lines[2]);
    }

    [Fact]
    public void The_newest_log_goes_last_so_it_reads_in_order()
    {
        var older = Log("[2026-12-10 10:00:00.000 +00:00] [INF] [1] Jellyfin.Plugin.Trailhead.X: older");
        var newer = Log("[2026-12-11 10:00:00.000 +00:00] [INF] [1] Jellyfin.Plugin.Trailhead.X: newer");

        var text = Read(DiagnosticsBundle.Build(Inputs(new[] { newer, older }), showAddresses: true))["trailhead-log.txt"];

        Assert.True(text.IndexOf("older", StringComparison.Ordinal) < text.IndexOf("newer", StringComparison.Ordinal));
    }

    [Fact]
    public void Nothing_to_read_still_makes_a_zip_that_says_so_never_an_empty_pass()
    {
        var files = Read(DiagnosticsBundle.Build(Inputs(), showAddresses: false));

        Assert.Equal(new[] { "about.txt", "trailhead-log.txt" }, files.Keys.OrderBy(k => k, StringComparer.Ordinal));
        Assert.Equal("(no Trailhead lines in Jellyfin's log)", files["trailhead-log.txt"]);
    }

    [Fact]
    public void A_part_that_throws_is_written_as_null_and_the_rest_still_comes()
    {
        var files = Read(DiagnosticsBundle.Build(
            Inputs(null, ("health", () => throw new IOException("locked")), ("journal", () => "{\"ok\":true}")),
            showAddresses: false));

        Assert.Equal("null", files["health.json"]);
        Assert.Equal("{\"ok\":true}", files["journal.json"]);
    }

    [Fact]
    public void An_old_published_domain_the_windows_user_and_a_short_ipv6_are_hidden_by_default()
    {
        // The documents as WizardServices serialises them: the journal's before-value holds the admin's own earlier
        // published URL, and a JSON path doubles its backslashes.
        var journal = "[{\"Kind\":\"network\",\"Key\":\"PublishedServerUriBySubnet\",\"Before\":[\"external=https://media.example.org\",\"internal=lan.example.net\"],\"Written\":[\"external=https://" + Name + "\"]}]";
        var firewall = "[{\"Program\":\"C:\\\\Users\\\\alice\\\\Jellyfin\\\\jellyfin.exe\",\"Other\":\"/home/bobby/jellyfin/jellyfin\"}]";
        var zip = DiagnosticsBundle.Build(
            Inputs(new[] { Log("[2026-12-11 10:00:00.000 +00:00] [INF] [1] Jellyfin.Plugin.Trailhead.Health.AddressSync: seen 2001::5 and ::1 at 10:00:00") }, ("journal", () => journal), ("firewall", () => firewall)),
            showAddresses: false);

        var text = All(zip);
        foreach (var never in new[] { "media.example.org", "lan.example.net", "alice", "bobby", "2001::5" })
        {
            Assert.DoesNotContain(never, text, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Contains("%USERPROFILE%\\\\Jellyfin\\\\jellyfin.exe", text, StringComparison.Ordinal);
        Assert.Contains("~/jellyfin/jellyfin", text, StringComparison.Ordinal);
        Assert.Contains("::1 at 10:00:00", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("seen 2001::5 here", "seen [public address] here")]
    [InlineData("seen 2a02::1 here", "seen [public address] here")]
    [InlineData("seen ::1 here", "seen ::1 here")]
    [InlineData("seen fe80::1 here", "seen fe80::1 here")]
    [InlineData("at 10:00:00.000", "at 10:00:00.000")]
    [InlineData("mac aa:bb:cc:dd:ee:ff", "mac aa:bb:cc:dd:ee:ff")]
    public void Short_ipv6_forms_are_candidates_and_only_public_ones_are_replaced(string text, string expected)
        => Assert.Equal(expected, DiagnosticsBundle.Redact(text, Array.Empty<string>(), Array.Empty<string>(), showAddresses: false));

    [Theory]
    [InlineData("10.0.0.1", false)]
    [InlineData("172.16.5.4", false)]
    [InlineData("172.32.0.1", true)]
    [InlineData("192.168.0.1", false)]
    [InlineData("100.64.1.1", false)]
    [InlineData("169.254.1.1", false)]
    [InlineData("127.0.0.1", false)]
    [InlineData("8.8.8.8", true)]
    [InlineData("fe80::1", false)]
    [InlineData("fd00::1", false)]
    [InlineData("::1", false)]
    [InlineData("2606:4700::1111", true)]
    public void Which_addresses_count_as_public(string address, bool isPublic)
        => Assert.Equal(isPublic, DiagnosticsBundle.IsPublic(System.Net.IPAddress.Parse(address)));
}
