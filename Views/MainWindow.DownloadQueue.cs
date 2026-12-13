namespace GH3_Sync.Views;

public partial class MainWindow
{
    private readonly DownloadQueue _downloadQueue = new();

    private async Task ProcessPendingQueuedDownloadsForPeerAsync(string friendCode, OfflineQueuedSong? requested = null, bool retryPeer = false)
    {
        if (_syncingLobby || _comparing)
        {
            if (requested != null || retryPeer) ShowStageToast("Queue waiting", "Finish the current lobby action first.");
            return;
        }
        var normCode = SignalingRelayService.NormalizeCode(friendCode);
        var batch = _downloadQueue.Start(AppConfig.Current.QueuedSongDownloads, normCode, QueuePolicy,
            requested, retryPeer, DateTimeOffset.UtcNow);
        if (batch == null) return;

        try
        {
            var fr = AppConfig.Current.Friends.FirstOrDefault(f => f.FriendCode.Equals(normCode, StringComparison.OrdinalIgnoreCase));
            if (fr == null || !fr.IsTrusted)
            {
                batch.Unavailable(AppConfig.Current.QueuedSongDownloads, DateTimeOffset.UtcNow, QueueIssue.Trust);
                _logger.LogWarn("[QUEUE] Waiting for a trusted friendship. No download attempted.");
                if (retryPeer || requested != null)
                    ShowStageToast("Download unavailable", "Check this friendship in Friends & Trust, then retry.");
                return;
            }
            if (NavHome.IsChecked == true) UpdateHome();
            var (bestTarget, _, _) = await _friends.RaceBestEndpointAsync(normCode, fr.LastAddress, fr.Endpoints);
            if (bestTarget?.StartsWith("relay://", StringComparison.OrdinalIgnoreCase) == true &&
                FriendService.SignalingRelay?.RelayPaused(normCode) == true)
            {
                batch.Unavailable(AppConfig.Current.QueuedSongDownloads, DateTimeOffset.UtcNow, QueueIssue.RateLimit);
                _logger.LogInfo("[QUEUE] Relay cooldown. Pending songs retained.");
                if (retryPeer || requested != null)
                    ShowStageToast("Transfer limit reached", "Songs are still queued. Try again later.");
                return;
            }
            if (string.IsNullOrWhiteSpace(bestTarget))
            {
                batch.Unavailable(AppConfig.Current.QueuedSongDownloads, DateTimeOffset.UtcNow);
                _logger.LogWarn("[QUEUE] No reachable peer. Waiting for presence or manual retry.");
                if (retryPeer || requested != null)
                    ShowStageToast("Friend unavailable", "The request is still queued. Retry when your friend is online.");
                return;
            }

            var queuedSecret = string.IsNullOrWhiteSpace(fr.TrustToken) ? FriendService.DeriveSharedSecret(AppConfig.Current.FriendCode, normCode) : fr.TrustToken;

            _logger.LogInfo($"[QUEUE] Batch started. Manual={requested != null || retryPeer}.");
            int downloaded = 0;
            while (batch.Next(AppConfig.Current.QueuedSongDownloads, QueuePolicy) is { } item)
            {
                bool ok, stopPeer;
                string message;
                QueueIssue issue;
                try
                {
                    if (NavHome.IsChecked == true) UpdateHome();
                    (ok, message, stopPeer, issue) = await DownloadAndInstallPeerSongAsync(
                        new CustomSongInfo { SongId = item.SongId, Title = item.SongTitle, Artist = item.Artist },
                        true, bestTarget, queuedSecret, queuedItem: item);
                }
                catch (Exception ex)
                {
                    batch.Finish(false, false, DateTimeOffset.UtcNow);
                    _logger.LogWarn($"[QUEUE] {item.LogId} interrupted ({ex.GetType().Name}).");
                    break;
                }
                if (ok && item.KeepForever && message != "Staged" && !_tempSession.KeepSongPermanently(item.SongId))
                {
                    ok = false;
                    issue = QueueIssue.Cleanup;
                    message = "Finish lobby cleanup before retrying Keep Forever.";
                }
                if (!ok && message != CanceledDownload)
                    ShowStageToast("Queued download failed", $"{item.SongTitle} • {message}", "#F59E0B");
                batch.Finish(ok, message == CanceledDownload, DateTimeOffset.UtcNow, issue);
                if (ok) _logger.LogInfo($"[QUEUE] {item.LogId} completed. Keep Forever={item.KeepForever}.");
                else if (message == CanceledDownload)
                {
                    AppConfig.Save();
                    _logger.LogInfo($"[QUEUE] {item.LogId} canceled and held.");
                }
                else _logger.LogWarn($"[QUEUE] {item.LogId} failed. Issue={issue}. Automatic retry deferred for five minutes.");
                if (stopPeer)
                {
                    batch.Unavailable(AppConfig.Current.QueuedSongDownloads, DateTimeOffset.UtcNow, issue);
                    _logger.LogWarn("[QUEUE] Remaining songs deferred after peer rejection or rate limit.");
                    break;
                }
                if (ok)
                {
                    downloaded++;
                    AppConfig.Current.QueuedSongDownloads.RemoveAll(q => q.FriendCode.Equals(normCode, StringComparison.OrdinalIgnoreCase) && q.SongId.Equals(item.SongId, StringComparison.OrdinalIgnoreCase));
                    AppConfig.Save();
                }
            }
            if (downloaded > 0)
            {
                Dispatcher.Invoke(() =>
                {
                    RefreshSongsList();
                    RefreshTempSessionBanner();
                    ShowStageToast("📥 QUEUED SONGS SYNCED!", $"Auto-downloaded {downloaded} queued song(s) from {fr.Username}!", "#22C55E");
                });
            }
        }
        catch (Exception ex)
        {
            batch.Unavailable(AppConfig.Current.QueuedSongDownloads, DateTimeOffset.UtcNow);
            _logger.LogWarn($"[QUEUE] Batch unavailable ({ex.GetType().Name}).");
        }
        finally
        {
            batch.Dispose();
            if (batch.Deferred) AppConfig.Save();
            if (NavHome.IsChecked == true) UpdateHome();
        }
    }
}
