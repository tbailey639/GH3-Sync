using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;

namespace GH3_Sync;

public class OpenSpyReadinessReport
{
    public bool HostsConfigured { get; set; }
    public bool OpenSpyReachable { get; set; }
    public string OpenSpyResolvedIp { get; set; } = "";
    public bool MeshVpnActive { get; set; }
    public string MeshLabel { get; set; } = "None";
    public bool UpnpUdpMapped { get; set; }
    public string WorkerRelayStatus { get; set; } = "Standby";
    public string Summary { get; set; } = "";
}

/// <summary>
/// Manages Guitar Hero III PC in-game online multiplayer readiness:
/// - Redirects legacy defunct *.gamespy.com domains to live OpenSpy master servers via Windows hosts markers
/// - Verifies OpenSpy DNS / master server reachability, Mesh VPN (Tailscale/ZeroTier), and UDP GameSpy ports
/// - Ensures pre-launch song/slot readiness checks with connected P2P peers
/// </summary>
public class OpenSpyService
{
    private const string StartMarker = "# >>> GH3-SYNC OPENSPY START";
    private const string EndMarker = "# <<< GH3-SYNC OPENSPY END";
    public const string OpenSpyHostDomain = "openspy.net";

    public static readonly string[] GameSpyDomains =
    {
        "motd.gamespy.com",
        "peerchat.gamespy.com",
        "master.gamespy.com",
        "master0.gamespy.com",
        "available.gamespy.com",
        "natneg1.gamespy.com",
        "natneg2.gamespy.com",
        "natneg3.gamespy.com",
        "gpcm.gamespy.com",
        "gpsp.gamespy.com",
        "gamestats.gamespy.com",
        "sake.gamespy.com",
        "gh3.ms19.gamespy.com",
        "gh3pc.available.gamespy.com",
        "gh3pc.master.gamespy.com"
    };

    public static string HostsFilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.System),
        "drivers", "etc", "hosts");

    public static bool IsOpenSpyHostsConfigured()
    {
        try
        {
            if (!File.Exists(HostsFilePath)) return false;
            var content = File.ReadAllText(HostsFilePath);
            return content.Contains(StartMarker, StringComparison.Ordinal) &&
                   content.Contains("gh3pc.master.gamespy.com", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public async Task<OpenSpyReadinessReport> ProbeReadinessAsync(
        NatPortMappingService? nat = null,
        TunnelAndMeshService? mesh = null,
        SignalingRelayService? signaling = null)
    {
        var report = new OpenSpyReadinessReport
        {
            HostsConfigured = IsOpenSpyHostsConfigured(),
            UpnpUdpMapped = nat?.AreGameSpyUdpPortsMapped == true,
            WorkerRelayStatus = !string.IsNullOrWhiteSpace(AppConfig.Current.WorkerRelayUrl)
                ? (signaling?.IsWorkerWebSocketConnected == true ? "Connected (WS + Relay)" : "Configured (Connecting)")
                : "P2P Direct / Signaling"
        };

        var meshes = mesh?.DetectMeshInterfaces() ?? new List<MeshInterfaceInfo>();
        if (meshes.Count > 0)
        {
            report.MeshVpnActive = true;
            report.MeshLabel = $"{meshes[0].Provider} ({meshes[0].IpAddress})";
        }

        try
        {
            var entry = await Dns.GetHostAddressesAsync(OpenSpyHostDomain);
            var ipv4 = entry.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
            if (ipv4 != null)
            {
                report.OpenSpyResolvedIp = ipv4.ToString();
                // Quick TCP check to openspy IRC/peerchat port 6667 or gpcm 29900 (2s max)
                using var tcp = new TcpClient();
                var connectTask = tcp.ConnectAsync(ipv4, 29900);
                if (await Task.WhenAny(connectTask, Task.Delay(2000)) == connectTask && tcp.Connected)
                    report.OpenSpyReachable = true;
            }
        }
        catch { }

        report.Summary = report.HostsConfigured
            ? (report.OpenSpyReachable
                ? $"OpenSpy Active ({report.OpenSpyResolvedIp})"
                : $"OpenSpy Hosts Ready (DNS: {(string.IsNullOrEmpty(report.OpenSpyResolvedIp) ? "offline" : report.OpenSpyResolvedIp)})")
            : "OpenSpy Not Configured (Click Setup OpenSpy for In-Game GH3 Online)";

        return report;
    }

    public async Task<(bool Ok, string Message)> EnableOpenSpyHostsAsync()
    {
        try
        {
            var entry = await Dns.GetHostAddressesAsync(OpenSpyHostDomain);
            var ipv4 = entry.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)?.ToString();
            if (string.IsNullOrEmpty(ipv4))
                return (false, $"Could not resolve {OpenSpyHostDomain} DNS. Check Internet connection.");

            var existing = File.Exists(HostsFilePath) ? File.ReadAllText(HostsFilePath) : "";
            var cleaned = StripOpenSpyBlock(existing);

            var sb = new StringBuilder(cleaned.TrimEnd());
            if (sb.Length > 0) sb.AppendLine();
            sb.AppendLine();
            sb.AppendLine(StartMarker);
            sb.AppendLine($"# Managed by GH3-Sync — redirects defunct GameSpy hosts to OpenSpy ({ipv4})");
            foreach (var domain in GameSpyDomains)
                sb.AppendLine($"{ipv4} {domain}");
            sb.AppendLine(EndMarker);

            var finalText = sb.ToString();
            return await WriteHostsSafelyAsync(finalText, $"Enabled OpenSpy hosts redirect to {ipv4} ({GameSpyDomains.Length} domains).");
        }
        catch (Exception ex)
        {
            return (false, $"OpenSpy setup failed: {ex.Message}");
        }
    }

    public async Task<(bool Ok, string Message)> DisableOpenSpyHostsAsync()
    {
        try
        {
            if (!File.Exists(HostsFilePath))
                return (true, "OpenSpy entries were not present in Windows hosts file.");

            var existing = File.ReadAllText(HostsFilePath);
            var cleaned = StripOpenSpyBlock(existing).TrimEnd() + Environment.NewLine;
            return await WriteHostsSafelyAsync(cleaned, "Restored original Windows hosts file (removed OpenSpy entries).");
        }
        catch (Exception ex)
        {
            return (false, $"Failed to restore hosts file: {ex.Message}");
        }
    }

    public static string StripOpenSpyBlock(string content)
    {
        if (string.IsNullOrEmpty(content)) return "";
        var lines = content.Replace("\r\n", "\n").Split('\n');
        var outLines = new List<string>(lines.Length);
        bool inBlock = false;
        foreach (var line in lines)
        {
            if (line.Trim().Equals(StartMarker, StringComparison.Ordinal))
            {
                inBlock = true;
                continue;
            }
            if (line.Trim().Equals(EndMarker, StringComparison.Ordinal))
            {
                inBlock = false;
                continue;
            }
            if (!inBlock) outLines.Add(line);
        }
        return string.Join(Environment.NewLine, outLines);
    }

    private static async Task<(bool Ok, string Message)> WriteHostsSafelyAsync(string newContent, string successMsg)
    {
        try
        {
            await File.WriteAllTextAsync(HostsFilePath, newContent, Encoding.ASCII);
            FlushDns();
            return (true, successMsg);
        }
        catch (UnauthorizedAccessException)
        {
            // Prompt UAC elevation cleanly ONLY on user click to update protected System32\drivers\etc\hosts
            var tempHosts = Path.Combine(Path.GetTempPath(), $"gh3sync_hosts_{Guid.NewGuid():N}.txt");
            await File.WriteAllTextAsync(tempHosts, newContent, Encoding.ASCII);
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = $"-NoProfile -WindowStyle Hidden -Command \"Copy-Item -LiteralPath '{tempHosts}' -Destination '{HostsFilePath}' -Force; ipconfig /flushdns | Out-Null\"",
                    UseShellExecute = true,
                    Verb = "runas"
                };
                using var proc = Process.Start(psi);
                if (proc == null) return (false, "Could not launch administrator prompt for hosts file update.");
                await proc.WaitForExitAsync();
                if (proc.ExitCode == 0)
                    return (true, successMsg);
                return (false, "Administrator permission is needed to update the Windows hosts file for OpenSpy.");
            }
            catch (Exception uacEx)
            {
                return (false, $"Windows hosts update cancelled or blocked: {uacEx.Message}");
            }
            finally
            {
                try { if (File.Exists(tempHosts)) File.Delete(tempHosts); } catch { }
            }
        }
    }

    private static void FlushDns()
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = "ipconfig",
                Arguments = "/flushdns",
                UseShellExecute = false,
                CreateNoWindow = true
            });
            p?.WaitForExit(3000);
        }
        catch { }
    }
}
