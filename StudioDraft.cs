using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace GH3_Sync;

public sealed record StudioDraft
{
    public int Format { get; init; } = 1;
    public string Audio { get; init; } = "";
    public string Chart { get; init; } = "";
    public string Title { get; init; } = "";
    public string Artist { get; init; } = "";
    public string Album { get; init; } = "";
    public string Year { get; init; } = "";
    public string Genre { get; init; } = "";
    public string Charter { get; init; } = "";
    public string Bpm { get; init; } = "";
    public string Offset { get; init; } = "";
    public int Feel { get; init; }
    public int Focus { get; init; }
    public int Mix { get; init; }
    public int Preset { get; init; }
    public int PreviewMs { get; init; }
    public double TrimIn { get; init; }
    public double TrimOut { get; init; }
    public bool TempoLocked { get; init; }
    public bool Upload { get; init; }
    public bool Install { get; init; }
    public bool Stems { get; init; }
    public bool Variable { get; init; }
    public bool Normalize { get; init; }
    public bool Fade { get; init; }
    public bool Chants { get; init; }
    public bool Boss { get; init; }
    public bool Trade { get; init; }
    public bool Lyrics { get; init; }
    public bool Sign { get; init; }
    public byte[]? Cover { get; init; }
}

public sealed class StudioHistory(string folder)
{
    public record Version(string Path, bool Auto, DateTime Time)
    {
        public bool Sources => Path.EndsWith(".source.zip");
        public override string ToString() => $"{Time:G}  •  {(Sources ? "With files" : Auto ? "Auto" : "Manual")}";
    }

    public List<Version> List()
    {
        if (!Directory.Exists(folder)) return [];
        return Directory.EnumerateFiles(folder)
            .Where(path => Guid.TryParseExact(Path.GetFileNameWithoutExtension(Path.GetFileNameWithoutExtension(path)), "N", out _) &&
                (path.EndsWith(".auto.json") || path.EndsWith(".manual.json") || path.EndsWith(".source.zip")))
            .Select(path => new Version(path, path.EndsWith(".auto.json"), File.GetLastWriteTime(path)))
            .OrderByDescending(v => v.Time.ToUniversalTime()).ToList();
    }

    public StudioDraft Load(Version version)
    {
        using var zip = version.Sources ? ZipFile.OpenRead(version.Path) : null;
        using var stream = zip == null ? (Stream)File.OpenRead(version.Path) :
            zip.GetEntry("draft.json")?.Open() ?? throw new InvalidDataException("Missing project draft.");
        var draft = JsonSerializer.Deserialize<StudioDraft>(stream);
        if (draft == null || draft.Format != 1) throw new InvalidDataException("Unsupported draft version.");
        return draft;
    }

    private static string SourceName(string path, bool chart)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        if (chart ? ext is not (".chart" or ".mid" or ".midi") :
            ext is not (".ogg" or ".mp3" or ".wav" or ".flac" or ".m4a"))
            throw new InvalidDataException("Choose a supported source file.");
        return (chart ? "notes" : "song") + ext;
    }

    private static readonly string[] StemFiles = ["guitar.wav", "vocals.wav", "bass.wav", "drums.wav", "piano.wav", "other.wav"];
    private const string StemPrefix = "stems/htdemucs_6s/song/";

    public void SaveSources(StudioDraft draft, bool includeStems = false)
    {
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".source.zip");
        string temp = path + ".pending";
        var hashes = new Dictionary<string, string>();
        try
        {
            using (var zip = ZipFile.Open(temp, ZipArchiveMode.Create))
            {
                void Copy(string file, bool chart, string? stemName = null)
                {
                    var name = stemName ?? SourceName(file, chart);
                    using var input = File.OpenRead(file);
                    if (input.Length == 0) throw new InvalidDataException("Empty source file.");
                    hashes[name] = Convert.ToHexString(SHA256.HashData(input));
                    input.Position = 0;
                    using var output = zip.CreateEntry(name, CompressionLevel.Fastest).Open();
                    input.CopyTo(output);
                }
                Copy(draft.Audio, false);
                if (includeStems)
                {
                    var project = Path.GetDirectoryName(Path.GetFullPath(draft.Audio))!;
                    var stemDir = Path.Combine(project, "stems", "htdemucs_6s", Path.GetFileNameWithoutExtension(draft.Audio));
                    var paths = StemFiles.Select(name => Path.Combine(stemDir, name)).Where(File.Exists).ToArray();
                    if (paths.Length == 0)
                        throw new InvalidDataException("No separated stems beside this audio. Select the project song file or uncheck Include stems.");
                    foreach (var file in paths) Copy(file, false, StemPrefix + Path.GetFileName(file));
                }
                if (draft.Upload || !string.IsNullOrWhiteSpace(draft.Chart)) Copy(draft.Chart, true);
                using (var metadata = zip.CreateEntry("draft.json").Open()) JsonSerializer.Serialize(metadata, draft);
                using var checks = zip.CreateEntry("hashes.json").Open();
                JsonSerializer.Serialize(checks, hashes);
            }
            using (var check = ZipFile.OpenRead(temp))
                foreach (var (name, digest) in hashes)
                {
                    using var source = check.GetEntry(name)!.Open();
                    if (Convert.ToHexString(SHA256.HashData(source)) != digest)
                        throw new InvalidDataException("Source backup verification failed.");
                }
            File.Move(temp, path);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    public StudioDraft RestoreSources(Version version, string destination)
    {
        var draft = Load(version);
        using var zip = ZipFile.OpenRead(version.Path);
        using var checks = zip.GetEntry("hashes.json")?.Open() ?? throw new InvalidDataException("No checksums.");
        var hashes = JsonSerializer.Deserialize<Dictionary<string, string>>(checks) ?? throw new InvalidDataException("No checksums.");
        string dir = Path.Combine(destination, $"Studio-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var created = new List<string>();
        string Extract(string original, bool chart, string? stemName = null)
        {
            var name = stemName ?? SourceName(original, chart);
            var path = Path.Combine(dir, name);
            var entry = zip.GetEntry(name) ?? throw new InvalidDataException($"Missing {name}.");
            using var output = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite);
            created.Add(path);
            using var input = entry.Open();
            input.CopyTo(output);
            output.Position = 0;
            if (!hashes.TryGetValue(name, out var expected) || Convert.ToHexString(SHA256.HashData(output)) != expected)
                throw new InvalidDataException($"Verification failed for {name}.");
            return path;
        }
        try
        {
            foreach (var file in StemFiles)
            {
                var key = StemPrefix + file;
                if (!hashes.ContainsKey(key) && zip.GetEntry(key) == null) continue;
                Directory.CreateDirectory(Path.Combine(dir, StemPrefix));
                Extract(file, false, key);
            }
            return draft with
            {
                Audio = Extract(draft.Audio, false),
                Chart = draft.Upload || !string.IsNullOrWhiteSpace(draft.Chart) ? Extract(draft.Chart, true) : ""
            };
        }
        catch
        {
            foreach (var path in created) File.Delete(path);
            foreach (var child in new[] { StemPrefix, "stems/htdemucs_6s", "stems" })
            {
                var subdir = Path.Combine(dir, child);
                if (Directory.Exists(subdir)) Directory.Delete(subdir);
            }
            Directory.Delete(dir);
            throw;
        }
    }

    public void Save(StudioDraft draft, bool auto)
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, Guid.NewGuid().ToString("N") + (auto ? ".auto.json" : ".manual.json"));
        var temp = path + ".pending";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write))
                JsonSerializer.Serialize(stream, draft);
            File.Move(temp, path);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
        if (auto)
            foreach (var old in List().Where(v => v.Auto && v.Path != path).Skip(9)) File.Delete(old.Path);
    }
}
