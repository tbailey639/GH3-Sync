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
    public static SecurityService? SecurityServiceInstance { get; set; }
    public static int LocalServerPort { get; set; } = 7373;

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

    public event Action<string, bool>? OnPeerReadyChanged;
    public event Action<string, int, List<string>>? OnPeerRouletteRoll;
    public event Action<string, string, string>? OnPeerActivityUpdated;
    public event Action<string, string>? OnPeerHypeSfx;
    public event Action<string, string, string>? OnPeerPlayInvite; // (senderCode, senderUsername, senderAddress)
    public event Action<string, string, string>? OnPeerLobbyJoin;  // (senderCode, senderUsername, senderAddress)
    public event Action<string>? OnPeerUnfriended;               // (senderCode)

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

    public async Task<bool> PublishHeartbeatAsync(string friendCode, string username, string address, IEnumerable<string>? endpointsOverride = null)
    {
        var topicKey = CleanTopicCode(friendCode);
        if (string.IsNullOrWhiteSpace(topicKey)) return false;

        var normCode = NormalizeCode(friendCode);
        var cleanEndpoints = CollectNormalizedEndpoints(address, endpointsOverride);
        var primaryAddr = cleanEndpoints.FirstOrDefault() ?? "";
        var activity = ActivityStatusProvider?.Invoke() ?? "Online";
        var showcase = AppConfig.Current.ShowcaseSongTitle ?? "";
        var songCount = AppConfig.Current.CreatedSongDirectories?.Count ?? 0;

        bool workerOk = false;
        if (IsWorkerConfigured())
        {
            try
            {
                var bodyJson = JsonSerializer.Serialize(new
                {
                    friendCode = normCode,
                    username = username ?? "Player",
                    pubkeySpki = SecurityServiceInstance?.HostPublicKeyBase64 ?? "",
                    endpoints = cleanEndpoints,
                    activityStatus = activity,
                    songCount,
                    showcaseSong = showcase,
                    appVersion = UpdateService.CurrentAppVersion
                });
                using var req = BuildSignedWorkerPost("/api/register", bodyJson, normCode);
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5.0));
                using var resp = await _http.SendAsync(req, cts.Token);
                workerOk = resp.IsSuccessStatusCode;
                if (!workerOk && (int)resp.StatusCode == 409)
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
                        var un = root.TryGetProperty("username", out var up) ? up.GetString() ?? "Player" : "Player";
                        var addr = root.TryGetProperty("address", out var ap) ? ap.GetString() ?? "" : "";
                        var act = root.TryGetProperty("activityStatus", out var acp) ? acp.GetString() ?? "Online" : "Online";
                        var sc = root.TryGetProperty("showcaseSong", out var shp) ? shp.GetString() ?? "" : "";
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

                        UpdateFriendFromResolvedTelemetry(normCode, addr, eps, act, sc, ts, isOn);
                        return (true, un, addr, normCode, eps, isOn);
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

    private void UpdateFriendFromResolvedTelemetry(
        string peerCode, string peerAddr, List<string> endpoints, string peerActivity, string peerShowcase, long lastSeenUnix, bool isOnline)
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
            if (!string.IsNullOrWhiteSpace(peerShowcase))
                existingFriend.ShowcaseSong = peerShowcase;
        }
        OnPeerActivityUpdated?.Invoke(peerCode, isOnline ? peerActivity : "Offline", peerShowcase);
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

    public Task<bool> SendFriendRequestPacketAsync(string targetCode, string senderCode, string senderUsername, string senderAddress, string senderToken, bool isTrusted = true)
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
            type = "TRUST_UPGRADE_REQUEST",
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
            type = "TRUST_UPGRADE_ACCEPT",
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

    public Task<bool> SendFriendAcceptPacketAsync(string senderCode, string myCode, string myUsername, string myAddress, string myToken)
    {
        var normMe = NormalizeCode(myCode);
        var normTarget = NormalizeCode(senderCode);
        return DispatchSignalAsync(normTarget, normMe, "gh3sync-ack", new
        {
            type = "FRIEND_ACCEPT",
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

    public Task<bool> SendLobbyReadyPacketAsync(string targetCode, string myCode, bool isReady)
    {
        var normMe = NormalizeCode(myCode);
        var normTarget = NormalizeCode(targetCode);
        return DispatchSignalAsync(normTarget, normMe, "gh3sync-req", new
        {
            type = "LOBBY_READY_STATE",
            senderCode = normMe,
            toCode = normTarget,
            isReady,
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

    public void TriggerPeerReadyChanged(string code, bool isReady) => OnPeerReadyChanged?.Invoke(code, isReady);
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
                    await Task.Delay(150, ct);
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

    private async Task<(RelayHttpResponse Response, RelayChunkMetadata? ChunkedInfo)> SendSingleRelayRequestAsync(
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
            if (!IsWorkerConfigured() || string.IsNullOrWhiteSpace(AppConfig.Current.FriendCode))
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
            bool isTrusted = !mr.TryGetProperty("isTrusted", out var it) || it.GetBoolean();
            long msgTs = mr.TryGetProperty("timestamp", out var tsP) && tsP.TryGetInt64(out var pTs) ? pTs : 0;

            string tCode = mr.TryGetProperty("targetCode", out var tc) ? tc.GetString() ?? "" : sCode;
            string tName = mr.TryGetProperty("targetUsername", out var tn) ? tn.GetString() ?? "Friend" : sName;
            string tAddr = mr.TryGetProperty("targetAddress", out var ta) ? ta.GetString() ?? "" : sAddr;
            string tTok = mr.TryGetProperty("targetToken", out var tt) ? tt.GetString() ?? "" : sTok;

            var myNorm = NormalizeCode(AppConfig.Current.FriendCode);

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
                _friends.HandleRemoteAcceptance(tCode, tName, tAddr, tTok);
                _logger?.LogInfo($"[SIGNALING] Remote friend {tName} ({tCode}) accepted friend request!");
            }
            else if (type == "TRUST_UPGRADE_ACCEPT" && !string.IsNullOrWhiteSpace(tCode) && !NormalizeCode(tCode).Equals(myNorm, StringComparison.OrdinalIgnoreCase))
            {
                if (WasUnfriendedSince(tCode, msgTs)) return;
                _friends.ProcessTrustUpgradeAccepted(tCode, tName, tAddr, tTok);
                _logger?.LogInfo($"[SIGNALING] Remote friend {tName} ({tCode}) accepted trust upgrade!");
            }
            else if (type == "LOBBY_READY_STATE" && !string.IsNullOrWhiteSpace(sCode) && !NormalizeCode(sCode).Equals(myNorm, StringComparison.OrdinalIgnoreCase))
            {
                bool isReady = mr.TryGetProperty("isReady", out var rp) && rp.GetBoolean();
                var existingFriend = AppConfig.Current.Friends.FirstOrDefault(f => f.FriendCode.Equals(NormalizeCode(sCode), StringComparison.OrdinalIgnoreCase));
                if (existingFriend != null) existingFriend.IsLobbyReady = isReady;
                OnPeerReadyChanged?.Invoke(sCode, isReady);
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
        }
        catch { }
    }

    private async Task RunSignalingLoopAsync(CancellationToken ct)
    {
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

                // 1. Publish our live heartbeat + multi-path endpoints
                if (!string.IsNullOrWhiteSpace(myCleanTopic))
                {
                    await PublishHeartbeatAsync(myCode, AppConfig.Current.Username, myBestAddress, myEndpoints);
                }

                // 2. Poll Worker inbox OR legacy ntfy signaling channels
                if (!string.IsNullOrWhiteSpace(myCleanTopic))
                {
                    if (IsWorkerConfigured())
                    {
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
                            await SendFriendRequestPacketAsync(pending.FriendCode, myCode, AppConfig.Current.Username, myBestAddress, pending.ProposedTrustToken, pending.IsTrustedRequest);
                        }
                    }
                }

                // 4. Staggered address & multi-endpoint refresh for existing friends
                if (cycleIndex % 2 == 0)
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
                await Task.Delay(TimeSpan.FromSeconds(16.0), ct);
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

    // ==================== LIGHTWEIGHT STAGE NAME CLAIM & ACCOUNT RECOVERY ====================
    public static string GenerateRecoveryKey()
    {
        const string chars = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        Span<char> buf = stackalloc char[12];
        for (int i = 0; i < 12; i++)
            buf[i] = chars[RandomNumberGenerator.GetInt32(chars.Length)];
        return $"ROCK-{new string(buf[..4])}-{new string(buf[4..8])}-{new string(buf[8..12])}";
    }

    public static string ComputeAccountVerifierHex(string secret)
    {
        var raw = Encoding.UTF8.GetBytes("gh3sync-auth-v1:" + (secret ?? "").Trim());
        return Convert.ToHexString(SHA256.HashData(raw)).ToLowerInvariant();
    }

    public static string BuildEncryptedFriendsSnapshot(string secret)
    {
        var cleanSecret = (secret ?? "").Trim();
        if (string.IsNullOrEmpty(cleanSecret)) return "";
        try
        {
            var minimal = (AppConfig.Current.Friends ?? new List<FriendEntry>())
                .Select(f => new { f.FriendCode, f.Username, f.LastAddress, f.IsTrusted, f.AddedAt })
                .ToList();
            var jsonBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(minimal));
            return Convert.ToBase64String(SecurityService.EncryptWithPassphrase(jsonBytes, cleanSecret));
        }
        catch { return ""; }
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
            bool avail = doc.RootElement.TryGetProperty("available", out var ap) && ap.GetBoolean();
            string owner = doc.RootElement.TryGetProperty("ownerCode", out var op) ? op.GetString() ?? "" : "";
            return (true, avail, owner);
        }
        catch { return (false, false, ""); }
    }

    public async Task<(bool Ok, string Message)> ClaimStageNameAccountAsync(string stageName, string recoveryOrPassphrase)
    {
        var cleanName = (stageName ?? "").Trim();
        var cleanSecret = (recoveryOrPassphrase ?? "").Trim();
        if (cleanName.Length < 2) return (false, "Stage Name must be at least 2 characters.");
        if (cleanSecret.Length < 4) return (false, "Recovery Key or Passphrase must be at least 4 characters.");

        var normCode = NormalizeCode(AppConfig.Current.FriendCode);
        if (!IsWorkerConfigured())
        {
            AppConfig.Current.Username = cleanName;
            AppConfig.Current.HasClaimedStageName = true;
            AppConfig.Current.AccountSecretProtected = AppConfig.ProtectSecret(cleanSecret);
            AppConfig.Save();
            return (true, $"Stage Name '{cleanName}' saved locally.");
        }

        try
        {
            var payloadJson = JsonSerializer.Serialize(new
            {
                friendCode = normCode,
                username = cleanName,
                authVerifier = ComputeAccountVerifierHex(cleanSecret),
                pubkeySpki = SecurityServiceInstance?.HostPublicKeyBase64 ?? "",
                encryptedFriendsB64 = BuildEncryptedFriendsSnapshot(cleanSecret),
                appVersion = UpdateService.CurrentAppVersion
            });

            using var req = BuildSignedWorkerPost("/api/account/claim", payloadJson, normCode);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            using var resp = await _http.SendAsync(req, cts.Token);
            var bodyTxt = await resp.Content.ReadAsStringAsync(cts.Token);

            if ((int)resp.StatusCode == 409)
                return (false, $"Stage Name '{cleanName}' is already claimed by another player. Try a different Stage Name or recover it with your Recovery Key.");

            if (!resp.IsSuccessStatusCode)
                return (false, $"Could not claim Stage Name (HTTP {(int)resp.StatusCode}): {bodyTxt}");

            AppConfig.Current.Username = cleanName;
            AppConfig.Current.HasClaimedStageName = true;
            AppConfig.Current.AccountSecretProtected = AppConfig.ProtectSecret(cleanSecret);
            AppConfig.Save();
            _ = PublishHeartbeatAsync(normCode, cleanName, "");
            return (true, $"Stage Name '{cleanName}' claimed and protected with Recovery Key!");
        }
        catch (Exception ex)
        {
            return (false, $"Claim error: {ex.Message}");
        }
    }

    public async Task<(bool Ok, string Message, string RestoredUsername, string RestoredCode, int RestoredFriendsCount)> RecoverAccountAsync(
        string stageNameOrCode, string recoveryOrPassphrase)
    {
        var ident = (stageNameOrCode ?? "").Trim();
        var cleanSecret = (recoveryOrPassphrase ?? "").Trim();
        if (string.IsNullOrWhiteSpace(ident) || string.IsNullOrWhiteSpace(cleanSecret))
            return (false, "Enter both your Stage Name (or Friend Code) and Recovery Key / Passphrase.", "", "", 0);

        if (!IsWorkerConfigured())
            return (false, "Relay service is not configured.", "", "", 0);

        try
        {
            var eps = BestEndpointsProvider?.Invoke() ?? new List<string>();
            var payloadJson = JsonSerializer.Serialize(new
            {
                identifier = ident,
                authVerifier = ComputeAccountVerifierHex(cleanSecret),
                newPubkeySpki = SecurityServiceInstance?.HostPublicKeyBase64 ?? "",
                endpoints = CollectNormalizedEndpoints("", eps)
            });

            using var req = new HttpRequestMessage(HttpMethod.Post, $"{GetWorkerBaseUrl()}/api/account/recover")
            {
                Content = new StringContent(payloadJson, Encoding.UTF8, "application/json")
            };
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var resp = await _http.SendAsync(req, cts.Token);
            var bodyTxt = await resp.Content.ReadAsStringAsync(cts.Token);

            if ((int)resp.StatusCode == 404)
                return (false, $"No account found for '{ident}'.", "", "", 0);
            if ((int)resp.StatusCode == 403)
                return (false, "Incorrect Recovery Key or Passphrase (or no recovery was saved on that account).", "", "", 0);
            if (!resp.IsSuccessStatusCode)
                return (false, $"Recovery failed (HTTP {(int)resp.StatusCode}).", "", "", 0);

            using var doc = JsonDocument.Parse(bodyTxt);
            var root = doc.RootElement;
            string restoredCode = NormalizeCode(root.TryGetProperty("friendCode", out var fcP) ? fcP.GetString() ?? "" : "");
            string restoredName = root.TryGetProperty("username", out var unP) ? unP.GetString() ?? ident : ident;
            string encFriendsB64 = root.TryGetProperty("encryptedFriendsB64", out var efP) ? efP.GetString() ?? "" : "";

            if (string.IsNullOrWhiteSpace(restoredCode))
                return (false, "Server returned invalid account record.", "", "", 0);

            AppConfig.Current.FriendCode = restoredCode;
            AppConfig.Current.Username = restoredName;
            AppConfig.Current.HasClaimedStageName = true;
            AppConfig.Current.AccountSecretProtected = AppConfig.ProtectSecret(cleanSecret);
            AppConfig.Current.Friends ??= new List<FriendEntry>();

            int restoredFriends = 0;
            if (!string.IsNullOrWhiteSpace(encFriendsB64))
            {
                try
                {
                    var plain = SecurityService.DecryptWithPassphrase(Convert.FromBase64String(encFriendsB64), cleanSecret);
                    using var fDoc = JsonDocument.Parse(plain);
                    if (fDoc.RootElement.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var el in fDoc.RootElement.EnumerateArray())
                        {
                            var fCode = NormalizeCode(el.TryGetProperty("FriendCode", out var c) ? c.GetString() ?? "" : "");
                            if (string.IsNullOrWhiteSpace(fCode) || fCode.Equals(restoredCode, StringComparison.OrdinalIgnoreCase)) continue;
                            var fName = el.TryGetProperty("Username", out var u) ? u.GetString() ?? "Player" : "Player";
                            var fAddr = el.TryGetProperty("LastAddress", out var a) ? a.GetString() ?? "" : "";
                            bool fTrusted = el.TryGetProperty("IsTrusted", out var t) && t.GetBoolean();
                            if (!AppConfig.Current.Friends.Any(x => x.FriendCode.Equals(fCode, StringComparison.OrdinalIgnoreCase)))
                            {
                                AppConfig.Current.Friends.Add(new FriendEntry
                                {
                                    FriendCode = fCode,
                                    Username = fName,
                                    LastAddress = fAddr,
                                    IsTrusted = fTrusted,
                                    TrustToken = fTrusted ? FriendService.DeriveSharedSecret(restoredCode, fCode) : ""
                                });
                                restoredFriends++;
                            }
                        }
                    }
                }
                catch { }
            }

            AppConfig.Save();
            Stop();
            Start();
            _ = PublishHeartbeatAsync(restoredCode, restoredName, "");
            return (true, $"Recovered '{restoredName}' ({restoredCode}) with {restoredFriends} restored friend(s)!", restoredName, restoredCode, restoredFriends);
        }
        catch (Exception ex)
        {
            return (false, $"Recovery error: {ex.Message}", "", "", 0);
        }
    }

    public async Task BackupEncryptedFriendsToWorkerAsync()
    {
        if (!IsWorkerConfigured() || string.IsNullOrWhiteSpace(AppConfig.Current.AccountSecretProtected)) return;
        var secret = AppConfig.UnprotectSecret(AppConfig.Current.AccountSecretProtected);
        if (string.IsNullOrWhiteSpace(secret)) return;
        try
        {
            var normCode = NormalizeCode(AppConfig.Current.FriendCode);
            var payload = JsonSerializer.Serialize(new
            {
                friendCode = normCode,
                encryptedFriendsB64 = BuildEncryptedFriendsSnapshot(secret)
            });
            using var req = BuildSignedWorkerPost("/api/account/backup-friends", payload, normCode);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var _ = await _http.SendAsync(req, cts.Token);
        }
        catch { }
    }
}
