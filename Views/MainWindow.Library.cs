using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Button = System.Windows.Controls.Button;
using Image = System.Windows.Controls.Image;
using HorizontalAlignment = System.Windows.HorizontalAlignment;

namespace GH3_Sync.Views;

public partial class MainWindow
{
    private void SongList_Wheel(object sender, System.Windows.Input.MouseWheelEventArgs e)
    {
        if (SongsListPanel.Template.FindName("PART_ScrollViewer", SongsListPanel) is not ScrollViewer scroll &&
            (VisualTreeHelper.GetChildrenCount(SongsListPanel) == 0 ||
             VisualTreeHelper.GetChild(SongsListPanel, 0) is not Border { Child: ScrollViewer })) return;
        var view = SongsListPanel.Template.FindName("PART_ScrollViewer", SongsListPanel) as ScrollViewer
            ?? (VisualTreeHelper.GetChild(SongsListPanel, 0) as Border)?.Child as ScrollViewer;
        if (view == null || (e.Delta > 0 ? view.VerticalOffset > 0 : view.VerticalOffset < view.ScrollableHeight)) return;
        PageScroll.ScrollToVerticalOffset(PageScroll.VerticalOffset - e.Delta);
        e.Handled = true;
    }

    private void AlbumGrid_Click(object sender, RoutedEventArgs e)
    {
        AppConfig.Current.AlbumGrid = AlbumGridMode.IsChecked == true;
        AppConfig.Save();
        RenderSongs(false);
    }

    private void ClearLibrary_Click(object sender, RoutedEventArgs e)
    {
        RuleList.SelectedIndex = -1;
        SongSearchBox.Clear();
        TagFilterCombo.SelectedIndex = SmartPlaylist.SelectedIndex = 0;
        FilterSongs_Click(FilterAllBtn, e);
    }

    private void DisplaySongs(IEnumerable<CustomSongInfo> filtered, bool animate)
    {
        var scores = AppConfig.Current.LocalHighScores;
        var shared = SmartPlaylist.SelectedIndex == 7
            ? _lastPeerManifest?.Songs.Where(s => s.InstalledInGame != false).Select(s => s.SongId).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : null;
        var playlist = SmartPlaylist.SelectedIndex;
        if (RuleList.SelectedItem is PlaylistRule rule)
            filtered = filtered.Where(song => rule.Matches(song, AppConfig.GetSongTags));
        _visibleSongs = filtered.Where(song => playlist switch
        {
            1 => !scores.ContainsKey(song.SongId),
            2 => scores.TryGetValue(song.SongId, out var record) && record.Stars < 5,
            3 => scores.TryGetValue(song.SongId, out var record) && record.IsFullCombo,
            4 => !CoverCandidates(song).Any(File.Exists),
            5 => !string.IsNullOrWhiteSpace(song.ProjectDirectory),
            6 => song.InstalledInGame == true,
            7 => shared?.Contains(song.SongId) == true,
            _ => true
        }).ToList();
        _selectedExportIds.IntersectWith(_visibleSongs.Select(s => s.SongId));
        UpdateBatchSelectionBarUi(_visibleSongs.Count);
        LibraryCount.Text = $"{_visibleSongs.Count:N0} of {_allSongs.Count:N0}";
        bool grid = AlbumGridMode.IsChecked == true;
        CompactViewBtn.IsEnabled = !grid;
        var rows = new List<object>();
        void Add(IEnumerable<CustomSongInfo> songs)
        {
            if (grid) rows.AddRange(songs.Chunk(4));
            else rows.AddRange(songs);
        }
        if (_visibleSongs.Count == 0)
        {
            rows.Add(_allSongs.Count == 0 ? "Import a song to start your library" :
                playlist == 7 && shared == null ? "Connect to a friend to compare catalogs" : "No songs match these filters");
        }
        else if (AppConfig.Current.GroupByMode == "Artist")
        {
            foreach (var group in _visibleSongs.GroupBy(s => string.IsNullOrWhiteSpace(s.Artist) ? "Unknown Artist" : s.Artist.Trim(),
                StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
            {
                rows.Add($"🎸 {group.Key} ({group.Count()})");
                Add(group);
            }
        }
        else if (AppConfig.Current.GroupByMode == "Tier")
        {
            foreach (var group in _visibleSongs.GroupBy(s => _sparklineCache.TryGetValue(s.SongId, out var spark)
                ? Math.Clamp(spark.Tier, 1, 8) : 0).OrderBy(g => g.Key))
            {
                rows.Add($"{(group.Key == 0 ? "Unrated" : ChartStudioToolsService.VenueTierNames[group.Key - 1])} ({group.Count()})");
                Add(group);
            }
        }
        else Add(_visibleSongs);

        int animated = 0;
        SongsListPanel.BuildRow = item =>
        {
            if (item is string heading)
            {
                if (_visibleSongs.Count == 0)
                {
                    var action = new Button { Content = heading + "  →", Style = (Style)FindResource("FlameButton"), Margin = new Thickness(10) };
                    action.Click += (_, e) =>
                    {
                        if (_allSongs.Count == 0) NavImport.IsChecked = true;
                        else if (playlist == 7 && shared == null) NavP2P.IsChecked = true;
                        else ClearLibrary_Click(action, e);
                    };
                    return action;
                }
                return new TextBlock { Text = heading, Margin = new Thickness(8), FontWeight = FontWeights.Bold, Foreground = GetFrozenBrush("#78350F") };
            }
            if (item is CustomSongInfo[] albums)
            {
                var tiles = new UniformGrid { Columns = 4 };
                foreach (var album in albums) tiles.Children.Add(AlbumTile(album, false));
                return tiles;
            }
            var song = (CustomSongInfo)item;
            var card = AppConfig.Current.CompactSetlistView ? BuildCompactSongRow(song) : BuildSongCard(song);
            if (animate && AppConfig.Current.EnableUiAnimations && rows.Count <= 25 && animated++ < 10)
                AnimatePanelEntrance(card);
            return card;
        };
        SongsListPanel.DescribeRow = item => item switch
        {
            CustomSongInfo song => $"{song.Title} by {song.Artist}",
            CustomSongInfo[] songs => string.Join(", ", songs.Select(s => s.Title)),
            _ => item.ToString() ?? ""
        };
        SongsListPanel.ItemsSource = rows;
        IndexPadSongs();
    }

    private static ImageSource LoadCover(string path) => _albumThumbCache.Load(path, 300);

    private static IEnumerable<string> CoverCandidates(CustomSongInfo song)
    {
        if (AppConfig.Current.LocalCoverPaths.TryGetValue(song.SongId, out var custom)) yield return custom;
        yield return song.AlbumArtPath;
        if (string.IsNullOrWhiteSpace(song.ProjectDirectory)) yield break;
        foreach (var name in new[] { "album", "cover", "folder", "front", "artwork", "albumart", "background" })
            foreach (var ext in new[] { ".jpg", ".png", ".jpeg", ".bmp" })
                yield return Path.Combine(song.ProjectDirectory, name + ext);
    }

    private static readonly System.Threading.SemaphoreSlim CoverReaders = new(2);

    private static readonly System.Threading.SemaphoreSlim OnlineCoverReaders = new(2);

    private async void ReadSongCover(Border cover, CustomSongInfo song, bool allowOnline, int width)
    {
        ImageSource? image;
        await CoverReaders.WaitAsync();
        try
        {
            if (!cover.IsLoaded)
            {
                void OnLoaded(object sender, System.Windows.RoutedEventArgs args)
                {
                    cover.Loaded -= OnLoaded;
                    ReadSongCover(cover, song, allowOnline, width);
                }
                cover.Loaded += OnLoaded;
                return;
            }
            // Snapshot user preferences on the dispatcher. Only frozen images cross threads.
            var candidates = CoverCandidates(song).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            image = await Task.Run(() =>
            {
                foreach (var candidate in candidates)
                {
                    if (!File.Exists(candidate)) continue;
                    try { return _albumThumbCache.Load(candidate, width); }
                    catch (Exception ex) { System.Diagnostics.Trace.TraceWarning(ex.Message); }
                }
                var path = File.Exists(song.AudioPath) ? song.AudioPath : Gh3Service.FindSongAudioPath(song);
                if (path == null) return null;
                var key = $"embedded|{width}|{path}|{File.GetLastWriteTimeUtc(path).Ticks}";
                if (_albumThumbCache.TryGetValue(key, out var cached)) return cached;
                var bytes = AlbumArtMetadataService.TryExtractEmbeddedTags(path).EmbeddedImageBytes;
                if (bytes == null || bytes.Length == 0) return null;
                using var input = new MemoryStream(bytes);
                var bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.DecodePixelWidth = width;
                bitmap.StreamSource = input;
                bitmap.EndInit();
                bitmap.Freeze();
                _albumThumbCache.Add(key, bitmap);
                return bitmap;
            });
        }
        catch (Exception ex) { System.Diagnostics.Trace.TraceWarning(ex.Message); return; }
        finally { CoverReaders.Release(); }

        try
        {
            if (image == null && allowOnline && cover.IsLoaded)
            {
                await OnlineCoverReaders.WaitAsync();
                try
                {
                    if (cover.IsLoaded && cover.IsVisible) image = await OnlineCover(song, false);
                }
                finally { OnlineCoverReaders.Release(); }
            }
            if (image == null) return;
            cover.Background = new ImageBrush(image) { Stretch = Stretch.UniformToFill };
            cover.Child = null;
        }
        catch (Exception ex) { System.Diagnostics.Trace.TraceWarning(ex.Message); }
    }

    private static Border RecordSleeve(CustomSongInfo song, bool home)
    {
        string[] colors = ["#BF335E", "#3269BE", "#A64F18", "#0C806C", "#794ABB"];
        int index = song.SongId.Aggregate(0, (sum, c) => (sum * 31 + c) % colors.Length);
        var tint = (SolidColorBrush)GetFrozenBrush(colors[index]);
        var surface = new Grid { ClipToBounds = true };
        foreach (int diameter in new[] { 126, 112, 100, 88, 76, 60, 14 })
            surface.Children.Add(new System.Windows.Shapes.Ellipse
            {
                Width = diameter, Height = diameter, Fill = diameter == 60 ? tint : GetFrozenBrush("#12141F"),
                Stroke = GetFrozenBrush("#525466"), StrokeThickness = 1,
                HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, -24, (126 - diameter) / 2 - 19, 0)
            });
        surface.Children.Add(new TextBlock { Text = song.Title.ToUpperInvariant(), FontFamily = new System.Windows.Media.FontFamily("Impact"),
            FontSize = 18, Margin = new Thickness(8), Foreground = System.Windows.Media.Brushes.White, TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Bottom });
        return new Border { Height = home ? 144 : 106, CornerRadius = new CornerRadius(7), Child = surface,
            Background = new LinearGradientBrush(tint.Color, System.Windows.Media.Color.FromRgb(18, 18, 33), 65) };
    }

    private Button AlbumTile(CustomSongInfo song, bool home)
    {
        var content = new StackPanel();
        var cover = RecordSleeve(song, home);
        ReadSongCover(cover, song, home, 300);
        content.Children.Add(cover);
        foreach (var text in new[] { song.Title, song.Artist })
            content.Children.Add(new TextBlock { Text = text, FontWeight = text == song.Title ? FontWeights.Bold : FontWeights.Normal,
                TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(2, 4, 2, 0),
                Foreground = home ? (System.Windows.Media.Brush)FindResource("TextPrimary") : GetFrozenBrush("#37291E") });
        var tile = new Button { Content = content, Margin = new Thickness(4), Padding = new Thickness(6),
            HorizontalContentAlignment = HorizontalAlignment.Stretch, Background = System.Windows.Media.Brushes.Transparent,
            BorderThickness = new Thickness(0), ToolTip = $"{song.Artist} — {song.Title}" };
        System.Windows.Automation.AutomationProperties.SetName(tile, $"{song.Artist} — {song.Title}");
        tile.Click += (_, _) => ShowSongDetails(song);
        return tile;
    }

    private void AddSongTrend(StackPanel panel, string id)
    {
        var history = AppConfig.Current.PreviewHistory;
        var latest = history.RunsFor(id).FirstOrDefault();
        var heading = LabelText("Highway Preview  •  Accuracy");
        heading.FontWeight = FontWeights.Bold;
        heading.Margin = new Thickness(0, 18, 0, 6);
        panel.Children.Add(heading);
        if (latest == null)
        {
            panel.Children.Add(LabelText("Hit at least 15 notes in Play mode to start tracking runs."));
            return;
        }
        var runs = history.RunsFor(id).Where(r => r.Difficulty == latest.Difficulty && r.Speed == latest.Speed)
            .Take(8).Reverse().ToArray();
        var delta = runs.Length > 1 ? $"  •  {latest.Accuracy - runs[^2].Accuracy:+0.0;-0.0;0.0} pts vs previous" : "";
        panel.Children.Add(LabelText($"{latest.Difficulty}  •  {latest.Speed:0%} speed  •  {latest.Accuracy:F1}%{delta}"));
        var bars = new UniformGrid { Rows = 1, Columns = 8, Height = 85, Margin = new Thickness(0, 8, 0, 6) };
        foreach (var run in runs)
        {
            var column = new StackPanel { VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(3, 0, 3, 0),
                ToolTip = $"{run.Played:g} • {run.Hits} hits • {run.Misses} misses • {run.Score:N0} points" };
            column.Children.Add(LabelText($"{run.Accuracy:F0}%"));
            column.Children.Add(new Border { Height = Math.Max(2, run.Accuracy * .56), CornerRadius = new CornerRadius(4, 4, 0, 0),
                Background = GetFrozenBrush(ReferenceEquals(run, latest) ? "#F59E0B" : "#38BDF8") });
            bars.Children.Add(column);
        }
        panel.Children.Add(bars);
        panel.Children.Add(LabelText($"Latest • {latest.Played:g} • {latest.Score:N0} points • {latest.Streak:N0} streak\nIncludes practice and partial runs at this difficulty and speed."));
    }

    private void ShowSongDetails(CustomSongInfo song)
    {
        var panel = new StackPanel { Margin = new Thickness(22) };
        var dialog = new Window { Title = "Song details", Owner = this, Width = 500, SizeToContent = SizeToContent.Height,
            MaxHeight = 620, WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = (System.Windows.Media.Brush)FindResource("BgCard"),
            Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto } };
        var title = LabelText(song.Title);
        title.FontSize = 23;
        title.FontWeight = FontWeights.Bold;
        panel.Children.Add(title);
        var score = AppConfig.GetHighScore(song.SongId);
        panel.Children.Add(LabelText($"{song.Artist} • {song.Album} {song.Year}\n\nChart by {song.Charter}\n{song.SongId} • {song.TotalSizeBytes / 1048576d:F1} MB • {song.LastModified:d}\n" +
            (song.InstalledInGame == true ? "Installed in GH3" : "Project or incomplete installation") +
            (score == null ? "\nNo score recorded" : $"\nBest {score.BestScore:N0} • {score.Stars} stars • {score.Difficulty}")));
        AddSongTrend(panel, song.SongId);
        var controls = new WrapPanel { Margin = new Thickness(0, 14, 0, 0) };
        var favorite = new Button { Content = song.IsFavorite ? "★ Unfavorite" : "☆ Favorite",
            Style = (Style)FindResource("OutlineButton"), Margin = new Thickness(4) };
        favorite.Click += (_, _) =>
        {
            song.IsFavorite = AppConfig.ToggleFavorite(song.SongId);
            favorite.Content = song.IsFavorite ? "★ Unfavorite" : "☆ Favorite";
            if (NavHome.IsChecked == true) RefreshShelf();
            if (NavCustoms.IsChecked == true) RenderSongs(false);
        };
        controls.Children.Add(favorite);
        var test = ActionButton("Test on highway", () => PracticeSong(dialog, song));
        test.Style = (Style)FindResource("FlameButton");
        controls.Children.Add(test);
        var find = new Button { Content = "Find cover online", Style = (Style)FindResource("OutlineButton"), Margin = new Thickness(4) };
        find.Click += async (_, _) =>
        {
            find.IsEnabled = false;
            try
            {
                if (await OnlineCover(song, true) == null) { find.Content = "No cover • Retry"; return; }
                if (dialog.IsVisible) dialog.Close();
                RefreshShelf();
                if (NavCustoms.IsChecked == true) RenderSongs(false);
            }
            catch (Exception ex) { find.Content = "Retry cover search"; find.ToolTip = ex.Message; }
            finally { find.IsEnabled = true; }
        };
        controls.Children.Add(find);
        controls.Children.Add(ActionButton("Choose cover", () =>
        {
            var picker = new Microsoft.Win32.OpenFileDialog { Filter = "Cover image|*.jpg;*.jpeg;*.png;*.bmp" };
            if (picker.ShowDialog(dialog) != true) return;
            try
            {
                LoadCover(picker.FileName);
                AppConfig.Current.LocalCoverPaths[song.SongId] = picker.FileName;
                AppConfig.Save();
                dialog.Close();
                RefreshShelf();
                if (NavCustoms.IsChecked == true) RenderSongs(false);
            }
            catch (Exception ex) { GuitarHeroModalDialog.Show(ex.Message, "Could not load cover"); }
        }));
        if (AppConfig.Current.LocalCoverPaths.ContainsKey(song.SongId))
            controls.Children.Add(ActionButton("Reset cover", () =>
            {
                AppConfig.Current.LocalCoverPaths.Remove(song.SongId);
                AppConfig.Save();
                dialog.Close();
                RefreshShelf();
                if (NavCustoms.IsChecked == true) RenderSongs(false);
            }));
        if (!string.IsNullOrWhiteSpace(song.ProjectDirectory) && Directory.Exists(song.ProjectDirectory))
            controls.Children.Add(ActionButton("Chart Doctor", () => { dialog.Close(); OpenChartDoctorDialog(song); }));
        var audio = Gh3Service.FindSongAudioPath(song);
        if (audio != null) controls.Children.Add(ActionButton("Preview", () => PlayAudioPreview(audio, song.Title, song)));
        controls.Children.Add(ActionButton("Show in library", () =>
        {
            dialog.Close();
            NavCustoms.IsChecked = true;
            AlbumGridMode.IsChecked = false;
            AlbumGrid_Click(this, new RoutedEventArgs());
            ClearLibrary_Click(this, new RoutedEventArgs());
            SongSearchBox.Text = song.SongId;
        }));
        controls.Children.Add(ActionButton("Close", dialog.Close));
        panel.Children.Add(controls);
        EnableDialogPad(dialog);
        dialog.ShowDialog();
    }
}
