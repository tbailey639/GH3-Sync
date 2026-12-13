using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using Microsoft.Win32;

namespace GH3_Sync;

public static class GpuAccelerationService
{
    public static string GpuName { get; private set; } = "Detecting GPU...";
    public static string GpuDriverVersion { get; private set; } = "";
    public static int GpuMemoryMb { get; private set; } = 0;
    public static bool IsCudaAvailable { get; private set; } = false;
    public static bool IsNvidia { get; private set; } = false;
    public static int WpfRenderTier { get; private set; } = -1;
    private static bool _initialized = false;

    public static void ApplyRenderMode(bool enableGpu)
    {
        try
        {
            System.Windows.Media.RenderOptions.ProcessRenderMode = enableGpu
                ? System.Windows.Interop.RenderMode.Default
                : System.Windows.Interop.RenderMode.SoftwareOnly;
        }
        catch { }
    }

    public static void Initialize(SyncLogger? logger = null)
    {
        if (_initialized) return;
        _initialized = true;

        try
        {
            // 1. Check WPF Direct3D Hardware Rendering Tier
            if (OperatingSystem.IsWindows())
            {
                int tierValue = (RenderCapability.Tier >> 16);
                WpfRenderTier = tierValue;
            }
        }
        catch { }

        // 2. Query GPU via nvidia-smi first (fastest and most accurate for CUDA)
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "nvidia-smi",
                Arguments = "--query-gpu=name,driver_version,memory.total --format=csv,noheader",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi);
            if (proc != null)
            {
                var reading = proc.StandardOutput.ReadToEndAsync();
                if (!proc.WaitForExit(5000)) proc.Kill();
                var output = reading.GetAwaiter().GetResult().Trim().Split('\n')[0];

                if (proc.ExitCode == 0 && !string.IsNullOrWhiteSpace(output))
                {
                    // Format: NVIDIA GeForce RTX 5070, 621.14, 12227 MiB
                    var parts = output.Split(',');
                    if (parts.Length >= 1) GpuName = parts[0].Trim();
                    if (parts.Length >= 2) GpuDriverVersion = parts[1].Trim();
                    if (parts.Length >= 3)
                    {
                        var memPart = parts[2].Trim().Replace("MiB", "", StringComparison.OrdinalIgnoreCase).Trim();
                        if (int.TryParse(memPart, out var mb)) GpuMemoryMb = mb;
                    }

                    IsNvidia = true;
                    logger?.LogInfo($"[GPU ACCELERATION] Detected {GpuName} (Driver {GpuDriverVersion}, {GpuMemoryMb} MB VRAM). WPF Tier {WpfRenderTier}.");
                    return;
                }
            }
        }
        catch { }

        // 3. Registry fallback for AMD Radeon / Intel Arc
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}\0000");
            if (key != null)
            {
                var desc = key.GetValue("DriverDesc") as string;
                var ver = key.GetValue("DriverVersion") as string;
                if (!string.IsNullOrWhiteSpace(desc))
                {
                    GpuName = desc.Trim();
                    GpuDriverVersion = ver ?? "";
                    IsNvidia = GpuName.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase);
                    logger?.LogInfo($"[GPU ACCELERATION] Detected display adapter {GpuName} (WPF Hardware Tier {WpfRenderTier}).");
                    return;
                }
            }
        }
        catch { }

        GpuName = "Universal Direct3D Display Adapter";
        logger?.LogInfo($"[GPU ACCELERATION] Standard display adapter active. WPF Tier {WpfRenderTier}.");
    }

    private static readonly object ProbeLock = new();
    private static string? _testedPython;
    internal static CudaIssue Issue { get; private set; }
    public static string ProbeResult { get; private set; } = "CUDA not tested";

    public static bool VerifyPyTorchCudaSupport(string? pythonExe = null, bool forceRecheck = false)
    {
        lock (ProbeLock)
        {
            pythonExe ??= DemucsService.FindPythonOrDemucsExecutable();
            if (!forceRecheck && IsCudaAvailable && _testedPython == pythonExe && File.Exists(pythonExe))
                return true;

            _testedPython = pythonExe;
            Issue = CudaIssue.Runtime;
            IsCudaAvailable = false;
            if (!File.Exists(pythonExe))
                return Failed("Python missing. Install the stem tools under Tools & Stems.");
            if (!Path.GetFileName(pythonExe).Equals("python.exe", StringComparison.OrdinalIgnoreCase))
                return Failed("Standalone Demucs found. CUDA verification requires the Python stem tools.");

            try
            {
                var psi = new ProcessStartInfo(pythonExe)
                {
                    UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardOutput = true, RedirectStandardError = true
                };
                psi.ArgumentList.Add("-B");
                psi.ArgumentList.Add("-c");
                psi.ArgumentList.Add("""
                    import torch, torchaudio, demucs
                    if torch.version.cuda is None:
                        print('CPU_ONLY')
                    else:
                        x = torch.ones(1, device='cuda')
                        if x.sum().item() == 1:
                            print('CUDA_OK ' + torch.cuda.get_device_name(0) + ' / PyTorch ' + str(torch.__version__))
                    """);
                using var process = Process.Start(psi);
                if (process == null) return Failed("Could not start the stem tools.");
                var output = process.StandardOutput.ReadToEndAsync();
                var error = process.StandardError.ReadToEndAsync();
                if (!process.WaitForExit(30000))
                {
                    process.Kill();
                    return Failed("PyTorch timed out after 30 seconds. Run Check GPU again.");
                }
                var lines = output.GetAwaiter().GetResult().Split('\n', StringSplitOptions.TrimEntries);
                string? success = lines.FirstOrDefault(line => line.StartsWith("CUDA_OK "));
                if (process.ExitCode == 0 && success != null)
                {
                    Issue = CudaIssue.None;
                    ProbeResult = "CUDA calculation passed • " + success[8..];
                    return IsCudaAvailable = true;
                }
                if (lines.Contains("CPU_ONLY")) return Failed("PyTorch is installed without CUDA. Demucs will use the CPU.", CudaIssue.CpuBuild);
                string detail = error.GetAwaiter().GetResult().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? "No diagnostic output";
                if (detail.Contains("ModuleNotFoundError") || detail.Contains("ImportError"))
                    return Failed("PyTorch, TorchAudio or Demucs could not load. Repair stem tools in Tools & Stems.", CudaIssue.MissingPackages);
                return Failed("CUDA check failed • " + detail[..Math.Min(detail.Length, 200)]);
            }
            catch (Exception ex) { return Failed("GPU check failed • " + ex.Message); }
        }

        static bool Failed(string message, CudaIssue issue = CudaIssue.Runtime)
        {
            Issue = issue;
            ProbeResult = message;
            return false;
        }
    }

    public static string GetDemucsDeviceArgs(string? pythonExe = null)
    {
        bool gpuEnabled = AppConfig.Current.StemSeparationGpuEnabled;
        if (gpuEnabled && VerifyPyTorchCudaSupport(pythonExe))
        {
            return "-d cuda";
        }
        return "-d cpu";
    }

    public static string GetStatusBadge()
    {
        WpfRenderTier = RenderCapability.Tier >> 16;
        if (System.Windows.Media.RenderOptions.ProcessRenderMode == System.Windows.Interop.RenderMode.SoftwareOnly)
            return "Software rendering forced";
        return WpfRenderTier == 0 ? "Software rendering • WPF tier 0" :
            $"WPF tier {WpfRenderTier} • hardware rendering available";
    }

    public static string ComputeStatus => StemDevicePolicy.Describe(AppConfig.Current.StemSeparationGpuEnabled,
        IsNvidia || DemucsService.DetectNvidiaGpu(), Issue, ProbeResult);
}
