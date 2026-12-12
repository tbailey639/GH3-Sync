namespace GH3_Sync;

public sealed class TourMonth
{
    public int Runs { get; set; }
    public long Hits { get; set; }
    public long Misses { get; set; }
    public int FullCombos { get; set; }
    public int LongestStreak { get; set; }
    public int BestScore { get; set; }
    public double Accuracy => Hits + Misses == 0 ? 0 : 100d * Hits / (Hits + Misses);
}

public sealed class TourHistory
{
    public Dictionary<int, TourMonth> Months { get; set; } = new();

    public bool RecordOnce(ref bool recorded, DateTime localTime, int hits, int misses, int streak, int score, bool fullCombo)
    {
        if (recorded || hits < 15 || misses < 0) return false;
        recorded = true;
        int key = localTime.Year * 100 + localTime.Month;
        if (!Months.TryGetValue(key, out var month)) Months[key] = month = new();
        month.Runs++;
        month.Hits += hits;
        month.Misses += misses;
        month.LongestStreak = Math.Max(streak, month.LongestStreak);
        month.BestScore = Math.Max(score, month.BestScore);
        if (fullCombo) month.FullCombos++;
        return true;
    }

    public TourMonth[] Year(int year) => Enumerable.Range(1, 12)
        .Select(m => Months.GetValueOrDefault(year * 100 + m) ?? new TourMonth()).ToArray();

    public static TourMonth Summary(IEnumerable<TourMonth> months)
    {
        var total = new TourMonth();
        foreach (var month in months)
        {
            total.Runs += month.Runs;
            total.Hits += month.Hits;
            total.Misses += month.Misses;
            total.FullCombos += month.FullCombos;
            total.LongestStreak = Math.Max(total.LongestStreak, month.LongestStreak);
            total.BestScore = Math.Max(total.BestScore, month.BestScore);
        }
        return total;
    }

    public (int Quarter, long Hits, long Goal) Challenge(DateTime date)
    {
        int q = (date.Month - 1) / 3;
        long hits = Year(date.Year).Skip(3 * q).Take(3).Sum(m => m.Hits);
        return (q + 1, hits, hits < 1000 ? 1000 : hits < 5000 ? 5000 : 10000);
    }
}
