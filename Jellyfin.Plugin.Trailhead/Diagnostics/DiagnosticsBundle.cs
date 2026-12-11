using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.Trailhead.Diagnostics;

/// <summary>What goes into the bundle. Each part may throw; the bundle then says that part couldn't be read.</summary>
internal sealed class DiagnosticsInputs
{
    /// <summary>Jellyfin's log files, newest first.</summary>
    internal required Func<IReadOnlyList<string>> LogFiles { get; init; }

    /// <summary>Named JSON documents (health, settings, journal, setup, forwards, firewall, ports, update), already serialised.</summary>
    internal required IReadOnlyList<(string Name, Func<string?> Read)> Documents { get; init; }

    /// <summary>
    /// Values that must never appear: the Dynu key (sealed and opened), the Edge marker and probe token, tokens. Empty
    /// and very short values are ignored, so a blank setting can't blank the whole bundle.
    /// </summary>
    internal required Func<IReadOnlyList<string>> Secrets { get; init; }

    /// <summary>The name and the public addresses: hidden unless the admin ticks the box (A9).</summary>
    internal required Func<IReadOnlyList<string>> Names { get; init; }

    internal required Func<string> About { get; init; }
}

/// <summary>
/// "Download diagnostics" (A9, RASA's <c>recovery</c> bundle): Trailhead's own log lines (the newest 2 MiB), health,
/// settings and the undo journal, as a zip. Secrets are always removed. The hostname and public addresses are hidden
/// unless <c>showAddresses</c>. Everything passes through the same redaction, the JSON included, because a journal
/// entry or a published URL can carry the name too.
/// </summary>
internal static partial class DiagnosticsBundle
{
    internal const int MaxLogBytes = 2 * 1024 * 1024;

    /// <summary>Only this much of each log file's end is read: a busy server's daily log can be hundreds of MiB.</summary>
    internal const long MaxReadPerFile = 32L * 1024 * 1024;

    internal const string Secret = "[removed]";
    internal const string Name = "[name]";
    internal const string PublicAddress = "[public address]";

    internal static byte[] Build(DiagnosticsInputs inputs, bool showAddresses)
    {
        var secrets = Safe(inputs.Secrets, Array.Empty<string>()).Where(s => !string.IsNullOrWhiteSpace(s) && s.Trim().Length >= 6).Select(s => s.Trim()).Distinct().OrderByDescending(s => s.Length).ToList();
        var names = showAddresses ? new List<string>() : Safe(inputs.Names, Array.Empty<string>()).Where(s => !string.IsNullOrWhiteSpace(s) && s.Trim().Length >= 4).Select(s => s.Trim().TrimEnd('.')).Distinct().OrderByDescending(s => s.Length).ToList();
        string Clean(string text) => Redact(text, secrets, names, showAddresses);

        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            Add(zip, "about.txt", Clean(Safe(inputs.About, "Trailhead diagnostics")));
            Add(zip, "trailhead-log.txt", Clean(Safe(() => LogLines(inputs.LogFiles()), "(Jellyfin's log couldn't be read)")));
            foreach (var (name, read) in inputs.Documents)
            {
                var text = Safe(read, null) ?? "null";

                // The journal's before-values hold the admin's own earlier published address, which isn't one of
                // Trailhead's names. Only the journal: in the log a host is usually Dynu's or Let's Encrypt's, and
                // hiding those would make the log useless.
                if (!showAddresses && string.Equals(name, "journal", StringComparison.Ordinal))
                {
                    text = HideHosts(text);
                }

                Add(zip, name + ".json", Clean(text));
            }
        }

        return buffer.ToArray();
    }

    /// <summary>
    /// Removes every secret, then (unless shown) the names and every public IP address. Private, loopback, link-local
    /// and CGNAT addresses stay: they say which interface was used without saying where the server is.
    /// </summary>
    internal static string Redact(string text, IReadOnlyList<string> secrets, IReadOnlyList<string> names, bool showAddresses)
    {
        var result = text;
        foreach (var secret in secrets)
        {
            result = result.Replace(secret, Secret, StringComparison.Ordinal);
        }

        // Tokens in the shapes Jellyfin and Trailhead write them, whatever their value.
        result = TokenPattern().Replace(result, m => m.Groups["key"].Value + Secret);
        result = SealedPattern().Replace(result, Secret);

        if (showAddresses)
        {
            return result;
        }

        foreach (var name in names)
        {
            result = result.Replace(name, Name, StringComparison.OrdinalIgnoreCase);
        }

        // A program path on a Windows tray or portable install carries the Windows user name.
        result = WindowsProfilePattern().Replace(result, m => "%USERPROFILE%" + m.Groups["sep"].Value);
        result = UnixHomePattern().Replace(result, "~/");

        result = V4Pattern().Replace(result, m => IPAddress.TryParse(m.Value, out var a) && IsPublic(a) ? PublicAddress : m.Value);
        result = V6Pattern().Replace(result, m => IPAddress.TryParse(m.Value, out var a) && a.AddressFamily == AddressFamily.InterNetworkV6 && IsPublic(a) ? PublicAddress : m.Value);
        return result;
    }

    /// <summary>
    /// The host of every http(s) URL and every <c>external=</c>/<c>internal=</c> value becomes <see cref="Name"/>.
    /// Address literals and localhost are left to the address pass, which keeps the private ones.
    /// </summary>
    internal static string HideHosts(string text)
    {
        string Host(Match m)
        {
            var host = m.Groups["host"].Value;
            var keep = host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || IPAddress.TryParse(host.Trim('[', ']'), out _);
            return keep ? m.Value : m.Groups["lead"].Value + Name;
        }

        return BareSubnetValuePattern().Replace(UrlHostPattern().Replace(text, Host), Host);
    }

    internal static bool IsPublic(IPAddress a)
    {
        if (a.IsIPv4MappedToIPv6)
        {
            a = a.MapToIPv4();
        }

        if (IPAddress.IsLoopback(a))
        {
            return false;
        }

        var b = a.GetAddressBytes();
        if (a.AddressFamily == AddressFamily.InterNetwork)
        {
            return !(b[0] == 10 || b[0] == 0 || (b[0] == 172 && (b[1] & 0xF0) == 16) || (b[0] == 192 && b[1] == 168)
                     || (b[0] == 169 && b[1] == 254) || (b[0] == 100 && (b[1] & 0xC0) == 64) || b[0] >= 224);
        }

        return !(a.IsIPv6LinkLocal || a.IsIPv6SiteLocal || a.IsIPv6Multicast || (b[0] & 0xFE) == 0xFC || a.Equals(IPAddress.IPv6Any));
    }

    /// <summary>
    /// Trailhead's lines from Jellyfin's log: a line whose source is one of Trailhead's loggers, and the exception lines
    /// that follow it. The newest <see cref="MaxLogBytes"/>, oldest first, so it reads like a log.
    /// </summary>
    internal static string LogLines(IReadOnlyList<string> newestFirst)
    {
        var kept = new List<string>();
        long size = 0;
        foreach (var file in newestFirst)
        {
            var lines = Tail(file);
            var block = new List<string>();
            var inEntry = false;
            foreach (var line in lines)
            {
                if (line.StartsWith('['))
                {
                    inEntry = line.Contains("] Jellyfin.Plugin.Trailhead", StringComparison.Ordinal);
                }

                if (inEntry)
                {
                    block.Add(line);
                }
            }

            // This file is older than everything kept so far: its lines go in front, newest last.
            for (var i = block.Count - 1; i >= 0 && size < MaxLogBytes; i--)
            {
                kept.Insert(0, block[i]);
                size += Encoding.UTF8.GetByteCount(block[i]) + 1;
            }

            if (size >= MaxLogBytes)
            {
                break;
            }
        }

        return kept.Count == 0 ? "(no Trailhead lines in Jellyfin's log)" : string.Join('\n', kept);
    }

    private static IEnumerable<string> Tail(string path)
    {
        // Jellyfin has today's log open for writing.
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (stream.Length > MaxReadPerFile)
        {
            stream.Seek(-MaxReadPerFile, SeekOrigin.End);
        }

        using var reader = new StreamReader(stream, Encoding.UTF8);
        if (stream.Position > 0)
        {
            // Part of a line: dropped rather than guessed at.
            reader.ReadLine();
        }

        var lines = new List<string>();
        while (reader.ReadLine() is { } line)
        {
            lines.Add(line);
        }

        return lines;
    }

    private static void Add(ZipArchive zip, string name, string text)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        writer.Write(text);
    }

    private static T Safe<T>(Func<T> read, T fallback)
    {
        try
        {
            return read();
        }
        catch (Exception)
        {
            return fallback;
        }
    }

    // api_key=..., Token="...", X-Emby-Token: ..., "AccessToken":"...", Dynu's API-Key: ..., any case. After
    // "Authorization:" the scheme word is skipped: matching it alone left the token after "Bearer " in place.
    [GeneratedRegex("(?<key>(?i:api[_-]?key|access[_-]?token|x-emby-token|x-mediabrowser-token|token|authorization|password)\"?\\s*[:=]\\s*\"?(?i:(?:bearer|basic|mediabrowser)\\s+)?)[^\",;\\s&]+", RegexOptions.CultureInvariant)]
    private static partial Regex TokenPattern();

    // SecretBox's sealed form ("cg1:" and base64): sealed is still the key, to anyone who has the machine.
    [GeneratedRegex("cg1:[A-Za-z0-9+/=_-]{8,}", RegexOptions.CultureInvariant)]
    private static partial Regex SealedPattern();

    [GeneratedRegex(@"(?<![\d.])(?:\d{1,3}\.){3}\d{1,3}(?![\d.])", RegexOptions.CultureInvariant)]
    private static partial Regex V4Pattern();

    // A loose candidate: any run of hex digits and colons with at least two colons. Requiring two leading "xxxx:"
    // groups missed 2001::5 and 2a02::1. TryParse and IsPublic decide; a time like 10:00:00 or a MAC doesn't parse.
    [GeneratedRegex(@"(?<![0-9A-Fa-f:])[0-9A-Fa-f]*:[0-9A-Fa-f]*:[0-9A-Fa-f:]*(?![0-9A-Fa-f:])", RegexOptions.CultureInvariant)]
    private static partial Regex V6Pattern();

    // C:\Users\<name>\ in any separator form, including JSON's doubled backslash.
    [GeneratedRegex(@"(?i)\b[A-Z]:(?:\\{1,2}|/)Users(?:\\{1,2}|/)[^\\/""\s]+(?<sep>\\{1,2}|/)", RegexOptions.CultureInvariant)]
    private static partial Regex WindowsProfilePattern();

    [GeneratedRegex(@"(?<![\w.])/(?:home|Users)/[^/""\s]+/", RegexOptions.CultureInvariant)]
    private static partial Regex UnixHomePattern();

    [GeneratedRegex(@"(?<lead>(?i:https?)://)(?<host>\[[0-9A-Fa-f:.]+\]|[^/:""\s\\,\]\[?#]+)", RegexOptions.CultureInvariant)]
    private static partial Regex UrlHostPattern();

    [GeneratedRegex(@"(?<lead>(?i:\b(?:external|internal)=))(?!(?i:https?)://)(?<host>\[[0-9A-Fa-f:.]+\]|[^/:""\s\\,\]\[?#]+)", RegexOptions.CultureInvariant)]
    private static partial Regex BareSubnetValuePattern();
}
