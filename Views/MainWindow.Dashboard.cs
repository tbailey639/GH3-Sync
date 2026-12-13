using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Button = System.Windows.Controls.Button;
using Orientation = System.Windows.Controls.Orientation;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Brush = System.Windows.Media.Brush;
using Image = System.Windows.Controls.Image;

namespace GH3_Sync.Views;

public partial class MainWindow
{
    private readonly NotificationHistory _notifications = new();
    private List<CustomSongInfo> _visibleSongs = [];

    private string? _queueFile;

    private void RestoreStudioQueue()
    {
        try
        {
            var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GH3-Sync");
            Directory.CreateDirectory(root);
            var path = Path.Combine(root, "studio-queue.json");
            if (File.Exists(path))
            {
                var pending = System.Text.Json.JsonSerializer.Deserialize<List<QueuedSongItem>>(File.ReadAllText(path));
                if (pending == null || pending.Any(item => item?.Meta == null || string.IsNullOrWhiteSpace(item.AudioPath)))
                    throw new InvalidDataException("Queue file is incomplete.");
                _batchQueue.AddRange(pending);
                if (pending.Count > 0) RenderBatchQueue();
            }
            _queueFile = path;
        }
        catch (Exception ex) { ShowStageToast("Queue recovery unavailable", ex.Message); }
    }

    private void SaveStudioQueue()
    {
        if (_queueFile == null) return;
        try
        {
            var next = _queueFile + ".tmp";
            File.WriteAllText(next, System.Text.Json.JsonSerializer.Serialize(_batchQueue));
            File.Move(next, _queueFile, overwrite: true);
        }
        catch (Exception ex) { ShowStageToast("Queue was not saved", ex.Message); }
    }

    private readonly System.Windows.Threading.DispatcherTimer _effectTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };

    private void EffectLevel_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded || e.NewValue == AppConfig.Current.EffectLevel) return;
        AppConfig.Current.EffectLevel = e.NewValue;
        _effectTimer.Stop();
        _effectTimer.Start();
    }

    private void InitializeDashboard()
    {
        var config = AppConfig.Current;
        _effectTimer.Tick += (_, _) => { _effectTimer.Stop(); AppConfig.Save(); };
        EffectLevel.Value = config.EffectLevel;
        InitializeControllerMenus();
        InitializeCouch();
        FretSymbolsOption.IsChecked = config.FretSymbols;
        StartAtHome.IsChecked = config.StartAtHome;
        if (config.SetupStep is >= 1 and <= 3) ShowSetup(config.SetupStep);
        PauseDownloads.IsChecked = config.PauseQueuedDownloads;
        LocalQueueOption.IsChecked = config.LocalQueueOnly;
        ShowDownloadLimit();
        ReducedMotion.IsChecked = !config.EnableUiAnimations;
        CouchMode.IsChecked = config.LargeControls;
        RuleList.ItemsSource = config.PlaylistRules;
        AlbumGridMode.IsChecked = config.AlbumGrid;
        SimpleCreator.IsChecked = config.SimpleCreator;
        ApplyCreatorMode();
        ApplyScale();
        if (config.SetupStep is >= -3 and <= -1) SetupOpen.Content = "Resume setup";
        if (config.SetupStep > 0 || config.StartAtHome || (!_gh3.IsDetected && string.IsNullOrWhiteSpace(config.GamePath))) NavHome.IsChecked = true;
    }

    private void ApplyScale()
    {
        double scale = CouchMode.IsChecked == true ? 1.2 : 1;
        PageScroll.LayoutTransform = new ScaleTransform(scale, scale);
        PageScroll.HorizontalScrollBarVisibility = scale > 1 ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
    }

    private void HomeOptions_Click(object sender, RoutedEventArgs e)
    {
        var config = AppConfig.Current;
        config.StartAtHome = StartAtHome.IsChecked == true;
        var resumed = config.PauseQueuedDownloads && PauseDownloads.IsChecked != true;
        if (config.PauseQueuedDownloads != (PauseDownloads.IsChecked == true))
            _logger.LogInfo(PauseDownloads.IsChecked == true ? "[QUEUE] Pause after current transfer." : "[QUEUE] Resumed.");
        config.PauseQueuedDownloads = PauseDownloads.IsChecked == true;
        config.LargeControls = CouchMode.IsChecked == true;
        SettingsAnimationsChk.IsChecked = ReducedMotion.IsChecked != true;
        ApplyScale();
        AppConfig.Save();
        UpdateHome();
        if (resumed && !config.LocalQueueOnly)
            foreach (var peer in config.QueuedSongDownloads.Select(q => q.FriendCode).Distinct(StringComparer.OrdinalIgnoreCase).ToArray())
                _ = ProcessPendingQueuedDownloadsForPeerAsync(peer);
    }

    private int _downloadPage;

    private void RecordNotification(string headline, string detail)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(() => RecordNotification(headline, detail)); return; }
        if (AppConfig.Current.StreamerPrivacyMode) return;
        _notifications.Add(headline ?? "", detail ?? "", DateTime.Now);
        RefreshNotifications();
    }

    private Button? _shelf;
    private int _shelfPage;
    private const int ShelfSize = 20;

    private void Shelf_Click(object sender, RoutedEventArgs e)
    {
        _shelf = (Button)sender;
        _shelfPage = 0;
        ShelfScroll.ScrollToLeftEnd();
        RefreshShelf();
    }

    private void ShelfPrevious_Click(object sender, RoutedEventArgs e) => StepShelf(-1);
    private void ShelfNext_Click(object sender, RoutedEventArgs e) => StepShelf(1);

    private void StepShelf(int direction)
    {
        double stride = Math.Max(172, Math.Floor(ShelfScroll.ViewportWidth / 172) * 172);
        if (direction > 0 ? ShelfScroll.HorizontalOffset + 1 < ShelfScroll.ScrollableWidth : ShelfScroll.HorizontalOffset > 0)
        {
            ShelfScroll.ScrollToHorizontalOffset(ShelfScroll.HorizontalOffset + direction * stride);
            return;
        }
        _shelfPage += direction;
        RefreshShelf();
        if (direction > 0) ShelfScroll.ScrollToLeftEnd();
        else ShelfScroll.ScrollToRightEnd();
    }

    private void RefreshShelf()
    {
        var config = AppConfig.Current;
        var favorites = new HashSet<string>(config.FavoriteSongIds ?? [], StringComparer.OrdinalIgnoreCase);
        if (_shelf == null && _allSongs.Count > 0)
            _shelf = _allSongs.Any(s => favorites.Contains(s.SongId)) ? ShelfFavorites : ShelfUpdated;
        var active = _shelf ?? ShelfUpdated;
        foreach (var tab in new[] { ShelfFavorites, ShelfUpdated, ShelfPlayed })
            tab.Style = (Style)FindResource(tab == active ? "FlameButton" : "OutlineButton");

        IEnumerable<CustomSongInfo> songs = _allSongs;
        if (active == ShelfPlayed)
        {
            var order = config.PreviewHistory.RecentRuns.Select(r => r.SongId).Distinct(StringComparer.OrdinalIgnoreCase)
                .Select((id, index) => (id, index)).ToDictionary(p => p.id, p => p.index, StringComparer.OrdinalIgnoreCase);
            songs = songs.Where(s => order.ContainsKey(s.SongId)).OrderBy(s => order[s.SongId]);
        }
        else
        {
            if (active == ShelfFavorites) songs = songs.Where(s => favorites.Contains(s.SongId));
            songs = songs.OrderByDescending(s => s.LastModified);
        }
        var tracks = songs.ToList();
        int pages = Math.Max(1, (tracks.Count + ShelfSize - 1) / ShelfSize);
        _shelfPage = (_shelfPage + pages) % pages;
        int start = _shelfPage * ShelfSize;
        ShelfRange.Text = tracks.Count == 0 ? "" : $"{start + 1}–{Math.Min(start + ShelfSize, tracks.Count)} of {tracks.Count}";
        RecentTiles.Children.Clear();
        foreach (var song in tracks.Skip(start).Take(ShelfSize))
        {
            var tile = AlbumTile(song, true);
            tile.Width = 164;
            tile.Tag = song;
            AttachSample(tile, song);
            RecentTiles.Children.Add(tile);
        }
        if (tracks.Count == 0) RecentTiles.Children.Add(LabelText(active == ShelfFavorites
            ? "Star a song in My Customs to pin it here." : active == ShelfPlayed
            ? "Hit 15 notes in Highway Preview Play mode to see a track here." : "Import or create a song to start your collection."));
    }

    private void UpdateHome()
    {
        var config = AppConfig.Current;
        var queue = config.QueuedSongDownloads;
        bool privacy = config.StreamerPrivacyMode;
        ReducedMotion.IsChecked = !config.EnableUiAnimations;
        HomeTitle.Text = privacy ? Caption("Welcome back") : Caption("Welcome") + ", " + config.Username;
        HomeSummary.Text = $"{_allSongs.Count(s => s.InstalledInGame == true)} installed   •   {config.Friends.Count(f => f.IsOnlineNow)} friends online   •   {queue.Count} queued   •   Ctrl+B toggles the sidebar";
        try
        {
            var latest = _saves.GetBackups().FirstOrDefault();
            HomeSummary.Text += latest == null ? "   •   No snapshots" : $"   •   Last snapshot {latest.Timestamp}";
        }
        catch (IOException) { HomeSummary.Text += "   •   Snapshot history unavailable"; }
        catch (UnauthorizedAccessException) { HomeSummary.Text += "   •   Snapshot folder inaccessible"; }
        HomeSetup.Text = !_gh3.IsDetected ? "1. Select your GH3 folder in Game settings. Then import a song or create one from audio."
            : _allSongs.Count == 0 ? "Game detected. Import your first song or open Song Creator."
            : $"Game detected{(privacy ? "" : " • " + _gh3.GamePath)}\nChoose a song in My Customs or invite a friend through Play online.";
        if (SetupPanel.Visibility == Visibility.Visible) UpdateSetup();
        RefreshTour();
        RefreshPractice();
        var scores = config.LocalHighScores.Values;
        var daily = _allSongs.Where(s => s.InstalledInGame == true).OrderBy(s => s.SongId, StringComparer.OrdinalIgnoreCase).ToList();
        var pick = daily.Count == 0 ? null : daily[DateOnly.FromDateTime(DateTime.Today).DayNumber % daily.Count];
        TourRecap.Text = $"{scores.Count} songs scored   •   {scores.Count(s => s.IsFullCombo)} full combos   •   {scores.Select(s => s.BestStreak).DefaultIfEmpty().Max():N0} longest streak" +
            (pick == null ? "" : $"\nDaily challenge • Earn five stars on {pick.Artist} — {pick.Title}");
        RefreshNotifications();
        RefreshShelf();
        DownloadRows.Children.Clear();
        if (queue.Count == 0) DownloadRows.Children.Add(LabelText("No pending downloads. Queue songs from a friend's offline catalog."));
        const int pageSize = 25;
        var lastPage = Math.Max(0, (queue.Count - 1) / pageSize);
        _downloadPage = Math.Min(lastPage, _downloadPage);
        if (lastPage > 0)
        {
            var pages = new WrapPanel();
            var previous = ActionButton("Previous", () => { _downloadPage--; UpdateHome(); });
            var next = ActionButton("Next", () => { _downloadPage++; UpdateHome(); });
            previous.IsEnabled = _downloadPage > 0;
            next.IsEnabled = _downloadPage < lastPage;
            pages.Children.Add(previous);
            pages.Children.Add(LabelText($"Page {_downloadPage + 1} of {lastPage + 1}"));
            pages.Children.Add(next);
            DownloadRows.Children.Add(pages);
        }
        foreach (var entry in queue.Skip(_downloadPage * pageSize).Take(pageSize))
        {
            var row = new DockPanel { Margin = new Thickness(0, 4, 0, 4) };
            var cancel = ActionButton("Remove", () =>
            {
                _downloadQueue.Forget(entry);
                queue.Remove(entry);
                _logger.LogInfo($"[QUEUE] {entry.LogId} removed.");
                AppConfig.Save();
                UpdateHome();
                if (_lastPeerManifest != null) RenderPeerLibrary();
            });
            string track = $"{entry.SongTitle} by {entry.Artist}";
            System.Windows.Automation.AutomationProperties.SetName(cancel, $"Remove {track} from downloads");
            cancel.IsEnabled = !_downloadQueue.Transferring(entry);
            var controls = new WrapPanel();
            DockPanel.SetDock(controls, Dock.Right);
            foreach (var delta in new[] { -1, 1 })
            {
                var move = ActionButton(delta < 0 ? "Up" : "Down", () =>
                {
                    int position = queue.IndexOf(entry);
                    int target = position + delta;
                    if (position < 0 || target < 0 || target >= queue.Count) return;
                    (queue[position], queue[target]) = (queue[target], queue[position]);
                    _logger.LogInfo($"[QUEUE] {entry.LogId} moved to position {target + 1}.");
                    _downloadPage = target / pageSize;
                    AppConfig.Save();
                    UpdateHome();
                });
                System.Windows.Automation.AutomationProperties.SetName(move, $"Move {track} {(delta < 0 ? "up" : "down")} in downloads");
                move.IsEnabled = queue.IndexOf(entry) + delta >= 0 && queue.IndexOf(entry) + delta < queue.Count;
                controls.Children.Add(move);
            }
            var retry = ActionButton(entry.OnHold || config.LocalQueueOnly ? "Start song" : "Retry peer", () =>
                _ = ProcessPendingQueuedDownloadsForPeerAsync(entry.FriendCode,
                    entry.OnHold || config.LocalQueueOnly ? entry : null, retryPeer: true));
            System.Windows.Automation.AutomationProperties.SetName(retry, entry.OnHold || config.LocalQueueOnly
                ? $"Start download of {track}" : $"Retry all waiting downloads from the friend sharing {track}");
            retry.ToolTip = entry.OnHold || config.LocalQueueOnly
                ? "Retry just this song. Other held songs stay on hold."
                : "Retry this friend's waiting songs now. Automatic retries wait at least five minutes after a failure.";
            retry.IsEnabled = !config.PauseQueuedDownloads && !_downloadQueue.Busy(SignalingRelayService.NormalizeCode(entry.FriendCode));
            controls.Children.Add(retry);
            controls.Children.Add(cancel);
            row.Children.Add(controls);
            var status = _downloadQueue.Transferring(entry) ? "Downloading" :
                _downloadQueue.Failed(entry) ? (entry.OnHold ? "Retry needed • On hold" : "Retry needed") :
                entry.OnHold ? "On hold" : config.PauseQueuedDownloads ? "Paused" : "Waiting";
            if (entry.KeepForever) status += " • Keep Forever";
            row.Children.Add(LabelText($"{status} • {entry.Artist} — {entry.SongTitle} • {(privacy ? "Friend" : entry.FriendUsername)}"));
            DownloadRows.Children.Add(row);
        }
    }

    private TextBlock LabelText(string value) => new() { Text = value, FontFamily = new System.Windows.Media.FontFamily("Bahnschrift, Meiryo UI"), FontSize = 16, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap,
        VerticalAlignment = VerticalAlignment.Center, Foreground = (Brush)FindResource("TextPrimary") };

    private Button ActionButton(string title, Action action)
    {
        var b = new Button { Content = title, Style = (Style)FindResource("OutlineButton"), Margin = new Thickness(4) };
        b.Click += (_, _) => action();
        return b;
    }

    private void ExportDiagnostics_Click(object sender, RoutedEventArgs e)
    {
        var picker = new Microsoft.Win32.SaveFileDialog { Filter = "Text report|*.txt", FileName = "GH3-Sync-diagnostics.txt" };
        if (picker.ShowDialog(this) != true) return;
        try
        {
            File.WriteAllLines(picker.FileName, new[]
            {
                $"GH3-Sync {UpdateService.CurrentAppVersion}",
                $"Windows {Environment.OSVersion.Version} • .NET {Environment.Version}",
                $"Theme {AppConfig.Current.ThemeMode} • WPF rendering tier {RenderCapability.Tier >> 16}",
                $"GH3 detected {_gh3.IsDetected} • Direct install {AppConfig.Current.DirectInstallToGame}",
                $"Library {_allSongs.Count} • Installed {_allSongs.Count(s => s.InstalledInGame == true)}",
                _libraryRefresh.LastScan is TimeSpan elapsed
                    ? $"Last background scan {elapsed.TotalMilliseconds:F0} ms • Apply {_libraryRefresh.LastApply?.TotalMilliseconds:F0} ms"
                    : "Background scan timing unavailable",
                $"Working set {Environment.WorkingSet / 1048576} MiB • Managed heap {GC.GetTotalMemory(false) / 1048576} MiB",
                $"Pending downloads {AppConfig.Current.QueuedSongDownloads.Count} • Studio queue {_batchQueue.Count}",
                $"Temporary session {_tempSession.CurrentState.Active} • Cleanup pending {_tempSession.CurrentState.CleanupPending}"
            });
            ShowStageToast("Diagnostics exported", "Local summary saved without account details, file paths or raw logs.");
        }
        catch (Exception ex) { ShowStageToast("Export failed", ex.Message); }
    }

    private void CopyRecap_Click(object sender, RoutedEventArgs e)
    {
        try { System.Windows.Clipboard.SetText("GH3-Sync • " + TourRecap.Text); ShowStageToast("Tour recap", "Copied to clipboard."); }
        catch (Exception ex) { ShowStageToast("Copy failed", ex.Message); }
    }

    private void HomeJump_Click(object sender, RoutedEventArgs e)
    {
        var destination = (((Button)sender).Tag as string) switch
        {
            "create" => NavCreator, "import" => NavImport, "lobby" => NavP2P, "saves" => NavSaves, _ => NavSettings
        };
        destination.IsChecked = true;
    }

    private async void RefreshHome_Click(object sender, RoutedEventArgs e)
    {
        try { await RefreshSongsListAsync(true); UpdateHome(); }
        catch (Exception ex) { ShowStageToast("Scan failed", ex.Message); }
    }

    private void CreatorOptions_Click(object sender, RoutedEventArgs e)
    {
        AppConfig.Current.SimpleCreator = SimpleCreator.IsChecked == true;
        AppConfig.Save();
        ApplyCreatorMode();
    }

    private void ApplyCreatorMode()
    {
        bool simple = SimpleCreator.IsChecked == true;
        CreatorEnhancements.Visibility = simple ? Visibility.Collapsed : Visibility.Visible;
        ChartTuningRow.Visibility = simple || ModeUploadRadio.IsChecked == true ? Visibility.Collapsed : Visibility.Visible;
        ChartPreset.IsEnabled = ModeUploadRadio.IsChecked != true;
    }

    private void ChartPreset_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || ChartPreset.SelectedIndex <= 0) return;
        int preset = ChartPreset.SelectedIndex;
        CrFeelCombo.SelectedIndex = preset switch { 1 or 5 => 0, 3 => 2, _ => 1 };
        CrFocusCombo.SelectedIndex = preset switch { 3 => 1, 4 => 3, _ => 0 };
        CrStadiumChantsChk.IsChecked = preset == 5;
    }
}
