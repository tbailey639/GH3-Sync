using System.Windows;
using System.Windows.Threading;

namespace GH3_Sync.Views;

public partial class MainWindow
{
    private Rematch _rematch = new();
    private DispatcherTimer? _rematchTimer;

    private void ShowRematch()
    {
        if (!CanChat) { ResetLobbyNotes(); return; }
        var now = DateTimeOffset.UtcNow;
        _rematch.Expire(now);
        var pending = _rematch.Incoming ?? _rematch.Outgoing;
        bool incoming = _rematch.Incoming != null;
        RematchOffer.Visibility = incoming ? Visibility.Collapsed : Visibility.Visible;
        RematchOffer.IsEnabled = pending == null;
        RematchYes.Visibility = RematchNo.Visibility = incoming ? Visibility.Visible : Visibility.Collapsed;
        if (pending == null)
        {
            _rematchTimer?.Stop();
            RematchStatus.Text = _rematch.MyTurn switch
            {
                true => "Your turn to suggest a song.",
                false => "Your friend has the next pick.",
                _ => "Choose a shared song. Accepting sets both votes. Ready Up is separate."
            };
            return;
        }
        var title = VoteTitle(pending.Song);
        RematchYes.IsEnabled = title != null;
        var remaining = Math.Ceiling((pending.Until - now).TotalSeconds);
        RematchStatus.Text = (incoming ? "Rematch requested" : "Waiting for reply") +
            $" • {title ?? "Song no longer shared"} • {remaining:0}s";
        if (_rematchTimer == null)
        {
            _rematchTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _rematchTimer.Tick += (_, _) => ShowRematch();
            Closed += (_, _) => _rematchTimer.Stop();
        }
        _rematchTimer.Start();
    }

    private bool FinishRematch(bool incoming, string id, bool accepted)
    {
        var offer = _rematch.Resolve(incoming, id, accepted, DateTimeOffset.UtcNow);
        if (offer == null) return false;
        if (accepted && VoteTitle(offer.Song) is { } title)
        {
            VoteSong.SelectedValue = _myVote = _theirVote = offer.Song;
            DisplayVotes();
            AddLobbyLine("Rematch", $"Accepted • {title}. Ready up when both players agree.");
        }
        else AddLobbyLine("Rematch", accepted ? "Song no longer shared." : "Declined.");
        ShowRematch();
        return true;
    }

    private async void Rematch_Click(object sender, RoutedEventArgs e)
    {
        if (!CanChat || FriendService.SignalingRelay is not { } relay)
        {
            ShowStageToast("Rematch unavailable", "Connect to a trusted friend with the relay enabled.");
            return;
        }
        var state = _rematch;
        string peer = _conversation;
        string kind = (string)((System.Windows.Controls.Button)sender).Tag;
        bool proposing = kind == "rematch";
        Rematch.Offer? offer = null;
        RematchButtons.IsEnabled = false;
        try
        {
            state.Expire(DateTimeOffset.UtcNow);
            offer = proposing ? state.Propose(VoteSong.SelectedValue as string ?? "", DateTimeOffset.UtcNow) : state.Incoming;
            if (offer == null) return;
            if (kind != "decline-rematch" && VoteTitle(offer.Song) == null)
                throw new InvalidOperationException("Choose a song shared by both players.");
            bool sent = await relay.SendLobbyNoteAsync(peer, kind, proposing ? Rematch.Encode(offer) : offer.Id);
            if (state != _rematch || !CanChat) return;
            if (!sent) throw new InvalidOperationException("Relay unavailable. Please retry.");
            if (!proposing) FinishRematch(true, offer.Id, kind == "accept-rematch");
        }
        catch (Exception ex)
        {
            if (state != _rematch) return;
            if (proposing && offer != null) state.Resolve(false, offer.Id, false, DateTimeOffset.UtcNow);
            ShowStageToast("Rematch unconfirmed", ex is ArgumentException or InvalidOperationException ? ex.Message : "Check the relay and retry.");
        }
        finally
        {
            if (state == _rematch) { RematchButtons.IsEnabled = true; ShowRematch(); }
        }
    }
}
