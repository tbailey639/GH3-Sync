using System.IO;
using System.Windows;

namespace GH3_Sync.Views;

public partial class MainWindow
{
    private int _setupStep;
    private string _setupNote = "";
    private bool _setupBusy;

    private void ShowFirstVisit()
    {
        var config = AppConfig.Current;
        if (config.WelcomeRevision >= 1) return;
        if (!IsVisible || WindowState == WindowState.Minimized)
        {
            void OnReturn(object? sender, EventArgs args)
            {
                Activated -= OnReturn;
                Dispatcher.BeginInvoke(new Action(ShowFirstVisit));
            }
            Activated += OnReturn;
            return;
        }
        var body = new System.Windows.Controls.StackPanel { Margin = new Thickness(26) };
        var welcome = new Window { Title = "Getting started", Owner = this, Width = 530,
            SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = (System.Windows.Media.Brush)FindResource("BgStage"), Content = body };
        var heading = LabelText("Welcome to GH3-Sync");
        heading.FontSize = 27;
        heading.FontWeight = FontWeights.Black;
        heading.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "AccentFlameText");
        body.Children.Add(heading);
        body.Children.Add(LabelText("Find your game, protect your career saves and build your first setlist. You can reopen this guide in Settings → General & Paths."));
        var home = new System.Windows.Controls.CheckBox { Content = "Open Home on startup", IsChecked = config.StartAtHome,
            Margin = new Thickness(0, 18, 0, 16), Foreground = (System.Windows.Media.Brush)FindResource("TextPrimary") };
        body.Children.Add(home);
        var begin = ActionButton(config.SetupStep == 0 ? "Start guided setup" : "Resume guided setup", () => welcome.DialogResult = true);
        begin.Style = (Style)FindResource("FlameButton");
        body.Children.Add(begin);
        body.Children.Add(ActionButton("Skip setup", () => welcome.Close()));
        EnableDialogPad(welcome);
        bool start = welcome.ShowDialog() == true;
        config.StartAtHome = home.IsChecked == true;
        StartAtHome.IsChecked = config.StartAtHome;
        config.WelcomeRevision = 1;
        if (start) RestartGuide(this, new());
        else
        {
            if (config.SetupStep > 0) config.SetupStep = -config.SetupStep;
            GuideCard.Visibility = SetupPanel.Visibility = Visibility.Collapsed;
            if (config.StartAtHome) NavHome.IsChecked = true;
        }
        AppConfig.Save();
    }

    private void RestartGuide(object sender, RoutedEventArgs e)
    {
        NavHome.IsChecked = true;
        ShowSetup(Math.Max(1, Math.Abs(AppConfig.Current.SetupStep)));
        PageScroll.ScrollToTop();
        SetupOpen.Focus();
    }

    private void ToggleNavigation(object sender, RoutedEventArgs e) =>
        SidebarColumn.Width = new GridLength(SidebarColumn.Width.Value > 0 ? 0 : 228);

    private void SetupOpen_Click(object sender, RoutedEventArgs e)
    {
        if (SetupPanel.Visibility == Visibility.Visible)
        {
            GuideCard.Visibility = SetupPanel.Visibility = Visibility.Collapsed;
            SetupOpen.Content = "Resume setup";
            AppConfig.Current.SetupStep = -_setupStep;
            AppConfig.Save();
            return;
        }
        int saved = AppConfig.Current.SetupStep;
        ShowSetup(saved is >= -3 and <= -1 ? -saved : 1);
    }

    private void ShowSetup(int step)
    {
        _setupStep = step;
        _setupNote = "";
        GuideCard.Visibility = SetupPanel.Visibility = step == 0 ? Visibility.Collapsed : Visibility.Visible;
        SetupOpen.Content = step == 0 ? "Guided setup" : "Pause setup";
        if (AppConfig.Current.SetupStep != step)
        {
            AppConfig.Current.SetupStep = step;
            AppConfig.Save();
        }
        if (step != 0) UpdateSetup();
        else HomeBell.Focus();
    }

    private void UpdateSetup()
    {
        var report = _gh3.VerifyGamePath(_gh3.GamePath);
        SetupProgress.Value = _setupStep;
        SetupPrevious.IsEnabled = _setupStep > 1;
        SetupNext.Content = _setupStep switch { 1 when !report.IsValid => "Skip for now", 3 => "Finish", _ => "Next" };
        SetupCreate.Visibility = _setupStep == 3 ? Visibility.Visible : Visibility.Collapsed;
        SetupAction.IsEnabled = _setupStep != 2 || report.IsValid;
        switch (_setupStep)
        {
            case 1:
                SetupHeading.Text = "1 of 3 • Locate Guitar Hero III";
                SetupInstructions.Text = "Choose the folder containing GH3.exe. You can skip this step to work on charts without a game installation.";
                SetupAction.Content = "Choose GH3 folder";
                SetupResult.Text = !report.IsValid ? "No game detected." :
                    (AppConfig.Current.StreamerPrivacyMode ? "Game detected" : _gh3.GamePath) +
                    (report.IsBetterGh3 ? " • Mod loader detected" : " • Check BetterGH3 before installing customs") +
                    (report.HasCustomsPartition ? " • Custom setlist found" : " • No custom setlist found");
                break;
            case 2:
                SetupHeading.Text = "2 of 3 • Protect your career";
                SetupInstructions.Text = "Close GH3 before backing up. A snapshot copies career saves and the current custom setlist when present. Keep a separate copy of your song audio.";
                SetupAction.Content = "Back up and verify";
                SetupResult.Text = report.IsValid ? "Optional. New players can continue without an existing save." :
                    "Go back to choose a game folder, or continue without a backup.";
                break;
            case 3:
                SetupHeading.Text = "3 of 3 • Build your setlist";
                SetupInstructions.Text = "Import an existing chart or create a song from audio. Come back to Home to finish setup.";
                SetupAction.Content = "Import songs";
                SetupResult.Text = $"{_allSongs.Count(s => s.InstalledInGame == true)} installed • {_allSongs.Count} library entries";
                break;
        }
        if (_setupNote.Length > 0) SetupResult.Text = AppConfig.Current.StreamerPrivacyMode && !_setupBusy
            ? "Setup details hidden while streaming." : _setupNote;
    }

    private void SetupPrevious_Click(object sender, RoutedEventArgs e) => ShowSetup(Math.Max(1, _setupStep - 1));
    private void SetupNext_Click(object sender, RoutedEventArgs e) => ShowSetup((_setupStep + 1) % 4);

    private async void SetupAction_Click(object sender, RoutedEventArgs e)
    {
        if (_setupBusy) return;
        if (_setupStep == 3) { NavImport.IsChecked = true; return; }
        _setupBusy = true;
        SetupPanel.IsEnabled = SetupOpen.IsEnabled = false;
        try
        {
            if (_tempSession.CurrentState.Active || _tempSession.CurrentState.CleanupPending)
                throw new InvalidOperationException("Finish the temporary lobby session and cleanup first.");
            if (_setupStep == 1)
            {
                var picker = new Microsoft.Win32.OpenFolderDialog { Title = "Choose the folder containing GH3.exe" };
                if (picker.ShowDialog(this) != true) return;
                var path = picker.FolderName;
                var report = _gh3.VerifyGamePath(path);
                if (!report.IsValid) throw new InvalidDataException(report.StatusMessage);
                if (_libraryRefresh.Busy) throw new InvalidOperationException("Wait for the library scan to finish and retry.");
                AppConfig.UpdateGamePath(path);
                SettingsGamePathBox.Text = path;
                _setupNote = "";
                UpdateGameStatus(report);
                _songsDirty = true;
                await RefreshSongsListAsync(true);
            }
            else
            {
                string game = _gh3.GamePath;
                if (!_gh3.VerifyGamePath(game).IsValid) throw new IOException("Choose a valid game folder first.");
                _setupNote = "Checking career files…";
                UpdateSetup();
                _setupNote = await Task.Run(() =>
                {
                    if (!_saves.HasSaves && !File.Exists(Path.Combine(game, "DATA", "customs.pak.xen")))
                        return "No saves or custom setlist found. Continue and make a snapshot after your first save.";
                    var backup = _saves.BackupCurrentSaves("Guided setup", gamePath: game);
                    return SaveManager.VerifySnapshot(backup.Path) +
                        (backup.IncludesCustomsPak ? " Setlist included." : " No custom setlist found.");
                });
                RefreshSaveBackups();
            }
        }
        catch (Exception ex)
        {
            _setupNote = AppConfig.Current.StreamerPrivacyMode ? "Setup could not complete. Check the folder and retry." : ex.Message;
        }
        finally
        {
            _setupBusy = false;
            SetupPanel.IsEnabled = SetupOpen.IsEnabled = true;
            UpdateHome();
        }
    }

    private void FretSymbols_Click(object sender, RoutedEventArgs e)
    {
        AppConfig.Current.FretSymbols = FretSymbolsOption.IsChecked == true;
        AppConfig.Save();
    }
}
