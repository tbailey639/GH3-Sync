using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Button = System.Windows.Controls.Button;

namespace GH3_Sync.Views;

public partial class MainWindow
{
    private bool _fullscreen, _mixReady;
    private WindowState _previousState;
    private ResizeMode _previousResize;
    private WindowStyle _previousStyle;
    private long _rotateAt;
    private readonly MediaPlayer _sample = new();

    private void Fullscreen_Click(object sender, RoutedEventArgs e)
    {
        if (!_fullscreen)
        {
            _previousState = WindowState;
            _previousStyle = WindowStyle;
            _previousResize = ResizeMode;
            WindowState = WindowState.Normal;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            WindowState = WindowState.Maximized;
        }
        else
        {
            WindowState = WindowState.Normal;
            ResizeMode = _previousResize;
            WindowStyle = _previousStyle;
            WindowState = _previousState;
        }
        _fullscreen = !_fullscreen;
        if (_fullscreen) ShowStageToast("Fullscreen", "Press F11 or Escape to return to windowed mode.");
    }

    private void InitializeCouch()
    {
        var c = AppConfig.Current;
        MixPreview.Value = c.AudioPreviewVolume * 100;
        MixEffects.Value = c.EffectLevel;
        MixLights.Value = c.StageLighting;
        StageSpotlightOverlay.Opacity = MixLights.Value / 100;
        HoverSamples.IsChecked = c.HoverSamples;
        AutoFindCovers.IsChecked = c.AutoFindCovers;
        _mixReady = true;
        EffectLevel.ValueChanged += (_, _) => MixEffects.Value = EffectLevel.Value;
        PreviewMouseMove += (_, _) => ShelfInteraction();
        PreviewMouseDown += (_, _) => ShelfInteraction();
        PreviewKeyDown += (_, _) => ShelfInteraction();
        PreviewMouseWheel += (_, _) => ShelfInteraction();
        Deactivated += (_, _) => StopSample();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) => RotateShelf();
        ShelfInteraction();
        timer.Start();
        Closed += (_, _) => { timer.Stop(); StopSample(); };
    }

    private void MixChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_mixReady) return;
        if (sender == MixPreview) PlayerVolumeSlider.Value = _sample.Volume = MixPreview.Value / 100;
        if (sender == MixEffects) EffectLevel.Value = MixEffects.Value;
        if (sender == MixLights)
        {
            AppConfig.Current.StageLighting = MixLights.Value;
            StageSpotlightOverlay.Opacity = MixLights.Value / 100;
        }
        _effectTimer.Stop();
        _effectTimer.Start();
    }

    private void ShelfOptions_Click(object sender, RoutedEventArgs e)
    {
        AppConfig.Current.HoverSamples = HoverSamples.IsChecked == true;
        AppConfig.Current.AutoFindCovers = AutoFindCovers.IsChecked == true;
        AppConfig.Save();
        StopSample();
        if (sender == AutoFindCovers)
        {
            _coverAttempts.Clear();
            RefreshShelf();
        }
    }

    private void ShelfInteraction() => _rotateAt = Environment.TickCount64 + 15000;

    private void RotateShelf()
    {
        if (_sampleRequest != null || !IsActive || !PageHome.IsVisible || HomeBell.IsChecked == true || CommandPaletteOverlay.IsVisible ||
            !AppConfig.Current.EnableUiAnimations || _allSongs.Count == 0 || Environment.TickCount64 < _rotateAt) return;
        long expected = _rotateAt = Environment.TickCount64 + 8000;
        var c = AppConfig.Current;
        var tabs = new List<Button> { ShelfUpdated };
        if (_allSongs.Any(s => s.IsFavorite || c.FavoriteSongIds.Contains(s.SongId))) tabs.Add(ShelfFavorites);
        if (c.PreviewHistory.RecentRuns.Any(r => _allSongs.Any(s => s.SongId == r.SongId))) tabs.Add(ShelfPlayed);
        if (tabs.Count == 1 && ShelfScroll.ScrollableWidth <= 0 && _shelf == ShelfUpdated) return;
        var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(240));
        fade.Completed += (_, _) =>
        {
            if (_sampleRequest == null && expected == _rotateAt && IsActive && PageHome.IsVisible)
            {
                StopSample();
                if (tabs.Count > 1 || _shelf != ShelfUpdated)
                    Shelf_Click(tabs[(tabs.IndexOf(_shelf ?? ShelfUpdated) + 1) % tabs.Count], new());
                else StepShelf(1);
            }
            RecentTiles.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(320)));
        };
        RecentTiles.BeginAnimation(OpacityProperty, fade);
    }

    private CancellationTokenSource? _sampleRequest;
    private Button? _sampleTile;

    private void StopSample()
    {
        _sampleRequest?.Cancel();
        _sampleRequest = null;
        _sampleTile = null;
        _sample.Close();
        SampleStatus.Text = "";
    }

    private void AttachSample(Button tile, CustomSongInfo song)
    {
        tile.MouseLeave += (_, _) => { if (_sampleTile == tile) StopSample(); };
        tile.Unloaded += (_, _) => { if (_sampleTile == tile) StopSample(); };
        tile.Click += (_, _) => StopSample();
        tile.MouseEnter += async (_, _) =>
        {
            if (HoverSamples.IsChecked != true || !IsActive || _isPlayerPlaying) return;
            StopSample();
            _sampleTile = tile;
            using var request = _sampleRequest = new CancellationTokenSource();
            var token = request.Token;
            string temp = Path.Combine(Path.GetTempPath(), $"gh3-hover-{Guid.NewGuid():N}.wav");
            string extracted = Path.ChangeExtension(temp, ".mp3");
            var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void End(object? sender, EventArgs e) => ended.TrySetResult();
            void Fail(object? sender, ExceptionEventArgs e) => ended.TrySetException(e.ErrorException);
            try
            {
                await Task.Delay(450, token);
                if (!tile.IsMouseOver || _isPlayerPlaying) return;
                SampleStatus.Text = "Preparing preview…";
                var source = await Task.Run(() =>
                {
                    var folder = song.ProjectDirectory;
                    if (!Directory.Exists(folder)) folder = _gh3.FindProjectDirectory(song.SongId);
                    return HomeSnippet.Source(folder, song.AudioPath) ??
                        Gh3Service.FindSongAudioPath(new CustomSongInfo { ProjectDirectory = folder ?? "" });
                }, token);
                token.ThrowIfCancellationRequested();
                if (source == null)
                {
                    var music = _gh3.MusicPath;
                    bool found = await Task.Run(() => InstalledPreview.Extract(music, song.SongId,
                        HoneycombCompilerService.FindHoneycombDirectory(), extracted, token), token);
                    token.ThrowIfCancellationRequested();
                    if (!found) { SampleStatus.Text = "Missing source or game preview"; return; }
                    source = extracted;
                }
                var ff = Path.Combine(AppContext.BaseDirectory, "tools", "compiler", "ffmpeg.exe");
                if (!File.Exists(ff))
                    ff = await Task.Run(() => HoneycombCompilerService.EnsureFfmpeg(HoneycombCompilerService.FindHoneycombDirectory()), token);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                await HomeSnippet.DecodeAsync(ff, source, temp, timeout.Token);
                token.ThrowIfCancellationRequested();
                if (!tile.IsMouseOver || !IsActive || _isPlayerPlaying) return;
                _sample.Volume = PlayerVolumeSlider.Value;
                _sample.MediaEnded += End;
                _sample.MediaFailed += Fail;
                _sample.Open(new Uri(temp));
                _sample.Play();
                SampleStatus.Text = _sample.Volume == 0 ? "Preview volume is muted" : $"♫  {song.Title}";
                await ended.Task.WaitAsync(TimeSpan.FromSeconds(HomeSnippet.Seconds + 4), token);
                if (!token.IsCancellationRequested) SampleStatus.Text = "";
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex)
            {
                if (!token.IsCancellationRequested) SampleStatus.Text = "Preview unavailable • Check audio and FFmpeg";
                _logger.LogWarn(ex.Message);
            }
            finally
            {
                _sample.MediaEnded -= End;
                _sample.MediaFailed -= Fail;
                if (_sampleRequest == request)
                {
                    _sample.Close();
                    _sampleRequest = null;
                }
                foreach (var scratch in new[] { temp, extracted })
                try { File.Delete(scratch); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        };
    }

    private void UseVideoCover(string path, string title)
    {
        _creatorCoverArtPath = null;
        _creatorCoverArtBytes = null;
        _creatorArtworkCandidates = [];
        try
        {
            if (File.Exists(path))
            {
                LoadCover(path);
                _creatorCoverArtBytes = File.ReadAllBytes(path);
                _creatorArtworkCandidates.Add(new ArtworkCandidate { Title = title, Source = "Video thumbnail", ImageBytes = _creatorCoverArtBytes });
            }
        }
        catch (Exception ex) { _logger.LogWarn(ex.Message); }
        UpdateArtworkCarouselUi();
    }

    private readonly HashSet<string> _coverAttempts = new(StringComparer.OrdinalIgnoreCase);
    private async Task<ImageSource?> OnlineCover(CustomSongInfo song, bool manual)
    {
        var config = AppConfig.Current;
        if (!manual && config.LocalCoverPaths.TryGetValue(song.SongId, out var local) && File.Exists(local))
            return await Task.Run(() => LoadCover(local));
        if (!manual && (!config.AutoFindCovers || config.StreamerPrivacyMode || !PageHome.IsVisible ||
            _coverAttempts.Count >= 20 || !_coverAttempts.Add(song.SongId))) return null;
        var before = config.LocalCoverPaths.GetValueOrDefault(song.SongId);
        var result = await _albumMeta.FetchMetadataAndCoverAsync(song.Title, song.Artist, singleImage: true);
        if (result.CoverArtBytes is not { Length: > 1024 } bytes ||
            (!manual && (!config.AutoFindCovers || config.StreamerPrivacyMode)) ||
            before != config.LocalCoverPaths.GetValueOrDefault(song.SongId)) return null;
        var folder = Directory.CreateDirectory(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GH3-Sync", "Covers"));
        var file = Path.Combine(folder.FullName, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)) + ".jpg");
        if (!File.Exists(file)) await File.WriteAllBytesAsync(file, bytes);
        if (before != config.LocalCoverPaths.GetValueOrDefault(song.SongId) ||
            (!manual && (config.StreamerPrivacyMode || !config.AutoFindCovers))) return null;
        var image = await Task.Run(() => LoadCover(file));
        if (before != config.LocalCoverPaths.GetValueOrDefault(song.SongId) ||
            (!manual && (config.StreamerPrivacyMode || !config.AutoFindCovers))) return null;
        config.LocalCoverPaths[song.SongId] = file;
        AppConfig.Save();
        if (!manual && PageHome.IsVisible)
            foreach (var tile in RecentTiles.Children.OfType<Button>())
                if (tile.Tag is CustomSongInfo current && current.SongId == song.SongId &&
                    tile.Content is System.Windows.Controls.StackPanel panel && panel.Children[0] is System.Windows.Controls.Border sleeve)
                {
                    sleeve.Background = new ImageBrush(image) { Stretch = Stretch.UniformToFill };
                    sleeve.Child = null;
                }
        return image;
    }
}
