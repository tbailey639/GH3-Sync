using System.Windows;
using System.Windows.Controls;

namespace GH3_Sync.Views;

public partial class MainWindow
{
    private static DownloadQueuePolicy QueuePolicy => new(AppConfig.Current.PauseQueuedDownloads, AppConfig.Current.LocalQueueOnly);
    private readonly Dictionary<string, ActiveDownload> _activeDownloads = new(StringComparer.OrdinalIgnoreCase);

    private void LocalQueue_Click(object sender, RoutedEventArgs e)
    {
        AppConfig.Current.LocalQueueOnly = LocalQueueOption.IsChecked == true;
        _logger.LogInfo($"[QUEUE] Local only={AppConfig.Current.LocalQueueOnly}.");
        AppConfig.Save();
        UpdateHome();
    }

    private void ShowDownloadLimit()
    {
        var limit = AppConfig.Current.DirectDownloadKiB;
        DownloadLimit.Text = limit.ToString();
        LimitStatus.Text = (limit == 0 ? "Unlimited" : $"{limit:N0} KiB/s per song") +
            " • Applies to new direct transfers. Use 0 for unlimited. Buffered relay traffic is excluded.";
    }

    private void DownloadLimit_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(DownloadLimit.Text, out int limit) || limit is < 0 or > DownloadReader.MaxKiB)
        {
            LimitStatus.Text = $"Choose a whole number between 0 and {DownloadReader.MaxKiB}.";
            return;
        }
        AppConfig.Current.DirectDownloadKiB = limit;
        AppConfig.Save();
        ShowDownloadLimit();
    }

    // Two views of the same operation. Never subscribe to network events for progress.
    private sealed class ActiveDownload : IDisposable
    {
        private readonly CancellationTokenSource _cancel = new();
        private readonly List<(StackPanel Parent, DockPanel Row, TextBlock Label, System.Windows.Controls.Button Button)> _views = [];
        private readonly string _title;
        private bool _finishedReading;
        public CancellationToken Token => _cancel.Token;

        public ActiveDownload(MainWindow owner, string title, bool relay, OfflineQueuedSong? queuedItem, bool batch)
        {
            _title = title;
            foreach (var parent in new[] { owner.HomeTransfers, owner.LobbyTransfers })
            {
                var row = new DockPanel { Margin = new Thickness(0, 4, 0, 6) };
                var label = owner.LabelText("");
                var button = owner.ActionButton("Cancel", () =>
                {
                    if (Token.IsCancellationRequested) return;
                    if (queuedItem != null)
                    {
                        queuedItem.OnHold = true;
                        AppConfig.Save();
                    }
                    if (batch) owner._stopAfterSong = true;
                    SetState("Canceling…", false);
                    _cancel.Cancel();
                });
                System.Windows.Automation.AutomationProperties.SetName(button, $"Cancel download of {title}");
                DockPanel.SetDock(button, Dock.Right);
                row.Children.Add(button);
                row.Children.Add(label);
                parent.Children.Add(row);
                _views.Add((parent, row, label, button));
            }
            SetState(relay ? "Waiting for buffered relay package" : "Waiting for peer");
        }

        public void SetState(string status, bool canCancel = true)
        {
            foreach (var view in _views)
            {
                view.Label.Text = $"{_title} • {status}";
                view.Button.IsEnabled = canCancel;
            }
        }

        public IProgress<DownloadProgress> Progress() => new Progress<DownloadProgress>(p =>
        {
            if (!_finishedReading && !_cancel.IsCancellationRequested) SetState(p.Display());
        });

        public void Verify()
        {
            Token.ThrowIfCancellationRequested();
            _finishedReading = true;
            SetState("Verifying package");
        }

        public void Dispose()
        {
            _finishedReading = true;
            foreach (var view in _views) view.Parent.Children.Remove(view.Row);
            _views.Clear();
            _cancel.Dispose();
        }
    }
}
