using GH3_Sync;

static void Check(bool ok, string label)
{
    if (!ok) throw new Exception(label);
    Console.WriteLine("PASS " + label);
}

var proposal = new FriendRequestItem();
Check(proposal.IsPending("Incoming", "Friend") && !proposal.GrantsTrust(true), "regular request cannot grant trust");
proposal.IsTrustedRequest = true;
Check(!proposal.GrantsTrust(false) && proposal.GrantsTrust(true), "trusted request requires both approvals");
proposal.RequestType = "TrustUpgrade";
Check(proposal.IsPending("Incoming", "TrustUpgrade") && !proposal.IsPending("Outgoing", "TrustUpgrade") &&
    !proposal.IsPending("Incoming", "Friend"), "upgrade distinct from ordinary acceptance");
proposal.Status = "Declined";
Check(!proposal.IsPending("Incoming", "TrustUpgrade") && !proposal.GrantsTrust(true), "declined request stays inactive");

static async Task VerifyLibraryRefresh()
{
    var scans = new LibraryRefresh<int>();
    var values = new List<int>();
    var gate = new TaskCompletionSource<int>();
    int reads = 0;
    Task<int> Scan() => ++reads == 1 ? gate.Task : Task.FromResult(reads);
    var initial = scans.Request(false, Scan, values.Add);
    var waiting = scans.Request(true, Scan, values.Add);
    Check(scans.Busy && waiting == scans.Request(true, Scan, values.Add) && reads == 1, "overlapping refresh requests share one pending task");
    gate.SetResult(1);
    await Task.WhenAll(initial, waiting);
    Check(!scans.Busy && reads == 2 && values.SequenceEqual(new[] { 2 }), "one follow-up scan replaces outdated data");
    var stale = new TaskCompletionSource<int>();
    var background = scans.Request(false, () => stale.Task, values.Add);
    scans.Supersede();
    stale.SetResult(3);
    await background;
    Check(values.Count == 1 && !scans.Busy, "foreground refresh supersedes delayed result");
    try { await scans.Request(true, () => Task.FromException<int>(new IOException()), values.Add); }
    catch (IOException) { }
    await scans.Request(true, () => Task.FromResult(4), values.Add);
    Check(values.Last() == 4 && !scans.Busy, "scan retries after folder read failure");
}
await VerifyLibraryRefresh();

static void VerifyLibraryQuery()
{
    CustomSongInfo[] songs = [
        new("song_a") { Title = "Zulu", Artist = "Artist", IsFavorite = true, CreatedWithOnogamiCreator = true, TotalSizeBytes = 40 },
        new("song_b") { Title = "Beta", Artist = "Example", IsInLobbySetlist = true, LastModified = DateTime.Today },
        new("song_c") { Title = "Alpha", IsCreatedLocally = true }
    ];
    var query = new LibraryQuery("created", "", 0, null);
    Check(query.Apply(songs).SequenceEqual(new[] { songs[2], songs[0] }), "creator filter and title order");
    Check((query with { Category = "synced", Search = " EXAM " }).Apply(songs).Single() == songs[1], "imported artist search");
    Check((query with { Category = "favorites", Search = "SONG_", Tagged = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "SONG_A" } }).Apply(songs).Single() == songs[0],
        "favorites intersect case-insensitive tag and ID");
    Check((query with { Category = "all", Sort = 2 }).Apply(songs).First() == songs[1] &&
        (query with { Category = "all", Sort = 3 }).Apply(songs).First() == songs[0], "recent and largest-first ordering");
}
VerifyLibraryQuery();

var chartKey = new string('a', 32);
var mineVotes = new ChartRatings { Mine = 3 };
var peerVotes = new ChartRatings { Mine = 5 };
mineVotes.Import(chartKey, peerVotes.Export(chartKey));
Check(mineVotes.Average == 4 && mineVotes.Count == 2, "average shared chart votes");
peerVotes.Mine = 1;
mineVotes.Import(chartKey, peerVotes.Export(chartKey));
Check(mineVotes.Count == 2 && mineVotes.Average == 2, "shared ballot updates instead of double counting");
mineVotes.Import(chartKey, mineVotes.Export(chartKey));
mineVotes.Import(chartKey, new ChartRatings { Mine = 5 }.Export(new string('b', 32)));
mineVotes.Import(chartKey, peerVotes.Export(chartKey)[..^1] + "9");
Check(mineVotes.Count == 2 && mineVotes.Average == 2, "reject own, mismatched and invalid votes");

var testPicks = new List<TranscribedNote>();
void Pick(double start, double duration, int pitch, float amp = 0.8f) =>
    testPicks.Add(new TranscribedNote { StartSec = start, EndSec = start + duration, MidiPitch = pitch, Amplitude = amp });
Pick(0.125, .08, 47);
Pick(0.25, .08, 48);
Pick(0.375, .08, 49);
Pick(2, .06, 53);
Pick(2.003, .06, 65, .1f);
Pick(4, .50, 51);
Pick(4.012, .49, 58);
Pick(6, .08, 52);
Pick(6.085, .08, 52);
var mapped = MidiToGh3ChartMapper.BuildChartFromNotes(new SongCreationRequest(), testPicks, 120, 10,
    measureEnergies: [1,1,1,1,1]);
var picked = System.Text.RegularExpressions.Regex.Matches(mapped.Split("[ExpertSingle]")[1].Split('}')[0],
    @"(\d+) = N ([0-4]) (\d+)").Select(m => (tick:int.Parse(m.Groups[1].Value), lane:int.Parse(m.Groups[2].Value), hold:int.Parse(m.Groups[3].Value))).ToList();
Check(picked.Take(3).Select(n => n.tick).SequenceEqual(new[]{48,96,144}), "preserve pickup attacks before the first beat");
Check(picked[0].lane < picked[1].lane && picked[1].lane < picked[2].lane, "chromatic guitar climb preserves direction");
Check(picked.Count(n => n.tick == 768) == 1 && picked.Single(n => n.tick == 768).hold == 0, "loud single downbeat stays short across a rest");
Check(picked.Count(n => n.tick == 1536 && n.hold == 192) == 2, "audible double stop rings to its release");
Check(picked.Count(n => n.tick >= 2304) == 2, "fast repeated strums survive Expert filtering");
var live = MidiToGh3ChartMapper.BuildChartFromNotes(new SongCreationRequest(), testPicks, 120, 10,
    beatTimestamps: [0,.5,1,1.5,2,2.6,3.2,3.8,4.4], isStudioConstantTempo:false);
Check(live.Contains("768 = B 100000") && live.Contains("1536 = B 120000"), "tempo map keeps a real four-beat slowdown");

Check(StemDevicePolicy.NeedsRepair(true, true, CudaIssue.CpuBuild) &&
    StemDevicePolicy.NeedsRepair(true, true, CudaIssue.MissingPackages), "offer built-in repair for CPU-only or incomplete NVIDIA packages");
Check(!StemDevicePolicy.NeedsRepair(true, false, CudaIssue.CpuBuild) &&
    !StemDevicePolicy.NeedsRepair(false, true, CudaIssue.CpuBuild) &&
    !StemDevicePolicy.NeedsRepair(true, true, CudaIssue.Runtime), "avoid CUDA reinstall for CPU preference, non-NVIDIA or runtime failure");
Check(StemDevicePolicy.PackageArguments(true, true).EndsWith("/cu128 --force-reinstall") &&
    StemDevicePolicy.PackageArguments(false, false).EndsWith("/cpu"), "CUDA repair replaces installed CPU wheels and CPU setup stays available");
Check(StemDevicePolicy.Describe(true, true, CudaIssue.CpuBuild, "CPU").Contains("Fix files") &&
    !StemDevicePolicy.Describe(true, false, CudaIssue.CpuBuild, "CPU").Contains("Fix files"), "show actionable CUDA advice only on matching hardware");

await QueueChecks.Run(Check);
await PresenceChecks.Run(Check);
var sampleLog = """
[2026-12-13 10:10:00.001] [WARN] [DOWNLOAD] HTTP 429 for user@example.invalid
[2026-12-13 10:10:02.002] [WARN] [DOWNLOAD] HTTP 429 secret
[2026-12-13 10:10:04.004] [ERROR] [CUSTOMS PAK] save failed
Exception: System.IO.FileNotFoundException: private path
[2026-12-13 10:10:05.000] [INFO] [DOWNLOAD] completed
[2026-12-13 10:10:06.000] [ERROR] [Song Creator] GPU unavailable
""";
var findings = DiagnosticReport.Parse(sampleLog);
Check(findings.Count == 3 && findings.Last() is { Count: 2, Issue: "Rate limited", Feature: "Downloads" },
    "group warning repeats and ignore successful activity");
Check(findings[1] is { Feature: "Setlist", Issue: "File missing" } && findings[0].Issue == "GPU unavailable",
    "diagnose exception continuation and on-screen errors");
var storm = DiagnosticReport.Parse("[2026-12-12 19:32:56.048] [WARN] [SECURITY] Rate-limited IP relay-peer (90 req/min).\n" +
    "[2026-12-13 19:32:56.048] [WARN] [SECURITY] Rate-limited IP relay-peer (90 req/min).");
Check(storm.Count == 2 && storm.All(r => r.Feature == "Multiplayer" && r.Issue == "Local relay throttled"),
    "local relay throttling classified separately by day");
Check(DiagnosticReport.Parse("[2026-12-12 19:32:56.048] [WARN] [QUEUE] failed. Issue=RateLimit. Automatic retry deferred.").Single()
    is { Feature: "Queue", Issue: "Rate limited" }, "queue reason preserved");
var shared = DiagnosticReport.Format(findings);
Check(!shared.Contains("secret") && !shared.Contains("@") && !shared.Contains("private") &&
    DiagnosticReport.Decode("hello\\n" + shared).Count() == 3, "support report contains approved labels only");
Check(DiagnosticReport.Format(findings, 12) == "" && DiagnosticReport.Decode(shared.Replace("Downloads","secret")).Count() == 2,
    "bounded report lines and unknown categories rejected");

var localPolicy = new DownloadQueuePolicy(false, true);
Check(!localPolicy.NotifyPeer && !localPolicy.CanStart(false), "local queue blocks relay notification and automatic downloads");
Check(localPolicy.Include(true, true, true) && !localPolicy.Include(false, true, false), "manual start only includes selected song");
Check(new[] { 401, 403, 429 }.All(code => DownloadQueuePolicy.PeerFailure((System.Net.HttpStatusCode)code) != null)
    && DownloadQueuePolicy.PeerFailure(System.Net.HttpStatusCode.NotFound) == null,
    "peer failures stop the batch while a missing song stays item-specific");
var regularPolicy = new DownloadQueuePolicy(false, false);
Check(regularPolicy.Include(false, false, false) && !regularPolicy.Include(true, false, false), "canceled song stays on hold during automatic sync");
Check(!new DownloadQueuePolicy(true, false).CanStart(true), "global pause blocks manual download from queue");
var payload = new byte[131073];
new Random(7).NextBytes(payload);
var meter = new TransferMeter();
var received = await DownloadReader.ReadAsync(new MemoryStream(payload), payload.Length, 0, meter, default);
Check(received.SequenceEqual(payload) && meter.Last.Bytes == payload.Length && meter.Last.Display().Contains("100%"),
    "direct download reads multiple chunks and reports final size");
Check((await DownloadReader.ReadAsync(new MemoryStream(payload), null, 0, meter, default)).SequenceEqual(payload)
    && meter.Last.Total == null, "unknown length transfer");
try { await DownloadReader.ReadAsync(new MemoryStream(payload), payload.Length + 1, 0, null, default); throw new Exception("short body accepted"); }
catch (EndOfStreamException) { Check(true, "truncated transfer rejected"); }
try { await DownloadReader.ReadAsync(new MemoryStream(payload), payload.Length - 1, 0, null, default); throw new Exception("long body accepted"); }
catch (InvalidDataException) { Check(true, "oversized transfer rejected"); }
var clock = System.Diagnostics.Stopwatch.StartNew();
await DownloadReader.ReadAsync(new MemoryStream(new byte[2048]), 2048, 8, null, default);
Check(clock.ElapsedMilliseconds >= 220, "local rate limit paces reads");
using (var stopDownload = new CancellationTokenSource())
{
    var localStream = new MemoryStream(payload);
    var pendingRead = DownloadReader.ReadAsync(localStream, payload.Length, 1, null, stopDownload.Token);
    stopDownload.Cancel();
    try { await pendingRead; throw new Exception("canceled body delivered"); }
    catch (OperationCanceledException) { Check(localStream.Position > 0 && localStream.Position < payload.Length, "cancel mid-stream before returning data"); }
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
var taps = new CalibrationSamples();
Check(taps.Add(2, -10) && !taps.Add(2, 20) && !taps.Add(3, 221) && taps.Recommendation == null,
    "calibration ignores repeated taps and out-of-window input");
taps.Add(3, 15);
taps.Add(4, 25);
taps.Add(5, 200);
Check(taps.Recommendation == 20, "even tap count uses median midpoint");
taps.Clear();
Check(taps.Recommendation == null && taps.Count == 0, "calibration restart drops old samples");
var telemetry = new ControllerSamples();
telemetry.Observe(new() { Connected = true, Backend = "PlayStation HID", MenuX = -.5 }, 0);
for (int i = 0; i <= 8; i++)
{
    telemetry.Observe(new() { Connected = true, Backend = "PlayStation HID", MenuX = i / 10d }, i * 10);
    if (i < 8) Check(telemetry.Report(i * 10).FrequencyHz == 0, $"no fabricated rate at {i} intervals");
}
Check(telemetry.Report(80) is { FrequencyHz: 100, JitterMs: 0, TotalPackets: 9 }, "observed input rate from timed changes");
Check(telemetry.Report(600).FrequencyHz == 0, "idle controller clears stale rate");
telemetry.Observe(new() { Connected = true, Backend = "XInput" }, 610);
Check(telemetry.Report(610).TotalPackets == 0, "switching controller clears samples");
telemetry.Observe(new(), 620);
Check(!telemetry.Report(620).IsConnected, "disconnect clears tester");
var analogInput = new MenuInput();
var stickPad = new UnifiedControllerSnapshot { Connected = true, EffectiveGamepadMode = true };
analogInput.Read(stickPad, 0);
stickPad.MenuX = .8;
Check(analogInput.Read(stickPad, 10) == MenuAction.Right && analogInput.Read(stickPad, 300) == MenuAction.None &&
    analogInput.Read(stickPad, 320) == MenuAction.Right, "left stick tap and delayed first repeat");
stickPad.MenuY = .82;
Check(analogInput.Read(stickPad, 380) == MenuAction.None && analogInput.Read(stickPad, 1720) == MenuAction.Right &&
    analogInput.Read(stickPad, 1776) == MenuAction.Right, "diagonal stability and accelerated hold");
stickPad.MenuX = 0;
Check(analogInput.Read(stickPad, 1780) == MenuAction.Up && analogInput.Read(stickPad, 1860) == MenuAction.None,
    "turn resets navigation ramp");
double Travel(int rate)
{
    var motion = new StickMotion();
    motion.Sample(-1);
    return Enumerable.Range(0, rate).Sum(_ => motion.Advance(1d / rate));
}
Check(Math.Abs(Travel(30) - Travel(144)) < .01 && Travel(60) > 1100, "consistent scroll at 30, 60 and 144 Hz");
var scrollMotion = new StickMotion();
scrollMotion.Sample(.21);
Check(!scrollMotion.Moving, "right stick drift ignored");
scrollMotion.Sample(.65);
Check(scrollMotion.Advance(.016) < 0, "right stick up scrolls up");
scrollMotion.Sample(-1);
Check(scrollMotion.Advance(.016) > 0 && scrollMotion.Advance(2) <= 50, "reverse immediately and cap stalled frames");
scrollMotion.Sample(0);
for (int i = 0; i < 20; i++) scrollMotion.Advance(.016);
Check(!scrollMotion.Moving, "release settles to idle");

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
Check(!playerB.Receive(Rematch.Encode(invite), nowUtc, _ => true) && playerB.Incoming == null &&
    !playerA.Receive(Rematch.Encode(invite), nowUtc, _ => true), "accepted rematch never reopens on repeated delivery or echo");
var receiver = new Rematch();
var newer = new Rematch().Propose("new", nowUtc.AddSeconds(2));
var older = new Rematch().Propose("old", nowUtc);
Check(receiver.Receive(Rematch.Encode(newer), nowUtc.AddSeconds(3), _ => true) &&
    receiver.Resolve(true, newer.Id, false, nowUtc.AddSeconds(4)) != null &&
    !receiver.Receive(Rematch.Encode(older), nowUtc.AddSeconds(5), _ => true) &&
    !receiver.Receive(Rematch.Encode(newer), nowUtc.AddSeconds(5), _ => true),
    "declined and out-of-order offers cannot replace a newer decision");
var expired = playerB.Propose("another", nowUtc);
Check(!playerA.Receive(Rematch.Encode(expired), nowUtc.AddMinutes(3), _ => true)
    && playerB.Resolve(false, expired.Id, true, nowUtc.AddMinutes(3)) == null, "ignore late rematches");
var a = playerA.Propose("one", nowUtc);
var b = playerB.Propose("two", nowUtc);
playerA.Receive(Rematch.Encode(b), nowUtc, _ => true);
playerB.Receive(Rematch.Encode(a), nowUtc, _ => true);
Check((playerA.Incoming ?? playerA.Outgoing)?.Id == (playerB.Incoming ?? playerB.Outgoing)?.Id &&
    (playerA.Incoming == null) != (playerB.Incoming == null), "simultaneous rematch requests converge");
var winner = (playerA.Incoming ?? playerA.Outgoing)!;
playerA.Resolve(playerA.Incoming != null, winner.Id, true, nowUtc);
playerB.Resolve(playerB.Incoming != null, winner.Id, true, nowUtc);
Check(!playerA.Receive(Rematch.Encode(b), nowUtc, _ => true) &&
      !playerB.Receive(Rematch.Encode(a), nowUtc, _ => true), "simultaneous losing proposal stays dismissed");
CustomSongInfo[] sideA = [new("b"), new("A"), new("c"), new("local"), new("project") { InstalledInGame = false }];
CustomSongInfo[] sideB = [new("remote"), new("C"), new("a"), new("B"), new("project")];
foreach (var (left, right) in new[] { ("B", "C"), ("A", "a"), ("local", "C"), ("", "") })
{
    for (int series = 1; series <= 2; series++)
    {
        var one = SetlistDraft.Create(sideA, sideB, "001", "002", left, right, series);
        var two = SetlistDraft.Create(sideB, sideA, "002", "001", right, left, series);
        var order = one.Tracks.Select(s => s.SongId.ToUpperInvariant()).ToArray();
        Check(one.LocalFirst == (series == 1) && two.LocalFirst != one.LocalFirst &&
            order.SequenceEqual(two.Tracks.Select(s => s.SongId.ToUpperInvariant())) &&
            order.Order().SequenceEqual(new[] { "A", "B", "C" }), $"shared draft series {series} votes {left}/{right}");
    }
}
var shortDraft = SetlistDraft.Create(sideA.Take(2), null, "", "", null, null, 1);
Check(shortDraft.Tracks[0] == shortDraft.Tracks[2] && shortDraft.Tracks[0] != shortDraft.Tracks[1], "two-song draft rematch");
var bracketService = new TournamentBracketService();
foreach (int count in Enumerable.Range(2, 15))
{
    var bracket = bracketService.GenerateTournament("Cup", Enumerable.Range(1, count).Select(n => $"Player {n}").ToList(), []);
    if (bracketService.ScoreNext(bracket, 1, 1, "Tie", []) || bracketService.ScoreNext(bracket, -1, 0, "Bad", []))
        throw new Exception("Invalid result accepted");
    for (int i = 1; i < count; i++)
    {
        bracket = System.Text.Json.JsonSerializer.Deserialize<TournamentBracketService.Tournament>(System.Text.Json.JsonSerializer.Serialize(bracket))!;
        if (!bracketService.ScoreNext(bracket, 2, 1, "A|B", [])) throw new Exception("Lost match after reload");
    }
    Check(bracket.Matches.Count == count - 1 && bracket.Matches.Last().Winner?.Seed == 1 &&
        bracket.Matches.Select(m => m.Player2.Seed).Distinct().Count() == count - 1 &&
        !bracketService.ScoreNext(bracket, 3, 1, "Extra", []) && bracketService.ExportTournamentMarkdown(bracket).Contains("Champion"),
        $"single elimination with {count} players and restart");
}
var correction = bracketService.GenerateTournament("Cup", ["A", "B", "C", "D"], []);
bracketService.ScoreNext(correction, 2, 1, "Song", []);
bracketService.ScoreNext(correction, 2, 1, "Song", []);
Check(correction.Matches.Count == 3 && bracketService.UndoLastResult(correction) &&
    correction.Matches.Count == 2 && correction.Matches[1].Winner == null &&
    bracketService.ScoreNext(correction, 1, 2, "Song", []) && correction.Matches.Last().Player2.Name == "C",
    "correcting a semifinal rebuilds the final with the new winner");
var songHistory = new TourHistory();
for (int i = 0; i <= 500; i++)
{
    bool saved = false;
    songHistory.RecordOnce(ref saved, DateTime.Today, 30, 10, 20, i, false, i == 500 ? "TRACK" : "other", "Hard", .75);
    songHistory.RecordOnce(ref saved, DateTime.Today, 30, 10, 20, i, false, "duplicate");
}
Check(songHistory.RecentRuns.Count == 500 && songHistory.RecentRuns.Last().Score == 1 &&
    !songHistory.RunsFor("duplicate").Any(), "bounded history excludes repeat saves");
var reloadedHistory = System.Text.Json.JsonSerializer.Deserialize<TourHistory>(System.Text.Json.JsonSerializer.Serialize(songHistory))!;
Check(reloadedHistory.RunsFor("track").Single() is { Accuracy: 75, Score: 500, Difficulty: "Hard", Speed: .75 },
    "local song history survives reload with speed and difficulty");
Check(System.Text.Json.JsonSerializer.Deserialize<TourHistory>("{}")!.RecentRuns.Count == 0, "old history starts without fabricated runs");
var power = new PracticePower();
power.Resume(0);
var half = power.Advance(100, 6000);
power.Pause();
Check(half == 50 && power.Advance(half, 66000) == 50, "paused practice preserves Star Power");
power.Resume(66000);
Check(power.Advance(half, 72000) == 0, "Star Power drains after 12 active seconds");
power.Resume(0);
double charge = 100;
for (var ms = 10; ms <= 6000; ms += 10) charge = power.Advance(charge, ms);
Check(Math.Abs(charge - half) < .00001, "Star Power duration independent of redraw count");
var practice = new TourHistory();
foreach (int age in new[] { -1, 0, 0, 6, 7 })
{
    bool counted = false;
    practice.RecordOnce(ref counted, DateTime.Today.AddDays(-age), 50, 5, 25, 300, false, "practice");
}
Check(practice.PracticeWeek(DateTime.Today).SequenceEqual(new long[] { 50, 0, 0, 0, 0, 0, 100 }), "practice totals combine same-day runs and respect the seven-day boundary");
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
{
    var joins = new LobbyJoinGate();
    int comparisons = 0;
    for (int i = 0; i < 17; i++)
    {
        if (joins.Accept("peer", i * 250)) comparisons++;
        if (i == 3) Check(joins.Accept("other", 755), "other lobby remains independent");
    }
    Check(comparisons == 1, "17 join echoes in five seconds trigger one comparison");

    var limit = new RelayBackoff();
    long nowMs = 0;
    int sent = 0;
    var first = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
    Task<int> Exchange(int status, int seconds = 0) => limit.SendAsync(
        () => ++sent == 1 ? first.Task : Task.FromResult(status),
        result => result == 429 ? seconds : null, () => 429, () => nowMs, CancellationToken.None);
    var requests = Enumerable.Range(0, 479).Select(_ => Exchange(200)).ToArray();
    first.SetResult(429);
    var statuses = await Task.WhenAll(requests);
    Check(sent == 1 && statuses.All(x => x == 429), "479 concurrent relay attempts stop at first rejection");
    nowMs = 60000;
    Check(await Exchange(200) == 429 && sent == 1, "rolling minute protected");
    nowMs = 61000;
    Check(await Exchange(429, 120) == 429 && sent == 2, "retry allowed after local cooldown");
    nowMs += 119999;
    Check(await Exchange(200) == 429 && sent == 2, "longer relay retry interval respected");
    nowMs++;
    Check(await Exchange(200) == 200 && sent == 3, "suppressed requests do not extend cooldown");
}
var joinGate = new LobbyJoinGate();
Check(joinGate.Accept("B", 0) && !joinGate.Accept("b", 100) && joinGate.Accept("B", 5500),
    "repeated incoming lobby joins coalesce without blocking later requests");
for (int cancelBeat = -1; cancelBeat <= 3; cancelBeat++)
{
    var players = new[] { new LobbyReadiness(), new LobbyReadiness() };
    players[0].Select("B");
    players[1].Select("A");
    foreach (var player in players)
    {
        player.SetLocal(true, 1000);
        player.Receive(player.Peer, true, 1000, 1000);
        player.Confirm(player.Peer, 1000);
    }
    var gates = Enumerable.Range(0, 4).Select(_ => new TaskCompletionSource()).ToArray();
    var reached = Enumerable.Range(0, 2).Select(_ => Enumerable.Range(0, 4).Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray()).ToArray();
    var beats = new[] { new List<int>(), new List<int>() };
    var countdowns = players.Select((p, i) => p.CountDownAsync(p.Revision, () => true,
        beat => { beats[i].Add(beat); reached[i][beat].SetResult(); }, ms => gates[beats[i].Last()].Task)).ToArray();
    for (int beat = 3; beat >= 0; beat--)
    {
        await Task.WhenAll(reached.Select(client => client[beat].Task)).WaitAsync(TimeSpan.FromSeconds(3));
        if (beat == cancelBeat)
        {
            var cancel = players[0].SetLocal(false, 1100);
            players[1].Receive("A", false, cancel, 1100);
            players[1].Receive("A", true, 1000, 1101);
            var again = players[0].SetLocal(true, 1200);
            players[0].Confirm("B", again);
            players[1].Receive("A", true, again, 1200);
        }
        gates[beat].SetResult();
        if (beat == cancelBeat) break;
    }
    var outcomes = await Task.WhenAll(countdowns).WaitAsync(TimeSpan.FromSeconds(3));
    Check(outcomes.All(launch => launch == (cancelBeat == -1)) &&
        beats.All(list => list.SequenceEqual(new[] { 3, 2, 1, 0 }.Where(n => n >= cancelBeat))),
        cancelBeat < 0 ? "both clients complete the countdown" : $"both countdowns stop at beat {cancelBeat} even after immediate re-ready");
}
var hostReady = new LobbyReadiness();
var guestReady = new LobbyReadiness();
hostReady.Select("guest");
guestReady.Select("host");
var hStamp = hostReady.SetLocal(true, 100000);
var gStamp = guestReady.SetLocal(true, 100000);
Check(!hostReady.Receive("other", true, gStamp, 100010) &&
    !hostReady.Receive("guest", true, 1000, 100010), "ignore unrelated and stale readiness");
Check(guestReady.Receive("host", true, hStamp, 100010) && !guestReady.CanLaunch &&
    !hostReady.CanLaunch, "one-way ready cannot launch without confirmation");
Check(hostReady.Confirm("guest", hStamp) && !hostReady.CanLaunch &&
    hostReady.Receive("guest", true, gStamp, 100020) && guestReady.Confirm("host", gStamp) &&
    hostReady.CanLaunch && guestReady.CanLaunch, "two clients converge with opposite receipt ordering");
var launchRevision = hostReady.Revision;
Check(!hostReady.Receive("guest", true, gStamp, 100030) && !hostReady.Confirm("guest", hStamp) &&
    hostReady.Revision == launchRevision, "duplicate delivery cannot restart countdown");
Check(hostReady.TakeReceipt("guest", gStamp) && !hostReady.TakeReceipt("guest", gStamp) &&
    !hostReady.TakeReceipt("other", gStamp) && hostReady.Revision == launchRevision,
    "delayed direct response allows one relay receipt without a countdown echo");
var canceledStamp = guestReady.SetLocal(false, 100040);
Check(hostReady.Receive("guest", false, canceledStamp, 100045) && !hostReady.CanLaunch &&
    hostReady.Revision != launchRevision && !guestReady.CanLaunch &&
    !hostReady.Receive("guest", true, gStamp, 100050), "cancel interrupts countdown and overrides late ready");
hostReady.Select("another");
Check(!hostReady.Remote && !hostReady.Local && !hostReady.Confirm("guest", hStamp), "peer switch invalidates ready receipts");
var outgoingCompare = new LobbyCompareAttempt(false);
Check(outgoingCompare.Announce && outgoingCompare.TryAlternate() && !outgoingCompare.Announce &&
    !outgoingCompare.TryAlternate(), "one lobby announcement and bounded fallback");
var incomingCompare = new LobbyCompareAttempt(true);
Check(!incomingCompare.Announce && incomingCompare.TryAlternate() && !incomingCompare.Announce, "no lobby join echo");
var keepQueue = new List<OfflineQueuedSong>();
Check(OfflineQueuedSong.Enqueue(keepQueue, new() { FriendCode = "A", SongId = "Song", OnHold = true }) &&
    !OfflineQueuedSong.Enqueue(keepQueue, new() { FriendCode = "a", SongId = "song", KeepForever = true }) &&
    keepQueue.Single() is { OnHold: true, KeepForever: true }, "upgrade queue to keep without duplicate or unpausing");
Check(System.Text.Json.JsonSerializer.Deserialize<OfflineQueuedSong>(
    System.Text.Json.JsonSerializer.Serialize(keepQueue[0]))!.KeepForever, "preserve keep across restart");
Check(System.Text.Json.JsonSerializer.Deserialize<OfflineQueuedSong>(
    System.Text.Json.JsonSerializer.Serialize(keepQueue[0]))!.LogId == keepQueue[0].LogId &&
    new OfflineQueuedSong().LogId != keepQueue[0].LogId, "queue diagnostic ID survives restart and distinguishes transfers");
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
var anchored = new ChartTimeline([..chartLines, "Offset = -0.25", "[SyncTrack]", "{", "  0 = B 120000", "  192 = B 60000", "  384 = A 3000000", "}"]);
var anchoredGrid = anchored.AudioGrid(0);
Check(anchoredGrid[0] == -.25 && anchoredGrid[4] == .75 && anchoredGrid[8] == 2.75 &&
    anchoredGrid[16] == 4.75 && anchored.AudioGrid(4)[0] == anchoredGrid[16], "anchors preserve tempo ratios, offset and contiguous loops");
anchored.SetAnchor(192, "1");
Check(anchored.ReadAnchor(192) == "1" && anchored.Lines.Contains("  192 = B 60000"), "anchor shares tick with BPM");
anchored.Step(false);
try { anchored.SetAnchor(192, "4"); throw new Exception("Reversed anchor accepted"); }
catch (InvalidDataException) { anchored.Step(true); Check(anchored.ReadAnchor(192) == "1", "invalid anchor preserves redo"); }
anchored.SetAnchor(192, "");
Check(anchored.ReadAnchor(192) == "" && anchored.AudioGrid(0).SequenceEqual(anchoredGrid), "remove just the anchor");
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
        var kit = Directory.CreateDirectory(Path.Combine(game.GamePath, "bundle")).FullName;
        var installedTools = Directory.CreateDirectory(Path.Combine(game.GamePath, "repair")).FullName;
        Directory.CreateDirectory(Path.Combine(kit, "Audio", "Blank Audio"));
        foreach (var name in SetupFiles.CompilerFiles)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(kit, name))!);
            File.WriteAllText(Path.Combine(kit, name), "bundled");
        }
        File.WriteAllText(Path.Combine(installedTools, "ffmpeg.exe"), "keep");
        File.WriteAllText(Path.Combine(installedTools, "NAudio.dll"), "");
        Check(SetupFiles.Missing(installedTools).Contains("NAudio.dll"), "detect empty compiler file");
        SetupFiles.Restore(kit, installedTools);
        Check(SetupFiles.Missing(installedTools).Length == 0 && File.ReadAllText(Path.Combine(installedTools, "ffmpeg.exe")) == "keep", "repair missing tools without replacing healthy files");
        var bank = new byte[24 + 4 * 80 + 16];
        "FSB3"u8.CopyTo(bank);
        BitConverter.GetBytes(4).CopyTo(bank, 4);
        BitConverter.GetBytes(320).CopyTo(bank, 8);
        for (int i = 0; i < 4; i++) { bank[24 + 80*i] = 80; bank[60 + 80*i] = 4; }
        "MENU"u8.CopyTo(bank.AsSpan(bank.Length - 4));
        Check(InstalledPreview.MenuMix(bank).AsSpan().SequenceEqual("MENU"u8), "installed song uses menu mix");
        Check(InstalledPreview.MenuMix(bank[..^1]).Count == 0, "reject truncated game audio");
        var ogg = Path.Combine(game.GamePath, "hover test.ogg");
        var snippet = Path.Combine(game.GamePath, "song_preview.wav");
        var tone = new System.Diagnostics.ProcessStartInfo(args[0]) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in new[] { "-v", "error", "-f", "lavfi", "-i", "sine=frequency=440:duration=18", "-c:a", "libvorbis", ogg }) tone.ArgumentList.Add(arg);
        using var oggGen = System.Diagnostics.Process.Start(tone)!;
        await oggGen.WaitForExitAsync();
        Check(HomeSnippet.Source(game.GamePath, ogg) == ogg, "hover uses local OGG fallback");
        await HomeSnippet.DecodeAsync(args[0], ogg, snippet, default);
        var clipBytes = File.ReadAllBytes(snippet);
        int dataOffset = clipBytes.AsSpan().IndexOf("data"u8) + 8;
        Check(clipBytes.Length - dataOffset == 15 * 44100 * 4 && clipBytes.Skip(44100).Take(44100).Any(b => b != 0),
            "OGG hover produces 15 seconds of audible stereo PCM");
        Check(HomeSnippet.Source(game.GamePath, ogg) == snippet, "prepared preview takes priority");
        try { await HomeSnippet.DecodeAsync(args[0], ogg, snippet, new CancellationToken(true)); throw new Exception("cancel ignored"); }
        catch (OperationCanceledException) { Check(true, "cancel hover before decoding"); }
        var locked = await TimelineAudio.DecodeAsync(args[0], source, anchoredGrid, 1, default);
        Check(locked.Wave.Length == 44 + 44100 * 10 && locked.Peaks.Take(10).All(v => v == 0)
            && locked.Peaks.Skip(10).All(v => v > 0.05), "anchored five-second loop follows the offset and internal tempo change");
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
    var stemFolder = Directory.CreateDirectory(Path.Combine(folder, "stems", "htdemucs_6s", Path.GetFileNameWithoutExtension(audioSource))).FullName;
    var tracks = new[] { "vocals.wav", "guitar.wav", "bass.wav", "drums.wav", "other.wav", "piano.wav" };
    foreach (var stemName in tracks)
    {
        using var channelFile = File.Create(Path.Combine(stemFolder, stemName));
        channelFile.WriteByte((byte)stemName[0]);
        channelFile.SetLength(16 * 1024 * 1024);
    }
    history.SaveSources(draft with { Audio = audioSource, Chart = noteSource, Upload = true }, includeStems: true);
    var fullVersion = history.List().Single(v => v.Sources);
    File.WriteAllText(audioSource, "new audio");
    File.Delete(noteSource);
    var recovered = history.RestoreSources(fullVersion, folder);
    var restoredStems = Path.Combine(Path.GetDirectoryName(recovered.Audio)!, "stems", "htdemucs_6s", "song");
    Check(tracks.All(t => new FileInfo(Path.Combine(restoredStems, t)).Length == 16 * 1024 * 1024),
        "restore six verified stems totaling 96 MiB");
    Check(File.ReadAllText(recovered.Audio) == "original audio" && File.ReadAllText(recovered.Chart) == "original chart"
        && File.ReadAllText(audioSource) == "new audio", "recover sources in separate folder without changing current audio");
    using (var zip = System.IO.Compression.ZipFile.Open(fullVersion.Path, System.IO.Compression.ZipArchiveMode.Update))
    {
        zip.GetEntry("notes.chart")!.Delete();
        using var output = new StreamWriter(zip.CreateEntry("notes.chart").Open());
        output.Write("changed");
    }
    try { history.RestoreSources(fullVersion, folder); throw new Exception("damaged version restored"); }
    catch (InvalidDataException) { Check(Directory.GetDirectories(folder, "Studio-*").Length == 1, "reject changed chart and clean partial copy"); }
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
    if (args is ["--recycle-copy", var sourceChart] && OperatingSystem.IsWindows())
    {
        // Only recycle a fresh test directory. The supplied project is read-only.
        var disposable = Directory.CreateDirectory(Path.Combine(game.GamePath, $"GH3-Sync-recycle-test-{Guid.NewGuid():N}")).FullName;
        var chartReplica = Path.Combine(disposable, "notes.chart");
        File.Copy(sourceChart, chartReplica);
        var original = File.ReadAllBytes(chartReplica);
        var testFolders = new Dictionary<string, string> { ["project"] = disposable };
        var testItem = new RecoveredSong("fixture", "Fixture", "", "", "", "", game.GamePath, disposable, true, DateTime.UtcNow, new());
        var testRecovery = new SongRecovery(Path.Combine(game.GamePath, "recycle-test-archives"));
        var zipFile = testRecovery.Capture(testItem, testFolders)!;
        Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(disposable,
            Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin,
            Microsoft.VisualBasic.FileIO.UICancelOption.ThrowException);
        Check(!Directory.Exists(disposable), "Windows recycle removed only the disposable project");
        testRecovery.Restore(zipFile, testRecovery.List(0).Single().Song, testFolders, () => { });
        Check(File.ReadAllBytes(chartReplica).SequenceEqual(original) && File.ReadAllBytes(sourceChart).SequenceEqual(original),
            "restore recycled chart byte for byte and preserve source");
    }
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
    var tweaks = new BetterGh3TweaksService(game, new SyncLogger());
    var movies = Directory.CreateDirectory(Path.Combine(game.GamePath, "DATA", "MOVIES", "BIK")).FullName;
    File.WriteAllText(Path.Combine(game.GamePath, "GH3.exe"), "fixture");
    var logos = new[] { "atvi", "ro_logo", "ns_logo", "intro", "GH3_Intro" }
        .Select(name => Path.Combine(movies, name + ".bik.xen")).ToArray();
    foreach (var logo in logos) File.WriteAllText(logo, logo);
    var careerClip = Path.Combine(movies, "singleplayer_01.bik.xen");
    File.WriteAllText(careerClip, "career");
    Check(tweaks.SetSkipStartupMovies(true).Ok && tweaks.StartupStatus().Skipped == true &&
        logos.All(path => !File.Exists(path)) && File.Exists(careerClip), "skip only startup clips");
    Check(tweaks.SetSkipStartupMovies(false).Ok && logos.All(path => File.ReadAllText(path) == path),
        "restore all original movies");
    using (File.Open(logos.Last(), FileMode.Open, FileAccess.Read, FileShare.None))
        Check(!tweaks.SetSkipStartupMovies(true).Ok && logos.All(File.Exists), "locked movie rolls back earlier moves");
    File.WriteAllText(logos[0] + ".gh3sync-disabled", "other");
    Check(!tweaks.SetSkipStartupMovies(true).Ok && File.ReadAllText(logos[0]) == logos[0], "preserve movie conflicts");
    Directory.CreateDirectory(tweaks.DisabledDir);
    File.WriteAllText(Path.Combine(tweaks.PluginsDir, "core.dll"), "core");
    File.WriteAllText(Path.Combine(tweaks.PluginsDir, "UncappedFPS.dll"), "new");
    File.WriteAllText(Path.Combine(tweaks.DisabledDir, "UncappedFPS.dll"), "old");
    File.WriteAllText(Path.Combine(tweaks.PluginsDir, "_log.txt"), @"Loaded: plugins\uncappedfps.dll @ 00812345");
    Check(tweaks.GetPlugins().Single(p => p.VerifiedLoadedInLastLaunch).FileName == "UncappedFPS.dll",
        "no inferred core load from unrelated log entries");
    Check(!tweaks.ApplyPresetProfile("Classic").Ok &&
        File.ReadAllText(Path.Combine(tweaks.DisabledDir, "UncappedFPS.dll")) == "old", "preset reports conflicting plugins");
    var chart = Path.Combine(game.GamePath, "temp_song.pak.xen");
    service.InstallTemporarySong("fixture", new("temp"), () =>
    {
        Check(Open().CurrentState.Songs.Single().SongId == "temp", "records recovery before install");
        File.WriteAllText(chart, "temp");
        File.WriteAllText(game.CustomsPakPath, "changed");
    }, "regular");
    AppConfig.Current.Friends.Add(("regular", false));
    AppConfig.Current.Friends.Add(("trusted", true));
    Check(!Open().KeepSongPermanently("temp") && service.KeepAllSongsPermanently() == 0, "regular sync survives restart as temporary only");
    var snapshot = service.CurrentState.PreSessionCustomsPakBackup;
    Check(service.PrepareForLaunch() && service.CurrentState.Active && File.Exists(chart) &&
        File.ReadAllText(snapshot) == "original" && File.ReadAllText(game.CustomsPakPath) == "changed",
        "launch preserves live lobby chart, merged index and backup");
    var testBankPath = Path.Combine(game.GamePath, "bank.fsb.xen");
    var indexFile = Path.Combine(game.GamePath, "bank.dat.xen");
    File.WriteAllText(testBankPath, "audio");
    Check(!LibraryVerification.HasGameAudio(game.GamePath, "bank"), "bank alone is incomplete");
    File.WriteAllText(indexFile, "index");
    Check(LibraryVerification.HasGameAudio(game.GamePath, "bank"), "installed audio needs no creator project");
    File.WriteAllText(testBankPath, "");
    Check(!LibraryVerification.HasGameAudio(game.GamePath, "bank"), "empty bank triggers warning");
    service.InstallTemporarySong("fixture", new("kept"), () =>
        File.WriteAllText(Path.Combine(game.GamePath, "kept_song.pak.xen"), "chart"), "trusted");
    Check(service.CanKeepSong("kept") && !service.CanKeepSong("temp"), "mixed session keeps only trusted songs");
    var journal = Path.Combine(GH3_Sync.Environment.Root, "GH3-Sync", "temp_session.json.tmp");
    using (File.Open(journal, FileMode.Create, FileAccess.Write, FileShare.None))
    {
        Check(!service.KeepSongPermanently("kept") && service.KeepAllSongsPermanently() == 0 &&
            service.CanKeepSong("kept") && !AppConfig.IsKeptFriendSong("kept"), "failed Keep writes roll back both modes");
    }
    var keptAudio = Path.Combine(game.GamePath, "kept.fsb.xen");
    File.WriteAllText(keptAudio, "audio");
    Check(Open().HasSessionDownload("kept", "trusted") && !Open().HasSessionDownload("kept", "regular"),
        "queued retry reuses a complete session download only for the same peer");
    File.Delete(keptAudio); // Restore the missing-audio fixture for the recovery test.
    AppConfig.Current.Friends.Remove(("trusted", true));
    Check(!service.KeepSongPermanently("kept"), "removed friend cannot authorize Keep");
    AppConfig.Current.Friends.Add(("trusted", true));
    var busyAudio = Path.Combine(game.GamePath, "temp.fsb.xen");
    using (File.Open(busyAudio, FileMode.Create, FileAccess.Write, FileShare.None))
    {
        service.EndSessionAndCleanup();
        Check(service.CurrentState.Active && !service.CurrentState.CleanupPending &&
            File.ReadAllText(game.CustomsPakPath) == "changed" && File.Exists(chart) &&
            service.KeepSongPermanently("kept"), "busy audio leaves setlist intact and Keep available");
    }
    service.EndSessionAndCleanup();
    Check(service.CurrentState.CleanupPending && File.Exists(snapshot) && File.Exists(chart), "missing kept audio preserves recovery");
    File.WriteAllText(Path.Combine(game.GamePath, "kept.fsb.xen"), "audio");
    Check(!service.PrepareForLaunch() && File.Exists(snapshot), "pending recovery blocks launch without retrying cleanup");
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
    service = Open();
    service.InstallTemporarySong("fixture", new("temp"), () => File.WriteAllText(chart, "temp"), "regular");
    service.InstallTemporarySong("fixture", new("bulk"), () =>
    {
        File.WriteAllText(Path.Combine(game.GamePath, "bulk_song.pak.xen"), "chart");
        File.WriteAllText(Path.Combine(game.GamePath, "bulk.fsb.xen"), "audio");
    }, "trusted");
    Check(service.KeepAllSongsPermanently() == 1 && File.Exists(snapshot) && service.CurrentState.Active,
        "bulk Keep preserves mixed session recovery");
    Check(Open().EndSessionAndCleanup() is (1, 1, _) && !File.Exists(chart) &&
        File.Exists(Path.Combine(game.GamePath, "bulk.fsb.xen")), "mixed cleanup removes only regular song");
    File.WriteAllText(snapshot, "stale");
    AppConfig.Current.KeptFriendSongIds.Clear();
    Open().ReconcileLibraryIntegrity();
    Check(File.ReadAllText(game.CustomsPakPath) == "original\nkept\nunrelated\nbulk", "orphan snapshot leaves newer library alone");
    service = Open();
    try { service.InstallTemporarySong("fixture", new("partial"), () => throw new IOException(), "trusted"); }
    catch (IOException) { }
    Check(!Open().CanKeepSong("partial") && Open().KeepAllSongsPermanently() == 0, "interrupted installs cannot be kept");
}
finally
{
    Directory.Delete(GH3_Sync.Environment.Root, recursive: true);
}
