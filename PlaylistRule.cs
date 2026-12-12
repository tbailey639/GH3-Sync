namespace GH3_Sync;

public sealed record PlaylistRule(string Name, string Artist, string Album, string Title, int? From, int? Through,
    bool Favorites, bool Installed, string Tag)
{
    public bool Matches(CustomSongInfo song, Func<string, List<string>> tags)
    {
        static bool Contains(string? field, string term) =>
            string.IsNullOrEmpty(term) || field?.Contains(term, StringComparison.OrdinalIgnoreCase) == true;
        if (Favorites && !song.IsFavorite || Installed && song.InstalledInGame != true) return false;
        if ((From.HasValue || Through.HasValue) &&
            (!int.TryParse(song.Year, out var year) || year < From || year > Through)) return false;
        return Contains(song.Artist, Artist) && Contains(song.Album, Album) && Contains(song.Title, Title) &&
            (string.IsNullOrEmpty(Tag) || tags(song.SongId).Contains(Tag, StringComparer.OrdinalIgnoreCase));
    }
}
