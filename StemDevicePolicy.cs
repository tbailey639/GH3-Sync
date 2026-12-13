namespace GH3_Sync;

internal enum CudaIssue { None, CpuBuild, MissingPackages, Runtime }

internal static class StemDevicePolicy
{
    public static bool NeedsRepair(bool enabled, bool nvidia, CudaIssue issue) =>
        enabled && nvidia && issue is CudaIssue.CpuBuild or CudaIssue.MissingPackages;

    public static string Describe(bool enabled, bool nvidia, CudaIssue issue, string result)
    {
        if (!enabled) return "Demucs • CPU selected. Enable CUDA and save settings to use an NVIDIA GPU.";
        if (issue == CudaIssue.CpuBuild && !nvidia)
            return "Demucs • CPU mode. No NVIDIA adapter detected. CPU-only PyTorch is expected on this setup.";
        if (NeedsRepair(enabled, nvidia, issue))
            return result + " Select Fix files to repair the stem tools and recheck CUDA.";
        return result;
    }

    public static string PackageArguments(bool nvidia, bool reinstall)
    {
        var index = nvidia ? "cu128" : "cpu";
        return $"-m pip install --no-warn-script-location torch torchaudio --index-url https://download.pytorch.org/whl/{index}" +
            (reinstall ? " --force-reinstall" : "");
    }
}
