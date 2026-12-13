using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Button = System.Windows.Controls.Button;
using ComboBox = System.Windows.Controls.ComboBox;

namespace GH3_Sync.Views;

public partial class MainWindow
{
    private void EditTimeline_Click(object sender, RoutedEventArgs e)
    {
        var path = CrChartPathBox.Text;
        if (!File.Exists(path) || !Path.GetExtension(path).Equals(".chart", StringComparison.OrdinalIgnoreCase))
        {
            var picker = new Microsoft.Win32.OpenFileDialog { Filter = "Five-fret chart|*.chart" };
            if (picker.ShowDialog(this) != true) return;
            path = picker.FileName;
        }
        try { EditTimeline(path); }
        catch (Exception ex) { ShowStageToast("Could not open chart", ex.Message); }
    }

    private void EditTimeline(string source)
    {
        var chart = new ChartTimeline(File.ReadLines(source, new System.Text.UTF8Encoding(false, true)));
        var panel = new StackPanel { Margin = new Thickness(22) };
        var editor = new Window { Owner = this, Title = "ONOGAMI • " + Path.GetFileName(source),
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Width = 930, Height = 710, MinWidth = 740, MinHeight = 400,
            Background = Background, Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto } };
        var tools = new WrapPanel();
        panel.Children.Add(tools);
        var track = new ComboBox { ItemsSource = chart.Tracks, SelectedIndex = 0, Width = 140, Margin = new Thickness(4) };
        var length = new ComboBox { ItemsSource = new[] { "Tap", "¼ beat", "½ beat", "1 beat", "2 beats", "4 beats" }, SelectedIndex = 0, Width = 104, Margin = new Thickness(4) };
        tools.Children.Add(track);
        tools.Children.Add(length);
        var status = LabelText("");
        status.Margin = new Thickness(4, 10, 4, 10);
        panel.Children.Add(status);
        var refreshAudio = AddTimelineAudio(editor, panel, chart, source);
        var grid = new UniformGrid { Rows = 5, Columns = 17, Height = 208 };
        panel.Children.Add(grid);
        var hint = LabelText("Each column is ¼ beat. Choose a sustain and click to add a note. Click again to remove. Off-grid notes stay in the file.");
        hint.Margin = new Thickness(4, 12, 4, 10);
        panel.Children.Add(hint);
        long beat = 0;
        (long Offset, int Fret, long Length)[] clipboard = [];
        var markers = new WrapPanel();
        panel.Children.Add(markers);
        markers.Children.Add(LabelText("First visible beat"));
        var inputs = new Dictionary<bool, System.Windows.Controls.TextBox>();
        foreach (bool tempo in new[] { true, false })
        {
            string name = tempo ? "BPM" : "section";
            var box = new System.Windows.Controls.TextBox { Width = tempo ? 85 : 180, Margin = new Thickness(6),
                ToolTip = $"Exact {name} event at the first visible beat. Blank means no event here." };
            System.Windows.Automation.AutomationProperties.SetName(box, name);
            inputs[tempo] = box;
            markers.Children.Add(box);
            var apply = ActionButton("Set " + name, () =>
            {
                try
                {
                    chart.SetMarker(beat * chart.Resolution, tempo, box.Text);
                    box.Text = chart.ReadMarker(beat * chart.Resolution, tempo);
                    if (tempo) refreshAudio(beat);
                    hint.Text = $"Updated {name} at beat {beat + 1}.";
                }
                catch (Exception ex) { hint.Text = ex.Message; }
            });
            markers.Children.Add(apply);
            try { chart.ReadMarker(0, tempo); }
            catch (InvalidDataException)
            {
                apply.IsEnabled = box.IsEnabled = false;
                box.ToolTip = tempo ? "No supported SyncTrack block." : "No supported Events block.";
            }
        }
        var anchorTools = new WrapPanel();
        panel.Children.Add(anchorTools);
        anchorTools.Children.Add(LabelText("Anchor (seconds before chart offset)"));
        var anchor = new System.Windows.Controls.TextBox { Width = 110, Margin = new Thickness(6) };
        System.Windows.Automation.AutomationProperties.SetName(anchor, "First visible beat anchor in seconds");
        anchorTools.Children.Add(anchor);
        void ApplyAnchor(string value)
        {
            try
            {
                chart.SetAnchor(beat * chart.Resolution, value);
                anchor.Text = chart.ReadAnchor(beat * chart.Resolution);
                refreshAudio(beat);
                hint.Text = anchor.Text.Length == 0 ? $"No anchor at beat {beat + 1}." : $"Beat {beat + 1} locked at {anchor.Text} s before offset.";
            }
            catch (Exception ex) { hint.Text = ex.Message; }
        }
        anchorTools.Children.Add(ActionButton("Set anchor", () =>
        {
            if (string.IsNullOrWhiteSpace(anchor.Text)) hint.Text = "Enter a time in seconds or choose Remove anchor.";
            else ApplyAnchor(anchor.Text);
        }));
        anchorTools.Children.Add(ActionButton("Remove anchor", () => ApplyAnchor("")));
        anchorTools.IsEnabled = inputs[true].IsEnabled;
        var colors = new[] { "#22C55E", "#F87171", "#FACC15", "#60A5FA", "#FB923C" };
        var names = new[] { "G", "R", "Y", "B", "O" };
        void Draw()
        {
            refreshAudio(beat);
            grid.Children.Clear();
            if (anchorTools.IsEnabled) anchor.Text = chart.ReadAnchor(beat * chart.Resolution);
            foreach (var (tempo, box) in inputs)
                if (box.IsEnabled) box.Text = chart.ReadMarker(beat * chart.Resolution, tempo);
            var section = (string)track.SelectedItem;
            var notes = chart.Notes(section).ToLookup(n => (n.Tick, n.Fret));
            status.Text = $"Beats {beat + 1}–{beat + 4}   •   {notes.Count} fret positions   •   {chart.Resolution} ticks per beat";
            for (int row = 0; row < 5; row++)
            {
                int fret = row;
                var symbol = AppConfig.Current.FretSymbols ? FretSymbols.Labels[fret] : "●";
                var label = LabelText(AppConfig.Current.FretSymbols ? $"{names[row]} {symbol}" : names[row]);
                label.Foreground = GetFrozenBrush(colors[fret]);
                label.FontWeight = FontWeights.Bold;
                grid.Children.Add(label);
                for (int col = 0; col < 16; col++)
                {
                    long tick = beat * chart.Resolution + (long)col * chart.Resolution / 4;
                    var note = notes[(tick, fret)].FirstOrDefault();
                    bool active = notes.Contains((tick, fret));
                    var cell = new Button
                    {
                        Margin = new Thickness(col % 4 == 0 ? 6 : 1, 2, 1, 2),
                        Padding = new Thickness(0), BorderThickness = new Thickness(0),
                        Background = GetFrozenBrush(active ? colors[fret] : "#242B3D"),
                        Foreground = active ? System.Windows.Media.Brushes.Black : System.Windows.Media.Brushes.LightGray,
                        Content = active ? (note.Length > 0 ? symbol + "━" : symbol) : "·",
                        ToolTip = $"{names[fret]} • tick {tick} • sustain {note.Length}"
                    };
                    System.Windows.Automation.AutomationProperties.SetName(cell,
                        $"{FretSymbols.Names[fret]}, tick {tick}, " + (active ? $"note, sustain {note.Length}" : "empty"));
                    cell.Click += (_, _) =>
                    {
                        try
                        {
                            long sustain = (long)new[] { 0, 1, 2, 4, 8, 16 }[length.SelectedIndex] * chart.Resolution / 4;
                            bool restoreFocus = cell.IsKeyboardFocused;
                            int position = grid.Children.IndexOf(cell);
                            chart.Toggle(section, tick, fret, sustain);
                            Draw();
                            if (restoreFocus && grid.Children[position] is Button updated)
                            {
                                updated.Focus();
                                if (AppConfig.Current.ControllerMenus) Outline(updated);
                            }
                        }
                        catch (Exception ex) { hint.Text = ex.Message; }
                    };
                    grid.Children.Add(cell);
                }
            }
        }
        track.SelectionChanged += (_, _) => Draw();
        tools.Children.Add(ActionButton("‹ 4 beats", () => { beat = Math.Max(0, beat - 4); Draw(); }));
        tools.Children.Add(ActionButton("4 beats ›", () => { beat += 4; Draw(); }));
        var jump = new System.Windows.Controls.TextBox { Text = "1", Width = 68, Margin = new Thickness(4), ToolTip = "Beat number" };
        tools.Children.Add(jump);
        tools.Children.Add(ActionButton("Go", () => { if (int.TryParse(jump.Text, out var n) && n > 0) { beat = n - 1; Draw(); } }));
        tools.Children.Add(ActionButton("Undo", () => { chart.Step(false); Draw(); }));
        tools.Children.Add(ActionButton("Redo", () => { chart.Step(true); Draw(); }));
        tools.Children.Add(ActionButton("Copy 4 beats", () =>
        {
            clipboard = chart.CopyBar((string)track.SelectedItem, beat * chart.Resolution);
            hint.Text = $"Copied {clipboard.Length} fretted notes and their sustains. Other events stay in place.";
        }));
        tools.Children.Add(ActionButton("Paste notes", () =>
        {
            try
            {
                chart.PasteBar((string)track.SelectedItem, beat * chart.Resolution, clipboard);
                Draw();
                hint.Text = $"Pasted {clipboard.Length} notes starting at beat {beat + 1}.";
            }
            catch (Exception ex) { hint.Text = ex.Message; }
        }));
        if (chart.Tracks.Contains("ExpertSingle") && chart.Tracks.Length > 1)
        {
            var rebuild = ActionButton("Rebuild from Expert", () =>
            {
                var target = (string)track.SelectedItem;
                if (GuitarHeroModalDialog.Show($"Replace fretted notes in {target}, beats {beat + 1}–{beat + 4}, with a simplified Expert pattern? Undo reverses the whole edit.",
                    "Rebuild four beats", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
                try
                {
                    var count = chart.RebuildDifficultyWindow(target, beat * chart.Resolution);
                    Draw();
                    hint.Text = $"Rebuilt {count} notes from Expert. Sustains stop at the next note or end of the window.";
                }
                catch (Exception ex) { hint.Text = ex.Message; }
            });
            rebuild.ToolTip = "Choose Easy, Medium or Hard to regenerate only these four beats.";
            rebuild.IsEnabled = (string)track.SelectedItem != "ExpertSingle";
            track.SelectionChanged += (_, _) => rebuild.IsEnabled = (string)track.SelectedItem != "ExpertSingle";
            tools.Children.Add(rebuild);
        }
        bool saved = false;
        panel.Children.Add(ActionButton("Save new copy and use in Song Creator", () =>
        {
            var picker = new Microsoft.Win32.SaveFileDialog { Filter = "Chart file|*.chart", FileName = Path.GetFileNameWithoutExtension(source) + "-edit.chart" };
            if (picker.ShowDialog(editor) != true) return;
            try
            {
                using (var stream = new StreamWriter(new FileStream(picker.FileName, FileMode.CreateNew, FileAccess.Write)))
                    foreach (var line in chart.Lines) stream.WriteLine(line);
                saved = true;
                ModeUploadRadio.IsChecked = true;
                CrChartPathBox.Text = picker.FileName;
                editor.Close();
            }
            catch (Exception ex) { hint.Text = $"Use a new filename. {ex.Message}"; }
        }));
        editor.Closing += (_, e) =>
        {
            if (!saved && chart.Changed) e.Cancel = GuitarHeroModalDialog.Show("Discard unsaved chart edits?", "Close editor",
                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes;
        };
        Draw();
        EnableDialogPad(editor);
        editor.ShowDialog();
    }
}
