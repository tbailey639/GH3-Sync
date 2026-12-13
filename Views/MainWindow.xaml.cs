using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Navigation;
using System.Windows.Threading;

using WinForms = System.Windows.Forms;
using WpfBrush = System.Windows.Media.Brush;
using WpfColor = System.Windows.Media.Color;
using WpfMessageBox = GH3_Sync.Views.GuitarHeroModalDialog;

namespace GH3_Sync.Views;

internal record QueuedSongItem(SongCreationRequest Meta, string AudioPath, string? ChartPath);

public class PlayInviteNotification
{
    public string SenderCode { get; set; } = "";
    public string SenderUsername { get; set; } = "";
    public string SenderAddress { get; set; } = "";
    public DateTime ReceivedAt { get; set; } = DateTime.UtcNow;
}

public partial class MainWindow : Window
{
    private readonly Gh3Service _gh3;
    private readonly SyncLogger _logger;
    private readonly SecurityService _security;
    private readonly FriendService _friends;
    private readonly SaveManager _saves;
    private readonly HoneycombCompilerService _compiler;
    private readonly CloneHeroImportService _cloneHero;
    private readonly AudioAnalysisService _audioAnalysis;
    private readonly DemucsService _demucs;
    private readonly SongCreatorService _creator;
    private readonly NatPortMappingService _nat;
    private readonly UpdateService _updater;
    private readonly TemporarySessionService _tempSession;
    private readonly ComponentUpdaterService _compUpdater;
    private readonly ChartDoctorService _chartDoctor;
    private readonly BetterGh3TweaksService _betterGh3Tweaks;
    private readonly DiscordRpcService? _discordRpc;
    private readonly AlbumArtMetadataService _albumMeta;
    private readonly PracticeAudioService _practiceAudio;
    private readonly HighwaySkinService _highwaySkins;
    private readonly YtDlpImporterService _ytDlp;
    private readonly LibraryHealthService _libraryHealth;
    private readonly TunnelAndMeshService _tunnel;
    private readonly OpenSpyService _openSpy;
    private readonly CareerSaveScoreService _careerScores;
    private readonly ChartStudioToolsService _studioTools;
    private readonly Gh3VaultBackupService _vaultService = new();
    private readonly TournamentBracketService _tournamentService = new();
    private readonly BossBattleCreatorService _bossService = new();
    private readonly AiStadiumChantsService _stadiumChants = new();
    private ControllerPollingTesterService? _pollingTester;
    private readonly int _port;

    private readonly DispatcherTimer _stageAnimTimer = new() { Interval = TimeSpan.FromMilliseconds(60) };
    private readonly DispatcherTimer _stageToastTimer = new() { Interval = TimeSpan.FromSeconds(3.6) };
    private DispatcherTimer? _searchDebounceTimer;
    private double _animPhase = 0;
    private double _rockMeterTargetAngle = 42.0;
    private double _rockMeterCurrentAngle = 38.0;
    private double _vinylAngle = 0.0;
    private readonly List<(System.Windows.Shapes.Ellipse Dot, double X, double Y, double Vy, double Drift, double Phase)> _stageEmbers = new();
    private DateTime _lastCareerScoreScanUtc = DateTime.MinValue;
    private readonly Dictionary<string, (double[] Buckets, int Tier, double PeakNps)> _sparklineCache = new(StringComparer.OrdinalIgnoreCase);
    private string _selectedTagFilter = "";
    private bool _songsDirty = true;
    private readonly LibraryRefresh<List<CustomSongInfo>> _libraryRefresh = new();
    private bool _isMinimizingToTray = false;
    private bool _hasShownTrayBalloonThisSession = false;

    private static readonly ConcurrentDictionary<string, WpfBrush> _frozenBrushCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly CoverCache _albumThumbCache = new();
    private static readonly System.Windows.Media.FontFamily _impactFontFamily = new("Impact, Arial Black");

    private static WpfBrush GetFrozenBrush(string hex) => _frozenBrushCache.GetOrAdd(hex, h =>
    {
        var b = new SolidColorBrush((WpfColor)System.Windows.Media.ColorConverter.ConvertFromString(h));
        b.Freeze();
        return b;
    });

    private static WpfBrush MakeFrozenBrush(byte r, byte g, byte b, byte a = 255)
    {
        var brush = new SolidColorBrush(WpfColor.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

    private List<CustomSongInfo> _allSongs = new();
    private readonly HashSet<string> _selectedExportIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<QueuedSongItem> _batchQueue = new();
    private int _editingQueueIndex = -1;
    private string _currentFilter = "all";
    private int _creatorPreviewStartMs = 5000;
    private double _creatorTrimStartSec = 0.0;
    private double _creatorTrimEndSec = 0.0;
    private byte[]? _creatorCoverArtBytes;
    private string? _creatorCoverArtPath;
    private List<ArtworkCandidate> _creatorArtworkCandidates = new();
    private readonly List<DateTime> _tapTempoStamps = new();
    private bool _tapTempoLocked = false;
    private string? _lastCreatedChartPath;
    private string? _lastCreatedAudioPath;
    private string? _lastCreatedProjectDir;
    private string _lastCreatedTitle = "";
    private string _lastCreatedArtist = "";

    // Community chart search cache for client-side filtering & sorting
    private List<CommunityChartEntry> _lastCommunitySearchCharts = new();
    private string _lastCommunitySearchQuery = "";

    // P2P comparison state
    private LibraryManifest? _lastPeerManifest;
    private string _lastPeerBaseUrl = "";
    private string _lastPeerSecret = "";
    private string _lastPeerFriendCode = "";
    private string _catalogFriendCode = "";
    private bool _isLastPeerOfflineCatalog = false;
    private bool _backupCodesRevealed = false;
    private bool _hasPromptedIncompleteSignup = false;
    private CancellationTokenSource? _searchDropdownCts;
    private readonly Dictionary<string, ImageSource> _avatarImageCache = new(StringComparer.OrdinalIgnoreCase);

    private ImageSource? GetCachedAvatarImage(string? b64)
    {
        if (string.IsNullOrWhiteSpace(b64)) return null;
        string key = b64.Length > 48 ? $"{b64.Length}:{b64[..24]}:{b64[^24..]}" : b64;
        if (_avatarImageCache.TryGetValue(key, out var cached)) return cached;
        var img = SignalingRelayService.DecodeAvatarBase64(b64);
        if (img != null)
        {
            if (_avatarImageCache.Count > 150) _avatarImageCache.Clear();
            _avatarImageCache[key] = img;
        }
        return img;
    }

    // Built-in Audio & Stem Preview Player
    private readonly MediaPlayer _player = new();
    private readonly DispatcherTimer _playerTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private bool _isPlayerPlaying = false;
    private int _previewRequest;
    private CustomSongInfo? _previewingSong;
    private bool _previewingGuitarStem = false;

    private readonly CommunityChartService _communityCharts;
    private UpdateCheckResult? _latestUpdate;
    private WinForms.NotifyIcon? _trayIcon;
    private bool _isExiting = false;
    private readonly List<PlayInviteNotification> _pendingPlayInvites = new();
    private FriendLookupResult? _detectedFriendResult;

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("user32.dll", EntryPoint = "SetClassLongPtrW")]
    private static extern IntPtr SetClassLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", EntryPoint = "SetClassLongW")]
    private static extern int SetClassLong32(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateSolidBrush(uint crColor);

    [DllImport("user32.dll")]
    private static extern int FillRect(IntPtr hDC, ref Win32Rect lprc, IntPtr hbr);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hWnd, out Win32Rect lpRect);

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32Rect { public int Left, Top, Right, Bottom; }

    private IntPtr _darkBgBrush;

    private static IntPtr SetClassLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong)
    {
        if (IntPtr.Size == 8)
            return SetClassLongPtr64(hWnd, nIndex, dwNewLong);
        return new IntPtr(SetClassLong32(hWnd, nIndex, unchecked((int)dwNewLong.ToInt64())));
    }

    public MainWindow(
        Gh3Service gh3,
        SyncLogger logger,
        SecurityService security,
        FriendService friends,
        SaveManager saves,
        HoneycombCompilerService compiler,
        CloneHeroImportService cloneHero,
        AudioAnalysisService audioAnalysis,
        DemucsService demucs,
        SongCreatorService creator,
        NatPortMappingService nat,
        UpdateService updater,
        TemporarySessionService tempSession,
        ComponentUpdaterService compUpdater,
        int port,
        ChartDoctorService? chartDoctor = null,
        BetterGh3TweaksService? betterGh3Tweaks = null,
        DiscordRpcService? discordRpc = null,
        TunnelAndMeshService? tunnelService = null,
        CareerSaveScoreService? careerScores = null,
        OpenSpyService? openSpyService = null)
    {
        _gh3 = gh3;
        _logger = logger;
        _security = security;
        _friends = friends;
        _saves = saves;
        _compiler = compiler;
        _cloneHero = cloneHero;
        _audioAnalysis = audioAnalysis;
        _demucs = demucs;
        _creator = creator;
        _nat = nat;
        _updater = updater;
        _tempSession = tempSession;
        _compUpdater = compUpdater;
        _port = port;
        _chartDoctor = chartDoctor ?? new ChartDoctorService(compiler, logger);
        _betterGh3Tweaks = betterGh3Tweaks ?? new BetterGh3TweaksService(gh3, logger);
        _discordRpc = discordRpc;
        _tunnel = tunnelService ?? new TunnelAndMeshService(port, logger);
        _openSpy = openSpyService ?? new OpenSpyService();
        _careerScores = careerScores ?? new CareerSaveScoreService(gh3, saves, logger);
        _studioTools = new ChartStudioToolsService(creator, compiler, logger);
        _security.DownloadApprovalCallback = PromptHostDownloadApprovalAsync;
        _albumMeta = new AlbumArtMetadataService(logger);
        _practiceAudio = new PracticeAudioService(compiler, demucs, logger);
        _highwaySkins = new HighwaySkinService(gh3, logger);
        _ytDlp = new YtDlpImporterService(logger);
        _libraryHealth = new LibraryHealthService(gh3, _betterGh3Tweaks, saves, logger);
        _communityCharts = new CommunityChartService(logger);

        InitializeComponent();
        WindowFit.Attach(this);
        ApplyTheme(AppConfig.Current.ThemeMode, save: false);

        InitializeStageEmbers();
        _stageAnimTimer.Tick += StageAnimTimer_Tick;
        _stageToastTimer.Tick += (_, _) => HideStageToast();
        ApplyAnimationPreferences();

        _tunnel.TunnelStateChanged += _ => Dispatcher.BeginInvoke(RefreshMeshAndTunnelStatus);
        _careerScores.StartGh3ExitWatcher(scan => Dispatcher.BeginInvoke(() =>
        {
            if (scan.ScoresUpdated > 0)
            {
                RefreshSongsList();
                ShowStageToast("🏆 NEW CAREER SCORES!", scan.Summary, "#22C55E");
            }
        }));

        _tempSession.SessionCleanedUp += msg => Dispatcher.BeginInvoke(() =>
        {
            RefreshSongsList();
            RefreshTempSessionBanner();
            _trayIcon?.ShowBalloonTip(3000, "Temporary Lobby Session", msg,
                _tempSession.CurrentState.Active ? WinForms.ToolTipIcon.Warning : WinForms.ToolTipIcon.Info);
        });

        _friends.OnFriendRequestReceived += req => Dispatcher.BeginInvoke(() =>
        {
            RefreshFriendsList();
            AudioWaveformAndSfxService.PlayStarPowerChime();
            ShowStageToast(req.RequestLabel, $"{req.Username} ({req.FriendCode})", "#F97316");
        });

        _friends.OnFriendRequestAccepted += friend => Dispatcher.BeginInvoke(() =>
        {
            RefreshFriendsList();
            RefreshTrustedFriendDropdown();
            AudioWaveformAndSfxService.PlayFcFanfare();
            ShowStageToast(friend.IsTrusted ? "Trusted friend" : "Regular friend", $"{friend.Username} accepted your request!", "#22C55E");
        });

        _friends.OnFriendRemoved += code => Dispatcher.BeginInvoke(() => HandleFriendRemovedUi(code));

        if (FriendService.SignalingRelay != null)
        {
            SignalingRelayService.LocalCatalogProvider = () => _allSongs
                .Where(s => s.InstalledInGame == true).Take(400)
                .Select(s => (object)new { id = s.SongId, t = s.Title, a = s.Artist, b = 0 })
                .ToList();
            FriendService.SignalingRelay.OnLobbyNote += (code, id, kind, text) =>
                Dispatcher.BeginInvoke(() => ReceiveLobbyNote(code, id, kind, text));
            FriendService.SignalingRelay.OnPeerReadyChanged += (peer, ready, stamp, relay) =>
                Dispatcher.BeginInvoke(() => ReceiveReadiness(peer, ready, stamp, relay));
            FriendService.SignalingRelay.DirectReady = (peer, ready, stamp) =>
                Dispatcher.InvokeAsync(() => ReceiveReadiness(peer, ready, stamp, false)).Task;
            FriendService.SignalingRelay.OnReadyReceipt += (peer, stamp) =>
                Dispatcher.BeginInvoke(() => ConfirmReadiness(peer, stamp));
            FriendService.SignalingRelay.OnPeerRouletteRoll += (peerCode, seed, songIds) => Dispatcher.BeginInvoke(() => HandleRemotePeerRouletteRoll(peerCode, seed, songIds));
            FriendService.SignalingRelay.OnPeerActivityUpdated += (peerCode, activity, showcase) => Dispatcher.BeginInvoke(() =>
            {
                RefreshFriendsList();
                if (!string.Equals(activity, "Offline", StringComparison.OrdinalIgnoreCase))
                    _ = ProcessPendingQueuedDownloadsForPeerAsync(peerCode);
                else if (_ready.Peer == SignalingRelayService.NormalizeCode(peerCode))
                    ResetReadiness();
            });
            FriendService.SignalingRelay.OnPeerProfileUpdated += (peerCode, peerName, showcase, avatarB64, songCount) => Dispatcher.BeginInvoke(() =>
            {
                RefreshFriendsList();
                ShowStageToast("👤 FRIEND UPDATED", $"{peerName} updated their profile.", "#38BDF8");
            });
            FriendService.SignalingRelay.OnQueuedSongSyncNotify += (requesterCode, requesterName) => Dispatcher.BeginInvoke(() =>
            {
                ShowStageToast("📥 QUEUED SYNC REQUEST", $"{requesterName} queued songs from you while you were offline — sharing stays ready!", "#38BDF8");
            });
            FriendService.SignalingRelay.OnPeerPlayInvite += (peerCode, peerUsername, peerAddr) => Dispatcher.BeginInvoke(() =>
            {
                HandleRemotePeerPlayInvite(peerCode, peerUsername, peerAddr);
            });
            FriendService.SignalingRelay.OnPeerLobbyJoin += (peerCode, peerUsername, peerAddr) => Dispatcher.BeginInvoke(() =>
            {
                HandleRemoteLobbySessionJoin(peerCode, peerUsername, peerAddr);
            });
            FriendService.SignalingRelay.OnPeerUnfriended += code => Dispatcher.BeginInvoke(() => HandleFriendRemovedUi(code));
            FriendService.SignalingRelay.OnSupportReplyReceived += (tId, msgBody, rst, cat) => Dispatcher.BeginInvoke(() =>
            {
                ShowStageToast("💬 ADMIN SUPPORT REPLY", string.IsNullOrEmpty(rst) ? msgBody : $"Reset Code received in Support Chat: {rst}", "#38BDF8");
                _activeSupportRefreshCallback?.Invoke();
            });
            FriendService.SignalingRelay.OnGlobalBroadcastUpdated += ann => Dispatcher.BeginInvoke(() => ApplyGlobalAnnouncement(ann));
        }

        _playerTimer.Tick += PlayerTimer_Tick;
        _player.MediaEnded += (_, _) => { _isPlayerPlaying = false; PlayerPlayPauseBtn.Content = "▶"; };

        SourceInitialized += MainWindow_SourceInitialized;
        Loaded += MainWindow_Loaded;
        Closing += MainWindow_Closing;
        StateChanged += MainWindow_StateChanged;

        InitializeTrayIcon();
    }

    private void MainWindow_StateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized && AppConfig.Current.MinimizeToTray && !_isExplicitExit && !_isMinimizingToTray)
        {
            // Defer hide until after DWM finishes minimize transition so Windows restore renders cleanly
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (WindowState == WindowState.Minimized && AppConfig.Current.MinimizeToTray && !_isExplicitExit)
                    MinimizeToTray(showBalloonOnce: true);
            }), DispatcherPriority.Background);
        }
        else if (WindowState != WindowState.Minimized && AppConfig.Current.EnableUiAnimations && !_stageAnimTimer.IsEnabled)
        {
            _stageAnimTimer.Start();
        }
    }

    private void MainWindow_SourceInitialized(object? sender, EventArgs e)
    {
        ApplyWindowChromeTheme();
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
            {
                // Paint Win32 background #090A0F immediately so no white frame can ever appear
                _darkBgBrush = CreateSolidBrush(0x000F0A09); // BGR for #090A0F
                if (_darkBgBrush != IntPtr.Zero)
                {
                    SetClassLongPtr(hwnd, -10 /* GCLP_HBRBACKGROUND */, _darkBgBrush);
                }

                var source = HwndSource.FromHwnd(hwnd);
                source?.AddHook(WndProc);
            }
        }
        catch { }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WM_ERASEBKGND = 0x0014;
        if (msg == WM_ERASEBKGND && _darkBgBrush != IntPtr.Zero && wParam != IntPtr.Zero)
        {
            if (GetClientRect(hwnd, out var rc))
                FillRect(wParam, ref rc, _darkBgBrush);
            handled = true;
            return (IntPtr)1;
        }
        return IntPtr.Zero;
    }

    private void ApplyWindowChromeTheme()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            int dark = string.Equals(AppConfig.Current.ThemeMode, "Light", StringComparison.OrdinalIgnoreCase) ? 0 : 1;
            DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));
            DwmSetWindowAttribute(hwnd, 19, ref dark, sizeof(int)); // Windows 10 1809-1909
            if (dark == 1)
            {
                int capColor = 0x000F0A09; // DWMWA_CAPTION_COLOR (#090A0F)
                DwmSetWindowAttribute(hwnd, 35, ref capColor, sizeof(int));
            }
            int cornerPref = 2;
            DwmSetWindowAttribute(hwnd, 33, ref cornerPref, sizeof(int));
        }
        catch { }
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        CaptureCaptions(this);
        InitializeDashboard();
        RestoreStudioQueue();
        InitializeDrafts();
        Title = $"GH3-Sync v{UpdateService.CurrentAppVersion}";
        if (HeaderVersionBadge != null) HeaderVersionBadge.Text = $"v{UpdateService.CurrentAppVersion}";

        if (!string.IsNullOrWhiteSpace(AppConfig.Current.Language))
        {
            LocalizationService.SetLanguage(AppConfig.Current.Language);
            ApplyLocalizationStrings();
        }

        // Start Offline LAN UDP Auto-Discovery
        try
        {
            var lanDiscovery = new LanDiscoveryService(_port, _logger);
            lanDiscovery.PeerDiscovered += peer =>
            {
                Dispatcher.BeginInvoke(() =>
                {
                    ShowStageToast("🏠 LAN PLAYER FOUND", $"{peer.Username} discovered on local Wi-Fi/Ethernet!", "#38BDF8");
                });
            };
            lanDiscovery.Start();
        }
        catch { }

        // Initialize GPU Telemetry Display in Settings (refreshed once async probe completes)
        RefreshGpuTelemetryDisplay();

        if (AppConfig.Current.EnableHighPrecisionTimer)
        {
            EngineVaccineService.EnableHighPrecisionTimer();
        }

        // Purge any stale 169.254.* addresses from friends list & input boxes
        foreach (var fr in AppConfig.Current.Friends)
        {
            if (fr.LastAddress != null && fr.LastAddress.Contains("169.254."))
            {
                fr.LastAddress = "";
                AppConfig.Save();
            }
        }
        if (PeerAddressBox != null && PeerAddressBox.Text.Contains("169.254."))
        {
            PeerAddressBox.Text = "";
        }

        if (WhatsNewBanner != null)
        {
            if (AppConfig.Current.LastSeenWhatsNewVersion != UpdateService.CurrentAppVersion)
            {
                WhatsNewBanner.Visibility = Visibility.Visible;
                if (WhatsNewTitleText != null) WhatsNewTitleText.Text = $"🎸 GH3-Sync v{UpdateService.CurrentAppVersion} — Custom Song Studio & P2P Multiplayer Companion";
            }
            else
            {
                WhatsNewBanner.Visibility = Visibility.Collapsed;
            }
        }

        if (ClaimAccountBanner != null)
            ClaimAccountBanner.Visibility = AppConfig.Current.IsLegacyUnclaimedAccount
                ? Visibility.Visible
                : Visibility.Collapsed;

        RefreshAllUiState();
        _ = ScanSetupAsync(false);
        _ = RefreshOpenSpyReadinessAsync();
        if (FriendService.SignalingRelay != null)
        {
            _ = Task.Run(async () =>
            {
                var ann = await FriendService.SignalingRelay.FetchGlobalAnnouncementAsync();
                if (!string.IsNullOrWhiteSpace(ann))
                    _ = Dispatcher.BeginInvoke(() => ApplyGlobalAnnouncement(ann));
            });
        }

        // Defer legacy upgrade prompt & first-time save notice cleanly until first frame is rendered
        _ = Dispatcher.BeginInvoke(new Action(async () =>
        {
            if (AppConfig.Current.IsLegacyUnclaimedAccount && !_hasPromptedIncompleteSignup)
            {
                _hasPromptedIncompleteSignup = true;
                await Task.Delay(350);
                if (AppConfig.Current.IsLegacyUnclaimedAccount)
                {
                    OpenAccountClaimOrRecoveryDialog(0);
                }
            }
            if (!AppConfig.Current.HasAcknowledgedFirstTimeSaveNotice && _gh3.IsDetected && _gh3.IsFirstTimeCustomSetupNeeded())
            {
                var choice = WpfMessageBox.Show(
                    "First-Time Custom Songs Save Notice\n\n" +
                    "GH3-Sync detected that this Guitar Hero III installation has not yet completed the one-time custom songs save setup.\n\n" +
                    "The first time you add a custom song, Guitar Hero III will prompt you to reset your save file to create your custom profile. " +
                    "After that one-time reset, all future custom songs, imports, and P2P synced songs merge cleanly without resetting your saves again.\n\n" +
                    "Would you like GH3-Sync to back up your current vanilla career save right now?",
                    "GH3-Sync — First-Time Save Protection",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Information);

                if (choice == MessageBoxResult.Yes)
                {
                    try
                    {
                        var snap = _saves.BackupCurrentSaves("Vanilla Career Backup (First Launch)", "Vanilla Career Backup", _gh3.GamePath);
                        RefreshSaveBackups();
                        WpfMessageBox.Show($"Backed up your vanilla career save ('{snap.ProfileName}', {snap.FileCount} files) to Career Saves!",
                            "Backup Created", MessageBoxButton.OK, MessageBoxImage.Information);
                    }
                    catch { }
                }

                AppConfig.Current.HasAcknowledgedFirstTimeSaveNotice = true;
                AppConfig.Save();
            }

            ShowFirstVisit();
            if (AppConfig.Current.AutoCheckUpdates)
            {
                await RunUpdateCheckAsync(silentIfUpToDate: true);
            }
        }), DispatcherPriority.ApplicationIdle);
    }

    private void DismissWhatsNewBanner_Click(object sender, RoutedEventArgs e)
    {
        if (WhatsNewBanner != null) WhatsNewBanner.Visibility = Visibility.Collapsed;
        AppConfig.Current.LastSeenWhatsNewVersion = UpdateService.CurrentAppVersion;
        AppConfig.Save();
    }

    public void RefreshGpuTelemetryDisplay()
    {
        try
        {
            if (GpuTelemetryNameText != null)
                GpuTelemetryNameText.Text = GpuAccelerationService.GpuName;
            GpuTelemetryStatusBadge.Text = GpuAccelerationService.GetStatusBadge();
            GpuTelemetryDriverText.Text = $"Driver {GpuAccelerationService.GpuDriverVersion} • {GpuAccelerationService.ComputeStatus}";
            if (SettingsGpuToggle.IsChecked != AppConfig.Current.EnableGpuAcceleration)
                SettingsGpuToggle.IsChecked = AppConfig.Current.EnableGpuAcceleration;
            if (SettingsGpuStatusLabel != null)
                SettingsGpuStatusLabel.Text = GpuAccelerationService.GetStatusBadge() + "\n" + GpuAccelerationService.ComputeStatus;
        }
        catch { }
    }

    public void RestoreFromTrayOrActivate()
    {
        RestoreWindow();
    }

    private void InitializeTrayIcon()
    {
        try
        {
            var menu = new WinForms.ContextMenuStrip();
            menu.Items.Add("Open GH3-Sync", null, (_, _) => Dispatcher.BeginInvoke(RestoreWindow));
            menu.Items.Add("Launch Guitar Hero III", null, (_, _) => Dispatcher.BeginInvoke(() => LaunchGh3Btn_Click(this, new RoutedEventArgs())));
            menu.Items.Add("Check for Updates", null, (_, _) => Dispatcher.BeginInvoke(async () =>
            {
                RestoreWindow();
                await RunUpdateCheckAsync(silentIfUpToDate: false);
            }));
            menu.Items.Add(new WinForms.ToolStripSeparator());
            menu.Items.Add("Exit GH3-Sync", null, (_, _) => Dispatcher.BeginInvoke(ExitApplication));

            System.Drawing.Icon? trayIco = null;
            try
            {
                var streamInfo = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/GH3-Sync;component/Assets/app_icon.ico"));
                if (streamInfo != null) trayIco = new System.Drawing.Icon(streamInfo.Stream);
            }
            catch { }
            if (trayIco == null && !string.IsNullOrEmpty(Environment.ProcessPath))
            {
                try { trayIco = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath); } catch { }
            }

            _trayIcon = new WinForms.NotifyIcon
            {
                Text = $"GH3-Sync v{UpdateService.CurrentAppVersion}",
                Icon = trayIco ?? System.Drawing.SystemIcons.Application,
                ContextMenuStrip = menu,
                Visible = true
            };
            _trayIcon.MouseClick += (_, e) =>
            {
                if (e.Button == WinForms.MouseButtons.Left)
                    Dispatcher.BeginInvoke(RestoreWindow);
            };
            _trayIcon.DoubleClick += (_, _) => Dispatcher.BeginInvoke(RestoreWindow);
        }
        catch { }
    }

    private void MinimizeToTray(bool showBalloonOnce = false)
    {
        if (_isMinimizingToTray || _isExplicitExit) return;
        _isMinimizingToTray = true;
        try
        {
            _stageAnimTimer.Stop();
            if (WindowState != WindowState.Minimized)
                WindowState = WindowState.Minimized;
            ShowInTaskbar = false;
            if (IsVisible) Hide();
            if (_trayIcon != null)
            {
                _trayIcon.Visible = true;
                if (showBalloonOnce && !_hasShownTrayBalloonThisSession)
                {
                    _hasShownTrayBalloonThisSession = true;
                    _trayIcon.ShowBalloonTip(1800, "GH3-Sync Minimized to Tray",
                        "Still running in background so friends can connect, invite & sync.\nClick the tray icon to reopen or right-click to Exit.",
                        WinForms.ToolTipIcon.Info);
                }
            }
        }
        catch { }
        finally
        {
            _isMinimizingToTray = false;
        }
    }

    private void RestoreWindow()
    {
        try
        {
            _isMinimizingToTray = false;
            ShowInTaskbar = true;
            if (!IsVisible) Show();
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Topmost = true;
            Topmost = false;
            Activate();
            Focus();
            if (AppConfig.Current.EnableUiAnimations && !_stageAnimTimer.IsEnabled)
                _stageAnimTimer.Start();
        }
        catch { }
    }

    private void InitializeStageEmbers()
    {
        if (StageEmbersCanvas == null) return;
        StageEmbersCanvas.Children.Clear();
        _stageEmbers.Clear();
        var rng = new Random(7373);
        for (int i = 0; i < 22; i++)
        {
            double size = 3.0 + rng.NextDouble() * 4.5;
            var baseCol = i % 3 == 0 ? WpfColor.FromRgb(249, 115, 22)
                        : i % 3 == 1 ? WpfColor.FromRgb(251, 191, 36)
                        : VizFretColors[i % VizFretColors.Length];
            var dot = new System.Windows.Shapes.Ellipse
            {
                Width = size,
                Height = size,
                Fill = new SolidColorBrush(WpfColor.FromArgb(175, baseCol.R, baseCol.G, baseCol.B)),
                IsHitTestVisible = false
            };
            double x = rng.NextDouble() * 1150.0;
            double y = rng.NextDouble() * 820.0;
            double vy = 0.55 + rng.NextDouble() * 1.15;
            double drift = 0.35 + rng.NextDouble() * 0.9;
            double phase = rng.NextDouble() * Math.PI * 2;
            Canvas.SetLeft(dot, x);
            Canvas.SetTop(dot, y);
            StageEmbersCanvas.Children.Add(dot);
            _stageEmbers.Add((dot, x, y, vy, drift, phase));
        }
    }

    private void ApplyAnimationPreferences()
    {
        bool enabled = AppConfig.Current.EnableUiAnimations;
        if (StageSpotlightOverlay != null)
            StageSpotlightOverlay.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        if (StageEmbersCanvas != null)
            StageEmbersCanvas.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        if (TopFretShimmer != null)
            TopFretShimmer.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;

        if (enabled)
        {
            if (!_stageAnimTimer.IsEnabled) _stageAnimTimer.Start();
        }
        else
        {
            _stageAnimTimer.Stop();
            if (GameStatusDot != null) GameStatusDot.Opacity = 1.0;
            if (RockMeterNeedleRotate != null) RockMeterNeedleRotate.Angle = _rockMeterTargetAngle;
            if (PlayerVisualizerCanvas != null) PlayerVisualizerCanvas.Children.Clear();
        }
    }

    private void StageAnimTimer_Tick(object? sender, EventArgs e)
    {
        if (!IsVisible || WindowState == WindowState.Minimized) return;
        _animPhase += 0.055;

        // 1. Flowing 5-fret top neon shimmer
        if (TopFretShimmerX != null)
        {
            double span = Math.Max(1200, ActualWidth + 320);
            TopFretShimmerX.X = ((_animPhase * 95.0) % span) - 280.0;
        }

        // 2. Softly drifting 5-color concert stage spotlights
        if (StageSpot1 != null && StageSpot2 != null)
        {
            Canvas.SetLeft(StageSpot1, 10 + Math.Sin(_animPhase * 0.28) * 180);
            Canvas.SetTop(StageSpot1, -180 + Math.Cos(_animPhase * 0.22) * 70);
            Canvas.SetLeft(StageSpot2, Math.Max(320, ActualWidth * 0.44) + Math.Cos(_animPhase * 0.24) * 160);
            Canvas.SetTop(StageSpot2, 130 + Math.Sin(_animPhase * 0.30) * 85);
            if (StageSpot3 != null)
            {
                Canvas.SetLeft(StageSpot3, Math.Max(180, ActualWidth * 0.25) + Math.Sin(_animPhase * 0.19) * 140);
                Canvas.SetTop(StageSpot3, -120 + Math.Cos(_animPhase * 0.25) * 55);
            }
            if (StageSpot4 != null)
            {
                Canvas.SetLeft(StageSpot4, -80 + Math.Cos(_animPhase * 0.21) * 110);
                Canvas.SetTop(StageSpot4, Math.Max(220, ActualHeight * 0.36) + Math.Sin(_animPhase * 0.26) * 75);
            }
            if (StageSpot5 != null)
            {
                Canvas.SetLeft(StageSpot5, Math.Max(500, ActualWidth * 0.62) + Math.Sin(_animPhase * 0.23) * 140);
                Canvas.SetTop(StageSpot5, -130 + Math.Cos(_animPhase * 0.27) * 60);
            }
        }

        // 3. Rising "Lou's Inferno" Concert Stage Embers & Floating 5-Fret Sparks
        if (StageEmbersCanvas != null && StageEmbersCanvas.Visibility == Visibility.Visible && _stageEmbers.Count > 0)
        {
            double cw = Math.Max(900, StageEmbersCanvas.ActualWidth);
            double ch = Math.Max(680, StageEmbersCanvas.ActualHeight);
            for (int i = 0; i < _stageEmbers.Count; i++)
            {
                var p = _stageEmbers[i];
                double ny = p.Y - p.Vy;
                double nx = p.X + Math.Sin(_animPhase * p.Drift + p.Phase) * 0.55;
                if (ny < -12)
                {
                    ny = ch + 10;
                    nx = ((p.X + 173) % cw);
                }
                double alphaNorm = Math.Clamp(ny / ch, 0.0, 1.0);
                p.Dot.Opacity = Math.Sin(alphaNorm * Math.PI) * 0.72;
                Canvas.SetLeft(p.Dot, nx);
                Canvas.SetTop(p.Dot, ny);
                _stageEmbers[i] = (p.Dot, nx, ny, p.Vy, p.Drift, p.Phase);
            }
        }

        // 4. Iconic GH3 Rock Meter live needle animation + REAL beat-reactive bounce during audio preview!
        if (RockMeterNeedleRotate != null)
        {
            double realEnergy = (_isPlayerPlaying && _player.NaturalDuration.HasTimeSpan)
                ? AudioWaveformAndSfxService.SampleEnergyAt(_activeWaveform, _player.Position.TotalSeconds, _player.NaturalDuration.TimeSpan.TotalSeconds)
                : 0.5;
            double beatBounce = _isPlayerPlaying
                ? (realEnergy - 0.35) * 18.0 + Math.Sin(_animPhase * 3.0) * 3.0
                : Math.Sin(_animPhase * 0.85) * 2.2;
            double desired = Math.Clamp(_rockMeterTargetAngle + beatBounce, -52, 54);
            _rockMeterCurrentAngle += (desired - _rockMeterCurrentAngle) * 0.22;
            RockMeterNeedleRotate.Angle = _rockMeterCurrentAngle;
        }

        // 5. Status dot live heartbeat pulse
        if (GameStatusDot != null)
            GameStatusDot.Opacity = 0.62 + 0.38 * Math.Abs(Math.Sin(_animPhase * 0.9));

        // 6. Real-time 5-Fret Neon Audio Spectrum Visualizer + Spinning Vinyl Disc
        if (AudioPlayerBar != null && AudioPlayerBar.Visibility == Visibility.Visible)
        {
            if (PlayerVisualizerCanvas != null) RenderAudioVisualizerFrame();
            if (PlayerVinylAngle != null && _isPlayerPlaying)
            {
                _vinylAngle = (_vinylAngle + 3.2) % 360.0;
                PlayerVinylAngle.Angle = _vinylAngle;
            }
        }
    }

    private void UpdateRockMeterAndMultiplier(bool isBetterGh3, bool isValid, int songCount)
    {
        bool online = AppConfig.Current.P2pOnlineEnabled;
        bool tunnel = _tunnel.IsTunnelActive;
        int mult = 1;
        if (isValid) mult++;
        if (isBetterGh3) mult++;
        if (songCount > 0) mult++;
        bool starPower = isBetterGh3 && songCount >= 3 && (online || tunnel);

        if (starPower)
        {
            _rockMeterTargetAngle = 50.0;
            if (RockMeterStateText != null) { RockMeterStateText.Text = "⚡ STAR"; RockMeterStateText.Foreground = new SolidColorBrush(WpfColor.FromRgb(56, 189, 248)); }
            if (SidebarMultiplierText != null) { SidebarMultiplierText.Text = "8x"; SidebarMultiplierText.Foreground = new SolidColorBrush(WpfColor.FromRgb(125, 211, 252)); }
            if (SidebarMultiplierRing != null) SidebarMultiplierRing.BorderBrush = new SolidColorBrush(WpfColor.FromRgb(56, 189, 248));
        }
        else if (isBetterGh3)
        {
            _rockMeterTargetAngle = 38.0;
            if (RockMeterStateText != null) { RockMeterStateText.Text = "GREEN"; RockMeterStateText.Foreground = new SolidColorBrush(WpfColor.FromRgb(34, 197, 94)); }
            if (SidebarMultiplierText != null) { SidebarMultiplierText.Text = $"{mult}x"; SidebarMultiplierText.Foreground = new SolidColorBrush(WpfColor.FromRgb(110, 231, 183)); }
            if (SidebarMultiplierRing != null) SidebarMultiplierRing.BorderBrush = new SolidColorBrush(WpfColor.FromRgb(34, 197, 94));
        }
        else if (isValid)
        {
            _rockMeterTargetAngle = 4.0;
            if (RockMeterStateText != null) { RockMeterStateText.Text = "YELLOW"; RockMeterStateText.Foreground = new SolidColorBrush(WpfColor.FromRgb(234, 179, 8)); }
            if (SidebarMultiplierText != null) { SidebarMultiplierText.Text = $"{mult}x"; SidebarMultiplierText.Foreground = new SolidColorBrush(WpfColor.FromRgb(253, 224, 71)); }
            if (SidebarMultiplierRing != null) SidebarMultiplierRing.BorderBrush = new SolidColorBrush(WpfColor.FromRgb(234, 179, 8));
        }
        else
        {
            _rockMeterTargetAngle = -42.0;
            if (RockMeterStateText != null) { RockMeterStateText.Text = "RED"; RockMeterStateText.Foreground = new SolidColorBrush(WpfColor.FromRgb(239, 68, 68)); }
            if (SidebarMultiplierText != null) { SidebarMultiplierText.Text = "1x"; SidebarMultiplierText.Foreground = new SolidColorBrush(WpfColor.FromRgb(252, 165, 165)); }
            if (SidebarMultiplierRing != null) SidebarMultiplierRing.BorderBrush = new SolidColorBrush(WpfColor.FromRgb(239, 68, 68));
        }

        if (!AppConfig.Current.EnableUiAnimations && RockMeterNeedleRotate != null)
            RockMeterNeedleRotate.Angle = _rockMeterTargetAngle;
    }

    public void ShowStageToast(string headline, string detail, string accentHex = "#F97316")
    {
        if (StageToastBanner == null) return;
        RecordNotification(headline, detail);
        try
        {
            var col = (WpfColor)System.Windows.Media.ColorConverter.ConvertFromString(accentHex);
            StageToastHeadline.Text = headline;
            StageToastHeadline.Foreground = new SolidColorBrush(col);
            StageToastDetail.Text = detail;
            StageToastBanner.BorderBrush = new SolidColorBrush(col);
            StageToastBanner.Visibility = Visibility.Visible;

            if (AppConfig.Current.EnableUiAnimations)
            {
                var dur = TimeSpan.FromMilliseconds(220);
                var ease = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut };
                StageToastBanner.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(0, 1, dur) { EasingFunction = ease });
                StageToastTranslate.BeginAnimation(TranslateTransform.YProperty, new System.Windows.Media.Animation.DoubleAnimation(26, 0, dur) { EasingFunction = ease });
            }
            else
            {
                StageToastBanner.Opacity = 1;
                StageToastTranslate.Y = 0;
            }

            _stageToastTimer.Stop();
            _stageToastTimer.Start();
        }
        catch { }
    }

    private void HideStageToast()
    {
        _stageToastTimer.Stop();
        if (StageToastBanner == null) return;
        if (!AppConfig.Current.EnableUiAnimations)
        {
            StageToastBanner.Visibility = Visibility.Collapsed;
            return;
        }
        var anim = new System.Windows.Media.Animation.DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(200));
        anim.Completed += (_, _) => StageToastBanner.Visibility = Visibility.Collapsed;
        StageToastBanner.BeginAnimation(OpacityProperty, anim);
    }

    private static readonly WpfColor[] VizFretColors =
    {
        WpfColor.FromRgb(34, 197, 94),   // Green
        WpfColor.FromRgb(239, 68, 68),   // Red
        WpfColor.FromRgb(234, 179, 8),   // Yellow
        WpfColor.FromRgb(59, 130, 246),  // Blue
        WpfColor.FromRgb(249, 115, 22),  // Orange
    };

    private static readonly WpfBrush[] _vizBrushesFrozen =
    {
        MakeFrozenBrush(34, 197, 94),
        MakeFrozenBrush(239, 68, 68),
        MakeFrozenBrush(234, 179, 8),
        MakeFrozenBrush(59, 130, 246),
        MakeFrozenBrush(249, 115, 22),
    };
    private static readonly WpfBrush _vuGreenBrush = MakeFrozenBrush(34, 197, 94);
    private static readonly WpfBrush _vuAmberBrush = MakeFrozenBrush(245, 158, 11);
    private static readonly WpfBrush _vuRedBrush = MakeFrozenBrush(239, 68, 68);
    private static readonly WpfBrush _vuDimBrush = MakeFrozenBrush(71, 85, 105, 40);

    private System.Windows.Shapes.Rectangle[]? _vizBarRects;
    private System.Windows.Shapes.Rectangle[]? _vuSegRects;
    private bool _vizIdleRendered = false;

    private void EnsureVisualizerElements()
    {
        const int bars = 15;
        if (_vizBarRects == null || PlayerVisualizerCanvas.Children.Count != bars)
        {
            PlayerVisualizerCanvas.Children.Clear();
            _vizBarRects = new System.Windows.Shapes.Rectangle[bars];
            const double barW = 5.0;
            const double gap = 2.2;
            const double maxH = 26.0;
            for (int i = 0; i < bars; i++)
            {
                var rect = new System.Windows.Shapes.Rectangle
                {
                    Width = barW,
                    Height = 3.0,
                    RadiusX = 2,
                    RadiusY = 2,
                    Fill = _vizBrushesFrozen[Math.Clamp(i / 3, 0, 4)]
                };
                Canvas.SetLeft(rect, i * (barW + gap));
                Canvas.SetTop(rect, maxH - 3.0);
                PlayerVisualizerCanvas.Children.Add(rect);
                _vizBarRects[i] = rect;
            }
        }

        if (PlayerVuMeterCanvas != null && (_vuSegRects == null || PlayerVuMeterCanvas.Children.Count != 12))
        {
            PlayerVuMeterCanvas.Children.Clear();
            _vuSegRects = new System.Windows.Shapes.Rectangle[12];
            const double segW = 44.0;
            const double segH = 1.6;
            const double segGap = 0.5;
            for (int s = 0; s < 12; s++)
            {
                var segRect = new System.Windows.Shapes.Rectangle
                {
                    Width = segW,
                    Height = segH,
                    RadiusX = 0.5,
                    RadiusY = 0.5,
                    Fill = _vuDimBrush
                };
                Canvas.SetLeft(segRect, 2.0);
                Canvas.SetTop(segRect, 25.0 - (s * (segH + segGap)));
                PlayerVuMeterCanvas.Children.Add(segRect);
                _vuSegRects[s] = segRect;
            }
        }
    }

    private void RenderAudioVisualizerFrame()
    {
        if (!_isPlayerPlaying && _vizIdleRendered) return;

        EnsureVisualizerElements();
        const double maxH = 26.0;
        double energyBoost = (_isPlayerPlaying && _player.NaturalDuration.HasTimeSpan)
            ? AudioWaveformAndSfxService.SampleEnergyAt(_activeWaveform, _player.Position.TotalSeconds, _player.NaturalDuration.TimeSpan.TotalSeconds)
            : 0.5;

        if (_vizBarRects != null)
        {
            for (int i = 0; i < _vizBarRects.Length; i++)
            {
                double wave = Math.Abs(Math.Sin(_animPhase * (1.8 + (i % 5) * 0.45) + i * 0.75) * Math.Cos(_animPhase * 0.9 + i * 0.3));
                double level = _isPlayerPlaying
                    ? Math.Clamp(0.16 + energyBoost * (0.45 + 0.55 * wave), 0.12, 1.0)
                    : 0.12;
                double bh = Math.Max(3.0, level * maxH);
                var rect = _vizBarRects[i];
                if (Math.Abs(rect.Height - bh) > 0.25)
                {
                    rect.Height = bh;
                    Canvas.SetTop(rect, maxH - bh);
                }
            }
        }

        if (_vuSegRects != null)
        {
            int litCount = _isPlayerPlaying ? (int)Math.Clamp(Math.Round(energyBoost * 12.0), 1, 12) : 1;
            for (int s = 0; s < _vuSegRects.Length; s++)
            {
                bool isLit = s < litCount;
                var targetFill = !isLit ? _vuDimBrush : (s >= 10 ? _vuRedBrush : (s >= 6 ? _vuAmberBrush : _vuGreenBrush));
                if (!ReferenceEquals(_vuSegRects[s].Fill, targetFill))
                    _vuSegRects[s].Fill = targetFill;
            }
        }

        _vizIdleRendered = !_isPlayerPlaying;
    }

    private void AnimatePanelEntrance(UIElement panel)
    {
        if (!AppConfig.Current.EnableUiAnimations) return;
        try
        {
            var tt = new TranslateTransform(0, 22);
            panel.RenderTransform = tt;
            panel.Opacity = 0;
            var dur = TimeSpan.FromMilliseconds(240);
            var ease = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut };
            panel.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(0, 1, dur) { EasingFunction = ease });
            tt.BeginAnimation(TranslateTransform.YProperty, new System.Windows.Media.Animation.DoubleAnimation(22, 0, dur) { EasingFunction = ease });
        }
        catch { }
    }

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        bool ctrl = (System.Windows.Input.Keyboard.Modifiers & System.Windows.Input.ModifierKeys.Control) != 0;
        if (e.Key == System.Windows.Input.Key.F11 || (_fullscreen && e.Key == System.Windows.Input.Key.Escape &&
            HomeBell.IsChecked != true && !CommandPaletteOverlay.IsVisible && System.Windows.Input.Keyboard.FocusedElement is not System.Windows.Controls.ComboBox { IsDropDownOpen: true }))
        {
            if (!e.IsRepeat) Fullscreen_Click(this, e);
            e.Handled = true;
            return;
        }
        if (ctrl && e.Key == System.Windows.Input.Key.B)
        {
            SidebarColumn.Width = new GridLength(SidebarColumn.ActualWidth > 0 ? 0 : 228);
            e.Handled = true;
            return;
        }
        bool shift = (System.Windows.Input.Keyboard.Modifiers & System.Windows.Input.ModifierKeys.Shift) != 0;

        if (ctrl && shift && e.Key == System.Windows.Input.Key.X)
        {
            EngineVaccineService.TriggerPanicAirGap();
            WpfMessageBox.Show("EMERGENCY AIR-GAP ACTIVATED!\n\nAll external network ports, UPnP mappings, and P2P sync tunnels have been terminated and blackholed.", "AIR-GAP SHIELD", MessageBoxButton.OK, MessageBoxImage.Warning);
            e.Handled = true;
            return;
        }

        if (ctrl && e.Key == System.Windows.Input.Key.K)
        {
            OpenCommandPalette();
            e.Handled = true;
            return;
        }
        if (e.Key == System.Windows.Input.Key.Escape && HomeBell.IsChecked == true && !CommandPaletteOverlay.IsVisible) { CloseNotices(sender, e); e.Handled = true; return; }
        if (e.Key == System.Windows.Input.Key.Escape && CommandPaletteOverlay != null && CommandPaletteOverlay.Visibility == Visibility.Visible)
        {
            CloseCommandPalette();
            e.Handled = true;
            return;
        }
        if (ctrl && e.Key == System.Windows.Input.Key.F)
        {
            NavCustoms.IsChecked = true;
            SongSearchBox.Focus();
            SongSearchBox.SelectAll();
            e.Handled = true;
            return;
        }
        if (e.Key == System.Windows.Input.Key.F5)
        {
            RefreshSongsList();
            e.Handled = true;
            return;
        }
        if (ctrl && e.Key >= System.Windows.Input.Key.D1 && e.Key <= System.Windows.Input.Key.D8)
        {
            var navs = new[] { NavCustoms, NavCreator, NavAiTools, NavFriends, NavP2P, NavImport, NavSaves, NavSettings };
            int idx = e.Key - System.Windows.Input.Key.D1;
            if (idx >= 0 && idx < navs.Length) navs[idx].IsChecked = true;
            e.Handled = true;
            return;
        }
        if (e.Key == System.Windows.Input.Key.Space && AudioPlayerBar.Visibility == Visibility.Visible &&
            System.Windows.Input.Keyboard.FocusedElement is not (System.Windows.Controls.Primitives.TextBoxBase
                or PasswordBox or System.Windows.Controls.Primitives.ButtonBase or System.Windows.Controls.Primitives.Selector
                or System.Windows.Controls.ListBoxItem or System.Windows.Controls.MenuItem))
        {
            PlayerPlayPauseBtn_Click(sender, new RoutedEventArgs());
            e.Handled = true;
        }
    }

    public void ExitApplication()
    {
        if (_isExiting) return;
        _isExiting = true;
        _stageAnimTimer?.Stop();
        _isExplicitExit = true;
        StopAudioPreview();
        try { _tempSession?.EndSessionAndCleanup(); } catch { }
        try { _pollingTester?.Dispose(); } catch { }
        try { _tunnel?.StopTunnel(); } catch { }
        TunnelAndMeshService.KillAllOrphanCloudflaredProcesses();
        try { if (_trayIcon != null) { _trayIcon.Visible = false; _trayIcon.Dispose(); } } catch { }
        System.Windows.Application.Current.Shutdown();
    }

    private bool _isExplicitExit = false;

    private void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!_isExplicitExit && AppConfig.Current.MinimizeToTray)
        {
            e.Cancel = true;
            MinimizeToTray(showBalloonOnce: true);
            return;
        }

        ExitApplication();
    }

    // ==================== LAUNCH GH3 & HYPERLINKS ====================
    private void LaunchGh3Btn_Click(object sender, RoutedEventArgs e)
    {
        LaunchGh3(skipAudioAlert: false);
    }

    private void LaunchGh3(bool skipAudioAlert = false)
    {
        var gh3Exe = Path.Combine(_gh3.GamePath ?? "", "GH3.exe");
        if (!File.Exists(gh3Exe))
        {
            WpfMessageBox.Show("GH3.exe was not found in your configured game folder. Open Settings to set your Guitar Hero III path.",
                "Launch Guitar Hero III", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try
        {
            if (!_tempSession.PrepareForLaunch())
            {
                ShowStageToast("Cleanup incomplete", "Retry lobby cleanup before launching GH3.", "#F59E0B");
                return;
            }

            if (!_tempSession.CurrentState.Active && !string.IsNullOrWhiteSpace(_gh3.GamePath))
            {
                try { CustomsPakService.RepairCustomsPakIfCorrupted(_gh3.GamePath, _logger); } catch { }
            }

            var lobbySongs = _allSongs.Where(s => s.IsInLobbySetlist).ToList();
            foreach (var ls in lobbySongs)
            {
                if (!LibraryVerification.HasGameAudio(_gh3.MusicPath, ls.SongId))
                    _logger.LogWarn($"[PRE-FLIGHT] Lobby song '{ls.Title}' has missing or empty installed audio (.fsb.xen or .dat.xen).");
            }

            bool coreOk = File.Exists(Path.Combine(_gh3.GamePath ?? "", "PLUGINS", "core.dll"));
            if (AppConfig.Current.UseOpenSpyMultiplayer)
            {
                if (_nat != null && _nat.IsMapped && !_nat.AreGameSpyUdpPortsMapped)
                    _ = _nat.MapOpenSpyGameSpyPortsAsync();
                if (!OpenSpyService.IsOpenSpyHostsConfigured())
                    _logger.LogWarn("[OPENSPY] Pre-flight check: OpenSpy Windows hosts redirect is not active yet.");
            }
            string openSpyNote = OpenSpyService.IsOpenSpyHostsConfigured() ? " • OpenSpy Online Ready" : "";
            ShowStageToast("🎸 LAUNCHING GUITAR HERO III!",
                $"{(coreOk ? "BetterGH3 core.dll Verified" : "Vanilla GH3")} • {_allSongs.Count} Customs Armed • {lobbySongs.Count} Lobby Songs Ready{openSpyNote}",
                "#22C55E");
            if (!skipAudioAlert)
            {
                AudioWaveformAndSfxService.PlayCompilePowerChord();
            }

            StopAudioPreview();
            Process.Start(new ProcessStartInfo
            {
                FileName = gh3Exe,
                WorkingDirectory = Path.GetDirectoryName(gh3Exe),
                UseShellExecute = true
            });
            _logger.LogInfo("[LAUNCHER] Launched GH3.exe");
            if (AppConfig.Current.MinimizeOnGameLaunch)
                MinimizeToTray(showBalloonOnce: false);
        }
        catch (Exception ex)
        {
            WpfMessageBox.Show($"Could not launch GH3.exe: {ex.Message}", "Launch Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void Hyperlink_RequestNavigate(object sender, RequestNavigateEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = e.Uri.AbsoluteUri, UseShellExecute = true });
        }
        catch { }
        e.Handled = true;
    }

    // ==================== DRAG & DROP ANYWHERE ====================
    private void Window_DragOver(object sender, System.Windows.DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop)
            ? System.Windows.DragDropEffects.Copy
            : System.Windows.DragDropEffects.None;
        e.Handled = true;
    }

    private async void Window_Drop(object sender, System.Windows.DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop)) return;
        var dropped = e.Data.GetData(System.Windows.DataFormats.FileDrop) as string[];
        if (dropped == null || dropped.Length == 0) return;

        var audioExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".mp3", ".wav", ".ogg", ".flac" };
        var chartExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".chart", ".mid", ".midi" };
        var archiveExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".gh3pack", ".gh3song", ".sgh" };

        var droppedAudios = dropped.Where(p => File.Exists(p) && audioExts.Contains(Path.GetExtension(p))).ToList();
        var droppedCharts = dropped.Where(p => File.Exists(p) && chartExts.Contains(Path.GetExtension(p))).ToList();
        var droppedImportables = dropped.Where(p =>
            (Directory.Exists(p) && CloneHeroImportService.IsCloneHeroFolder(p)) ||
            (File.Exists(p) && (Path.GetExtension(p).Equals(".sng", StringComparison.OrdinalIgnoreCase) ||
                                Path.GetExtension(p).Equals(".zip", StringComparison.OrdinalIgnoreCase) ||
                                archiveExts.Contains(Path.GetExtension(p))))).ToList();

        // 1. Multiple audio files dropped -> auto-populate interactive Batch Queue!
        if (droppedAudios.Count >= 2)
        {
            NavCreator.IsChecked = true;
            CrProgressLabel.Text = $"Queueing {droppedAudios.Count} dropped audio files...";
            int added = 0;
            foreach (var audioPath in droppedAudios)
            {
                var (artist, title) = ParseArtistTitleFromFileName(audioPath);
                double bpm = 120.0;
                try
                {
                    var analysis = await Task.Run(() => _audioAnalysis.AnalyzeAudio(audioPath));
                    if (analysis.Success && analysis.Bpm > 30) bpm = analysis.Bpm;
                }
                catch { }

                var req = new SongCreationRequest
                {
                    Title = title,
                    Artist = artist,
                    Album = "",
                    Year = int.TryParse(CrYearBox.Text, out var y) ? y : DateTime.Now.Year,
                    Genre = string.IsNullOrWhiteSpace(CrGenreBox.Text) ? "Rock" : CrGenreBox.Text.Trim(),
                    Charter = string.IsNullOrWhiteSpace(CrCharterBox.Text) ? "Mad Scientist" : CrCharterBox.Text.Trim(),
                    Bpm = bpm,
                    PreviewStartMs = 5000,
                    AutoDetectBpm = true,
                    UseVariableTempoMap = CrVariableTempoChk.IsChecked == true,
                    ChartFeel = (CrFeelCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Standard",
                    InstrumentFocus = GetSelectedFocusValue(),
                    AudioMixMode = GetSelectedAudioModeValue(),
                    AutoGenerateChart = true,
                    SeparateStemsWithDemucs = CrSeparateStemsChk.IsChecked == true && _demucs.GetStatus().IsInstalled,
                    AutoCompile = CrAutoCompileChk.IsChecked == true
                };
                _batchQueue.Add(new QueuedSongItem(req, audioPath, null));
                added++;
                CrProgressLabel.Text = $"Queued {added}/{droppedAudios.Count}: {artist} - {title} ({bpm:F1} BPM)";
            }

            CrProgressLabel.Text = $"Added {added} songs to Batch Queue! Click Edit on any card to customize or click Compile Batch Queue.";
            RenderBatchQueue();
            return;
        }

        // 2. Single audio (+ optional paired chart) dropped
        if (droppedAudios.Count == 1)
        {
            NavCreator.IsChecked = true;
            await LoadAudioIntoCreatorAsync(droppedAudios[0], overwriteTitleArtist: true);
            if (droppedCharts.Count > 0)
            {
                ModeUploadRadio.IsChecked = true;
                CrChartPathBox.Text = droppedCharts[0];
            }
            return;
        }

        // 3. Single chart/MIDI dropped
        if (droppedCharts.Count > 0 && droppedImportables.Count == 0)
        {
            NavCreator.IsChecked = true;
            ModeUploadRadio.IsChecked = true;
            CrChartPathBox.Text = droppedCharts[0];
            return;
        }

        // 4. One or more .sng / .zip / .gh3song / .gh3pack / Clone Hero folders dropped -> import ALL sequentially!
        if (droppedImportables.Count > 0)
        {
            NavImport.IsChecked = true;
            int total = droppedImportables.Count;
            int okCount = 0;
            for (int i = 0; i < total; i++)
            {
                var item = droppedImportables[i];
                if (Directory.Exists(item))
                {
                    ChImportStatusText.Text = total > 1 ? $"[{i + 1}/{total}] Converting Clone Hero folder '{Path.GetFileName(item)}'..." : "Starting Clone Hero conversion...";
                    if (await RunCloneHeroImportAsync(item)) okCount++;
                    continue;
                }

                var ext = Path.GetExtension(item).ToLowerInvariant();
                if (ext == ".sng")
                {
                    ChImportStatusText.Text = total > 1 ? $"[{i + 1}/{total}] Converting '{Path.GetFileName(item)}'..." : "Starting Clone Hero conversion...";
                    if (await RunCloneHeroImportAsync(item)) okCount++;
                }
                else if (archiveExts.Contains(ext))
                {
                    ImportStandardArchive(item);
                    okCount++;
                }
                else if (ext == ".zip")
                {
                    bool looksCloneHero = false;
                    try
                    {
                        using var zip = ZipFile.OpenRead(item);
                        looksCloneHero = zip.Entries.Any(en =>
                            en.Name.Equals("notes.chart", StringComparison.OrdinalIgnoreCase) ||
                            en.Name.Equals("notes.mid", StringComparison.OrdinalIgnoreCase));
                    }
                    catch { }

                    if (looksCloneHero)
                    {
                        if (await RunCloneHeroImportAsync(item)) okCount++;
                    }
                    else
                    {
                        ImportStandardArchive(item);
                        okCount++;
                    }
                }
            }

            if (total > 1)
            {
                ChImportStatusText.Text = $"Batch drop complete: imported {okCount} / {total} item(s).";
                RefreshSongsList();
            }
            return;
        }

        if (Directory.Exists(dropped[0]))
        {
            WpfMessageBox.Show("Dropped folder does not contain notes.chart, notes.mid, or song.ini.", "Folder Drop", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private static (string Artist, string Title) ParseArtistTitleFromFileName(string path)
    {
        var fname = Path.GetFileNameWithoutExtension(path).Trim();
        if (fname.Contains(" - "))
        {
            var parts = fname.Split(" - ", 2);
            var artist = parts[0].Trim();
            var title = parts[1].Trim();
            return (string.IsNullOrWhiteSpace(artist) ? "Unknown Artist" : artist,
                    string.IsNullOrWhiteSpace(title) ? fname : title);
        }
        return ("Unknown Artist", fname);
    }

    // ==================== NAVIGATION ====================
    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;

        PageScroll.ScrollToTop();
        if (NavHome.IsChecked != true) { HomeBell.IsChecked = false; StopSample(); }
        PageHome.Visibility = NavHome.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        if (NavHome.IsChecked == true) { UpdateHome(); _ = RefreshSongsListAsync(); }
        PageCustoms.Visibility = NavCustoms.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageCreator.Visibility = NavCreator.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageAiTools.Visibility = NavAiTools.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageFriends.Visibility = NavFriends.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageP2P.Visibility = NavP2P.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageImport.Visibility = NavImport.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageAccount.Visibility = NavAccount.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageSaves.Visibility = NavSaves.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageSettings.Visibility = NavSettings.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;

        UIElement? activePage =
            NavHome.IsChecked == true ? PageHome :
            NavCustoms.IsChecked == true ? PageCustoms :
            NavCreator.IsChecked == true ? PageCreator :
            NavAiTools.IsChecked == true ? PageAiTools :
            NavFriends.IsChecked == true ? PageFriends :
            NavP2P.IsChecked == true ? PageP2P :
            NavImport.IsChecked == true ? PageImport :
            NavAccount.IsChecked == true ? PageAccount :
            NavSaves.IsChecked == true ? PageSaves :
            PageSettings;
        if (activePage != null) AnimatePanelEntrance(activePage);

        if (NavCustoms.IsChecked == true && (_songsDirty || _allSongs.Count == 0)) _ = RefreshSongsListAsync();
        if (NavCreator.IsChecked == true || NavAiTools.IsChecked == true) RefreshToolsAndAiStatus();
        if (NavFriends.IsChecked == true) RefreshFriendsList();
        if (NavP2P.IsChecked == true) { RefreshNetworkSummary(); RefreshTrustedFriendDropdown(); RefreshTempSessionBanner(); }
        if (NavAccount.IsChecked == true) RefreshAccountPage();
        else if (_backupCodesRevealed)
        {
            _backupCodesRevealed = false;
            AccountBackupCodesBox.Clear();
        }
        if (NavSaves.IsChecked == true) RefreshSaveBackups();
        if (NavSettings.IsChecked == true) { LoadSettingsForm(); RefreshLogs(); }
    }

    private void SidebarProfileCard_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (NavAccount != null) NavAccount.IsChecked = true;
    }

    private void OpenAccountTabBtn_Click(object sender, RoutedEventArgs e)
    {
        if (NavAccount != null) NavAccount.IsChecked = true;
    }

    private void GoToAiManager_Click(object sender, RoutedEventArgs e) => NavAiTools.IsChecked = true;

    private void UpdateGameStatus(GameCompatibilityReport compat)
    {
        if (compat.IsBetterGh3)
        {
            GameStatusText.Text = "BetterGH3 Ready";
            GameStatusDot.Fill = new SolidColorBrush(WpfColor.FromRgb(34, 197, 94));
            GameStatusPill.BorderBrush = new SolidColorBrush(WpfColor.FromRgb(16, 185, 129));
        }
        else if (compat.IsValid)
        {
            GameStatusText.Text = "Vanilla GH3";
            GameStatusDot.Fill = new SolidColorBrush(WpfColor.FromRgb(234, 179, 8));
            GameStatusPill.BorderBrush = new SolidColorBrush(WpfColor.FromRgb(234, 179, 8));
        }
        else
        {
            GameStatusText.Text = "Set Game Path";
            GameStatusDot.Fill = new SolidColorBrush(WpfColor.FromRgb(239, 68, 68));
            GameStatusPill.BorderBrush = new SolidColorBrush(WpfColor.FromRgb(239, 68, 68));
        }

        var prefix = AppConfig.Current.StreamerPrivacyMode ? "" : $"{_gh3.GamePath}  •  ";
        CustomsGamePathLabel.Text = prefix + (compat.IsBetterGh3 ? "BetterGH3 Mod Active" : compat.StatusMessage);
    }

    public void RefreshAllUiState()
    {
        var compat = _gh3.VerifyGamePath(_gh3.GamePath);
        UpdateGameStatus(compat);
        bool isSignedIn = AppConfig.Current.HasClaimedStageName && !string.IsNullOrWhiteSpace(AppConfig.Current.AccountSecretProtected);
        bool isLegacy = AppConfig.Current.IsLegacyUnclaimedAccount;
        bool hasSocialAccess = isSignedIn || isLegacy;

        SidebarProfileName.Text = hasSocialAccess ? _friends.Profile.Username : "Not Signed In";
        SidebarFriendCode.Text = hasSocialAccess ? (AppConfig.Current.StreamerPrivacyMode ? "GH3-••••-••••" : _friends.Profile.FriendCode) : "Sign in to connect";
        if (SidebarStatusPanel != null)
            SidebarStatusPanel.Visibility = hasSocialAccess ? Visibility.Visible : Visibility.Collapsed;

        var selfAv = hasSocialAccess ? GetCachedAvatarImage(AppConfig.Current.AvatarBase64) : null;
        if (SidebarAvatarBrush != null && SidebarAvatarEllipse != null && SidebarAvatarFallback != null)
        {
            SidebarAvatarBrush.ImageSource = selfAv;
            SidebarAvatarEllipse.Visibility = selfAv != null ? Visibility.Visible : Visibility.Collapsed;
            SidebarAvatarFallback.Visibility = selfAv != null ? Visibility.Collapsed : Visibility.Visible;
        }
        if (ClaimAccountBanner != null)
            ClaimAccountBanner.Visibility = isLegacy ? Visibility.Visible : Visibility.Collapsed;
        if (HeaderSignUpBtn != null)
            HeaderSignUpBtn.Visibility = (!isSignedIn && !isLegacy) ? Visibility.Visible : Visibility.Collapsed;
        if (HeaderSignInBtn != null)
            HeaderSignInBtn.Visibility = !isSignedIn ? Visibility.Visible : Visibility.Collapsed;
        if (FriendsSignedOutGate != null)
            FriendsSignedOutGate.Visibility = hasSocialAccess ? Visibility.Collapsed : Visibility.Visible;
        if (FriendsAuthedContent != null)
            FriendsAuthedContent.Visibility = hasSocialAccess ? Visibility.Visible : Visibility.Collapsed;
        if (P2pSignedOutGate != null)
            P2pSignedOutGate.Visibility = hasSocialAccess ? Visibility.Collapsed : Visibility.Visible;
        if (P2pAuthedContent != null)
            P2pAuthedContent.Visibility = hasSocialAccess ? Visibility.Visible : Visibility.Collapsed;
        if (AccountSignedOutGate != null)
            AccountSignedOutGate.Visibility = hasSocialAccess ? Visibility.Collapsed : Visibility.Visible;
        if (AccountAuthedContent != null)
            AccountAuthedContent.Visibility = hasSocialAccess ? Visibility.Visible : Visibility.Collapsed;
        SidebarP2pModeText.Text = AppConfig.Current.P2pOnlineEnabled ? "P2P Sharing: Online" : "P2P Sharing: Offline Mode";
        SidebarP2pModeText.Foreground = (WpfBrush)FindResource(AppConfig.Current.P2pOnlineEnabled ? "CardSuccessTitle" : "CardWarnTitle");
        LobbyCapBox.Text = AppConfig.Current.MaxLobbyAutoSyncSongs.ToString();
        LoadSettingsForm();

        _ = RefreshSongsListAsync(forceScan: true);
        RefreshSetlistPresets();
        RefreshShowcaseCombo();
        RefreshAccountPage();
        if (FilterMissingOnlyChk != null) FilterMissingOnlyChk.IsChecked = AppConfig.Current.FilterPeerMissingOnly;
        RefreshToolsAndAiStatus();
        RefreshFriendsList();
        RefreshTrustedFriendDropdown();
        RefreshTempSessionBanner();
        RefreshNetworkSummary();
        RefreshMeshAndTunnelStatus();
        RefreshSecurityAuditPanel();
        RefreshSaveBackups();
        RefreshBetterGh3Plugins();
        RefreshLogs();

        // Safely auto-import real in-game scores from GH3 career save (s000.d) in background (throttled)
        if ((DateTime.UtcNow - _lastCareerScoreScanUtc).TotalSeconds > 30)
        {
            _lastCareerScoreScanUtc = DateTime.UtcNow;
            _ = Task.Run(() =>
            {
                var scan = _careerScores.ScanAndImportCareerScores();
                if (scan.ScoresUpdated > 0)
                    Dispatcher.Invoke(() =>
                    {
                        RenderSongs();
                        ShowStageToast("🏆 CAREER SCORES IMPORTED", scan.Summary, "#22C55E");
                    });
            });
        }
    }

    // ==================== BUILT-IN AUDIO & STEM PREVIEW PLAYER ====================
    private async void PlayAudioPreview(string filePath, string trackTitle, CustomSongInfo? song = null, bool isGuitarStem = false)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            WpfMessageBox.Show("No previewable audio file (.mp3/.wav/.ogg) found for this track.", "Audio Preview", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        try
        {
            int request = ++_previewRequest;
            _previewingSong = song;
            _previewingGuitarStem = isGuitarStem;
            _vizIdleRendered = false;

            // WPF MediaPlayer plays MP3 & WAV natively; transcode OGG asynchronously so UI stays responsive
            string playablePath = filePath;
            if (filePath.EndsWith(".ogg", StringComparison.OrdinalIgnoreCase) || filePath.EndsWith(".opus", StringComparison.OrdinalIgnoreCase) || filePath.EndsWith(".flac", StringComparison.OrdinalIgnoreCase))
            {
                var ffmpeg = HoneycombCompilerService.EnsureFfmpeg(HoneycombCompilerService.FindHoneycombDirectory());
                if (!string.IsNullOrEmpty(ffmpeg) && File.Exists(ffmpeg))
                {
                    var tmpWav = PreviewCache.PathFor(new FileInfo(filePath));
                    if (!File.Exists(tmpWav))
                    {
                        await Task.Run(async () =>
                        {
                            try
                            {
                                var psi = new ProcessStartInfo
                                {
                                    FileName = ffmpeg,
                                    CreateNoWindow = true,
                                    UseShellExecute = false
                                };
                                psi.ArgumentList.Add("-y");
                                psi.ArgumentList.Add("-v");
                                psi.ArgumentList.Add("error");
                                psi.ArgumentList.Add("-i");
                                psi.ArgumentList.Add(filePath);
                                psi.ArgumentList.Add("-ar");
                                psi.ArgumentList.Add("44100");
                                psi.ArgumentList.Add("-ac");
                                psi.ArgumentList.Add("2");
                                string pending = tmpWav + "." + Guid.NewGuid().ToString("N") + ".wav";
                                psi.ArgumentList.Add(pending);
                                using var p = Process.Start(psi);
                                if (p != null)
                                {
                                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                                    try
                                    {
                                        await p.WaitForExitAsync(cts.Token);
                                        if (p.ExitCode == 0 && !File.Exists(tmpWav)) File.Move(pending, tmpWav);
                                    }
                                    catch (OperationCanceledException)
                                    {
                                        if (!p.HasExited) p.Kill();
                                        await p.WaitForExitAsync();
                                    }
                                    finally { if (File.Exists(pending)) File.Delete(pending); }
                                }
                            }
                            catch { }
                        });
                    }
                    if (request != _previewRequest) return;
                    if (File.Exists(tmpWav)) playablePath = tmpWav;
                }
            }

            _player.Open(new Uri(playablePath));
            _player.Volume = Math.Clamp(AppConfig.Current.AudioPreviewVolume, 0.0, 1.0);
            if (PlayerVolumeSlider != null) PlayerVolumeSlider.Value = _player.Volume;
            _player.Play();
            _isPlayerPlaying = true;
            _playerTimer.Start();
            LoadWaveformForPreviewAsync(playablePath);

            AudioPlayerBar.Visibility = Visibility.Visible;
            PlayerTrackTitle.Text = isGuitarStem ? $"{trackTitle} [Guitar Stem]" : trackTitle;
            PlayerPlayPauseBtn.Content = "⏸";

            // Sync OBS Studio Loopback Now Playing Overlay!
            string? coverArt = song != null && !string.IsNullOrWhiteSpace(song.ProjectDirectory)
                ? new[] { "album.jpg", "album.png" }.Select(f => Path.Combine(song.ProjectDirectory, f)).FirstOrDefault(File.Exists)
                : null;
            ObsOverlayService.UpdateNowPlaying(
                song?.Title ?? trackTitle,
                song?.Artist ?? "GH3-Sync Preview",
                song?.Charter,
                "Expert",
                0,
                isPlaying: true,
                coverArtPath: coverArt);

            // Show Solo Guitar Stem button if this song has isolated Demucs stems!
            bool hasGuitarStem = song != null && Gh3Service.FindSongAudioPath(song, preferGuitarStem: true) != Gh3Service.FindSongAudioPath(song, preferGuitarStem: false);
            PlayerStemToggleBtn.Visibility = hasGuitarStem ? Visibility.Visible : Visibility.Collapsed;
            PlayerStemToggleBtn.Content = isGuitarStem ? "Switch to Full Mix" : "Solo Guitar Stem";
        }
        catch (Exception ex)
        {
            WpfMessageBox.Show($"Audio playback error: {ex.Message}", "Audio Preview", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void PlayAudioPreviewUrl(string audioUrl, string title, string artist)
    {
        StopSample();
        if (string.IsNullOrWhiteSpace(audioUrl)) return;
        _previewRequest++;
        try
        {
            _previewingSong = null;
            _previewingGuitarStem = false;
            _player.Open(new Uri(audioUrl));
            _player.Play();
            _isPlayerPlaying = true;
            _playerTimer.Start();

            AudioPlayerBar.Visibility = Visibility.Visible;
            PlayerTrackTitle.Text = $"🎵 30s Preview: {title} — {artist}";
            PlayerPlayPauseBtn.Content = "⏸";
            PlayerStemToggleBtn.Visibility = Visibility.Collapsed;
            ObsOverlayService.UpdateNowPlaying(title, artist, "Chorus Encore Preview", "30s Preview", 0, isPlaying: true);
            ShowStageToast("🎵 30s AUDIO PREVIEW", $"Playing '{title}' by {artist}", "#38BDF8");
        }
        catch (Exception ex)
        {
            ShowStageToast("Preview Error", ex.Message, "#EF4444");
        }
    }

    private void CopyObsOverlayBtn_Click(object sender, RoutedEventArgs e)
    {
        var url = $"http://127.0.0.1:{_port}/obs-overlay";
        try { System.Windows.Clipboard.SetText(url); } catch { }
        ShowStageToast("📺 OBS OVERLAY URL COPIED!", $"Add Browser Source ({url}) — 495×110, local-only.", "#38BDF8");
    }

    private void StopAudioPreview()
    {
        _previewRequest++;
        _playerTimer.Stop();
        _player.Stop();
        _player.Close();
        _isPlayerPlaying = false;
    }

    private void PlayerTimer_Tick(object? sender, EventArgs e)
    {
        if (!_player.NaturalDuration.HasTimeSpan) return;
        var pos = _player.Position;
        var dur = _player.NaturalDuration.TimeSpan;
        PlayerSeekSlider.Maximum = Math.Max(1, dur.TotalSeconds);
        PlayerSeekSlider.Value = pos.TotalSeconds;
        PlayerTimeText.Text = $"{(int)pos.TotalMinutes}:{pos.Seconds:D2} / {(int)dur.TotalMinutes}:{dur.Seconds:D2}";
        RenderAudioWaveformBar();
    }

    private void PlayerPlayPauseBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isPlayerPlaying)
        {
            _player.Pause();
            _isPlayerPlaying = false;
            PlayerPlayPauseBtn.Content = "▶";
            ObsOverlayService.SetPlaybackState(false);
        }
        else
        {
            _player.Play();
            _isPlayerPlaying = true;
            PlayerPlayPauseBtn.Content = "⏸";
            ObsOverlayService.SetPlaybackState(true);
        }
    }

    private void PlayerStopBtn_Click(object sender, RoutedEventArgs e)
    {
        _previewRequest++;
        _player.Stop();
        _isPlayerPlaying = false;
        PlayerPlayPauseBtn.Content = "▶";
        PlayerSeekSlider.Value = 0;
        ObsOverlayService.SetPlaybackState(false);
    }

    private void PlayerSeekSlider_MouseUp(object sender, System.Windows.Input.MouseButtonEventArgs e) => ApplyPreviewSeek();

    private void ApplyPreviewSeek()
    {
        if (_player.NaturalDuration.HasTimeSpan)
            _player.Position = TimeSpan.FromSeconds(PlayerSeekSlider.Value);
    }

    private void PlayerStemToggleBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_previewingSong == null) return;
        bool wantStem = !_previewingGuitarStem;
        var path = Gh3Service.FindSongAudioPath(_previewingSong, preferGuitarStem: wantStem);
        if (!string.IsNullOrEmpty(path))
            PlayAudioPreview(path, _previewingSong.Title, _previewingSong, wantStem);
    }

    private void PlayerSetTrimInBtn_Click(object sender, RoutedEventArgs e)
    {
        _creatorTrimStartSec = Math.Max(0, _player.Position.TotalSeconds);
        if (_creatorTrimEndSec > 0 && _creatorTrimEndSec <= _creatorTrimStartSec + 1.0)
            _creatorTrimEndSec = 0;
        UpdateTrimSummaryLabel();
    }

    private void PlayerSetTrimOutBtn_Click(object sender, RoutedEventArgs e)
    {
        double pos = Math.Max(0, _player.Position.TotalSeconds);
        if (pos <= _creatorTrimStartSec + 1.0)
        {
            WpfMessageBox.Show("Trim Out must be after Trim In.", "Audio Trimmer", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        _creatorTrimEndSec = pos;
        UpdateTrimSummaryLabel();
    }

    private void CrResetTrimBtn_Click(object sender, RoutedEventArgs e)
    {
        _creatorTrimStartSec = 0;
        _creatorTrimEndSec = 0;
        UpdateTrimSummaryLabel();
    }

    private void UpdateTrimSummaryLabel()
    {
        bool hasTrim = _creatorTrimStartSec > 0.1 || _creatorTrimEndSec > 1.0;
        if (!hasTrim)
        {
            CrTrimSummaryText.Text = "Trim: Full Track (use ▶ Preview bar to set Trim In/Out)";
            CrResetTrimBtn.Visibility = Visibility.Collapsed;
        }
        else
        {
            var startTxt = $"{(int)(_creatorTrimStartSec / 60)}:{(int)(_creatorTrimStartSec % 60):D2}";
            var endTxt = _creatorTrimEndSec > 1.0 ? $"{(int)(_creatorTrimEndSec / 60)}:{(int)(_creatorTrimEndSec % 60):D2}" : "End";
            CrTrimSummaryText.Text = $"Trim: {startTxt} → {endTxt}";
            CrResetTrimBtn.Visibility = Visibility.Visible;
        }
    }

    private void PlayerSetPreviewBtn_Click(object sender, RoutedEventArgs e)
    {
        _creatorPreviewStartMs = (int)Math.Max(0, _player.Position.TotalMilliseconds);
        CrPreviewStartLabel.Text = $"Menu Preview Start: {_creatorPreviewStartMs / 1000.0:F1}s";
        WpfMessageBox.Show($"Menu preview start set to {_creatorPreviewStartMs / 1000.0:F1} seconds!", "Preview Start Set", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void PlayerCloseBtn_Click(object sender, RoutedEventArgs e)
    {
        StopAudioPreview();
        AudioPlayerBar.Visibility = Visibility.Collapsed;
    }

    // ==================== AUTO-UPDATER ====================
    private async void CheckUpdatesBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_latestUpdate != null && _latestUpdate.UpdateAvailable)
        {
            UpdateNowBtn_Click(sender, e);
            return;
        }
        await RunUpdateCheckAsync(silentIfUpToDate: false);
    }

    private async Task RunUpdateCheckAsync(bool silentIfUpToDate)
    {
        HeaderUpdateBtn.IsEnabled = false;
        HeaderUpdateBtn.Content = "Checking...";
        try
        {
            var res = await _updater.CheckForUpdatesAsync();
            _latestUpdate = res;

            if (!res.Success)
            {
                HeaderUpdateBtn.Content = "Check Updates";
                AboutUpdateStatus.Text = $"Version {UpdateService.CurrentAppVersion}  •  {res.Message}";
                if (!silentIfUpToDate)
                    WpfMessageBox.Show(res.Message, "Update Check", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (res.UpdateAvailable)
            {
                HeaderUpdateBtn.Content = $"Update v{res.LatestVersion}";
                HeaderUpdateBtn.Style = (Style)FindResource("FlameButton");
                UpdateBannerTitle.Text = $"Update Available: {res.ReleaseName} (v{res.LatestVersion})";
                UpdateBannerSubtitle.Text = $"Installed: v{res.CurrentVersion}  •  Click Update Now to download and install.";
                UpdateBanner.Visibility = Visibility.Visible;
                AboutUpdateStatus.Text = $"Update available: v{res.LatestVersion} (Installed: v{res.CurrentVersion})";
            }
            else
            {
                HeaderUpdateBtn.Content = "Up to Date";
                HeaderUpdateBtn.Style = (Style)FindResource("OutlineButton");
                AboutUpdateStatus.Text = $"Up to date (v{res.CurrentVersion} Studio Edition)";
                if (!silentIfUpToDate)
                {
                    // Check if local freshly-built installer package exists
                    string localInstaller = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "GH3-Sync-Setup.exe");
                    if (!File.Exists(localInstaller))
                        localInstaller = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "dist", "GH3-Sync-Setup.exe");
                    if (!File.Exists(localInstaller))
                        localInstaller = Path.Combine(Path.GetTempPath(), "GH3-Sync-Updates", "GH3-Sync-Setup-1.4.0.exe");
                    if (!File.Exists(localInstaller))
                        localInstaller = @"G:\Guitar Hero Songs\GH3-Sync\dist\GH3-Sync-Setup.exe";

                    if (File.Exists(localInstaller))
                    {
                        var ask = WpfMessageBox.Show(
                            $"GH3-Sync is at the latest release level (v{res.CurrentVersion} Studio Edition).\n\n" +
                            $"Latest Build Package Available:\n{localInstaller}\n\n" +
                            "Would you like to reinstall or apply the latest Studio Edition build now?",
                            "GH3-Sync Update Manager",
                            MessageBoxButton.YesNo,
                            MessageBoxImage.Information);

                        if (ask == MessageBoxResult.Yes)
                        {
                            var (launched, cancelled, launchErr, _) = _updater.LaunchSilentInstaller(localInstaller);
                            if (launched)
                            {
                                ExitApplication();
                                Environment.Exit(0);
                            }
                            else if (!cancelled)
                            {
                                WpfMessageBox.Show($"Could not launch installer: {launchErr}", "Update Error", MessageBoxButton.OK, MessageBoxImage.Warning);
                            }
                            return;
                        }
                    }
                    else
                    {
                        WpfMessageBox.Show(
                            $"You are running the latest version of GH3-Sync (v{res.CurrentVersion} Studio Edition).\n\nGitHub release status: Up to date (Release: {res.ReleaseName}).",
                            "Up to Date", MessageBoxButton.OK, MessageBoxImage.Information);
                    }
                }
            }
        }
        finally
        {
            HeaderUpdateBtn.IsEnabled = true;
        }
    }

    private void SetGuitarUpdateProgress(double percent, string statusText)
    {
        double clamped = Math.Clamp(percent, 0.0, 100.0);
        double fillWidth = 434.0 * (clamped / 100.0);
        GuitarStringsClip.Rect = new Rect(92, 48, fillWidth, 54);
        UpdateGuitarPercentText.Text = $"{(int)Math.Round(clamped)}%";
        UpdateGuitarStatusText.Text = statusText;

        if (clamped > 0.5 && clamped < 99.5)
        {
            GuitarProgressPulse.Visibility = Visibility.Visible;
            Canvas.SetLeft(GuitarProgressPulse, 92.0 + fillWidth - 2.5);
        }
        else
        {
            GuitarProgressPulse.Visibility = Visibility.Collapsed;
        }
    }

    private void AppendUpdateVerboseLog(string line)
    {
        UpdateVerboseLogBox.AppendText($"[{DateTime.Now:HH:mm:ss}] {line}{Environment.NewLine}");
        UpdateVerboseLogBox.ScrollToEnd();
    }

    private void UpdateDetailsToggleBtn_Click(object sender, RoutedEventArgs e)
    {
        bool show = UpdateVerboseLogPanel.Visibility != Visibility.Visible;
        UpdateVerboseLogPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        UpdateDetailsToggleBtn.Content = show ? "Hide Details ▲" : "Show Details ▼";
    }

    private void UpdateOverlayCloseBtn_Click(object sender, RoutedEventArgs e)
    {
        UpdateGuitarOverlay.Visibility = Visibility.Collapsed;
        UpdateNowBtn.IsEnabled = true;
    }

    private async void UpdateNowBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_latestUpdate == null || !_latestUpdate.UpdateAvailable)
        {
            await RunUpdateCheckAsync(silentIfUpToDate: false);
            return;
        }

        if (string.IsNullOrEmpty(_latestUpdate.InstallerDownloadUrl))
        {
            Process.Start(new ProcessStartInfo { FileName = _latestUpdate.ReleaseUrl, UseShellExecute = true });
            return;
        }

        UpdateNowBtn.IsEnabled = false;
        UpdateBannerProgress.Visibility = Visibility.Collapsed;
        UpdateVerboseLogBox.Clear();
        UpdateVerboseLogPanel.Visibility = Visibility.Collapsed;
        UpdateDetailsToggleBtn.Content = "Show Details ▼";
        UpdateOverlayCloseBtn.Visibility = Visibility.Collapsed;

        UpdateGuitarTitle.Text = "Installing Update";
        UpdateGuitarVersionBadge.Text = $"v{_latestUpdate.CurrentVersion} → v{_latestUpdate.LatestVersion}";
        UpdateGuitarSubnote.Text = "Using existing config • Silent background upgrade";
        SetGuitarUpdateProgress(0, $"Installing update v{_latestUpdate.LatestVersion}...");
        UpdateGuitarOverlay.Visibility = Visibility.Visible;

        AppendUpdateVerboseLog($"Starting silent update from v{_latestUpdate.CurrentVersion} to v{_latestUpdate.LatestVersion}");
        AppendUpdateVerboseLog($"Release: {_latestUpdate.ReleaseName}");

        var (ok, installerPath, err) = await _updater.DownloadUpdateAsync(
            _latestUpdate,
            (pct, msg) =>
            {
                Dispatcher.Invoke(() =>
                {
                    // Download + SHA-256 verification spans 0% -> 82% of the guitar strings
                    double mapped = Math.Min(82.0, pct * 0.82);
                    SetGuitarUpdateProgress(mapped, $"Installing update... {msg}");
                });
            },
            default,
            detail => Dispatcher.Invoke(() => AppendUpdateVerboseLog(detail)));

        if (!ok)
        {
            UpdateGuitarTitle.Text = "Update Failed";
            SetGuitarUpdateProgress(0, err);
            AppendUpdateVerboseLog($"FAILED: {err}");
            UpdateVerboseLogPanel.Visibility = Visibility.Visible;
            UpdateDetailsToggleBtn.Content = "Hide Details ▲";
            UpdateOverlayCloseBtn.Visibility = Visibility.Visible;
            UpdateNowBtn.IsEnabled = true;
            return;
        }

        SetGuitarUpdateProgress(86, "Installing update silently (keeping existing settings)...");
        await Task.Delay(250);

        var (launched, cancelled, launchErr, installLogPath) = _updater.LaunchSilentInstaller(
            installerPath,
            detail => Dispatcher.Invoke(() => AppendUpdateVerboseLog(detail)));

        if (!launched)
        {
            UpdateGuitarTitle.Text = cancelled ? "Update Cancelled" : "Update Error";
            SetGuitarUpdateProgress(86, launchErr);
            UpdateVerboseLogPanel.Visibility = Visibility.Visible;
            UpdateDetailsToggleBtn.Content = "Hide Details ▲";
            UpdateOverlayCloseBtn.Visibility = Visibility.Visible;
            UpdateNowBtn.IsEnabled = true;
            return;
        }

        AppendUpdateVerboseLog($"Silent installer log: {installLogPath}");
        SetGuitarUpdateProgress(93, "Installing update... Applying new files silently...");
        await Task.Delay(350);
        SetGuitarUpdateProgress(100, "Installing update... Restarting GH3-Sync automatically!");
        AppendUpdateVerboseLog("Closing current instance so the silent upgrade completes and relaunches GH3-Sync.");
        await Task.Delay(750);

        ExitApplication();
        Environment.Exit(0);
    }

    private void DismissUpdateBanner_Click(object sender, RoutedEventArgs e) => UpdateBanner.Visibility = Visibility.Collapsed;

    // ==================== PAGE 1: MY CUSTOMS ====================
    private void RefreshSongs_Click(object sender, RoutedEventArgs e)
    {
        _songsDirty = true;
        _albumThumbCache.Clear();
        _ = RefreshSongsListAsync(forceScan: true);
    }

    private void FilterSongs_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is string tag)
        {
            _currentFilter = tag;
            FilterAllBtn.Style = (Style)FindResource(tag == "all" ? "FlameButton" : "OutlineButton");
            FilterCreatedBtn.Style = (Style)FindResource(tag == "created" ? "FlameButton" : "OutlineButton");
            FilterSyncedBtn.Style = (Style)FindResource(tag == "synced" ? "FlameButton" : "OutlineButton");
            FilterFavBtn.Style = (Style)FindResource(tag == "favorites" ? "FlameButton" : "OutlineButton");
            FilterLobbyBtn.Style = (Style)FindResource(tag == "lobby" ? "FlameButton" : "OutlineButton");
            RenderSongs(animate: false);
        }
    }

    private void SongSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_searchDebounceTimer == null)
        {
            _searchDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(140) };
            _searchDebounceTimer.Tick += (_, _) =>
            {
                _searchDebounceTimer.Stop();
                RenderSongs(animate: false);
            };
        }
        _searchDebounceTimer.Stop();
        _searchDebounceTimer.Start();
    }
    private void SongSortCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) { if (IsLoaded) RenderSongs(animate: false); }
    private void TagFilterCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        _selectedTagFilter = TagFilterCombo.SelectedIndex <= 0 ? "" : ((TagFilterCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "");
        RenderSongs(animate: false);
    }

    private void UpdateLobbyCounters()
    {
        int count = (AppConfig.Current.LobbySetlistIds ?? new()).Count;
        int max = Math.Clamp(AppConfig.Current.MaxLobbyAutoSyncSongs, 1, 25);
        FilterLobbyBtn.Content = $"Lobby Setlist ({count}/{max})";
        SidebarLobbySummary.Text = $"Lobby Auto-Sync: {count} / {max}";
        P2pMyLobbyCount.Text = $"  ({count} / {max} songs tagged in My Customs)";
    }

    private void RefreshSongsList()
    {
        _songsDirty = false;
        _libraryRefresh.Supersede();
        _allSongs = _gh3.GetInstalledCustomSongs();
        CustomsHeaderTitle.Text = $"My Customs ({_allSongs.Count})";
        var compat = _gh3.VerifyGamePath(_gh3.GamePath);
        UpdateRockMeterAndMultiplier(compat.IsBetterGh3, compat.IsValid, _allSongs.Count);
        UpdateLobbyCounters();
        RenderSongs();
    }

    private async Task RefreshSongsListAsync(bool forceScan = false)
    {
        if (!forceScan && !_songsDirty && _allSongs.Count > 0)
        {
            UpdateLobbyCounters();
            return;
        }
        try
        {
            await _libraryRefresh.Request(forceScan, () => Task.Run(_gh3.GetInstalledCustomSongs), ApplyLibraryScan);
        }
        catch (Exception ex)
        {
            _songsDirty = true;
            _logger.LogWarn($"Library refresh failed: {ex.Message}");
            ShowStageToast("Library refresh failed", "Check your game and project folders, then select Refresh.");
        }
    }

    private void ApplyLibraryScan(List<CustomSongInfo> scanned)
    {
        _songsDirty = false;
        _allSongs = scanned;

        // Auto-clear any manually installed songs from the offline download queue
        if (AppConfig.Current.QueuedSongDownloads?.Count > 0)
        {
            var installedIds = _allSongs.Where(s => s.InstalledInGame == true).Select(s => s.SongId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (AppConfig.Current.QueuedSongDownloads.RemoveAll(q => installedIds.Contains(q.SongId) && (!q.KeepForever || AppConfig.IsKeptFriendSong(q.SongId))) > 0)
                AppConfig.Save();
        }

        CustomsHeaderTitle.Text = $"My Customs ({_allSongs.Count})";
        var compat = _gh3.VerifyGamePath(_gh3.GamePath);
        UpdateRockMeterAndMultiplier(compat.IsBetterGh3, compat.IsValid, _allSongs.Count);
        UpdateLobbyCounters();
        RefreshShowcaseCombo();
        RenderSongs(animate: false);
    }

    private void RenderSongs(bool animate = true)
    {
        if (NavHome.IsChecked == true) UpdateHome();
        var query = new LibraryQuery(_currentFilter, SongSearchBox.Text ?? "", SongSortCombo.SelectedIndex,
            AppConfig.SongIdsWithTag(_selectedTagFilter));
        DisplaySongs(query.Apply(_allSongs), animate);
    }

    private Border BuildSongCard(CustomSongInfo song)
    {
        bool isOnogami = song.CreatedWithOnogamiCreator || song.IsCreatedLocally;
        bool hasProject = !string.IsNullOrWhiteSpace(song.ProjectDirectory) && Directory.Exists(song.ProjectDirectory);

        // Guitar Hero III Authentic Setlist Notebook Row (lined paper, Impact font, star ratings)
        var defaultBg = song.IsFavorite
            ? GetFrozenBrush("#FEF3C7")
            : System.Windows.Media.Brushes.Transparent;

        var card = new Border
        {
            Background = defaultBg,
            BorderBrush = GetFrozenBrush("#C6D8E8"),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(76, 7, 14, 7),
            Margin = new Thickness(0)
        };
        card.MouseEnter += (_, _) =>
        {
            card.Background = GetFrozenBrush("#FDE68A");
        };
        card.MouseLeave += (_, _) =>
        {
            card.Background = defaultBg;
        };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });     // Fav + Art
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }); // Title & Artist
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });     // Stars & Score
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });     // Actions

        // Col 0: Favorite Star + Album Art
        var leftTools = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
        var selChk = new System.Windows.Controls.CheckBox
        {
            IsChecked = _selectedExportIds.Contains(song.SongId),
            ToolTip = "Select for Pack Export",
            Margin = new Thickness(0, 0, 4, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        System.Windows.Automation.AutomationProperties.SetName(selChk, $"Select {song.Title} by {song.Artist} for batch actions");
        selChk.Checked += (_, _) => { _selectedExportIds.Add(song.SongId); UpdateBatchSelectionBarUi(); };
        selChk.Unchecked += (_, _) => { _selectedExportIds.Remove(song.SongId); UpdateBatchSelectionBarUi(); };

        var favBtn = new System.Windows.Controls.Button
        {
            Content = song.IsFavorite ? "★" : "☆",
            Background = System.Windows.Media.Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Foreground = new SolidColorBrush(song.IsFavorite ? WpfColor.FromRgb(184, 134, 11) : WpfColor.FromRgb(160, 150, 130)),
            FontSize = 17,
            Cursor = System.Windows.Input.Cursors.Hand,
            Padding = new Thickness(2, 0, 4, 0),
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "Toggle Favorite"
        };
        System.Windows.Automation.AutomationProperties.SetName(favBtn,
            song.IsFavorite ? $"Remove {song.Title} from favorites" : $"Add {song.Title} to favorites");
        favBtn.Click += (_, _) =>
        {
            AppConfig.ToggleFavorite(song.SongId);
            song.IsFavorite = !song.IsFavorite;
            RenderSongs(animate: false);
        };
        leftTools.Children.Add(selChk);
        leftTools.Children.Add(favBtn);

        var sleeve = new Border
        {
            Width = 38, Height = 38, CornerRadius = new CornerRadius(4),
            Margin = new Thickness(4, 0, 0, 0), BorderBrush = GetFrozenBrush("#B8A88A"),
            BorderThickness = new Thickness(1), ClipToBounds = true, Background = GetFrozenBrush("#211B29"),
            Child = new TextBlock { Text = "♫", FontSize = 19, HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                VerticalAlignment = System.Windows.VerticalAlignment.Center, Foreground = System.Windows.Media.Brushes.White }
        };
        leftTools.Children.Add(sleeve);
        ReadSongCover(sleeve, song, false, 88);
        Grid.SetColumn(leftTools, 0);
        grid.Children.Add(leftTools);

        // Col 1: Song Title (Impact font) + Artist/Year + Badges
        var infoStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var titleColor = song.IsInLobbySetlist ? "#B45309" : (song.IsTemporarySessionSong ? "#1D4ED8" : "#1E293B");
        infoStack.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(song.Title) ? song.SongId : song.Title,
            FontFamily = _impactFontFamily,
            FontSize = 18,
            Foreground = GetFrozenBrush(titleColor)
        });
        var artistText = string.IsNullOrWhiteSpace(song.Artist) ? "UNKNOWN ARTIST" : song.Artist.ToUpperInvariant();
        if (song.ExpertNoteCount > 0) artistText += $", {song.ExpertNoteCount:N0} NOTES";
        infoStack.Children.Add(new TextBlock
        {
            Text = artistText,
            FontFamily = _impactFontFamily,
            FontSize = 11,
            Foreground = GetFrozenBrush("#6B7280"),
            Margin = new Thickness(0, 1, 0, 0)
        });

        // Compact badge row for special status
        var badgeRow = new WrapPanel { Margin = new Thickness(0, 3, 0, 0) };
        if (song.InstalledInGame == false)
            badgeRow.Children.Add(MakeBadge("Not installed in GH3", "#7F1D1D", "#FCA5A5"));
        if (song.IsInLobbySetlist)
            badgeRow.Children.Add(MakeBadge("Lobby Sync", "#431407", "#FDBA74"));
        if (song.IsTemporarySessionSong)
            badgeRow.Children.Add(MakeBadge("Temp Session", "#1E3A8A", "#93C5FD"));
        if (song.HasCoopBass)
            badgeRow.Children.Add(MakeBadge("Co-Op", "#312E81", "#C7D2FE"));
        if (!string.IsNullOrWhiteSpace(song.AudioModeTag) && song.AudioModeTag.Contains("Multi-Stem", StringComparison.OrdinalIgnoreCase))
            badgeRow.Children.Add(MakeBadge("Multi-Stem", "#0F3D3E", "#5EEAD4"));
        foreach (var tag in AppConfig.GetSongTags(song.SongId))
            badgeRow.Children.Add(MakeBadge($"#{tag}", "#3B0764", "#E9D5FF"));
        if (badgeRow.Children.Count > 0)
            infoStack.Children.Add(badgeRow);

        Grid.SetColumn(infoStack, 1);
        grid.Children.Add(infoStack);

        // Col 2: GH3-Style Star Rating + High Score (right-aligned, matching game screenshot)
        var scoreStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 12, 0) };
        var bestScore = AppConfig.GetHighScore(song.SongId);
        int stars = bestScore?.Stars ?? 0;
        if (stars > 0)
        {
            var fullStars = Math.Clamp(stars, 0, 5);
            var emptyStars = 5 - fullStars;
            var starLine = new string('★', fullStars) + new string('☆', emptyStars);
            scoreStack.Children.Add(new TextBlock
            {
                Text = starLine,
                FontFamily = new System.Windows.Media.FontFamily("Impact, Arial Black"),
                FontSize = 15,
                Foreground = (WpfBrush)new BrushConverter().ConvertFromString(bestScore!.IsFullCombo ? "#B45309" : "#8B7355")!,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Right
            });
        }
        if (bestScore != null && bestScore.BestScore > 0)
        {
            var scoreFg = bestScore.IsFullCombo ? "#B45309" : "#1E293B";
            scoreStack.Children.Add(new TextBlock
            {
                Text = bestScore.IsFullCombo ? $"FC {bestScore.BestScore:N0}" : $"{bestScore.BestScore:N0}",
                FontFamily = new System.Windows.Media.FontFamily("Impact, Arial Black"),
                FontSize = 14,
                FontWeight = FontWeights.Bold,
                Foreground = (WpfBrush)new BrushConverter().ConvertFromString(scoreFg)!,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
                Margin = new Thickness(0, 1, 0, 0)
            });
        }
        // Sparkline mini-difficulty bars
        var cardChartPath = hasProject ? ChartDoctorService.FindChartFileInProject(song.ProjectDirectory) : null;
        if (!string.IsNullOrEmpty(cardChartPath))
        {
            if (!_sparklineCache.TryGetValue(cardChartPath, out var spark))
            {
                spark = ChartDoctorService.ComputeIntensitySparkline(cardChartPath, 16);
                _sparklineCache[cardChartPath] = spark;
            }
            _sparklineCache[song.SongId] = spark;
            if (spark.PeakNps > 0)
            {
                var miniCanvas = new Canvas { Width = 48, Height = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 2, 0, 0) };
                for (int bi = 0; bi < spark.Buckets.Length; bi++)
                {
                    double val = spark.Buckets[bi];
                    double bh = Math.Max(1.5, val * 12.0);
                    var col = val > 0.72 ? WpfColor.FromRgb(180, 60, 60) : val > 0.42 ? WpfColor.FromRgb(180, 140, 30) : WpfColor.FromRgb(80, 140, 80);
                    var bar = new System.Windows.Shapes.Rectangle { Width = 2.0, Height = bh, Fill = new SolidColorBrush(col), RadiusX = 0.5, RadiusY = 0.5 };
                    Canvas.SetLeft(bar, bi * 3.0);
                    Canvas.SetTop(bar, 12.0 - bh);
                    miniCanvas.Children.Add(bar);
                }
                scoreStack.Children.Add(miniCanvas);
            }
        }
        Grid.SetColumn(scoreStack, 2);
        grid.Children.Add(scoreStack);

        // Col 3: Action Buttons (compact for notebook rows)
        var btnRow = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

        if (song.IsTemporarySessionSong && _tempSession.CanKeepSong(song.SongId))
        {
            var keepBtn = new System.Windows.Controls.Button
            {
                Content = "Keep",
                Style = (Style)FindResource("GreenButton"),
                Padding = new Thickness(7, 4, 7, 4),
                Margin = new Thickness(0, 0, 4, 0),
                ToolTip = "Keep this temporary lobby song permanently"
            };
            System.Windows.Automation.AutomationProperties.SetName(keepBtn, $"Keep {song.Title} by {song.Artist} permanently");
            keepBtn.Click += (_, _) =>
            {
                if (!_tempSession.KeepSongPermanently(song.SongId))
                {
                    ShowStageToast("Cleanup incomplete", "Retry cleanup before keeping songs.", "#F59E0B");
                    return;
                }
                RefreshSongsList();
                RefreshTempSessionBanner();
            };
            btnRow.Children.Add(keepBtn);
        }

        var lobbyBtn = new System.Windows.Controls.Button
        {
            Content = song.IsInLobbySetlist ? "✓" : "+",
            Style = (Style)FindResource(song.IsInLobbySetlist ? "FlameButton" : "OutlineButton"),
            Padding = new Thickness(7, 4, 7, 4),
            Margin = new Thickness(0, 0, 4, 0),
            ToolTip = "Toggle Lobby Auto-Sync Setlist"
        };
        System.Windows.Automation.AutomationProperties.SetName(lobbyBtn,
            song.IsInLobbySetlist ? $"Remove {song.Title} from lobby" : $"Add {song.Title} to lobby");
        lobbyBtn.Click += (_, _) =>
        {
            var (nowInLobby, msg) = AppConfig.ToggleLobbySetlist(song.SongId);
            if (msg.Contains("limit reached", StringComparison.OrdinalIgnoreCase))
                WpfMessageBox.Show(msg, "Lobby Setlist Cap", MessageBoxButton.OK, MessageBoxImage.Information);
            song.IsInLobbySetlist = nowInLobby;
            UpdateLobbyCounters();
            RenderSongs(animate: false);
        };
        btnRow.Children.Add(lobbyBtn);

        var editBtn = new System.Windows.Controls.Button
        {
            Content = "Edit",
            Style = (Style)FindResource("OutlineButton"),
            Padding = new Thickness(7, 4, 7, 4),
            Margin = new Thickness(0, 0, 4, 0),
            ToolTip = "Edit Song"
        };
        System.Windows.Automation.AutomationProperties.SetName(editBtn, $"Edit {song.Title} by {song.Artist}");
        editBtn.Click += (_, _) => OpenEditSongDialog(song);
        btnRow.Children.Add(editBtn);

        var moreBtn = new System.Windows.Controls.Button
        {
            Content = "⋮",
            Style = (Style)FindResource("OutlineButton"),
            FontSize = 14,
            FontWeight = FontWeights.Bold,
            Padding = new Thickness(6, 2, 6, 2),
            ToolTip = "More Actions"
        };
        System.Windows.Automation.AutomationProperties.SetName(moreBtn, $"More actions for {song.Title} by {song.Artist}");
        moreBtn.Click += (_, _) =>
        {
            var menu = CreateSongContextMenuShell();
            PopulateSongContextMenu(menu, song);
            menu.PlacementTarget = moreBtn;
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            menu.IsOpen = true;
        };
        btnRow.Children.Add(moreBtn);

        var lazyMenu = CreateSongContextMenuShell();
        card.ContextMenu = lazyMenu;
        card.ContextMenuOpening += (_, _) => PopulateSongContextMenu(lazyMenu, song);

        Grid.SetColumn(btnRow, 3);
        grid.Children.Add(btnRow);

        card.Child = grid;
        return card;
    }

    private System.Windows.Controls.ContextMenu CreateSongContextMenuShell() => new()
    {
        Background = GetFrozenBrush("#14121E"),
        Foreground = System.Windows.Media.Brushes.White,
        BorderBrush = (WpfBrush)FindResource("BorderSubtle"),
        BorderThickness = new Thickness(1),
        Padding = new Thickness(4)
    };

    private System.Windows.Controls.ContextMenu BuildSongContextMenu(CustomSongInfo song)
    {
        var menu = CreateSongContextMenuShell();
        PopulateSongContextMenu(menu, song);
        return menu;
    }

    private void PopulateSongContextMenu(System.Windows.Controls.ContextMenu menu, CustomSongInfo song)
    {
        menu.Items.Clear();
        bool isOnogami = song.CreatedWithOnogamiCreator || song.IsCreatedLocally;
        bool hasProject = !string.IsNullOrWhiteSpace(song.ProjectDirectory) && Directory.Exists(song.ProjectDirectory);
        bool hasAudio = song.HasAudio || !string.IsNullOrEmpty(Gh3Service.FindSongAudioPath(song));
        string? chartFile = hasProject ? ChartDoctorService.FindChartFileInProject(song.ProjectDirectory) : null;

        System.Windows.Controls.MenuItem AddItem(string header, Action onClick, bool isDanger = false)
        {
            var item = new System.Windows.Controls.MenuItem
            {
                Header = header,
                Foreground = isDanger ? new SolidColorBrush(WpfColor.FromRgb(248, 113, 113)) : System.Windows.Media.Brushes.White,
                Padding = new Thickness(10, 6, 14, 6),
                FontSize = 12.5,
                Cursor = System.Windows.Input.Cursors.Hand
            };
            item.Click += (_, _) => onClick();
            menu.Items.Add(item);
            return item;
        }

        if (hasAudio)
        {
            AddItem("▶ Preview Audio Track", () =>
            {
                var audio = Gh3Service.FindSongAudioPath(song);
                if (!string.IsNullOrEmpty(audio)) PlayAudioPreview(audio, song.Title, song, false);
            });
        }

        if (hasProject && !string.IsNullOrEmpty(chartFile))
        {
            AddItem("🎸 Highway 3D Preview & Practice", () =>
            {
                OpenHighwayPreview(song.Title, song.Artist, chartFile, Gh3Service.FindSongAudioPath(song), song.ProjectDirectory, song.SongId);
            });

            // Use ⚕ medical cross icon so it never displays as an empty square
            AddItem("⚕ Chart Doctor (Check & Auto-Fix)", () =>
            {
                OpenChartDoctorDialog(song);
            });
        }

        if (hasAudio)
        {
            AddItem("🎧 Export Practice Stems (Slowdown / Mute)", () =>
            {
                OpenPracticeStemExportDialog(song);
            });
        }

        AddItem("Song details & cover art", () => ShowSongDetails(song));
        AddItem("🎨 Album Art Studio (Update Cover)", async () =>
        {
            await FetchSongCoverArtAsync(song, null);
        });

        if (isOnogami && SongCreatorService.HasAiCache(song.ProjectDirectory))
        {
            AddItem("⚡ Fast Re-Chart (Instant Studio Cache)", () =>
            {
                OpenFastRechartDialog(song);
            });
        }

        if (_selectedExportIds.Count > 0)
        {
            if (!_selectedExportIds.Contains(song.SongId))
            {
                _selectedExportIds.Add(song.SongId);
                UpdateBatchSelectionBarUi();
            }

            AddItem($"➕ Add All Selected to Creator ({_selectedExportIds.Count} songs)", () =>
            {
                BatchAddToCreatorBtn_Click(this, new RoutedEventArgs());
            });
            AddItem($"🎸 Rechart All Selected ({_selectedExportIds.Count} songs)", () =>
            {
                BatchRechartAiBtn_Click(this, new RoutedEventArgs());
            });
            AddItem($"⚡ Fast Re-Chart All Selected ({_selectedExportIds.Count} songs)", () =>
            {
                BatchFastRechartBtn_Click(this, new RoutedEventArgs());
            });
            AddItem($"⚕️ Run Chart Doctor on Selected ({_selectedExportIds.Count} songs)", () =>
            {
                BatchChartDoctorBtn_Click(this, new RoutedEventArgs());
            });
            AddItem($"➕ Add All Selected to Lobby Setlist ({_selectedExportIds.Count} songs)", () =>
            {
                BatchAddLobbyBtn_Click(this, new RoutedEventArgs());
            });
            AddItem($"📦 Export Selected as Package ({_selectedExportIds.Count} songs)", () =>
            {
                ExportSelectedPack_Click(this, new RoutedEventArgs());
            });
            AddItem($"🗑️ Delete All Selected ({_selectedExportIds.Count} songs)", () =>
            {
                BatchDeleteBtn_Click(this, new RoutedEventArgs());
            }, isDanger: true);
        }
        else if (hasAudio)
        {
            AddItem("🎸 Rechart in Song Creator", async () =>
            {
                await RechartSongInCreatorAsync(song);
            });
        }

        if (hasProject && (!song.IsCompiled || song.InstalledInGame == false))
        {
            AddItem("🔨 Compile & Install into GH3", async () =>
            {
                await CompileSongFromMenuAsync(song);
            });
        }
        if (hasProject)
        {
            AddItem("📁 Open Song Folder in Explorer", () =>
            {
                OpenFolderInExplorer(song.ProjectDirectory);
            });
        }

        AddItem("💾 Export Song (.zip / .gh3pack)", () =>
        {
            ExportSingleSong(song);
        });

        menu.Items.Add(new Separator { Background = (WpfBrush)FindResource("BorderSubtle"), Margin = new Thickness(4, 2, 4, 2) });

        AddItem("🗑 Delete Song from Library", () =>
        {
            ConfirmAndDeleteSong(song);
        }, isDanger: true);

        return;
    }

    private static Border MakeBadge(string text, string bgHex, string fgHex) => new()
    {
        Background = GetFrozenBrush(bgHex),
        CornerRadius = new CornerRadius(5),
        Padding = new Thickness(7, 2, 7, 2),
        Margin = new Thickness(0, 0, 5, 0),
        Child = new TextBlock
        {
            Text = text,
            FontSize = 10.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = GetFrozenBrush(fgHex)
        }
    };

    private void UpdateBatchSelectionBarUi(int totalCount = -1)
    {
        if (totalCount < 0) totalCount = _visibleSongs.Count;
        int selCount = _selectedExportIds.Count;
        SelectedSongsCountText.Text = selCount == 0
            ? $"{totalCount:N0} song(s) available"
            : $"{selCount:N0} of {totalCount:N0} song(s) selected";

        bool hasSelection = selCount > 0;
        BatchSelectionBar.Visibility = hasSelection ? Visibility.Visible : Visibility.Collapsed;

        if (BatchActionsDropdownBtn != null) BatchActionsDropdownBtn.Content = $"⚡ Batch Actions ({selCount}) ▾";
        if (BatchAddToCreatorBtn != null) BatchAddToCreatorBtn.Content = $"➕ Add to Creator ({selCount})";
        if (BatchRechartAiBtn != null) BatchRechartAiBtn.Content = $"🎸 Rechart ({selCount})";
        if (BatchFastRechartBtn != null) BatchFastRechartBtn.Content = $"⚡ Fast Re-Chart ({selCount})";
        if (BatchChartDoctorBtn != null) BatchChartDoctorBtn.Content = $"⚕️ Chart Doctor ({selCount})";
        if (BatchAddLobbyBtn != null) BatchAddLobbyBtn.Content = $"+ Lobby ({selCount})";
        if (ExportSelectedBtn != null) ExportSelectedBtn.Content = $"📦 Export ({selCount})";
        if (BatchDeleteBtn != null) BatchDeleteBtn.Content = $"🗑️ Delete ({selCount})";

        if (BatchDeleteBtn != null) BatchDeleteBtn.IsEnabled = hasSelection;
        if (BatchFastRechartBtn != null) BatchFastRechartBtn.IsEnabled = hasSelection;
        if (BatchRechartAiBtn != null) BatchRechartAiBtn.IsEnabled = hasSelection;
        if (BatchAddLobbyBtn != null) BatchAddLobbyBtn.IsEnabled = hasSelection;
        if (ExportSelectedBtn != null) ExportSelectedBtn.IsEnabled = hasSelection;
        if (BatchDeselectAllBtn != null) BatchDeselectAllBtn.IsEnabled = hasSelection;

        if (SelectAllSongsChk != null) SelectAllSongsChk.IsChecked = totalCount > 0 && selCount >= totalCount;
        if (NotebookSelectAllChk != null) NotebookSelectAllChk.IsChecked = totalCount > 0 && selCount >= totalCount;
    }

    private void SelectAllSongsChk_Click(object sender, RoutedEventArgs e)
    {
        bool checkAll = sender == NotebookSelectAllChk
            ? NotebookSelectAllChk?.IsChecked == true
            : SelectAllSongsChk?.IsChecked == true;
        _selectedExportIds.Clear();
        if (checkAll)
        {
            foreach (var s in _visibleSongs)
            {
                if (!string.IsNullOrWhiteSpace(s.SongId))
                    _selectedExportIds.Add(s.SongId);
            }
        }
        UpdateBatchSelectionBarUi();
        RenderSongs(animate: false);
    }

    private void BatchDeselectAllBtn_Click(object sender, RoutedEventArgs e)
    {
        _selectedExportIds.Clear();
        UpdateBatchSelectionBarUi();
        RenderSongs(animate: false);
    }

    private async void BatchDeleteBtn_Click(object sender, RoutedEventArgs e)
    {
        var toDelete = _allSongs.Where(s => _selectedExportIds.Contains(s.SongId)).ToList();
        if (toDelete.Count == 0)
        {
            WpfMessageBox.Show("Select at least one song to delete.", "Batch Delete", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var confirm = WpfMessageBox.Show(
            $"Are you sure you want to remove {toDelete.Count} selected song(s) from Guitar Hero III?\n\nThis removes soundbanks and project directories. A local copy is kept under Career Saves → Deleted songs. Windows Recycle Bin is also requested where supported.",
            "Confirm Bulk Delete",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.Yes) return;

        StopAudioPreview();
        int deleted = 0;
        foreach (var song in toDelete)
        {
            try
            {
                var removal = await ArchiveAndRemoveAsync(song, true);
                if (!removal.Success || removal.Warnings.Count > 0)
                {
                    _logger?.LogWarn($"Incomplete deletion of {song.SongId}: {removal.Message} {string.Join(", ", removal.Warnings)}");
                    continue;
                }
                _selectedExportIds.Remove(song.SongId);
                deleted++;
            }
            catch (Exception ex)
            {
                _logger?.LogWarn($"Failed to delete {song.SongId}: {ex.Message}");
            }
        }

        ShowStageToast(deleted == toDelete.Count ? "BATCH DELETE COMPLETE" : "DELETE INCOMPLETE", $"Removed {deleted} of {toDelete.Count} songs. See Logs for details.", "#EF4444");
        RefreshSongsList();
    }

    private async void BatchFastRechartBtn_Click(object sender, RoutedEventArgs e)
    {
        var targets = _allSongs.Where(s => _selectedExportIds.Contains(s.SongId) && SongCreatorService.HasAiCache(s.ProjectDirectory)).ToList();
        if (targets.Count == 0)
        {
            WpfMessageBox.Show("None of the selected songs have an instant studio analysis cache.\nRun 'Rechart' on a song first to build the instant cache.", "No Fast Cache", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        PageCustoms_StageHud.Report(10, "BATCH FAST RE-CHART", $"Updating {targets.Count} song(s) from instant cache...");
        int count = 0;
        foreach (var s in targets)
        {
            try
            {
                var (ok, _) = await _creator.InstantRechartFromCacheAsync(s.ProjectDirectory, "Standard", 0, true, null);
                if (ok) count++;
            }
            catch { }
        }
        PageCustoms_StageHud.Finish($"Updated {count} song(s) from instant cache!");
        ShowStageToast("⚡ BATCH RE-CHART COMPLETE", $"Re-charted {count} song(s) in seconds.", "#22C55E");
        RefreshSongsList();
    }

    private void BatchActionsDropdownBtn_Click(object sender, RoutedEventArgs e)
    {
        if (BatchActionsDropdownBtn?.ContextMenu != null)
        {
            BatchActionsDropdownBtn.ContextMenu.PlacementTarget = BatchActionsDropdownBtn;
            BatchActionsDropdownBtn.ContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            BatchActionsDropdownBtn.ContextMenu.IsOpen = true;
        }
    }

    private string? ResolveSongAudio(CustomSongInfo song, bool preferGuitarStem = false)
    {
        if (song == null) return null;

        if (!preferGuitarStem && !string.IsNullOrWhiteSpace(song.AudioPath) && File.Exists(song.AudioPath))
            return song.AudioPath;

        var ghAudio = Gh3Service.FindSongAudioPath(song, preferGuitarStem);
        if (!string.IsNullOrWhiteSpace(ghAudio) && File.Exists(ghAudio))
            return ghAudio;

        // Check project directory
        if (!string.IsNullOrWhiteSpace(song.ProjectDirectory) && Directory.Exists(song.ProjectDirectory))
        {
            var found = Directory.GetFiles(song.ProjectDirectory, "*.*", SearchOption.AllDirectories)
                .FirstOrDefault(f => f.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase) ||
                                     f.EndsWith(".wav", StringComparison.OrdinalIgnoreCase) ||
                                     f.EndsWith(".ogg", StringComparison.OrdinalIgnoreCase) ||
                                     f.EndsWith(".flac", StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(found)) return found;
        }

        // Check known library folders
        var candidateRoots = new List<string>();
        if (!string.IsNullOrWhiteSpace(_gh3.GamePath))
        {
            candidateRoots.Add(Path.Combine(_gh3.GamePath, "DATA", "PAK", "Custom_Songs"));
        }
        if (Directory.Exists(@"G:\Guitar Hero Songs")) candidateRoots.Add(@"G:\Guitar Hero Songs");

        var cleanTitle = CleanSongTitleForMatching(song.Title);
        var titleTokens = cleanTitle.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(w => w.Length >= 3 && !IsCommonStopword(w)).ToList();

        var cleanArtist = CleanSongTitleForMatching(song.Artist);
        var artistTokens = cleanArtist.Split(new[] { ' ', ',', '&', '/' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(w => w.Length >= 3 && !IsCommonStopword(w)).ToList();

        foreach (var root in candidateRoots)
        {
            if (!Directory.Exists(root)) continue;
            try
            {
                var subdirs = Directory.GetDirectories(root);
                foreach (var sub in subdirs)
                {
                    var dirName = Path.GetFileName(sub);
                    bool match = false;

                    // 1. Check song.ini if present
                    var iniPath = Path.Combine(sub, "song.ini");
                    if (File.Exists(iniPath))
                    {
                        try
                        {
                            var lines = File.ReadAllLines(iniPath);
                            foreach (var line in lines)
                            {
                                if (line.StartsWith("name", StringComparison.OrdinalIgnoreCase) && line.Contains('='))
                                {
                                    var val = line.Split('=', 2)[1].Trim();
                                    if (val.Equals(song.Title, StringComparison.OrdinalIgnoreCase) ||
                                        CleanSongTitleForMatching(val).Equals(cleanTitle, StringComparison.OrdinalIgnoreCase))
                                    {
                                        match = true;
                                        break;
                                    }
                                }
                            }
                        }
                        catch { }
                    }

                    // 2. Token match on directory name
                    if (!match)
                    {
                        var cleanDir = CleanSongTitleForMatching(dirName);
                        if (cleanDir.Contains(cleanTitle, StringComparison.OrdinalIgnoreCase) ||
                            cleanTitle.Contains(cleanDir, StringComparison.OrdinalIgnoreCase))
                        {
                            match = true;
                        }
                        else if (titleTokens.Count > 0 && titleTokens.All(t => cleanDir.Contains(t, StringComparison.OrdinalIgnoreCase)))
                        {
                            match = true;
                        }
                        else if (titleTokens.Any(t => cleanDir.Contains(t, StringComparison.OrdinalIgnoreCase)) &&
                                 artistTokens.Any(a => cleanDir.Contains(a, StringComparison.OrdinalIgnoreCase)))
                        {
                            match = true;
                        }
                    }

                    if (match)
                    {
                        var files = Directory.GetFiles(sub, "*.*", SearchOption.AllDirectories);
                        if (preferGuitarStem)
                        {
                            var gStem = files.FirstOrDefault(f => Path.GetFileNameWithoutExtension(f).Equals("guitar", StringComparison.OrdinalIgnoreCase) &&
                                (f.EndsWith(".ogg", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".wav", StringComparison.OrdinalIgnoreCase)));
                            if (!string.IsNullOrWhiteSpace(gStem)) return gStem;
                        }

                        var songAudio = files.FirstOrDefault(f => Path.GetFileNameWithoutExtension(f).Equals("song", StringComparison.OrdinalIgnoreCase) &&
                            (f.EndsWith(".ogg", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".wav", StringComparison.OrdinalIgnoreCase)));
                        if (!string.IsNullOrWhiteSpace(songAudio)) return songAudio;

                        var anyAudio = files.FirstOrDefault(f =>
                            f.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase) ||
                            f.EndsWith(".wav", StringComparison.OrdinalIgnoreCase) ||
                            f.EndsWith(".ogg", StringComparison.OrdinalIgnoreCase) ||
                            f.EndsWith(".flac", StringComparison.OrdinalIgnoreCase));
                        if (!string.IsNullOrWhiteSpace(anyAudio)) return anyAudio;
                    }
                }
            }
            catch { }
        }

        return null;
    }

    private static string CleanSongTitleForMatching(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var cleaned = new string(text.Select(c => char.IsLetterOrDigit(c) ? char.ToLowerInvariant(c) : ' ').ToArray());
        return string.Join(" ", cleaned.Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    private static bool IsCommonStopword(string word)
    {
        var lower = word.ToLowerInvariant();
        return lower is "the" or "and" or "for" or "with" or "featuring" or "feat" or "live" or "remastered" or "cover";
    }

    private void PopulateCreatorFormFromQueue(QueuedSongItem item)
    {
        try
        {
            ModeAutoGenRadio.IsChecked = item.Meta.AutoGenerateChart;
            ModeUploadRadio.IsChecked = !item.Meta.AutoGenerateChart;
            CrAudioPathBox.Text = item.AudioPath;
            if (!string.IsNullOrEmpty(item.ChartPath)) CrChartPathBox.Text = item.ChartPath;
            CrTitleBox.Text = item.Meta.Title;
            CrArtistBox.Text = item.Meta.Artist;
            CrAlbumBox.Text = item.Meta.Album;
            CrYearBox.Text = item.Meta.Year.ToString();
            CrGenreBox.Text = item.Meta.Genre;
            CrCharterBox.Text = item.Meta.Charter;
            CrBpmBox.Text = item.Meta.Bpm.ToString("F1");
            CrAutoCompileChk.IsChecked = item.Meta.AutoCompile;
            if (CrSeparateStemsChk != null) CrSeparateStemsChk.IsChecked = item.Meta.SeparateStemsWithDemucs;
            CrVariableTempoChk.IsChecked = item.Meta.UseVariableTempoMap;
            CrNormalizeLoudnessChk.IsChecked = item.Meta.NormalizeLoudness;
            if (CrFadeOutChk != null) CrFadeOutChk.IsChecked = item.Meta.FadeOutSeconds > 0;
            if (CrStadiumChantsChk != null) CrStadiumChantsChk.IsChecked = item.Meta.EnableStadiumChants;
            if (CrBossBattleChk != null) CrBossBattleChk.IsChecked = item.Meta.EnableBossBattle;
            if (CrTradeOffSoloChk != null) CrTradeOffSoloChk.IsChecked = item.Meta.EnableTradeOffSolo;
            if (CrAiLyricsSectionsChk != null) CrAiLyricsSectionsChk.IsChecked = item.Meta.EnableAiLyricsSections;
            if (CrSignCharterChk != null) CrSignCharterChk.IsChecked = item.Meta.EnableCharterSignature;
            SelectComboByFeel(item.Meta.ChartFeel);
            SelectComboByFocus(item.Meta.InstrumentFocus);
            SelectComboByAudioMode(item.Meta.AudioMixMode);
            _creatorPreviewStartMs = item.Meta.PreviewStartMs;
            CrPreviewStartLabel.Text = $"Menu Preview Start: {_creatorPreviewStartMs / 1000.0:F1}s";
            CrProgressLabel.Text = $"Batch Queue ready ({_batchQueue.Count} songs). Click 'Compile Batch Queue ({_batchQueue.Count})' to compile!";
        }
        catch { }
    }

    private SongCreationRequest BuildBatchCreatorRequest(CustomSongInfo song, bool forceAutoGenerateChart, string? chartPath)
    {
        var feel = (CrFeelCombo?.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Standard";
        return new SongCreationRequest
        {
            Title = song.Title,
            Artist = song.Artist,
            Album = song.Album,
            Year = int.TryParse(song.Year, out var y) ? y : DateTime.Now.Year,
            Genre = string.IsNullOrWhiteSpace(CrGenreBox?.Text) ? "Rock" : CrGenreBox.Text.Trim(),
            Charter = string.IsNullOrWhiteSpace(song.Charter) ? "Mad Scientist" : song.Charter,
            Bpm = 120.0,
            PreviewStartMs = 5000,
            AutoDetectBpm = true,
            UseVariableTempoMap = CrVariableTempoChk?.IsChecked ?? true,
            ChartFeel = feel,
            InstrumentFocus = GetSelectedFocusValue(),
            AudioMixMode = GetSelectedAudioModeValue(),
            AutoGenerateChart = forceAutoGenerateChart || string.IsNullOrEmpty(chartPath),
            SeparateStemsWithDemucs = CrSeparateStemsChk?.IsChecked ?? true,
            AutoCompile = CrAutoCompileChk?.IsChecked ?? true,
            NormalizeLoudness = CrNormalizeLoudnessChk?.IsChecked ?? true,
            FadeOutSeconds = CrFadeOutChk?.IsChecked == true ? 2.0 : 0.0,
            UseCachedAiAnalysis = true,
            EnableStadiumChants = CrStadiumChantsChk?.IsChecked ?? true,
            EnableBossBattle = CrBossBattleChk?.IsChecked == true,
            EnableTradeOffSolo = CrTradeOffSoloChk?.IsChecked == true,
            EnableAiLyricsSections = CrAiLyricsSectionsChk?.IsChecked ?? true,
            EnableCharterSignature = CrSignCharterChk?.IsChecked ?? true,
            CharterFriendCode = _friends?.Profile?.FriendCode ?? ""
        };
    }

    private void BatchAddToCreatorBtn_Click(object sender, RoutedEventArgs e)
    {
        var targets = _allSongs.Where(s => _selectedExportIds.Contains(s.SongId)).ToList();
        if (targets.Count == 0)
        {
            WpfMessageBox.Show("Select at least one song to add to Song Creator.", "Add to Creator", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        int added = 0;
        QueuedSongItem? firstItem = null;

        foreach (var song in targets)
        {
            var audio = ResolveSongAudio(song);
            if (string.IsNullOrEmpty(audio) || !File.Exists(audio)) continue;
            var chart = !string.IsNullOrWhiteSpace(song.ProjectDirectory) ? ChartDoctorService.FindChartFileInProject(song.ProjectDirectory) : null;

            var req = BuildBatchCreatorRequest(song, forceAutoGenerateChart: false, chart);
            var qItem = new QueuedSongItem(req, audio, chart);
            _batchQueue.Add(qItem);
            firstItem ??= qItem;
            added++;
        }

        if (added == 0)
        {
            WpfMessageBox.Show("Could not locate source audio files for the selected songs to load into Creator.", "Audio Not Found", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        RenderBatchQueue();
        if (firstItem != null)
        {
            PopulateCreatorFormFromQueue(firstItem);
        }

        NavCreator.IsChecked = true;
        ShowStageToast("➕ ADDED TO CREATOR", $"Queued {added} song(s) using your Song Creator settings!", "#22C55E");
    }

    private async void BatchChartDoctorBtn_Click(object sender, RoutedEventArgs e)
    {
        var targets = _allSongs.Where(s => _selectedExportIds.Contains(s.SongId)).ToList();
        if (targets.Count == 0)
        {
            WpfMessageBox.Show("Select at least one song to run Chart Doctor.", "Chart Doctor", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        PageCustoms_StageHud.Report(15, "BATCH CHART DOCTOR", $"Checking & repairing {targets.Count} song(s)...");
        int fixedCount = 0;
        var opts = new ChartDoctorFixOptions
        {
            GenerateMissingDifficulties = true,
            AddMissingStarPower = true,
            AddMissingSections = true,
            RecompileToGame = true
        };

        foreach (var song in targets)
        {
            if (string.IsNullOrWhiteSpace(song.ProjectDirectory) || !Directory.Exists(song.ProjectDirectory)) continue;
            try
            {
                var (ok, _) = await _chartDoctor.RepairChartAndRecompileAsync(song.ProjectDirectory, opts);
                if (ok) fixedCount++;
            }
            catch { }
        }

        PageCustoms_StageHud.Finish($"Chart Doctor scanned & repaired {fixedCount} song(s)!");
        ShowStageToast("⚕️ CHART DOCTOR COMPLETE", $"Auto-fixed & recompiled {fixedCount} song(s)!", "#22C55E");
        RefreshSongsList();
    }

    private async void BatchRechartAiBtn_Click(object sender, RoutedEventArgs e)
    {
        var targets = _allSongs.Where(s => _selectedExportIds.Contains(s.SongId)).ToList();
        if (targets.Count == 0)
        {
            WpfMessageBox.Show("Select at least one song to rechart.", "Rechart", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        int added = 0;
        QueuedSongItem? firstItem = null;

        foreach (var song in targets)
        {
            var audio = ResolveSongAudio(song);
            if (string.IsNullOrEmpty(audio) || !File.Exists(audio)) continue;
            var chart = !string.IsNullOrWhiteSpace(song.ProjectDirectory) ? ChartDoctorService.FindChartFileInProject(song.ProjectDirectory) : null;

            var req = BuildBatchCreatorRequest(song, forceAutoGenerateChart: true, chart);
            var qItem = new QueuedSongItem(req, audio, chart);
            _batchQueue.Add(qItem);
            firstItem ??= qItem;
            added++;
        }

        if (added == 0)
        {
            WpfMessageBox.Show("None of the selected songs had valid audio files to rechart.", "Audio Not Found", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        RenderBatchQueue();
        if (firstItem != null)
        {
            PopulateCreatorFormFromQueue(firstItem);
        }

        NavCreator.IsChecked = true;
        ShowStageToast("🎸 ADDED TO RECHART QUEUE", $"Added {added} songs to Song Creator batch queue!", "#22C55E");
    }

    private void BatchAddLobbyBtn_Click(object sender, RoutedEventArgs e)
    {
        var targets = _allSongs.Where(s => _selectedExportIds.Contains(s.SongId)).ToList();
        int added = 0;
        foreach (var s in targets)
        {
            if (AppConfig.Current.LobbySetlistIds.Count >= AppConfig.Current.MaxLobbyAutoSyncSongs) break;
            if (!s.IsInLobbySetlist)
            {
                var (ok, _) = AppConfig.ToggleLobbySetlist(s.SongId);
                if (ok) added++;
            }
        }
        ShowStageToast("✓ LOBBY UPDATED", $"Added {added} song(s) to multiplayer lobby setlist.", "#3B82F6");
        RefreshSongsList();
    }

    private void PartyModesMenuBtn_Click(object sender, RoutedEventArgs e)
    {
        PartyModesMenuBtn.ContextMenu.PlacementTarget = PartyModesMenuBtn;
        PartyModesMenuBtn.ContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        PartyModesMenuBtn.ContextMenu.IsOpen = true;
    }

    private void StudioToolsMenuBtn_Click(object sender, RoutedEventArgs e)
    {
        StudioToolsMenuBtn.ContextMenu.PlacementTarget = StudioToolsMenuBtn;
        StudioToolsMenuBtn.ContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        StudioToolsMenuBtn.ContextMenu.IsOpen = true;
    }

    private void StreamShareMenuBtn_Click(object sender, RoutedEventArgs e)
    {
        StreamShareMenuBtn.ContextMenu.PlacementTarget = StreamShareMenuBtn;
        StreamShareMenuBtn.ContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        StreamShareMenuBtn.ContextMenu.IsOpen = true;
    }

    private static readonly string[] Gh3StageVenues =
    {
        "0 — Backyard Bash",
        "1 — Mitch's Moose Lounge",
        "2 — Video Shoot (Default)",
        "3 — Ye Olde Royal Odeon",
        "4 — Shanker's Island",
        "5 — Desert Rock Tour",
        "6 — Kaiju Megadome",
        "7 — Lou's Inferno"
    };

    private void OpenEditSongDialog(CustomSongInfo song)
    {
        var dlg = new Window
        {
            Title = $"Edit Song — {song.Title}",
            Width = 520,
            Height = 570,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            ResizeMode = ResizeMode.NoResize,
            Background = new SolidColorBrush(WpfColor.FromRgb(17, 19, 27)),
            Foreground = System.Windows.Media.Brushes.White
        };

        var stack = new StackPanel { Margin = new Thickness(20) };
        stack.Children.Add(new TextBlock { Text = "Edit Song Info, Stage Venue & Audio Mix", FontSize = 16, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 0, 0, 12) });

        var titleBox = new System.Windows.Controls.TextBox { Text = song.Title, Margin = new Thickness(0, 0, 0, 8) };
        var artistBox = new System.Windows.Controls.TextBox { Text = song.Artist, Margin = new Thickness(0, 0, 0, 8) };
        var albumBox = new System.Windows.Controls.TextBox { Text = "", Margin = new Thickness(0, 0, 0, 8) };
        var charterBox = new System.Windows.Controls.TextBox { Text = string.IsNullOrWhiteSpace(song.Charter) ? "Mad Scientist" : song.Charter, Margin = new Thickness(0, 0, 0, 8) };
        var yearBox = new System.Windows.Controls.TextBox { Text = DateTime.Now.Year.ToString(), Margin = new Thickness(0, 0, 0, 8) };
        var genreBox = new System.Windows.Controls.TextBox { Text = "Rock", Margin = new Thickness(0, 0, 0, 8) };
        var venueCombo = new System.Windows.Controls.ComboBox { Margin = new Thickness(0, 0, 0, 10) };
        foreach (var v in Gh3StageVenues) venueCombo.Items.Add(v);
        venueCombo.SelectedIndex = 2;

        var gtrVolSlider = new Slider { Minimum = -12, Maximum = 6, Value = 0, TickFrequency = 1, IsSnapToTickEnabled = true, Margin = new Thickness(0, 2, 0, 8) };
        var bandVolSlider = new Slider { Minimum = -12, Maximum = 6, Value = 0, TickFrequency = 1, IsSnapToTickEnabled = true, Margin = new Thickness(0, 2, 0, 12) };
        var gtrVolLbl = new TextBlock { Text = "Guitar Volume: 0 dB", FontSize = 12, Foreground = (WpfBrush)FindResource("TextMuted") };
        var bandVolLbl = new TextBlock { Text = "Band / Backing Volume: 0 dB", FontSize = 12, Foreground = (WpfBrush)FindResource("TextMuted") };
        gtrVolSlider.ValueChanged += (_, _) => gtrVolLbl.Text = $"Guitar Volume: {gtrVolSlider.Value:+0;-0;0} dB";
        bandVolSlider.ValueChanged += (_, _) => bandVolLbl.Text = $"Band / Backing Volume: {bandVolSlider.Value:+0;-0;0} dB";

        stack.Children.Add(new TextBlock { Text = "Title", FontSize = 11.5, Foreground = (WpfBrush)FindResource("TextMuted") });
        stack.Children.Add(titleBox);
        stack.Children.Add(new TextBlock { Text = "Artist", FontSize = 11.5, Foreground = (WpfBrush)FindResource("TextMuted") });
        stack.Children.Add(artistBox);
        stack.Children.Add(new TextBlock { Text = "Genre  •  Charter", FontSize = 11.5, Foreground = (WpfBrush)FindResource("TextMuted") });
        var rowGc = new Grid();
        rowGc.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        rowGc.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        rowGc.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(genreBox, 0); Grid.SetColumn(charterBox, 2);
        rowGc.Children.Add(genreBox); rowGc.Children.Add(charterBox);
        stack.Children.Add(rowGc);

        stack.Children.Add(new TextBlock { Text = "GH3 Concert Stage Venue", FontSize = 11.5, Foreground = (WpfBrush)FindResource("TextMuted") });
        stack.Children.Add(venueCombo);
        stack.Children.Add(gtrVolLbl);
        stack.Children.Add(gtrVolSlider);
        stack.Children.Add(bandVolLbl);
        stack.Children.Add(bandVolSlider);

        var recompileChk = new System.Windows.Controls.CheckBox { Content = "Recompile into Guitar Hero III immediately", IsChecked = true, Margin = new Thickness(0, 0, 0, 14) };
        stack.Children.Add(recompileChk);

        var btns = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = System.Windows.HorizontalAlignment.Right };
        var exportChBtn = new System.Windows.Controls.Button { Content = "Export CH .zip", Style = (Style)FindResource("OutlineButton"), Margin = new Thickness(0, 0, 6, 0), ToolTip = "Export this song cleanly for Clone Hero / YARG" };
        exportChBtn.Click += (_, _) =>
        {
            var sfd = new Microsoft.Win32.SaveFileDialog { Title = "Export to Clone Hero / YARG (.zip)", Filter = "Clone Hero Song Archive (*.zip)|*.zip", FileName = $"{song.Artist} - {song.Title}.zip" };
            if (sfd.ShowDialog() == true)
            {
                var (ok, msg) = ChartStudioToolsService.ExportToCloneHeroZip(song, sfd.FileName);
                if (ok) ShowStageToast("📦 CLONE HERO EXPORT!", msg, "#22C55E");
                else WpfMessageBox.Show(msg, "Export Clone Hero", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        };
        var exportGhwtBtn = new System.Windows.Controls.Button { Content = "Export GHWT:DE", Style = (Style)FindResource("OutlineButton"), Margin = new Thickness(0, 0, 6, 0), ToolTip = "Export this song as a Guitar Hero World Tour Definitive Edition mod folder" };
        exportGhwtBtn.Click += (_, _) =>
        {
            var fbd = new Microsoft.Win32.OpenFolderDialog
            {
                Title = "Select Destination Folder for GHWT:DE (e.g. GHWTDE/DATA/MODS/Songs/)",
                Multiselect = false
            };
            if (fbd.ShowDialog() == true && !string.IsNullOrWhiteSpace(fbd.FolderName))
            {
                string safeName = $"{song.Artist} - {song.Title}".Replace('/', '_').Replace('\\', '_');
                string targetSubDir = Path.Combine(fbd.FolderName, safeName);
                var (ok, msg) = ChartStudioToolsService.ExportToGhwtdeFolder(song, targetSubDir);
                if (ok) ShowStageToast("🎸 GHWT:DE EXPORT!", msg, "#22C55E");
                else WpfMessageBox.Show(msg, "Export GHWT:DE", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        };
        var scaleDiffBtn = new System.Windows.Controls.Button { Content = "Scale Diffs (Fill E/M/H)", Style = (Style)FindResource("BlueButton"), Margin = new Thickness(0, 0, 6, 0), ToolTip = "Generate balanced progressive Hard, Medium & Easy tracks on this song" };
        scaleDiffBtn.Click += async (_, _) =>
        {
            scaleDiffBtn.IsEnabled = false;
            scaleDiffBtn.Content = "Scaling...";
            var (ok, msg) = await _studioTools.ScaleChartDifficultyAsync(song.ProjectDirectory, "FillMissingDiffs", recompile: true);
            scaleDiffBtn.IsEnabled = true;
            scaleDiffBtn.Content = "Scale Diffs (Fill E/M/H)";
            if (ok) ShowStageToast("🎚️ DIFFICULTIES SCALED!", msg, "#22C55E");
            else WpfMessageBox.Show(msg, "Difficulty Scaler", MessageBoxButton.OK, MessageBoxImage.Warning);
        };
        var saveBtn = new System.Windows.Controls.Button { Content = "Save & Apply", Style = (Style)FindResource("FlameButton") };
        saveBtn.Click += async (_, _) =>
        {
            saveBtn.IsEnabled = false;
            saveBtn.Content = "Saving...";
            int yr = int.TryParse(yearBox.Text, out var parsedYr) ? parsedYr : DateTime.Now.Year;
            var (ok, msg) = await _creator.UpdateSongMetadataAndRecompileAsync(
                song.ProjectDirectory, titleBox.Text.Trim(), artistBox.Text.Trim(), albumBox.Text.Trim(),
                yr, genreBox.Text.Trim(), 4, 3, gtrVolSlider.Value, bandVolSlider.Value, recompileChk.IsChecked == true,
                charter: charterBox.Text.Trim(), venueSource: Math.Max(0, venueCombo.SelectedIndex));
            dlg.Close();
            RefreshSongsList();
            if (ok) ShowStageToast("★ SONG UPDATED!", msg, "#22C55E");
            else WpfMessageBox.Show(msg, "Update Error", MessageBoxButton.OK, MessageBoxImage.Error);
        };
        btns.Children.Add(exportChBtn);
        btns.Children.Add(exportGhwtBtn);
        btns.Children.Add(scaleDiffBtn);
        btns.Children.Add(saveBtn);
        stack.Children.Add(btns);

        dlg.Content = stack;
        EnableDialogPad(dlg);
        dlg.ShowDialog();
    }

    private void ExperimentalOption_Checked(object sender, RoutedEventArgs e)
    {
        if (IsLoaded && sender is System.Windows.Controls.CheckBox { IsKeyboardFocusWithin: true })
            ShowStageToast("Experimental feature", "Preview the result before installing it in GH3.");
    }

    private async Task CompileSongFromMenuAsync(CustomSongInfo song)
    {
        var target = File.Exists(song.GhprojPath) ? song.GhprojPath :
            Directory.EnumerateFiles(song.ProjectDirectory, "*.ghproj").FirstOrDefault();
        if (target == null)
        {
            PageCustoms_StageHud.SetError("PROJECT MISSING", "Open the chart and audio in Song Creator to create a .ghproj file.");
            return;
        }

        PageCustoms_StageHud.Report(25, "COMPILING CUSTOM SONG", $"Compiling '{song.Title}' into Guitar Hero III...");
        var res = await _compiler.CompileSongProjectAsync(target);
        if (res.Success)
        {
            PageCustoms_StageHud.Finish($"Compiled & installed '{song.Title}'!");
            WpfMessageBox.Show($"Compiled & installed '{song.Title}' directly into Guitar Hero III.", "Compilation Complete", MessageBoxButton.OK, MessageBoxImage.Information);
            RefreshSongsList();
        }
        else
        {
            PageCustoms_StageHud.SetError("COMPILATION FAILED", res.Message);
            WpfMessageBox.Show($"Compilation failed:\n{res.Message}", "Compiler Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async Task CompileSongCardAsync(CustomSongInfo song, System.Windows.Controls.Button btn)
    {
        var target = !string.IsNullOrWhiteSpace(song.GhprojPath) ? song.GhprojPath : song.ProjectDirectory;
        if (string.IsNullOrWhiteSpace(target)) return;

        btn.IsEnabled = false;
        btn.Content = "Compiling...";
        try
        {
            var res = await _compiler.CompileSongProjectAsync(target);
            if (res.Success)
            {
                WpfMessageBox.Show($"Compiled & installed '{song.Title}' directly into Guitar Hero III.", "Compilation Complete", MessageBoxButton.OK, MessageBoxImage.Information);
                RefreshSongsList();
            }
            else
            {
                WpfMessageBox.Show($"Compilation failed:\n{res.Message}", "Compiler Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
        finally
        {
            btn.IsEnabled = true;
            btn.Content = "Compile";
        }
    }

    private static void OpenFolderInExplorer(string dir)
    {
        if (Directory.Exists(dir))
            Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = $"\"{dir}\"", UseShellExecute = true });
    }

    private void ExportSingleSong(CustomSongInfo song)
    {
        try
        {
            var bytes = _gh3.PackageSong(song.SongId);
            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                Title = "Export Custom Song Package",
                Filter = "GH3-Sync Song (*.gh3song)|*.gh3song|ZIP Archive (*.zip)|*.zip",
                FileName = $"{song.SongId}.gh3song"
            };
            if (dlg.ShowDialog() == true)
            {
                File.WriteAllBytes(dlg.FileName, bytes);
                WpfMessageBox.Show($"Exported '{song.Title}' ({bytes.Length / (1024.0 * 1024.0):F1} MB).", "Export Complete", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }
        catch (Exception ex)
        {
            WpfMessageBox.Show($"Export error: {ex.Message}", "Export Failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OpenHighwayPreview(string title, string artist, string chartPath, string? audioPath, string? projectDir, string? songId = null)
    {
        StopAudioPreview();
        var win = new HighwayPreviewWindow(title, artist, chartPath, audioPath, projectDir, _chartDoctor, songId, _studioTools) { Owner = this };
        win.SongRecompiled += () => Dispatcher.Invoke(() => { _sparklineCache.Remove(chartPath); RefreshSongsList(); });
        win.ScoreRecorded += () => Dispatcher.Invoke(RefreshSongsList);
        win.PreviewRunRecorded += () => { if (NavHome.IsChecked == true) { RefreshTour(); RefreshPractice(); RefreshShelf(); } };
        win.Show();
    }

    private void SpinRouletteBtn_Click(object sender, RoutedEventArgs e)
    {
        var pool = _allSongs.Where(s => !s.IsProject).ToList();
        if (_currentFilter == "lobby") pool = pool.Where(s => s.IsInLobbySetlist).ToList();
        else if (_currentFilter == "favorites") pool = pool.Where(s => s.IsFavorite).ToList();
        if (pool.Count == 0) pool = _allSongs.ToList();
        if (pool.Count == 0)
        {
            WpfMessageBox.Show("Install at least one custom song to spin Encore Roulette!", "Encore Roulette", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var win = new EncoreRouletteWindow(
            pool,
            song => { var a = Gh3Service.FindSongAudioPath(song); if (!string.IsNullOrEmpty(a)) PlayAudioPreview(a, song.Title, song); },
            song => { var ch = ChartDoctorService.FindChartFileInProject(song.ProjectDirectory); if (!string.IsNullOrEmpty(ch)) OpenHighwayPreview(song.Title, song.Artist, ch, Gh3Service.FindSongAudioPath(song), song.ProjectDirectory, song.SongId); })
        { Owner = this };
        EnableDialogPad(win);
        win.ShowDialog();
    }

    private void ExportSetlistPosterBtn_Click(object sender, RoutedEventArgs e)
    {
        var lobbyIds = new HashSet<string>(AppConfig.Current.LobbySetlistIds ?? new(), StringComparer.OrdinalIgnoreCase);
        var list = _allSongs.Where(s => lobbyIds.Contains(s.SongId) || s.IsInLobbySetlist).ToList();
        string title = "TONIGHT'S LOBBY SETLIST";
        if (list.Count == 0)
        {
            list = _allSongs.ToList();
            title = "CUSTOM SETLIST";
        }
        if (list.Count == 0)
        {
            WpfMessageBox.Show("Add at least one custom song before generating a Concert Tour Poster.", "Setlist Poster", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Export Concert Tour Setlist Poster (.png)",
            Filter = "PNG Image (*.png)|*.png",
            FileName = $"GH3_Setlist_Poster_{DateTime.Now:yyyyMMdd}.png"
        };
        if (dlg.ShowDialog() != true) return;

        PageCustoms_StageHud.Report(35, "RENDERING CONCERT POSTER", "Composing 1200×1600 stage poster with authentic typography...");
        try
        {
            SetlistPosterService.ExportSetlistPosterPng(dlg.FileName, _friends.Profile.Username, _friends.Profile.FriendCode, title, list);
            PageCustoms_StageHud.Finish("Concert tour poster exported!");
            WpfMessageBox.Show($"Saved high-res Concert Tour Setlist Poster (1200×1600) to:\n{dlg.FileName}\n\nReady to drop straight into Discord!", "Setlist Poster Exported", MessageBoxButton.OK, MessageBoxImage.Information);
            OpenFolderInExplorer(Path.GetDirectoryName(dlg.FileName)!);
        }
        catch (Exception ex)
        {
            PageCustoms_StageHud.SetError("POSTER EXPORT FAILED", ex.Message);
            WpfMessageBox.Show($"Could not generate poster: {ex.Message}", "Poster Error", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private CancellationTokenSource? _soundcheck;

    private async void VolumeSoundcheckBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_soundcheck != null) { _soundcheck.Cancel(); return; }
        using var run = new CancellationTokenSource();
        _soundcheck = run;
        var menu = sender as System.Windows.Controls.MenuItem;
        var header = menu?.Header;
        if (menu != null) menu.Header = "Cancel Soundcheck";
        var target = Loudness.Target(AppConfig.Current.AudioTargetLufs);
        var songs = _allSongs.ToList();
        try
        {
            PageCustoms_StageHud.Report(1, "SOUNDCHECK", $"Target {target} LUFS • Cancel from Studio Tools");
            var reports = await _practiceAudio.ScanLibraryLoudnessAsync(songs, (i, title) =>
                PageCustoms_StageHud.Report(i * 100 / Math.Max(1, songs.Count), "SCANNING PROJECT MASTERS", title), run.Token);
            var fixes = reports.Where(r => r.NeedsNormalization).ToList();
            var summary = $"Target {target} LUFS • {fixes.Count} outside target • {reports.Count(r => r.Reading == null)} unknown • {songs.Count - reports.Count} without a project master\n\n" +
                string.Join("\n", reports.OrderByDescending(r => r.NeedsNormalization).Take(10).Select(r => $"{r.Song.Title} • {r.StatusLabel}"));
            PageCustoms_StageHud.Reset();
            if (fixes.Count == 0)
            {
                WpfMessageBox.Show(summary, "Soundcheck results", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            if (WpfMessageBox.Show(summary + $"\n\nNormalize and recompile {fixes.Count} projects? Original masters are retained. This can update installed songs.",
                "Soundcheck", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            var (_, failed, result) = await _practiceAudio.NormalizeSongsBatchAsync(fixes, (i, title) =>
                PageCustoms_StageHud.Report(i * 100 / fixes.Count, "NORMALIZING", title), run.Token);
            PageCustoms_StageHud.Reset();
            WpfMessageBox.Show(result, "Soundcheck results", MessageBoxButton.OK, failed > 0 ? MessageBoxImage.Warning : MessageBoxImage.Information);
        }
        catch (OperationCanceledException) { PageCustoms_StageHud.Reset(); }
        catch (Exception ex) { PageCustoms_StageHud.SetError("SOUNDCHECK ERROR", ex.Message); }
        finally
        {
            if (menu != null) menu.Header = header;
            _soundcheck = null;
        }
    }

    private async void VerifyLibrary_Click(object sender, RoutedEventArgs e)
    {
        var peer = _lastPeerManifest;
        if (peer == null || _isLastPeerOfflineCatalog)
        {
            ShowStageToast("VERIFY FILES", "Connect to a live player for file and slot checks.", "#F59E0B");
            return;
        }
        VerifyLibraryButton.IsEnabled = false;
        VerifyLibraryButton.Content = "Reading files…";
        try
        {
            var local = await Task.Run(_gh3.GenerateManifest);
            if (peer == _lastPeerManifest)
                WpfMessageBox.Show(LibraryVerification.Report(local, peer), "File and slot comparison", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex) { WpfMessageBox.Show(ex.Message, "Verification incomplete", MessageBoxButton.OK, MessageBoxImage.Warning); }
        finally
        {
            VerifyLibraryButton.IsEnabled = true;
            VerifyLibraryButton.Content = "Verify files and slots";
        }
    }

    private void AutoHealLibraryBtn_Click(object sender, RoutedEventArgs e)
    {
        PageCustoms_StageHud.Report(25, "LIBRARY HEALTH SCAN", "Scanning file integrity, PAK headers, and QB consistency...");
        var report = _libraryHealth.ScanLibrary();
        var details = string.Join("\n", report.Findings.Select(f => $"[{(f.Severity == "OK" ? "✓ OK" : f.Severity.ToUpperInvariant())}] {f.Category}: {f.Message}"));
        if (report.IssueCount == 0)
        {
            PageCustoms_StageHud.Finish("Library is 100% healthy!");
            WpfMessageBox.Show(report.Summary + "\n\n" + details, "🩺 Library Health Check — All Healthy", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var ask = WpfMessageBox.Show(report.Summary + "\n\n" + details + "\n\nRun 1-click Auto-Heal now? (Creates a Career Save backup first.)",
            "🩺 Library Health Scanner", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (ask == MessageBoxResult.Yes)
        {
            PageCustoms_StageHud.Report(70, "AUTO-HEALING ASSETS", "Repairing song mappings and synchronizing cache...");
            var (ok, msg) = _libraryHealth.AutoHealLibrary();
            RefreshSongsList();
            if (ok) PageCustoms_StageHud.Finish("Library auto-heal complete!");
            else PageCustoms_StageHud.SetError("AUTO-HEAL WARNING", msg);
            WpfMessageBox.Show(msg, ok ? "Auto-Heal Complete" : "Auto-Heal Note", MessageBoxButton.OK, ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }
        else
        {
            PageCustoms_StageHud.Reset();
        }
    }

    private void OpenTagPickerDialog(CustomSongInfo song)
    {
        var dlg = new Window
        {
            Title = $"Custom Tags — {song.Title}",
            Width = 370, Height = 250,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this, ResizeMode = ResizeMode.NoResize,
            Background = new SolidColorBrush(WpfColor.FromRgb(17, 19, 27)),
            Foreground = System.Windows.Media.Brushes.White
        };
        var sp = new StackPanel { Margin = new Thickness(18) };
        sp.Children.Add(new TextBlock { Text = $"Toggle Tags for '{song.Title}'", FontSize = 14.5, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 0, 0, 12) });

        var currentTags = AppConfig.GetSongTags(song.SongId);
        var wrap = new WrapPanel { Margin = new Thickness(0, 0, 0, 14) };
        foreach (var tag in new[] { "Warmup", "Shred", "Party", "Chill", "Co-Op", "Live" })
        {
            var chk = new System.Windows.Controls.CheckBox
            {
                Content = $"#{tag}",
                IsChecked = currentTags.Any(t => t.Equals(tag, StringComparison.OrdinalIgnoreCase)),
                Margin = new Thickness(0, 0, 16, 10),
                Foreground = System.Windows.Media.Brushes.White
            };
            chk.Click += (_, _) => AppConfig.ToggleSongTag(song.SongId, tag);
            wrap.Children.Add(chk);
        }
        sp.Children.Add(wrap);
        var doneBtn = new System.Windows.Controls.Button { Content = "Done", Style = (Style)FindResource("FlameButton"), HorizontalAlignment = System.Windows.HorizontalAlignment.Right };
        doneBtn.Click += (_, _) => dlg.Close();
        sp.Children.Add(doneBtn);
        dlg.Content = sp;
        EnableDialogPad(dlg);
        dlg.ShowDialog();
        RenderSongs();
    }

    private async Task FetchSongCoverArtAsync(CustomSongInfo song, System.Windows.Controls.Button? btn)
    {
        if (btn != null)
        {
            btn.IsEnabled = false;
            btn.Content = "...";
        }
        try
        {
            var res = await _albumMeta.FetchMetadataAndCoverAsync(song.Title, song.Artist, song.ProjectDirectory);
            if (res.Found)
            {
                RefreshSongsList();
                WpfMessageBox.Show(res.Message, "Cover Art Updated", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else WpfMessageBox.Show(res.Message, "Cover Art Lookup", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        finally
        {
            if (btn != null)
            {
                btn.IsEnabled = true;
                btn.Content = "🎨 Art";
            }
        }
    }

    private void OpenPracticeStemExportDialog(CustomSongInfo song)
    {
        var dlg = new Window
        {
            Title = $"Real-Guitar Practice Stem Exporter — {song.Title}",
            Width = 480, Height = 285,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this, ResizeMode = ResizeMode.NoResize,
            Background = new SolidColorBrush(WpfColor.FromRgb(17, 19, 27)),
            Foreground = System.Windows.Media.Brushes.White
        };
        var sp = new StackPanel { Margin = new Thickness(20) };
        sp.Children.Add(new TextBlock { Text = $"🎧 Practice Audio Exporter — {song.Title}", FontSize = 15.5, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 0, 0, 6) });
        sp.Children.Add(new TextBlock
        {
            Text = "Export practice MP3s to jam on a real electric guitar or learn fast solos by ear:",
            FontSize = 12, Foreground = new SolidColorBrush(WpfColor.FromRgb(148, 163, 184)), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12)
        });

        var statusTxt = new TextBlock { Text = "", FontSize = 11.5, Foreground = new SolidColorBrush(WpfColor.FromRgb(253, 186, 116)), Margin = new Thickness(0, 8, 0, 0), TextWrapping = TextWrapping.Wrap };
        var outDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), "GH3-Sync Practice Tracks");

        async Task RunMode(string mode, System.Windows.Controls.Button b)
        {
            b.IsEnabled = false;
            var (ok, path, msg) = await _practiceAudio.ExportPracticeTrackAsync(song, mode, outDir, (_, s) => Dispatcher.Invoke(() => statusTxt.Text = s));
            b.IsEnabled = true;
            statusTxt.Text = msg;
            if (ok) OpenFolderInExplorer(outDir);
            WpfMessageBox.Show(msg, ok ? "Practice Track Exported" : "Export Note", MessageBoxButton.OK, ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }

        var b1 = new System.Windows.Controls.Button { Content = "🐢 Export 75% Pitch-Preserved Slowdown MP3", Style = (Style)FindResource("GreenButton"), Margin = new Thickness(0, 0, 0, 8) };
        b1.Click += async (_, _) => await RunMode("slow75", b1);
        var b2 = new System.Windows.Controls.Button { Content = "🎸 Export Guitarless Backing Track (Play Real Guitar!)", Style = (Style)FindResource("FlameButton"), Margin = new Thickness(0, 0, 0, 8) };
        b2.Click += async (_, _) => await RunMode("guitarless", b2);
        var b3 = new System.Windows.Controls.Button { Content = "🎧 Export Isolated Solo Guitar Stem", Style = (Style)FindResource("BlueButton") };
        b3.Click += async (_, _) => await RunMode("solo", b3);

        sp.Children.Add(b1);
        sp.Children.Add(b2);
        sp.Children.Add(b3);
        sp.Children.Add(statusTxt);
        dlg.Content = sp;
        EnableDialogPad(dlg);
        dlg.ShowDialog();
    }

    private void OpenChartDoctorDialog(CustomSongInfo song)
    {
        var report = _chartDoctor.AnalyzeProject(song.ProjectDirectory);
        var dlg = new Window
        {
            Title = $"Chart Doctor — {song.Title}",
            Width = 560,
            Height = 470,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            ResizeMode = ResizeMode.NoResize,
            Background = new SolidColorBrush(WpfColor.FromRgb(17, 19, 27)),
            Foreground = System.Windows.Media.Brushes.White
        };

        var stack = new StackPanel { Margin = new Thickness(20) };
        stack.Children.Add(new TextBlock { Text = $"🩺 Chart Doctor — {song.Title}", FontSize = 16.5, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 0, 0, 6) });
        stack.Children.Add(new TextBlock
        {
            Text = report.Summary,
            FontSize = 12,
            Foreground = new SolidColorBrush(report.Issues.Count == 0 ? WpfColor.FromRgb(110, 231, 183) : WpfColor.FromRgb(253, 224, 71)),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 10)
        });

        if (report.Issues.Count > 0)
        {
            var issuesBox = new Border
            {
                Background = new SolidColorBrush(WpfColor.FromRgb(11, 13, 20)),
                BorderBrush = new SolidColorBrush(WpfColor.FromRgb(51, 65, 85)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10),
                Margin = new Thickness(0, 0, 0, 12)
            };
            var iStack = new StackPanel();
            foreach (var iss in report.Issues)
            {
                iStack.Children.Add(new TextBlock
                {
                    Text = $"• [{iss.Severity}] {iss.Description}",
                    FontSize = 11.5,
                    Foreground = new SolidColorBrush(WpfColor.FromRgb(226, 232, 240)),
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 0, 0, 4)
                });
            }
            issuesBox.Child = iStack;
            stack.Children.Add(issuesBox);
        }

        var genDiffsChk = new System.Windows.Controls.CheckBox { Content = "Auto-generate missing Easy / Medium / Hard difficulties", IsChecked = true, Margin = new Thickness(0, 0, 0, 6) };
        var spChk = new System.Windows.Controls.CheckBox { Content = "Auto-insert balanced Star Power phrases (if missing)", IsChecked = true, Margin = new Thickness(0, 0, 0, 6) };
        var secChk = new System.Windows.Controls.CheckBox { Content = "Auto-insert Practice Mode sections (if missing)", IsChecked = true, Margin = new Thickness(0, 0, 0, 6) };
        var openChk = new System.Windows.Controls.CheckBox { Content = "Convert Clone Hero Open Notes (N 7) → Classic Green (N 0)", IsChecked = false, Margin = new Thickness(0, 0, 0, 10) };

        var offLbl = new TextBlock { Text = "Sync Offset Shift: 0 ms", FontSize = 12, Foreground = new SolidColorBrush(WpfColor.FromRgb(125, 211, 252)) };
        var offSlider = new Slider { Minimum = -250, Maximum = 250, Value = 0, TickFrequency = 10, IsSnapToTickEnabled = true, Margin = new Thickness(0, 3, 0, 14) };
        offSlider.ValueChanged += (_, _) => offLbl.Text = $"Sync Offset Shift: {(int)offSlider.Value:+0;-0;0} ms";

        stack.Children.Add(genDiffsChk);
        stack.Children.Add(spChk);
        stack.Children.Add(secChk);
        stack.Children.Add(openChk);
        stack.Children.Add(offLbl);
        stack.Children.Add(offSlider);

        var statusLbl = new TextBlock { Text = "", FontSize = 11.5, Foreground = new SolidColorBrush(WpfColor.FromRgb(253, 186, 116)), Margin = new Thickness(0, 0, 0, 10) };
        stack.Children.Add(statusLbl);

        var btns = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = System.Windows.HorizontalAlignment.Right };
        var closeBtn = new System.Windows.Controls.Button { Content = "Close", Style = (Style)FindResource("OutlineButton"), Margin = new Thickness(0, 0, 8, 0) };
        closeBtn.Click += (_, _) => dlg.Close();
        var fixBtn = new System.Windows.Controls.Button { Content = "Fix & Recompile into GH3", Style = (Style)FindResource("FlameButton") };
        fixBtn.Click += async (_, _) =>
        {
            fixBtn.IsEnabled = false;
            fixBtn.Content = "Repairing...";
            var opts = new ChartDoctorFixOptions
            {
                GenerateMissingDifficulties = genDiffsChk.IsChecked == true,
                AddMissingStarPower = spChk.IsChecked == true,
                AddMissingSections = secChk.IsChecked == true,
                ConvertOpenNotesToClassicGh3 = openChk.IsChecked == true,
                OffsetShiftMs = (int)Math.Round(offSlider.Value),
                RecompileToGame = true
            };
            var (ok, msg) = await _chartDoctor.RepairChartAndRecompileAsync(song.ProjectDirectory, opts, s => Dispatcher.Invoke(() => statusLbl.Text = s));
            dlg.Close();
            RefreshSongsList();
            WpfMessageBox.Show(msg, ok ? "Chart Doctor Complete" : "Chart Doctor Note", MessageBoxButton.OK, ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
        };
        btns.Children.Add(closeBtn);
        btns.Children.Add(fixBtn);
        stack.Children.Add(btns);

        dlg.Content = stack;
        EnableDialogPad(dlg);
        dlg.ShowDialog();
    }

    private void OpenFastRechartDialog(CustomSongInfo song)
    {
        var dlg = new Window
        {
            Title = $"⚡ 5-Second Fast Re-Chart — {song.Title}",
            Width = 460,
            Height = 300,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            ResizeMode = ResizeMode.NoResize,
            Background = new SolidColorBrush(WpfColor.FromRgb(17, 19, 27)),
            Foreground = System.Windows.Media.Brushes.White
        };

        var stack = new StackPanel { Margin = new Thickness(20) };
        stack.Children.Add(new TextBlock { Text = "⚡ Instant Re-Chart (Cached Studio Analysis)", FontSize = 15.5, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 0, 0, 5) });
        stack.Children.Add(new TextBlock
        {
            Text = "Rebuilds the chart & recompiles into Guitar Hero III in ~5 seconds using this song's cached Basic Pitch + Librosa analysis (no Demucs wait!).",
            FontSize = 12,
            Foreground = new SolidColorBrush(WpfColor.FromRgb(148, 163, 184)),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12)
        });

        stack.Children.Add(new TextBlock { Text = "Chart Density / Feel", FontSize = 12, Foreground = new SolidColorBrush(WpfColor.FromRgb(203, 213, 225)), Margin = new Thickness(0, 0, 0, 4) });
        var feelCombo = new System.Windows.Controls.ComboBox { Margin = new Thickness(0, 0, 0, 12) };
        feelCombo.Items.Add("Casual");
        feelCombo.Items.Add("Standard");
        feelCombo.Items.Add("Shredder");
        feelCombo.SelectedIndex = 1;
        stack.Children.Add(feelCombo);

        var offLbl = new TextBlock { Text = "Sync Offset Nudge: 0 ms", FontSize = 12, Foreground = new SolidColorBrush(WpfColor.FromRgb(125, 211, 252)) };
        var offSlider = new Slider { Minimum = -200, Maximum = 200, Value = 0, TickFrequency = 10, IsSnapToTickEnabled = true, Margin = new Thickness(0, 3, 0, 14) };
        offSlider.ValueChanged += (_, _) => offLbl.Text = $"Sync Offset Nudge: {(int)offSlider.Value:+0;-0;0} ms";
        stack.Children.Add(offLbl);
        stack.Children.Add(offSlider);

        var statusLbl = new TextBlock { Text = "", FontSize = 11.5, Foreground = new SolidColorBrush(WpfColor.FromRgb(253, 186, 116)), Margin = new Thickness(0, 0, 0, 10) };
        stack.Children.Add(statusLbl);

        var btns = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = System.Windows.HorizontalAlignment.Right };
        var goBtn = new System.Windows.Controls.Button { Content = "⚡ Rebuild & Recompile", Style = (Style)FindResource("GreenButton") };
        goBtn.Click += async (_, _) =>
        {
            goBtn.IsEnabled = false;
            goBtn.Content = "Rebuilding...";
            var feel = feelCombo.SelectedItem?.ToString() ?? "Standard";
            var (ok, msg) = await _creator.InstantRechartFromCacheAsync(song.ProjectDirectory, feel, (int)Math.Round(offSlider.Value), true, s => Dispatcher.Invoke(() => statusLbl.Text = s));
            dlg.Close();
            RefreshSongsList();
            WpfMessageBox.Show(msg, ok ? "Instant Re-Chart Complete" : "Instant Re-Chart Note", MessageBoxButton.OK, ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
        };
        btns.Children.Add(goBtn);
        stack.Children.Add(btns);

        dlg.Content = stack;
        EnableDialogPad(dlg);
        dlg.ShowDialog();
    }

    // ==================== SETLIST PRESETS & PARTY SHUFFLE ====================
    private bool _suppressPresetSelection;

    private void RefreshSetlistPresets()
    {
        _suppressPresetSelection = true;
        try
        {
            SetlistPresetCombo.Items.Clear();
            SetlistPresetCombo.Items.Add("-- Load Setlist Preset --");
            foreach (var p in AppConfig.Current.SetlistPresets ?? new())
                SetlistPresetCombo.Items.Add($"{p.Name} ({p.SongIds.Count} songs)");
            SetlistPresetCombo.SelectedIndex = 0;
        }
        finally { _suppressPresetSelection = false; }
    }

    private void SetlistPresetCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressPresetSelection || !IsLoaded) return;
        int idx = SetlistPresetCombo.SelectedIndex - 1;
        var presets = AppConfig.Current.SetlistPresets ?? new();
        if (idx < 0 || idx >= presets.Count) return;

        var chosen = presets[idx];
        int cap = Math.Clamp(AppConfig.Current.MaxLobbyAutoSyncSongs, 1, 25);
        AppConfig.Current.LobbySetlistIds = chosen.SongIds.Take(cap).ToList();
        AppConfig.Save();
        RefreshSongsList();
        WpfMessageBox.Show($"Loaded Setlist Preset '{chosen.Name}' ({AppConfig.Current.LobbySetlistIds.Count} songs active in Lobby Setlist).", "Setlist Preset Loaded", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void SaveSetlistPresetBtn_Click(object sender, RoutedEventArgs e)
    {
        var currentLobby = AppConfig.Current.LobbySetlistIds ?? new();
        if (currentLobby.Count == 0)
        {
            WpfMessageBox.Show("Tag at least 1 song with '+ Lobby' in My Customs first before saving a preset.", "Save Setlist Preset", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dlg = new Window
        {
            Title = "Save Lobby Setlist Preset",
            Width = 380,
            Height = 180,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            ResizeMode = ResizeMode.NoResize,
            Background = new SolidColorBrush(WpfColor.FromRgb(17, 19, 27)),
            Foreground = System.Windows.Media.Brushes.White
        };
        var sp = new StackPanel { Margin = new Thickness(18) };
        sp.Children.Add(new TextBlock { Text = $"Preset Name ({currentLobby.Count} songs):", FontSize = 13, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8) });
        var nameBox = new System.Windows.Controls.TextBox { Text = "Friday Night Co-Op", Margin = new Thickness(0, 0, 0, 14) };
        sp.Children.Add(nameBox);
        var saveBtn = new System.Windows.Controls.Button { Content = "Save Preset", Style = (Style)FindResource("FlameButton"), HorizontalAlignment = System.Windows.HorizontalAlignment.Right };
        saveBtn.Click += (_, _) => { dlg.DialogResult = true; dlg.Close(); };
        sp.Children.Add(saveBtn);
        dlg.Content = sp;
        EnableDialogPad(dlg);

        if (dlg.ShowDialog() == true)
        {
            var name = nameBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(name)) return;
            AppConfig.Current.SetlistPresets ??= new();
            AppConfig.Current.SetlistPresets.RemoveAll(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            AppConfig.Current.SetlistPresets.Add(new SetlistPreset { Name = name, SongIds = currentLobby.ToList(), CreatedAt = DateTime.UtcNow });
            AppConfig.Save();
            RefreshSetlistPresets();
        }
    }

    private void DeleteSetlistPresetBtn_Click(object sender, RoutedEventArgs e)
    {
        int idx = SetlistPresetCombo.SelectedIndex - 1;
        var presets = AppConfig.Current.SetlistPresets ?? new();
        if (idx < 0 || idx >= presets.Count)
        {
            WpfMessageBox.Show("Select a saved preset from the dropdown first to delete it.", "Delete Preset", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var removed = presets[idx].Name;
        presets.RemoveAt(idx);
        AppConfig.Save();
        RefreshSetlistPresets();
        WpfMessageBox.Show($"Deleted Setlist Preset '{removed}'.", "Preset Deleted", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void ShuffleLobbySetlistBtn_Click(object sender, RoutedEventArgs e)
    {
        var installed = _allSongs.Where(s => !s.IsProject).ToList();
        if (installed.Count == 0)
        {
            WpfMessageBox.Show("No compiled custom songs installed yet to shuffle.", "Shuffle Setlist", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        int cap = Math.Clamp(AppConfig.Current.MaxLobbyAutoSyncSongs, 1, 25);
        var picked = installed.OrderBy(_ => Random.Shared.Next()).Take(Math.Min(cap, installed.Count)).ToList();
        AppConfig.Current.LobbySetlistIds = picked.Select(s => s.SongId).ToList();
        AppConfig.Save();
        RefreshSongsList();
        WpfMessageBox.Show($"Shuffled {picked.Count} random songs into your active Lobby Auto-Sync Setlist!\n\n• " + string.Join("\n• ", picked.Select(p => $"{p.Title} — {p.Artist}")),
            "🎲 Party Setlist Ready!", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private CustomSongInfo? _rechartingSong;

    private async Task RechartSongInCreatorAsync(CustomSongInfo song)
    {
        var audio = ResolveSongAudio(song, preferGuitarStem: false);
        if (string.IsNullOrWhiteSpace(audio) || !File.Exists(audio))
        {
            WpfMessageBox.Show("Source audio file was not found for this song.", "Rechart Studio", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _rechartingSong = song;
        _editingQueueIndex = -1;
        AddToQueueBtn.Content = "+ Add to Batch Queue";
        NavCreator.IsChecked = true;
        ModeAutoGenRadio.IsChecked = true;
        CrAudioPathBox.Text = audio;
        CrTitleBox.Text = song.Title;
        CrArtistBox.Text = song.Artist;
        CrFocusCombo.SelectedIndex = 0; // Auto (Smart Multi-Lead)
        CrAudioMixCombo.SelectedIndex = 0; // Auto
        CrFeelCombo.SelectedIndex = 1; // Standard
        CrProgressLabel.Text = $"Loaded '{song.Title}' for studio re-charting! Click 'Create & Compile Song' when ready.";

        // Also add to batch queue if not already queued
        if (!_batchQueue.Any(q => q.Meta.Title.Equals(song.Title, StringComparison.OrdinalIgnoreCase)))
        {
            var req = new SongCreationRequest
            {
                Title = song.Title,
                Artist = song.Artist,
                Album = song.Album,
                Year = int.TryParse(song.Year, out var y) ? y : DateTime.Now.Year,
                Genre = "Rock",
                Charter = string.IsNullOrWhiteSpace(song.Charter) ? "Mad Scientist" : song.Charter,
                Bpm = 120.0,
                PreviewStartMs = 5000,
                AutoDetectBpm = true,
                UseVariableTempoMap = true,
                ChartFeel = "Standard",
                InstrumentFocus = "Auto",
                AudioMixMode = "Auto",
                AutoGenerateChart = true,
                AutoCompile = true,
                NormalizeLoudness = true,
                UseCachedAiAnalysis = true,
                EnableStadiumChants = CrStadiumChantsChk.IsChecked == true,
                EnableBossBattle = false,
                EnableTradeOffSolo = false,
                EnableAiLyricsSections = true,
                EnableCharterSignature = true,
                CharterFriendCode = _friends?.Profile?.FriendCode ?? ""
            };
            var chart = !string.IsNullOrWhiteSpace(song.ProjectDirectory) ? ChartDoctorService.FindChartFileInProject(song.ProjectDirectory) : null;
            _batchQueue.Add(new QueuedSongItem(req, audio, chart));
            RenderBatchQueue();
        }

        await DetectBpmInternalAsync(audio);
    }

    private void ExportLobbyPack_Click(object sender, RoutedEventArgs e)
    {
        var lobbyIds = new HashSet<string>(AppConfig.Current.LobbySetlistIds ?? new(), StringComparer.OrdinalIgnoreCase);
        var lobbySongs = _allSongs.Where(s => lobbyIds.Contains(s.SongId) || s.IsInLobbySetlist).ToList();
        if (lobbySongs.Count == 0)
        {
            WpfMessageBox.Show(
                "Your Lobby Setlist is currently empty.\n\nClick '+ Lobby' on the songs you want to play with friends in My Customs, then click 'Export Lobby Pack'.",
                "Export Lobby Pack", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        ExportSongsSubset(lobbySongs, $"GH3_Lobby_Setlist_{lobbySongs.Count}songs.gh3pack");
    }

    private void ExportSelectedPack_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedExportIds.Count == 0)
        {
            WpfMessageBox.Show("Check the boxes next to one or more songs in My Customs first.", "Export Selected", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        ExportSongsSubset(_allSongs.Where(s => _selectedExportIds.Contains(s.SongId)).ToList(), "GH3_Selected_Pack.gh3pack");
    }

    private void ExportAllPack_Click(object sender, RoutedEventArgs e)
        => ExportSongsSubset(_gh3.GetInstalledCustomSongs(), "GH3_Full_Customs_Pack.gh3pack");

    private void ExportSongsSubset(List<CustomSongInfo> songs, string defaultFileName)
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Export Custom Song Pack",
            Filter = "GH3-Sync Pack (*.gh3pack)|*.gh3pack",
            FileName = defaultFileName
        };
        if (dlg.ShowDialog() != true) return;

        try
        {
            using var fs = File.Create(dlg.FileName);
            using var archive = new ZipArchive(fs, ZipArchiveMode.Create);
            foreach (var s in songs)
            {
                try
                {
                    var pkg = _gh3.PackageSong(s.SongId);
                    var entry = archive.CreateEntry($"{s.SongId}.gh3song", CompressionLevel.NoCompression);
                    using var es = entry.Open();
                    es.Write(pkg, 0, pkg.Length);
                }
                catch { }
            }
            if (File.Exists(_gh3.CustomsPakPath))
                archive.CreateEntryFromFile(_gh3.CustomsPakPath, "customs.pak.xen");

            WpfMessageBox.Show($"Exported {songs.Count} song(s) into:\n{dlg.FileName}", "Export Complete", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            WpfMessageBox.Show($"Export failed: {ex.Message}", "Export Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void ConfirmAndDeleteSong(CustomSongInfo song)
    {
        var dlg = new Window
        {
            Title = "Delete Custom Song",
            Width = 490,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            ResizeMode = ResizeMode.NoResize,
            Background = new SolidColorBrush(WpfColor.FromRgb(17, 19, 27)),
            Foreground = System.Windows.Media.Brushes.White
        };

        var stack = new StackPanel { Margin = new Thickness(20) };
        stack.Children.Add(new TextBlock
        {
            Text = $"Delete '{song.Title}'?",
            FontSize = 17,
            FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush(WpfColor.FromRgb(248, 113, 113)),
            Margin = new Thickness(0, 0, 0, 8)
        });
        stack.Children.Add(new TextBlock
        {
            Text = $"Remove compiled files for '{song.SongId}' and back up career saves first. A local copy is kept under Career Saves → Deleted songs. Windows Recycle Bin is also requested where supported.",
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(WpfColor.FromRgb(203, 213, 225)),
            FontSize = 12.5,
            Margin = new Thickness(0, 0, 0, 14)
        });

        var deleteProjChk = new System.Windows.Controls.CheckBox
        {
            Content = "Also delete source project folder, audio & isolated stems",
            IsChecked = true,
            Foreground = new SolidColorBrush(WpfColor.FromRgb(253, 224, 71)),
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 18)
        };
        stack.Children.Add(deleteProjChk);

        var btnPanel = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = System.Windows.HorizontalAlignment.Right };
        var cancelBtn = new System.Windows.Controls.Button { Content = "Cancel", Style = (Style)FindResource("OutlineButton"), Margin = new Thickness(0, 0, 8, 0) };
        var confirmBtn = new System.Windows.Controls.Button { Content = "Remove song", Style = (Style)FindResource("DangerButton") };
        cancelBtn.Click += (_, _) => { dlg.DialogResult = false; dlg.Close(); };
        confirmBtn.Click += (_, _) => { dlg.DialogResult = true; dlg.Close(); };
        btnPanel.Children.Add(cancelBtn);
        btnPanel.Children.Add(confirmBtn);
        stack.Children.Add(btnPanel);
        dlg.Content = stack;
        EnableDialogPad(dlg);

        if (dlg.ShowDialog() == true)
        {
            StopAudioPreview();
            var res = await ArchiveAndRemoveAsync(song, deleteProjChk.IsChecked == true);
            if (res.Warnings.Count > 0)
            {
                WpfMessageBox.Show(string.Join("\n", res.Warnings), "Incomplete removal", MessageBoxButton.OK, MessageBoxImage.Warning);
                RefreshSongsList();
                RefreshSaveBackups();
            }
            else if (res.Success)
            {
                _selectedExportIds.Remove(song.SongId);
                WpfMessageBox.Show(res.Message, "Song Deleted", MessageBoxButton.OK, MessageBoxImage.Information);
                RefreshSongsList();
                RefreshSaveBackups();
            }
            else
            {
                WpfMessageBox.Show(res.Message, "Delete Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }

    // ==================== PAGE 2: SONG CREATOR + BATCH QUEUE ====================
    private void ChartMode_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        bool isUpload = ModeUploadRadio.IsChecked == true;
        ChartPickerPanel.Visibility = isUpload ? Visibility.Visible : Visibility.Collapsed;
        BpmPickerPanel.Visibility = isUpload ? Visibility.Collapsed : Visibility.Visible;
        if (ChartPreset != null) ChartPreset.IsEnabled = !isUpload;
        ChartTuningRow.Visibility = isUpload || SimpleCreator?.IsChecked == true ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void BrowseAudioBtn_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Select Audio File",
            Filter = "Audio Files (*.mp3;*.wav;*.ogg;*.flac)|*.mp3;*.wav;*.ogg;*.flac|All Files (*.*)|*.*"
        };
        if (dlg.ShowDialog() == true)
            await LoadAudioIntoCreatorAsync(dlg.FileName);
    }

    private async Task LoadAudioIntoCreatorAsync(string path, bool overwriteTitleArtist = false)
    {
        CrAudioPathBox.Text = path;
        if (overwriteTitleArtist || string.IsNullOrWhiteSpace(CrTitleBox.Text))
        {
            var (artist, title) = ParseArtistTitleFromFileName(path);
            if (overwriteTitleArtist || string.IsNullOrWhiteSpace(CrArtistBox.Text))
                CrArtistBox.Text = artist == "Unknown Artist" ? CrArtistBox.Text : artist;
            CrTitleBox.Text = title;
        }
        await DetectBpmInternalAsync(path);
    }

    private void PreviewCreatorAudioBtn_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(CrAudioPathBox.Text) || !File.Exists(CrAudioPathBox.Text)) return;
        PlayAudioPreview(CrAudioPathBox.Text, string.IsNullOrWhiteSpace(CrTitleBox.Text) ? Path.GetFileName(CrAudioPathBox.Text) : CrTitleBox.Text);
    }

    private void BrowseChartBtn_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Select Chart / MIDI File",
            Filter = "Chart / MIDI (*.chart;*.mid;*.midi)|*.chart;*.mid;*.midi|All Files (*.*)|*.*"
        };
        if (dlg.ShowDialog() == true) CrChartPathBox.Text = dlg.FileName;
    }

    private async void UrlImportBtn_Click(object sender, RoutedEventArgs e)
    {
        var url = UrlImportBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(url))
        {
            WpfMessageBox.Show("Paste an audio/video URL into the box first (e.g. YouTube or SoundCloud link).", "Grab Audio URL", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        int revision = _creatorRevision;
        UrlImportBtn.IsEnabled = false;
        CrProgressLabel.Text = "Grabbing audio & cover art via yt-dlp...";
        try
        {
            var res = await _ytDlp.DownloadAudioFromUrlAsync(url, s => Dispatcher.Invoke(() => { if (revision == _creatorRevision) CrProgressLabel.Text = s; }));
            if (revision != _creatorRevision) return;
            if (res.Success)
            {
                CrAudioPathBox.Text = res.AudioPath;
                UseVideoCover(res.ThumbnailPath, res.Title);
                CrTitleBox.Text = res.Title;
                CrArtistBox.Text = res.Artist;
                CrProgressLabel.Text = res.Message;
                UrlImportBox.Text = "";
                RefreshToolsAndAiStatus();
                await DetectBpmInternalAsync(res.AudioPath);
            }
            else
            {
                CrProgressLabel.Text = res.Message;
                WpfMessageBox.Show(res.Message, "URL Audio Importer", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        finally
        {
            UrlImportBtn.IsEnabled = true;
        }
    }

    private async void FetchCreatorMetaBtn_Click(object sender, RoutedEventArgs e)
    {
        int revision = _creatorRevision;
        FetchCreatorMetaBtn.IsEnabled = false;
        PageCreator_StageHud.Report(20, "FETCHING METADATA & ALBUM ART", "Querying Deezer HD (1000×1000), Apple iTunes, and embedded tags...");
        CrProgressLabel.Text = "Fetching album art & track metadata...";
        try
        {
            var res = await _albumMeta.FetchMetadataAndCoverAsync(CrTitleBox.Text.Trim(), CrArtistBox.Text.Trim(), CrAudioPathBox?.Text?.Trim());
            if (revision != _creatorRevision) return;
            if (res.Found)
            {
                if (!string.IsNullOrWhiteSpace(res.Title)) CrTitleBox.Text = res.Title;
                if (!string.IsNullOrWhiteSpace(res.Artist)) CrArtistBox.Text = res.Artist;
                if (!string.IsNullOrWhiteSpace(res.Album)) CrAlbumBox.Text = res.Album;
                if (res.Year > 0) CrYearBox.Text = res.Year.ToString();
                if (!string.IsNullOrWhiteSpace(res.Genre)) CrGenreBox.Text = res.Genre;
                CrProgressLabel.Text = res.Message;

                _creatorArtworkCandidates = res.Candidates ?? new List<ArtworkCandidate>();
                _creatorCoverArtBytes = res.CoverArtBytes;

                UpdateArtworkCarouselUi();
                PageCreator_StageHud.Finish($"Found HD artwork ({_creatorArtworkCandidates.Count} candidate(s)) & tags for {res.Artist} - {res.Title}");
            }
            else
            {
                CrProgressLabel.Text = res.Message;
                PageCreator_StageHud.Reset();
            }
        }
        finally
        {
            FetchCreatorMetaBtn.IsEnabled = true;
        }
    }

    private void UpdateArtworkCarouselUi()
    {
        if (_creatorArtworkCandidates == null || _creatorArtworkCandidates.Count == 0)
        {
            CrArtCarouselContainer.Visibility = Visibility.Collapsed;
            return;
        }

        CrArtCarouselContainer.Visibility = Visibility.Visible;
        HighlightArtCard(1);

        void BindCard(int idx, Border card, TextBlock lbl, TextBlock src, System.Windows.Controls.Image img)
        {
            if (_creatorArtworkCandidates.Count > idx)
            {
                var c = _creatorArtworkCandidates[idx];
                lbl.Text = string.IsNullOrWhiteSpace(c.Album) ? c.Title : c.Album;
                src.Text = $"{c.Source}";
                LoadImageIntoControl(img, c.ImageBytes);
                card.Visibility = Visibility.Visible;
            }
            else
            {
                card.Visibility = Visibility.Collapsed;
            }
        }

        BindCard(0, CrArtCard1, CrArtLabel1, CrArtSource1, CrArtImg1);
        BindCard(1, CrArtCard2, CrArtLabel2, CrArtSource2, CrArtImg2);
        BindCard(2, CrArtCard3, CrArtLabel3, CrArtSource3, CrArtImg3);
        BindCard(3, CrArtCard4, CrArtLabel4, CrArtSource4, CrArtImg4);
        BindCard(4, CrArtCard5, CrArtLabel5, CrArtSource5, CrArtImg5);
    }

    private static void LoadImageIntoControl(System.Windows.Controls.Image imgCtrl, byte[]? bytes)
    {
        if (bytes == null || bytes.Length == 0) return;
        try
        {
            var bmp = new BitmapImage();
            using var ms = new MemoryStream(bytes);
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            imgCtrl.Source = bmp;
        }
        catch { }
    }

    private void HighlightArtCard(int index)
    {
        var activeBrush = (System.Windows.Media.Brush)FindResource("AccentFlame");
        var subtleBrush = (System.Windows.Media.Brush)FindResource("BorderSubtle");

        CrArtCard1.BorderBrush = index == 1 ? activeBrush : subtleBrush;
        CrArtCard2.BorderBrush = index == 2 ? activeBrush : subtleBrush;
        CrArtCard3.BorderBrush = index == 3 ? activeBrush : subtleBrush;
        CrArtCard4.BorderBrush = index == 4 ? activeBrush : subtleBrush;
        CrArtCard5.BorderBrush = index == 5 ? activeBrush : subtleBrush;
    }

    private void CrArtCard1_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        HighlightArtCard(1);
        if (_creatorArtworkCandidates != null && _creatorArtworkCandidates.Count >= 1)
        {
            _creatorCoverArtBytes = _creatorArtworkCandidates[0].ImageBytes;
            _creatorCoverArtPath = null;
        }
    }

    private void CrArtCard2_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        HighlightArtCard(2);
        if (_creatorArtworkCandidates != null && _creatorArtworkCandidates.Count >= 2)
        {
            _creatorCoverArtBytes = _creatorArtworkCandidates[1].ImageBytes;
            _creatorCoverArtPath = null;
        }
    }

    private void CrArtCard3_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        HighlightArtCard(3);
        if (_creatorArtworkCandidates != null && _creatorArtworkCandidates.Count >= 3)
        {
            _creatorCoverArtBytes = _creatorArtworkCandidates[2].ImageBytes;
            _creatorCoverArtPath = null;
        }
    }

    private void CrArtCard4_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        HighlightArtCard(4);
        if (_creatorArtworkCandidates != null && _creatorArtworkCandidates.Count >= 4)
        {
            _creatorCoverArtBytes = _creatorArtworkCandidates[3].ImageBytes;
            _creatorCoverArtPath = null;
        }
    }

    private void CrArtCard5_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        HighlightArtCard(5);
        if (_creatorArtworkCandidates != null && _creatorArtworkCandidates.Count >= 5)
        {
            _creatorCoverArtBytes = _creatorArtworkCandidates[4].ImageBytes;
            _creatorCoverArtPath = null;
        }
    }

    private void CrArtCustomPickBtn_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Select Album Art Image (JPG/PNG)",
            Filter = "Image Files (*.jpg;*.jpeg;*.png)|*.jpg;*.jpeg;*.png|All Files (*.*)|*.*"
        };
        if (dlg.ShowDialog() == true)
        {
            try
            {
                byte[] bytes = File.ReadAllBytes(dlg.FileName);
                _creatorCoverArtBytes = bytes;
                _creatorCoverArtPath = dlg.FileName;
                CrArtCarouselContainer.Visibility = Visibility.Visible;
                CrArtLabel1.Text = "Custom Pick";
                CrArtSource1.Text = Path.GetFileName(dlg.FileName);
                LoadImageIntoControl(CrArtImg1, bytes);
                HighlightArtCard(1);
            }
            catch (Exception ex)
            {
                WpfMessageBox.Show($"Failed to load image: {ex.Message}", "Image Error", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
    }

    private async void InstallYtDlpBtn_Click(object sender, RoutedEventArgs e)
    {
        InstallYtDlpBtn.IsEnabled = false;
        InstallYtDlpBtn.Content = "Downloading...";
        try
        {
            var (ok, msg) = await _ytDlp.InstallOrUpdateAsync();
            RefreshToolsAndAiStatus();
            WpfMessageBox.Show(msg, ok ? "yt-dlp Ready" : "yt-dlp Error", MessageBoxButton.OK, ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }
        finally
        {
            InstallYtDlpBtn.IsEnabled = true;
            InstallYtDlpBtn.Content = _ytDlp.IsInstalled ? "Update yt-dlp" : "Install / Update yt-dlp";
        }
    }

    private void UninstallYtDlpBtn_Click(object sender, RoutedEventArgs e)
    {
        var (_, msg) = _ytDlp.Uninstall();
        RefreshToolsAndAiStatus();
        WpfMessageBox.Show(msg, "yt-dlp", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private async void DetectBpmBtn_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(CrAudioPathBox.Text) || !File.Exists(CrAudioPathBox.Text)) return;
        _tapTempoLocked = false;
        _tapTempoStamps.Clear();
        await DetectBpmInternalAsync(CrAudioPathBox.Text);
    }

    private void TapTempoBtn_Click(object sender, RoutedEventArgs e)
    {
        var now = DateTime.UtcNow;
        if (_tapTempoStamps.Count > 0 && (now - _tapTempoStamps[^1]).TotalSeconds > 2.5)
            _tapTempoStamps.Clear();

        _tapTempoStamps.Add(now);
        while (_tapTempoStamps.Count > 9) _tapTempoStamps.RemoveAt(0);

        if (_tapTempoStamps.Count < 2)
        {
            BpmStatusLabel.Text = "Tap again on beat...";
            return;
        }

        double totalSec = (_tapTempoStamps[^1] - _tapTempoStamps[0]).TotalSeconds;
        int intervals = _tapTempoStamps.Count - 1;
        double avgSec = totalSec / intervals;
        if (avgSec > 0.15 && avgSec < 2.5)
        {
            double tappedBpm = Math.Clamp(60.0 / avgSec, 40.0, 260.0);
            CrBpmBox.Text = tappedBpm.ToString("F1");
            _tapTempoLocked = true;
            BpmStatusLabel.Text = $"Tapped: {tappedBpm:F1} BPM ({_tapTempoStamps.Count} taps — Locked)";
        }
    }

    private void CreatorPreviewHighwayBtn_Click(object sender, RoutedEventArgs e)
    {
        string? chartPath = ModeUploadRadio.IsChecked == true ? CrChartPathBox.Text.Trim() : _lastCreatedChartPath;
        string? audioPath = ModeUploadRadio.IsChecked == true ? CrAudioPathBox.Text.Trim() : (_lastCreatedAudioPath ?? CrAudioPathBox.Text.Trim());
        string title = string.IsNullOrWhiteSpace(CrTitleBox.Text) ? _lastCreatedTitle : CrTitleBox.Text.Trim();
        string artist = string.IsNullOrWhiteSpace(CrArtistBox.Text) ? _lastCreatedArtist : CrArtistBox.Text.Trim();
        string? projDir = ModeUploadRadio.IsChecked == true ? null : _lastCreatedProjectDir;

        if (string.IsNullOrWhiteSpace(chartPath) || !File.Exists(chartPath) || !chartPath.EndsWith(".chart", StringComparison.OrdinalIgnoreCase))
        {
            WpfMessageBox.Show(
                "Load a .chart file (in 'Use Existing Chart' mode) or click 'Create & Compile Song' first to preview it on the 5-fret highway.\n\nYou can also click '🎸 Highway' on any song in My Customs!",
                "Interactive Highway Preview", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        OpenHighwayPreview(string.IsNullOrWhiteSpace(title) ? Path.GetFileNameWithoutExtension(chartPath) : title, artist, chartPath, audioPath, projDir);
    }

    private async Task DetectBpmInternalAsync(string audioPath)
    {
        BpmStatusLabel.Text = "Analyzing tempo & beats...";
        int revision = _creatorRevision;
        var res = await Task.Run(() => _audioAnalysis.AnalyzeAudio(audioPath));
        if (revision != _creatorRevision || CrAudioPathBox.Text != audioPath) return;
        if (res.Success)
        {
            CrBpmBox.Text = res.Bpm.ToString("F1");
            BpmStatusLabel.Text = $"{res.Bpm:F1} BPM ({res.BeatTimestampsSeconds.Count} beats)";
        }
        else BpmStatusLabel.Text = res.Message;
    }

    private string GetSelectedFocusValue() => CrFocusCombo.SelectedIndex switch
    {
        1 => "Guitar",
        2 => "Keys / Synth / Sax",
        3 => "Bass",
        4 => "Vocals",
        _ => "Auto"
    };

    private string GetSelectedAudioModeValue() => CrAudioMixCombo.SelectedIndex switch
    {
        1 => "StudioMaster",
        2 => "IsolatedStems",
        3 => "HybridBlend",
        _ => "Auto"
    };

    private void SelectComboByFocus(string? focus)
    {
        CrFocusCombo.SelectedIndex = focus switch
        {
            "Guitar" => 1,
            "Keys / Synth / Sax" => 2,
            "Bass" => 3,
            "Vocals" => 4,
            _ => 0
        };
    }

    private void SelectComboByAudioMode(string? mode)
    {
        CrAudioMixCombo.SelectedIndex = mode switch
        {
            "StudioMaster" => 1,
            "IsolatedStems" => 2,
            "HybridBlend" => 3,
            _ => 0
        };
    }

    private void SelectComboByFeel(string? feel)
    {
        CrFeelCombo.SelectedIndex = feel switch
        {
            "Casual" => 0,
            "Shredder" => 2,
            _ => 1
        };
    }

    private SongCreationRequest? BuildCreatorRequest(out string audioPath, out string? chartPath)
    {
        audioPath = CrAudioPathBox.Text.Trim();
        chartPath = ModeAutoGenRadio.IsChecked == true ? null : CrChartPathBox.Text.Trim();

        if (string.IsNullOrWhiteSpace(CrTitleBox.Text) || string.IsNullOrWhiteSpace(CrArtistBox.Text))
        {
            WpfMessageBox.Show("Enter both Song Title and Artist Name.", "Missing Info", MessageBoxButton.OK, MessageBoxImage.Warning);
            return null;
        }
        if (string.IsNullOrWhiteSpace(audioPath) || !File.Exists(audioPath))
        {
            WpfMessageBox.Show("Select an audio file (.mp3, .wav, or .ogg).", "Missing Audio", MessageBoxButton.OK, MessageBoxImage.Warning);
            return null;
        }

        bool autoGen = ModeAutoGenRadio.IsChecked == true;
        if (!autoGen && (string.IsNullOrWhiteSpace(chartPath) || !File.Exists(chartPath)))
        {
            WpfMessageBox.Show("Select a .chart or .mid file.", "Missing Chart", MessageBoxButton.OK, MessageBoxImage.Warning);
            return null;
        }

        int offsetMs = int.TryParse(CrOffsetBox.Text, out var parsedOff) ? Math.Clamp(parsedOff, -500, 500) : 0;

        return new SongCreationRequest
        {
            Title = CrTitleBox.Text.Trim(),
            Artist = CrArtistBox.Text.Trim(),
            Album = CrAlbumBox.Text.Trim(),
            Year = int.TryParse(CrYearBox.Text, out var y) ? y : DateTime.Now.Year,
            Genre = string.IsNullOrWhiteSpace(CrGenreBox.Text) ? "Rock" : CrGenreBox.Text.Trim(),
            Charter = string.IsNullOrWhiteSpace(CrCharterBox.Text) ? "Mad Scientist" : CrCharterBox.Text.Trim(),
            Bpm = double.TryParse(CrBpmBox.Text, out var bpm) ? bpm : 120.0,
            PreviewStartMs = _creatorPreviewStartMs,
            AutoDetectBpm = !_tapTempoLocked,
            UseVariableTempoMap = CrVariableTempoChk.IsChecked == true && !_tapTempoLocked,
            ChartFeel = (CrFeelCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Standard",
            InstrumentFocus = GetSelectedFocusValue(),
            AudioMixMode = GetSelectedAudioModeValue(),
            AutoGenerateChart = autoGen,
            SeparateStemsWithDemucs = CrSeparateStemsChk.IsChecked == true && _demucs.GetStatus().IsInstalled,
            AutoCompile = CrAutoCompileChk.IsChecked == true,
            NormalizeLoudness = CrNormalizeLoudnessChk.IsChecked == true,
            TrimStartSeconds = _creatorTrimStartSec,
            TrimEndSeconds = _creatorTrimEndSec,
            FadeOutSeconds = CrFadeOutChk.IsChecked == true ? 2.0 : 0.0,
            AudioOffsetMs = offsetMs,
            UseCachedAiAnalysis = true,
            EnableStadiumChants = CrStadiumChantsChk.IsChecked == true,
            EnableBossBattle = CrBossBattleChk?.IsChecked == true,
            EnableTradeOffSolo = CrTradeOffSoloChk?.IsChecked == true,
            EnableAiLyricsSections = CrAiLyricsSectionsChk?.IsChecked == true,
            EnableCharterSignature = CrSignCharterChk?.IsChecked == true,
            CharterFriendCode = _friends?.Profile?.FriendCode ?? "",
            CoverArtBytes = _creatorCoverArtBytes
        };
    }

    private bool ConfirmDuplicateHandlingIfNeeded(string title, string artist)
    {
        var existing = _gh3.FindDuplicateInstalledSong(title, artist);
        if (existing == null) return true;

        // If we are currently re-charting this exact song via Re-Chart AI v2:
        if (_rechartingSong != null && (_rechartingSong.SongId.Equals(existing.SongId, StringComparison.OrdinalIgnoreCase) ||
            _rechartingSong.Title.Equals(title.Trim(), StringComparison.OrdinalIgnoreCase)))
        {
            StopAudioPreview();
            _gh3.DeleteCustomSong(existing, deleteProjectFolder: false, _saves, _logger);
            return true;
        }

        var choice = WpfMessageBox.Show(
            $"A song matching '{existing.Title}' by '{existing.Artist}' ({existing.SongId}) is already installed in Guitar Hero III.\n\n" +
            "• Click YES to replace the existing version cleanly (recommended — updates in-place).\n" +
            "• Click NO to keep both versions.\n" +
            "• Click CANCEL to abort.",
            "Duplicate Song Detected",
            MessageBoxButton.YesNoCancel,
            MessageBoxImage.Question);

        if (choice == MessageBoxResult.Cancel) return false;
        if (choice == MessageBoxResult.Yes)
        {
            StopAudioPreview();
            var del = _gh3.DeleteCustomSong(existing, deleteProjectFolder: false, _saves, _logger);
            _logger.LogInfo($"[DUPLICATE] Replaced existing '{existing.SongId}': {del.Message}");
            RefreshSongsList();
        }
        return true;
    }

    private void ClearCreatorInputFields()
    {
        CrTitleBox.Text = "";
        CrArtistBox.Text = "";
        CrAlbumBox.Text = "";
        CrAudioPathBox.Text = "";
        CrChartPathBox.Text = "";
        BpmStatusLabel.Text = "";
        _editingQueueIndex = -1;
        _rechartingSong = null;
        AddToQueueBtn.Content = "+ Add to Batch Queue";
    }

    private void AddToQueueBtn_Click(object sender, RoutedEventArgs e)
    {
        var req = BuildCreatorRequest(out var audioPath, out var chartPath);
        if (req == null) return;

        var item = new QueuedSongItem(req, audioPath, chartPath);
        if (_editingQueueIndex >= 0 && _editingQueueIndex < _batchQueue.Count)
        {
            _batchQueue[_editingQueueIndex] = item;
            CrProgressLabel.Text = $"Saved changes to queued song #{_editingQueueIndex + 1}: {req.Artist} - {req.Title}";
        }
        else
        {
            _batchQueue.Add(item);
            CrProgressLabel.Text = $"Added '{req.Artist} - {req.Title}' to Batch Queue ({_batchQueue.Count} total).";
        }

        ClearCreatorInputFields();
        RenderBatchQueue();
    }

    private void ClearQueueBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_batchQueue.Count == 0) return;
        _batchQueue.Clear();
        _editingQueueIndex = -1;
        AddToQueueBtn.Content = "+ Add to Batch Queue";
        RenderBatchQueue();
    }

    private void LoadQueueItemForEdit(int index)
    {
        if (index < 0 || index >= _batchQueue.Count) return;
        var item = _batchQueue[index];
        _editingQueueIndex = index;

        CrAudioPathBox.Text = item.AudioPath;
        if (!string.IsNullOrWhiteSpace(item.ChartPath))
        {
            ModeUploadRadio.IsChecked = true;
            CrChartPathBox.Text = item.ChartPath;
        }
        else
        {
            ModeAutoGenRadio.IsChecked = true;
            CrChartPathBox.Text = "";
        }

        CrTitleBox.Text = item.Meta.Title;
        CrArtistBox.Text = item.Meta.Artist;
        CrAlbumBox.Text = item.Meta.Album;
        CrYearBox.Text = item.Meta.Year.ToString();
        CrGenreBox.Text = item.Meta.Genre;
        CrCharterBox.Text = item.Meta.Charter;
        CrBpmBox.Text = item.Meta.Bpm.ToString("F1");
        CrAutoCompileChk.IsChecked = item.Meta.AutoCompile;
        if (CrSeparateStemsChk != null) CrSeparateStemsChk.IsChecked = item.Meta.SeparateStemsWithDemucs;
        CrVariableTempoChk.IsChecked = item.Meta.UseVariableTempoMap;
        CrNormalizeLoudnessChk.IsChecked = item.Meta.NormalizeLoudness;
        if (CrFadeOutChk != null) CrFadeOutChk.IsChecked = item.Meta.FadeOutSeconds > 0;
        if (CrStadiumChantsChk != null) CrStadiumChantsChk.IsChecked = item.Meta.EnableStadiumChants;
        if (CrBossBattleChk != null) CrBossBattleChk.IsChecked = item.Meta.EnableBossBattle;
        if (CrTradeOffSoloChk != null) CrTradeOffSoloChk.IsChecked = item.Meta.EnableTradeOffSolo;
        if (CrAiLyricsSectionsChk != null) CrAiLyricsSectionsChk.IsChecked = item.Meta.EnableAiLyricsSections;
        if (CrSignCharterChk != null) CrSignCharterChk.IsChecked = item.Meta.EnableCharterSignature;
        SelectComboByFeel(item.Meta.ChartFeel);
        SelectComboByFocus(item.Meta.InstrumentFocus);
        SelectComboByAudioMode(item.Meta.AudioMixMode);
        _creatorPreviewStartMs = item.Meta.PreviewStartMs;
        CrPreviewStartLabel.Text = $"Menu Preview Start: {_creatorPreviewStartMs / 1000.0:F1}s";

        AddToQueueBtn.Content = $"Save Queue Edit (#{index + 1})";
        CrProgressLabel.Text = $"Editing queued song #{index + 1} ('{item.Meta.Title}') — tweak settings above and click 'Save Queue Edit (#{index + 1})'.";
        RenderBatchQueue();
    }

    private void RenderBatchQueue()
    {
        SaveStudioQueue();
        BatchQueuePanel.Children.Clear();
        bool hasItems = _batchQueue.Count > 0;
        RunQueueBtn.Visibility = hasItems ? Visibility.Visible : Visibility.Collapsed;
        ClearQueueBtn.Visibility = hasItems ? Visibility.Visible : Visibility.Collapsed;
        BatchQueueContainer.Visibility = hasItems ? Visibility.Visible : Visibility.Collapsed;

        RunQueueBtn.Content = $"Compile Batch Queue ({_batchQueue.Count})";
        BatchQueueHeaderText.Text = $"Batch Queue ({_batchQueue.Count} {(_batchQueue.Count == 1 ? "song" : "songs")})";

        for (int idx = 0; idx < _batchQueue.Count; idx++)
        {
            int i = idx;
            var item = _batchQueue[i];
            bool isEditing = i == _editingQueueIndex;

            var card = new Border
            {
                Background = (WpfBrush)FindResource("BgCard"),
                BorderBrush = isEditing ? (WpfBrush)FindResource("AccentFlame") : (WpfBrush)FindResource("BorderSubtle"),
                BorderThickness = new Thickness(isEditing ? 1.5 : 1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(11, 8, 11, 8),
                Margin = new Thickness(0, 0, 0, 6)
            };

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            info.Children.Add(new TextBlock
            {
                Text = $"#{i + 1}  {item.Meta.Title}  —  {item.Meta.Artist}{(isEditing ? "  [Editing]" : "")}",
                FontSize = 13,
                FontWeight = FontWeights.Bold,
                Foreground = (WpfBrush)FindResource(isEditing ? "AccentFlameText" : "TextPrimary"),
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            var modeStr = string.IsNullOrWhiteSpace(item.ChartPath)
                ? $"{item.Meta.Bpm:F1} BPM • {item.Meta.ChartFeel} • Focus: {item.Meta.InstrumentFocus} • Audio: {item.Meta.AudioMixMode}"
                : $"Existing Chart: {Path.GetFileName(item.ChartPath)} • Audio: {item.Meta.AudioMixMode}";
            info.Children.Add(new TextBlock
            {
                Text = $"{modeStr} • {Path.GetFileName(item.AudioPath)}",
                FontSize = 11,
                Foreground = (WpfBrush)FindResource("TextMuted"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 2, 0, 0)
            });
            Grid.SetColumn(info, 0);
            grid.Children.Add(info);

            var btns = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };

            var editBtn = new System.Windows.Controls.Button
            {
                Content = "Edit",
                Style = (Style)FindResource(isEditing ? "FlameButton" : "OutlineButton"),
                Padding = new Thickness(9, 4, 9, 4),
                Margin = new Thickness(0, 0, 4, 0),
                ToolTip = "Load this queued song into the form above to customize its BPM, Feel, Focus, or Audio Mode"
            };
            editBtn.Click += (_, _) => LoadQueueItemForEdit(i);

            var upBtn = new System.Windows.Controls.Button
            {
                Content = "▲",
                Style = (Style)FindResource("OutlineButton"),
                Padding = new Thickness(7, 4, 7, 4),
                Margin = new Thickness(0, 0, 4, 0),
                IsEnabled = i > 0,
                ToolTip = "Move Up"
            };
            upBtn.Click += (_, _) =>
            {
                (_batchQueue[i - 1], _batchQueue[i]) = (_batchQueue[i], _batchQueue[i - 1]);
                if (_editingQueueIndex == i) _editingQueueIndex = i - 1;
                else if (_editingQueueIndex == i - 1) _editingQueueIndex = i;
                RenderBatchQueue();
            };

            var downBtn = new System.Windows.Controls.Button
            {
                Content = "▼",
                Style = (Style)FindResource("OutlineButton"),
                Padding = new Thickness(7, 4, 7, 4),
                Margin = new Thickness(0, 0, 4, 0),
                IsEnabled = i < _batchQueue.Count - 1,
                ToolTip = "Move Down"
            };
            downBtn.Click += (_, _) =>
            {
                (_batchQueue[i + 1], _batchQueue[i]) = (_batchQueue[i], _batchQueue[i + 1]);
                if (_editingQueueIndex == i) _editingQueueIndex = i + 1;
                else if (_editingQueueIndex == i + 1) _editingQueueIndex = i;
                RenderBatchQueue();
            };

            var previewBtn = new System.Windows.Controls.Button
            {
                Content = "▶",
                Style = (Style)FindResource("OutlineButton"),
                Padding = new Thickness(8, 4, 8, 4),
                Margin = new Thickness(0, 0, 4, 0),
                ToolTip = "Preview Audio"
            };
            previewBtn.Click += (_, _) => PlayAudioPreview(item.AudioPath, $"{item.Meta.Artist} - {item.Meta.Title}");

            var removeBtn = new System.Windows.Controls.Button
            {
                Content = "✕",
                Style = (Style)FindResource("DangerButton"),
                Padding = new Thickness(8, 4, 8, 4),
                ToolTip = "Remove from Batch Queue"
            };
            removeBtn.Click += (_, _) =>
            {
                _batchQueue.RemoveAt(i);
                if (_editingQueueIndex == i)
                {
                    _editingQueueIndex = -1;
                    AddToQueueBtn.Content = "+ Add to Batch Queue";
                }
                else if (_editingQueueIndex > i)
                {
                    _editingQueueIndex--;
                    AddToQueueBtn.Content = $"Save Queue Edit (#{_editingQueueIndex + 1})";
                }
                RenderBatchQueue();
            };

            btns.Children.Add(editBtn);
            btns.Children.Add(upBtn);
            btns.Children.Add(downBtn);
            btns.Children.Add(previewBtn);
            btns.Children.Add(removeBtn);
            Grid.SetColumn(btns, 1);
            grid.Children.Add(btns);

            card.Child = grid;
            BatchQueuePanel.Children.Add(card);
        }
    }

    private async void RunQueueBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_batchQueue.Count == 0) return;

        CreateSongSubmitBtn.IsEnabled = false;
        RunQueueBtn.IsEnabled = false;
        ClearQueueBtn.IsEnabled = false;
        CrProgressBar.Visibility = Visibility.Visible;
        int succeeded = 0;
        var batch = _batchQueue.ToArray();
        BatchQueuePanel.IsEnabled = AddToQueueBtn.IsEnabled = false;
        try
        {
            for (int i = 0; i < batch.Length; i++)
            {
                var item = batch[i];
                var res = await _creator.CreateSongFromFilesAsync(item.Meta, item.AudioPath, item.ChartPath, (pct, msg) =>
                {
                    Dispatcher.Invoke(() =>
                    {
                        CrProgressBar.Value = pct;
                        CrProgressLabel.Text = $"[{i + 1}/{batch.Length}] {item.Meta.Title}: {msg}";
                    });
                });
                if (res.Success && (!item.Meta.AutoCompile || res.CompiledSuccessfully))
                {
                    succeeded++;
                    _batchQueue.Remove(item);
                    SaveStudioQueue();
                }
            }

            WpfMessageBox.Show($"Created {succeeded} of {batch.Length} songs. Unfinished items remain in the queue.",
                "Batch results", MessageBoxButton.OK, succeeded == batch.Length ? MessageBoxImage.Information : MessageBoxImage.Warning);
            _editingQueueIndex = -1;
            AddToQueueBtn.Content = "+ Add to Batch Queue";
            RenderBatchQueue();
            RefreshSongsList();
        }
        catch (Exception ex)
        {
            _editingQueueIndex = -1;
            RenderBatchQueue();
            ShowStageToast("Batch interrupted", ex.Message);
        }
        finally
        {
            BatchQueuePanel.IsEnabled = AddToQueueBtn.IsEnabled = true;
            CreateSongSubmitBtn.IsEnabled = true;
            RunQueueBtn.IsEnabled = true;
            ClearQueueBtn.IsEnabled = true;
            CrProgressBar.Visibility = Visibility.Collapsed;
            CrProgressLabel.Text = "";
        }
    }

    private void ClearCreatorFormBtn_Click(object sender, RoutedEventArgs e)
    {
        SaveDraftIfChanged();
        _creatorRevision++;
        _editingQueueIndex = -1;
        AddToQueueBtn.Content = "+ Add to Batch Queue";
        CrAudioPathBox.Text = "";
        CrChartPathBox.Text = "";
        CrTitleBox.Text = "";
        CrArtistBox.Text = "";
        CrAlbumBox.Text = "";
        CrYearBox.Text = DateTime.Now.Year.ToString();
        CrGenreBox.Text = "Rock";
        CrCharterBox.Text = "Mad Scientist";
        CrBpmBox.Text = "120";
        _tapTempoLocked = false;
        CrOffsetBox.Text = "0";
        _creatorPreviewStartMs = 5000;
        _creatorTrimStartSec = 0.0;
        _creatorTrimEndSec = 0.0;
        _creatorCoverArtBytes = null;
        _creatorCoverArtPath = null;
        UpdateTrimSummaryLabel();
        CrPreviewStartLabel.Text = "Menu Preview Start: 5.0s";
        _creatorArtworkCandidates?.Clear();
        CrArtImg1.Source = null;
        CrArtImg2.Source = null;
        CrArtImg3.Source = null;
        CrArtImg4.Source = null;
        CrArtImg5.Source = null;
        CrArtCarouselContainer.Visibility = Visibility.Collapsed;
        CrProgressLabel.Text = "";
        PageCreator_StageHud.Reset();
        CrResultBox.Visibility = Visibility.Collapsed;
        _rechartingSong = null;
        ShowStageToast("✨ FORM CLEARED", "Song creator inputs & album artwork reset.", "#3B82F6");
    }

    private async void CreateSongBtn_Click(object sender, RoutedEventArgs e)
    {
        if (CrSeparateStemsChk.IsChecked == true && !_demucs.GetStatus().IsInstalled)
        {
            var ask = WpfMessageBox.Show(
                "Demucs 6-Stem tools are not installed yet.\nOpen Tools & Stems to install them now? (Click No to use built-in pitch analysis.)",
                "Stem Tools Not Installed", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (ask == MessageBoxResult.Yes) { NavAiTools.IsChecked = true; return; }
        }

        var meta = BuildCreatorRequest(out var audioPath, out var chartPath);
        if (meta == null) return;

        if (!ConfirmDuplicateHandlingIfNeeded(meta.Title, meta.Artist)) return;

        CreateSongSubmitBtn.IsEnabled = false;
        CrProgressBar.Visibility = Visibility.Visible;
        CrProgressBar.Value = 5;
        CrResultBox.Visibility = Visibility.Collapsed;
        _discordRpc?.SetTemporaryActivity("Charting Custom Song in GH3-Sync", $"{meta.Title} — {meta.Artist}", 180);

        try
        {
            var result = await _creator.CreateSongFromFilesAsync(meta, audioPath, chartPath, (pct, msg) => Dispatcher.Invoke(() =>
            {
                CrProgressBar.Value = pct;
                CrProgressLabel.Text = msg;
                PageCreator_StageHud.Report(pct, "CREATING GUITAR HERO III CUSTOM", msg);
            }));

            CrResultBox.Visibility = Visibility.Visible;
            if (result.Success)
            {
                _lastCreatedProjectDir = result.ProjectDirectory;
                _lastCreatedChartPath = ChartDoctorService.FindChartFileInProject(result.ProjectDirectory);
                _lastCreatedAudioPath = Path.Combine(result.ProjectDirectory, "song.mp3");
                if (!File.Exists(_lastCreatedAudioPath)) _lastCreatedAudioPath = audioPath;
                _lastCreatedTitle = meta.Title;
                _lastCreatedArtist = meta.Artist;
                CrResultBox.Background = new SolidColorBrush(WpfColor.FromRgb(13, 34, 26));
                CrResultBox.BorderBrush = new SolidColorBrush(WpfColor.FromRgb(16, 185, 129));
                CrResultText.Foreground = new SolidColorBrush(WpfColor.FromRgb(167, 243, 208));
                var lines = new List<string>
                {
                    result.Message,
                    $"• Tempo: {result.DetectedBpm:F1} BPM  •  Feel: {meta.ChartFeel}  •  Audio: {(string.IsNullOrEmpty(result.AudioModeUsed) ? "Studio Master" : result.AudioModeUsed)}"
                };
                if (!string.IsNullOrWhiteSpace(result.StemEnergySummary))
                    lines.Add($"• Stem Balance: {result.StemEnergySummary}");
                if (result.RepeatedRiffsMatched > 0 || result.ForcedMarkersApplied > 0 || result.BassNoteCount > 0)
                    lines.Add($"• Studio Chart: {result.TranscribedNoteCount:N0} Lead notes • {result.RepeatedRiffsMatched} repeating riffs locked • {result.ForcedMarkersApplied} forced HOPO/strum markers{(result.BassNoteCount > 0 ? $" • Co-Op Bass ({result.BassNoteCount:N0} notes)" : "")}");
                lines.Add($"• Folder: {result.ProjectDirectory}");
                CrResultText.Text = string.Join("\n", lines);

                // Persist artwork to project folder if chosen in Studio
                if (_creatorCoverArtBytes != null && _creatorCoverArtBytes.Length > 1024 && Directory.Exists(result.ProjectDirectory))
                {
                    try
                    {
                        var albJpg = Path.Combine(result.ProjectDirectory, "album.jpg");
                        var albPng = Path.Combine(result.ProjectDirectory, "album.png");
                        File.WriteAllBytes(albJpg, _creatorCoverArtBytes);
                        File.WriteAllBytes(albPng, _creatorCoverArtBytes);
                    }
                    catch { }
                }

                RefreshSongsList();
                _rechartingSong = null;

                // SongCreatorService applies chart options once before signing and compilation.
                if (!result.CompiledSuccessfully)
                {
                    if (meta.AutoCompile)
                    {
                        CrResultBox.Background = new SolidColorBrush(WpfColor.FromRgb(43, 16, 20));
                        CrResultBox.BorderBrush = new SolidColorBrush(WpfColor.FromRgb(239, 68, 68));
                        CrResultText.Foreground = new SolidColorBrush(WpfColor.FromRgb(254, 202, 202));
                        CrResultText.Text = "Project saved, but not installed in GH3. " + result.CompilationMessage +
                            "\nRetry in My Customs → ⋮ → Compile & Install into GH3.";
                        PageCreator_StageHud.SetError("INSTALL FAILED", CrResultText.Text);
                    }
                    else PageCreator_StageHud.Finish("Project saved. Install it from My Customs when ready.");
                    return;
                }
                RockHallOfFameService.UnlockAchievement("MASTER_CHARTER");

                PageCreator_StageHud.Finish($"Encore Ready: {meta.Artist} - {meta.Title} compiled cleanly!");

                try
                {
                    SongVictoryDialog.ShowVictory(
                        this,
                        meta.Title,
                        meta.Artist,
                        meta.Album,
                        meta.Year.ToString(),
                        (int)Math.Round(result.DetectedBpm),
                        result.TranscribedNoteCount,
                        null,
                        _creatorCoverArtBytes,
                        _lastCreatedAudioPath,
                        onPlayInGh3: () => LaunchGh3(),
                        onHighwayPreview: () =>
                        {
                            if (File.Exists(_lastCreatedChartPath))
                                OpenHighwayPreview(meta.Title, meta.Artist, _lastCreatedChartPath, _lastCreatedAudioPath, result.ProjectDirectory);
                        },
                        onAudioPreview: () =>
                        {
                            if (File.Exists(_lastCreatedAudioPath))
                                PlayAudioPreview(_lastCreatedAudioPath, meta.Title);
                        });
                }
                catch { }
            }
            else
            {
                PageCreator_StageHud.SetError("COMPILATION FAILED", result.Message);
                CrResultBox.Background = new SolidColorBrush(WpfColor.FromRgb(43, 16, 20));
                CrResultBox.BorderBrush = new SolidColorBrush(WpfColor.FromRgb(239, 68, 68));
                CrResultText.Foreground = new SolidColorBrush(WpfColor.FromRgb(254, 202, 202));
                CrResultText.Text = result.Message;
            }
        }
        finally
        {
            CreateSongSubmitBtn.IsEnabled = true;
            CrProgressLabel.Text = "";
            CrProgressBar.Visibility = Visibility.Collapsed;
        }
    }

    // ==================== COMMUNITY CHART SEARCH (CHORUS ENCORE) ====================
    private async void CommunitySearchBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Enter)
        {
            e.Handled = true;
            await RunCommunityChartSearchAsync();
        }
    }

    private async void CommunitySearchBtn_Click(object sender, RoutedEventArgs e)
        => await RunCommunityChartSearchAsync();

    private void CommunityFilter_Changed(object sender, RoutedEventArgs e)
    {
        if (IsLoaded && _lastCommunitySearchCharts.Count > 0)
            RenderCommunitySearchResults();
    }

    private void CommunitySortCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded && _lastCommunitySearchCharts.Count > 0)
            RenderCommunitySearchResults();
    }

    private void CommunityClassicFretsChk_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        AppConfig.Current.ConvertOpenNotesToClassicGh3 = CommunityClassicFretsChk.IsChecked == true;
        AppConfig.Save();
    }

    private async Task RunCommunityChartSearchAsync()
    {
        var query = CommunitySearchBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(query))
        {
            var autoQ = $"{CrTitleBox.Text.Trim()} {CrArtistBox.Text.Trim()}".Trim();
            if (!string.IsNullOrWhiteSpace(autoQ))
            {
                query = autoQ;
                CommunitySearchBox.Text = query;
            }
        }

        if (string.IsNullOrWhiteSpace(query))
        {
            CommunitySearchStatus.Text = "Type a song title or artist name to search Chorus Encore.";
            CommunitySearchStatus.Visibility = Visibility.Visible;
            return;
        }

        CommunitySearchBtn.IsEnabled = false;
        CommunitySearchStatus.Text = $"Searching Chorus Encore for '{query}'...";
        CommunitySearchStatus.Visibility = Visibility.Visible;
        CommunityResultsPanel.Children.Clear();
        CommunityResultsScroll.Visibility = Visibility.Collapsed;

        try
        {
            var res = await _communityCharts.SearchChartsAsync(query);
            _lastCommunitySearchQuery = query;
            _lastCommunitySearchCharts = res.Success ? res.Charts : new List<CommunityChartEntry>();
            CommunitySearchStatus.Text = res.Message;

            if (!res.Success || _lastCommunitySearchCharts.Count == 0) return;

            RenderCommunitySearchResults();
        }
        finally
        {
            CommunitySearchBtn.IsEnabled = true;
        }
    }

    private void RenderCommunitySearchResults()
    {
        CommunityResultsPanel.Children.Clear();

        IEnumerable<CommunityChartEntry> filtered = _lastCommunitySearchCharts;
        if (CommunityFullDiffsOnlyChk.IsChecked == true)
            filtered = filtered.Where(c => c.HasFullDiffs);

        filtered = CommunitySortCombo.SelectedIndex switch
        {
            3 => filtered.OrderByDescending(c => ChartVotesFor(c)?.Average ?? 0).ThenByDescending(c => ChartVotesFor(c)?.Count ?? 0),
            1 => filtered.OrderByDescending(c => c.ExpertNoteCount),
            2 => filtered.OrderByDescending(c => c.DiffGuitar).ThenByDescending(c => c.ExpertNoteCount),
            _ => filtered
        };

        var display = filtered.ToList();
        if (display.Count == 0)
        {
            CommunitySearchStatus.Text = $"No charts for '{_lastCommunitySearchQuery}' match the active filters (try unchecking 'Full Difficulties Only').";
            CommunityResultsScroll.Visibility = Visibility.Collapsed;
            return;
        }

        CommunitySearchStatus.Text = $"Showing {display.Count} of {_lastCommunitySearchCharts.Count} community chart(s) for '{_lastCommunitySearchQuery}':";

        foreach (var ch in display)
        {
            var card = new Border
            {
                Background = (WpfBrush)FindResource("BgCardHover"),
                BorderBrush = (WpfBrush)FindResource("BorderSubtle"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12, 8, 12, 8),
                Margin = new Thickness(0, 0, 0, 6)
            };

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var infoStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            infoStack.Children.Add(new TextBlock
            {
                Text = $"{ch.Name}  —  {ch.Artist}",
                FontSize = 13,
                FontWeight = FontWeights.Bold,
                Foreground = (WpfBrush)FindResource("TextPrimary"),
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            infoStack.Children.Add(new TextBlock
            {
                Text = $"Charter: {(string.IsNullOrWhiteSpace(ch.Charter) ? "Community" : ch.Charter)}  •  {ch.DurationDisplay}  •  {ch.BadgesSummary}",
                FontSize = 11,
                Foreground = (WpfBrush)FindResource("TextMuted"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 2, 0, 0)
            });
            if (ChartRatings.ValidId(ch.Md5))
            {
                var votes = ChartVotesFor(ch);
                var rate = ActionButton(votes is { Count: > 0 } ? $"★ {votes.Average:F1} / 5  ({votes.Count})  ·  Rate" : "☆ Rate chart", () => ShowChartRatings(ch));
                rate.HorizontalAlignment = System.Windows.HorizontalAlignment.Left;
                rate.ToolTip = "Your vote and shared ratings imported on this PC";
                infoStack.Children.Add(rate);
            }
            Grid.SetColumn(infoStack, 0);
            grid.Children.Add(infoStack);

            var btnStack = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };

            var previewBtn = new System.Windows.Controls.Button
            {
                Content = "▶ 30s",
                Style = (Style)FindResource("OutlineButton"),
                Padding = new Thickness(9, 5, 9, 5),
                Margin = new Thickness(0, 0, 6, 0),
                ToolTip = "Play a quick 30-second audio preview before downloading this chart"
            };
            previewBtn.Click += async (_, _) =>
            {
                previewBtn.IsEnabled = false;
                previewBtn.Content = "...";
                try
                {
                    var meta = await _albumMeta.FetchMetadataAndCoverAsync(ch.Name, ch.Artist);
                    if (meta.Found && !string.IsNullOrWhiteSpace(meta.PreviewAudioUrl))
                        PlayAudioPreviewUrl(meta.PreviewAudioUrl, ch.Name, ch.Artist);
                    else
                        ShowStageToast("No 30s Preview Found", $"Could not find an iTunes 30s preview for '{ch.Name}'.", "#EAB308");
                }
                finally
                {
                    previewBtn.IsEnabled = true;
                    previewBtn.Content = "▶ 30s";
                }
            };

            var useChartBtn = new System.Windows.Controls.Button
            {
                Content = "Use Chart",
                Style = (Style)FindResource("OutlineButton"),
                Padding = new Thickness(10, 5, 10, 5),
                Margin = new Thickness(0, 0, 6, 0),
                ToolTip = "Download chart/MIDI and load it into ONOGAMI Song Creator to pair with your own audio"
            };
            useChartBtn.Click += async (_, _) => await UseCommunityChartInCreatorAsync(ch);

            var installBtn = new System.Windows.Controls.Button
            {
                Content = "⚡ Install to GH3",
                Style = (Style)FindResource("GreenButton"),
                Padding = new Thickness(11, 5, 11, 5),
                ToolTip = "Download complete chart + audio and compile directly into Guitar Hero III"
            };
            installBtn.Click += async (_, _) => await InstallCommunityChartToGh3Async(ch);

            btnStack.Children.Add(previewBtn);
            btnStack.Children.Add(useChartBtn);
            btnStack.Children.Add(installBtn);
            Grid.SetColumn(btnStack, 1);
            grid.Children.Add(btnStack);

            card.Child = grid;
            CommunityResultsPanel.Children.Add(card);
        }

        CommunityResultsScroll.Visibility = Visibility.Visible;
    }

    private async Task InstallCommunityChartToGh3Async(CommunityChartEntry chart)
    {
        if (!ConfirmDuplicateHandlingIfNeeded(chart.Name, chart.Artist)) return;

        CommunitySearchBtn.IsEnabled = false;
        CommunityInstallProgress.Visibility = Visibility.Visible;
        CommunityInstallProgress.Value = 5;
        CommunitySearchStatus.Visibility = Visibility.Visible;

        string? extractedDir = null;
        try
        {
            var (ok, dir, msg) = await _communityCharts.DownloadAndExtractChartAsync(chart, (pct, step) => Dispatcher.Invoke(() =>
            {
                CommunityInstallProgress.Value = Math.Min(55, pct * 0.65);
                CommunitySearchStatus.Text = step;
            }));

            if (!ok)
            {
                CommunitySearchStatus.Text = msg;
                WpfMessageBox.Show(msg, "Community Chart Download", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            extractedDir = dir;
            var imp = await _cloneHero.ImportFromZipOrFolderAsync(dir, autoCompile: true, (pct, step) => Dispatcher.Invoke(() =>
            {
                CommunityInstallProgress.Value = 55 + (pct * 0.45);
                CommunitySearchStatus.Text = step;
            }));

            CommunitySearchStatus.Text = imp.Message;
            if (imp.Success)
            {
                RefreshSongsList();
                WpfMessageBox.Show($"Installed '{imp.Title}' by {imp.Artist} directly into Guitar Hero III!", "Community Chart Installed", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                WpfMessageBox.Show(imp.Message, "Install Note", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        finally
        {
            CommunityInstallProgress.Visibility = Visibility.Collapsed;
            CommunitySearchBtn.IsEnabled = true;
            if (!string.IsNullOrEmpty(extractedDir))
            {
                try { Directory.Delete(Directory.GetParent(extractedDir)!.FullName, true); } catch { }
            }
        }
    }

    private async Task UseCommunityChartInCreatorAsync(CommunityChartEntry chart)
    {
        CommunitySearchBtn.IsEnabled = false;
        CommunityInstallProgress.Visibility = Visibility.Visible;
        CommunityInstallProgress.Value = 10;
        CommunitySearchStatus.Visibility = Visibility.Visible;

        try
        {
            var (ok, dir, msg) = await _communityCharts.DownloadAndExtractChartAsync(chart, (pct, step) => Dispatcher.Invoke(() =>
            {
                CommunityInstallProgress.Value = pct;
                CommunitySearchStatus.Text = step;
            }));

            if (!ok)
            {
                CommunitySearchStatus.Text = msg;
                return;
            }

            var chartFile = Directory.GetFiles(dir, "notes.chart").FirstOrDefault()
                         ?? Directory.GetFiles(dir, "notes.mid").FirstOrDefault();
            var audioFile = Directory.GetFiles(dir).FirstOrDefault(f =>
                Path.GetFileNameWithoutExtension(f).Equals("song", StringComparison.OrdinalIgnoreCase) &&
                new[] { ".ogg", ".mp3", ".wav" }.Contains(Path.GetExtension(f).ToLowerInvariant()))
                ?? Directory.GetFiles(dir).FirstOrDefault(f =>
                new[] { ".ogg", ".mp3", ".wav" }.Contains(Path.GetExtension(f).ToLowerInvariant()));

            if (!string.IsNullOrEmpty(chartFile))
            {
                ModeUploadRadio.IsChecked = true;
                CrChartPathBox.Text = chartFile;
            }
            if (string.IsNullOrWhiteSpace(CrAudioPathBox.Text) && !string.IsNullOrEmpty(audioFile))
            {
                CrAudioPathBox.Text = audioFile;
            }
            if (!string.IsNullOrWhiteSpace(chart.Name)) CrTitleBox.Text = chart.Name;
            if (!string.IsNullOrWhiteSpace(chart.Artist)) CrArtistBox.Text = chart.Artist;
            if (!string.IsNullOrWhiteSpace(chart.Album)) CrAlbumBox.Text = chart.Album;
            if (!string.IsNullOrWhiteSpace(chart.Genre)) CrGenreBox.Text = chart.Genre;
            if (!string.IsNullOrWhiteSpace(chart.Year)) CrYearBox.Text = chart.Year;
            if (!string.IsNullOrWhiteSpace(chart.Charter)) CrCharterBox.Text = chart.Charter;

            CommunitySearchStatus.Text = $"Loaded handcrafted chart for '{chart.Name}' into ONOGAMI Creator! Select Studio Master Audio & click Create & Compile.";
        }
        finally
        {
            CommunityInstallProgress.Visibility = Visibility.Collapsed;
            CommunitySearchBtn.IsEnabled = true;
        }
    }

    // ==================== PAGE 3: TOOLS & STEMS ====================
    private void RefreshToolsAndAiStatus()
    {
        var comp = _compiler.GetStatusReport();
        CreatorCompilerBadge.Text = comp.Available ? "Ready" : "Check Path";
        CreatorCompilerMsg.Text = comp.Available ? "Bundled compiler and FFmpeg ready." : comp.StatusMessage;
        AiToolsCompilerPath.Text = comp.Available ? "Compiler & FFmpeg bundled and ready." : comp.StatusMessage;
        AiToolsCompilerStatus.Text = comp.Available ? "Ready" : "Needs Setup";

        var ai = _demucs.GetStatus();
        CreatorAiBadge.Text = ai.IsInstalled ? "Installed" : "Not Installed";
        CreatorAiMsg.Text = ai.IsInstalled
            ? "Demucs 6-Stem + Basic Pitch ready for multi-track isolation and guitar transcription."
            : "Install Stem Tools to isolate Guitar, Bass, Drums, Vocals & Piano for mute-on-miss audio.";
        CreatorQuickInstallAiBtn.Visibility = ai.IsInstalled ? Visibility.Collapsed : Visibility.Visible;
        if (ai.IsInstalled && CrSeparateStemsChk.IsChecked == false) CrSeparateStemsChk.IsChecked = true;

        AiStatusPillText.Text = ai.IsInstalled ? "Installed" : "Not Installed";
        AiStatusPill.Background = new SolidColorBrush(ai.IsInstalled ? WpfColor.FromRgb(6, 78, 59) : WpfColor.FromRgb(59, 47, 12));
        AiStatusPillText.Foreground = new SolidColorBrush(ai.IsInstalled ? WpfColor.FromRgb(110, 231, 183) : WpfColor.FromRgb(253, 224, 71));

        AiCompDemucs.Text = $"Demucs 6-Stem: {(ai.HasDemucs ? "Ready" : "Not Installed")}";
        AiCompBasicPitch.Text = $"Basic Pitch MIDI: {(ai.HasBasicPitch ? "Ready" : "Not Installed")}";
        AiCompSize.Text = $"Disk Usage: {ai.InstalledSizeBytes / (1024.0 * 1024.0):F0} MB";

        InstallAiBtn.Content = ai.IsInstalled ? "Reinstall / Repair Stem Tools" : "Install Stem Tools (~700 MB - 1.2 GB)";
        UninstallAiBtn.Visibility = ai.IsInstalled ? Visibility.Visible : Visibility.Collapsed;

        // Optional yt-dlp URL Importer status
        if (YtDlpStatusText != null)
        {
            bool hasYt = _ytDlp.IsInstalled;
            YtDlpStatusText.Text = hasYt ? "Installed" : "Not Installed";
            YtDlpStatusPill.Background = new SolidColorBrush(hasYt ? WpfColor.FromRgb(6, 78, 59) : WpfColor.FromRgb(59, 47, 12));
            YtDlpStatusText.Foreground = new SolidColorBrush(hasYt ? WpfColor.FromRgb(110, 231, 183) : WpfColor.FromRgb(253, 224, 71));
            InstallYtDlpBtn.Content = hasYt ? "Update yt-dlp" : "Install yt-dlp (~15 MB)";
            UninstallYtDlpBtn.Visibility = hasYt ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private async void InstallAiEngineBtn_Click(object sender, RoutedEventArgs e)
    {
        InstallAiBtn.IsEnabled = false;
        UninstallAiBtn.IsEnabled = false;
        AiInstallProgressPanel.Visibility = Visibility.Visible;
        AiInstallProgressBar.Value = 0;
        PageAiTools_StageHud.Report(5, "INITIALIZING STEM ENGINE", "Preparing isolated Python virtual environment & CUDA packages...");

        var (ok, msg) = await _demucs.InstallAiEngineAsync((pct, step) => Dispatcher.Invoke(() =>
        {
            AiInstallProgressBar.Value = pct;
            AiInstallStepText.Text = $"[{pct}%] {step}";
            PageAiTools_StageHud.Report(pct, "INSTALLING STEM ENGINE", step);
        }));

        InstallAiBtn.IsEnabled = true;
        UninstallAiBtn.IsEnabled = true;
        RefreshToolsAndAiStatus();
        if (ok)
            PageAiTools_StageHud.Finish(msg);
        else
            PageAiTools_StageHud.SetError("INSTALLATION NOTE", msg);
        WpfMessageBox.Show(msg, ok ? "Stem Tools Installed" : "Installation Note", MessageBoxButton.OK, ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
    }

    private void UninstallAiEngineBtn_Click(object sender, RoutedEventArgs e)
    {
        if (WpfMessageBox.Show("Remove Demucs & Basic Pitch files to free disk space?", "Uninstall Stem Tools", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;
        PageAiTools_StageHud.Report(50, "UNINSTALLING STEM ENGINE", "Removing virtual environments and weights...");
        var (ok, msg) = _demucs.UninstallAiEngine();
        RefreshToolsAndAiStatus();
        PageAiTools_StageHud.Finish("Stem separation engine removed.");
        WpfMessageBox.Show(msg, "Tools", MessageBoxButton.OK, ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
    }

    private async void CleanAiCacheBtn_Click(object sender, RoutedEventArgs e)
    {
        PageAiTools_StageHud.Report(20, "CLEANING STEM CACHE", "Clearing temporary Python bytecode in the stem tools…");
        long freedBytes = 0;
        await Task.Run(() =>
        {
            try
            {
                // Keep installed packages, the shared pip cache and career backups intact.
                if (Directory.Exists(DemucsService.AiToolsRoot))
                {
                    foreach (var d in Directory.GetDirectories(DemucsService.AiToolsRoot, "__pycache__", SearchOption.AllDirectories))
                    {
                        try
                        {
                            var di = new DirectoryInfo(d);
                            foreach (var f in di.GetFiles()) { freedBytes += f.Length; }
                            Directory.Delete(d, recursive: true);
                        }
                        catch { }
                    }
                }

                DemucsService.InvalidateCachedSize();
            }
            catch { }
        });

        RefreshToolsAndAiStatus();
        PageAiTools_StageHud.Finish($"Cleaned {freedBytes / (1024.0 * 1024.0):F1} MB of temporary stem cache!");
        ShowStageToast("🧹 CACHE PURGED", $"Freed {freedBytes / (1024.0 * 1024.0):F1} MB of temporary files.", "#22C55E");
    }

    private void OpenAiFolderBtn_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(DemucsService.AiToolsRoot);
        OpenFolderInExplorer(DemucsService.AiToolsRoot);
    }

    // ==================== PAGE 4: FRIENDS & TRUST ====================
    private void UpdateFriendCodeDisplay() { }
    private void CopyFriendCodeBtn_Click(object sender, RoutedEventArgs e)
    {
        var rawCode = _friends.Profile.FriendCode;
        var shortCode = rawCode.StartsWith("GH3-", StringComparison.OrdinalIgnoreCase) ? rawCode.Substring(4) : rawCode;
        System.Windows.Clipboard.SetText(rawCode);
        ShowStageToast("📋 FRIEND CODE COPIED!", $"Copied {rawCode} (or {shortCode}) to clipboard.", "#22C55E");
        AudioWaveformAndSfxService.PlayStarPowerChime();
    }

    private void CopyOnlineInviteBtn_Click(object sender, RoutedEventArgs e)
    {
        string addr = "";
        var meshUrl = _tunnel.GetPreferredMeshUrl();
        if (!string.IsNullOrWhiteSpace(meshUrl))
        {
            addr = meshUrl;
        }
        else if (!string.IsNullOrWhiteSpace(AppConfig.Current.CustomPublicAddress))
        {
            addr = AppConfig.Current.CustomPublicAddress.Trim();
        }
        else
        {
            addr = !string.IsNullOrEmpty(_nat.PublicIp) ? $"{_nat.PublicIp}:{_nat.ExternalPort ?? _port}" : $"127.0.0.1:{_port}";
        }

        if (!addr.StartsWith("http://") && !addr.StartsWith("https://"))
        {
            addr = addr.EndsWith(":443") ? "https://" + addr : "http://" + addr;
        }

        var invite = $"{_friends.Profile.FriendCode}@{addr}";
        System.Windows.Clipboard.SetText(invite);
        ShowStageToast("📋 ONLINE INVITE COPIED!", $"{_friends.Profile.Username} • {invite}", "#22C55E");
        AudioWaveformAndSfxService.PlayStarPowerChime();
    }

    private void PasteFriendOnlineInviteBtn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var raw = (System.Windows.Clipboard.GetText() ?? "").Trim();
            if (string.IsNullOrWhiteSpace(raw))
            {
                ShowStageToast("⚠️ CLIPBOARD EMPTY", "Copy an invite link from your friend first, then click Paste.", "#EF4444");
                return;
            }

            AddFriendCodeBox.Text = raw;
            ShowStageToast("📋 INVITE PASTED", "Friend code & online address loaded from clipboard.", "#38BDF8");
        }
        catch (Exception ex)
        {
            ShowStageToast("⚠️ PASTE FAILED", ex.Message, "#EF4444");
        }
    }

    private void AddFriendCodeBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Enter)
        {
            SearchFriendBtn_Click(sender, new RoutedEventArgs());
        }
    }

    private async void SearchFriendBtn_Click(object sender, RoutedEventArgs e)
    {
        var query = (AddFriendCodeBox.Text ?? "").Trim();
        if (string.IsNullOrWhiteSpace(query))
        {
            ShowStageToast("ENTER SEARCH QUERY", "Please enter a Stage Name or Friend Code to search.", "#F59E0B");
            return;
        }

        SearchFriendBtn.IsEnabled = false;
        SearchFriendBtn.Content = "Searching...";
        AutoDetectStatusPill.Visibility = Visibility.Visible;
        AutoDetectStatusIcon.Text = "⏳";
        AutoDetectStatusText.Text = $"Searching network for '{query}'...";

        try
        {
            var res = await _friends.SearchFriendAsync(query);
            if (res.Found)
            {
                _detectedFriendResult = res;
                AutoDetectStatusIcon.Text = res.IsOnline ? "🟢" : "🔵";
                AutoDetectStatusText.Text = res.IsOnline
                    ? $"✓ Player Found: \"{res.Username}\" ({res.FriendCode}) — Online Now"
                    : $"✓ Player Found: \"{res.Username}\" ({res.FriendCode}) — Offline (Directory Indexed — Request delivers when they open GH3-Sync)";
                SearchProfileViewBtn.Visibility = Visibility.Visible;
                ShowStageToast("✓ PLAYER FOUND", $"Found '{res.Username}' ({(res.IsOnline ? "Online" : "Offline — ready to add")})", "#22C55E");
                AudioWaveformAndSfxService.PlayStarPowerChime();
            }
            else
            {
                _detectedFriendResult = null;
                AutoDetectStatusIcon.Text = "⚠️";
                AutoDetectStatusText.Text = res.Error ?? $"No player found for '{query}'.";
                SearchProfileViewBtn.Visibility = Visibility.Collapsed;
                ShowStageToast("NOT FOUND", res.Error ?? "Player not found.", "#F59E0B");
            }
        }
        finally
        {
            SearchFriendBtn.IsEnabled = true;
            SearchFriendBtn.Content = "🔍 Search";
        }
    }

    private void SearchProfileViewBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_detectedFriendResult == null) return;
        var res = _detectedFriendResult;
        bool isSelf = res.Source == "Self" || res.FriendCode.Equals(AppConfig.Current.FriendCode, StringComparison.OrdinalIgnoreCase);
        var existing = AppConfig.Current.Friends.FirstOrDefault(f => f.FriendCode.Equals(res.FriendCode, StringComparison.OrdinalIgnoreCase));
        bool isFriend = existing != null;
        bool isTrusted = existing?.IsTrusted == true;

        OpenUserProfileModal(
            res.Username,
            res.FriendCode,
            existing?.ShowcaseSong ?? res.ShowcaseSong ?? "",
            isSelf,
            isFriend,
            isTrusted,
            res.IsOnline,
            res.IsOnline ? (string.IsNullOrWhiteSpace(res.ActivityStatus) ? "Online" : res.ActivityStatus) : "Offline",
            isSelf ? AppConfig.Current.AvatarBase64 : (existing?.AvatarBase64 ?? res.AvatarBase64));
    }

    private void ViewMyProfileBtn_Click(object sender, RoutedEventArgs e)
    {
        OpenUserProfileModal(AppConfig.Current.Username, AppConfig.Current.FriendCode, AppConfig.Current.ShowcaseSongTitle ?? "", true, false, false, true, "Online", AppConfig.Current.AvatarBase64);
    }

    private async Task OpenFriendSyncAsync(string friendCode)
    {
        var f = _friends.Friends.FirstOrDefault(x => x.FriendCode.Equals(friendCode, StringComparison.OrdinalIgnoreCase));
        if (f == null) return;
        try
        {
            NavP2P.IsChecked = true;
            PeerCompareStatus.Text = $"Racing best P2P path for {f.Username}...";
            ShowStageToast("📡 CONNECTING...", $"Finding fastest path to {f.Username}...", "#38BDF8");

            var (bestTarget, pingMs, transport) = await _friends.RaceBestEndpointAsync(f.FriendCode, f.LastAddress, f.Endpoints);
            if (string.IsNullOrWhiteSpace(bestTarget) && FriendService.SignalingRelay != null)
            {
                var (found, _, liveAddr, _, eps, _) = await FriendService.SignalingRelay.ResolvePeerWithEndpointsAsync(f.FriendCode);
                if (found)
                    (bestTarget, pingMs, transport) = await _friends.RaceBestEndpointAsync(f.FriendCode, liveAddr, eps);
            }

            if (string.IsNullOrWhiteSpace(bestTarget) || bestTarget.Contains("169.254."))
            {
                await OpenOfflineFriendCatalogInP2pAsync(f.FriendCode, f.Username);
                return;
            }

            _lastPeerFriendCode = f.FriendCode;
            PeerAddressBox.Text = bestTarget;
            PeerPinBox.Text = f.TrustToken ?? "";

            PeerCompareStatus.Text = $"Connecting to {f.Username} via {transport} ({pingMs}ms)...";
            ComparePeerBtn_Click(this, new RoutedEventArgs());
        }
        catch (Exception ex)
        {
            PeerCompareStatus.Text = $"Could not connect to {f.Username}. Retry from Friends.";
            _logger.LogWarn($"[SYNC] Friend comparison failed ({ex.GetType().Name}).");
        }
    }

    private void OpenUserProfileModal(string username, string friendCode, string showcaseSong, bool isSelf, bool isFriend, bool isTrusted, bool isOnline, string activityStatus, string? avatarBase64 = null)
    {
        var dlg = new UserProfileDialog(
            username,
            friendCode,
            showcaseSong,
            isSelf,
            isFriend,
            isTrusted,
            isOnline,
            activityStatus,
            onAskToPlayTogether: async (code) =>
            {
                var fr = AppConfig.Current.Friends.FirstOrDefault(f => f.FriendCode.Equals(code, StringComparison.OrdinalIgnoreCase));
                return await SendAskToPlayTogetherInviteAsync(code, username, fr?.LastAddress ?? "");
            },
            onSendFriendRequest: async (code, asTrusted) =>
            {
                var res = await _friends.SendFriendRequestAsync(code, asTrusted: asTrusted);
                if (res.Success)
                {
                    ShowStageToast(asTrusted ? "⭐ TRUSTED REQUEST SENT!" : "✓ REQUEST SENT!",
                        asTrusted ? $"Trusted Friend request sent to {res.Username}!" : $"Friend request sent to {res.Username}!",
                        asTrusted ? "#F59E0B" : "#22C55E");
                    AudioWaveformAndSfxService.PlayStarPowerChime();
                    RefreshFriendsList();
                }
                else
                {
                    ShowStageToast("❌ FAILED", res.Message, "#EF4444");
                    AudioWaveformAndSfxService.PlayNoteMissClunk();
                }
            },
            onPreviewShowcase: (songTitle, artistName) =>
            {
                var match = _allSongs.FirstOrDefault(s => s.Title.Equals(songTitle, StringComparison.OrdinalIgnoreCase));
                if (match != null)
                {
                    var audio = Gh3Service.FindSongAudioPath(match);
                    if (!string.IsNullOrEmpty(audio) && File.Exists(audio))
                    {
                        PlayAudioPreview(audio, match.Title, match, false);
                        ShowStageToast("🎸 SIGNATURE PREVIEW", $"Playing '{match.Title}' signature preview...", "#38BDF8");
                        return;
                    }
                }
                _ = Task.Run(async () =>
                {
                    var meta = await _albumMeta.FetchMetadataAndCoverAsync(songTitle, artistName);
                    if (meta.Found && !string.IsNullOrWhiteSpace(meta.PreviewAudioUrl))
                    {
                        Dispatcher.Invoke(() => PlayAudioPreviewUrl(meta.PreviewAudioUrl, songTitle, artistName));
                    }
                    else
                    {
                        Dispatcher.Invoke(() => ShowStageToast("No 30s Preview Found", $"Could not find preview audio for '{songTitle}'.", "#EAB308"));
                    }
                });
            },
            onGoToLobbySync: async () => await OpenFriendSyncAsync(friendCode),
            onRequestTrustUpgrade: async () =>
            {
                var res = await _friends.RequestTrustUpgradeAsync(friendCode);
                if (res.Success)
                {
                    ShowStageToast("⭐ TRUST REQUEST SENT!", $"Requested trust upgrade from {username}.", "#22C55E");
                    AudioWaveformAndSfxService.PlayStarPowerChime();
                    RefreshFriendsList();
                }
                else ShowStageToast("Trust request", res.Message);
            },
            onManageSaves: () =>
            {
                NavSaves.IsChecked = true;
            },
            avatarBase64: avatarBase64
        );
        dlg.Owner = this;
        EnableDialogPad(dlg);
        dlg.ShowDialog();
    }

    private async Task<bool> SendAskToPlayTogetherInviteAsync(string targetCode, string targetUsername, string targetAddress)
    {
        bool sent = false;
        if (FriendService.SignalingRelay != null)
        {
            sent = await FriendService.SignalingRelay.SendLobbyPlayInvitePacketAsync(
                targetCode, AppConfig.Current.FriendCode, AppConfig.Current.Username, FriendService.BestAddressProvider?.Invoke() ?? "");
        }

        if (!string.IsNullOrWhiteSpace(targetAddress) && !targetAddress.Contains("169.254."))
        {
            try
            {
                var directUrl = $"{targetAddress.TrimEnd('/')}/api/lobby/play-invite";
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3.0));
                var resp = await _friendPollClient.PostAsJsonAsync(directUrl, new
                {
                    senderCode = AppConfig.Current.FriendCode,
                    senderUsername = AppConfig.Current.Username,
                    senderAddress = FriendService.BestAddressProvider?.Invoke() ?? ""
                }, cts.Token);
                if (resp.IsSuccessStatusCode) sent = true;
            }
            catch { }
        }

        if (sent)
        {
            ShowStageToast("🎸 INVITE SENT!", $"Sent 'ROCK OUT' session invite to {targetUsername}!", "#F59E0B");
            AudioWaveformAndSfxService.PlayStarPowerChime();
            AppConfig.UnlockTrophy("ROCK_OUT_DUO");
        }
        else
        {
            ShowStageToast("❌ INVITE FAILED", $"Could not deliver invite to {targetUsername}. Ensure they have GH3-Sync open online!", "#EF4444");
            AudioWaveformAndSfxService.PlayNoteMissClunk();
        }
        return sent;
    }

    private void HandleRemotePeerPlayInvite(string peerCode, string peerUsername, string peerAddr)
    {
        if (!_pendingPlayInvites.Any(p => p.SenderCode.Equals(peerCode, StringComparison.OrdinalIgnoreCase) && (DateTime.UtcNow - p.ReceivedAt).TotalMinutes < 5))
        {
            _pendingPlayInvites.Add(new PlayInviteNotification
            {
                SenderCode = peerCode,
                SenderUsername = peerUsername,
                SenderAddress = peerAddr,
                ReceivedAt = DateTime.UtcNow
            });
            UpdateNotificationsBadge();
            ShowStageToast("🎸 ROCK OUT INVITE!", $"{peerUsername} wants to ROCK OUT with you!", "#F59E0B");
            AudioWaveformAndSfxService.PlayStarPowerChime();
            if (NotificationsPanel.Visibility == Visibility.Visible)
            {
                RenderNotificationsContent();
            }
        }
    }

    private void HandleRemoteLobbySessionJoin(string peerCode, string peerUsername, string peerAddr)
    {
        if (_comparing || _activeDownloads.Count > 0 || string.IsNullOrWhiteSpace(peerCode)) return;
        if (_ready.Local || _ready.Remote) return;
        if (!AppConfig.Current.Friends.Any(f => f.FriendCode.Equals(peerCode, StringComparison.OrdinalIgnoreCase))) return;
        if (!_joinGate.Accept(peerCode, Environment.TickCount64)) return;
        _lastPeerFriendCode = peerCode;
        // Switch to P2P Sync & Lobby Tab so both users share identical screens
        NavP2P.IsChecked = true;

        var matchingFriend = AppConfig.Current.Friends.FirstOrDefault(f => f.FriendCode.Equals(peerCode, StringComparison.OrdinalIgnoreCase));
        if (matchingFriend != null && !string.IsNullOrWhiteSpace(peerAddr))
        {
            matchingFriend.LastAddress = peerAddr;
            AppConfig.Save();
        }

        if (!string.IsNullOrWhiteSpace(peerAddr) && !peerAddr.Contains("169.254."))
        {
            PeerAddressBox.Text = peerAddr;
        }
        else PeerAddressBox.Text = $"relay://{peerCode}";

        var secret = matchingFriend?.TrustToken;
        if (string.IsNullOrWhiteSpace(secret))
        {
            secret = FriendService.DeriveSharedSecret(AppConfig.Current.FriendCode, peerCode);
            if (matchingFriend != null)
            {
                matchingFriend.TrustToken = secret;
                AppConfig.Save();
            }
        }
        PeerPinBox.Text = secret;

        ShowStageToast("🎸 LOBBY SYNC ACTIVE", $"{peerUsername} connected to multiplayer lobby! Comparing library...", "#22C55E");
        AudioWaveformAndSfxService.PlayStarPowerChime();

        _ = RunComparisonAsync(incoming: true);
    }

    private void UpdateNotificationsBadge()
    {
        int inviteCount = _pendingPlayInvites.Count;
        int incomingReqs = _friends.IncomingRequests.Count;
        int total = inviteCount + incomingReqs;

        if (NotificationsBtn != null)
        {
            NotificationsBtn.Content = $"🔔 Notifications ({total})";
            NotificationsBtn.Style = (Style)FindResource(total > 0 ? "FlameButton" : "OutlineButton");
        }
    }

    private void NotificationsBtn_Click(object sender, RoutedEventArgs e)
    {
        NotificationsPanel.Visibility = NotificationsPanel.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        if (NotificationsPanel.Visibility == Visibility.Visible)
        {
            RenderNotificationsContent();
        }
    }

    private void DismissNotifications_Click(object sender, RoutedEventArgs e)
    {
        NotificationsPanel.Visibility = Visibility.Collapsed;
    }

    private void RenderNotificationsContent()
    {
        NotificationsContentPanel.Children.Clear();
        int totalItems = 0;

        // 1. Play-Together Invites
        if (_pendingPlayInvites.Count > 0)
        {
            NotificationsContentPanel.Children.Add(new TextBlock
            {
                Text = $"🎸 Multiplayer Session Invites ({_pendingPlayInvites.Count})",
                FontSize = 13.5,
                FontWeight = FontWeights.Bold,
                Foreground = (WpfBrush)FindResource("AccentFlameText"),
                Margin = new Thickness(0, 0, 0, 6)
            });

            foreach (var inv in _pendingPlayInvites.ToList())
            {
                totalItems++;
                var card = new Border
                {
                    Style = (Style)FindResource("GhCard"),
                    Background = (WpfBrush)new BrushConverter().ConvertFromString("#1F1329")!,
                    BorderBrush = (WpfBrush)FindResource("AccentFlame"),
                    Padding = new Thickness(12),
                    Margin = new Thickness(0, 0, 0, 8)
                };

                var grid = new Grid();
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var left = new StackPanel();
                left.Children.Add(new TextBlock
                {
                    Text = $"🎸 {inv.SenderUsername} wants to ROCK OUT with you!",
                    FontSize = 13.5,
                    FontWeight = FontWeights.Bold,
                    Foreground = (WpfBrush)FindResource("AccentGold")
                });
                left.Children.Add(new TextBlock
                {
                    Text = $"Friend Code: {inv.SenderCode} • Received: {inv.ReceivedAt.ToLocalTime():t}",
                    FontSize = 11,
                    Foreground = (WpfBrush)FindResource("TextMuted"),
                    Margin = new Thickness(0, 2, 0, 0)
                });
                Grid.SetColumn(left, 0);
                grid.Children.Add(left);

                var right = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                var joinBtn = new System.Windows.Controls.Button
                {
                    Content = "⚡ Join Lobby & Sync",
                    Style = (Style)FindResource("FlameButton"),
                    Padding = new Thickness(12, 5, 12, 5),
                    Margin = new Thickness(0, 0, 6, 0)
                };
                joinBtn.Click += async (_, _) =>
                {
                    NotificationsPanel.Visibility = Visibility.Collapsed;
                    NavP2P.IsChecked = true;
                    _lastPeerFriendCode = inv.SenderCode;
                    if (!string.IsNullOrWhiteSpace(inv.SenderAddress) && !inv.SenderAddress.Contains("169.254."))
                    {
                        PeerAddressBox.Text = inv.SenderAddress;
                        ComparePeerBtn_Click(this, new RoutedEventArgs());
                    }
                    else if (FriendService.SignalingRelay != null)
                    {
                        var (found, _, liveAddr, _) = await FriendService.SignalingRelay.ResolvePeerAsync(inv.SenderCode);
                        if (found && !string.IsNullOrWhiteSpace(liveAddr))
                        {
                            PeerAddressBox.Text = liveAddr;
                            ComparePeerBtn_Click(this, new RoutedEventArgs());
                        }
                    }
                };

                var dismissBtn = new System.Windows.Controls.Button
                {
                    Content = "✕ Dismiss",
                    Style = (Style)FindResource("OutlineButton"),
                    Padding = new Thickness(8, 5, 8, 5)
                };
                dismissBtn.Click += (_, _) =>
                {
                    _pendingPlayInvites.Remove(inv);
                    UpdateNotificationsBadge();
                    RenderNotificationsContent();
                };

                right.Children.Add(joinBtn);
                right.Children.Add(dismissBtn);
                Grid.SetColumn(right, 1);
                grid.Children.Add(right);

                card.Child = grid;
                NotificationsContentPanel.Children.Add(card);
            }
        }

        // 2. Incoming Friend Requests
        var incoming = _friends.IncomingRequests;
        if (incoming.Count > 0)
        {
            NotificationsContentPanel.Children.Add(new TextBlock
            {
                Text = $"📩 Pending Friend Requests ({incoming.Count})",
                FontSize = 13.5,
                FontWeight = FontWeights.Bold,
                Foreground = (WpfBrush)FindResource("AccentGold"),
                Margin = new Thickness(0, _pendingPlayInvites.Count > 0 ? 8 : 0, 0, 6)
            });

            foreach (var req in incoming)
            {
                totalItems++;
                var card = new Border
                {
                    Style = (Style)FindResource("GhCard"),
                    Padding = new Thickness(12),
                    BorderBrush = (WpfBrush)FindResource("AccentGold"),
                    Margin = new Thickness(0, 0, 0, 8)
                };

                var grid = new Grid();
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var left = new StackPanel();
                left.Children.Add(new TextBlock
                {
                    Text = $"{req.Username}  ({req.FriendCode})",
                    FontSize = 13.5,
                    FontWeight = FontWeights.Bold,
                    Foreground = (WpfBrush)FindResource("TextPrimary")
                });
                left.Children.Add(new TextBlock
                {
                    Text = req.RequestLabel + (req.IsTrustedRequest ? " • Sync or keep" : " • Temporary sync"),
                    FontSize = 11,
                    Foreground = (WpfBrush)FindResource("TextMuted"),
                    Margin = new Thickness(0, 2, 0, 0)
                });
                Grid.SetColumn(left, 0);
                grid.Children.Add(left);

                var right = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                var accTrusted = new System.Windows.Controls.Button { Content = "⭐ Accept (Trusted)", Style = (Style)FindResource("FlameButton"), Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 0, 6, 0) };
                accTrusted.Click += async (_, _) =>
                {
                    var accepted = req.RequestType == "TrustUpgrade"
                        ? await _friends.AcceptTrustUpgradeAsync(req.Id)
                        : await _friends.AcceptFriendRequestAsync(req.Id, true);
                    if (accepted == null) return;
                    ShowStageToast("✓ FRIEND ADDED", $"{req.Username} is now a Trusted Friend!", "#22C55E");
                    RefreshFriendsList();
                    UpdateNotificationsBadge();
                    RenderNotificationsContent();
                };

                var accReg = new System.Windows.Controls.Button { Content = "✓ Accept", Style = (Style)FindResource("GreenButton"), Padding = new Thickness(8, 5, 8, 5), Margin = new Thickness(0, 0, 6, 0) };
                accReg.Click += async (_, _) =>
                {
                    if (await _friends.AcceptFriendRequestAsync(req.Id, false) == null) return;
                    ShowStageToast("✓ FRIEND ADDED", $"{req.Username} added as regular friend.", "#38BDF8");
                    RefreshFriendsList();
                    UpdateNotificationsBadge();
                    RenderNotificationsContent();
                };

                var dec = new System.Windows.Controls.Button { Content = "✕ Decline", Style = (Style)FindResource("DangerButton"), Padding = new Thickness(8, 5, 8, 5) };
                dec.Click += (_, _) =>
                {
                    _friends.DeclineFriendRequest(req.Id);
                    RefreshFriendsList();
                    UpdateNotificationsBadge();
                    RenderNotificationsContent();
                };

                right.Children.Add(req.IsTrustedRequest ? accTrusted : accReg);
                right.Children.Add(dec);
                Grid.SetColumn(right, 1);
                grid.Children.Add(right);

                card.Child = grid;
                NotificationsContentPanel.Children.Add(card);
            }
        }

        // 3. Recent Unlocked Achievements
        var recentTrophies = RockHallOfFameService.GetAllAchievements().Where(a => a.IsUnlocked).Take(4).ToList();
        if (recentTrophies.Count > 0)
        {
            NotificationsContentPanel.Children.Add(new TextBlock
            {
                Text = "🏆 Recently Unlocked Trophies",
                FontSize = 13.5,
                FontWeight = FontWeights.Bold,
                Foreground = (WpfBrush)FindResource("CardSuccessTitle"),
                Margin = new Thickness(0, 8, 0, 6)
            });

            var wrap = new WrapPanel();
            foreach (var t in recentTrophies)
            {
                var pill = new Border
                {
                    Background = (WpfBrush)new BrushConverter().ConvertFromString("#181424")!,
                    BorderBrush = (WpfBrush)FindResource("AccentGold"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(5),
                    Padding = new Thickness(8, 4, 8, 4),
                    Margin = new Thickness(0, 0, 6, 6)
                };
                var sp = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
                sp.Children.Add(new TextBlock { Text = t.Icon, FontSize = 12, Margin = new Thickness(0, 0, 4, 0) });
                sp.Children.Add(new TextBlock { Text = $"{t.Title} ({t.Tier})", FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = (WpfBrush)FindResource("TextPrimary") });
                pill.Child = sp;
                wrap.Children.Add(pill);
            }
            NotificationsContentPanel.Children.Add(wrap);
        }

        if (totalItems == 0 && recentTrophies.Count == 0)
        {
            NotificationsContentPanel.Children.Add(new TextBlock
            {
                Text = "No new notifications. When friends send requests or invite you to play, they will appear here!",
                Foreground = (WpfBrush)FindResource("TextMuted"),
                FontSize = 12,
                Margin = new Thickness(0, 4, 0, 4)
            });
        }
    }

    private static string FormatRelativeOffline(DateTime raw)
    {
        if (raw == DateTime.MinValue) return "🔴 Offline";
        var utc = AppConfig.EnsureUtc(raw);
        var diff = DateTime.UtcNow - utc;
        if (diff.TotalSeconds < 0) diff = TimeSpan.Zero;
        if (diff.TotalMinutes < 1) return "🔴 Offline - Just now";
        if (diff.TotalMinutes < 60) return $"🔴 Offline - {(int)diff.TotalMinutes}m ago";
        if (diff.TotalHours < 24) return $"🔴 Offline - {(int)diff.TotalHours}h ago";
        if (diff.TotalDays < 30) return $"🔴 Offline - {(int)diff.TotalDays}d ago";
        return $"🔴 Offline - {utc.ToLocalTime():MMM dd}";
    }

    private CancellationTokenSource? _autoDetectCts;

    private async void AddFriendCodeBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _autoDetectCts?.Cancel();
        _searchDropdownCts?.Cancel();
        var rawInput = (AddFriendCodeBox.Text ?? "").Trim();

        if (string.IsNullOrWhiteSpace(rawInput) || rawInput.Length < 2)
        {
            AutoDetectStatusPill.Visibility = Visibility.Collapsed;
            if (FriendSearchDropdownPopup != null) FriendSearchDropdownPopup.IsOpen = false;
            return;
        }

        // Fast live directory search dropdown (as user types 2+ chars)
        var dropCts = new CancellationTokenSource();
        _searchDropdownCts = dropCts;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(260, dropCts.Token);
                if (dropCts.IsCancellationRequested || FriendService.SignalingRelay == null) return;
                var matches = await FriendService.SignalingRelay.SearchDirectoryAsync(rawInput);
                if (dropCts.IsCancellationRequested) return;
                Dispatcher.Invoke(() => RenderFriendSearchDropdown(rawInput, matches));
            }
            catch { }
        }, dropCts.Token);

        if (rawInput.Length < 3)
        {
            AutoDetectStatusPill.Visibility = Visibility.Collapsed;
            return;
        }

        AutoDetectStatusPill.Visibility = Visibility.Visible;
        AutoDetectStatusIcon.Text = "🔍";
        AutoDetectStatusText.Text = "Searching player directory...";
        AutoDetectStatusPill.BorderBrush = new SolidColorBrush(WpfColor.FromRgb(56, 189, 248));

        var cts = new CancellationTokenSource();
        _autoDetectCts = cts;

        try
        {
            await Task.Delay(520, cts.Token);
            if (cts.IsCancellationRequested) return;

            var res = await _friends.SearchFriendAsync(rawInput);
            if (cts.IsCancellationRequested) return;

            if (res.Found)
            {
                _detectedFriendResult = res;
                AutoDetectStatusIcon.Text = res.IsOnline ? "🟢" : "🎸";
                var statusStr = res.IsOnline ? "Online" : "Offline (directory)";
                AutoDetectStatusText.Text = $"✓ Player Found: \"{res.Username}\" ({res.FriendCode}) • {statusStr}";
                AutoDetectStatusPill.BorderBrush = new SolidColorBrush(WpfColor.FromRgb(34, 197, 94));
            }
            else
            {
                _detectedFriendResult = null;
                AutoDetectStatusIcon.Text = "⚠️";
                AutoDetectStatusText.Text = res.Error ?? $"No matching player found yet. Try clicking Search or pick from dropdown.";
                AutoDetectStatusPill.BorderBrush = new SolidColorBrush(WpfColor.FromRgb(249, 115, 22));
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AutoDetectStatusIcon.Text = "⚠️";
            AutoDetectStatusText.Text = $"Lookup note: {ex.Message}";
        }
    }

    private void RenderFriendSearchDropdown(string query, List<FriendLookupResult> matches)
    {
        if (FriendSearchDropdownPopup == null || FriendSearchResultsList == null) return;
        if (!string.Equals((AddFriendCodeBox.Text ?? "").Trim(), query, StringComparison.OrdinalIgnoreCase)) return;

        FriendSearchResultsList.Children.Clear();
        if (matches.Count == 0)
        {
            FriendSearchDropdownPopup.IsOpen = false;
            return;
        }

        foreach (var m in matches.Take(8))
        {
            var row = new Border
            {
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(8, 6, 8, 6),
                Margin = new Thickness(0, 0, 0, 4),
                Background = GetFrozenBrush("#161D2F"),
                BorderBrush = GetFrozenBrush("#2B354D"),
                BorderThickness = new Thickness(1),
                Cursor = System.Windows.Input.Cursors.Hand
            };
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var avGrid = new Grid { Width = 34, Height = 34, Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
            avGrid.Children.Add(new System.Windows.Shapes.Ellipse { Stroke = GetFrozenBrush(m.IsOnline ? "#22C55E" : "#475569"), StrokeThickness = 1.5, Fill = GetFrozenBrush("#0F172A") });
            var imgSrc = GetCachedAvatarImage(m.AvatarBase64);
            if (imgSrc != null)
            {
                avGrid.Children.Add(new System.Windows.Shapes.Ellipse
                {
                    Width = 31,
                    Height = 31,
                    Fill = new ImageBrush(imgSrc) { Stretch = Stretch.UniformToFill }
                });
            }
            else
            {
                avGrid.Children.Add(new TextBlock { Text = "🎸", FontSize = 15, HorizontalAlignment = System.Windows.HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
            }
            Grid.SetColumn(avGrid, 0);
            grid.Children.Add(avGrid);

            var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
            var statusDot = m.IsOnline ? "🟢 Online" : "⚫ Offline";
            info.Children.Add(new TextBlock
            {
                Text = $"{m.Username}  ({m.FriendCode})  •  {statusDot}",
                FontSize = 12.5,
                FontWeight = FontWeights.Bold,
                Foreground = System.Windows.Media.Brushes.White
            });
            string sub = $"{m.SongCount} song(s)";
            if (!string.IsNullOrWhiteSpace(m.ShowcaseSong)) sub += $"  •  🎸 {m.ShowcaseSong}";
            info.Children.Add(new TextBlock
            {
                Text = sub,
                FontSize = 11,
                Foreground = GetFrozenBrush("#94A3B8"),
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            Grid.SetColumn(info, 1);
            grid.Children.Add(info);

            var btns = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var viewBtn = new System.Windows.Controls.Button
            {
                Content = "👤",
                Style = (Style)FindResource("OutlineButton"),
                Padding = new Thickness(8, 3, 8, 3),
                Margin = new Thickness(0, 0, 5, 0),
                ToolTip = $"Preview {m.Username}'s profile"
            };
            viewBtn.Click += (s, ev) =>
            {
                ev.Handled = true;
                FriendSearchDropdownPopup.IsOpen = false;
                var ex = AppConfig.Current.Friends.FirstOrDefault(x => x.FriendCode.Equals(m.FriendCode, StringComparison.OrdinalIgnoreCase));
                OpenUserProfileModal(m.Username, m.FriendCode, m.ShowcaseSong, false, ex != null, ex?.IsTrusted == true, m.IsOnline, m.ActivityStatus, m.AvatarBase64);
            };
            btns.Children.Add(viewBtn);

            bool alreadyFriend = AppConfig.Current.Friends.Any(x => x.FriendCode.Equals(m.FriendCode, StringComparison.OrdinalIgnoreCase));
            foreach (bool trusted in new[] { false, true })
            {
                if (alreadyFriend) break;
                var addBtn = new System.Windows.Controls.Button
                {
                    Content = trusted ? "★ Trusted" : "Add friend",
                    Style = (Style)FindResource(trusted ? "FlameButton" : "OutlineButton"),
                    Padding = new Thickness(10, 3, 10, 3),
                    Margin = new Thickness(4,0,0,0),
                    ToolTip = trusted ? "Request trusted friendship • Sync or keep songs" : "Regular friend request • Temporary sync"
                };
                addBtn.Click += async (s, ev) =>
                {
                    ev.Handled = true;
                    FriendSearchDropdownPopup.IsOpen = false;
                    _detectedFriendResult = m;
                    AddFriendCodeBox.Text = m.FriendCode;
                    await SendFriendRequestInternalAsync(trusted);
                };
                btns.Children.Add(addBtn);
            }

            Grid.SetColumn(btns, 2);
            grid.Children.Add(btns);

            row.MouseLeftButtonUp += (_, _) =>
            {
                _detectedFriendResult = m;
                AddFriendCodeBox.Text = m.Username;
                FriendSearchDropdownPopup.IsOpen = false;
                AutoDetectStatusPill.Visibility = Visibility.Visible;
                AutoDetectStatusIcon.Text = m.IsOnline ? "🟢" : "🎸";
                AutoDetectStatusText.Text = $"✓ Selected: \"{m.Username}\" ({m.FriendCode})";
                AutoDetectStatusPill.BorderBrush = new SolidColorBrush(WpfColor.FromRgb(34, 197, 94));
            };

            row.Child = grid;
            FriendSearchResultsList.Children.Add(row);
        }

        FriendSearchDropdownPopup.IsOpen = true;
    }

    private async void SendFriendRequestBtn_Click(object sender, RoutedEventArgs e)
    {
        await SendFriendRequestInternalAsync(asTrusted: false);
    }

    private async void SendTrustedFriendRequestBtn_Click(object sender, RoutedEventArgs e)
    {
        await SendFriendRequestInternalAsync(asTrusted: true);
    }

    private async Task SendFriendRequestInternalAsync(bool asTrusted)
    {
        var rawCode = (AddFriendCodeBox.Text ?? "").Trim();
        if (_detectedFriendResult != null && !string.IsNullOrWhiteSpace(_detectedFriendResult.FriendCode))
        {
            rawCode = _detectedFriendResult.FriendCode;
        }

        if (string.IsNullOrWhiteSpace(rawCode))
        {
            ShowStageToast("⚠️ FRIEND CODE REQUIRED", "Please enter a Friend Code or Stage Name.", "#EF4444");
            return;
        }

        SendFriendRequestBtn.IsEnabled = false;
        if (SendTrustedFriendRequestBtn != null) SendTrustedFriendRequestBtn.IsEnabled = false;
        SendFriendRequestBtn.Content = "📡 Delivering...";
        PageFriends_StageHud.Report(35, "DELIVERING FRIEND REQUEST", $"Performing cryptographic handshake with {rawCode}...");

        try
        {
            var res = await _friends.SendFriendRequestAsync(rawCode, asTrusted: asTrusted);

            if (res.Success)
            {
                PageFriends_StageHud.Finish(res.Message);
                ShowStageToast("✓ REQUEST SENT!", res.Message, "#22C55E");
                AudioWaveformAndSfxService.PlayStarPowerChime();
                AddFriendCodeBox.Text = "";
                AutoDetectStatusPill.Visibility = Visibility.Collapsed;
                RefreshFriendsList();
            }
            else
            {
                PageFriends_StageHud.SetError("REQUEST FAILED", res.Message);
                ShowStageToast("❌ DELIVERY FAILED", res.Message, "#EF4444");
                AudioWaveformAndSfxService.PlayNoteMissClunk();
                AutoDetectStatusPill.Visibility = Visibility.Visible;
                AutoDetectStatusIcon.Text = "❌";
                AutoDetectStatusText.Text = res.Message;
            }
        }
        finally
        {
            SendFriendRequestBtn.IsEnabled = true;
            SendFriendRequestBtn.Content = "➕ Add Friend";
            if (SendTrustedFriendRequestBtn != null)
            {
                SendTrustedFriendRequestBtn.IsEnabled = true;
                SendTrustedFriendRequestBtn.Content = "⭐ Add Trusted Friend";
            }
        }
    }

    private void RefreshFriendsBtn_Click(object sender, RoutedEventArgs e)
    {
        RefreshFriendsList();
        RefreshTrustedFriendDropdown();
        ShowStageToast("🔄 REFRESHED", "Friends list and pending requests updated.", "#38BDF8");
    }

    private DispatcherTimer? _friendRequestPollTimer;
    private static readonly HttpClient _friendPollClient = new() { Timeout = TimeSpan.FromSeconds(2.5) };

    private void StartFriendRequestPollTimer()
    {
        if (_friendRequestPollTimer != null) return;
        _friendRequestPollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _friendRequestPollTimer.Tick += async (_, _) =>
        {
            var pending = _friends.OutgoingRequests;
            if (pending.Count == 0) return;

            foreach (var req in pending)
            {
                if (string.IsNullOrWhiteSpace(req.Address)) continue;
                try
                {
                    var checkUrl = $"{req.Address.TrimEnd('/')}/api/friends/check-status?code={Uri.EscapeDataString(_friends.Profile.FriendCode)}";
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2.0));
                    var resp = await _friendPollClient.GetAsync(checkUrl, cts.Token);
                    if (resp.IsSuccessStatusCode)
                    {
                        var data = await resp.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: cts.Token);
                        if (data.TryGetProperty("isFriend", out var isF) && isF.GetBoolean())
                        {
                            var isTrusted = data.TryGetProperty("isTrusted", out var t) && t.GetBoolean();
                            var token = data.TryGetProperty("trustToken", out var tok) ? tok.GetString() : req.ProposedTrustToken;
                            var hostName = data.TryGetProperty("username", out var u) ? u.GetString() ?? req.Username : req.Username;

                            if (req.RequestType == "TrustUpgrade" && !isTrusted) continue;
                            var accepted = req.RequestType == "TrustUpgrade"
                                ? _friends.ProcessTrustUpgradeAccepted(req.FriendCode, hostName, req.Address, token)
                                : _friends.ProcessPeerAcceptedRequest(req.FriendCode, hostName, req.Address, token, isTrusted);
                            if (accepted == null) continue;
                            ShowStageToast("🎉 FRIEND ACCEPTED!", $"{hostName} accepted your friend request! Click '⚡ Sync Songs' to start.", "#22C55E");
                            AudioWaveformAndSfxService.PlayStarPowerChime();
                            RefreshFriendsList();
                            RefreshTrustedFriendDropdown();
                            break;
                        }
                    }
                }
                catch { }
            }
        };
        _friendRequestPollTimer.Start();
    }

    private void RefreshFriendsList()
    {
        StartFriendRequestPollTimer();
        FriendsListPanel.Children.Clear();

        var incoming = _friends.IncomingRequests;
        var outgoing = _friends.OutgoingRequests;
        var list = _friends.Friends;

        // ==================== 1. INCOMING REQUESTS (AWAITING YOUR APPROVAL) ====================
        if (incoming.Count > 0)
        {
            var incomingHeader = new TextBlock
            {
                Text = $"📩 Received Friend Requests ({incoming.Count})",
                FontSize = 15,
                FontWeight = FontWeights.Bold,
                Foreground = new SolidColorBrush(WpfColor.FromRgb(249, 115, 22)),
                Margin = new Thickness(0, 4, 0, 8)
            };
            FriendsListPanel.Children.Add(incomingHeader);

            foreach (var req in incoming)
            {
                var card = new Border
                {
                    Style = (Style)FindResource("GhCard"),
                    Padding = new Thickness(14),
                    BorderBrush = new SolidColorBrush(WpfColor.FromRgb(249, 115, 22)),
                    BorderThickness = new Thickness(1.5),
                    Margin = new Thickness(0, 0, 0, 10)
                };

                var grid = new Grid();
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var left = new StackPanel();
                if (req.RequestType == "TrustUpgrade")
                {
                    left.Children.Add(new TextBlock
                    {
                        Text = $"⭐ {req.Username}  ({req.FriendCode})",
                        FontSize = 14.5,
                        FontWeight = FontWeights.Bold,
                        Foreground = (WpfBrush)FindResource("AccentFlameText")
                    });
                    left.Children.Add(new TextBlock
                    {
                        Text = "Trusted friend upgrade • Both players can sync or keep songs",
                        FontSize = 12,
                        Foreground = (WpfBrush)FindResource("CardSuccessTitle"),
                        Margin = new Thickness(0, 2, 0, 0)
                    });
                    Grid.SetColumn(left, 0);
                    grid.Children.Add(left);

                    var right = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                    var acceptTrustBtn = new System.Windows.Controls.Button
                    {
                        Content = "⭐ Accept Trust Upgrade",
                        Style = (Style)FindResource("FlameButton"),
                        Margin = new Thickness(0, 0, 8, 0),
                        ToolTip = "Let both players keep synced songs"
                    };
                    acceptTrustBtn.Click += async (_, _) =>
                    {
                        var added = await _friends.AcceptTrustUpgradeAsync(req.Id);
                        if (added == null) return;
                        ShowStageToast("⭐ TRUST GRANTED!", $"{req.Username} is now a trusted friend. You can sync or keep songs!", "#22C55E");
                        AudioWaveformAndSfxService.PlayStarPowerChime();
                        RefreshFriendsList();
                        RefreshTrustedFriendDropdown();
                    };

                    var declineBtn = new System.Windows.Controls.Button
                    {
                        Content = "✕ Decline",
                        Style = (Style)FindResource("DangerButton"),
                        ToolTip = "Decline trust upgrade request"
                    };
                    declineBtn.Click += (_, _) =>
                    {
                        _friends.DeclineFriendRequest(req.Id);
                        ShowStageToast("✕ DECLINED", $"Trust upgrade request declined.", "#EF4444");
                        RefreshFriendsList();
                    };

                    right.Children.Add(acceptTrustBtn);
                    right.Children.Add(declineBtn);
                    Grid.SetColumn(right, 1);
                    grid.Children.Add(right);
                }
                else
                {
                    left.Children.Add(new TextBlock
                    {
                        Text = $"{req.Username}  ({req.FriendCode})",
                        FontSize = 14.5,
                        FontWeight = FontWeights.Bold,
                        Foreground = (WpfBrush)FindResource("TextPrimary")
                    });

                    var badgeText = req.RequestLabel + (req.IsTrustedRequest ? " • Sync or keep" : " • Temporary sync");
                    left.Children.Add(new TextBlock
                    {
                        Text = $"{badgeText} • Received: {req.CreatedAt:g}",
                        FontSize = 12,
                        Foreground = new SolidColorBrush(WpfColor.FromRgb(253, 186, 116)),
                        Margin = new Thickness(0, 2, 0, 0)
                    });
                    Grid.SetColumn(left, 0);
                    grid.Children.Add(left);

                    var right = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

                    var acceptTrustBtn = new System.Windows.Controls.Button
                    {
                        Content = "⭐ Accept as Trusted",
                        Style = (Style)FindResource(req.IsTrustedRequest ? "FlameButton" : "GreenButton"),
                        Margin = new Thickness(0, 0, 8, 0),
                        ToolTip = "Accept request and grant Trusted Friend permissions (P2P song download and setlist auto-sync)"
                    };
                    acceptTrustBtn.Click += async (_, _) =>
                    {
                        var added = await _friends.AcceptFriendRequestAsync(req.Id, asTrusted: true);
                        if (added == null) return;
                        ShowStageToast("✓ FRIEND ADDED!", $"{req.Username} is now a Trusted Friend!", "#22C55E");
                        AudioWaveformAndSfxService.PlayStarPowerChime();
                        RefreshFriendsList();
                        RefreshTrustedFriendDropdown();
                    };

                    var acceptRegBtn = new System.Windows.Controls.Button
                    {
                        Content = "✓ Accept friend",
                        Style = (Style)FindResource("OutlineButton"),
                        Margin = new Thickness(0, 0, 8, 0),
                        ToolTip = "Accept regular friendship with temporary sync"
                    };
                    acceptRegBtn.Click += async (_, _) =>
                    {
                        var added = await _friends.AcceptFriendRequestAsync(req.Id, asTrusted: false);
                        if (added == null) return;
                        ShowStageToast("✓ FRIEND ADDED!", $"{req.Username} added as regular friend.", "#38BDF8");
                        RefreshFriendsList();
                        RefreshTrustedFriendDropdown();
                    };

                    var declineBtn = new System.Windows.Controls.Button
                    {
                        Content = "✕ Decline",
                        Style = (Style)FindResource("DangerButton"),
                        ToolTip = "Decline and remove this friend request"
                    };
                    declineBtn.Click += (_, _) =>
                    {
                        _friends.DeclineFriendRequest(req.Id);
                        ShowStageToast("✕ DECLINED", $"Friend request from {req.Username} declined.", "#EF4444");
                        RefreshFriendsList();
                    };

                    right.Children.Add(req.IsTrustedRequest ? acceptTrustBtn : acceptRegBtn);
                    right.Children.Add(declineBtn);
                    Grid.SetColumn(right, 1);
                    grid.Children.Add(right);
                }

                card.Child = grid;
                FriendsListPanel.Children.Add(card);
            }
        }

        // ==================== 2. OUTGOING REQUESTS (AWAITING FRIEND CONFIRMATION) ====================
        if (outgoing.Count > 0)
        {
            var outHeader = new TextBlock
            {
                Text = $"⏳ Sent Requests (Awaiting Friend Acceptance) ({outgoing.Count})",
                FontSize = 15,
                FontWeight = FontWeights.Bold,
                Foreground = new SolidColorBrush(WpfColor.FromRgb(56, 189, 248)),
                Margin = new Thickness(0, incoming.Count > 0 ? 10 : 4, 0, 8)
            };
            FriendsListPanel.Children.Add(outHeader);

            foreach (var req in outgoing)
            {
                var card = new Border
                {
                    Style = (Style)FindResource("GhCard"),
                    Padding = new Thickness(14),
                    Margin = new Thickness(0, 0, 0, 10)
                };

                var grid = new Grid();
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var left = new StackPanel();
                left.Children.Add(new TextBlock
                {
                    Text = $"{req.Username}  ({req.FriendCode})",
                    FontSize = 14.5,
                    FontWeight = FontWeights.Bold,
                    Foreground = (WpfBrush)FindResource("TextPrimary")
                });
                var reqSub = req.RequestType == "TrustUpgrade"
                    ? "⭐ Trust Upgrade request sent • Waiting for friend to accept..."
                    : (req.IsTrustedRequest ? "⭐ Trusted Friend request sent • Waiting for player to accept..." : "Regular friend request sent • Waiting for player to accept...");
                left.Children.Add(new TextBlock
                {
                    Text = $"{reqSub} (Sent {req.CreatedAt:g})",
                    FontSize = 12,
                    Foreground = (WpfBrush)FindResource("TextMuted"),
                    Margin = new Thickness(0, 2, 0, 0)
                });
                Grid.SetColumn(left, 0);
                grid.Children.Add(left);

                var right = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                var cancelBtn = new System.Windows.Controls.Button
                {
                    Content = "Cancel Request",
                    Style = (Style)FindResource("OutlineButton"),
                    ToolTip = "Cancel this pending outgoing friend request"
                };
                cancelBtn.Click += (_, _) =>
                {
                    _friends.CancelOutgoingRequest(req.Id);
                    ShowStageToast("CANCELED", $"Canceled request to {req.Username}.", "#94A3B8");
                    RefreshFriendsList();
                };
                right.Children.Add(cancelBtn);
                Grid.SetColumn(right, 1);
                grid.Children.Add(right);

                card.Child = grid;
                FriendsListPanel.Children.Add(card);
            }
        }

        // ==================== 3. FRIENDS ====================
        var friendsHeader = new TextBlock
        {
            Text = $"👥 Friends ({list.Count})",
            FontSize = 15,
            FontWeight = FontWeights.Bold,
            Foreground = (WpfBrush)FindResource("TextPrimary"),
            Margin = new Thickness(0, (incoming.Count > 0 || outgoing.Count > 0) ? 12 : 4, 0, 8)
        };
        FriendsListPanel.Children.Add(friendsHeader);

        if (list.Count == 0)
        {
            FriendsListPanel.Children.Add(new Border
            {
                Style = (Style)FindResource("GhCard"),
                Child = new TextBlock
                {
                    Text = "No friends added yet. Enter a friend's Stage Name or Friend Code above to search and connect!",
                    Foreground = (WpfBrush)FindResource("TextMuted")
                }
            });
            return;
        }

        // Always sort friends by online status first, then by how long they have been offline
        var sortedFriends = list
            .OrderByDescending(f => f.IsOnlineNow && f.ActivityStatus != "Offline")
            .ThenByDescending(f => f.LastSeenUtc)
            .ToList();

        foreach (var f in sortedFriends)
        {
            var card = new Border { Style = (Style)FindResource("GhCard"), Padding = new Thickness(14), Margin = new Thickness(0, 0, 0, 10) };
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            bool isOnline = f.IsOnlineNow && f.ActivityStatus != "Offline";

            // Friend Avatar Thumbnail
            var avGrid = new Grid { Width = 42, Height = 42, Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
            avGrid.Children.Add(new System.Windows.Shapes.Ellipse { Stroke = GetFrozenBrush(isOnline ? "#22C55E" : "#334155"), StrokeThickness = 1.8, Fill = GetFrozenBrush("#111827") });
            var frImg = GetCachedAvatarImage(f.AvatarBase64);
            if (frImg != null)
            {
                avGrid.Children.Add(new System.Windows.Shapes.Ellipse
                {
                    Width = 38,
                    Height = 38,
                    Fill = new ImageBrush(frImg) { Stretch = Stretch.UniformToFill }
                });
            }
            else
            {
                avGrid.Children.Add(new TextBlock { Text = "🎸", FontSize = 18, HorizontalAlignment = System.Windows.HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
            }
            Grid.SetColumn(avGrid, 0);
            grid.Children.Add(avGrid);

            var left = new StackPanel();
            var titleSp = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            titleSp.Children.Add(new TextBlock { Text = $"{f.Username}  ({f.FriendCode})", FontSize = 14, FontWeight = FontWeights.Bold, Foreground = (WpfBrush)FindResource("TextPrimary"), VerticalAlignment = VerticalAlignment.Center });

            // Activity status badge
            var actBg = !isOnline ? "#27272A" : (f.ActivityStatus == "Playing GH3" ? "#3B1E6D" : (f.ActivityStatus == "In Lobby" ? "#065F46" : "#064E3B"));
            var actFg = !isOnline ? "#A1A1AA" : (f.ActivityStatus == "Playing GH3" ? "#E9D5FF" : (f.ActivityStatus == "In Lobby" ? "#34D399" : "#6EE7B7"));
            var actText = !isOnline ? FormatRelativeOffline(f.LastSeenUtc) : (f.ActivityStatus == "Playing GH3" ? "🎸 Playing GH3" : (f.ActivityStatus == "In Lobby" ? "🟢 In Lobby" : "🟢 Online"));
            var actBadge = new Border
            {
                Background = (WpfBrush)new BrushConverter().ConvertFromString(actBg)!,
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 1, 6, 1),
                Margin = new Thickness(8, 0, 0, 0),
                Child = new TextBlock { Text = actText, FontSize = 10.5, FontWeight = FontWeights.Bold, Foreground = (WpfBrush)new BrushConverter().ConvertFromString(actFg)! }
            };
            titleSp.Children.Add(actBadge);

            // Ping latency indicator badge
            if (f.PingMs > 0)
            {
                var pingColor = f.PingMs < 60 ? "#34D399" : (f.PingMs < 140 ? "#FBBF24" : "#F97316");
                var pingBadge = new Border
                {
                    Background = (WpfBrush)new BrushConverter().ConvertFromString("#1E293B")!,
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(6, 1, 6, 1),
                    Margin = new Thickness(6, 0, 0, 0),
                    Child = new TextBlock { Text = $"⚡ {f.PingMs} ms", FontSize = 10.5, FontWeight = FontWeights.Bold, Foreground = (WpfBrush)new BrushConverter().ConvertFromString(pingColor)! }
                };
                titleSp.Children.Add(pingBadge);
            }
            left.Children.Add(titleSp);

            var subSp = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, Margin = new Thickness(0, 3, 0, 0) };
            subSp.Children.Add(new TextBlock
            {
                Text = f.IsTrusted ? "⭐ Trusted friend • Sync or keep" : "Regular friend • Temporary sync",
                FontSize = 12,
                Foreground = (WpfBrush)FindResource(f.IsTrusted ? "CardSuccessTitle" : "TextMuted"),
                VerticalAlignment = VerticalAlignment.Center
            });

            if (!string.IsNullOrWhiteSpace(f.ShowcaseSong))
            {
                subSp.Children.Add(new TextBlock
                {
                    Text = $"  •  🎸 Signature: {f.ShowcaseSong}",
                    FontSize = 11.5,
                    Foreground = (WpfBrush)new BrushConverter().ConvertFromString("#38BDF8")!,
                    VerticalAlignment = VerticalAlignment.Center
                });
            }
            left.Children.Add(subSp);

            if (!string.IsNullOrWhiteSpace(f.LastAddress) && f.PingMs <= 0 && !f.LastAddress.Contains("169.254."))
            {
                _ = Task.Run(async () =>
                {
                    var p = await _friends.MeasurePeerPingAsync(f.LastAddress);
                    if (p > 0)
                    {
                        f.PingMs = p;
                        Dispatcher.Invoke(() => RefreshFriendsList());
                    }
                });
            }
            Grid.SetColumn(left, 1);
            grid.Children.Add(left);

            var right = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

            // 👤 View Profile Button
            var profileBtn = new System.Windows.Controls.Button
            {
                Content = "👤 View Profile",
                Style = (Style)FindResource("OutlineButton"),
                Padding = new Thickness(12, 6, 12, 6),
                Margin = new Thickness(0, 0, 8, 0),
                ToolTip = $"View {f.Username}'s Rockstar Profile, Career Stats & Achievements"
            };
            profileBtn.Click += (_, _) => OpenUserProfileModal(f.Username, f.FriendCode, f.ShowcaseSong, false, true, f.IsTrusted, isOnline, f.ActivityStatus, f.AvatarBase64);
            right.Children.Add(profileBtn);

            // 🎸 Ask to Play Together Button (if trusted & online)
            if (isOnline)
            {
                var playTogetherBtn = new System.Windows.Controls.Button
                {
                    Content = "🎸 Play Together",
                    Style = (Style)FindResource("FlameButton"),
                    Padding = new Thickness(12, 6, 12, 6),
                    Margin = new Thickness(0, 0, 8, 0),
                    ToolTip = $"Send real-time invite: '{AppConfig.Current.Username} wants to ROCK OUT with you!'"
                };
                playTogetherBtn.Click += async (_, _) =>
                {
                    playTogetherBtn.IsEnabled = false;
                    playTogetherBtn.Content = "Inviting...";
                    try
                    {
                        await SendAskToPlayTogetherInviteAsync(f.FriendCode, f.Username, f.LastAddress);
                    }
                    finally
                    {
                        playTogetherBtn.IsEnabled = true;
                        playTogetherBtn.Content = "🎸 Play Together";
                    }
                };
                right.Children.Add(playTogetherBtn);
            }

            var syncBtn = new System.Windows.Controls.Button
            {
                Content = f.IsTrusted ? "⚡ Sync Songs" : "⚡ Temporary sync",
                Style = (Style)FindResource(f.IsTrusted ? "FlameButton" : "BlueButton"),
                Padding = new Thickness(14, 6, 14, 6),
                Margin = new Thickness(0, 0, 8, 0),
                ToolTip = f.IsTrusted
                    ? $"Compare libraries with {f.Username} and auto-sync missing custom songs"
                    : $"Sync {f.Username}'s songs until the session ends"
            };
            syncBtn.Click += async (_, _) => await OpenFriendSyncAsync(f.FriendCode);
            right.Children.Add(syncBtn);

            if (!f.IsTrusted)
            {
                var upgradeBtn = new System.Windows.Controls.Button
                {
                    Content = "⭐ Request Trust Upgrade",
                    Style = (Style)FindResource("FlameButton"),
                    Padding = new Thickness(12, 6, 12, 6),
                    Margin = new Thickness(0, 0, 8, 0),
                    ToolTip = $"Request {f.Username} to upgrade to a Trusted Friend for full 1-click song syncing"
                };
                upgradeBtn.Click += async (_, _) =>
                {
                    upgradeBtn.IsEnabled = false;
                    upgradeBtn.Content = "Sending...";
                    try
                    {
                        var res = await _friends.RequestTrustUpgradeAsync(f.FriendCode);
                        if (res.Success)
                        {
                            ShowStageToast("⭐ TRUST REQUEST SENT!", $"Requested trust upgrade from {f.Username}. When they accept, 1-click sync is enabled!", "#22C55E");
                            AudioWaveformAndSfxService.PlayStarPowerChime();
                            RefreshFriendsList();
                        }
                        else
                        {
                            ShowStageToast("❌ FAILED", res.Message, "#EF4444");
                            AudioWaveformAndSfxService.PlayNoteMissClunk();
                        }
                    }
                    finally
                    {
                        upgradeBtn.IsEnabled = true;
                        upgradeBtn.Content = "⭐ Request Trust Upgrade";
                    }
                };
                right.Children.Add(upgradeBtn);
            }

            if (!isOnline || f.IsTrusted)
            {
                var catBtn = new System.Windows.Controls.Button
                {
                    Content = "📀 Catalog",
                    Style = (Style)FindResource("OutlineButton"),
                    Padding = new Thickness(11, 6, 11, 6),
                    Margin = new Thickness(0, 0, 8, 0),
                    ToolTip = $"Browse {f.Username}'s synced song list (works even while offline) & queue missing downloads"
                };
                catBtn.Click += async (_, _) => await OpenOfflineFriendCatalogInP2pAsync(f.FriendCode, f.Username);
                right.Children.Add(catBtn);
            }

            var delBtn = new System.Windows.Controls.Button { Content = "Unfriend", Style = (Style)FindResource("DangerButton") };
            delBtn.Click += async (_, _) =>
            {
                delBtn.IsEnabled = false;
                delBtn.Content = "Removing...";
                try
                {
                    await _friends.RemoveFriendAsync(f.FriendCode);
                    RefreshFriendsList();
                    RefreshTrustedFriendDropdown();
                }
                finally
                {
                    delBtn.IsEnabled = true;
                    delBtn.Content = "Unfriend";
                }
            };
            right.Children.Add(delBtn);
            Grid.SetColumn(right, 2);
            grid.Children.Add(right);

            card.Child = grid;
            FriendsListPanel.Children.Add(card);
        }
    }

    // ==================== PAGE 5: P2P SYNC, TRUSTED QUICK-SELECT & TEMPORARY SESSION ====================
    private List<FriendEntry> _trustedDropdownEntries = new();

    private bool _refreshingDropdown;
    private void RefreshTrustedFriendDropdown()
    {
        _refreshingDropdown = true;
        _trustedDropdownEntries = _friends.Friends.Where(f => f.IsTrusted).ToList();
        TrustedFriendQuickCombo.Items.Clear();
        TrustedFriendQuickCombo.Items.Add("-- Select Trusted Friend --");
        foreach (var f in _trustedDropdownEntries)
        {
            var addrHint = string.IsNullOrWhiteSpace(f.LastAddress) ? "No IP saved yet" : f.LastAddress;
            TrustedFriendQuickCombo.Items.Add($"{f.Username} ({addrHint})");
        }
        TrustedFriendQuickCombo.SelectedIndex = _trustedDropdownEntries.FindIndex(f =>
            f.FriendCode.Equals(_lastPeerFriendCode, StringComparison.OrdinalIgnoreCase)) + 1;
        _refreshingDropdown = false;
        _ = RenderLobbyFriendsListAsync();
    }

    private void RefreshLobbyFriendsBtn_Click(object sender, RoutedEventArgs e)
    {
        RefreshTrustedFriendDropdown();
        ShowStageToast("🔄 PRESENCE UPDATED", "Checked friends online status.", "#38BDF8");
    }

    private async Task RenderLobbyFriendsListAsync()
    {
        LobbyFriendsContainer.Children.Clear();
        var friends = _friends.Friends.ToList();

        if (friends.Count == 0)
        {
            var emptyCard = new Border
            {
                Background = (WpfBrush)FindResource("BgCard"),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(14),
                Margin = new Thickness(0, 4, 0, 4)
            };
            var emptyStack = new StackPanel();
            emptyStack.Children.Add(new TextBlock
            {
                Text = "No friends added to your circle yet.",
                FontWeight = FontWeights.SemiBold,
                FontSize = 13.5,
                Foreground = (WpfBrush)FindResource("TextPrimary")
            });
            emptyStack.Children.Add(new TextBlock
            {
                Text = "Go to 'Friends & Trust' on the left menu to enter your friend's code (or share yours) for 1-click play!",
                FontSize = 12,
                Foreground = (WpfBrush)FindResource("TextMuted"),
                Margin = new Thickness(0, 4, 0, 0)
            });
            emptyCard.Child = emptyStack;
            LobbyFriendsContainer.Children.Add(emptyCard);
            return;
        }

        foreach (var friend in friends)
        {
            var card = new Border
            {
                Background = (WpfBrush)FindResource("BgCard"),
                BorderBrush = (WpfBrush)FindResource("BorderSubtle"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(14, 12, 14, 12),
                Margin = new Thickness(0, 0, 0, 8)
            };

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            var header = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
            header.Children.Add(new TextBlock
            {
                Text = $"🎸 {friend.Username}",
                FontSize = 15,
                FontWeight = FontWeights.Bold,
                Foreground = (WpfBrush)FindResource("TextPrimary"),
                VerticalAlignment = VerticalAlignment.Center
            });

            // Live status badge
            bool isOnline = friend.IsOnlineNow && friend.ActivityStatus != "Offline";
            bool hasValidAddress = !string.IsNullOrWhiteSpace(friend.LastAddress) && !friend.LastAddress.Contains("169.254.");
            var statusBorder = new Border
            {
                Background = new SolidColorBrush(isOnline ? (hasValidAddress ? WpfColor.FromRgb(6, 78, 59) : WpfColor.FromRgb(15, 76, 129)) : WpfColor.FromRgb(40, 40, 50)),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(7, 2, 7, 2),
                Margin = new Thickness(10, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            statusBorder.Child = new TextBlock
            {
                Text = !isOnline ? FormatRelativeOffline(friend.LastSeenUtc) : (friend.ActivityStatus == "Playing GH3" ? "🎸 Playing GH3" : (hasValidAddress ? "🟢 In Lobby" : "🟢 Online")),
                FontSize = 11,
                FontWeight = FontWeights.Bold,
                Foreground = new SolidColorBrush(isOnline ? WpfColor.FromRgb(110, 231, 183) : WpfColor.FromRgb(156, 163, 175))
            };
            header.Children.Add(statusBorder);
            info.Children.Add(header);

            info.Children.Add(new TextBlock
            {
                Text = $"Friend Code: {friend.FriendCode} • {(friend.IsTrusted ? "⭐ Trusted friend • Sync or keep" : "Regular friend • Temporary sync")}",
                FontSize = 11.5,
                Foreground = (WpfBrush)FindResource("TextMuted"),
                Margin = new Thickness(0, 3, 0, 0)
            });

            var actions = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

            // 🎸 Ask to Rock Out button directly in Lobby Card (visible for active trusted friends)
            if (isOnline)
            {
                var rockOutBtn = new System.Windows.Controls.Button
                {
                    Content = "🎸 Ask to Rock Out",
                    Style = (Style)FindResource("FlameButton"),
                    Padding = new Thickness(12, 7, 12, 7),
                    Margin = new Thickness(0, 0, 8, 0),
                    ToolTip = $"Send real-time invite: '{AppConfig.Current.Username} wants to ROCK OUT with you!'"
                };
                rockOutBtn.Click += async (_, _) =>
                {
                    rockOutBtn.IsEnabled = false;
                    rockOutBtn.Content = "Inviting...";
                    try
                    {
                        await SendAskToPlayTogetherInviteAsync(friend.FriendCode, friend.Username, friend.LastAddress);
                    }
                    finally
                    {
                        rockOutBtn.IsEnabled = true;
                        rockOutBtn.Content = "🎸 Ask to Rock Out";
                    }
                };
                actions.Children.Add(rockOutBtn);
            }

            var syncBtn = new System.Windows.Controls.Button
            {
                Content = "⚡ Compare & Sync Songs",
                Style = (Style)FindResource("FlameButton"),
                Padding = new Thickness(14, 7, 14, 7),
                Margin = new Thickness(0, 0, 8, 0)
            };

            syncBtn.Click += async (_, _) =>
            {
                syncBtn.IsEnabled = false;
                syncBtn.Content = "📡 Racing paths...";
                try
                {
                    var (targetAddress, latencyMs, transport) = await _friends.RaceBestEndpointAsync(friend.FriendCode, friend.LastAddress, friend.Endpoints);
                    if (string.IsNullOrWhiteSpace(targetAddress) && FriendService.SignalingRelay != null)
                    {
                        var (found, _, liveAddr, _, eps, _) = await FriendService.SignalingRelay.ResolvePeerWithEndpointsAsync(friend.FriendCode);
                        if (found)
                        {
                            (targetAddress, latencyMs, transport) = await _friends.RaceBestEndpointAsync(friend.FriendCode, liveAddr, eps);
                        }
                    }

                    if (string.IsNullOrWhiteSpace(targetAddress) || targetAddress.Contains("169.254."))
                    {
                        ShowStageToast("📡 WAITING FOR PEER", $"Could not reach {friend.Username} across LAN/Mesh/Relay yet. Ask them to open GH3-Sync!", "#F59E0B");
                        return;
                    }

                    _lastPeerFriendCode = friend.FriendCode;
                    PeerAddressBox.Text = targetAddress;
                    string secretToUse = !string.IsNullOrWhiteSpace(friend.TrustToken) ? friend.TrustToken : "";
                    if (string.IsNullOrWhiteSpace(secretToUse) && !string.IsNullOrWhiteSpace(friend.FriendCode))
                    {
                        secretToUse = FriendService.DeriveSharedSecret(AppConfig.Current.FriendCode, friend.FriendCode);
                    }
                    if (!string.IsNullOrWhiteSpace(secretToUse))
                        PeerPinBox.Text = secretToUse;

                    ShowStageToast("🎸 CONNECTING TO LOBBY", $"Connected to {friend.Username} via {transport} ({latencyMs}ms)...", "#22C55E");
                    await RunComparisonAsync(incoming: false);
                }
                catch (Exception ex)
                {
                    _logger.LogWarn($"[P2P] Could not open comparison: {ex.Message}");
                    ShowStageToast("Compare failed", "Check your friend's status and retry.", "#F59E0B");
                }
                finally
                {
                    syncBtn.IsEnabled = true;
                    syncBtn.Content = "⚡ Compare & Sync Songs";
                }
            };

            actions.Children.Add(syncBtn);

            Grid.SetColumn(info, 0);
            Grid.SetColumn(actions, 1);
            grid.Children.Add(info);
            grid.Children.Add(actions);

            card.Child = grid;
            LobbyFriendsContainer.Children.Add(card);
        }
    }

    private async void TrustedFriendQuickCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_refreshingDropdown) return;
        int idx = TrustedFriendQuickCombo.SelectedIndex - 1;
        if (idx < 0 || idx >= _trustedDropdownEntries.Count) return;
        var friend = _trustedDropdownEntries[idx];
        _lastPeerFriendCode = friend.FriendCode;
        SelectReadyPeer();

        var addr = (friend.LastAddress ?? "").Trim();
        // If address is missing, link-local, or private VPN (100.x.x.x), or if Signaling Relay is active:
        if (string.IsNullOrWhiteSpace(addr) || addr.Contains("169.254.") || addr.Contains("://100.") || FriendService.SignalingRelay != null)
        {
            if (FriendService.SignalingRelay != null)
            {
                var (found, _, liveAddr, _) = await FriendService.SignalingRelay.ResolvePeerAsync(friend.FriendCode);
                if (_lastPeerFriendCode != friend.FriendCode) return;
                if (found && !string.IsNullOrWhiteSpace(liveAddr))
                {
                    addr = liveAddr;
                    friend.LastAddress = liveAddr;
                    AppConfig.Save();
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(addr) && !addr.Contains("169.254."))
        {
            PeerAddressBox.Text = addr;
        }
        else
        {
            PeerAddressBox.Text = "";
            ShowStageToast("📡 RESOLVING FRIEND...", $"Waiting for {friend.Username} to connect online.", "#38BDF8");
        }

        if (!string.IsNullOrWhiteSpace(friend.TrustToken))
            PeerPinBox.Text = friend.TrustToken;
    }

    private void RefreshTempSessionBanner()
    {
        var st = _tempSession.CurrentState;
        CustomsKeepTrusted.Visibility = LobbyKeepTrusted.Visibility = st.Songs.Any(s => _tempSession.CanKeepSong(s.SongId))
            ? Visibility.Visible : Visibility.Collapsed;
        int tempCount = st.Active ? st.Songs.Count(s => !s.Kept) : 0;
        if (st.CleanupPending)
        {
            TempSessionBanner.Visibility = CustomsTempSessionBanner.Visibility = Visibility.Visible;
            TempSessionTitle.Text = "Cleanup incomplete";
            TempSessionSubtitle.Text = CustomsTempSessionText.Text = "Close GH3 and retry End Session & Clean Up. Recovery information retained.";
        }
        else if (st.Active && tempCount > 0)
        {
            TempSessionBanner.Visibility = Visibility.Visible;
            CustomsTempSessionBanner.Visibility = Visibility.Visible;
            TempSessionTitle.Text = $"Temporary Lobby Session Active ({tempCount} temp song(s))";
            TempSessionSubtitle.Text = $"Synced from {st.PeerAddress}. Temporary songs clear when the session ends or GH3 exits. Only trusted songs can be kept.";
            CustomsTempSessionText.Text = $"Temporary Lobby Session active ({tempCount} temporary song(s) will auto-clean when GH3 exits).";
        }
        else
        {
            TempSessionBanner.Visibility = Visibility.Collapsed;
            CustomsTempSessionBanner.Visibility = Visibility.Collapsed;
        }
    }

    private void KeepAllTempSongsBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_tempSession.CurrentState.CleanupPending)
        {
            ShowStageToast("CLEANUP INCOMPLETE", "Retry cleanup before keeping songs.", "#F59E0B");
            return;
        }
        int kept = _tempSession.KeepAllSongsPermanently();
        if (kept == 0) { RefreshTempSessionBanner(); return; }
        RefreshSongsList();
        RefreshTempSessionBanner();
        if (_lastPeerManifest != null) RenderPeerLibrary();
        ShowStageToast("⭐ SONGS KEPT PERMANENTLY!", $"Promoted {kept} synced song(s) to your permanent library! They will never be auto-removed.", "#22C55E");
        AudioWaveformAndSfxService.PlayStarPowerChime();
    }

    private void EndTempSessionBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_activeDownloads.Count > 0 || _downloadQueue.AnyBusy)
        {
            ShowStageToast("Downloads active", "Finish or cancel transfers before cleanup.");
            return;
        }
        ResetReadiness();
        var (_, _, msg) = _tempSession.EndSessionAndCleanup();
        RefreshSongsList();
        RefreshTempSessionBanner();
        if (_lastPeerManifest != null) RenderPeerLibrary();
        WpfMessageBox.Show(msg, "Temporary Session", MessageBoxButton.OK,
            _tempSession.CurrentState.Active ? MessageBoxImage.Warning : MessageBoxImage.Information);
    }

    /// <summary>
    /// Challenge-Response HMAC-SHA256 P2P GET client supporting Direct HTTP(S) AND relay:// peer targets.
    /// </summary>
    private async Task<HttpResponseMessage> SendChallengeHmacGetAsync(string baseUrl, string path, string secret, TimeSpan timeout,
        HttpClient? streamingClient = null, CancellationToken cancel = default, string? queuePeer = null)
    {
        if (baseUrl.StartsWith("relay://", StringComparison.OrdinalIgnoreCase))
        {
            var relayRes = await _friends.ExecuteAuthenticatedPeerRequestAsync(
                baseUrl, HttpMethod.Get, path, _security, secret, queuePeer ?? _lastPeerFriendCode, ct: cancel);
            cancel.ThrowIfCancellationRequested();
            var msg = new HttpResponseMessage((System.Net.HttpStatusCode)relayRes.StatusCode)
            {
                Content = new ByteArrayContent(relayRes.Body)
            };
            foreach (var kv in relayRes.Headers)
                msg.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
            return msg;
        }

        using var ownedClient = streamingClient == null ?
            new HttpClient(SignalingRelayService.CreateFastIPv4Handler()) { Timeout = timeout } : null;
        var http = streamingClient ?? ownedClient!;
        var completion = streamingClient == null ? HttpCompletionOption.ResponseContentRead : HttpCompletionOption.ResponseHeadersRead;
        var fullUrl = $"{baseUrl.TrimEnd('/')}{path}";

        if (!string.IsNullOrWhiteSpace(secret))
        {
            try
            {
                using var chResp = await http.GetAsync($"{baseUrl.TrimEnd('/')}/api/auth/challenge", cancel);
                if (chResp.IsSuccessStatusCode)
                {
                    var chJson = await chResp.Content.ReadAsStringAsync();
                    using var doc = JsonDocument.Parse(chJson);
                    var nonce = doc.RootElement.TryGetProperty("nonce", out var n) ? n.GetString() ?? "" : "";
                    if (!string.IsNullOrWhiteSpace(nonce))
                    {
                        var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
                        var methodPath = $"GET {path.Split('?')[0]}";
                        var hmac = SecurityService.ComputeChallengeHmac(nonce, methodPath, ts, secret);
                        using var req = new HttpRequestMessage(HttpMethod.Get, fullUrl);
                        req.Headers.Add("X-GH3-Auth-Nonce", nonce);
                        req.Headers.Add("X-GH3-Auth-Timestamp", ts);
                        req.Headers.Add("X-GH3-Auth-Hmac", hmac);

                        var myAddr = FriendService.BestAddressProvider?.Invoke() ?? "";
                        var myCode = AppConfig.Current.FriendCode;
                        if (!string.IsNullOrWhiteSpace(myAddr) && !myAddr.Contains("169.254."))
                            req.Headers.Add("X-GH3-Sender-Address", myAddr);
                        if (!string.IsNullOrWhiteSpace(myCode))
                            req.Headers.Add("X-GH3-Sender-Code", myCode);

                        return await http.SendAsync(req, completion, cancel);
                    }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch { /* Fall through to legacy header auth if challenge endpoint unavailable */ }
        }

        using var fallbackReq = new HttpRequestMessage(HttpMethod.Get, fullUrl);
        if (!string.IsNullOrWhiteSpace(secret))
        {
            if (secret.Length > 10)
                fallbackReq.Headers.Add("X-GH3-Trust-Token", secret);
            else
                fallbackReq.Headers.Add("X-GH3-PIN", secret);
        }

        var myFallbackAddr = FriendService.BestAddressProvider?.Invoke() ?? "";
        var myFallbackCode = AppConfig.Current.FriendCode;
        if (!string.IsNullOrWhiteSpace(myFallbackAddr) && !myFallbackAddr.Contains("169.254."))
            fallbackReq.Headers.Add("X-GH3-Sender-Address", myFallbackAddr);
        if (!string.IsNullOrWhiteSpace(myFallbackCode))
            fallbackReq.Headers.Add("X-GH3-Sender-Code", myFallbackCode);

        return await http.SendAsync(fallbackReq, completion, cancel);
    }

    private void SaveBackupCodesToTxtFile(string rawCodes)
    {
        if (string.IsNullOrWhiteSpace(rawCodes))
        {
            ShowStageToast("NO BACKUP CODES", "Generate or view your backup codes first.", "#F59E0B");
            return;
        }
        var cleanUser = string.IsNullOrWhiteSpace(AppConfig.Current.Username) ? "Player" : string.Concat(AppConfig.Current.Username.Where(c => char.IsLetterOrDigit(c) || c == '-' || c == '_'));
        var sfd = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Save GH3-Sync Backup Recovery Codes",
            Filter = "Text File (*.txt)|*.txt",
            FileName = $"GH3-Sync-Backup-Codes-{cleanUser}.txt"
        };
        if (sfd.ShowDialog() == true)
        {
            var content =
                $"GH3-Sync Account Backup Recovery Codes\r\n" +
                $"======================================\r\n" +
                $"Stage Name : {AppConfig.Current.Username}\r\n" +
                $"Friend Code: {AppConfig.Current.FriendCode}\r\n" +
                $"Saved At   : {DateTime.Now:yyyy-MM-dd HH:mm:ss}\r\n\r\n" +
                $"Keep these codes in a safe place. Each code can recover your account on a new PC:\r\n\r\n" +
                $"{rawCodes.Trim()}\r\n";
            File.WriteAllText(sfd.FileName, content);
            ShowStageToast("💾 BACKUP CODES SAVED", $"Saved to {Path.GetFileName(sfd.FileName)}", "#22C55E");
        }
    }

    private static (DockPanel Row, Func<string> GetText, System.Windows.Controls.PasswordBox PwBox, System.Windows.Controls.TextBox PlainBox) BuildRevealablePasswordRow(Action onChanged)
    {
        var dock = new DockPanel();
        var toggleBtn = new System.Windows.Controls.Button
        {
            Content = "👁",
            Width = 36,
            Margin = new Thickness(6, 0, 0, 0),
            Padding = new Thickness(0, 4, 0, 4),
            ToolTip = "Show / Hide Password",
            Cursor = System.Windows.Input.Cursors.Hand,
            Background = new SolidColorBrush(WpfColor.FromRgb(27, 32, 48)),
            Foreground = new SolidColorBrush(WpfColor.FromRgb(226, 232, 240)),
            BorderBrush = new SolidColorBrush(WpfColor.FromRgb(51, 65, 85)),
            BorderThickness = new Thickness(1)
        };
        DockPanel.SetDock(toggleBtn, Dock.Right);
        dock.Children.Add(toggleBtn);

        var grid = new Grid();
        var pwBox = new System.Windows.Controls.PasswordBox();
        var plainBox = new System.Windows.Controls.TextBox { Visibility = Visibility.Collapsed };
        grid.Children.Add(pwBox);
        grid.Children.Add(plainBox);
        dock.Children.Add(grid);

        bool syncing = false;
        pwBox.PasswordChanged += (_, _) =>
        {
            if (syncing) return;
            syncing = true;
            plainBox.Text = pwBox.Password;
            syncing = false;
            onChanged();
        };
        plainBox.TextChanged += (_, _) =>
        {
            if (syncing) return;
            syncing = true;
            pwBox.Password = plainBox.Text;
            syncing = false;
            onChanged();
        };
        toggleBtn.Click += (_, _) =>
        {
            bool showingPlain = plainBox.Visibility == Visibility.Visible;
            if (showingPlain)
            {
                pwBox.Password = plainBox.Text;
                plainBox.Visibility = Visibility.Collapsed;
                pwBox.Visibility = Visibility.Visible;
                toggleBtn.Content = "👁";
            }
            else
            {
                plainBox.Text = pwBox.Password;
                pwBox.Visibility = Visibility.Collapsed;
                plainBox.Visibility = Visibility.Visible;
                toggleBtn.Content = "🙈";
            }
        };

        return (dock, () => plainBox.Visibility == Visibility.Visible ? plainBox.Text : pwBox.Password, pwBox, plainBox);
    }

    private static StackPanel BuildRequiredFieldHeader(string labelText, out TextBlock errStar)
    {
        var sp = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };
        sp.Children.Add(new TextBlock { Text = labelText, FontSize = 12, Foreground = new SolidColorBrush(WpfColor.FromRgb(203, 213, 225)) });
        errStar = new TextBlock { Text = " *", FontSize = 12, FontWeight = FontWeights.Bold, Foreground = new SolidColorBrush(WpfColor.FromRgb(239, 68, 68)), Visibility = Visibility.Collapsed };
        sp.Children.Add(errStar);
        return sp;
    }

    private Action? _activeSupportRefreshCallback;

    private void ApplyGlobalAnnouncement(string text)
    {
        if (GlobalBroadcastBanner == null || GlobalBroadcastText == null) return;
        if (string.IsNullOrWhiteSpace(text))
        {
            GlobalBroadcastBanner.Visibility = Visibility.Collapsed;
            GlobalBroadcastText.Text = "";
        }
        else
        {
            GlobalBroadcastText.Text = text.Trim();
            GlobalBroadcastBanner.Visibility = Visibility.Visible;
        }
    }

    private void DismissGlobalBroadcast_Click(object sender, RoutedEventArgs e)
    {
        if (GlobalBroadcastBanner != null) GlobalBroadcastBanner.Visibility = Visibility.Collapsed;
    }

    private void OpenSupportBtn_Click(object sender, RoutedEventArgs e) => OpenSupportAndFeedbackDialog(false);

    private void OpenSupportAndFeedbackDialog(bool lockedOutMode = false, string? prefillUser = null, Action<string>? onApplyRstFromChat = null)
    {
        var dlg = new Window
        {
            Title = "Feedback & Live Support Chat",
            Width = 560,
            Height = 620,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            ResizeMode = ResizeMode.NoResize,
            Background = GetFrozenBrush("#0D111A"),
            Foreground = System.Windows.Media.Brushes.White
        };

        var grid = new Grid { Margin = new Thickness(18) };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // Top metadata row (Category + Page + optional Stage Name/Email when locked out)
        var topStack = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
        var metaRow = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        metaRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        metaRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        metaRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var catCombo = new System.Windows.Controls.ComboBox();
        catCombo.Items.Add("Bug / Not Working");
        catCombo.Items.Add("Account Recovery");
        catCombo.Items.Add("Feature Request");
        catCombo.Items.Add("General Help");
        catCombo.SelectedIndex = lockedOutMode ? 1 : 0;
        Grid.SetColumn(catCombo, 0);

        var pageCombo = new System.Windows.Controls.ComboBox();
        foreach (var pg in new[] { "My Customs", "Song Creator", "Friends", "P2P Sync", "Import & Convert", "Career Saves", "Account / Sign In", "Settings" })
            pageCombo.Items.Add(pg);
        pageCombo.SelectedIndex = lockedOutMode ? 6 : 0;
        Grid.SetColumn(pageCombo, 2);

        metaRow.Children.Add(catCombo);
        metaRow.Children.Add(pageCombo);
        topStack.Children.Add(metaRow);

        var userBox = new System.Windows.Controls.TextBox
        {
            Text = !string.IsNullOrWhiteSpace(prefillUser) ? prefillUser : (AppConfig.Current.HasClaimedStageName ? AppConfig.Current.Username : ""),
            Margin = new Thickness(0, 0, 0, 6)
        };
        var emailBox = new System.Windows.Controls.TextBox
        {
            Text = AppConfig.Current.Email ?? "",
            Margin = new Thickness(0, 0, 0, 4)
        };
        if (lockedOutMode || !AppConfig.Current.HasClaimedStageName)
        {
            var idRow = new Grid();
            idRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            idRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
            idRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var uStack = new StackPanel();
            uStack.Children.Add(new TextBlock { Text = "Stage Name", FontSize = 11, Foreground = GetFrozenBrush("#94A3B8"), Margin = new Thickness(0, 0, 0, 2) });
            uStack.Children.Add(userBox);
            Grid.SetColumn(uStack, 0);
            var eStack = new StackPanel();
            eStack.Children.Add(new TextBlock { Text = "Email on File (for verification)", FontSize = 11, Foreground = GetFrozenBrush("#94A3B8"), Margin = new Thickness(0, 0, 0, 2) });
            eStack.Children.Add(emailBox);
            Grid.SetColumn(eStack, 2);
            idRow.Children.Add(uStack);
            idRow.Children.Add(eStack);
            topStack.Children.Add(idRow);
        }

        Grid.SetRow(topStack, 0);
        grid.Children.Add(topStack);

        // Middle: Live chat thread history
        var chatBorder = new Border
        {
            Background = GetFrozenBrush("#090D16"),
            BorderBrush = GetFrozenBrush("#1E293B"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10),
            Margin = new Thickness(0, 0, 0, 10)
        };
        var chatScroll = new System.Windows.Controls.ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var chatPanel = new StackPanel();
        chatScroll.Content = chatPanel;
        chatBorder.Child = chatScroll;
        Grid.SetRow(chatBorder, 1);
        grid.Children.Add(chatBorder);

        // Bottom: Message box + Refresh + Send
        var bottomStack = new StackPanel();
        var msgInput = new System.Windows.Controls.TextBox
        {
            Height = 64,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Margin = new Thickness(0, 0, 0, 8)
        };
        bottomStack.Children.Add(msgInput);

        var btnDock = new DockPanel();
        var statusTxt = new TextBlock { Text = "", FontSize = 11.5, Foreground = GetFrozenBrush("#94A3B8"), VerticalAlignment = VerticalAlignment.Center };
        var btnRow = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
        var refreshBtn = new System.Windows.Controls.Button { Content = "↻ Refresh", Style = (Style)FindResource("OutlineButton"), Padding = new Thickness(10, 6, 10, 6), Margin = new Thickness(0, 0, 8, 0) };
        var sendBtn = new System.Windows.Controls.Button { Content = "📤 Send", Style = (Style)FindResource("FlameButton"), Padding = new Thickness(16, 6, 16, 6) };
        btnRow.Children.Add(refreshBtn);
        btnRow.Children.Add(sendBtn);
        DockPanel.SetDock(btnRow, Dock.Right);
        btnDock.Children.Add(btnRow);
        btnDock.Children.Add(statusTxt);
        bottomStack.Children.Add(btnDock);
        Grid.SetRow(bottomStack, 2);
        grid.Children.Add(bottomStack);

        async Task LoadThreadAsync()
        {
            if (FriendService.SignalingRelay == null) return;
            var (ok, st, msgs) = await FriendService.SignalingRelay.FetchSupportThreadAsync();
            if (!ok) return;
            chatPanel.Children.Clear();
            if (msgs.Count == 0)
            {
                chatPanel.Children.Add(new TextBlock
                {
                    Text = lockedOutMode
                        ? "Describe your issue below to open a private chat with GH3-Sync Admin."
                        : "Send a bug report, feedback, or message to GH3-Sync Admin.",
                    FontSize = 12,
                    Foreground = GetFrozenBrush("#64748B"),
                    TextWrapping = TextWrapping.Wrap
                });
            }
            foreach (var m in msgs)
            {
                bool isAdmin = m.SenderRole.Equals("admin", StringComparison.OrdinalIgnoreCase);
                var bubble = new Border
                {
                    Background = GetFrozenBrush(isAdmin ? "#0F223A" : "#1B2232"),
                    BorderBrush = GetFrozenBrush(isAdmin ? "#38BDF8" : "#334155"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(10, 7, 10, 7),
                    Margin = new Thickness(isAdmin ? 0 : 28, 0, isAdmin ? 28 : 0, 8)
                };
                var bs = new StackPanel();
                var dtStr = m.CreatedAt > 0 ? DateTimeOffset.FromUnixTimeSeconds(m.CreatedAt).ToLocalTime().ToString("g") : "";
                bs.Children.Add(new TextBlock
                {
                    Text = $"{(isAdmin ? "🛡️ GH3-Sync Admin" : m.SenderName)}  •  {dtStr}",
                    FontSize = 10.5,
                    FontWeight = FontWeights.Bold,
                    Foreground = GetFrozenBrush(isAdmin ? "#7DD3FC" : "#FDBA74"),
                    Margin = new Thickness(0, 0, 0, 3)
                });
                bs.Children.Add(new TextBlock
                {
                    Text = m.Message,
                    FontSize = 12.5,
                    Foreground = System.Windows.Media.Brushes.White,
                    TextWrapping = TextWrapping.Wrap
                });
                if (!string.IsNullOrWhiteSpace(m.RstCode))
                {
                    var applyBtn = new System.Windows.Controls.Button
                    {
                        Content = $"🎫 Apply Reset Code ({m.RstCode})",
                        Style = (Style)FindResource("GreenButton"),
                        Padding = new Thickness(10, 4, 10, 4),
                        Margin = new Thickness(0, 6, 0, 0),
                        HorizontalAlignment = System.Windows.HorizontalAlignment.Left
                    };
                    applyBtn.Click += (_, _) =>
                    {
                        System.Windows.Clipboard.SetText(m.RstCode);
                        onApplyRstFromChat?.Invoke(m.RstCode);
                        dlg.Close();
                    };
                    bs.Children.Add(applyBtn);
                }
                bubble.Child = bs;
                chatPanel.Children.Add(bubble);
            }
            chatScroll.ScrollToEnd();
            if (!string.IsNullOrWhiteSpace(st)) statusTxt.Text = $"Ticket Status: {st}";
        }

        _activeSupportRefreshCallback = () => _ = LoadThreadAsync();
        dlg.Closed += (_, _) => _activeSupportRefreshCallback = null;

        refreshBtn.Click += async (_, _) => await LoadThreadAsync();
        sendBtn.Click += async (_, _) =>
        {
            if (FriendService.SignalingRelay == null) return;
            var txt = msgInput.Text.Trim();
            if (string.IsNullOrWhiteSpace(txt)) return;
            sendBtn.IsEnabled = false;
            var (ok, resMsg) = await FriendService.SignalingRelay.SendSupportMessageAsync(
                catCombo.SelectedItem?.ToString() ?? "Support",
                pageCombo.SelectedItem?.ToString() ?? "General",
                txt,
                userBox.Text.Trim(),
                emailBox.Text.Trim(),
                _gh3.VerifyGamePath(_gh3.GamePath).IsBetterGh3);
            sendBtn.IsEnabled = true;
            statusTxt.Text = resMsg;
            statusTxt.Foreground = GetFrozenBrush(ok ? "#22C55E" : "#EF4444");
            if (ok)
            {
                msgInput.Text = "";
                await LoadThreadAsync();
            }
        };

        // Light poll every 8s while open in case locked-out user has no WS
        var pollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
        pollTimer.Tick += async (_, _) => await LoadThreadAsync();
        dlg.Closed += (_, _) => pollTimer.Stop();
        pollTimer.Start();

        _ = LoadThreadAsync();
        dlg.Content = grid;
        EnableDialogPad(dlg);
        dlg.ShowDialog();
    }

    private void OpenAccountClaimBtn_Click(object sender, RoutedEventArgs e) => OpenAccountClaimOrRecoveryDialog(0);
    private void OpenAccountSignUpBtn_Click(object sender, RoutedEventArgs e) => OpenAccountClaimOrRecoveryDialog(0);
    private void OpenAccountSignInBtn_Click(object sender, RoutedEventArgs e) => OpenAccountClaimOrRecoveryDialog(1);
    private void OpenAccountRecoverBtn_Click(object sender, RoutedEventArgs e) => OpenAccountClaimOrRecoveryDialog(1);

    private void ShowPostSignupBackupCodesDialog(string stageName, IEnumerable<string> codes)
    {
        var codeList = codes.Where(c => !string.IsNullOrWhiteSpace(c)).ToList();
        if (codeList.Count == 0) return;

        var dlg = new Window
        {
            Title = "Save Your Single-Use Backup Codes",
            Width = 480,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            ResizeMode = ResizeMode.NoResize,
            Background = GetFrozenBrush("#0D111A"),
            Foreground = System.Windows.Media.Brushes.White
        };

        var root = new StackPanel { Margin = new Thickness(20) };
        root.Children.Add(new TextBlock
        {
            Text = $"🛡️ Welcome, {stageName}!",
            FontSize = 17,
            FontWeight = FontWeights.Bold,
            Foreground = GetFrozenBrush("#7DD3FC"),
            Margin = new Thickness(0, 0, 0, 4)
        });
        root.Children.Add(new TextBlock
        {
            Text = "Save these 5 single-use Backup Codes now. Each code can only be used once to recover your Stage Name or reset your Password.",
            FontSize = 12,
            Foreground = GetFrozenBrush("#CBD5E1"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12)
        });

        var box = new System.Windows.Controls.TextBox
        {
            Text = string.Join(Environment.NewLine, codeList),
            IsReadOnly = true,
            Height = 112,
            AcceptsReturn = true,
            FontFamily = new System.Windows.Media.FontFamily("Consolas"),
            FontSize = 13,
            FontWeight = FontWeights.Bold,
            Foreground = GetFrozenBrush("#7DD3FC"),
            Margin = new Thickness(0, 0, 0, 10)
        };
        root.Children.Add(box);

        var statusLbl = new TextBlock { Text = "", FontSize = 11.5, Foreground = GetFrozenBrush("#22C55E"), Margin = new Thickness(0, 0, 0, 10), Visibility = Visibility.Collapsed };
        root.Children.Add(statusLbl);

        var btnRow = new DockPanel();
        var doneBtn = new System.Windows.Controls.Button { Content = "✓ Done", Style = (Style)FindResource("GreenButton"), Padding = new Thickness(16, 7, 16, 7) };
        DockPanel.SetDock(doneBtn, Dock.Right);
        btnRow.Children.Add(doneBtn);

        var leftBtns = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
        var copyBtn = new System.Windows.Controls.Button { Content = "📋 Copy All", Style = (Style)FindResource("OutlineButton"), Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(0, 0, 8, 0) };
        var saveTxtBtn = new System.Windows.Controls.Button { Content = "💾 Save .txt", Style = (Style)FindResource("FlameButton"), Padding = new Thickness(12, 6, 12, 6) };
        leftBtns.Children.Add(copyBtn);
        leftBtns.Children.Add(saveTxtBtn);
        btnRow.Children.Add(leftBtns);
        root.Children.Add(btnRow);

        copyBtn.Click += (_, _) =>
        {
            System.Windows.Clipboard.SetText(box.Text);
            statusLbl.Text = "✓ Backup Codes copied to clipboard.";
            statusLbl.Visibility = Visibility.Visible;
        };
        saveTxtBtn.Click += (_, _) =>
        {
            SaveBackupCodesToTxtFile(box.Text);
            statusLbl.Text = "✓ Backup Codes saved.";
            statusLbl.Visibility = Visibility.Visible;
        };
        doneBtn.Click += (_, _) => dlg.Close();

        dlg.Content = root;
        EnableDialogPad(dlg);
        dlg.ShowDialog();
    }

    private void OpenAccountClaimOrRecoveryDialog(int initialTab = 0)
    {
        bool isLegacy = AppConfig.Current.IsLegacyUnclaimedAccount;
        var dlg = new Window
        {
            Title = isLegacy ? "Finish Account Setup & Sign In" : "GH3-Sync Account",
            Width = 520,
            MaxHeight = 720,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            ResizeMode = ResizeMode.NoResize,
            Background = GetFrozenBrush("#0D111A"),
            Foreground = System.Windows.Media.Brushes.White
        };

        var outerScroll = new System.Windows.Controls.ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var root = new StackPanel { Margin = new Thickness(18) };
        var tabHdr = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 12) };
        var claimTabBtn = new System.Windows.Controls.Button
        {
            Content = isLegacy ? "✨ Finish Account Setup" : "✨ Sign Up",
            Style = (Style)FindResource("FlameButton"),
            Padding = new Thickness(12, 6, 12, 6),
            Margin = new Thickness(0, 0, 8, 0)
        };
        var signInTabBtn = new System.Windows.Controls.Button
        {
            Content = "🔑 Sign In",
            Style = (Style)FindResource("OutlineButton"),
            Padding = new Thickness(12, 6, 12, 6)
        };
        tabHdr.Children.Add(claimTabBtn);
        tabHdr.Children.Add(signInTabBtn);
        root.Children.Add(tabHdr);

        // Helper for subtle inline Forgot links directly under input boxes
        System.Windows.Controls.Button BuildLinkButton(string text)
        {
            return new System.Windows.Controls.Button
            {
                Content = text,
                Foreground = GetFrozenBrush("#38BDF8"),
                Background = System.Windows.Media.Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(0, 2, 0, 2),
                FontSize = 11.5,
                Cursor = System.Windows.Input.Cursors.Hand,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Left
            };
        }

        // ==================== PANEL 1: SIGN UP (OR LEGACY FINISH SETUP) ====================
        var setupPanel = new StackPanel();
        if (isLegacy)
        {
            setupPanel.Children.Add(new TextBlock
            {
                Text = $"Keep your Friend Code ({AppConfig.Current.FriendCode}) and Friends by setting a Password.",
                FontSize = 12,
                Foreground = GetFrozenBrush("#94A3B8"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 10)
            });
        }

        setupPanel.Children.Add(BuildRequiredFieldHeader("Stage Name", out var nameErrStar));
        var claimNameDock = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
        var checkAvailBtn = new System.Windows.Controls.Button { Content = "Check", Style = (Style)FindResource("OutlineButton"), Margin = new Thickness(6, 0, 0, 0), Padding = new Thickness(10, 4, 10, 4) };
        DockPanel.SetDock(checkAvailBtn, Dock.Right);
        claimNameDock.Children.Add(checkAvailBtn);
        var claimNameBox = new System.Windows.Controls.TextBox
        {
            Text = (AppConfig.Current.Username.StartsWith("Player_", StringComparison.OrdinalIgnoreCase) ||
                    AppConfig.Current.Username.StartsWith("Guest_", StringComparison.OrdinalIgnoreCase) ||
                    AppConfig.Current.Username.Equals("Player", StringComparison.OrdinalIgnoreCase))
                ? "" : AppConfig.Current.Username
        };
        claimNameDock.Children.Add(claimNameBox);
        setupPanel.Children.Add(claimNameDock);

        var availLabel = new TextBlock { Text = "", FontSize = 11.5, Margin = new Thickness(0, 0, 0, 8), TextWrapping = TextWrapping.Wrap };
        setupPanel.Children.Add(availLabel);

        TextBlock setupMatchLabel = null!;
        Func<string> getSetupPw1 = null!;
        Func<string> getSetupPw2 = null!;
        void ValidateSetupMatch()
        {
            if (setupMatchLabel == null || getSetupPw1 == null || getSetupPw2 == null) return;
            var a = getSetupPw1();
            var b = getSetupPw2();
            if (string.IsNullOrEmpty(b))
            {
                setupMatchLabel.Visibility = Visibility.Collapsed;
                return;
            }
            setupMatchLabel.Visibility = Visibility.Visible;
            setupMatchLabel.Text = a == b ? "✓ Passwords match" : "✗ Passwords do not match";
            setupMatchLabel.Foreground = GetFrozenBrush(a == b ? "#22C55E" : "#EF4444");
        }

        setupPanel.Children.Add(BuildRequiredFieldHeader("Password (4+ characters)", out var pwErrStar));
        var (pw1Row, pw1Getter, _, _) = BuildRevealablePasswordRow(ValidateSetupMatch);
        getSetupPw1 = pw1Getter;
        pw1Row.Margin = new Thickness(0, 0, 0, 8);
        setupPanel.Children.Add(pw1Row);

        setupPanel.Children.Add(BuildRequiredFieldHeader("Confirm Password", out var pwConfirmErrStar));
        var (pw2Row, pw2Getter, _, _) = BuildRevealablePasswordRow(ValidateSetupMatch);
        getSetupPw2 = pw2Getter;
        pw2Row.Margin = new Thickness(0, 0, 0, 2);
        setupPanel.Children.Add(pw2Row);
        setupMatchLabel = new TextBlock { Text = "", FontSize = 11.5, Margin = new Thickness(0, 2, 0, 10), Visibility = Visibility.Collapsed };
        setupPanel.Children.Add(setupMatchLabel);

        setupPanel.Children.Add(new TextBlock { Text = "Email (Optional — Recommended for Password Reset)", FontSize = 12, Foreground = GetFrozenBrush("#CBD5E1"), Margin = new Thickness(0, 0, 0, 4) });
        var claimEmailBox = new System.Windows.Controls.TextBox
        {
            Text = AppConfig.Current.Email ?? "",
            Margin = new Thickness(0, 0, 0, 10)
        };
        setupPanel.Children.Add(claimEmailBox);

        var secExp = new Expander
        {
            Header = "Security Questions (Optional — for password recovery)",
            Foreground = GetFrozenBrush("#CBD5E1"),
            FontSize = 12,
            Margin = new Thickness(0, 0, 0, 10)
        };
        var secPanel = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        secPanel.Children.Add(new TextBlock { Text = "Question 1", FontSize = 11.5, Foreground = GetFrozenBrush("#94A3B8"), Margin = new Thickness(0, 0, 0, 3) });
        var sq1Box = new System.Windows.Controls.TextBox { Text = string.IsNullOrWhiteSpace(AppConfig.Current.SecurityQuestion1) ? "What was your first Guitar Hero game?" : AppConfig.Current.SecurityQuestion1, Margin = new Thickness(0, 0, 0, 4) };
        secPanel.Children.Add(sq1Box);
        secPanel.Children.Add(new TextBlock { Text = "Answer 1", FontSize = 11.5, Foreground = GetFrozenBrush("#94A3B8"), Margin = new Thickness(0, 0, 0, 3) });
        var sa1Box = new System.Windows.Controls.TextBox { Margin = new Thickness(0, 0, 0, 8) };
        secPanel.Children.Add(sa1Box);
        secPanel.Children.Add(new TextBlock { Text = "Question 2 (Optional)", FontSize = 11.5, Foreground = GetFrozenBrush("#94A3B8"), Margin = new Thickness(0, 0, 0, 3) });
        var sq2Box = new System.Windows.Controls.TextBox { Text = AppConfig.Current.SecurityQuestion2 ?? "", Margin = new Thickness(0, 0, 0, 4) };
        secPanel.Children.Add(sq2Box);
        secPanel.Children.Add(new TextBlock { Text = "Answer 2", FontSize = 11.5, Foreground = GetFrozenBrush("#94A3B8"), Margin = new Thickness(0, 0, 0, 3) });
        var sa2Box = new System.Windows.Controls.TextBox();
        secPanel.Children.Add(sa2Box);
        secExp.Content = secPanel;
        setupPanel.Children.Add(secExp);

        var saveClaimBtn = new System.Windows.Controls.Button
        {
            Content = isLegacy ? "✨ Finish Account Setup" : "✨ Sign Up",
            Style = (Style)FindResource("FlameButton"),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
            Padding = new Thickness(16, 7, 16, 7)
        };
        setupPanel.Children.Add(saveClaimBtn);

        checkAvailBtn.Click += async (_, _) =>
        {
            if (FriendService.SignalingRelay == null) return;
            var (ok, avail, _) = await FriendService.SignalingRelay.CheckUsernameAvailabilityAsync(claimNameBox.Text);
            if (!ok) { availLabel.Text = "Enter at least 2 characters."; availLabel.Foreground = GetFrozenBrush("#F59E0B"); nameErrStar.Visibility = Visibility.Visible; return; }
            nameErrStar.Visibility = avail ? Visibility.Collapsed : Visibility.Visible;
            availLabel.Text = avail ? "✓ Stage Name available" : "✗ Stage Name already taken";
            availLabel.Foreground = GetFrozenBrush(avail ? "#22C55E" : "#EF4444");
        };

        saveClaimBtn.Click += async (_, _) =>
        {
            if (FriendService.SignalingRelay == null) return;
            string sName = claimNameBox.Text.Trim();
            string p1 = getSetupPw1().Trim();
            string p2 = getSetupPw2().Trim();

            nameErrStar.Visibility = sName.Length < 2 ? Visibility.Visible : Visibility.Collapsed;
            pwErrStar.Visibility = p1.Length < 4 ? Visibility.Visible : Visibility.Collapsed;
            pwConfirmErrStar.Visibility = (p1 != p2 || p2.Length < 4) ? Visibility.Visible : Visibility.Collapsed;

            var errs = new List<string>();
            if (sName.Length < 2) errs.Add("Stage Name (2+ chars)");
            if (p1.Length < 4) errs.Add("Password (4+ chars)");
            if (p1 != p2) errs.Add("Passwords do not match");
            if (errs.Count > 0)
            {
                availLabel.Text = "✗ Check (*): " + string.Join(" • ", errs);
                availLabel.Foreground = GetFrozenBrush("#EF4444");
                return;
            }

            var generatedBackupCodes = SignalingRelayService.GenerateBackupCodes(5);
            saveClaimBtn.IsEnabled = false;
            var (ok, msg) = await FriendService.SignalingRelay.SetupOrClaimAccountAsync(
                sName, p1, generatedBackupCodes,
                sq1Box.Text, sa1Box.Text, sq2Box.Text, sa2Box.Text, claimEmailBox.Text);
            saveClaimBtn.IsEnabled = true;
            if (!ok && msg.Contains("claimed", StringComparison.OrdinalIgnoreCase)) nameErrStar.Visibility = Visibility.Visible;
            availLabel.Text = msg;
            availLabel.Foreground = GetFrozenBrush(ok ? "#22C55E" : "#EF4444");
            if (ok)
            {
                _backupCodesRevealed = false;
                if (ClaimAccountBanner != null) ClaimAccountBanner.Visibility = Visibility.Collapsed;
                RefreshAllUiState();
                dlg.Close();
                ShowPostSignupBackupCodesDialog(sName, generatedBackupCodes);
                ShowStageToast("✓ SIGNED UP", msg, "#22C55E");
            }
        };

        // ==================== PANEL 2: SIGN IN (CLEAN PASSWORD LOGIN + FORGOT LINKS) ====================
        var signInPanel = new StackPanel { Visibility = Visibility.Collapsed };
        signInPanel.Children.Add(BuildRequiredFieldHeader("Stage Name", out var signInNameStar));
        var signInNameBox = new System.Windows.Controls.TextBox { Margin = new Thickness(0, 0, 0, 2) };
        signInPanel.Children.Add(signInNameBox);
        var forgotUsernameBtn = BuildLinkButton("Forgot Username?");
        forgotUsernameBtn.Margin = new Thickness(0, 0, 0, 10);
        signInPanel.Children.Add(forgotUsernameBtn);

        signInPanel.Children.Add(BuildRequiredFieldHeader("Password", out var signInPwStar));
        var (signInPwRow, getSignInPwText, _, _) = BuildRevealablePasswordRow(() => { });
        signInPwRow.Margin = new Thickness(0, 0, 0, 2);
        signInPanel.Children.Add(signInPwRow);
        var forgotPasswordBtn = BuildLinkButton("Forgot Password?");
        forgotPasswordBtn.Margin = new Thickness(0, 0, 0, 10);
        signInPanel.Children.Add(forgotPasswordBtn);

        var signInStatus = new TextBlock { Text = "", FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) };
        signInPanel.Children.Add(signInStatus);
        var doSignInBtn = new System.Windows.Controls.Button { Content = "🔑 Sign In", Style = (Style)FindResource("BlueButton"), HorizontalAlignment = System.Windows.HorizontalAlignment.Right, Padding = new Thickness(18, 7, 18, 7) };
        signInPanel.Children.Add(doSignInBtn);

        doSignInBtn.Click += async (_, _) =>
        {
            if (FriendService.SignalingRelay == null) return;
            var u = signInNameBox.Text.Trim();
            var p = getSignInPwText().Trim();
            signInNameStar.Visibility = string.IsNullOrWhiteSpace(u) ? Visibility.Visible : Visibility.Collapsed;
            signInPwStar.Visibility = string.IsNullOrWhiteSpace(p) ? Visibility.Visible : Visibility.Collapsed;
            if (string.IsNullOrWhiteSpace(u) || string.IsNullOrWhiteSpace(p))
            {
                signInStatus.Text = "✗ Fill in required (*) fields.";
                signInStatus.Foreground = GetFrozenBrush("#EF4444");
                return;
            }
            doSignInBtn.IsEnabled = false;
            var (ok, msg, _, _, _) = await FriendService.SignalingRelay.RecoverAccountAsync(u, p);
            doSignInBtn.IsEnabled = true;
            if (!ok)
            {
                if (msg.Contains("found", StringComparison.OrdinalIgnoreCase)) signInNameStar.Visibility = Visibility.Visible;
                else signInPwStar.Visibility = Visibility.Visible;
            }
            signInStatus.Text = msg;
            signInStatus.Foreground = GetFrozenBrush(ok ? "#22C55E" : "#EF4444");
            if (ok)
            {
                RefreshAllUiState();
                ShowStageToast("🔑 SIGNED IN", msg, "#22C55E");
                dlg.Close();
            }
        };

        // ==================== PANEL 3: RECOVER USERNAME (BACKUP CODE ONLY) ====================
        var forgotUserPanel = new StackPanel { Visibility = Visibility.Collapsed };
        var backFromUserBtn = BuildLinkButton("← Back to Sign In");
        backFromUserBtn.Margin = new Thickness(0, 0, 0, 8);
        forgotUserPanel.Children.Add(backFromUserBtn);
        forgotUserPanel.Children.Add(new TextBlock { Text = "Recover Stage Name", FontSize = 15, FontWeight = FontWeights.Bold, Foreground = System.Windows.Media.Brushes.White, Margin = new Thickness(0, 0, 0, 4) });
        forgotUserPanel.Children.Add(new TextBlock { Text = "Stage Name recovery requires one single-use Backup Code (this uses that code).", FontSize = 12, Foreground = GetFrozenBrush("#94A3B8"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) });
        forgotUserPanel.Children.Add(BuildRequiredFieldHeader("Backup Code (ROCK-XXXX-XXXX-XXXX)", out var recUserCodeStar));
        var recUserCodeBox = new System.Windows.Controls.TextBox { FontFamily = new System.Windows.Media.FontFamily("Consolas"), Margin = new Thickness(0, 0, 0, 10) };
        forgotUserPanel.Children.Add(recUserCodeBox);
        var recUserStatus = new TextBlock { Text = "", FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) };
        forgotUserPanel.Children.Add(recUserStatus);
        var doRecUserBtn = new System.Windows.Controls.Button { Content = "🔍 Recover Stage Name", Style = (Style)FindResource("BlueButton"), HorizontalAlignment = System.Windows.HorizontalAlignment.Right, Padding = new Thickness(14, 7, 14, 7) };
        forgotUserPanel.Children.Add(doRecUserBtn);

        // ==================== PANEL 4: RECOVER / RESET PASSWORD (ANY METHOD) ====================
        var forgotPwPanel = new StackPanel { Visibility = Visibility.Collapsed };
        var backFromPwBtn = BuildLinkButton("← Back to Sign In");
        backFromPwBtn.Margin = new Thickness(0, 0, 0, 8);
        forgotPwPanel.Children.Add(backFromPwBtn);
        forgotPwPanel.Children.Add(new TextBlock { Text = "Reset Password", FontSize = 15, FontWeight = FontWeights.Bold, Foreground = System.Windows.Media.Brushes.White, Margin = new Thickness(0, 0, 0, 8) });

        forgotPwPanel.Children.Add(BuildRequiredFieldHeader("Stage Name", out var recPwIdStar));
        var recPwIdDock = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        var loadQuestionsBtn = new System.Windows.Controls.Button { Content = "Load Info", Style = (Style)FindResource("OutlineButton"), Margin = new Thickness(6, 0, 0, 0), Padding = new Thickness(10, 4, 10, 4) };
        DockPanel.SetDock(loadQuestionsBtn, Dock.Right);
        recPwIdDock.Children.Add(loadQuestionsBtn);
        var recPwIdBox = new System.Windows.Controls.TextBox();
        recPwIdDock.Children.Add(recPwIdBox);
        forgotPwPanel.Children.Add(recPwIdDock);

        forgotPwPanel.Children.Add(new TextBlock { Text = "Recovery Option", FontSize = 12, Foreground = GetFrozenBrush("#CBD5E1"), Margin = new Thickness(0, 0, 0, 4) });
        var methodCombo = new System.Windows.Controls.ComboBox { Margin = new Thickness(0, 0, 0, 10) };
        methodCombo.Items.Add(new ComboBoxItem { Content = "🛡️ Backup Code (Single-Use)", Tag = "backup" });
        methodCombo.Items.Add(new ComboBoxItem { Content = "📧 Email Reset Code (gh3.sync@gmail.com)", Tag = "email" });
        methodCombo.Items.Add(new ComboBoxItem { Content = "❓ Security Questions", Tag = "questions" });
        methodCombo.Items.Add(new ComboBoxItem { Content = "🎫 One-Time Reset Code (RST-...)", Tag = "reset" });
        methodCombo.SelectedIndex = 0;
        forgotPwPanel.Children.Add(methodCombo);

        var recSingleSecretPanel = new StackPanel();
        var recSecretHdr = BuildRequiredFieldHeader("Backup Code (ROCK-XXXX-XXXX-XXXX)", out var recSecretStar);
        var recSecretLabel = (TextBlock)recSecretHdr.Children[0];
        var recCodeTextBox = new System.Windows.Controls.TextBox { FontFamily = new System.Windows.Media.FontFamily("Consolas"), Margin = new Thickness(0, 0, 0, 8) };
        recSingleSecretPanel.Children.Add(recSecretHdr);
        recSingleSecretPanel.Children.Add(recCodeTextBox);
        forgotPwPanel.Children.Add(recSingleSecretPanel);

        var recQuestionsPanel = new StackPanel { Visibility = Visibility.Collapsed };
        var recQ1Hdr = BuildRequiredFieldHeader("Click 'Load Info' to load Security Question 1:", out var recA1Star);
        var recQ1Label = (TextBlock)recQ1Hdr.Children[0];
        recQ1Label.Foreground = GetFrozenBrush("#7DD3FC");
        recQ1Label.TextWrapping = TextWrapping.Wrap;
        var recA1Box = new System.Windows.Controls.TextBox { Margin = new Thickness(0, 0, 0, 8) };
        var recQ2Label = new TextBlock { Text = "Security Question 2:", FontSize = 12, Foreground = GetFrozenBrush("#7DD3FC"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 4) };
        var recA2Box = new System.Windows.Controls.TextBox { Margin = new Thickness(0, 0, 0, 8) };
        recQuestionsPanel.Children.Add(recQ1Hdr);
        recQuestionsPanel.Children.Add(recA1Box);
        recQuestionsPanel.Children.Add(recQ2Label);
        recQuestionsPanel.Children.Add(recA2Box);
        forgotPwPanel.Children.Add(recQuestionsPanel);

        TextBlock recPwMatchLabel = null!;
        Func<string> getRecNewPw1 = null!;
        Func<string> getRecNewPw2 = null!;
        void ValidateRecPwMatch()
        {
            if (recPwMatchLabel == null || getRecNewPw1 == null || getRecNewPw2 == null) return;
            var a = getRecNewPw1();
            var b = getRecNewPw2();
            if (string.IsNullOrEmpty(b)) { recPwMatchLabel.Visibility = Visibility.Collapsed; return; }
            recPwMatchLabel.Visibility = Visibility.Visible;
            recPwMatchLabel.Text = a == b ? "✓ Passwords match" : "✗ Passwords do not match";
            recPwMatchLabel.Foreground = GetFrozenBrush(a == b ? "#22C55E" : "#EF4444");
        }

        var recPwNewSection = new StackPanel();
        recPwNewSection.Children.Add(BuildRequiredFieldHeader("New Password (4+ characters)", out var recNewPwStar));
        var (recNewPwRow, rPw1Getter, _, _) = BuildRevealablePasswordRow(ValidateRecPwMatch);
        getRecNewPw1 = rPw1Getter;
        recNewPwRow.Margin = new Thickness(0, 0, 0, 8);
        recPwNewSection.Children.Add(recNewPwRow);

        recPwNewSection.Children.Add(BuildRequiredFieldHeader("Confirm New Password", out var recConfirmPwStar));
        var (recConfirmPwRow, rPw2Getter, _, _) = BuildRevealablePasswordRow(ValidateRecPwMatch);
        getRecNewPw2 = rPw2Getter;
        recConfirmPwRow.Margin = new Thickness(0, 0, 0, 2);
        recPwNewSection.Children.Add(recConfirmPwRow);
        recPwMatchLabel = new TextBlock { Text = "", FontSize = 11.5, Margin = new Thickness(0, 2, 0, 10), Visibility = Visibility.Collapsed };
        recPwNewSection.Children.Add(recPwMatchLabel);
        forgotPwPanel.Children.Add(recPwNewSection);

        var recPwStatus = new TextBlock { Text = "", FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) };
        forgotPwPanel.Children.Add(recPwStatus);
        var resetBtnDock = new DockPanel();
        var doResetPwBtn = new System.Windows.Controls.Button { Content = "🔑 Reset Password & Sign In", Style = (Style)FindResource("FlameButton"), Padding = new Thickness(14, 7, 14, 7) };
        DockPanel.SetDock(doResetPwBtn, Dock.Right);
        resetBtnDock.Children.Add(doResetPwBtn);
        var openSupportFromRecBtn = BuildLinkButton("💬 Need help? Live Support Chat");
        resetBtnDock.Children.Add(openSupportFromRecBtn);
        forgotPwPanel.Children.Add(resetBtnDock);

        methodCombo.SelectionChanged += (_, _) =>
        {
            string m = (methodCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "backup";
            recSingleSecretPanel.Visibility = m == "questions" ? Visibility.Collapsed : Visibility.Visible;
            recQuestionsPanel.Visibility = m == "questions" ? Visibility.Visible : Visibility.Collapsed;
            recPwNewSection.Visibility = m == "email" ? Visibility.Collapsed : Visibility.Visible;
            recSecretLabel.Text = m == "reset"
                ? "One-Time Reset Code (RST-XXXX-XXXX)"
                : (m == "email" ? "Email on File" : "Backup Code (ROCK-XXXX-XXXX-XXXX)");
            doResetPwBtn.Content = m == "email" ? "📧 Send Reset Email" : "🔑 Reset Password & Sign In";
            recPwIdStar.Visibility = Visibility.Collapsed;
            recSecretStar.Visibility = Visibility.Collapsed;
            recA1Star.Visibility = Visibility.Collapsed;
        };

        loadQuestionsBtn.Click += async (_, _) =>
        {
            if (FriendService.SignalingRelay == null) return;
            recPwIdStar.Visibility = string.IsNullOrWhiteSpace(recPwIdBox.Text) ? Visibility.Visible : Visibility.Collapsed;
            var info = await FriendService.SignalingRelay.FetchAccountSecurityQuestionsAsync(recPwIdBox.Text);
            if (!info.Found)
            {
                recPwIdStar.Visibility = Visibility.Visible;
                recPwStatus.Text = "✗ Account not found.";
                recPwStatus.Foreground = GetFrozenBrush("#EF4444");
                return;
            }
            recPwIdStar.Visibility = Visibility.Collapsed;
            recQ1Label.Text = string.IsNullOrWhiteSpace(info.SecQ1) ? "No Security Question 1 set." : $"Q1: {info.SecQ1}";
            recQ2Label.Text = string.IsNullOrWhiteSpace(info.SecQ2) ? "" : $"Q2: {info.SecQ2}";
            recQ2Label.Visibility = string.IsNullOrWhiteSpace(info.SecQ2) ? Visibility.Collapsed : Visibility.Visible;
            recA2Box.Visibility = string.IsNullOrWhiteSpace(info.SecQ2) ? Visibility.Collapsed : Visibility.Visible;
            recPwStatus.Text = $"✓ Loaded '{info.Username}'.";
            recPwStatus.Foreground = GetFrozenBrush("#22C55E");
        };

        doRecUserBtn.Click += async (_, _) =>
        {
            if (FriendService.SignalingRelay == null) return;
            var codeText = recUserCodeBox.Text.Trim();
            recUserCodeStar.Visibility = string.IsNullOrWhiteSpace(codeText) ? Visibility.Visible : Visibility.Collapsed;
            if (string.IsNullOrWhiteSpace(codeText))
            {
                recUserStatus.Text = "✗ Enter a Backup Code (*).";
                recUserStatus.Foreground = GetFrozenBrush("#EF4444");
                return;
            }
            doRecUserBtn.IsEnabled = false;
            var (ok, msg, recoveredName, _) = await FriendService.SignalingRelay.RecoverUsernameByBackupCodeAsync(codeText);
            doRecUserBtn.IsEnabled = true;
            if (!ok) recUserCodeStar.Visibility = Visibility.Visible;
            recUserStatus.Text = msg;
            recUserStatus.Foreground = GetFrozenBrush(ok ? "#22C55E" : "#EF4444");
            if (ok && !string.IsNullOrWhiteSpace(recoveredName))
            {
                signInNameBox.Text = recoveredName;
                recPwIdBox.Text = recoveredName;
                signInStatus.Text = $"✓ Stage Name recovered: {recoveredName}";
                signInStatus.Foreground = GetFrozenBrush("#22C55E");
            }
        };

        doResetPwBtn.Click += async (_, _) =>
        {
            if (FriendService.SignalingRelay == null) return;
            string m = (methodCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "backup";
            if (m == "email")
            {
                bool badId = string.IsNullOrWhiteSpace(recPwIdBox.Text);
                bool badEm = string.IsNullOrWhiteSpace(recCodeTextBox.Text);
                recPwIdStar.Visibility = badId ? Visibility.Visible : Visibility.Collapsed;
                recSecretStar.Visibility = badEm ? Visibility.Visible : Visibility.Collapsed;
                if (badId || badEm)
                {
                    recPwStatus.Text = "✗ Enter Stage Name and Email on file (*).";
                    recPwStatus.Foreground = GetFrozenBrush("#EF4444");
                    return;
                }
                doResetPwBtn.IsEnabled = false;
                var (emOk, emMsg) = await FriendService.SignalingRelay.RequestResetEmailAsync(recPwIdBox.Text, recCodeTextBox.Text);
                doResetPwBtn.IsEnabled = true;
                recPwStatus.Text = emMsg;
                recPwStatus.Foreground = GetFrozenBrush(emOk ? "#22C55E" : "#EF4444");
                if (emOk)
                {
                    methodCombo.SelectedIndex = 3; // Switch to RST-XXXX-XXXX entry
                    recCodeTextBox.Text = "";
                }
                return;
            }
            string s1 = m == "questions" ? recA1Box.Text.Trim() : recCodeTextBox.Text.Trim();
            string s2 = m == "questions" ? recA2Box.Text.Trim() : "";
            string np1 = getRecNewPw1().Trim();
            string np2 = getRecNewPw2().Trim();

            bool idBad = string.IsNullOrWhiteSpace(recPwIdBox.Text);
            bool secBad = string.IsNullOrWhiteSpace(s1);
            bool pwBad = np1.Length < 4 || np1 != np2;
            recPwIdStar.Visibility = idBad ? Visibility.Visible : Visibility.Collapsed;
            recSecretStar.Visibility = (secBad && m != "questions") ? Visibility.Visible : Visibility.Collapsed;
            recA1Star.Visibility = (secBad && m == "questions") ? Visibility.Visible : Visibility.Collapsed;
            recNewPwStar.Visibility = np1.Length < 4 ? Visibility.Visible : Visibility.Collapsed;
            recConfirmPwStar.Visibility = pwBad ? Visibility.Visible : Visibility.Collapsed;

            if (idBad || secBad || pwBad)
            {
                recPwStatus.Text = np1 != np2 ? "✗ New passwords do not match (*)." : "✗ Fill in required (*) fields.";
                recPwStatus.Foreground = GetFrozenBrush("#EF4444");
                return;
            }

            doResetPwBtn.IsEnabled = false;
            var (ok, msg, _, _, _) = await FriendService.SignalingRelay.RecoverAccountWithMethodAsync(recPwIdBox.Text, m, s1, s2, np1);
            doResetPwBtn.IsEnabled = true;
            if (!ok)
            {
                if (msg.Contains("found", StringComparison.OrdinalIgnoreCase)) recPwIdStar.Visibility = Visibility.Visible;
                else if (m == "questions") recA1Star.Visibility = Visibility.Visible;
                else recSecretStar.Visibility = Visibility.Visible;
            }
            recPwStatus.Text = msg;
            recPwStatus.Foreground = GetFrozenBrush(ok ? "#22C55E" : "#EF4444");
            if (ok)
            {
                RefreshAllUiState();
                ShowStageToast("🔑 PASSWORD RESET & SIGNED IN", msg, "#22C55E");
                dlg.Close();
            }
        };

        void ShowView(string view)
        {
            setupPanel.Visibility = view == "setup" ? Visibility.Visible : Visibility.Collapsed;
            signInPanel.Visibility = view == "signin" ? Visibility.Visible : Visibility.Collapsed;
            forgotUserPanel.Visibility = view == "forgot_user" ? Visibility.Visible : Visibility.Collapsed;
            forgotPwPanel.Visibility = view == "forgot_pw" ? Visibility.Visible : Visibility.Collapsed;

            bool isSetup = view == "setup";
            claimTabBtn.Style = (Style)FindResource(isSetup ? "FlameButton" : "OutlineButton");
            signInTabBtn.Style = (Style)FindResource(!isSetup ? "FlameButton" : "OutlineButton");
        }

        claimTabBtn.Click += (_, _) => ShowView("setup");
        signInTabBtn.Click += (_, _) => ShowView("signin");
        forgotUsernameBtn.Click += (_, _) => ShowView("forgot_user");
        backFromUserBtn.Click += (_, _) => ShowView("signin");
        forgotPasswordBtn.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(recPwIdBox.Text) && !string.IsNullOrWhiteSpace(signInNameBox.Text))
                recPwIdBox.Text = signInNameBox.Text.Trim();
            ShowView("forgot_pw");
        };
        backFromPwBtn.Click += (_, _) => ShowView("signin");
        openSupportFromRecBtn.Click += (_, _) =>
        {
            OpenSupportAndFeedbackDialog(true, recPwIdBox.Text, rst =>
            {
                methodCombo.SelectedIndex = 3;
                recCodeTextBox.Text = rst;
            });
        };

        ShowView(initialTab == 0 ? "setup" : "signin");

        root.Children.Add(setupPanel);
        root.Children.Add(signInPanel);
        root.Children.Add(forgotUserPanel);
        root.Children.Add(forgotPwPanel);
        outerScroll.Content = root;
        dlg.Content = outerScroll;
        EnableDialogPad(dlg);
        dlg.ShowDialog();
    }

    private void RefreshMeshAndTunnelStatus() { }

    private void RefreshNetworkSummary()
    {
        var pubRaw = _tunnel.IsTunnelActive && !string.IsNullOrWhiteSpace(_tunnel.ActiveTunnelUrl)
            ? _tunnel.ActiveTunnelUrl!
            : (string.IsNullOrEmpty(_nat.PublicIp) ? "Detecting..." : $"{_nat.PublicIp}:{_nat.ExternalPort ?? _port}");
        var pub = pubRaw == "Detecting..." ? pubRaw : MaskIfPrivate(pubRaw);
        var pinDisplay = AppConfig.Current.StreamerPrivacyMode ? "••••••" : _security.PairingPin;
        var mode = AppConfig.Current.P2pOnlineEnabled ? "Online" : "OFFLINE MODE";
        P2pNetworkSummary.Text = $"[{mode}] Public / NAT Address: {pub}  •  UPnP / NAT-PMP: {(_nat.IsMapped ? $"Port Forwarded ({_nat.MappingMethod})" : _nat.MappingMethod)}";
        P2pPinSummary.Text = $"Your Session Pairing PIN (View-Only): {pinDisplay}  •  Song Downloads: Trusted Friends / Expiring Invites Only";
        if (WorkerRelayBadgeText != null)
        {
            var rel = FriendService.SignalingRelay;
            WorkerRelayBadgeText.Text = rel != null && rel.IsWorkerConfigured()
                ? (rel.IsWorkerWebSocketConnected ? "Relay: Worker WS Active" : "Relay: Worker Standby")
                : "Relay: P2P Signaling";
            WorkerRelayBadgeText.Foreground = new SolidColorBrush(
                rel?.IsWorkerWebSocketConnected == true ? WpfColor.FromRgb(110, 231, 183) : WpfColor.FromRgb(148, 163, 184));
        }
        UpdateLobbyCounters();
    }

    private void HandleFriendRemovedUi(string friendCode)
    {
        var norm = SignalingRelayService.NormalizeCode(friendCode);
        RefreshFriendsList();
        RefreshTrustedFriendDropdown();
        if (!string.IsNullOrEmpty(_lastPeerFriendCode) &&
            SignalingRelayService.NormalizeCode(_lastPeerFriendCode).Equals(norm, StringComparison.OrdinalIgnoreCase))
        {
            ResetLobbyNotes();
            _lastPeerManifest = null;
            _lastPeerBaseUrl = "";
            _lastPeerSecret = "";
            _lastPeerFriendCode = "";
            ResetReadiness();
            if (Gh3NotebookOuter != null) Gh3NotebookOuter.Visibility = Visibility.Collapsed;
            if (LobbyMatchBanner != null) LobbyMatchBanner.Visibility = Visibility.Collapsed;
            if (PeerSongsPanel != null) PeerSongsPanel.Children.Clear();
            if (PeerCompareStatus != null) PeerCompareStatus.Text = $"Friendship with {norm} removed. P2P sync session closed.";
        }
        ShowStageToast("👋 FRIEND REMOVED", $"Removed {norm} cleanly across both libraries & revoked sync access.", "#F59E0B");
    }

    private async Task RefreshOpenSpyReadinessAsync()
    {
        try
        {
            var report = await _openSpy.ProbeReadinessAsync(_nat, _tunnel, FriendService.SignalingRelay);
            if (OpenSpyStatusBadgeText != null)
            {
                OpenSpyStatusBadgeText.Text = report.HostsConfigured
                    ? (report.OpenSpyReachable ? $"🟢 OpenSpy Active ({report.OpenSpyResolvedIp})" : "🟡 OpenSpy Hosts Set")
                    : "⚪ OpenSpy Not Set";
                OpenSpyStatusBadgeText.Foreground = new SolidColorBrush(
                    report.OpenSpyReachable ? WpfColor.FromRgb(110, 231, 183)
                    : (report.HostsConfigured ? WpfColor.FromRgb(251, 191, 36) : WpfColor.FromRgb(148, 163, 184)));
            }
            if (LobbyOpenSpyLaunchChk != null)
                LobbyOpenSpyLaunchChk.IsChecked = AppConfig.Current.UseOpenSpyMultiplayer;
            RefreshNetworkSummary();
        }
        catch { }
    }

    private async void SetupOpenSpyBtn_Click(object sender, RoutedEventArgs e)
    {
        SetupOpenSpyBtn.IsEnabled = false;
        SetupOpenSpyBtn.Content = "Configuring...";
        try
        {
            var (ok, msg) = await _openSpy.EnableOpenSpyHostsAsync();
            if (ok && AppConfig.Current.AutoPortMap)
                _ = _nat.MapOpenSpyGameSpyPortsAsync();
            await RefreshOpenSpyReadinessAsync();
            ShowStageToast(ok ? "🌐 OPENSPY ENABLED!" : "⚠️ OPENSPY SETUP", msg, ok ? "#22C55E" : "#F59E0B");
            if (!ok) WpfMessageBox.Show(msg, "OpenSpy Multiplayer Setup", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            SetupOpenSpyBtn.IsEnabled = true;
            SetupOpenSpyBtn.Content = "🌐 Setup OpenSpy";
        }
    }

    private async void RestoreOpenSpyBtn_Click(object sender, RoutedEventArgs e)
    {
        RestoreOpenSpyBtn.IsEnabled = false;
        try
        {
            var (ok, msg) = await _openSpy.DisableOpenSpyHostsAsync();
            await RefreshOpenSpyReadinessAsync();
            ShowStageToast(ok ? "✓ HOSTS RESTORED" : "⚠️ RESTORE FAILED", msg, ok ? "#38BDF8" : "#F59E0B");
        }
        finally
        {
            RestoreOpenSpyBtn.IsEnabled = true;
        }
    }

    private async void RefreshOpenSpyBtn_Click(object sender, RoutedEventArgs e)
    {
        await RefreshOpenSpyReadinessAsync();
        ShowStageToast("🔄 OPENSPY CHECKED", OpenSpyStatusBadgeText?.Text ?? "Readiness updated.", "#38BDF8");
    }

    private void LobbyOpenSpyLaunchChk_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        AppConfig.Current.UseOpenSpyMultiplayer = LobbyOpenSpyLaunchChk.IsChecked == true;
        AppConfig.Save();
    }

    private void SaveLobbyCapBtn_Click(object sender, RoutedEventArgs e)
    {
        if (int.TryParse(LobbyCapBox.Text, out var cap))
        {
            AppConfig.Current.MaxLobbyAutoSyncSongs = Math.Clamp(cap, 1, 25);
            AppConfig.Save();
            LobbyCapBox.Text = AppConfig.Current.MaxLobbyAutoSyncSongs.ToString();
            SettingsLobbyCapBox.Text = AppConfig.Current.MaxLobbyAutoSyncSongs.ToString();
            UpdateLobbyCounters();
            WpfMessageBox.Show($"Lobby Auto-Sync cap updated to {AppConfig.Current.MaxLobbyAutoSyncSongs} songs.", "Lobby Cap Saved", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void CopyLobbyInviteBtn_Click(object sender, RoutedEventArgs e)
    {
        var meshUrl = _tunnel.GetPreferredMeshUrl();
        var addr = _tunnel.IsTunnelActive && !string.IsNullOrWhiteSpace(_tunnel.ActiveTunnelUrl)
            ? _tunnel.ActiveTunnelUrl!
            : !string.IsNullOrWhiteSpace(AppConfig.Current.CustomPublicAddress)
                ? AppConfig.Current.CustomPublicAddress.Trim()
                : !string.IsNullOrWhiteSpace(meshUrl)
                    ? meshUrl
                    : (!string.IsNullOrEmpty(_nat.PublicIp) ? $"{_nat.PublicIp}:{_nat.ExternalPort ?? _port}" : $"127.0.0.1:{_port}");

        string secret = _security.PairingPin;
        string targetNote = "View-Only PIN (add friend as Trusted or check 4-Hour Expiring Invite)";

        if (ExpiringInviteChk?.IsChecked == true)
        {
            var inv = _security.IssueExpiringInviteToken($"Lobby Invite ({DateTime.Now:HH:mm})", validHours: 4);
            secret = inv.Token;
            targetNote = $"4-Hour Expiring Invite Token (auto-expires {inv.ExpiresAtUtc.ToLocalTime():h:mm tt})";
            RefreshSecurityAuditPanel();
        }
        else
        {
            int selIdx = TrustedFriendQuickCombo.SelectedIndex - 1;
            if (selIdx >= 0 && selIdx < _trustedDropdownEntries.Count && !string.IsNullOrWhiteSpace(_trustedDropdownEntries[selIdx].TrustToken))
            {
                secret = _trustedDropdownEntries[selIdx].TrustToken;
                targetNote = $"Trusted Token for {_trustedDropdownEntries[selIdx].Username}";
            }
            else
            {
                var firstTrusted = _trustedDropdownEntries.FirstOrDefault(f => !string.IsNullOrWhiteSpace(f.TrustToken));
                if (firstTrusted != null)
                {
                    secret = firstTrusted.TrustToken;
                    targetNote = $"Trusted Token for {firstTrusted.Username}";
                }
            }
        }

        var payload = JsonSerializer.Serialize(new { addr, token = secret, host = _friends.Profile.Username });
        var code = "gh3sync://" + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(payload));
        System.Windows.Clipboard.SetText(code);
        ShowStageToast("🎸 LOBBY INVITE COPIED!", $"{addr} • {targetNote}", "#F97316");
    }

    private void PasteLobbyInviteBtn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var raw = (System.Windows.Clipboard.GetText() ?? "").Trim();
            if (string.IsNullOrWhiteSpace(raw))
            {
                ShowStageToast("⚠️ CLIPBOARD EMPTY", "Copy an invite link from your friend first, then click Paste.", "#EF4444");
                return;
            }

            string addr = "";
            string token = "";
            string host = "Friend";
            string friendCode = "";

            if (raw.StartsWith("gh3sync://", StringComparison.OrdinalIgnoreCase))
            {
                var b64 = raw.Substring("gh3sync://".Length).Trim();
                var json = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(b64));
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                addr = root.TryGetProperty("addr", out var a) ? a.GetString() ?? "" : "";
                token = root.TryGetProperty("token", out var t) ? t.GetString() ?? "" : "";
                host = root.TryGetProperty("host", out var h) ? h.GetString() ?? "Friend" : "Friend";
                if (root.TryGetProperty("code", out var c)) friendCode = c.GetString() ?? "";
            }
            else if (raw.Contains('@'))
            {
                var parts = raw.Split('@', 2);
                friendCode = parts[0].Trim();
                addr = parts[1].Trim();
            }
            else
            {
                addr = raw;
            }

            if (!SecurityService.ValidatePeerUrl(addr, out var safeBaseUrl, out var urlErr))
            {
                WpfMessageBox.Show($"Security Block: {urlErr}", "Blocked Invite URL", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            // If friend code is known or matches, retrieve mutual trust token & update friend address
            var matchFriend = AppConfig.Current.Friends.FirstOrDefault(f =>
                (!string.IsNullOrEmpty(friendCode) && f.FriendCode.Equals(friendCode, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrEmpty(f.LastAddress) && safeBaseUrl.Contains(f.LastAddress.Replace("http://", "").Replace("https://", "").TrimEnd('/'), StringComparison.OrdinalIgnoreCase)));

            if (matchFriend != null)
            {
                host = matchFriend.Username;
                if (string.IsNullOrEmpty(token) && !string.IsNullOrEmpty(matchFriend.TrustToken))
                {
                    token = matchFriend.TrustToken;
                }
                matchFriend.LastAddress = safeBaseUrl;
                AppConfig.Save();
            }

            PeerAddressBox.Text = safeBaseUrl;
            if (!string.IsNullOrEmpty(token)) PeerPinBox.Text = token;

            PeerCompareStatus.Text = $"Loaded verified invite from {host} ({safeBaseUrl}) — connecting...";
            ShowStageToast("🎸 INVITE LOADED!", $"Connected to {host} ({safeBaseUrl})", "#22C55E");
            ComparePeerBtn_Click(sender, e);
        }
        catch (Exception ex)
        {
            WpfMessageBox.Show($"Could not parse Lobby Invite Code: {ex.Message}", "Invalid Invite Code", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void RefreshNatBtn_Click(object sender, RoutedEventArgs e)
    {
        P2pNetworkSummary.Text = "Refreshing Public IP & Router UPnP / NAT-PMP...";
        await _nat.InitializeAsync();
        RefreshNetworkSummary();
    }

    private readonly LobbyJoinGate _joinGate = new();
    private bool _comparing;

    private async void ComparePeerBtn_Click(object sender, RoutedEventArgs e) =>
        await RunComparisonAsync(incoming: false);

    private async Task RunComparisonAsync(bool incoming)
    {
        if (_comparing) return;
        _comparing = true;
        try
        {
            SelectReadyPeer();
            await CompareLibraryAsync(new LobbyCompareAttempt(incoming));
        }
        catch (Exception ex)
        {
            _logger.LogWarn($"[P2P] Comparison stopped: {ex.Message}");
            PeerCompareStatus.Text = "Comparison failed. Please retry.";
        }
        finally { _comparing = false; }
    }

    private async Task CompareLibraryAsync(LobbyCompareAttempt attempt)
    {
        var addr = PeerAddressBox.Text.Trim();
        var secret = PeerPinBox.Text.Trim();
        if (string.IsNullOrEmpty(addr)) return;

        string baseUrl = addr;
        if (!addr.StartsWith("relay://", StringComparison.OrdinalIgnoreCase))
        {
            if (!SecurityService.ValidatePeerUrl(addr, out baseUrl, out var urlErr))
            {
                PeerCompareStatus.Text = $"Security Block: {urlErr}";
                return;
            }
        }

        var matchingFriend = AppConfig.Current.Friends.FirstOrDefault(f =>
            $"relay://{f.FriendCode}".Equals(baseUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)) ??
            AppConfig.Current.Friends.FirstOrDefault(f => !string.IsNullOrWhiteSpace(secret) && f.TrustToken == secret) ??
            AppConfig.Current.Friends.FirstOrDefault(f =>
            ($"relay://{f.FriendCode}".Equals(baseUrl, StringComparison.OrdinalIgnoreCase)) ||
            (!string.IsNullOrWhiteSpace(f.LastAddress) && f.LastAddress.TrimEnd('/').Equals(baseUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)) ||
            (f.Endpoints?.Any(ep => ep.TrimEnd('/').Equals(baseUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)) ?? false));

        if (matchingFriend != null)
        {
            _lastPeerFriendCode = matchingFriend.FriendCode;
            SelectReadyPeer();
        }

        if (string.IsNullOrWhiteSpace(secret))
        {
            if (matchingFriend != null && !string.IsNullOrWhiteSpace(matchingFriend.TrustToken))
            {
                secret = matchingFriend.TrustToken;
                PeerPinBox.Text = secret;
            }
            else if (matchingFriend != null && !string.IsNullOrWhiteSpace(matchingFriend.FriendCode))
            {
                secret = FriendService.DeriveSharedSecret(AppConfig.Current.FriendCode, matchingFriend.FriendCode);
                matchingFriend.TrustToken = secret;
                AppConfig.Save();
                PeerPinBox.Text = secret;
            }
            else
            {
                secret = _security.PairingPin;
            }
        }

        // Notify remote friend over Global Signaling Relay that a lobby sync session has started
        if (attempt.Announce && matchingFriend != null && FriendService.SignalingRelay != null && !string.IsNullOrWhiteSpace(matchingFriend.FriendCode))
        {
            var myAddress = FriendService.BestAddressProvider?.Invoke() ?? "";
            _ = FriendService.SignalingRelay.SendLobbySessionJoinPacketAsync(
                matchingFriend.FriendCode,
                AppConfig.Current.FriendCode,
                AppConfig.Current.Username,
                myAddress);
        }

        PeerCompareStatus.Text = $"Connecting to {baseUrl}...";
        LobbyMatchBanner.Visibility = Visibility.Collapsed;
        PeerSongsPanel.Children.Clear();

        try
        {
            var resp = await SendChallengeHmacGetAsync(baseUrl, "/api/manifest", secret, TimeSpan.FromSeconds(15));
            if (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized && matchingFriend != null && !string.IsNullOrWhiteSpace(matchingFriend.FriendCode))
            {
                var derivedSecret = FriendService.DeriveSharedSecret(AppConfig.Current.FriendCode, matchingFriend.FriendCode);
                if (!derivedSecret.Equals(secret, StringComparison.OrdinalIgnoreCase))
                {
                    resp.Dispose();
                    secret = derivedSecret;
                    PeerPinBox.Text = secret;
                    matchingFriend.TrustToken = secret;
                    AppConfig.Save();
                    resp = await SendChallengeHmacGetAsync(baseUrl, "/api/manifest", secret, TimeSpan.FromSeconds(15));
                }
            }

            using (resp)
            {
                resp.EnsureSuccessStatusCode();
                var rawBytes = await resp.Content.ReadAsByteArrayAsync();

                // Mutual Host Identity Verification (ECDSA P-256 Signature + SSH-style TOFU Fingerprint Pinning)
                if (resp.Headers.TryGetValues("X-GH3-Host-PubKey", out var pkVals) &&
                    resp.Headers.TryGetValues("X-GH3-Host-Signature", out var sigVals))
                {
                    var pubKey = pkVals.FirstOrDefault() ?? "";
                    var sig = sigVals.FirstOrDefault() ?? "";
                    if (!SecurityService.VerifyHostSignature(pubKey, rawBytes, sig, out var hostFp))
                    {
                        PeerCompareStatus.Text = "⚠️ SECURITY BLOCK: Peer manifest ECDSA signature failed verification (possible tampering)!";
                        return;
                    }
                    var pinStatus = SecurityService.CheckOrPinPeerFingerprint(baseUrl, hostFp, out var prevFp);
                    if (pinStatus == "MISMATCH")
                    {
                        var allowNew = WpfMessageBox.Show(
                            $"⚠️ WARNING: PEER HOST IDENTITY CHANGED!\n\n" +
                            $"Peer: {baseUrl}\n" +
                            $"Previous Fingerprint: {prevFp}\n" +
                            $"New Fingerprint:      {hostFp}\n\n" +
                            $"This could mean your friend reinstalled Windows, OR someone is intercepting this address.\n\n" +
                            $"Trust and pin the new identity?",
                            "Host Identity Verification Warning",
                            MessageBoxButton.YesNo,
                            MessageBoxImage.Warning);
                        if (allowNew != MessageBoxResult.Yes)
                        {
                            PeerCompareStatus.Text = "Connection aborted due to Host Identity mismatch.";
                            return;
                        }
                        AppConfig.Current.PinnedPeerFingerprints[baseUrl.TrimEnd('/').ToLowerInvariant()] = hostFp;
                        AppConfig.Save();
                    }
                }

                var remote = JsonSerializer.Deserialize<LibraryManifest>(rawBytes, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

                if (remote == null || remote.Songs == null)
                {
                    PeerCompareStatus.Text = "Peer returned an empty library.";
                    return;
                }

                _isLastPeerOfflineCatalog = false;
                _catalogFriendCode = matchingFriend != null && !string.IsNullOrWhiteSpace(secret) && matchingFriend.TrustToken == secret
                    ? matchingFriend.FriendCode : "";
                _lastPeerManifest = remote;
                _noteTarget = matchingFriend?.IsTrusted == true &&
                    (string.Equals(matchingFriend.Username, remote.MachineName, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals($"relay://{matchingFriend.FriendCode}", baseUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(matchingFriend.LastAddress?.TrimEnd('/'), baseUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase) ||
                     matchingFriend.Endpoints?.Any(address => address.TrimEnd('/').Equals(baseUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)) == true)
                    ? matchingFriend : null;
                _lastPeerBaseUrl = baseUrl;
                _lastPeerSecret = string.IsNullOrWhiteSpace(secret) ? _security.PairingPin : secret;

                RenderPeerLibrary();
            }
        }
        catch (Exception ex)
        {
            // Multi-path auto-heal: race Mesh/UPnP/LAN/Built-In Worker Relay when initial path fails
            matchingFriend ??= AppConfig.Current.Friends.FirstOrDefault(f =>
                (!string.IsNullOrWhiteSpace(_lastPeerFriendCode) && f.FriendCode.Equals(_lastPeerFriendCode, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrWhiteSpace(f.LastAddress) && f.LastAddress.TrimEnd('/').Equals(baseUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrWhiteSpace(f.TrustToken) && f.TrustToken.Equals(secret, StringComparison.OrdinalIgnoreCase)));

            if (matchingFriend != null && attempt.TryAlternate())
            {
                PeerCompareStatus.Text = $"Primary path timed out. Racing alternate paths & relay for {matchingFriend.Username}...";
                if (FriendService.SignalingRelay != null)
                    await FriendService.SignalingRelay.ResolvePeerWithEndpointsAsync(matchingFriend.FriendCode);
                var (bestAddr, pingMs, transport) = await _friends.RaceBestEndpointAsync(matchingFriend.FriendCode, null, matchingFriend.Endpoints);
                if (!string.IsNullOrWhiteSpace(bestAddr) && !bestAddr.TrimEnd('/').Equals(baseUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
                {
                    PeerAddressBox.Text = bestAddr;
                    ShowStageToast("🔄 AUTO-HEALED PATH", $"Switched to {matchingFriend.Username} via {transport} ({pingMs}ms)", "#22C55E");
                    await CompareLibraryAsync(attempt);
                    return;
                }
                if (await OpenOfflineFriendCatalogInP2pAsync(matchingFriend.FriendCode, matchingFriend.Username))
                    return;
            }

            PeerCompareStatus.Text = $"Connection failed: {ex.Message}";
        }
    }

    private async Task<bool> OpenOfflineFriendCatalogInP2pAsync(string friendCode, string friendUsername)
    {
        if (FriendService.SignalingRelay == null) return false;
        NavP2P.IsChecked = true;
        PeerCompareStatus.Text = $"{friendUsername} is offline — loading synced catalog from directory...";
        var (ok, uname, _, _, songs) = await FriendService.SignalingRelay.FetchFriendCatalogAsync(friendCode);
        if (!ok || songs.Count == 0)
        {
            PeerCompareStatus.Text = $"{friendUsername} is offline and hasn't uploaded a song catalog yet.";
            ShowStageToast("⚠️ FRIEND OFFLINE", $"{friendUsername} is offline and no synced song catalog was found yet.", "#F59E0B");
            return false;
        }

        ResetReadiness();
        _isLastPeerOfflineCatalog = true;
        _catalogFriendCode = friendCode;
        _lastPeerFriendCode = friendCode;
        ResetLobbyNotes();
        _lastPeerBaseUrl = $"relay://{friendCode}";
        _lastPeerManifest = new LibraryManifest
        {
            MachineName = string.IsNullOrWhiteSpace(uname) ? friendUsername : uname,
            Songs = songs.Select(s => new CustomSongInfo
            {
                SongId = s.SongId,
                Title = s.Title,
                Artist = string.IsNullOrWhiteSpace(s.Artist) ? "Unknown Artist" : s.Artist
            }).ToList()
        };
        if (ShowFullPeerLibChk != null) ShowFullPeerLibChk.IsChecked = true;
        RenderPeerLibrary();
        ShowStageToast("📀 OFFLINE CATALOG LOADED", $"{songs.Count} song(s) from {friendUsername}. Queue downloads to auto-sync when they come online!", "#38BDF8");
        return true;
    }

    private readonly DownloadQueue _downloadQueue = new();

    private async Task ProcessPendingQueuedDownloadsForPeerAsync(string friendCode, OfflineQueuedSong? requested = null, bool retryPeer = false)
    {
        var normCode = SignalingRelayService.NormalizeCode(friendCode);
        var batch = _downloadQueue.Start(AppConfig.Current.QueuedSongDownloads, normCode, QueuePolicy,
            requested, retryPeer, DateTimeOffset.UtcNow);
        if (batch == null) return;

        try
        {
            var fr = AppConfig.Current.Friends.FirstOrDefault(f => f.FriendCode.Equals(normCode, StringComparison.OrdinalIgnoreCase));
            if (fr == null || !fr.IsTrusted)
            {
                batch.Unavailable(AppConfig.Current.QueuedSongDownloads, DateTimeOffset.UtcNow);
                _logger.LogWarn("[QUEUE] Waiting for a trusted friendship. No download attempted.");
                if (retryPeer || requested != null)
                    ShowStageToast("Download unavailable", "Check this friendship in Friends & Trust, then retry.");
                return;
            }
            if (NavHome.IsChecked == true) UpdateHome();
            var (bestTarget, _, _) = await _friends.RaceBestEndpointAsync(normCode, fr.LastAddress, fr.Endpoints);
            if (string.IsNullOrWhiteSpace(bestTarget))
            {
                batch.Unavailable(AppConfig.Current.QueuedSongDownloads, DateTimeOffset.UtcNow);
                _logger.LogWarn("[QUEUE] No reachable peer. Waiting for presence or manual retry.");
                if (retryPeer || requested != null)
                    ShowStageToast("Friend unavailable", "The request is still queued. Retry when your friend is online.");
                return;
            }

            var queuedSecret = string.IsNullOrWhiteSpace(fr.TrustToken) ? FriendService.DeriveSharedSecret(AppConfig.Current.FriendCode, normCode) : fr.TrustToken;

            int downloaded = 0;
            while (batch.Next(AppConfig.Current.QueuedSongDownloads, QueuePolicy) is { } item)
            {
                bool ok, stopPeer;
                string message;
                try
                {
                    if (NavHome.IsChecked == true) UpdateHome();
                    (ok, message, stopPeer) = await DownloadAndInstallPeerSongAsync(
                        new CustomSongInfo { SongId = item.SongId, Title = item.SongTitle, Artist = item.Artist },
                        true, bestTarget, queuedSecret, queuedItem: item);
                }
                catch (Exception ex)
                {
                    batch.Finish(false, false, DateTimeOffset.UtcNow);
                    _logger.LogWarn($"[QUEUE] {item.LogId} interrupted ({ex.GetType().Name}).");
                    break;
                }
                if (ok && item.KeepForever && message != "Staged" && !_tempSession.KeepSongPermanently(item.SongId))
                {
                    ok = false;
                    message = "Finish lobby cleanup before retrying Keep Forever.";
                }
                if (!ok && message != CanceledDownload)
                    ShowStageToast("Queued download failed", $"{item.SongTitle} • {message}", "#F59E0B");
                batch.Finish(ok, message == CanceledDownload, DateTimeOffset.UtcNow);
                if (ok) _logger.LogInfo($"[QUEUE] {item.LogId} completed. Keep Forever={item.KeepForever}.");
                else if (message == CanceledDownload)
                {
                    AppConfig.Save();
                    _logger.LogInfo($"[QUEUE] {item.LogId} canceled and held.");
                }
                else _logger.LogWarn($"[QUEUE] {item.LogId} failed. Automatic retry deferred for five minutes.");
                if (stopPeer)
                {
                    batch.Unavailable(AppConfig.Current.QueuedSongDownloads, DateTimeOffset.UtcNow);
                    _logger.LogWarn("[QUEUE] Remaining songs deferred after peer rejection or rate limit.");
                    break;
                }
                if (ok)
                {
                    downloaded++;
                    AppConfig.Current.QueuedSongDownloads.RemoveAll(q => q.FriendCode.Equals(normCode, StringComparison.OrdinalIgnoreCase) && q.SongId.Equals(item.SongId, StringComparison.OrdinalIgnoreCase));
                    AppConfig.Save();
                }
            }
            if (downloaded > 0)
            {
                Dispatcher.Invoke(() =>
                {
                    RefreshSongsList();
                    RefreshTempSessionBanner();
                    ShowStageToast("📥 QUEUED SONGS SYNCED!", $"Auto-downloaded {downloaded} queued song(s) from {fr.Username}!", "#22C55E");
                });
            }
        }
        catch (Exception ex)
        {
            batch.Unavailable(AppConfig.Current.QueuedSongDownloads, DateTimeOffset.UtcNow);
            _logger.LogWarn($"[QUEUE] Batch unavailable ({ex.GetType().Name}).");
        }
        finally
        {
            batch.Dispose();
            if (NavHome.IsChecked == true) UpdateHome();
        }
    }

    private void ShowFullPeerLib_Changed(object sender, RoutedEventArgs e)
    {
        if (_lastPeerManifest != null) RenderPeerLibrary();
    }

    private void FilterMissingOnly_Changed(object sender, RoutedEventArgs e)
    {
        if (FilterMissingOnlyChk != null)
        {
            AppConfig.Current.FilterPeerMissingOnly = FilterMissingOnlyChk.IsChecked == true;
            AppConfig.Save();
        }
        if (_lastPeerManifest != null) RenderPeerLibrary();
    }

    private LobbyComparison ComparePeer(LibraryManifest remote) =>
        new(_gh3.GetInstalledCustomSongs(), remote, ShowFullPeerLibChk.IsChecked == true);

    private void RenderPeerLibrary()
    {
        if (_lastPeerManifest == null) return;
        PeerSongsPanel.Children.Clear();

        var comparison = ComparePeer(_lastPeerManifest);
        RefreshLobbyNotes(comparison);
        var localIds = comparison.LocalIds;
        var missing = comparison.Missing;
        var scope = ShowFullPeerLibChk.IsChecked == true ? "Library" : "Lobby";
        var tone = comparison.SameIds ? "CardSuccess" : "CardWarn";
        LobbyMatchBanner.Visibility = Visibility.Visible;
        LobbyMatchBanner.Background = (WpfBrush)FindResource(tone + "Bg");
        LobbyMatchBanner.BorderBrush = (WpfBrush)FindResource(tone + "Border");
        LobbyMatchTitle.Foreground = (WpfBrush)FindResource(tone + "Title");
        var prefix = _isLastPeerOfflineCatalog ? "Offline catalog • " : "";
        LobbyMatchTitle.Text = prefix + (comparison.Selection.Count == 0
            ? "No songs in this catalog"
            : missing.Count > 0
                ? $"{scope} • {missing.Count} missing ({missing.Sum(s => s.TotalSizeBytes) / 1048576.0:F1} MB)"
                : comparison.SameIds
                    ? $"Library IDs match ({localIds.Count} songs)"
                    : $"All {comparison.Selection.Count} {scope.ToLowerInvariant()} IDs found locally");
        LobbyMatchSub.Text = comparison.SameIds
            ? "Chart versions, audio and slot order have not been verified."
            : $"Full libraries by song ID • Only on your PC: {comparison.LocalOnly} • Only in their catalog: {comparison.PeerOnly}";
        if (comparison.PeerOnly > missing.Count)
            LobbyMatchSub.Text += " • Select Browse Full Library to see the rest.";
        AutoSyncLobbyBtn.Visibility = missing.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        AutoSyncLobbyBtn.Content = _isLastPeerOfflineCatalog
            ? $"📥 Queue {missing.Count} {scope} Song(s)"
            : $"Auto-Sync {missing.Count} {scope} Song(s)";

        Gh3NotebookOuter.Visibility = Visibility.Visible;
        Gh3TierHeader.Text = $"4. {_lastPeerManifest.MachineName.ToUpperInvariant()}'S SETLIST";

        var activeFriend = AppConfig.Current.Friends.FirstOrDefault(f => string.Equals(f.FriendCode, _catalogFriendCode, StringComparison.OrdinalIgnoreCase));
        bool isTrusted = activeFriend?.IsTrusted == true;
        Gh3FriendBadge.Text = isTrusted ? "★ TRUSTED FRIEND" : "👥 REGULAR FRIEND";
        Gh3FriendBadgeBorder.Background = isTrusted ? (WpfBrush)new BrushConverter().ConvertFromString("#FEF3C7")! : (WpfBrush)new BrushConverter().ConvertFromString("#F3F4F6")!;
        Gh3FriendBadgeBorder.BorderBrush = isTrusted ? (WpfBrush)new BrushConverter().ConvertFromString("#F59E0B")! : (WpfBrush)new BrushConverter().ConvertFromString("#D1D5DB")!;
        Gh3FriendBadge.Foreground = isTrusted ? (WpfBrush)new BrushConverter().ConvertFromString("#92400E")! : (WpfBrush)new BrushConverter().ConvertFromString("#4B5563")!;

        var displayList = comparison.Selection;
        if (FilterMissingOnlyChk?.IsChecked == true)
        {
            displayList = displayList.Where(s => !localIds.Contains(s.SongId)).ToList();
        }
        PeerCompareStatus.Text = ShowFullPeerLibChk.IsChecked == true
            ? $"Showing {displayList.Count} songs from {_lastPeerManifest.MachineName}:"
            : $"Showing {_lastPeerManifest.MachineName}'s Active Lobby Setlist ({displayList.Count} songs):";

        int songRowIdx = 0;
        foreach (var s in displayList)
        {
            songRowIdx++;
            bool alreadyOwned = localIds.Contains(s.SongId);
            bool isKept = alreadyOwned && AppConfig.IsKeptFriendSong(s.SongId) || _tempSession.CurrentState.Songs.Any(x => x.SongId.Equals(s.SongId, StringComparison.OrdinalIgnoreCase) && x.Kept);
            bool isTempSessionSong = _tempSession.CurrentState.Songs.Any(x => x.SongId.Equals(s.SongId, StringComparison.OrdinalIgnoreCase) && !x.Kept);

            // Guitar Hero III Authentic Setlist Ruled Line Notebook Row
            var rowBorder = new Border
            {
                Padding = new Thickness(76, 8, 16, 8),
                BorderThickness = new Thickness(0, 0, 0, 1),
                BorderBrush = (WpfBrush)new BrushConverter().ConvertFromString("#C6D8E8")!,
                Background = System.Windows.Media.Brushes.Transparent
            };

            var rowGrid = new Grid();
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            // Left: Song Title & Artist / Year in marker ink style
            var textStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            bool isLeadSong = songRowIdx == 1 || isTempSessionSong;
            var titleColor = isLeadSong ? "#B45309" : "#1E293B";

            var titleBlock = new TextBlock
            {
                Text = s.Title,
                FontFamily = new System.Windows.Media.FontFamily("Impact, Arial Black"),
                FontSize = 19,
                Foreground = (WpfBrush)new BrushConverter().ConvertFromString(titleColor)!
            };
            textStack.Children.Add(titleBlock);

            var artistBlock = new TextBlock
            {
                Text = $"{s.Artist.ToUpperInvariant()}{(!string.IsNullOrWhiteSpace(s.Year) ? $", {s.Year}" : "")}",
                FontFamily = new System.Windows.Media.FontFamily("Impact, Arial Black"),
                FontSize = 11.5,
                Foreground = (WpfBrush)new BrushConverter().ConvertFromString("#4B5563")!,
                Margin = new Thickness(0, 1, 0, 0)
            };
            textStack.Children.Add(artistBlock);

            // Score comparison or local status subtext
            var myScore = AppConfig.GetHighScore(s.SongId);
            SongScoreRecord? peerScore = null;
            if (_lastPeerManifest.HighScores != null)
            {
                var pKey = _lastPeerManifest.HighScores.Keys.FirstOrDefault(k => k.Equals(s.SongId, StringComparison.OrdinalIgnoreCase));
                if (pKey != null) peerScore = _lastPeerManifest.HighScores[pKey];
            }

            if (myScore != null || peerScore != null)
            {
                int mine = myScore?.BestScore ?? 0;
                int theirs = peerScore?.BestScore ?? 0;
                string crown = mine > theirs ? "👑 You Lead" : (theirs > mine ? $"🏆 {_lastPeerManifest.MachineName} Leads" : "🤝 Tied");
                textStack.Children.Add(new TextBlock
                {
                    Text = $"{crown}  •  You: {mine:N0}  vs  Peer: {theirs:N0}",
                    FontSize = 10.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = (WpfBrush)new BrushConverter().ConvertFromString(mine >= theirs ? "#15803D" : "#B45309")!,
                    Margin = new Thickness(0, 2, 0, 0)
                });
            }
            else if (alreadyOwned)
            {
                textStack.Children.Add(new TextBlock
                {
                    Text = isKept ? "⭐ Kept in Local Library" : (isTempSessionSong ? "⚡ Active in Temporary Lobby" : "Installed"),
                    FontSize = 10.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = (WpfBrush)new BrushConverter().ConvertFromString(isKept ? "#15803D" : "#6B7280")!,
                    Margin = new Thickness(0, 2, 0, 0)
                });
            }

            Grid.SetColumn(textStack, 0);
            rowGrid.Children.Add(textStack);

            // Center-Right: 5 Stars & High Score (Matching GH3 Setlist Reference Photo)
            var scoreStack = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
                Margin = new Thickness(14, 0, 18, 0)
            };

            int bestScoreVal = Math.Max(myScore?.BestScore ?? 0, peerScore?.BestScore ?? 0);
            string starsText = bestScoreVal > 0 ? "★★★★★" : "☆☆☆☆☆";
            var starColor = bestScoreVal > 0 ? "#D97706" : "#94A3B8";

            scoreStack.Children.Add(new TextBlock
            {
                Text = starsText,
                FontSize = 14,
                FontWeight = FontWeights.Bold,
                Foreground = (WpfBrush)new BrushConverter().ConvertFromString(starColor)!,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Right
            });

            scoreStack.Children.Add(new TextBlock
            {
                Text = bestScoreVal > 0 ? $"{bestScoreVal:N0}" : $"{s.TotalSizeBytes / (1024.0 * 1024.0):F1} MB",
                FontFamily = new System.Windows.Media.FontFamily("Impact, Arial Black"),
                FontSize = 14,
                Foreground = (WpfBrush)new BrushConverter().ConvertFromString("#1E293B")!,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
                Margin = new Thickness(0, 1, 0, 0)
            });

            Grid.SetColumn(scoreStack, 1);
            rowGrid.Children.Add(scoreStack);

            // Right: Action buttons (⚡ Sync & ⭐ Permanently Keep Song)
            var actionStack = new StackPanel
            {
                Orientation = System.Windows.Controls.Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center
            };

            // Dedicated Per-Song KEEP Button
            if (isKept)
            {
                var keptBadge = new Border
                {
                    Background = (WpfBrush)new BrushConverter().ConvertFromString("#DCFCE7")!,
                    BorderBrush = (WpfBrush)new BrushConverter().ConvertFromString("#22C55E")!,
                    BorderThickness = new Thickness(1.5),
                    CornerRadius = new CornerRadius(5),
                    Padding = new Thickness(8, 4, 8, 4),
                    Margin = new Thickness(0, 0, 6, 0),
                    ToolTip = "This song has been permanently kept and will not be removed when the session ends."
                };
                keptBadge.Child = new TextBlock
                {
                    Text = "✔ Kept Forever",
                    FontSize = 11,
                    FontWeight = FontWeights.Bold,
                    Foreground = (WpfBrush)new BrushConverter().ConvertFromString("#15803D")!
                };
                actionStack.Children.Add(keptBadge);
            }
            else if (isTrusted && (!alreadyOwned || _tempSession.CanKeepSong(s.SongId)))
            {
                var keepBtn = new System.Windows.Controls.Button
                {
                    Content = "⭐ Keep Forever",
                    Style = (Style)FindResource("FlameButton"),
                    Padding = new Thickness(9, 4, 9, 4),
                    Margin = new Thickness(0, 0, 6, 0),
                    IsEnabled = isTrusted
                };

                keepBtn.ToolTip = "Permanently keep this song in your customs library so it never gets auto-removed.";
                keepBtn.Click += async (_, _) =>
                {
                    keepBtn.IsEnabled = false;
                    keepBtn.Content = "Saving...";

                    if (!alreadyOwned && _isLastPeerOfflineCatalog)
                    {
                        QueueCatalogSong(s, true);
                        AppConfig.Save();
                        RenderPeerLibrary();
                        ShowStageToast("Queued to keep", $"'{s.Title}' will be kept after download. Manage it on Home.");
                        return;
                    }

                    if (!alreadyOwned)
                    {
                        var (dlOk, dlErr, _) = await DownloadAndInstallPeerSongAsync(s, temporaryMode: true, keepRequested: true);
                        if (dlOk && dlErr == "Staged")
                        {
                            ShowStageToast("Song saved to staging", s.Title);
                            RenderPeerLibrary();
                            return;
                        }
                        if (!dlOk)
                        {
                            if (dlErr != CanceledDownload) WpfMessageBox.Show($"Failed to download song for keeping: {dlErr}", "Keep Song", MessageBoxButton.OK, MessageBoxImage.Error);
                            keepBtn.IsEnabled = true;
                            keepBtn.Content = "⭐ Keep Forever";
                            return;
                        }
                    }

                    if (!_tempSession.KeepSongPermanently(s.SongId))
                    {
                        keepBtn.IsEnabled = true;
                        keepBtn.Content = "Retry Keep";
                        ShowStageToast("Unable to keep song", "Check trusted friend status and session cleanup.", "#F59E0B");
                        return;
                    }
                    ShowStageToast("⭐ SONG KEPT PERMANENTLY", $"'{s.Title}' saved permanently to your library!", "#22C55E");
                    AudioWaveformAndSfxService.PlayStarPowerChime();
                    RefreshSongsList();
                    RefreshTempSessionBanner();
                    RenderPeerLibrary();
                };
                actionStack.Children.Add(keepBtn);
            }

            // SYNC OR OFFLINE QUEUE BUTTON
            bool isAlreadyQueued = _isLastPeerOfflineCatalog && AppConfig.Current.QueuedSongDownloads.Any(q =>
                q.FriendCode.Equals(_catalogFriendCode, StringComparison.OrdinalIgnoreCase) &&
                q.SongId.Equals(s.SongId, StringComparison.OrdinalIgnoreCase));

            var dlBtn = new System.Windows.Controls.Button
            {
                Content = _isLastPeerOfflineCatalog
                    ? (alreadyOwned ? "Installed" : (!isTrusted ? "Sync when online" : isAlreadyQueued ? "⏳ Queued" : "📥 Queue (When Online)"))
                    : (alreadyOwned ? (isTempSessionSong ? "⚡ Temp Synced" : isTrusted ? "Re-Sync" : "Installed") : "⚡ Sync Song"),
                Style = (Style)FindResource(alreadyOwned || isAlreadyQueued ? "OutlineButton" : "GreenButton"),
                Padding = new Thickness(10, 4, 10, 4),
                IsEnabled = (!alreadyOwned || isTrusted) && !(_isLastPeerOfflineCatalog && (!isTrusted || alreadyOwned || isAlreadyQueued))
            };
            dlBtn.Click += async (_, _) =>
            {
                if (_isLastPeerOfflineCatalog)
                {
                    QueueCatalogSong(s, false);
                    AppConfig.Save();
                    RenderPeerLibrary();
                    return;
                }
                dlBtn.IsEnabled = false;
                dlBtn.Content = "Syncing...";
                var (ok, err, _) = await DownloadAndInstallPeerSongAsync(s, temporaryMode: true);
                if (ok)
                {
                    dlBtn.Content = "⚡ Synced";
                    RefreshSongsList();
                    RefreshTempSessionBanner();
                    RenderPeerLibrary();
                }
                else
                {
                    dlBtn.IsEnabled = true;
                    dlBtn.Content = "Retry";
                    if (err != CanceledDownload) WpfMessageBox.Show($"Sync failed: {err}", "P2P Sync", MessageBoxButton.OK, MessageBoxImage.Error);
                }
            };
            actionStack.Children.Add(dlBtn);

            Grid.SetColumn(actionStack, 2);
            rowGrid.Children.Add(actionStack);

            rowBorder.Child = rowGrid;
            PeerSongsPanel.Children.Add(rowBorder);
        }
    }

    private void EndLobbySyncBtn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_activeDownloads.Count > 0 || _downloadQueue.AnyBusy)
            {
                ShowStageToast("Downloads active", "Pause the queue and cancel or finish active downloads before cleanup.");
                return;
            }
            ResetReadiness();
            var (_, _, msg) = _tempSession.EndSessionAndCleanup();
            bool pending = _tempSession.CurrentState.Active;
            if (!pending) AudioWaveformAndSfxService.PlayStarPowerChime();
            ShowStageToast(pending ? "CLEANUP INCOMPLETE" : "LOBBY SYNC ENDED", msg, pending ? "#F59E0B" : "#10B981");
            RefreshSongsList();
            RefreshTempSessionBanner();
            RenderPeerLibrary();
        }
        catch (Exception ex)
        {
            WpfMessageBox.Show($"Error ending lobby sync: {ex.Message}", "End Lobby Sync", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private bool QueueCatalogSong(CustomSongInfo song, bool keep)
    {
        if (!_isLastPeerOfflineCatalog || !_friends.Friends.Any(f => f.IsTrusted &&
            string.Equals(f.FriendCode, _catalogFriendCode, StringComparison.OrdinalIgnoreCase))) return false;
        var request = new OfflineQueuedSong
        {
            FriendCode = _catalogFriendCode,
            FriendUsername = _lastPeerManifest?.MachineName ?? "Friend",
            SongId = song.SongId, SongTitle = song.Title, Artist = song.Artist,
            OnHold = AppConfig.Current.LocalQueueOnly, KeepForever = keep
        };
        bool added = OfflineQueuedSong.Enqueue(AppConfig.Current.QueuedSongDownloads, request);
        var queued = added ? request : AppConfig.Current.QueuedSongDownloads.First(q =>
            string.Equals(q.FriendCode, request.FriendCode, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(q.SongId, request.SongId, StringComparison.OrdinalIgnoreCase));
        _logger.LogInfo($"[QUEUE] {queued.LogId} {(added ? "added" : "already queued")}. Hold={queued.OnHold}, Keep Forever={queued.KeepForever}.");
        if (added && QueuePolicy.NotifyPeer && FriendService.SignalingRelay != null && !string.IsNullOrWhiteSpace(request.FriendCode))
            _ = FriendService.SignalingRelay.RequestOfflineSongSyncAsync(request.FriendCode, song.SongId, song.Title, AppConfig.Current.Username);
        return added;
    }

    private async void AutoSyncLobbyBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_lastPeerManifest == null) return;
        var missing = ComparePeer(_lastPeerManifest).Missing;
        if (missing.Count == 0)
        {
            RenderPeerLibrary();
            PageP2P_StageHud.Finish("No missing song IDs in this selection.");
            return;
        }

        if (_isLastPeerOfflineCatalog)
        {
            if (!AppConfig.Current.Friends.Any(f => f.IsTrusted && string.Equals(f.FriendCode, _catalogFriendCode, StringComparison.OrdinalIgnoreCase)))
            {
                ShowStageToast("Queue unavailable", "Offline downloads require a trusted friend.");
                return;
            }
            int added = 0;
            foreach (var s in missing)
            {
                if (QueueCatalogSong(s, false)) added++;
            }
            AppConfig.Save();
            RenderPeerLibrary();
            ShowStageToast("⏳ QUEUED FOR OFFLINE SYNC", AppConfig.Current.LocalQueueOnly ? $"Saved {added} songs locally. Start them from Home." : $"Queued {added} missing song(s) from {_lastPeerManifest.MachineName}. Will auto-download when they open GH3-Sync!", "#38BDF8");
            return;
        }

        _stopAfterSong = false;
        PauseBatch.Visibility = Visibility.Visible;
        PauseBatch.IsEnabled = true;
        var batchPeer = _lastPeerManifest;
        bool tempMode = true;
        AutoSyncLobbyBtn.IsEnabled = false;
        PageP2P_StageHud.Report(10, "STARTING LOBBY SYNC", $"Preparing transfer of {missing.Count} track(s)...");
        // Each download starts the session inside its error handler before writing files.
        int installed = 0;
        string lastErr = "";
        for (int i = 0; i < missing.Count; i++)
        {
            if (_stopAfterSong) { lastErr = "Stopped after the current track. Sync again to continue."; break; }
            if (batchPeer != _lastPeerManifest) { lastErr = "Lobby changed. Select the original player to resume."; break; }
            var s = missing[i];
            int pct = (int)((i + 1) * 90.0 / missing.Count);
            PeerCompareStatus.Text = $"Syncing ({installed + 1}/{missing.Count}): {s.Title}...";
            PageP2P_StageHud.Report(pct, "TRANSFERRING P2P AUDIO & CHARTS", $"({i + 1}/{missing.Count}) Downloading {s.Artist} - {s.Title}...");
            var (ok, err, stopPeer) = await DownloadAndInstallPeerSongAsync(s, tempMode, batch: true);
            if (ok) installed++;
            else { lastErr = err; if (stopPeer || err == CanceledDownload) break; }
        }

        PauseBatch.Visibility = Visibility.Collapsed;
        AutoSyncLobbyBtn.IsEnabled = true;
        RefreshSongsList();
        RefreshTempSessionBanner();
        RenderPeerLibrary();
        if (lastErr == CanceledDownload) PageP2P_StageHud.Finish($"Stopped after {installed} of {missing.Count} songs.");
        else if (installed == missing.Count)
        {
            PageP2P_StageHud.Finish($"Transferred {installed} songs.");
            WpfMessageBox.Show(AppConfig.Current.DirectInstallToGame
                    ? $"Synced {installed} song(s). Choose Keep Song before GH3 exits to keep temporary songs."
                    : $"Transferred {installed} song(s) to the staging folder.",
                "Lobby Sync Complete", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        else
        {
            var summary = $"Transferred {installed} of {missing.Count}. Check the missing songs and retry. {lastErr}";
            PageP2P_StageHud.SetError("SYNC INCOMPLETE", summary);
            WpfMessageBox.Show(summary, "Lobby Sync Incomplete", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private const string CanceledDownload = "Download canceled before installation.";

    private async Task<(bool Ok, string Error, bool StopPeer)> DownloadAndInstallPeerSongAsync(CustomSongInfo song, bool temporaryMode,
        string? endpoint = null, string? transferSecret = null, OfflineQueuedSong? queuedItem = null, bool batch = false, bool keepRequested = false)
    {
        if (_activeDownloads.ContainsKey(song.SongId)) return (false, "This song is already transferring.", false);
        var sourceFriendCode = queuedItem?.FriendCode ?? _catalogFriendCode;
        bool CanStage() => (keepRequested || queuedItem?.KeepForever == true) && AppConfig.Current.Friends.Any(f =>
            f.IsTrusted && string.Equals(f.FriendCode, sourceFriendCode, StringComparison.OrdinalIgnoreCase));
        if (!AppConfig.Current.DirectInstallToGame && !CanStage())
            return (false, "Enable direct installation in Settings for temporary sync.", false);
        var peer = endpoint ?? _lastPeerBaseUrl;
        var selectedSecret = transferSecret ?? _lastPeerSecret;
        bool relay = peer.StartsWith("relay://", StringComparison.OrdinalIgnoreCase);
        bool direct = AppConfig.Current.DirectInstallToGame;
        var game = _gh3.GamePath;
        var limit = Math.Clamp(AppConfig.Current.DirectDownloadKiB, 0, DownloadReader.MaxKiB);
        using var transfer = new ActiveDownload(this, song.Title, relay, queuedItem, batch);
        _activeDownloads.Add(song.SongId, transfer);
        var logId = queuedItem?.LogId ?? Guid.NewGuid().ToString("N")[..12];
        _logger.LogInfo($"[DOWNLOAD] {logId} starting via {(relay ? "relay" : "direct")}. Queued={queuedItem != null}.");
        try
        {
            using var client = relay ? null : new HttpClient(SignalingRelayService.CreateFastIPv4Handler()) { Timeout = TimeSpan.FromMinutes(5) };
            using var resp = await SendChallengeHmacGetAsync(peer, $"/api/download/{Uri.EscapeDataString(song.SongId)}",
                selectedSecret, TimeSpan.FromMinutes(5), client, transfer.Token, queuedItem?.FriendCode);
            if (!resp.IsSuccessStatusCode)
            {
                _logger.LogWarn($"[DOWNLOAD] {logId} HTTP {(int)resp.StatusCode}.");
                if (DownloadQueuePolicy.PeerFailure(resp.StatusCode) is { } failure)
                    return (false, failure, true);
            }
            resp.EnsureSuccessStatusCode();

            var encBytes = relay ? await resp.Content.ReadAsByteArrayAsync(transfer.Token) :
                await DownloadReader.ReadAsync(await resp.Content.ReadAsStreamAsync(transfer.Token),
                    resp.Content.Headers.ContentLength, limit, transfer.Progress(), transfer.Token);
            transfer.Verify();
            var zipBytes = await Task.Run(() => _security.DecryptPayload(encBytes, selectedSecret), transfer.Token);

            // Binary Magic-Byte Validation before writing anything to Guitar Hero III
            if (!SecurityService.ValidateCompiledSongPackageBytes(zipBytes, out var binErr))
            {
                _logger.LogWarn($"[DOWNLOAD] {logId} package validation failed.");
                return (false, $"Security Block: {binErr}", false);
            }

            // If recipient doesn't have DATA\customs.pak.xen yet, pull initial template before merging
            bool Changed() => (!direct && !CanStage()) || direct != AppConfig.Current.DirectInstallToGame ||
                !string.Equals(game, _gh3.GamePath, StringComparison.OrdinalIgnoreCase);
            if (Changed()) return (false, "Install settings changed during transfer. Please retry.", false);
            transfer.Token.ThrowIfCancellationRequested();
            byte[]? initialSetlist = null;
            if (direct && !File.Exists(_gh3.CustomsPakPath))
            {
                transfer.SetState("Preparing the initial setlist");
                initialSetlist = await PullPeerCustomsPakAsync(peer, selectedSecret, transfer.Token, queuedItem?.FriendCode);
            }
            transfer.Token.ThrowIfCancellationRequested();
            if (Changed()) return (false, "Install settings changed during transfer. Please retry.", false);
            transfer.SetState("Installing", false);
            if (initialSetlist != null && !File.Exists(_gh3.CustomsPakPath))
            {
                if (temporaryMode) _tempSession.BeginSessionIfNeeded(peer);
                _gh3.BackupAndDeployCustomsPak(initialSetlist);
                CustomsPakService.AlignAndSortCustomsPak(_gh3.GamePath, _logger);
            }
            if (direct && !File.Exists(_gh3.CustomsPakPath)) return (false, "Could not prepare the GH3 setlist.", false);

            void Install() => _gh3.InstallSongPackage(zipBytes, _logger, song.PakHash, song.FsbHash, mergeIntoCustomsPak: true);
            if (temporaryMode && direct)
                _tempSession.InstallTemporarySong(peer, song, Install, sourceFriendCode);
            else
                Install();

            _logger.LogInfo($"[DOWNLOAD] {logId} {(direct ? "installed" : "staged")}. Temporary={temporaryMode && direct}.");
            return (true, direct ? "" : "Staged", false);
        }
        catch (Exception) when (transfer.Token.IsCancellationRequested)
        {
            _logger.LogInfo($"[DOWNLOAD] {logId} canceled.");
            ShowStageToast("Download canceled", queuedItem != null ? "On hold. Use Start song on Home to retry." : "Installation skipped.");
            return (false, CanceledDownload, false);
        }
        catch (HttpRequestException ex) when (DownloadQueuePolicy.PeerFailure(ex.StatusCode) != null)
        {
            _logger.LogWarn($"[DOWNLOAD] {logId} HTTP {(int)ex.StatusCode!.Value}.");
            return (false, DownloadQueuePolicy.PeerFailure(ex.StatusCode)!, true);
        }
        catch (Exception ex)
        {
            _logger.LogWarn($"[DOWNLOAD] {logId} failed ({ex.GetType().Name}).");
            return (false, ex.Message, false);
        }
        finally { _activeDownloads.Remove(song.SongId); }
    }

    private async Task<byte[]> PullPeerCustomsPakAsync(string peer, string selectedSecret, CancellationToken cancel, string? queuePeer)
    {
        using var resp = await SendChallengeHmacGetAsync(peer, "/api/download-customs-pak", selectedSecret,
            TimeSpan.FromSeconds(30), cancel: cancel, queuePeer: queuePeer);
        resp.EnsureSuccessStatusCode();
        var encPak = await resp.Content.ReadAsByteArrayAsync(cancel);
        return _security.DecryptPayload(encPak, selectedSecret);
    }

    // ==================== PAGE 5 EXTENSION: SYNCHRONIZED READY-UP, PARTY ROULETTE & SHOWCASE ====================
    private bool _isLocalLobbyReady => _ready.Local;
    private bool _isRemoteLobbyReady => _ready.Remote;

    private void UpdateLobbyReadyUi()
    {
        if (LocalReadyBadge != null && LocalReadyText != null)
        {
            LocalReadyBadge.Background = (WpfBrush)new BrushConverter().ConvertFromString(_isLocalLobbyReady ? "#065F46" : "#1E293B")!;
            LocalReadyText.Foreground = (WpfBrush)new BrushConverter().ConvertFromString(_isLocalLobbyReady ? "#34D399" : "#94A3B8")!;
            LocalReadyText.Text = _ready.Local && !_ready.Delivered ? "Waiting for confirmation…" : _isLocalLobbyReady ? "🟢 You: READY!" : "⚪ You: Not Ready";
        }

        if (RemoteReadyBadge != null && RemoteReadyText != null)
        {
            RemoteReadyBadge.Background = (WpfBrush)new BrushConverter().ConvertFromString(_isRemoteLobbyReady ? "#065F46" : "#1E293B")!;
            RemoteReadyText.Foreground = (WpfBrush)new BrushConverter().ConvertFromString(_isRemoteLobbyReady ? "#34D399" : "#94A3B8")!;
            RemoteReadyText.Text = _isRemoteLobbyReady ? "🟢 Friend: READY!" : "⚪ Friend: Waiting";
        }

        if (LobbyReadyBtn != null)
        {
            LobbyReadyBtn.Content = _isLocalLobbyReady ? "⚪ Cancel Ready" : "🟢 Ready Up";
            LobbyReadyBtn.Style = (Style)FindResource(_isLocalLobbyReady ? "OutlineButton" : "FlameButton");
        }
    }

    private async Task StartSynchronizedCountdownAsync()
    {
        if (!_ready.CanLaunch || _countdownRevision == _ready.Revision) return;
        var revision = _countdownRevision = _ready.Revision;

        try
        {
            if (StageCountdownOverlay != null)
            {
                StageCountdownOverlay.Visibility = Visibility.Visible;
            }
            AudioWaveformAndSfxService.PlayMetronomeClick();

            if (StageCountdownNumber != null) StageCountdownNumber.Text = "3";
            if (StageCountdownSub != null) StageCountdownSub.Text = "GET READY...";
            await Task.Delay(950);
            if (!CountdownCurrent(revision)) return;

            if (StageCountdownNumber != null) StageCountdownNumber.Text = "2";
            if (StageCountdownSub != null) StageCountdownSub.Text = "SET...";
            AudioWaveformAndSfxService.PlayMetronomeClick();
            await Task.Delay(950);
            if (!CountdownCurrent(revision)) return;

            if (StageCountdownNumber != null) StageCountdownNumber.Text = "1";
            if (StageCountdownSub != null) StageCountdownSub.Text = "ALMOST THERE...";
            AudioWaveformAndSfxService.PlayMetronomeClick();
            await Task.Delay(950);
            if (!CountdownCurrent(revision)) return;

            if (StageCountdownNumber != null) StageCountdownNumber.Text = "🎸";
            if (StageCountdownSub != null) StageCountdownSub.Text = "ROCK ON!";
            AudioWaveformAndSfxService.PlayCompilePowerChord();
            await Task.Delay(600);
            if (!CountdownCurrent(revision)) return;

            if (StageCountdownOverlay != null)
            {
                StageCountdownOverlay.Visibility = Visibility.Collapsed;
            }

            ResetReadiness();

            LaunchGh3(skipAudioAlert: true);
        }
        catch (Exception ex)
        {
            _logger.LogWarn($"[COUNTDOWN] Exception during countdown: {ex.Message}");
        }
        finally
        {
            if (_countdownRevision == revision && StageCountdownOverlay != null)
                StageCountdownOverlay.Visibility = Visibility.Collapsed;
        }
    }

    private string GetActivePeerFriendCode()
    {
        if (!string.IsNullOrWhiteSpace(_lastPeerFriendCode)) return _lastPeerFriendCode;
        if (TrustedFriendQuickCombo != null && TrustedFriendQuickCombo.SelectedIndex > 0 && TrustedFriendQuickCombo.SelectedIndex - 1 < _trustedDropdownEntries.Count)
        {
            return _trustedDropdownEntries[TrustedFriendQuickCombo.SelectedIndex - 1].FriendCode;
        }
        var addr = (PeerAddressBox?.Text ?? "").Trim();
        var friend = AppConfig.Current.Friends.FirstOrDefault(f =>
            (!string.IsNullOrEmpty(f.LastAddress) && f.LastAddress.TrimEnd('/').Equals(addr.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)) ||
            (_lastPeerManifest != null && f.Username.Equals(_lastPeerManifest.MachineName, StringComparison.OrdinalIgnoreCase)));
        return friend?.FriendCode ?? "";
    }

    private void PartyRouletteBtn_Click(object sender, RoutedEventArgs e)
    {
        var customs = _allSongs.Where(s => s.PakSizeBytes > 0 && !string.IsNullOrEmpty(s.SongId)).ToList();
        if (customs.Count == 0)
        {
            ShowStageToast("⚠️ NO CUSTOMS", "Install custom songs first to use Party Roulette!", "#F59E0B");
            return;
        }

        int seed = Random.Shared.Next(1000, 999999);
        var rng = new Random(seed);
        var picked = customs.OrderBy(_ => rng.Next()).Take(Math.Min(10, customs.Count)).ToList();
        var pickedIds = picked.Select(s => s.SongId).ToList();

        var peerCode = GetActivePeerFriendCode();
        var peerAddr = (PeerAddressBox?.Text ?? "").Trim();

        if (!string.IsNullOrWhiteSpace(peerCode) && FriendService.SignalingRelay != null)
        {
            _ = FriendService.SignalingRelay.SendRouletteRollPacketAsync(peerCode, AppConfig.Current.FriendCode, seed, pickedIds);
        }

        if (!string.IsNullOrWhiteSpace(peerAddr))
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    var payload = new { senderCode = AppConfig.Current.FriendCode, seed = seed, songIds = pickedIds };
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2.0));
                    using var client = new HttpClient(SignalingRelayService.CreateFastIPv4Handler());
                    await client.PostAsJsonAsync($"{peerAddr.TrimEnd('/')}/api/lobby/roulette-roll", payload, cts.Token);
                }
                catch { }
            });
        }

        ApplyLobbySetlistSelection(pickedIds);
        ShowStageToast("🎲 PARTY ROULETTE ROLLED!", $"Selected {picked.Count} randomized party tracks!", "#F97316");
        AudioWaveformAndSfxService.PlayStarPowerChime();
    }

    private void HandleRemotePeerRouletteRoll(string peerCode, int seed, List<string> songIds)
    {
        var friend = AppConfig.Current.Friends.FirstOrDefault(f => f.FriendCode.Equals(peerCode, StringComparison.OrdinalIgnoreCase));
        var name = friend?.Username ?? peerCode;

        if (songIds != null && songIds.Count > 0)
        {
            ApplyLobbySetlistSelection(songIds);
            ShowStageToast("🎲 PARTY ROULETTE SYNCED!", $"{name} rolled {songIds.Count} party tracks for your setlist!", "#F97316");
            AudioWaveformAndSfxService.PlayStarPowerChime();
        }
    }

    private void ApplyLobbySetlistSelection(List<string> songIds)
    {
        var idSet = songIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var s in _allSongs)
        {
            s.IsInLobbySetlist = idSet.Contains(s.SongId);
        }
        AppConfig.Current.LobbySetlistIds = songIds;
        AppConfig.Save();
        RefreshSongsList();
        UpdateLobbyCounters();
        if (_lastPeerManifest != null) RenderPeerLibrary();
    }

    public void RefreshShowcaseCombo()
    {
        if (AccountShowcaseCombo == null) return;
        AccountShowcaseCombo.SelectionChanged -= AccountShowcaseCombo_SelectionChanged;
        AccountShowcaseCombo.Items.Clear();

        AccountShowcaseCombo.Items.Add(new ComboBoxItem { Content = "(None - No Signature Track)", Tag = "" });
        int selIdx = 0;
        int idx = 1;
        var currentTitle = AppConfig.Current.ShowcaseSongTitle ?? "";
        var currentId = AppConfig.Current.ShowcaseSongId ?? "";

        foreach (var s in _allSongs)
        {
            AccountShowcaseCombo.Items.Add(new ComboBoxItem
            {
                Content = $"{s.Title} — {s.Artist}",
                Tag = s.SongId
            });
            if (!string.IsNullOrEmpty(currentId) && s.SongId.Equals(currentId, StringComparison.OrdinalIgnoreCase))
                selIdx = idx;
            else if (selIdx == 0 && !string.IsNullOrEmpty(currentTitle) && currentTitle.StartsWith(s.Title, StringComparison.OrdinalIgnoreCase))
                selIdx = idx;
            idx++;
        }

        AccountShowcaseCombo.SelectedIndex = selIdx;
        AccountShowcaseCombo.SelectionChanged += AccountShowcaseCombo_SelectionChanged;
    }

    private void AccountShowcaseCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (AccountShowcaseCombo?.SelectedItem is ComboBoxItem item)
        {
            var tag = item.Tag?.ToString() ?? "";
            if (string.IsNullOrEmpty(tag))
            {
                AppConfig.Current.ShowcaseSongId = "";
                AppConfig.Current.ShowcaseSongTitle = "";
            }
            else
            {
                var match = _allSongs.FirstOrDefault(s => s.SongId.Equals(tag, StringComparison.OrdinalIgnoreCase));
                if (match != null)
                {
                    AppConfig.Current.ShowcaseSongId = match.SongId;
                    AppConfig.Current.ShowcaseSongTitle = $"{match.Title} — {match.Artist}";
                }
            }
            AppConfig.Save();
            _ = BroadcastHeartbeatAsync(forceWrite: true);
            if (FriendService.SignalingRelay != null && AppConfig.Current.HasClaimedStageName)
                _ = FriendService.SignalingRelay.UpdateAccountProfileAsync(showcaseSong: AppConfig.Current.ShowcaseSongTitle ?? "");
        }
    }

    // ==================== PAGE 9: ACCOUNT & PROFILE HANDLERS ====================
    private void RefreshAccountPage()
    {
        if (AccountUsernameBox == null) return;
        AccountUsernameBox.Text = AppConfig.Current.Username;
        AccountFriendCodeBox.Text = AppConfig.Current.StreamerPrivacyMode ? "GH3-••••-••••" : AppConfig.Current.FriendCode;
        bool privateMode = AppConfig.Current.StreamerPrivacyMode;
        AccountEmailBox.Visibility = privateMode ? Visibility.Collapsed : Visibility.Visible;
        EmailPrivacyNotice.Visibility = privateMode ? Visibility.Visible : Visibility.Collapsed;
        AccountEmailBox.Text = privateMode ? "" : AppConfig.Current.Email ?? "";

        bool isProtected = !string.IsNullOrWhiteSpace(AppConfig.Current.AccountSecretProtected);
        AccountStatusBadgeText.Text = isProtected ? "✓ Account Protected" : "⚠️ Setup Incomplete — Set a Password";
        AccountStatusBadgeBorder.Background = GetFrozenBrush(isProtected ? "#064E3B" : "#451A03");
        AccountStatusBadgeBorder.BorderBrush = GetFrozenBrush(isProtected ? "#22C55E" : "#F59E0B");
        AccountStatusBadgeText.Foreground = GetFrozenBrush(isProtected ? "#6EE7B7" : "#FDE047");

        if (AccountCurrentPwPanel != null)
            AccountCurrentPwPanel.Visibility = isProtected ? Visibility.Visible : Visibility.Collapsed;

        var avImg = GetCachedAvatarImage(AppConfig.Current.AvatarBase64);
        if (AccountAvatarBrush != null && AccountAvatarRing != null && AccountAvatarFallbackEmoji != null)
        {
            AccountAvatarBrush.ImageSource = avImg;
            AccountAvatarRing.Visibility = avImg != null ? Visibility.Visible : Visibility.Collapsed;
            AccountAvatarFallbackEmoji.Visibility = avImg != null ? Visibility.Collapsed : Visibility.Visible;
        }

        string rawCodes = AppConfig.UnprotectSecret(AppConfig.Current.BackupCodesProtected);
        if (string.IsNullOrWhiteSpace(rawCodes))
        {
            AccountBackupCodesBox.Text = "(No backup codes generated yet — click 'Regenerate 5 Codes' or set a Password)";
        }
        else if (_backupCodesRevealed && !AppConfig.Current.StreamerPrivacyMode)
        {
            AccountBackupCodesBox.Text = rawCodes;
        }
        else
        {
            var lines = rawCodes.Split(new[] { '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries);
            AccountBackupCodesBox.Text = string.Join(Environment.NewLine, lines.Select((_, i) => $"Code #{i + 1}: ROCK-••••-••••-••••  (click Show to reveal)"));
        }

        AccountSecQ1Box.Text = AppConfig.Current.SecurityQuestion1 ?? "";
        AccountSecQ2Box.Text = AppConfig.Current.SecurityQuestion2 ?? "";
        AccountSecA1Box.Text = "";
        AccountSecA2Box.Text = "";
    }

    private async void AccountUploadAvatarBtn_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Choose Profile Photo (auto-cropped & compressed for cloud directory)",
            Filter = "Image Files (*.png;*.jpg;*.jpeg;*.webp;*.bmp)|*.png;*.jpg;*.jpeg;*.webp;*.bmp"
        };
        if (dlg.ShowDialog() != true) return;
        try
        {
            var b64 = SignalingRelayService.CompressAvatarImageFileToBase64(dlg.FileName);
            if (string.IsNullOrWhiteSpace(b64))
            {
                ShowStageToast("⚠️ AVATAR ERROR", "Could not compress selected image.", "#EF4444");
                return;
            }
            AppConfig.Current.AvatarBase64 = b64;
            AppConfig.Save();
            RefreshAllUiState();
            if (FriendService.SignalingRelay != null && AppConfig.Current.HasClaimedStageName)
            {
                var (ok, msg) = await FriendService.SignalingRelay.UpdateAccountProfileAsync(avatarB64: b64, includeCatalog: true);
                ShowStageToast(ok ? "📷 PHOTO UPDATED" : "⚠️ SYNC NOTE", ok ? "Profile photo saved and synced to friends!" : msg, ok ? "#22C55E" : "#F59E0B");
            }
            else
            {
                await BroadcastHeartbeatAsync(forceWrite: true);
                ShowStageToast("📷 PHOTO SAVED", "Profile photo saved locally!", "#22C55E");
            }
        }
        catch (Exception ex)
        {
            ShowStageToast("⚠️ AVATAR ERROR", ex.Message, "#EF4444");
        }
    }

    private async void AccountRemoveAvatarBtn_Click(object sender, RoutedEventArgs e)
    {
        AppConfig.Current.AvatarBase64 = "";
        AppConfig.Save();
        RefreshAllUiState();
        if (FriendService.SignalingRelay != null && AppConfig.Current.HasClaimedStageName)
            await FriendService.SignalingRelay.UpdateAccountProfileAsync(avatarB64: "");
        ShowStageToast("📷 PHOTO REMOVED", "Profile photo cleared.", "#94A3B8");
    }

    private async void AccountCheckUsernameBtn_Click(object sender, RoutedEventArgs e)
    {
        if (FriendService.SignalingRelay == null) return;
        var (ok, avail, _) = await FriendService.SignalingRelay.CheckUsernameAvailabilityAsync(AccountUsernameBox.Text);
        if (!ok)
        {
            AccountUsernameStatusText.Text = "Enter at least 2 characters.";
            AccountUsernameStatusText.Foreground = GetFrozenBrush("#F59E0B");
            return;
        }
        AccountUsernameStatusText.Text = avail ? "✓ Stage Name is available!" : "✗ Already claimed by another player.";
        AccountUsernameStatusText.Foreground = GetFrozenBrush(avail ? "#22C55E" : "#EF4444");
    }

    private async void AccountSaveProfileBtn_Click(object sender, RoutedEventArgs e)
    {
        var newName = (AccountUsernameBox.Text ?? "").Trim();
        if (newName.Length < 2)
        {
            AccountUsernameStatusText.Text = "Stage Name must be at least 2 characters.";
            AccountUsernameStatusText.Foreground = GetFrozenBrush("#EF4444");
            return;
        }

        string profileEmail = (AppConfig.Current.StreamerPrivacyMode ? AppConfig.Current.Email : AccountEmailBox.Text)?.Trim() ?? "";
        AccountSaveProfileBtn.IsEnabled = false;
        try
        {
            if (FriendService.SignalingRelay != null && AppConfig.Current.HasClaimedStageName)
            {
                var (ok, msg) = await FriendService.SignalingRelay.UpdateAccountProfileAsync(
                    newUsername: newName,
                    showcaseSong: AppConfig.Current.ShowcaseSongTitle ?? "",
                    avatarB64: AppConfig.Current.AvatarBase64 ?? "",
                    includeCatalog: true,
                    email: profileEmail);
                if (ok)
                {
                    AppConfig.Current.Email = profileEmail.ToLowerInvariant();
                    AppConfig.Save();
                }
                AccountUsernameStatusText.Text = msg;
                AccountUsernameStatusText.Foreground = GetFrozenBrush(ok ? "#22C55E" : "#EF4444");
                if (ok)
                {
                    RefreshAllUiState();
                    ShowStageToast("✓ PROFILE SYNCED", $"Updated '{newName}' and notified online friends!", "#22C55E");
                }
            }
            else
            {
                var (ok, err) = await _friends.SaveProfileAsync(newName);
                AccountUsernameStatusText.Text = ok ? "Saved locally. Set a Password below to finish claiming your name!" : err;
                AccountUsernameStatusText.Foreground = GetFrozenBrush(ok ? "#22C55E" : "#EF4444");
                if (ok)
                {
                    AppConfig.Current.Email = profileEmail.ToLowerInvariant();
                    AppConfig.Save();
                    RefreshAllUiState();
                }
            }
        }
        finally
        {
            AccountSaveProfileBtn.IsEnabled = true;
        }
    }

    private bool _syncingAccountPwFields = false;

    private string ReadPwField(System.Windows.Controls.PasswordBox pw, System.Windows.Controls.TextBox plain)
        => plain.Visibility == Visibility.Visible ? plain.Text : pw.Password;

    private void AccountTogglePwVisibility_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button btn || btn.Tag is not string tag) return;
        (System.Windows.Controls.PasswordBox pw, System.Windows.Controls.TextBox plain) = tag switch
        {
            "cur" => (AccountCurrentPwBox, AccountCurrentPwPlain),
            "new" => (AccountNewPwBox, AccountNewPwPlain),
            _ => (AccountConfirmPwBox, AccountConfirmPwPlain)
        };
        _syncingAccountPwFields = true;
        if (plain.Visibility == Visibility.Visible)
        {
            pw.Password = plain.Text;
            plain.Visibility = Visibility.Collapsed;
            pw.Visibility = Visibility.Visible;
            btn.Content = "👁";
        }
        else
        {
            plain.Text = pw.Password;
            pw.Visibility = Visibility.Collapsed;
            plain.Visibility = Visibility.Visible;
            btn.Content = "🙈";
        }
        _syncingAccountPwFields = false;
    }

    private void AccountPwInput_Changed(object sender, RoutedEventArgs e)
    {
        if (_syncingAccountPwFields) return;
        _syncingAccountPwFields = true;
        AccountCurrentPwPlain.Text = AccountCurrentPwBox.Password;
        AccountNewPwPlain.Text = AccountNewPwBox.Password;
        AccountConfirmPwPlain.Text = AccountConfirmPwBox.Password;
        _syncingAccountPwFields = false;
        UpdateAccountPwMatchPrompt();
    }

    private void AccountPwPlain_Changed(object sender, TextChangedEventArgs e)
    {
        if (_syncingAccountPwFields) return;
        _syncingAccountPwFields = true;
        AccountCurrentPwBox.Password = AccountCurrentPwPlain.Text;
        AccountNewPwBox.Password = AccountNewPwPlain.Text;
        AccountConfirmPwBox.Password = AccountConfirmPwPlain.Text;
        _syncingAccountPwFields = false;
        UpdateAccountPwMatchPrompt();
    }

    private void UpdateAccountPwMatchPrompt()
    {
        if (AccountPwMatchPrompt == null) return;
        var np = ReadPwField(AccountNewPwBox, AccountNewPwPlain);
        var cf = ReadPwField(AccountConfirmPwBox, AccountConfirmPwPlain);
        if (string.IsNullOrEmpty(cf))
        {
            AccountPwMatchPrompt.Visibility = Visibility.Collapsed;
            return;
        }
        AccountPwMatchPrompt.Visibility = Visibility.Visible;
        if (np == cf)
        {
            AccountPwMatchPrompt.Text = "✓ Passwords match";
            AccountPwMatchPrompt.Foreground = GetFrozenBrush("#22C55E");
        }
        else
        {
            AccountPwMatchPrompt.Text = "✗ Passwords do not match";
            AccountPwMatchPrompt.Foreground = GetFrozenBrush("#EF4444");
        }
    }

    private async void AccountSavePasswordBtn_Click(object sender, RoutedEventArgs e)
    {
        if (FriendService.SignalingRelay == null) return;
        var cur = ReadPwField(AccountCurrentPwBox, AccountCurrentPwPlain).Trim();
        var np = ReadPwField(AccountNewPwBox, AccountNewPwPlain).Trim();
        var cf = ReadPwField(AccountConfirmPwBox, AccountConfirmPwPlain).Trim();
        bool hasExistingPw = !string.IsNullOrWhiteSpace(AppConfig.Current.AccountSecretProtected);

        if (AccountCurrentPwErrStar != null) AccountCurrentPwErrStar.Visibility = (hasExistingPw && string.IsNullOrEmpty(cur)) ? Visibility.Visible : Visibility.Collapsed;
        if (AccountNewPwErrStar != null) AccountNewPwErrStar.Visibility = np.Length < 4 ? Visibility.Visible : Visibility.Collapsed;
        if (AccountConfirmPwErrStar != null) AccountConfirmPwErrStar.Visibility = (np != cf || cf.Length < 4) ? Visibility.Visible : Visibility.Collapsed;

        if (hasExistingPw && string.IsNullOrEmpty(cur))
        {
            ShowStageToast("⚠️ CURRENT PASSWORD REQUIRED", "Enter your current password (*).", "#F59E0B");
            return;
        }
        if (np.Length < 4)
        {
            ShowStageToast("⚠️ PASSWORD TOO SHORT", "Password must be at least 4 characters (*).", "#F59E0B");
            return;
        }
        if (np != cf)
        {
            UpdateAccountPwMatchPrompt();
            ShowStageToast("⚠️ MISMATCH", "New Password and Confirm Password do not match.", "#EF4444");
            return;
        }

        AccountSavePasswordBtn.IsEnabled = false;
        try
        {
            bool ok;
            string msg;
            if (!hasExistingPw)
            {
                var codes = SignalingRelayService.GenerateBackupCodes(5);
                var sName = AccountUsernameBox.Text.Trim();
                (ok, msg) = await FriendService.SignalingRelay.SetupOrClaimAccountAsync(
                    sName,
                    np,
                    codes,
                    AccountSecQ1Box.Text.Trim(),
                    AccountSecA1Box.Text.Trim(),
                    AccountSecQ2Box.Text.Trim(),
                    AccountSecA2Box.Text.Trim());
                if (ok)
                {
                    _backupCodesRevealed = false;
                    ShowPostSignupBackupCodesDialog(sName, codes);
                }
            }
            else
            {
                (ok, msg) = await FriendService.SignalingRelay.UpdateAccountProfileAsync(
                    newPassword: np,
                    currentPassword: cur,
                    includeCatalog: true);
            }

            if (ok)
            {
                _syncingAccountPwFields = true;
                AccountCurrentPwBox.Password = ""; AccountCurrentPwPlain.Text = "";
                AccountNewPwBox.Password = ""; AccountNewPwPlain.Text = "";
                AccountConfirmPwBox.Password = ""; AccountConfirmPwPlain.Text = "";
                _syncingAccountPwFields = false;
                if (AccountPwMatchPrompt != null) AccountPwMatchPrompt.Visibility = Visibility.Collapsed;
                RefreshAllUiState();
                ShowStageToast("🔐 PASSWORD SAVED", msg, "#22C55E");
            }
            else
            {
                if (hasExistingPw && msg.Contains("Current password", StringComparison.OrdinalIgnoreCase) && AccountCurrentPwErrStar != null)
                    AccountCurrentPwErrStar.Visibility = Visibility.Visible;
                ShowStageToast("❌ PASSWORD UPDATE FAILED", msg, "#EF4444");
            }
        }
        finally
        {
            AccountSavePasswordBtn.IsEnabled = true;
        }
    }

    private void AccountDownloadBackupBtn_Click(object sender, RoutedEventArgs e)
        => SaveBackupCodesToTxtFile(AppConfig.UnprotectSecret(AppConfig.Current.BackupCodesProtected));

    private void AccountToggleBackupBtn_Click(object sender, RoutedEventArgs e)
    {
        if (AppConfig.Current.StreamerPrivacyMode)
        {
            ShowStageToast("Streamer privacy", "Turn off privacy mode to reveal recovery codes.");
            return;
        }
        _backupCodesRevealed = !_backupCodesRevealed;
        RefreshAccountPage();
    }

    private void AccountCopyBackupBtn_Click(object sender, RoutedEventArgs e)
    {
        var rawCodes = AppConfig.UnprotectSecret(AppConfig.Current.BackupCodesProtected);
        if (string.IsNullOrWhiteSpace(rawCodes))
        {
            ShowStageToast("NO BACKUP CODES", "Generate backup codes first.", "#F59E0B");
            return;
        }
        System.Windows.Clipboard.SetText(rawCodes);
        ShowStageToast("📋 COPIED", "All Backup Codes copied to clipboard!", "#22C55E");
    }

    private async void AccountRegenBackupBtn_Click(object sender, RoutedEventArgs e)
    {
        if (FriendService.SignalingRelay == null) return;
        if (string.IsNullOrWhiteSpace(AppConfig.Current.AccountSecretProtected))
        {
            ShowStageToast("SET PASSWORD FIRST", "Set a Password first to protect and link Backup Codes.", "#F59E0B");
            return;
        }
        var codes = SignalingRelayService.GenerateBackupCodes(5);
        AccountRegenBackupBtn.IsEnabled = false;
        var (ok, msg) = await FriendService.SignalingRelay.UpdateAccountProfileAsync(newBackupCodes: codes);
        AccountRegenBackupBtn.IsEnabled = true;
        if (ok)
        {
            _backupCodesRevealed = false;
            RefreshAccountPage();
            ShowStageToast("🛡️ BACKUP CODES REGENERATED", "Generated 5 fresh backup codes — copy and save them safely!", "#22C55E");
        }
        else
        {
            ShowStageToast("❌ FAILED", msg, "#EF4444");
        }
    }

    private async void AccountSaveQuestionsBtn_Click(object sender, RoutedEventArgs e)
    {
        if (FriendService.SignalingRelay == null) return;
        if (string.IsNullOrWhiteSpace(AccountSecQ1Box.Text) || string.IsNullOrWhiteSpace(AccountSecA1Box.Text))
        {
            ShowStageToast("⚠️ QUESTION & ANSWER REQUIRED", "Enter Security Question 1 and Answer 1.", "#F59E0B");
            return;
        }
        AccountSaveQuestionsBtn.IsEnabled = false;
        var (ok, msg) = await FriendService.SignalingRelay.UpdateAccountProfileAsync(
            secQ1: AccountSecQ1Box.Text.Trim(),
            secA1: AccountSecA1Box.Text.Trim(),
            secQ2: AccountSecQ2Box.Text.Trim(),
            secA2: AccountSecA2Box.Text.Trim());
        AccountSaveQuestionsBtn.IsEnabled = true;
        if (ok)
        {
            RefreshAccountPage();
            ShowStageToast("❓ SECURITY QUESTIONS SAVED", "Self-service recovery questions saved!", "#22C55E");
        }
        else
        {
            ShowStageToast("❌ FAILED", msg, "#EF4444");
        }
    }

    private void AccountSignOutBtn_Click(object sender, RoutedEventArgs e)
    {
        var confirm = WpfMessageBox.Show(
            "Sign out of your current Stage Name session on this PC?\n\n" +
            "Your local Guitar Hero III custom songs will NOT be touched. You can sign back in anytime using your Stage Name & Password, Backup Code, or Security Questions.",
            "Sign Out of GH3-Sync Account",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;

        AppConfig.SignOutCurrentAccount();
        _backupCodesRevealed = false;
        FriendService.SignalingRelay?.Stop();
        FriendService.SignalingRelay?.Start();
        RefreshAllUiState();
        ShowStageToast("🚪 SIGNED OUT", "Signed out cleanly. You can sign back in anytime.", "#38BDF8");
        OpenAccountClaimOrRecoveryDialog(1);
    }

    private void PreviewShowcaseBtn_Click(object sender, RoutedEventArgs e)
    {
        var songId = AppConfig.Current.ShowcaseSongId;
        var song = _allSongs.FirstOrDefault(s => s.SongId.Equals(songId, StringComparison.OrdinalIgnoreCase));
        if (song != null)
        {
            var audio = Gh3Service.FindSongAudioPath(song);
            if (!string.IsNullOrEmpty(audio) && File.Exists(audio))
            {
                PlayAudioPreview(audio, song.Title, song, false);
                ShowStageToast("🎸 SHOWCASE PREVIEW", $"Playing '{song.Title}' signature preview...", "#38BDF8");
            }
            else
            {
                ShowStageToast("⚠️ AUDIO NOT FOUND", "Audio file for signature track could not be found.", "#F59E0B");
            }
        }
        else
        {
            ShowStageToast("ℹ️ NO SIGNATURE TRACK", "Select a signature track in your profile first!", "#94A3B8");
        }
    }

    private Task BroadcastHeartbeatAsync(bool forceWrite = false)
    {
        if (FriendService.SignalingRelay != null && !string.IsNullOrWhiteSpace(AppConfig.Current.FriendCode))
        {
            var bestAddr = FriendService.BestAddressProvider?.Invoke() ?? "";
            return FriendService.SignalingRelay.PublishHeartbeatAsync(AppConfig.Current.FriendCode, AppConfig.Current.Username, bestAddr, null, forceWrite);
        }
        return Task.CompletedTask;
    }

    // ==================== PAGE 6: IMPORT & CLONE HERO CONVERTER ====================
    private async void ImportCloneHeroFolderBtn_Click(object sender, RoutedEventArgs e)
    {
        using var fbd = new WinForms.FolderBrowserDialog { Description = "Select Clone Hero / YARG Song Folder" };
        if (fbd.ShowDialog() == WinForms.DialogResult.OK)
            await RunCloneHeroImportAsync(fbd.SelectedPath);
    }

    private void OpenLibraryMigrationBtn_Click(object sender, RoutedEventArgs e)
    {
        var wizard = new LibraryMigrationWindow(_gh3, _cloneHero) { Owner = this };
        EnableDialogPad(wizard);
        wizard.ShowDialog();
        if (wizard.ImportedCount > 0)
            RefreshSongsList();
    }

    private async void ImportCloneHeroZipBtn_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Select Clone Hero / Chorus Encore (.sng or .zip)",
            Filter = "Clone Hero / Chorus Packages (*.sng;*.zip)|*.sng;*.zip|SNG Packages (*.sng)|*.sng|ZIP Archives (*.zip)|*.zip|All Files (*.*)|*.*"
        };
        if (dlg.ShowDialog() == true)
            await RunCloneHeroImportAsync(dlg.FileName);
    }

    private async Task<bool> RunCloneHeroImportAsync(string path)
    {
        ChImportProgress.Visibility = Visibility.Visible;
        ChImportProgress.Value = 5;
        ChImportStatusText.Text = $"Starting Clone Hero conversion ({Path.GetFileName(path)})...";
        PageImport_StageHud.Report(5, "CONVERTING CLONE HERO / YARG PACKAGE", $"Loading {Path.GetFileName(path)}...");

        var res = await _cloneHero.ImportFromZipOrFolderAsync(path, autoCompile: true, (pct, msg) => Dispatcher.Invoke(() =>
        {
            ChImportProgress.Value = pct;
            ChImportStatusText.Text = msg;
            PageImport_StageHud.Report(pct, "CONVERTING CLONE HERO / YARG PACKAGE", msg);
        }));

        ChImportProgress.Visibility = Visibility.Collapsed;
        ChImportStatusText.Text = res.Message;
        if (res.Success)
        {
            PageImport_StageHud.Finish($"Imported: {res.Message}");
            RefreshSongsList();
        }
        else
        {
            PageImport_StageHud.SetError("IMPORT FAILED", res.Message);
        }
        return res.Success;
    }

    private void ImportArchiveBtn_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Import GH3-Sync Archive",
            Filter = "GH3 Archives (*.gh3pack;*.gh3song;*.sgh;*.zip)|*.gh3pack;*.gh3song;*.sgh;*.zip|All Files (*.*)|*.*"
        };
        if (dlg.ShowDialog() == true) ImportStandardArchive(dlg.FileName);
    }

    private void ImportStandardArchive(string filePath)
    {
        PageImport_StageHud.Report(20, "IMPORTING GH3 ARCHIVE", $"Validating {Path.GetFileName(filePath)}...");
        try
        {
            _saves.BackupCurrentSaves("Before-Archive-Import");
            var bytes = File.ReadAllBytes(filePath);
            PageImport_StageHud.Report(60, "EXTRACTING ARCHIVE", "Extracting chart midis, FSV video, and Vorbis audio streams...");
            int count = _gh3.ImportArchiveFile(bytes, Path.GetFileName(filePath), _logger);
            ImportStatusText.Text = $"Imported {count} custom song(s) from '{Path.GetFileName(filePath)}'.";
            PageImport_StageHud.Finish($"Imported {count} custom song(s) cleanly!");
            RefreshSongsList();
            RefreshSaveBackups();
        }
        catch (Exception ex)
        {
            PageImport_StageHud.SetError("IMPORT FAILED", ex.Message);
            ImportStatusText.Text = $"Import failed: {ex.Message}";
        }
    }

    // ==================== PAGE 7: CAREER SAVES (PAIRED PROFILE SNAPSHOTS) ====================
    private void RefreshSaveBackups()
    {
        SaveBackupsListPanel.Children.Clear();
        var backups = _saves.GetBackups();
        if (backups.Count == 0)
        {
            SaveBackupsListPanel.Children.Add(new Border
            {
                Style = (Style)FindResource("GhCard"),
                Child = new TextBlock { Text = "No career profile snapshots saved yet.", Foreground = (WpfBrush)FindResource("TextMuted") }
            });
            return;
        }

        foreach (var b in backups)
        {
            var card = new Border { Style = (Style)FindResource("GhCard"), Padding = new Thickness(12), Margin = new Thickness(0, 0, 0, 8) };
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            bool isVanilla = b.IsVanillaSave || !b.IncludesCustomsPak;
            string tagLabel = isVanilla ? "[Vanilla GH3 Only]" : "[Custom-Ready]";

            var stack = new StackPanel();
            stack.Children.Add(new TextBlock { Text = $"{b.ProfileName}  {tagLabel}", FontSize = 14, FontWeight = FontWeights.Bold, Foreground = (WpfBrush)FindResource("TextPrimary") });
            stack.Children.Add(new TextBlock
            {
                Text = $"{b.Timestamp}  •  {b.FileCount} file(s)  •  " +
                    (b.FileHashes == null ? "Legacy snapshot" : $"{b.TotalBytes / 1048576d:F2} MB • SHA-256 recorded") +
                    (isVanilla ? " • Vanilla saves require unmodded GH3" : " • Paired setlist"),
                TextWrapping = TextWrapping.Wrap,
                FontSize = 11.5,
                Foreground = (WpfBrush)FindResource(isVanilla ? "CardWarnTitle" : "CardSuccessTitle")
            });
            Grid.SetColumn(stack, 0);
            grid.Children.Add(stack);

            var btns = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var verify = ActionButton("Verify", () =>
            {
                try { PageSaves_StageHud.Finish(SaveManager.VerifySnapshot(b.Path)); }
                catch (Exception ex) { PageSaves_StageHud.SetError("SNAPSHOT CHECK FAILED", ex.Message); }
            });
            btns.Children.Add(verify);
            var restoreBtn = new System.Windows.Controls.Button { Content = "Restore", Style = (Style)FindResource(isVanilla ? "OutlineButton" : "GreenButton"), Margin = new Thickness(0, 0, 6, 0) };
            restoreBtn.Click += (_, _) =>
            {
                string prompt = isVanilla
                    ? $"Restore [Vanilla GH3 Only] backup '{b.ProfileName}'?\n\n⚠️ Note: Vanilla saves are intended for unmodded vanilla GH3. If you launch BetterGH3 / custom songs with a vanilla save, GH3 will ask to reset it."
                    : $"Restore [Custom-Ready] snapshot '{b.ProfileName}'?\n\nThis restores BOTH your career save (s000.d / toc.dat) AND its matching customs.pak.xen setlist from {b.Timestamp}.";
                if (WpfMessageBox.Show(prompt, "Restore Career Profile", MessageBoxButton.YesNo, isVanilla ? MessageBoxImage.Warning : MessageBoxImage.Question) != MessageBoxResult.Yes)
                    return;

                PageSaves_StageHud.Report(40, "RESTORING CAREER PROFILE", $"Restoring '{b.ProfileName}' and matching customs setlist...");
                if (_saves.RestoreBackup(b.BackupId, _gh3.GamePath))
                {
                    PageSaves_StageHud.Finish($"Restored '{b.ProfileName}' cleanly!");
                    WpfMessageBox.Show($"Restored '{b.ProfileName}' cleanly!", "Profile Restored", MessageBoxButton.OK, MessageBoxImage.Information);
                    RefreshSongsList();
                }
                else
                {
                    PageSaves_StageHud.SetError("RESTORE FAILED", "Could not restore paired snapshot.");
                }
            };
            var delBtn = new System.Windows.Controls.Button { Content = "Delete", Style = (Style)FindResource("OutlineButton") };
            delBtn.Click += (_, _) => { _saves.DeleteBackup(b.BackupId); RefreshSaveBackups(); };

            btns.Children.Add(restoreBtn);
            btns.Children.Add(delBtn);
            Grid.SetColumn(btns, 1);
            grid.Children.Add(btns);

            card.Child = grid;
            SaveBackupsListPanel.Children.Add(card);
        }
    }

    private void BackupSaveNowBtn_Click(object sender, RoutedEventArgs e)
    {
        var name = string.IsNullOrWhiteSpace(SaveProfileNameBox.Text) ? "Career Profile" : SaveProfileNameBox.Text.Trim();
        PageSaves_StageHud.Report(35, "CREATING CAREER BACKUP", $"Capturing paired profile snapshot '{name}'...");
        try
        {
            var b = _saves.BackupCurrentSaves(name, name, _gh3.GamePath);
            RefreshSaveBackups();
            PageSaves_StageHud.Finish(SaveManager.VerifySnapshot(b.Path));
            WpfMessageBox.Show($"Saved '{b.ProfileName}' ({b.FileCount} files, customs.pak paired: {b.IncludesCustomsPak}).",
                "Profile Snapshot Saved", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex) { PageSaves_StageHud.SetError("BACKUP FAILED", ex.Message); }
    }

    private void RestoreLatestSaveBtn_Click(object sender, RoutedEventArgs e)
    {
        if (WpfMessageBox.Show("Replace current career files with the newest snapshot and its paired setlist, if present?",
            "Restore latest snapshot", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        PageSaves_StageHud.Report(40, "RESTORING LATEST SNAPSHOT", "Checking the latest career profile…");
        if (_saves.RestoreLatestBackup(_gh3.GamePath))
        {
            PageSaves_StageHud.Finish("Restored latest paired career snapshot!");
            WpfMessageBox.Show("Restored latest paired career snapshot cleanly!", "Restored", MessageBoxButton.OK, MessageBoxImage.Information);
            RefreshSongsList();
        }
        else
        {
            PageSaves_StageHud.SetError("RESTORE FAILED", "Check the snapshot, game folder and Logs.");
            WpfMessageBox.Show("No snapshots available to restore.", "Restore", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    // ==================== PAGE 8: SETTINGS, THEMES, UPDATES & ABOUT ====================
    private void RefreshLogsBtn_Click(object sender, RoutedEventArgs e) => RefreshLogs();
    private void RefreshLogs()
    {
        try
        {
            LogsViewerBox.Text = _logger.ReadRecentLogs(150);
            LogsViewerBox.ScrollToEnd();
        }
        catch { }
    }

    private void GameConfigBtn_Click(object sender, RoutedEventArgs e)
    {
        NavSettings.IsChecked = true;
    }

    private void SettingsSubTab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button btn || btn.Tag is not string tag) return;
        SettingsSubGeneral.Visibility = tag == "general" ? Visibility.Visible : Visibility.Collapsed;
        SettingsSubAppearance.Visibility = tag == "appearance" ? Visibility.Visible : Visibility.Collapsed;
        SettingsSubBetterGh3.Visibility = tag == "bettergh3" ? Visibility.Visible : Visibility.Collapsed;
        SettingsSubSecurity.Visibility = tag == "security" ? Visibility.Visible : Visibility.Collapsed;
        SettingsSubUpdates.Visibility = tag == "updates" ? Visibility.Visible : Visibility.Collapsed;
        SettingsSubHowTo.Visibility = tag == "howto" ? Visibility.Visible : Visibility.Collapsed;
        SettingsSubCredits.Visibility = tag == "credits" ? Visibility.Visible : Visibility.Collapsed;
        SettingsSubLogs.Visibility = tag == "logs" ? Visibility.Visible : Visibility.Collapsed;

        TabSetGeneralBtn.Style = (Style)FindResource(tag == "general" ? "FlameButton" : "OutlineButton");
        TabSetAppearanceBtn.Style = (Style)FindResource(tag == "appearance" ? "FlameButton" : "OutlineButton");
        TabSetBetterGh3Btn.Style = (Style)FindResource(tag == "bettergh3" ? "FlameButton" : "OutlineButton");
        TabSetSecurityBtn.Style = (Style)FindResource(tag == "security" ? "FlameButton" : "OutlineButton");
        TabSetUpdatesBtn.Style = (Style)FindResource(tag == "updates" ? "FlameButton" : "OutlineButton");
        TabSetHowToBtn.Style = (Style)FindResource(tag == "howto" ? "FlameButton" : "OutlineButton");
        TabSetCreditsBtn.Style = (Style)FindResource(tag == "credits" ? "FlameButton" : "OutlineButton");
        TabSetLogsBtn.Style = (Style)FindResource(tag == "logs" ? "FlameButton" : "OutlineButton");

        UIElement activeSub = tag switch
        {
            "appearance" => SettingsSubAppearance,
            "bettergh3" => SettingsSubBetterGh3,
            "security" => SettingsSubSecurity,
            "updates" => SettingsSubUpdates,
            "howto" => SettingsSubHowTo,
            "credits" => SettingsSubCredits,
            "logs" => SettingsSubLogs,
            _ => SettingsSubGeneral
        };
        AnimatePanelEntrance(activeSub);

        if (tag == "bettergh3") { RefreshBetterGh3Plugins(); RefreshHighwaySkins(); }
        if (tag == "security") RefreshSecurityAuditPanel();
        if (tag == "logs") RefreshLogs();
    }

    // ==================== SECURITY & PRIVACY DASHBOARD ====================
    private void RefreshSecurityAuditPanel()
    {
        if (HostFingerprintText != null)
            HostFingerprintText.Text = "Local P2P Network: Online & Protected  •  Zero external cloud exposure";
        if (SecurityBlockedPanel == null || SecurityAuditBox == null) return;
        SecurityBlockedPanel.Children.Clear();

        var blocked = _security.GetBlockedIps();
        if (blocked.Count == 0)
        {
            SecurityBlockedPanel.Children.Add(new TextBlock
            {
                Text = "✓ No blocked or banned IPs right now.",
                FontSize = 12,
                Foreground = (WpfBrush)FindResource("CardSuccessTitle"),
                Margin = new Thickness(0, 2, 0, 4)
            });
        }
        else
        {
            foreach (var rec in blocked)
            {
                var row = new Border
                {
                    Background = (WpfBrush)FindResource("BgCardHover"),
                    BorderBrush = (WpfBrush)FindResource("CardDangerBorder"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(7),
                    Padding = new Thickness(10, 6, 10, 6),
                    Margin = new Thickness(0, 0, 0, 5)
                };
                var dp = new DockPanel();
                var unbanBtn = new System.Windows.Controls.Button
                {
                    Content = "Unban",
                    Style = (Style)FindResource("OutlineButton"),
                    Padding = new Thickness(10, 3, 10, 3)
                };
                unbanBtn.Click += (_, _) =>
                {
                    _security.UnbanIp(rec.IpAddress);
                    RefreshSecurityAuditPanel();
                    ShowStageToast("🔓 IP UNBANNED", $"Removed block for {rec.IpAddress}.", "#22C55E");
                };
                DockPanel.SetDock(unbanBtn, Dock.Right);
                dp.Children.Add(unbanBtn);
                dp.Children.Add(new TextBlock
                {
                    Text = $"{rec.IpAddress}  •  {(rec.IsManualBan ? "Manual Ban" : $"{rec.Attempts}/5 Failed Auth")}  •  {rec.Reason}",
                    FontSize = 12,
                    Foreground = (WpfBrush)FindResource("CardDangerFg"),
                    VerticalAlignment = VerticalAlignment.Center
                });
                row.Child = dp;
                SecurityBlockedPanel.Children.Add(row);
            }
        }

        var events = _security.GetRecentAuditEntries();
        SecurityAuditBox.Text = events.Count > 0
            ? string.Join(Environment.NewLine, events)
            : "No security events recorded in this session yet.";
    }

    private void RefreshSecurityAuditBtn_Click(object sender, RoutedEventArgs e)
    {
        RefreshSecurityAuditPanel();
        ShowStageToast("🔒 SECURITY AUDIT REFRESHED", "Live IP blocklist & auth audit updated.", "#38BDF8");
    }

    private void RotateCredentialsBtn_Click(object sender, RoutedEventArgs e)
    {
        var confirm = WpfMessageBox.Show(
            "Rotate ALL P2P Credentials?\n\n" +
            "This will immediately:\n" +
            "• Generate a brand new 6-digit Session Pairing PIN\n" +
            "• Revoke all active 4-Hour Expiring Invite tokens\n" +
            "• Rotate every Trusted Friend's Trust Token (you'll share updated invite codes with them)\n\n" +
            "Continue?",
            "Rotate Security Credentials",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes) return;

        var msg = _security.RotateSessionCredentials(_friends);
        SecurityActionStatusText.Text = msg;
        RefreshNetworkSummary();
        RefreshFriendsList();
        RefreshTrustedFriendDropdown();
        RefreshSecurityAuditPanel();
        ShowStageToast("🔒 CREDENTIALS ROTATED!", $"New PIN: {_security.PairingPin} • All old invites revoked.", "#22C55E");
    }

    private void ManualBanIpBtn_Click(object sender, RoutedEventArgs e)
    {
        var ip = (ManualBanIpBox.Text ?? "").Trim();
        if (string.IsNullOrWhiteSpace(ip)) return;
        if (SecurityService.IsLoopbackIp(ip))
        {
            WpfMessageBox.Show("Cannot ban localhost (127.0.0.1 / ::1).", "IP Ban", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        _security.BanIp(ip);
        ManualBanIpBox.Text = "";
        RefreshSecurityAuditPanel();
        ShowStageToast("🚫 IP BANNED", $"Blocked {ip} from all P2P endpoints.", "#EF4444");
    }

    private string? PromptPassphraseDialog(string title, string subtitle, bool requireConfirm)
    {
        var dlg = new Window
        {
            Title = title,
            Width = 440,
            Height = requireConfirm ? 270 : 215,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            ResizeMode = ResizeMode.NoResize,
            Background = new SolidColorBrush(WpfColor.FromRgb(17, 19, 27)),
            Foreground = System.Windows.Media.Brushes.White
        };

        string? result = null;
        var stack = new StackPanel { Margin = new Thickness(20) };
        stack.Children.Add(new TextBlock { Text = title, FontSize = 15, FontWeight = FontWeights.Bold });
        stack.Children.Add(new TextBlock { Text = subtitle, FontSize = 12, Foreground = (WpfBrush)FindResource("TextMuted"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 12) });

        var pw1 = new PasswordBox { Margin = new Thickness(0, 0, 0, 8), Padding = new Thickness(8, 5, 8, 5) };
        stack.Children.Add(pw1);

        PasswordBox? pw2 = null;
        if (requireConfirm)
        {
            stack.Children.Add(new TextBlock { Text = "Confirm Passphrase:", FontSize = 11.5, Foreground = (WpfBrush)FindResource("TextMuted"), Margin = new Thickness(0, 0, 0, 4) });
            pw2 = new PasswordBox { Margin = new Thickness(0, 0, 0, 10), Padding = new Thickness(8, 5, 8, 5) };
            stack.Children.Add(pw2);
        }

        var btnRow = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = System.Windows.HorizontalAlignment.Right, Margin = new Thickness(0, 6, 0, 0) };
        var okBtn = new System.Windows.Controls.Button { Content = "Continue", Style = (Style)FindResource("FlameButton") };
        okBtn.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(pw1.Password) || pw1.Password.Length < 6)
            {
                WpfMessageBox.Show("Passphrase must be at least 6 characters long.", "Passphrase", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (requireConfirm && pw1.Password != pw2!.Password)
            {
                WpfMessageBox.Show("Passphrases do not match.", "Passphrase", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            result = pw1.Password;
            dlg.Close();
        };
        btnRow.Children.Add(okBtn);
        stack.Children.Add(btnRow);

        dlg.Content = stack;
        EnableDialogPad(dlg);
        dlg.ShowDialog();
        return result;
    }

    private void ExportEncBackupBtn_Click(object sender, RoutedEventArgs e)
    {
        var pass = PromptPassphraseDialog(
            "Encrypt Profile Backup (.gh3backup)",
            "Choose a strong passphrase (min 6 chars) to encrypt your config, friends, scores, highway skins & save backups using AES-256-GCM.",
            requireConfirm: true);
        if (string.IsNullOrEmpty(pass)) return;

        var sfd = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Save Encrypted GH3-Sync Profile Backup",
            Filter = "GH3-Sync Encrypted Backup (*.gh3backup)|*.gh3backup",
            FileName = $"GH3-Sync-Profile-{DateTime.Now:yyyyMMdd}.gh3backup"
        };
        if (sfd.ShowDialog() != true) return;

        var (ok, msg, _) = ProfileBackupService.ExportEncryptedBackup(sfd.FileName, pass, _logger);
        EncBackupStatusText.Text = msg;
        if (ok) ShowStageToast("🔐 ENCRYPTED BACKUP SAVED!", msg, "#22C55E");
        else WpfMessageBox.Show(msg, "Backup Error", MessageBoxButton.OK, MessageBoxImage.Error);
    }

    private void ImportEncBackupBtn_Click(object sender, RoutedEventArgs e)
    {
        var ofd = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Select Encrypted GH3-Sync Profile Backup (.gh3backup)",
            Filter = "GH3-Sync Encrypted Backup (*.gh3backup)|*.gh3backup"
        };
        if (ofd.ShowDialog() != true) return;

        var pass = PromptPassphraseDialog(
            "Decrypt Profile Backup (.gh3backup)",
            "Enter the passphrase used to encrypt this .gh3backup file.",
            requireConfirm: false);
        if (string.IsNullOrEmpty(pass)) return;

        var (ok, msg, _) = ProfileBackupService.ImportEncryptedBackup(ofd.FileName, pass, _logger);
        EncBackupStatusText.Text = msg;
        if (ok)
        {
            RefreshAllUiState();
            ShowStageToast("🔓 PROFILE RESTORED!", msg, "#22C55E");
        }
        else
        {
            WpfMessageBox.Show(msg, "Restore Failed", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void LoadSettingsForm()
    {
        SettingsGamePathBox.Text = _gh3.GamePath;
        SettingsSongsPathBox.Text = SongCreatorService.ResolveSongsDirectory();
        SettingsDirectInstallChk.IsChecked = AppConfig.Current.DirectInstallToGame;
        if (SettingsMinToTrayChk != null) SettingsMinToTrayChk.IsChecked = AppConfig.Current.MinimizeToTray;
        SettingsMinLaunchChk.IsChecked = AppConfig.Current.MinimizeOnGameLaunch;
        SettingsP2pOnlineChk.IsChecked = AppConfig.Current.P2pOnlineEnabled;
        if (SettingsUseBuiltInRelayChk != null) SettingsUseBuiltInRelayChk.IsChecked = AppConfig.Current.UseBuiltInRelay;
        SettingsDiscordRpcChk.IsChecked = AppConfig.Current.EnableDiscordRichPresence;
        SettingsNormalizeDefaultChk.IsChecked = AppConfig.Current.NormalizeAudioLoudness;
        CrNormalizeLoudnessChk.IsChecked = AppConfig.Current.NormalizeAudioLoudness;
        SettingsAnimationsChk.IsChecked = AppConfig.Current.EnableUiAnimations;
        if (SettingsSfxChk != null) SettingsSfxChk.IsChecked = AppConfig.Current.EnableSoundEffects;
        if (SettingsRequireDownloadApprovalChk != null) SettingsRequireDownloadApprovalChk.IsChecked = AppConfig.Current.RequireHostDownloadApproval;
        if (PlayerVolumeSlider != null) PlayerVolumeSlider.Value = Math.Clamp(AppConfig.Current.AudioPreviewVolume, 0.0, 1.0);
        if (CompactViewBtn != null) CompactViewBtn.Content = AppConfig.Current.CompactSetlistView ? "▦ Cards" : "☰ Compact";
        if (GroupByCombo != null) GroupByCombo.SelectedIndex = (AppConfig.Current.GroupByMode ?? "None") switch { "Artist" => 1, "Tier" => 2, _ => 0 };
        ApplyStreamerPrivacyVisuals();
        SettingsLobbyCapBox.Text = AppConfig.Current.MaxLobbyAutoSyncSongs.ToString();
        SettingsAutoRollbackChk.IsChecked = AppConfig.Current.AutoRollbackOnFailedUpdate;
        SettingsOverlayEnabledChk.IsChecked = AppConfig.Current.EnableInGameOverlay;
        SettingsOverlayCornerCombo.SelectedIndex = AppConfig.Current.InGameOverlayCorner switch
        {
            "TopLeft" => 1,
            "BottomRight" => 2,
            "BottomLeft" => 3,
            _ => 0
        };
        SettingsOverlaySizeCombo.SelectedIndex = (AppConfig.Current.InGameOverlaySize ?? "Medium") switch
        {
            "Small" => 0,
            "Large" => 2,
            _ => 1
        };
        int opPct = (int)Math.Round(Math.Clamp(AppConfig.Current.InGameOverlayOpacity, 0.4, 1.0) * 100.0);
        SettingsOverlayOpacitySlider.Value = opPct;
        SettingsOverlayOpacityLabel.Text = $"Opacity: {opPct}%";
        CommunityClassicFretsChk.IsChecked = AppConfig.Current.ConvertOpenNotesToClassicGh3;

        // v1.4.0 Concert Master Edition Settings
        if (SettingsTimerBoostChk != null) SettingsTimerBoostChk.IsChecked = AppConfig.Current.EnableHighPrecisionTimer;
        if (SettingsZeroTrustChk != null) SettingsZeroTrustChk.IsChecked = AppConfig.Current.ZeroTrustQuarantineEnabled;
        if (SettingsGpuToggleChk != null) SettingsGpuToggleChk.IsChecked = AppConfig.Current.StemSeparationGpuEnabled;
        if (SettingsGpuStatusLabel != null) SettingsGpuStatusLabel.Text = GpuAccelerationService.GetStatusBadge() + "\n" + GpuAccelerationService.ComputeStatus;
        if (SettingsBlackholeChk != null) SettingsBlackholeChk.IsChecked = AppConfig.Current.StealthBlackholeMode;

        if (SettingsDebounceKnob != null) SettingsDebounceKnob.Value = AppConfig.Current.ControllerDebounceMs;
        if (SettingsWhammyKnob != null) SettingsWhammyKnob.Value = AppConfig.Current.WhammyDeadzone;
        if (SettingsTiltKnob != null) SettingsTiltKnob.Value = AppConfig.Current.TiltSensitivity;
        if (SettingsLufsKnob != null) SettingsLufsKnob.Value = AppConfig.Current.AudioTargetLufs;
        if (SettingsLanguageCombo != null)
        {
            string curLang = AppConfig.Current.Language ?? "en";
            foreach (var item in SettingsLanguageCombo.Items)
            {
                if (item is ComboBoxItem cbi && cbi.Tag is string tag && tag.Equals(curLang, StringComparison.OrdinalIgnoreCase))
                {
                    SettingsLanguageCombo.SelectedItem = cbi;
                    break;
                }
            }
        }

        UpdateThemeCardSelection();
    }

    private void SettingsAnimationsChk_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        AppConfig.Current.EnableUiAnimations = SettingsAnimationsChk.IsChecked == true;
        AppConfig.Save();
        ApplyAnimationPreferences();
    }

    private void SettingsOverlay_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        AppConfig.Current.EnableInGameOverlay = SettingsOverlayEnabledChk.IsChecked == true;
        AppConfig.Save();
    }

    private void SettingsOverlayCorner_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        AppConfig.Current.InGameOverlayCorner = SettingsOverlayCornerCombo.SelectedIndex switch
        {
            1 => "TopLeft",
            2 => "BottomRight",
            3 => "BottomLeft",
            _ => "TopRight"
        };
        AppConfig.Save();
    }

    private void SettingsOverlaySize_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        AppConfig.Current.InGameOverlaySize = SettingsOverlaySizeCombo.SelectedIndex switch
        {
            0 => "Small",
            2 => "Large",
            _ => "Medium"
        };
        AppConfig.Save();
    }

    private void SettingsOverlayOpacity_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded) return;
        int pct = (int)Math.Round(SettingsOverlayOpacitySlider.Value);
        SettingsOverlayOpacityLabel.Text = $"Opacity: {pct}%";
        AppConfig.Current.InGameOverlayOpacity = Math.Clamp(pct / 100.0, 0.4, 1.0);
        AppConfig.Save();
    }

    private void TestOverlayPulseBtn_Click(object sender, RoutedEventArgs e)
    {
        _logger.PulsePeerActivity("Manual HUD Strum Pulse Test");
        WpfMessageBox.Show("Triggered Electric Guitar HUD strum pulse! (When GH3.exe is running, the blue strings flash & sweep automatically whenever a friend connects or syncs.)",
            "Electric Guitar HUD Pulse", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    // ==================== BETTERGH3 QUICK-TWEAKS & PLUGIN MANAGER ====================
    private void RefreshBetterGh3PluginsBtn_Click(object sender, RoutedEventArgs e) => RefreshBetterGh3Plugins();

    private void RefreshBetterGh3Plugins()
    {
        if (BetterGh3PluginsPanel == null) return;
        BetterGh3PluginsPanel.Children.Clear();
        LaunchX360ceBtn.Visibility = File.Exists(_betterGh3Tweaks.X360ceExePath) ? Visibility.Visible : Visibility.Collapsed;

        var plugins = _betterGh3Tweaks.GetPlugins();
        if (plugins.Count == 0)
        {
            BetterGh3PluginsPanel.Children.Add(new TextBlock
            {
                Text = "No BetterGH3 PLUGINS folder detected in your configured GH3 directory.",
                Foreground = (WpfBrush)FindResource("TextMuted"),
                FontSize = 12.5
            });
            return;
        }

        foreach (var p in plugins)
        {
            var card = new Border
            {
                Background = (WpfBrush)FindResource("BgCardHover"),
                BorderBrush = (WpfBrush)FindResource("BorderSubtle"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12, 9, 12, 9),
                Margin = new Thickness(0, 0, 0, 7)
            };
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var left = new StackPanel();
            var titleRow = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
            titleRow.Children.Add(new TextBlock { Text = $"{p.DisplayName}  ({p.FileName})", FontSize = 13.5, FontWeight = FontWeights.Bold, Foreground = (WpfBrush)FindResource("TextPrimary"), VerticalAlignment = VerticalAlignment.Center });
            if (p.VerifiedLoadedInLastLaunch)
            {
                var verBadge = MakeBadge($"✓ Loaded ({p.LoadedAddress})", "#064E3B", "#6EE7B7");
                verBadge.Margin = new Thickness(8, 0, 0, 0);
                titleRow.Children.Add(verBadge);
            }
            left.Children.Add(titleRow);
            left.Children.Add(new TextBlock { Text = p.Description, FontSize = 11.5, Foreground = (WpfBrush)FindResource("TextMuted"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) });
            Grid.SetColumn(left, 0);
            grid.Children.Add(left);

            var toggleBtn = new System.Windows.Controls.Button
            {
                Content = p.IsCoreProtected ? "Protected (Active)" : (p.IsEnabled ? "✓ Enabled (Disable)" : "Disabled (Enable)"),
                Style = (Style)FindResource(p.IsEnabled ? "GreenButton" : "OutlineButton"),
                IsEnabled = !p.IsCoreProtected,
                Padding = new Thickness(11, 5, 11, 5),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(10, 0, 0, 0)
            };
            toggleBtn.Click += (_, _) =>
            {
                var (ok, msg) = _betterGh3Tweaks.SetPluginEnabled(p.FileName, !p.IsEnabled);
                BetterGh3TweaksStatusText.Text = msg;
                if (!ok) WpfMessageBox.Show(msg, "BetterGH3 Tweaks", MessageBoxButton.OK, MessageBoxImage.Warning);
                RefreshBetterGh3Plugins();
            };
            Grid.SetColumn(toggleBtn, 1);
            grid.Children.Add(toggleBtn);

            card.Child = grid;
            BetterGh3PluginsPanel.Children.Add(card);
        }
    }

    private void OpenGuitarTesterBtn_Click(object sender, RoutedEventArgs e)
    {
        var tester = new GuitarTesterWindow { Owner = this };
        tester.ShowDialog();
    }

    private void ApplyCompetitivePresetBtn_Click(object sender, RoutedEventArgs e)
    {
        var (_, msg) = _betterGh3Tweaks.ApplyPresetProfile("Competitive");
        BetterGh3TweaksStatusText.Text = msg;
        RefreshBetterGh3Plugins();
    }

    private void ApplyClassicPresetBtn_Click(object sender, RoutedEventArgs e)
    {
        var (_, msg) = _betterGh3Tweaks.ApplyPresetProfile("Classic");
        BetterGh3TweaksStatusText.Text = msg;
        RefreshBetterGh3Plugins();
    }

    private void RefreshHighwaySkins()
    {
        if (HighwaySkinsPanel == null) return;
        HighwaySkinsPanel.Children.Clear();
        var skins = _highwaySkins.GetSavedSkins();
        if (skins.Count == 0)
        {
            HighwaySkinsPanel.Children.Add(new TextBlock
            {
                Text = "No custom highway skins saved yet. Click '+ Create Skin from Image...' to turn any PNG/JPG into a 512×1024 GH3 highway texture!",
                FontSize = 12,
                Foreground = (WpfBrush)FindResource("TextMuted")
            });
            return;
        }

        foreach (var sk in skins)
        {
            var card = new Border
            {
                Width = 148,
                Background = (WpfBrush)FindResource("BgCardHover"),
                BorderBrush = sk.IsActive ? (WpfBrush)FindResource("AccentFlame") : (WpfBrush)FindResource("BorderSubtle"),
                BorderThickness = new Thickness(sk.IsActive ? 2 : 1),
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(8),
                Margin = new Thickness(0, 0, 10, 10)
            };
            var sp = new StackPanel();
            try
            {
                var bmp = new System.Windows.Media.Imaging.BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                bmp.DecodePixelWidth = 132;
                bmp.UriSource = new Uri(sk.FilePath, UriKind.Absolute);
                bmp.EndInit();
                bmp.Freeze();
                sp.Children.Add(new Border
                {
                    Height = 96, CornerRadius = new CornerRadius(6), Margin = new Thickness(0, 0, 0, 6),
                    Background = new ImageBrush(bmp) { Stretch = Stretch.UniformToFill }
                });
            }
            catch { }
            sp.Children.Add(new TextBlock { Text = sk.Name, FontSize = 12, FontWeight = FontWeights.Bold, Foreground = (WpfBrush)FindResource("TextPrimary"), TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 0, 6) });
            var applyBtn = new System.Windows.Controls.Button
            {
                Content = sk.IsActive ? "✓ Active" : "Apply Skin",
                Style = (Style)FindResource(sk.IsActive ? "GreenButton" : "OutlineButton"),
                Padding = new Thickness(8, 4, 8, 4)
            };
            applyBtn.Click += (_, _) =>
            {
                var (_, msg) = _highwaySkins.ApplySavedSkin(sk.Name);
                HighwaySkinStatusText.Text = msg;
                RefreshHighwaySkins();
            };
            sp.Children.Add(applyBtn);
            card.Child = sp;
            HighwaySkinsPanel.Children.Add(card);
        }
    }

    private void ImportHighwaySkinBtn_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Select Image for Custom GH3 Highway Skin",
            Filter = "Images (*.png;*.jpg;*.jpeg;*.bmp)|*.png;*.jpg;*.jpeg;*.bmp"
        };
        if (dlg.ShowDialog() != true) return;
        var (ok, _, msg) = _highwaySkins.ImportAndApplyHighwayImage(dlg.FileName, Path.GetFileNameWithoutExtension(dlg.FileName));
        HighwaySkinStatusText.Text = msg;
        RefreshHighwaySkins();
        WpfMessageBox.Show(msg, ok ? "Custom Highway Installed" : "Highway Skin Error", MessageBoxButton.OK, ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
    }

    private void RestoreDefaultHighwayBtn_Click(object sender, RoutedEventArgs e)
    {
        var (_, msg) = _highwaySkins.RestoreDefaultHighway();
        HighwaySkinStatusText.Text = msg;
        RefreshHighwaySkins();
    }

    private void OpenBetterGh3PluginsFolderBtn_Click(object sender, RoutedEventArgs e)
        => OpenFolderInExplorer(_betterGh3Tweaks.PluginsDir);

    private void OpenBetterGh3HighwaysFolderBtn_Click(object sender, RoutedEventArgs e)
        => OpenFolderInExplorer(_betterGh3Tweaks.HighwaysDir);

    private void LaunchX360ceBtn_Click(object sender, RoutedEventArgs e)
    {
        if (File.Exists(_betterGh3Tweaks.X360ceExePath))
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = _betterGh3Tweaks.X360ceExePath,
                WorkingDirectory = Path.GetDirectoryName(_betterGh3Tweaks.X360ceExePath),
                UseShellExecute = true
            });
        }
    }

    private void SettingsBrowseGamePath_Click(object sender, RoutedEventArgs e)
    {
        using var fbd = new WinForms.FolderBrowserDialog { SelectedPath = SettingsGamePathBox.Text, Description = "Select Guitar Hero III Game Directory" };
        if (fbd.ShowDialog() == WinForms.DialogResult.OK) SettingsGamePathBox.Text = fbd.SelectedPath;
    }

    private void SettingsBrowseSongsPath_Click(object sender, RoutedEventArgs e)
    {
        using var fbd = new WinForms.FolderBrowserDialog { SelectedPath = SettingsSongsPathBox.Text, Description = "Select Custom Songs Directory" };
        if (fbd.ShowDialog() == WinForms.DialogResult.OK) SettingsSongsPathBox.Text = fbd.SelectedPath;
    }

    private async void SettingsSaveGeneral_Click(object sender, RoutedEventArgs e)
    {
        bool wasOnline = AppConfig.Current.P2pOnlineEnabled;
        AppConfig.Current.GamePath = SettingsGamePathBox.Text.Trim();
        AppConfig.Current.CustomSongsPath = SettingsSongsPathBox.Text.Trim();
        AppConfig.Current.DirectInstallToGame = SettingsDirectInstallChk.IsChecked == true;
        if (SettingsMinToTrayChk != null) AppConfig.Current.MinimizeToTray = SettingsMinToTrayChk.IsChecked == true;
        AppConfig.Current.MinimizeOnGameLaunch = SettingsMinLaunchChk.IsChecked == true;
        AppConfig.Current.P2pOnlineEnabled = SettingsP2pOnlineChk.IsChecked == true;
        if (SettingsUseBuiltInRelayChk != null) AppConfig.Current.UseBuiltInRelay = SettingsUseBuiltInRelayChk.IsChecked == true;
        AppConfig.Current.EnableDiscordRichPresence = SettingsDiscordRpcChk.IsChecked == true;
        AppConfig.Current.NormalizeAudioLoudness = SettingsNormalizeDefaultChk.IsChecked == true;
        CrNormalizeLoudnessChk.IsChecked = AppConfig.Current.NormalizeAudioLoudness;
        if (int.TryParse(SettingsLobbyCapBox.Text, out var cap))
            AppConfig.Current.MaxLobbyAutoSyncSongs = Math.Clamp(cap, 1, 25);

        // v1.4.0 Concert Master Edition Settings
        if (SettingsTimerBoostChk != null)
        {
            AppConfig.Current.EnableHighPrecisionTimer = SettingsTimerBoostChk.IsChecked == true;
            if (AppConfig.Current.EnableHighPrecisionTimer)
                EngineVaccineService.EnableHighPrecisionTimer();
            else
                EngineVaccineService.DisableHighPrecisionTimer();
        }
        if (SettingsZeroTrustChk != null) AppConfig.Current.ZeroTrustQuarantineEnabled = SettingsZeroTrustChk.IsChecked == true;
        if (SettingsGpuToggleChk != null) AppConfig.Current.StemSeparationGpuEnabled = SettingsGpuToggleChk.IsChecked == true;
        if (SettingsBlackholeChk != null) AppConfig.Current.StealthBlackholeMode = SettingsBlackholeChk.IsChecked == true;

        if (SettingsDebounceKnob != null) AppConfig.Current.ControllerDebounceMs = (int)Math.Round(SettingsDebounceKnob.Value);
        if (SettingsWhammyKnob != null) AppConfig.Current.WhammyDeadzone = SettingsWhammyKnob.Value;
        if (SettingsTiltKnob != null) AppConfig.Current.TiltSensitivity = SettingsTiltKnob.Value;
        if (SettingsLufsKnob != null) AppConfig.Current.AudioTargetLufs = SettingsLufsKnob.Value;
        if (SettingsLanguageCombo?.SelectedItem is ComboBoxItem langItem && langItem.Tag is string langCode)
        {
            LocalizationService.SetLanguage(langCode);
            ApplyLocalizationStrings();
        }

        AppConfig.Save();

        // If user switched to Offline Mode, immediately close UPnP port 7373!
        if (wasOnline && !AppConfig.Current.P2pOnlineEnabled)
        {
            await _nat.RemoveMappingAsync();
        }
        else if (!wasOnline && AppConfig.Current.P2pOnlineEnabled && AppConfig.Current.AutoPortMap)
        {
            _ = Task.Run(async () => await _nat.InitializeAsync());
        }

        SettingsSaveStatus.Text = "Settings saved!";
        RefreshAllUiState();
    }

    private void SettingsLanguageCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        if (SettingsLanguageCombo?.SelectedItem is ComboBoxItem item && item.Tag is string lang)
        {
            LocalizationService.SetLanguage(lang);
            ApplyLocalizationStrings();
            UpdateHome();
        }
    }

    private void AirGapPanicBtn_Click(object sender, RoutedEventArgs e)
    {
        EngineVaccineService.TriggerPanicAirGap();
        if (SettingsP2pOnlineChk != null) SettingsP2pOnlineChk.IsChecked = false;
        WpfMessageBox.Show("EMERGENCY AIR-GAP ACTIVATED!\n\nAll external network ports, UPnP mappings, and P2P sync tunnels have been terminated and blackholed.", "AIR-GAP SHIELD", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private void SettingsDebounceKnob_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        AppConfig.Current.ControllerDebounceMs = (int)Math.Round(e.NewValue);
    }

    private void SettingsWhammyKnob_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        AppConfig.Current.WhammyDeadzone = e.NewValue;
    }

    private void SettingsTiltKnob_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        AppConfig.Current.TiltSensitivity = e.NewValue;
    }

    private void SettingsLufsKnob_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        AppConfig.Current.AudioTargetLufs = e.NewValue;
    }

    private void TogglePollingTestBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_pollingTester == null)
        {
            var tester = _pollingTester = new ControllerPollingTesterService();
            tester.OnTelemetryUpdated += telem => Dispatcher.BeginInvoke(() =>
            {
                if (_pollingTester != tester) return;
                if (PollingRateFreqText != null) PollingRateFreqText.Text = telem.FrequencyHz > 0 ? $"{telem.FrequencyHz} Hz" : "—";
                if (PollingRateIntervalText != null) PollingRateIntervalText.Text = telem.FrequencyHz > 0 ? $"{telem.IntervalMs:F2} ms" : "—";
                if (PollingRateJitterText != null) PollingRateJitterText.Text = telem.FrequencyHz > 0 ? $"±{telem.JitterMs:F2} ms" : "—";
                if (PollingRatePacketsText != null) PollingRatePacketsText.Text = telem.TotalPackets.ToString("N0");
                if (PollingRateRatingText != null) PollingRateRatingText.Text = telem.Rating;
            });
            _pollingTester.Start();
            TogglePollingTestBtn.Content = "⏹ Stop Test";
            ShowStageToast("⚡ TESTER ACTIVE", "Move a stick or strum to measure input changes.", "#38BDF8");
        }
        else
        {
            _pollingTester.Dispose();
            _pollingTester = null;
            TogglePollingTestBtn.Content = "Start input test";
            PollingRateRatingText.Text = "Stopped";
        }
    }

    private async void CheckGpu_Click(object sender, RoutedEventArgs e)
    {
        if (_checkingSetup) return;
        if (SettingsGpuToggleChk.IsChecked != AppConfig.Current.StemSeparationGpuEnabled)
        {
            SettingsGpuStatusLabel.Text = "Save your CUDA setting before checking the Demucs device.";
            return;
        }
        SettingsGpuStatusLabel.Text = "Checking the stem tools and Demucs device…";
        await ScanSetupAsync(false, explicitCheck: true);
    }

    private async void RunVaccineScanBtn_Click(object sender, RoutedEventArgs e)
    {
        RunVaccineScanBtn.IsEnabled = false;
        VaccineScoreText.Text = "Reading files…";
        try
        {
            var path = _gh3.GamePath;
            var (ok, details) = await Task.Run(() => EngineVaccineService.VerifyGameIntegrity(path));
            VaccineReportItemsPanel.Children.Clear();
            VaccineReportItemsPanel.Children.Add(LabelText(details));
            VaccineScoreText.Text = ok ? "Game executable found. Hashes are for comparison only." : "Check the game folder and file access.";
        }
        catch (Exception ex) { VaccineScoreText.Text = ex.Message; }
        finally { RunVaccineScanBtn.IsEnabled = true; }
    }

    private void ExportVaultBtn_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Export Complete .gh3vault Portable Backup",
            Filter = "GH3 Vault Archive (*.gh3vault)|*.gh3vault",
            FileName = $"GH3_Concert_Vault_{DateTime.Now:yyyyMMdd}.gh3vault"
        };
        if (dlg.ShowDialog() != true) return;

        PageSettings_StageHud.Report(10, "EXPORTING .GH3VAULT", "Archiving customs songs, soundbanks, and career profiles...");
        var (ok, msg, _) = _vaultService.ExportVault(
            dlg.FileName,
            _gh3.GamePath,
            Path.Combine(_gh3.GamePath, "DATA", "PAK", "Custom_Songs"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Aspyr", "Guitar Hero III"),
            (pct, step) => PageSettings_StageHud.Report(pct, "EXPORTING .GH3VAULT", step)
        );

        if (ok)
        {
            PageSettings_StageHud.Finish("Exported portable .gh3vault package!");
            if (VaultStatusText != null) VaultStatusText.Text = "Exported cleanly!";
            WpfMessageBox.Show(msg, "Vault Export Succeeded", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        else
        {
            PageSettings_StageHud.SetError("VAULT EXPORT FAILED", msg);
            WpfMessageBox.Show(msg, "Vault Export", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void ImportVaultBtn_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Select .gh3vault Portable Container to Restore",
            Filter = "GH3 Vault Archive (*.gh3vault)|*.gh3vault|All Files (*.*)|*.*"
        };
        if (dlg.ShowDialog() != true) return;

        PageSettings_StageHud.Report(15, "INSPECTING .GH3VAULT", "Validating container manifest and hashes...");
        var (ok, msg, manifest) = _vaultService.RestoreVault(
            dlg.FileName,
            _gh3.GamePath,
            Path.Combine(_gh3.GamePath, "DATA", "PAK", "Custom_Songs"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Aspyr", "Guitar Hero III"),
            (pct, step) => PageSettings_StageHud.Report(pct, "RESTORING .GH3VAULT", step)
        );

        if (ok)
        {
            PageSettings_StageHud.Finish("Restored .gh3vault package cleanly!");
            RefreshSongsList();
            RefreshSaveBackups();
            if (VaultStatusText != null) VaultStatusText.Text = $"Restored {manifest?.SongCount} songs!";
            WpfMessageBox.Show(msg, "Vault Restored Cleanly", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        else
        {
            PageSettings_StageHud.SetError("VAULT RESTORE FAILED", msg);
            WpfMessageBox.Show(msg, "Vault Restore", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void BossBattleModalBtn_Click(object sender, RoutedEventArgs e)
    {
        var picked = _allSongs.FirstOrDefault(s => _selectedExportIds.Contains(s.SongId)) ?? _allSongs.FirstOrDefault();
        if (picked == null)
        {
            WpfMessageBox.Show("Please select a custom song in My Customs first to convert into a Boss Battle Duel!", "Boss Battle Duel", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        string chartPath = Path.Combine(_gh3.GamePath, "DATA", "PAK", "Custom_Songs", picked.SongId, "notes.chart");
        if (!File.Exists(chartPath))
            chartPath = Path.Combine(_gh3.GamePath, "DATA", "PAK", "Custom_Songs", picked.SongId, "notes.mid");

        var config = new BossBattleCreatorService.BossBattleConfig(
            BossName: "Lou the Devil",
            Difficulty: "Shredder",
            PowerUpDensity: 4,
            BossHealthDrain: 1.25,
            IncludeIntroSolo: true,
            Venue: "Battle for Lou's Soul (Hell)"
        );

        PageCustoms_StageHud.Report(40, "GENERATING BOSS BATTLE DUEL", $"Embedding battle phrases (Broken String, Double Notes, Lefty Flip) for {picked.Title}...");
        var (ok, msg, gems) = _bossService.ConvertChartToBossBattle(chartPath, config);
        if (ok)
        {
            PageCustoms_StageHud.Finish($"Boss Battle Duel ready! ({gems} battle power-up gems generated)");
            ShowStageToast("⚡ BOSS BATTLE READY!", $"{picked.Title} converted into a 2-Player Boss Duel with {gems} power-up phrases!", "#A855F7");
            WpfMessageBox.Show(msg, "Boss Battle Duel Created", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        else
        {
            PageCustoms_StageHud.SetError("BOSS BATTLE FAILED", msg);
            WpfMessageBox.Show(msg, "Boss Battle Duel", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void ApplyLocalizationStrings()
    {
        try
        {
            foreach (var update in _captionUpdates) update();
            if (NavCustoms != null) NavCustoms.Content = LocalizationService.Get("nav_customs", "🎸 My Customs");
            if (NavCreator != null) NavCreator.Content = LocalizationService.Get("nav_creator", "⚡ Song Creator");
            if (NavAiTools != null) NavAiTools.Content = LocalizationService.Get("nav_tools", "🛠 Tools & Stems");
            if (NavFriends != null) NavFriends.Content = LocalizationService.Get("nav_friends", "👥 Friends & Trust");
            if (NavP2P != null) NavP2P.Content = LocalizationService.Get("nav_p2p", "🌐 P2P Sync & Lobby");
            if (NavImport != null) NavImport.Content = LocalizationService.Get("nav_import", "📦 Import & Convert");
            if (NavSaves != null) NavSaves.Content = LocalizationService.Get("nav_career", "💾 Career Saves");
            if (NavSettings != null) NavSettings.Content = LocalizationService.Get("nav_settings", "⚙ Settings");

            if (CleanTempFilesBtn != null) CleanTempFilesBtn.Content = LocalizationService.Get("btn_clean_temp", "🧹 Clean Cache");
        }
        catch { }
    }

    private void CleanTempFilesBtn_Click(object sender, RoutedEventArgs e)
    {
        CleanTempFilesBtn.IsEnabled = false;
        PageSettings_StageHud.Report(30, "CLEANING REDUNDANT FILES", "Scanning audio caches, build directories, and temporary chunks...");
        try
        {
            var (filesRemoved, bytesFreed, summary) = _gh3.CleanDuplicateAndTempFiles(_logger);
            double mb = bytesFreed / (1024.0 * 1024.0);
            CleanTempResultText.Text = filesRemoved > 0
                ? $"Cleaned {filesRemoved} item(s), freed {mb:F1} MB."
                : "Already clean — no unnecessary duplicates or temp files found.";
            RefreshSongsList();
            if (filesRemoved > 0)
            {
                PageSettings_StageHud.Finish($"Cleaned {filesRemoved} item(s) ({mb:F1} MB freed)!");
                var detail = string.Join("\n• ", summary.Take(12));
                WpfMessageBox.Show($"Cleanup complete!\nRemoved {filesRemoved} redundant/temp item(s) ({mb:F1} MB freed):\n\n• {detail}",
                    "Storage Cleanup Complete", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                PageSettings_StageHud.Finish("Storage is already completely clean!");
            }
        }
        catch (Exception ex)
        {
            PageSettings_StageHud.SetError("CLEANUP ERROR", ex.Message);
        }
        finally
        {
            CleanTempFilesBtn.IsEnabled = true;
        }
    }

    // ==================== STAGE THEME SWITCHER ====================
    private void SelectThemeBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is string mode)
            ApplyTheme(mode, save: true);
    }

    private void SelectDarkThemeBtn_Click(object sender, RoutedEventArgs e) => ApplyTheme("Dark", save: true);
    private void SelectLightThemeBtn_Click(object sender, RoutedEventArgs e) => ApplyTheme("Light", save: true);

    private void ApplyTheme(string mode, bool save)
    {
        string normalized = (mode ?? "Dark") switch
        {
            var s when s.Equals("Light", StringComparison.OrdinalIgnoreCase) => "Light",
            var s when s.Equals("StarPower", StringComparison.OrdinalIgnoreCase) => "StarPower",
            var s when s.Equals("FireFlames", StringComparison.OrdinalIgnoreCase) => "FireFlames",
            var s when s.Equals("Contrast", StringComparison.OrdinalIgnoreCase) => "Contrast",
            var s when s.Equals("Synthwave", StringComparison.OrdinalIgnoreCase) => "Synthwave",
            _ => "Dark"
        };

        string xamlFile = normalized switch
        {
            "Light" => "Views/LightTheme.xaml",
            "StarPower" => "Views/StarPowerTheme.xaml",
            "FireFlames" => "Views/FireFlamesTheme.xaml",
            "Contrast" => "Views/ContrastTheme.xaml",
            "Synthwave" => "Views/SynthwaveTheme.xaml",
            _ => "Views/DarkTheme.xaml"
        };

        try
        {
            var themeUri = new Uri(xamlFile, UriKind.Relative);
            var newThemeDict = new ResourceDictionary { Source = themeUri };
            LoadThemeAccent(newThemeDict, normalized);
            if (Resources.MergedDictionaries.Count > 0)
                Resources.MergedDictionaries[0] = newThemeDict;
            else
                Resources.MergedDictionaries.Add(newThemeDict);
        }
        catch { }

        if (save)
        {
            AppConfig.Current.ThemeMode = normalized;
            AppConfig.Save();
        }

        SyncAccentEditor();
        ApplyWindowChromeTheme();
        UpdateThemeCardSelection();

        if (IsLoaded)
        {
            RenderSongs();
            RefreshFriendsList();
            RefreshSaveBackups();
            if (_lastPeerManifest != null) RenderPeerLibrary();
        }
    }

    private void UpdateThemeCardSelection()
    {
        if (ThemeDarkCard == null || ThemeLightCard == null) return;
        string active = AppConfig.Current.ThemeMode ?? "Dark";

        void StyleCard(Border? card, System.Windows.Controls.Button? btn, string key, string label, WpfColor inactiveBorder)
        {
            if (card == null || btn == null) return;
            bool isOn = active.Equals(key, StringComparison.OrdinalIgnoreCase);
            card.BorderBrush = new SolidColorBrush(isOn ? WpfColor.FromRgb(249, 115, 22) : inactiveBorder);
            btn.Content = isOn ? $"✓ Active ({label})" : $"Switch to {label}";
            btn.Style = (Style)FindResource(isOn ? "FlameButton" : "OutlineButton");
        }

        StyleCard(ThemeDarkCard, SelectDarkThemeBtn, "Dark", "Dark GH3", WpfColor.FromRgb(51, 65, 85));
        StyleCard(ThemeLightCard, SelectLightThemeBtn, "Light", "Light GH3", WpfColor.FromRgb(203, 213, 225));
        StyleCard(ThemeStarPowerCard, SelectStarPowerThemeBtn, "StarPower", "Star Power", WpfColor.FromRgb(27, 52, 89));
        StyleCard(ThemeFireFlamesCard, SelectFireFlamesThemeBtn, "FireFlames", "Fire & Flames", WpfColor.FromRgb(71, 28, 34));
        StyleCard(ThemeContrastCard, SelectContrastThemeBtn, "Contrast", "High Contrast", WpfColor.FromRgb(255, 255, 255));
        StyleCard(ThemeSynthwaveCard, SelectSynthwaveThemeBtn, "Synthwave", "Synthwave", WpfColor.FromRgb(59, 30, 109));
    }

    // ==================== COMPONENT UPDATES & 5-POINT COMPATIBILITY SELF-TEST ====================
    private void SettingsAutoRollbackChk_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        AppConfig.Current.AutoRollbackOnFailedUpdate = SettingsAutoRollbackChk.IsChecked == true;
        AppConfig.Save();
    }

    private async void CheckAllComponentsBtn_Click(object sender, RoutedEventArgs e)
    {
        CheckAllComponentsBtn.IsEnabled = false;
        UpdatesCompStatusText.Text = "Checking GH3-Sync, Honeycomb, BetterGH3, FFmpeg, and Stem Tools...";
        ComponentsStatusPanel.Children.Clear();
        try
        {
            var items = await _compUpdater.CheckAllComponentsAsync();
            foreach (var item in items)
            {
                var card = new Border { Style = (Style)FindResource("GhCard"), Padding = new Thickness(13), Margin = new Thickness(0, 0, 0, 8) };
                var grid = new Grid();
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var left = new StackPanel();
                left.Children.Add(new TextBlock { Text = item.Name, FontSize = 14, FontWeight = FontWeights.Bold, Foreground = (WpfBrush)FindResource("TextPrimary") });
                left.Children.Add(new TextBlock { Text = $"Installed: {item.InstalledVersion}  •  {item.Status}", FontSize = 12, Foreground = (WpfBrush)FindResource("TextMuted"), Margin = new Thickness(0, 2, 0, 0) });
                Grid.SetColumn(left, 0);
                grid.Children.Add(left);

                var badge = MakeBadge(
                    item.UpdateAvailable ? "Update Available" : (item.IsInstalled ? "Ready" : "Optional"),
                    item.UpdateAvailable ? "#422006" : (item.IsInstalled ? "#064E3B" : "#1E293B"),
                    item.UpdateAvailable ? "#FDE047" : (item.IsInstalled ? "#6EE7B7" : "#CBD5E1"));
                badge.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(badge, 1);
                grid.Children.Add(badge);

                card.Child = grid;
                ComponentsStatusPanel.Children.Add(card);
            }
            UpdatesCompStatusText.Text = $"Checked {items.Count} components at {DateTime.Now:HH:mm:ss}.";
        }
        finally
        {
            CheckAllComponentsBtn.IsEnabled = true;
        }
    }

    private async void RunCompatTestBtn_Click(object sender, RoutedEventArgs e)
    {
        RunCompatTestBtn.IsEnabled = false;
        UpdatesCompStatusText.Text = "Running 6-point post-update compatibility self-test...";
        CompatTestPanel.Children.Clear();
        try
        {
            var report = await _compUpdater.RunCompatibilitySelfTestAsync();
            foreach (var chk in report.Checks)
            {
                var card = new Border
                {
                    Style = (Style)FindResource("GhCard"),
                    Background = (WpfBrush)FindResource(chk.Passed ? "CardSuccessBg" : "CardDangerBg"),
                    BorderBrush = (WpfBrush)FindResource(chk.Passed ? "CardSuccessBorder" : "CardDangerBorder"),
                    Padding = new Thickness(12),
                    Margin = new Thickness(0, 0, 0, 8)
                };
                var sp = new StackPanel();
                sp.Children.Add(new TextBlock
                {
                    Text = $"{(chk.Passed ? "✓ PASS" : "✕ FAIL")} — {chk.Component}",
                    FontSize = 13.5,
                    FontWeight = FontWeights.Bold,
                    Foreground = (WpfBrush)FindResource(chk.Passed ? "CardSuccessTitle" : "CardDangerTitle")
                });
                sp.Children.Add(new TextBlock
                {
                    Text = chk.Details,
                    FontSize = 12,
                    Foreground = (WpfBrush)FindResource(chk.Passed ? "CardSuccessFg" : "CardDangerFg"),
                    Margin = new Thickness(0, 2, 0, 0),
                    TextWrapping = TextWrapping.Wrap
                });
                card.Child = sp;
                CompatTestPanel.Children.Add(card);
            }
            UpdatesCompStatusText.Text = report.AllPassed
                ? $"All {report.Checks.Count} compatibility checks passed!"
                : $"{report.Checks.Count(c => c.Passed)}/{report.Checks.Count} compatibility checks passed. Review flagged items below.";
        }
        finally
        {
            RunCompatTestBtn.IsEnabled = true;
        }
    }

    private async void UpdateStemToolsBtn_Click(object sender, RoutedEventArgs e)
    {
        UpdateStemToolsBtn.IsEnabled = false;
        try
        {
            var (ok, msg) = await _compUpdater.UpdateStemToolsWithRollbackAsync(status =>
                Dispatcher.Invoke(() => UpdatesCompStatusText.Text = status));
            UpdatesCompStatusText.Text = msg;
            WpfMessageBox.Show(msg, ok ? "Stem Tools Updated" : "Update Status", MessageBoxButton.OK, ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }
        finally
        {
            UpdateStemToolsBtn.IsEnabled = true;
        }
    }

    private void HallOfFameBtn_Click(object sender, RoutedEventArgs e)
    {
        var achievements = RockHallOfFameService.GetAllAchievements();
        int earned = achievements.Count(a => a.IsUnlocked);
        var dialog = new Window
        {
            Owner = this, Title = "Rock Hall of Fame", Width = 840, Height = 660, MaxWidth = SystemParameters.WorkArea.Width,
            WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
            MaxHeight = SystemParameters.WorkArea.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = (WpfBrush)FindResource("BgStage"),
            FontFamily = FontFamily
        };
        dialog.Resources.MergedDictionaries.Add(Resources.MergedDictionaries[0]);
        dialog.Resources.MergedDictionaries.Add(Resources.MergedDictionaries[1]);
        var layout = new DockPanel { Margin = new Thickness(20) };
        var header = new StackPanel();
        header.Children.Add(new TextBlock { Text = "★  ROCK HALL OF FAME", FontSize = 26,
            FontWeight = FontWeights.Black, Foreground = (WpfBrush)FindResource("AccentFlameText") });
        header.Children.Add(new TextBlock { Text = $"{earned} of {achievements.Count} achievements unlocked",
            Foreground = (WpfBrush)FindResource("TextSecondary"), Margin = new Thickness(0, 6, 0, 8) });
        header.Children.Add(new System.Windows.Controls.ProgressBar { Minimum = 0, Maximum = achievements.Count,
            Value = earned, Height = 6, Foreground = (WpfBrush)FindResource("FlameGradient"), Margin = new Thickness(0, 0, 0, 12) });
        DockPanel.SetDock(header, Dock.Top);
        layout.Children.Add(header);
        var close = new System.Windows.Controls.Button { Content = "Close", IsCancel = true,
            Style = (Style)FindResource("BlueButton"), Margin = new Thickness(4, 12, 4, 0) };
        DockPanel.SetDock(close, Dock.Bottom);
        layout.Children.Add(close);
        var cards = new WrapPanel();
        UserProfileDialog.PopulateAchievements(cards, achievements);
        layout.Children.Add(new ScrollViewer { Content = cards, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        dialog.Content = layout;
        EnableDialogPad(dialog);
        dialog.ShowDialog();
    }

    private void SettingsGpuToggle_CheckedChanged(object sender, RoutedPropertyChangedEventArgs<bool> e)
    {
        if (!IsLoaded || SettingsGpuToggle.IsChecked == AppConfig.Current.EnableGpuAcceleration) return;
        bool enabled = SettingsGpuToggle.IsChecked;
        AppConfig.Current.EnableGpuAcceleration = enabled;
        AppConfig.Save();
        GpuAccelerationService.ApplyRenderMode(enabled);
        RefreshGpuTelemetryDisplay();
        if (IsLoaded) ShowStageToast("Rendering", GpuAccelerationService.GetStatusBadge());
    }

    private void QualityRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (QualityUltraRadio?.IsChecked == true)
        {
            AppConfig.Current.VisualEffectsQuality = "Ultra";
            if (GpuTelemetryFpsText != null) GpuTelemetryFpsText.Text = "ULTRA";
        }
        else if (QualityBalancedRadio?.IsChecked == true)
        {
            AppConfig.Current.VisualEffectsQuality = "Balanced";
            if (GpuTelemetryFpsText != null) GpuTelemetryFpsText.Text = "BALANCED";
        }
        else if (QualityBatteryRadio?.IsChecked == true)
        {
            AppConfig.Current.VisualEffectsQuality = "BatterySaver";
            if (GpuTelemetryFpsText != null) GpuTelemetryFpsText.Text = "BATTERY SAVER";
        }
        AppConfig.Save();
    }

    private void BatchMedleyBtn_Click(object sender, RoutedEventArgs e)
    {
        var selectedSongs = _allSongs.Where(s => _selectedExportIds.Contains(s.SongId)).ToList();
        if (selectedSongs.Count < 2)
        {
            WpfMessageBox.Show("Please check at least 2 songs in My Customs to assemble an Endless Rock Concert Medley!", "Endless Medley Engine", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var chartList = new List<(string ChartContent, double DurationSec, double Bpm)>();
        foreach (var s in selectedSongs)
        {
            string chartPath = Path.Combine(_gh3.GamePath, "DATA", "PAK", "Custom_Songs", s.SongId, "notes.chart");
            string content = File.Exists(chartPath) ? File.ReadAllText(chartPath) : "";
            chartList.Add((content, 180.0, 130.0));
        }

        PageCustoms_StageHud.Report(50, "ASSEMBLING ENDLESS MEDLEY", $"Stitching {selectedSongs.Count} tracks with continuous beat grids & transition drum fills...");
        var (ok, msg, stitched) = EndlessMedleyService.StitchCharts(chartList);
        if (ok)
        {
            PageCustoms_StageHud.Finish("Endless Rock Concert Medley generated!");
            RockHallOfFameService.UnlockAchievement("MEDLEY_MARATHON");
            ShowStageToast("🎸 MEDLEY READY!", $"{selectedSongs.Count}-Song non-stop marathon stitched!", "#F97316");
            WpfMessageBox.Show(msg, "Endless Rock Concert Medley", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        else
        {
            PageCustoms_StageHud.SetError("MEDLEY FAILED", msg);
            WpfMessageBox.Show(msg, "Medley Builder", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
