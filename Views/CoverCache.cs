using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace GH3_Sync.Views;

internal sealed class CoverCache(int capacity = 300)
{
    private readonly LinkedList<string> recent = new();
    private readonly Dictionary<string, (LinkedListNode<string> Node, ImageSource Image)> entries =
        new(StringComparer.OrdinalIgnoreCase);

    public void Clear()
    {
        lock (entries)
        {
            entries.Clear();
            recent.Clear();
        }
    }

    public bool TryGetValue(string key, out ImageSource? value)
    {
        lock (entries)
        {
            value = null;
            if (!entries.TryGetValue(key, out var entry)) return false;
            recent.Remove(entry.Node);
            recent.AddFirst(entry.Node);
            value = entry.Image;
            return true;
        }
    }

    public ImageSource Add(string key, ImageSource value)
    {
        lock (entries)
        {
            if (entries.TryGetValue(key, out var existing)) return existing.Image;
            entries.Add(key, (recent.AddFirst(key), value));
            if (entries.Count > capacity)
            {
                entries.Remove(recent.Last!.Value);
                recent.RemoveLast();
            }
            return value;
        }
    }

    public ImageSource Load(string path, int width)
    {
        var info = new FileInfo(path);
        var key = $"{width}|{info.FullName}|{info.LastWriteTimeUtc.Ticks}|{info.Length}";
        if (TryGetValue(key, out var cached)) return cached!;
        // Decode outside the lock. Stream loading also avoids stale WPF URI cache entries.
        using var input = File.OpenRead(path);
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.DecodePixelWidth = width;
        bitmap.StreamSource = input;
        bitmap.EndInit();
        bitmap.Freeze();
        return Add(key, bitmap);
    }
}
