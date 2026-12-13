namespace GH3_Sync;

// This project links only the two services under test. No WPF startup, network or real save files.
internal static class Environment
{
    public static long TickCount64 => System.Environment.TickCount64;
    public enum SpecialFolder { LocalApplicationData, ApplicationData, MyDocuments }
    public static string Root { get; } = Directory.CreateTempSubdirectory("gh3-tests-").FullName;
    public static string GetFolderPath(SpecialFolder _) => Root;
}

public class CustomSongInfo(string id)
{
    public string SongId = id, Title = id, Artist = "", Charter = "", Year = "", Album = "";
    public bool IsFavorite { get; set; }
    public bool? InstalledInGame { get; set; }
    public string PakHash = "", FsbHash = "";
    public bool IsInLobbySetlist;
}

public class Gh3Service
{
    public bool IsDetected = true;
    public string GamePath = Environment.Root;
    public string CustomsPakPath => Path.Combine(GamePath, "DATA", "customs.pak.xen");
    public string SongsPath => GamePath;
    public string MusicPath => GamePath;
    public List<CustomSongInfo> GetInstalledCustomSongs() => [];
}


public class SyncLogger
{
    public void LogError(string text, Exception ex) => Console.WriteLine(text + ex.Message);
    public void LogInfo(string text) { }
    public void LogWarn(string text) => Console.WriteLine(text);
}

public class AppConfig
{
    public List<(string FriendCode, bool IsTrusted)> Friends = [];
    public string GamePath = "", HoneycombPath = "";
    public string CustomControllerMode = "Auto";
    public int[] CustomPadButtonIndices = [];
    public int ControllerDebounceMs;
    public static AppConfig Current = new();
    public HashSet<string> KeptFriendSongIds = [];
    public static void MarkSongAsKept(string id) => Current.KeptFriendSongIds.Add(id);
    public static bool IsKeptFriendSong(string id) => Current.KeptFriendSongIds.Contains(id);
}

public class SaveManager
{
    public void BackupCurrentSaves(string reason) { }
}
public static class HoneycombCompilerService
{
    public static string FindHoneycombDirectory(string path, string? game) => path;
}
public class LibraryManifest
{
    public string[]? SlotOrder { get; set; }
    public List<CustomSongInfo> Songs = [];
    public List<string> LobbySetlistIds = [];
    public int MaxLobbyAutoSyncSongs = 10;
}
