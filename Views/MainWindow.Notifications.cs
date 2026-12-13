using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;

namespace GH3_Sync.Views;

public partial class MainWindow
{
    private void CloseNotices(object sender, RoutedEventArgs e)
    {
        HomeBell.IsChecked = false;
        HomeBell.Focus();
    }

    private void HomeBell_Click(object sender, RoutedEventArgs e)
    {
        if (HomeBell.IsChecked != true) return;
        RefreshNotifications();
        NoticeDrawer.UpdateLayout();
        if (NoticeSearch.IsVisible) NoticeSearch.Focus();
        else NoticeDrawer.MoveFocus(new System.Windows.Input.TraversalRequest(System.Windows.Input.FocusNavigationDirection.First));
    }

    private void NoticeFilter_Changed(object sender, RoutedEventArgs e) => RefreshNotifications();

    private void NoticeRead_Click(object sender, RoutedEventArgs e)
    {
        _notifications.MarkRead();
        RefreshNotifications();
    }

    private void NoticeClear_Click(object sender, RoutedEventArgs e)
    {
        _notifications.Clear();
        NoticeSearch.Clear();
        NoticeUnread.IsChecked = false;
        RefreshNotifications();
    }

    private void RefreshNotifications()
    {
        if (NoticeRows == null || NavHome == null) return;
        bool hidden = AppConfig.Current.StreamerPrivacyMode;
        int unread = _notifications.Unread;
        HomeBell.Content = hidden || unread == 0 ? "🔔" : $"🔔  {unread}";
        NavHome.Content = "★  " + Caption("Home") + (hidden || unread == 0 ? "" : $"  ({unread})");
        NoticeTools.Visibility = hidden ? Visibility.Collapsed : Visibility.Visible;
        NoticeRows.Children.Clear();
        if (hidden) { HomeNotifications.Text = "Notifications hidden"; return; }
        if (NavHome.IsChecked != true) return;
        var entries = _notifications.Filter(NoticeSearch.Text.Trim(), NoticeUnread.IsChecked == true).ToList();
        HomeNotifications.Text = entries.Count > 0 ? $"{entries.Count} shown • {unread} unread this session" :
            NoticeUnread.IsChecked == true || NoticeSearch.Text.Trim().Length > 0 ? "No matching notifications." : "No notifications this session.";
        foreach (var entry in entries)
        {
            var row = new DockPanel { Margin = new Thickness(0, 6, 0, 2) };
            var dismiss = ActionButton("Dismiss", () => { _notifications.Dismiss(entry); RefreshNotifications(); });
            AutomationProperties.SetName(dismiss, $"Dismiss {entry.Title}");
            DockPanel.SetDock(dismiss, Dock.Right);
            row.Children.Add(dismiss);
            var body = new StackPanel();
            var title = LabelText($"{(entry.Unread ? "New • " : "")}{entry.Time:t}  {entry.Title}" +
                (entry.Count > 1 ? $" ×{entry.Count}" : ""));
            title.FontWeight = entry.Unread ? FontWeights.Bold : FontWeights.Normal;
            body.Children.Add(title);
            if (entry.Detail.Length > 0)
            {
                var detail = LabelText(entry.Detail);
                detail.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
                body.Children.Add(detail);
            }
            row.Children.Add(body);
            NoticeRows.Children.Add(row);
        }
    }
}
