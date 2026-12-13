using System.Diagnostics;
using System.IO;

namespace GH3_Sync;

public readonly record struct DownloadProgress(long Bytes, long? Total, double BytesPerSecond)
{
    public string Display()
    {
        var received = $"{Bytes / 1048576d:N1} MiB";
        if (Total is > 0) received += $" of {Total.Value / 1048576d:N1} MiB ({Bytes * 100 / Total.Value}%)";
        return $"{received} • {BytesPerSecond / 1024:N0} KiB/s";
    }
}

public static class DownloadReader
{
    public const int MaxKiB = 102400;

    // Keep the existing package format. Only hand a complete body to the installer.
    public static async Task<byte[]> ReadAsync(Stream source, long? length, int limitKiB,
        IProgress<DownloadProgress>? progress, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        if (length is <= 0 || length > Array.MaxLength) throw new InvalidDataException("Invalid download size.");
        if (limitKiB is < 0 or > MaxKiB) throw new ArgumentOutOfRangeException(nameof(limitKiB));
        int rate = limitKiB * 1024;
        int block = rate == 0 ? 65536 : Math.Clamp(rate / 8, 128, 65536);
        var buffer = new byte[block];
        using var output = new MemoryStream(length is > 0 and <= 67108864 ? (int)length.Value : 0);
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        var timer = Stopwatch.StartNew();
        long lastReport = 0;
        while (true)
        {
            idle.CancelAfter(TimeSpan.FromSeconds(60));
            int read;
            try { read = await source.ReadAsync(buffer.AsMemory(), idle.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
            {
                throw new TimeoutException("No download data arrived for 60 seconds.");
            }
            idle.CancelAfter(Timeout.InfiniteTimeSpan);
            cancel.ThrowIfCancellationRequested();
            if (read == 0) break;
            if (output.Length + read > length || output.Length + read > Array.MaxLength)
                throw new InvalidDataException("More data received than expected.");
            output.Write(buffer, 0, read);
            if (rate > 0)
            {
                var delay = TimeSpan.FromSeconds((double)output.Length / rate) - timer.Elapsed;
                if (delay > TimeSpan.Zero) await Task.Delay(delay, cancel).ConfigureAwait(false);
            }
            if (timer.ElapsedMilliseconds - lastReport >= 250)
            {
                lastReport = timer.ElapsedMilliseconds;
                Report();
            }
        }
        if (output.Length == 0 || (length.HasValue && length != output.Length))
            throw new EndOfStreamException("Incomplete download. No files installed.");
        Report();
        cancel.ThrowIfCancellationRequested();
        return output.Capacity == output.Length ? output.GetBuffer() : output.ToArray();

        void Report() => progress?.Report(new(output.Length, length,
            output.Length / Math.Max(.001, timer.Elapsed.TotalSeconds)));
    }
}
