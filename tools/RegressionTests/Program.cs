using GH3_Sync;

static void Check(bool ok, string label)
{
    if (!ok) throw new Exception(label);
    Console.WriteLine("PASS " + label);
}

var peer = new LibraryManifest { Songs = [new("A"), new("B"), new("C")], LobbySetlistIds = ["a", "B"] };
CustomSongInfo[] local = [new("a"), new("B")];
var lobby = new LobbyComparison(local, peer, false);
Check(!lobby.SameIds && lobby.PeerOnly == 1 && lobby.Missing.Count == 0, "lobby match with extra peer song");
Check(new LobbyComparison(local, peer, true).Missing.Single().SongId == "C", "full selection");
Check(new LobbyComparison(peer.Songs, peer, true).SameIds, "equal libraries");
Check(!new LobbyComparison([], new(), true).SameIds, "empty catalogs");
peer.LobbySetlistIds.Clear();
peer.MaxLobbyAutoSyncSongs = 1;
Check(new LobbyComparison([], peer, false).Selection.Single().SongId == "A", "fallback cap");
peer.Songs[2].IsInLobbySetlist = true;
Check(new LobbyComparison([], peer, false).Selection.Single().SongId == "C", "explicit tag");
peer.Songs.Add(new("a"));
Check(new LobbyComparison([new("D")], peer, true) is { LocalOnly: 1, PeerOnly: 3 }, "case insensitive unique counts");

var game = new Gh3Service();
TemporarySessionService Open()
{
    var service = new TemporarySessionService(game, new(), new());
    service.Stop();
    return service;
}
try
{
    File.WriteAllText(game.CustomsPakPath, "original");
    var service = Open();
    var existing = Path.Combine(game.GamePath, "existing_song.pak.xen");
    File.WriteAllText(existing, "local");
    service.InstallTemporarySong("fixture", new("existing"), () => File.WriteAllText(existing, "updated"));
    Check(!service.CurrentState.Active, "re-sync excludes permanent files from cleanup");
    var chart = Path.Combine(game.GamePath, "temp_song.pak.xen");
    service.InstallTemporarySong("fixture", new("temp"), () =>
    {
        Check(Open().CurrentState.Songs.Single().SongId == "temp", "records recovery before install");
        File.WriteAllText(chart, "temp");
    });
    var snapshot = service.CurrentState.PreSessionCustomsPakBackup;
    File.WriteAllText(game.CustomsPakPath, "changed");
    service.InstallTemporarySong("fixture", new("kept"), () =>
        File.WriteAllText(Path.Combine(game.GamePath, "kept_song.pak.xen"), "chart"));
    service.KeepSongPermanently("kept");
    service.EndSessionAndCleanup();
    Check(service.CurrentState.CleanupPending && File.Exists(snapshot) && File.Exists(chart), "missing kept audio preserves recovery");
    File.WriteAllText(Path.Combine(game.GamePath, "kept.fsb.xen"), "audio");
    CustomsPakService.FailMerge = true;
    service = Open();
    service.ReconcileLibraryIntegrity();
    Check(service.CurrentState.Active && File.Exists(snapshot) && File.Exists(chart), "merge failure across restart");
    CustomsPakService.FailMerge = false;
    using (File.Open(chart, FileMode.Open, FileAccess.Read, FileShare.None))
    {
        service.EndSessionAndCleanup();
        Check(service.CurrentState.Active && File.Exists(snapshot), "locked file keeps session");
    }
    var result = service.EndSessionAndCleanup();
    Check(result is (1, 1, _) && !File.Exists(chart) && !File.Exists(snapshot) && !Open().CurrentState.Active, "retry completes");
    Check(File.ReadAllText(game.CustomsPakPath) == "original\nkept", "restores original and kept entries");
    File.WriteAllText(snapshot, "stale");
    AppConfig.Current.KeptFriendSongIds.Clear();
    Open().ReconcileLibraryIntegrity();
    Check(File.ReadAllText(game.CustomsPakPath) == "original\nkept", "orphan snapshot leaves newer library alone");
}
finally
{
    Directory.Delete(GH3_Sync.Environment.Root, recursive: true);
}
