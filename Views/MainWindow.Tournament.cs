using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using TextBox = System.Windows.Controls.TextBox;

namespace GH3_Sync.Views;

public partial class MainWindow
{
    private void TournamentBracketBtn_Click(object sender, RoutedEventArgs e)
    {
        var panel = new StackPanel { Margin = new Thickness(22) };
        var scroll = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var dialog = new Window
        {
            Title = "Local tournament", Owner = this, Width = 640, Height = 660,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = scroll,
            Background = (System.Windows.Media.Brush)FindResource("BgCard")
        };
        var pool = _allSongs.Where(s => s.InstalledInGame == true).ToList();
        var config = AppConfig.Current;
        var error = LabelText("");
        AutomationProperties.SetLiveSetting(error, AutomationLiveSetting.Polite);

        void Heading(string text)
        {
            var heading = LabelText(text);
            heading.FontSize = 22;
            heading.FontWeight = FontWeights.Bold;
            panel.Children.Add(heading);
        }

        TextBox Field(string label, string value)
        {
            panel.Children.Add(LabelText(label));
            var field = new TextBox { Text = value, Margin = new Thickness(0, 4, 0, 10), Padding = new Thickness(8) };
            AutomationProperties.SetName(field, label);
            panel.Children.Add(field);
            return field;
        }

        void ScorePad(TextBox first, TextBox second)
        {
            var pad = new System.Windows.Controls.Primitives.UniformGrid { Columns = 6 };
            var target = first;
            void SelectScore(TextBox box)
            {
                target = box;
                first.BorderThickness = new Thickness(box == first ? 2 : 1);
                second.BorderThickness = new Thickness(box == second ? 2 : 1);
                first.BorderBrush = GetFrozenBrush(box == first ? "#38BDF8" : "#596779");
                second.BorderBrush = GetFrozenBrush(box == second ? "#38BDF8" : "#596779");
            }
            first.GotKeyboardFocus += (_, _) => SelectScore(first);
            second.GotKeyboardFocus += (_, _) => SelectScore(second);
            SelectScore(first);
            pad.Children.Add(ActionButton("P1", () => SelectScore(first)));
            pad.Children.Add(ActionButton("P2", () => SelectScore(second)));
            foreach (char digit in "1234567890")
                pad.Children.Add(ActionButton(digit.ToString(), () =>
                {
                    if (target.Text.Length < 12) target.Text += digit;
                }));
            pad.Children.Add(ActionButton("⌫", () =>
            {
                if (target.Text.Length > 0) target.Text = target.Text[..^1];
            }));
            pad.Children.Add(ActionButton("Clear", () => target.Clear()));
            panel.Children.Add(pad);
        }

        void Reset()
        {
            panel.Children.Clear();
            error.Text = "";
            scroll.ScrollToTop();
        }

        void Setup()
        {
            Reset();
            Heading("Local tournament");
            panel.Children.Add(LabelText("Enter 2–16 players in seed order. Top seeds get first-round byes if needed. No invitations are sent."));
            var names = config.StreamerPrivacyMode ? new List<string>() :
                _friends.Friends.Select(f => f.Username).Prepend(_friends.Profile.Username)
                    .Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.OrdinalIgnoreCase).Take(16).ToList();
            var roster = Field("One player per line", string.Join(Environment.NewLine, names));
            roster.AcceptsReturn = true;
            roster.Height = 210;
            roster.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            panel.Children.Add(error);
            var replacing = config.LocalTournament != null;
            panel.Children.Add(ActionButton(replacing ? "Replace saved bracket and start" : "Start tournament", () =>
            {
                var entrants = roster.Text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToList();
                try { config.LocalTournament = _tournamentService.GenerateTournament("World Tour", entrants, pool); }
                catch (ArgumentException ex) { error.Text = ex.Message; return; }
                AppConfig.Save();
                Render();
            }));
            if (replacing) panel.Children.Add(ActionButton("Back to saved bracket", Render));
            panel.Children.Add(ActionButton("Close", dialog.Close));
        }

        void Render()
        {
            if (config.LocalTournament is not { } t) { Setup(); return; }
            Reset();
            string Name(TournamentPlayer p) => config.StreamerPrivacyMode ? $"Player {p.Seed}" : p.Name;
            var next = t.Matches.FirstOrDefault(m => m.Winner == null);
            if (next != null)
            {
                Heading($"Round {next.Round}  •  Match {next.MatchId} of {t.PlayerCount - 1}");
                panel.Children.Add(LabelText("Highest score advances. Replay ties. Results save immediately."));
                var vetoes = string.Join("  /  ", new[] { next.BannedSong1, next.BannedSong2 }.Where(v => v != null));
                if (vetoes.Length > 0) panel.Children.Add(LabelText("Suggested vetoes  •  " + vetoes));
                var track = Field("Decider track", next.PickedSongTitle ?? "");
                var first = Field(Name(next.Player1) + " score", "");
                var second = Field(Name(next.Player2) + " score", "");
                if (config.ControllerMenus) ScorePad(first, second);
                panel.Children.Add(error);
                panel.Children.Add(ActionButton("Save result and advance", () =>
                {
                    if (!long.TryParse(first.Text, out var a) || !long.TryParse(second.Text, out var b) ||
                        !_tournamentService.ScoreNext(t, a, b, track.Text, pool))
                    {
                        error.Text = "Enter a track and two different nonnegative whole scores.";
                        return;
                    }
                    AppConfig.Save();
                    Render();
                }));
            }
            else Heading("🏆  Champion  •  " + Name(t.Matches.Last().Winner!));
            var actions = new WrapPanel();
            if (!config.StreamerPrivacyMode)
                actions.Children.Add(ActionButton("Copy bracket", () =>
                {
                    try { System.Windows.Clipboard.SetText(_tournamentService.ExportTournamentMarkdown(t)); ShowStageToast("Tournament", "Bracket copied."); }
                    catch (System.Runtime.InteropServices.ExternalException) { ShowStageToast("Tournament", "Clipboard busy. Try again."); }
                }));
            if (t.Matches.Any(m => m.Winner != null))
                actions.Children.Add(ActionButton("Undo last score", () =>
                {
                    if (_tournamentService.UndoLastResult(t)) AppConfig.Save();
                    Render();
                }));
            actions.Children.Add(ActionButton("New tournament", Setup));
            actions.Children.Add(ActionButton("Close", dialog.Close));
            panel.Children.Add(actions);
            var byes = t.Players.Where(p => !t.Matches.Any(m => m.Round == 1 && (m.Player1.Seed == p.Seed || m.Player2.Seed == p.Seed)));
            if (byes.Any()) panel.Children.Add(LabelText("First-round byes  •  " + string.Join(", ", byes.Select(Name))));
            foreach (var m in t.Matches)
            {
                var result = m.Winner == null ? "Upcoming" : $"{m.Player1Score:N0} – {m.Player2Score:N0}  •  ★ {Name(m.Winner)}";
                var row = LabelText($"R{m.Round}   {Name(m.Player1)}  vs  {Name(m.Player2)}\n{m.PickedSongTitle}  •  {result}");
                row.Margin = new Thickness(0, 10, 0, 0);
                row.Focusable = true;
                panel.Children.Add(row);
            }
        }

        Render();
        EnableDialogPad(dialog);
        dialog.ShowDialog();
    }
}
