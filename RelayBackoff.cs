namespace GH3_Sync;

// Coordinate individual relay HTTP exchanges. Never hold the gate across a
// whole song, so another request can run between slices.
internal sealed class RelayBackoff
{
    private readonly SemaphoreSlim _turn = new(1, 1);
    private long _until;

    public bool Paused(long now) => now < Interlocked.Read(ref _until);

    public async Task<T> SendAsync<T>(Func<Task<T>> send, Func<T, int?> retryAfter,
        Func<T> paused, Func<long> clock, CancellationToken cancellation)
    {
        await _turn.WaitAsync(cancellation);
        try
        {
            if (Paused(clock())) return paused();
            var result = await send();
            if (retryAfter(result) is int seconds)
                Interlocked.Exchange(ref _until, clock() + Math.Max(61, seconds) * 1000L);
            return result;
        }
        finally { _turn.Release(); }
    }
}
