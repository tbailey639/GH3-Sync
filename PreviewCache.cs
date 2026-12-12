using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace GH3_Sync;

public static class PreviewCache
{
    public static string PathFor(FileInfo input)
    {
        var identity = $"{input.FullName}|{input.Length}|{input.LastWriteTimeUtc.Ticks}";
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        return Path.Combine(Path.GetTempPath(), $"gh3_preview_{hash}.wav");
    }
}
