using System.Text.Json.Serialization;

namespace GH3_Sync;

// One random ballot per chart. A shared vote contains no profile or device identifier.
public sealed class ChartRatings
{
    public Guid Ballot { get; set; } = Guid.NewGuid();
    public int Mine { get; set; }
    public Dictionary<Guid, int> Shared { get; set; } = new();
    [JsonIgnore] public int Count => Shared.Count + (Mine > 0 ? 1 : 0);
    [JsonIgnore] public double Average => Count == 0 ? 0 : (Mine + Shared.Values.Sum()) / (double)Count;
    public static bool ValidId(string id) => id is { Length: 32 } && id.All(Uri.IsHexDigit);
    public string Export(string id)
    {
        if (!ValidId(id) || Mine is < 1 or > 5) throw new InvalidOperationException("Rate this chart first.");
        return $"GH3R1/{id}/{Ballot:N}/{Mine}";
    }

    public string Import(string id, string text)
    {
        var parts = text.Trim().Split('/');
        if (parts.Length != 4 || parts[0] != "GH3R1" || !ValidId(parts[1]) ||
            !Guid.TryParseExact(parts[2], "N", out var voter) || voter == Guid.Empty ||
            parts[3].Length != 1 || parts[3][0] is < '1' or > '5') return "Invalid rating code.";
        if (!id.Equals(parts[1], StringComparison.OrdinalIgnoreCase)) return "This code belongs to a different chart.";
        if (voter == Ballot) return "This is your own rating.";
        if (Shared.Count >= 100 && !Shared.ContainsKey(voter)) return "This chart already has 100 shared ratings.";
        Shared[voter] = parts[3][0] - '0';
        return "Shared rating saved.";
    }
}
