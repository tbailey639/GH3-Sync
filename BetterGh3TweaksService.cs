using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace GH3_Sync;

public class BetterGh3PluginInfo
{
    public string FileName { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Description { get; set; } = "";
    public bool IsEnabled { get; set; }
    public bool IsCoreProtected { get; set; }
    public bool VerifiedLoadedInLastLaunch { get; set; }
    public string LoadedAddress { get; set; } = "";
    public string FullPath { get; set; } = "";
}

/// <summary>
/// Safely inspects and toggles BetterGH3 PLUGINS (*.dll) between PLUGINS\ and PLUGINS\Disabled\,
/// while protecting critical core.dll from accidental removal.
/// </summary>
public class BetterGh3TweaksService
{
    private readonly Gh3Service _gh3;
    private readonly SyncLogger _logger;

    private static readonly Dictionary<string, (string Title, string Desc, bool Core)> KnownPlugins =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["core.dll"] = ("BetterGH3 Core Engine", "Required BetterGH3 core loader & custom song support (protected).", true),
            ["BorderlessWindow.dll"] = ("Borderless Fullscreen Window", "Runs GH3 in borderless fullscreen for instant Alt-Tab and smooth HUD overlay rendering.", false),
            ["FastGH3.dll"] = ("FastGH3", "FastGH3 runtime tweaks. Use Skip startup movies above to control the intros.", false),
            ["NoteLimitFix.dll"] = ("Note Limit Fix", "Raises the note limit for dense charts.", false),
            ["SongLimitFix.dll"] = ("Custom Song Limit Fix", "Expands the custom song setlist ceiling beyond vanilla GH3 limits.", false),
            ["TapHopoChord.dll"] = ("Clone Hero / Modern HOPO & Tap Support", "Enables modern tap notes, extended sustains, and open-note purple bars.", false),
            ["UncappedFPS.dll"] = ("Uncapped Frame Rate", "Unlocks frame rate above 60 FPS for ultra-smooth highway scrolling on high-Hz monitors.", false),
            ["WhammyFix.dll"] = ("Whammy Bar Input Fix", "Fixes whammy axis deadzones and Star Power whammy responsiveness on modern guitars.", false),
        };

    public BetterGh3TweaksService(Gh3Service gh3, SyncLogger logger)
    {
        _gh3 = gh3;
        _logger = logger;
    }

    public string PluginsDir => Path.Combine(_gh3.GamePath ?? "", "PLUGINS");
    public string DisabledDir => Path.Combine(PluginsDir, "Disabled");
    public string HighwaysDir => Path.Combine(_gh3.GamePath ?? "", "DATA", "IMAGES");
    public string X360ceExePath => Path.Combine(_gh3.GamePath ?? "", "x360ce.exe");

    private static readonly string[] StartupClips = { "atvi", "ns_logo", "ro_logo", "intro", "GH3_Intro" };
    private string MovieDir => Path.Combine(_gh3.GamePath ?? "", "DATA", "MOVIES", "BIK");
    private IEnumerable<(string Live, string Backup)> MoviePaths()
    {
        foreach (var clip in StartupClips)
        {
            var live = Path.Combine(MovieDir, clip + ".bik.xen");
            yield return (live, live + ".gh3sync-disabled");
        }
    }

    public (bool Available, bool? Skipped, string Detail) StartupStatus()
    {
        if (string.IsNullOrWhiteSpace(_gh3.GamePath) || !File.Exists(Path.Combine(_gh3.GamePath, "GH3.exe")))
            return (false, false, "Select your GH3 installation first.");
        int live = MoviePaths().Count(p => File.Exists(p.Live));
        int saved = MoviePaths().Count(p => File.Exists(p.Backup));
        if (MoviePaths().Any(p => File.Exists(p.Live) && File.Exists(p.Backup)))
            return (false, null, "Both original and backup exist. Check DATA\\MOVIES\\BIK before changing movies.");
        if (live + saved == 0) return (false, false, "No supported startup movies found.");
        if (live > 0 && saved > 0) return (true, null, "Partial change. Switch off to restore the saved movies.");
        return (true, saved > 0, saved > 0 ? $"{saved} movies backed up. Switch off to restore." :
            $"{live} startup movies found. Changes apply on the next launch.");
    }

    public (bool Ok, string Message) SetSkipStartupMovies(bool skip)
    {
        var status = StartupStatus();
        if (!status.Available) return (false, status.Detail);
        foreach (var process in System.Diagnostics.Process.GetProcessesByName("GH3"))
        {
            process.Dispose();
            return (false, "Close GH3 before changing startup movies.");
        }
        var moved = new Stack<(string From, string To)>();
        try
        {
            foreach (var (live, backup) in MoviePaths())
            {
                var from = skip ? live : backup;
                var to = skip ? backup : live;
                if (!File.Exists(from)) continue;
                File.Move(from, to);
                moved.Push((from, to));
            }
            if (StartupStatus().Skipped != skip) throw new IOException("Movie state changed during the update.");
            return (true, skip ? "Startup movies disabled. Originals saved beside the movies." : "Startup movies restored.");
        }
        catch (Exception ex)
        {
            bool restored = true;
            foreach (var (from, to) in moved)
            {
                try { File.Move(to, from); }
                catch (Exception) { restored = false; }
            }
            return (false, (restored ? "Movies unchanged. " : "Partial change. Check the movie backups. ") + ex.Message);
        }
    }

    public bool IsBetterGh3PluginsPresent() => Directory.Exists(PluginsDir);

    public Dictionary<string, string> ReadLastLoadedPluginsFromLog()
    {
        var loaded = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var logPath = Path.Combine(PluginsDir, "_log.txt");
        if (!File.Exists(logPath)) return loaded;
        try
        {
            foreach (var raw in File.ReadAllLines(logPath))
            {
                // Format: Loaded: plugins\borderlesswindow.dll @ 04440000
                var m = System.Text.RegularExpressions.Regex.Match(raw, @"Loaded:\s*(?:plugins[\\/])?([^\s@]+\.dll)\s*@\s*([0-9A-Fa-f]+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (m.Success)
                    loaded[m.Groups[1].Value.Trim()] = "0x" + m.Groups[2].Value.Trim().ToUpperInvariant();
            }
        }
        catch { }
        return loaded;
    }

    public List<BetterGh3PluginInfo> GetPlugins()
    {
        var list = new List<BetterGh3PluginInfo>();
        if (!Directory.Exists(PluginsDir)) return list;

        var loadedLog = ReadLastLoadedPluginsFromLog();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var dll in Directory.GetFiles(PluginsDir, "*.dll").OrderBy(Path.GetFileName))
        {
            var name = Path.GetFileName(dll);
            seen.Add(name);
            var info = BuildInfo(name, dll, enabled: true);
            if (loadedLog.TryGetValue(name, out var addr))
            {
                info.VerifiedLoadedInLastLaunch = true;
                info.LoadedAddress = addr;
            }
            list.Add(info);
        }

        if (Directory.Exists(DisabledDir))
        {
            foreach (var dll in Directory.GetFiles(DisabledDir, "*.dll").OrderBy(Path.GetFileName))
            {
                var name = Path.GetFileName(dll);
                if (seen.Contains(name)) continue;
                list.Add(BuildInfo(name, dll, enabled: false));
            }
        }

        return list.OrderByDescending(p => p.IsCoreProtected).ThenBy(p => p.DisplayName).ToList();
    }

    public (bool Ok, string Message) ApplyPresetProfile(string presetName)
    {
        var plugins = GetPlugins().Where(p => !p.IsCoreProtected).ToList();
        if (plugins.Count == 0) return (false, "No BetterGH3 plugins found.");

        bool competitive = presetName.Equals("Competitive", StringComparison.OrdinalIgnoreCase);
        var classicDisabled = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "UncappedFPS.dll", "TapHopoChord.dll" };
        int changed = 0;
        var errors = new List<string>();

        foreach (var p in plugins)
        {
            bool wantEnabled = competitive || !classicDisabled.Contains(p.FileName);
            if (p.IsEnabled != wantEnabled)
            {
                var (ok, reason) = SetPluginEnabled(p.FileName, wantEnabled);
                if (ok) changed++;
                else errors.Add(reason);
            }
        }

        if (errors.Count > 0) return (false, $"Preset incomplete. {changed} changed. " + string.Join(" ", errors));
        var label = competitive ? "Competitive Online (All fixes + Uncapped FPS + Modern HOPOs)" : "Classic 60 FPS Vanilla Feel";
        return (true, $"Applied BetterGH3 preset: {label} ({changed} plugin(s) toggled).");
    }

    private static BetterGh3PluginInfo BuildInfo(string fileName, string fullPath, bool enabled)
    {
        if (KnownPlugins.TryGetValue(fileName, out var meta))
        {
            return new BetterGh3PluginInfo
            {
                FileName = fileName,
                DisplayName = meta.Title,
                Description = meta.Desc,
                IsEnabled = enabled,
                IsCoreProtected = meta.Core,
                FullPath = fullPath
            };
        }

        return new BetterGh3PluginInfo
        {
            FileName = fileName,
            DisplayName = Path.GetFileNameWithoutExtension(fileName),
            Description = "Community BetterGH3 plugin module.",
            IsEnabled = enabled,
            IsCoreProtected = false,
            FullPath = fullPath
        };
    }

    public (bool Ok, string Message) SetPluginEnabled(string fileName, bool enable)
    {
        if (string.IsNullOrWhiteSpace(fileName))
            return (false, "Invalid plugin filename.");

        if (fileName.Equals("core.dll", StringComparison.OrdinalIgnoreCase))
            return (false, "core.dll is required by BetterGH3 and cannot be disabled.");

        if (!Directory.Exists(PluginsDir))
            return (false, "BetterGH3 PLUGINS folder was not found.");

        try
        {
            Directory.CreateDirectory(DisabledDir);
            var activePath = Path.Combine(PluginsDir, fileName);
            var disabledPath = Path.Combine(DisabledDir, fileName);

            if (enable)
            {
                if (File.Exists(activePath)) return (true, $"{fileName} is already enabled.");
                if (!File.Exists(disabledPath)) return (false, $"{fileName} was not found in PLUGINS\\Disabled.");
                File.Move(disabledPath, activePath);
                _logger.LogInfo($"[BETTERGH3] Enabled plugin: {fileName}");
                return (true, $"Enabled {fileName}. Restart GH3 if currently running.");
            }
            else
            {
                if (File.Exists(disabledPath) && !File.Exists(activePath)) return (true, $"{fileName} is already disabled.");
                if (!File.Exists(activePath)) return (false, $"{fileName} was not found in PLUGINS.");
                if (File.Exists(disabledPath))
                {
                    if (!File.ReadAllBytes(activePath).SequenceEqual(File.ReadAllBytes(disabledPath)))
                        return (false, $"Different copies of {fileName} exist in both plugin folders. No changes made.");
                    File.Move(activePath, disabledPath, overwrite: true);
                    return (true, $"Disabled {fileName}. Restart GH3 to apply.");
                }
                File.Move(activePath, disabledPath);
                _logger.LogInfo($"[BETTERGH3] Disabled plugin: {fileName}");
                return (true, $"Disabled {fileName} (moved safely to PLUGINS\\Disabled).");
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarn($"[BETTERGH3] Could not toggle {fileName}: {ex.Message}");
            return (false, $"Could not toggle {fileName}: {ex.Message}");
        }
    }
}
