using System.IO;
using System.Windows;
using WpfBox = System.Windows.MessageBox;

namespace GH3_Sync.Views;

public partial class MainWindow
{
    private sealed record SetupReport(string Compiler, string[] Tools, List<string> StemIssues,
        List<string> Manual, string Compute)
    {
        public bool Clean => Tools.Length + StemIssues.Count + Manual.Count == 0;
        public string Summary => string.Join("\n", (Tools.Length == 0 ? Array.Empty<string>() :
            new[] { "Compiler files missing or empty • " + string.Join(", ", Tools) })
            .Concat(StemIssues).Concat(Manual));
    }

    private bool _checkingSetup;
    private SetupReport? _lastScan;

    private static SetupReport InspectSetup(string game, bool useGpu, bool explicitCheck)
    {
        var compiler = HoneycombCompilerService.FindHoneycombDirectory();
        var missing = SetupFiles.Missing(compiler);
        var manual = new List<string>();
        if (!string.IsNullOrWhiteSpace(game) && (!SetupFiles.Present(Path.Combine(game, "GH3.exe")) ||
            !Directory.Exists(Path.Combine(game, "DATA"))))
            manual.Add("Game files missing. Check the installation folder in General & Paths or repair the game separately.");
        var ai = DemucsService.AiToolsRoot;
        var issues = new List<string>();
        string compute = "Optional stem tools not installed";
        if (Directory.Exists(Path.Combine(ai, "python")) || File.Exists(Path.Combine(ai, ".ai_ready_v1")))
        {
            var py = Path.Combine(ai, "python");
            var packages = Path.Combine(py, "Lib", "site-packages");
            if (!SetupFiles.Present(Path.Combine(py, "python.exe"))) issues.Add("Portable Python is missing.");
            foreach (var module in new[] { "torch", "torch/testing", "torchaudio", "demucs", "basic_pitch", "onnxruntime", "numpy" })
                if (!SetupFiles.Present(Path.Combine(packages, module, "__init__.py")))
                    issues.Add($"Missing Python module • {module}");
            if (!SetupFiles.HasModel(ai)) issues.Add("Six-stem model missing from the local cache.");
            compute = "Demucs • CPU selected";
            bool nvidia = useGpu && DemucsService.ConfirmNvidiaAsync().GetAwaiter().GetResult();
            if (useGpu && (nvidia || explicitCheck) && File.Exists(Path.Combine(py, "python.exe")))
            {
                bool cuda = GpuAccelerationService.VerifyPyTorchCudaSupport(forceRecheck: true);
                compute = StemDevicePolicy.Describe(true, nvidia, GpuAccelerationService.Issue, GpuAccelerationService.ProbeResult);
                if (!cuda && nvidia)
                {
                    if (StemDevicePolicy.NeedsRepair(true, true, GpuAccelerationService.Issue))
                        issues.Add("Use Fix files to reinstall PyTorch and TorchAudio for NVIDIA CUDA.");
                    else manual.Add("Check the NVIDIA driver and run Check GPU again. CPU fallback is available.");
                }
            }
            else if (issues.Count > 0) compute = "Stem tools incomplete";
            else if (useGpu) compute = "Demucs • CPU fallback, no NVIDIA adapter detected";
        }
        else if (explicitCheck && useGpu && DemucsService.FindPythonOrDemucsExecutable() is { } legacy)
        {
            GpuAccelerationService.VerifyPyTorchCudaSupport(legacy, forceRecheck: true);
            compute = GpuAccelerationService.ProbeResult;
        }
        return new(compiler, missing, issues, manual, compute);
    }

    private void ScanSetup_Click(object sender, RoutedEventArgs e) => _ = ScanSetupAsync(false);
    private void HideSetupAlert_Click(object sender, RoutedEventArgs e) => FileAlert.Visibility = Visibility.Collapsed;
    private void RepairSetup_Click(object sender, RoutedEventArgs e) => _ = ScanSetupAsync(true);

    private async Task ScanSetupAsync(bool repair, bool explicitCheck = false)
    {
        if (_checkingSetup) return;
        _checkingSetup = true;
        CheckGpu.IsEnabled = GpuRepair.IsEnabled = false;
        ScanSetup.IsEnabled = RepairSetup.IsEnabled = AlertFix.IsEnabled = false;
        try
        {
            if (repair && _lastScan is { } previous)
            {
                bool stems = previous.StemIssues.Count > 0;
                var message = previous.Summary + "\n\nRestore missing compiler files from the app bundle?" +
                    (stems ? "\nStem repair will also reinstall Python packages and may download several GB from external providers." : "") +
                    "\nGame files and saves will stay untouched.";
                if (WpfBox.Show(this, message, "Confirm file repair", MessageBoxButton.YesNo,
                    MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
                FileAlert.Visibility = Visibility.Collapsed;
                FileScanResult.Text = "Restoring files…";
                if (previous.Tools.Length > 0)
                {
                    var target = string.IsNullOrEmpty(previous.Compiler) ?
                        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "GH3-Sync", "tools", "compiler") : previous.Compiler;
                    await Task.Run(() => SetupFiles.Restore(Path.Combine(AppContext.BaseDirectory, "tools", "compiler"), target));
                }
                if (stems)
                {
                    var progress = new Progress<string>(s => FileScanResult.Text = s);
                    var (ok, reason) = await _demucs.InstallAiEngineAsync((percent, step) =>
                        ((IProgress<string>)progress).Report($"{percent}%  {step}"), repairPackages: true);
                    RefreshToolsAndAiStatus();
                    if (!ok) throw new IOException(reason);
                }
            }
            FileScanResult.Text = "Checking local files and hardware…";
            var game = _gh3.GamePath;
            var useGpu = AppConfig.Current.StemSeparationGpuEnabled;
            var result = await Task.Run(() => InspectSetup(game, useGpu, explicitCheck));
            _lastScan = result;
            GpuRepair.Visibility = result.StemIssues.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            RefreshGpuTelemetryDisplay();
            SettingsGpuStatusLabel.Text = $"{GpuAccelerationService.GetStatusBadge()}\n{result.Compute}" +
                (result.StemIssues.Count > 0 ? "\n" + string.Join("\n", result.StemIssues) : "");
            string title = result.Clean ? (repair ? "Repair succeeded" : "Required checks passed") :
                (repair ? "Repair incomplete" : "Setup needs attention");
            FileScanResult.Text = $"{title}  •  {Environment.ProcessorCount} logical processors  •  {System.Runtime.InteropServices.RuntimeInformation.OSArchitecture}\n" +
                $"{GpuAccelerationService.GpuName}  •  {GpuAccelerationService.GetStatusBadge()}\n{result.Compute}" +
                (result.Clean ? "" : "\n" + result.Summary);
            RepairSetup.Visibility = AlertFix.Visibility = result.Tools.Length + result.StemIssues.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            FileAlertText.Text = result.Summary;
            FileAlert.Visibility = result.Clean ? Visibility.Collapsed : Visibility.Visible;
            if (repair) WpfBox.Show(this, result.Clean ? "Files restored and rechecked." : result.Summary +
                (result.Tools.Length > 0 ? "\nMissing bundle files require reinstalling GH3-Sync." : ""), title,
                MessageBoxButton.OK, result.Clean ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }
        catch (Exception ex)
        {
            SettingsGpuStatusLabel.Text = "Check failed • " + ex.Message;
            FileScanResult.Text = (repair ? "Repair failed • " : "Scan failed • ") + ex.Message;
            FileAlertText.Text = FileScanResult.Text;
            FileAlert.Visibility = Visibility.Visible;
            if (repair) WpfBox.Show(this, FileScanResult.Text, "Repair failed", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _checkingSetup = false;
            CheckGpu.IsEnabled = GpuRepair.IsEnabled = true;
            ScanSetup.IsEnabled = RepairSetup.IsEnabled = AlertFix.IsEnabled = true;
        }
    }
}
