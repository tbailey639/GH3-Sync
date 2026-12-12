namespace GH3_Sync;

// A proposal only affects the next-song vote. Ready-up remains a separate action.
public sealed class Rematch
{
    public sealed record Offer(string Id, string Song, DateTimeOffset Until);
    public Offer? Incoming { get; private set; }
    public Offer? Outgoing { get; private set; }
    public bool? MyTurn { get; private set; }

    public void Expire(DateTimeOffset now)
    {
        if (Incoming?.Until <= now) Incoming = null;
        if (Outgoing?.Until <= now) Outgoing = null;
    }

    public Offer Propose(string song, DateTimeOffset now)
    {
        Expire(now);
        if (Incoming != null || Outgoing != null) throw new InvalidOperationException("A request is already pending.");
        if (string.IsNullOrWhiteSpace(song) || song.Length > 230) throw new ArgumentException("Select a shared song.");
        return Outgoing = new(Guid.NewGuid().ToString("N"), song, now.AddMinutes(2));
    }

    public static string Encode(Offer offer) => $"{offer.Id}|{offer.Until.ToUnixTimeSeconds()}|{offer.Song}";

    public bool Receive(string payload, DateTimeOffset now, Func<string,bool> shared)
    {
        Expire(now);
        var parts = payload.Split('|', 3);
        if (parts.Length != 3 || !Guid.TryParseExact(parts[0], "N", out _) ||
            !long.TryParse(parts[1], out long expires) || expires <= now.ToUnixTimeSeconds() ||
            expires > now.AddMinutes(3).ToUnixTimeSeconds() || !shared(parts[2])) return false;
        // Simultaneous proposals converge on the lower ID.
        if (Outgoing != null && string.CompareOrdinal(Outgoing.Id, parts[0]) <= 0) return false;
        if (Incoming != null && Incoming.Until >= DateTimeOffset.FromUnixTimeSeconds(expires)) return false;
        Outgoing = null;
        Incoming = new(parts[0], parts[2], DateTimeOffset.FromUnixTimeSeconds(expires));
        return true;
    }

    public Offer? Resolve(bool incoming, string id, bool accepted, DateTimeOffset now)
    {
        Expire(now);
        var offer = incoming ? Incoming : Outgoing;
        if (offer == null || offer.Id != id) return null;
        if (incoming) Incoming = null;
        else Outgoing = null;
        if (accepted) MyTurn = incoming;
        return offer;
    }
}
