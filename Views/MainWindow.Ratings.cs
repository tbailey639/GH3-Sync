using System.Windows;
using System.Windows.Controls;

namespace GH3_Sync.Views;

public partial class MainWindow
{
    private static ChartRatings? ChartVotesFor(CommunityChartEntry chart) =>
        AppConfig.Current.ChartVotes.GetValueOrDefault(chart.Md5.ToLowerInvariant());

    private void ShowChartRatings(CommunityChartEntry chart)
    {
        var id = chart.Md5.ToLowerInvariant();
        var votes = ChartVotesFor(chart) ?? new ChartRatings();
        var panel = new StackPanel { Margin = new Thickness(22) };
        var dialog = new Window
        {
            Title = "Chart ratings", Owner = this, Content = panel, Width = 540,
            SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = (System.Windows.Media.Brush)FindResource("BgCard")
        };
        var header = LabelText(chart.Name + "  •  " + chart.Artist);
        header.FontSize = 21;
        header.Foreground = (System.Windows.Media.Brush)FindResource("AccentFlameText");
        panel.Children.Add(header);
        var summary = LabelText("");
        summary.Margin = new Thickness(0, 12, 0, 8);
        panel.Children.Add(summary);
        var stars = new WrapPanel();
        panel.Children.Add(stars);
        var status = LabelText("");
        var copy = ActionButton("Copy my code", () =>
        {
            try { System.Windows.Clipboard.SetText(votes.Export(id)); status.Text = "Rating code copied."; }
            catch (Exception ex) { status.Text = ex.Message; }
        });
        void Update()
        {
            summary.Text = votes.Count == 0 ? "Choose a rating" :
                $"★ {votes.Average:F1} / 5   •   Your vote: {(votes.Mine == 0 ? "—" : votes.Mine.ToString())}   •   Imported: {votes.Shared.Count}";
            copy.IsEnabled = votes.Mine > 0;
        }
        void Save()
        {
            AppConfig.Current.ChartVotes[id] = votes;
            AppConfig.Save();
            Update();
        }
        foreach (var score in Enumerable.Range(1, 5))
            stars.Children.Add(ActionButton($"{score} ★", () =>
            {
                votes.Mine = score;
                Save();
                status.Text = "Your vote is saved on this PC.";
            }));
        stars.Children.Add(ActionButton("Clear mine", () => { votes.Mine = 0; Save(); status.Text = "Local vote cleared."; }));
        var help = LabelText("Average includes your vote and codes you paste here. Codes are unverified and contain no profile details. Nothing is uploaded.");
        help.Margin = new Thickness(0, 14, 0, 10);
        panel.Children.Add(help);
        var actions = new WrapPanel();
        actions.Children.Add(copy);
        actions.Children.Add(ActionButton("Paste rating", () =>
        {
            try
            {
                status.Text = votes.Import(id, System.Windows.Clipboard.GetText());
                Save();
            }
            catch (Exception ex) { status.Text = ex.Message; }
        }));
        actions.Children.Add(ActionButton("Clear imported", () => { votes.Shared.Clear(); Save(); status.Text = "Imported votes cleared."; }));
        actions.Children.Add(ActionButton("Done", dialog.Close));
        panel.Children.Add(actions);
        panel.Children.Add(status);
        Update();
        EnableDialogPad(dialog);
        dialog.ShowDialog();
        RenderCommunitySearchResults();
    }
}
