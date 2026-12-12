using GH3_Sync;

static void Check(bool ok, string label)
{
    if (!ok) throw new Exception(label);
    Console.WriteLine("PASS " + label);
}

var alerts = new NotificationHistory();
var time = DateTime.Today;
alerts.Add("Sync", "Done", time);
alerts.Add("Sync", "Done", time.AddSeconds(12));
Check(alerts.Filter("done", true).Single().Count == 2 && alerts.Unread == 1, "group repeated notices and search details");
alerts.MarkRead();
alerts.Add("Sync", "Done", time.AddMinutes(1));
Check(alerts.Filter("sync", false).Count() == 2 && alerts.Unread == 1, "separate later notices");
alerts.Dismiss(alerts.Filter("", true).Single());
Check(alerts.Unread == 0, "dismiss unread notice");
for (int idx = 0; idx < 55; idx++) alerts.Add("Alert", idx.ToString(), time);
Check(alerts.Filter("", false).Count() == 50 && alerts.Filter("", true).First().Detail == "54", "bounded notification history");
alerts.Clear();
Check(!alerts.Filter("", false).Any() && alerts.Unread == 0, "privacy clears notices");
var menu = new MenuInput();
var pad = new UnifiedControllerSnapshot { Connected = true, Backend = "XInput", EffectiveGamepadMode = true, RawButtonsMask = XInputNative.A };
Check(menu.Read(pad, 0) == MenuAction.None, "ignore held controller buttons on activation");
pad.RawButtonsMask = 0;
menu.Read(pad, 10);
pad.RawButtonsMask = XInputNative.A;
Check(menu.Read(pad, 20) == MenuAction.Select && menu.Read(pad, 800) == MenuAction.None, "controller selection does not auto-repeat");
pad.RawButtonsMask = 0;
menu.Read(pad, 810);
pad.StrumDown = true;
Check(menu.Read(pad, 820) == MenuAction.Down && menu.Read(pad, 990) == MenuAction.None && menu.Read(pad, 1220) == MenuAction.Down, "delayed directional repeat");
pad.Connected = false;
menu.Read(pad, 1300);
pad.Connected = true;
Check(menu.Read(pad, 1400) == MenuAction.None, "reconnect requires neutral");
pad.StrumDown = false;
pad.Backend = "PlayStation HID";
menu.Read(pad, 1410);
pad.RawButtonsMask = 2;
Check(menu.Read(pad, 1420) == MenuAction.Select, "PlayStation cross selects");
pad.RawButtonsMask = 0;
menu.Read(pad, 1430);
pad.IsGuitarDevice = true;
pad.Frets[3] = true;
Check(menu.Read(pad, 1440) == MenuAction.Songs, "blue guitar fret opens songs");

var playerA = new Rematch();
var playerB = new Rematch();
var nowUtc = DateTimeOffset.UtcNow;
var invite = playerA.Propose("shared", nowUtc);
Check(!playerB.Receive(Rematch.Encode(invite), nowUtc, _ => false) &&
    playerB.Receive(Rematch.Encode(invite), nowUtc, id => id == "shared"), "rematches require a shared song");
Check(playerA.Resolve(false, "wrong", true, nowUtc) == null &&
    playerB.Resolve(true, invite.Id, true, nowUtc)?.Song == "shared" &&
    playerA.Resolve(false, invite.Id, true, nowUtc)?.Song == "shared" &&
    playerA.MyTurn == false && playerB.MyTurn == true, "rematch replies match the offer and suggest alternate picks");
var expired = playerB.Propose("another", nowUtc);
Check(!playerA.Receive(Rematch.Encode(expired), nowUtc.AddMinutes(3), _ => true)
    && playerB.Resolve(false, expired.Id, true, nowUtc.AddMinutes(3)) == null, "ignore late rematches");
var a = playerA.Propose("one", nowUtc);
var b = playerB.Propose("two", nowUtc);
playerA.Receive(Rematch.Encode(b), nowUtc, _ => true);
playerB.Receive(Rematch.Encode(a), nowUtc, _ => true);
Check((playerA.Incoming ?? playerA.Outgoing)?.Id == (playerB.Incoming ?? playerB.Outgoing)?.Id &&
    (playerA.Incoming == null) != (playerB.Incoming == null), "simultaneous rematch requests converge");
var tour = new TourHistory();
bool recorded = false;
var day = new DateTime(2026, 3, 31);
Check(!tour.RecordOnce(ref recorded, day, 14, 0, 14, 500, false) && !recorded, "ignore short previews");
Check(tour.RecordOnce(ref recorded, day, 900, 100, 42, 100000, false) &&
    !tour.RecordOnce(ref recorded, day, 900, 100, 42, 100000, false), "end then close records run once");
recorded = false;
tour.RecordOnce(ref recorded, day.AddMonths(-1), 100, 0, 100, 50000, true);
var totals = TourHistory.Summary(tour.Year(2026));
Check(totals is { Hits: 1000, Runs: 2, LongestStreak: 100, FullCombos: 1, BestScore: 100000 }
    && Math.Abs(totals.Accuracy - 100000d / 1100) < .001, "year summary uses weighted accuracy");
Check(tour.Challenge(day) == (1, 1000L, 5000L) && tour.Challenge(day.AddDays(1)) == (2, 0L, 1000L)
    && tour.Year(2025).All(m => m.Hits == 0), "quarter goals and year boundaries");

var rule = new PlaylistRule("Live","band","stage","mix",1990,2000,true,true,"Party");
var track = new CustomSongInfo("Song") { Artist = "The Band", Album = "Stage 1", Title = "Remix", Year = "2000", InstalledInGame = true, IsFavorite = true };
Check(rule.Matches(track, _ => ["party"]) && !rule.Matches(track, _ => ["other"]), "playlist combines metadata, range and tags");
track.Year = "";
Check(!rule.Matches(track, _ => ["party"]) && (rule with { From = null, Through = null }).Matches(track, _ => ["party"]), "playlist handles unknown year");
track.InstalledInGame = null;
Check(!rule.Matches(track, _ => ["party"]), "installed playlist excludes unknown installs");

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

var clip = editor.CopyBar("ExpertSingle", 0);
editor.PasteBar("EasySingle", 768, clip);
Check(editor.Notes("EasySingle").Last() == (864L, 3, 48L), "paste between difficulties preserves sustain");
try { editor.PasteBar("EasySingle", 768, clip); throw new Exception("overlapping paste accepted"); }
catch (InvalidOperationException) { Check(editor.Notes("EasySingle").Count() == 3, "paste conflict leaves track intact"); }
editor.Step(false);
Check(editor.Lines.SequenceEqual(chartLines), "undo whole paste");
var timed = new ChartTimeline([..chartLines, "[SyncTrack]", "{", "  0 = TS 4", "  0 = B 120000", "}", "[Events]", "{", "  0 = E \"lyric hello\"", "}"]);
timed.SetMarker(0, true, "150");
timed.SetMarker(0, false, "Solo 1");
Check(timed.ReadMarker(0, true) == "150" && timed.ReadMarker(0, false) == "Solo 1" &&
    timed.Lines.Contains("  0 = TS 4") && timed.Lines.Contains("  0 = E \"lyric hello\""), "tempo and section keep signatures and lyrics");
timed.Step(false);
timed.Step(false);
Check(timed.ReadMarker(0, true) == "120" && timed.ReadMarker(0, false) == "", "undo event insert and replacement");

string[] layered = [..chartLines[..^1], "  48 = S 2 192", "  768 = N 1 24", "}"];
var scale = new ChartTimeline(layered);
Check(scale.RebuildDifficultyWindow("EasySingle", 0) == 1 && scale.Lines.Contains("  48 = S 2 192") &&
    scale.Notes("EasySingle").SequenceEqual([(0L,1,0L),(768L,1,24L)]), "rebuild four beats keeps boundary and star power");
scale.Step(false);
Check(scale.Lines.SequenceEqual(layered), "single undo for rebuilt passage");
var openNotes = new ChartTimeline([..chartLines[..^1], "  48 = N 7 0", "}"]);
try { openNotes.RebuildDifficultyWindow("EasySingle", 0); throw new Exception("modified notes replaced"); }
catch (InvalidOperationException) { Check(!openNotes.Changed, "rebuild refuses open notes"); }
var variable = new ChartTimeline([..chartLines, "[SyncTrack]", "{", "  0 = B 120000", "  240 = B 60000", "}"]);
var positions = variable.AudioGrid(0);
Check(positions[5] == 0.625 && positions[16] == 3.375 && variable.AudioGrid(4)[0] == positions[16], "tempo change inside beat and contiguous windows");
variable.SetMarker(240, true, "120");
Check(variable.AudioGrid(0)[16] == 2, "tempo edits retime preview");
variable.Step(false);
Check(variable.AudioGrid(0)[16] == 3.375, "undo retimes preview");
var shifted = new ChartTimeline(["Offset = -0.25", ..timed.Lines]);
Check(shifted.AudioGrid(0)[0] == -0.25, "negative chart offset");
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
        var preview = await TimelineAudio.DecodeAsync(args[0], source, shifted.AudioGrid(0), 0.5, default);
        Check(preview.Wave.Length == 44 + 44100 * 4 && preview.Peaks.Take(20).All(v => v == 0) &&
            preview.Peaks.Skip(20).All(v => v > 0.05), "loop length and silence before audio starts");
        var muted = await TimelineAudio.DecodeAsync(args[0], source, variable.AudioGrid(4), 0, default);
        Check(muted.Wave.Skip(44).All(b => b == 0) && muted.Peaks[0] > 0 && muted.Peaks[^1] == 0, "mute preserves waveform and pads final loop");
        try { await TimelineAudio.DecodeAsync(args[0], source, positions, 1, new CancellationToken(true)); throw new Exception("cancel ignored"); }
        catch (OperationCanceledException) { Check(true, "cancel preview"); }
        var before = await Loudness.ProcessAsync(args[0], source, -16, default, resultPath);
        var after = await Loudness.ProcessAsync(args[0], resultPath, -16, default);
        Check(before.Outside(-16) && Math.Abs(after.Integrated + 16) < 1 && File.Exists(source), $"FFmpeg {before.Integrated} to {after.Integrated} LUFS");
    }
    var firstSong = Path.Combine(game.GamePath, "song.ogg");
    var otherSong = Path.Combine(Directory.CreateDirectory(Path.Combine(game.GamePath, "other")).FullName, "song.ogg");
    File.WriteAllText(firstSong, "first");
    File.WriteAllText(otherSong, "other");
    File.SetLastWriteTimeUtc(otherSong, File.GetLastWriteTimeUtc(firstSong));
    var cache = PreviewCache.PathFor(new(firstSong));
    Check(cache != PreviewCache.PathFor(new(otherSong)), "distinguish same-name audio across projects");
    File.AppendAllText(firstSong, " edited");
    Check(cache != PreviewCache.PathFor(new(firstSong)), "invalidate edited preview audio");
    var folder = Path.Combine(game.GamePath, "drafts");
    var history = new StudioHistory(folder);
    var draft = new StudioDraft { Artist = "artist", Bpm = "12.", Year = "", Stems = true, Cover = [4,5,6], TrimIn = 1.75 };
    history.Save(draft, false);
    var copy = history.Load(history.List().Single());
    Check(copy.Cover is [4,5,6] && (copy with { Cover = draft.Cover }) == draft, "draft preserves incomplete text, art and trim");
    File.WriteAllText(Path.Combine(folder, "other.auto.json"), "unrelated");
    for (int n = 0; n < 12; n++) history.Save(draft with { Title = n.ToString() }, true);
    Check(history.List().Count == 11 && history.List().Single(v => !v.Auto) != null &&
        File.Exists(Path.Combine(folder, "other.auto.json")), "ten autosaves plus manual history");
    Check(history.List().Any(v => history.Load(v).Title == "11"), "latest autosave retained");
    var audioSource = Path.Combine(folder, "take.wav");
    var noteSource = Path.Combine(folder, "take.chart");
    File.WriteAllText(audioSource, "original audio");
    File.WriteAllText(noteSource, "original chart");
    history.SaveSources(draft with { Audio = audioSource, Chart = noteSource, Upload = true });
    var fullVersion = history.List().Single(v => v.Sources);
    File.WriteAllText(audioSource, "new audio");
    File.Delete(noteSource);
    var recovered = history.RestoreSources(fullVersion, folder);
    Check(File.ReadAllText(recovered.Audio) == "original audio" && File.ReadAllText(recovered.Chart) == "original chart"
        && File.ReadAllText(audioSource) == "new audio", "recover sources in separate folder without changing current audio");
    using (var zip = System.IO.Compression.ZipFile.Open(fullVersion.Path, System.IO.Compression.ZipArchiveMode.Update))
    {
        zip.GetEntry("notes.chart")!.Delete();
        using var output = new StreamWriter(zip.CreateEntry("notes.chart").Open());
        output.Write("changed");
    }
    try { history.RestoreSources(fullVersion, folder); throw new Exception("damaged version restored"); }
    catch (InvalidDataException) { Check(Directory.GetDirectories(folder).Length == 1, "reject changed chart and clean partial copy"); }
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
    var recovery = SongRecovery.Local;
    var project = Path.Combine(GH3_Sync.Environment.Root, "project");
    Directory.CreateDirectory(Path.Combine(project, "stems"));
    var stem = Path.Combine(project, "stems", "guitar.wav");
    File.WriteAllText(stem, "take 1");
    var demoChart = Path.Combine(game.SongsPath, "demo_song.pak.xen");
    File.WriteAllText(demoChart, "demoChart");
    var folders = new Dictionary<string,string> { ["songs"] = game.SongsPath, ["project"] = project };
    var removed = new RecoveredSong("demo","Demo","Artist","","","",game.GamePath,project,true,DateTime.UtcNow,new());
    string archive = recovery.Capture(removed, folders)!;
    var entry = recovery.List(0).Single();
    Check(entry.Song.Hashes.Count == 2, "archive matching song and nested project");
    File.Delete(demoChart);
    File.WriteAllText(stem, "take 2");
    bool finished = false;
    try { recovery.Restore(archive, entry.Song, folders, () => finished = true); }
    catch (IOException) { }
    Check(!finished && !File.Exists(demoChart) && File.ReadAllText(stem) == "take 2", "preflight before overwriting newer projects");
    File.Delete(stem);
    recovery.Restore(archive, entry.Song, folders, () => finished = true);
    recovery.Restore(archive, entry.Song, folders, () => finished = true);
    Check(finished && File.ReadAllText(stem) == "take 1" && File.ReadAllText(demoChart) == "demoChart", "restore and retry");
    using (var zip = System.IO.Compression.ZipFile.Open(archive, System.IO.Compression.ZipArchiveMode.Update))
        zip.GetEntry("project/stems/guitar.wav")!.Delete();
    File.Delete(demoChart);
    bool rejected = false;
    try { recovery.Restore(archive, entry.Song, folders, () => finished = true); }
    catch (InvalidDataException) { rejected = true; }
    Check(rejected && !File.Exists(demoChart), "damaged archive stops before extraction");
    File.SetLastWriteTimeUtc(archive, DateTime.UtcNow.AddDays(-32));
    Check(recovery.List(0).Any() && !recovery.List(30).Any() && !File.Exists(archive), "opt-in archive expiry");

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
        File.WriteAllText(game.CustomsPakPath, "changed");
    });
    var snapshot = service.CurrentState.PreSessionCustomsPakBackup;
    service.InstallTemporarySong("fixture", new("kept"), () =>
        File.WriteAllText(Path.Combine(game.GamePath, "kept_song.pak.xen"), "chart"));
    service.KeepSongPermanently("kept");
    service.EndSessionAndCleanup();
    Check(service.CurrentState.CleanupPending && File.Exists(snapshot) && File.Exists(chart), "missing kept audio preserves recovery");
    File.WriteAllText(Path.Combine(game.GamePath, "kept.fsb.xen"), "audio");
    var preserved = File.ReadAllBytes(snapshot);
    File.WriteAllText(snapshot, "corrupt");
    service.EndSessionAndCleanup();
    Check(service.CurrentState.CleanupPending && File.ReadAllText(game.CustomsPakPath) == "changed", "changed session snapshot blocks replacement");
    File.WriteAllBytes(snapshot, preserved);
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
    service.InstallTemporarySong("fixture", new("temp"), () => File.AppendAllText(game.CustomsPakPath, "\ntemp"));
    File.AppendAllText(game.CustomsPakPath, "\nunrelated");
    service.InstallTemporarySong("fixture", new("another"), () => File.AppendAllText(game.CustomsPakPath, "\nanother"));
    Open().EndSessionAndCleanup();
    Check(File.ReadAllText(game.CustomsPakPath) == "original\nkept\nunrelated", "preserve unrelated edits across sync and restart");
    File.WriteAllText(snapshot, "stale");
    AppConfig.Current.KeptFriendSongIds.Clear();
    Open().ReconcileLibraryIntegrity();
    Check(File.ReadAllText(game.CustomsPakPath) == "original\nkept\nunrelated", "orphan snapshot leaves newer library alone");
}
finally
{
    Directory.Delete(GH3_Sync.Environment.Root, recursive: true);
}
