using GH3_Sync;

internal static class QueueChecks
{
    internal static async Task Run(Action<bool, string> check)
    {
        var now = DateTimeOffset.UnixEpoch;
        var normal = new DownloadQueuePolicy(false, false);
        var local = new DownloadQueuePolicy(false, true);
        var paused = new DownloadQueuePolicy(true, false);
        var scheduler = new DownloadQueue();
        var a = new OfflineQueuedSong { FriendCode = "alice", SongId = "one" };
        var b = new OfflineQueuedSong { FriendCode = "alice", SongId = "two" };
        var c = new OfflineQueuedSong { FriendCode = "alice", SongId = "three" };
        var d = new OfflineQueuedSong { FriendCode = "bob", SongId = "four" };
        List<OfflineQueuedSong> queue = [a, b, c, d];
        using (var batch = scheduler.Start(queue, "ALICE", normal, null, false, now)!)
        {
            check(scheduler.Start(queue, "alice", normal, null, false, now) == null,
                "duplicate presence cannot start a second batch for the same peer");
            using var second = scheduler.Start(queue, "bob", normal, null, false, now)!;
            check(batch.Next(queue, normal) == a && second.Next(queue, normal) == d,
                "two peer queues start independently");
            using var cancel = new CancellationTokenSource();
            var data = new byte[8192];
            using var stream = new MemoryStream(data);
            var read = DownloadReader.ReadAsync(stream, data.Length, 1, null, cancel.Token);
            (queue[1], queue[2]) = (queue[2], queue[1]);
            cancel.Cancel();
            try { await read; throw new Exception("Canceled track reached installer"); }
            catch (OperationCanceledException) { batch.Finish(false, true, now); }
            check(a.OnHold && !scheduler.Failed(a) && !scheduler.Transferring(a) && scheduler.Transferring(d),
                "mid-transfer cancel holds only the selected song");
            second.Finish(true, false, now);
            check(batch.Next(queue, normal) == c, "reorder during transfer changes next song");
            batch.Finish(false, false, now);
            check(batch.Next(queue, paused) == null && batch.Next(queue, local) == null,
                "pause and local mode stop the next automatic transfer");
            queue.Remove(b);
            check(batch.Next(queue, normal) == null, "removed song never starts");
        }
        check(!scheduler.AnyBusy && scheduler.Failed(c) &&
            scheduler.Start(queue, "alice", normal, null, false, now.AddMinutes(4)) == null,
            "presence cannot retry a failed or held track during cooldown");
        using (var manual = scheduler.Start(queue, "alice", local, a, false, now)!)
        {
            check(manual.Next(queue, local) == a, "explicit retry can select a canceled track");
            manual.Finish(true, false, now);
            queue.Remove(a);
            check(manual.Next(queue, local) == null, "local retry never spills into other songs");
        }
        using (var retry = scheduler.Start(queue, "alice", normal, null, true, now)!)
        {
            check(retry.Next(queue, normal) == c && !scheduler.Failed(c), "manual peer retry bypasses cooldown");
            retry.Finish(false, false, now);
        }
        using (var auto = scheduler.Start(queue, "alice", normal, null, false, now.AddMinutes(5))!)
        {
            check(auto.Next(queue, normal) == c, "new presence can retry after cooldown");
            auto.Finish(true, false, now.AddMinutes(5));
        }
        using (var unavailable = scheduler.Start(queue, "bob", normal, null, false, now)!)
            unavailable.Unavailable(queue, now);
        check(scheduler.Start(queue, "bob", normal, null, false, now) == null,
            "offline peer discovery failure also backs off");
        var restored = System.Text.Json.JsonSerializer.Deserialize<List<OfflineQueuedSong>>(
            System.Text.Json.JsonSerializer.Serialize(queue))!;
        var restarted = new DownloadQueue();
        var offline = restored.Single(x => x.FriendCode == "bob");
        check(offline.LastIssue == QueueIssue.Offline &&
            restarted.Start(restored, "bob", normal, null, false, now.AddMinutes(4)) == null,
            "restart retains offline reason and cooldown");
        check(offline.StatusText(false, paused, now).Contains("Paused") &&
            offline.StatusText(false, local, now).Contains("Manual start"), "queue status respects manual and paused modes");
        using (var retry = restarted.Start(restored, "bob", normal, null, true, now)!)
        {
            check(retry.Next(restored, normal) == offline && offline.LastIssue == QueueIssue.None,
                "manual retry clears old failure after restart");
            retry.Finish(false, false, now, DownloadQueuePolicy.IssueFor(System.Net.HttpStatusCode.TooManyRequests));
            check(retry.Deferred && offline.StatusText(false, normal, now).Contains("Transfer limit") &&
                !offline.StatusText(false, normal, now.AddMinutes(5)).Contains("eligible"),
                "rate limit explains wait until cooldown expires");
        }
        var legacy = System.Text.Json.JsonSerializer.Deserialize<OfflineQueuedSong>("{}")!;
        check(!restarted.Failed(legacy) && legacy.LastIssue == QueueIssue.None, "older queue entries remain eligible");
    }
}
