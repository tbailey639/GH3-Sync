using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace GH3_Sync;

public record RelayHttpResponse(bool Ok, int StatusCode, byte[] Body, Dictionary<string, string> Headers, string? Error = null);
public record OfflineCatalogSong(string SongId, string Title, string Artist, double Bpm);
public record AccountSecurityQuestionsInfo(bool Found, string FriendCode, string Username, bool HasPassword, bool HasBackupCodes, bool HasSecurityQuestions, string SecQ1, string SecQ2);
public record SupportChatMessage(string Id, string SenderRole, string SenderName, string Message, string RstCode, long CreatedAt);

/// <summary>
/// Dual-Mode P2P Signaling, Persistent Directory & Built-In CGNAT Relay Client:
/// 1) Primary (when WorkerRelayUrl configured): Cloudflare Workers + D1 SQLite + Durable Object WebSocket Hub
///    with ECDSA P-256 request signatures and Built-In HTTP-over-WebSocket relay for symmetric CGNAT peers.
/// 2) Fallback: Resilient direct rendezvous signaling when no custom Worker URL is configured.
/// </summary>
public class SignalingRelayService
{
    public static SocketsHttpHandler CreateFastIPv4Handler()
    {
        return new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            ConnectTimeout = TimeSpan.FromSeconds(4),
            ConnectCallback = async (context, cancellationToken) =>
            {
                var host = context.DnsEndPoint.Host;
                var port = context.DnsEndPoint.Port;

                IPAddress[] addrs;
                if (IPAddress.TryParse(host, out var parsedIp))
                {
                    addrs = new[] { parsedIp };
                }
                else
                {
                    var entry = await Dns.GetHostEntryAsync(host, cancellationToken);
                    addrs = entry.AddressList;
                }

                // Prioritize IPv4 addresses to bypass broken residential ISP IPv6 routes
                var sorted = addrs
                    .OrderBy(a => a.AddressFamily == AddressFamily.InterNetwork ? 0 : 1)
                    .ToList();

                Exception? lastEx = null;
                foreach (var ip in sorted)
                {
                    var socket = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
                    {
                        NoDelay = true
                    };

                    try
                    {
                        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                        linkedCts.CancelAfter(TimeSpan.FromSeconds(2.5));
                        await socket.ConnectAsync(new IPEndPoint(ip, port), linkedCts.Token);
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch (Exception ex)
                    {
                        socket.Dispose();
                        lastEx = ex;
                    }
                }

                throw lastEx ?? new SocketException((int)SocketError.HostUnreachable);
            }
        };
    }

    private static readonly HttpClient _http = new(CreateFastIPv4Handler()) { Timeout = TimeSpan.FromSeconds(8.0) };
    private static readonly HttpClient _relayLocalHttp = new() { Timeout = TimeSpan.FromSeconds(25.0) };

    private readonly FriendService _friends;
    private readonly SyncLogger? _logger;
    private CancellationTokenSource? _loopCts;
    private Task? _backgroundTask;
    private Task? _wsTask;
    private ClientWebSocket? _activeWs;
    private readonly SemaphoreSlim _wsSendLock = new(1, 1);
    private readonly HashSet<string> _processedMessageIds = new();
    private readonly object _dedupLock = new();

    private sealed class CachedRelayResponse
    {
        public byte[] Bytes { get; init; } = Array.Empty<byte>();
        public DateTime ExpiresUtc { get; init; }
    }

    private const int MaxSingleRelayResponseBytes = 384 * 1024;
    private readonly ConcurrentDictionary<string, CachedRelayResponse> _relayChunkCache = new();

    public static Func<string>? ActivityStatusProvider { get; set; }
    public static Func<List<string>>? BestEndpointsProvider { get; set; }
    public static Func<List<object>>? LocalCatalogProvider { get; set; }
    public static SecurityService? SecurityServiceInstance { get; set; }
    public static int LocalServerPort { get; set; } = 7373;
    private DateTime _lastD1RegisterUtc = DateTime.MinValue;
    private string _lastD1SnapshotKey = "";
    private string _lastUploadedCatalogHash = "";

    /// <summary>
    /// Optional runtime override (primarily used by integration self-tests or custom deployments).
    /// When null/empty, uses AppConfig.Current.WorkerRelayUrl.
    /// </summary>
    public string? WorkerRelayOverrideUrl { get; set; }
    public bool IsWorkerWebSocketConnected { get; private set; }

    public string ActiveSignalingBackend =>
        IsWorkerConfigured()
            ? (IsWorkerWebSocketConnected ? "Cloudflare D1 + DO WebSocket" : "Cloudflare D1 HTTPS")
            : "Rendezvous Signaling + Direct P2P";

    public event Action<string, bool, long, bool>? OnPeerReadyChanged;
    public event Action<string, long>? OnReadyReceipt;
    public Func<string, bool, long, Task<bool>>? DirectReady { get; set; }
    public event Action<string, int, List<string>>? OnPeerRouletteRoll;
    public event Action<string, string, string>? OnPeerActivityUpdated;
    public event Action<string, string>? OnPeerHypeSfx;
    public event Action<string, string, string>? OnPeerPlayInvite; // (senderCode, senderUsername, senderAddress)
    public event Action<string, string, string>? OnPeerLobbyJoin;  // (senderCode, senderUsername, senderAddress)
    public event Action<string>? OnPeerUnfriended;               // (senderCode)
    public event Action<string, string, string, string, int>? OnPeerProfileUpdated; // (code, username, showcase, avatarB64, songCount)
    public event Action<string, string>? OnQueuedSongSyncNotify;  // (requesterCode, requesterName)
    public event Action<string, string, string, long>? OnSupportReplyReceived; // (ticketId, message, rstCode, createdAt)
    public event Action<string>? OnGlobalBroadcastUpdated; // (announcement)

    public SignalingRelayService(FriendService friends, SyncLogger? logger = null)
    {
        _friends = friends;
        _logger = logger;
    }

    public string GetWorkerBaseUrl()
    {
        var raw = !string.IsNullOrWhiteSpace(WorkerRelayOverrideUrl)
            ? WorkerRelayOverrideUrl
            : AppConfig.Current.WorkerRelayUrl;
        raw = (raw ?? "").Trim().TrimEnd('/');
        if (Uri.TryCreate(raw, UriKind.Absolute, out var uri) &&
            (uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ||
             uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase)))
        {
            return raw;
        }
        return "";
    }

    public bool IsWorkerConfigured() => !string.IsNullOrEmpty(GetWorkerBaseUrl());

    public static bool IsLikelyFriendCode(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var s = raw.Trim();
        if (s.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            s.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            s.StartsWith("gh3sync://", StringComparison.OrdinalIgnoreCase) ||
            s.Contains('@'))
        {
            return true;
        }

        var code = s.ToUpperInvariant();
        if (code.StartsWith("GH3-")) code = code.Substring(4);
        code = code.Replace("-", "");

        return code.Length == 8 && code.All(c => (c >= '0' && c <= '9') || (c >= 'A' && c <= 'F'));
    }

    public static string CleanUsernameTopic(string? username)
    {
        var raw = (username ?? "").Trim().ToLowerInvariant();
        return System.Text.RegularExpressions.Regex.Replace(raw, "[^a-z0-9]", "");
    }

    public static string CleanTopicCode(string friendCode)
    {
        var raw = (friendCode ?? "").Trim().ToUpperInvariant();
        if (raw.StartsWith("GH3-")) raw = raw.Substring(4);
        raw = raw.Replace("-", "");
        return raw;
    }

    public static string NormalizeCode(string raw)
    {
        var s = (raw ?? "").Trim().ToUpperInvariant();
        if (s.StartsWith("GH3-")) s = s.Substring(4);
        var noDash = s.Replace("-", "");
        if (noDash.Length == 8)
        {
            return $"GH3-{noDash.Substring(0, 4)}-{noDash.Substring(4, 4)}";
        }
        return $"GH3-{s}";
    }

    public void Start()
    {
        if (_backgroundTask != null) return;
        _loopCts = new CancellationTokenSource();
        _backgroundTask = Task.Run(() => RunSignalingLoopAsync(_loopCts.Token));
        _wsTask = Task.Run(() => RunWorkerWebSocketLoopAsync(_loopCts.Token));
        _logger?.LogInfo($"[SIGNALING] P2P Signaling & Relay started ({ActiveSignalingBackend}).");
    }

    public void Stop()
    {
        IsWorkerWebSocketConnected = false;
        try
        {
            _loopCts?.Cancel();
            _loopCts?.Dispose();
        }
        catch { }
        try { _activeWs?.Abort(); _activeWs?.Dispose(); } catch { }
        _activeWs = null;
        _backgroundTask = null;
        _wsTask = null;
    }

    private static string ExtractField(string text, string key)
    {
        try
        {
            var m = System.Text.RegularExpressions.Regex.Match(text, $@"""?{key}""?\s*:\s*""?([^,""\}}]+)""?");
            return m.Success ? m.Groups[1].Value.Trim() : "";
        }
        catch { return ""; }
    }

    private HttpRequestMessage BuildSignedWorkerPost(string path, string jsonBody, string signerCode)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, $"{GetWorkerBaseUrl()}{path}")
        {
            Content = new StringContent(jsonBody, Encoding.UTF8, "application/json")
        };
        if (SecurityServiceInstance != null && !string.IsNullOrWhiteSpace(signerCode))
        {
            var (ts, sigB64, pubB64) = SecurityServiceInstance.SignWorkerRequest(NormalizeCode(signerCode), jsonBody);
            req.Headers.Add("X-GH3-Timestamp", ts);
            req.Headers.Add("X-GH3-Sig", sigB64);
            req.Headers.Add("X-GH3-PubKey", pubB64);
        }
        return req;
    }

    private static List<string> CollectNormalizedEndpoints(string? primaryAddress, IEnumerable<string>? extra = null)
    {
        var list = new List<string>();
        void AddClean(string? raw)
        {
            var u = (raw ?? "").Trim().TrimEnd('/');
            if (string.IsNullOrWhiteSpace(u) || u.Contains("169.254.") || u.Contains("://127.0.0.1")) return;
            if (!list.Contains(u, StringComparer.OrdinalIgnoreCase)) list.Add(u);
        }

        AddClean(primaryAddress);
        if (extra != null)
        {
            foreach (var e in extra) AddClean(e);
        }
        if (BestEndpointsProvider != null)
        {
            foreach (var e in BestEndpointsProvider.Invoke()) AddClean(e);
        }
        return list.Take(8).ToList();
    }

    public Task<bool> PublishHeartbeatAsync(string friendCode, string username, string address, IEnumerable<string>? endpointsOverride = null)
        => PublishHeartbeatAsync(friendCode, username, address, endpointsOverride, forceWrite: false);

    public async Task<bool> PublishHeartbeatAsync(string friendCode, string username, string address, IEnumerable<string>? endpointsOverride, bool forceWrite)
    {
        // Never register unsigned / signed-out sessions into the live directory (prevents guest clutter/spam)
        if (!AppConfig.Current.HasClaimedStageName && WorkerRelayOverrideUrl == null)
            return false;

        var topicKey = CleanTopicCode(friendCode);
        if (string.IsNullOrWhiteSpace(topicKey)) return false;

        var normCode = NormalizeCode(friendCode);
        var cleanEndpoints = CollectNormalizedEndpoints(address, endpointsOverride);
        var primaryAddr = cleanEndpoints.FirstOrDefault() ?? "";
        var activity = ActivityStatusProvider?.Invoke() ?? "Online";
        var showcase = AppConfig.Current.ShowcaseSongTitle ?? "";
        var avatar = AppConfig.Current.AvatarBase64 ?? "";
        var catalog = LocalCatalogProvider?.Invoke();
        int songCount = catalog?.Count ?? (AppConfig.Current.CreatedSongDirectories?.Count ?? 0);
        string catalogHash = "";
        if (catalog != null && catalog.Count > 0)
        {
            var catBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(catalog));
            catalogHash = Convert.ToHexString(SHA256.HashData(catBytes));
        }
        bool catalogChanged = !string.IsNullOrEmpty(catalogHash) && catalogHash != _lastUploadedCatalogHash;
        string snapKey = $"{username}|{showcase}|{songCount}|{avatar.Length}|{string.Join(",", cleanEndpoints)}";

        // Keep live online status on Durable Object WebSocket without hitting D1 unless >280s or profile/catalog changed
        bool profileChanged = forceWrite || snapKey != _lastD1SnapshotKey || catalogChanged;
        if (IsWorkerWebSocketConnected && _activeWs?.State == WebSocketState.Open && !profileChanged && (DateTime.UtcNow - _lastD1RegisterUtc).TotalSeconds < 280)
        {
            await SendWsPresencePingAsync(activity, showcase);
            return true;
        }

        bool workerOk = false;
        if (IsWorkerConfigured())
        {
            try
            {
                var payloadDict = new Dictionary<string, object?>
                {
                    ["friendCode"] = normCode,
                    ["username"] = username ?? "Player",
                    ["pubkeySpki"] = SecurityServiceInstance?.HostPublicKeyBase64 ?? "",
                    ["endpoints"] = cleanEndpoints,
                    ["activityStatus"] = activity,
                    ["songCount"] = songCount,
                    ["showcaseSong"] = showcase,
                    ["appVersion"] = UpdateService.CurrentAppVersion,
                    ["usage"] = AppConfig.Current.Usage,
                    ["forceWrite"] = forceWrite
                };
                if (!string.IsNullOrEmpty(avatar) || forceWrite)
                    payloadDict["avatarB64"] = avatar;
                if (catalog != null && catalogChanged)
                    payloadDict["catalog"] = catalog;

                var bodyJson = JsonSerializer.Serialize(payloadDict);
                using var req = BuildSignedWorkerPost("/api/register", bodyJson, normCode);
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(6.0));
                using var resp = await _http.SendAsync(req, cts.Token);
                workerOk = resp.IsSuccessStatusCode;
                if (workerOk)
                {
                    _lastD1RegisterUtc = DateTime.UtcNow;
                    _lastD1SnapshotKey = snapKey;
                    if (catalogChanged) _lastUploadedCatalogHash = catalogHash;
                }
                else if ((int)resp.StatusCode == 409)
                {
                    _logger?.LogWarn($"[WORKER] Stage Name '{username}' is already claimed by another peer.");
                }
            }
            catch { }
        }

        // Only publish to public ntfy rendezvous fallback when custom Worker is not configured or unreachable
        if (workerOk) return true;

        try
        {
            var innerJson = JsonSerializer.Serialize(new
            {
                code = normCode,
                username = username ?? "Player",
                address = primaryAddr,
                endpoints = cleanEndpoints,
                activity = activity,
                showcase = showcase,
                timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
            });

            bool sigOk = false;
            try
            {
                using var cts1 = new CancellationTokenSource(TimeSpan.FromSeconds(5.0));
                var resp = await _http.PostAsJsonAsync("https://ntfy.sh", new { topic = $"gh3sync-sig-{topicKey}", message = innerJson }, cts1.Token);
                sigOk = resp.IsSuccessStatusCode;
            }
            catch { }

            var userTopic = CleanUsernameTopic(username);
            if (!string.IsNullOrWhiteSpace(userTopic))
            {
                try
                {
                    using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(5.0));
                    await _http.PostAsJsonAsync("https://ntfy.sh", new { topic = $"gh3sync-usr-{userTopic}", message = innerJson }, cts2.Token);
                }
                catch { }
            }

            return sigOk;
        }
        catch
        {
            return false;
        }
    }

    public async Task<(bool IsTaken, string ClaimedByCode, string ClaimedByName)> CheckUsernameTakenAsync(string desiredUsername, string myFriendCode)
    {
        var myNorm = NormalizeCode(myFriendCode);
        if (string.IsNullOrWhiteSpace(desiredUsername)) return (false, "", "");

        if (IsWorkerConfigured())
        {
            try
            {
                var url = $"{GetWorkerBaseUrl()}/api/search?q={Uri.EscapeDataString(desiredUsername.Trim())}&requester={Uri.EscapeDataString(myNorm)}";
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4.5));
                using var resp = await _http.GetAsync(url, cts.Token);
                if (resp.IsSuccessStatusCode)
                {
                    using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(cts.Token));
                    if (doc.RootElement.TryGetProperty("matches", out var matches) && matches.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var m in matches.EnumerateArray())
                        {
                            var fc = m.TryGetProperty("friendCode", out var fcp) ? fcp.GetString() ?? "" : "";
                            var un = m.TryGetProperty("username", out var unp) ? unp.GetString() ?? "" : "";
                            if (un.Equals(desiredUsername.Trim(), StringComparison.OrdinalIgnoreCase) &&
                                !fc.Equals(myNorm, StringComparison.OrdinalIgnoreCase))
                            {
                                return (true, fc, un);
                            }
                        }
                    }
                    return (false, "", "");
                }
            }
            catch { }
        }

        var userTopic = CleanUsernameTopic(desiredUsername);
        if (string.IsNullOrWhiteSpace(userTopic)) return (false, "", "");

        try
        {
            var url = $"https://ntfy.sh/gh3sync-usr-{userTopic}/json?poll=1&since=24h";
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4.5));
            var resp = await _http.GetAsync(url, cts.Token);
            if (!resp.IsSuccessStatusCode) return (false, "", "");

            var rawJson = await resp.Content.ReadAsStringAsync(cts.Token);
            if (string.IsNullOrWhiteSpace(rawJson)) return (false, "", "");

            var lines = rawJson.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            for (int i = lines.Length - 1; i >= 0; i--)
            {
                var line = lines[i].Trim();
                if (string.IsNullOrWhiteSpace(line)) continue;
                using var doc = JsonDocument.Parse(line);
                if (doc.RootElement.TryGetProperty("message", out var msgProp) && msgProp.ValueKind == JsonValueKind.String)
                {
                    var msgText = msgProp.GetString() ?? "";
                    if (msgText.StartsWith("{") && msgText.EndsWith("}"))
                    {
                        using var innerDoc = JsonDocument.Parse(msgText);
                        var r = innerDoc.RootElement;
                        var c = r.TryGetProperty("code", out var cp) ? cp.GetString() ?? "" : "";
                        var u = r.TryGetProperty("username", out var up) ? up.GetString() ?? "" : "";
                        if (!string.IsNullOrWhiteSpace(c) && !c.Equals(myNorm, StringComparison.OrdinalIgnoreCase))
                        {
                            return (true, c, string.IsNullOrWhiteSpace(u) ? desiredUsername : u);
                        }
                    }
                }
            }
        }
        catch { }
        return (false, "", "");
    }

    public async Task<List<FriendLookupResult>> SearchDirectoryAsync(string query)
    {
        var results = new List<FriendLookupResult>();
        if (!IsWorkerConfigured() || string.IsNullOrWhiteSpace(query) || query.Trim().Length < 2)
            return results;

        try
        {
            var url = $"{GetWorkerBaseUrl()}/api/search?q={Uri.EscapeDataString(query.Trim())}&requester={Uri.EscapeDataString(NormalizeCode(AppConfig.Current.FriendCode))}";
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5.0));
            using var resp = await _http.GetAsync(url, cts.Token);
            if (!resp.IsSuccessStatusCode) return results;

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(cts.Token));
            if (doc.RootElement.TryGetProperty("matches", out var matches) && matches.ValueKind == JsonValueKind.Array)
            {
                foreach (var m in matches.EnumerateArray())
                {
                    var eps = new List<string>();
                    if (m.TryGetProperty("endpoints", out var epArr) && epArr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var e in epArr.EnumerateArray())
                        {
                            var es = e.GetString();
                            if (!string.IsNullOrWhiteSpace(es)) eps.Add(es);
                        }
                    }
                    var addr = m.TryGetProperty("address", out var ap) ? ap.GetString() ?? "" : (eps.FirstOrDefault() ?? "");
                    var fc = m.TryGetProperty("friendCode", out var fcp) ? fcp.GetString() ?? "" : "";
                    var un = m.TryGetProperty("username", out var unp) ? unp.GetString() ?? "" : "";
                    var isOn = m.TryGetProperty("isOnline", out var op) && op.GetBoolean();
                    var act = m.TryGetProperty("activityStatus", out var acp) ? acp.GetString() ?? (isOn ? "Online" : "Offline") : (isOn ? "Online" : "Offline");
                    var sc = m.TryGetProperty("showcaseSong", out var shp) ? shp.GetString() ?? "" : "";
                    var av = m.TryGetProperty("avatarB64", out var avp) ? avp.GetString() ?? "" : "";
                    var scnt = m.TryGetProperty("songCount", out var scp) && scp.TryGetInt32(out var sVal) ? sVal : 0;
                    var ts = m.TryGetProperty("lastSeenUtc", out var tsp) && tsp.TryGetInt64(out var tVal) ? tVal : 0;

                    if (!string.IsNullOrWhiteSpace(fc))
                    {
                        results.Add(new FriendLookupResult
                        {
                            Found = true,
                            FriendCode = NormalizeCode(fc),
                            Username = string.IsNullOrWhiteSpace(un) ? fc : un,
                            Address = addr,
                            Endpoints = eps,
                            IsOnline = isOn,
                            ActivityStatus = act,
                            ShowcaseSong = sc,
                            AvatarBase64 = av,
                            SongCount = scnt,
                            LastSeenUtc = ts > 0 ? DateTimeOffset.FromUnixTimeSeconds(ts).UtcDateTime : DateTime.MinValue,
                            Source = "CloudflareD1"
                        });
                    }
                }
            }
        }
        catch { }
        return results;
    }

    public async Task<FriendLookupResult> LookupPeerByUsernameAsync(string username)
    {
        if (IsWorkerConfigured())
        {
            var d1Matches = await SearchDirectoryAsync(username);
            if (d1Matches.Count > 0)
            {
                var exact = d1Matches.FirstOrDefault(m => m.Username.Equals(username.Trim(), StringComparison.OrdinalIgnoreCase)) ?? d1Matches[0];
                return exact;
            }
        }

        var userTopic = CleanUsernameTopic(username);
        if (string.IsNullOrWhiteSpace(userTopic))
            return new FriendLookupResult { Found = false, Error = "Stage Name cannot be empty." };

        try
        {
            var url = $"https://ntfy.sh/gh3sync-usr-{userTopic}/json?poll=1&since=24h";
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5.0));
            var resp = await _http.GetAsync(url, cts.Token);
            if (!resp.IsSuccessStatusCode)
                return new FriendLookupResult { Found = false, Error = $"No player found with Stage Name '{username}'." };

            var rawJson = await resp.Content.ReadAsStringAsync(cts.Token);
            if (string.IsNullOrWhiteSpace(rawJson))
                return new FriendLookupResult { Found = false, Error = $"No player found with Stage Name '{username}'." };

            var lines = rawJson.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            for (int i = lines.Length - 1; i >= 0; i--)
            {
                var line = lines[i].Trim();
                if (string.IsNullOrWhiteSpace(line)) continue;
                using var doc = JsonDocument.Parse(line);
                if (doc.RootElement.TryGetProperty("message", out var msgProp) && msgProp.ValueKind == JsonValueKind.String)
                {
                    var msgText = msgProp.GetString() ?? "";
                    if (msgText.StartsWith("{") && msgText.EndsWith("}"))
                    {
                        using var innerDoc = JsonDocument.Parse(msgText);
                        var r = innerDoc.RootElement;
                        var c = r.TryGetProperty("code", out var cp) ? cp.GetString() ?? "" : ExtractField(msgText, "code");
                        var u = r.TryGetProperty("username", out var up) ? up.GetString() ?? username : ExtractField(msgText, "username");
                        var a = r.TryGetProperty("address", out var ap) ? ap.GetString() ?? "" : ExtractField(msgText, "address");
                        var eps = new List<string>();
                        if (r.TryGetProperty("endpoints", out var epArr) && epArr.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var e in epArr.EnumerateArray())
                                if (!string.IsNullOrWhiteSpace(e.GetString())) eps.Add(e.GetString()!);
                        }
                        if (!string.IsNullOrWhiteSpace(a) && !eps.Contains(a, StringComparer.OrdinalIgnoreCase)) eps.Insert(0, a);

                        long ts = r.TryGetProperty("timestamp", out var tp) && tp.TryGetInt64(out var parsedTs) ? parsedTs : 0;
                        if (ts == 0) long.TryParse(ExtractField(msgText, "timestamp"), out ts);
                        bool isOnline = ts > 0 && (DateTimeOffset.UtcNow.ToUnixTimeSeconds() - ts) < 240;

                        if (!string.IsNullOrWhiteSpace(c))
                        {
                            return new FriendLookupResult
                            {
                                Found = true,
                                FriendCode = NormalizeCode(c),
                                Username = string.IsNullOrWhiteSpace(u) ? username : u,
                                Address = a,
                                Endpoints = eps,
                                IsOnline = isOnline,
                                LastSeenUtc = ts > 0 ? DateTimeOffset.FromUnixTimeSeconds(ts).UtcDateTime : DateTime.MinValue,
                                Source = "SignalingIndex"
                            };
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            return new FriendLookupResult { Found = false, Error = $"Lookup failed: {ex.Message}" };
        }

        return new FriendLookupResult { Found = false, Error = $"Player '{username}' was not found on the network." };
    }

    public async Task<(bool Found, string Username, string Address, string NormalizedCode, List<string> Endpoints, bool IsOnline)> ResolvePeerWithEndpointsAsync(string rawCode)
    {
        var normCode = NormalizeCode(rawCode);
        if (IsWorkerConfigured())
        {
            try
            {
                var url = $"{GetWorkerBaseUrl()}/api/resolve?code={Uri.EscapeDataString(normCode)}";
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5.0));
                using var resp = await _http.GetAsync(url, cts.Token);
                if (resp.IsSuccessStatusCode)
                {
                    using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(cts.Token));
                    var root = doc.RootElement;
                    if (root.TryGetProperty("found", out var fp) && fp.GetBoolean())
                    {
                        return ReadPeer(normCode, root);
                    }
                }
            }
            catch { }
        }

        var topicKey = CleanTopicCode(normCode);
        if (string.IsNullOrWhiteSpace(topicKey))
            return (false, "", "", normCode, new List<string>(), false);

        var res = await QueryPeerFromNtfyAsync(normCode, topicKey, "10m");
        if (res.Found) return res;

        res = await QueryPeerFromNtfyAsync(normCode, topicKey, "2h");
        if (res.Found) return res;

        return (false, "", "", normCode, new List<string>(), false);
    }

    public async Task<(bool Found, string Username, string Address, string NormalizedCode)> ResolvePeerAsync(string rawCode)
    {
        var full = await ResolvePeerWithEndpointsAsync(rawCode);
        return (full.Found, full.Username, full.Address, full.NormalizedCode);
    }

    private (bool Found, string Username, string Address, string NormalizedCode, List<string> Endpoints, bool IsOnline)
        ReadPeer(string normCode, JsonElement root)
    {
        var un = root.TryGetProperty("username", out var up) ? up.GetString() ?? "Player" : "Player";
        var addr = root.TryGetProperty("address", out var ap) ? ap.GetString() ?? "" : "";
        var act = root.TryGetProperty("activityStatus", out var acp) ? acp.GetString() ?? "Online" : "Online";
        var sc = root.TryGetProperty("showcaseSong", out var shp) ? shp.GetString() ?? "" : "";
        var av = root.TryGetProperty("avatarB64", out var avp) ? avp.GetString() ?? "" : "";
        var scnt = root.TryGetProperty("songCount", out var scp) && scp.TryGetInt32(out var sv) ? sv : 0;
        var isOn = root.TryGetProperty("isOnline", out var op) && op.GetBoolean();
        long ts = root.TryGetProperty("lastSeenUtc", out var tsp) && tsp.TryGetInt64(out var tVal) ? tVal : 0;

        var eps = new List<string>();
        if (root.TryGetProperty("endpoints", out var epArr) && epArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var e in epArr.EnumerateArray())
                if (!string.IsNullOrWhiteSpace(e.GetString())) eps.Add(e.GetString()!);
        }
        if (!string.IsNullOrWhiteSpace(addr) && !eps.Contains(addr, StringComparer.OrdinalIgnoreCase))
            eps.Insert(0, addr);

        UpdateFriendFromResolvedTelemetry(normCode, addr, eps, act, sc, ts, isOn, un, av, scnt);
        return (true, un, addr, normCode, eps, isOn);
    }

    private void UpdateFriendFromResolvedTelemetry(
        string peerCode, string peerAddr, List<string> endpoints, string peerActivity, string peerShowcase, long lastSeenUnix, bool isOnline,
        string? peerUsername = null, string? peerAvatar = null, int? peerSongCount = null)
    {
        var existingFriend = AppConfig.Current.Friends.FirstOrDefault(f => f.FriendCode.Equals(peerCode, StringComparison.OrdinalIgnoreCase));
        if (existingFriend != null)
        {
            if (lastSeenUnix > 0)
                existingFriend.LastSeenUtc = DateTimeOffset.FromUnixTimeSeconds(lastSeenUnix).UtcDateTime;
            else if (isOnline)
                existingFriend.LastSeenUtc = DateTime.UtcNow;

            existingFriend.ActivityStatus = isOnline ? (string.IsNullOrWhiteSpace(peerActivity) ? "Online" : peerActivity) : "Offline";
            if (!string.IsNullOrWhiteSpace(peerAddr) && !peerAddr.Contains("169.254."))
                existingFriend.LastAddress = peerAddr;
            if (endpoints.Count > 0)
                existingFriend.Endpoints = endpoints;
            if (peerShowcase != null)
                existingFriend.ShowcaseSong = peerShowcase;
            if (!string.IsNullOrWhiteSpace(peerUsername))
                existingFriend.Username = peerUsername.Trim();
            if (peerAvatar != null && peerAvatar.Length > 0)
                existingFriend.AvatarBase64 = peerAvatar;
            if (peerSongCount.HasValue && peerSongCount.Value >= 0)
                existingFriend.SongCount = peerSongCount.Value;
        }
        OnPeerActivityUpdated?.Invoke(peerCode, isOnline ? peerActivity : "Offline", peerShowcase ?? "");
    }

    private async Task<(bool Found, string Username, string Address, string NormalizedCode, List<string> Endpoints, bool IsOnline)> QueryPeerFromNtfyAsync(string normCode, string topicKey, string since)
    {
        try
        {
            var url = $"https://ntfy.sh/gh3sync-sig-{topicKey}/json?poll=1&since={since}";
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(6.0));
            var resp = await _http.GetAsync(url, cts.Token);
            if (!resp.IsSuccessStatusCode) return (false, "", "", normCode, new List<string>(), false);

            var rawJson = await resp.Content.ReadAsStringAsync(cts.Token);
            if (string.IsNullOrWhiteSpace(rawJson)) return (false, "", "", normCode, new List<string>(), false);

            var lines = rawJson.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            for (int i = lines.Length - 1; i >= 0; i--)
            {
                var line = lines[i].Trim();
                if (string.IsNullOrWhiteSpace(line)) continue;

                using var doc = JsonDocument.Parse(line);
                if (doc.RootElement.TryGetProperty("message", out var msgProp) && msgProp.ValueKind == JsonValueKind.String)
                {
                    var msgText = msgProp.GetString() ?? "";
                    if (msgText.StartsWith("{") && msgText.EndsWith("}"))
                    {
                        string peerAddr = "";
                        string peerName = "Player";
                        string peerCode = normCode;
                        string peerActivity = "Online";
                        string peerShowcase = "";
                        long ts = 0;
                        var eps = new List<string>();

                        try
                        {
                            using var msgDoc = JsonDocument.Parse(msgText);
                            var mr = msgDoc.RootElement;
                            peerAddr = mr.TryGetProperty("address", out var a) ? a.GetString() ?? "" : "";
                            peerName = mr.TryGetProperty("username", out var u) ? u.GetString() ?? "Player" : "Player";
                            peerCode = mr.TryGetProperty("code", out var c) ? c.GetString() ?? normCode : normCode;
                            if (mr.TryGetProperty("activity", out var ac)) peerActivity = ac.GetString() ?? "Online";
                            if (mr.TryGetProperty("showcase", out var sh)) peerShowcase = sh.GetString() ?? "";
                            if (mr.TryGetProperty("timestamp", out var tp) && tp.TryGetInt64(out var tVal)) ts = tVal;
                            if (mr.TryGetProperty("endpoints", out var epArr) && epArr.ValueKind == JsonValueKind.Array)
                            {
                                foreach (var e in epArr.EnumerateArray())
                                    if (!string.IsNullOrWhiteSpace(e.GetString())) eps.Add(e.GetString()!);
                            }
                        }
                        catch
                        {
                            peerAddr = ExtractField(msgText, "address");
                            peerName = ExtractField(msgText, "username");
                            peerCode = ExtractField(msgText, "code");
                            peerActivity = ExtractField(msgText, "activity");
                            if (string.IsNullOrWhiteSpace(peerActivity)) peerActivity = "Online";
                            peerShowcase = ExtractField(msgText, "showcase");
                            long.TryParse(ExtractField(msgText, "timestamp"), out ts);
                        }

                        if (!string.IsNullOrWhiteSpace(peerAddr) && !eps.Contains(peerAddr, StringComparer.OrdinalIgnoreCase))
                            eps.Insert(0, peerAddr);
                        bool isOnline = ts > 0 && (DateTimeOffset.UtcNow.ToUnixTimeSeconds() - ts) < 240;

                        UpdateFriendFromResolvedTelemetry(peerCode, peerAddr, eps, peerActivity, peerShowcase, ts, isOnline);

                        return (true, string.IsNullOrWhiteSpace(peerName) ? "Player" : peerName, peerAddr, string.IsNullOrWhiteSpace(peerCode) ? normCode : peerCode, eps, isOnline);
                    }
                }
            }
        }
        catch { }

        return (false, "", "", normCode, new List<string>(), false);
    }

    private async Task<bool> DispatchSignalAsync(string targetCode, string signerCode, string ntfyChannelPrefix, object payloadObj)
    {
        var targetTopic = CleanTopicCode(targetCode);
        if (string.IsNullOrWhiteSpace(targetTopic)) return false;

        var innerJson = JsonSerializer.Serialize(payloadObj);

        if (IsWorkerConfigured())
        {
            try
            {
                using var req = BuildSignedWorkerPost("/api/friends/signal", innerJson, signerCode);
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5.0));
                using var resp = await _http.SendAsync(req, cts.Token);
                if (resp.IsSuccessStatusCode) return true;
            }
            catch { }
        }

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5.0));
            var ntfyPayload = new { topic = $"{ntfyChannelPrefix}-{targetTopic}", message = innerJson };
            var resp = await _http.PostAsJsonAsync("https://ntfy.sh", ntfyPayload, cts.Token);
            return resp.IsSuccessStatusCode;
        }
        catch { return false; }
    }

    public Task<bool> SendFriendRequestPacketAsync(string targetCode, string senderCode, string senderUsername, string senderAddress, string senderToken, bool isTrusted = false)
    {
        var normSender = NormalizeCode(senderCode);
        var normTarget = NormalizeCode(targetCode);
        return DispatchSignalAsync(normTarget, normSender, "gh3sync-req", new
        {
            type = "FRIEND_REQUEST",
            senderCode = normSender,
            toCode = normTarget,
            senderUsername = senderUsername ?? "Player",
            senderAddress = (senderAddress ?? "").TrimEnd('/'),
            senderEndpoints = CollectNormalizedEndpoints(senderAddress),
            senderToken = senderToken ?? "",
            isTrusted,
            timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
        });
    }

    public Task<bool> SendTrustUpgradePacketAsync(string targetCode, string senderCode, string senderUsername, string senderAddress, string senderToken)
    {
        var normSender = NormalizeCode(senderCode);
        var normTarget = NormalizeCode(targetCode);
        return DispatchSignalAsync(normTarget, normSender, "gh3sync-req", new
        {
            type = "TRUST_UPGRADE_REQUEST", isTrusted = true,
            senderCode = normSender,
            toCode = normTarget,
            senderUsername = senderUsername ?? "Player",
            senderAddress = (senderAddress ?? "").TrimEnd('/'),
            senderEndpoints = CollectNormalizedEndpoints(senderAddress),
            senderToken = senderToken ?? "",
            timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
        });
    }

    public Task<bool> SendTrustUpgradeAcceptPacketAsync(string targetCode, string myCode, string myUsername, string myAddress, string myToken)
    {
        var normMe = NormalizeCode(myCode);
        var normTarget = NormalizeCode(targetCode);
        return DispatchSignalAsync(normTarget, normMe, "gh3sync-ack", new
        {
            type = "TRUST_UPGRADE_ACCEPT", isTrusted = true,
            senderCode = normMe,
            toCode = normTarget,
            targetCode = normMe,
            targetUsername = myUsername ?? "Player",
            targetAddress = (myAddress ?? "").TrimEnd('/'),
            targetEndpoints = CollectNormalizedEndpoints(myAddress),
            targetToken = myToken ?? "",
            timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
        });
    }

    public Task<bool> SendFriendAcceptPacketAsync(string senderCode, string myCode, string myUsername, string myAddress, string myToken, bool isTrusted)
    {
        var normMe = NormalizeCode(myCode);
        var normTarget = NormalizeCode(senderCode);
        return DispatchSignalAsync(normTarget, normMe, "gh3sync-ack", new
        {
            type = "FRIEND_ACCEPT", isTrusted,
            senderCode = normMe,
            toCode = normTarget,
            targetCode = normMe,
            targetUsername = myUsername ?? "Player",
            targetAddress = (myAddress ?? "").TrimEnd('/'),
            targetEndpoints = CollectNormalizedEndpoints(myAddress),
            targetToken = myToken ?? "",
            timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
        });
    }

    public async Task<bool> SendUnfriendPacketAsync(string targetCode, string myCode, string myUsername)
    {
        var normMe = NormalizeCode(myCode);
        var normTarget = NormalizeCode(targetCode);
        var okReq = await DispatchSignalAsync(normTarget, normMe, "gh3sync-req", new
        {
            type = "UNFRIEND",
            senderCode = normMe,
            toCode = normTarget,
            senderUsername = myUsername ?? "Player",
            timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
        });
        // If not using Cloudflare Worker (ntfy fallback), also emit to ack topic in case peer is polling ack
        if (!IsWorkerConfigured())
        {
            await DispatchSignalAsync(normTarget, normMe, "gh3sync-ack", new
            {
                type = "UNFRIEND",
                senderCode = normMe,
                toCode = normTarget,
                senderUsername = myUsername ?? "Player",
                timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
            });
        }
        return okReq;
    }

    public event Action<string, string, string, string>? OnLobbyNote;

    public async Task<bool> SendLobbyNoteAsync(string target, string kind, string text)
    {
        // The general signaling fallback uses a public notification service. Keep player notes on the app relay.
        if (!IsWorkerConfigured() || kind is not ("message" or "vote" or "rematch" or "accept-rematch" or "decline-rematch") || text.Length is 0 or > 280) return false;
        var senderCode = NormalizeCode(AppConfig.Current.FriendCode);
        var body = JsonSerializer.Serialize(new
        {
            type = "LOBBY_NOTE", senderCode, toCode = NormalizeCode(target), kind, text,
            noteId = Guid.NewGuid().ToString("N"), timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
        });
        using var request = BuildSignedWorkerPost("/api/friends/signal", body, senderCode);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var result = await _http.SendAsync(request, timeout.Token);
        return result.IsSuccessStatusCode;
    }

    public Task<bool> SendLobbyReadyPacketAsync(string targetCode, string myCode, bool isReady, long readyStamp)
    {
        var normMe = NormalizeCode(myCode);
        var normTarget = NormalizeCode(targetCode);
        return DispatchSignalAsync(normTarget, normMe, "gh3sync-req", new
        {
            type = "LOBBY_READY_STATE",
            senderCode = normMe,
            toCode = normTarget,
            isReady, readyStamp,
            timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
        });
    }

    public Task<bool> SendRouletteRollPacketAsync(string targetCode, string myCode, int seed, List<string> songIds)
    {
        var normMe = NormalizeCode(myCode);
        var normTarget = NormalizeCode(targetCode);
        return DispatchSignalAsync(normTarget, normMe, "gh3sync-req", new
        {
            type = "LOBBY_ROULETTE_ROLL",
            senderCode = normMe,
            toCode = normTarget,
            seed,
            songIds = songIds ?? new List<string>(),
            timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
        });
    }

    public void TriggerPeerReadyChanged(string code, bool isReady, long stamp = 0) =>
        OnPeerReadyChanged?.Invoke(NormalizeCode(code), isReady, stamp, false);

    // Receipts travel only on the existing socket. Never persist or acknowledge a receipt.
    public async Task SendReadyReceiptAsync(string peer, long stamp)
    {
        var ws = _activeWs;
        if (ws?.State != WebSocketState.Open) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new {
                kind = "forward", toCode = peer,
                payload = new { type = "LOBBY_READY_RECEIPT", senderCode = NormalizeCode(AppConfig.Current.FriendCode),
                    toCode = peer, readyStamp = stamp }
            });
            await _wsSendLock.WaitAsync(timeout.Token);
            try { await ws.SendAsync(bytes, WebSocketMessageType.Text, true, timeout.Token); }
            finally { _wsSendLock.Release(); }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or InvalidOperationException) { }
    }
    public void TriggerPeerRouletteRoll(string code, int seed, List<string> songIds) => OnPeerRouletteRoll?.Invoke(code, seed, songIds);
    public void TriggerPlayInvite(string code, string username, string address) => OnPeerPlayInvite?.Invoke(code, username, address);

    public Task<bool> SendLobbyHypeSfxPacketAsync(string targetCode, string senderCode, string sfxType)
    {
        var normMe = NormalizeCode(senderCode);
        var normTarget = NormalizeCode(targetCode);
        return DispatchSignalAsync(normTarget, normMe, "gh3sync-req", new
        {
            type = "LOBBY_HYPE_SFX",
            senderCode = normMe,
            toCode = normTarget,
            sfxType = sfxType ?? "airhorn",
            timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
        });
    }

    public Task<bool> SendLobbyPlayInvitePacketAsync(string targetCode, string senderCode, string senderUsername, string senderAddress)
    {
        var normMe = NormalizeCode(senderCode);
        var normTarget = NormalizeCode(targetCode);
        return DispatchSignalAsync(normTarget, normMe, "gh3sync-req", new
        {
            type = "LOBBY_PLAY_INVITE",
            senderCode = normMe,
            toCode = normTarget,
            senderUsername = senderUsername ?? "Player",
            senderAddress = (senderAddress ?? "").TrimEnd('/'),
            timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
        });
    }

    public Task<bool> SendLobbySessionJoinPacketAsync(string targetCode, string senderCode, string senderUsername, string senderAddress)
    {
        var normMe = NormalizeCode(senderCode);
        var normTarget = NormalizeCode(targetCode);
        return DispatchSignalAsync(normTarget, normMe, "gh3sync-req", new
        {
            type = "LOBBY_SESSION_JOIN",
            senderCode = normMe,
            toCode = normTarget,
            senderUsername = senderUsername ?? "Player",
            senderAddress = (senderAddress ?? "").TrimEnd('/'),
            timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
        });
    }

    /// <summary>
    /// Forwards an HTTP request to a peer behind CGNAT through the Worker Durable Object HTTP-over-WS relay.
    /// </summary>
    public async Task<RelayHttpResponse> SendRelayHttpAsync(
        string targetCode,
        HttpMethod method,
        string pathAndQuery,
        IDictionary<string, string>? headers = null,
        byte[]? bodyBytes = null,
        string? contentType = null,
        CancellationToken ct = default)
    {
        if (!IsWorkerConfigured())
            return new RelayHttpResponse(false, 502, Array.Empty<byte>(), new(), "Worker relay URL is not configured.");

        var normTarget = NormalizeCode(targetCode);
        try
        {
            var single = await SendSingleRelayRequestAsync(normTarget, method, pathAndQuery, headers, bodyBytes, contentType, ct);
            if (!single.Response.Ok) return single.Response;
            if (single.ChunkedInfo is not { } chunkMeta)
                return single.Response;

            if (chunkMeta.TotalBytes <= 0)
                return new RelayHttpResponse(single.Response.Ok, single.Response.StatusCode, Array.Empty<byte>(), single.Response.Headers, single.Response.Error);

            // Reassemble oversized song/customs responses across <1 MiB DO WebSocket slices
            var combined = new byte[chunkMeta.TotalBytes];
            int offset = 0;
            int chunkSize = Math.Clamp(chunkMeta.ChunkSize, 32 * 1024, MaxSingleRelayResponseBytes);

            while (offset < chunkMeta.TotalBytes)
            {
                int count = Math.Min(chunkSize, chunkMeta.TotalBytes - offset);
                string chunkPath = $"__relay_chunk/{Uri.EscapeDataString(chunkMeta.ChunkId)}?offset={offset}&count={count}";
                RelayHttpResponse? sliceRes = null;
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    sliceRes = (await SendSingleRelayRequestAsync(normTarget, HttpMethod.Get, chunkPath, headers, null, null, ct)).Response;
                    if (sliceRes.Ok) break;
                    if (sliceRes.StatusCode == 429) return sliceRes;
                    if (attempt == 0) await Task.Delay(150, ct);
                }

                if (sliceRes == null || !sliceRes.Ok)
                {
                    return new RelayHttpResponse(false, sliceRes?.StatusCode ?? 502, Array.Empty<byte>(), chunkMeta.Headers,
                        $"Relay chunk fetch failed at offset {offset}/{chunkMeta.TotalBytes}: {sliceRes?.Error}");
                }

                if (sliceRes.Body.Length == 0)
                    return new RelayHttpResponse(false, 502, Array.Empty<byte>(), chunkMeta.Headers, "Unexpected empty relay chunk.");

                int copyLen = Math.Min(sliceRes.Body.Length, chunkMeta.TotalBytes - offset);
                Buffer.BlockCopy(sliceRes.Body, 0, combined, offset, copyLen);
                offset += copyLen;
            }

            bool ok = chunkMeta.StatusCode >= 200 && chunkMeta.StatusCode < 300;
            return new RelayHttpResponse(ok, chunkMeta.StatusCode, combined, chunkMeta.Headers, ok ? null : $"HTTP {chunkMeta.StatusCode}");
        }
        catch (Exception ex)
        {
            return new RelayHttpResponse(false, 502, Array.Empty<byte>(), new(), ex.Message);
        }
    }

    private readonly record struct RelayChunkMetadata(int StatusCode, Dictionary<string, string> Headers, string ChunkId, int TotalBytes, int ChunkSize);

    private readonly ConcurrentDictionary<string, RelayBackoff> _relayLimits = new(StringComparer.OrdinalIgnoreCase);

    internal bool RelayPaused(string code) =>
        _relayLimits.TryGetValue(NormalizeCode(code), out var gate) && gate.Paused(Environment.TickCount64);

    private Task<(RelayHttpResponse Response, RelayChunkMetadata? ChunkedInfo)> SendSingleRelayRequestAsync(
        string normTarget, HttpMethod method, string pathAndQuery, IDictionary<string, string>? headers,
        byte[]? bodyBytes, string? contentType, CancellationToken ct)
    {
        var gate = _relayLimits.GetOrAdd(normTarget, static _ => new RelayBackoff());
        return gate.SendAsync<(RelayHttpResponse Response, RelayChunkMetadata? ChunkedInfo)>(
            () => ExchangeRelayRequestAsync(normTarget, method, pathAndQuery, headers, bodyBytes, contentType, ct),
            result =>
            {
                if (result.Response.StatusCode != 429) return null;
                result.Response.Headers.TryGetValue("Retry-After", out var delay);
                int seconds = 61;
                if (System.Net.Http.Headers.RetryConditionHeaderValue.TryParse(delay, out var retry))
                {
                    var wait = retry.Delta ?? (retry.Date - DateTimeOffset.UtcNow);
                    if (wait.HasValue) seconds = (int)Math.Clamp(Math.Ceiling(wait.Value.TotalSeconds), 61, int.MaxValue);
                }
                _logger?.LogWarn($"[P2P] Relay HTTP 429. Pausing requests to this peer for {seconds}s.");
                return seconds;
            },
            () => (new RelayHttpResponse(false, 429, [], new(), "Relay rate limit cooldown."), null),
            static () => Environment.TickCount64, ct);
    }

    private async Task<(RelayHttpResponse Response, RelayChunkMetadata? ChunkedInfo)> ExchangeRelayRequestAsync(
        string normTarget,
        HttpMethod method,
        string pathAndQuery,
        IDictionary<string, string>? headers,
        byte[]? bodyBytes,
        string? contentType,
        CancellationToken ct)
    {
        var cleanPath = (pathAndQuery ?? "/").TrimStart('/');
        var normalizedPath = cleanPath.StartsWith("__relay_chunk/", StringComparison.OrdinalIgnoreCase)
            ? "/" + cleanPath
            : "/" + cleanPath;

        var relayBody = JsonSerializer.Serialize(new
        {
            method = method.Method,
            path = normalizedPath,
            headers = headers ?? new Dictionary<string, string>(),
            contentType = contentType ?? "",
            bodyBase64 = bodyBytes != null && bodyBytes.Length > 0 ? Convert.ToBase64String(bodyBytes) : ""
        });

        using var req = new HttpRequestMessage(HttpMethod.Post, $"{GetWorkerBaseUrl()}/api/relay/forward/{Uri.EscapeDataString(normTarget)}")
        {
            Content = new StringContent(relayBody, Encoding.UTF8, "application/json")
        };
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(TimeSpan.FromSeconds(30));
        using var resp = await _http.SendAsync(req, linked.Token);
        if ((int)resp.StatusCode == 429)
        {
            var limits = new Dictionary<string, string>();
            if (resp.Headers.RetryAfter is { } delay) limits["Retry-After"] = delay.ToString();
            return (new RelayHttpResponse(false, 429, [], limits, "HTTP 429"), null);
        }
        var rawText = await resp.Content.ReadAsStringAsync(linked.Token);

        try
        {
            using var doc = JsonDocument.Parse(rawText);
            var root = doc.RootElement;
            int innerStatus = root.TryGetProperty("status", out var st) && st.TryGetInt32(out var sInt) ? sInt : (int)resp.StatusCode;
            var respHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (root.TryGetProperty("headers", out var hdrObj) && hdrObj.ValueKind == JsonValueKind.Object)
            {
                foreach (var p in hdrObj.EnumerateObject())
                    respHeaders[p.Name] = p.Value.GetString() ?? "";
            }

            if (root.TryGetProperty("chunked", out var chP) && chP.ValueKind == JsonValueKind.True)
            {
                string chunkId = root.TryGetProperty("chunkId", out var cidP) ? (cidP.GetString() ?? "") : "";
                int totalBytes = root.TryGetProperty("totalBytes", out var tbP) && tbP.TryGetInt32(out var tb) ? tb : 0;
                int chunkSize = root.TryGetProperty("chunkSize", out var csP) && csP.TryGetInt32(out var cs) ? cs : MaxSingleRelayResponseBytes;
                bool okChunk = innerStatus >= 200 && innerStatus < 300;
                return (new RelayHttpResponse(okChunk, innerStatus, Array.Empty<byte>(), respHeaders, okChunk ? null : $"HTTP {innerStatus}"),
                    new RelayChunkMetadata(innerStatus, respHeaders, chunkId, totalBytes, chunkSize));
            }

            string b64 = root.TryGetProperty("bodyBase64", out var bP) ? bP.GetString() ?? "" : "";
            byte[] outBytes = !string.IsNullOrEmpty(b64) ? Convert.FromBase64String(b64) : Encoding.UTF8.GetBytes(rawText);
            bool ok = innerStatus >= 200 && innerStatus < 300;
            return (new RelayHttpResponse(ok, innerStatus, outBytes, respHeaders, ok ? null : $"HTTP {innerStatus}"), null);
        }
        catch
        {
            return (new RelayHttpResponse(resp.IsSuccessStatusCode, (int)resp.StatusCode, Encoding.UTF8.GetBytes(rawText), new(), resp.IsSuccessStatusCode ? null : rawText), null);
        }
    }

    private static bool IsAllowedRelayPath(string pathAndQuery)
    {
        var path = (pathAndQuery ?? "").Split('?')[0].Trim();
        if (path.Equals("/api/auth/challenge", StringComparison.OrdinalIgnoreCase)) return true;
        if (path.Equals("/api/manifest", StringComparison.OrdinalIgnoreCase)) return true;
        if (path.Equals("/api/download-customs-pak", StringComparison.OrdinalIgnoreCase)) return true;
        if (path.StartsWith("/api/download/", StringComparison.OrdinalIgnoreCase)) return true;
        if (path.Equals("/api/profile", StringComparison.OrdinalIgnoreCase)) return true;
        if (path.Equals("/api/friends/request", StringComparison.OrdinalIgnoreCase)) return true;
        if (path.Equals("/api/friends/accept", StringComparison.OrdinalIgnoreCase)) return true;
        if (path.Equals("/api/friends/decline", StringComparison.OrdinalIgnoreCase)) return true;
        if (path.Equals("/api/friends/unfriend", StringComparison.OrdinalIgnoreCase)) return true;
        if (path.Equals("/api/friends/check-status", StringComparison.OrdinalIgnoreCase)) return true;
        if (path.Equals("/api/friends/trust-upgrade", StringComparison.OrdinalIgnoreCase)) return true;
        if (path.Equals("/api/friends/trust-upgrade-accept", StringComparison.OrdinalIgnoreCase)) return true;
        if (path.Equals("/api/lobby/ready", StringComparison.OrdinalIgnoreCase)) return true;
        if (path.Equals("/api/lobby/roulette-roll", StringComparison.OrdinalIgnoreCase)) return true;
        if (path.Equals("/api/lobby/hype-sfx", StringComparison.OrdinalIgnoreCase)) return true;
        if (path.Equals("/api/lobby/play-invite", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private void CleanupExpiredRelayChunks()
    {
        var now = DateTime.UtcNow;
        foreach (var kv in _relayChunkCache)
        {
            if (now >= kv.Value.ExpiresUtc)
                _relayChunkCache.TryRemove(kv.Key, out _);
        }
        if (_relayChunkCache.Count > 4)
        {
            foreach (var oldest in _relayChunkCache.OrderBy(k => k.Value.ExpiresUtc).Take(_relayChunkCache.Count - 4))
                _relayChunkCache.TryRemove(oldest.Key, out _);
        }
    }

    private async Task HandleIncomingRelayRequestAsync(ClientWebSocket ws, string reqId, JsonElement payload, CancellationToken ct)
    {
        int status = 403;
        string bodyB64 = "";
        var respHeaders = new Dictionary<string, string>();
        bool sendChunkedManifest = false;
        string chunkId = "";
        int chunkTotalBytes = 0;

        try
        {
            var methodStr = payload.TryGetProperty("method", out var mp) ? (mp.GetString() ?? "GET").ToUpperInvariant() : "GET";
            var path = payload.TryGetProperty("path", out var pp) ? pp.GetString() ?? "/" : "/";
            var contentType = payload.TryGetProperty("contentType", out var ctp) ? ctp.GetString() ?? "application/json" : "application/json";
            var inB64 = payload.TryGetProperty("bodyBase64", out var bp) ? bp.GetString() ?? "" : "";

            // Internal chunk fetch endpoint used cleanly by oversized relay downloads (>384 KB)
            if (methodStr == "GET" && path.StartsWith("/__relay_chunk/", StringComparison.OrdinalIgnoreCase))
            {
                CleanupExpiredRelayChunks();
                var qIdx = path.IndexOf('?');
                var basePart = (qIdx >= 0 ? path.Substring(0, qIdx) : path).Substring("/__relay_chunk/".Length).Trim('/');
                var queryPart = qIdx >= 0 ? path.Substring(qIdx) : "";
                var qp = System.Web.HttpUtility.ParseQueryString(queryPart);
                int offset = int.TryParse(qp["offset"], out var o) ? Math.Max(0, o) : 0;
                int count = int.TryParse(qp["count"], out var c) ? Math.Clamp(c, 1, MaxSingleRelayResponseBytes) : MaxSingleRelayResponseBytes;

                if (_relayChunkCache.TryGetValue(Uri.UnescapeDataString(basePart), out var cached) && offset < cached.Bytes.Length)
                {
                    int actual = Math.Min(count, cached.Bytes.Length - offset);
                    status = 200;
                    bodyB64 = Convert.ToBase64String(cached.Bytes, offset, actual);
                    if (offset + actual >= cached.Bytes.Length)
                        _relayChunkCache.TryRemove(Uri.UnescapeDataString(basePart), out _);
                }
                else
                {
                    status = 404;
                    bodyB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("{\"error\":\"Relay chunk expired or not found\"}"));
                }
            }
            else if (IsAllowedRelayPath(path))
            {
                var targetUrl = $"http://127.0.0.1:{LocalServerPort}{path}";
                using var localReq = new HttpRequestMessage(methodStr == "POST" ? HttpMethod.Post : HttpMethod.Get, targetUrl);
                localReq.Headers.TryAddWithoutValidation("X-GH3-Via-Relay", "1");

                if (payload.TryGetProperty("headers", out var hdrs) && hdrs.ValueKind == JsonValueKind.Object)
                {
                    foreach (var h in hdrs.EnumerateObject())
                    {
                        var val = h.Value.GetString();
                        if (!string.IsNullOrEmpty(val) && !h.Name.Equals("Host", StringComparison.OrdinalIgnoreCase))
                            localReq.Headers.TryAddWithoutValidation(h.Name, val);
                    }
                }

                if (methodStr == "POST" && !string.IsNullOrEmpty(inB64))
                {
                    var rawBytes = Convert.FromBase64String(inB64);
                    localReq.Content = new ByteArrayContent(rawBytes);
                    if (!string.IsNullOrWhiteSpace(contentType))
                        localReq.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
                }

                using var localResp = await _relayLocalHttp.SendAsync(localReq, ct);
                status = (int)localResp.StatusCode;
                var respBytes = await localResp.Content.ReadAsByteArrayAsync(ct);
                foreach (var h in localResp.Headers)
                    respHeaders[h.Key] = string.Join(",", h.Value);

                if (respBytes.Length > MaxSingleRelayResponseBytes)
                {
                    CleanupExpiredRelayChunks();
                    chunkId = Guid.NewGuid().ToString("N")[..12];
                    _relayChunkCache[chunkId] = new CachedRelayResponse
                    {
                        Bytes = respBytes,
                        ExpiresUtc = DateTime.UtcNow.AddMinutes(3)
                    };
                    sendChunkedManifest = true;
                    chunkTotalBytes = respBytes.Length;
                }
                else
                {
                    bodyB64 = Convert.ToBase64String(respBytes);
                }
            }
            else
            {
                status = 403;
                bodyB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("{\"error\":\"Forbidden over P2P relay\"}"));
            }
        }
        catch (Exception ex)
        {
            status = 502;
            bodyB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { error = ex.Message })));
        }

        try
        {
            object respObj = sendChunkedManifest
                ? new
                {
                    kind = "relay_resp",
                    reqId,
                    status,
                    headers = respHeaders,
                    chunked = true,
                    chunkId,
                    totalBytes = chunkTotalBytes,
                    chunkSize = MaxSingleRelayResponseBytes
                }
                : new
                {
                    kind = "relay_resp",
                    reqId,
                    status,
                    headers = respHeaders,
                    bodyBase64 = bodyB64
                };
            var respJson = JsonSerializer.Serialize(respObj);
            await _wsSendLock.WaitAsync(ct);
            try
            {
                if (ws.State == WebSocketState.Open)
                    await ws.SendAsync(Encoding.UTF8.GetBytes(respJson), WebSocketMessageType.Text, true, ct);
            }
            finally { _wsSendLock.Release(); }
        }
        catch { }
    }

    private async Task RunWorkerWebSocketLoopAsync(CancellationToken ct)
    {
        int backoffMs = 1500;
        while (!ct.IsCancellationRequested)
        {
            if (!IsWorkerConfigured() || string.IsNullOrWhiteSpace(AppConfig.Current.FriendCode) ||
                (!AppConfig.Current.HasClaimedStageName && WorkerRelayOverrideUrl == null))
            {
                IsWorkerWebSocketConnected = false;
                try { await Task.Delay(3000, ct); } catch (OperationCanceledException) { break; }
                continue;
            }

            try
            {
                var baseUrl = GetWorkerBaseUrl();
                var wsBase = baseUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                    ? "wss://" + baseUrl.Substring(8)
                    : "ws://" + baseUrl.Substring(7);
                var wsUri = new Uri($"{wsBase}/ws?code={Uri.EscapeDataString(NormalizeCode(AppConfig.Current.FriendCode))}");

                using var ws = new ClientWebSocket();
                ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(30);
                _activeWs = ws;

                using var connCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                connCts.CancelAfter(TimeSpan.FromSeconds(10));
                await ws.ConnectAsync(wsUri, connCts.Token);

                IsWorkerWebSocketConnected = true;
                backoffMs = 1500;
                _logger?.LogInfo($"[WORKER WS] Connected real-time signaling & built-in relay hub ({wsUri.Host}).");

                // Drain any pending Worker D1 inbox events immediately upon connect
                await PollWorkerInboxAsync(ct);

                var buf = new byte[65536];
                while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
                {
                    using var ms = new MemoryStream();
                    WebSocketReceiveResult res;
                    do
                    {
                        res = await ws.ReceiveAsync(new ArraySegment<byte>(buf), ct);
                        if (res.MessageType == WebSocketMessageType.Close) break;
                        ms.Write(buf, 0, res.Count);
                    } while (!res.EndOfMessage);

                    if (res.MessageType == WebSocketMessageType.Close) break;
                    var text = Encoding.UTF8.GetString(ms.ToArray());
                    if (string.IsNullOrWhiteSpace(text)) continue;

                    using var doc = JsonDocument.Parse(text);
                    var root = doc.RootElement;
                    var kind = root.TryGetProperty("kind", out var kp) ? kp.GetString() ?? "" : "";
                    if (kind == "signal" && root.TryGetProperty("payload", out var sigPayload))
                    {
                        var evId = root.TryGetProperty("id", out var idp) ? idp.GetString() ?? "" : "";
                        HandleSignalJson(sigPayload.GetRawText(), evId);
                        if (!string.IsNullOrEmpty(evId))
                            _ = AckWorkerInboxAsync(new[] { evId }, ct);
                    }
                    else if (kind == "relay_req" && root.TryGetProperty("reqId", out var ridp) && root.TryGetProperty("payload", out var rpay))
                    {
                        var rId = ridp.GetString() ?? "";
                        var rPayClone = rpay.Clone();
                        _ = Task.Run(() => HandleIncomingRelayRequestAsync(ws, rId, rPayClone, ct), ct);
                    }
                }
            }
            catch (OperationCanceledException) { break; }
            catch { }
            finally
            {
                IsWorkerWebSocketConnected = false;
                _activeWs = null;
            }

            try
            {
                await Task.Delay(backoffMs, ct);
                backoffMs = Math.Min(30_000, backoffMs * 2);
            }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task PollWorkerInboxAsync(CancellationToken ct)
    {
        if (!IsWorkerConfigured() || string.IsNullOrWhiteSpace(AppConfig.Current.FriendCode)) return;
        try
        {
            var myNorm = NormalizeCode(AppConfig.Current.FriendCode);
            var url = $"{GetWorkerBaseUrl()}/api/inbox?code={Uri.EscapeDataString(myNorm)}";
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(5.0));
            using var resp = await _http.GetAsync(url, cts.Token);
            if (!resp.IsSuccessStatusCode) return;

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(cts.Token));
            if (doc.RootElement.TryGetProperty("events", out var events) && events.ValueKind == JsonValueKind.Array)
            {
                var ackIds = new List<string>();
                foreach (var ev in events.EnumerateArray())
                {
                    var id = ev.TryGetProperty("id", out var idp) ? idp.GetString() ?? "" : "";
                    if (ev.TryGetProperty("payload", out var pay))
                    {
                        HandleSignalJson(pay.GetRawText(), id);
                        if (!string.IsNullOrEmpty(id)) ackIds.Add(id);
                    }
                }
                if (ackIds.Count > 0)
                    await AckWorkerInboxAsync(ackIds, ct);
            }
        }
        catch { }
    }

    private async Task AckWorkerInboxAsync(IEnumerable<string> ids, CancellationToken ct)
    {
        var idList = ids.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToList();
        if (idList.Count == 0 || !IsWorkerConfigured()) return;
        try
        {
            var myNorm = NormalizeCode(AppConfig.Current.FriendCode);
            var body = JsonSerializer.Serialize(new { code = myNorm, ids = idList });
            using var req = BuildSignedWorkerPost("/api/inbox/ack", body, myNorm);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(5.0));
            await _http.SendAsync(req, cts.Token);
        }
        catch { }
    }

    public async Task SendWsPresencePingAsync(string activityStatus, string showcaseSong)
    {
        var ws = _activeWs;
        if (ws == null || ws.State != WebSocketState.Open) return;
        try
        {
            var json = JsonSerializer.Serialize(new
            {
                kind = "ping",
                activityStatus = string.IsNullOrWhiteSpace(activityStatus) ? "Online" : activityStatus,
                showcaseSong = showcaseSong ?? ""
            });
            await _wsSendLock.WaitAsync();
            try
            {
                if (ws.State == WebSocketState.Open)
                    await ws.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, CancellationToken.None);
            }
            finally { _wsSendLock.Release(); }
        }
        catch { }
    }

    private bool WasUnfriendedSince(string senderCode, long msgTimestamp)
    {
        if (string.IsNullOrWhiteSpace(senderCode) || AppConfig.Current.UnfriendedTimestampsUtc == null) return false;
        var norm = NormalizeCode(senderCode);
        if (AppConfig.Current.UnfriendedTimestampsUtc.TryGetValue(norm, out var ufTs))
        {
            // Ignore stale friend-request / acceptance replays older than or equal to the unfriend moment
            if (msgTimestamp <= 0 || msgTimestamp <= ufTs) return true;
        }
        return false;
    }

    private void HandleSignalJson(string msgText, string msgId = "")
    {
        if (string.IsNullOrWhiteSpace(msgText) || !msgText.TrimStart().StartsWith("{")) return;
        if (!string.IsNullOrEmpty(msgId))
        {
            lock (_dedupLock)
            {
                if (_processedMessageIds.Contains(msgId)) return;
                _processedMessageIds.Add(msgId);
                if (_processedMessageIds.Count > 1000) _processedMessageIds.Clear();
            }
        }

        try
        {
            using var msgDoc = JsonDocument.Parse(msgText);
            var mr = msgDoc.RootElement;
            string type = mr.TryGetProperty("type", out var tp) ? tp.GetString() ?? "" : "";
            string sCode = mr.TryGetProperty("senderCode", out var sc) ? sc.GetString() ?? "" : "";
            string sName = mr.TryGetProperty("senderUsername", out var sn) ? sn.GetString() ?? "Friend" : "Friend";
            string sAddr = mr.TryGetProperty("senderAddress", out var sa) ? sa.GetString() ?? "" : "";
            string sTok = mr.TryGetProperty("senderToken", out var st) ? st.GetString() ?? "" : "";
            bool isTrusted = mr.TryGetProperty("isTrusted", out var it) && it.GetBoolean();
            long msgTs = mr.TryGetProperty("timestamp", out var tsP) && tsP.TryGetInt64(out var pTs) ? pTs : 0;

            string tCode = mr.TryGetProperty("targetCode", out var tc) ? tc.GetString() ?? "" : sCode;
            string tName = mr.TryGetProperty("targetUsername", out var tn) ? tn.GetString() ?? "Friend" : sName;
            string tAddr = mr.TryGetProperty("targetAddress", out var ta) ? ta.GetString() ?? "" : sAddr;
            string tTok = mr.TryGetProperty("targetToken", out var tt) ? tt.GetString() ?? "" : sTok;

            var myNorm = NormalizeCode(AppConfig.Current.FriendCode);

            if (type is "LOBBY_READY_STATE" or "LOBBY_READY_RECEIPT" or "LOBBY_SESSION_JOIN")
            {
                if (!mr.TryGetProperty("toCode", out var recipient) || NormalizeCode(recipient.GetString() ?? "") != myNorm) return;
                if (msgTs > 0 && Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - (double)msgTs) > 60) return;
            }
            if (type == "LOBBY_READY_RECEIPT")
            {
                if (mr.TryGetProperty("readyStamp", out var receipt) && receipt.TryGetInt64(out long stamp))
                    OnReadyReceipt?.Invoke(NormalizeCode(sCode), stamp);
                return;
            }
            if (type == "UNFRIEND" && !string.IsNullOrWhiteSpace(sCode) && !NormalizeCode(sCode).Equals(myNorm, StringComparison.OrdinalIgnoreCase))
            {
                _friends.ReceiveUnfriend(sCode);
                OnPeerUnfriended?.Invoke(NormalizeCode(sCode));
                _logger?.LogInfo($"[SIGNALING] Peer {sCode} unfriended mutually — removed locally.");
                return;
            }

            if (type == "FRIEND_REQUEST" && !string.IsNullOrWhiteSpace(sCode) && !NormalizeCode(sCode).Equals(myNorm, StringComparison.OrdinalIgnoreCase))
            {
                if (WasUnfriendedSince(sCode, msgTs)) return;
                _friends.ReceiveIncomingRequest(sCode, sName, sAddr, sTok, isTrusted);
                _logger?.LogInfo($"[SIGNALING] Received friend request from {sName} ({sCode}) at {sAddr} [Trusted: {isTrusted}]");
            }
            else if (type == "TRUST_UPGRADE_REQUEST" && !string.IsNullOrWhiteSpace(sCode) && !NormalizeCode(sCode).Equals(myNorm, StringComparison.OrdinalIgnoreCase))
            {
                if (WasUnfriendedSince(sCode, msgTs)) return;
                _friends.ReceiveTrustUpgradeRequest(sCode, sName, sAddr, sTok);
                _logger?.LogInfo($"[SIGNALING] Received trust upgrade request from {sName} ({sCode})");
            }
            else if (type == "FRIEND_ACCEPT" && !string.IsNullOrWhiteSpace(tCode) && !NormalizeCode(tCode).Equals(myNorm, StringComparison.OrdinalIgnoreCase))
            {
                if (WasUnfriendedSince(tCode, msgTs)) return;
                _friends.HandleRemoteAcceptance(tCode, tName, tAddr, tTok, isTrusted);
                _logger?.LogInfo($"[SIGNALING] Remote friend {tName} ({tCode}) accepted friend request!");
            }
            else if (type == "TRUST_UPGRADE_ACCEPT" && !string.IsNullOrWhiteSpace(tCode) && !NormalizeCode(tCode).Equals(myNorm, StringComparison.OrdinalIgnoreCase))
            {
                if (WasUnfriendedSince(tCode, msgTs)) return;
                _friends.ProcessTrustUpgradeAccepted(tCode, tName, tAddr, tTok);
                _logger?.LogInfo($"[SIGNALING] Remote friend {tName} ({tCode}) accepted trust upgrade!");
            }
            else if (type == "LOBBY_NOTE")
            {
                var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                if (msgTs < now - 600 || msgTs > now + 60 || WasUnfriendedSince(sCode, msgTs)) return;
                var id = mr.GetProperty("noteId").GetString();
                var kind = mr.GetProperty("kind").GetString();
                var text = mr.GetProperty("text").GetString();
                if (id is { Length: 32 } && kind is "message" or "vote" or "rematch" or "accept-rematch" or "decline-rematch" && text is { Length: > 0 and <= 280 } &&
                    NormalizeCode(mr.GetProperty("toCode").GetString() ?? "") == myNorm)
                    OnLobbyNote?.Invoke(NormalizeCode(sCode), id, kind, text);
            }
            else if (type == "LOBBY_READY_STATE" && !string.IsNullOrWhiteSpace(sCode) && !NormalizeCode(sCode).Equals(myNorm, StringComparison.OrdinalIgnoreCase))
            {
                bool isReady = mr.TryGetProperty("isReady", out var rp) && rp.GetBoolean();
                long stamp = mr.TryGetProperty("readyStamp", out var rs) && rs.TryGetInt64(out var n) ? n : 0;
                OnPeerReadyChanged?.Invoke(NormalizeCode(sCode), isReady, stamp, true);
            }
            else if (type == "LOBBY_ROULETTE_ROLL" && !string.IsNullOrWhiteSpace(sCode) && !NormalizeCode(sCode).Equals(myNorm, StringComparison.OrdinalIgnoreCase))
            {
                int seed = mr.TryGetProperty("seed", out var sp) ? sp.GetInt32() : 0;
                var songIds = new List<string>();
                if (mr.TryGetProperty("songIds", out var sArr) && sArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in sArr.EnumerateArray())
                        if (!string.IsNullOrWhiteSpace(item.GetString())) songIds.Add(item.GetString()!);
                }
                OnPeerRouletteRoll?.Invoke(sCode, seed, songIds);
            }
            else if (type == "LOBBY_HYPE_SFX" && !string.IsNullOrWhiteSpace(sCode) && !NormalizeCode(sCode).Equals(myNorm, StringComparison.OrdinalIgnoreCase))
            {
                string sfxType = mr.TryGetProperty("sfxType", out var sfp) ? sfp.GetString() ?? "airhorn" : "airhorn";
                OnPeerHypeSfx?.Invoke(sCode, sfxType);
            }
            else if (type == "LOBBY_PLAY_INVITE" && !string.IsNullOrWhiteSpace(sCode) && !NormalizeCode(sCode).Equals(myNorm, StringComparison.OrdinalIgnoreCase))
            {
                OnPeerPlayInvite?.Invoke(sCode, sName, sAddr);
            }
            else if (type == "LOBBY_SESSION_JOIN" && !string.IsNullOrWhiteSpace(sCode) && !NormalizeCode(sCode).Equals(myNorm, StringComparison.OrdinalIgnoreCase))
            {
                OnPeerLobbyJoin?.Invoke(sCode, sName, sAddr);
            }
            else if (type == "PROFILE_UPDATED" && !string.IsNullOrWhiteSpace(sCode) && !NormalizeCode(sCode).Equals(myNorm, StringComparison.OrdinalIgnoreCase))
            {
                var scNorm = NormalizeCode(sCode);
                string newShow = mr.TryGetProperty("showcaseSong", out var shp) ? shp.GetString() ?? "" : "";
                string newAv = mr.TryGetProperty("avatarB64", out var avp) ? avp.GetString() ?? "" : "";
                int newCnt = mr.TryGetProperty("songCount", out var scp) && scp.TryGetInt32(out var scVal) ? scVal : -1;
                var friend = AppConfig.Current.Friends.FirstOrDefault(f => f.FriendCode.Equals(scNorm, StringComparison.OrdinalIgnoreCase));
                if (friend != null)
                {
                    if (!string.IsNullOrWhiteSpace(sName)) friend.Username = sName.Trim();
                    friend.ShowcaseSong = newShow;
                    if (!string.IsNullOrEmpty(newAv)) friend.AvatarBase64 = newAv;
                    if (newCnt >= 0) friend.SongCount = newCnt;
                    AppConfig.Save();
                }
                OnPeerProfileUpdated?.Invoke(scNorm, sName, newShow, newAv, newCnt);
            }
            else if (type == "SONG_QUEUE_REQUEST" && !string.IsNullOrWhiteSpace(sCode) && !NormalizeCode(sCode).Equals(myNorm, StringComparison.OrdinalIgnoreCase))
            {
                OnQueuedSongSyncNotify?.Invoke(NormalizeCode(sCode), sName);
            }
            else if (type == "SUPPORT_REPLY" || type == "SUPPORT_TICKET_REPLY")
            {
                string tId = mr.TryGetProperty("ticketId", out var tip) ? tip.GetString() ?? "" : "";
                string msgBody = mr.TryGetProperty("message", out var mp) ? mp.GetString() ?? "" : "";
                string rst = mr.TryGetProperty("rstCode", out var rp) ? rp.GetString() ?? "" : "";
                long cat = mr.TryGetProperty("createdAt", out var cp) && cp.TryGetInt64(out var cv) ? cv : DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                if (tId == AppConfig.Current.SupportTicketId || type == "SUPPORT_REPLY")
                    OnSupportReplyReceived?.Invoke(tId, msgBody, rst, cat);
            }
            else if (type == "BROADCAST_UPDATED")
            {
                string ann = mr.TryGetProperty("announcement", out var ap) ? ap.GetString() ?? "" : "";
                OnGlobalBroadcastUpdated?.Invoke(ann);
            }
        }
        catch { }
    }

    private async Task RunSignalingLoopAsync(CancellationToken ct)
    {
        var presence = new PresenceRefresh(_http);
        int cycleIndex = 0;
        while (!ct.IsCancellationRequested)
        {
            cycleIndex++;
            try
            {
                var myCode = AppConfig.Current.FriendCode;
                var myCleanTopic = CleanTopicCode(myCode);
                var myBestAddress = FriendService.BestAddressProvider?.Invoke() ?? "";
                var myEndpoints = BestEndpointsProvider?.Invoke();

                // 1. Publish live heartbeat (DO WebSocket ping when connected; full D1 register every ~5 min or on change)
                if (!string.IsNullOrWhiteSpace(myCleanTopic))
                {
                    await PublishHeartbeatAsync(myCode, AppConfig.Current.Username, myBestAddress, myEndpoints, forceWrite: cycleIndex == 1);
                }

                // 2. Poll Worker inbox only on startup / every 4th cycle (~100s) when WebSocket is connected (WS already pushes real-time), or every cycle if offline/legacy
                if (!string.IsNullOrWhiteSpace(myCleanTopic))
                {
                    if (IsWorkerConfigured())
                    {
                        if (!IsWorkerWebSocketConnected || cycleIndex == 1 || cycleIndex % 4 == 0)
                            await PollWorkerInboxAsync(ct);
                    }
                    else
                    {
                        await PollRequestsTopicAsync(myCleanTopic, ct);
                        await PollAcceptTopicAsync(myCleanTopic, ct);
                    }
                }

                // 3. Offline-tolerant retry ONLY when Worker is not configured (Worker already stores D1 inbox)
                if (!IsWorkerConfigured())
                {
                    var outgoingPending = AppConfig.Current.FriendRequests
                        .Where(r => r.Direction.Equals("Outgoing", StringComparison.OrdinalIgnoreCase) && r.Status.Equals("Pending", StringComparison.OrdinalIgnoreCase))
                        .ToList();
                    foreach (var pending in outgoingPending)
                    {
                        var targetClean = CleanTopicCode(pending.FriendCode);
                        if (!string.IsNullOrWhiteSpace(targetClean))
                        {
                            if (pending.RequestType == "TrustUpgrade")
                                await SendTrustUpgradePacketAsync(pending.FriendCode, myCode, AppConfig.Current.Username, myBestAddress, pending.ProposedTrustToken);
                            else await SendFriendRequestPacketAsync(pending.FriendCode, myCode, AppConfig.Current.Username, myBestAddress, pending.ProposedTrustToken, pending.IsTrustedRequest);
                        }
                    }
                }

                if (IsWorkerConfigured())
                {
                    if (AppConfig.Current.HasClaimedStageName || WorkerRelayOverrideUrl != null)
                        await presence.RunAsync(GetWorkerBaseUrl(),
                            AppConfig.Current.Friends.Select(f => NormalizeCode(f.FriendCode)),
                            DateTimeOffset.UtcNow, (code, row) => ReadPeer(code, row), ct);
                }
                else if (cycleIndex % 2 == 0)
                {
                    var friends = AppConfig.Current.Friends.ToList();
                    foreach (var friend in friends)
                    {
                        var fTopic = CleanTopicCode(friend.FriendCode);
                        if (string.IsNullOrWhiteSpace(fTopic)) continue;

                        var (found, _, liveAddr, _, eps, _) = await ResolvePeerWithEndpointsAsync(friend.FriendCode);
                        if (found)
                        {
                            bool changed = false;
                            if (!string.IsNullOrWhiteSpace(liveAddr) && friend.LastAddress != liveAddr)
                            {
                                friend.LastAddress = liveAddr;
                                changed = true;
                            }
                            if (eps.Count > 0 && !eps.SequenceEqual(friend.Endpoints ?? new List<string>()))
                            {
                                friend.Endpoints = eps;
                                changed = true;
                            }
                            if (changed) AppConfig.Save();
                        }
                    }
                }
            }
            catch { }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(25.0), ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task PollRequestsTopicAsync(string myCleanTopic, CancellationToken ct)
    {
        try
        {
            var url = $"https://ntfy.sh/gh3sync-req-{myCleanTopic}/json?poll=1&since=24h";
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(6.0));

            var resp = await _http.GetAsync(url, cts.Token);
            if (!resp.IsSuccessStatusCode) return;

            var rawJson = await resp.Content.ReadAsStringAsync(cts.Token);
            if (string.IsNullOrWhiteSpace(rawJson)) return;

            foreach (var line in rawJson.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                var id = root.TryGetProperty("id", out var ip) ? ip.GetString() ?? "" : "";
                if (root.TryGetProperty("message", out var msgProp) && msgProp.ValueKind == JsonValueKind.String)
                {
                    HandleSignalJson(msgProp.GetString() ?? "", id);
                }
            }
        }
        catch { }
    }

    private async Task PollAcceptTopicAsync(string myCleanTopic, CancellationToken ct)
    {
        try
        {
            var url = $"https://ntfy.sh/gh3sync-ack-{myCleanTopic}/json?poll=1&since=24h";
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(6.0));

            var resp = await _http.GetAsync(url, cts.Token);
            if (!resp.IsSuccessStatusCode) return;

            var rawJson = await resp.Content.ReadAsStringAsync(cts.Token);
            if (string.IsNullOrWhiteSpace(rawJson)) return;

            foreach (var line in rawJson.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                var id = root.TryGetProperty("id", out var ip) ? ip.GetString() ?? "" : "";
                if (root.TryGetProperty("message", out var msgProp) && msgProp.ValueKind == JsonValueKind.String)
                {
                    HandleSignalJson(msgProp.GetString() ?? "", id);
                }
            }
        }
        catch { }
    }

    // ==================== ACCOUNT SETUP, PASSWORDS, BACKUP CODES, SECURITY QUESTIONS, AVATARS & OFFLINE CATALOG ====================
    public static string GenerateRecoveryKey() => GenerateBackupCodes(1)[0];

    public static List<string> GenerateBackupCodes(int count = 5)
    {
        const string chars = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        var list = new List<string>(count);
        Span<char> buf = stackalloc char[12];
        for (int n = 0; n < count; n++)
        {
            for (int i = 0; i < 12; i++)
                buf[i] = chars[RandomNumberGenerator.GetInt32(chars.Length)];
            list.Add($"ROCK-{new string(buf[..4])}-{new string(buf[4..8])}-{new string(buf[8..12])}");
        }
        return list;
    }

    public static string NormalizeAnswer(string? answer)
    {
        return System.Text.RegularExpressions.Regex.Replace((answer ?? "").Trim().ToLowerInvariant(), @"\s+", " ");
    }

    public static string ComputeAccountVerifierHex(string secret)
    {
        var raw = Encoding.UTF8.GetBytes("gh3sync-auth-v1:" + (secret ?? "").Trim());
        return Convert.ToHexString(SHA256.HashData(raw)).ToLowerInvariant();
    }

    public static string CompressAvatarImageFileToBase64(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return "";
        using var src = System.Drawing.Image.FromFile(filePath);
        int side = Math.Min(src.Width, src.Height);
        int sx = Math.Max(0, (src.Width - side) / 2);
        int sy = Math.Max(0, (src.Height - side) / 2);

        const int targetSize = 96;
        using var dst = new System.Drawing.Bitmap(targetSize, targetSize);
        using (var g = System.Drawing.Graphics.FromImage(dst))
        {
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.HighQuality;
            g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
            g.Clear(System.Drawing.Color.FromArgb(14, 16, 23));
            g.DrawImage(src, new System.Drawing.Rectangle(0, 0, targetSize, targetSize), new System.Drawing.Rectangle(sx, sy, side, side), System.Drawing.GraphicsUnit.Pixel);
        }

        var jpegCodec = System.Drawing.Imaging.ImageCodecInfo.GetImageEncoders().FirstOrDefault(c => c.FormatID == System.Drawing.Imaging.ImageFormat.Jpeg.Guid);
        if (jpegCodec == null)
        {
            using var fallbackMs = new MemoryStream();
            dst.Save(fallbackMs, System.Drawing.Imaging.ImageFormat.Png);
            return Convert.ToBase64String(fallbackMs.ToArray());
        }

        foreach (long q in new[] { 78L, 60L, 42L })
        {
            using var ms = new MemoryStream();
            using var ep = new System.Drawing.Imaging.EncoderParameters(1);
            ep.Param[0] = new System.Drawing.Imaging.EncoderParameter(System.Drawing.Imaging.Encoder.Quality, q);
            dst.Save(ms, jpegCodec, ep);
            var b64 = Convert.ToBase64String(ms.ToArray());
            if (b64.Length <= 28000 || q == 42L)
                return b64;
        }
        return "";
    }

    public static System.Windows.Media.ImageSource? DecodeAvatarBase64(string? b64)
    {
        if (string.IsNullOrWhiteSpace(b64)) return null;
        try
        {
            var bytes = Convert.FromBase64String(b64.Trim());
            using var ms = new MemoryStream(bytes);
            var bmp = new System.Windows.Media.Imaging.BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch { return null; }
    }

    public static string BuildEncryptedFriendsSnapshot(string password, IEnumerable<string>? backupCodes = null, string? normAnswerPair = null)
    {
        var cleanPw = (password ?? "").Trim();
        var backups = (backupCodes ?? Enumerable.Empty<string>()).Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).ToList();
        if (string.IsNullOrEmpty(cleanPw) && backups.Count == 0 && string.IsNullOrWhiteSpace(normAnswerPair))
            return "";
        try
        {
            var minimal = (AppConfig.Current.Friends ?? new List<FriendEntry>())
                .Select(f => new { f.FriendCode, f.Username, f.LastAddress, f.IsTrusted, f.AddedAt, f.ShowcaseSong })
                .ToList();
            var jsonBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(minimal));
            var dek = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            var dekBytes = Encoding.UTF8.GetBytes(dek);
            var blobB64 = Convert.ToBase64String(SecurityService.EncryptWithPassphrase(jsonBytes, dek));

            string dekByPw = !string.IsNullOrEmpty(cleanPw)
                ? Convert.ToBase64String(SecurityService.EncryptWithPassphrase(dekBytes, cleanPw))
                : "";
            var dekByBackups = backups
                .Take(5)
                .Select(code => Convert.ToBase64String(SecurityService.EncryptWithPassphrase(dekBytes, code)))
                .ToList();
            string dekBySq = !string.IsNullOrWhiteSpace(normAnswerPair)
                ? Convert.ToBase64String(SecurityService.EncryptWithPassphrase(dekBytes, normAnswerPair))
                : "";

            return JsonSerializer.Serialize(new
            {
                v = 2,
                blob = blobB64,
                dekByPw,
                dekByBackup = dekByBackups,
                dekBySq
            });
        }
        catch { return ""; }
    }

    private static string BuildConfiguredEncryptedFriendsSnapshot()
    {
        var pw = AppConfig.UnprotectSecret(AppConfig.Current.AccountSecretProtected);
        var backupRaw = AppConfig.UnprotectSecret(AppConfig.Current.BackupCodesProtected);
        var backups = backupRaw.Split(new[] { '\n', '\r', ',' }, StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).ToList();
        var a1 = NormalizeAnswer(AppConfig.UnprotectSecret(AppConfig.Current.SecurityAnswer1Protected));
        var a2 = NormalizeAnswer(AppConfig.UnprotectSecret(AppConfig.Current.SecurityAnswer2Protected));
        var sqPair = !string.IsNullOrWhiteSpace(a1) ? $"{a1}|{a2}" : null;
        return BuildEncryptedFriendsSnapshot(pw, backups, sqPair);
    }

    internal static byte[]? TryDecryptFriendsPayload(string rawStored, string unlockSecret)
    {
        if (string.IsNullOrWhiteSpace(rawStored) || string.IsNullOrWhiteSpace(unlockSecret)) return null;
        var trimmed = rawStored.Trim();
        if (trimmed.StartsWith("{"))
        {
            using var doc = JsonDocument.Parse(trimmed);
            var root = doc.RootElement;
            string blobB64 = root.TryGetProperty("blob", out var bp) ? bp.GetString() ?? "" : "";
            if (string.IsNullOrWhiteSpace(blobB64)) return null;

            var candidates = new List<string>();
            if (root.TryGetProperty("dekByPw", out var dp) && !string.IsNullOrWhiteSpace(dp.GetString()))
                candidates.Add(dp.GetString()!);
            if (root.TryGetProperty("dekBySq", out var dsq) && !string.IsNullOrWhiteSpace(dsq.GetString()))
                candidates.Add(dsq.GetString()!);
            if (root.TryGetProperty("dekByBackup", out var dbk) && dbk.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in dbk.EnumerateArray())
                    if (!string.IsNullOrWhiteSpace(item.GetString())) candidates.Add(item.GetString()!);
            }

            foreach (var wrapped in candidates)
            {
                try
                {
                    var dekBytes = SecurityService.DecryptWithPassphrase(Convert.FromBase64String(wrapped), unlockSecret.Trim());
                    var dek = Encoding.UTF8.GetString(dekBytes);
                    return SecurityService.DecryptWithPassphrase(Convert.FromBase64String(blobB64), dek);
                }
                catch { }
            }
            return null;
        }
        try
        {
            return SecurityService.DecryptWithPassphrase(Convert.FromBase64String(trimmed), unlockSecret.Trim());
        }
        catch { return null; }
    }

    public async Task<(bool Ok, bool Available, string OwnerCode)> CheckUsernameAvailabilityAsync(string username)
    {
        var clean = (username ?? "").Trim();
        if (!IsWorkerConfigured() || clean.Length < 2)
            return (false, clean.Length >= 2, "");
        try
        {
            var url = $"{GetWorkerBaseUrl()}/api/check-username?username={Uri.EscapeDataString(clean)}&friendCode={Uri.EscapeDataString(NormalizeCode(AppConfig.Current.FriendCode))}";
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var resp = await _http.GetAsync(url, cts.Token);
            if (!resp.IsSuccessStatusCode) return (false, false, "");
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(cts.Token));
            bool avail = doc.RootElement.TryGetProperty("available", out var ap) && ap.ValueKind == JsonValueKind.True;
            string owner = doc.RootElement.TryGetProperty("ownerCode", out var op) ? op.GetString() ?? "" : "";
            return (true, avail, owner);
        }
        catch { return (false, false, ""); }
    }

    public Task<(bool Ok, string Message)> ClaimStageNameAccountAsync(string stageName, string password)
    {
        var codes = GenerateBackupCodes(5);
        return SetupOrClaimAccountAsync(stageName, password, codes, "", "", "", "");
    }

    public async Task<(bool Ok, string Message)> SetupOrClaimAccountAsync(
        string stageName,
        string password,
        List<string> backupCodes,
        string secQ1,
        string secA1,
        string secQ2,
        string secA2,
        string? email = null)
    {
        var cleanName = (stageName ?? "").Trim();
        var cleanPw = (password ?? "").Trim();
        if (cleanName.Length < 2) return (false, "Stage Name must be at least 2 characters.");
        if (cleanPw.Length < 4) return (false, "Password must be at least 4 characters.");

        var normCode = NormalizeCode(AppConfig.Current.FriendCode);
        var cleanCodes = (backupCodes ?? new List<string>()).Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (cleanCodes.Count == 0) cleanCodes = GenerateBackupCodes(5);

        string nA1 = NormalizeAnswer(secA1);
        string nA2 = NormalizeAnswer(secA2);
        string sqPair = !string.IsNullOrWhiteSpace(secQ1) && !string.IsNullOrWhiteSpace(nA1) ? $"{nA1}|{nA2}" : "";
        string cleanEmail = (email ?? "").Trim().ToLowerInvariant();

        if (!IsWorkerConfigured())
        {
            AppConfig.Current.Username = cleanName;
            AppConfig.Current.HasClaimedStageName = true;
            AppConfig.Current.IsLegacyUnclaimedAccount = false;
            AppConfig.Current.Email = cleanEmail;
            AppConfig.Current.AccountSecretProtected = AppConfig.ProtectSecret(cleanPw);
            AppConfig.Current.BackupCodesProtected = AppConfig.ProtectSecret(string.Join("\n", cleanCodes));
            AppConfig.Current.SecurityQuestion1 = secQ1.Trim();
            AppConfig.Current.SecurityQuestion2 = secQ2.Trim();
            AppConfig.Current.SecurityAnswer1Protected = AppConfig.ProtectSecret(nA1);
            AppConfig.Current.SecurityAnswer2Protected = AppConfig.ProtectSecret(nA2);
            AppConfig.Save();
            return (true, $"Stage Name '{cleanName}' protected locally!");
        }

        try
        {
            var catalog = LocalCatalogProvider?.Invoke();
            var eps = BestEndpointsProvider?.Invoke() ?? new List<string>();
            var friendCodes = AppConfig.Current.Friends.Select(f => NormalizeCode(f.FriendCode)).Where(c => !string.IsNullOrWhiteSpace(c)).ToList();

            var payloadJson = JsonSerializer.Serialize(new
            {
                friendCode = normCode,
                username = cleanName,
                passwordVerifier = ComputeAccountVerifierHex(cleanPw),
                backupVerifiers = cleanCodes.Select(ComputeAccountVerifierHex).ToList(),
                secQ1 = secQ1.Trim(),
                secA1Verifier = !string.IsNullOrWhiteSpace(nA1) ? ComputeAccountVerifierHex(nA1) : "",
                secQ2 = secQ2.Trim(),
                secA2Verifier = !string.IsNullOrWhiteSpace(nA2) ? ComputeAccountVerifierHex(nA2) : "",
                pubkeySpki = SecurityServiceInstance?.HostPublicKeyBase64 ?? "",
                avatarB64 = AppConfig.Current.AvatarBase64 ?? "",
                showcaseSong = AppConfig.Current.ShowcaseSongTitle ?? "",
                email = cleanEmail,
                welcomePayload = (!string.IsNullOrWhiteSpace(cleanEmail) && cleanEmail.Contains('@'))
                    ? new { password = cleanPw, backupCodes = cleanCodes }
                    : null,
                usage = AppConfig.Current.Usage,
                songCount = catalog?.Count ?? 0,
                catalog,
                endpoints = CollectNormalizedEndpoints("", eps),
                encryptedFriendsB64 = BuildEncryptedFriendsSnapshot(cleanPw, cleanCodes, sqPair),
                notifyFriends = friendCodes,
                appVersion = UpdateService.CurrentAppVersion
            });

            using var req = BuildSignedWorkerPost("/api/account/setup", payloadJson, normCode);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var resp = await _http.SendAsync(req, cts.Token);
            var bodyTxt = await resp.Content.ReadAsStringAsync(cts.Token);

            if ((int)resp.StatusCode == 409)
                return (false, $"Stage Name '{cleanName}' is already claimed by another player. Choose another name or sign in on the Account tab.");
            if (!resp.IsSuccessStatusCode)
                return (false, $"Could not complete account setup (HTTP {(int)resp.StatusCode}): {bodyTxt}");

            AppConfig.Current.Username = cleanName;
            AppConfig.Current.HasClaimedStageName = true;
            AppConfig.Current.IsLegacyUnclaimedAccount = false;
            AppConfig.Current.AccountSecretProtected = AppConfig.ProtectSecret(cleanPw);
            AppConfig.Current.BackupCodesProtected = AppConfig.ProtectSecret(string.Join("\n", cleanCodes));
            AppConfig.Current.SecurityQuestion1 = secQ1.Trim();
            AppConfig.Current.SecurityQuestion2 = secQ2.Trim();
            AppConfig.Current.SecurityAnswer1Protected = AppConfig.ProtectSecret(nA1);
            AppConfig.Current.SecurityAnswer2Protected = AppConfig.ProtectSecret(nA2);
            AppConfig.Current.Email = cleanEmail;
            AppConfig.Save();
            _ = PublishHeartbeatAsync(normCode, cleanName, "", eps, forceWrite: true);
            return (true, $"Account '{cleanName}' ({normCode}) is ready!");
        }
        catch (Exception ex)
        {
            return (false, $"Account setup error: {ex.Message}");
        }
    }

    public async Task<(bool Ok, string Message)> UpdateAccountProfileAsync(
        string? newUsername = null,
        string? showcaseSong = null,
        string? avatarB64 = null,
        string? newPassword = null,
        string? currentPassword = null,
        List<string>? newBackupCodes = null,
        string? secQ1 = null,
        string? secA1 = null,
        string? secQ2 = null,
        string? secA2 = null,
        bool includeCatalog = false,
        string? email = null)
    {
        var normCode = NormalizeCode(AppConfig.Current.FriendCode);
        if (!IsWorkerConfigured()) return (false, "Relay service is not configured.");

        try
        {
            var payload = new Dictionary<string, object?> { ["friendCode"] = normCode };
            if (newUsername != null) payload["username"] = newUsername.Trim();
            if (showcaseSong != null) payload["showcaseSong"] = showcaseSong;
            if (avatarB64 != null) payload["avatarB64"] = avatarB64;
            if (email != null) payload["email"] = email.Trim().ToLowerInvariant();
            payload["usage"] = AppConfig.Current.Usage;

            string activePw = newPassword != null ? newPassword.Trim() : AppConfig.UnprotectSecret(AppConfig.Current.AccountSecretProtected);
            if (!string.IsNullOrWhiteSpace(newPassword))
            {
                if (!string.IsNullOrWhiteSpace(currentPassword))
                    payload["currentPasswordVerifier"] = ComputeAccountVerifierHex(currentPassword.Trim());
                payload["newPasswordVerifier"] = ComputeAccountVerifierHex(newPassword.Trim());
            }

            if (newBackupCodes != null)
            {
                payload["newBackupVerifiers"] = newBackupCodes.Select(ComputeAccountVerifierHex).ToList();
            }

            if (secQ1 != null)
            {
                payload["secQ1"] = secQ1.Trim();
                var n1 = NormalizeAnswer(secA1);
                if (!string.IsNullOrWhiteSpace(n1)) payload["secA1Verifier"] = ComputeAccountVerifierHex(n1);
            }
            if (secQ2 != null)
            {
                payload["secQ2"] = secQ2.Trim();
                var n2 = NormalizeAnswer(secA2);
                if (!string.IsNullOrWhiteSpace(n2)) payload["secA2Verifier"] = ComputeAccountVerifierHex(n2);
            }

            if (includeCatalog)
            {
                var catalog = LocalCatalogProvider?.Invoke();
                if (catalog != null)
                {
                    payload["catalog"] = catalog;
                    payload["songCount"] = catalog.Count;
                }
            }

            var backups = newBackupCodes ?? AppConfig.UnprotectSecret(AppConfig.Current.BackupCodesProtected).Split(new[] { '\n', '\r', ',' }, StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).ToList();
            var effA1 = secA1 != null ? NormalizeAnswer(secA1) : NormalizeAnswer(AppConfig.UnprotectSecret(AppConfig.Current.SecurityAnswer1Protected));
            var effA2 = secA2 != null ? NormalizeAnswer(secA2) : NormalizeAnswer(AppConfig.UnprotectSecret(AppConfig.Current.SecurityAnswer2Protected));
            payload["encryptedFriendsB64"] = BuildEncryptedFriendsSnapshot(activePw, backups, !string.IsNullOrWhiteSpace(effA1) ? $"{effA1}|{effA2}" : null);
            payload["notifyFriends"] = AppConfig.Current.Friends.Select(f => NormalizeCode(f.FriendCode)).Where(c => !string.IsNullOrWhiteSpace(c)).ToList();

            var bodyJson = JsonSerializer.Serialize(payload);
            using var req = BuildSignedWorkerPost("/api/account/update", bodyJson, normCode);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var resp = await _http.SendAsync(req, cts.Token);
            var bodyTxt = await resp.Content.ReadAsStringAsync(cts.Token);

            if ((int)resp.StatusCode == 409)
                return (false, "That Stage Name is already taken by another player.");
            if ((int)resp.StatusCode == 403)
                return (false, "Current password is incorrect.");
            if (!resp.IsSuccessStatusCode)
                return (false, $"Account update failed (HTTP {(int)resp.StatusCode}): {bodyTxt}");

            if (newUsername != null) AppConfig.Current.Username = newUsername.Trim();
            if (showcaseSong != null) AppConfig.Current.ShowcaseSongTitle = showcaseSong;
            if (avatarB64 != null) AppConfig.Current.AvatarBase64 = avatarB64;
            if (!string.IsNullOrWhiteSpace(newPassword))
                AppConfig.Current.AccountSecretProtected = AppConfig.ProtectSecret(newPassword.Trim());
            if (newBackupCodes != null)
                AppConfig.Current.BackupCodesProtected = AppConfig.ProtectSecret(string.Join("\n", newBackupCodes));
            if (secQ1 != null)
            {
                AppConfig.Current.SecurityQuestion1 = secQ1.Trim();
                AppConfig.Current.SecurityAnswer1Protected = AppConfig.ProtectSecret(NormalizeAnswer(secA1));
            }
            if (secQ2 != null)
            {
                AppConfig.Current.SecurityQuestion2 = secQ2.Trim();
                AppConfig.Current.SecurityAnswer2Protected = AppConfig.ProtectSecret(NormalizeAnswer(secA2));
            }
            AppConfig.Current.HasClaimedStageName = !string.IsNullOrWhiteSpace(AppConfig.Current.AccountSecretProtected);
            AppConfig.Save();
            _lastD1SnapshotKey = "";
            return (true, "Account updated and synced to friends!");
        }
        catch (Exception ex)
        {
            return (false, $"Update error: {ex.Message}");
        }
    }

    public async Task<AccountSecurityQuestionsInfo> FetchAccountSecurityQuestionsAsync(string stageNameOrCode)
    {
        var ident = (stageNameOrCode ?? "").Trim();
        if (!IsWorkerConfigured() || string.IsNullOrWhiteSpace(ident))
            return new AccountSecurityQuestionsInfo(false, "", "", false, false, false, "", "");
        try
        {
            var url = $"{GetWorkerBaseUrl()}/api/account/security-questions?identifier={Uri.EscapeDataString(ident)}";
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            using var resp = await _http.GetAsync(url, cts.Token);
            if (!resp.IsSuccessStatusCode)
                return new AccountSecurityQuestionsInfo(false, "", "", false, false, false, "", "");
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(cts.Token));
            var r = doc.RootElement;
            return new AccountSecurityQuestionsInfo(
                r.TryGetProperty("found", out var fp) && fp.GetBoolean(),
                r.TryGetProperty("friendCode", out var fcp) ? fcp.GetString() ?? "" : "",
                r.TryGetProperty("username", out var unp) ? unp.GetString() ?? "" : "",
                r.TryGetProperty("hasPassword", out var hp) && hp.GetBoolean(),
                r.TryGetProperty("hasBackupCodes", out var hb) && hb.GetBoolean(),
                r.TryGetProperty("hasSecurityQuestions", out var hsq) && hsq.GetBoolean(),
                r.TryGetProperty("secQ1", out var q1) ? q1.GetString() ?? "" : "",
                r.TryGetProperty("secQ2", out var q2) ? q2.GetString() ?? "" : ""
            );
        }
        catch { return new AccountSecurityQuestionsInfo(false, "", "", false, false, false, "", ""); }
    }

    public Task<(bool Ok, string Message, string RestoredUsername, string RestoredCode, int RestoredFriendsCount)> RecoverAccountAsync(
        string stageNameOrCode, string password)
        => RecoverAccountWithMethodAsync(stageNameOrCode, "password", password);

    public async Task<(bool Ok, string Message, string RestoredUsername, string RestoredCode, int RestoredFriendsCount)> RecoverAccountWithMethodAsync(
        string stageNameOrCode,
        string method,
        string secretOrAnswer1,
        string? answer2 = null,
        string? newPasswordAfterRecover = null)
    {
        var ident = (stageNameOrCode ?? "").Trim();
        var cleanSecret = (secretOrAnswer1 ?? "").Trim();
        if (string.IsNullOrWhiteSpace(ident) || string.IsNullOrWhiteSpace(cleanSecret))
            return (false, "Enter both your Stage Name (or Friend Code) and credentials.", "", "", 0);

        if (!IsWorkerConfigured())
            return (false, "Relay service is not configured.", "", "", 0);

        try
        {
            var eps = BestEndpointsProvider?.Invoke() ?? new List<string>();
            var normMethod = (method ?? "password").Trim().ToLowerInvariant();
            var reqDict = new Dictionary<string, object?>
            {
                ["identifier"] = ident,
                ["method"] = normMethod,
                ["newPubkeySpki"] = SecurityServiceInstance?.HostPublicKeyBase64 ?? "",
                ["endpoints"] = CollectNormalizedEndpoints("", eps)
            };

            string unlockKey = cleanSecret;
            if (normMethod == "password")
            {
                reqDict["authVerifier"] = ComputeAccountVerifierHex(cleanSecret);
            }
            else if (normMethod == "backup")
            {
                reqDict["backupVerifier"] = ComputeAccountVerifierHex(cleanSecret.ToUpperInvariant());
                unlockKey = cleanSecret.ToUpperInvariant();
            }
            else if (normMethod == "questions")
            {
                var na1 = NormalizeAnswer(cleanSecret);
                var na2 = NormalizeAnswer(answer2);
                reqDict["a1Verifier"] = ComputeAccountVerifierHex(na1);
                if (!string.IsNullOrWhiteSpace(na2)) reqDict["a2Verifier"] = ComputeAccountVerifierHex(na2);
                unlockKey = $"{na1}|{na2}";
            }
            else if (normMethod == "reset")
            {
                reqDict["resetVerifier"] = ComputeAccountVerifierHex(cleanSecret.ToUpperInvariant());
            }

            if (!string.IsNullOrWhiteSpace(newPasswordAfterRecover) && newPasswordAfterRecover.Trim().Length >= 4)
                reqDict["newPasswordVerifier"] = ComputeAccountVerifierHex(newPasswordAfterRecover.Trim());

            using var req = new HttpRequestMessage(HttpMethod.Post, $"{GetWorkerBaseUrl()}/api/account/recover")
            {
                Content = new StringContent(JsonSerializer.Serialize(reqDict), Encoding.UTF8, "application/json")
            };
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var resp = await _http.SendAsync(req, cts.Token);
            var bodyTxt = await resp.Content.ReadAsStringAsync(cts.Token);

            if ((int)resp.StatusCode == 404)
                return (false, $"No account found for '{ident}'.", "", "", 0);
            if ((int)resp.StatusCode == 403)
                return (false, "Incorrect Password / Backup Code / Security Answers (or expired reset code).", "", "", 0);
            if (!resp.IsSuccessStatusCode)
                return (false, $"Sign-in / Recovery failed (HTTP {(int)resp.StatusCode}).", "", "", 0);

            using var doc = JsonDocument.Parse(bodyTxt);
            var root = doc.RootElement;
            string restoredCode = NormalizeCode(root.TryGetProperty("friendCode", out var fcP) ? fcP.GetString() ?? "" : "");
            string restoredName = root.TryGetProperty("username", out var unP) ? unP.GetString() ?? ident : ident;
            string encFriendsB64 = root.TryGetProperty("encryptedFriendsB64", out var efP) ? efP.GetString() ?? "" : "";
            string avB64 = root.TryGetProperty("avatarB64", out var avP) ? avP.GetString() ?? "" : "";
            string showcase = root.TryGetProperty("showcaseSong", out var scP) ? scP.GetString() ?? "" : "";
            string sq1 = root.TryGetProperty("secQ1", out var q1P) ? q1P.GetString() ?? "" : "";
            string sq2 = root.TryGetProperty("secQ2", out var q2P) ? q2P.GetString() ?? "" : "";

            if (string.IsNullOrWhiteSpace(restoredCode))
                return (false, "Server returned invalid account record.", "", "", 0);

            AppConfig.Current.FriendCode = restoredCode;
            AppConfig.Current.Username = restoredName;
            AppConfig.Current.HasClaimedStageName = true;
            AppConfig.Current.IsLegacyUnclaimedAccount = false;
            if (!string.IsNullOrWhiteSpace(newPasswordAfterRecover))
                AppConfig.Current.AccountSecretProtected = AppConfig.ProtectSecret(newPasswordAfterRecover.Trim());
            else if (normMethod == "password")
                AppConfig.Current.AccountSecretProtected = AppConfig.ProtectSecret(cleanSecret);
            else if (string.IsNullOrWhiteSpace(AppConfig.Current.AccountSecretProtected))
                AppConfig.Current.AccountSecretProtected = AppConfig.ProtectSecret(unlockKey);

            int? remainingBackup = root.TryGetProperty("remainingBackupCodes", out var rbP) && rbP.TryGetInt32(out var rbVal) ? rbVal : null;
            if (normMethod == "backup")
            {
                var curCodesRaw = AppConfig.UnprotectSecret(AppConfig.Current.BackupCodesProtected);
                if (!string.IsNullOrWhiteSpace(curCodesRaw))
                {
                    var usedUpper = cleanSecret.ToUpperInvariant();
                    var remainingLocal = curCodesRaw
                        .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                        .Select(c => c.Trim())
                        .Where(c => !string.IsNullOrWhiteSpace(c) && !c.Equals(usedUpper, StringComparison.OrdinalIgnoreCase))
                        .ToList();
                    AppConfig.Current.BackupCodesProtected = AppConfig.ProtectSecret(string.Join("\n", remainingLocal));
                }
            }

            AppConfig.Current.AvatarBase64 = avB64;
            AppConfig.Current.Email = root.TryGetProperty("email", out var emP) ? emP.GetString() ?? "" : "";
            AppConfig.Current.ShowcaseSongTitle = showcase;
            AppConfig.Current.SecurityQuestion1 = sq1;
            AppConfig.Current.SecurityQuestion2 = sq2;
            AppConfig.Current.Friends ??= new List<FriendEntry>();

            int restoredFriends = 0;
            var plain = TryDecryptFriendsPayload(encFriendsB64, unlockKey);
            if (plain != null)
            {
                try
                {
                    using var fDoc = JsonDocument.Parse(plain);
                    if (fDoc.RootElement.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var el in fDoc.RootElement.EnumerateArray())
                        {
                            var fCode = NormalizeCode(el.TryGetProperty("FriendCode", out var c) ? c.GetString() ?? "" : "");
                            if (string.IsNullOrWhiteSpace(fCode) || fCode.Equals(restoredCode, StringComparison.OrdinalIgnoreCase)) continue;
                            var fName = el.TryGetProperty("Username", out var u) ? u.GetString() ?? "Player" : "Player";
                            var fAddr = el.TryGetProperty("LastAddress", out var a) ? a.GetString() ?? "" : "";
                            var fShow = el.TryGetProperty("ShowcaseSong", out var ss) ? ss.GetString() ?? "" : "";
                            bool fTrusted = el.TryGetProperty("IsTrusted", out var t) && t.GetBoolean();
                            if (!AppConfig.Current.Friends.Any(x => x.FriendCode.Equals(fCode, StringComparison.OrdinalIgnoreCase)))
                            {
                                AppConfig.Current.Friends.Add(new FriendEntry
                                {
                                    FriendCode = fCode,
                                    Username = fName,
                                    LastAddress = fAddr,
                                    ShowcaseSong = fShow,
                                    IsTrusted = fTrusted,
                                    TrustToken = FriendService.DeriveSharedSecret(restoredCode, fCode)
                                });
                                restoredFriends++;
                            }
                        }
                    }
                }
                catch { }
            }

            if (root.TryGetProperty("graphFriends", out var gfArr) && gfArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var gf in gfArr.EnumerateArray())
                {
                    var fCode = NormalizeCode(gf.TryGetProperty("friendCode", out var gfc) ? gfc.GetString() ?? "" : "");
                    if (string.IsNullOrWhiteSpace(fCode) || fCode.Equals(restoredCode, StringComparison.OrdinalIgnoreCase)) continue;
                    var fName = gf.TryGetProperty("username", out var gfn) ? gfn.GetString() ?? fCode : fCode;
                    var fAv = gf.TryGetProperty("avatarB64", out var gfa) ? gfa.GetString() ?? "" : "";
                    var fShow = gf.TryGetProperty("showcaseSong", out var gfs) ? gfs.GetString() ?? "" : "";

                    var existingFr = AppConfig.Current.Friends.FirstOrDefault(x => x.FriendCode.Equals(fCode, StringComparison.OrdinalIgnoreCase));
                    if (existingFr == null)
                    {
                        AppConfig.Current.Friends.Add(new FriendEntry
                        {
                            FriendCode = fCode,
                            Username = fName,
                            AvatarBase64 = fAv,
                            ShowcaseSong = fShow,
                            IsTrusted = gf.TryGetProperty("isTrusted", out var level) && level.ValueKind == JsonValueKind.True,
                            TrustToken = FriendService.DeriveSharedSecret(restoredCode, fCode)
                        });
                        restoredFriends++;
                    }
                    else
                    {
                        if (!string.IsNullOrEmpty(fAv)) existingFr.AvatarBase64 = fAv;
                        if (!string.IsNullOrEmpty(fShow)) existingFr.ShowcaseSong = fShow;
                    }
                }
            }

            AppConfig.Save();
            _lastD1SnapshotKey = "";
            Stop();
            Start();
            _ = PublishHeartbeatAsync(restoredCode, restoredName, "", eps, forceWrite: true);
            string backupNote = (normMethod == "backup" && remainingBackup.HasValue)
                ? $" Backup code consumed ({remainingBackup.Value} remaining)."
                : "";
            return (true, $"Signed in as '{restoredName}' ({restoredCode}) with {restoredFriends} friend(s).{backupNote}", restoredName, restoredCode, restoredFriends);
        }
        catch (Exception ex)
        {
            return (false, $"Sign-in error: {ex.Message}", "", "", 0);
        }
    }

    public async Task<(bool Ok, string Message, string RecoveredUsername, int RemainingBackupCodes)> RecoverUsernameByBackupCodeAsync(string backupCode)
    {
        var clean = (backupCode ?? "").Trim().ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(clean))
            return (false, "Enter one of your single-use Backup Codes (ROCK-XXXX-XXXX-XXXX).", "", 0);
        if (!IsWorkerConfigured())
            return (false, "Relay service is not configured.", "", 0);

        try
        {
            var bodyJson = JsonSerializer.Serialize(new { backupVerifier = ComputeAccountVerifierHex(clean) });
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{GetWorkerBaseUrl()}/api/account/recover-username")
            {
                Content = new StringContent(bodyJson, Encoding.UTF8, "application/json")
            };
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var resp = await _http.SendAsync(req, cts.Token);
            var bodyTxt = await resp.Content.ReadAsStringAsync(cts.Token);
            if (!resp.IsSuccessStatusCode)
                return (false, "Backup Code not recognized or already used.", "", 0);

            using var doc = JsonDocument.Parse(bodyTxt);
            var root = doc.RootElement;
            string uname = root.TryGetProperty("username", out var up) ? up.GetString() ?? "" : "";
            int rem = root.TryGetProperty("remainingBackupCodes", out var rp) && rp.TryGetInt32(out var rv) ? rv : 0;
            if (string.IsNullOrWhiteSpace(uname))
                return (false, "Backup Code not recognized.", "", 0);

            return (true, $"Stage Name found: {uname} (Backup code consumed — {rem} remaining).", uname, rem);
        }
        catch (Exception ex)
        {
            return (false, $"Recovery error: {ex.Message}", "", 0);
        }
    }

    public async Task<string> FetchGlobalAnnouncementAsync()
    {
        if (!IsWorkerConfigured()) return "";
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var resp = await _http.GetAsync($"{GetWorkerBaseUrl()}/api/announcement", cts.Token);
            if (!resp.IsSuccessStatusCode) return "";
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(cts.Token));
            return doc.RootElement.TryGetProperty("announcement", out var ap) ? ap.GetString() ?? "" : "";
        }
        catch { return ""; }
    }

    public async Task<(bool Ok, string Message)> RequestResetEmailAsync(string identifier, string email)
    {
        var ident = (identifier ?? "").Trim();
        var cleanEmail = (email ?? "").Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(ident) || string.IsNullOrWhiteSpace(cleanEmail))
            return (false, "Enter both your Stage Name and Email on file.");
        if (!IsWorkerConfigured()) return (false, "Relay service is not configured.");
        try
        {
            var body = JsonSerializer.Serialize(new { identifier = ident, email = cleanEmail });
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{GetWorkerBaseUrl()}/api/account/request-reset-email")
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            using var resp = await _http.SendAsync(req, cts.Token);
            var txt = await resp.Content.ReadAsStringAsync(cts.Token);
            if ((int)resp.StatusCode == 404) return (false, "Account not found.");
            if ((int)resp.StatusCode == 403) return (false, "That email does not match the email on file for this account.");
            if (!resp.IsSuccessStatusCode) return (false, $"Request failed (HTTP {(int)resp.StatusCode}).");
            using var doc = JsonDocument.Parse(txt);
            string msg = doc.RootElement.TryGetProperty("message", out var mp) ? mp.GetString() ?? "Reset request submitted." : "Reset request submitted.";
            return (true, msg);
        }
        catch (Exception ex) { return (false, $"Email reset error: {ex.Message}"); }
    }

    private static (string TicketId, string TicketToken) EnsureSupportTicketCredentials()
    {
        var id = AppConfig.Current.SupportTicketId;
        var tok = AppConfig.UnprotectSecret(AppConfig.Current.SupportTicketTokenProtected);
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(tok))
        {
            id = Guid.NewGuid().ToString("N")[..12];
            tok = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
            AppConfig.Current.SupportTicketId = id;
            AppConfig.Current.SupportTicketTokenProtected = AppConfig.ProtectSecret(tok);
            AppConfig.Save();
        }
        return (id, tok);
    }

    public async Task<(bool Ok, string Message)> SendSupportMessageAsync(
        string category, string page, string message, string? claimedUsername = null, string? email = null, bool isBetterGh3 = true)
    {
        var cleanMsg = (message ?? "").Trim();
        if (string.IsNullOrWhiteSpace(cleanMsg)) return (false, "Message cannot be empty.");
        if (!IsWorkerConfigured()) return (false, "Relay service is not configured.");
        try
        {
            var (tId, tTok) = EnsureSupportTicketCredentials();
            var body = JsonSerializer.Serialize(new
            {
                ticketId = tId,
                ticketToken = tTok,
                friendCode = AppConfig.Current.HasClaimedStageName ? NormalizeCode(AppConfig.Current.FriendCode) : "",
                username = !string.IsNullOrWhiteSpace(claimedUsername) ? claimedUsername.Trim() : AppConfig.Current.Username,
                email = !string.IsNullOrWhiteSpace(email) ? email.Trim().ToLowerInvariant() : (AppConfig.Current.Email ?? ""),
                category,
                page,
                subject = $"{category} ({page})",
                message = cleanMsg,
                appVersion = UpdateService.CurrentAppVersion,
                isBetterGh3
            });
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{GetWorkerBaseUrl()}/api/support/send")
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var resp = await _http.SendAsync(req, cts.Token);
            return resp.IsSuccessStatusCode
                ? (true, "Sent to GH3-Sync Admin!")
                : (false, $"Failed to send (HTTP {(int)resp.StatusCode}).");
        }
        catch (Exception ex) { return (false, $"Support error: {ex.Message}"); }
    }

    public async Task<(bool Ok, string Status, List<SupportChatMessage> Messages)> FetchSupportThreadAsync()
    {
        if (!IsWorkerConfigured()) return (false, "", new List<SupportChatMessage>());
        var id = AppConfig.Current.SupportTicketId;
        var tok = AppConfig.UnprotectSecret(AppConfig.Current.SupportTicketTokenProtected);
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(tok))
            return (true, "Open", new List<SupportChatMessage>());
        try
        {
            var url = $"{GetWorkerBaseUrl()}/api/support/thread?ticketId={Uri.EscapeDataString(id)}&token={Uri.EscapeDataString(tok)}";
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            using var resp = await _http.GetAsync(url, cts.Token);
            if (!resp.IsSuccessStatusCode) return (false, "", new List<SupportChatMessage>());
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(cts.Token));
            var r = doc.RootElement;
            string status = r.TryGetProperty("status", out var sp) ? sp.GetString() ?? "Open" : "Open";
            var list = new List<SupportChatMessage>();
            if (r.TryGetProperty("messages", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var m in arr.EnumerateArray())
                {
                    list.Add(new SupportChatMessage(
                        m.TryGetProperty("id", out var ip) ? ip.GetString() ?? "" : "",
                        m.TryGetProperty("senderRole", out var rp) ? rp.GetString() ?? "user" : "user",
                        m.TryGetProperty("senderName", out var np) ? np.GetString() ?? "" : "",
                        m.TryGetProperty("message", out var mp) ? mp.GetString() ?? "" : "",
                        m.TryGetProperty("rstCode", out var rcp) ? rcp.GetString() ?? "" : "",
                        m.TryGetProperty("createdAt", out var cp) && cp.TryGetInt64(out var cv) ? cv : 0
                    ));
                }
            }
            return (true, status, list);
        }
        catch { return (false, "", new List<SupportChatMessage>()); }
    }

    public async Task<(bool Ok, string Username, string AvatarB64, string ShowcaseSong, List<OfflineCatalogSong> Songs)> FetchFriendCatalogAsync(string friendCode)
    {
        var norm = NormalizeCode(friendCode);
        if (!IsWorkerConfigured() || string.IsNullOrWhiteSpace(norm))
            return (false, "", "", "", new List<OfflineCatalogSong>());
        try
        {
            var url = $"{GetWorkerBaseUrl()}/api/catalog?code={Uri.EscapeDataString(norm)}";
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            using var resp = await _http.GetAsync(url, cts.Token);
            if (!resp.IsSuccessStatusCode) return (false, "", "", "", new List<OfflineCatalogSong>());

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(cts.Token));
            var root = doc.RootElement;
            string uname = root.TryGetProperty("username", out var up) ? up.GetString() ?? norm : norm;
            string av = root.TryGetProperty("avatarB64", out var avp) ? avp.GetString() ?? "" : "";
            string show = root.TryGetProperty("showcaseSong", out var sp) ? sp.GetString() ?? "" : "";
            var list = new List<OfflineCatalogSong>();
            if (root.TryGetProperty("songs", out var sArr) && sArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var s in sArr.EnumerateArray())
                {
                    var id = s.TryGetProperty("id", out var idp) ? idp.GetString() ?? "" : "";
                    var t = s.TryGetProperty("t", out var tp) ? tp.GetString() ?? "" : "";
                    var a = s.TryGetProperty("a", out var ap) ? ap.GetString() ?? "" : "";
                    double b = s.TryGetProperty("b", out var bp) && bp.TryGetDouble(out var bv) ? bv : 0;
                    if (!string.IsNullOrWhiteSpace(id) || !string.IsNullOrWhiteSpace(t))
                        list.Add(new OfflineCatalogSong(id, string.IsNullOrWhiteSpace(t) ? id : t, a, b));
                }
            }
            return (true, uname, av, show, list);
        }
        catch { return (false, "", "", "", new List<OfflineCatalogSong>()); }
    }

    public Task<bool> RequestOfflineSongSyncAsync(string friendCode, string songId, string songTitle, string myName)
    {
        var normTarget = NormalizeCode(friendCode);
        var myCode = NormalizeCode(AppConfig.Current.FriendCode);
        return DispatchSignalAsync(normTarget, myCode, "gh3sync-req", new
        {
            type = "SONG_QUEUE_REQUEST",
            senderCode = myCode,
            senderUsername = myName,
            songId,
            songTitle,
            timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
        });
    }

    public async Task BackupEncryptedFriendsToWorkerAsync()
    {
        if (!IsWorkerConfigured() || string.IsNullOrWhiteSpace(AppConfig.Current.AccountSecretProtected)) return;
        var encPayload = BuildConfiguredEncryptedFriendsSnapshot();
        if (string.IsNullOrWhiteSpace(encPayload)) return;
        try
        {
            var normCode = NormalizeCode(AppConfig.Current.FriendCode);
            var payload = JsonSerializer.Serialize(new
            {
                friendCode = normCode,
                encryptedFriendsB64 = encPayload
            });
            using var req = BuildSignedWorkerPost("/api/account/backup-friends", payload, normCode);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var _ = await _http.SendAsync(req, cts.Token);
        }
        catch { }
    }
}
