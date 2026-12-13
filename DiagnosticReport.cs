using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace GH3_Sync;

public record DiagnosticFinding(string Feature, string Severity, string Issue, int Count, DateTime LastSeen, string Check);

public static class DiagnosticReport
{
    public const string Header = "[GH3 diagnostics v1]";
    private static readonly (string Name, string Terms)[] Areas =
    [
        ("Queue", "queue"), ("Downloads", "download|transfer"), ("Ready Up", "countdown|lobby|ready-up"),
        ("Session cleanup", "temp session|cleanup"), ("Setlist", "customs pak|customs.pak|setlist"),
        ("Career saves", "saves|backup|restore"), ("Friends", "friend|presence"),
        ("Multiplayer", "p2p|openspy|tunnel|mesh|signaling|relay|worker|lan discovery|sync"),
        ("Chart generation", "chart doctor|ai engine|audio analysis|transcription"),
        ("Stem separation", "demucs|cuda|pytorch|ai install|aitools|basic pitch"),
        ("Audio import", "yt-dlp|youtube"), ("Audio", "ffmpeg|soundcheck|audio|chant"),
        ("Cover art", "metadata|cover art|album art"), ("Community charts", "community charts|chorus"),
        ("Compiler", "honeycomb|compiler|compile"), ("Song Creator", "creator|song creation"),
        ("Import", "import|clone hero|archive"), ("Highway", "highway|preview"),
        ("Controller", "controller|gamepad|xinput|calibration"), ("Updates", "updater|update failed"),
        ("Account", "account|login|sign in|registration"), ("Support", "support|ticket"),
        ("Game setup", "bettergh3|gh3.exe|pre-flight|launch"), ("Library", "customs|delete song|library"),
        ("Settings", "settings|configuration"), ("File checks", "security|quarantine"),
        ("Overlay", "ingameoverlay|overlay"), ("Crash", ""), ("Other", "")
    ];
    private static readonly (string Name, string Terms, string Check)[] Causes =
    [
        ("Local relay throttled", "rate-limited ip relay", "Check for repeated compares, retries or a lobby join loop. This is a desktop limit, not evidence of Cloudflare quota exhaustion."),
        ("Rate limited", "http 429|too many requests|rate limit|rate-limited|status code 429|ratelimit", "Wait for the retry window before contacting the service again."),
        ("Pairing rejected", "issue=pairing|http 401|unauthorized (401)|pairing was rejected", "Check Friends & Trust and compare the libraries again."),
        ("Request declined", "issue=declined|http 403|forbidden|download declined", "Check the host's transfer approval and sharing settings."),
        ("Trust required", "waiting for a trusted friendship|issue=trust", "Check both players accepted the trusted request before queuing."),
        ("Ready not confirmed", "ready update was not confirmed|ready send failed", "Compare the same lobby on both PCs and verify the other player received Ready."),
        ("Direct fallback", "direct ready unavailable", "Direct delivery failed. Check for a subsequent relay confirmation before retrying."),
        ("Song audio missing", "missing audio", "Check the installed song audio and index in My Customs."),
        ("Login or pairing failed", "auth failure", "Confirm the selected friend and pairing on both PCs."),
        ("Download interrupted", "automatic retry deferred|interrupted (", "Review the download row on Home and the preceding transfer failure."),
        ("Setup required", "issue=install", "Check direct installation in Settings before syncing temporary songs."),
        ("Cleanup incomplete", "issue=cleanup", "Close GH3 and retry End Session and Clean Up."),
        ("Window failed to load", "xamlparseexception|resourcereferencekeynotfoundexception", "Check the build and theme resources used at startup."),
        ("Library comparison failed", "comparison stopped|comparison failed", "Check that both players selected the same friend and can reach the lobby."),
        ("File in use", "used by another process|sharing violation|file is locked|locked file", "Close GH3 and any audio preview, then retry the operation."),
        ("Storage full", "disk full|not enough space|disk space|0x80070070", "Check available space on the game and temporary drives."),
        ("Access denied", "access denied|access to the path|unauthorizedaccessexception|permission denied", "Check write access to the selected folder."),
        ("File missing", "filenotfound|directorynotfound|could not find file|not installed|missing file|no such file", "Verify game and tools paths, then run the file check."),
        ("Integrity check failed", "checksum|hash mismatch|sha-256 verification|invaliddataexception", "Verify the source file before importing or transferring it again."),
        ("Timeout", "timeout|timed out|taskcanceledexception", "Check whether the other player or service stayed online."),
        ("Connection failed", "issue=offline|unreachable|connection refused|no reachable|websocketexception|could not connect|socketexception", "Check the connection and the other player's online status."),
        ("GPU unavailable", "cuda unavailable|cuda is not available|cuda test failed|no cuda", "Run Check GPU and verify the installed stem tools."),
        ("Out of memory", "outofmemory|out of memory", "Close other memory-intensive apps and retry with one song."),
        ("Invalid format", "formatexception|jsonexception|invalid format|unsupported format", "Verify the input format and the app version."),
        ("Unexpected null", "nullreferenceexception", "Record the last action and which page was open before the error."),
        ("Invalid operation", "invalidoperationexception", "Check which action was in progress and whether it was started twice."),
        ("Unclassified", "", "Ask for the last action, expected result and steps to reproduce. The log does not establish a cause.")
    ];
    private static readonly Regex Entry = new(@"^\[(?<time>[^\]]{19,25})\] \[(?<level>WARN|ERROR)\] (?<text>.*)$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static bool Match(string text, string terms) => terms.Length != 0 &&
        terms.Split('|').Any(t => text.Contains(t, StringComparison.OrdinalIgnoreCase));
    public static string Feature(string text) => Areas.FirstOrDefault(a => Match(text, a.Terms)).Name ?? "Other";
    public static string Reason(string text) => Causes.FirstOrDefault(c => Match(text, c.Terms)).Name ?? "Unclassified";
    private static string Advice(string issue) => Causes.First(c => c.Name == issue).Check;
    public static string Folder => Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.ApplicationData), "GH3-Sync");

    public static List<DiagnosticFinding> Read(string? path = null, bool includeActivity = false)
    {
        var rows = new List<DiagnosticFinding>();
        foreach (var file in path == null ? new[] { Path.Combine(Folder,"debug.log"), Path.Combine(Folder,"crash.log") } : new[] { path })
        {
            if (path == null && !File.Exists(file)) continue;
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var crash = Path.GetFileName(file).Equals("crash.log", StringComparison.OrdinalIgnoreCase);
            var size = (int)Math.Min(stream.Length, 1024 * 1024);
            if (size == 0) continue;
            if (!crash) stream.Position = stream.Length - size;
            var buffer = new byte[size];
            stream.ReadExactly(buffer);
            var text = Encoding.UTF8.GetString(buffer);
            if (crash)
            {
                var issue = Reason(text);
                rows.Add(new("Crash", "ERROR", issue, 1, File.GetLastWriteTime(file), Advice(issue)));
            }
            else
            {
                rows.AddRange(Parse(text));
                if (includeActivity) rows.AddRange(Activity(text));
            }
        }
        return rows.OrderByDescending(r => r.LastSeen).ToList();
    }

    private static readonly (string Marker, string Feature, string Label)[] Milestones =
    [
        ("[P2P] Comparison started", "Multiplayer", "Compare started"),
        ("[P2P] Checking alternate", "Multiplayer", "Alternate route attempted"),
        ("[P2P] Library comparison completed", "Multiplayer", "Compare completed"),
        ("[LOBBY] Ready delivery confirmed", "Ready Up", "Ready confirmed"),
        ("[LOBBY] Peer ready=True", "Ready Up", "Peer ready"),
        ("[LOBBY] Peer ready=False", "Ready Up", "Peer canceled"),
        ("[QUEUE] Batch started", "Queue", "Batch started"),
        ("[QUEUE] ", "Queue", "Queue update"),
        ("[DOWNLOAD] ", "Downloads", "Transfer update"),
        ("[TEMP SESSION] Started", "Session cleanup", "Session started"),
        ("[TEMP SESSION] Session ended", "Session cleanup", "Session ended"),
        ("[TEMP SESSION] Promoted", "Session cleanup", "Song kept")
    ];

    private static IEnumerable<DiagnosticFinding> Activity(string text)
    {
        var entries = new List<DiagnosticFinding>();
        using var lines = new StringReader(text);
        while (lines.ReadLine() is { } line)
        {
            if (line.Length < 35 || !line.AsSpan(25).StartsWith(" [INFO] [") ||
                !DateTime.TryParseExact(line.AsSpan(1, 23), "yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)) continue;
            var match = Milestones.FirstOrDefault(m => line.AsSpan(33).StartsWith(m.Marker));
            if (match.Label == null) continue;
            var label = match.Label;
            if (match.Feature == "Downloads")
                label = line.Contains("starting via relay") ? "Relay transfer started" :
                    line.Contains("starting via direct") ? "Direct transfer started" :
                    line.Contains("installed.") ? "Installed" : line.Contains("staged.") ? "Staged" :
                    line.Contains("canceled") ? "Canceled" : label;
            if (match.Feature == "Queue")
                label = line.Contains("completed.") ? "Download completed" : line.Contains("canceled and held") ?
                    "Canceled and held" : line.Contains("already queued") ? "Duplicate suppressed" :
                    line.Contains("added.") ? "Added to queue" : label;
            entries.Add(new(match.Feature, "INFO", label, 1, time, "Local activity only. Compare with nearby warnings and errors. Counts are log entries, not unique songs."));
        }
        return entries.GroupBy(r => (r.LastSeen.Date, r.Feature, r.Issue))
            .Select(group => group.MaxBy(r => r.LastSeen)! with { Count = group.Count() });
    }

    public static List<DiagnosticFinding> Parse(string text)
    {
        var rows = new List<DiagnosticFinding>();
        using var reader = new StringReader(text);
        while (reader.ReadLine() is { } line)
        {
            if (!line.StartsWith('[')) continue;
            var m = Entry.Match(line);
            if (!m.Success || !DateTime.TryParseExact(m.Groups["time"].Value, "yyyy-MM-dd HH:mm:ss.fff",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)) continue;
            string detail = m.Groups["text"].Value;
            if (reader.Peek() == 'E' && reader.ReadLine() is { } next && next.StartsWith("Exception:")) detail += " " + next;
            var tag = detail.Split(']', 2)[0].TrimStart('[');
            var feature = Areas.FirstOrDefault(a => a.Name == tag).Name ?? Feature(tag);
            if (feature == "Other") feature = Feature(detail);
            if (detail.Contains("Rate-limited IP relay", StringComparison.OrdinalIgnoreCase) || detail.Contains("Auth failure", StringComparison.OrdinalIgnoreCase)) feature = "Multiplayer";
            var issue = Causes.FirstOrDefault(c => c.Name == detail[(detail.IndexOf(']')+1)..].Trim()).Name ?? Reason(detail);
            rows.Add(new(feature, m.Groups["level"].Value, issue, 1, time, Advice(issue)));
        }
        return rows.GroupBy(r => (r.LastSeen.Date, r.Feature, r.Severity, r.Issue))
            .Select(g => g.MaxBy(r => r.LastSeen)! with { Count = g.Count() }).OrderByDescending(r => r.LastSeen).ToList();
    }

    // Only labels defined here can cross the support boundary. No raw log strings.
    public static string Format(IEnumerable<DiagnosticFinding> rows, int limit = 1500)
    {
        var result = new StringBuilder(Header);
        foreach (var r in rows.OrderByDescending(r => r.LastSeen))
        {
            if (!Areas.Any(a => a.Name == r.Feature) || !Causes.Any(c => c.Name == r.Issue) ||
                r.Severity is not ("WARN" or "ERROR") || r.Count < 1) continue;
            var line = FormattableString.Invariant($"\n{r.LastSeen:yyyy-MM-dd HH:mm:ss} | {r.Severity} | {r.Feature} | {r.Issue} | x{r.Count}");
            if (result.Length + line.Length > limit) break;
            result.Append(line);
        }
        return result.Length == Header.Length ? "" : result.ToString();
    }

    public static IEnumerable<DiagnosticFinding> Decode(string message)
    {
        var start = message.IndexOf(Header, StringComparison.Ordinal);
        if (start < 0) yield break;
        foreach (var line in message[(start + Header.Length)..].Split('\n'))
        {
            var p = line.Trim().Split(" | ");
            if (p.Length != 5 || !DateTime.TryParseExact(p[0], "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
                || p[1] is not ("WARN" or "ERROR") || !Areas.Any(a => a.Name == p[2]) || !Causes.Any(c => c.Name == p[3])
                || !p[4].StartsWith('x') || !int.TryParse(p[4][1..], out var n) || n < 1) continue;
            yield return new(p[2], p[1], p[3], n, time, Advice(p[3]));
        }
    }
}
