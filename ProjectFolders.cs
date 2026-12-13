using System.IO;

namespace GH3_Sync;

internal static class ProjectFolders
{
    // A registered project can also be a root and a child of another root.
    // Preserve first-seen order and still inspect children of previously seen roots.
    public static IEnumerable<string> Unique(IEnumerable<string> roots)
    {
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in roots)
        {
            if (!Directory.Exists(root)) continue;
            if (visited.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)))) yield return root;
            string[] children;
            try { children = Directory.GetDirectories(root); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            foreach (var child in children)
                if (visited.Add(Path.GetFullPath(child))) yield return child;
        }
    }

    public static (long Bytes, DateTime Modified) Measure(string folder)
    {
        long bytes = 0;
        var modified = Directory.GetLastWriteTimeUtc(folder);
        try
        {
            foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories))
            {
                bytes += file.Length;
                if (file.LastWriteTimeUtc > modified) modified = file.LastWriteTimeUtc;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return (bytes, modified);
    }
}
