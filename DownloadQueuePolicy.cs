namespace GH3_Sync;

public readonly record struct DownloadQueuePolicy(bool Paused, bool LocalOnly)
{
    public bool CanStart(bool manual) => !Paused && (manual || !LocalOnly);

    public bool Include(bool onHold, bool manual, bool selected) =>
        CanStart(manual) && (manual ? selected : !onHold);

    public bool NotifyPeer => !LocalOnly;

    public static string? PeerFailure(System.Net.HttpStatusCode? status) => status switch
    {
        System.Net.HttpStatusCode.Unauthorized => "Pairing was rejected (401). Check Friends & Trust or refresh the invite, then compare again.",
        System.Net.HttpStatusCode.Forbidden => "Access denied (403). Downloads need a trusted friendship or active invite.",
        System.Net.HttpStatusCode.TooManyRequests => "Transfer limit reached (429). Wait before retrying this friend.",
        _ => null
    };
}

public class OfflineQueuedSong
{
    public Guid TransferId { get; init; } = Guid.NewGuid();
    internal string LogId => TransferId.ToString("N")[..12];
    public bool OnHold { get; set; }
    public bool KeepForever { get; set; }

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
    private readonly Dictionary<OfflineQueuedSong, DateTimeOffset> failures = new();
    private readonly HashSet<string> peers = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<OfflineQueuedSong> active = [];
    public bool AnyBusy => peers.Count > 0;
    public bool Busy(string peer) => peers.Contains(peer);
    public bool Transferring(OfflineQueuedSong item) => active.Contains(item);
    public bool Failed(OfflineQueuedSong item) => failures.ContainsKey(item);
    public void Forget(OfflineQueuedSong item) => failures.Remove(item);

    public Batch? Start(IReadOnlyList<OfflineQueuedSong> queue, string peer, DownloadQueuePolicy policy,
        OfflineQueuedSong? requested, bool retryPeer, DateTimeOffset now)
    {
        if (Busy(peer) || !policy.CanStart(requested != null)) return null;
        var live = queue.ToHashSet();
        foreach (var key in failures.Keys.Where(k => !live.Contains(k)).ToArray()) failures.Remove(key);
        var pending = queue.Where(item =>
            peer.Equals(item.FriendCode, StringComparison.OrdinalIgnoreCase) &&
            policy.Include(item.OnHold, requested != null, item == requested) &&
            (requested != null || retryPeer || !failures.TryGetValue(item, out var until) || now >= until))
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

        public void Finish(bool success, bool canceled, DateTimeOffset now)
        {
            if (current == null) throw new InvalidOperationException("No active download.");
            owner.active.Remove(current);
            if (canceled) current.OnHold = true;
            else if (!success) owner.failures[current] = now.AddMinutes(5);
            current = null;
        }

        public void Unavailable(IEnumerable<OfflineQueuedSong> queue, DateTimeOffset now)
        {
            foreach (var item in queue.Where(pending.Contains))
                owner.failures[item] = now.AddMinutes(5);
        }

        public void Dispose()
        {
            if (current != null) owner.active.Remove(current);
            pending.Clear();
            owner.peers.Remove(peer);
        }
    }
}
