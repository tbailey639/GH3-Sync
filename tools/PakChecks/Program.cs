using GH3_Sync;

if (args.Length != 1) throw new ArgumentException("Supply a customs.pak.xen file.");
var game = new Gh3Service();
var root = game.GamePath;
try
{
    var source = File.ReadAllBytes(args[0]);
    Directory.CreateDirectory(Path.GetDirectoryName(game.CustomsPakPath)!);
    File.WriteAllBytes(game.CustomsPakPath, source);
    AppConfig.Current.HoneycombPath = Path.Combine(AppContext.BaseDirectory, "compiler");
    var logger = new SyncLogger();
    TemporarySessionService Open()
    {
        var service = new TemporarySessionService(game, new(), logger);
        service.Stop();
        return service;
    }
    void Check(bool ok, string name)
    {
        if (!ok) throw new InvalidDataException(name);
        Console.WriteLine("PASS " + name);
    }
    string[] Slots() => CustomsPakService.ReadSlotOrder(root) ?? throw new InvalidDataException("Unreadable slot order");
    var baseline = Slots();
    Check(baseline.Length > 0, $"read {baseline.Length} slots");
    void Merge(string id) => Check(CustomsPakService.MergeSongIntoCustomsPak(root, id, id, "Fixture", logger: logger), "merge " + id);
    const string temp = "song_abcde123", other = "song_abcde124";
    var chart = Path.Combine(game.SongsPath, temp + "_song.pak.xen");
    void Install()
    {
        Open().InstallTemporarySong("fixture", new(temp), () =>
        {
            File.WriteAllText(chart, "fixture");
            Merge(temp);
        });
        Check(Slots().Contains(temp), "temporary slot visible");
    }
    var stale = game.CustomsPakPath + ".restore";
    File.WriteAllText(stale, "previous attempt");
    Install();
    var snapshot = Open().CurrentState.PreSessionCustomsPakBackup;
    var installed = File.ReadAllBytes(game.CustomsPakPath);
    File.WriteAllText(snapshot, "interrupted copy");
    Open().EndSessionAndCleanup();
    Check(Open().CurrentState.CleanupPending && File.ReadAllBytes(game.CustomsPakPath).SequenceEqual(installed)
        && File.Exists(chart) && Directory.GetFiles(Path.GetDirectoryName(stale)!, "*.restore").SequenceEqual(new[] { stale })
        && File.ReadAllText(stale) == "previous attempt", "invalid snapshot rejected and only own staging removed");
    File.WriteAllBytes(snapshot, source);
    using (File.Open(game.CustomsPakPath, FileMode.Open, FileAccess.Read, FileShare.None))
        Open().EndSessionAndCleanup();
    Check(Open().CurrentState.CleanupPending, "locked restore pending after restart");
    using (File.Open(chart, FileMode.Open, FileAccess.Read, FileShare.None))
        Open().EndSessionAndCleanup();
    Check(Open().CurrentState.CleanupPending && File.ReadAllBytes(game.CustomsPakPath).SequenceEqual(source)
        && File.Exists(snapshot), "interruption after index replacement keeps snapshot");
    Open().EndSessionAndCleanup();
    Check(!Open().CurrentState.Active && !File.Exists(chart) && File.ReadAllBytes(game.CustomsPakPath).SequenceEqual(source), "byte-exact restore after retry");
    Install();
    Merge(other);
    var expected = Slots().Where(x => x != temp).ToArray();
    Open().EndSessionAndCleanup();
    Check(!Open().CurrentState.Active && Slots().SequenceEqual(expected) && expected.Contains(other)
        && baseline.All(expected.Contains), "selective restore preserves unrelated edit and order");
    Check(File.ReadAllBytes(args[0]).SequenceEqual(source), "source unchanged");
}
finally
{
    Directory.Delete(root, recursive: true);
}
