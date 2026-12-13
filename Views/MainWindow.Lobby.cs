using System.Windows;

namespace GH3_Sync.Views;

public partial class MainWindow
{
    private void SetlistDraftBtn_Click(object sender, RoutedEventArgs e)
    {
        var connected = CanChat;
        var peer = connected ? _conversation : "";
        var mine = connected ? _myVote : null;
        var theirs = connected ? _theirVote : null;
        var local = _allSongs.ToArray();
        var remote = connected ? _lastPeerManifest!.Songs.ToArray() : null;
        var panel = new System.Windows.Controls.StackPanel { Margin = new Thickness(22) };
        var dialog = new Window
        {
            Owner = this, Title = "Best of three", Width = 590, SizeToContent = SizeToContent.Height,
            Background = (System.Windows.Media.Brush)FindResource("BgCard"),
            WindowStartupLocation = WindowStartupLocation.CenterOwner, MaxHeight = SystemParameters.WorkArea.Height,
            Content = new System.Windows.Controls.ScrollViewer { Content = panel, VerticalScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility.Auto }
        };
        var title = LabelText("");
        title.FontSize = 22;
        title.FontWeight = FontWeights.Bold;
        panel.Children.Add(title);
        panel.Children.Add(LabelText(connected
            ? "Use the same series number on both PCs. First pick alternates each series. Compare tracks before playing. Reopen to load new votes."
            : "Local draft using installed songs. Connect to a trusted friend to draft from shared tracks and votes."));
        var picks = LabelText("");
        picks.Margin = new Thickness(0, 14, 0, 14);
        picks.FontSize = 16;
        System.Windows.Automation.AutomationProperties.SetLiveSetting(picks, System.Windows.Automation.AutomationLiveSetting.Polite);
        panel.Children.Add(picks);
        var controls = new System.Windows.Controls.WrapPanel();
        panel.Children.Add(controls);
        var status = LabelText("");
        panel.Children.Add(status);
        int series = 1;
        SetlistDraft? draft = null;
        var previous = new System.Windows.Controls.Button { Content = "Previous", Style = (Style)FindResource("OutlineButton"), Margin = new Thickness(4) };
        previous.Click += (_, _) => { if (series > 1) { series--; Draw(); } };
        controls.Children.Add(previous);
        controls.Children.Add(ActionButton("Next series", () => { series++; Draw(); }));
        controls.Children.Add(ActionButton("Copy invite", () =>
        {
            if (draft == null) return;
            var songs = draft.Tracks.Select((song, i) => $"{i + 1}. {song.Title} — {song.Artist}");
            var text = $"🎸 Join me in GH3-Sync for a best of three • Series {series}\n" + string.Join("\n", songs);
            try
            {
                System.Windows.Clipboard.SetText(text.Replace("@", "＠"));
                status.Text = "Copied for Discord. Paste it yourself to invite a friend.";
            }
            catch (System.Runtime.InteropServices.ExternalException) { status.Text = "Clipboard busy. Try again."; }
        }));
        var apply = ActionButton("Replace setlist", () =>
        {
            if (draft == null) return;
            var ids = draft.Tracks.Select(s => s.SongId).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (ids.Count > AppConfig.Current.MaxLobbyAutoSyncSongs)
            {
                status.Text = $"Raise the lobby cap to at least {ids.Count} first.";
                return;
            }
            if (connected && (!CanChat || _conversation != peer || mine != _myVote || theirs != _theirVote ||
                !ids.All(id => _lastPeerManifest!.Songs.Any(s => s.InstalledInGame != false && string.Equals(s.SongId, id, StringComparison.OrdinalIgnoreCase)))) ||
                !ids.All(id => _allSongs.Any(s => s.InstalledInGame != false && s.SongId == id)))
            {
                status.Text = "The lobby or library changed. Reopen the draft.";
                return;
            }
            AppConfig.Current.LobbySetlistIds = ids;
            AppConfig.Save();
            foreach (var song in _allSongs) song.IsInLobbySetlist = ids.Contains(song.SongId, StringComparer.OrdinalIgnoreCase);
            UpdateLobbyCounters();
            RenderSongs(false);
            dialog.Close();
            ShowStageToast("Setlist saved", $"{ids.Count} distinct songs for three rounds.");
        });
        controls.Children.Add(apply);
        controls.Children.Add(ActionButton("Close", dialog.Close));
        void Draw()
        {
            previous.IsEnabled = series > 1;
            title.Text = $"Best of three  •  Series {series}";
            draft = SetlistDraft.Create(local, remote, SignalingRelayService.NormalizeCode(AppConfig.Current.FriendCode),
                peer, mine, theirs, series);
            var labels = connected ? (draft.LocalFirst ? new[] { "You", "Friend" } : new[] { "Friend", "You" })
                : (draft.LocalFirst ? new[] { "Player 1", "Player 2" } : new[] { "Player 2", "Player 1" });
            picks.Text = string.Join("\n", draft.Tracks.Select((s, i) =>
                $"{i + 1}  •  {(i == 2 ? "Decider" : labels[i])}  •  {s.Title} — {s.Artist}"));
            status.Text = draft.Tracks[0] == draft.Tracks[2] ? "Two tracks available. The decider repeats the opening track." :
                "Replace setlist updates your local lobby selection. Ready Up stays separate.";
        }
        try { Draw(); }
        catch (InvalidOperationException ex) { ShowStageToast("Draft unavailable", ex.Message); return; }
        EnableDialogPad(dialog);
        dialog.ShowDialog();
    }

    private bool _stopAfterSong;
    private void PauseBatch_Click(object sender, RoutedEventArgs e)
    {
        _stopAfterSong = true;
        PauseBatch.IsEnabled = false;
    }

    private void MatchHistory_Expanded(object sender, RoutedEventArgs e)
    {
        var history = AppConfig.Current.MatchHistory ??= [];
        RecentMatches.Text = AppConfig.Current.StreamerPrivacyMode ? "History hidden while streaming" :
            history.Count == 0 ? "Record your match result after playing. Results stay on this PC." :
            string.Join("\n", history.Take(10));
    }

    private void RecordMatch_Click(object sender, RoutedEventArgs e)
    {
        var history = AppConfig.Current.MatchHistory ??= [];
        var outcome = (string)((System.Windows.Controls.Button)sender).Tag;
        var stats = AppConfig.Current.LifetimeStats;
        if (outcome == "Undo")
        {
            if (history.Count == 0) return;
            history.RemoveAt(0);
            stats.TotalMatchesPlayed = Math.Max(0, stats.TotalMatchesPlayed - 1);
        }
        else
        {
            var opponent = CanChat ? _noteTarget!.Username : "Local match";
            history.Insert(0, $"{DateTime.Now:g}  •  {outcome}  •  {opponent}");
            if (history.Count > 100) history.RemoveRange(100, history.Count - 100);
            stats.TotalMatchesPlayed++;
        }
        AppConfig.Save();
        MatchHistory_Expanded(sender, e);
    }

    private FriendEntry? _noteTarget;
    private string _conversation = "";
    private readonly Queue<string> _noteIds = new();
    private readonly Queue<string> _lobbyMessages = new();
    private string? _myVote, _theirVote;

    private bool CanChat => !AppConfig.Current.StreamerPrivacyMode && _noteTarget is { IsTrusted: true } && !_isLastPeerOfflineCatalog &&
        _lastPeerManifest != null && AppConfig.Current.Friends.Contains(_noteTarget);

    private void ResetLobbyNotes()
    {
        _rematch = new();
        _rematchTimer?.Stop();
        RematchButtons.IsEnabled = true;
        _noteTarget = null;
        _conversation = "";
        LobbyNotes.Visibility = Visibility.Collapsed;
        LobbyNotes.IsExpanded = false;
        NoteFeed.Text = VoteResult.Text = NoteInput.Text = "";
        VoteSong.ItemsSource = null;
        _lobbyMessages.Clear();
        _myVote = _theirVote = null;
    }

    private void RefreshLobbyNotes(LobbyComparison comparison)
    {
        if (!CanChat) { ResetLobbyNotes(); return; }
        var target = _noteTarget!;
        var key = SignalingRelayService.NormalizeCode(target.FriendCode);
        if (_conversation != key)
        {
            ResetLobbyNotes();
            _noteTarget = target;
            _conversation = key;
        }
        LobbyNotes.Visibility = Visibility.Visible;
        LobbyNotes.Header = $"Chat and vote with {target.Username}";
        var selection = VoteSong.SelectedValue;
        VoteSong.ItemsSource = _lastPeerManifest!.Songs.Where(s => s.InstalledInGame != false && comparison.LocalIds.Contains(s.SongId))
            .OrderBy(s => s.Title).ToList();
        VoteSong.SelectedValue = selection;
        DisplayVotes();
        ShowRematch();
    }

    private string? VoteTitle(string? id) => VoteSong.Items.OfType<CustomSongInfo>()
        .FirstOrDefault(s => string.Equals(s.SongId, id, StringComparison.OrdinalIgnoreCase))?.Title;

    private void DisplayVotes()
    {
        var mine = VoteTitle(_myVote);
        VoteResult.Text = mine != null && string.Equals(_myVote, _theirVote, StringComparison.OrdinalIgnoreCase)
            ? $"Both picked {mine}" : $"You • {mine ?? "Waiting"}     Friend • {VoteTitle(_theirVote) ?? "Waiting"}";
    }

    private void AddLobbyLine(string who, string text)
    {
        _lobbyMessages.Enqueue($"{who} • {text.Replace('\n',' ').Replace('\r',' ')}");
        while (_lobbyMessages.Count > 8) _lobbyMessages.Dequeue();
        NoteFeed.Text = string.Join("\n", _lobbyMessages);
    }

    private void ReceiveLobbyNote(string code, string id, string kind, string text)
    {
        if (!CanChat || code != _conversation || _noteIds.Contains(id)) return;
        _noteIds.Enqueue(id);
        while (_noteIds.Count > 128) _noteIds.Dequeue();
        if (kind == "vote") { _theirVote = text; DisplayVotes(); }
        else if (kind == "message") AddLobbyLine(_noteTarget!.Username, text);
        else if (kind == "rematch")
        {
            if (!_rematch.Receive(text, DateTimeOffset.UtcNow, song => VoteTitle(song) != null)) return;
            ShowRematch();
        }
        else if (kind is "accept-rematch" or "decline-rematch")
        {
            if (!FinishRematch(false, text, kind == "accept-rematch")) return;
        }
        else return;
        if (!LobbyNotes.IsExpanded) LobbyNotes.Header = $"New activity • {_noteTarget!.Username}";
    }

    private async void SendNote_Click(object sender, RoutedEventArgs e)
    {
        if (!CanChat || FriendService.SignalingRelay is not { } relay) return;
        var button = (System.Windows.Controls.Button)sender;
        bool vote = button.Tag as string == "vote";
        var text = vote ? VoteSong.SelectedValue as string : NoteInput.Text.Trim();
        if (string.IsNullOrWhiteSpace(text)) return;
        string target = _conversation;
        button.IsEnabled = false;
        try
        {
            bool sent = await relay.SendLobbyNoteAsync(target, vote ? "vote" : "message", text);
            if (!CanChat || target != _conversation) return;
            if (!sent) { ShowStageToast("Relay unavailable", "Nothing sent. Please retry."); return; }
            if (vote) { _myVote = text; DisplayVotes(); }
            else
            {
                AddLobbyLine("You", text);
                if (NoteInput.Text.Trim() == text) NoteInput.Clear();
            }
        }
        catch (Exception) { ShowStageToast("Delivery unconfirmed", "Check relay status before retrying."); }
        finally { button.IsEnabled = true; }
    }
}
