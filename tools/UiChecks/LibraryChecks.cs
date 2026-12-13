using System.Diagnostics;
using System.IO;
using System.Windows.Media;
using GH3_Sync;
using GH3_Sync.Views;

internal static class LibraryChecks
{
    public static void Run(string? library)
    {
        var root = Directory.CreateTempSubdirectory("gh3-scan-");
        try
        {
            var song = root.CreateSubdirectory("song");
            var nested = song.CreateSubdirectory("nested");
            File.WriteAllText(Path.Combine(nested.FullName, "notes.chart"), "test");
            var folders = ProjectFolders.Unique([root.FullName, song.FullName, song.FullName + "\\"]).ToArray();
            if (folders.Length != 3 || ProjectFolders.Measure(song.FullName).Bytes != 4)
                throw new Exception("Duplicate project or missing nested file");
            var small = new CoverCache(2);
            var image = new DrawingImage();
            small.Add("a", image);
            small.Add("b", image);
            small.TryGetValue("A", out _);
            small.Add("c", image);
            if (small.TryGetValue("b", out _) || !small.TryGetValue("a", out _))
                throw new Exception("Recently used artwork was evicted");
            Console.WriteLine("PASS overlapping roots, nested files and cover eviction");
        }
        finally { root.Delete(true); }

        if (library == null) return;
        var projects = Directory.GetDirectories(library);
        var roots = new[] { library }.Concat(projects).ToArray();
        var unique = ProjectFolders.Unique(roots).Where(d => d != library && projects.Contains(d)).ToArray();
        if (unique.Length != projects.Length) throw new Exception("Project count changed");
        var watch = Stopwatch.StartNew();
        foreach (var path in projects)
            foreach (var file in Directory.GetFiles(path, "*.*", SearchOption.AllDirectories))
            {
                var info = new FileInfo(file);
                _ = info.Length;
                _ = info.LastWriteTimeUtc;
            }
        var previous = watch.Elapsed.TotalMilliseconds;
        watch.Restart();
        foreach (var path in unique) ProjectFolders.Measure(path);
        Console.WriteLine($"PASS {unique.Length} project size scans, previous {previous:F1} ms, streaming {watch.Elapsed.TotalMilliseconds:F1} ms");
        var covers = unique.SelectMany(d => Directory.GetFiles(d))
            .Where(p => Path.GetExtension(p).ToLowerInvariant() is ".jpg" or ".png" or ".jpeg").ToArray();
        var cache = new CoverCache();
        foreach (var pass in new[] { "cold", "warm" })
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            watch.Restart();
            foreach (var path in covers)
                foreach (int size in new[] { 88, 300 }) cache.Load(path, size);
            Console.WriteLine($"PASS {covers.Length} covers at two sizes, {pass} {watch.Elapsed.TotalMilliseconds:F1} ms, {GC.GetAllocatedBytesForCurrentThread() - before:N0} managed bytes allocated");
        }
    }
}
