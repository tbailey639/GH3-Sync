using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using HorizontalAlignment = System.Windows.HorizontalAlignment;

namespace GH3_Sync.Views;

public partial class MainWindow
{
    private bool _updatingTour;
    private int _tourMonth = DateTime.Today.Month;

    private void RefreshTour()
    {
        var history = AppConfig.Current.PreviewHistory;
        var now = DateTime.Today;
        var (quarter, hits, goal) = history.Challenge(now);
        SeasonBar.Maximum = goal;
        SeasonBar.Value = Math.Min(goal, hits);
        SeasonProgress.Text = $"Highway Preview • Q{quarter} {now.Year} • {hits:N0} notes hit • " +
            (hits >= goal ? "All three goals complete" : $"Next goal {goal:N0}");
        if (!TourPanel.IsExpanded) return;
        LoadTourYears();
    }

    private void TourExpanded(object sender, RoutedEventArgs e) => LoadTourYears();

    private void LoadTourYears()
    {
        var year = TourYear.SelectedItem as int? ?? DateTime.Today.Year;
        var years = AppConfig.Current.PreviewHistory.Months.Keys.Select(k => k / 100)
            .Where(y => y is >= 1 and <= 9999).Append(DateTime.Today.Year).Distinct().OrderDescending().ToList();
        _updatingTour = true;
        try
        {
            TourYear.ItemsSource = years;
            TourYear.SelectedItem = years.Contains(year) ? year : years[0];
        }
        finally { _updatingTour = false; }
        RenderTour();
    }

    private void TourYear_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_updatingTour) RenderTour();
    }

    private static string TourDescription(TourMonth stats) => stats.Runs == 0 ? "No recorded runs" :
        $"{stats.Runs:N0} runs • {stats.Hits:N0} hits • {stats.Accuracy:F1}% accuracy • {stats.FullCombos:N0} full combos • Best streak {stats.LongestStreak:N0} • Top score {stats.BestScore:N0}";

    private void RenderTour()
    {
        if (TourYear.SelectedItem is not int year) return;
        var months = AppConfig.Current.PreviewHistory.Year(year);
        YearSummary.Text = $"{year} • {TourDescription(TourHistory.Summary(months))}";
        long peak = Math.Max(1, months.Max(m => m.Hits));
        TourBars.Children.Clear();
        for (int i = 0; i < months.Length; i++)
        {
            int month = i + 1;
            var stats = months[i];
            var date = new DateTime(year, month, 1);
            var detail = $"{date:MMMM yyyy} • {TourDescription(stats)}";
            var column = new StackPanel();
            var plot = new Grid { Height = 78, Width = 20 };
            var bar = new Border
            {
                VerticalAlignment = VerticalAlignment.Bottom,
                Height = stats.Hits == 0 ? 0 : Math.Max(2, 78d * stats.Hits / peak),
                CornerRadius = new CornerRadius(3, 3, 0, 0)
            };
            bar.SetResourceReference(Border.BackgroundProperty, "AccentFlameText");
            plot.Children.Add(bar);
            column.Children.Add(plot);
            var caption = LabelText(date.ToString("MMM", CultureInfo.CurrentCulture));
            caption.HorizontalAlignment = HorizontalAlignment.Center;
            column.Children.Add(caption);
            var button = ActionButton("", () =>
            {
                _tourMonth = month;
                TourDetail.Text = detail;
            });
            button.Content = column;
            button.Margin = new Thickness(1);
            button.Padding = new Thickness(0, 4, 0, 4);
            button.ToolTip = detail;
            System.Windows.Automation.AutomationProperties.SetName(button, detail);
            TourBars.Children.Add(button);
            if (month == _tourMonth) TourDetail.Text = detail;
        }
    }

    private void CopyTourYear_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Windows.Clipboard.SetText($"GH3-Sync • Highway Preview • {YearSummary.Text}");
            ShowStageToast("Year in review", "Copied to clipboard.");
        }
        catch (Exception ex) { ShowStageToast("Copy failed", ex.Message); }
    }
}
