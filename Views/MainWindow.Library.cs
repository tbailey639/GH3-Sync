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
            4 => string.IsNullOrWhiteSpace(song.AlbumArtPath),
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

    private Button AlbumTile(CustomSongInfo song, bool home)
    {
        var content = new StackPanel();
        var cover = new Border { Height = 106, Background = GetFrozenBrush("#222638"), CornerRadius = new CornerRadius(6),
            Child = new TextBlock { Text = "♫", Foreground = System.Windows.Media.Brushes.White, FontSize = 38,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } };
        if (File.Exists(song.AlbumArtPath))
        {
            try
            {
                if (_albumThumbCache.Count > 350) _albumThumbCache.Clear();
                var key = $"tile|{song.AlbumArtPath}|{File.GetLastWriteTimeUtc(song.AlbumArtPath).Ticks}";
                var source = _albumThumbCache.GetOrAdd(key, _ =>
                {
                    var bitmap = new BitmapImage();
                    bitmap.BeginInit();
                    bitmap.CacheOption = BitmapCacheOption.OnLoad;
                    bitmap.DecodePixelWidth = 240;
                    bitmap.UriSource = new Uri(song.AlbumArtPath, UriKind.Absolute);
                    bitmap.EndInit();
                    bitmap.Freeze();
                    return bitmap;
                });
                cover.Child = new Image { Source = source, Stretch = Stretch.Uniform };
            }
            catch (Exception ex) { System.Diagnostics.Trace.TraceWarning(ex.Message); }
        }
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
        var controls = new WrapPanel { Margin = new Thickness(0, 14, 0, 0) };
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
        dialog.ShowDialog();
    }
}
