namespace GH3_Sync;

internal sealed record LibraryQuery(string Category, string Search, int Sort, IReadOnlySet<string>? Tagged)
{
    public IEnumerable<CustomSongInfo> Apply(IEnumerable<CustomSongInfo> songs)
    {
        var query = Search.Trim();
        bool Contains(string? text) => text?.Contains(query, StringComparison.OrdinalIgnoreCase) == true;
        var matches = songs.Where(song =>
        {
            bool created = song.CreatedWithOnogamiCreator || song.IsCreatedLocally;
            bool include = Category switch
            {
                "created" => created,
                "synced" => !created,
                "favorites" => song.IsFavorite,
                "lobby" => song.IsInLobbySetlist,
                _ => true
            };
            return include && (Tagged == null || Tagged.Contains(song.SongId)) &&
                (query.Length == 0 || Contains(song.Title) || Contains(song.Artist) || Contains(song.SongId));
        });
        return Sort switch
        {
            1 => matches.OrderBy(s => s.Artist, StringComparer.OrdinalIgnoreCase),
            2 => matches.OrderByDescending(s => s.LastModified),
            3 => matches.OrderByDescending(s => s.TotalSizeBytes),
            _ => matches.OrderBy(s => s.Title, StringComparer.OrdinalIgnoreCase)
        };
    }
}
