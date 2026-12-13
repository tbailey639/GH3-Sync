using System.IO;
using System.Text.RegularExpressions;

namespace GH3_Sync;

public static class LibraryVerification
{
    public static bool HasGameAudio(string music, string id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return false;
        return new FileInfo(Path.Combine(music, id + ".fsb.xen")) is { Exists: true, Length: > 0 }
            && new FileInfo(Path.Combine(music, id + ".dat.xen")) is { Exists: true, Length: > 0 };
    }

    // Both arrays determine the advertised order. Never infer slots from directory enumeration.
    public static string[]? ReadOrder(string qb, IReadOnlyDictionary<string,string> keys)
    {
        string[]? Read(string pattern)
        {
            var match = Regex.Match(qb, pattern + @"\s*=\s*\[([^\]]*)\]", RegexOptions.IgnoreCase);
            if (!match.Success) return null;
            var ids = new List<string>();
            foreach (var key in Regex.Split(match.Groups[1].Value, @"[\s,]+").Where(k => k.Length > 0))
            {
                if (!keys.TryGetValue(key.Trim('\''), out var id)) return null;
                ids.Add(id);
            }
            return ids.Count > 0 && ids.Distinct(StringComparer.OrdinalIgnoreCase).Count() == ids.Count
                ? ids.ToArray() : null;
        }

        var tier = Read(@"\btier1\s*=\s*\{[\s\S]*?\bsongs");
        var downloads = Read(@"\bdownload_songlist");
        return tier != null && downloads != null && tier.SequenceEqual(downloads, StringComparer.OrdinalIgnoreCase)
            ? tier : null;
    }

    public static string Report(LibraryManifest local, LibraryManifest peer)
    {
        var comparer = StringComparer.OrdinalIgnoreCase;
        var ours = local.Songs.Where(s => s.InstalledInGame == true).ToDictionary(s => s.SongId, comparer);
        var theirs = peer.Songs.Where(s => s.InstalledInGame != false).ToList();
        var details = new List<string>();
        int same = 0, changed = 0, unknown = 0;
        foreach (var song in theirs)
        {
            if (!ours.TryGetValue(song.SongId, out var mine))
            {
                details.Add($"{song.Title} — absent locally");
                continue;
            }
            var chart = Compare(mine.PakHash, song.PakHash);
            var audio = Compare(mine.FsbHash, song.FsbHash);
            if (chart == "match" && audio == "match") { same++; continue; }
            if (chart == "different" || audio == "different") changed++;
            else unknown++;
            details.Add($"{song.Title} — chart {chart}, audio {audio}");
        }

        var theirsIds = theirs.Select(s => s.SongId).ToHashSet(comparer);
        var localOnly = ours.Keys.Count(id => !theirsIds.Contains(id));
        var peerOnly = theirs.Count(s => !ours.ContainsKey(s.SongId));
        var slots = local.SlotOrder is not { Length: > 0 } a || peer.SlotOrder is not { Length: > 0 } b
            ? "unavailable"
            : !a.SequenceEqual(b, comparer) ? "different"
            : !theirsIds.SetEquals(a) || !theirsIds.SetEquals(ours.Keys) ? "incomplete coverage" : "match";
        return $"Full library • Local only {localOnly} • Peer only {peerOnly}\n" +
            $"Chart and audio pairs • {same} matched • {changed} different • {unknown} unknown\n" +
            $"Setlist slots — {slots}\n" +
            (theirs.Any(s => s.InstalledInGame == null) ? "Older peer • installation status unavailable\n" : "") +
            string.Join("\n", details.Take(15)) + (details.Count > 15 ? $"\n… and {details.Count - 15} more" : "");
    }

    private static string Compare(string? a, string? b) =>
        a?.Length != 64 || b?.Length != 64 || !a.All(Uri.IsHexDigit) || !b.All(Uri.IsHexDigit)
            ? "unknown" : a.Equals(b, StringComparison.OrdinalIgnoreCase) ? "match" : "different";
}
