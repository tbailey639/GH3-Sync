namespace GH3_Sync;

// This project links only the two services under test. No WPF startup, network or real save files.
internal static class Environment
{
    public static long TickCount64 => System.Environment.TickCount64;
    public enum SpecialFolder { LocalApplicationData, ApplicationData, MyDocuments }
    public static string Root { get; } = Directory.CreateTempSubdirectory("gh3-tests-").FullName;
    public static string GetFolderPath(SpecialFolder _) => Root;
}

public sealed class TransferMeter : IProgress<DownloadProgress>
{
    public DownloadProgress Last { get; private set; }
    public void Report(DownloadProgress progress) => Last = progress;
}

public class LibraryManifest
{
    public string[]? SlotOrder { get; set; }
    public List<CustomSongInfo> Songs = [];
    public List<string> LobbySetlistIds = [];
    public int MaxLobbyAutoSyncSongs = 10;
}

public class CustomSongInfo(string id)
{
    public string SongId = id, Title = id, Artist = "", Charter = "", Year = "", Album = "";
    public bool IsFavorite { get; set; }
    public bool? InstalledInGame { get; set; }
    public string PakHash = "", FsbHash = "";
    public bool IsInLobbySetlist, CreatedWithOnogamiCreator, IsCreatedLocally;
    public DateTime LastModified;
    public long TotalSizeBytes;
}

public class Gh3Service
{
    public bool IsDetected = true;
    public string GamePath = Environment.Root;
    public string CustomsPakPath => Path.Combine(GamePath, "index");
    public string SongsPath => GamePath;
    public string MusicPath => GamePath;
    public List<CustomSongInfo> GetInstalledCustomSongs() => [];
}


public class SyncLogger
{
    public void LogError(string text, Exception ex) { }
    public void LogInfo(string text) { }
    public void LogWarn(string text) { }
}

public class AppConfig
{
    public List<(string FriendCode, bool IsTrusted)> Friends = [];
    public string GamePath = "";
    public string CustomControllerMode = "Auto";
    public int[] CustomPadButtonIndices = [];
    public int ControllerDebounceMs;
    public static AppConfig Current = new();
    public HashSet<string> KeptFriendSongIds = [];
    public static void MarkSongAsKept(string id) => Current.KeptFriendSongIds.Add(id);
    public static bool IsKeptFriendSong(string id) => Current.KeptFriendSongIds.Contains(id);
}

public static class CustomsPakService
{
    public static bool FailMerge;
    public static bool RemoveSongFromCustomsPak(string path, string id, SyncLogger logger)
    {
        var file = Path.Combine(path, "index");
        File.WriteAllText(file, string.Join("\n", File.ReadAllLines(file).Where(line => line != id)));
        return true;
    }
    public static bool MergeSongIntoCustomsPak(string path, string id, string title, string artist,
        string charter, string year, string album, SyncLogger logger)
    {
        if (FailMerge) return false;
        RemoveSongFromCustomsPak(path, id, logger);
        File.AppendAllText(Path.Combine(path, "index"), "\n" + id);
        return true;
    }
    public static Dictionary<string, string> ReadSongMetadataMap(string path) =>
        File.ReadAllLines(Path.Combine(path, "index")).ToDictionary(id => id);
}

public class SongCreationRequest
{
    public double Bpm = 120;
    public bool UseVariableTempoMap = true;
    public int Year = 2026, DiffGuitar = 4, PreviewStartMs = 0;
    public string Title = "Test", Artist = "Test", Charter = "", Album = "", Genre = "Rock", ChartFeel = "Standard";
}
public class DetectedMusicalSection
{
    public double TimeSec;
    public string Name = "", ActiveInstrument = "";
}
