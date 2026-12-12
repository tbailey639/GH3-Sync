using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace GH3_Sync.Views;

public partial class MainWindow
{
    // Windows shell recycling needs an STA. Keep hashing and compression off the UI thread.
    private async Task<Gh3Service.DeleteSongResult> ArchiveAndRemoveAsync(CustomSongInfo song, bool project)
    {
        var completion = new TaskCompletionSource<Gh3Service.DeleteSongResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new System.Threading.Thread(() =>
        {
            try { completion.SetResult(_gh3.DeleteCustomSong(song, project, _saves, _logger, recycle: true)); }
            catch (Exception ex) { completion.SetResult(new() { Message = ex.Message }); }
        });
        worker.SetApartmentState(System.Threading.ApartmentState.STA);
        try
        {
            IsEnabled = false;
            PageCustoms_StageHud.Report(10, "ARCHIVING SONG", song.Title);
            worker.Start();
            return await completion.Task;
        }
        finally
        {
            IsEnabled = true;
            PageCustoms_StageHud.Visibility = Visibility.Collapsed;
        }
    }

    private void Recovery_Apply(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(RecoveryDays.Text, out var days) || days is < 0 or > 3650)
        {
            GuitarHeroModalDialog.Show("Choose 0 to 3650 days.", "Deleted songs", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (days > 0 && GuitarHeroModalDialog.Show($"Permanently remove archives older than {days} days now and on future refreshes?",
            "Archive retention", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        AppConfig.Current.DeletedSongRetentionDays = days;
        AppConfig.Save();
        Recovery_Refresh(sender, e);
    }

    private void Recovery_Refresh(object sender, RoutedEventArgs e)
    {
        var days = Math.Clamp(AppConfig.Current.DeletedSongRetentionDays, 0, 3650);
        RecoveryDays.Text = days.ToString();
        RecoveryRows.Children.Clear();
        try
        {
            foreach (var (file, song) in SongRecovery.Local.List(days))
            {
                var row = new DockPanel();
                var restore = ActionButton("Restore", () => RecoverSong(file, song));
                DockPanel.SetDock(restore, Dock.Right);
                row.Children.Add(restore);
                row.Children.Add(LabelText($"{song.Title} — {song.Artist}   •   {song.RemovedUtc.ToLocalTime():g}   •   {new FileInfo(file).Length / 1048576d:N1} MB"));
                RecoveryRows.Children.Add(row);
            }
            if (RecoveryRows.Children.Count == 0) RecoveryRows.Children.Add(LabelText("No deleted songs available."));
        }
        catch (Exception ex) { RecoveryRows.Children.Add(LabelText(ex.Message)); }
    }

    private async void RecoverSong(string file, RecoveredSong song)
    {
        if (_tempSession.CurrentState.Active || _tempSession.CurrentState.CleanupPending ||
            System.Diagnostics.Process.GetProcessesByName("GH3").Length > 0)
        {
            GuitarHeroModalDialog.Show("Close GH3 and finish lobby cleanup first.", "Deleted songs", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (GuitarHeroModalDialog.Show($"Restore {song.Title} to its original folders? Conflicting files will stop recovery.",
            "Restore song", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        try
        {
            IsEnabled = false;
            await Task.Run(() => _gh3.RestoreDeletedSong(file, song, _saves, _logger));
            IsEnabled = true;
            RefreshSongsList();
            RefreshSaveBackups();
            GuitarHeroModalDialog.Show("Song restored. The archive remains available.", "Deleted songs", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex) { IsEnabled = true; GuitarHeroModalDialog.Show(ex.Message, "Recovery incomplete", MessageBoxButton.OK, MessageBoxImage.Error); }
        finally { IsEnabled = true; }
    }
}
