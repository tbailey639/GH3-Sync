namespace GH3_Sync;

// Use elapsed play time so redraw rate cannot change the scoring window.
public sealed class PracticePower
{
    private long? _last;
    public void Resume(long now) => _last = now;
    public void Pause() => _last = null;

    public double Advance(double charge, long now)
    {
        if (_last is not long last) return charge;
        _last = now;
        return Math.Max(0, charge - Math.Max(0L, now - last) / 120d);
    }
}
