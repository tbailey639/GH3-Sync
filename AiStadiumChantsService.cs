using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace GH3_Sync;

public record StadiumChantsResult(bool Success, string Message, double DurationSeconds);

public class AiStadiumChantsService
{
    public static readonly string PortablePythonExe = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "GH3-Sync", "tools", "ai", "python", "python.exe");

    public async Task<StadiumChantsResult> GenerateStadiumChantsAsync(
        string songAudioPath,
        string chartPath,
        double bpm,
        Action<int, string>? onProgress = null,
        string? stemsDirectory = null)
    {
        string folder = Path.GetDirectoryName(songAudioPath)!;
        string temp = Path.Combine(folder, $"_crowd_{Guid.NewGuid():N}.wav");
        try
        {
            var root = stemsDirectory ?? Path.Combine(folder, "stems");
            var vocals = Directory.Exists(root) ? Directory.EnumerateFiles(root, "vocals.wav", SearchOption.AllDirectories)
                .OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault() : null;
            if (vocals == null || !File.Exists(PortablePythonExe))
                return new(false, "Crowd skipped. Separate stems to use an isolated vocal.", 0);
            var ffmpeg = HoneycombCompilerService.EnsureFfmpeg(HoneycombCompilerService.FindHoneycombDirectory());
            if (!File.Exists(ffmpeg)) return new(false, "Crowd skipped. FFmpeg is missing.", 0);
            onProgress?.Invoke(77, "Building a stereo crowd from the isolated vocal…");
            using var code = new StreamReader(typeof(AiStadiumChantsService).Assembly.GetManifestResourceStream("GH3Sync.Crowd.py")!);
            var info = new ProcessStartInfo(PortablePythonExe)
            {
                UseShellExecute = false, RedirectStandardError = true, CreateNoWindow = true
            };
            foreach (var arg in new[] { "-B", "-I", "-c", code.ReadToEnd(), vocals, temp, ffmpeg })
                info.ArgumentList.Add(arg);
            using var process = Process.Start(info) ?? throw new IOException("Python could not start.");
            var error = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            var reason = (await error).Trim().Split('\n').Last();
            if (process.ExitCode != 0 || !File.Exists(temp) || new FileInfo(temp).Length < 100000)
                return new(false, $"Crowd skipped. {reason}", 0);
            File.Move(temp, Path.Combine(folder, "song_crowd.wav"), true);
            SetSongIniCrowdFlag(folder, true);
            return new(true, "Vocal crowd ready", ProbeDurationSec(ffmpeg, songAudioPath));
        }
        catch (Exception ex) { return new(false, $"Crowd skipped. {ex.Message}", 0); }
        finally { try { File.Delete(temp); } catch (IOException) { } }
    }

    public static void SetSongIniCrowdFlag(string projectDir, bool enabled)
    {
        try
        {
            var iniPath = Path.Combine(projectDir, "song.ini");
            if (!File.Exists(iniPath)) return;
            var lines = File.ReadAllLines(iniPath).ToList();
            int idx = lines.FindIndex(l => l.TrimStart().StartsWith("enable_stadium_chants", StringComparison.OrdinalIgnoreCase));
            if (enabled)
            {
                if (idx >= 0) lines[idx] = "enable_stadium_chants = true";
                else lines.Add("enable_stadium_chants = true");
            }
            else if (idx >= 0)
            {
                lines[idx] = "enable_stadium_chants = false";
            }
            File.WriteAllLines(iniPath, lines);
        }
        catch { }
    }

    private static double ProbeDurationSec(string ffmpegExe, string audioPath)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = ffmpegExe,
                UseShellExecute = false,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add(audioPath);
            using var p = Process.Start(psi);
            if (p == null) return 0;
            string stderr = p.StandardError.ReadToEnd();
            p.WaitForExit(5000);
            var m = Regex.Match(stderr, @"Duration:\s*(\d+):(\d+):([0-9.]+)");
            if (m.Success)
                return int.Parse(m.Groups[1].Value) * 3600 + int.Parse(m.Groups[2].Value) * 60 + double.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
        }
        catch { }
        return 0;
    }
}
