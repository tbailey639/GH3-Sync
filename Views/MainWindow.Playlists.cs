using System.Windows;
using System.Windows.Controls;

namespace GH3_Sync.Views;

public partial class MainWindow
{
    private void RuleList_Changed(object sender, SelectionChangedEventArgs e) => LoadRuleFields();

    private void LoadRuleFields()
    {
        var rule = RuleList.SelectedItem as PlaylistRule;
        RuleEditor.Header = rule == null ? "Custom playlists" : $"Custom playlists • {rule.Name}";
        RuleName.Text = rule?.Name ?? "";
        RuleTitle.Text = rule?.Title ?? "";
        RuleArtist.Text = rule?.Artist ?? "";
        RuleAlbum.Text = rule?.Album ?? "";
        RuleTag.Text = rule?.Tag ?? "";
        RuleFrom.Text = rule?.From?.ToString() ?? "";
        RuleThrough.Text = rule?.Through?.ToString() ?? "";
        RuleFavorites.IsChecked = rule?.Favorites == true;
        RuleInstalled.IsChecked = rule?.Installed == true;
        RenderSongs(false);
    }

    private void RuleClear_Click(object sender, RoutedEventArgs e)
    {
        if (RuleList.SelectedIndex < 0) LoadRuleFields();
        else RuleList.SelectedIndex = -1;
    }

    private void RuleDelete_Click(object sender, RoutedEventArgs e)
    {
        if (RuleList.SelectedItem is not PlaylistRule rule) return;
        if (GuitarHeroModalDialog.Show($"Delete playlist “{rule.Name}”? Songs will stay in your library.",
            "Custom playlists", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        RuleList.SelectedIndex = -1;
        AppConfig.Current.PlaylistRules.Remove(rule);
        RuleList.Items.Refresh();
        AppConfig.Save();
    }

    private void RuleSave_Click(object sender, RoutedEventArgs e)
    {
        static int? Year(string value) => string.IsNullOrWhiteSpace(value) ? null :
            int.TryParse(value, out var year) && year >= 1000 ? year : -1;
        var name = RuleName.Text.Trim();
        int? from = Year(RuleFrom.Text), through = Year(RuleThrough.Text);
        if (name.Length == 0 || from == -1 || through == -1 || from > through)
        {
            GuitarHeroModalDialog.Show("Enter a name. Leave years blank or use a four-digit range in ascending order.",
                "Custom playlists", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var rules = AppConfig.Current.PlaylistRules;
        var existing = rules.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
        if (existing != null && GuitarHeroModalDialog.Show($"Replace playlist “{name}”?", "Custom playlists",
            MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        var rule = new PlaylistRule(name, RuleArtist.Text.Trim(), RuleAlbum.Text.Trim(), RuleTitle.Text.Trim(),
            from, through, RuleFavorites.IsChecked == true, RuleInstalled.IsChecked == true, RuleTag.Text.Trim());
        RuleList.SelectedIndex = -1;
        if (existing != null) rules.Remove(existing);
        rules.Add(rule);
        RuleList.Items.Refresh();
        RuleList.SelectedItem = rule;
        AppConfig.Save();
    }
}
