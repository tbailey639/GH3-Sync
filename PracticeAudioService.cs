using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace GH3_Sync;

public class SongLoudnessReport
{
    public CustomSongInfo Song { get; set; } = new();
    public string AudioPath { get; set; } = "";
    public Loudness? Reading { get; set; }
    public double Target { get; set; }
    public bool NeedsNormalization => Reading?.Outside(Target) == true;
    public string StatusLabel => Reading is { } value
        ? $"{value.Integrated:F1} LUFS • {value.TruePeak:F1} dBTP" : "Unknown";
}

/// <summary>
/// Handles integrated loudness measurements for project masters
/// and Real-Guitar Practice Stem Exports (Guitarless Backing, Solo Guitar, 75% Slowdown Practice MP3).
/// </summary>
public class PracticeAudioService
{
    private readonly HoneycombCompilerService _compiler;
    private readonly DemucsService _demucs;
    private readonly SyncLogger _logger;

    public PracticeAudioService(HoneycombCompilerService compiler, DemucsService demucs, SyncLogger logger)
    {
        _compiler = compiler;
        _demucs = demucs;
        _logger = logger;
    }

    public async Task<List<SongLoudnessReport>> ScanLibraryLoudnessAsync(
        List<CustomSongInfo> songs,
        Action<int, string>? onProgress = null, CancellationToken token = default)
    {
        var reports = new List<SongLoudnessReport>();
        var ff = HoneycombCompilerService.EnsureFfmpeg(HoneycombCompilerService.FindHoneycombDirectory());
        if (!File.Exists(ff)) throw new FileNotFoundException("Install FFmpeg to use Soundcheck.");
        var target = Loudness.Target(AppConfig.Current.AudioTargetLufs);
        foreach (var song in songs)
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(song.ProjectDirectory)) continue;
            var audio = new[] { "song_processed.mp3", "song_processed.ogg", "song_processed.wav", "song.mp3", "song.ogg", "song.wav", "song.flac" }
                .Select(name => Path.Combine(song.ProjectDirectory, name)).FirstOrDefault(File.Exists);
            if (audio == null) continue;
            onProgress?.Invoke(reports.Count, song.Title);
            var report = new SongLoudnessReport { Song = song, AudioPath = audio, Target = target };
            try { report.Reading = await Loudness.ProcessAsync(ff, audio, target, token); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            { _logger.LogWarn($"[SOUNDCHECK] {song.Title}: {ex.Message}"); }
            reports.Add(report);
        }
        return reports;
    }

    public async Task<(int Normalized, int Failed, string Summary)> NormalizeSongsBatchAsync(
        List<SongLoudnessReport> targets, Action<int, string>? onProgress = null, CancellationToken token = default)
    {
        var ff = HoneycombCompilerService.EnsureFfmpeg(HoneycombCompilerService.FindHoneycombDirectory());
        int ok = 0;
        foreach (var item in targets)
        {
            token.ThrowIfCancellationRequested();
            var dir = item.Song.ProjectDirectory;
            var output = Path.Combine(dir, "song_processed.mp3");
            var temporary = Path.Combine(dir, $"{Guid.NewGuid():N}.mp3");
            var backup = output + "." + Guid.NewGuid().ToString("N") + ".bak";
            bool replaced = false;
            try
            {
                if (!item.NeedsNormalization || item.Target != Loudness.Target(AppConfig.Current.AudioTargetLufs))
                    throw new InvalidOperationException("Rescan after changing the loudness target.");
                var project = Directory.GetFiles(dir, "*.ghproj").Single();
                onProgress?.Invoke(ok, item.Song.Title);
                await Loudness.ProcessAsync(ff, item.AudioPath, item.Target, token, temporary);
                var after = await Loudness.ProcessAsync(ff, temporary, item.Target, token);
                if (after.Outside(item.Target)) throw new InvalidDataException("Processed master outside target.");
                if (File.Exists(output)) File.Replace(temporary, output, backup);
                else File.Move(temporary, output);
                replaced = true;
                var compiled = await _compiler.CompileSongProjectAsync(project);
                if (!compiled.Success) throw new InvalidOperationException("Compilation failed.");
                ok++;
                _logger.LogInfo($"[SOUNDCHECK] {item.Song.Title}: {item.StatusLabel} → {after.Integrated:F1} LUFS, {after.TruePeak:F1} dBTP");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (replaced)
                {
                    if (File.Exists(backup)) File.Move(backup, output, true);
                    else File.Delete(output);
                }
                _logger.LogWarn($"[SOUNDCHECK] {item.Song.Title}: {ex.Message}");
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
        return (ok, targets.Count - ok, $"Verified project masters and recompiled {ok} of {targets.Count}. See Logs for details. In-game mixes may differ.");
    }

    /// <summary>
    /// Exports Real-Guitar Practice Tracks from any custom song:
    /// - "slow75": Pitch-preserved 75% tempo practice MP3
    /// - "guitarless": Backing track with guitar removed (via Demucs if not already isolated)
    /// - "solo": Isolated guitar track for learning riffs by ear
    /// </summary>
    public async Task<(bool Ok, string OutputPath, string Message)> ExportPracticeTrackAsync(
        CustomSongInfo song,
        string mode,
        string outputFolder,
        Action<int, string>? onProgress = null)
    {
        var audioPath = Gh3Service.FindSongAudioPath(song, preferGuitarStem: false);
        if (string.IsNullOrWhiteSpace(audioPath) || !File.Exists(audioPath))
            return (false, "", "No source audio file found in this song's project folder.");

        var ff = HoneycombCompilerService.EnsureFfmpeg(HoneycombCompilerService.FindHoneycombDirectory());
        if (string.IsNullOrEmpty(ff) || !File.Exists(ff))
            return (false, "", "FFmpeg was not found.");

        Directory.CreateDirectory(outputFolder);
        var safeBase = string.Concat($"{song.Artist} - {song.Title}".Where(c => !Path.GetInvalidFileNameChars().Contains(c))).Trim();
        if (string.IsNullOrWhiteSpace(safeBase)) safeBase = song.SongId;

        try
        {
            if (mode.Equals("slow75", StringComparison.OrdinalIgnoreCase))
            {
                onProgress?.Invoke(30, "Rendering pitch-preserved 75% Practice MP3 via FFmpeg...");
                var outMp3 = Path.Combine(outputFolder, $"{safeBase} (75% Practice Slowdown).mp3");
                bool ok = await Task.Run(() => RunFfmpeg(ff, $"-y -i \"{audioPath}\" -af \"atempo=0.75\" -c:a libmp3lame -b:a 192k \"{outMp3}\""));
                return ok
                    ? (true, outMp3, $"Exported 75% pitch-preserved practice MP3:\n{outMp3}")
                    : (false, "", "FFmpeg slowdown export failed.");
            }

            // Guitarless Backing or Solo Guitar isolation
            var existingGuitar = Gh3Service.FindSongAudioPath(song, preferGuitarStem: true);
            string? guitarWav = (existingGuitar != audioPath && File.Exists(existingGuitar)) ? existingGuitar : null;
            string? backingWav = null;
            string? tempStemsDir = null;

            if (guitarWav == null || mode.Equals("guitarless", StringComparison.OrdinalIgnoreCase))
            {
                if (!_demucs.GetStatus().IsInstalled)
                    return (false, "", "Demucs 6-Stem tools are required to isolate guitar/backing stems. Install them in Tools & Stems first.");

                tempStemsDir = Path.Combine(Path.GetTempPath(), $"gh3_practice_{Guid.NewGuid():N}");
                onProgress?.Invoke(15, "Separating Guitar & Backing stems via Demucs 6-Stem...");
                var sep = await _demucs.SeparateStemsAsync(audioPath, tempStemsDir, (p, s) => onProgress?.Invoke(15 + (int)(p * 0.7), s));
                if (!sep.Success) return (false, "", $"Stem separation failed: {sep.Message}");
                guitarWav = sep.GuitarTrackPath;
                backingWav = sep.BackingTrackPath;
            }

            try
            {
                string src = mode.Equals("solo", StringComparison.OrdinalIgnoreCase) ? (guitarWav ?? "") : (backingWav ?? "");
                if (string.IsNullOrEmpty(src) || !File.Exists(src))
                    return (false, "", "Could not locate isolated stem audio.");

                string suffix = mode.Equals("solo", StringComparison.OrdinalIgnoreCase) ? "(Solo Guitar Isolated)" : "(Guitarless Backing Track)";
                var outMp3 = Path.Combine(outputFolder, $"{safeBase} {suffix}.mp3");
                onProgress?.Invoke(90, "Encoding high-quality MP3...");
                bool ok = await Task.Run(() => RunFfmpeg(ff, $"-y -i \"{src}\" -c:a libmp3lame -b:a 256k \"{outMp3}\""));
                return ok
                    ? (true, outMp3, $"Exported {suffix}:\n{outMp3}")
                    : (false, "", "MP3 encoding failed.");
            }
            finally
            {
                if (!string.IsNullOrEmpty(tempStemsDir))
                    try { Directory.Delete(tempStemsDir, true); } catch { }
            }
        }
        catch (Exception ex)
        {
            return (false, "", $"Practice export failed: {ex.Message}");
        }
    }



    private static bool RunFfmpeg(string ffmpeg, string args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ffmpeg,
            Arguments = args,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using var p = Process.Start(psi);
        p?.WaitForExit(120_000);
        return p != null && p.ExitCode == 0;
    }
}
