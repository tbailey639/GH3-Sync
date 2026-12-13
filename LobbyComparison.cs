namespace GH3_Sync;

// One user gesture can announce a join once. Incoming joins and fallback attempts never echo it.
internal sealed class LobbyCompareAttempt(bool incoming)
{
    public bool Announce => !incoming && !_retried;
    private bool _retried;

    public bool TryAlternate()
    {
        if (_retried) return false;
        _retried = true;
        return true;
    }
}

// Compare catalog IDs only. The local UI scan does not compute file hashes or slot order.
public sealed class LobbyComparison
{
    public HashSet<string> LocalIds { get; }
    public List<CustomSongInfo> Selection { get; }
    public List<CustomSongInfo> Missing { get; }
    public int LocalOnly { get; }
    public int PeerOnly { get; }
    public bool SameIds => LocalOnly == 0 && PeerOnly == 0 && LocalIds.Count > 0;

    public LobbyComparison(IEnumerable<CustomSongInfo> local, LibraryManifest remote, bool fullLibrary)
    {
        var comparer = StringComparer.OrdinalIgnoreCase;
        LocalIds = local.Where(s => s.InstalledInGame != false).Select(s => s.SongId).Where(id => !string.IsNullOrWhiteSpace(id)).ToHashSet(comparer);
        var songs = remote.Songs.Where(s => s.InstalledInGame != false && !string.IsNullOrWhiteSpace(s.SongId))
            .DistinctBy(s => s.SongId, comparer).ToList();
        var ids = songs.Select(s => s.SongId).ToHashSet(comparer);
        LocalOnly = LocalIds.Count(id => !ids.Contains(id));
        PeerOnly = ids.Count(id => !LocalIds.Contains(id));

        Selection = songs;
        if (!fullLibrary)
        {
            int cap = Math.Clamp(remote.MaxLobbyAutoSyncSongs > 0 ? remote.MaxLobbyAutoSyncSongs : 10, 1, 25);
            var tags = new HashSet<string>(remote.LobbySetlistIds ?? [], comparer);
            var tagged = songs.Where(s => s.IsInLobbySetlist || tags.Contains(s.SongId)).Take(cap).ToList();
            Selection = tagged.Count > 0 ? tagged : songs.Take(cap).ToList();
        }
        Missing = Selection.Where(s => !LocalIds.Contains(s.SongId)).ToList();
    }
}

internal sealed class LobbyJoinGate
{
    private readonly Dictionary<string, long> _accepted = new(StringComparer.OrdinalIgnoreCase);
    public bool Accept(string code, long now)
    {
        if (_accepted.TryGetValue(code, out var last) && now - last < 5000) return false;
        _accepted[code] = now;
        return true;
    }
}
