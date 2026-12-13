using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace GH3_Sync.Views;

public partial class MainWindow
{
    private readonly StudioHistory _drafts = new(Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.LocalApplicationData), "GH3-Sync", "StudioDrafts"));
    private readonly DispatcherTimer _draftTimer = new() { Interval = TimeSpan.FromSeconds(15) };
    private StudioDraft? _lastDraft;
    private int _creatorRevision;

    private void InitializeDrafts()
    {
        DraftAuto.IsChecked = AppConfig.Current.AutoSaveStudioDrafts;
        _draftTimer.Tick += (_, _) => SaveDraftIfChanged();
        if (DraftAuto.IsChecked == true) _draftTimer.Start();
        Closed += (_, _) => { _draftTimer.Stop(); SaveDraftIfChanged(); };
        RefreshDrafts();
    }

    private void RefreshDrafts()
    {
        try
        {
            var versions = _drafts.List();
            var selected = DraftList.SelectedItem as StudioHistory.Version;
            DraftList.ItemsSource = versions;
            DraftList.SelectedItem = versions.FirstOrDefault(v => v.Path == selected?.Path) ?? versions.FirstOrDefault();
            DraftStatus.Text = versions.Count == 0 ? "No saved versions." : $"{versions.Count} versions • Latest {versions[0].Time:G}";
        }
        catch (Exception ex) { DraftStatus.Text = ex.Message; }
    }

    private StudioDraft CaptureDraft() => new()
    {
        Audio = CrAudioPathBox.Text,
        Chart = CrChartPathBox.Text,
        Title = CrTitleBox.Text,
        Artist = CrArtistBox.Text,
        Album = CrAlbumBox.Text,
        Year = CrYearBox.Text,
        Genre = CrGenreBox.Text,
        Charter = CrCharterBox.Text,
        Bpm = CrBpmBox.Text,
        Offset = CrOffsetBox.Text,
        Install = CrAutoCompileChk.IsChecked == true,
        Stems = CrSeparateStemsChk.IsChecked == true,
        Variable = CrVariableTempoChk.IsChecked == true,
        Normalize = CrNormalizeLoudnessChk.IsChecked == true,
        Fade = CrFadeOutChk.IsChecked == true,
        Chants = CrStadiumChantsChk.IsChecked == true,
        Boss = CrBossBattleChk.IsChecked == true,
        Trade = CrTradeOffSoloChk.IsChecked == true,
        Lyrics = CrAiLyricsSectionsChk.IsChecked == true,
        Sign = CrSignCharterChk.IsChecked == true,
        Upload = ModeUploadRadio.IsChecked == true, Preset = ChartPreset.SelectedIndex,
        Feel = CrFeelCombo.SelectedIndex, Mix = CrAudioMixCombo.SelectedIndex, Focus = CrFocusCombo.SelectedIndex,
        PreviewMs = _creatorPreviewStartMs, TrimIn = _creatorTrimStartSec, TrimOut = _creatorTrimEndSec,
        TempoLocked = _tapTempoLocked, Cover = _creatorCoverArtBytes
    };

    private void SaveDraftIfChanged(bool manual = false)
    {
        if (!manual && (DraftAuto.IsChecked != true || !IsEnabled)) return;
        var draft = CaptureDraft();
        if (!manual && (draft == _lastDraft || (draft.Title.Length + draft.Artist.Length +
            draft.Audio.Length + draft.Chart.Length + draft.Album.Length == 0 && draft.Cover == null))) return;
        try
        {
            _drafts.Save(draft, !manual);
            _lastDraft = draft;
            RefreshDrafts();
            if (manual) DraftList.SelectedIndex = 0;
        }
        catch (Exception ex)
        {
            _draftTimer.Stop();
            DraftStatus.Text = $"Could not save. Toggle autosave to retry. {ex.Message}";
            ShowStageToast("Draft was not saved", ex.Message);
        }
    }

    private void DraftAuto_Click(object sender, RoutedEventArgs e)
    {
        AppConfig.Current.AutoSaveStudioDrafts = DraftAuto.IsChecked == true;
        AppConfig.Save();
        _draftTimer.IsEnabled = AppConfig.Current.AutoSaveStudioDrafts;
        SaveDraftIfChanged();
    }

    private void DraftSave_Click(object sender, RoutedEventArgs e) => SaveDraftIfChanged(manual: true);

    private void DraftDelete_Click(object sender, RoutedEventArgs e)
    {
        if (DraftList.SelectedItem is not StudioHistory.Version version) return;
        if (GuitarHeroModalDialog.Show($"Permanently delete this draft from {version.Time:G}?",
            "Draft history", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        try { File.Delete(version.Path); RefreshDrafts(); }
        catch (Exception ex) { DraftStatus.Text = ex.Message; }
    }

    private async void SourceSave_Click(object sender, RoutedEventArgs e)
    {
        var draft = CaptureDraft();
        try
        {
            DraftStatus.Text = "Copying and verifying source files…";
            IsEnabled = false;
            bool includeStems = IncludeDraftStems.IsChecked == true;
            await Task.Run(() => _drafts.SaveSources(draft, includeStems));
            RefreshDrafts();
            DraftList.SelectedIndex = 0;
        }
        catch (Exception ex) { DraftStatus.Text = $"Could not save source files. {ex.Message}"; }
        finally { IsEnabled = true; }
    }

    private async void DraftRestore_Click(object sender, RoutedEventArgs e)
    {
        if (DraftList.SelectedItem is not StudioHistory.Version version) return;
        try
        {
            var d = _drafts.Load(version);
            if (GuitarHeroModalDialog.Show($"Replace current inputs with “{d.Title}” from {version.Time:G}? Unsaved changes will be lost. Queue entries stay unchanged.",
                "Restore studio draft", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            if (version.Sources)
            {
                var picker = new Microsoft.Win32.OpenFolderDialog { Title = "Choose a parent folder for a new copy of the source files" };
                if (picker.ShowDialog(this) != true) return;
                var parent = picker.FolderName;
                DraftStatus.Text = "Restoring and verifying source files…";
                IsEnabled = false;
                try { d = await Task.Run(() => _drafts.RestoreSources(version, parent)); }
                finally { IsEnabled = true; }
            }
            _creatorRevision++;
            PageCreator_StageHud.Reset();
            StopAudioPreview();
            _editingQueueIndex = -1;
            _rechartingSong = null;
            AddToQueueBtn.Content = "+ Add to Batch Queue";
            ChartPreset.SelectedIndex = d.Preset;
            if (d.Upload) ModeUploadRadio.IsChecked = true;
            else ModeAutoGenRadio.IsChecked = true;
            CrAudioPathBox.Text = d.Audio;
            CrChartPathBox.Text = d.Chart;
            CrTitleBox.Text = d.Title;
            CrArtistBox.Text = d.Artist;
            CrAlbumBox.Text = d.Album;
            CrYearBox.Text = d.Year;
            CrGenreBox.Text = d.Genre;
            CrCharterBox.Text = d.Charter;
            CrBpmBox.Text = d.Bpm;
            CrOffsetBox.Text = d.Offset;
            CrAutoCompileChk.IsChecked = d.Install;
            CrSeparateStemsChk.IsChecked = d.Stems;
            CrVariableTempoChk.IsChecked = d.Variable;
            CrNormalizeLoudnessChk.IsChecked = d.Normalize;
            CrFadeOutChk.IsChecked = d.Fade;
            CrStadiumChantsChk.IsChecked = d.Chants;
            CrBossBattleChk.IsChecked = d.Boss;
            CrTradeOffSoloChk.IsChecked = d.Trade;
            CrAiLyricsSectionsChk.IsChecked = d.Lyrics;
            CrSignCharterChk.IsChecked = d.Sign;
            CrFeelCombo.SelectedIndex = d.Feel;
            CrAudioMixCombo.SelectedIndex = d.Mix;
            CrFocusCombo.SelectedIndex = d.Focus;
            _creatorPreviewStartMs = d.PreviewMs;
            _creatorTrimStartSec = d.TrimIn;
            _creatorTrimEndSec = d.TrimOut;
            UpdateTrimSummaryLabel();
            CrPreviewStartLabel.Text = $"Menu Preview Start: {d.PreviewMs / 1000.0:F1}s";
            _tapTempoLocked = d.TempoLocked;
            _tapTempoStamps.Clear();
            BpmStatusLabel.Text = d.TempoLocked ? "Tapped tempo locked" : "";
            _creatorCoverArtPath = null;
            _creatorCoverArtBytes = d.Cover;
            _creatorArtworkCandidates = d.Cover == null ? [] :
                [new ArtworkCandidate { ImageBytes = d.Cover, Title = d.Title, Album = d.Album, Source = "Draft" }];
            UpdateArtworkCarouselUi();
            CrResultBox.Visibility = Visibility.Collapsed;
            CrProgressLabel.Text = "";
            _lastDraft = CaptureDraft();
            DraftStatus.Text = !File.Exists(d.Audio) || (d.Upload && !File.Exists(d.Chart))
                ? "Draft restored. Select the missing audio or chart before compiling." : "Draft restored.";
        }
        catch (Exception ex) { DraftStatus.Text = $"Could not restore draft. {ex.Message}"; }
    }
}
