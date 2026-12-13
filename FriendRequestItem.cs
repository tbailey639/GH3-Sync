using System;

namespace GH3_Sync;

public class FriendRequestItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string FriendCode { get; set; } = "";
    public string Username { get; set; } = "";
    public string Address { get; set; } = "";
    public string Direction { get; set; } = "Incoming"; // "Incoming" (they asked me) or "Outgoing" (I asked them)
    public string Status { get; set; } = "Pending";     // "Pending", "Accepted", "Declined"
    public string ProposedTrustToken { get; set; } = "";
    public bool IsTrustedRequest { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string RequestLabel => RequestType == "TrustUpgrade" ? "Trusted friend upgrade"
        : IsTrustedRequest ? "Trusted friend request" : "Regular friend request";
    public string RequestType { get; set; } = "Friend"; // "Friend" or "TrustUpgrade"
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public bool IsPending(string direction, string type) =>
        Status == "Pending" && Direction == direction && RequestType == type &&
        (type == "Friend" || (type == "TrustUpgrade" && IsTrustedRequest));

    public bool GrantsTrust(bool acceptedAsTrusted) =>
        Status == "Pending" && IsTrustedRequest && acceptedAsTrusted;
}
