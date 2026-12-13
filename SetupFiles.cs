using System.IO;

namespace GH3_Sync;

internal static class SetupFiles
{
    internal static readonly string[] CompilerFiles =
    [
        "QBDebug/keys.txt", "List Files/Skeletons.txt", "List Files/SongCategories.txt", "MIDI/Sections.txt",
        "Audio/Blank Audio/blankWav.wav", "Audio/Blank Audio/48k128kbps.mp3",
        "ffmpeg.exe", "GH-Toolkit-Core.dll", "Honeycomb-GUI.dll", "FFMpegCore.dll",
        "NAudio.dll", "NAudio.Core.dll", "NAudio.Lame.dll", "Melanchall.DryWetMidi.dll",
        "Newtonsoft.Json.dll", "YamlDotNet.dll", "ICSharpCode.SharpZipLib.dll",
        System.Environment.Is64BitProcess ? "libmp3lame.64.dll" : "libmp3lame.32.dll"
    ];

    internal static bool Present(string path) => File.Exists(path) && new FileInfo(path).Length > 0;

    internal static string[] Missing(string folder) =>
        CompilerFiles.Where(name => string.IsNullOrEmpty(folder) || !Present(Path.Combine(folder, name))).ToArray();

    // Only restore known tools from the application bundle. Never touch the game or saves.
    internal static void Restore(string bundle, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var name in Missing(destination))
        {
            var source = Path.Combine(bundle, name);
            if (!Present(source)) continue;
            var target = Path.Combine(destination, name);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            var temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.Copy(source, temp);
                if (!Present(target)) File.Move(temp, target, true);
            }
            finally { File.Delete(temp); }
        }
    }

    internal static bool HasModel(string ai)
    {
        var hf = System.Environment.GetEnvironmentVariable("HF_HUB_CACHE") ??
            Path.Combine(System.Environment.GetEnvironmentVariable("HF_HOME") ??
                Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile), ".cache", "huggingface"), "hub");
        foreach (var folder in new[] {
            Path.Combine(ai, "models", "hub", "checkpoints"),
            Path.Combine(hf, "models--adefossez--HTDemucs-6s", "snapshots") })
            if (Directory.Exists(folder) && Directory.EnumerateFiles(folder, "5c90dfd2*", SearchOption.AllDirectories)
                .Any(f => (f.EndsWith(".th") || f.EndsWith(".safetensors")) && Present(f))) return true;
        return false;
    }
}
