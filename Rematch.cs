namespace GH3_Sync;

// A proposal only affects the next-song vote. Ready-up remains a separate action.
public sealed class Rematch
{
    public sealed record Offer(string Id, string Song, DateTimeOffset Until);
    public Offer? Incoming { get; private set; }
    public Offer? Outgoing { get; private set; }
    public bool? MyTurn { get; private set; }
    // Relay delivery IDs can differ for the same offer. Remember both sides until expiry.
    private readonly Dictionary<string, DateTimeOffset> seen = new(StringComparer.OrdinalIgnoreCase);
    private long latestPeerExpiry;

    public void Expire(DateTimeOffset now)
    {
        foreach (var id in seen.Where(pair => pair.Value <= now).Select(pair => pair.Key).ToArray())
            seen.Remove(id);
        if (Incoming?.Until <= now) Incoming = null;
        if (Outgoing?.Until <= now) Outgoing = null;
    }

    public Offer Propose(string song, DateTimeOffset now)
    {
        Expire(now);
        if (Incoming != null || Outgoing != null) throw new InvalidOperationException("A request is already pending.");
        if (string.IsNullOrWhiteSpace(song) || song.Length > 230) throw new ArgumentException("Select a shared song.");
        var until = DateTimeOffset.FromUnixTimeSeconds(now.AddMinutes(2).ToUnixTimeSeconds());
        Outgoing = new(Guid.NewGuid().ToString("N"), song, until);
        seen[Outgoing.Id] = until;
        return Outgoing;
    }

    public static string Encode(Offer offer) => $"{offer.Id}|{offer.Until.ToUnixTimeSeconds()}|{offer.Song}";

    public bool Receive(string payload, DateTimeOffset now, Func<string,bool> shared)
    {
        Expire(now);
        var parts = payload.Split('|', 3);
        if (parts.Length != 3 || !Guid.TryParseExact(parts[0], "N", out _) ||
            !long.TryParse(parts[1], out long expires) || expires <= now.ToUnixTimeSeconds() ||
            expires > now.AddMinutes(3).ToUnixTimeSeconds() || expires < latestPeerExpiry ||
            seen.ContainsKey(parts[0]) || string.IsNullOrWhiteSpace(parts[2]) || parts[2].Length > 230 ||
            !shared(parts[2])) return false;
        var until = DateTimeOffset.FromUnixTimeSeconds(expires);
        seen[parts[0]] = until;
        latestPeerExpiry = expires;
        // Simultaneous proposals converge on the lower ID.
        if (Outgoing != null && string.CompareOrdinal(Outgoing.Id, parts[0]) <= 0) return false;
        if (Incoming != null && Incoming.Until >= until) return false;
        Outgoing = null;
        Incoming = new(parts[0], parts[2], until);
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
