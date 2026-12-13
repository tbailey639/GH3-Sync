using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace GH3_Sync;

public class TempSessionSong
{
    public string SourceFriendCode { get; set; } = "";
    public string SongId { get; set; } = "";
    public string Title { get; set; } = "";
    public string Artist { get; set; } = "";
    public string Charter { get; set; } = "";
    public string Year { get; set; } = "";
    public string Album { get; set; } = "";
    public bool InstallPending { get; set; }
    public bool Kept { get; set; } = false;
}

public class TempSessionState
{
    public bool Active { get; set; } = false;
    public DateTime StartedAtUtc { get; set; } = DateTime.UtcNow;
    public string PeerAddress { get; set; } = "";
    public string PreSessionCustomsPakBackup { get; set; } = "";
    public string? OriginalIndexHash { get; set; }
    public string? ExpectedIndexHash { get; set; }
    public bool CleanupPending { get; set; }
    public string GamePath { get; set; } = "";
    public bool AutoCleanOnGameExit { get; set; } = true;
    public List<TempSessionSong> Songs { get; set; } = new();
}

/// <summary>
/// Manages Temporary Lobby Session synced songs: snapshots pre-session customs.pak.xen & saves,
/// allows promoting individual tracks with "Keep Song", and automatically strips temporary files
/// and restores customs.pak.xen when GH3.exe exits or the user clicks "End Session & Clean Up".
/// </summary>
public class TemporarySessionService
{
    private static readonly string AppDataDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "GH3-Sync");
    private static readonly string SessionFilePath = Path.Combine(AppDataDir, "temp_session.json");
    private static readonly string PreSessionPakPath = Path.Combine(AppDataDir, "temp_session_customs.pak.xen");
    private static readonly object _lock = new();

    private readonly Gh3Service _gh3;
    private readonly SaveManager _saveManager;
    private readonly SyncLogger _logger;
    private CancellationTokenSource? _watcherCts;
    private bool _sawGh3Running;

    public event Action<string>? SessionCleanedUp;

    public TempSessionState CurrentState { get; private set; }

    public TemporarySessionService(Gh3Service gh3, SaveManager saveManager, SyncLogger logger)
    {
        _gh3 = gh3;
        _saveManager = saveManager;
        _logger = logger;
        CurrentState = LoadState();
        StartGameExitWatcher();
    }

    public static HashSet<string> GetActiveTempSongIds()
    {
        lock (_lock)
        {
            var st = LoadState();
            if (!st.Active) return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            return new HashSet<string>(
                st.Songs.Where(s => !s.Kept).Select(s => s.SongId),
                StringComparer.OrdinalIgnoreCase);
        }
    }

    private static TempSessionState LoadState()
    {
        try
        {
            if (File.Exists(SessionFilePath))
            {
                var st = JsonSerializer.Deserialize<TempSessionState>(File.ReadAllText(SessionFilePath));
                if (st != null) return st;
            }
        }
        catch { }
        return new TempSessionState();
    }

    private static void WriteState(TempSessionState state)
    {
        Directory.CreateDirectory(AppDataDir);
        var pending = SessionFilePath + ".tmp";
        File.WriteAllText(pending, JsonSerializer.Serialize(state, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(pending, SessionFilePath, overwrite: true);
    }

    private void SaveState()
    {
        try { WriteState(CurrentState); }
        catch (Exception ex) { _logger.LogWarn($"[TEMP SESSION] Could not save session: {ex.Message}"); }
    }

    public void BeginSessionIfNeeded(string peerAddress, bool autoCleanOnGameExit = true)
    {
        lock (_lock)
        {
            if (CurrentState.CleanupPending)
                throw new InvalidOperationException("Retry the previous lobby cleanup before syncing more temporary songs.");
            if (CurrentState.Active)
            {
                if (!OriginalGameDetected()) throw new IOException("Select the original GH3 installation.");
                return;
            }
            if (!_gh3.IsDetected) throw new InvalidOperationException("Select a GH3 installation before starting a temporary session.");

            Directory.CreateDirectory(AppDataDir);
            string backupPak = "";
            if (_gh3.IsDetected && File.Exists(_gh3.CustomsPakPath))
            {
                if (File.Exists(PreSessionPakPath))
                    File.Move(PreSessionPakPath, PreSessionPakPath + "." + Guid.NewGuid().ToString("N") + ".bak");
                File.Copy(_gh3.CustomsPakPath, PreSessionPakPath);
                backupPak = PreSessionPakPath;
            }

            try
            {
                _saveManager.BackupCurrentSaves("Before-Temp-Lobby-Session");
            }
            catch { }

            var session = new TempSessionState
            {
                Active = true,
                StartedAtUtc = DateTime.UtcNow,
                PeerAddress = peerAddress,
                GamePath = _gh3.GamePath,
                PreSessionCustomsPakBackup = backupPak,
                OriginalIndexHash = IndexHash(backupPak),
                ExpectedIndexHash = IndexHash(backupPak),
                AutoCleanOnGameExit = autoCleanOnGameExit,
                Songs = new List<TempSessionSong>()
            };
            WriteState(session);
            CurrentState = session;
            _logger.LogInfo($"[TEMP SESSION] Started Temporary Lobby Session for peer {peerAddress} (pre-session customs.pak.xen backed up).");
        }
    }

    private static string? IndexHash(string path)
    {
        if (!File.Exists(path)) return null;
        using var file = File.OpenRead(path);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(file));
    }

    private bool OriginalGameDetected() => _gh3.IsDetected &&
        (string.IsNullOrEmpty(CurrentState.GamePath) || Path.TrimEndingDirectorySeparator(CurrentState.GamePath)
            .Equals(Path.TrimEndingDirectorySeparator(_gh3.GamePath), StringComparison.OrdinalIgnoreCase));

    private IEnumerable<string> SongFiles(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new IOException("Invalid session song ID.");
        yield return Path.Combine(_gh3.SongsPath, id + "_song.pak.xen");
        yield return Path.Combine(_gh3.SongsPath, id + "_song.pab.xen");
        foreach (var suffix in new[] { ".fsb.xen", ".dat.xen", "_preview.fsb.xen", "_preview.dat.xen" })
            yield return Path.Combine(_gh3.MusicPath, id + suffix);
    }

    // Serialize the install with cleanup. A re-sync must never mark an existing local song for deletion.
    public void InstallTemporarySong(string peer, CustomSongInfo song, Action install, string sourceFriendCode = "")
    {
        lock (_lock)
        {
            if (CurrentState.CleanupPending) throw new InvalidOperationException("Retry the previous lobby cleanup first.");
            if (!SongFiles(song.SongId).Any(File.Exists))
            {
                BeginSessionIfNeeded(peer);
                RegisterTempSong(song, sourceFriendCode);
            }
            else if (!string.IsNullOrEmpty(sourceFriendCode) &&
                (!Trusted(sourceFriendCode) || CurrentState.Songs.Any(s => !s.Kept &&
                    s.SongId.Equals(song.SongId, StringComparison.OrdinalIgnoreCase) &&
                    !sourceFriendCode.Equals(s.SourceFriendCode, StringComparison.OrdinalIgnoreCase))))
                throw new InvalidOperationException("A local or session song already uses this ID. End the session or check your library.");
            // Once the user or another tool changes the index, use selective cleanup for the rest of the session.
            var expected = CurrentState.ExpectedIndexHash;
            bool known = CurrentState.Active && expected != null && expected == IndexHash(_gh3.CustomsPakPath);
            install();
            if (CurrentState.Active)
            {
                var entry = CurrentState.Songs.FirstOrDefault(s => s.SongId.Equals(song.SongId, StringComparison.OrdinalIgnoreCase));
                if (entry != null) entry.InstallPending = false;
                CurrentState.ExpectedIndexHash = known ? IndexHash(_gh3.CustomsPakPath) : null;
                WriteState(CurrentState);
            }
        }
    }

    private void RegisterTempSong(CustomSongInfo song, string sourceFriendCode)
    {
        lock (_lock)
        {
            if (!CurrentState.Active) return;
            if (CurrentState.Songs.Any(s => s.SongId.Equals(song.SongId, StringComparison.OrdinalIgnoreCase)))
                return;

            CurrentState.Songs.Add(new TempSessionSong
            {
                SourceFriendCode = sourceFriendCode,
                SongId = song.SongId,
                Title = song.Title,
                Artist = song.Artist,
                Charter = song.Charter,
                Year = song.Year,
                Album = song.Album,
                InstallPending = true,
                Kept = false
            });
            try { WriteState(CurrentState); }
            catch
            {
                CurrentState.Songs.RemoveAt(CurrentState.Songs.Count - 1);
                throw;
            }
        }
    }

    private static bool Trusted(string code) => !string.IsNullOrWhiteSpace(code) &&
        AppConfig.Current.Friends.Any(f => f.IsTrusted && string.Equals(f.FriendCode, code, StringComparison.OrdinalIgnoreCase));

    public bool CanKeepSong(string songId)
    {
        lock (_lock)
            return CurrentState.Active && !CurrentState.CleanupPending && CurrentState.Songs.Any(s =>
                !s.InstallPending && !s.Kept && s.SongId.Equals(songId, StringComparison.OrdinalIgnoreCase) && Trusted(s.SourceFriendCode));
    }

    public bool HasSessionDownload(string songId, string peerCode)
    {
        lock (_lock)
            return CurrentState.Active && !CurrentState.CleanupPending && OriginalGameDetected() &&
                CurrentState.Songs.Any(s => !s.InstallPending && s.SongId.Equals(songId, StringComparison.OrdinalIgnoreCase)
                    && peerCode.Equals(s.SourceFriendCode, StringComparison.OrdinalIgnoreCase)) &&
                File.Exists(Path.Combine(_gh3.SongsPath, songId + "_song.pak.xen")) &&
                File.Exists(Path.Combine(_gh3.MusicPath, songId + ".fsb.xen"));
    }

    private bool CommitKeeps(TempSessionSong[] songs)
    {
        foreach (var song in songs) song.Kept = true;
        try { WriteState(CurrentState); }
        catch (Exception ex)
        {
            foreach (var song in songs) song.Kept = false;
            _logger.LogWarn($"[TEMP SESSION] Keep failed while saving session ({ex.GetType().Name}).");
            return false;
        }
        foreach (var song in songs) AppConfig.MarkSongAsKept(song.SongId);
        return true;
    }

    public bool KeepSongPermanently(string songId)
    {
        lock (_lock)
        {
            if (CurrentState.CleanupPending) return false;
            var s = CurrentState.Songs.FirstOrDefault(x => x.SongId.Equals(songId, StringComparison.OrdinalIgnoreCase));
            if (s?.Kept == true && CurrentState.Active && AppConfig.IsKeptFriendSong(songId)) return true;
            if (s == null || !CanKeepSong(songId)) return false;
            if (!CommitKeeps([s])) return false;
            _logger.LogInfo($"[TEMP SESSION] Promoted '{songId}' to permanent library.");
            return true;
        }
    }

    public int KeepAllSongsPermanently()
    {
        lock (_lock)
        {
            if (CurrentState.CleanupPending || !CurrentState.Active) return 0;
            var eligible = CurrentState.Songs.Where(s => !s.InstallPending && !s.Kept && Trusted(s.SourceFriendCode)).ToArray();
            int count = eligible.Length;
            if (count == 0 || !CommitKeeps(eligible)) return 0;
            _logger.LogInfo($"[TEMP SESSION] Kept {count} songs from trusted friends.");
            return count;
        }
    }

    public (int RemovedCount, int KeptCount, string Message) EndSessionAndCleanup()
    {
        lock (_lock)
        {
            if (!CurrentState.Active)
            {
                return (0, 0, "No active temporary lobby session.");
            }

            var toRemove = CurrentState.Songs.Where(s => !s.Kept).ToList();
            var toKeep = CurrentState.Songs.Except(toRemove).ToList();
            var backup = CurrentState.PreSessionCustomsPakBackup;
            string message;
            try
            {
                if (!OriginalGameDetected())
                    throw new IOException("Select the original GH3 installation.");
                // Avoid changing the index or blocking Keep when a player still holds a song.
                // A later lock race is still covered by the persisted recovery state below.
                if (!CurrentState.CleanupPending)
                {
                    foreach (var file in toRemove.SelectMany(song => SongFiles(song.SongId)))
                    {
                        if (!File.Exists(file)) continue;
                        try { using var probe = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.None); }
                        catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33)
                        {
                            message = $"Cleanup paused. Close GH3 or stop playback of {Path.GetFileName(file)}, then retry. You can still keep songs.";
                            _logger.LogWarn($"[TEMP SESSION] {message}");
                            SessionCleanedUp?.Invoke(message);
                            return (0, 0, message);
                        }
                    }
                }
                CurrentState.CleanupPending = true;
                WriteState(CurrentState);
                if (CurrentState.Songs.Count > 0)
                    RestoreSessionSongs(toRemove, toKeep, backup);

                var finished = new TempSessionState();
                WriteState(finished);
                CurrentState = finished;
                message = $"Session ended. Cleared {toRemove.Count} temporary song(s), kept {toKeep.Count}.";
            }
            catch (Exception ex)
            {
                CurrentState.CleanupPending = true;
                SaveState();
                message = $"Cleanup incomplete. {ex.Message} Retry End Session & Clean Up.";
                _logger.LogWarn($"[TEMP SESSION] {message}");
                SessionCleanedUp?.Invoke(message);
                return (0, 0, message);
            }

            if (!string.IsNullOrEmpty(backup))
            {
                try { File.Delete(backup); }
                catch (Exception ex) { _logger.LogWarn($"[TEMP SESSION] Backup retained: {ex.Message}"); }
            }
            _logger.LogInfo($"[TEMP SESSION] {message}");
            SessionCleanedUp?.Invoke(message);
            return (toRemove.Count, toKeep.Count, message);
        }
    }

    private void RestoreSessionSongs(List<TempSessionSong> remove, List<TempSessionSong> keep, string backup)
    {
        foreach (var song in CurrentState.Songs)
            if (string.IsNullOrWhiteSpace(song.SongId) || song.SongId.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new IOException("Invalid session song ID.");

        foreach (var song in keep)
            if (!File.Exists(Path.Combine(_gh3.SongsPath, song.SongId + "_song.pak.xen")) ||
                !File.Exists(Path.Combine(_gh3.MusicPath, song.SongId + ".fsb.xen")))
                throw new IOException($"Missing chart or audio for kept song {song.SongId}.");

        // Replace the whole index only if its last writer was this session.
        var currentHash = IndexHash(_gh3.CustomsPakPath);
        if (!string.IsNullOrWhiteSpace(backup) &&
            (currentHash == null || currentHash == CurrentState.ExpectedIndexHash))
        {
            if (new FileInfo(backup).Length == 0) throw new IOException("The session backup is empty.");
            var staging = _gh3.CustomsPakPath + "." + Guid.NewGuid().ToString("N") + ".restore";
            try
            {
                File.Copy(backup, staging);
                if (CurrentState.OriginalIndexHash != null && IndexHash(staging) != CurrentState.OriginalIndexHash)
                    throw new IOException("The pre-session setlist backup changed. Restore its original copy before retrying.");
                if (currentHash != IndexHash(_gh3.CustomsPakPath))
                    throw new IOException("The game setlist changed during cleanup.");
                File.Move(staging, _gh3.CustomsPakPath, overwrite: true);
            }
            finally
            {
                try { File.Delete(staging); }
                catch (Exception ex) { _logger.LogWarn($"Could not clean up staging file {staging}: {ex.Message}"); }
            }
        }
        // A prior attempt may have restored the original index before a locked chart stopped cleanup.
        // Recompiling that index can change slot data even when there is nothing left to remove.
        else if (currentHash == null || currentHash != CurrentState.OriginalIndexHash)
        {
            foreach (var song in remove)
                if (!CustomsPakService.RemoveSongFromCustomsPak(_gh3.GamePath, song.SongId, _logger))
                    throw new IOException($"Could not remove {song.SongId} from the setlist.");
        }

        foreach (var song in keep)
            if (!CustomsPakService.MergeSongIntoCustomsPak(_gh3.GamePath, song.SongId, song.Title,
                song.Artist, song.Charter, song.Year, song.Album, _logger))
                throw new IOException($"Could not restore {song.SongId} to the setlist.");

        if (keep.Count > 0)
        {
            var entries = CustomsPakService.ReadSongMetadataMap(_gh3.GamePath);
            foreach (var song in keep)
                if (!entries.ContainsKey(song.SongId)) throw new IOException($"Could not verify {song.SongId}.");
        }

        foreach (var song in remove)
        {
            foreach (var file in SongFiles(song.SongId))
            {
                File.Delete(file); // Already-removed files are safe to retry.
                if (File.Exists(file)) throw new IOException($"Could not remove {Path.GetFileName(file)}.");
            }
        }
    }

    // Recovery is a startup operation. Launching during a live lobby must preserve
    // both the merged index and the pre-session snapshot until the game exits.
    public bool PrepareForLaunch()
    {
        lock (_lock)
        {
            if (CurrentState.CleanupPending) return false;
            if (CurrentState.Active)
            {
                _logger.LogInfo($"[TEMP SESSION] Preserving {CurrentState.Songs.Count} lobby entries for launch.");
                return true;
            }
            ReconcileLibraryIntegrity();
            return true;
        }
    }

    public (int CleanedCount, int KeptCount, string Message) ReconcileLibraryIntegrity()
    {
        lock (_lock)
        {
            if (!_gh3.IsDetected) return (0, 0, "GH3 not detected.");

            int cleaned = 0;
            // 1. If an active session was interrupted by an app crash or forced shutdown
            if (CurrentState.Active)
            {
                _logger.LogInfo("[TEMP SESSION] Active temporary lobby session detected on startup (unclean exit/crash recovery). Restoring clean pre-session library state...");
                return EndSessionAndCleanup();
            }
            // A snapshot without an active session may be stale. Never overwrite a newer library with it.
            if (File.Exists(PreSessionPakPath))
                _logger.LogWarn("[TEMP SESSION] Unclaimed backup retained for manual recovery.");

            var localSongs = _gh3.GetInstalledCustomSongs();
            var keptIds = AppConfig.Current.KeptFriendSongIds ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            int remerged = 0;
            foreach (var keptId in keptIds)
            {
                var match = localSongs.FirstOrDefault(s => s.SongId.Equals(keptId, StringComparison.OrdinalIgnoreCase));
                if (match != null)
                {
                    if (CustomsPakService.MergeSongIntoCustomsPak(
                        _gh3.GamePath, match.SongId, match.Title, match.Artist, match.Charter, match.Year, match.Album, _logger))
                        remerged++;
                }
            }

            var msg = $"Library reconciliation finished. Restored {remerged} of {keptIds.Count} kept friend song(s).";
            return (cleaned, remerged, msg);
        }
    }

    private void StartGameExitWatcher()
    {
        _watcherCts = new CancellationTokenSource();
        var ct = _watcherCts.Token;
        _ = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(4000, ct);
                    var games = Process.GetProcessesByName("GH3");
                    bool running = games.Length > 0;
                    foreach (var game in games) game.Dispose();
                    if (running)
                    {
                        _sawGh3Running = true;
                    }
                    else if (_sawGh3Running)
                    {
                        _sawGh3Running = false;
                        if (CurrentState.Active && CurrentState.AutoCleanOnGameExit)
                        {
                            _logger.LogInfo("[TEMP SESSION] GH3.exe exited — auto-cleaning temporary lobby songs.");
                            EndSessionAndCleanup();
                        }
                    }
                }
                catch (OperationCanceledException) { break; }
                catch { }
            }
        }, ct);
    }

    public void Stop()
    {
        try { _watcherCts?.Cancel(); } catch { }
    }
}
