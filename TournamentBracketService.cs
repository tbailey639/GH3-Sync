using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace GH3_Sync;

public record TournamentPlayer(string Name, string FriendCode, int Seed);

public record TournamentMatch(
    int MatchId,
    int Round,
    TournamentPlayer Player1,
    TournamentPlayer Player2,
    string? PickedSongTitle,
    string? BannedSong1,
    string? BannedSong2,
    long Player1Score,
    long Player2Score,
    TournamentPlayer? Winner
);

public class TournamentBracketService
{
    public record Tournament(
        string TournamentId,
        string Title,
        int PlayerCount,
        List<TournamentPlayer> Players,
        List<TournamentMatch> Matches,
        DateTime CreatedAt
    );

    public Tournament GenerateTournament(string title, List<string> playerNames, List<CustomSongInfo> songPool)
    {
        var names = playerNames.Select(n => n.Trim()).ToList();
        if (names.Count is < 2 or > 16 || names.Any(string.IsNullOrWhiteSpace) ||
            names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Count)
            throw new ArgumentException("Enter 2–16 distinct player names.");
        var players = names.Select((name, i) => new TournamentPlayer(name, "", i + 1)).ToList();
        var tournament = new Tournament(Guid.NewGuid().ToString("N")[..8], title, names.Count, players, [], DateTime.UtcNow);
        AddRound(tournament, players, 1, songPool);
        return tournament;
    }

    private static void AddRound(Tournament t, List<TournamentPlayer> players, int round, List<CustomSongInfo> songs)
    {
        int slots = 2;
        while (slots < players.Count) slots *= 2;
        int byes = slots - players.Count;
        for (int i = byes; i < slots / 2; i++)
        {
            var picks = songs.Select(s => s.Title).Where(title => !string.IsNullOrWhiteSpace(title))
                .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(_ => Random.Shared.Next()).Take(3).ToArray();
            t.Matches.Add(new(t.Matches.Count + 1, round, players[i], players[slots - 1 - i],
                picks.ElementAtOrDefault(0), picks.ElementAtOrDefault(1), picks.ElementAtOrDefault(2), 0, 0, null));
        }
    }

    public bool ScoreNext(Tournament t, long first, long second, string track, List<CustomSongInfo> songs)
    {
        var index = t.Matches.FindIndex(m => m.Winner == null);
        if (index < 0 || first < 0 || second < 0 || first == second || string.IsNullOrWhiteSpace(track)) return false;
        var match = t.Matches[index];
        t.Matches[index] = match with
        {
            Player1Score = first, Player2Score = second, Winner = first > second ? match.Player1 : match.Player2,
            PickedSongTitle = track.Trim(),
            BannedSong1 = Same(match.BannedSong1) ? null : match.BannedSong1,
            BannedSong2 = Same(match.BannedSong2) ? null : match.BannedSong2
        };
        if (t.Matches.All(m => m.Winner != null))
        {
            var eliminated = t.Matches.Select(m => m.Winner == m.Player1 ? m.Player2.Seed : m.Player1.Seed).ToHashSet();
            var remaining = t.Players.Where(p => !eliminated.Contains(p.Seed)).OrderBy(p => p.Seed).ToList();
            if (remaining.Count > 1) AddRound(t, remaining, match.Round + 1, songs);
        }
        return true;

        bool Same(string? title) => string.Equals(title, track.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    public bool UndoLastResult(Tournament t)
    {
        int index = t.Matches.FindLastIndex(m => m.Winner != null);
        if (index < 0) return false;
        var last = t.Matches[index];
        t.Matches.RemoveAll(m => m.Round > last.Round);
        t.Matches[index] = last with { Player1Score = 0, Player2Score = 0, Winner = null };
        return true;
    }

    public string ExportTournamentMarkdown(Tournament t)
    {
        static string Cell(string? value) => (value ?? "TBD").Replace("|", "\\|").ReplaceLineEndings(" ");
        var sb = new StringBuilder();
        sb.AppendLine($"# 🏆 {Cell(t.Title)} — {t.PlayerCount} players");
        sb.AppendLine("| Match | Round | Player 1 | Player 2 | Track | Suggested vetoes | Score | Winner |");
        sb.AppendLine("|---|---|---|---|---|---|---|---|");
        foreach (var m in t.Matches)
        {
            string score = m.Winner == null ? "—" : $"{m.Player1Score} – {m.Player2Score}";
            var vetoes = string.Join(" / ", new[] { m.BannedSong1, m.BannedSong2 }.Where(v => v != null));
            sb.AppendLine($"| #{m.MatchId} | R{m.Round} | {Cell(m.Player1.Name)} | {Cell(m.Player2.Name)} | {Cell(m.PickedSongTitle)} | {Cell(vetoes)} | {score} | {Cell(m.Winner?.Name)} |");
        }
        if (t.Matches.LastOrDefault()?.Winner is { } champion) sb.AppendLine($"\n🏆 Champion • {Cell(champion.Name)}");
        sb.AppendLine("\nHigher seeds receive first-round byes when needed. Each player can veto one song. Highest score advances. Replay ties.");
        return sb.ToString();
    }
}
