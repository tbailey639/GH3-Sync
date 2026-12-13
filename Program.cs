using System.IO;
using System.IO.Pipes;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using System.IO.Compression;
using System.Diagnostics;
using GH3_Sync;

var baseDir = AppDomain.CurrentDomain.BaseDirectory;
var appDataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "GH3-Sync");
var writableWebRoot = Path.Combine(appDataDir, "p2p_root");
Directory.CreateDirectory(writableWebRoot);

bool isHeadlessArg = args.Contains("--headless") || args.Contains("--no-gui") || args.Contains("--server") || args.Contains("--verify-features") || args.Contains("--self-test");
bool hasCustomPortArg = args.Any(a => a.StartsWith("--port="));
Mutex? singleInstanceMutex = null;

if (!isHeadlessArg && !hasCustomPortArg)
{
    // Use initiallyOwned: false so the named kernel Mutex tracks single-instance lifetime
    // without thread-affinity ownership (avoids ApplicationException on async shutdown threads).
    singleInstanceMutex = new Mutex(false, @"Global\GH3_Sync_SingleInstance_v1", out bool createdNew);
    if (!createdNew)
    {
        try
        {
            using var pipeClient = new NamedPipeClientStream(".", "GH3_Sync_RestorePipe", PipeDirection.Out);
            pipeClient.Connect(1200);
            using var sw = new StreamWriter(pipeClient);
            sw.WriteLine("RESTORE");
            sw.Flush();
        }
        catch { }
        return;
    }
}

AppDomain.CurrentDomain.UnhandledException += (_, exArgs) =>
{
    try
    {
        var err = exArgs.ExceptionObject?.ToString() ?? "Unknown fatal error";
        File.WriteAllText(Path.Combine(appDataDir, "crash.log"), $"[{DateTime.Now}]\n{err}\n");
        System.Windows.MessageBox.Show($"GH3-Sync encountered a startup error:\n\n{err}", "GH3-Sync Error",
            System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
    }
    catch { }
};

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = appDataDir,
    WebRootPath = writableWebRoot
});

// Configure port
var port = 7373;
if ((args.Contains("--self-test") || args.Contains("--verify-features")) && !hasCustomPortArg)
    port = 17373;
foreach (var arg in args)
{
    if (arg.StartsWith("--port=") && int.TryParse(arg.Substring(7), out var p)) port = p;
}

builder.WebHost.ConfigureKestrel(options =>
{
    options.Listen(IPAddress.Any, port);
    options.Limits.MaxRequestBodySize = 500 * 1024 * 1024; // 500 MB max for song uploads
});

// Services
var gh3Service = new Gh3Service();
var syncLogger = new SyncLogger(gh3Service.GamePath);
var securityService = new SecurityService();
var friendService = new FriendService(baseDir);
var openSpyService = new OpenSpyService();
var signalingRelay = new SignalingRelayService(friendService, syncLogger);
SignalingRelayService.SecurityServiceInstance = securityService;
SignalingRelayService.LocalServerPort = port;
SignalingRelayService.ActivityStatusProvider = () =>
{
    if (System.Diagnostics.Process.GetProcessesByName("GH3").Length > 0)
        return "Playing GH3";
    return "In Lobby";
};
signalingRelay.Start();
FriendService.SignalingRelay = signalingRelay;

// Purge any legacy link-local 169.254.* addresses from saved friends list
foreach (var fr in AppConfig.Current.Friends)
{
    if (fr.LastAddress != null && fr.LastAddress.Contains("169.254."))
    {
        fr.LastAddress = "";
        AppConfig.Save();
    }
}
var saveManager = new SaveManager(syncLogger, gh3Service.GamePath);
var compilerService = new HoneycombCompilerService(gh3Service, syncLogger, saveManager);
var cloneHeroService = new CloneHeroImportService(compilerService, syncLogger);
var audioAnalysisService = new AudioAnalysisService(syncLogger);
var demucsService = new DemucsService(syncLogger);
var creatorService = new SongCreatorService(compilerService, audioAnalysisService, demucsService);
var natService = new NatPortMappingService(port, syncLogger);
var updateService = new UpdateService(syncLogger);
var tempSessionService = new TemporarySessionService(gh3Service, saveManager, syncLogger);
AppDomain.CurrentDomain.ProcessExit += (_, _) => { try { tempSessionService.EndSessionAndCleanup(); } catch { } };
try { tempSessionService.ReconcileLibraryIntegrity(); } catch { }
var componentUpdater = new ComponentUpdaterService(gh3Service, updateService, demucsService, syncLogger);
var chartDoctor = new ChartDoctorService(compilerService, syncLogger);
var betterGh3Tweaks = new BetterGh3TweaksService(gh3Service, syncLogger);
var tunnelService = new TunnelAndMeshService(port, syncLogger);
var careerScores = new CareerSaveScoreService(gh3Service, saveManager, syncLogger);
var discordRpc = new DiscordRpcService(
    syncLogger,
    () => gh3Service.GetInstalledCustomSongs().Count,
    () => ((AppConfig.Current.LobbySetlistIds ?? new()).Count, Math.Clamp(AppConfig.Current.MaxLobbyAutoSyncSongs, 1, 25)));

builder.Services.AddSingleton(gh3Service);
builder.Services.AddSingleton(syncLogger);
builder.Services.AddSingleton(securityService);
builder.Services.AddSingleton(friendService);
builder.Services.AddSingleton(compilerService);
builder.Services.AddSingleton(cloneHeroService);
builder.Services.AddSingleton(audioAnalysisService);
builder.Services.AddSingleton(demucsService);
builder.Services.AddSingleton(creatorService);
builder.Services.AddSingleton(saveManager);
builder.Services.AddSingleton(natService);
builder.Services.AddSingleton(updateService);
builder.Services.AddSingleton(tempSessionService);
builder.Services.AddSingleton(componentUpdater);
builder.Services.AddSingleton(tunnelService);
builder.Services.AddSingleton(signalingRelay);
builder.Services.AddSingleton(openSpyService);
builder.Services.AddSingleton(careerScores);
builder.Services.AddHttpClient();

var app = builder.Build();

static (string EffectiveIp, bool IsExternal) ResolveClientIdentity(HttpContext context)
{
    var rawIp = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
    bool isDirectLoopback = SecurityService.IsLoopbackIp(rawIp);
    // Requests arriving via Built-In Cloudflare Durable Object WebSocket Relay MUST be treated as external peers!
    if (context.Request.Headers.ContainsKey("X-GH3-Via-Relay"))
    {
        var sender = context.Request.Headers.TryGetValue("X-GH3-Sender-Code", out var rsc) && !string.IsNullOrWhiteSpace(rsc.ToString())
            ? $"relay:{rsc}"
            : "relay-peer";
        return (sender, true);
    }
    // Cloudflare Quick Tunnel / reverse proxy connections arrive from 127.0.0.1 with CF-Connecting-IP / X-Forwarded-For
    if (isDirectLoopback)
    {
        if (context.Request.Headers.TryGetValue("CF-Connecting-IP", out var cfIp) && !string.IsNullOrWhiteSpace(cfIp.ToString()))
            return (cfIp.ToString().Trim(), true);
        if (context.Request.Headers.TryGetValue("X-Forwarded-For", out var xff) && !string.IsNullOrWhiteSpace(xff.ToString()))
            return (xff.ToString().Split(',')[0].Trim(), true);
        return (rawIp, false);
    }
    return (rawIp, true);
}

static bool IsExternalP2pRoute(string path)
{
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

// Strict External-IP Lockdown, Localhost DNS-Rebinding/CSRF Shield, IP Ban, Online/Offline P2P Mode & Rate Limit Middleware
app.Use(async (context, next) =>
{
    var (effectiveIp, isExternal) = ResolveClientIdentity(context);
    var reqPath = context.Request.Path.Value ?? "/";

    if (!isExternal)
    {
        // Localhost DNS-Rebinding Guard: reject spoofed Host headers (e.g. evil.com pointing to 127.0.0.1)
        var hostName = context.Request.Host.Host ?? "";
        bool validLocalHost = hostName.Equals("localhost", StringComparison.OrdinalIgnoreCase)
                           || hostName == "127.0.0.1"
                           || hostName == "::1"
                           || hostName == "[::1]";
        if (!string.IsNullOrEmpty(hostName) && !validLocalHost)
        {
            syncLogger.LogWarn($"[SECURITY] Blocked DNS-rebinding Host header '{hostName}' on {reqPath}");
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new { error = "Forbidden: invalid local Host header." });
            return;
        }

        // Localhost Browser CSRF Shield: reject cross-origin fetches from external websites
        if (context.Request.Headers.TryGetValue("Origin", out var originHdr) && !string.IsNullOrWhiteSpace(originHdr.ToString()))
        {
            var origin = originHdr.ToString().Trim();
            bool safeOrigin = origin.StartsWith("http://127.0.0.1", StringComparison.OrdinalIgnoreCase)
                           || origin.StartsWith("http://localhost", StringComparison.OrdinalIgnoreCase)
                           || origin.StartsWith("http://[::1]", StringComparison.OrdinalIgnoreCase);
            if (!safeOrigin)
            {
                syncLogger.LogWarn($"[SECURITY] Blocked cross-origin browser CSRF request from '{origin}' to {reqPath}");
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsJsonAsync(new { error = "Forbidden: cross-origin requests to local API are blocked." });
                return;
            }
        }
    }

    if (isExternal)
    {
        // Auto-heal / update friend's live connection address when remote peer connects
        if (context.Request.Headers.TryGetValue("X-GH3-Sender-Code", out var sc) &&
            context.Request.Headers.TryGetValue("X-GH3-Sender-Address", out var sa))
        {
            var sCode = sc.ToString().Trim().ToUpperInvariant();
            var sAddr = sa.ToString().Trim();
            if (!string.IsNullOrEmpty(sCode) && !string.IsNullOrEmpty(sAddr) && !sAddr.Contains("169.254."))
            {
                if (!sCode.StartsWith("GH3-")) sCode = "GH3-" + sCode;
                var friend = AppConfig.Current.Friends.FirstOrDefault(f => f.FriendCode.Equals(sCode, StringComparison.OrdinalIgnoreCase));
                if (friend != null && friend.LastAddress != sAddr)
                {
                    friend.LastAddress = sAddr;
                    AppConfig.Save();
                    syncLogger.LogInfo($"[FRIENDS] Auto-updated live address for {friend.Username} to {sAddr}");
                }
            }
        }

        if (securityService.IsIpBlocked(effectiveIp))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new { error = "Access denied: IP is temporarily locked or banned." });
            return;
        }

        if (!IsExternalP2pRoute(reqPath))
        {
            syncLogger.LogWarn($"[SECURITY] Blocked external IP {effectiveIp} from local-only endpoint: {reqPath}");
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new { error = "Forbidden: endpoint restricted to local desktop access only." });
            return;
        }

        if (!AppConfig.Current.P2pOnlineEnabled)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            await context.Response.WriteAsJsonAsync(new { error = "Peer P2P sharing is currently in Offline Mode." });
            return;
        }
    }

    if (!securityService.CheckRequestRateLimit(effectiveIp, syncLogger))
    {
        context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        context.Response.Headers.RetryAfter = "61";
        await context.Response.WriteAsJsonAsync(new { error = "Rate limit exceeded. Please wait a moment and try again." });
        return;
    }

    await next();
});

// Start In-Game Overlay & Discord Rich Presence
var overlay = new InGameOverlay(syncLogger);
overlay.Start();
discordRpc.Start();
syncLogger.LogInfo("In-game HUD overlay & Discord Rich Presence services started.");
syncLogger.LogInfo($"[SECURITY] Session Pairing PIN: {securityService.PairingPin}");
syncLogger.LogInfo($"[PROFILE] Active user: {friendService.Profile.Username} ({friendService.Profile.FriendCode})");

// Start LAN Peer Discovery Beacon for Trusted Friends
var peerDiscovery = new PeerDiscoveryService(port, syncLogger);
peerDiscovery.Start();
syncLogger.LogInfo("Peer LAN discovery beacon started.");

// Start UPnP / NAT-PMP & Public IP resolution in background
if (AppConfig.Current.AutoPortMap)
{
    _ = Task.Run(async () =>
    {
        await natService.InitializeAsync();
    });
}

var songs = gh3Service.GetInstalledCustomSongs();
syncLogger.SetStatus(SyncState.Ready, "GH3-Sync Loaded", $"{songs.Count} Customs Active");

string globalBroadcastNotice = "";

List<string> GetAdvertisedEndpoints()
{
    var list = new List<string>();
    void AddEp(string? raw)
    {
        var u = (raw ?? "").Trim().TrimEnd('/');
        if (string.IsNullOrWhiteSpace(u) || u.Contains("169.254.") || u.Contains("://127.0.0.1")) return;
        if (!u.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !u.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            u = "http://" + u;
        if (!list.Contains(u, StringComparer.OrdinalIgnoreCase)) list.Add(u);
    }

    if (!string.IsNullOrWhiteSpace(AppConfig.Current.CustomPublicAddress))
        AddEp(AppConfig.Current.CustomPublicAddress);

    foreach (var mesh in tunnelService.DetectMeshInterfaces())
        AddEp(mesh.SyncUrl);

    if (!string.IsNullOrEmpty(natService.PublicIp))
        AddEp($"http://{natService.PublicIp}:{natService.ExternalPort ?? port}");

    AddEp($"http://{GetLocalIpAddress()}:{port}");

    if (tunnelService.IsTunnelActive && !string.IsNullOrWhiteSpace(tunnelService.ActiveTunnelUrl))
        AddEp(tunnelService.ActiveTunnelUrl);

    return list;
}

string GetBestPublicOrLanAddress()
{
    var eps = GetAdvertisedEndpoints();
    if (eps.Count > 0) return eps[0];
    return $"http://{GetLocalIpAddress()}:{port}";
}

string GetLocalIpAddress()
{
    try
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, 0);
        socket.Connect("8.8.8.8", 65530);
        if (socket.LocalEndPoint is IPEndPoint endPoint)
        {
            var ipStr = endPoint.Address.ToString();
            if (!ipStr.StartsWith("169.254.") && !ipStr.StartsWith("127."))
                return ipStr;
        }
    }
    catch { }

    try
    {
        var nics = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up &&
                        n.NetworkInterfaceType != System.Net.NetworkInformation.NetworkInterfaceType.Loopback);

        foreach (var nic in nics)
        {
            foreach (var ip in nic.GetIPProperties().UnicastAddresses)
            {
                if (ip.Address.AddressFamily == AddressFamily.InterNetwork)
                {
                    var s = ip.Address.ToString();
                    if (!s.StartsWith("169.254.") && !s.StartsWith("127."))
                        return s;
                }
            }
        }
    }
    catch { }

    return "127.0.0.1";
}

FriendService.BestAddressProvider = GetBestPublicOrLanAddress;
FriendService.BestEndpointsProvider = GetAdvertisedEndpoints;
SignalingRelayService.BestEndpointsProvider = GetAdvertisedEndpoints;

bool TryAuthorize(HttpContext context, SecurityService sec, FriendService friends, SyncLogger logger, out string sharedSecret, out bool isTrustedFriend)
{
    sharedSecret = sec.PairingPin;
    isTrustedFriend = false;
    var (remoteIp, isExternal) = ResolveClientIdentity(context);

    // 1. Challenge-Response HMAC-SHA256 Auth (Preferred — secret never crosses the wire in plaintext!)
    if (context.Request.Headers.TryGetValue("X-GH3-Auth-Nonce", out var hdrNonce) &&
        context.Request.Headers.TryGetValue("X-GH3-Auth-Timestamp", out var hdrTs) &&
        context.Request.Headers.TryGetValue("X-GH3-Auth-Hmac", out var hdrHmac))
    {
        var candidates = new List<(string Secret, string Mode, string Principal)>();
        // Regular friends may use the existing paired transfer protocol only for song sync.
        bool songSync = HttpMethods.IsGet(context.Request.Method) &&
            (context.Request.Path == "/api/manifest" || context.Request.Path.StartsWithSegments("/api/download") ||
             context.Request.Path == "/api/download-customs-pak");
        foreach (var f in friends.Friends.Where(x => x.IsTrusted || songSync))
        {
            if (!string.IsNullOrWhiteSpace(f.TrustToken))
                candidates.Add((f.TrustToken, f.IsTrusted ? "trusted" : "session", f.Username));
            if (!f.IsTrusted) continue;
            var mutual = FriendService.DeriveSharedSecret(AppConfig.Current.FriendCode, f.FriendCode);
            candidates.Add((mutual, "trusted", f.Username));
        }
        foreach (var inv in sec.GetActiveExpiringInvites())
            candidates.Add((inv.Token, "invite", inv.Label));
        candidates.Add((sec.PairingPin, "pin", "Session PIN"));

        var methodPath = $"{context.Request.Method} {context.Request.Path.Value}";
        if (sec.TryConsumeChallengeHmac(hdrNonce.ToString(), hdrTs.ToString(), hdrHmac.ToString(), methodPath, remoteIp, candidates, out var matchedSecret, out var mode, out var principal))
        {
            sharedSecret = matchedSecret;
            isTrustedFriend = mode is "trusted" or "invite" or "session";
            sec.RecordAuthSuccess(remoteIp);
            logger.LogInfo($"[SECURITY] Challenge-HMAC auth granted ({mode}: {principal}) from {remoteIp}");
            return true;
        }
        if (isExternal && sec.IsIpBlocked(remoteIp))
            return false;

        sec.RecordAuthFailure(remoteIp, "Invalid or replayed Challenge-Response HMAC", logger);
        return false;
    }

    if (isExternal && sec.IsIpBlocked(remoteIp))
        return false;

    // 2. Backwards-compatible HTTP Headers ONLY (strictly verified against active friends/invites/PIN; no unauthenticated sender-code bypass)
    string? token = null;
    if (context.Request.Headers.TryGetValue("X-GH3-Trust-Token", out var headerToken))
        token = headerToken.ToString();

    string? pin = null;
    if (context.Request.Headers.TryGetValue("X-GH3-PIN", out var headerPin))
        pin = headerPin.ToString();

    if (!string.IsNullOrEmpty(token))
    {
        if (friends.ValidateTrustToken(token, out var trustedFriend))
        {
            sharedSecret = token;
            isTrustedFriend = true;
            sec.RecordAuthSuccess(remoteIp);
            logger.LogInfo($"[SECURITY] Trusted Friend access granted to: {trustedFriend?.Username} from {remoteIp}");
            return true;
        }
        if (sec.ValidateExpiringInviteToken(token, out var invite))
        {
            sharedSecret = token;
            isTrustedFriend = true;
            sec.RecordAuthSuccess(remoteIp);
            logger.LogInfo($"[SECURITY] Expiring Invite access granted ({invite?.Label}) from {remoteIp}");
            return true;
        }
        sec.RecordAuthFailure(remoteIp, "Invalid/revoked Trust or Invite Token", logger);
        return false;
    }

    if (!string.IsNullOrEmpty(pin))
    {
        if (sec.ValidatePin(pin, remoteIp, logger))
        {
            sharedSecret = pin;
            isTrustedFriend = false;
            return true;
        }
        return false;
    }

    // 3. Unauthenticated local loopback (owner self-diagnostics only — NEVER Cloudflare-proxied external)
    if (!isExternal)
    {
        isTrustedFriend = true;
        return true;
    }

    return false;
}

bool IsAuthorized(HttpContext context, SecurityService sec, FriendService friends, SyncLogger logger)
    => TryAuthorize(context, sec, friends, logger, out _, out _);

// Background Heartbeat to Admin Hub (Safe Telemetry & Broadcasts)
_ = Task.Run(async () =>
{
    using var scope = app.Services.CreateScope();
    var clientFactory = scope.ServiceProvider.GetRequiredService<IHttpClientFactory>();
    var client = clientFactory.CreateClient();
    client.Timeout = TimeSpan.FromSeconds(4);

    while (true)
    {
        try
        {
            var compat = gh3Service.VerifyGamePath(gh3Service.GamePath);
            var payload = new
            {
                friendCode = AppConfig.Current.FriendCode,
                username = AppConfig.Current.Username,
                isBetterGh3 = compat.IsBetterGh3,
                appVersion = AppConfig.Current.AppVersion,
                customsCount = gh3Service.GetInstalledCustomSongs().Count,
                localPort = port,
                localIp = GetLocalIpAddress(),
                publicIp = natService.PublicIp,
                externalPort = natService.ExternalPort ?? port,
                publicAddress = GetBestPublicOrLanAddress(),
                usage = AppConfig.Current.Usage,
                lastSeen = DateTime.UtcNow
            };

            var hubUrl = $"{AppConfig.Current.AdminHubUrl.TrimEnd('/')}/api/admin/heartbeat";
            var resp = await client.PostAsJsonAsync(hubUrl, payload);
            if (resp.IsSuccessStatusCode)
            {
                var reply = await resp.Content.ReadFromJsonAsync<JsonElement>();
                if (reply.TryGetProperty("broadcast", out var b))
                {
                    globalBroadcastNotice = b.GetString() ?? "";
                }
                if (reply.TryGetProperty("pendingRequests", out var pr) && pr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in pr.EnumerateArray())
                    {
                        var sCode = item.TryGetProperty("senderCode", out var sc) ? sc.GetString() ?? "" : "";
                        var sUser = item.TryGetProperty("senderUsername", out var su) ? su.GetString() ?? "" : "";
                        var sAddr = item.TryGetProperty("senderAddress", out var sa) ? sa.GetString() ?? "" : "";
                        var sTok = item.TryGetProperty("proposedTrustToken", out var pt) ? pt.GetString() : null;
                        if (!string.IsNullOrWhiteSpace(sCode))
                        {
                            if (item.TryGetProperty("type", out var kind) && kind.GetString() == "TRUST_UPGRADE_REQUEST")
                                friendService.ReceiveTrustUpgradeRequest(sCode, sUser, sAddr, sTok);
                            else
                                friendService.ReceiveFriendRequest(sCode, sUser, sAddr, sTok,
                                    item.TryGetProperty("isTrusted", out var level) && level.ValueKind == JsonValueKind.True);
                        }
                    }
                }
            }
        }
        catch { }
        await Task.Delay(15000);
    }
});

// ==================== SYSTEM & GAME STATUS ====================
app.MapGet("/api/status", (Gh3Service gh3, SyncLogger logger, SecurityService sec, FriendService friends, SaveManager saves, NatPortMappingService nat, HoneycombCompilerService compiler) =>
{
    var localIp = GetLocalIpAddress();
    var customs = gh3.GetInstalledCustomSongs();
    var compat = gh3.VerifyGamePath(gh3.GamePath);
    var bestAddr = GetBestPublicOrLanAddress();
    var compilerStatus = compiler.GetStatusReport();
    return Results.Ok(new
    {
        isDetected = gh3.IsDetected,
        gamePath = gh3.GamePath,
        customSongsPath = SongCreatorService.ResolveSongsDirectory(),
        compatibility = compat,
        directInstall = AppConfig.Current.DirectInstallToGame,
        honeycomb = compilerStatus,
        autoCompile = AppConfig.Current.AutoCompileCreatedSongs,
        serverUrl = $"{bestAddr}?pin={sec.PairingPin}",
        rawAddress = bestAddr,
        localAddress = $"http://{localIp}:{port}",
        publicAddress = nat.PublicIp != null ? $"http://{nat.PublicIp}:{nat.ExternalPort ?? port}" : null,
        customPublicAddress = AppConfig.Current.CustomPublicAddress,
        autoPortMap = AppConfig.Current.AutoPortMap,
        natStatus = new
        {
            publicIp = nat.PublicIp,
            externalPort = nat.ExternalPort ?? port,
            isMapped = nat.IsMapped,
            method = nat.MappingMethod
        },
        pairingPin = sec.PairingPin,
        profile = friends.Profile,
        friendsCount = friends.Friends.Count,
        hasSaves = saves.HasSaves,
        usage = AppConfig.Current.Usage,
        globalBroadcast = globalBroadcastNotice,
        port,
        songs = customs,
        currentStatus = logger.CurrentStatus
    });
});

// ==================== GAME PATH & COMPATIBILITY APIs ====================
app.MapGet("/api/gamepath/verify", (string? path, Gh3Service gh3) =>
{
    var targetPath = string.IsNullOrWhiteSpace(path) ? gh3.GamePath : path.Trim();
    return Results.Ok(gh3.VerifyGamePath(targetPath));
});

app.MapPost("/api/gamepath/save", async (HttpContext context, Gh3Service gh3, SyncLogger logger) =>
{
    using var reader = new StreamReader(context.Request.Body);
    var body = await reader.ReadToEndAsync();
    var req = JsonSerializer.Deserialize<JsonElement>(body);
    if (req.TryGetProperty("gamePath", out var p))
    {
        var newPath = p.GetString()?.Trim() ?? "";
        var report = gh3.VerifyGamePath(newPath);
        if (report.IsValid)
        {
            AppConfig.UpdateGamePath(newPath);
            logger.LogInfo($"[SETTINGS] Game directory updated to: {newPath}");
            return Results.Ok(new { success = true, report });
        }
        return Results.BadRequest(new { error = report.StatusMessage });
    }
    return Results.BadRequest(new { error = "gamePath is required." });
});

app.MapPost("/api/settings/direct-install", async (HttpContext context, SyncLogger logger) =>
{
    using var reader = new StreamReader(context.Request.Body);
    var body = await reader.ReadToEndAsync();
    var req = JsonSerializer.Deserialize<JsonElement>(body);
    if (req.TryGetProperty("directInstall", out var d))
    {
        var direct = d.GetBoolean();
        AppConfig.SetDirectInstall(direct);
        logger.LogInfo($"[SETTINGS] Direct install to game set to: {direct}");
        return Results.Ok(new { success = true, directInstall = direct });
    }
    return Results.BadRequest(new { error = "directInstall boolean required." });
});

app.MapPost("/api/settings/songs-path", async (HttpContext context, SyncLogger logger) =>
{
    using var reader = new StreamReader(context.Request.Body);
    var body = await reader.ReadToEndAsync();
    var req = JsonSerializer.Deserialize<JsonElement>(body);
    if (req.TryGetProperty("songsPath", out var p))
    {
        var newPath = p.GetString()?.Trim() ?? "";
        if (!string.IsNullOrEmpty(newPath))
        {
            if (!Directory.Exists(newPath))
            {
                try { Directory.CreateDirectory(newPath); }
                catch (Exception ex) { return Results.BadRequest(new { error = $"Could not create directory: {ex.Message}" }); }
            }
            AppConfig.UpdateCustomSongsPath(newPath);
            logger.LogInfo($"[SETTINGS] Custom Songs directory updated to: {newPath}");
            return Results.Ok(new { success = true, songsPath = newPath });
        }
    }
    return Results.BadRequest(new { error = "songsPath is required." });
});

app.MapPost("/api/settings/honeycomb-path", async (HttpContext context, HoneycombCompilerService compiler, SyncLogger logger) =>
{
    using var reader = new StreamReader(context.Request.Body);
    var body = await reader.ReadToEndAsync();
    var req = JsonSerializer.Deserialize<JsonElement>(body);
    if (req.TryGetProperty("honeycombPath", out var p) || req.TryGetProperty("path", out p))
    {
        var newPath = p.GetString()?.Trim() ?? "";
        AppConfig.UpdateHoneycombPath(newPath);
        var report = compiler.GetStatusReport();
        logger.LogInfo($"[SETTINGS] Honeycomb path updated to: '{newPath}' (Compiler Status: {report.StatusMessage})");
        return Results.Ok(new { success = true, report, honeycombPath = AppConfig.Current.HoneycombPath });
    }
    return Results.BadRequest(new { error = "honeycombPath is required." });
});

app.MapPost("/api/settings/auto-compile", async (HttpContext context, SyncLogger logger) =>
{
    using var reader = new StreamReader(context.Request.Body);
    var body = await reader.ReadToEndAsync();
    var req = JsonSerializer.Deserialize<JsonElement>(body);
    if (req.TryGetProperty("autoCompile", out var ac))
    {
        var val = ac.GetBoolean();
        AppConfig.SetAutoCompileCreatedSongs(val);
        logger.LogInfo($"[SETTINGS] Auto-compile created songs set to: {val}");
        return Results.Ok(new { success = true, autoCompile = val });
    }
    return Results.BadRequest(new { error = "autoCompile boolean required." });
});

app.MapGet("/api/open-folder", (string? path, SyncLogger logger) =>
{
    if (string.IsNullOrWhiteSpace(path))
        return Results.BadRequest(new { error = "Path is required" });

    try
    {
        if (Directory.Exists(path))
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"\"{path}\"",
                UseShellExecute = true
            });
            logger.LogInfo($"[EXPLORER] Opened folder: {path}");
            return Results.Ok(new { success = true });
        }
        else if (File.Exists(path))
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{path}\"",
                UseShellExecute = true
            });
            return Results.Ok(new { success = true });
        }
        return Results.NotFound(new { error = "Directory not found: " + path });
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

app.MapGet("/api/open-ghproj", (string? path, SyncLogger logger) =>
{
    if (string.IsNullOrWhiteSpace(path))
        return Results.BadRequest(new { error = "Path is required" });

    try
    {
        string? ghprojFile = null;
        if (File.Exists(path) && path.EndsWith(".ghproj", StringComparison.OrdinalIgnoreCase))
        {
            ghprojFile = path;
        }
        else if (Directory.Exists(path))
        {
            var files = Directory.GetFiles(path, "*.ghproj");
            if (files.Length > 0) ghprojFile = files[0];
        }

        if (ghprojFile != null && File.Exists(ghprojFile))
        {
            var honeycombDir = HoneycombCompilerService.FindHoneycombDirectory();
            var honeycombExe = !string.IsNullOrEmpty(honeycombDir) ? Path.Combine(honeycombDir, "Honeycomb-GUI.exe") : null;

            if (honeycombExe != null && File.Exists(honeycombExe))
            {
                try
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = honeycombExe,
                        Arguments = $"\"{ghprojFile}\"",
                        WorkingDirectory = honeycombDir,
                        UseShellExecute = true
                    });
                    logger.LogInfo($"[HONEYCOMB] Launched Honeycomb-GUI with project: {ghprojFile}");
                    return Results.Ok(new { success = true, opened = ghprojFile, method = "Honeycomb-GUI.exe" });
                }
                catch (Exception ex)
                {
                    logger.LogWarn($"[HONEYCOMB] Direct exe launch failed ({ex.Message}), falling back to shell...");
                }
            }

            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = ghprojFile,
                    UseShellExecute = true
                });
                logger.LogInfo($"[HONEYCOMB] Launched project: {ghprojFile}");
                return Results.Ok(new { success = true, opened = ghprojFile });
            }
            catch
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"/select,\"{ghprojFile}\"",
                    UseShellExecute = true
                });
                return Results.Ok(new { success = true, opened = "explorer" });
            }
        }

        return Results.NotFound(new { error = "No .ghproj file found at: " + path });
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

app.MapPost("/api/settings/network", async (HttpContext context, NatPortMappingService nat, SyncLogger logger) =>
{
    using var reader = new StreamReader(context.Request.Body);
    var body = await reader.ReadToEndAsync();
    var req = JsonSerializer.Deserialize<JsonElement>(body);

    var customAddr = req.TryGetProperty("customPublicAddress", out var a) ? a.GetString() ?? "" : "";
    var autoPort = req.TryGetProperty("autoPortMap", out var m) ? m.GetBoolean() : true;

    AppConfig.UpdateNetworkSettings(customAddr, autoPort);
    logger.LogInfo($"[SETTINGS] Network updated - Custom Public/DDNS: '{customAddr}', Auto UPnP/NAT-PMP: {autoPort}");

    if (autoPort && !nat.IsMapped)
    {
        _ = Task.Run(async () => await nat.InitializeAsync());
    }

    return Results.Ok(new
    {
        success = true,
        customPublicAddress = AppConfig.Current.CustomPublicAddress,
        autoPortMap = AppConfig.Current.AutoPortMap,
        bestAddress = GetBestPublicOrLanAddress()
    });
});

app.MapPost("/api/nat/refresh", async (NatPortMappingService nat) =>
{
    await nat.InitializeAsync();
    return Results.Ok(new
    {
        success = true,
        publicIp = nat.PublicIp,
        externalPort = nat.ExternalPort ?? port,
        isMapped = nat.IsMapped,
        method = nat.MappingMethod,
        bestAddress = GetBestPublicOrLanAddress()
    });
});

// ==================== CAREER SAVE PROTECTION APIs ====================
app.MapGet("/api/saves/status", (SaveManager saves) =>
{
    return Results.Ok(new
    {
        hasSaves = saves.HasSaves,
        saveFolder = SaveManager.SaveFolder,
        backups = saves.GetBackups()
    });
});

app.MapPost("/api/saves/backup", (SaveManager saves, SyncLogger logger) =>
{
    logger.LogInfo("[SAVES] Triggering manual save backup via UI");
    var backup = saves.BackupCurrentSaves("User manual backup from GH3-Sync dashboard");
    AppConfig.IncrementUsage("backup");
    return Results.Ok(backup);
});

app.MapPost("/api/saves/restore", (SaveManager saves, SyncLogger logger) =>
{
    logger.LogInfo("[SAVES] Restoring latest career save backup via UI");
    var success = saves.RestoreLatestBackup();
    AppConfig.IncrementUsage("restore");
    return Results.Ok(new { success });
});

// ==================== FRIENDS & PROFILE APIs ====================
app.MapGet("/api/profile", (FriendService friends) => Results.Ok(friends.Profile));

app.MapPost("/api/profile", async (HttpContext context, FriendService friends, SyncLogger logger) =>
{
    using var reader = new StreamReader(context.Request.Body);
    var body = await reader.ReadToEndAsync();
    var req = JsonSerializer.Deserialize<JsonElement>(body);
    if (req.TryGetProperty("username", out var u))
    {
        var newName = u.GetString()?.Trim() ?? "";
        if (!string.IsNullOrWhiteSpace(newName))
        {
            friends.SaveProfile(newName);
            logger.LogInfo($"[PROFILE] Username updated to '{newName}'");
        }
    }
    return Results.Ok(friends.Profile);
});

app.MapGet("/api/friends", (FriendService friends) => Results.Ok(friends.Friends));

app.MapGet("/api/friends/requests", (FriendService friends) => Results.Ok(new
{
    incoming = friends.IncomingRequests,
    outgoing = friends.OutgoingRequests
}));

app.MapPost("/api/friends/lookup", async (HttpContext context, FriendService friends, IHttpClientFactory clientFactory) =>
{
    using var reader = new StreamReader(context.Request.Body);
    var body = await reader.ReadToEndAsync();
    var req = JsonSerializer.Deserialize<JsonElement>(body);
    var code = req.TryGetProperty("friendCode", out var c) ? c.GetString() ?? "" : "";
    var client = clientFactory.CreateClient();
    var result = await friends.LookupFriendByCodeAsync(code, client);
    return Results.Ok(result);
});

app.MapPost("/api/friends/send-request", async (HttpContext context, FriendService friends, IHttpClientFactory clientFactory, SyncLogger logger) =>
{
    using var reader = new StreamReader(context.Request.Body);
    var body = await reader.ReadToEndAsync();
    var req = JsonSerializer.Deserialize<JsonElement>(body);
    var code = req.TryGetProperty("friendCode", out var c) ? c.GetString() ?? "" : "";
    var address = req.TryGetProperty("address", out var a) ? a.GetString() : null;

    if (string.IsNullOrWhiteSpace(code))
        return Results.BadRequest(new { success = false, message = "Friend Code is required." });

    var client = clientFactory.CreateClient();
    var trusted = req.TryGetProperty("asTrusted", out var level) && level.GetBoolean();
    var result = await friends.SendFriendRequestAsync(code, trusted, address, client);
    if (result.Success && result.ReceivedByPeer)
    {
        AppConfig.IncrementUsage("friend");
        logger.LogInfo($"[FRIENDS] Friend request delivered and confirmed received by {result.Username} ({result.FriendCode})");
    }
    else
    {
        logger.LogWarn($"[FRIENDS] Could not deliver friend request to {code}: {result.Message}");
    }

    return Results.Ok(result);
});

// P2P Handshake: Remote peer calls this endpoint to deliver an incoming friend request
app.MapPost("/api/friends/request", async (HttpContext context, FriendService friends, SyncLogger logger) =>
{
    using var reader = new StreamReader(context.Request.Body);
    var body = await reader.ReadToEndAsync();
    var req = JsonSerializer.Deserialize<JsonElement>(body);

    var senderCode = req.TryGetProperty("senderCode", out var sc) ? sc.GetString() ?? "" : "";
    var senderUsername = req.TryGetProperty("senderUsername", out var su) ? su.GetString() ?? "" : "";
    var senderAddress = req.TryGetProperty("senderAddress", out var sa) ? sa.GetString() ?? "" : "";
    var proposedToken = req.TryGetProperty("proposedTrustToken", out var pt) ? pt.GetString() : null;
    var isTrusted = req.TryGetProperty("isTrusted", out var it) && it.GetBoolean();

    if (string.IsNullOrWhiteSpace(senderCode))
        return Results.BadRequest(new { error = "senderCode is required." });

    var res = friends.ReceiveFriendRequest(senderCode, senderUsername, senderAddress, proposedToken, isTrusted);
    logger.LogInfo($"[FRIENDS] Received friend request from {senderUsername} ({senderCode}) at {senderAddress} [Status: {res.Status}, Trusted: {isTrusted}]");

    return Results.Ok(new
    {
        success = res.Success,
        received = res.Received,
        status = res.Status,
        username = res.Username,
        friendCode = res.FriendCode,
        message = "Friend request successfully received and waiting for approval."
    });
});

// P2P Handshake: Remote peer calls this endpoint when they request a trust upgrade
app.MapPost("/api/friends/trust-upgrade", async (HttpContext context, FriendService friends, SyncLogger logger) =>
{
    using var reader = new StreamReader(context.Request.Body);
    var body = await reader.ReadToEndAsync();
    var req = JsonSerializer.Deserialize<JsonElement>(body);

    var senderCode = req.TryGetProperty("senderCode", out var sc) ? sc.GetString() ?? "" : "";
    var senderUsername = req.TryGetProperty("senderUsername", out var su) ? su.GetString() ?? "" : "";
    var senderAddress = req.TryGetProperty("senderAddress", out var sa) ? sa.GetString() ?? "" : "";
    var proposedToken = req.TryGetProperty("proposedTrustToken", out var pt) ? pt.GetString() : null;

    if (string.IsNullOrWhiteSpace(senderCode))
        return Results.BadRequest(new { error = "senderCode is required." });

    var res = friends.ReceiveTrustUpgradeRequest(senderCode, senderUsername, senderAddress, proposedToken);
    logger.LogInfo($"[FRIENDS] Received trust upgrade request from {senderUsername} ({senderCode}) at {senderAddress}");

    return Results.Ok(new
    {
        success = res.Success,
        received = res.Received,
        status = res.Status,
        username = res.Username,
        friendCode = res.FriendCode,
        message = "Trust upgrade request successfully received and waiting for approval."
    });
});

// P2P Handshake: Remote peer calls this endpoint when they accept our trust upgrade request
app.MapPost("/api/friends/trust-upgrade-accept", async (HttpContext context, FriendService friends, SyncLogger logger) =>
{
    using var reader = new StreamReader(context.Request.Body);
    var body = await reader.ReadToEndAsync();
    var req = JsonSerializer.Deserialize<JsonElement>(body);

    var senderCode = req.TryGetProperty("senderCode", out var sc) ? sc.GetString() ?? "" : "";
    var senderUsername = req.TryGetProperty("senderUsername", out var su) ? su.GetString() ?? "" : "";
    var senderAddress = req.TryGetProperty("senderAddress", out var sa) ? sa.GetString() ?? "" : "";
    var trustToken = req.TryGetProperty("trustToken", out var tt) ? tt.GetString() : null;

    if (!string.IsNullOrWhiteSpace(senderCode))
    {
        var friend = friends.ProcessTrustUpgradeAccepted(senderCode, senderUsername, senderAddress, trustToken);
        if (friend != null)
        {
            logger.LogInfo($"[FRIENDS] Remote peer {friend.Username} ({friend.FriendCode}) accepted trust upgrade! Full song sync enabled.");
        }
    }

    return Results.Ok(new { success = true });
});

// Direct P2P Lobby Ready-Up endpoint
app.MapPost("/api/lobby/ready", async (HttpContext context, SignalingRelayService signalingRelay, SyncLogger logger) =>
{
    using var reader = new StreamReader(context.Request.Body);
    var body = await reader.ReadToEndAsync();
    var req = JsonSerializer.Deserialize<JsonElement>(body);

    var senderCode = req.TryGetProperty("senderCode", out var sc) ? sc.GetString() ?? "" : "";
    var isReady = req.TryGetProperty("isReady", out var ir) && ir.GetBoolean();

    if (string.IsNullOrWhiteSpace(senderCode) || signalingRelay.DirectReady is not { } receive)
        return Results.BadRequest();
    if (req.TryGetProperty("toCode", out var to) &&
        SignalingRelayService.NormalizeCode(to.GetString() ?? "") != SignalingRelayService.NormalizeCode(AppConfig.Current.FriendCode))
        return Results.Conflict();
    long stamp = req.TryGetProperty("readyStamp", out var rs) && rs.TryGetInt64(out var n) ? n : 0;
    if (!await receive(SignalingRelayService.NormalizeCode(senderCode), isReady, stamp))
        return Results.Conflict();
    logger.LogInfo($"[LOBBY] Received direct ready-state: {isReady}");
    return Results.Ok(new { success = true });
});

// Direct P2P Party Roulette Roll endpoint
app.MapPost("/api/lobby/roulette-roll", async (HttpContext context, SignalingRelayService signalingRelay, SyncLogger logger) =>
{
    using var reader = new StreamReader(context.Request.Body);
    var body = await reader.ReadToEndAsync();
    var req = JsonSerializer.Deserialize<JsonElement>(body);

    var senderCode = req.TryGetProperty("senderCode", out var sc) ? sc.GetString() ?? "" : "";
    var seed = req.TryGetProperty("seed", out var sp) ? sp.GetInt32() : 0;
    var songIds = new List<string>();
    if (req.TryGetProperty("songIds", out var sa) && sa.ValueKind == JsonValueKind.Array)
    {
        foreach (var item in sa.EnumerateArray())
        {
            var sId = item.GetString();
            if (!string.IsNullOrWhiteSpace(sId)) songIds.Add(sId);
        }
    }

    if (!string.IsNullOrWhiteSpace(senderCode))
    {
        signalingRelay.TriggerPeerRouletteRoll(senderCode, seed, songIds);
        logger.LogInfo($"[LOBBY] Peer {senderCode} sent direct roulette-roll with {songIds.Count} songs (seed {seed})");
    }

    return Results.Ok(new { success = true });
});

// Direct P2P Lobby Hype SFX endpoint
app.MapPost("/api/lobby/hype-sfx", async (HttpContext context, SyncLogger logger) =>
{
    var type = context.Request.Query["type"].ToString();
    if (string.IsNullOrWhiteSpace(type) && context.Request.HasJsonContentType())
    {
        try
        {
            using var reader = new StreamReader(context.Request.Body);
            var body = await reader.ReadToEndAsync();
            var req = JsonSerializer.Deserialize<JsonElement>(body);
            if (req.TryGetProperty("type", out var tp)) type = tp.GetString() ?? "";
            else if (req.TryGetProperty("sfxType", out var stp)) type = stp.GetString() ?? "";
        }
        catch { }
    }
    if (string.IsNullOrWhiteSpace(type)) type = "airhorn";

    logger.LogInfo($"[LOBBY] Direct P2P hype SFX received: '{type}'");
    AudioWaveformAndSfxService.PlayHypeSound(type);
    return Results.Ok(new { success = true, sfx = type });
});

// Direct P2P Lobby "Ask to Play Together" Invite endpoint
app.MapPost("/api/lobby/play-invite", async (HttpContext context, SignalingRelayService signaling, SyncLogger logger) =>
{
    using var reader = new StreamReader(context.Request.Body);
    var body = await reader.ReadToEndAsync();
    var req = JsonSerializer.Deserialize<JsonElement>(body);

    var senderCode = req.TryGetProperty("senderCode", out var sc) ? sc.GetString() ?? "" : "";
    var senderUsername = req.TryGetProperty("senderUsername", out var su) ? su.GetString() ?? "Player" : "Player";
    var senderAddress = req.TryGetProperty("senderAddress", out var sa) ? sa.GetString() ?? "" : "";

    logger.LogInfo($"[LOBBY] Received direct 'ROCK OUT' play invite from {senderUsername} ({senderCode})");
    signaling.TriggerPlayInvite(senderCode, senderUsername, senderAddress);
    return Results.Ok(new { success = true, message = $"{senderUsername} invite received." });
});

// P2P Handshake: Remote peer calls this endpoint when they accept our friend request
app.MapPost("/api/friends/accept", async (HttpContext context, FriendService friends, SyncLogger logger) =>
{
    using var reader = new StreamReader(context.Request.Body);
    var body = await reader.ReadToEndAsync();
    var req = JsonSerializer.Deserialize<JsonElement>(body);

    var senderCode = req.TryGetProperty("senderCode", out var sc) ? sc.GetString() ?? "" : "";
    var senderUsername = req.TryGetProperty("senderUsername", out var su) ? su.GetString() ?? "" : "";
    var senderAddress = req.TryGetProperty("senderAddress", out var sa) ? sa.GetString() ?? "" : "";
    var trustToken = req.TryGetProperty("trustToken", out var tt) ? tt.GetString() : null;
    var isTrusted = req.TryGetProperty("isTrusted", out var it) && it.GetBoolean();

    if (!string.IsNullOrWhiteSpace(senderCode))
    {
        var friend = friends.ProcessPeerAcceptedRequest(senderCode, senderUsername, senderAddress, trustToken, isTrusted);
        if (friend != null) logger.LogInfo($"[FRIENDS] Friend request accepted. Trusted={friend.IsTrusted}.");
    }

    return Results.Ok(new { success = true });
});

app.MapPost("/api/friends/accept-request", async (HttpContext context, FriendService friends, IHttpClientFactory clientFactory, SyncLogger logger) =>
{
    using var reader = new StreamReader(context.Request.Body);
    var body = await reader.ReadToEndAsync();
    var req = JsonSerializer.Deserialize<JsonElement>(body);
    var idOrCode = req.TryGetProperty("id", out var i) ? i.GetString() ?? "" : (req.TryGetProperty("friendCode", out var c) ? c.GetString() ?? "" : "");
    var asTrusted = req.TryGetProperty("asTrusted", out var at) && at.GetBoolean();

    var client = clientFactory.CreateClient();
    var added = await friends.AcceptFriendRequestAsync(idOrCode, asTrusted, client);
    if (added != null)
    {
        AppConfig.IncrementUsage("friend");
        logger.LogInfo($"[FRIENDS] Accepted friend request for {added.Username} ({added.FriendCode}) [Trusted: {added.IsTrusted}]");
        return Results.Ok(new { success = true, friend = added });
    }
    return Results.NotFound(new { error = "Friend request not found." });
});

app.MapPost("/api/friends/decline-request", async (HttpContext context, FriendService friends, SyncLogger logger) =>
{
    using var reader = new StreamReader(context.Request.Body);
    var body = await reader.ReadToEndAsync();
    var req = JsonSerializer.Deserialize<JsonElement>(body);
    var idOrCode = req.TryGetProperty("id", out var i) ? i.GetString() ?? "" : (req.TryGetProperty("friendCode", out var c) ? c.GetString() ?? "" : "");

    var ok = friends.DeclineFriendRequest(idOrCode);
    logger.LogInfo($"[FRIENDS] Declined friend request for {idOrCode}");
    return Results.Ok(new { success = ok });
});

app.MapPost("/api/friends/cancel-request", async (HttpContext context, FriendService friends, SyncLogger logger) =>
{
    using var reader = new StreamReader(context.Request.Body);
    var body = await reader.ReadToEndAsync();
    var req = JsonSerializer.Deserialize<JsonElement>(body);
    var idOrCode = req.TryGetProperty("id", out var i) ? i.GetString() ?? "" : (req.TryGetProperty("friendCode", out var c) ? c.GetString() ?? "" : "");

    var ok = friends.CancelOutgoingRequest(idOrCode);
    logger.LogInfo($"[FRIENDS] Canceled outgoing friend request for {idOrCode}");
    return Results.Ok(new { success = ok });
});

app.MapGet("/api/friends/check-status", (string? code, FriendService friends) =>
{
    var cleanCode = code?.Trim().ToUpperInvariant() ?? "";
    if (!cleanCode.StartsWith("GH3-")) cleanCode = "GH3-" + cleanCode;

    var friend = AppConfig.Current.Friends.FirstOrDefault(f => f.FriendCode.Equals(cleanCode, StringComparison.OrdinalIgnoreCase));
    if (friend != null)
    {
        return Results.Ok(new
        {
            isFriend = true,
            isTrusted = friend.IsTrusted,
            trustToken = friend.IsTrusted ? friend.TrustToken : "",
            username = friends.Profile.Username
        });
    }

    return Results.Ok(new
    {
        isFriend = false,
        isTrusted = false,
        trustToken = "",
        username = friends.Profile.Username
    });
});

app.MapPost("/api/friends/add", async (HttpContext context, FriendService friends, SyncLogger logger) =>
{
    using var reader = new StreamReader(context.Request.Body);
    var body = await reader.ReadToEndAsync();
    var req = JsonSerializer.Deserialize<JsonElement>(body);
    
    var code = req.GetProperty("friendCode").GetString() ?? "";
    var nickname = req.TryGetProperty("username", out var u) ? u.GetString() : null;
    var address = req.TryGetProperty("address", out var a) ? a.GetString() : null;

    if (string.IsNullOrWhiteSpace(code))
        return Results.BadRequest(new { error = "Friend Code (GH3-XXXX-XXXX) is required." });

    var friend = friends.AddFriendByCode(code, nickname, address);
    AppConfig.IncrementUsage("friend");
    logger.LogInfo($"[FRIENDS] Added/updated friend: {friend.Username} ({friend.FriendCode})");
    return Results.Ok(friend);
});

app.MapPost("/api/friends/update-address", async (HttpContext context, SyncLogger logger) =>
{
    using var reader = new StreamReader(context.Request.Body);
    var body = await reader.ReadToEndAsync();
    var req = JsonSerializer.Deserialize<JsonElement>(body);
    var code = req.GetProperty("friendCode").GetString() ?? "";
    var address = req.GetProperty("address").GetString() ?? "";

    AppConfig.UpdateFriendAddress(code, address);
    logger.LogInfo($"[FRIENDS] Updated address for {code} to: {address}");
    return Results.Ok(new { success = true, friendCode = code, address });
});

app.MapGet("/api/friends/auto-resolve", async (string friendCode, IHttpClientFactory clientFactory, SyncLogger logger) =>
{
    var cleanCode = friendCode?.Trim() ?? "";
    var friend = AppConfig.Current.Friends.FirstOrDefault(f => f.FriendCode.Equals(cleanCode, StringComparison.OrdinalIgnoreCase));

    if (friend == null)
        return Results.NotFound(new { error = "Friend not found in your friends list." });

    // STRICT SECURITY POLICY: Automatic IP sharing is restricted to Trusted Friends only!
    if (!friend.IsTrusted)
    {
        return Results.BadRequest(new { 
            error = "Security Restriction: Automatic IP sharing is only permitted for Trusted Friends. Regular friends must exchange IP addresses manually for privacy and security." 
        });
    }

    // Special test loopback: If testing on same PC with local friend code
    if (cleanCode.Equals(AppConfig.Current.FriendCode, StringComparison.OrdinalIgnoreCase))
    {
        var localSelf = $"http://127.0.0.1:{port}";
        friend.LastAddress = localSelf;
        AppConfig.Save();
        return Results.Ok(new { success = true, address = localSelf, username = friend.Username, source = "LoopbackTest", isOnline = true });
    }

    // 1. Query Central Admin Hub for latest live IP first
    try
    {
        var client = clientFactory.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(2);
        var hubUrl = $"{AppConfig.Current.AdminHubUrl.TrimEnd('/')}/api/admin/resolve-friend?targetCode={Uri.EscapeDataString(cleanCode)}";
        var resp = await client.GetAsync(hubUrl);
        if (resp.IsSuccessStatusCode)
        {
            var data = await resp.Content.ReadFromJsonAsync<JsonElement>();
            if (data.TryGetProperty("found", out var found) && found.GetBoolean())
            {
                var addr = data.GetProperty("address").GetString() ?? "";
                if (!string.IsNullOrEmpty(addr))
                {
                    friend.LastAddress = addr;
                    AppConfig.Save();
                    logger.LogInfo($"[AUTO-RESOLVE] Automatically resolved live IP for Trusted Friend '{friend.Username}' via Hub -> {addr}");
                    return Results.Ok(new { success = true, address = addr, username = friend.Username, source = "AdminHub", isOnline = true });
                }
            }
        }
    }
    catch (Exception ex)
    {
        logger.LogDebug($"[AUTO-RESOLVE] Hub lookup note: {ex.Message}");
    }

    // 2. If LAN discovery or prior session recorded a valid address, return it
    if (!string.IsNullOrEmpty(friend.LastAddress))
    {
        return Results.Ok(new { success = true, address = friend.LastAddress, username = friend.Username, source = "Saved/LAN", isOnline = true });
    }

    return Results.Ok(new { success = false, error = "Friend is currently offline or unreachable. When they open GH3-Sync, their address will automatically link here." });
});

app.MapPost("/api/friends/toggle-trust", async (HttpContext context, FriendService friends, SyncLogger logger) =>
{
    using var reader = new StreamReader(context.Request.Body);
    var body = await reader.ReadToEndAsync();
    var req = JsonSerializer.Deserialize<JsonElement>(body);
    var code = req.GetProperty("friendCode").GetString() ?? "";
    var allow = req.GetProperty("allowTrust").GetBoolean();

    if (allow) return Results.Ok(await friends.RequestTrustUpgradeAsync(code));
    friends.ToggleTrust(code, false);
    logger.LogInfo($"[FRIENDS] Trust status for {code} toggled to: {allow}");
    return Results.Ok(new { success = true });
});

app.MapPost("/api/friends/remove", async (HttpContext context, FriendService friends, IHttpClientFactory clientFactory, SyncLogger logger) =>
{
    using var reader = new StreamReader(context.Request.Body);
    var body = await reader.ReadToEndAsync();
    var req = JsonSerializer.Deserialize<JsonElement>(body);
    var code = req.GetProperty("friendCode").GetString() ?? "";

    await friends.RemoveFriendAsync(code, clientFactory.CreateClient());
    logger.LogInfo($"[FRIENDS] Symmetrically removed friend: {code}");
    return Results.Ok(new { success = true });
});

app.MapPost("/api/friends/unfriend", async (HttpContext context, FriendService friends, SignalingRelayService signaling, SyncLogger logger) =>
{
    using var reader = new StreamReader(context.Request.Body);
    var body = await reader.ReadToEndAsync();
    var req = JsonSerializer.Deserialize<JsonElement>(body);
    var senderCode = req.TryGetProperty("senderCode", out var sc) ? sc.GetString() ?? "" : "";
    if (!string.IsNullOrWhiteSpace(senderCode))
    {
        friends.ReceiveUnfriend(senderCode);
        signaling.TriggerPeerReadyChanged(senderCode, false);
        logger.LogInfo($"[FRIENDS] Received live unfriend revocation from {senderCode} — removed mutually.");
    }
    return Results.Ok(new { success = true });
});

// ==================== FEEDBACK / "NOT WORKING" APIs ====================
app.MapPost("/api/feedback", async (HttpContext context, IHttpClientFactory clientFactory, Gh3Service gh3, SyncLogger logger) =>
{
    using var reader = new StreamReader(context.Request.Body);
    var body = await reader.ReadToEndAsync();
    var req = JsonSerializer.Deserialize<JsonElement>(body);

    var page = req.TryGetProperty("page", out var p) ? p.GetString() : "General";
    var category = req.TryGetProperty("category", out var c) ? c.GetString() : "Not Working";
    var message = req.TryGetProperty("message", out var m) ? m.GetString() : "";

    var compat = gh3.VerifyGamePath(gh3.GamePath);

    var item = new FeedbackItem
    {
        Page = page ?? "General",
        Category = category ?? "Not Working",
        Message = message ?? "",
        UserFriendCode = AppConfig.Current.FriendCode,
        Username = AppConfig.Current.Username,
        IsBetterGh3 = compat.IsBetterGh3,
        CreatedAt = DateTime.UtcNow,
        Status = "Open"
    };

    AppConfig.SaveFeedback(item);
    logger.LogInfo($"[FEEDBACK] Recorded user report on [{item.Page}]: {item.Category}");

    // Asynchronously forward to Admin Hub if available
    _ = Task.Run(async () =>
    {
        try
        {
            var client = clientFactory.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(3);
            var hubUrl = $"{AppConfig.Current.AdminHubUrl.TrimEnd('/')}/api/admin/feedback/submit";
            await client.PostAsJsonAsync(hubUrl, item);
        }
        catch { }
    });

    return Results.Ok(new { success = true, feedbackId = item.Id });
});

app.MapGet("/api/feedback", () => Results.Ok(AppConfig.GetFeedback()));

// ==================== P2P CHALLENGE-RESPONSE & SYNC APIs ====================
app.MapGet("/api/auth/challenge", (HttpContext context, SecurityService sec) =>
{
    var (remoteIp, _) = ResolveClientIdentity(context);
    var nonce = sec.IssueAuthChallenge(remoteIp);
    return Results.Ok(new { nonce, expiresInSeconds = 90 });
});

app.MapGet("/api/manifest", (HttpContext context, Gh3Service gh3, SyncLogger logger, SecurityService sec, FriendService friends) =>
{
    if (!IsAuthorized(context, sec, friends, logger))
        return Results.Unauthorized();

    logger.LogDebug("Serving authenticated & ECDSA-signed manifest request to peer.");
    logger.PulsePeerActivity("Peer connected & checking library");
    var manifestJson = JsonSerializer.SerializeToUtf8Bytes(gh3.GenerateManifest());
    context.Response.Headers["X-GH3-Host-PubKey"] = sec.HostPublicKeyBase64;
    context.Response.Headers["X-GH3-Host-Fingerprint"] = sec.HostPublicKeyFingerprint;
    context.Response.Headers["X-GH3-Host-Signature"] = sec.SignManifestBytes(manifestJson);
    return Results.Bytes(manifestJson, "application/json; charset=utf-8");
});

app.MapGet("/api/download/{songId}", async (HttpContext context, string songId, Gh3Service gh3, SyncLogger logger, SecurityService sec, FriendService friends) =>
{
    if (!TryAuthorize(context, sec, friends, logger, out var sharedSecret, out var isTrustedFriend))
        return Results.Unauthorized();

    var (peerIp, isExternalPeer) = ResolveClientIdentity(context);
    if (isExternalPeer && AppConfig.Current.RequireHostDownloadApproval)
    {
        var matchSong = gh3.GetInstalledCustomSongs().FirstOrDefault(s => s.SongId.Equals(songId, StringComparison.OrdinalIgnoreCase));
        bool approved = await sec.RequestDownloadApprovalAsync(peerIp, songId, matchSong?.Title ?? songId, matchSong?.TotalSizeBytes ?? 0, logger);
        if (!approved)
            return Results.Json(new { error = "Download request was declined by the host." }, statusCode: StatusCodes.Status403Forbidden);
    }

    bool acquired = await sec.DownloadConcurrencyGuard.WaitAsync(TimeSpan.FromSeconds(30));
    if (!acquired)
        return Results.Json(new { error = "Server busy handling concurrent song transfers. Please retry shortly." }, statusCode: StatusCodes.Status429TooManyRequests);

    try
    {
        logger.LogInfo($"Serving encrypted song package for: {songId}");
        logger.PulsePeerActivity($"Sharing {songId}");
        var packageBytes = gh3.PackageSong(songId);
        var encryptedBytes = sec.EncryptPayload(packageBytes, sharedSecret);
        return Results.File(encryptedBytes, "application/octet-stream", $"{songId}.gh3enc");
    }
    catch (FileNotFoundException ex)
    {
        logger.LogWarn($"Song {songId} requested but not found: {ex.Message}");
        return Results.NotFound(new { error = $"Song {songId} not found." });
    }
    catch (Exception ex)
    {
        logger.LogError($"Error packaging song {songId}", ex);
        return Results.BadRequest(new { error = ex.Message });
    }
    finally
    {
        sec.DownloadConcurrencyGuard.Release();
    }
});

app.MapGet("/api/download-customs-pak", (HttpContext context, Gh3Service gh3, SyncLogger logger, SecurityService sec, FriendService friends) =>
{
    if (!TryAuthorize(context, sec, friends, logger, out var sharedSecret, out var isTrustedFriend))
        return Results.Unauthorized();

    if (!isTrustedFriend)
    {
        logger.LogWarn("[SECURITY] Blocked untrusted PIN request for customs.pak.xen (Trusted Friend Token required).");
        return Results.Json(
            new { error = "An accepted friendship or active invite is required for songlist sync." },
            statusCode: StatusCodes.Status403Forbidden);
    }

    if (!File.Exists(gh3.CustomsPakPath))
        return Results.NotFound(new { error = "customs.pak.xen not found." });

    logger.LogInfo("Serving encrypted customs.pak.xen to trusted peer.");
    var rawBytes = File.ReadAllBytes(gh3.CustomsPakPath);
    var encryptedBytes = sec.EncryptPayload(rawBytes, sharedSecret);
    return Results.File(encryptedBytes, "application/octet-stream", "customs.pak.xen.gh3enc");
});

app.MapPost("/api/peer/compare", async (HttpContext context, IHttpClientFactory clientFactory, Gh3Service gh3, FriendService friends, SecurityService sec, SyncLogger logger) =>
{
    using var reader = new StreamReader(context.Request.Body);
    var body = await reader.ReadToEndAsync();
    var req = JsonSerializer.Deserialize<JsonElement>(body);

    if (!req.TryGetProperty("remoteUrl", out var remoteUrlProp))
        return Results.BadRequest(new { error = "remoteUrl is required." });

    var inputUrl = remoteUrlProp.GetString()?.Trim();
    if (string.IsNullOrEmpty(inputUrl))
        return Results.BadRequest(new { error = "remoteUrl cannot be empty." });

    var friendCodeHint = req.TryGetProperty("friendCode", out var fcP) ? fcP.GetString() : null;
    string? pin = null;
    string? token = null;
    string baseUrl = inputUrl;
    if (!inputUrl.StartsWith("relay://", StringComparison.OrdinalIgnoreCase))
    {
        var uri = new Uri(inputUrl);
        var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
        if (!string.IsNullOrEmpty(query["pin"])) pin = query["pin"];
        if (!string.IsNullOrEmpty(query["token"])) token = query["token"];
        baseUrl = $"{uri.Scheme}://{uri.Authority}";
    }

    try
    {
        var (resolvedTarget, latencyMs, transport) = await friends.RaceBestEndpointAsync(friendCodeHint, baseUrl, customClient: clientFactory.CreateClient());
        var target = resolvedTarget ?? baseUrl;
        logger.LogInfo($"Initiating Challenge-HMAC library comparison with peer at: {target} ({transport}, {latencyMs}ms)");

        var secret = !string.IsNullOrEmpty(token) ? token : pin;
        var res = await friends.ExecuteAuthenticatedPeerRequestAsync(
            target, HttpMethod.Get, "/api/manifest", sec, secret, friendCodeHint, customClient: clientFactory.CreateClient());

        if (!res.Ok)
        {
            if (res.StatusCode == 401 || res.StatusCode == 403)
                return Results.BadRequest(new { error = "Unauthorized: Invalid PIN, Revoked Friendship, or Trust Token." });
            return Results.BadRequest(new { error = $"Peer request failed (HTTP {res.StatusCode}): {res.Error}" });
        }

        var remoteManifest = JsonSerializer.Deserialize<LibraryManifest>(res.Body, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        if (remoteManifest == null)
            return Results.BadRequest(new { error = "Remote peer returned empty manifest." });

        var myManifest = gh3.GenerateManifest();
        var diff = new LibraryDiff();

        var localSongs = myManifest.Songs;
        var localMap = localSongs.ToDictionary(s => s.SongId, StringComparer.OrdinalIgnoreCase);

        foreach (var remoteSong in remoteManifest.Songs)
        {
            // Fingerprint / Title+Artist duplicate checks
            var matchByFingerprint = !string.IsNullOrEmpty(remoteSong.OnogamiFingerprint)
                ? localSongs.FirstOrDefault(s => s.OnogamiFingerprint == remoteSong.OnogamiFingerprint)
                : null;
            var matchByTitleArtist = localSongs.FirstOrDefault(s =>
                s.Title.Equals(remoteSong.Title, StringComparison.OrdinalIgnoreCase) &&
                s.Artist.Equals(remoteSong.Artist, StringComparison.OrdinalIgnoreCase));

            if (localMap.TryGetValue(remoteSong.SongId, out var localSong))
            {
                if (localSong.PakHash == remoteSong.PakHash)
                {
                    diff.InSync.Add(localSong);
                }
                else
                {
                    remoteSong.IsDuplicate = true;
                    remoteSong.DuplicateReason = $"Duplicate ID detected: Already installed locally ({localSong.SongId})";
                    diff.MissingLocally.Add(remoteSong);
                }
            }
            else if (matchByFingerprint != null)
            {
                remoteSong.IsDuplicate = true;
                remoteSong.DuplicateReason = $"ONOGAMI Fingerprint match: Already owned as '{matchByFingerprint.Title}'";
                diff.MissingLocally.Add(remoteSong);
            }
            else if (matchByTitleArtist != null)
            {
                remoteSong.IsDuplicate = true;
                remoteSong.DuplicateReason = $"Duplicate song match: '{matchByTitleArtist.Title}' by '{matchByTitleArtist.Artist}' already installed";
                diff.MissingLocally.Add(remoteSong);
            }
            else
            {
                diff.MissingLocally.Add(remoteSong);
            }
        }

        foreach (var localSong in myManifest.Songs)
        {
            if (!remoteManifest.Songs.Any(s => s.SongId.Equals(localSong.SongId, StringComparison.OrdinalIgnoreCase)))
                diff.MissingOnRemote.Add(localSong);
        }

        diff.CustomsPakMatches = (myManifest.CustomsPakHash == remoteManifest.CustomsPakHash);
        logger.LogInfo($"Comparison completed: {diff.InSync.Count} in sync, {diff.MissingLocally.Count} missing locally ({diff.MissingLocally.Count(s => s.IsDuplicate)} duplicate/owned), {diff.MissingOnRemote.Count} missing on remote.");

        return Results.Ok(diff);
    }
    catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
    {
        logger.LogWarn("[SECURITY] Authentication failed with peer: Invalid PIN or Trust Token.");
        return Results.BadRequest(new { error = "Unauthorized: Invalid PIN or Revoked Trust Token." });
    }
    catch (Exception ex)
    {
        logger.LogError($"Comparison with {inputUrl} failed", ex);
        return Results.BadRequest(new { error = $"Connection failed: {ex.Message}" });
    }
});

// SELECTIVE or FULL SYNC
app.MapPost("/api/peer/sync-all", async (HttpContext context, IHttpClientFactory clientFactory, Gh3Service gh3, FriendService friends, SyncLogger logger, SecurityService sec, SaveManager saves) =>
{
    using var reader = new StreamReader(context.Request.Body);
    var body = await reader.ReadToEndAsync();
    var req = JsonSerializer.Deserialize<JsonElement>(body);

    if (!req.TryGetProperty("remoteUrl", out var remoteUrlProp))
        return Results.BadRequest(new { error = "remoteUrl is required." });

    var inputUrl = remoteUrlProp.GetString()?.Trim();
    if (string.IsNullOrEmpty(inputUrl))
        return Results.BadRequest(new { error = "remoteUrl cannot be empty." });

    var friendCodeHint = req.TryGetProperty("friendCode", out var fcP) ? fcP.GetString() : null;

    // Optional list of specific song IDs chosen by user
    List<string>? selectedSongIds = null;
    if (req.TryGetProperty("selectedSongIds", out var idsProp) && idsProp.ValueKind == JsonValueKind.Array)
    {
        selectedSongIds = idsProp.EnumerateArray().Select(x => x.GetString()).Where(x => !string.IsNullOrEmpty(x)).ToList()!;
    }

    string? pin = null;
    string? token = null;
    string baseUrl = inputUrl;
    if (!inputUrl.StartsWith("relay://", StringComparison.OrdinalIgnoreCase))
    {
        var uri = new Uri(inputUrl);
        var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
        if (!string.IsNullOrEmpty(query["pin"])) pin = query["pin"];
        if (!string.IsNullOrEmpty(query["token"])) token = query["token"];
        baseUrl = $"{uri.Scheme}://{uri.Authority}";
    }

    try
    {
        // Automatically safeguard career saves before sync!
        try
        {
            saves.BackupCurrentSaves("Automated safety backup before P2P sync");
        }
        catch (Exception ex)
        {
            logger.LogWarn($"Save backup warning: {ex.Message}");
        }

        var (resolvedTarget, _, transport) = await friends.RaceBestEndpointAsync(friendCodeHint, baseUrl, customClient: clientFactory.CreateClient());
        var target = resolvedTarget ?? baseUrl;
        logger.LogInfo($"Starting Challenge-HMAC song synchronization from: {target} ({transport})");

        var explicitSecret = !string.IsNullOrEmpty(token) ? token : pin;
        var manifestRes = await friends.ExecuteAuthenticatedPeerRequestAsync(
            target, HttpMethod.Get, "/api/manifest", sec, explicitSecret, friendCodeHint, customClient: clientFactory.CreateClient());
        if (!manifestRes.Ok)
            throw new InvalidOperationException($"Manifest auth/fetch failed (HTTP {manifestRes.StatusCode}).");

        var remoteManifest = JsonSerializer.Deserialize<LibraryManifest>(manifestRes.Body, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        if (remoteManifest == null) throw new InvalidOperationException("Could not parse remote manifest.");

        var sharedSecret = !string.IsNullOrEmpty(manifestRes.UsedSecret) ? manifestRes.UsedSecret : sec.PairingPin;
        var localManifest = gh3.GenerateManifest();
        var localSongIds = localManifest.Songs.Select(s => s.SongId).ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Filter by user selection or all missing
        var targetSongs = remoteManifest.Songs.Where(s => !localSongIds.Contains(s.SongId));
        if (selectedSongIds != null && selectedSongIds.Count > 0)
        {
            var selectSet = new HashSet<string>(selectedSongIds, StringComparer.OrdinalIgnoreCase);
            targetSongs = targetSongs.Where(s => selectSet.Contains(s.SongId));
        }
        var missingSongs = targetSongs.ToList();

        int totalToSync = missingSongs.Count;
        int installedCount = 0;

        for (int i = 0; i < missingSongs.Count; i++)
        {
            var song = missingSongs[i];
            int percent = (int)(((i + 0.1f) / Math.Max(1, totalToSync)) * 90);

            logger.SetStatus(SyncState.Syncing, $"Syncing ({i + 1}/{totalToSync})", song.Title, percent);

            var dlRes = await friends.ExecuteAuthenticatedPeerRequestAsync(
                target, HttpMethod.Get, $"/api/download/{Uri.EscapeDataString(song.SongId)}", sec, sharedSecret, friendCodeHint, customClient: clientFactory.CreateClient());
            if (!dlRes.Ok) throw new InvalidOperationException($"Download of '{song.Title}' failed (HTTP {dlRes.StatusCode}).");

            var zipBytes = sec.DecryptPayload(dlRes.Body, !string.IsNullOrEmpty(dlRes.UsedSecret) ? dlRes.UsedSecret : sharedSecret);
            if (!AppConfig.Current.DirectInstallToGame)
                throw new InvalidOperationException("Enable direct installation for temporary lobby sync.");
            tempSessionService.InstallTemporarySong(target, song,
                () => gh3.InstallSongPackage(zipBytes, logger, song.PakHash, song.FsbHash, mergeIntoCustomsPak: true));
            installedCount++;
        }

        // Only pull full customs.pak.xen if recipient does not have one yet; otherwise individual songs were merged cleanly!
        if (!File.Exists(gh3.CustomsPakPath))
        {
            logger.SetStatus(SyncState.Syncing, "Finalizing Setlist", "customs.pak.xen", 95);
            try
            {
                var cpRes = await friends.ExecuteAuthenticatedPeerRequestAsync(
                    target, HttpMethod.Get, "/api/download-customs-pak", sec, sharedSecret, friendCodeHint, customClient: clientFactory.CreateClient());
                if (cpRes.Ok)
                {
                    var customsPakBytes = sec.DecryptPayload(cpRes.Body, !string.IsNullOrEmpty(cpRes.UsedSecret) ? cpRes.UsedSecret : sharedSecret);
                    gh3.BackupAndDeployCustomsPak(customsPakBytes);
                    logger.LogInfo("customs.pak.xen verified and deployed successfully.");
                }
            }
            catch (Exception ex)
            {
                logger.LogWarn($"Failed to sync customs.pak.xen: {ex.Message}");
            }
        }

        AppConfig.IncrementUsage("sync");
        logger.SetStatus(SyncState.Success, "Sync Succeeded!", $"{installedCount} Songs Ready", 100);

        _ = Task.Run(async () =>
        {
            await Task.Delay(8000);
            var updated = gh3.GetInstalledCustomSongs();
            logger.SetStatus(SyncState.Ready, "GH3-Sync Active", $"{updated.Count} Customs In Sync");
        });

        return Results.Ok(new { success = true, installedCount });
    }
    catch (Exception ex)
    {
        logger.SetStatus(SyncState.Failed, "Sync Failed", ex.Message, 0);
        logger.LogError("Song synchronization failed", ex);
        return Results.BadRequest(new { error = $"Sync failed: {ex.Message}" });
    }
});

// DIRECT SONG DOWNLOAD FROM CONNECTED USER (Multi-Path Challenge-HMAC + Built-In Relay)
app.MapGet("/api/peer/download-file", async (string remoteUrl, string songId, string? friendCode, IHttpClientFactory clientFactory, FriendService friends, SyncLogger logger, SecurityService sec) =>
{
    var cleanUrl = remoteUrl?.Trim() ?? "";
    var cleanSongId = songId?.Trim() ?? "";

    if (string.IsNullOrEmpty(cleanUrl) || string.IsNullOrEmpty(cleanSongId))
        return Results.BadRequest(new { error = "remoteUrl and songId are required." });

    string? pin = null;
    string? token = null;
    var baseUrl = cleanUrl;
    if (!cleanUrl.StartsWith("relay://", StringComparison.OrdinalIgnoreCase))
    {
        var uri = new Uri(cleanUrl);
        var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
        if (!string.IsNullOrEmpty(query["pin"])) pin = query["pin"];
        if (!string.IsNullOrEmpty(query["token"])) token = query["token"];
        baseUrl = $"{uri.Scheme}://{uri.Authority}";
    }

    try
    {
        var (resolvedTarget, _, transport) = await friends.RaceBestEndpointAsync(friendCode, baseUrl, customClient: clientFactory.CreateClient());
        var target = resolvedTarget ?? baseUrl;
        logger.LogInfo($"Downloading song package '{cleanSongId}' from connected user at: {target} ({transport})");

        var explicitSecret = !string.IsNullOrEmpty(token) ? token : pin;
        var dlRes = await friends.ExecuteAuthenticatedPeerRequestAsync(
            target, HttpMethod.Get, $"/api/download/{Uri.EscapeDataString(cleanSongId)}", sec, explicitSecret, friendCode, customClient: clientFactory.CreateClient());
        if (!dlRes.Ok)
            return Results.BadRequest(new { error = $"Peer download failed (HTTP {dlRes.StatusCode}): {dlRes.Error}" });

        var sharedSecret = !string.IsNullOrEmpty(dlRes.UsedSecret) ? dlRes.UsedSecret : (!string.IsNullOrEmpty(explicitSecret) ? explicitSecret : sec.PairingPin);
        var zipBytes = sec.DecryptPayload(dlRes.Body, sharedSecret);

        logger.LogInfo($"Successfully downloaded '{cleanSongId}' ({zipBytes.Length:N0} bytes) from connected user.");
        return Results.File(zipBytes, "application/zip", $"{cleanSongId}.gh3song");
    }
    catch (Exception ex)
    {
        logger.LogError($"Error downloading song '{cleanSongId}' from connected user", ex);
        return Results.BadRequest(new { error = $"Could not download song from connected user: {ex.Message}" });
    }
});

// ==================== ONOGAMI SONG CREATOR & AI AUDIO ====================
app.MapGet("/api/demucs/status", (DemucsService demucs) =>
{
    return Results.Ok(demucs.GetStatus());
});

app.MapPost("/api/audio/detect-bpm", async (HttpRequest request, AudioAnalysisService analyzer) =>
{
    if (!request.HasFormContentType)
        return Results.BadRequest(new { error = "Form-data required with audio file." });

    var form = await request.ReadFormAsync();
    var audio = form.Files.GetFile("audioFile");
    if (audio == null || audio.Length == 0)
        return Results.BadRequest(new { error = "Audio file required." });

    var tempPath = Path.Combine(Path.GetTempPath(), $"bpm_check_{Guid.NewGuid():N}.mp3");
    try
    {
        using (var fs = File.Create(tempPath))
        {
            await audio.CopyToAsync(fs);
        }
        var analysis = analyzer.AnalyzeAudio(tempPath);
        return Results.Ok(new
        {
            success = analysis.Success,
            bpm = analysis.Bpm,
            downbeatMs = analysis.DownbeatOffsetMs,
            message = analysis.Message,
            onsetsCount = analysis.OnsetTimestampsSeconds.Count
        });
    }
    finally
    {
        if (File.Exists(tempPath)) File.Delete(tempPath);
    }
});

app.MapPost("/api/creator/create-song", async (HttpRequest request, SongCreatorService creator, SyncLogger logger) =>
{
    if (!request.HasFormContentType)
        return Results.BadRequest(new { error = "Form-data required with audio and metadata." });

    var form = await request.ReadFormAsync();
    var autoGen = form["autoGenerateChart"].ToString() == "true";
    var autoCompile = form["autoCompile"].ToString() == "true" || (form.ContainsKey("autoCompile") ? false : AppConfig.Current.AutoCompileCreatedSongs);
    var autoDetectBpm = form["autoDetectBpm"].ToString() == "true" || !form.ContainsKey("bpm") || string.IsNullOrWhiteSpace(form["bpm"]);
    var separateStems = form["separateStems"].ToString() == "true";

    var meta = new SongCreationRequest
    {
        Title = form["title"].ToString(),
        Artist = form["artist"].ToString(),
        Album = form["album"].ToString(),
        Year = int.TryParse(form["year"], out var y) ? y : DateTime.Now.Year,
        Genre = form["genre"].ToString(),
        Charter = form["charter"].ToString(),
        DiffGuitar = int.TryParse(form["diffGuitar"], out var dg) ? dg : 4,
        DiffRhythm = int.TryParse(form["diffRhythm"], out var dr) ? dr : 3,
        PreviewStartMs = int.TryParse(form["previewStartMs"], out var ps) ? ps : 5000,
        Bpm = int.TryParse(form["bpm"], out var bpmVal) ? bpmVal : 130,
        AutoDetectBpm = autoDetectBpm,
        SeparateStemsWithDemucs = separateStems,
        AutoGenerateChart = autoGen,
        AutoCompile = autoCompile
    };

    var audioFile = form.Files.GetFile("audioFile");
    var chartFile = form.Files.GetFile("chartFile");

    if (audioFile == null || audioFile.Length == 0)
        return Results.BadRequest(new { error = "Audio file (.mp3/.wav/.ogg) is required." });

    if (!autoGen && (chartFile == null || chartFile.Length == 0))
        return Results.BadRequest(new { error = "Chart/MIDI file (.chart/.mid) is required, or choose Auto-Generate Chart." });

    using var audioMs = new MemoryStream();
    await audioFile.CopyToAsync(audioMs);

    byte[]? chartBytes = null;
    string? chartFileName = null;
    if (chartFile != null && chartFile.Length > 0)
    {
        using var chartMs = new MemoryStream();
        await chartFile.CopyToAsync(chartMs);
        chartBytes = chartMs.ToArray();
        chartFileName = chartFile.FileName;
    }

    logger.LogInfo($"[CREATOR] Creating custom song '{meta.Title}' by '{meta.Artist}' using ONOGAMI Method (AutoGenChart: {autoGen}, AutoCompile: {autoCompile})...");
    var result = await creator.CreateSongFromOnogamiMethodAsync(
        meta,
        audioMs.ToArray(),
        audioFile.FileName,
        chartBytes,
        chartFileName);

    if (result.Success)
    {
        AppConfig.IncrementUsage("creator");
        logger.LogInfo($"[CREATOR] {result.Message} Generated at: {result.ProjectDirectory}");
        return Results.Ok(result);
    }
    return Results.BadRequest(new { error = result.Message });
});

// ==================== HONEYCOMB COMPILER ====================
app.MapGet("/api/compiler/status", (HoneycombCompilerService compiler) =>
{
    return Results.Ok(compiler.GetStatusReport());
});

app.MapPost("/api/compiler/compile", async (HttpRequest request, HoneycombCompilerService compiler, Gh3Service gh3, SyncLogger logger) =>
{
    using var reader = new StreamReader(request.Body);
    var bodyStr = await reader.ReadToEndAsync();
    var req = JsonSerializer.Deserialize<JsonElement>(bodyStr);

    string ghprojPath = "";
    if (req.TryGetProperty("ghprojPath", out var p)) ghprojPath = p.GetString() ?? "";
    if (string.IsNullOrEmpty(ghprojPath) && req.TryGetProperty("songId", out var sId))
    {
        var songs = gh3.GetInstalledCustomSongs();
        var match = songs.FirstOrDefault(s => s.SongId.Equals(sId.GetString(), StringComparison.OrdinalIgnoreCase));
        if (match != null && !string.IsNullOrEmpty(match.GhprojPath))
        {
            ghprojPath = match.GhprojPath;
        }
        else if (match != null && !string.IsNullOrEmpty(match.ProjectDirectory))
        {
            var proj = Directory.GetFiles(match.ProjectDirectory, "*.ghproj").FirstOrDefault();
            if (!string.IsNullOrEmpty(proj)) ghprojPath = proj;
        }
        else
        {
            var projDir = gh3.FindProjectDirectory(sId.GetString() ?? "");
            if (!string.IsNullOrEmpty(projDir))
            {
                var proj = Directory.GetFiles(projDir, "*.ghproj").FirstOrDefault();
                if (!string.IsNullOrEmpty(proj)) ghprojPath = proj;
            }
        }
    }

    if (string.IsNullOrEmpty(ghprojPath) || !File.Exists(ghprojPath))
        return Results.BadRequest(new { error = "Valid .ghproj file path or registered project songId required." });

    logger.LogInfo($"[COMPILER] Starting Honeycomb compilation for: {Path.GetFileName(ghprojPath)}");
    var result = await compiler.CompileSongProjectAsync(ghprojPath);
    if (result.Success)
    {
        return Results.Ok(result);
    }
    return Results.BadRequest(new { error = result.Message, logs = result.Logs });
});

// ==================== DIRECT FILE IMPORT ====================
app.MapPost("/api/import-archive", async (HttpRequest request, Gh3Service gh3, SyncLogger logger, SaveManager saves) =>
{
    if (!request.HasFormContentType || request.Form.Files.Count == 0)
        return Results.BadRequest(new { error = "Upload file (.gh3pack, .gh3song, .sgh, or .zip) required." });

    var file = request.Form.Files[0];
    using var ms = new MemoryStream();
    await file.CopyToAsync(ms);

    logger.LogInfo($"[IMPORT] Importing archive '{file.FileName}' ({file.Length:N0} bytes)...");
    try
    {
        // Automated save backup before import
        try { saves.BackupCurrentSaves($"Safety backup before importing {file.FileName}"); } catch { }

        int imported = gh3.ImportArchiveFile(ms.ToArray(), file.FileName, logger);
        AppConfig.IncrementUsage("import");
        logger.LogInfo($"[IMPORT] Successfully imported {imported} songs from '{file.FileName}'.");
        return Results.Ok(new { success = true, importedCount = imported });
    }
    catch (Exception ex)
    {
        logger.LogError($"[IMPORT] Import failed for '{file.FileName}'", ex);
        return Results.BadRequest(new { error = $"Import failed: {ex.Message}" });
    }
});

// ==================== OBS STUDIO LOOPBACK-ONLY OVERLAY ====================
app.MapGet("/obs-overlay", () => Results.Content(ObsOverlayService.BuildOverlayHtml(), "text/html; charset=utf-8"));
app.MapGet("/api/obs-now-playing", () => Results.Ok(ObsOverlayService.GetSnapshot()));
app.MapGet("/api/obs-now-playing/art", () =>
{
    var art = ObsOverlayService.GetCoverArtPath();
    if (string.IsNullOrEmpty(art) || !File.Exists(art)) return Results.NotFound();
    var ct = art.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? "image/png" : "image/jpeg";
    return Results.File(File.ReadAllBytes(art), ct);
});

// ==================== LOGS & EXPORT ====================
app.MapGet("/api/logs", (SyncLogger logger) => Results.Content(logger.ReadRecentLogs(200), "text/plain"));

app.MapGet("/api/export-pack", (Gh3Service gh3, SyncLogger logger) =>
{
    logger.LogInfo("Generating full .gh3pack export...");
    var customs = gh3.GetInstalledCustomSongs();
    using var ms = new MemoryStream();
    using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, true))
    {
        foreach (var song in customs)
        {
            var songZip = gh3.PackageSong(song.SongId);
            var entry = archive.CreateEntry($"{song.SongId}.gh3song");
            using var entryStream = entry.Open();
            entryStream.Write(songZip);
        }

        if (File.Exists(gh3.CustomsPakPath))
        {
            archive.CreateEntryFromFile(gh3.CustomsPakPath, "customs.pak.xen");
        }

        var manifestJson = JsonSerializer.Serialize(gh3.GenerateManifest(), new JsonSerializerOptions { WriteIndented = true });
        var manifestEntry = archive.CreateEntry("manifest.json");
        using var writer = new StreamWriter(manifestEntry.Open());
        writer.Write(manifestJson);
    }

    AppConfig.IncrementUsage("export");
    logger.LogInfo($"Full pack generated successfully ({ms.Length:N0} bytes).");
    return Results.File(ms.ToArray(), "application/zip", "GH3_Full_Customs_Pack.gh3pack");
});

Console.WriteLine("=================================================");
Console.WriteLine($"  GH3-Sync v{UpdateService.CurrentAppVersion}");
Console.WriteLine($"  P2P Sync Listener:   http://localhost:{port}");
Console.WriteLine($"  LAN Address:         http://{GetLocalIpAddress()}:{port}");
Console.WriteLine($"  Public / NAT Address: {GetBestPublicOrLanAddress()}");
Console.WriteLine($"  Active Profile:      {friendService.Profile.Username} [{friendService.Profile.FriendCode}]");
Console.WriteLine($"  Session PIN:         {securityService.PairingPin}");
Console.WriteLine("=================================================");

if (args.Contains("--verify-features") || args.Contains("--self-test"))
{
    Console.WriteLine("=================================================");
    Console.WriteLine($"  RUNNING GH3-SYNC v{UpdateService.CurrentAppVersion} SELF-TEST SUITE");
    Console.WriteLine("=================================================");

    var savedFriendsSnapshot = JsonSerializer.Serialize(AppConfig.Current.Friends);
    var savedReqSnapshot = JsonSerializer.Serialize(AppConfig.Current.FriendRequests);
    var savedUnfriendSnapshot = JsonSerializer.Serialize(AppConfig.Current.UnfriendedTimestampsUtc);
    var savedCreatedDirsSnapshot = JsonSerializer.Serialize(AppConfig.Current.CreatedSongDirectories);
    var savedP2pOnline = AppConfig.Current.P2pOnlineEnabled;
    var savedBuiltInRelay = AppConfig.Current.UseBuiltInRelay;
    var savedWorkerUrl = AppConfig.Current.WorkerRelayUrl;

    bool friendTestPassed = false;
    bool creatorV3AndCrowdPassed = false;
    bool openSpyTestPassed = false;
    bool workerAndRelayPassed = false;
    bool authAndUnfriendLockoutPassed = false;
    bool p2pLobbyTestPassed = false;

    try
    {
        // Clean test sandbox state in memory (restored on exit)
        AppConfig.Current.P2pOnlineEnabled = true;
        AppConfig.Current.UseBuiltInRelay = true;

        // Pick an ephemeral port for local Kestrel during self-test
        await app.StartAsync();

        // ----- TEST 1: Xbox-Style Friend Requests + Lookup + Timezone EnsureUtc -----
        try
        {
            Console.WriteLine("[TEST 1] Testing Friend Requests, Timezone EnsureUtc & Lookup...");
            var testTarget = "GH3-9999-TEST";
            var recvTarget = "GH3-8888-PEER";
            AppConfig.Current.FriendRequests.RemoveAll(r => r.FriendCode == testTarget || r.FriendCode == recvTarget);
            AppConfig.Current.Friends.RemoveAll(f => f.FriendCode == recvTarget || f.FriendCode == testTarget);
            AppConfig.Current.UnfriendedTimestampsUtc?.Remove(recvTarget);
            AppConfig.Current.UnfriendedTimestampsUtc?.Remove(testTarget);

            var recvRes = friendService.ReceiveFriendRequest(recvTarget, "PeerPlayer", $"http://127.0.0.1:{port}", "test_tok", true);
            var inReq = AppConfig.Current.FriendRequests.FirstOrDefault(r => r.FriendCode == recvTarget && r.Direction == "Incoming");
            var acceptedFriend = inReq != null ? await friendService.AcceptFriendRequestAsync(recvTarget, asTrusted: true) : null;
            bool isFriend = AppConfig.Current.Friends.Any(f => f.FriendCode == recvTarget && f.IsTrusted);

            var utcTest = AppConfig.EnsureUtc(DateTime.Now);
            bool tzOk = utcTest.Kind == DateTimeKind.Utc && Math.Abs((DateTime.UtcNow - utcTest).TotalSeconds) < 5;

            AppConfig.Current.FriendRequests.RemoveAll(r => r.FriendCode == testTarget || r.FriendCode == recvTarget);
            AppConfig.Current.Friends.RemoveAll(f => f.FriendCode == recvTarget);

            friendTestPassed = recvRes.Success && inReq != null && acceptedFriend != null && isFriend && tzOk;
            Console.WriteLine(friendTestPassed
                ? "  [PASS] Friend handshake & UTC clock sync passed."
                : $"  [FAIL] recv={recvRes.Success}, acc={acceptedFriend != null}, tz={tzOk}");
        }
        catch (Exception ex) { Console.WriteLine($"  [FAIL] Test 1 exception: {ex.Message}"); }

        // ----- TEST 2: Onogami Studio v3 Mapper (Cutoff, <=18ms Tight Snap, Easy/Med Constraints, Co-Op Mirror) & Full-Song Crowd -----
        var tempSongDir = Path.Combine(Path.GetTempPath(), $"gh3_selftest_song_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempSongDir);
        try
        {
            Console.WriteLine("[TEST 2] Testing Song Creator v3 chart bounds, cutoff truncation, Co-Op mirror & full-song crowd synthesis...");
            var testWav = Path.Combine(tempSongDir, "song.wav");
            const int sr = 44100;
            const double durSec = 22.0;
            int totalSamples = (int)(sr * durSec);
            using (var fs = File.Create(testWav))
            using (var bw = new BinaryWriter(fs))
            {
                bw.Write(System.Text.Encoding.ASCII.GetBytes("RIFF"));
                bw.Write(36 + totalSamples * 4);
                bw.Write(System.Text.Encoding.ASCII.GetBytes("WAVEfmt "));
                bw.Write(16);
                bw.Write((short)1);
                bw.Write((short)2);
                bw.Write(sr);
                bw.Write(sr * 4);
                bw.Write((short)4);
                bw.Write((short)16);
                bw.Write(System.Text.Encoding.ASCII.GetBytes("data"));
                bw.Write(totalSamples * 4);
                for (int i = 0; i < totalSamples; i++)
                {
                    double t = i / (double)sr;
                    double env = t > 16.0 ? 0.01 : 0.45;
                    short samp = (short)(env * 16000.0 * (0.65 * Math.Sin(2 * Math.PI * 220.0 * t) + 0.35 * Math.Sin(2 * Math.PI * 330.0 * t)));
                    bw.Write(samp);
                    bw.Write(samp);
                }
            }

            var req = new SongCreationRequest { Title = "SelfTest Anthem", Artist = "TestBand", Bpm = 120.0, EnableStadiumChants = true };
            var notes = new List<TranscribedNote>();
            for (double t = 1.0; t <= 15.0; t += 0.25)
            {
                notes.Add(new TranscribedNote { StartSec = t, EndSec = t + 0.20, MidiPitch = 48 + ((int)(t * 4) % 16), Amplitude = 0.8f });
            }
            // Inject phantom trailing notes past cutoff 16.0s to verify strict cutoff truncation!
            notes.Add(new TranscribedNote { StartSec = 19.5, EndSec = 21.0, MidiPitch = 64, Amplitude = 0.9f });

            var chartText = MidiToGh3ChartMapper.BuildChartFromNotes(
                req, notes, 120.0, durSec, "SelfTest", bassNotes: notes, audioEndCutoffSeconds: 16.0);

            bool noEndOfSong = !chartText.Contains("_ENDOFSONG", StringComparison.OrdinalIgnoreCase);
            bool hasDoubleBass = chartText.Contains("[ExpertDoubleBass]", StringComparison.Ordinal);
            bool hasDoubleRhythm = chartText.Contains("[ExpertDoubleRhythm]", StringComparison.Ordinal);

            // Max cutoff tick at 120 BPM (2 beats/sec * 192 res = 384 ticks/sec) for 16.0s is ~6144
            bool easyValid = true, medValid = true, cutoffValid = true;
            string curSec = "";
            foreach (var rawLine in chartText.Split('\n'))
            {
                var tr = rawLine.Trim();
                if (tr.StartsWith("[") && tr.EndsWith("]")) { curSec = tr; continue; }
                var m = System.Text.RegularExpressions.Regex.Match(tr, @"^(\d+)\s*=\s*N\s+(\d+)\s+(\d+)");
                if (m.Success)
                {
                    int tk = int.Parse(m.Groups[1].Value);
                    int fr = int.Parse(m.Groups[2].Value);
                    if (tk > 6200) cutoffValid = false;
                    if (curSec.StartsWith("[Easy", StringComparison.OrdinalIgnoreCase) && fr > 2 && fr != 5) easyValid = false;
                    if (curSec.StartsWith("[Medium", StringComparison.OrdinalIgnoreCase) && fr == 4) medValid = false;
                }
            }

            var chartPath = Path.Combine(tempSongDir, "notes.chart");
            File.WriteAllText(chartPath, chartText);
            var testStems = Directory.CreateDirectory(Path.Combine(tempSongDir, "stems", "htdemucs_6s", "song"));
            File.Copy(testWav, Path.Combine(testStems.FullName, "vocals.wav"), true);
            var chantsService = new AiStadiumChantsService();
            var crowdRes = await chantsService.GenerateStadiumChantsAsync(testWav, chartPath, 120.0);
            var crowdWav = Path.Combine(tempSongDir, "song_crowd.wav");
            bool crowdOk = crowdRes.Success && File.Exists(crowdWav) && new FileInfo(crowdWav).Length > 100_000;

            creatorV3AndCrowdPassed = noEndOfSong && hasDoubleBass && hasDoubleRhythm && easyValid && medValid && cutoffValid && crowdOk;
            Console.WriteLine(creatorV3AndCrowdPassed
                ? $"  [PASS] Chart v3 verified (cutoffOk={cutoffValid}, easyOk={easyValid}, medOk={medValid}, coopMirror={hasDoubleRhythm}, crowd={new FileInfo(crowdWav).Length / 1024}KB)."
                : $"  [FAIL] Chart/Crowd audit failed: cutoff={cutoffValid}, easy={easyValid}, med={medValid}, db={hasDoubleBass}, dr={hasDoubleRhythm}, crowd={crowdOk}");
        }
        catch (Exception ex) { Console.WriteLine($"  [FAIL] Test 2 exception: {ex.Message}"); }
        finally { try { Directory.Delete(tempSongDir, true); } catch { } }

        // ----- TEST 3: OpenSpy Strip/Hosts/Port Helpers -----
        try
        {
            Console.WriteLine("[TEST 3] Testing OpenSpy Hosts helper & GameSpy UDP port definitions...");
            var sampleHosts = "127.0.0.1 localhost\n# >>> GH3-SYNC OPENSPY START\n1.2.3.4 gh3pc.master.gamespy.com\n# <<< GH3-SYNC OPENSPY END\n";
            var stripped = OpenSpyService.StripOpenSpyBlock(sampleHosts);
            bool stripOk = stripped.Contains("127.0.0.1 localhost") && !stripped.Contains("gh3pc.master.gamespy.com");
            bool portsOk = NatPortMappingService.GameSpyUdpPorts.Length == 4;
            bool hostsCheckOk = OpenSpyService.GameSpyDomains.Contains("gh3pc.master.gamespy.com");
            openSpyTestPassed = stripOk && portsOk && hostsCheckOk;
            Console.WriteLine(openSpyTestPassed
                ? "  [PASS] OpenSpy hosts management & UDP GameSpy ports verified."
                : "  [FAIL] OpenSpy verification failed.");
        }
        catch (Exception ex) { Console.WriteLine($"  [FAIL] Test 3 exception: {ex.Message}"); }

        // ----- TEST 4 & 5: Live Mock Cloudflare Worker + D1/WS/Built-In Relay + Nonce Multi-Path + Auth Bypass Lockout + Symmetric Unfriend -----
        WebApplication? mockWorkerApp = null;
        try
        {
            Console.WriteLine("[TEST 4] Spinning up Mock Cloudflare Worker + DO WebSocket + Built-In Relay...");
            int mockWorkerPort = 17891;
            var wBuilder = WebApplication.CreateBuilder();
            wBuilder.Logging.ClearProviders();
            wBuilder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, mockWorkerPort));
            mockWorkerApp = wBuilder.Build();
            mockWorkerApp.UseWebSockets();

            var registeredUsers = new System.Collections.Concurrent.ConcurrentDictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
            var wsByCode = new System.Collections.Concurrent.ConcurrentDictionary<string, System.Net.WebSockets.WebSocket>(StringComparer.OrdinalIgnoreCase);
            var pendingRelays = new System.Collections.Concurrent.ConcurrentDictionary<string, TaskCompletionSource<string>>();
            bool verifiedEcdsaSignature = false;

            mockWorkerApp.MapPost("/api/register", async (HttpContext ctx) =>
            {
                using var sr = new StreamReader(ctx.Request.Body);
                var raw = await sr.ReadToEndAsync();
                var doc = JsonDocument.Parse(raw);
                var code = doc.RootElement.GetProperty("friendCode").GetString() ?? "";
                var pub = ctx.Request.Headers["X-GH3-PubKey"].ToString();
                var sig = ctx.Request.Headers["X-GH3-Sig"].ToString();
                var ts = ctx.Request.Headers["X-GH3-Timestamp"].ToString();
                if (!string.IsNullOrEmpty(pub) && !string.IsNullOrEmpty(sig))
                {
                    var msg = System.Text.Encoding.UTF8.GetBytes($"{code}|{ts}|{raw}");
                    using var ecdsa = System.Security.Cryptography.ECDsa.Create();
                    ecdsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(pub), out _);
                    verifiedEcdsaSignature = ecdsa.VerifyData(msg, Convert.FromBase64String(sig), System.Security.Cryptography.HashAlgorithmName.SHA256);
                }
                registeredUsers[code] = doc.RootElement.Clone();
                return Results.Ok(new { ok = true, friendCode = code });
            });

            mockWorkerApp.MapGet("/api/resolve", (string code) =>
            {
                if (registeredUsers.TryGetValue(code, out var el))
                {
                    return Results.Ok(new
                    {
                        found = true,
                        friendCode = code,
                        username = el.GetProperty("username").GetString(),
                        address = "http://127.0.0.1:19999", // Deliberately unreachable direct IP to prove relay fallback!
                        endpoints = new[] { "http://127.0.0.1:19999" },
                        isOnline = true,
                        lastSeenUtc = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
                    });
                }
                return Results.Ok(new { found = false });
            });

            mockWorkerApp.MapGet("/api/inbox", () => Results.Ok(new { ok = true, events = Array.Empty<object>() }));
            mockWorkerApp.MapPost("/api/friends/signal", () => Results.Ok(new { ok = true, id = "sig1" }));
            mockWorkerApp.MapPost("/api/inbox/ack", () => Results.Ok(new { ok = true }));

            mockWorkerApp.Map("/ws", async (HttpContext ctx) =>
            {
                if (!ctx.WebSockets.IsWebSocketRequest) return;
                var code = ctx.Request.Query["code"].ToString();
                var ws = await ctx.WebSockets.AcceptWebSocketAsync();
                wsByCode[code] = ws;
                var buf = new byte[65536];
                while (ws.State == System.Net.WebSockets.WebSocketState.Open)
                {
                    using var ms = new MemoryStream();
                    System.Net.WebSockets.WebSocketReceiveResult r;
                    do
                    {
                        r = await ws.ReceiveAsync(new ArraySegment<byte>(buf), CancellationToken.None);
                        if (r.MessageType == System.Net.WebSockets.WebSocketMessageType.Close) break;
                        ms.Write(buf, 0, r.Count);
                    } while (!r.EndOfMessage);
                    if (r.MessageType == System.Net.WebSockets.WebSocketMessageType.Close) break;

                    var txt = System.Text.Encoding.UTF8.GetString(ms.ToArray());
                    using var doc = JsonDocument.Parse(txt);
                    if (doc.RootElement.TryGetProperty("kind", out var k) && k.GetString() == "relay_resp" &&
                        doc.RootElement.TryGetProperty("reqId", out var rid))
                    {
                        if (pendingRelays.TryRemove(rid.GetString() ?? "", out var tcs))
                            tcs.TrySetResult(txt);
                    }
                }
            });

            int relayForwardCalls = 0;
            mockWorkerApp.MapPost("/api/relay/forward/{targetCode}", async (string targetCode, HttpContext ctx) =>
            {
                Interlocked.Increment(ref relayForwardCalls);
                if (!wsByCode.TryGetValue(targetCode, out var ws) || ws.State != System.Net.WebSockets.WebSocketState.Open)
                    return Results.StatusCode(502);
                using var sr = new StreamReader(ctx.Request.Body);
                var body = await sr.ReadToEndAsync();
                var reqId = Guid.NewGuid().ToString("N")[..8];
                var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                pendingRelays[reqId] = tcs;
                var frame = JsonSerializer.Serialize(new { kind = "relay_req", reqId, payload = JsonDocument.Parse(body).RootElement });
                await ws.SendAsync(System.Text.Encoding.UTF8.GetBytes(frame), System.Net.WebSockets.WebSocketMessageType.Text, true, CancellationToken.None);
                var respTxt = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
                return Results.Text(respTxt, "application/json");
            });

            await mockWorkerApp.StartAsync();

            signalingRelay.WorkerRelayOverrideUrl = $"http://127.0.0.1:{mockWorkerPort}";
            signalingRelay.Stop();
            signalingRelay.Start();

            // Wait briefly for WebSocket connection + ECDSA heartbeat registration
            var swWait = Stopwatch.StartNew();
            while (swWait.ElapsedMilliseconds < 4000 && (!signalingRelay.IsWorkerWebSocketConnected || !verifiedEcdsaSignature))
            {
                await Task.Delay(80);
            }

            // Force loopback WS call check + Built-In Relay HTTP forward (/api/profile)
            var regOk = await signalingRelay.PublishHeartbeatAsync(AppConfig.Current.FriendCode, AppConfig.Current.Username, $"http://127.0.0.1:{port}");
            var resolved = await signalingRelay.ResolvePeerWithEndpointsAsync(AppConfig.Current.FriendCode);
            var relayProf = await signalingRelay.SendRelayHttpAsync(AppConfig.Current.FriendCode, HttpMethod.Get, "/api/profile");
            // Verify localhost-only route is BLOCKED over Built-In Relay (403 Forbidden!)
            var relayStatusBlocked = await signalingRelay.SendRelayHttpAsync(AppConfig.Current.FriendCode, HttpMethod.Get, "/api/status");

            // Test chunked >950 KB song package download + decrypt over Built-In Relay + default Worker URL check!
            bool chunkedSongSyncOk = false;
            var testChunkDir = Path.Combine(Path.GetTempPath(), $"gh3_chunk_sync_{Guid.NewGuid():N}");
            try
            {
                Directory.CreateDirectory(testChunkDir);
                File.WriteAllText(Path.Combine(testChunkDir, "song.ini"),
                    "[song]\nname = RelayChunkTest\nartist = Mad Scientist\ncompiled_song_id = selftestchunk\n");
                File.WriteAllText(Path.Combine(testChunkDir, "notes.chart"), "[Song]\n{\n  Name = \"RelayChunkTest\"\n  Resolution = 192\n}\n");
                var noise = new byte[950_000];
                Random.Shared.NextBytes(noise);
                File.WriteAllBytes(Path.Combine(testChunkDir, "song.ogg"), noise);

                AppConfig.Current.CreatedSongDirectories ??= new();
                AppConfig.Current.CreatedSongDirectories.Add(testChunkDir);
                friendService.AddFriendByCode(AppConfig.Current.FriendCode, AppConfig.Current.Username, $"http://127.0.0.1:{port}");
                var selfSecret = FriendService.DeriveSharedSecret(AppConfig.Current.FriendCode, AppConfig.Current.FriendCode);
                var selfF = AppConfig.Current.Friends.First(f => f.FriendCode.Equals(AppConfig.Current.FriendCode, StringComparison.OrdinalIgnoreCase));
                selfF.IsTrusted = true;
                selfF.TrustToken = selfSecret;

                int callsBefore = relayForwardCalls;
                var dlChunkRes = await friendService.ExecuteAuthenticatedPeerRequestAsync(
                    $"relay://{AppConfig.Current.FriendCode}",
                    HttpMethod.Get,
                    "/api/download/selftestchunk",
                    securityService,
                    selfSecret,
                    AppConfig.Current.FriendCode);
                int callsUsed = relayForwardCalls - callsBefore;
                if (dlChunkRes.Ok && dlChunkRes.Body.Length > 0)
                {
                    var decZip = securityService.DecryptPayload(dlChunkRes.Body, selfSecret);
                    using var msZip = new MemoryStream(decZip);
                    using var za = new ZipArchive(msZip, ZipArchiveMode.Read);
                    chunkedSongSyncOk = za.GetEntry("metadata.json") != null && za.GetEntry("notes.chart") != null && callsUsed >= 4;
                }
            }
            catch (Exception exChunk) { Console.WriteLine($"  [WARN] Chunked relay song sync check error: {exChunk.Message}"); }
            finally
            {
                AppConfig.Current.Friends.RemoveAll(f => f.FriendCode.Equals(AppConfig.Current.FriendCode, StringComparison.OrdinalIgnoreCase));
                AppConfig.Current.CreatedSongDirectories?.Remove(testChunkDir);
                try { if (Directory.Exists(testChunkDir)) Directory.Delete(testChunkDir, true); } catch { }
            }

            bool defaultConfigOk = AppConfigData.DefaultWorkerRelayUrl == "https://gh3sync-relay.tbailey639.workers.dev" && AppConfig.Current.MinimizeToTray;
            workerAndRelayPassed = signalingRelay.IsWorkerWebSocketConnected && verifiedEcdsaSignature && regOk &&
                                   resolved.Found && relayProf.Ok && relayStatusBlocked.StatusCode == 403 &&
                                   chunkedSongSyncOk && defaultConfigOk;
            Console.WriteLine(workerAndRelayPassed
                ? $"  [PASS] Worker ECDSA verified, WS connected, /api/profile relayed (HTTP {relayProf.StatusCode}), local-only /api/status blocked (HTTP {relayStatusBlocked.StatusCode}), chunked >950KB song relay={chunkedSongSyncOk} ({relayForwardCalls} relay hops), defaultWorkerUrl OK."
                : $"  [FAIL] ws={signalingRelay.IsWorkerWebSocketConnected}, ecdsa={verifiedEcdsaSignature}, reg={regOk}, prof={relayProf.Ok}/{relayProf.StatusCode}, block={relayStatusBlocked.StatusCode}, chunked={chunkedSongSyncOk}, def={defaultConfigOk}");

            // ----- TEST 5: Auth Bypass Closed + Multi-Path Nonce Switch + Symmetric Unfriend Lockout -----
            Console.WriteLine("[TEST 5] Testing Nonce across IP switch, No Sender-Code Bypass & Symmetric Unfriend 401 Lockout...");
            var peerCode = "GH3-7777-LOCK";
            friendService.AddFriendByCode(peerCode, "LockPeer", "http://127.0.0.1:19998");
            var mutualSecret = FriendService.DeriveSharedSecret(AppConfig.Current.FriendCode, peerCode);

            using var probeHttp = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}"), Timeout = TimeSpan.FromSeconds(4) };

            // 5a: Issue challenge on IP A, redeem on IP B -> MUST succeed (no false IP lock 401!)
            using var ch1Req = new HttpRequestMessage(HttpMethod.Get, "/api/auth/challenge");
            ch1Req.Headers.Add("CF-Connecting-IP", "198.51.100.10");
            var ch1Json = await (await probeHttp.SendAsync(ch1Req)).Content.ReadAsStringAsync();
            var nonce1 = JsonDocument.Parse(ch1Json).RootElement.GetProperty("nonce").GetString() ?? "";
            var ts1 = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
            using var manReq = new HttpRequestMessage(HttpMethod.Get, "/api/manifest");
            manReq.Headers.Add("CF-Connecting-IP", "198.51.100.20"); // Different failover IP!
            manReq.Headers.Add("X-GH3-Auth-Nonce", nonce1);
            manReq.Headers.Add("X-GH3-Auth-Timestamp", ts1);
            manReq.Headers.Add("X-GH3-Auth-Hmac", SecurityService.ComputeChallengeHmac(nonce1, "GET /api/manifest", ts1, mutualSecret));
            var multiPathOk = (await probeHttp.SendAsync(manReq)).IsSuccessStatusCode;

            // 5b: Verify unauthenticated X-GH3-Sender-Code stranger bypass is DEAD (401)!
            var strangerCode = "GH3-0000-EVIL";
            var strangerSecret = FriendService.DeriveSharedSecret(AppConfig.Current.FriendCode, strangerCode);
            using var bypassReq = new HttpRequestMessage(HttpMethod.Get, "/api/manifest");
            bypassReq.Headers.Add("CF-Connecting-IP", "198.51.100.99");
            bypassReq.Headers.Add("X-GH3-Sender-Code", strangerCode);
            bypassReq.Headers.Add("X-GH3-Trust-Token", strangerSecret);
            var strangerStatus = (int)(await probeHttp.SendAsync(bypassReq)).StatusCode;
            bool strangerBlocked = strangerStatus == 401;

            // 5c: Symmetric Unfriend -> immediately locks out previously trusted peer (HTTP 401)!
            await friendService.RemoveFriendAsync(peerCode);
            bool goneLocally = !AppConfig.Current.Friends.Any(f => f.FriendCode == peerCode);
            using var ch2Req = new HttpRequestMessage(HttpMethod.Get, "/api/auth/challenge");
            ch2Req.Headers.Add("CF-Connecting-IP", "198.51.100.11");
            var ch2Json = await (await probeHttp.SendAsync(ch2Req)).Content.ReadAsStringAsync();
            var nonce2 = JsonDocument.Parse(ch2Json).RootElement.GetProperty("nonce").GetString() ?? "";
            var ts2 = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
            using var afterUnfriendReq = new HttpRequestMessage(HttpMethod.Get, "/api/manifest");
            afterUnfriendReq.Headers.Add("CF-Connecting-IP", "198.51.100.11");
            afterUnfriendReq.Headers.Add("X-GH3-Auth-Nonce", nonce2);
            afterUnfriendReq.Headers.Add("X-GH3-Auth-Timestamp", ts2);
            afterUnfriendReq.Headers.Add("X-GH3-Auth-Hmac", SecurityService.ComputeChallengeHmac(nonce2, "GET /api/manifest", ts2, mutualSecret));
            var afterStatus = (int)(await probeHttp.SendAsync(afterUnfriendReq)).StatusCode;

            // 5d: Also test incoming remote ReceiveUnfriend removes cleanly
            friendService.AddFriendByCode("GH3-6666-SYM", "SymPeer");
            friendService.ReceiveUnfriend("GH3-6666-SYM");
            bool remoteUnfriendOk = !AppConfig.Current.Friends.Any(f => f.FriendCode == "GH3-6666-SYM");

            authAndUnfriendLockoutPassed = multiPathOk && strangerBlocked && goneLocally && afterStatus == 401 && remoteUnfriendOk;
            Console.WriteLine(authAndUnfriendLockoutPassed
                ? $"  [PASS] Multi-path nonce succeeded across IP failover, stranger bypass blocked (HTTP {strangerStatus}), unfriended peer locked out (HTTP {afterStatus})."
                : $"  [FAIL] multiPath={multiPathOk}, stranger={strangerStatus}, gone={goneLocally}, afterUnfriend={afterStatus}, sym={remoteUnfriendOk}");
        }
        catch (Exception ex) { Console.WriteLine($"  [FAIL] Test 4/5 exception: {ex.Message}"); }
        finally
        {
            signalingRelay.WorkerRelayOverrideUrl = null;
            if (mockWorkerApp != null) { try { await mockWorkerApp.StopAsync(); } catch { } }
        }

        // ----- TEST 6: P2P Lobby Keep, Library Reconcile, Profiles & Trophies -----
        try
        {
            Console.WriteLine("[TEST 6] Testing Lobby Keep, Reconcile & Rockstar Profiles...");
            AppConfig.MarkSongAsKept("test-permanent-song");
            bool keptOk = AppConfig.IsKeptFriendSong("test-permanent-song");
            AppConfig.UnmarkSongAsKept("test-permanent-song");
            bool unkeptOk = !AppConfig.IsKeptFriendSong("test-permanent-song");

            var trophies = RockHallOfFameService.GetAllAchievements();
            string cleanUser = SignalingRelayService.CleanUsernameTopic("Johnny Rocker #1!");

            // Account Recovery & Multi-Key Encrypted Friends Envelope verification
            var backupCodes = SignalingRelayService.GenerateBackupCodes(5);
            string normAns = SignalingRelayService.NormalizeAnswer("  Guitar Hero   III ");
            string sqPair = $"{normAns}|fluffy";
            string envJson = SignalingRelayService.BuildEncryptedFriendsSnapshot("RockPass!99", backupCodes, sqPair);
            var decByPw = SignalingRelayService.TryDecryptFriendsPayload(envJson, "RockPass!99");
            var decByBackup = SignalingRelayService.TryDecryptFriendsPayload(envJson, backupCodes[2]);
            var decBySq = SignalingRelayService.TryDecryptFriendsPayload(envJson, sqPair);

            p2pLobbyTestPassed = keptOk && unkeptOk && trophies.Count >= 14 && cleanUser == "johnnyrocker1"
                && backupCodes.Distinct().Count() == 5
                && normAns == "guitar hero iii"
                && decByPw != null && decByBackup != null && decBySq != null;
            Console.WriteLine(p2pLobbyTestPassed
                ? $"  [PASS] Lobby keep/reconcile, {trophies.Count} trophies & multi-key account recovery verified."
                : "  [FAIL] Test 6 failed.");
        }
        catch (Exception ex) { Console.WriteLine($"  [FAIL] Test 6 exception: {ex.Message}"); }
    }
    finally
    {
        try
        {
            AppConfig.Current.Friends = JsonSerializer.Deserialize<List<FriendEntry>>(savedFriendsSnapshot) ?? new();
            AppConfig.Current.FriendRequests = JsonSerializer.Deserialize<List<FriendRequestItem>>(savedReqSnapshot) ?? new();
            AppConfig.Current.UnfriendedTimestampsUtc = JsonSerializer.Deserialize<Dictionary<string, long>>(savedUnfriendSnapshot) ?? new(StringComparer.OrdinalIgnoreCase);
            AppConfig.Current.CreatedSongDirectories = JsonSerializer.Deserialize<List<string>>(savedCreatedDirsSnapshot) ?? new();
            AppConfig.Current.P2pOnlineEnabled = savedP2pOnline;
            AppConfig.Current.UseBuiltInRelay = savedBuiltInRelay;
            AppConfig.Current.WorkerRelayUrl = savedWorkerUrl;
            AppConfig.Save();
            await app.StopAsync();
        }
        catch { }
    }

    Console.WriteLine("=================================================");
    if (friendTestPassed && creatorV3AndCrowdPassed && openSpyTestPassed && workerAndRelayPassed && authAndUnfriendLockoutPassed && p2pLobbyTestPassed)
    {
        Console.WriteLine("  [VERIFICATION SUCCESS] ALL 6 SUITE CHECKS PASSED (100%)!");
        Console.WriteLine("=================================================");
        return;
    }
    else
    {
        Console.WriteLine($"  [VERIFICATION FAILED] Friends={friendTestPassed}, CreatorV3/Crowd={creatorV3AndCrowdPassed}, OpenSpy={openSpyTestPassed}, Worker/Relay={workerAndRelayPassed}, Auth/Unfriend={authAndUnfriendLockoutPassed}, Lobby={p2pLobbyTestPassed}");
        Console.WriteLine("=================================================");
        Environment.Exit(1);
        return;
    }
}

bool isHeadless = isHeadlessArg;

if (isHeadless)
{
    app.Run();
}
else
{
    var uiDone = new TaskCompletionSource<bool>();
    using var pipeCts = new CancellationTokenSource();

    var uiThread = new Thread(() =>
    {
        try
        {
            var wpfApp = new System.Windows.Application
            {
                ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown
            };

            try
            {
                var darkTheme = new System.Windows.ResourceDictionary { Source = new Uri("pack://application:,,,/Views/DarkTheme.xaml") };
                var appTheme = new System.Windows.ResourceDictionary { Source = new Uri("pack://application:,,,/Views/AppTheme.xaml") };
                wpfApp.Resources.MergedDictionaries.Add(darkTheme);
                wpfApp.Resources.MergedDictionaries.Add(appTheme);
            }
            catch { }

            bool isMainWindowReady = false;
            wpfApp.DispatcherUnhandledException += (_, exArgs) =>
            {
                syncLogger.LogError("WPF UI Error", exArgs.Exception);
                try
                {
                    File.WriteAllText(Path.Combine(appDataDir, "crash.log"), $"[{DateTime.Now}]\n{exArgs.Exception}\n");
                    System.Windows.MessageBox.Show($"UI Error: {exArgs.Exception.Message}", "GH3-Sync",
                        System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
                }
                catch { }
                exArgs.Handled = true;

                if (!isMainWindowReady)
                {
                    try { singleInstanceMutex?.Dispose(); } catch { }
                    try { wpfApp.Shutdown(); } catch { }
                    Environment.Exit(1);
                }
            };

            wpfApp.Startup += async (_, _) =>
            {
                // Apply Full-App GPU Acceleration Mode on startup, probe GPU off UI thread to avoid splash stall
                GpuAccelerationService.ApplyRenderMode(AppConfig.Current.EnableGpuAcceleration);
                var gpuInitTask = Task.Run(() => GpuAccelerationService.Initialize(syncLogger));

                var splash = new GH3_Sync.Views.SplashWindow();
                splash.Show();
                var splashStartTime = DateTime.UtcNow;
                splash.UpdateProgress(20, "Starting background sync service...");

                try
                {
                    await app.StartAsync();
                    syncLogger.LogInfo($"[P2P] Multi-Path P2P + Built-In Relay active ({signalingRelay.ActiveSignalingBackend}); manual Cloudflare Quick Tunnel available if needed.");
                }
                catch (Exception srvEx)
                {
                    syncLogger.LogWarn($"[P2P] Background listener port {port} busy or unavailable: {srvEx.Message}");
                }
                splash.UpdateProgress(55, "Loading Guitar Hero III song library...");
                if (!string.IsNullOrWhiteSpace(gh3Service.GamePath))
                {
                    await Task.Run(() => CustomsPakService.RepairCustomsPakIfCorrupted(gh3Service.GamePath, syncLogger));
                }

                splash.UpdateProgress(85, "Preparing workspace...");
                GH3_Sync.Views.MainWindow mainWin;
                try
                {
                    mainWin = new GH3_Sync.Views.MainWindow(
                        gh3Service,
                        syncLogger,
                        securityService,
                        friendService,
                        saveManager,
                        compilerService,
                        cloneHeroService,
                        audioAnalysisService,
                        demucsService,
                        creatorService,
                        natService,
                        updateService,
                        tempSessionService,
                        componentUpdater,
                        port,
                        chartDoctor,
                        betterGh3Tweaks,
                        discordRpc,
                        tunnelService,
                        careerScores,
                        openSpyService);
                    isMainWindowReady = true;
                }
                catch (Exception initEx)
                {
                    syncLogger.LogError("Fatal MainWindow initialization failure", initEx);
                    try { File.WriteAllText(Path.Combine(appDataDir, "crash.log"), $"[{DateTime.Now}]\n{initEx}\n"); } catch { }
                    try { splash.Close(); } catch { }
                    System.Windows.MessageBox.Show($"Fatal startup error initializing UI:\n\n{initEx.Message}\n\nPlease check %AppData%\\GH3-Sync\\crash.log for details.", "GH3-Sync Error",
                        System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
                    try { singleInstanceMutex?.Dispose(); } catch { }
                    wpfApp.Shutdown();
                    Environment.Exit(1);
                    return;
                }

                // Single-instance restore listener (brings minimized/tray window to front if user launches GH3-Sync again)
                if (!hasCustomPortArg)
                {
                    _ = Task.Run(async () =>
                    {
                        while (!pipeCts.IsCancellationRequested)
                        {
                            try
                            {
                                using var server = new NamedPipeServerStream("GH3_Sync_RestorePipe", PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                                await server.WaitForConnectionAsync(pipeCts.Token);
                                using var sr = new StreamReader(server);
                                var msg = await sr.ReadLineAsync();
                                if (msg == "RESTORE")
                                {
                                    mainWin.Dispatcher.Invoke(() => mainWin.RestoreFromTrayOrActivate());
                                }
                            }
                            catch (OperationCanceledException) { break; }
                            catch { await Task.Delay(500); }
                        }
                    });
                }

                splash.UpdateProgress(100, "Ready to Rock!");
                var elapsed = (DateTime.UtcNow - splashStartTime).TotalMilliseconds;
                if (elapsed < 1600)
                {
                    await Task.Delay((int)(1600 - elapsed));
                }

                wpfApp.MainWindow = mainWin;
                mainWin.Closed += (_, _) => wpfApp.Shutdown();

                // Pre-render the dark MainWindow GPU frame behind the Topmost SplashWindow BEFORE revealing it (zero white flash)
                mainWin.ShowInTaskbar = false;
                mainWin.Opacity = 0.001;
                mainWin.WindowState = System.Windows.WindowState.Normal;
                mainWin.Visibility = System.Windows.Visibility.Visible;
                mainWin.Show();
                await mainWin.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Render);
                await Task.Delay(120);

                mainWin.ShowInTaskbar = true;
                mainWin.Opacity = 1;
                mainWin.Activate();

                try { await splash.FadeOutAndCloseAsync(); } catch { try { splash.Close(); } catch { } }
                _ = gpuInitTask.ContinueWith(_ =>
                    mainWin.Dispatcher.BeginInvoke(() => mainWin.RefreshGpuTelemetryDisplay()),
                    TaskScheduler.Default);
            };

            wpfApp.Run();
        }
        catch (Exception ex)
        {
            syncLogger.LogError("WPF startup failed", ex);
        }
        finally
        {
            uiDone.TrySetResult(true);
        }
    });

    uiThread.SetApartmentState(ApartmentState.STA);
    uiThread.IsBackground = false;
    uiThread.Start();

    await uiDone.Task;
    pipeCts.Cancel();
    tunnelService.Dispose();
    careerScores.Dispose();
    discordRpc.Dispose();
    tempSessionService.Stop();
    await natService.RemoveMappingAsync();
    await app.StopAsync();
    try
    {
        GC.KeepAlive(singleInstanceMutex);
        singleInstanceMutex?.Dispose();
    }
    catch { }
}
