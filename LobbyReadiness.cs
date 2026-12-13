namespace GH3_Sync;

// Owned by the UI dispatcher. Direct and relay copies share one timestamp.
internal sealed class LobbyReadiness
{
    private readonly Dictionary<string, long> _latest = new(StringComparer.OrdinalIgnoreCase);
    private long _received, _receiptSent;
    public string Peer { get; private set; } = "";
    public long Revision { get; private set; }
    public long Sent { get; private set; }
    public bool Local { get; private set; }
    public bool Remote { get; private set; }
    public bool Delivered { get; private set; }
    public bool CanLaunch => Local && Remote && Delivered;

    // A new Ready after cancellation belongs to a different countdown even for the same peer.
    public async Task<bool> CountDownAsync(long revision, Func<bool> stillInLobby,
        Action<int> display, Func<int, Task> delay)
    {
        bool Current() => CanLaunch && Revision == revision && stillInLobby();
        for (int beat = 3; beat >= 0; beat--)
        {
            if (!Current()) return false;
            display(beat);
            await delay(beat == 0 ? 600 : 950);
        }
        return Current();
    }

    public void Select(string peer)
    {
        if (Peer == peer) return;
        Peer = peer;
        Local = Remote = Delivered = false;
        _received = _receiptSent = 0;
        Revision++;
    }

    public long SetLocal(bool ready, long now)
    {
        Sent = Math.Max(now, Sent + 1);
        Local = ready;
        Delivered = false;
        Revision++;
        return Sent;
    }

    public bool Confirm(string peer, long stamp)
    {
        if (!Local || Delivered || peer != Peer || stamp != Sent) return false;
        Delivered = true;
        return true;
    }

    // A timed-out direct POST can be followed by the same Ready over the relay.
    // Answer that copy once even if the first copy already changed the badge.
    public bool TakeReceipt(string peer, long stamp)
    {
        if (!Remote || Peer != peer || stamp <= 0 || stamp != _received || stamp == _receiptSent) return false;
        _receiptSent = stamp;
        return true;
    }

    public bool Receive(string peer, bool ready, long stamp, long now)
    {
        if (peer.Length == 0 || peer != Peer) return false;
        if (stamp > 0)
        {
            if (stamp < now - 60000 || stamp > now + 60000 || stamp <= _latest.GetValueOrDefault(peer))
                return false;
            _latest[peer] = stamp;
        }
        _received = stamp;
        if (Remote == ready) return stamp > 0;
        Remote = ready;
        Revision++;
        return true;
    }
}
