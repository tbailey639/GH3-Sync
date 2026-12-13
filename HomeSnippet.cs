using System.Diagnostics;
using System.IO;

namespace GH3_Sync;

internal static class HomeSnippet
{
    public const int Seconds = 15;

    public static string? Source(string? folder, string? audio)
    {
        if (Directory.Exists(folder))
            foreach (var name in new[] { "song_preview.wav", "preview.ogg", "preview.mp3", "preview.wav", "song_preview.mp3" })
            {
                var path = Path.Combine(folder, name);
                if (File.Exists(path)) return path;
            }
        return File.Exists(audio) ? audio : null;
    }

    public static async Task DecodeAsync(string ffmpeg, string input, string output, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var info = new ProcessStartInfo(ffmpeg) { UseShellExecute = false, CreateNoWindow = true };
        // Trim before reversing so even long source files use only a short audio buffer.
        foreach (string arg in new[] { "-nostdin", "-v", "error", "-i", input, "-vn", "-ac", "2", "-ar", "44100",
            "-af", $"atrim=duration={Seconds},asetpts=PTS-STARTPTS,afade=t=in:d=0.35,areverse,afade=t=in:d=0.8,areverse",
            "-c:a", "pcm_s16le", "-n", output })
            info.ArgumentList.Add(arg);
        using var process = Process.Start(info) ?? throw new IOException("FFmpeg could not start.");
        try { await process.WaitForExitAsync(token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(); }
            catch (InvalidOperationException) { }
            await process.WaitForExitAsync().ConfigureAwait(false);
            throw;
        }
        if (process.ExitCode != 0 || !File.Exists(output) || new FileInfo(output).Length < 128)
            throw new InvalidDataException("Could not decode the local song preview.");
    }
}
