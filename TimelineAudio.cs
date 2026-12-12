using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;

namespace GH3_Sync;

public sealed record TimelineAudio(byte[] Wave, double[] Peaks)
{
    private const int Rate = 44100;
    public const int BarsPerStep = 10;

    public static async Task<TimelineAudio> DecodeAsync(string ffmpeg, string path, double[] grid, double volume, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        double start = grid[0], end = grid[^1];
        if (grid.Length != 17 || !double.IsFinite(start) || !double.IsFinite(end) ||
            end <= 0 || end <= start || end - start > 30)
            throw new InvalidDataException("Choose four beats overlapping audio and lasting up to 30 seconds.");
        int Count(double seconds) => (int)Math.Round(seconds * Rate);
        int samples = Count(end - start);
        int pad = Count(Math.Max(0, -start));
        if (samples <= pad) throw new InvalidDataException("No audio at this position.");
        var info = new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true
        };
        string Time(double value) => value.ToString("0.000000", CultureInfo.InvariantCulture);
        foreach (string arg in new[] { "-nostdin", "-v", "error", "-ss", Time(Math.Max(0,start)), "-i", path,
            "-t", Time(end - Math.Max(0,start)), "-vn", "-ac", "1", "-ar", "44100", "-f", "s16le", "pipe:1" })
            info.ArgumentList.Add(arg);
        using var proc = Process.Start(info) ?? throw new IOException("Could not start FFmpeg.");
        using var stop = token.Register(() =>
        {
            try { if (!proc.HasExited) proc.Kill(); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        });
        var wave = new byte[44 + samples * 2];
        var output = proc.StandardOutput.BaseStream;
        int read = await output.ReadAtLeastAsync(wave.AsMemory(44 + pad * 2), (samples - pad) * 2, false, token);
        await output.CopyToAsync(Stream.Null, token);
        await proc.WaitForExitAsync(token);
        if (proc.ExitCode != 0 || read < 2) throw new InvalidDataException("No audio decoded. Check the file or choose an earlier beat.");
        return Build(wave, grid, volume);
    }

    private static TimelineAudio Build(byte[] wave, double[] grid, double volume)
    {
        using var writer = new BinaryWriter(new MemoryStream(wave));
        writer.Write("RIFF"u8);
        writer.Write(wave.Length - 8);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(Rate);
        writer.Write(Rate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(wave.Length - 44);
        var pcm = MemoryMarshal.Cast<byte, short>(wave.AsSpan(44));
        var peaks = new double[16 * BarsPerStep];
        int pos = 0;
        for (int i = 0; i < peaks.Length; i++)
        {
            int step = i / BarsPerStep;
            double fraction = (i % BarsPerStep + 1d) / BarsPerStep;
            double until = grid[step] - grid[0] + fraction * (grid[step + 1] - grid[step]);
            int limit = Math.Min(pcm.Length, (int)Math.Round(until * Rate));
            for (; pos < limit; pos++)
            {
                peaks[i] = Math.Max(peaks[i], Math.Abs(pcm[pos] / 32768d));
                pcm[pos] = (short)(pcm[pos] * Math.Clamp(volume, 0, 1));
            }
        }
        return new(wave, peaks);
    }
}
