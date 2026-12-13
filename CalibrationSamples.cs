namespace GH3_Sync;

internal sealed class CalibrationSamples
{
    private readonly SortedDictionary<int, double> _beats = new();
    public int Count => _beats.Count;
    public void Clear() => _beats.Clear();
    public bool Add(int beat, double offset) =>
        Math.Abs(offset) <= 220 && _beats.TryAdd(beat, offset);

    public int? Recommendation
    {
        get
        {
            if (Count < 4) return null;
            var sorted = _beats.Values.Order().ToArray();
            double median = (sorted[(Count - 1) / 2] + sorted[Count / 2]) / 2;
            return (int)Math.Clamp(Math.Round(median), -200, 200);
        }
    }
}
