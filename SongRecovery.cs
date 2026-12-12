using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace GH3_Sync;

public record RecoveredSong(string Id, string Title, string Artist, string Charter, string Year, string Album,
    string Game, string? Project, bool Created, DateTime RemovedUtc, Dictionary<string,string> Hashes);

public sealed class SongRecovery(string root)
{
    public static readonly SongRecovery Local = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GH3-Sync", "DeletedSongs"));

    public static bool Matches(string id, string name, bool music)
    {
        if (music)
            return new[] { ".fsb.xen", ".dat.xen", "_preview.fsb.xen", "_preview.dat.xen" }
                .Any(ext => name.Equals(id + ext, StringComparison.OrdinalIgnoreCase));
        return name.StartsWith(id + "_song.", StringComparison.OrdinalIgnoreCase)
            || name.Equals(id + "_song_scripts.pak.xen", StringComparison.OrdinalIgnoreCase)
            || name.Equals(id + ".pak.xen", StringComparison.OrdinalIgnoreCase);
    }

    private static string Digest(Stream stream) => Convert.ToHexString(SHA256.HashData(stream));

    private static string Resolve(string folder, string relative)
    {
        var basePath = Path.GetFullPath(folder);
        var path = Path.GetFullPath(Path.Combine(basePath, relative));
        if (Path.IsPathRooted(relative) || relative.Contains(':') ||
            !path.StartsWith(Path.TrimEndingDirectorySeparator(basePath) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Unexpected recovery path.");
        for (var parent = Path.GetDirectoryName(path); parent != null; parent = Path.GetDirectoryName(parent))
        {
            if (Directory.Exists(parent) && File.GetAttributes(parent).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("Recovery cannot follow linked folders.");
            if (parent.Equals(basePath, StringComparison.OrdinalIgnoreCase)) break;
        }
        return path;
    }

    private static IEnumerable<string> ProjectFiles(string dir)
    {
        if (File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("Linked project directories cannot be archived.");
        foreach (var entry in Directory.EnumerateFiles(dir)) yield return entry;
        foreach (var child in Directory.EnumerateDirectories(dir))
            foreach (var entry in ProjectFiles(child)) yield return entry;
    }

    public string? Capture(RecoveredSong song, Dictionary<string,string> folders)
    {
        Directory.CreateDirectory(root);
        string path = Path.Combine(root, Guid.NewGuid().ToString("N") + ".zip");
        string pending = path + ".pending";
        try
        {
            using (var zip = ZipFile.Open(pending, ZipArchiveMode.Create))
            {
                foreach (var (kind, dir) in folders)
                {
                    if (!Directory.Exists(dir)) continue;
                    var inputs = kind == "project" ? ProjectFiles(dir) : Directory.EnumerateFiles(dir)
                        .Where(f => Matches(song.Id, Path.GetFileName(f), kind.EndsWith("music", StringComparison.Ordinal)));
                    foreach (var input in inputs)
                    {
                        if (File.GetAttributes(input).HasFlag(FileAttributes.ReparsePoint)) throw new IOException("Linked file in project.");
                        var key = kind + "/" + Path.GetRelativePath(dir, input).Replace('\\', '/');
                        using var source = File.OpenRead(input);
                        song.Hashes.Add(key, Digest(source));
                        source.Position = 0;
                        using var output = zip.CreateEntry(key, CompressionLevel.Fastest).Open();
                        source.CopyTo(output);
                    }
                }
                if (song.Hashes.Count == 0) return null;
                using var manifest = zip.CreateEntry("manifest.json").Open();
                JsonSerializer.Serialize(manifest, song);
            }
            using (var zip = ZipFile.OpenRead(pending)) Verify(zip, song);
            File.Move(pending, path);
            return path;
        }
        finally { if (File.Exists(pending)) File.Delete(pending); }
    }

    public static void CheckOriginal(RecoveredSong song, string kind, string dir, string file)
    {
        string key = kind + "/" + Path.GetRelativePath(dir, file).Replace('\\', '/');
        using var source = File.OpenRead(file);
        if (!song.Hashes.TryGetValue(key, out var hash) || Digest(source) != hash)
            throw new IOException("Song files changed during removal. Refresh and try again.");
    }

    public static void CheckProject(RecoveredSong song, string dir)
    {
        foreach (var file in ProjectFiles(dir)) CheckOriginal(song, "project", dir, file);
    }

    private static void Verify(ZipArchive zip, RecoveredSong song)
    {
        if (song.Hashes.Count == 0) throw new InvalidDataException("No song files.");
        foreach (var (key, hash) in song.Hashes)
        {
            using var stream = zip.GetEntry(key)?.Open() ?? throw new InvalidDataException("Missing recovery file.");
            if (Digest(stream) != hash) throw new InvalidDataException($"Recovery check failed for {key}.");
        }
    }

    public IEnumerable<(string File, RecoveredSong Song)> List(int days)
    {
        if (!Directory.Exists(root)) yield break;
        foreach (var file in Directory.GetFiles(root, "*.zip").OrderByDescending(File.GetLastWriteTimeUtc))
        {
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "N", out _)) continue;
            RecoveredSong? song;
            try
            {
                using var zip = ZipFile.OpenRead(file);
                using var manifest = zip.GetEntry("manifest.json")?.Open();
                if (manifest == null) continue;
                song = JsonSerializer.Deserialize<RecoveredSong>(manifest);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException) { continue; }
            if (song == null) continue;
            if (days > 0 && File.GetLastWriteTimeUtc(file) < DateTime.UtcNow.AddDays(-days))
            {
                File.Delete(file);
                continue;
            }
            yield return (file, song);
        }
    }

    public void Restore(string path, RecoveredSong song, Dictionary<string,string> folders, Action finish)
    {
        using var zip = ZipFile.OpenRead(path);
        Verify(zip, song);
        var pending = new List<(string Key,string Target)>();
        foreach (var (key, hash) in song.Hashes)
        {
            var parts = key.Split('/', 2);
            if (parts.Length != 2 || !folders.TryGetValue(parts[0], out var dir)) throw new IOException("Select the original game and project folders first.");
            if (parts[0] != "project" && (parts[1].Contains('/') || parts[1].Contains('\\') ||
                !Matches(song.Id, parts[1], parts[0].EndsWith("music", StringComparison.Ordinal))))
                throw new InvalidDataException("Unexpected game file.");
            var target = Resolve(dir, parts[1]);
            if (File.Exists(target))
            {
                using var existing = File.OpenRead(target);
                if (Digest(existing) != hash) throw new IOException($"Newer or different file already exists: {Path.GetFileName(target)}");
                continue;
            }
            pending.Add((key, target));
        }
        foreach (var (key, target) in pending)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            var staging = target + "." + Guid.NewGuid().ToString("N") + ".partial";
            try
            {
                zip.GetEntry(key)!.ExtractToFile(staging);
                File.Move(staging, target);
            }
            finally { if (File.Exists(staging)) File.Delete(staging); }
        }
        // Retain the archive on failure. Identical files can be retried after an interrupted restore.
        finish();
    }
}
