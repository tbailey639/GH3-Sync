using System.Net.Http;
using System.Net.Http.Json;
using System.Windows;

namespace GH3_Sync.Views;

public partial class MainWindow
{
    private readonly LobbyReadiness _ready = new();
    private long _countdownRevision = -1;

    private void ResetReadiness()
    {
        _ready.Select("");
        UpdateLobbyReadyUi();
    }

    private string SelectReadyPeer()
    {
        var code = GetActivePeerFriendCode();
        var peer = string.IsNullOrWhiteSpace(code) ? "" : SignalingRelayService.NormalizeCode(code);
        if (_ready.Peer != peer)
        {
            _ready.Select(peer);
            UpdateLobbyReadyUi();
        }
        return peer;
    }

    private async Task StartSynchronizedCountdownAsync()
    {
        if (!_ready.CanLaunch || _countdownRevision == _ready.Revision) return;
        var revision = _countdownRevision = _ready.Revision;
        try
        {
            bool StillInLobby() => IsLoaded && !_isLastPeerOfflineCatalog &&
                _ready.Peer == SignalingRelayService.NormalizeCode(GetActivePeerFriendCode());
            void Display(int beat)
            {
                StageCountdownOverlay.Visibility = Visibility.Visible;
                StageCountdownNumber.Text = beat == 0 ? "🎸" : beat.ToString();
                StageCountdownSub.Text = beat switch
                {
                    3 => "GET READY...", 2 => "SET...", 1 => "ALMOST THERE...", _ => "ROCK ON!"
                };
                if (beat == 0) AudioWaveformAndSfxService.PlayCompilePowerChord();
                else AudioWaveformAndSfxService.PlayMetronomeClick();
            }
            if (!await _ready.CountDownAsync(revision, StillInLobby, Display, Task.Delay)) return;
            if (!_ready.CanLaunch || revision != _ready.Revision || !StillInLobby()) return;
            ResetReadiness();
            LaunchGh3(skipAudioAlert: true);
        }
        catch (Exception ex)
        {
            _logger.LogWarn($"[COUNTDOWN] Exception during countdown: {ex.Message}");
            if (revision == _ready.Revision) ResetReadiness();
        }
        finally
        {
            if (_countdownRevision == revision) StageCountdownOverlay.Visibility = Visibility.Collapsed;
        }
    }

    private void CancelCountdown_Click(object sender, RoutedEventArgs e) => CancelCountdown();

    private void CancelCountdown()
    {
        if (!_ready.CanLaunch || _countdownRevision != _ready.Revision) return;
        SetLobbyReady(false);
    }

    private void LobbyReadyBtn_Click(object sender, RoutedEventArgs e) => SetLobbyReady(!_ready.Local);

    private async void SetLobbyReady(bool ready)
    {
        var peer = SelectReadyPeer();
        var me = SignalingRelayService.NormalizeCode(AppConfig.Current.FriendCode);
        if (peer.Length == 0 || peer == me || _isLastPeerOfflineCatalog)
        {
            ShowStageToast("Choose a live friend", "Compare songs with your friend before readying up.");
            return;
        }
        if (!ready && !_ready.Local) return;
        long stamp = _ready.SetLocal(ready, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        UpdateLobbyReadyUi();
        bool Current() => _ready.Peer == peer && _ready.Sent == stamp;
        var address = PeerAddressBox.Text.Trim();
        try
        {
            if (!address.StartsWith("relay://", StringComparison.OrdinalIgnoreCase) &&
                SecurityService.ValidatePeerUrl(address, out var direct, out _))
            {
                try
                {
                    using var client = new HttpClient(SignalingRelayService.CreateFastIPv4Handler())
                        { Timeout = TimeSpan.FromSeconds(2) };
                    using var response = await client.PostAsJsonAsync($"{direct.TrimEnd('/')}/api/lobby/ready",
                        new { senderCode = me, toCode = peer, isReady = ready, readyStamp = stamp });
                    if (response.IsSuccessStatusCode)
                    {
                        ConfirmReadiness(peer, stamp);
                        return;
                    }
                }
                catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
                {
                    _logger.LogWarn("[LOBBY] Direct ready unavailable. Trying signaling once.");
                }
            }
            if (!Current()) return;
            if (FriendService.SignalingRelay is { } relay &&
                await relay.SendLobbyReadyPacketAsync(peer, me, ready, stamp))
            {
                if (!ready || !Current() || _ready.Delivered) return;
                await Task.Delay(TimeSpan.FromSeconds(10));
                if (!Current() || _ready.Delivered) return;
            }
        }
        catch (Exception ex) { _logger.LogWarn($"[LOBBY] Ready send failed: {ex.Message}"); }
        if (!Current()) return;
        _ready.SetLocal(false, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        UpdateLobbyReadyUi();
        _logger.LogWarn("[LOBBY] Ready update was not confirmed.");
        ShowStageToast("Ready update unconfirmed", "Check both players have the updated build and compare again.", "#F59E0B");
    }

    private void ConfirmReadiness(string peer, long stamp)
    {
        if (!_ready.Confirm(peer, stamp)) return;
        _logger.LogInfo("[LOBBY] Ready delivery confirmed.");
        UpdateLobbyReadyUi();
        _ = StartSynchronizedCountdownAsync();
    }

    private bool ReceiveReadiness(string peer, bool ready, long stamp, bool viaRelay)
    {
        if (peer != SelectReadyPeer() || _isLastPeerOfflineCatalog) return false;
        bool changed = _ready.Remote != ready;
        bool accepted = _ready.Receive(peer, ready, stamp, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        if (ready && viaRelay && _ready.TakeReceipt(peer, stamp) && FriendService.SignalingRelay is { } relay)
            _ = relay.SendReadyReceiptAsync(peer, stamp);
        if (!accepted) return false;
        if (!changed) return true;
        _logger.LogInfo($"[LOBBY] Peer ready={ready} via {(viaRelay ? "relay" : "direct")}.");
        UpdateLobbyReadyUi();
        ShowStageToast(ready ? "Friend ready" : "Friend waiting",
            ready ? "Your friend is ready to play." : "Your friend canceled Ready.");
        if (ready) AudioWaveformAndSfxService.PlayStarPowerChime();
        _ = StartSynchronizedCountdownAsync();
        return true;
    }
}
