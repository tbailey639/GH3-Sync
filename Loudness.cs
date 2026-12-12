using System.Diagnostics;
using System.IO;
using System.Globalization;
using System.Text.Json;

namespace GH3_Sync;

public readonly record struct Loudness(double Integrated, double TruePeak)
{
    public static double Target(double value) => double.IsFinite(value) && value is >= -20 and <= -10 ? value : -14;
    public static string Format(double value) => Target(value).ToString("0.##", CultureInfo.InvariantCulture);
    public bool Outside(double target) => Math.Abs(Integrated - target) > 2.5 || TruePeak > -0.2;

    public static Loudness Parse(string log)
    {
        int end = log.LastIndexOf('}');
        int start = end < 0 ? -1 : log.LastIndexOf('{', end);
        if (start < 0) throw new InvalidDataException("No loudness measurements.");
        using var json = JsonDocument.Parse(log[start..(end + 1)]);
        double Field(string key)
        {
            if (!json.RootElement.TryGetProperty(key, out var item) ||
                !double.TryParse(item.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var result) ||
                !double.IsFinite(result)) throw new InvalidDataException("Unmeasurable or silent audio.");
            return result;
        }
        return new(Field("input_i"), Field("input_tp"));
    }

    public static async Task<Loudness> ProcessAsync(string ffmpeg, string input, double target,
        CancellationToken token, string? output = null)
    {
        var psi = new ProcessStartInfo(ffmpeg) { UseShellExecute = false, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var arg in new[] { "-hide_banner", "-nostdin", "-nostats", "-xerror", "-n", "-i", input, "-vn",
            "-af", $"loudnorm=I={Format(target)}:TP=-1.5:LRA=11:print_format=json" })
            psi.ArgumentList.Add(arg);
        foreach (var arg in output == null ? new[] { "-f", "null", "-" } : new[] { "-ar", "48000", "-ac", "2", "-b:a", "256k", output })
            psi.ArgumentList.Add(arg);
        using var process = Process.Start(psi) ?? throw new IOException("FFmpeg could not start.");
        var log = process.StandardError.ReadToEndAsync();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(15));
        try { await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill();
            await process.WaitForExitAsync().ConfigureAwait(false);
            if (token.IsCancellationRequested) throw;
            throw new TimeoutException("FFmpeg timed out.");
        }
        var text = await log.ConfigureAwait(false);
        if (process.ExitCode != 0) throw new InvalidDataException("FFmpeg could not process this track.");
        return Parse(text);
    }
}
