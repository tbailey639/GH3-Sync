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

var keys = new Dictionary<string, string> { ["0x1"] = "A", ["0x2"] = "B" };
Check(LibraryVerification.ReadOrder("tier1 = { songs = [0x1 0x2] } download_songlist = [0x1,0x2]", keys) is ["A","B"], "ordered slots");
Check(LibraryVerification.ReadOrder("tier1 = { songs = [0x1 0x2] } download_songlist = [0x2,0x1]", keys) == null, "inconsistent slot arrays");
LibraryManifest Manifest() => new() { SlotOrder = ["A"], Songs = [new("A") { InstalledInGame = true, PakHash = new string('a',64), FsbHash = new string('1',64) }] };
var other = Manifest();
Check(LibraryVerification.Report(Manifest(), other).Contains("1 matched"), "hash pair matches");
other.Songs[0].FsbHash = new string('2',64);
Check(LibraryVerification.Report(Manifest(), other).Contains("audio different"), "audio change");
other.Songs[0].FsbHash = "";
Check(LibraryVerification.Report(Manifest(), other).Contains("1 unknown"), "unverified legacy audio");
other.Songs[0].InstalledInGame = false;
Check(new LobbyComparison(other.Songs, Manifest(), true).Missing.Count == 1, "project alone is not an install");
Check(Loudness.Parse("{\"input_i\":\"-16.0\",\"input_tp\":\"-2.2\"}").Outside(-10), "custom target");
try { Loudness.Parse("{\"input_i\":\"-inf\"}"); throw new Exception("silent input accepted"); }
catch (InvalidDataException) { Check(true, "silence is unknown"); }

string[] chartLines = ["[Song]", "{", "Resolution = 192", "}", "[ExpertSingle]", "{", "  0 = N 1 0", "  0 = S 2 192", "  96 = N 3 48", "}", "[EasySingle]", "{", "  0 = N 0 0", "}"];
var editor = new ChartTimeline(chartLines);
editor.Toggle("ExpertSingle", 48, 2, 96);
Check(editor.Notes("ExpertSingle").ElementAt(1) == (48L, 2, 96L), "timeline inserts sustain in order");
editor.Step(false);
Check(editor.Lines.SequenceEqual(chartLines), "undo preserves unedited lines and star power");
editor.Step(true);
editor.Toggle("ExpertSingle", 48, 2, 0);
Check(editor.Lines.SequenceEqual(chartLines), "redo and remove without changing other difficulties");

var game = new Gh3Service();
TemporarySessionService Open()
{
    var service = new TemporarySessionService(game, new SaveManager(new()), new());
    service.Stop();
    return service;
}
try
{
    if (args.Length == 1)
    {
        var source = Path.Combine(game.GamePath, "tone.wav");
        var resultPath = Path.Combine(game.GamePath, "test.mp3");
        var psi = new System.Diagnostics.ProcessStartInfo(args[0]) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in new[] { "-loglevel", "error", "-f", "lavfi", "-i", "sine=frequency=440:duration=6", source }) psi.ArgumentList.Add(arg);
        using var gen = System.Diagnostics.Process.Start(psi)!;
        await gen.WaitForExitAsync();
        var before = await Loudness.ProcessAsync(args[0], source, -16, default, resultPath);
        var after = await Loudness.ProcessAsync(args[0], resultPath, -16, default);
        Check(before.Outside(-16) && Math.Abs(after.Integrated + 16) < 1 && File.Exists(source), $"FFmpeg {before.Integrated} to {after.Integrated} LUFS");
    }
    var saves = new SaveManager(new(), game.GamePath);
    Directory.CreateDirectory(SaveManager.SaveFolder);
    var career = Path.Combine(SaveManager.SaveFolder, "s000.d");
    var pak = Path.Combine(Directory.CreateDirectory(Path.Combine(game.GamePath, "DATA")).FullName, "customs.pak.xen");
    File.WriteAllText(career, "career1");
    File.WriteAllText(pak, "setlist1");
    var first = saves.BackupCurrentSaves("test");
    var second = saves.BackupCurrentSaves("test");
    Check(first.BackupId != second.BackupId, "rapid backups have separate IDs");
    File.WriteAllText(career, "career2");
    File.WriteAllText(pak, "setlist2");
    File.WriteAllText(Path.Combine(first.Path, "SaveFiles", "s000.d"), "careerX");
    Check(!saves.RestoreBackup(first.BackupId) && File.ReadAllText(career) == "career2", "changed save stops restore");
    Check(saves.RestoreBackup(second.BackupId) && File.ReadAllText(career) == "career1" &&
        File.ReadAllText(pak) == "setlist1", "paired restore");
    Check(saves.GetBackups().Any(b => b.Reason == "Before-Restore"), "pre-restore snapshot");
    File.Delete(Path.Combine(second.Path, "customs.pak.xen"));
    Check(!saves.RestoreBackup(second.BackupId), "missing paired setlist stops restore");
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
