using System.Windows.Threading;

namespace GH3_Sync;

// Exercise the actual HUD without starting game detection, network services or disk logs.
internal sealed class AppConfig
{
    public static AppConfig Current { get; } = new();
    public string InGameOverlaySize => "Medium";
    public string InGameOverlayCorner => "TopRight";
    public double InGameOverlayOpacity => .95;
    public bool P2pOnlineEnabled => true;
    public bool EnableInGameOverlay => false;
}

internal enum SyncState { Ready, Syncing, Failed }
internal record OverlayStatus(SyncState State, int ProgressPercent);
public sealed class SyncLogger
{
    internal OverlayStatus CurrentStatus => new(SyncState.Ready, 0);
    internal event Action<OverlayStatus>? StatusChanged;
    internal event Action<string>? PeerActivityPulsed;
    internal bool HasSubscribers => StatusChanged != null || PeerActivityPulsed != null;
    internal void Pulse()
    {
        StatusChanged?.Invoke(CurrentStatus);
        PeerActivityPulsed?.Invoke("fixture");
    }
    internal void LogInfo(string text) { }
    internal void LogError(string text, Exception ex) => throw new Exception(text, ex);
}

internal static class OverlayChecks
{
    internal static void Verify()
    {
        var logger = new SyncLogger();
        var hud = new GuitarHudWindow(logger);
        if (!hud.TimersRunning || !logger.HasSubscribers) throw new Exception("HUD did not start");
        logger.Pulse();
        hud.Close();
        logger.Pulse();
        hud.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        if (hud.TimersRunning || logger.HasSubscribers || hud.IsVisible)
            throw new Exception("Closed HUD retained timers or subscriptions");
        Console.WriteLine("PASS closing HUD releases both timers and ignores queued updates");
    }
}
