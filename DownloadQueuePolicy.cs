namespace GH3_Sync;

public readonly record struct DownloadQueuePolicy(bool Paused, bool LocalOnly)
{
    public bool CanStart(bool manual) => !Paused && (manual || !LocalOnly);

    public bool Include(bool onHold, bool manual, bool selected) =>
        CanStart(manual) && (manual ? selected : !onHold);

    public bool NotifyPeer => !LocalOnly;

    public static QueueIssue IssueFor(System.Net.HttpStatusCode? status) => status switch
    {
        System.Net.HttpStatusCode.Unauthorized => QueueIssue.Pairing,
        System.Net.HttpStatusCode.Forbidden => QueueIssue.Declined,
        System.Net.HttpStatusCode.TooManyRequests => QueueIssue.RateLimit,
        _ => QueueIssue.Transfer
    };

    public static string? PeerFailure(System.Net.HttpStatusCode? status) => status switch
    {
        System.Net.HttpStatusCode.Unauthorized => "Pairing was rejected (401). Check Friends & Trust or refresh the invite, then compare again.",
        System.Net.HttpStatusCode.Forbidden => "Download declined (403). Check with your friend before retrying.",
        System.Net.HttpStatusCode.TooManyRequests => "Transfer limit reached (429). Wait before retrying this friend.",
        _ => null
    };
}

public enum QueueIssue { None, Offline, Trust, Transfer, Pairing, Declined, RateLimit, Cleanup, Install }

public class OfflineQueuedSong
{
    public Guid TransferId { get; init; } = Guid.NewGuid();
    internal string LogId => TransferId.ToString("N")[..12];
    public bool OnHold { get; set; }
    public bool KeepForever { get; set; }
    // Persist only a category, never raw errors, peer addresses or local file paths.
    public QueueIssue LastIssue { get; set; }
    public DateTimeOffset? RetryAfterUtc { get; set; }

    internal string StatusText(bool transferring, DownloadQueuePolicy policy, DateTimeOffset now)
    {
        if (transferring) return "Downloading";
        var reason = LastIssue switch
        {
            QueueIssue.Offline => "Friend unreachable",
            QueueIssue.Trust => "Check Friends & Trust",
            QueueIssue.Pairing => "Refresh pairing",
            QueueIssue.Declined => "Download declined",
            QueueIssue.RateLimit => "Transfer limit reached",
            QueueIssue.Cleanup => "Finish lobby cleanup",
            QueueIssue.Install => "Enable direct installation for sync",
            QueueIssue.None => "",
            _ => "Transfer interrupted"
        };
        var state = OnHold ? "On hold" : policy.Paused ? "Paused" : policy.LocalOnly ? "Manual start" :
            RetryAfterUtc is { } until && until > now ? $"Auto-retry eligible {until.ToLocalTime():t}" :
            "Waiting for friend";
        return reason.Length == 0 ? state : $"{reason} • {state}";
    }

    public static bool Enqueue(List<OfflineQueuedSong> queue, OfflineQueuedSong request)
    {
        var existing = queue.FirstOrDefault(q =>
            string.Equals(q.FriendCode, request.FriendCode, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(q.SongId, request.SongId, StringComparison.OrdinalIgnoreCase));
        if (existing != null)
        {
            existing.KeepForever |= request.KeepForever;
            return false;
        }
        queue.Add(request);
        return true;
    }
    public string FriendCode { get; set; } = "";
    public string FriendUsername { get; set; } = "";
    public string SongId { get; set; } = "";
    public string SongTitle { get; set; } = "";
    public string Artist { get; set; } = "";
    public DateTime RequestedAtUtc { get; set; } = DateTime.UtcNow;
}

// Dispatcher-owned state. A presence event may start work but never creates a retry timer.
internal sealed class DownloadQueue
{
    private readonly HashSet<string> peers = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<OfflineQueuedSong> active = [];
    public bool AnyBusy => peers.Count > 0;
    public bool Busy(string peer) => peers.Contains(peer);
    public bool Transferring(OfflineQueuedSong item) => active.Contains(item);
    public bool Failed(OfflineQueuedSong item) => item.RetryAfterUtc.HasValue;
    public void Forget(OfflineQueuedSong item)
    {
        item.LastIssue = QueueIssue.None;
        item.RetryAfterUtc = null;
    }

    public Batch? Start(IReadOnlyList<OfflineQueuedSong> queue, string peer, DownloadQueuePolicy policy,
        OfflineQueuedSong? requested, bool retryPeer, DateTimeOffset now)
    {
        if (Busy(peer) || !policy.CanStart(requested != null)) return null;
        var pending = queue.Where(item =>
            peer.Equals(item.FriendCode, StringComparison.OrdinalIgnoreCase) &&
            policy.Include(item.OnHold, requested != null, item == requested) &&
            (requested != null || retryPeer || item.RetryAfterUtc is not { } until || now >= until))
            .ToHashSet();
        if (pending.Count == 0) return null;
        peers.Add(peer);
        return new Batch(this, peer, pending, requested);
    }

    internal sealed class Batch(DownloadQueue owner, string peer, HashSet<OfflineQueuedSong> pending,
        OfflineQueuedSong? requested) : IDisposable
    {
        private OfflineQueuedSong? current;

        public OfflineQueuedSong? Next(IReadOnlyList<OfflineQueuedSong> queue, DownloadQueuePolicy policy)
        {
            if (current != null) throw new InvalidOperationException("Finish the current download first.");
            // Membership is fixed at connection time. Order, removals and holds are live.
            current = queue.FirstOrDefault(item => pending.Contains(item) &&
                policy.Include(item.OnHold, requested != null, item == requested));
            if (current != null)
            {
                pending.Remove(current);
                owner.active.Add(current);
                owner.Forget(current);
            }
            return current;
        }

        public void Finish(bool success, bool canceled, DateTimeOffset now, QueueIssue issue = QueueIssue.Transfer)
        {
            if (current == null) throw new InvalidOperationException("No active download.");
            owner.active.Remove(current);
            if (canceled) current.OnHold = true;
            else if (!success) Defer(current, now, issue);
            current = null;
        }

        public bool Deferred { get; private set; }

        private void Defer(OfflineQueuedSong item, DateTimeOffset now, QueueIssue issue)
        {
            item.LastIssue = issue;
            item.RetryAfterUtc = now.AddMinutes(5);
            Deferred = true;
        }

        public void Unavailable(IEnumerable<OfflineQueuedSong> queue, DateTimeOffset now, QueueIssue issue = QueueIssue.Offline)
        {
            foreach (var item in queue.Where(pending.Contains))
                Defer(item, now, issue);
        }

        public void Dispose()
        {
            if (current != null) owner.active.Remove(current);
            pending.Clear();
            owner.peers.Remove(peer);
        }
    }
}
