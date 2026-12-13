using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using ComboBox = System.Windows.Controls.ComboBox;
using HorizontalAlignment = System.Windows.HorizontalAlignment;

namespace GH3_Sync.Views;

public partial class MainWindow
{
    private void RefreshPractice()
    {
        var config = AppConfig.Current;
        int goal = config.DailyPracticeGoal > 0 ? config.DailyPracticeGoal : 100;
        var today = DateTime.Today;
        var week = config.PreviewHistory.PracticeWeek(today);
        PracticeMeter.Maximum = goal;
        PracticeMeter.Value = Math.Min(goal, week[6]);
        PracticeSummary.Text = week[6] >= goal ? $"Goal reached  •  {week[6]:N0} notes hit today" :
            $"{week[6]:N0} / {goal:N0} notes  •  {goal - week[6]:N0} to go";
        PracticeStreak.Text = $"{week.Count(hits => hits > 0)} active days  •  {week.Sum():N0} notes hit in Highway Preview";
        PracticeWeek.Children.Clear();
        for (int i = 0; i < 7; i++)
        {
            var day = today.AddDays(i - 6);
            var column = new StackPanel { VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(3,0,3,0),
                ToolTip = $"{day:D} • {week[i]:N0} notes" };
            var bar = new Border { Height = week[i] == 0 ? 3 : Math.Max(6, 40d * week[i] / Math.Max(goal, week.Max())),
                CornerRadius = new CornerRadius(4) };
            bar.SetResourceReference(Border.BackgroundProperty, week[i] >= goal ? "FlameGradient" : week[i] > 0 ? "AccentFlameText" : "BorderSubtle");
            column.Children.Add(bar);
            var label = LabelText(day.ToString("ddd"));
            label.HorizontalAlignment = HorizontalAlignment.Center;
            label.FontSize = 11;
            column.Children.Add(label);
            AutomationProperties.SetName(column, column.ToolTip.ToString());
            PracticeWeek.Children.Add(column);
        }
    }

    private void PracticeGoal_Click(object sender, RoutedEventArgs e)
    {
        var config = AppConfig.Current;
        config.DailyPracticeGoal = config.DailyPracticeGoal switch { 100 => 250, 250 => 500, 500 => 1000, _ => 100 };
        AppConfig.Save();
        RefreshPractice();
        ShowStageToast("Daily practice goal", $"{config.DailyPracticeGoal:N0} notes • Change goal cycles through 100, 250, 500 and 1,000.");
    }

    private void PracticePicker_Click(object sender, RoutedEventArgs e)
    {
        var panel = new StackPanel { Margin = new Thickness(22) };
        var dialog = new Window { Title = "Test a song", Owner = this, Width = 500,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, SizeToContent = SizeToContent.Height,
            Background = (System.Windows.Media.Brush)FindResource("BgStage"), Content = panel };
        var heading = LabelText("Highway practice");
        heading.FontSize = 23;
        heading.FontWeight = FontWeights.Black;
        panel.Children.Add(heading);
        panel.Children.Add(LabelText("Choose an existing song or browse for a .chart file. Select Playable Practice, then Play. Hit at least 15 notes on a library track to count toward today’s goal."));
        var songs = _allSongs.OrderBy(s => s.Title).ToArray();
        var choose = new ComboBox { ItemsSource = songs.Select(s => $"{s.Title} — {s.Artist}").ToArray(),
            SelectedIndex = songs.Length > 0 ? 0 : -1, Margin = new Thickness(4, 14, 4, 6) };
        AutomationProperties.SetName(choose, "Practice song");
        var recent = AppConfig.Current.PreviewHistory.RecentRuns.FirstOrDefault();
        int last = Array.FindIndex(songs, s => s.SongId == recent?.SongId);
        if (last >= 0) choose.SelectedIndex = last;
        if (songs.Length > 0)
        {
            panel.Children.Add(choose);
            panel.Children.Add(ActionButton("Open highway", () =>
            {
                if (choose.SelectedIndex >= 0) PracticeSong(dialog, songs[choose.SelectedIndex]);
            }));
        }
        panel.Children.Add(ActionButton("Browse for a .chart file", () => PracticeSong(dialog, null)));
        panel.Children.Add(ActionButton("Close", dialog.Close));
        EnableDialogPad(dialog);
        dialog.ShowDialog();
    }

    private void PracticeSong(Window dialog, CustomSongInfo? song)
    {
        try
        {
            var project = song?.ProjectDirectory;
            if (song != null && !Directory.Exists(project)) project = _gh3.FindProjectDirectory(song.SongId);
            var chart = ChartDoctorService.FindChartFileInProject(project);
            bool projectChart = chart != null;
            if (chart == null)
            {
                var picker = new Microsoft.Win32.OpenFileDialog { Filter = "Five-fret chart|*.chart",
                    Title = song == null ? "Select chart" : $"Locate the chart for {song.Title}" };
                if (picker.ShowDialog(dialog) != true) return;
                chart = picker.FileName;
            }
            var folder = Path.GetDirectoryName(chart)!;
            var audio = song == null || !projectChart ? null : Gh3Service.FindSongAudioPath(song);
            audio ??= new[] { "song.ogg", "song.mp3", "song.wav", "guitar.ogg", "guitar.wav" }
                .Select(file => Path.Combine(folder, file)).FirstOrDefault(File.Exists);
            if (audio == null && song != null) audio = Gh3Service.FindSongAudioPath(song);
            dialog.Close();
            OpenHighwayPreview(song?.Title ?? Path.GetFileNameWithoutExtension(chart), song?.Artist ?? "", chart,
                audio, folder, song?.SongId);
        }
        catch (Exception ex) { GuitarHeroModalDialog.Show(ex.Message, "Could not open highway"); }
    }
}
