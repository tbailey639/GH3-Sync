using System.IO;
using System.Reflection;

namespace GH3_Sync;

internal static class InstalledPreview
{
    // Honeycomb writes four MP3 streams in an FSB3 bank. The fourth is the menu mix.
    internal static ArraySegment<byte> MenuMix(byte[] bank)
    {
        if (bank.Length < 24 || !bank.AsSpan(0, 4).SequenceEqual("FSB3"u8) ||
            BitConverter.ToInt32(bank, 4) != 4) return default;
        int header = 24;
        long data = 24L + BitConverter.ToInt32(bank, 8);
        long offset = data;
        if (data < 24 || data > bank.Length) return default;
        for (int i = 0; i < 4; i++)
        {
            if (header + 40 > data) return default;
            int size = BitConverter.ToUInt16(bank, header);
            int bytes = BitConverter.ToInt32(bank, header + 36);
            if (size < 40 || header + size > data || bytes < 0 || offset + bytes > bank.Length) return default;
            if (i == 3) return new ArraySegment<byte>(bank, (int)offset, bytes);
            offset += bytes;
            header += size;
        }
        return default;
    }

    public static bool Extract(string music, string songId, string compiler, string destination, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(songId) || songId.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return false;
        var path = Path.Combine(music, songId + ".fsb.xen");
        if (!File.Exists(path) || new FileInfo(path).Length > 256L * 1024 * 1024) return false;
        token.ThrowIfCancellationRequested();
        var core = Assembly.LoadFrom(Path.Combine(compiler, "GH-Toolkit-Core.dll"));
        var decode = core.GetType("GH_Toolkit_Core.Audio.EncryptDecrypt")?.GetMethod("DecryptFromFilePath", [typeof(string)]);
        if (decode?.Invoke(null, [path]) is not byte[] bank) return false;
        token.ThrowIfCancellationRequested();
        var mix = MenuMix(bank);
        if (mix.Count == 0) return false;
        using var file = new FileStream(destination, FileMode.CreateNew, FileAccess.Write);
        file.Write(mix.AsSpan());
        return true;
    }
}
