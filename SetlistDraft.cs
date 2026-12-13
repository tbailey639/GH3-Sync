namespace GH3_Sync;

// Both players derive the same order from their existing catalog and vote snapshots.
public sealed record SetlistDraft(CustomSongInfo[] Tracks, bool LocalFirst)
{
    public static SetlistDraft Create(IEnumerable<CustomSongInfo> local, IEnumerable<CustomSongInfo>? remote,
        string me, string peer, string? mine, string? theirs, int series)
    {
        var comparer = StringComparer.OrdinalIgnoreCase;
        var shared = remote?.Where(s => s.InstalledInGame != false).Select(s => s.SongId).ToHashSet(comparer);
        var pool = local.Where(s => s.InstalledInGame != false && !string.IsNullOrWhiteSpace(s.SongId)
                && (shared == null || shared.Contains(s.SongId)))
            .DistinctBy(s => s.SongId, comparer).OrderBy(s => s.SongId, comparer).ToList();
        if (pool.Count < 2) throw new InvalidOperationException(shared == null
            ? "Install at least two songs to draft a setlist." : "Both players need at least two shared installed songs.");
        if (series < 1) throw new ArgumentOutOfRangeException(nameof(series));
        bool first = (shared == null || comparer.Compare(me, peer) < 0) == (series % 2 == 1);
        CustomSongInfo? Find(string? id) => pool.FirstOrDefault(s => comparer.Equals(id, s.SongId));
        var a = Find(first ? mine : theirs);
        var b = Find(first ? theirs : mine);
        if (a == b) b = null;
        CustomSongInfo Pick()
        {
            var chosen = pool[(series - 1) % pool.Count];
            pool.Remove(chosen);
            return chosen;
        }
        if (a != null) pool.Remove(a);
        if (b != null) pool.Remove(b);
        a ??= Pick();
        b ??= Pick();
        var decider = pool.Count > 0 ? Pick() : a;
        return new([a, b, decider], first);
    }
}
