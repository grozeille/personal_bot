using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MuseTablet.UI;
using NAudio.Wave;
using SkiaSharp;
using TabletApp.AI;
using TabletApp.UI;
using TabletApp.Uno;
using TabletApp.Vision;
using Windows.Graphics.Imaging;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Media.MediaProperties;

namespace MuseTablet.Muse;

internal sealed record MuseImageDisplayRequest(byte[] ImageBytes, string? Caption, double DurationSeconds, bool KeepOpen = false);
internal sealed record MuseVideoDisplayRequest(byte[] VideoBytes, string MimeType, string? Title, bool AutoCloseOnEnd);
internal sealed record MuseSoundEffectRequest(string SoundName, byte[] Pcm24k);
internal sealed record MuseCameraCaptureResult(
    byte[] JpegBytes,
    string Facing,
    string DeviceName,
    bool FaceFramed = false,
    int FacesCount = 0,
    bool HeadConnected = false,
    double? FinalYaw = null,
    double? FinalPitch = null);

internal sealed record DeviceBatterySnapshot(
    bool HasBattery,
    int? Percent,
    bool? PluggedIn,
    bool? Charging,
    bool IsLow,
    int? RemainingMinutes = null);

/// <summary>
/// Exécuteur des outils locaux exposés par MuseTablet à Meta Muse (via link.register / commands_v2) :
/// - Heure locale, localisation WinRT et météo Open-Meteo + guide d'habillement (LocalContextTools)
/// - Jeu de Uno Express complet avec affichage des cartes plein écran sur la tablette (UnoEngine + UnoTable)
/// - Mini-apps Web interactives vibe-codées affichées dans WebView2 sandboxé (ui.*)
/// - Affichage plein écran d'images générées (ui.show_image) et lecture plein écran de vidéos générées (ui.show_video).
/// </summary>
internal sealed class MuseDeviceTools
{
    internal const string GameAppPrefix = "patate-";
    private const int MaxAppHtmlBytes = 256 * 1024;
    private const int MaxImageBytes = 12 * 1024 * 1024;
    private const int MaxVideoBytes = 32 * 1024 * 1024;
    // Fenêtre idéale JPEG pour camera.capture sur `/api/gadget/control` :
    // - Planche à 48 Ko (~65 Ko base64 > ~50 Ko spillover Muse VM -> toujours un fichier `device.invoke-*.json` neuf)
    // - Plafond officiel Meta `JPEG_MAX_BYTES = 150 * 1024` (~200 Ko base64 < 256 Ko `MAX_CONTROL_MESSAGE_BYTES`
    //   du flux `/api/gadget/control`, sinon le serveur coupe la connexion avec EOF !).
    internal const int MinMuseSpilloverJpegBytes = 49_152;
    internal const int MaxCameraJpegBytes = 150 * 1024;
    internal static readonly SemaphoreSlim HighResCameraGate = new(1, 1);
    private readonly IDeviceLocationService _location;
    private readonly IWeatherService _weather;
    private readonly UnoGame _uno = new();
    private readonly UnoSessionTracker _unoSession = new();
    private readonly Random _rng;
    private readonly Func<DateTime> _now;
    private readonly string _appsDir;
    private readonly Func<string, CancellationToken, Task<byte[]?>> _imageFetcher;
    private readonly Func<string, CancellationToken, Task<MuseCameraCaptureResult>> _cameraCapturer;
    private readonly Func<string, bool, CancellationToken, Task<MuseCameraCaptureResult?>> _framedCameraCapturer;
    private readonly Func<CancellationToken, Task<MuseSpeakerLookResult?>> _speakerLookRunner;
    private readonly Func<DeviceBatterySnapshot> _batteryProvider;
    private MuseDockDetector _dockDetector;
    private MuseIdlePresenceService? _idlePresence;
    private Func<(double Gx, double Gy, double Gz, double Ax, double Ay, double Az)?> _motionReader;
    private MuseRoomMapStore _roomMaps;
    private readonly Func<string, CancellationToken, Task<byte[]?>> _quickRoomFrameCapturer;
    private readonly Func<int, CancellationToken, Task> _roomScanDelay;
    private readonly MuseHeadController _head;
    private readonly MuseRoutineStore _routines;
    private readonly MuseUrlSafetyFilter _urlFilter;
    private readonly MuseImagePrinter _printer;
    private readonly MuseChromecastClient _cast;
    private readonly MuseAndroidTvAdbClient _adb;
    private readonly MuseSamsungTvClient _samsung;
    private readonly MuseTvDeviceStore _tvDevices;
    private readonly MuseImacClient _imac;
    private readonly MuseInboxStore _inbox;
    private readonly MuseSpotifyClient _spotify;
    private readonly object _unoLock = new();
    private readonly object _currentAppLock = new();
    private string? _currentAppSlug;
    private bool _interactiveWebAppOpen; // webapp/jeu interactif à l'écran : tête immobile (voir IsInteractiveWebAppOpenAsync)
    private bool _settingsOpen; // panneau Réglages ouvert (repli si SettingsOpenProvider absent)
    private readonly object _lastImageLock = new();
    private byte[]? _lastDisplayedImageBytes;
    private string? _lastDisplayedImageCaption;
    private readonly object _gestureDedupLock = new();
    private string? _lastGestureName;
    private DateTime _lastGestureUtc;
    private static readonly TimeSpan GestureDedupWindow = TimeSpan.FromMilliseconds(3500);
    private static readonly TimeSpan DoubleGestureDedupWindow = TimeSpan.FromMilliseconds(7000);

    // Réflexes synchronisés + pensée en attente + journal (spec reflexes §3/§5/§6)
    private readonly MuseInteractionJournal _journal;
    private readonly MuseThoughtStore _thoughts;
    private readonly MuseReflexSettingsStore _reflexSettings;
    private readonly MuseReflexGate _reflexGate = new();
    private DateTime _lastAgentGestureUtc = DateTime.MinValue;
    private readonly object _weatherWatchLock = new();
    private MuseWeatherSnapshot? _lastWeatherSnapshot;
    private bool _weatherStateLoaded;
    private DateTime _nextWeatherCheckUtc = DateTime.MinValue;
    private readonly string _weatherStatePath;

    public MuseHeadController Head => _head;
    public MuseDockDetector DockDetector => _dockDetector;
    public MuseRoomMapStore RoomMaps => _roomMaps;
    public MuseRoutineStore Routines => _routines;
    public MuseUrlSafetyFilter UrlFilter => _urlFilter;
    public MuseImagePrinter Printer => _printer;
    public MuseChromecastClient Chromecast => _cast;
    public MuseAndroidTvAdbClient AndroidTvAdb => _adb;
    public MuseSamsungTvClient SamsungTv => _samsung;
    public MuseTvDeviceStore TvDevices => _tvDevices;
    public MuseImacClient Imac => _imac;
    public MuseInboxStore Inbox => _inbox;
    public MuseSpotifyClient Spotify => _spotify;
    public MuseInteractionJournal Journal => _journal;
    public MuseThoughtStore Thoughts => _thoughts;
    public MuseReflexSettingsStore ReflexSettings => _reflexSettings;

    /// <summary>État de la pensée en attente changé (icône visage à resynchroniser).</summary>
    public event Action? ThoughtChanged;

    /// <summary>Fournisseurs optionnels branchés par MuseTabletForm sur MuseWebAppOverlay pour diagnostiquer les mini-apps.</summary>
    public Func<int, CancellationToken, Task<MuseWebDiagnostics?>>? WebInitialDiagnosticsWaiter { get; set; }
    public Func<bool, CancellationToken, Task<MuseWebDiagnostics?>>? WebDiagnosticsProvider { get; set; }

    /// <summary>Fournisseur optionnel branché par MuseTabletForm : le panneau Réglages est-il ouvert ? (garde tête immobile)</summary>
    public Func<bool>? SettingsOpenProvider { get; set; }

    /// <summary>Fournisseur optionnel branché par MuseTabletForm : le DRM Widevine Spotify est-il déjà chaud ?</summary>
    public Func<bool>? SpotifyWidevineReadyProvider { get; set; }

    /// <summary>Branche le détecteur de support (micro-pan + gyroscope) géré par MuseTabletForm.</summary>
    public void SetDockIntegration(
        MuseDockDetector detector,
        Func<(double Gx, double Gy, double Gz, double Ax, double Ay, double Az)?> motionReader)
    {
        _dockDetector = detector ?? throw new ArgumentNullException(nameof(detector));
        _motionReader = motionReader ?? (() => null);
    }

    /// <summary>Branche le stockage local de cartographie des pièces (`rooms.json`).</summary>
    public void SetRoomMapStore(MuseRoomMapStore store)
    {
        _roomMaps = store ?? throw new ArgumentNullException(nameof(store));
    }

    /// <summary>Branche le service autonome de présence en inactivité (`head.idle_scan`).</summary>
    public void SetIdlePresenceService(MuseIdlePresenceService service)
    {
        _idlePresence = service ?? throw new ArgumentNullException(nameof(service));
    }

    /// <summary>Callback optionnel de diagnostic (ex. trace détaillée du cadrage visage ONNX).</summary>
    public Action<string>? DiagnosticLog { get; set; }

    private static readonly Lazy<IReadOnlyList<byte[]>> EmbeddedProutSamples = new(LoadEmbeddedProutSamples);
    private int _lastProutIndex = -1;

    public event Action<UnoTableState?>? UnoTableChanged;
    public event Action? UnoTurnCompleted; // Patate vient de poser une carte ou piocher -> au tour de l'humain (pas d'écoute de suivi)
    public event Action<string>? EmotionSuggested;
    public event Action<MuseWebAppRequest>? WebAppRequested;
    public Func<string, string, CancellationToken, Task<Dictionary<string, object?>>>? WebAppActionCaller { get; set; }
    public event Action<string>? WebAppActionInvoked; // action non-lecture appelée (ex. human_played) -> protège l'annonce vocale contre conversation.stop(silent=true)
    public event Action<MuseWebUrlRequest>? WebUrlRequested;
    public event Action? WebAppCloseRequested;
    public event Action<MuseImageDisplayRequest>? ImageRequested;
    public event Action<MuseVideoDisplayRequest>? VideoRequested;
    public event Action<MuseSoundEffectRequest>? SoundRequested;
    public event Action<string, float, float, float>? VoiceToneChanged; // (toneId, pitchFactor, robotMix, vocoderFreqHz)
    public event Action<MuseCameraCaptureResult>? CameraPhotoCaptured;
    public event Action<bool>? StopConversationRequested;
    public event Action<string?>? SettingsRequested;
    public event Action<string>? SpotifyPlayerRequested;
    public event Action<string, string>? PatateSingRequested; // (trackUri, "start"|"stop")
    public event Action<bool>? SpotifyStoryTimerChanged; // true = démarrer/relancer 30 min, false = annuler
    public event Action<string>? SpotifyPlaybackControlled; // play, play_story, pause, resume, next, previous, volume
    public event Action<byte[]>? SpeakerFaceCaptured; // miniature JPEG silencieuse après head.look_at_face
    private bool _spotifyStoryModeActive;

    public MuseDeviceTools(
        IDeviceLocationService? location = null,
        IWeatherService? weather = null,
        Random? rng = null,
        Func<DateTime>? now = null,
        string? appsDirectory = null,
        Func<string, CancellationToken, Task<byte[]?>>? imageFetcher = null,
        Func<string, CancellationToken, Task<MuseCameraCaptureResult>>? cameraCapturer = null,
        MuseHeadController? headController = null,
        MuseRoutineStore? routineStore = null,
        MuseUrlSafetyFilter? urlSafetyFilter = null,
        MuseImagePrinter? imagePrinter = null,
        MuseChromecastClient? chromecastClient = null,
        MuseAndroidTvAdbClient? androidTvAdbClient = null,
        MuseSamsungTvClient? samsungTvClient = null,
        MuseImacClient? imacClient = null,
        MuseInboxStore? inboxStore = null,
        MuseSpotifyClient? spotifyClient = null,
        Func<string, bool, CancellationToken, Task<MuseCameraCaptureResult?>>? framedCameraCapturer = null,
        Func<CancellationToken, Task<MuseSpeakerLookResult?>>? speakerLookRunner = null,
        MuseTvDeviceStore? tvDeviceStore = null,
        Func<DeviceBatterySnapshot>? batteryProvider = null,
        MuseDockDetector? dockDetector = null,
        Func<(double Gx, double Gy, double Gz, double Ax, double Ay, double Az)?>? motionReader = null,
        MuseRoomMapStore? roomMapStore = null,
        Func<string, CancellationToken, Task<byte[]?>>? quickRoomFrameCapturer = null,
        Func<int, CancellationToken, Task>? roomScanDelay = null)
    {
        _location = location ?? new DeviceLocationService();
        _weather = weather ?? new WeatherService(_location);
        _rng = rng ?? new Random();
        _now = now ?? (() => DateTime.Now);
        _appsDir = string.IsNullOrWhiteSpace(appsDirectory)
            ? Path.Combine(MuseCredentialStore.DefaultStateDirectory, "apps")
            : appsDirectory;
        _imageFetcher = imageFetcher ?? DefaultFetchImageAsync;
        _cameraCapturer = cameraCapturer ?? DefaultCaptureCameraAsync;
        _head = headController ?? new MuseHeadController();
        _framedCameraCapturer = framedCameraCapturer ?? ((facing, allowHeadMove, ct) => DefaultCaptureFramedCameraAsync(facing, _head, allowHeadMove, DiagnosticLog, ct));
        _speakerLookRunner = speakerLookRunner ?? (ct => MuseFaceFramer.LookAtSpeakerAsync(_head, ct, DiagnosticLog, adjustPitch: true, wideSweep: true));
        _batteryProvider = batteryProvider ?? ReadSystemBattery;
        _dockDetector = dockDetector ?? new MuseDockDetector();
        _motionReader = motionReader ?? (() => null);
        _quickRoomFrameCapturer = quickRoomFrameCapturer ?? DefaultCaptureQuickRoomFrameAsync;
        _roomScanDelay = roomScanDelay ?? Task.Delay;
        string stateDir = Path.GetDirectoryName(_appsDir) ?? MuseCredentialStore.DefaultStateDirectory;
        _roomMaps = roomMapStore ?? new MuseRoomMapStore(stateDir);
        _routines = routineStore ?? new MuseRoutineStore(stateDir);
        _urlFilter = urlSafetyFilter ?? new MuseUrlSafetyFilter(stateDir);
        _printer = imagePrinter ?? new MuseImagePrinter();
        _cast = chromecastClient ?? new MuseChromecastClient();
        _adb = androidTvAdbClient ?? new MuseAndroidTvAdbClient(stateDir);
        _samsung = samsungTvClient ?? new MuseSamsungTvClient(stateDir);
        _tvDevices = tvDeviceStore ?? new MuseTvDeviceStore(stateDir);
        _imac = imacClient ?? new MuseImacClient(stateDir);
        _inbox = inboxStore ?? new MuseInboxStore(stateDir);
        _spotify = spotifyClient ?? new MuseSpotifyClient(stateDir, rng: _rng);
        _journal = new MuseInteractionJournal(stateDir);
        _thoughts = new MuseThoughtStore(stateDir, _journal);
        _thoughts.Changed += () => ThoughtChanged?.Invoke();
        _reflexSettings = new MuseReflexSettingsStore(stateDir);
        _weatherStatePath = Path.Combine(stateDir, "weather-watch.json");
    }

    public bool IsUnoTableVisible
    {
        get
        {
            lock (_unoLock)
            {
                return _unoSession.ShouldKeepTableVisible(_uno, _now());
            }
        }
    }

    public UnoTableState? CurrentUnoTable
    {
        get
        {
            lock (_unoLock)
            {
                return _unoSession.ShouldKeepTableVisible(_uno, _now()) ? _unoSession.LastTable : null;
            }
        }
    }

    public string? BuildUnoResumeHint()
    {
        lock (_unoLock)
        {
            return _unoSession.BuildResumeContext(_uno, _now());
        }
    }

    public void CloseUnoGame()
    {
        lock (_unoLock)
        {
            _uno.Reset();
            _unoSession.Clear();
        }
        UnoTableChanged?.Invoke(null);
    }

    public async Task<Dictionary<string, object?>?> TryExecuteAsync(
        string command,
        JsonElement paramsEl,
        CancellationToken ct)
    {
        switch (command)
        {
            case "device.time":
                return Ok(new Dictionary<string, object?>
                {
                    ["datetime"] = LocalDateTimeTool.FormatNow(),
                });

            case "device.location":
            {
                DeviceLocation? loc = await _location.GetLocationAsync(ct).ConfigureAwait(false);
                return Ok(new Dictionary<string, object?>
                {
                    ["location"] = loc?.FormatSummary() ?? "Je n'arrive pas à déterminer la localisation actuelle.",
                });
            }

            case "device.weather":
            {
                string? city = ReadString(paramsEl, "city");
                string? day = ReadString(paramsEl, "day");
                string summary = await _weather.GetWeatherSummaryAsync(city, ct, day).ConfigureAwait(false);
                return Ok(new Dictionary<string, object?>
                {
                    ["weather"] = summary,
                });
            }

            case "device.battery":
                return HandleDeviceBattery();

            case "uno.new_game":
                return HandleUnoNewGame(paramsEl);

            case "uno.set_players":
                return HandleUnoSetPlayers(paramsEl);

            case "uno.play_turn":
                return HandleUnoPlayTurn(paramsEl);

            case "uno.undo_turn":
                return HandleUnoUndoTurn(paramsEl);

            case "uno.end_game":
                CloseUnoGame();
                return Ok(new Dictionary<string, object?>
                {
                    ["message"] = "Les cartes de Uno sont rangées et ton visage EVE est de nouveau affiché.",
                });

            case "ui.show_html":
                return await HandleUiShowHtmlAsync(paramsEl, ct).ConfigureAwait(false);

            case "ui.open_url":
                return await HandleUiOpenUrlAsync(paramsEl, ct).ConfigureAwait(false);

            case "ui.get_logs":
                return await HandleUiGetLogsAsync(paramsEl, ct).ConfigureAwait(false);

            case "ui.save_app":
                return HandleUiSaveApp(paramsEl);

            case "ui.set_app_thumbnail":
                return await HandleUiSetAppThumbnailAsync(paramsEl, ct).ConfigureAwait(false);

            case "ui.open_app":
                return await HandleUiOpenAppAsync(paramsEl, ct).ConfigureAwait(false);

            case "ui.reload_app":
                return await HandleUiReloadAppAsync(paramsEl, ct).ConfigureAwait(false);

            case "webapp.call_action":
                return await HandleWebAppCallActionAsync(paramsEl, ct).ConfigureAwait(false);

            case "webapp.get_state":
                return await HandleWebAppGetStateAsync(ct).ConfigureAwait(false);

            case "ui.list_apps":
                return HandleUiListApps();

            case "ui.show_games":
                return HandleUiShowGames();

            case "ui.delete_app":
                return HandleUiDeleteApp(paramsEl);

            case "ui.close":
                SetCurrentAppSlug(null);
                SetInteractiveWebAppOpen(false);
                WebAppCloseRequested?.Invoke();
                return Ok(new Dictionary<string, object?>
                {
                    ["message"] = "Affichage Web/image fermé, ton visage EVE est de nouveau affiché.",
                });

            case "ui.show_image":
                return await HandleUiShowImageAsync(paramsEl, ct).ConfigureAwait(false);

            case "printer.print_image":
                return await HandlePrintImageAsync(paramsEl, ct).ConfigureAwait(false);

            case "cast.list_devices":
                return await HandleCastListDevicesAsync(paramsEl, ct).ConfigureAwait(false);

            case "cast.show_image":
                return await HandleCastShowImageAsync(paramsEl, ct).ConfigureAwait(false);

            case "cast.stop":
                return await HandleCastStopAsync(paramsEl, ct).ConfigureAwait(false);

            case "tv.list_devices":
                return HandleTvListDevices();

            case "tv.now_playing":
                return await HandleTvNowPlayingAsync(paramsEl, ct).ConfigureAwait(false);

            case "tv.launch_show":
                return await HandleTvLaunchShowAsync(paramsEl, ct).ConfigureAwait(false);

            case "tv.switch_input":
                return await HandleTvSwitchInputAsync(paramsEl, ct).ConfigureAwait(false);

            case "tv.launch_app":
                return await HandleTvLaunchAppAsync(paramsEl, ct).ConfigureAwait(false);

            case "game.play_roblox":
                return await HandlePlayRobloxAsync(ct).ConfigureAwait(false);

            case "game.play_switch":
                return await HandlePlaySwitchAsync(ct).ConfigureAwait(false);

            case "inbox.add":
                return HandleInboxAdd(paramsEl);

            case "inbox.list":
                return HandleInboxList();

            case "inbox.consume":
                return HandleInboxConsume(paramsEl);

            case "patate.sing":
                return await HandlePatateSingAsync(paramsEl, ct).ConfigureAwait(false);

            case "spotify.search":
                return await HandleSpotifySearchAsync(paramsEl, ct).ConfigureAwait(false);

            case "spotify.play":
                return await HandleSpotifyPlayAsync(paramsEl, ct).ConfigureAwait(false);

            case "spotify.play_story":
                return await HandleSpotifyPlayStoryAsync(paramsEl, ct).ConfigureAwait(false);

            case "spotify.control":
                return await HandleSpotifyControlAsync(paramsEl, ct).ConfigureAwait(false);

            case "spotify.add_favorite_playlist":
                return await HandleSpotifyAddFavoritePlaylistAsync(paramsEl, ct).ConfigureAwait(false);

            case "spotify.list_favorite_playlists":
                return HandleSpotifyListFavoritePlaylists();

            case "spotify.remove_favorite_playlist":
                return HandleSpotifyRemoveFavoritePlaylist(paramsEl);

            case "ui.show_video":
                return await HandleUiShowVideoAsync(paramsEl, ct).ConfigureAwait(false);

            case "sound.play":
                return HandleSoundPlay(paramsEl);

            case "voice.set_tone":
                return HandleVoiceSetTone(paramsEl);

            case "camera.capture":
                return await HandleCameraCaptureAsync(paramsEl, ct).ConfigureAwait(false);

            case "head.gesture":
                return await HandleHeadGestureAsync(paramsEl, ct).ConfigureAwait(false);

            case "head.move":
                return await HandleHeadMoveAsync(paramsEl, ct).ConfigureAwait(false);

            case "head.look_at_face":
                return await HandleHeadLookAtFaceAsync(ct).ConfigureAwait(false);

            case "head.get_pose":
                return await HandleHeadGetPoseAsync(ct).ConfigureAwait(false);

            case "head.check_dock":
                return await HandleHeadCheckDockAsync(ct).ConfigureAwait(false);

            case "head.idle_scan":
                return HandleHeadIdleScan(paramsEl);

            case "head.reflexes":
                return HandleHeadReflexes(paramsEl);

            case "thought.set":
                return HandleThoughtSet(paramsEl);

            case "thought.get":
                return HandleThoughtGet();

            case "thought.clear":
                return HandleThoughtClear(paramsEl);

            case "thought.journal":
                return HandleThoughtJournal(paramsEl);

            case "room.scan":
                return await HandleRoomScanAsync(paramsEl, ct).ConfigureAwait(false);

            case "room.save_map":
                return HandleRoomSaveMap(paramsEl);

            case "room.set_ceiling":
                return await HandleRoomSetCeilingAsync(paramsEl, ct).ConfigureAwait(false);

            case "room.list":
                return HandleRoomList();

            case "room.look_at":
                return await HandleRoomLookAtAsync(paramsEl, ct).ConfigureAwait(false);

            case "room.recenter":
                return await HandleRoomRecenterAsync(ct).ConfigureAwait(false);

            case "conversation.stop":
            {
                bool silent = ReadBool(paramsEl, "silent") ?? false;
                StopConversationRequested?.Invoke(silent);
                return Ok(new Dictionary<string, object?>
                {
                    ["silent"] = silent,
                    ["message"] = silent
                        ? "Arrêt silencieux activé (faux positif / bruit de fond) : la tablette coupe tout son et repasse en veille immédiatement. Réponds exactement [SILENCE] sans rien dire."
                        : "Écoute de suivi arrêtée : la tablette repassera en veille 'Hey Patate' dès la fin de ta réponse (dis simplement 'Bye bye !').",
                });
            }

            case "ui.show_settings":
            {
                string? tab = ReadString(paramsEl, "tab")?.Trim().ToLowerInvariant();
                if (tab is not ("audio" or "stt" or "routines" or "spotify")) tab = null;
                SetSettingsOpen(true);
                SettingsRequested?.Invoke(tab);
                string desc = tab switch
                {
                    "spotify" => "Panneau « Paramètres > Spotify » ouvert sur la tablette : Client ID, connexion OAuth lecture seule et playlists par défaut.",
                    "routines" => "Panneau « Paramètres > Routines » ouvert sur la tablette : liste des routines avec boutons ON/OFF, Tester et Supprimer.",
                    "stt" => "Panneau « Paramètres > STT » ouvert sur la tablette : choix Local / Meta Voice Transcribe, clé API, IP et budget.",
                    _ => "Panneau « Paramètres » ouvert sur la tablette (onglets Audio, STT, Routines et Spotify).",
                };
                return Ok(new Dictionary<string, object?>
                {
                    ["tab"] = tab ?? "audio",
                    ["message"] = desc,
                });
            }

            case "routine.list":
                return HandleRoutineList();

            case "routine.set":
                return HandleRoutineSet(paramsEl);

            case "routine.delete":
                return HandleRoutineDelete(paramsEl);

            default:
                return null;
        }
    }

    private static DeviceBatterySnapshot ReadSystemBattery()
    {
        try
        {
            PowerStatus ps = SystemInformation.PowerStatus;
            bool hasBattery = (ps.BatteryChargeStatus & BatteryChargeStatus.NoSystemBattery) == 0
                && ps.BatteryLifePercent is >= 0f and <= 1f;
            int? percent = hasBattery
                ? Math.Clamp((int)Math.Round(ps.BatteryLifePercent * 100f), 0, 100)
                : null;
            bool? pluggedIn = ps.PowerLineStatus switch
            {
                PowerLineStatus.Online => true,
                PowerLineStatus.Offline => false,
                _ => null,
            };
            bool? charging = hasBattery ? (ps.BatteryChargeStatus & BatteryChargeStatus.Charging) != 0 : null;
            bool isLow = hasBattery
                && pluggedIn != true
                && ((ps.BatteryChargeStatus & (BatteryChargeStatus.Low | BatteryChargeStatus.Critical)) != 0
                    || percent is <= 15);
            int? remainingMinutes = hasBattery && pluggedIn == false && ps.BatteryLifeRemaining > 0
                ? Math.Max(1, (int)Math.Round(ps.BatteryLifeRemaining / 60.0))
                : null;
            return new DeviceBatterySnapshot(hasBattery, percent, pluggedIn, charging, isLow, remainingMinutes);
        }
        catch
        {
            return new DeviceBatterySnapshot(false, null, null, null, false, null);
        }
    }

    private Dictionary<string, object?> HandleDeviceBattery()
    {
        DeviceBatterySnapshot snap = _batteryProvider();
        string message = FormatBatteryMessage(snap);
        return Ok(new Dictionary<string, object?>
        {
            ["has_battery"] = snap.HasBattery,
            ["percent"] = snap.Percent,
            ["plugged_in"] = snap.PluggedIn,
            ["charging"] = snap.Charging,
            ["is_low"] = snap.IsLow,
            ["remaining_minutes"] = snap.RemainingMinutes,
            ["message"] = message,
        });
    }

    internal static string FormatBatteryMessage(DeviceBatterySnapshot snap)
    {
        if (!snap.HasBattery || !snap.Percent.HasValue)
        {
            return snap.PluggedIn == true
                ? "Aucune batterie détectée (alimentation secteur)."
                : "Impossible de lire le niveau de batterie.";
        }

        string powerState = snap.PluggedIn switch
        {
            true => snap.Charging == true ? "sur secteur (en charge)" : "sur secteur",
            false => "débranchée (sur batterie)",
            _ => "état d'alimentation inconnu",
        };
        string prefix = snap.IsLow ? $"Batterie faible : {snap.Percent.Value} %" : $"Batterie à {snap.Percent.Value} %";
        string eta = "";
        if (snap.PluggedIn == false && snap.RemainingMinutes is > 0)
        {
            int mins = snap.RemainingMinutes.Value;
            eta = mins >= 60
                ? $" (environ {mins / 60} h {mins % 60:00} restantes)"
                : $" (environ {mins} min restantes)";
        }
        return $"{prefix}, {powerState}{eta}.";
    }

    private Dictionary<string, object?> HandleRoutineList()
    {
        IReadOnlyList<MuseRoutine> list = _routines.List();
        MusePendingRoutine? pending = _routines.GetActivePending(DateTime.Now);
        return Ok(new Dictionary<string, object?>
        {
            ["count"] = list.Count,
            ["pending"] = pending is null ? null : new Dictionary<string, object?>
            {
                ["routine_id"] = pending.RoutineId,
                ["label"] = pending.Label,
                ["expires_at"] = pending.ExpiresAtLocal.ToString("HH:mm"),
            },
            ["inbox_count"] = _inbox.CountActive(DateTime.UtcNow),
            ["routines"] = list.Select(r => new Dictionary<string, object?>
            {
                ["id"] = r.Id,
                ["label"] = r.Label,
                ["trigger"] = r.Trigger,
                ["triggers"] = r.Triggers,
                ["delivery"] = r.Delivery,
                ["time"] = r.Time,
                ["days"] = r.Days,
                ["enabled"] = r.Enabled,
                ["require_light"] = r.RequireLight,
                ["window_minutes"] = r.WindowMinutes,
                ["cooldown_minutes"] = r.CooldownMinutes,
                ["expires_at"] = r.ExpiresAt,
                ["expires_after_minutes"] = r.ExpiresAfterMinutes,
                ["prompt"] = r.Prompt,
                ["last_fired_date"] = r.LastFiredDate,
            }).ToList(),
        });
    }

    private Dictionary<string, object?> HandleRoutineSet(JsonElement paramsEl)
    {
        string id = ReadString(paramsEl, "id") ?? ReadString(paramsEl, "label") ?? "";
        string? time = ReadString(paramsEl, "time");
        string prompt = ReadString(paramsEl, "prompt") ?? "";
        string? label = ReadString(paramsEl, "label");
        string? trigger = ReadString(paramsEl, "trigger");
        string? delivery = ReadString(paramsEl, "delivery");
        var triggers = new List<string>();
        if (paramsEl.ValueKind == JsonValueKind.Object && paramsEl.TryGetProperty("triggers", out JsonElement triggersEl))
        {
            if (triggersEl.ValueKind == JsonValueKind.String && triggersEl.GetString() is { } ts)
            {
                triggers.Add(ts);
            }
            else if (triggersEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in triggersEl.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is { } t)
                    {
                        triggers.Add(t);
                    }
                }
            }
        }
        int? cooldownMinutes = ReadInt(paramsEl, "cooldown_minutes");
        bool? enabled = ReadBool(paramsEl, "enabled");
        bool? requireLight = ReadBool(paramsEl, "require_light");
        int? windowMinutes = ReadInt(paramsEl, "window_minutes");
        string? expiresAt = ReadString(paramsEl, "expires_at");
        int? expiresAfterMinutes = ReadInt(paramsEl, "expires_after_minutes");
        var days = new List<string>();
        if (paramsEl.ValueKind == JsonValueKind.Object && paramsEl.TryGetProperty("days", out JsonElement daysEl))
        {
            if (daysEl.ValueKind == JsonValueKind.String && daysEl.GetString() is { } s)
            {
                days.Add(s);
            }
            else if (daysEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in daysEl.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is { } d)
                    {
                        days.Add(d);
                    }
                }
            }
        }

        try
        {
            MuseRoutine saved = _routines.Upsert(
                id, time, days, prompt, label, enabled, requireLight, windowMinutes, expiresAt, expiresAfterMinutes,
                trigger, delivery, cooldownMinutes, triggers.Count > 0 ? triggers : null);
            string whenDesc = saved.IsCommandTrigger
                ? (saved.Triggers.Count > 0 ? $"commande à la demande ({string.Join(", ", saved.Triggers)})" : "commande à la demande")
                : (saved.IsEventTrigger
                    ? $"événement « {saved.Trigger} »"
                    : $"{saved.Time} ({string.Join(", ", saved.Days)})");
            string modeDesc = saved.IsQueuedDelivery ? "en file d'attente (notification)" : "immédiat";
            return Ok(new Dictionary<string, object?>
            {
                ["id"] = saved.Id,
                ["trigger"] = saved.Trigger,
                ["triggers"] = saved.Triggers,
                ["delivery"] = saved.Delivery,
                ["time"] = saved.Time,
                ["days"] = saved.Days,
                ["enabled"] = saved.Enabled,
                ["require_light"] = saved.RequireLight,
                ["window_minutes"] = saved.WindowMinutes,
                ["cooldown_minutes"] = saved.CooldownMinutes,
                ["expires_at"] = saved.ExpiresAt,
                ["expires_after_minutes"] = saved.ExpiresAfterMinutes,
                ["message"] = $"Routine « {saved.Label} » ({saved.Id}) enregistrée ({whenDesc}, livraison {modeDesc}).",
            });
        }
        catch (ArgumentException ex)
        {
            return new Dictionary<string, object?> { ["ok"] = false, ["error"] = ex.Message };
        }
    }

    private Dictionary<string, object?> HandleRoutineDelete(JsonElement paramsEl)
    {
        string id = ReadString(paramsEl, "id") ?? "";
        bool removed = _routines.Delete(id);
        return Ok(new Dictionary<string, object?>
        {
            ["deleted"] = removed,
            ["id"] = id,
            ["message"] = removed ? $"Routine « {id} » supprimée." : $"Aucune routine trouvée avec l'id « {id} ».",
        });
    }

    internal static int EmbeddedProutCount => EmbeddedProutSamples.Value.Count;

    private static IReadOnlyList<byte[]> LoadEmbeddedProutSamples()
    {
        var list = new List<byte[]>();
        Assembly asm = typeof(MuseDeviceTools).Assembly;
        foreach (string resName in asm.GetManifestResourceNames()
            .Where(n => n.StartsWith("MuseTablet.Sounds.prout-", StringComparison.OrdinalIgnoreCase)
                && n.EndsWith(".wav", StringComparison.OrdinalIgnoreCase))
            .OrderBy(n => n, StringComparer.Ordinal))
        {
            try
            {
                using Stream? stream = asm.GetManifestResourceStream(resName);
                if (stream is null) continue;
                using var reader = new WaveFileReader(stream);
                if (reader.WaveFormat.Encoding != WaveFormatEncoding.Pcm
                    || reader.WaveFormat.BitsPerSample != 16
                    || reader.WaveFormat.Channels != 1
                    || reader.WaveFormat.SampleRate != MuseVoiceCall.SampleRate)
                {
                    continue;
                }
                byte[] pcm = new byte[reader.Length];
                int read = reader.Read(pcm, 0, pcm.Length);
                if (read > 1000)
                {
                    list.Add(pcm[..read]);
                }
            }
            catch
            {
            }
        }
        return list;
    }

    internal static bool TryResolveVoiceTone(string? rawTone, out string toneId, out string label, out float pitchFactor, out float robotMix, out float vocoderFreqHz)
    {
        string key = (rawTone ?? "").Trim().ToLowerInvariant();
        // Normalisation légère des accents courants
        key = key.Replace('é', 'e').Replace('è', 'e').Replace('ê', 'e').Replace('ë', 'e').Replace('ï', 'i').Replace('_', ' ').Replace('-', ' ');
        switch (key)
        {
            case "tres grave":
            case "grave":
            case "voix grave":
            case "grosse voix":
            case "deep":
            case "low":
            case "ogre":
            case "monstre":
                toneId = "tres_grave";
                label = "Très grave";
                pitchFactor = 0.76f;
                robotMix = 0.0f;
                vocoderFreqHz = 0.0f;
                return true;

            case "":
            case "patate":
            case "normal":
            case "normale":
            case "defaut":
            case "default":
            case "reset":
            case "habituel":
            case "habituelle":
                toneId = "patate";
                label = "Patate";
                pitchFactor = MuseVoiceNoteClient.DefaultPitchFactor;
                robotMix = MuseVoiceNoteClient.DefaultRobotMix;
                vocoderFreqHz = 0.0f;
                return true;

            case "ecureuil":
            case "chipmunk":
            case "squirrel":
            case "aigu":
            case "aigue":
            case "souris":
            case "petite voix":
            case "high":
                toneId = "ecureuil";
                label = "Écureuil";
                pitchFactor = 1.78f;
                robotMix = 0.0f;
                vocoderFreqHz = 0.0f;
                return true;

            case "helium":
            case "tres aigu":
            case "tres aigue":
            case "tres tres aigu":
            case "tres tres aigue":
            case "super aigu":
            case "super aigue":
            case "ultra aigu":
            case "ultra aigue":
            case "plus aigu":
            case "plus aigue":
            case "squeaky":
            case "moustique":
            case "puce":
            case "fourmi":
            case "lutin":
            case "schtroumpf":
            case "mini":
                toneId = "helium";
                label = "Hélium";
                pitchFactor = 2.35f;
                robotMix = 0.0f;
                vocoderFreqHz = 0.0f;
                return true;

            case "robot":
            case "petit robot":
            case "petit ordi":
            case "ordi":
            case "ordinateur":
            case "computer":
            case "droide":
            case "android":
            case "vocoder":
                toneId = "robot";
                label = "Robot (Petit ordi)";
                pitchFactor = 1.0f;
                robotMix = 0.0f;
                vocoderFreqHz = 165.0f;
                return true;

            default:
                toneId = "";
                label = "";
                pitchFactor = MuseVoiceNoteClient.DefaultPitchFactor;
                robotMix = MuseVoiceNoteClient.DefaultRobotMix;
                vocoderFreqHz = 0.0f;
                return false;
        }
    }

    private Dictionary<string, object?> HandleVoiceSetTone(JsonElement paramsEl)
    {
        string? rawTone = ReadString(paramsEl, "tone") ?? ReadString(paramsEl, "preset") ?? ReadString(paramsEl, "name");
        if (!TryResolveVoiceTone(rawTone, out string toneId, out string label, out float pitch, out float robotMix, out float vocoderHz))
        {
            return new Dictionary<string, object?>
            {
                ["ok"] = false,
                ["error"] = $"Tonalité inconnue '{rawTone}'. Choix disponibles : tres_grave, patate, ecureuil, helium, robot.",
            };
        }

        VoiceToneChanged?.Invoke(toneId, pitch, robotMix, vocoderHz);
        return Ok(new Dictionary<string, object?>
        {
            ["tone"] = toneId,
            ["label"] = label,
            ["pitch"] = pitch,
            ["robot_mix"] = robotMix,
            ["vocoder_hz"] = vocoderHz,
            ["message"] = $"Voix changée en '{label}' dès cette réponse (reste active jusqu'au prochain changement).",
        });
    }

    private Dictionary<string, object?> HandleSoundPlay(JsonElement paramsEl)
    {
        string raw = (ReadString(paramsEl, "sound") ?? ReadString(paramsEl, "name") ?? "prout").Trim().ToLowerInvariant();
        string normalized = raw switch
        {
            "" or "prout" or "proute" or "fart" or "pet" or "pêt" or "pét" or "bruit de prout" => "prout",
            "rire" or "rigole" => "giggle",
            "oups" => "oops",
            "curieux" => "curious",
            "triste" => "sad",
            "ronfle" or "ronflement" => "snore",
            _ => raw,
        };

        byte[]? pcm = null;
        if (normalized == "prout")
        {
            IReadOnlyList<byte[]> samples = EmbeddedProutSamples.Value;
            if (samples.Count > 0)
            {
                int idx;
                lock (_unoLock)
                {
                    idx = samples.Count == 1 ? 0 : _rng.Next(samples.Count);
                    if (samples.Count > 1 && idx == _lastProutIndex)
                    {
                        idx = (idx + 1 + _rng.Next(samples.Count - 1)) % samples.Count;
                    }
                    _lastProutIndex = idx;
                }
                pcm = (byte[])samples[idx].Clone();
            }
            else
            {
                pcm = RobotSounds.Render("prout");
            }
        }
        else
        {
            pcm = RobotSounds.Render(normalized);
        }

        if (pcm is not { Length: > 0 })
        {
            return new Dictionary<string, object?>
            {
                ["ok"] = false,
                ["error"] = $"unknown sound '{raw}'. Supported: prout, giggle, wow, oops, curious, sad, snore.",
            };
        }

        SoundRequested?.Invoke(new MuseSoundEffectRequest(normalized, pcm));
        if (normalized == "prout")
        {
            EmotionSuggested?.Invoke("laugh");
        }
        else if (normalized == "giggle")
        {
            EmotionSuggested?.Invoke("laugh");
        }

        double durationMs = Math.Round(pcm.Length / (MuseVoiceCall.SampleRate * 2.0) * 1000.0);
        return Ok(new Dictionary<string, object?>
        {
            ["message"] = normalized == "prout"
                ? "Un vrai gros bruit de prout aléatoire vient d'être joué sur le haut-parleur de la tablette !"
                : $"Effet sonore « {normalized} » joué sur le haut-parleur de la tablette.",
            ["sound"] = normalized,
            ["duration_ms"] = durationMs,
        });
    }

    private static readonly HttpClient ImageHttp = new() { Timeout = TimeSpan.FromSeconds(45) };

    private static async Task<byte[]?> DefaultFetchImageAsync(string url, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            return null;
        }
        using HttpResponseMessage resp = await ImageHttp.GetAsync(uri, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) return null;
        byte[] bytes = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        return bytes.Length is > 0 and <= MaxVideoBytes ? bytes : null;
    }

    private async Task<Dictionary<string, object?>> HandleUiShowVideoAsync(JsonElement paramsEl, CancellationToken ct)
    {
        string? b64 = ReadString(paramsEl, "video_base64") ?? ReadString(paramsEl, "data_base64") ?? ReadString(paramsEl, "base64");
        string? url = ReadString(paramsEl, "url") ?? ReadString(paramsEl, "video_url") ?? ReadString(paramsEl, "path");
        string? title = ReadString(paramsEl, "title") ?? ReadString(paramsEl, "caption") ?? ReadString(paramsEl, "label");
        string mime = ReadString(paramsEl, "mime") ?? ReadString(paramsEl, "mime_type") ?? InferVideoMime(url);
        bool autoClose = ReadBool(paramsEl, "auto_close") ?? true;

        byte[]? bytes = null;
        if (!string.IsNullOrWhiteSpace(b64))
        {
            bytes = TryDecodeBase64Bytes(b64, MaxVideoBytes);
        }
        else if (!string.IsNullOrWhiteSpace(url))
        {
            if (url.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                bytes = TryDecodeBase64Bytes(url, MaxVideoBytes);
            }
            else
            {
                bytes = await _imageFetcher(url, ct).ConfigureAwait(false);
            }
        }

        if (bytes is not { Length: > 0 } || bytes.Length > MaxVideoBytes)
        {
            return new Dictionary<string, object?>
            {
                ["ok"] = false,
                ["error"] = "unable to load video: provide valid video_base64 or reachable url/path",
            };
        }

        VideoRequested?.Invoke(new MuseVideoDisplayRequest(bytes, mime, title, autoClose));
        return Ok(new Dictionary<string, object?>
        {
            ["message"] = "Vidéo lancée en plein écran sur la tablette (avec son et bouton « ← Retour Patate »).",
            ["bytes"] = bytes.Length,
            ["mime"] = mime,
            ["auto_close"] = autoClose,
        });
    }

    internal static string InferVideoMime(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return "video/mp4";
        if (url.Contains(".webm", StringComparison.OrdinalIgnoreCase)) return "video/webm";
        if (url.Contains(".ogv", StringComparison.OrdinalIgnoreCase) || url.Contains(".ogg", StringComparison.OrdinalIgnoreCase)) return "video/ogg";
        return "video/mp4";
    }

    private async Task<Dictionary<string, object?>> HandleUiShowImageAsync(JsonElement paramsEl, CancellationToken ct)
    {
        string? b64 = ReadString(paramsEl, "image_base64") ?? ReadString(paramsEl, "data_base64") ?? ReadString(paramsEl, "base64");
        string? url = ReadString(paramsEl, "url") ?? ReadString(paramsEl, "image_url") ?? ReadString(paramsEl, "path");
        string? caption = ReadString(paramsEl, "caption") ?? ReadString(paramsEl, "title");
        bool keepOpen = ReadBool(paramsEl, "keep_open") ?? ReadBool(paramsEl, "pin") ?? false;
        double? rawDuration = ReadDouble(paramsEl, "duration_seconds") ?? ReadDouble(paramsEl, "duration");
        if (rawDuration is <= 0)
        {
            keepOpen = true;
        }
        double duration = keepOpen ? 0.0 : Math.Clamp(rawDuration ?? 15.0, 3.0, 120.0);

        byte[]? bytes = null;
        if (!string.IsNullOrWhiteSpace(b64))
        {
            bytes = TryDecodeBase64Image(b64);
        }
        else if (!string.IsNullOrWhiteSpace(url))
        {
            if (url.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                bytes = TryDecodeBase64Image(url);
            }
            else
            {
                bytes = await _imageFetcher(url, ct).ConfigureAwait(false);
            }
        }

        if (bytes is not { Length: > 0 } || bytes.Length > MaxImageBytes)
        {
            return new Dictionary<string, object?>
            {
                ["ok"] = false,
                ["error"] = "unable to load image: provide valid image_base64 or reachable url",
            };
        }

        RememberDisplayedImage(bytes, caption);
        ImageRequested?.Invoke(new MuseImageDisplayRequest(bytes, caption, duration, keepOpen));
        return Ok(new Dictionary<string, object?>
        {
            ["message"] = keepOpen
                ? "Image affichée en plein écran et maintenue ouverte sans minuteur (boutons Imprimer, Coloriage et Fermer disponibles)."
                : $"Image affichée en plein écran sur la tablette pendant {Math.Round(duration)} secondes (fermeture tactile ou impression possible).",
            ["bytes"] = bytes.Length,
            ["duration_seconds"] = duration,
            ["keep_open"] = keepOpen,
            ["hint"] = "Actions possibles sur cette image affichée : printer.print_image(color=true|false) (version coloriage = génère N&B contours noirs nets sur fond blanc pur, affiche via ui.show_image puis imprime color=false) ou cast.show_image(device='Télé du haut'|'Télé du bas').",
        });
    }

    public (byte[] Bytes, string? Caption)? TryGetLastDisplayedImage()
    {
        lock (_lastImageLock)
        {
            return _lastDisplayedImageBytes is { Length: > 0 } b
                ? (b, _lastDisplayedImageCaption)
                : null;
        }
    }

    public void RememberDisplayedImage(byte[] imageBytes, string? caption = null)
    {
        if (imageBytes is not { Length: > 0 }) return;
        lock (_lastImageLock)
        {
            _lastDisplayedImageBytes = imageBytes;
            _lastDisplayedImageCaption = string.IsNullOrWhiteSpace(caption) ? null : caption.Trim();
        }
    }

    public MusePrintResult PrintLastDisplayedImage(bool color = true, int copies = 1)
    {
        byte[]? bytes;
        string? caption;
        lock (_lastImageLock)
        {
            bytes = _lastDisplayedImageBytes;
            caption = _lastDisplayedImageCaption;
        }
        if (bytes is not { Length: > 0 })
        {
            return new MusePrintResult(false, "Aucune image affichée récemment à imprimer.");
        }
        return _printer.PrintImageBytes(bytes, color: color, copies: copies, title: caption);
    }

    private async Task<Dictionary<string, object?>> HandlePrintImageAsync(JsonElement paramsEl, CancellationToken ct)
    {
        string? b64 = ReadString(paramsEl, "image_base64") ?? ReadString(paramsEl, "data_base64") ?? ReadString(paramsEl, "base64");
        string? url = ReadString(paramsEl, "url") ?? ReadString(paramsEl, "image_url") ?? ReadString(paramsEl, "path");
        string? title = ReadString(paramsEl, "title") ?? ReadString(paramsEl, "caption");
        bool color = ReadBool(paramsEl, "color") ?? true;
        string? colorMode = ReadString(paramsEl, "color_mode");
        if (!string.IsNullOrWhiteSpace(colorMode)
            && (colorMode.Equals("grayscale", StringComparison.OrdinalIgnoreCase)
                || colorMode.Equals("bw", StringComparison.OrdinalIgnoreCase)
                || colorMode.Equals("mono", StringComparison.OrdinalIgnoreCase)))
        {
            color = false;
        }
        int copies = ReadInt(paramsEl, "copies") ?? 1;

        byte[]? bytes = null;
        if (!string.IsNullOrWhiteSpace(b64))
        {
            bytes = TryDecodeBase64Image(b64);
        }
        else if (!string.IsNullOrWhiteSpace(url))
        {
            bytes = url.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
                ? TryDecodeBase64Image(url)
                : await _imageFetcher(url, ct).ConfigureAwait(false);
        }
        else
        {
            lock (_lastImageLock)
            {
                bytes = _lastDisplayedImageBytes;
                title ??= _lastDisplayedImageCaption;
            }
        }

        if (bytes is not { Length: > 0 } || bytes.Length > MaxImageBytes)
        {
            return new Dictionary<string, object?>
            {
                ["ok"] = false,
                ["error"] = "Aucune image disponible à imprimer : affiche d'abord une image avec ui.show_image ou fournis url/image_base64.",
            };
        }

        MusePrintResult res = await Task.Run(
            () => _printer.PrintImageBytes(bytes, color: color, copies: copies, title: title),
            ct).ConfigureAwait(false);

        if (!res.Ok)
        {
            return new Dictionary<string, object?>
            {
                ["ok"] = false,
                ["error"] = res.Message,
                ["printer"] = res.PrinterName,
            };
        }

        return Ok(new Dictionary<string, object?>
        {
            ["message"] = res.Message,
            ["printer"] = res.PrinterName,
            ["paper"] = res.Paper,
            ["color"] = res.Color,
            ["orientation"] = res.Orientation,
            ["copies"] = res.Copies,
        });
    }

    private async Task<Dictionary<string, object?>> HandleCastListDevicesAsync(JsonElement paramsEl, CancellationToken ct)
    {
        bool refresh = ReadBool(paramsEl, "refresh") ?? true;
        IReadOnlyList<MuseCastDevice> devices = await _cast.DiscoverDevicesAsync(forceRefresh: refresh, ct).ConfigureAwait(false);
        var list = devices.Select(d => new Dictionary<string, object?>
        {
            ["name"] = d.Name,
            ["ip"] = d.IpAddress,
            ["port"] = d.Port,
            ["model"] = d.Model,
        }).ToList();

        return Ok(new Dictionary<string, object?>
        {
            ["count"] = list.Count,
            ["devices"] = list,
            ["message"] = list.Count == 0
                ? "Aucune TV / Chromecast détectée sur le Wi-Fi."
                : $"TV disponibles : {string.Join(", ", devices.Select(d => d.Name))}.",
        });
    }

    private async Task<Dictionary<string, object?>> HandleCastShowImageAsync(JsonElement paramsEl, CancellationToken ct)
    {
        string? device = ReadString(paramsEl, "device") ?? ReadString(paramsEl, "tv") ?? ReadString(paramsEl, "target");
        string? b64 = ReadString(paramsEl, "image_base64") ?? ReadString(paramsEl, "data_base64") ?? ReadString(paramsEl, "base64");
        string? url = ReadString(paramsEl, "url") ?? ReadString(paramsEl, "image_url") ?? ReadString(paramsEl, "path");
        string? title = ReadString(paramsEl, "title") ?? ReadString(paramsEl, "caption");

        byte[]? bytes = null;
        if (!string.IsNullOrWhiteSpace(b64))
        {
            bytes = TryDecodeBase64Image(b64);
        }
        else if (!string.IsNullOrWhiteSpace(url))
        {
            bytes = url.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
                ? TryDecodeBase64Image(url)
                : await _imageFetcher(url, ct).ConfigureAwait(false);
        }
        else
        {
            lock (_lastImageLock)
            {
                bytes = _lastDisplayedImageBytes;
                title ??= _lastDisplayedImageCaption;
            }
        }

        if (bytes is not { Length: > 0 } || bytes.Length > MaxImageBytes)
        {
            return new Dictionary<string, object?>
            {
                ["ok"] = false,
                ["error"] = "Aucune image disponible à caster : affiche d'abord une image avec ui.show_image ou fournis url/image_base64.",
            };
        }

        MuseCastResult res = await _cast.CastImageAsync(bytes, device, title, ct).ConfigureAwait(false);
        if (!res.Ok)
        {
            return new Dictionary<string, object?>
            {
                ["ok"] = false,
                ["error"] = res.Message,
                ["device"] = res.DeviceName,
            };
        }

        return Ok(new Dictionary<string, object?>
        {
            ["message"] = res.Message,
            ["device"] = res.DeviceName,
            ["ip"] = res.DeviceIp,
        });
    }

    private async Task<Dictionary<string, object?>> HandleCastStopAsync(JsonElement paramsEl, CancellationToken ct)
    {
        string? device = ReadString(paramsEl, "device") ?? ReadString(paramsEl, "tv") ?? ReadString(paramsEl, "target");
        MuseCastResult res = await _cast.StopCastAsync(device, ct).ConfigureAwait(false);
        if (!res.Ok)
        {
            return new Dictionary<string, object?>
            {
                ["ok"] = false,
                ["error"] = res.Message,
            };
        }
        return Ok(new Dictionary<string, object?>
        {
            ["message"] = res.Message,
            ["device"] = res.DeviceName,
        });
    }

    public async Task<MuseTvLaunchResult> LaunchTvShowAsync(
        string? deviceQuery,
        string url,
        string? platformHint = null,
        string? title = null,
        CancellationToken ct = default)
    {
        IReadOnlyList<MuseCastDevice> devices = await _cast.DiscoverDevicesAsync(forceRefresh: false, ct).ConfigureAwait(false);
        MuseCastDevice? target = MuseChromecastClient.ResolveDevice(devices, deviceQuery);
        if (target is null && !string.IsNullOrWhiteSpace(deviceQuery))
        {
            devices = await _cast.DiscoverDevicesAsync(forceRefresh: true, ct).ConfigureAwait(false);
            target = MuseChromecastClient.ResolveDevice(devices, deviceQuery);
        }
        if (target is null)
        {
            string names = devices.Count > 0 ? string.Join(", ", devices.Select(d => d.Name)) : "aucune";
            return new MuseTvLaunchResult(false, $"TV « {deviceQuery ?? "(non précisée)"} » introuvable. TV disponibles : {names}.");
        }

        return await _adb.LaunchStreamingUrlAsync(target.Name, target.IpAddress, url, platformHint, title, ct).ConfigureAwait(false);
    }

    // --- TV Samsung Frame (entrées HDMI) + lancement d'apps Google TV + jeux iMac ---

    internal static bool TryParseHdmiInput(string? raw, out int hdmi)
    {
        hdmi = 0;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string normalized = raw.Trim().ToLowerInvariant().Replace(" ", "", StringComparison.Ordinal);
        if (normalized.StartsWith("hdmi", StringComparison.Ordinal)) normalized = normalized[4..].TrimStart('_', '-');
        if (int.TryParse(normalized, out int n) && n is >= 1 and <= 4)
        {
            hdmi = n;
            return true;
        }
        return false;
    }

    private Dictionary<string, object?> HandleTvListDevices()
    {
        IReadOnlyList<MuseTvDevice> list = _tvDevices.List();
        return Ok(new Dictionary<string, object?>
        {
            ["count"] = list.Count,
            ["devices"] = list.Select(d => new Dictionary<string, object?>
            {
                ["id"] = d.Id,
                ["name"] = d.Name,
                ["type"] = d.Type,
                ["ip"] = d.Ip,
                ["has_mac"] = !string.IsNullOrWhiteSpace(d.Mac),
                ["auto_power_on"] = d.AutoPowerOn,
                ["paired"] = d.Paired,
            }).ToList(),
            ["message"] = list.Count == 0
                ? "Aucune TV enregistrée dans Paramètres → TV."
                : $"{list.Count} TV enregistrée(s) : {string.Join(", ", list.Select(d => $"{d.Name} ({d.Type})"))}",
        });
    }

    private async Task<(MuseCastDevice? Target, IReadOnlyList<MuseCastDevice> Devices)> ResolveTvDeviceAsync(string? deviceQuery, CancellationToken ct)
    {
        // Vérifie d'abord les Google TV nommées dans Paramètres → TV (tv-devices.json).
        MuseTvDevice? saved = _tvDevices.Resolve(deviceQuery, MuseTvDevice.TypeGoogleTv);
        if (saved is not null && !string.IsNullOrWhiteSpace(saved.Ip))
        {
            var castFromSaved = new MuseCastDevice(saved.Name, saved.Ip, 8009, "Google TV");
            return (castFromSaved, new[] { castFromSaved });
        }

        IReadOnlyList<MuseCastDevice> devices = await _cast.DiscoverDevicesAsync(forceRefresh: false, ct).ConfigureAwait(false);
        MuseCastDevice? target = MuseChromecastClient.ResolveDevice(devices, deviceQuery);
        if (target is null && !string.IsNullOrWhiteSpace(deviceQuery))
        {
            devices = await _cast.DiscoverDevicesAsync(forceRefresh: true, ct).ConfigureAwait(false);
            target = MuseChromecastClient.ResolveDevice(devices, deviceQuery);
        }
        return (target, devices);
    }

    private async Task<(MuseCastDevice? Device, MuseTvDevice? SavedConfig)> ResolveSamsungTargetAsync(string? deviceQuery, CancellationToken ct)
    {
        MuseTvDevice? saved = _tvDevices.Resolve(deviceQuery, MuseTvDevice.TypeSamsung);
        if (saved is not null && !string.IsNullOrWhiteSpace(saved.Ip))
        {
            return (new MuseCastDevice(saved.Name, saved.Ip, 8009, "Samsung TV"), saved);
        }

        MuseCastDevice? frame = await ResolveFrameDeviceAsync(ct).ConfigureAwait(false);
        return (frame, saved);
    }

    private async Task<MuseCastDevice?> ResolveFrameDeviceAsync(CancellationToken ct)
    {
        IReadOnlyList<MuseCastDevice> devices = await _cast.DiscoverDevicesAsync(forceRefresh: false, ct).ConfigureAwait(false);
        MuseCastDevice? frame = devices.FirstOrDefault(d => d.Name.Contains("Frame", StringComparison.OrdinalIgnoreCase));
        if (frame is null)
        {
            devices = await _cast.DiscoverDevicesAsync(forceRefresh: true, ct).ConfigureAwait(false);
            frame = devices.FirstOrDefault(d => d.Name.Contains("Frame", StringComparison.OrdinalIgnoreCase));
        }
        if (frame is null)
        {
            // En veille profonde, la Frame peut ne plus répondre au mDNS/Cast :
            // repli sur l'IP configurée dans tv-devices.json / samsung-frame.json.
            MuseTvDevice? savedSamsung = _tvDevices.Resolve(null, MuseTvDevice.TypeSamsung);
            if (savedSamsung is not null && !string.IsNullOrWhiteSpace(savedSamsung.Ip))
            {
                frame = new MuseCastDevice(savedSamsung.Name, savedSamsung.Ip.Trim(), 8009, "Samsung Frame");
            }
            else
            {
                MuseSamsungFrameConfig cfg = _samsung.LoadConfig();
                if (!string.IsNullOrWhiteSpace(cfg.Ip))
                {
                    frame = new MuseCastDevice("Samsung Frame", cfg.Ip.Trim(), 8009, "Samsung Frame");
                }
            }
        }
        return frame;
    }

    private async Task<(bool Ok, string Name, string Ip, string Message)> PowerOnAndSwitchSamsungAsync(
        string? deviceQuery,
        int hdmi,
        bool powerOn,
        CancellationToken ct)
    {
        (MuseCastDevice? target, MuseTvDevice? saved) = await ResolveSamsungTargetAsync(deviceQuery, ct).ConfigureAwait(false);
        if (target is null)
        {
            string label = string.IsNullOrWhiteSpace(deviceQuery) ? "TV Samsung Frame" : $"TV Samsung « {deviceQuery} »";
            return (false, label, "", $"{label} introuvable sur le réseau (ajoute-la dans Paramètres → TV ou vérifie qu'elle est allumée sur le même Wi-Fi/LAN).");
        }

        MuseSamsungFrameConfig? cfg = saved?.ToSamsungConfig();
        if (cfg is not null && !powerOn)
        {
            cfg.AutoPowerOn = false;
        }
        else if (cfg is null && !powerOn)
        {
            cfg = _samsung.LoadConfig();
            cfg.AutoPowerOn = false;
        }

        MuseSamsungSwitchResult res = await _samsung.SwitchInputAsync(target.IpAddress, hdmi, cfg, saved?.TokenFile, ct).ConfigureAwait(false);
        return (res.Ok, target.Name, target.IpAddress, res.Message);
    }

    private static Dictionary<string, object?> GameStepsError(List<string> steps) => new()
    {
        ["ok"] = false,
        ["error"] = string.Join(" ", steps),
        ["steps"] = steps,
    };

    private async Task<Dictionary<string, object?>> HandleTvSwitchInputAsync(JsonElement paramsEl, CancellationToken ct)
    {
        int hdmi;
        string? rawInput = ReadString(paramsEl, "input");
        if (!TryParseHdmiInput(rawInput, out hdmi) && ReadInt(paramsEl, "input") is { } n && n is >= 1 and <= 4)
        {
            hdmi = n;
        }
        else if (!TryParseHdmiInput(rawInput, out hdmi))
        {
            return new Dictionary<string, object?>
            {
                ["ok"] = false,
                ["error"] = $"Entrée HDMI invalide : « {rawInput} » (attendu hdmi1, hdmi2, hdmi3 ou hdmi4).",
            };
        }

        string? deviceQuery = ReadString(paramsEl, "device") ?? ReadString(paramsEl, "tv");
        bool powerOn = ReadBool(paramsEl, "power_on") ?? true;
        (bool ok, string name, string ip, string message) = await PowerOnAndSwitchSamsungAsync(deviceQuery, hdmi, powerOn, ct).ConfigureAwait(false);
        if (!ok)
        {
            var err = new Dictionary<string, object?>
            {
                ["ok"] = false,
                ["error"] = message,
                ["input"] = hdmi,
            };
            if (!string.IsNullOrWhiteSpace(ip))
            {
                err["device"] = name;
                err["ip"] = ip;
            }
            return err;
        }
        return Ok(new Dictionary<string, object?>
        {
            ["message"] = message,
            ["device"] = name,
            ["ip"] = ip,
            ["input"] = hdmi,
        });
    }

    private async Task<Dictionary<string, object?>> HandleTvLaunchAppAsync(JsonElement paramsEl, CancellationToken ct)
    {
        string? deviceQuery = ReadString(paramsEl, "device") ?? ReadString(paramsEl, "tv") ?? "Télé du bas";
        string? appRaw = ReadString(paramsEl, "app") ?? ReadString(paramsEl, "package") ?? ReadString(paramsEl, "application");
        string? packageName = MuseAndroidTvAdbClient.ResolveTvAppPackage(appRaw);
        if (packageName is null)
        {
            return new Dictionary<string, object?>
            {
                ["ok"] = false,
                ["error"] = $"Application inconnue : « {appRaw} ». Applications connues : moonlight, steamlink, youtube, netflix, crunchyroll (ou package Android complet).",
            };
        }

        (MuseCastDevice? target, IReadOnlyList<MuseCastDevice> devices) = await ResolveTvDeviceAsync(deviceQuery, ct).ConfigureAwait(false);
        if (target is null)
        {
            string names = devices.Count > 0 ? string.Join(", ", devices.Select(d => d.Name)) : "aucune";
            return new Dictionary<string, object?>
            {
                ["ok"] = false,
                ["error"] = $"TV « {deviceQuery} » introuvable. TV disponibles : {names}.",
            };
        }

        MuseTvLaunchResult res = await _adb.LaunchAppAsync(target.Name, target.IpAddress, packageName, appRaw, ct).ConfigureAwait(false);
        if (!res.Ok)
        {
            return new Dictionary<string, object?>
            {
                ["ok"] = false,
                ["error"] = res.Message,
                ["device"] = target.Name,
                ["ip"] = target.IpAddress,
                ["package"] = packageName,
            };
        }
        return Ok(new Dictionary<string, object?>
        {
            ["message"] = res.Message,
            ["device"] = target.Name,
            ["ip"] = target.IpAddress,
            ["package"] = packageName,
            ["app"] = appRaw,
        });
    }

    /// <summary>
    /// Roblox : lance/vérifie Roblox sur l'iMac (SSH), puis bascule la Frame
    /// Samsung sur HDMI2 (entrée de l'iMac, confirmée par l'utilisateur).
    /// Échec rapide sans basculer si l'iMac/Roblox n'est pas prêt.
    /// </summary>
    private async Task<Dictionary<string, object?>> HandlePlayRobloxAsync(CancellationToken ct)
    {
        var steps = new List<string>();
        MuseImacResult imac = await _imac.EnsureRobloxAsync(ct).ConfigureAwait(false);
        steps.Add($"iMac : {imac.Message}");
        if (!imac.Ok) return GameStepsError(steps);

        (bool swOk, string tvName, _, string swMsg) = await PowerOnAndSwitchSamsungAsync(null, 2, powerOn: true, ct).ConfigureAwait(false);
        steps.Add(swMsg);
        if (!swOk) return GameStepsError(steps);

        return Ok(new Dictionary<string, object?>
        {
            ["message"] = string.Join(" ", steps),
            ["steps"] = steps,
            ["device"] = tvName,
            ["input"] = 2,
        });
    }

    /// <summary>
    /// Switch : lance la source sur l'iMac (Sunshine par défaut), lance
    /// Moonlight sur la Google TV « Télé du bas » (ADB), puis bascule la
    /// Frame sur HDMI1 (entrée de la Google TV, confirmée par l'utilisateur ;
    /// le CEC peut déjà l'avoir fait, on s'en assure explicitement).
    /// </summary>
    private async Task<Dictionary<string, object?>> HandlePlaySwitchAsync(CancellationToken ct)
    {
        var steps = new List<string>();
        MuseImacResult imac = await _imac.EnsureSwitchSourceAsync(ct).ConfigureAwait(false);
        steps.Add($"iMac (source Switch) : {imac.Message}");
        if (!imac.Ok) return GameStepsError(steps);

        (MuseCastDevice? streamer, IReadOnlyList<MuseCastDevice> devices) = await ResolveTvDeviceAsync("Télé du bas", ct).ConfigureAwait(false);
        if (streamer is null)
        {
            string names = devices.Count > 0 ? string.Join(", ", devices.Select(d => d.Name)) : "aucune";
            steps.Add($"Google TV « Télé du bas » introuvable (disponibles : {names}).");
            return GameStepsError(steps);
        }
        MuseTvLaunchResult moon = await _adb.LaunchAppAsync(streamer.Name, streamer.IpAddress, "com.limelight", "Moonlight", ct).ConfigureAwait(false);
        steps.Add(moon.Message);
        if (!moon.Ok) return GameStepsError(steps);

        (bool swOk, _, _, string swMsg) = await PowerOnAndSwitchSamsungAsync(null, 1, powerOn: true, ct).ConfigureAwait(false);
        steps.Add(swMsg);
        if (!swOk) return GameStepsError(steps);

        return Ok(new Dictionary<string, object?>
        {
            ["message"] = string.Join(" ", steps),
            ["steps"] = steps,
            ["device"] = streamer.Name,
            ["input"] = 1,
        });
    }

    private async Task<Dictionary<string, object?>> HandleTvNowPlayingAsync(JsonElement paramsEl, CancellationToken ct)
    {
        string? deviceQuery = ReadString(paramsEl, "device") ?? ReadString(paramsEl, "tv");
        IReadOnlyList<MuseCastDevice> devices = await _cast.DiscoverDevicesAsync(forceRefresh: false, ct).ConfigureAwait(false);

        List<MuseCastDevice> targets;
        if (!string.IsNullOrWhiteSpace(deviceQuery))
        {
            MuseCastDevice? resolved = MuseChromecastClient.ResolveDevice(devices, deviceQuery);
            targets = resolved is not null ? new List<MuseCastDevice> { resolved } : new List<MuseCastDevice>();
        }
        else
        {
            // Sonde en priorité les Google TV (Télé du bas / Télé du haut)
            targets = devices
                .Where(d => d.Name.Contains("Télé", StringComparison.OrdinalIgnoreCase)
                            || (d.Model?.Contains("Google TV", StringComparison.OrdinalIgnoreCase) ?? false))
                .ToList();
            if (targets.Count == 0) targets = devices.Take(4).ToList();
        }

        if (targets.Count == 0)
        {
            return Ok(new Dictionary<string, object?>
            {
                ["count"] = 0,
                ["tvs"] = Array.Empty<object>(),
                ["message"] = "Aucune Google TV détectée sur le réseau local.",
            });
        }

        MuseTvNowPlaying[] statuses = await Task.WhenAll(
            targets.Select(t => _adb.GetNowPlayingAsync(t.Name, t.IpAddress, ct))).ConfigureAwait(false);

        var list = statuses.Select(s => new Dictionary<string, object?>
        {
            ["device"] = s.DeviceName,
            ["ip"] = s.IpAddress,
            ["reachable"] = s.Reachable,
            ["foreground_app"] = s.ForegroundPackage,
            ["media_app"] = s.MediaPackage,
            ["state"] = s.PlaybackState,
            ["title"] = s.Title,
            ["channel_or_artist"] = s.ChannelOrArtist,
            ["youtube_playing"] = s.IsYouTubePlaying,
            ["error"] = s.Error,
        }).ToList();

        return Ok(new Dictionary<string, object?>
        {
            ["count"] = list.Count,
            ["tvs"] = list,
        });
    }

    private async Task<Dictionary<string, object?>> HandleTvLaunchShowAsync(JsonElement paramsEl, CancellationToken ct)
    {
        string? device = ReadString(paramsEl, "device") ?? ReadString(paramsEl, "tv") ?? "Télé du bas";
        string? url = ReadString(paramsEl, "url");
        string? platform = ReadString(paramsEl, "platform");
        string? title = ReadString(paramsEl, "title");

        if (string.IsNullOrWhiteSpace(url))
        {
            return new Dictionary<string, object?>
            {
                ["ok"] = false,
                ["error"] = "URL Netflix (https://www.netflix.com/title/<id> ou /watch/<id>) ou Crunchyroll (https://www.crunchyroll.com/series/<id> ou /watch/<id>) requise.",
            };
        }

        MuseTvLaunchResult res = await LaunchTvShowAsync(device, url, platform, title, ct).ConfigureAwait(false);
        if (!res.Ok)
        {
            return new Dictionary<string, object?>
            {
                ["ok"] = false,
                ["error"] = res.Message,
                ["device"] = res.DeviceName,
            };
        }

        return Ok(new Dictionary<string, object?>
        {
            ["message"] = res.Message,
            ["device"] = res.DeviceName,
            ["ip"] = res.DeviceIp,
            ["platform"] = res.Platform,
            ["url"] = res.Url,
        });
    }

    private Dictionary<string, object?> HandleInboxAdd(JsonElement paramsEl)
    {
        string title = ReadString(paramsEl, "title") ?? "";
        string message = ReadString(paramsEl, "message") ?? ReadString(paramsEl, "text") ?? "";
        double? expiresHours = ReadDouble(paramsEl, "expires_after_hours");
        string? sourceId = ReadString(paramsEl, "source_routine_id");

        var (added, summary, item) = _inbox.Add(title, message, expiresHours, sourceId);
        if (!added)
        {
            return new Dictionary<string, object?> { ["ok"] = false, ["error"] = summary };
        }
        return Ok(new Dictionary<string, object?>
        {
            ["id"] = item?.Id,
            ["title"] = item?.Title,
            ["count"] = _inbox.CountActive(DateTime.UtcNow),
            ["message"] = summary,
        });
    }

    private Dictionary<string, object?> HandleInboxList()
    {
        IReadOnlyList<MuseInboxMessage> list = _inbox.ListActive(DateTime.UtcNow);
        return Ok(new Dictionary<string, object?>
        {
            ["count"] = list.Count,
            ["messages"] = list.Select(m => new Dictionary<string, object?>
            {
                ["id"] = m.Id,
                ["title"] = m.Title,
                ["message"] = m.Message,
                ["source_routine_id"] = m.SourceRoutineId,
                ["created_local"] = m.CreatedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm"),
            }).ToList(),
        });
    }

    private Dictionary<string, object?> HandleInboxConsume(JsonElement paramsEl)
    {
        string? id = ReadString(paramsEl, "id");
        IReadOnlyList<MuseInboxMessage> consumed = _inbox.Consume(id, DateTime.UtcNow);
        return Ok(new Dictionary<string, object?>
        {
            ["consumed_count"] = consumed.Count,
            ["remaining_count"] = _inbox.CountActive(DateTime.UtcNow),
            ["messages"] = consumed.Select(m => new Dictionary<string, object?>
            {
                ["id"] = m.Id,
                ["title"] = m.Title,
                ["message"] = m.Message,
            }).ToList(),
        });
    }

    private async Task<Dictionary<string, object?>> HandleSpotifySearchAsync(JsonElement paramsEl, CancellationToken ct)
    {
        if (!_spotify.IsConnected)
        {
            return new Dictionary<string, object?>
            {
                ["ok"] = false,
                ["error"] = "Spotify n'est pas encore connecté. Ouvre Paramètres → Spotify pour connecter ton compte Premium.",
            };
        }

        string query = ReadString(paramsEl, "query") ?? "";
        string type = ReadString(paramsEl, "type") ?? "track";
        int limit = ReadInt(paramsEl, "limit") ?? 6;
        if (string.IsNullOrWhiteSpace(query))
        {
            return new Dictionary<string, object?> { ["ok"] = false, ["error"] = "Paramètre requis : query." };
        }

        List<MuseSpotifyItem> items = await _spotify.SearchAsync(query, type, limit, ct: ct).ConfigureAwait(false);
        return Ok(new Dictionary<string, object?>
        {
            ["count"] = items.Count,
            ["items"] = items.Select(i => new Dictionary<string, object?>
            {
                ["uri"] = i.Uri,
                ["name"] = i.Name,
                ["subtitle"] = i.Subtitle,
                ["type"] = i.Type,
            }).ToList(),
            ["message"] = items.Count == 0
                ? $"Aucun résultat Spotify trouvé pour « {query} »."
                : $"{items.Count} résultat(s) Spotify trouvé(s) pour « {query} ».",
        });
    }

    private async Task<Dictionary<string, object?>> HandleSpotifyPlayAsync(JsonElement paramsEl, CancellationToken ct)
    {
        if (!_spotify.IsConnected)
        {
            return new Dictionary<string, object?>
            {
                ["ok"] = false,
                ["error"] = "Spotify n'est pas encore connecté. Ouvre Paramètres → Spotify pour connecter ton compte Premium.",
            };
        }

        string? rawUri = ReadString(paramsEl, "uri") ?? ReadString(paramsEl, "url");
        string? query = ReadString(paramsEl, "query");
        string type = ReadString(paramsEl, "type") ?? "track";
        string? device = ReadString(paramsEl, "device");
        bool? explicitShuffle = ReadBool(paramsEl, "shuffle");
        bool shuffle = explicitShuffle ?? false;
        string? displayTitle = ReadString(paramsEl, "title");
        int? resumePositionMs = null;
        string? contextUriHint = null;

        if (string.IsNullOrWhiteSpace(rawUri) && !string.IsNullOrWhiteSpace(query))
        {
            List<MuseSpotifyItem> found = await _spotify.SearchAsync(query, type, limit: 6, ct: ct).ConfigureAwait(false);
            if (found.Count == 0)
            {
                return new Dictionary<string, object?>
                {
                    ["ok"] = false,
                    ["error"] = $"Impossible de trouver « {query} » sur Spotify.",
                };
            }
            MuseSpotifyItem pick = found[0];
            rawUri = pick.Uri;
            displayTitle ??= string.IsNullOrWhiteSpace(pick.Subtitle) ? pick.Name : $"{pick.Name} — {pick.Subtitle}";
        }
        else if (string.IsNullOrWhiteSpace(rawUri))
        {
            MuseSpotifyLastPlayed? lastMusic = _spotify.LastMusic;
            if (lastMusic is not null && !string.IsNullOrWhiteSpace(lastMusic.Uri))
            {
                rawUri = lastMusic.Uri;
                contextUriHint = lastMusic.ContextUri;
                resumePositionMs = lastMusic.GetResumePositionMs();
                shuffle = explicitShuffle ?? false;
                displayTitle ??= !string.IsNullOrWhiteSpace(lastMusic.Title)
                    ? (!string.IsNullOrWhiteSpace(lastMusic.Subtitle) ? $"{lastMusic.Title} — {lastMusic.Subtitle}" : lastMusic.Title)
                    : "Dernière musique";
            }
            else
            {
                IReadOnlyList<string> defaults = _spotify.DefaultPlaylistUris;
                if (defaults.Count == 0)
                {
                    return new Dictionary<string, object?>
                    {
                        ["ok"] = false,
                        ["error"] = "Aucune playlist par défaut configurée dans Paramètres → Spotify.",
                    };
                }
                rawUri = defaults[_rng.Next(defaults.Count)];
                shuffle = explicitShuffle ?? true;
                displayTitle ??= "Playlist de Mayssam";
            }
        }

        // Playlists musique : aléatoire activé par défaut (sauf si shuffle=false explicite).
        if (explicitShuffle is null
            && MuseSpotifyClient.NormalizeSpotifyUri(rawUri)?.StartsWith("spotify:playlist:", StringComparison.Ordinal) == true)
        {
            shuffle = true;
        }

        Dictionary<string, object?> res = await ExecuteSpotifyPlayWithTabletWakeAsync(
            rawUri, device, shuffle, displayTitle, ct,
            positionMs: resumePositionMs,
            contextUriHint: contextUriHint).ConfigureAwait(false);
        if (res.TryGetValue("ok", out object? okObj) && okObj is true)
        {
            _spotifyStoryModeActive = false;
            SpotifyStoryTimerChanged?.Invoke(false);
            SpotifyPlaybackControlled?.Invoke("play");
            if (SpotifyWidevineReadyProvider is not null && !SpotifyWidevineReadyProvider())
            {
                res["cold_start"] = true;
                string baseMsg = res.TryGetValue("message", out object? m) ? (m?.ToString() ?? "") : "";
                res["message"] = $"{baseMsg} (Démarrage à froid ~25 s : dis brièvement « Attends un petit peu, je charge la musique ! » puis laisse jouer.)".Trim();
            }
        }
        return res;
    }

    private async Task<Dictionary<string, object?>> HandleSpotifyPlayStoryAsync(JsonElement paramsEl, CancellationToken ct)
    {
        if (!_spotify.IsConnected)
        {
            return new Dictionary<string, object?>
            {
                ["ok"] = false,
                ["error"] = "Spotify n'est pas encore connecté. Ouvre Paramètres → Spotify pour connecter ton compte Premium.",
            };
        }

        string? topic = ReadString(paramsEl, "topic") ?? ReadString(paramsEl, "query") ?? ReadString(paramsEl, "subject");
        string? device = ReadString(paramsEl, "device");

        string storyUri;
        string? showUriHint;
        string label;
        int? resumePositionMs = null;

        if (string.IsNullOrWhiteSpace(topic) && _spotify.LastStory is { Uri.Length: > 0 } lastStory)
        {
            storyUri = lastStory.Uri;
            showUriHint = lastStory.ShowUri;
            resumePositionMs = lastStory.GetResumePositionMs();
            label = !string.IsNullOrWhiteSpace(lastStory.Title)
                ? (!string.IsNullOrWhiteSpace(lastStory.Subtitle) ? $"{lastStory.Title} ({lastStory.Subtitle})" : lastStory.Title)
                : "Dernière histoire";
        }
        else
        {
            MuseSpotifyItem? story = await _spotify.FindKidStoryAsync(topic, ct).ConfigureAwait(false);
            if (story is null)
            {
                return new Dictionary<string, object?>
                {
                    ["ok"] = false,
                    ["error"] = string.IsNullOrWhiteSpace(topic)
                        ? "Je n'ai pas trouvé d'histoire enfant sur Spotify Podcasts."
                        : $"Je n'ai pas trouvé d'histoire sur « {topic} » sur Spotify Podcasts.",
                };
            }
            storyUri = story.Uri;
            showUriHint = story.ShowUri;
            label = string.IsNullOrWhiteSpace(story.Subtitle) ? story.Name : $"{story.Name} ({story.Subtitle})";
        }

        Dictionary<string, object?> res = await ExecuteSpotifyPlayWithTabletWakeAsync(
            storyUri, device, shuffle: false, label, ct,
            showUriHint: showUriHint,
            positionMs: resumePositionMs).ConfigureAwait(false);
        if (res.TryGetValue("ok", out object? okObj) && okObj is true)
        {
            _spotifyStoryModeActive = true;
            SpotifyStoryTimerChanged?.Invoke(true);
            SpotifyPlaybackControlled?.Invoke("play_story");
            if (SpotifyWidevineReadyProvider is not null && !SpotifyWidevineReadyProvider())
            {
                res["cold_start"] = true;
                string baseMsg = res.TryGetValue("message", out object? m) ? (m?.ToString() ?? "") : "";
                res["message"] = $"{baseMsg} (Démarrage à froid ~25 s : dis brièvement « Attends un petit peu, je charge l'histoire ! » puis laisse jouer.)".Trim();
            }
        }
        return res;
    }

    private async Task<Dictionary<string, object?>> HandlePatateSingAsync(JsonElement paramsEl, CancellationToken ct)
    {
        if (!_spotify.IsConnected)
        {
            return new Dictionary<string, object?>
            {
                ["ok"] = false,
                ["error"] = "Spotify n'est pas encore connecté. Ouvre Paramètres → Spotify pour connecter ton compte Premium.",
            };
        }

        string action = (ReadString(paramsEl, "action") ?? "start").Trim().ToLowerInvariant();
        if (action is "stop" or "pause" or "cancel" or "arret" or "arrêter" or "arreter")
        {
            PatateSingRequested?.Invoke(MuseSingController.TargetTrackUri, "stop");
            try
            {
                await _spotify.ControlPlaybackAsync("pause", ct: ct).ConfigureAwait(false);
            }
            catch
            {
            }
            SpotifyPlaybackControlled?.Invoke("pause");
            return Ok(new Dictionary<string, object?>
            {
                ["action"] = "stop",
                ["uri"] = MuseSingController.TargetTrackUri,
                ["message"] = "Chanson arrêtée.",
            });
        }

        _spotify.EnsureLoopbackServerStarted();
        bool singPlayerOpened = false;
        if (!string.IsNullOrWhiteSpace(_spotify.TabletDeviceId))
        {
            singPlayerOpened = true;
            PatateSingRequested?.Invoke(MuseSingController.TargetTrackUri, "start");
        }

        Dictionary<string, object?> res = await ExecuteSpotifyPlayWithTabletWakeAsync(
            MuseSingController.TargetTrackUri,
            device: null,
            shuffle: false,
            displayTitle: MuseSingController.TargetTrackTitle,
            ct: ct,
            positionMs: 0,
            openPlayer: _ =>
            {
                if (!singPlayerOpened)
                {
                    singPlayerOpened = true;
                    PatateSingRequested?.Invoke(MuseSingController.TargetTrackUri, "start");
                }
            }).ConfigureAwait(false);

        if (res.TryGetValue("ok", out object? okObj) && okObj is true)
        {
            _spotifyStoryModeActive = false;
            SpotifyStoryTimerChanged?.Invoke(false);
            SpotifyPlaybackControlled?.Invoke("play");
            bool coldStart = SpotifyWidevineReadyProvider is not null && !SpotifyWidevineReadyProvider();
            res["mode"] = "sing";
            res["cold_start"] = coldStart;
            res["message"] = coldStart
                ? "Chanson « La Patate » en cours de chargement (démarrage à froid ~25 s). Dis brièvement et joyeusement : « Attends un petit peu, je charge la chanson ! » puis laisse jouer sans rien ajouter."
                : "Chanson « La Patate » lancée en mode spectacle derrière le visage de Patate ! Laisse jouer la chanson.";
            return res;
        }

        PatateSingRequested?.Invoke(MuseSingController.TargetTrackUri, "stop");
        return res;
    }

    private async Task<Dictionary<string, object?>> ExecuteSpotifyPlayWithTabletWakeAsync(
        string uri,
        string? device,
        bool shuffle,
        string? displayTitle,
        CancellationToken ct,
        string? showUriHint = null,
        int? positionMs = null,
        string? contextUriHint = null,
        Action<string>? openPlayer = null)
    {
        MuseSpotifyActionResult res = await _spotify.PlayUriAsync(uri, device, shuffle, displayTitle, ct, showUriHint, positionMs, contextUriHint).ConfigureAwait(false);
        if (res.Ok && res.NeedsTabletPlayer)
        {
            _spotify.EnsureLoopbackServerStarted();
            if (openPlayer is not null)
            {
                openPlayer(_spotify.PlayerPageUrl);
            }
            else
            {
                SpotifyPlayerRequested?.Invoke(_spotify.PlayerPageUrl);
            }
            string? readyId = await _spotify.WaitForTabletDeviceReadyAsync(TimeSpan.FromSeconds(28), ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(readyId))
            {
                return new Dictionary<string, object?>
                {
                    ["ok"] = false,
                    ["error"] = "Le lecteur Spotify sur la tablette n'a pas pu s'initialiser à temps (vérifie la connexion Spotify Premium).",
                };
            }
            res = await _spotify.PlayUriAsync(uri, device, shuffle, displayTitle, ct, showUriHint, positionMs, contextUriHint).ConfigureAwait(false);
            // Spotify Connect met parfois ~500 ms à enregistrer le nouveau deviceId côté cloud après l'événement SDK `ready`
            if (res.NeedsTabletPlayer || !res.Ok)
            {
                try { await Task.Delay(900, ct).ConfigureAwait(false); } catch { }
                if (!string.IsNullOrWhiteSpace(readyId) && string.IsNullOrWhiteSpace(_spotify.TabletDeviceId))
                {
                    _spotify.NotifyTabletPlayerReady(readyId);
                }
                res = await _spotify.PlayUriAsync(uri, device, shuffle, displayTitle, ct, showUriHint, positionMs, contextUriHint).ConfigureAwait(false);
            }
        }

        if (!res.Ok)
        {
            return new Dictionary<string, object?>
            {
                ["ok"] = false,
                ["error"] = res.Message,
            };
        }

        return Ok(new Dictionary<string, object?>
        {
            ["message"] = res.Message,
            ["uri"] = res.PlayUri ?? uri,
            ["device"] = res.DeviceName,
            ["title"] = displayTitle,
        });
    }

    private async Task<Dictionary<string, object?>> HandleSpotifyControlAsync(JsonElement paramsEl, CancellationToken ct)
    {
        if (!_spotify.IsConnected)
        {
            return new Dictionary<string, object?> { ["ok"] = false, ["error"] = "Spotify n'est pas connecté." };
        }

        string action = (ReadString(paramsEl, "action") ?? "now_playing").Trim().ToLowerInvariant();
        if (action == "now_playing")
        {
            MuseSpotifyNowPlaying? np = await _spotify.GetNowPlayingAsync(ct).ConfigureAwait(false);
            if (np is null || string.IsNullOrWhiteSpace(np.Title))
            {
                return Ok(new Dictionary<string, object?>
                {
                    ["playing"] = false,
                    ["message"] = "Rien ne joue sur Spotify en ce moment.",
                });
            }
            return Ok(new Dictionary<string, object?>
            {
                ["playing"] = np.IsPlaying,
                ["title"] = np.Title,
                ["subtitle"] = np.Subtitle,
                ["device"] = np.DeviceName,
                ["uri"] = np.Uri,
                ["message"] = $"{(np.IsPlaying ? "En lecture" : "En pause")} : « {np.Title} » ({np.Subtitle}) sur {np.DeviceName}.",
            });
        }

        int? vol = ReadInt(paramsEl, "volume");
        MuseSpotifyActionResult res = await _spotify.ControlPlaybackAsync(action, vol, ct).ConfigureAwait(false);
        if (res.Ok)
        {
            SpotifyPlaybackControlled?.Invoke(action);
            if (action is "resume" or "play" && _spotifyStoryModeActive)
            {
                SpotifyStoryTimerChanged?.Invoke(true);
            }
            else if (action == "pause")
            {
                SpotifyStoryTimerChanged?.Invoke(false);
            }
        }
        return res.Ok
            ? Ok(new Dictionary<string, object?> { ["message"] = res.Message })
            : new Dictionary<string, object?> { ["ok"] = false, ["error"] = res.Message };
    }

    private async Task<Dictionary<string, object?>> HandleSpotifyAddFavoritePlaylistAsync(JsonElement paramsEl, CancellationToken ct)
    {
        string? url = ReadString(paramsEl, "url") ?? ReadString(paramsEl, "uri");
        string? query = ReadString(paramsEl, "query");
        string? name = ReadString(paramsEl, "name") ?? ReadString(paramsEl, "label");

        var (ok, msg, pl) = await _spotify.AddFavoritePlaylistAsync(url, query, name, ct).ConfigureAwait(false);
        if (!ok)
        {
            return new Dictionary<string, object?> { ["ok"] = false, ["error"] = msg };
        }
        return Ok(new Dictionary<string, object?>
        {
            ["message"] = msg,
            ["uri"] = pl?.Uri,
            ["name"] = pl?.Name,
            ["count"] = _spotify.GetFavoritePlaylists().Count,
        });
    }

    private Dictionary<string, object?> HandleSpotifyListFavoritePlaylists()
    {
        IReadOnlyList<MuseSpotifyFavoritePlaylist> list = _spotify.GetFavoritePlaylists();
        return Ok(new Dictionary<string, object?>
        {
            ["count"] = list.Count,
            ["playlists"] = list.Select(p => new Dictionary<string, object?>
            {
                ["uri"] = p.Uri,
                ["name"] = p.Name,
            }).ToList(),
            ["message"] = list.Count == 0
                ? "Aucune playlist favorite Spotify enregistrée."
                : $"Playlists favorites : {string.Join(", ", list.Select(p => p.Name))}.",
        });
    }

    private Dictionary<string, object?> HandleSpotifyRemoveFavoritePlaylist(JsonElement paramsEl)
    {
        string? target = ReadString(paramsEl, "uri") ?? ReadString(paramsEl, "url") ?? ReadString(paramsEl, "name");
        var (removed, msg) = _spotify.RemoveFavoritePlaylist(target ?? "");
        if (!removed)
        {
            return new Dictionary<string, object?> { ["ok"] = false, ["error"] = msg };
        }
        return Ok(new Dictionary<string, object?>
        {
            ["message"] = msg,
            ["count"] = _spotify.GetFavoritePlaylists().Count,
        });
    }

    internal static byte[]? TryDecodeBase64Image(string raw) => TryDecodeBase64Bytes(raw, MaxImageBytes);

    internal static byte[]? TryDecodeBase64Bytes(string raw, int maxBytes)
    {
        try
        {
            string s = raw.Trim();
            int comma = s.IndexOf(',');
            if (s.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && comma >= 0)
            {
                s = s[(comma + 1)..];
            }
            byte[] decoded = Convert.FromBase64String(s);
            return decoded.Length > 0 && decoded.Length <= maxBytes ? decoded : null;
        }
        catch
        {
            return null;
        }
    }

    private static double? ReadDouble(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out JsonElement el))
        {
            return null;
        }
        if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out double d) && double.IsFinite(d)) return d;
        if (el.ValueKind == JsonValueKind.String
            && double.TryParse(el.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double ds)
            && double.IsFinite(ds))
        {
            return ds;
        }
        return null;
    }

    private async Task<Dictionary<string, object?>> HandleUiShowHtmlAsync(JsonElement paramsEl, CancellationToken ct)
    {
        string? html = ReadString(paramsEl, "html");
        if (string.IsNullOrWhiteSpace(html))
        {
            return new Dictionary<string, object?> { ["ok"] = false, ["error"] = "missing required parameter: html" };
        }
        if (Encoding.UTF8.GetByteCount(html) > MaxAppHtmlBytes)
        {
            return new Dictionary<string, object?> { ["ok"] = false, ["error"] = $"html exceeds {MaxAppHtmlBytes} bytes limit" };
        }

        string title = ReadString(paramsEl, "title") ?? "Mini-app Patate";
        string? saveAs = ReadString(paramsEl, "save_as");
        string? savedSlug = null;
        if (!string.IsNullOrWhiteSpace(saveAs))
        {
            savedSlug = SaveAppFile(saveAs, html);
        }

        SetCurrentAppSlug(savedSlug);
        SetInteractiveWebAppOpen(true);
        WebAppRequested?.Invoke(new MuseWebAppRequest(title, html));
        var payload = new Dictionary<string, object?>
        {
            ["message"] = $"Mini-app « {title} » affichée en plein écran sur la tablette.",
            ["title"] = title,
            ["saved_as"] = savedSlug,
        };
        await AppendInitialWebDiagnosticsAsync(payload, settleMs: 1200, ct).ConfigureAwait(false);
        return Ok(payload);
    }

    private async Task<Dictionary<string, object?>> HandleUiOpenUrlAsync(JsonElement paramsEl, CancellationToken ct)
    {
        string? rawUrl = ReadString(paramsEl, "url");
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            return new Dictionary<string, object?> { ["ok"] = false, ["error"] = "missing required parameter: url" };
        }

        UrlSafetyVerdict verdict = await _urlFilter.ValidateNavigationUrlAsync(rawUrl, ct).ConfigureAwait(false);
        if (!verdict.Allowed || string.IsNullOrWhiteSpace(verdict.NormalizedUrl))
        {
            return new Dictionary<string, object?>
            {
                ["ok"] = false,
                ["error"] = $"URL refusée par le filtre child-safe : {verdict.Reason}",
                ["blocked"] = true,
            };
        }

        string title = ReadString(paramsEl, "title") ?? verdict.Host ?? "Site Web";
        SetInteractiveWebAppOpen(true);
        WebUrlRequested?.Invoke(new MuseWebUrlRequest(verdict.NormalizedUrl, title));

        var payload = new Dictionary<string, object?>
        {
            ["message"] = $"Site « {title} » ouvert en plein écran sur la tablette (navigation encadrée sur {verdict.Host}).",
            ["title"] = title,
            ["url"] = verdict.NormalizedUrl,
            ["host"] = verdict.Host,
        };
        await AppendInitialWebDiagnosticsAsync(payload, settleMs: 1400, ct).ConfigureAwait(false);
        return Ok(payload);
    }

    private async Task<Dictionary<string, object?>> HandleUiGetLogsAsync(JsonElement paramsEl, CancellationToken ct)
    {
        bool clear = ReadBool(paramsEl, "clear") ?? false;
        MuseWebDiagnostics? diag = WebDiagnosticsProvider is not null
            ? await WebDiagnosticsProvider(clear, ct).ConfigureAwait(false)
            : null;
        if (diag is null)
        {
            return Ok(new Dictionary<string, object?>
            {
                ["open"] = false,
                ["error_count"] = 0,
                ["logs"] = Array.Empty<object>(),
                ["blocked_urls"] = Array.Empty<string>(),
            });
        }

        return Ok(FormatWebDiagnostics(diag, includeAllLogs: true));
    }

    private async Task AppendInitialWebDiagnosticsAsync(Dictionary<string, object?> payload, int settleMs, CancellationToken ct)
    {
        if (WebInitialDiagnosticsWaiter is null) return;
        try
        {
            MuseWebDiagnostics? diag = await WebInitialDiagnosticsWaiter(settleMs, ct).ConfigureAwait(false);
            if (diag is null) return;
            payload["error_count"] = diag.ErrorCount;
            if (diag.DomSummary is not null) payload["dom_summary"] = diag.DomSummary;
            if (diag.BlockedUrls.Count > 0) payload["blocked_urls"] = diag.BlockedUrls;
            var errors = diag.Logs
                .Where(l => string.Equals(l.Level, "error", StringComparison.OrdinalIgnoreCase))
                .TakeLast(15)
                .Select(l => new Dictionary<string, object?>
                {
                    ["time"] = l.Time,
                    ["level"] = l.Level,
                    ["source"] = l.Source,
                    ["message"] = l.Message,
                })
                .ToList();
            if (errors.Count > 0)
            {
                payload["errors"] = errors;
                payload["hint"] = "Des erreurs JS/ressources ont été détectées au démarrage. Corrige-les et relance ui.show_html si nécessaire.";
            }
        }
        catch
        {
        }
    }

    private static Dictionary<string, object?> FormatWebDiagnostics(MuseWebDiagnostics diag, bool includeAllLogs)
    {
        var logs = (includeAllLogs ? diag.Logs : diag.Logs.Where(l => l.Level == "error"))
            .TakeLast(40)
            .Select(l => new Dictionary<string, object?>
            {
                ["time"] = l.Time,
                ["level"] = l.Level,
                ["source"] = l.Source,
                ["message"] = l.Message,
            })
            .ToList();

        return new Dictionary<string, object?>
        {
            ["open"] = diag.Open,
            ["mode"] = diag.Mode,
            ["title"] = diag.Title,
            ["url"] = diag.Url,
            ["error_count"] = diag.ErrorCount,
            ["logs"] = logs,
            ["blocked_urls"] = diag.BlockedUrls,
            ["dom_summary"] = diag.DomSummary,
        };
    }

    private Dictionary<string, object?> HandleUiSaveApp(JsonElement paramsEl)
    {
        string? name = ReadString(paramsEl, "name");
        string? html = ReadString(paramsEl, "html");
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(html))
        {
            return new Dictionary<string, object?> { ["ok"] = false, ["error"] = "missing required parameters: name and html" };
        }
        if (Encoding.UTF8.GetByteCount(html) > MaxAppHtmlBytes)
        {
            return new Dictionary<string, object?> { ["ok"] = false, ["error"] = $"html exceeds {MaxAppHtmlBytes} bytes limit" };
        }

        string slug = SaveAppFile(name, html);
        return Ok(new Dictionary<string, object?>
        {
            ["message"] = $"Mini-app « {slug} » sauvegardée sur la tablette.",
            ["name"] = slug,
        });
    }

    private async Task<Dictionary<string, object?>> HandleUiOpenAppAsync(JsonElement paramsEl, CancellationToken ct)
    {
        string? name = ReadString(paramsEl, "name");
        if (string.IsNullOrWhiteSpace(name))
        {
            return new Dictionary<string, object?> { ["ok"] = false, ["error"] = "missing required parameter: name" };
        }
        bool forceRefresh = ReadBool(paramsEl, "force_refresh") ?? ReadBool(paramsEl, "refresh") ?? false;
        string? title = ReadString(paramsEl, "title");
        return await OpenOrReloadAppAsync(name, title, forceRefresh, ct).ConfigureAwait(false);
    }

    private async Task<Dictionary<string, object?>> HandleWebAppCallActionAsync(JsonElement paramsEl, CancellationToken ct)
    {
        string? name = ReadString(paramsEl, "name");
        if (string.IsNullOrWhiteSpace(name))
        {
            return new Dictionary<string, object?> { ["ok"] = false, ["error"] = "missing required parameter: name" };
        }
        if (WebAppActionCaller is null)
        {
            return new Dictionary<string, object?> { ["ok"] = false, ["error"] = "pont vocal webapp non initialisé." };
        }
        string trimmedName = name.Trim();
        if (!string.Equals(trimmedName, "state", StringComparison.OrdinalIgnoreCase))
        {
            WebAppActionInvoked?.Invoke(trimmedName);
        }
        string paramsJson = paramsEl.TryGetProperty("params", out JsonElement pEl) && pEl.ValueKind == JsonValueKind.Object
            ? pEl.GetRawText()
            : "{}";
        Dictionary<string, object?> res = await WebAppActionCaller(trimmedName, paramsJson, ct).ConfigureAwait(false);
        return res;
    }

    private Task<Dictionary<string, object?>> HandleWebAppGetStateAsync(CancellationToken ct)
    {
        if (WebAppActionCaller is null)
        {
            return Task.FromResult(new Dictionary<string, object?> { ["ok"] = false, ["error"] = "pont vocal webapp non initialisé." });
        }
        return WebAppActionCaller("state", "{}", ct);
    }

    private async Task<Dictionary<string, object?>> HandleUiReloadAppAsync(JsonElement paramsEl, CancellationToken ct)
    {
        string? name = ReadString(paramsEl, "name") ?? CurrentAppSlug;
        if (string.IsNullOrWhiteSpace(name))
        {
            return new Dictionary<string, object?> { ["ok"] = false, ["error"] = "no app currently open and missing parameter: name" };
        }
        string? title = ReadString(paramsEl, "title");
        return await OpenOrReloadAppAsync(name, title, forceRefresh: true, ct).ConfigureAwait(false);
    }

    private async Task<Dictionary<string, object?>> OpenOrReloadAppAsync(
        string name,
        string? customTitle,
        bool forceRefresh,
        CancellationToken ct)
    {
        string slug = SanitizeAppSlug(name);
        string path = Path.Combine(_appsDir, slug + ".html");
        string? html = null;
        string source = "local_cache";

        if (forceRefresh || !File.Exists(path))
        {
            // Charge / recharge depuis le Muse Space natif OU depuis workspace/your_files/{slug}.html
            var candidates = new List<string>
            {
                $"/fs/raw/workspace/ts-spaces/{slug}/index.html",
                $"/fs/raw/workspace/your_files/{slug}.html",
            };
            if (File.Exists(path))
            {
                string existing = File.ReadAllText(path, Encoding.UTF8);
                foreach (Match m in Regex.Matches(existing, @"sandbox://([A-Za-z0-9_./\-]+\.html?)", RegexOptions.IgnoreCase))
                {
                    string fsPath = "/fs/raw/" + m.Groups[1].Value.TrimStart('/');
                    if (!candidates.Contains(fsPath, StringComparer.OrdinalIgnoreCase))
                    {
                        candidates.Add(fsPath);
                    }
                }
            }

            foreach (string candidate in candidates)
            {
                byte[]? remote = await _imageFetcher(candidate, ct).ConfigureAwait(false);
                if (remote is { Length: > 0 and <= MaxAppHtmlBytes })
                {
                    html = Encoding.UTF8.GetString(remote);
                    SaveAppFile(slug, html);
                    source = "remote_space";
                    break;
                }
            }
        }

        if (string.IsNullOrWhiteSpace(html) && File.Exists(path))
        {
            html = File.ReadAllText(path, Encoding.UTF8);
            source = "local_cache";
        }

        if (string.IsNullOrWhiteSpace(html))
        {
            return new Dictionary<string, object?>
            {
                ["ok"] = false,
                ["error"] = $"saved app not found: {slug}",
            };
        }

        byte[] utf8 = Encoding.UTF8.GetBytes(html);
        string shaShort = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(utf8))[..12].ToLowerInvariant();
        string title = customTitle ?? ExtractHtmlTitle(html) ?? slug.Replace('-', ' ');
        SetCurrentAppSlug(slug);
        SetInteractiveWebAppOpen(true);
        WebAppRequested?.Invoke(new MuseWebAppRequest(title, html));
        var payload = new Dictionary<string, object?>
        {
            ["message"] = forceRefresh
                ? $"Mini-app « {title} » rechargée ({source}, {utf8.Length} octets, sha256={shaShort})."
                : $"Mini-app « {title} » ouverte sur la tablette.",
            ["name"] = slug,
            ["source"] = source,
            ["bytes"] = utf8.Length,
            ["sha256"] = shaShort,
        };
        await AppendInitialWebDiagnosticsAsync(payload, settleMs: 1200, ct).ConfigureAwait(false);
        return Ok(payload);
    }

    private Dictionary<string, object?> HandleUiListApps()
    {
        var names = new List<string>();
        if (Directory.Exists(_appsDir))
        {
            foreach (string file in Directory.GetFiles(_appsDir, "*.html").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                names.Add(Path.GetFileNameWithoutExtension(file));
            }
        }
        return Ok(new Dictionary<string, object?>
        {
            ["apps"] = names,
            ["count"] = names.Count,
        });
    }

    /// <summary>Slugs des webapps du menu Jeux : uniquement les fichiers préfixés « patate- » (règle codée en dur).</summary>
    internal List<string> ListGameSlugs()
    {
        var names = new List<string>();
        if (Directory.Exists(_appsDir))
        {
            foreach (string file in Directory.GetFiles(_appsDir, "*.html").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                string slug = Path.GetFileNameWithoutExtension(file);
                if (slug.StartsWith(GameAppPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    names.Add(slug);
                }
            }
        }
        return names;
    }

    /// <summary>Ouvre le menu 🎮 Jeux (webapps « patate-* » uniquement) via WebAppRequested ; utilisé par l'outil ui.show_games et l'icône en haut à droite.</summary>
    public IReadOnlyList<string> ShowGamesMenu()
    {
        SetCurrentAppSlug(null);
        var slugs = ListGameSlugs();
        string menuHtml = BuildGamesMenuHtml(slugs);
        SetInteractiveWebAppOpen(true);
        WebAppRequested?.Invoke(new MuseWebAppRequest("Jeux de Patate", menuHtml));
        return slugs;
    }

    private Dictionary<string, object?> HandleUiShowGames()
    {
        var games = ShowGamesMenu();
        return Ok(new Dictionary<string, object?>
        {
            ["message"] = games.Count > 0
                ? $"Menu des jeux affiché ({games.Count} jeu(x) « patate-* ») sur la tablette."
                : "Menu des jeux affiché (aucun jeu « patate-* » pour l'instant).",
            ["games"] = games.ToList(),
            ["count"] = games.Count,
        });
    }

    private string BuildGamesMenuHtml(IReadOnlyList<string> slugs)
    {
        var sb = new StringBuilder();
        sb.Append("<!DOCTYPE html><html lang=\"fr\"><head><meta charset=\"utf-8\">");
        sb.Append("<meta name=\"viewport\" content=\"width=device-width,initial-scale=1,user-scalable=no\"><title>Jeux de Patate</title><style>");
        sb.Append("*{box-sizing:border-box;-webkit-tap-highlight-color:transparent}html{height:100%;background:#141826}body{margin:0;min-height:100vh;font-family:'Segoe UI',system-ui,sans-serif;background:linear-gradient(160deg,#10121f,#241a3d);color:#f5f0ff;padding:18px}");
        sb.Append("h1{margin:4px 0 6px;font-size:34px;text-align:center;color:#ffe9c4}.sub{text-align:center;font-size:18px;font-weight:700;color:#cbb8e8;margin-bottom:16px}");
        sb.Append("#games{display:grid;grid-template-columns:repeat(auto-fill,minmax(210px,1fr));gap:14px;max-width:1000px;margin:0 auto}");
        sb.Append("button.game{background:#22263f;border:4px solid #ffb347;border-radius:22px;padding:14px 12px 18px;cursor:pointer;font-family:inherit;box-shadow:0 6px 18px rgba(0,0,0,.45)}button.game:active{transform:scale(.97)}");
        sb.Append(".game-img{line-height:0}.game-img svg{width:92px;height:92px}.game-img img{width:100%;height:150px;object-fit:cover;border-radius:14px;display:block}.n{font-size:22px;font-weight:800;color:#ffe9c4;margin-top:10px}");
        sb.Append(".empty{max-width:620px;margin:30px auto;background:#22263f;color:#f5f0ff;border:4px dashed #8a6ab8;border-radius:22px;padding:26px;text-align:center;font-size:21px;font-weight:700;line-height:1.4}");
        sb.Append("</style></head><body><h1>🎮 Jeux de Patate</h1><div class=\"sub\">Touche un jeu pour jouer !</div>");
        if (slugs.Count == 0)
        {
            sb.Append("<div class=\"empty\">😴 Aucun jeu pour l'instant…<br>Demande à Patate d'en créer un !</div>");
        }
        else
        {
            sb.Append("<div id=\"games\">");
            foreach (string slug in slugs)
            {
                string title = System.Net.WebUtility.HtmlEncode(ReadGameTitle(slug));
                sb.Append("<button class=\"game\" onclick=\"try{window.patate&&patate.action('open_game',{name:'" + slug + "'})}catch(e){}\">");
                sb.Append("<div class=\"game-img\">" + GameMenuImageForSlug(slug, _appsDir) + "</div><div class=\"n\">" + title + "</div></button>");
            }
            sb.Append("</div>");
        }
        sb.Append("</body></html>");
        return sb.ToString();
    }

    private string ReadGameTitle(string slug)
    {
        try
        {
            string path = Path.Combine(_appsDir, slug + ".html");
            if (File.Exists(path))
            {
                string? t = ExtractHtmlTitle(File.ReadAllText(path, Encoding.UTF8));
                if (!string.IsNullOrWhiteSpace(t)) return t;
            }
        }
        catch
        {
        }
        return PrettifyGameSlug(slug);
    }

    internal static string? ExtractHtmlTitle(string? html)
    {
        if (string.IsNullOrWhiteSpace(html)) return null;
        string head = html.Length > 8192 ? html[..8192] : html;
        var m = Regex.Match(head, "<title[^>]*>(.*?)</title>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        if (!m.Success) return null;
        string t = Regex.Replace(System.Net.WebUtility.HtmlDecode(m.Groups[1].Value).Trim(), @"\s+", " ");
        return t.Length == 0 ? null : t;
    }

    internal static string PrettifyGameSlug(string slug)
    {
        string s = slug.StartsWith(GameAppPrefix, StringComparison.OrdinalIgnoreCase) ? slug[GameAppPrefix.Length..] : slug;
        s = s.Replace('-', ' ').Trim();
        if (s.Length == 0) return "Jeu";
        return char.ToUpperInvariant(s[0]) + s[1..];
    }

    internal static string GameEmojiForSlug(string slug)
    {
        string s = slug.ToLowerInvariant();
        if (s.Contains("recipe") || s.Contains("magic") || s.Contains("cuisine") || s.Contains("food") || s.Contains("manger")) return "🍳";
        if (s.Contains("runner") || s.Contains("poop") || s.Contains("course")) return "🏃";
        if (s.Contains("memory") || s.Contains("memoire")) return "🃏";
        if (s.Contains("color") || s.Contains("dessin") || s.Contains("colour")) return "🎨";
        if (s.Contains("piano") || s.Contains("musique") || s.Contains("music")) return "🎹";
        return "🎲";
    }

    private static readonly string[] ThumbnailExtensions = [".jpg", ".jpeg", ".png", ".webp"];

    private async Task<Dictionary<string, object?>> HandleUiSetAppThumbnailAsync(JsonElement paramsEl, CancellationToken ct)
    {
        string? rawName = ReadString(paramsEl, "name");
        if (string.IsNullOrWhiteSpace(rawName))
        {
            return new Dictionary<string, object?> { ["ok"] = false, ["error"] = "missing required parameter: name" };
        }
        string slug = SanitizeAppSlug(rawName);
        if (string.IsNullOrWhiteSpace(slug))
        {
            return new Dictionary<string, object?> { ["ok"] = false, ["error"] = $"invalid app name: {rawName}" };
        }

        string? b64 = ReadString(paramsEl, "image_base64") ?? ReadString(paramsEl, "data_base64") ?? ReadString(paramsEl, "base64");
        string? url = ReadString(paramsEl, "url") ?? ReadString(paramsEl, "image_url") ?? ReadString(paramsEl, "path");

        byte[]? bytes = null;
        if (!string.IsNullOrWhiteSpace(b64))
        {
            bytes = TryDecodeBase64Image(b64);
        }
        else if (!string.IsNullOrWhiteSpace(url))
        {
            bytes = url.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
                ? TryDecodeBase64Image(url)
                : await _imageFetcher(url, ct).ConfigureAwait(false);
        }

        if (bytes is not { Length: > 0 } || bytes.Length > MaxImageBytes)
        {
            return new Dictionary<string, object?>
            {
                ["ok"] = false,
                ["error"] = "unable to load thumbnail image: provide valid image_base64 or reachable url",
            };
        }

        (string ext, string mime) = DetectThumbnailFormat(bytes);
        if (string.IsNullOrEmpty(ext))
        {
            return new Dictionary<string, object?>
            {
                ["ok"] = false,
                ["error"] = "unsupported image format: expected PNG, JPEG or WebP",
            };
        }

        Directory.CreateDirectory(_appsDir);
        DeleteAppThumbnails(slug);
        string destPath = Path.Combine(_appsDir, slug + ext);
        File.WriteAllBytes(destPath, bytes);

        return Ok(new Dictionary<string, object?>
        {
            ["message"] = $"Vignette de « {slug} » mise à jour sur la tablette ({mime}, {bytes.Length / 1024} Ko).",
            ["name"] = slug,
            ["bytes"] = bytes.Length,
            ["mime_type"] = mime,
            ["hint"] = "Appelle ui.show_games pour rafraîchir visuellement le menu Jeux si souhaité.",
        });
    }

    private void DeleteAppThumbnails(string slug)
    {
        foreach (string ext in ThumbnailExtensions)
        {
            string thumbPath = Path.Combine(_appsDir, slug + ext);
            if (File.Exists(thumbPath))
            {
                File.Delete(thumbPath);
            }
        }
    }

    private static (string Ext, string Mime) DetectThumbnailFormat(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
            return (".jpg", "image/jpeg");
        if (bytes.Length >= 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
            return (".png", "image/png");
        if (bytes.Length >= 12
            && bytes[0] == (byte)'R' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'F'
            && bytes[8] == (byte)'W' && bytes[9] == (byte)'E' && bytes[10] == (byte)'B' && bytes[11] == (byte)'P')
            return (".webp", "image/webp");
        return ("", "");
    }

    private static string? TryLoadCustomGameThumbnailDataUri(string? appsDir, string slug)
    {
        if (string.IsNullOrWhiteSpace(appsDir) || !Directory.Exists(appsDir)) return null;
        try
        {
            foreach (string ext in ThumbnailExtensions)
            {
                string path = Path.Combine(appsDir, slug + ext);
                if (!File.Exists(path)) continue;
                byte[] bytes = File.ReadAllBytes(path);
                if (bytes.Length == 0 || bytes.Length > MaxImageBytes) continue;
                string mime = ext switch
                {
                    ".png" => "image/png",
                    ".webp" => "image/webp",
                    _ => "image/jpeg",
                };
                return $"data:{mime};base64," + Convert.ToBase64String(bytes);
            }
        }
        catch
        {
        }
        return null;
    }

    /// <summary>Illustration affichée sur la carte du jeu dans le menu 🎮 : vignette locale personnalisée d'abord, puis ressource embarquée, puis SVG.</summary>
    internal static string GameMenuImageForSlug(string slug, string? appsDir = null)
    {
        if (TryLoadCustomGameThumbnailDataUri(appsDir, slug) is { } customPhoto)
        {
            string alt = System.Net.WebUtility.HtmlEncode(PrettifyGameSlug(slug));
            return $"<img src=\"{customPhoto}\" alt=\"{alt}\">";
        }
        string s = slug.ToLowerInvariant();
        if (s.Contains("angry") || s.Contains("bird") || s.Contains("oiseau") || s.Contains("colere"))
        {
            if (GamePhotoDataUri("patate-angry-birds") is { } angryPhoto) return $"<img src=\"{angryPhoto}\" alt=\"Angry Birds\">";
            return """
                <svg viewBox="0 0 100 100" xmlns="http://www.w3.org/2000/svg" role="img" aria-label="Oiseau en colère"><path d="M14 58 L28 50 L16 44 Z" fill="#8e1414"/><ellipse cx="42" cy="14" rx="5" ry="13" fill="#b71c1c" transform="rotate(-18 42 14)"/><ellipse cx="56" cy="12" rx="5" ry="14" fill="#b71c1c" transform="rotate(8 56 12)"/><circle cx="50" cy="56" r="35" fill="#e53935"/><ellipse cx="50" cy="70" rx="20" ry="15" fill="#ffecb3"/><circle cx="40" cy="50" r="8.5" fill="#ffffff"/><circle cx="61" cy="50" r="8.5" fill="#ffffff"/><circle cx="43" cy="52" r="3.6" fill="#212121"/><circle cx="58" cy="52" r="3.6" fill="#212121"/><path d="M29 39 L46 47" stroke="#212121" stroke-width="5.5" stroke-linecap="round"/><path d="M71 39 L54 47" stroke="#212121" stroke-width="5.5" stroke-linecap="round"/><path d="M41 60 L60 60 L50.5 72 Z" fill="#ffb300" stroke="#ef6c00" stroke-width="2" stroke-linejoin="round"/></svg>
                """;
        }
        if (s.Contains("recipe") || s.Contains("magic") || s.Contains("cuisine") || s.Contains("food") || s.Contains("manger"))
        {
            if (GamePhotoDataUri("patate-magic-recipe") is { } recipePhoto) return $"<img src=\"{recipePhoto}\" alt=\"Recette magique\">";
            return """
                <svg viewBox="0 0 100 100" xmlns="http://www.w3.org/2000/svg" role="img" aria-label="Marmite magique"><path d="M38 34 q4 -10 0 -18 M52 34 q5 -11 0 -20 M66 34 q4 -10 0 -18" fill="none" stroke="#90a4ae" stroke-width="4" stroke-linecap="round"/><path d="M20 54 L80 54 L74 85 Q72 94 62 94 L38 94 Q28 94 26 85 Z" fill="#37474f"/><ellipse cx="50" cy="54" rx="30" ry="7" fill="#ff9800"/><path d="M20 60 q-8 4 -4 12 M80 60 q8 4 4 12" fill="none" stroke="#37474f" stroke-width="5" stroke-linecap="round"/><path d="M70 30 L78 38 L76 50 L68 42 Z" fill="#8d6e63"/><path d="M84 18 l2.5 6 6 -2.5 -4 5.5 6 2.5 -6.5 1 1 6.5 -5 -4.5 -5 4.5 1 -6.5 -6.5 -1 6 -2.5 -4 -5.5 6 2.5 Z" fill="#ffd54f"/></svg>
                """;
        }
        if (s.Contains("runner") || s.Contains("poop") || s.Contains("course"))
        {
            if (GamePhotoDataUri("patate-runner") is { } runnerPhoto) return $"<img src=\"{runnerPhoto}\" alt=\"Patate Runner\">";
            return """
                <svg viewBox="0 0 100 100" xmlns="http://www.w3.org/2000/svg" role="img" aria-label="Course"><path d="M8 38 h18 M4 52 h22 M10 66 h16" stroke="#42a5f5" stroke-width="5" stroke-linecap="round"/><path d="M46 74 L30 90" stroke="#6d4c41" stroke-width="7" stroke-linecap="round"/><path d="M58 72 L74 82 L84 90" stroke="#6d4c41" stroke-width="7" stroke-linecap="round" stroke-linejoin="round"/><ellipse cx="52" cy="52" rx="21" ry="27" fill="#f5c86b"/><path d="M34 44 Q52 30 70 44 L70 36 Q52 22 34 36 Z" fill="#e53935"/><circle cx="45" cy="53" r="3.2" fill="#212121"/><circle cx="60" cy="53" r="3.2" fill="#212121"/><path d="M45 64 Q52 70 60 64" fill="none" stroke="#6d4c41" stroke-width="3.5" stroke-linecap="round"/><path d="M36 58 L22 66 M68 58 L82 50" stroke="#6d4c41" stroke-width="6" stroke-linecap="round"/><circle cx="52" cy="78" r="7" fill="#ffd54f" stroke="#ef6c00" stroke-width="2.5"/></svg>
                """;
        }
        if (s.Contains("memory") || s.Contains("memoire"))
        {
            return """
                <svg viewBox="0 0 100 100" xmlns="http://www.w3.org/2000/svg" role="img" aria-label="Cartes mémoire"><rect x="16" y="24" width="42" height="58" rx="7" fill="#7e57c2" transform="rotate(-9 37 53)"/><rect x="44" y="18" width="42" height="58" rx="7" fill="#26a69a" transform="rotate(9 65 47)"/><path d="M26 42 l3 7 7 1 -5 5 1 7 -6 -3.5 -6 3.5 1 -7 -5 -5 7 -1 Z" fill="#ffd54f"/><path d="M65 36 c-3 -6 -12 -4 -12 3 0 5 6 8 12 13 6 -5 12 -8 12 -13 0 -7 -9 -9 -12 -3 Z" fill="#ef5350"/></svg>
                """;
        }
        if (s.Contains("color") || s.Contains("dessin") || s.Contains("colour"))
        {
            return """
                <svg viewBox="0 0 100 100" xmlns="http://www.w3.org/2000/svg" role="img" aria-label="Palette de dessin"><path d="M50 84 C25 84 16 66 22 50 C27 36 40 34 48 40 C58 33 74 40 78 52 C82 64 74 70 64 70 C56 70 54 78 50 84 Z" fill="#a1887f"/><circle cx="36" cy="52" r="6" fill="#e53935"/><circle cx="52" cy="46" r="6" fill="#fdd835"/><circle cx="66" cy="52" r="6" fill="#1e88e5"/><circle cx="44" cy="64" r="6" fill="#43a047"/><path d="M70 30 L86 14 L92 22 L76 40 Z" fill="#8d6e63"/><path d="M86 14 L94 6 L98 12 L90 22 Z" fill="#fdd835"/></svg>
                """;
        }
        if (s.Contains("piano") || s.Contains("musique") || s.Contains("music"))
        {
            return """
                <svg viewBox="0 0 100 100" xmlns="http://www.w3.org/2000/svg" role="img" aria-label="Piano"><rect x="14" y="30" width="72" height="52" rx="6" fill="#263238"/><rect x="19" y="52" width="62" height="28" fill="#ffffff"/><path d="M30 52 v28 M42 52 v28 M54 52 v28 M66 52 v28" stroke="#b0bec5" stroke-width="2.5"/><rect x="27" y="52" width="8" height="17" fill="#263238"/><rect x="39" y="52" width="8" height="17" fill="#263238"/><rect x="58" y="52" width="8" height="17" fill="#263238"/><rect x="70" y="52" width="8" height="17" fill="#263238"/><path d="M58 38 v-18 l16 -4 v18" fill="none" stroke="#7e57c2" stroke-width="4" stroke-linejoin="round"/><circle cx="53" cy="38" r="6" fill="#7e57c2"/><circle cx="74" cy="34" r="6" fill="#7e57c2"/></svg>
                """;
        }
        return """
            <svg viewBox="0 0 100 100" xmlns="http://www.w3.org/2000/svg" role="img" aria-label="Dé de jeu"><rect x="22" y="22" width="56" height="56" rx="12" fill="#ffffff" stroke="#ef5350" stroke-width="5"/><circle cx="38" cy="38" r="6.5" fill="#ef5350"/><circle cx="62" cy="38" r="6.5" fill="#ef5350"/><circle cx="50" cy="50" r="6.5" fill="#42a5f5"/><circle cx="38" cy="62" r="6.5" fill="#ef5350"/><circle cx="62" cy="62" r="6.5" fill="#ef5350"/><path d="M82 14 l2 5 5 2 -5 2 -2 5 -2 -5 -5 -2 5 -2 Z" fill="#ffd54f"/></svg>
            """;
    }

    private static readonly Lazy<IReadOnlyDictionary<string, string>> EmbeddedGamePhotos = new(LoadEmbeddedGamePhotos);

    /// <summary>Data URI des vignettes photo embarquées (Assets/games/*.jpg), par nom de fichier sans extension. Vide si les ressources sont absentes.</summary>
    private static string? GamePhotoDataUri(string fileStem)
    {
        return EmbeddedGamePhotos.Value.TryGetValue(fileStem, out string? uri) ? uri : null;
    }

    private static IReadOnlyDictionary<string, string> LoadEmbeddedGamePhotos()
    {
        var photos = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            Assembly asm = typeof(MuseDeviceTools).Assembly;
            const string prefix = "MuseTablet.Games.";
            foreach (string resName in asm.GetManifestResourceNames())
            {
                if (!resName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                string fileName = resName[prefix.Length..];
                string stem = Path.GetFileNameWithoutExtension(fileName);
                using Stream? stream = asm.GetManifestResourceStream(resName);
                if (stream is null || stem.Length == 0) continue;
                using var ms = new MemoryStream();
                stream.CopyTo(ms);
                if (ms.Length > 0)
                {
                    photos[stem] = "data:image/jpeg;base64," + Convert.ToBase64String(ms.ToArray());
                }
            }
        }
        catch
        {
        }
        return photos;
    }

    /// <summary>Valide un slug de jeu : sanitizé façon save_app ET préfixé « patate- » (rechute traversal impossible, les séparateurs sont retirés par la sanitisation).</summary>
    internal static bool TryParseGameSlug(string? raw, out string slug)
    {
        slug = SanitizeAppSlug(raw ?? string.Empty);
        return slug.StartsWith(GameAppPrefix, StringComparison.OrdinalIgnoreCase) && slug.Length > GameAppPrefix.Length;
    }

    /// <summary>Charge une webapp de jeu préfixée depuis le dossier apps (utilisé par l'action open_game du menu 🎮).</summary>
    internal static bool TryLoadGameApp(string appsDirectory, string? rawName, out string slug, out string title, out string html)
    {
        slug = "";
        title = "";
        html = "";
        if (!TryParseGameSlug(rawName, out slug)) return false;
        string path = Path.Combine(appsDirectory, slug + ".html");
        if (!File.Exists(path)) return false;
        try
        {
            html = File.ReadAllText(path, Encoding.UTF8);
        }
        catch
        {
            return false;
        }
        title = ExtractHtmlTitle(html) ?? PrettifyGameSlug(slug);
        return !string.IsNullOrWhiteSpace(html);
    }

    internal string? CurrentAppSlug
    {
        get { lock (_currentAppLock) return _currentAppSlug; }
    }

    internal void SetCurrentAppSlug(string? slug)
    {
        lock (_currentAppLock)
        {
            _currentAppSlug = string.IsNullOrWhiteSpace(slug) ? null : slug;
        }
    }

    internal void NotifyWebAppClosed()
    {
        SetCurrentAppSlug(null);
        SetInteractiveWebAppOpen(false);
    }

    private void SetInteractiveWebAppOpen(bool open)
    {
        lock (_currentAppLock) _interactiveWebAppOpen = open;
    }

    private void SetSettingsOpen(bool open)
    {
        lock (_currentAppLock) _settingsOpen = open;
    }

    /// <summary>Le panneau Réglages est-il ouvert ? Le fournisseur branché par le
    /// formulaire (état réel du rendu) fait foi ; sinon le drapeau posé par ui.show_settings.</summary>
    private bool IsSettingsOpenNow()
    {
        if (SettingsOpenProvider is not null)
        {
            try
            {
                bool open = SettingsOpenProvider();
                SetSettingsOpen(open);
                return open;
            }
            catch
            {
            }
        }
        lock (_currentAppLock) return _settingsOpen;
    }

    /// <summary>
    /// Une webapp/jeu interactif est-il à l'écran ? Si le diagnostic overlay est
    /// disponible (cas réel), son état fait foi (couvre les ouvertures hors tools,
    /// p. ex. icônes du formulaire) ; sinon, le drapeau posé par les tools ui.*.
    /// </summary>
    private async Task<bool> IsInteractiveWebAppOpenAsync(CancellationToken ct)
    {
        if (WebDiagnosticsProvider is not null)
        {
            try
            {
                MuseWebDiagnostics? diag = await WebDiagnosticsProvider(false, ct).ConfigureAwait(false);
                if (diag is not null)
                {
                    bool open = diag.Open
                        && (string.Equals(diag.Mode, "html", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(diag.Mode, "url", StringComparison.OrdinalIgnoreCase));
                    SetInteractiveWebAppOpen(open);
                    return open;
                }
            }
            catch
            {
            }
        }
        lock (_currentAppLock) return _interactiveWebAppOpen;
    }

    private Dictionary<string, object?> HeadBlockedByWebApp() => new()
    {
        ["ok"] = false,
        ["error"] = "Webapp interactive ouverte à l'écran : ne bouge pas la tête tant qu'elle est affichée. Reste au repos actif (pitch +45°) pour que l'enfant puisse toucher l'écran sans que la tablette bouge. Les mouvements de tête reprendront quand la webapp sera fermée (ui.close).",
    };

    private Dictionary<string, object?> HeadBlockedBySettings() => new()
    {
        ["ok"] = false,
        ["error"] = "Réglages ouverts à l'écran : ne bouge pas la tête tant qu'ils sont affichés. Reste au repos actif (pitch +45°) pour que l'enfant puisse toucher les réglages sans que la tablette bouge. Les mouvements de tête reprendront quand les réglages seront fermés.",
    };

    /// <summary>Validation stricte pour ui.delete_app : minuscules/digits/tirets uniquement, aucun séparateur ni « .. ».</summary>
    internal static bool IsValidAppNameForDelete(string? rawName, out string slug)
    {
        slug = (rawName ?? string.Empty).Trim();
        if (slug.Length == 0 || slug.Length > 48) return false;
        if (slug.Contains("..", StringComparison.Ordinal)) return false;
        foreach (char c in slug)
        {
            bool ok = (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '-';
            if (!ok) return false;
        }
        return slug[0] != '-' && slug[^1] != '-';
    }

    private Dictionary<string, object?> HandleUiDeleteApp(JsonElement paramsEl)
    {
        string? rawName = ReadString(paramsEl, "name");
        if (string.IsNullOrWhiteSpace(rawName))
        {
            return new Dictionary<string, object?> { ["ok"] = false, ["error"] = "missing required parameter: name" };
        }
        if (!IsValidAppNameForDelete(rawName, out string slug))
        {
            return new Dictionary<string, object?> { ["ok"] = false, ["error"] = $"invalid app name: {rawName} (allowed: lowercase letters, digits, hyphens)" };
        }

        bool wasOpen = string.Equals(CurrentAppSlug, slug, StringComparison.OrdinalIgnoreCase);
        if (wasOpen)
        {
            SetCurrentAppSlug(null);
            WebAppCloseRequested?.Invoke();
        }

        bool deleted = false;
        try
        {
            string filePath = Path.Combine(_appsDir, slug + ".html");
            if (File.Exists(filePath))
            {
                File.Delete(filePath);
                deleted = true;
            }
            DeleteAppThumbnails(slug);

            string dirPath = Path.Combine(_appsDir, slug);
            if (Directory.Exists(dirPath))
            {
                string fullDir = Path.GetFullPath(dirPath);
                string fullRoot = Path.GetFullPath(_appsDir);
                if (!fullDir.StartsWith(fullRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                {
                    return new Dictionary<string, object?> { ["ok"] = false, ["error"] = $"invalid app name: {rawName}" };
                }
                Directory.Delete(fullDir, recursive: true);
                deleted = true;
            }
        }
        catch (Exception ex)
        {
            return new Dictionary<string, object?> { ["ok"] = false, ["error"] = $"failed to delete app '{slug}': {ex.Message}" };
        }

        return Ok(new Dictionary<string, object?>
        {
            ["message"] = deleted ? $"Mini-app « {slug} » supprimée." : $"Mini-app « {slug} » déjà absente.",
            ["name"] = slug,
            ["deleted"] = deleted,
            ["closed"] = wasOpen,
            ["error_count"] = 0,
        });
    }

    private string SaveAppFile(string rawName, string html)
    {
        Directory.CreateDirectory(_appsDir);
        string slug = SanitizeAppSlug(rawName);
        string path = Path.Combine(_appsDir, slug + ".html");
        File.WriteAllText(path, html, new UTF8Encoding(false));
        return slug;
    }

    internal static string SanitizeAppSlug(string rawName)
    {
        string normalized = rawName.Trim().ToLowerInvariant().Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(normalized.Length);
        foreach (char c in normalized)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
            if ((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9'))
            {
                sb.Append(c);
            }
            else if (c is ' ' or '-' or '_')
            {
                if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
            }
        }
        string slug = Regex.Replace(sb.ToString(), "-+", "-").Trim('-');
        if (slug.Length == 0) slug = "app";
        if (slug.Length > 48) slug = slug[..48].TrimEnd('-');
        return slug;
    }

    private Dictionary<string, object?> HandleUnoNewGame(JsonElement paramsEl)
    {
        int? players = ReadInt(paramsEl, "players");
        int? validPlayers = players is >= 2 ? players : null;

        UnoTableState table;
        int playerCount;
        int handCount;
        lock (_unoLock)
        {
            DateTime ts = _now();
            IReadOnlyList<UnoCard> hand = _uno.NewGame(_rng, validPlayers);
            table = _unoSession.RecordNewGame(hand.Count, ts);
            playerCount = _uno.PlayerCount;
            handCount = hand.Count;
        }

        UnoTableChanged?.Invoke(table);

        string message = validPlayers is { } p
            ? $"Super, c'est parti pour un Uno à {p} joueurs ! J'ai mes {handCount} cartes secrètes affichées à l'écran. Qui commence ?"
            : $"Super, c'est parti pour le Uno ! J'ai mes {handCount} cartes secrètes affichées à l'écran. On est combien de joueurs avec moi, et qui commence ?";

        return Ok(new Dictionary<string, object?>
        {
            ["message"] = message,
            ["players"] = playerCount,
            ["hand_count"] = handCount,
            ["next_step"] = "Au prochain tour (y compris si tu commences), appelle OBLIGATOIREMENT uno.play_turn(...) pour jouer et mettre à jour la pile et les cartes à l'écran.",
        });
    }

    private Dictionary<string, object?> HandleUnoSetPlayers(JsonElement paramsEl)
    {
        int? players = ReadInt(paramsEl, "players");
        if (players is null or < 2)
        {
            return Ok(new Dictionary<string, object?>
            {
                ["message"] = "Dis-moi combien de joueurs on est en me comptant, par exemple 2 ou 3 !",
            });
        }

        int finalCount;
        bool hasTop;
        lock (_unoLock)
        {
            _uno.SetPlayerCount(players.Value);
            finalCount = _uno.PlayerCount;
            hasTop = _unoSession.EffectiveTop is not null;
        }

        string msg = hasTop
            ? $"Compris, on joue à {finalCount} joueurs !"
            : $"Compris, on joue à {finalCount} joueurs ! Qui commence ?";

        return Ok(new Dictionary<string, object?>
        {
            ["message"] = msg,
            ["players"] = finalCount,
        });
    }

    private Dictionary<string, object?> HandleUnoPlayTurn(JsonElement paramsEl)
    {
        string? topText = ReadString(paramsEl, "top");
        string? colorText = ReadString(paramsEl, "color");
        int stack = ReadInt(paramsEl, "stack") ?? 0;
        int? players = ReadInt(paramsEl, "players");

        UnoCard? top = null;
        UnoColor? color = null;
        if (!string.IsNullOrWhiteSpace(topText))
        {
            if (!UnoCard.TryParseTopWithColor(topText, out UnoCard parsed, out UnoColor? implicitColor))
            {
                return Ok(new Dictionary<string, object?>
                {
                    ["message"] = $"Pardon, je n'ai pas bien compris quelle carte est sur la pile (« {topText} »). Tu peux me la redire ?",
                    ["needs_input"] = true,
                });
            }
            top = parsed;
            color = implicitColor;
        }
        if (!string.IsNullOrWhiteSpace(colorText)
            && UnoCard.TryParseColor(colorText, out UnoColor parsedColor)
            && parsedColor != UnoColor.Wild)
        {
            color = parsedColor;
        }

        UnoAutoTurnResult turn;
        UnoTableState table;
        int playerCount;
        lock (_unoLock)
        {
            DateTime ts = _now();
            if (!_uno.Started)
            {
                IReadOnlyList<UnoCard> hand = _uno.NewGame(_rng, players is >= 2 ? players : null);
                _unoSession.RecordNewGame(hand.Count, ts);
            }
            else if (players is >= 2)
            {
                _uno.SetPlayerCount(players.Value);
            }

            if (top is null && _unoSession.EffectiveTop is not null)
            {
                top = _unoSession.EffectiveTop;
                color ??= _unoSession.EffectiveColor;
            }

            turn = _uno.PlayAutoTurn(top, color, stack, _rng);
            table = _unoSession.RecordAutoTurn(turn, ts);
            playerCount = _uno.PlayerCount;
        }

        UnoTableChanged?.Invoke(table);
        if (!turn.NeedsInput)
        {
            UnoTurnCompleted?.Invoke();
            if (turn.Won)
            {
                EmotionSuggested?.Invoke("happy");
            }
        }

        return Ok(new Dictionary<string, object?>
        {
            ["message"] = turn.SpokenLine,
            ["hand_count"] = turn.HandCount,
            ["players"] = playerCount,
            ["won"] = turn.Won,
            ["needs_input"] = turn.NeedsInput,
        });
    }

    private Dictionary<string, object?> HandleUnoUndoTurn(JsonElement paramsEl)
    {
        int? players = ReadInt(paramsEl, "players");
        bool retry = ReadBool(paramsEl, "retry") ?? false;
        string? topText = ReadString(paramsEl, "top");
        string? colorText = ReadString(paramsEl, "color");

        UnoTableState? tableToPublish = null;
        string message;
        int handCount;
        int playerCount;
        bool won = false;
        bool replayedTurn = false;

        lock (_unoLock)
        {
            DateTime ts = _now();
            if (players is >= 2)
            {
                _uno.SetPlayerCount(players.Value);
            }

            UnoTurnSnapshot? snap = _uno.UndoLastTurn();
            if (snap is null)
            {
                playerCount = _uno.PlayerCount;
                handCount = _uno.Hand.Count;
                message = players is >= 2
                    ? $"Compris, je note qu'on est {playerCount} joueurs ! Par contre je n'ai pas de coup précédent à annuler."
                    : "Je n'ai pas de dernier coup à annuler.";
                return Ok(new Dictionary<string, object?>
                {
                    ["message"] = message,
                    ["players"] = playerCount,
                    ["hand_count"] = handCount,
                });
            }

            tableToPublish = _unoSession.RestorePreviousTurn(_uno.Hand.Count, ts);
            playerCount = _uno.PlayerCount;
            handCount = _uno.Hand.Count;

            if (retry)
            {
                UnoCard? top = snap.InputTop;
                UnoColor? color = snap.InputColor;
                int stack = snap.InputStack;

                if (!string.IsNullOrWhiteSpace(topText))
                {
                    if (!UnoCard.TryParseTopWithColor(topText, out UnoCard parsed, out UnoColor? implicitColor))
                    {
                        UnoTableChanged?.Invoke(tableToPublish);
                        return Ok(new Dictionary<string, object?>
                        {
                            ["message"] = "J'ai annulé mon dernier coup, mais je n'ai pas compris la carte sur la pile. Tu peux me la redire ?",
                            ["players"] = playerCount,
                            ["hand_count"] = handCount,
                            ["needs_input"] = true,
                        });
                    }
                    top = parsed;
                    color = implicitColor;
                    stack = 0;
                }
                if (!string.IsNullOrWhiteSpace(colorText)
                    && UnoCard.TryParseColor(colorText, out UnoColor parsedColor)
                    && parsedColor != UnoColor.Wild)
                {
                    color = parsedColor;
                }

                UnoAutoTurnResult turn = _uno.PlayAutoTurn(top, color, stack, _rng);
                tableToPublish = _unoSession.RecordAutoTurn(turn, ts);
                handCount = turn.HandCount;
                won = turn.Won;
                replayedTurn = !turn.NeedsInput;
                message = $"Oups pardon, je corrige ! {turn.SpokenLine}";
            }
            else
            {
                message = $"Oups pardon, j'ai annulé mon dernier coup et repris mes cartes ! Il me reste {handCount} cartes. On fait quoi ?";
            }
        }

        UnoTableChanged?.Invoke(tableToPublish);
        if (replayedTurn)
        {
            UnoTurnCompleted?.Invoke();
        }
        if (won)
        {
            EmotionSuggested?.Invoke("happy");
        }

        return Ok(new Dictionary<string, object?>
        {
            ["message"] = message,
            ["players"] = playerCount,
            ["hand_count"] = handCount,
            ["won"] = won,
        });
    }

    internal static string NormalizeCameraFacing(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "front";
        string s = raw.Trim().ToLowerInvariant();
        if (s is "back" or "rear" or "arrière" or "arriere" or "derrière" or "derriere" or "dos" or "environment")
        {
            return "back";
        }
        return "front";
    }

    /// <summary>Déclencheur photo court et net (double clic mécanique doux, PCM16 mono 24 kHz, 65 ms).</summary>
    internal static byte[] BuildShutterClickPcm24k()
    {
        const int sr = MuseVoiceCall.SampleRate;
        int totalSamples = (int)(sr * 0.065);
        byte[] pcm = new byte[totalSamples * 2];
        int click2Start = (int)(sr * 0.028);
        for (int i = 0; i < totalSamples; i++)
        {
            double sample = 0.0;
            if (i < 260)
            {
                double env = Math.Exp(-i / 55.0);
                double t = (double)i / sr;
                sample += (Math.Sin(2.0 * Math.PI * 1900.0 * t) * 0.6 + Math.Sin(2.0 * Math.PI * 3400.0 * t) * 0.4) * env;
            }
            if (i >= click2Start && i < click2Start + 340)
            {
                int j = i - click2Start;
                double env = Math.Exp(-j / 75.0);
                double t = (double)j / sr;
                sample += (Math.Sin(2.0 * Math.PI * 1400.0 * t) * 0.65 + Math.Sin(2.0 * Math.PI * 2600.0 * t) * 0.35) * env * 0.85;
            }
            short v = (short)Math.Clamp((int)Math.Round(sample * 9500.0), -32768, 32767);
            pcm[i * 2] = (byte)(v & 0xFF);
            pcm[i * 2 + 1] = (byte)((v >> 8) & 0xFF);
        }
        return pcm;
    }

    private static async Task<MuseCameraCaptureResult?> DefaultCaptureFramedCameraAsync(
        string facing,
        MuseHeadController head,
        bool allowHeadMove,
        Action<string>? log,
        CancellationToken ct)
    {
        CameraFacing camFacing = string.Equals(facing, "back", StringComparison.OrdinalIgnoreCase)
            ? CameraFacing.Back
            : CameraFacing.Front;
        return await MuseFaceFramer.CaptureWithFaceFramingAsync(camFacing, head, allowHeadMove, ct, log).ConfigureAwait(false);
    }

    private static async Task<MuseCameraCaptureResult> DefaultCaptureCameraAsync(string facing, CancellationToken ct)
    {
        CameraFacing camFacing = string.Equals(facing, "back", StringComparison.OrdinalIgnoreCase)
            ? CameraFacing.Back
            : CameraFacing.Front;
        string facingName = camFacing == CameraFacing.Back ? "back" : "front";

        MuseCameraCaptureResult? highRes = await TryCaptureMaxResolutionJpegAsync(camFacing, ct).ConfigureAwait(false);
        if (highRes is { JpegBytes.Length: > 0 })
        {
            return highRes;
        }

        // Repli sur CameraCapture en pleine résolution/haute qualité (sans upscale)
        TabletApp.Vision.CapturedPhoto photo = await CameraCapture.CaptureJpegWithInfoAsync(
            facing: camFacing,
            maxDimension: 2592,
            quality: 95,
            preferredName: null,
            ct: ct).ConfigureAwait(false);
        return new MuseCameraCaptureResult(photo.Jpeg, facingName, photo.DeviceName);
    }

    /// <summary>
    /// Ouvre la caméra dans sa plus haute résolution couleur native disponible (ex. 1280×960 avant / 2592×1944 arrière
    /// sur Dell Venue 8 Pro au lieu du 640×480 par défaut) et encode en JPEG haute qualité (95 %, plafonné à 1,4 Mo).
    /// </summary>
    private static async Task<MuseCameraCaptureResult?> TryCaptureMaxResolutionJpegAsync(CameraFacing facing, CancellationToken ct)
    {
        await HighResCameraGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            IReadOnlyList<CameraDeviceInfo> devices = await CameraCapture.ListCamerasAsync(ct).ConfigureAwait(false);
            string? preferred = CameraCapture.ResolvePreferredName(facing);
            CameraDeviceInfo? selected = CameraCapture.SelectDevice(devices, facing, preferred);
            if (selected is null) return null;

            using var capture = new MediaCapture();
            var settings = new MediaCaptureInitializationSettings
            {
                VideoDeviceId = selected.Id,
                StreamingCaptureMode = StreamingCaptureMode.Video,
                MemoryPreference = MediaCaptureMemoryPreference.Cpu,
            };
            await capture.InitializeAsync(settings).AsTask(ct).ConfigureAwait(false);
            try { capture.VideoDeviceController?.Exposure?.TrySetAuto(true); } catch { }
            try { capture.VideoDeviceController?.WhiteBalance?.TrySetAuto(true); } catch { }

            MediaFrameSource? source = capture.FrameSources.Values
                .FirstOrDefault(s => s.Info.SourceKind == MediaFrameSourceKind.Color);
            if (source is null) return null;

            // Sélectionne la meilleure résolution couleur supportée (<= 2592×1944, >= 5 fps si disponible)
            MediaFrameFormat? bestFormat = source.SupportedFormats
                .Where(f => f.VideoFormat is not null && f.VideoFormat.Width > 0 && f.VideoFormat.Height > 0
                    && f.VideoFormat.Width <= 2592 && f.VideoFormat.Height <= 1944)
                .OrderByDescending(f =>
                {
                    double fps = f.FrameRate is { Denominator: > 0 } ? (double)f.FrameRate.Numerator / f.FrameRate.Denominator : 0.0;
                    return fps >= 5.0 ? 1 : 0;
                })
                .ThenByDescending(f => (long)f.VideoFormat.Width * f.VideoFormat.Height)
                .ThenByDescending(f => f.FrameRate is { Denominator: > 0 } ? (double)f.FrameRate.Numerator / f.FrameRate.Denominator : 0.0)
                .FirstOrDefault();

            if (bestFormat is not null)
            {
                try { await source.SetFormatAsync(bestFormat).AsTask(ct).ConfigureAwait(false); } catch { }
            }

            using MediaFrameReader reader = await capture.CreateFrameReaderAsync(source, MediaEncodingSubtypes.Bgra8)
                .AsTask(ct).ConfigureAwait(false);

            var tcs = new TaskCompletionSource<(byte[] Pixels, int W, int H, double Luma)>(TaskCreationOptions.RunContinuationsAsynchronously);
            DateTime started = DateTime.UtcNow;
            int framesSeen = 0;
            (byte[] Pixels, int W, int H, double Luma)? lastFrame = null;

            reader.FrameArrived += (sender, _) =>
            {
                if (tcs.Task.IsCompleted) return;
                using MediaFrameReference? frame = sender.TryAcquireLatestFrame();
                using SoftwareBitmap? sb = frame?.VideoMediaFrame?.SoftwareBitmap;
                if (sb is null) return;

                framesSeen++;
                using SoftwareBitmap bgra = sb.BitmapPixelFormat == BitmapPixelFormat.Bgra8
                    ? sb
                    : SoftwareBitmap.Convert(sb, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);

                int w = bgra.PixelWidth;
                int h = bgra.PixelHeight;
                byte[] pixels = new byte[w * h * 4];
                bgra.CopyToBuffer(System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsBuffer(pixels));
                double avgLuma = CameraCapture.MeasureAverageLuma(pixels);
                var raw = (pixels, w, h, avgLuma);
                lastFrame = raw;

                bool warmedUp = framesSeen >= 12 && (DateTime.UtcNow - started).TotalMilliseconds >= 1000;
                if (warmedUp && avgLuma >= 15.0)
                {
                    tcs.TrySetResult(raw);
                }
                else if (framesSeen >= 40 || (framesSeen >= 16 && (DateTime.UtcNow - started).TotalMilliseconds >= 2200))
                {
                    tcs.TrySetResult(raw);
                }
            };

            MediaFrameReaderStartStatus status = await reader.StartAsync().AsTask(ct).ConfigureAwait(false);
            if (status != MediaFrameReaderStartStatus.Success) return null;

            (byte[] Pixels, int W, int H, double Luma)? chosen = null;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(3.5));
                using var reg = timeout.Token.Register(() =>
                {
                    if (lastFrame is { } lf) tcs.TrySetResult(lf);
                    else tcs.TrySetCanceled(timeout.Token);
                });
                chosen = await tcs.Task.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                chosen = lastFrame;
            }
            finally
            {
                try { await reader.StopAsync().AsTask(CancellationToken.None).ConfigureAwait(false); } catch { }
            }

            if (chosen is not { } c) return null;

            CameraCapture.ApplyAutoGammaIfDark(c.Pixels, c.Luma);
            var info = new SKImageInfo(c.W, c.H, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var bitmap = new SKBitmap(info);
            Marshal.Copy(c.Pixels, 0, bitmap.GetPixels(), c.Pixels.Length);

            byte[]? jpeg = EncodeBitmapUnderBudget(bitmap, MaxCameraJpegBytes);
            if (jpeg is not { Length: > 0 }) return null;
            return new MuseCameraCaptureResult(jpeg, facing == CameraFacing.Back ? "back" : "front", selected.Name);
        }
        catch
        {
            return null;
        }
        finally
        {
            HighResCameraGate.Release();
        }
    }

    /// <summary>
    /// Encode un bitmap en JPEG dans la plus haute qualité possible sous <paramref name="maxBytes"/>
    /// (ex. 150 Ko pour tenir sous la limite 256 Ko du flux `/api/gadget/control` en base64),
    /// en abaissant d'abord la qualité (92 → 50) puis la résolution seulement si nécessaire (caméra 5 MP).
    /// </summary>
    internal static byte[]? EncodeBitmapUnderBudget(SKBitmap source, int maxBytes = MaxCameraJpegBytes)
    {
        if (source is null || source.Width <= 0 || source.Height <= 0) return null;
        byte[]? last = null;
        foreach (int q in new[] { 92, 86, 80, 72, 64, 55, 45 })
        {
            using SKData? data = source.Encode(SKEncodedImageFormat.Jpeg, q);
            if (data is null) continue;
            last = data.ToArray();
            if (last.Length <= maxBytes) return last;
        }

        // Si un capteur haute définition (ex. 5 MP) ou une scène très bruitée dépasse encore 150 Ko, réduit progressivement la taille
        foreach (int maxDim in new[] { 1280, 1024, 800, 640 })
        {
            int longest = Math.Max(source.Width, source.Height);
            if (longest <= maxDim) continue;
            float scale = (float)maxDim / longest;
            int nw = Math.Max(1, (int)Math.Round(source.Width * scale));
            int nh = Math.Max(1, (int)Math.Round(source.Height * scale));
            using SKBitmap? resized = source.Resize(new SKImageInfo(nw, nh, source.ColorType, source.AlphaType), SKSamplingOptions.Default);
            if (resized is null) continue;
            foreach (int q in new[] { 86, 76, 65, 52, 38, 25 })
            {
                using SKData? data = resized.Encode(SKEncodedImageFormat.Jpeg, q);
                if (data is null) continue;
                last = data.ToArray();
                if (last.Length <= maxBytes) return last;
            }
        }
        return last;
    }

    internal static byte[] FitJpegToControlBudget(byte[] jpegBytes, int maxBytes = MaxCameraJpegBytes)
    {
        if (jpegBytes is not { Length: > 0 } || jpegBytes.Length <= maxBytes) return jpegBytes;
        try
        {
            using SKBitmap? bmp = SKBitmap.Decode(jpegBytes);
            if (bmp is not null && EncodeBitmapUnderBudget(bmp, maxBytes) is { Length: > 0 } fitted)
            {
                return fitted;
            }
        }
        catch
        {
        }
        return jpegBytes;
    }

    /// <summary>
    /// Garantit qu'un JPEG destiné à `camera.capture` dépasse <paramref name="minBytes"/> en insérant
    /// un segment commentaire JPEG standard (`COM 0xFF 0xFE`) juste avant le marqueur de fin `0xFF 0xD9`.
    /// 100 % conforme ISO JPEG (zéro pixel modifié), afin que Meta Muse sauve toujours le résultat
    /// dans un fichier `device.invoke-*.json` neuf au lieu de le tronquer inline.
    /// </summary>
    internal static byte[] EnsureMinimumJpegBytesForMuseSpillover(byte[] jpegBytes, int minBytes = MinMuseSpilloverJpegBytes)
    {
        if (jpegBytes is not { Length: >= 4 } || jpegBytes.Length >= minBytes)
        {
            return jpegBytes;
        }
        // Vérifie la signature SOI (FF D8) et EOI (FF D9)
        if (jpegBytes[0] != 0xFF || jpegBytes[1] != 0xD8
            || jpegBytes[^2] != 0xFF || jpegBytes[^1] != 0xD9)
        {
            return jpegBytes;
        }

        int need = minBytes - jpegBytes.Length;
        using var ms = new MemoryStream(minBytes + 16);
        ms.Write(jpegBytes, 0, jpegBytes.Length - 2);

        const int maxSegmentPayload = 65000;
        byte[] headerTag = Encoding.ASCII.GetBytes("MuseTablet capture ");
        while (need > 0)
        {
            // Chaque segment COM ajoute 4 octets d'en-tête (FF FE lenHi lenLo) + payloadLen octets
            int payloadLen = Math.Clamp(need - 4, 1, maxSegmentPayload);
            int segLenField = payloadLen + 2; // inclut les 2 octets de longueur
            ms.WriteByte(0xFF);
            ms.WriteByte(0xFE);
            ms.WriteByte((byte)((segLenField >> 8) & 0xFF));
            ms.WriteByte((byte)(segLenField & 0xFF));

            int written = 0;
            if (headerTag.Length <= payloadLen)
            {
                ms.Write(headerTag, 0, headerTag.Length);
                written = headerTag.Length;
            }
            for (int i = written; i < payloadLen; i++)
            {
                ms.WriteByte((byte)' ');
            }
            need -= (payloadLen + 4);
        }

        // Marqueur EOI final
        ms.WriteByte(0xFF);
        ms.WriteByte(0xD9);
        return ms.ToArray();
    }

    public async Task<MuseCameraCaptureResult> CapturePhotoAsync(
        string facing = "front",
        bool showPreview = true,
        CancellationToken ct = default,
        bool frameFace = false)
    {
        MuseFaceFramer.CancelActiveSpeakerLook();
        string normalizedFacing = NormalizeCameraFacing(facing);
        MuseCameraCaptureResult? captured = null;
        if (frameFace && string.Equals(normalizedFacing, "front", StringComparison.Ordinal))
        {
            bool allowHeadMove = !IsSettingsOpenNow() && !(await IsInteractiveWebAppOpenAsync(ct).ConfigureAwait(false));
            try
            {
                captured = await _framedCameraCapturer(normalizedFacing, allowHeadMove, ct).ConfigureAwait(false);
                if (captured is null)
                {
                    DiagnosticLog?.Invoke("FaceFrame returned null; falling back to plain camera capture");
                }
            }
            catch (Exception ex)
            {
                DiagnosticLog?.Invoke($"FaceFrame threw {ex.GetType().Name}: {ex.Message}; falling back to plain camera capture");
                captured = null;
            }
        }
        captured ??= await _cameraCapturer(normalizedFacing, ct).ConfigureAwait(false);
        if (captured.JpegBytes is not { Length: > 0 })
        {
            throw new IOException("La caméra n'a retourné aucune image.");
        }
        if (captured.FinalYaw.HasValue)
        {
            _head.GestureAnchorYawDeg = captured.FinalYaw.Value;
        }
        if (captured.FinalPitch.HasValue)
        {
            _head.GestureAnchorPitchDeg = captured.FinalPitch.Value;
        }

        SoundRequested?.Invoke(new MuseSoundEffectRequest("shutter", BuildShutterClickPcm24k()));
        EmotionSuggested?.Invoke("wink");
        if (showPreview)
        {
            string caption = captured.Facing == "back"
                ? "Photo prise (arrière) — amélioration IA en cours…"
                : "Photo prise — amélioration IA en cours…";
            ImageRequested?.Invoke(new MuseImageDisplayRequest(captured.JpegBytes, caption, 4.0));
        }
        CameraPhotoCaptured?.Invoke(captured);
        return captured;
    }

    private async Task<Dictionary<string, object?>> HandleCameraCaptureAsync(JsonElement paramsEl, CancellationToken ct)
    {
        string facing = NormalizeCameraFacing(ReadString(paramsEl, "facing") ?? ReadString(paramsEl, "camera"));
        bool showPreview = ReadBool(paramsEl, "show_preview") ?? true;
        bool frameFace = ReadBool(paramsEl, "frame_face") ?? false;

        MuseCameraCaptureResult captured = await CapturePhotoAsync(facing, showPreview, ct, frameFace).ConfigureAwait(false);
        byte[] fittedJpeg = FitJpegToControlBudget(captured.JpegBytes, MaxCameraJpegBytes);
        byte[] spillSafeJpeg = EnsureMinimumJpegBytesForMuseSpillover(fittedJpeg);
        string captureId = Guid.NewGuid().ToString("N")[..12];
        string capturedAtUtc = DateTime.UtcNow.ToString("O");
        var payload = new Dictionary<string, object?>
        {
            ["format"] = "jpeg-base64",
            ["data_base64"] = Convert.ToBase64String(spillSafeJpeg),
            ["facing"] = captured.Facing,
            ["camera"] = captured.DeviceName,
            ["bytes"] = spillSafeJpeg.Length,
            ["raw_bytes"] = captured.JpegBytes.Length,
            ["capture_id"] = captureId,
            ["captured_at_utc"] = capturedAtUtc,
            ["face_framed"] = captured.FaceFramed,
            ["faces_count"] = captured.FacesCount,
            ["head_connected"] = captured.HeadConnected,
            ["hint"] = "Nouvelle photo capturée (vérifie capture_id/captured_at_utc, ne lis JAMAIS une ancienne photo). La caméra de la tablette est de qualité moyenne : si tu peux envoyer un court message d'attente avant l'édition (ex. « Attends, je te prépare la photo améliorée ! »), fais-le, sinon enchaîne directement avec ton outil d'édition/amélioration d'image IA pour produire une version améliorée (plus nette, bien éclairée, fidèle au sujet réel sans inventer de détails). Si la photo montre un DESSIN tenu à la main ou sur feuille : extrais UNIQUEMENT le dessin recadré et redressé (retire complètement les mains, la personne et le décor en fond) et nettoie au mieux les ombres, plis et reflets sur un fond de feuille propre. Affiche ensuite le résultat avec ui.show_image(url=...) (sans keep_open : ne mets keep_open=true QUE si l'utilisateur demande explicitement de garder l'image affichée ; sauf si un coloriage N&B est demandé).",
        };
        if (captured.FinalYaw.HasValue) payload["final_yaw"] = Math.Round(captured.FinalYaw.Value, 1);
        if (captured.FinalPitch.HasValue) payload["final_pitch"] = Math.Round(captured.FinalPitch.Value, 1);
        return Ok(payload);
    }

    private async Task<Dictionary<string, object?>> HandleHeadGestureAsync(JsonElement paramsEl, CancellationToken ct, bool fromReflex = false)
    {
        if (IsSettingsOpenNow())
        {
            return HeadBlockedBySettings();
        }
        if (await IsInteractiveWebAppOpenAsync(ct).ConfigureAwait(false))
        {
            return HeadBlockedByWebApp();
        }
        MuseFaceFramer.CancelActiveSpeakerLook();
        _idlePresence?.CancelActiveCycle("head.gesture", returnToRestIfDisabled: false);
        string? rawName = ReadString(paramsEl, "gesture") ?? ReadString(paramsEl, "name");
        if (!MuseHeadController.TryGetGesture(rawName, out MuseHeadGesture gesture))
        {
            string allowed = string.Join(", ", MuseHeadController.AvailableGestureNames);
            return new Dictionary<string, object?>
            {
                ["ok"] = false,
                ["error"] = $"Geste inconnu '{rawName}'. Gestes disponibles : {allowed}",
            };
        }
        // Trace des gestes joués par l'agent : le réflexe natif s'abstient juste après (anti-double).
        if (!fromReflex) _lastAgentGestureUtc = DateTime.UtcNow;

        // Anti-rebond : Muse émet parfois 2 appels head.gesture identiques.
        // Pour nod_yes et shake_no (qui jouent déjà 2 cycles en un seul appel),
        // on garde une fenêtre plus large (7 s) afin d'éviter un double déclenchement.
        TimeSpan dedupWindow = gesture.Name.Equals("nod_yes", StringComparison.OrdinalIgnoreCase)
            || gesture.Name.Equals("shake_no", StringComparison.OrdinalIgnoreCase)
            ? DoubleGestureDedupWindow
            : GestureDedupWindow;
        DateTime nowUtc = DateTime.UtcNow;
        lock (_gestureDedupLock)
        {
            if (string.Equals(_lastGestureName, gesture.Name, StringComparison.OrdinalIgnoreCase)
                && (nowUtc - _lastGestureUtc) < dedupWindow)
            {
                return Ok(new Dictionary<string, object?>
                {
                    ["gesture"] = gesture.Name,
                    ["expression"] = gesture.Expression,
                    ["head_connected"] = true,
                    ["deduplicated"] = true,
                    ["detail"] = $"geste déjà envoyé il y a moins de {dedupWindow.TotalSeconds:0.#} s",
                });
            }
            _lastGestureName = gesture.Name;
            _lastGestureUtc = nowUtc;
        }

        if (!string.IsNullOrWhiteSpace(gesture.Expression))
        {
            EmotionSuggested?.Invoke(gesture.Expression);
        }
        if (!string.IsNullOrWhiteSpace(gesture.Sound))
        {
            string soundAlias = gesture.Sound.ToLowerInvariant() switch
            {
                "reveil" => "wow",
                "baillement" => "snore",
                var other => other,
            };
            if (RobotSounds.Render(soundAlias) is { Length: > 0 } pcm)
            {
                SoundRequested?.Invoke(new MuseSoundEffectRequest(soundAlias, pcm));
            }
        }

        bool isSleep = string.Equals(gesture.Name, "sleep", StringComparison.OrdinalIgnoreCase);
        bool isWakeUp = string.Equals(gesture.Name, "wake_up", StringComparison.OrdinalIgnoreCase);
        bool resetsAnchor = isSleep
            || string.Equals(gesture.Name, "reset_neutral", StringComparison.OrdinalIgnoreCase);
        if (resetsAnchor)
        {
            _head.ResetGestureAnchor();
        }
        MuseHeadCommandResult headRes;
        if (isSleep)
        {
            // Utilise {"sleep":true} côté contrôleur pour descendre doucement à la butée basse (-66°),
            // faire la pause anti-inertie puis couper le PWM (FULL_OFF).
            headRes = await _head.SendSleepModeAsync(true, ct).ConfigureAwait(false);
        }
        else if (isWakeUp)
        {
            _head.GestureAnchorPitchDeg = MuseHeadController.ActiveRestPitchDeg;
            headRes = await _head.SendSleepModeAsync(false, ct).ConfigureAwait(false);
        }
        else
        {
            headRes = await _head.SendMovesAsync(gesture.MovesJson, ct, applyAnchorYaw: !resetsAnchor, gestureName: gesture.Name).ConfigureAwait(false);
        }
        return Ok(new Dictionary<string, object?>
        {
            ["gesture"] = gesture.Name,
            ["expression"] = gesture.Expression,
            ["head_connected"] = headRes.Connected,
            ["target"] = headRes.Target,
            ["detail"] = headRes.ReplyOrReason,
        });
    }

    private async Task<Dictionary<string, object?>> HandleHeadMoveAsync(JsonElement paramsEl, CancellationToken ct)
    {
        if (IsSettingsOpenNow())
        {
            return HeadBlockedBySettings();
        }
        if (await IsInteractiveWebAppOpenAsync(ct).ConfigureAwait(false))
        {
            return HeadBlockedByWebApp();
        }
        MuseFaceFramer.CancelActiveSpeakerLook();
        _idlePresence?.CancelActiveCycle("head.move", returnToRestIfDisabled: false);
        double? yaw = ReadDouble(paramsEl, "yaw");
        double? pitch = ReadDouble(paramsEl, "pitch");
        double? roll = ReadDouble(paramsEl, "roll");
        if (yaw is null && pitch is null && roll is null)
        {
            return new Dictionary<string, object?>
            {
                ["ok"] = false,
                ["error"] = "Spécifie au moins un angle parmi yaw, pitch ou roll (en degrés).",
            };
        }

        // Pitch de head.move = décalage vertical DEPUIS le repos actif (+45°).
        // Si pitch est omis, on envoie null pour conserver le Tilt courant sur le Pi.
        // (Le retour sommeil 0°/0° se commande via le geste sleep.)
        double? sentPitch = pitch.HasValue ? MuseHeadController.ActiveRestPitchDeg + pitch.Value : null;
        MuseHeadCommandResult headRes = await _head.SendPoseAsync(yaw, sentPitch, roll, ct).ConfigureAwait(false);
        if (headRes.Connected)
        {
            if (yaw.HasValue) _head.GestureAnchorYawDeg = yaw.Value;
            if (sentPitch.HasValue) _head.GestureAnchorPitchDeg = sentPitch.Value;
        }
        return Ok(new Dictionary<string, object?>
        {
            ["yaw"] = yaw,
            ["pitch"] = sentPitch,
            ["roll"] = roll,
            ["head_connected"] = headRes.Connected,
            ["target"] = headRes.Target,
            ["detail"] = headRes.ReplyOrReason,
        });
    }

    private async Task<Dictionary<string, object?>> HandleHeadGetPoseAsync(CancellationToken ct)
    {
        MuseHeadCommandResult res = await _head.PingAsync(ct).ConfigureAwait(false);
        if (!res.Connected)
        {
            return new Dictionary<string, object?>
            {
                ["ok"] = false,
                ["head_connected"] = false,
                ["target"] = res.Target,
                ["error"] = $"Contrôleur de tête injoignable ({res.ReplyOrReason}).",
            };
        }

        double yaw = 0.0;
        double pitch = MuseHeadController.ActiveRestPitchDeg;
        double roll = 0.0;
        bool relaxed = false;
        double pitchMin = MuseHeadController.MinPitchDeg;
        double pitchMax = MuseHeadController.MaxPitchDeg;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(res.ReplyOrReason);
            JsonElement root = doc.RootElement;
            if (root.TryGetProperty("state", out JsonElement st) && st.ValueKind == JsonValueKind.Object)
            {
                if (st.TryGetProperty("yaw", out JsonElement y) && y.TryGetDouble(out double yd)) yaw = yd;
                if (st.TryGetProperty("pitch", out JsonElement p) && p.TryGetDouble(out double pd)) pitch = pd;
                if (st.TryGetProperty("roll", out JsonElement r) && r.TryGetDouble(out double rd)) roll = rd;
            }
            if (root.TryGetProperty("relaxed", out JsonElement rel) && (rel.ValueKind is JsonValueKind.True or JsonValueKind.False))
            {
                relaxed = rel.GetBoolean();
            }
            if (root.TryGetProperty("limits", out JsonElement lim) && lim.ValueKind == JsonValueKind.Object)
            {
                if (lim.TryGetProperty("pitch_min", out JsonElement pmin) && pmin.TryGetDouble(out double pminVal)) pitchMin = pminVal;
                if (lim.TryGetProperty("pitch_max", out JsonElement pmax) && pmax.TryGetDouble(out double pmaxVal)) pitchMax = pmaxVal;
            }
        }
        catch
        {
        }

        double pitchOffset = Math.Round(pitch - MuseHeadController.ActiveRestPitchDeg, 1);
        return Ok(new Dictionary<string, object?>
        {
            ["head_connected"] = true,
            ["target"] = res.Target,
            ["yaw"] = Math.Round(yaw, 1),
            ["pitch"] = Math.Round(pitch, 1),
            ["pitch_offset_from_rest"] = pitchOffset,
            ["roll"] = Math.Round(roll, 1),
            ["relaxed"] = relaxed,
            ["dock_state"] = _dockDetector.StateLabel,
            ["limits"] = new Dictionary<string, object?>
            {
                ["yaw_min"] = -90.0,
                ["yaw_max"] = 90.0,
                ["pitch_min"] = Math.Round(pitchMin, 1),
                ["pitch_max"] = Math.Round(pitchMax, 1),
            },
            ["message"] = string.Create(
                CultureInfo.InvariantCulture,
                $"Position actuelle de la tête : pan (yaw) {yaw:F1}° (+ = gauche, - = droite), tilt (pitch) {pitch:F1}° (0°=horizon, +45°=repos actif, +90°=plafond, écart au repos {pitchOffset:+0.0;-0.0;0.0}°), roll {roll:F1}°, moteurs {(relaxed ? "coupés (sommeil)" : "actifs")}, support={_dockDetector.StateLabel}."),
        });
    }

    private async Task<Dictionary<string, object?>> HandleHeadCheckDockAsync(CancellationToken ct)
    {
        if (IsSettingsOpenNow())
        {
            return HeadBlockedBySettings();
        }
        if (await IsInteractiveWebAppOpenAsync(ct).ConfigureAwait(false))
        {
            return HeadBlockedByWebApp();
        }

        _idlePresence?.CancelActiveCycle("head.check_dock", returnToRestIfDisabled: false);
        MuseDockProbeResult res = await _dockDetector.ProbeAsync(
            _head,
            isPluggedIn: () => _batteryProvider().PluggedIn == true,
            readMotion: _motionReader,
            ct: ct).ConfigureAwait(false);

        return Ok(new Dictionary<string, object?>
        {
            ["docked"] = res.Docked,
            ["dock_state"] = _dockDetector.StateLabel,
            ["base_deg"] = res.BaseDeg,
            ["plus_deg"] = res.PlusDeg,
            ["minus_deg"] = res.MinusDeg,
            ["return_deg"] = res.ReturnDeg,
            ["sample_count"] = res.SampleCount,
            ["message"] = res.Reason,
        });
    }

    private static async Task<byte[]?> DefaultCaptureQuickRoomFrameAsync(string facing, CancellationToken ct)
    {
        try
        {
            CameraFacing camFacing = string.Equals(facing, "back", StringComparison.OrdinalIgnoreCase)
                ? CameraFacing.Back
                : CameraFacing.Front;
            TabletApp.Vision.CapturedPhoto photo = await CameraCapture.CaptureJpegWithInfoAsync(
                facing: camFacing,
                maxDimension: 640,
                quality: 82,
                preferredName: null,
                ct: ct).ConfigureAwait(false);
            return photo.Jpeg;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Filtre local Niveau 2 (0 token IA) : capture 1 image avant à l'horizon (yaw=0°, pitch=+26°),
    /// réduit en vignette 32×24 niveaux de gris (768 octets) et compare aux pièces enregistrées.
    /// Revient ensuite au repos actif (pitch=+45°). Si une pièce correspond, passe en `DockedMapped`.
    /// </summary>
    public async Task<(bool Checked, bool Matched, MuseRoomEntry? Room, double? MeanAbsDiff, double YawOffsetDeg)> CheckRoomReferenceAsync(
        CancellationToken ct,
        double maxMeanAbsDiff = MuseRoomMapStore.DefaultMatchMaxMae)
    {
        if (IsSettingsOpenNow()) return (false, false, null, null, 0.0);
        if (await IsInteractiveWebAppOpenAsync(ct).ConfigureAwait(false)) return (false, false, null, null, 0.0);

        byte[]? jpeg = null;
        try
        {
            try
            {
                await _head.SendPoseAsync(0.0, MuseRoomMapStore.DefaultScanPitchDeg, null, ct).ConfigureAwait(false);
                await _roomScanDelay(600, ct).ConfigureAwait(false);
            }
            catch
            {
            }

            jpeg = await _quickRoomFrameCapturer("front", ct).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                await _head.SendPoseAsync(0.0, MuseHeadController.ActiveRestPitchDeg, null, CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        byte[]? thumb = MuseRoomMapStore.ComputeThumbnail32x24(jpeg);
        if (thumb is null)
        {
            DiagnosticLog?.Invoke("RoomCheck: failed to capture/decode front reference frame");
            return (false, false, null, null, 0.0);
        }

        var (match, diag) = _roomMaps.FindMatchingRoomWithDiagnostic(thumb, maxMeanAbsDiff);
        if (match is not null)
        {
            _roomMaps.SetCurrentRoom(match.Room.Id);
            _roomMaps.SetCurrentYawOffset(match.YawOffsetDeg);
            _dockDetector.MarkMapped();
            DiagnosticLog?.Invoke(string.Create(
                CultureInfo.InvariantCulture,
                $"RoomCheck: MATCH room='{match.Room.Name}' strip={match.UsedPanoramicStrip} yawOffset={match.YawOffsetDeg:+0.0;-0.0;0.0}° score={match.MeanAbsDiff:F1} raw={match.RawMae:F1} | {diag}"));
            return (true, true, match.Room, match.MeanAbsDiff, match.YawOffsetDeg);
        }

        _roomMaps.SetCurrentYawOffset(0.0);
        _roomMaps.SetPendingReferenceThumb(thumb);
        DiagnosticLog?.Invoke($"RoomCheck: MISS | {diag}");
        return (true, false, null, null, 0.0);
    }

    internal sealed record MuseRoomScanCaptureResult(
        byte[] MosaicJpeg,
        double PitchDeg,
        string? SavedPath,
        int CapturedTiles,
        List<Dictionary<string, object?>> TileMetadata);

    /// <summary>
    /// Exécute un balayage panoramique 5×2 (yaw -80°, -40°, 0°, +40°, +80° × avant/arrière = 10 photos)
    /// à un pitch sûr (&gt;= MinScanPitchDeg = 24°), assemble la mosaïque étiquetée sous <paramref name="maxBytes"/>
    /// et la sauvegarde dans `last-room-scan-p{pitch}.jpg` + `last-room-scan.jpg`.
    /// </summary>
    public async Task<MuseRoomScanCaptureResult?> CaptureRoomScanMosaicAsync(
        double? requestedPitchDeg,
        int maxBytes,
        CancellationToken ct,
        bool reverseYaw = false,
        bool returnToOriginalPose = true,
        double? returnYawDeg = null,
        double? returnPitchDeg = null)
    {
        if (IsSettingsOpenNow()) return null;
        if (await IsInteractiveWebAppOpenAsync(ct).ConfigureAwait(false)) return null;

        double origYaw = returnYawDeg.HasValue && double.IsFinite(returnYawDeg.Value)
            ? Math.Clamp(returnYawDeg.Value, -85.0, 85.0)
            : _head.GestureAnchorYawDeg;
        double origPitch = returnPitchDeg.HasValue && double.IsFinite(returnPitchDeg.Value)
            ? Math.Clamp(returnPitchDeg.Value, MuseHeadController.MinGesturePitchDeg, 80.0)
            : Math.Clamp(_head.GestureAnchorPitchDeg, MuseHeadController.MinGesturePitchDeg, 80.0);
        if (returnToOriginalPose && (!returnYawDeg.HasValue || !returnPitchDeg.HasValue))
        {
            try
            {
                MuseHeadCommandResult ping = await _head.PingAsync(ct).ConfigureAwait(false);
                if (ping.Connected && !string.IsNullOrWhiteSpace(ping.ReplyOrReason))
                {
                    try
                    {
                        using JsonDocument doc = JsonDocument.Parse(ping.ReplyOrReason);
                        if (doc.RootElement.TryGetProperty("state", out JsonElement st) && st.ValueKind == JsonValueKind.Object)
                        {
                            if (!returnYawDeg.HasValue && st.TryGetProperty("yaw", out JsonElement yEl) && yEl.TryGetDouble(out double yd) && double.IsFinite(yd))
                                origYaw = Math.Clamp(yd, -85.0, 85.0);
                            if (!returnPitchDeg.HasValue && st.TryGetProperty("pitch", out JsonElement pEl) && pEl.TryGetDouble(out double pd) && double.IsFinite(pd))
                                origPitch = Math.Clamp(pd, MuseHeadController.MinGesturePitchDeg, 80.0);
                        }
                    }
                    catch
                    {
                    }
                }
            }
            catch
            {
            }
        }

        // Balayage lent et contrôlé : autorise jusqu'à MinScanPitchDeg (24°, limite matérielle table)
        // avec défaut à 26° pour voir les murs et meubles à l'horizontale plutôt que le plafond.
        double scanPitch = Math.Round(
            Math.Clamp(requestedPitchDeg ?? MuseRoomMapStore.DefaultScanPitchDeg, MuseRoomMapStore.MinScanPitchDeg, 80.0),
            1);

        IReadOnlyList<double> canonicalYaws = MuseRoomMapStore.ScanYawAngles;
        IReadOnlyList<double> sweepYaws = reverseYaw ? canonicalYaws.Reverse().ToArray() : canonicalYaws;
        var tiles = new List<MuseRoomScanTile>(canonicalYaws.Count * 2);
        var tileMeta = new List<Dictionary<string, object?>>(canonicalYaws.Count * 2);
        var frontRefThumbs = new List<(double Yaw, byte[] Thumb)>(canonicalYaws.Count);
        int capturedCount = 0;

        try
        {
            foreach (double yaw in sweepYaws)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    await _head.SendPoseAsync(yaw, scanPitch, null, ct).ConfigureAwait(false);
                }
                catch
                {
                }
                await _roomScanDelay(650, ct).ConfigureAwait(false);

                foreach (string cam in new[] { "front", "back" })
                {
                    ct.ThrowIfCancellationRequested();
                    byte[]? jpg = null;
                    try
                    {
                        jpg = await _quickRoomFrameCapturer(cam, ct).ConfigureAwait(false);
                    }
                    catch
                    {
                    }

                    string label = MuseRoomMapStore.FormatTileLabel(cam, yaw, scanPitch);
                    tiles.Add(new MuseRoomScanTile(cam, yaw, scanPitch, label, jpg));
                    tileMeta.Add(new Dictionary<string, object?>
                    {
                        ["label"] = label,
                        ["camera"] = cam,
                        ["yaw"] = yaw,
                        ["pitch"] = scanPitch,
                        ["ok"] = jpg is { Length: > 0 },
                    });

                    if (jpg is { Length: > 0 })
                    {
                        capturedCount++;
                        bool isPreferredRefPitch = Math.Abs(scanPitch - MuseRoomMapStore.DefaultScanPitchDeg) <= 6.0;
                        if (cam == "front" && (isPreferredRefPitch || _roomMaps.GetPendingReferenceThumb() is null))
                        {
                            byte[]? refThumb = MuseRoomMapStore.ComputeThumbnail32x24(jpg);
                            if (refThumb is not null)
                            {
                                if (isPreferredRefPitch)
                                {
                                    frontRefThumbs.Add((yaw, refThumb));
                                }
                                if (Math.Abs(yaw) < 1.0)
                                {
                                    _roomMaps.SetPendingReferenceThumb(refThumb);
                                }
                            }
                        }
                    }
                }
            }
        }
        finally
        {
            if (returnToOriginalPose)
            {
                double ry = Math.Round(origYaw, 1);
                double rp = Math.Round(origPitch, 1);
                try
                {
                    await _head.SendPoseAsync(ry, rp, null, CancellationToken.None).ConfigureAwait(false);
                    _head.GestureAnchorYawDeg = ry;
                    _head.GestureAnchorPitchDeg = rp;
                    DiagnosticLog?.Invoke(string.Create(CultureInfo.InvariantCulture, $"RoomScan: returned to pose yaw={ry:0.0}° pitch={rp:0.0}°"));
                }
                catch
                {
                }
            }
        }

        if (frontRefThumbs.Count >= 2)
        {
            _roomMaps.SetPendingYawThumbs(frontRefThumbs);
        }

        byte[] mosaic = MuseRoomMapStore.BuildMosaic3x2Jpeg(tiles, maxBytes, yawAngles: canonicalYaws);
        string? savedScanPath = _roomMaps.SaveLastScanJpeg(mosaic, scanPitch);
        return new MuseRoomScanCaptureResult(mosaic, scanPitch, savedScanPath, capturedCount, tileMeta);
    }

    private async Task<Dictionary<string, object?>> HandleRoomScanAsync(JsonElement paramsEl, CancellationToken ct)
    {
        if (IsSettingsOpenNow())
        {
            return HeadBlockedBySettings();
        }
        if (await IsInteractiveWebAppOpenAsync(ct).ConfigureAwait(false))
        {
            return HeadBlockedByWebApp();
        }

        double? reqPitch = null;
        if (paramsEl.ValueKind == JsonValueKind.Object && paramsEl.TryGetProperty("pitch", out JsonElement rpEl))
        {
            if (rpEl.ValueKind == JsonValueKind.Number && rpEl.TryGetDouble(out double rpd) && double.IsFinite(rpd))
                reqPitch = rpd;
        }

        MuseRoomScanCaptureResult? result = await CaptureRoomScanMosaicAsync(
            reqPitch,
            MuseRoomMapStore.MosaicTargetMaxBytes,
            ct).ConfigureAwait(false);
        if (result is null)
        {
            return HeadBlockedByWebApp();
        }

        byte[] fitted = FitJpegToControlBudget(result.MosaicJpeg, MuseRoomMapStore.MosaicTargetMaxBytes);
        byte[] spillSafe = EnsureMinimumJpegBytesForMuseSpillover(fitted);
        string captureId = Guid.NewGuid().ToString("N")[..12];

        var knownRooms = _roomMaps.ListRooms()
            .Select(r => new Dictionary<string, object?>
            {
                ["id"] = r.Id,
                ["name"] = r.Name,
                ["landmarks_count"] = r.Landmarks.Count,
            })
            .ToList();

        return Ok(new Dictionary<string, object?>
        {
            ["format"] = "jpeg-base64",
            ["data_base64"] = Convert.ToBase64String(spillSafe),
            ["bytes"] = spillSafe.Length,
            ["raw_bytes"] = result.MosaicJpeg.Length,
            ["saved_path"] = result.SavedPath,
            ["capture_id"] = captureId,
            ["captured_at_utc"] = DateTime.UtcNow.ToString("O"),
            ["pitch"] = result.PitchDeg,
            ["recommended_pitch_levels"] = MuseRoomMapStore.ScanPitchLevels,
            ["yaw_angles"] = MuseRoomMapStore.ScanYawAngles,
            ["captured_tiles"] = result.CapturedTiles,
            ["tiles"] = result.TileMetadata,
            ["known_rooms"] = knownRooms,
            ["dock_state"] = _dockDetector.StateLabel,
            ["hint"] = $"Mosaïque 5x2 capturée à pitch={result.PitchDeg:0}° (ligne 1 = AVANT -80°/-40°/0°/+40°/+80°, ligne 2 = ARRIÈRE). Pour une cartographie complète, enchaîne pitch=26 (horizon) puis pitch=45 (plafond/bureau), puis appelle room.save_map(room_name?, summary?, ceiling_pitch?, landmarks=[{{label, camera, yaw, pitch, description}}]). ceiling_pitch est un repère (pas une limite pour suivre quelqu'un debout). IMPORTANT : lis TOUJOURS le yaw exact sur le badge où l'objet est réellement visible dans la NOUVELLE image (ne recopie jamais d'anciens yaw si la base a tourné).",
        });
    }

    private Dictionary<string, object?> HandleRoomSaveMap(JsonElement paramsEl)
    {
        string? roomName = ReadString(paramsEl, "room_name") ?? ReadString(paramsEl, "name");
        string? roomId = ReadString(paramsEl, "room_id") ?? ReadString(paramsEl, "id");
        string? summary = ReadString(paramsEl, "summary") ?? ReadString(paramsEl, "description");
        double? ceilingPitch = ReadDouble(paramsEl, "ceiling_pitch");
        var landmarks = new List<MuseRoomLandmark>();

        if (paramsEl.ValueKind == JsonValueKind.Object
            && paramsEl.TryGetProperty("landmarks", out JsonElement lmEl)
            && lmEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in lmEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                string? label = ReadString(item, "label") ?? ReadString(item, "name");
                if (string.IsNullOrWhiteSpace(label)) continue;
                string camera = ReadString(item, "camera") ?? ReadString(item, "facing") ?? "front";
                double yaw = item.TryGetProperty("yaw", out JsonElement yEl) && yEl.TryGetDouble(out double yd) && double.IsFinite(yd) ? yd : 0.0;
                double pitch = item.TryGetProperty("pitch", out JsonElement pEl) && pEl.TryGetDouble(out double pd) && double.IsFinite(pd) ? pd : MuseHeadController.ActiveRestPitchDeg;
                string desc = ReadString(item, "description") ?? "";
                landmarks.Add(new MuseRoomLandmark
                {
                    Label = label,
                    Camera = camera,
                    Yaw = yaw,
                    Pitch = pitch,
                    Description = desc,
                });
            }
        }

        var (saved, matchedExisting) = _roomMaps.SaveRoom(roomName, landmarks, roomId: roomId, summary: summary, ceilingPitch: ceilingPitch);
        _dockDetector.MarkMapped();
        DiagnosticLog?.Invoke(
            $"RoomSaveMap: room='{saved.Name}' id={saved.Id} matchedExisting={matchedExisting} landmarks={saved.Landmarks.Count} summary={!string.IsNullOrWhiteSpace(saved.Summary)} ceilingPitch={saved.CeilingPitchDeg?.ToString("0.0", CultureInfo.InvariantCulture) ?? "none"} yawThumbs={saved.ReferenceYawThumbs?.Count ?? 0}");

        return Ok(new Dictionary<string, object?>
        {
            ["room_id"] = saved.Id,
            ["room_name"] = saved.Name,
            ["summary"] = saved.Summary,
            ["ceiling_pitch"] = saved.CeilingPitchDeg,
            ["matched_existing"] = matchedExisting,
            ["landmarks_count"] = saved.Landmarks.Count,
            ["dock_state"] = _dockDetector.StateLabel,
            ["message"] = matchedExisting
                ? $"Carte de la pièce « {saved.Name} » mise à jour ({saved.Landmarks.Count} repère(s))."
                : $"Nouvelle pièce « {saved.Name} » enregistrée ({saved.Landmarks.Count} repère(s)).",
        });
    }

    private async Task<Dictionary<string, object?>> HandleRoomSetCeilingAsync(JsonElement paramsEl, CancellationToken ct)
    {
        string? roomId = ReadString(paramsEl, "room_id") ?? ReadString(paramsEl, "id");
        double? pitch = ReadDouble(paramsEl, "pitch") ?? ReadDouble(paramsEl, "ceiling_pitch");

        if (!pitch.HasValue)
        {
            MuseHeadPoseState pose = await _head.TryPingPoseAsync(ct).ConfigureAwait(false);
            if (!pose.Connected)
            {
                return new Dictionary<string, object?>
                {
                    ["ok"] = false,
                    ["error"] = "Tête motorisée injoignable et aucun angle `pitch` fourni.",
                };
            }
            pitch = pose.Pitch;
        }

        MuseRoomEntry? updated = _roomMaps.SetCeilingPitch(pitch.Value, roomId);
        if (updated is null)
        {
            return new Dictionary<string, object?>
            {
                ["ok"] = false,
                ["error"] = "Aucune pièce active (ou room_id introuvable) dans rooms.json.",
            };
        }

        DiagnosticLog?.Invoke(
            string.Create(CultureInfo.InvariantCulture, $"RoomSetCeiling: room='{updated.Name}' id={updated.Id} ceilingPitch={updated.CeilingPitchDeg:0.0}°"));
        return Ok(new Dictionary<string, object?>
        {
            ["room_id"] = updated.Id,
            ["room_name"] = updated.Name,
            ["ceiling_pitch"] = updated.CeilingPitchDeg,
            ["note"] = "Repère de la pièce uniquement : ne bloque pas le suivi vertical d'une personne debout.",
            ["message"] = string.Create(
                CultureInfo.InvariantCulture,
                $"Angle du plafond mémorisé pour « {updated.Name} » : {updated.CeilingPitchDeg:0.#}° (repère, sans bloquer le regard vers quelqu'un debout)."),
        });
    }

    private Dictionary<string, object?> HandleHeadReflexes(JsonElement paramsEl)
    {
        if (paramsEl.ValueKind == JsonValueKind.Object
            && paramsEl.TryGetProperty("enabled", out JsonElement enEl))
        {
            if (enEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                return new Dictionary<string, object?> { ["ok"] = false, ["error"] = "enabled doit être un booléen (true/false)." };
            }
            _reflexSettings.SetEnabled(enEl.GetBoolean());
        }
        return Ok(new Dictionary<string, object?>
        {
            ["enabled"] = _reflexSettings.Enabled,
            ["cooldown_same_gesture_seconds"] = MuseReflexGate.SameGestureCooldown.TotalSeconds,
            ["agent_gesture_block_seconds"] = MuseReflexGate.AgentGestureBlock.TotalSeconds,
            ["excited_max_per_day"] = MuseReflexGate.MaxExcitedPerDay,
            ["message"] = _reflexSettings.Enabled
                ? "Réflexes de geste synchronisés à la voix activés (un geste sobre par réponse évidente, jamais pendant une webapp/les réglages)."
                : "Réflexes de geste désactivés : seuls tes appels explicites head.gesture bougeront la tête.",
        });
    }

    private Dictionary<string, object?> HandleThoughtSet(JsonElement paramsEl)
    {
        string? text = ReadString(paramsEl, "text") ?? ReadString(paramsEl, "message");
        string? type = ReadString(paramsEl, "type");
        double? expiresHours = ReadDouble(paramsEl, "expires_hours") ?? ReadDouble(paramsEl, "expires_after_hours");
        string? sourceEvent = ReadString(paramsEl, "source_event");
        var (ok, reason, thought) = _thoughts.Set(text, type, expiresHours, sourceEvent, DateTime.UtcNow);
        if (!ok || thought is null)
        {
            return new Dictionary<string, object?>
            {
                ["ok"] = false,
                ["error"] = reason == "same_type_as_last_thought"
                    ? "Pensée refusée : la dernière pensée en date avait déjà ce type (variété, anti-répétition). Choisis un autre angle ou attends."
                    : "Texte de pensée vide.",
                ["reason"] = reason,
            };
        }
        return Ok(new Dictionary<string, object?>
        {
            ["thought"] = ThoughtToDict(thought),
            ["message"] = "Pensée en attente enregistrée (icône affichée) : elle ne sera dite que si l'enfant touche la bulle ou te le demande.",
        });
    }

    private Dictionary<string, object?> HandleThoughtGet()
    {
        var thought = _thoughts.GetActive(DateTime.UtcNow);
        return Ok(new Dictionary<string, object?>
        {
            ["thought"] = thought is null ? null : ThoughtToDict(thought),
            ["message"] = thought is null
                ? "Aucune pensée en attente."
                : "Voici ta pensée en attente : dis-la à voix haute (1-2 phrases courtes), puis thought.clear(reason=\"said\").",
        });
    }

    private Dictionary<string, object?> HandleThoughtClear(JsonElement paramsEl)
    {
        string? reason = ReadString(paramsEl, "reason");
        bool said = string.Equals(reason, "said", StringComparison.OrdinalIgnoreCase);
        bool cleared = said
            ? _thoughts.Consume(DateTime.UtcNow, "said")
            : _thoughts.Clear(DateTime.UtcNow, reason);
        return Ok(new Dictionary<string, object?>
        {
            ["cleared"] = cleared,
            ["message"] = cleared ? "Pensée éteinte." : "Aucune pensée en attente à éteindre.",
        });
    }

    private Dictionary<string, object?> HandleThoughtJournal(JsonElement paramsEl)
    {
        double? daysRaw = ReadDouble(paramsEl, "days");
        int days = daysRaw is { } d && double.IsFinite(d) ? Math.Clamp((int)Math.Round(d), 1, 30) : 7;
        DateTime now = DateTime.UtcNow;
        var summary = _journal.Summary(days, now);
        var recent = _journal.Recent(days, now, 20).Select(e => new Dictionary<string, object?>
        {
            ["type"] = e.Type,
            ["at"] = e.AtUtc.ToString("o", CultureInfo.InvariantCulture),
            ["outcome"] = e.Outcome,
            ["count"] = Math.Max(1, e.Count),
        }).ToList();
        return Ok(new Dictionary<string, object?>
        {
            ["days"] = days,
            ["counts"] = summary["counts"],
            ["active_cooldowns"] = summary["active_cooldowns"],
            ["last_thought_type"] = _journal.LastThoughtType(now),
            ["recent"] = recent,
        });
    }

    private static Dictionary<string, object?> ThoughtToDict(MusePendingThought t) => new()
    {
        ["id"] = t.Id,
        ["type"] = t.Type,
        ["text"] = t.Text,
        ["created_at"] = t.CreatedUtc.ToString("o", CultureInfo.InvariantCulture),
        ["expires_at"] = t.ExpiresUtc.ToString("o", CultureInfo.InvariantCulture),
        ["source_event"] = t.SourceEvent,
    };

    /// <summary>
    /// Réflexe de geste natif synchronisé avec la réponse vocale (spec §3) : classifieur local
    /// conservateur, au plus un geste par réponse, garde webapp/réglages/balayage respectée,
    /// anti-double si l'agent a joué un geste juste avant. Appelé par le Form juste avant la TTS.
    /// </summary>
    internal async Task<bool> TryPlaySpeechReflexAsync(string? replyText, string? responseId, CancellationToken ct)
    {
        string? gestureName = MuseReflexClassifier.Classify(replyText);
        if (gestureName is null) return false;
        return await TryPlayReflexGestureAsync(gestureName, responseId, DateTime.UtcNow, ct).ConfigureAwait(false);
    }

    /// <summary>Micro-hochement `listening` espacé pendant que l'enfant parle (spec §3.2).</summary>
    internal async Task<bool> TryPlayListeningReflexAsync(DateTime utcNow, CancellationToken ct)
    {
        return await TryPlayReflexGestureAsync(MuseReflexClassifier.Listening, null, utcNow, ct).ConfigureAwait(false);
    }

    private async Task<bool> TryPlayReflexGestureAsync(string gestureName, string? responseId, DateTime utcNow, CancellationToken ct)
    {
        if (!_reflexSettings.Enabled)
        {
            DiagnosticLog?.Invoke($"Reflex skipped '{gestureName}': reflexes disabled");
            return false;
        }
        if (IsSettingsOpenNow()) return false;
        if (await IsInteractiveWebAppOpenAsync(ct).ConfigureAwait(false)) return false;
        if (_idlePresence?.IsCycleActive == true) return false;
        if (MuseFaceFramer.IsSpeakerLookActive || MuseFaceFramer.IsCameraFramingActive) return false;

        if (!_reflexGate.TryDecide(gestureName, responseId, _lastAgentGestureUtc, utcNow, out string reason))
        {
            DiagnosticLog?.Invoke($"Reflex denied '{gestureName}': {reason}");
            return false;
        }

        using var doc = JsonDocument.Parse($"{{\"gesture\":\"{gestureName}\"}}");
        var result = await HandleHeadGestureAsync(doc.RootElement, ct, fromReflex: true).ConfigureAwait(false);
        bool ok = result.TryGetValue("ok", out object? okObj) && okObj is true;
        if (ok)
        {
            _journal.RecordGestureAggregate("reflex." + gestureName, utcNow);
            DiagnosticLog?.Invoke($"Reflex played '{gestureName}'");
        }
        return ok;
    }

    /// <summary>
    /// Veille météo (spec §4.1) : contrôle léger au plus toutes les ~30 min, événement seulement
    /// sur changement, cooldown par épisode dans le journal. Sur événement et garde-fous OK :
    /// regard ~5 s vers le repère fenêtre de la pièce courante (sans parler) + pensée en attente.
    /// </summary>
    internal async Task<string?> PollWeatherOnceAsync(bool externalGuardsOk, CancellationToken ct)
    {
        DateTime now = DateTime.UtcNow;
        lock (_weatherWatchLock)
        {
            if (now < _nextWeatherCheckUtc) return null;
            _nextWeatherCheckUtc = now.AddMinutes(30);
        }
        MuseWeatherSnapshot? snapshot = await _weather.GetCurrentSnapshotAsync(ct).ConfigureAwait(false);
        if (snapshot is null) return null;
        return await ProcessWeatherSnapshotAsync(snapshot, externalGuardsOk, now, ct).ConfigureAwait(false);
    }

    internal async Task<string?> ProcessWeatherSnapshotAsync(MuseWeatherSnapshot current, bool externalGuardsOk, DateTime utcNow, CancellationToken ct)
    {
        MuseWeatherSnapshot? previous;
        lock (_weatherWatchLock)
        {
            EnsureWeatherStateLoadedLocked();
            previous = _lastWeatherSnapshot;
            _lastWeatherSnapshot = current;
            SaveWeatherStateLocked();
        }

        string? eventType = MuseWeatherChangeDetector.DetectChange(previous, current);
        if (eventType is null) return null;
        if (_journal.IsCoolingDown(eventType, utcNow))
        {
            DiagnosticLog?.Invoke($"Weather event '{eventType}' skipped: episode cooldown");
            return null;
        }

        bool gazeDone = false;
        if (externalGuardsOk
            && !IsSettingsOpenNow()
            && !await IsInteractiveWebAppOpenAsync(ct).ConfigureAwait(false)
            && _idlePresence?.IsCycleActive != true
            && !MuseFaceFramer.IsSpeakerLookActive)
        {
            gazeDone = await GazeAtWindowAsync(ct).ConfigureAwait(false);
        }

        var (thoughtOk, _, _) = _thoughts.Set(
            MuseWeatherChangeDetector.ThoughtTextFor(eventType), eventType, 2.0, eventType, utcNow);
        _journal.Record(eventType, gazeDone ? "look" : "shown", utcNow,
            utcNow + MuseWeatherChangeDetector.EpisodeCooldown);
        DiagnosticLog?.Invoke($"Weather event '{eventType}': gaze={gazeDone} thought={thoughtOk}");
        return (gazeDone || thoughtOk) ? eventType : null;
    }

    /// <summary>Regard discret (~5 s) vers le repère fenêtre de la pièce courante, puis retour à la pose précédente. Sans photo.</summary>
    private async Task<bool> GazeAtWindowAsync(CancellationToken ct)
    {
        var match = _roomMaps.FindLandmark("Fenêtre");
        if (match is null) return false;
        var (_, lm) = match.Value;
        if (string.Equals(lm.Camera, "back", StringComparison.OrdinalIgnoreCase)) return false;
        double rawTargetYaw = lm.Yaw + _roomMaps.CurrentYawOffsetDeg;
        if (rawTargetYaw < -105.0 || rawTargetYaw > 105.0) return false;
        double targetYaw = Math.Round(Math.Clamp(rawTargetYaw, -85.0, 85.0), 1);
        double targetPitch = Math.Round(Math.Clamp(lm.Pitch, MuseHeadController.MinPitchDeg, 80.0), 1);

        double prevYaw = _head.GestureAnchorYawDeg;
        double prevPitch = _head.GestureAnchorPitchDeg;
        var res = await _head.SendPoseAsync(targetYaw, targetPitch, null, ct).ConfigureAwait(false);
        if (!res.Connected) return false;
        _head.GestureAnchorYawDeg = targetYaw;
        _head.GestureAnchorPitchDeg = targetPitch;
        try { await _roomScanDelay(5000, ct).ConfigureAwait(false); } catch (OperationCanceledException) { }
        var back = await _head.SendPoseAsync(prevYaw, prevPitch, null, ct).ConfigureAwait(false);
        if (back.Connected)
        {
            _head.GestureAnchorYawDeg = prevYaw;
            _head.GestureAnchorPitchDeg = prevPitch;
        }
        return true;
    }

    private void EnsureWeatherStateLoadedLocked()
    {
        if (_weatherStateLoaded) return;
        _weatherStateLoaded = true;
        try
        {
            if (!File.Exists(_weatherStatePath)) return;
            var opts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            _lastWeatherSnapshot = JsonSerializer.Deserialize<MuseWeatherSnapshot>(File.ReadAllText(_weatherStatePath), opts);
        }
        catch { }
    }

    private void SaveWeatherStateLocked()
    {
        try
        {
            string? dir = Path.GetDirectoryName(_weatherStatePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string tmp = _weatherStatePath + ".tmp";
            string payload = _lastWeatherSnapshot is null ? "{}" : JsonSerializer.Serialize(_lastWeatherSnapshot);
            File.WriteAllText(tmp, payload, new UTF8Encoding(false));
            File.Move(tmp, _weatherStatePath, overwrite: true);
        }
        catch { }
    }

    private Dictionary<string, object?> HandleHeadIdleScan(JsonElement paramsEl)
    {
        MuseIdlePresenceService? svc = _idlePresence;
        if (svc is null)
        {
            return new Dictionary<string, object?>
            {
                ["ok"] = false,
                ["error"] = "Service head.idle_scan non initialisé.",
            };
        }

        bool hasArgs = paramsEl.ValueKind == JsonValueKind.Object
            && (paramsEl.TryGetProperty("enabled", out _)
                || paramsEl.TryGetProperty("after_minutes", out _)
                || paramsEl.TryGetProperty("interval_minutes", out _)
                || paramsEl.TryGetProperty("quiet_hours", out _));

        IdlePresenceStatusSnapshot snap;
        if (!hasArgs)
        {
            snap = svc.GetSnapshot();
        }
        else
        {
            bool? enabled = null;
            double? afterMinutes = null;
            double? intervalMinutes = null;
            string? quietHours = null;

            if (paramsEl.TryGetProperty("enabled", out JsonElement enEl))
            {
                if (enEl.ValueKind is JsonValueKind.True or JsonValueKind.False) enabled = enEl.GetBoolean();
                else return new Dictionary<string, object?> { ["ok"] = false, ["error"] = "enabled doit être un booléen (true/false)." };
            }
            if (paramsEl.TryGetProperty("after_minutes", out JsonElement amEl))
            {
                if (amEl.ValueKind == JsonValueKind.Number && amEl.TryGetDouble(out double am) && double.IsFinite(am)
                    && am >= IdlePresenceConfig.MinAfterMinutes && am <= IdlePresenceConfig.MaxAfterMinutes)
                {
                    afterMinutes = am;
                }
                else
                {
                    return new Dictionary<string, object?>
                    {
                        ["ok"] = false,
                        ["error"] = $"after_minutes invalide (attendu entre {IdlePresenceConfig.MinAfterMinutes} et {IdlePresenceConfig.MaxAfterMinutes}).",
                    };
                }
            }
            if (paramsEl.TryGetProperty("interval_minutes", out JsonElement imEl))
            {
                if (imEl.ValueKind == JsonValueKind.Number && imEl.TryGetDouble(out double im) && double.IsFinite(im)
                    && im >= IdlePresenceConfig.MinIntervalMinutes && im <= IdlePresenceConfig.MaxIntervalMinutes)
                {
                    intervalMinutes = im;
                }
                else
                {
                    return new Dictionary<string, object?>
                    {
                        ["ok"] = false,
                        ["error"] = $"interval_minutes invalide (attendu entre {IdlePresenceConfig.MinIntervalMinutes} et {IdlePresenceConfig.MaxIntervalMinutes}).",
                    };
                }
            }
            if (paramsEl.TryGetProperty("quiet_hours", out JsonElement qhEl))
            {
                if (qhEl.ValueKind == JsonValueKind.String)
                {
                    string rawQh = qhEl.GetString() ?? "";
                    if (!IdlePresenceMachine.TryParseQuietHours(rawQh, out _, out _))
                    {
                        return new Dictionary<string, object?>
                        {
                            ["ok"] = false,
                            ["error"] = "quiet_hours invalide (format attendu \"HH:mm-HH:mm\", ex. \"21:00-07:00\", ou \"\").",
                        };
                    }
                    quietHours = rawQh.Trim();
                }
                else
                {
                    return new Dictionary<string, object?>
                    {
                        ["ok"] = false,
                        ["error"] = "quiet_hours doit être une chaîne (ex. \"21:00-07:00\" ou \"\").",
                    };
                }
            }

            snap = svc.UpdateConfig(enabled, afterMinutes, intervalMinutes, quietHours);
        }

        return Ok(new Dictionary<string, object?>
        {
            ["enabled"] = snap.Enabled,
            ["after_minutes"] = snap.AfterMinutes,
            ["interval_minutes"] = snap.IntervalMinutes,
            ["quiet_hours"] = snap.QuietHours,
            ["state"] = snap.State,
            ["last_cycle_at"] = snap.LastCycleAtUtc?.ToString("O"),
            ["last_face_at"] = snap.LastFaceAtUtc?.ToString("O"),
            ["last_face_yaw"] = snap.LastFaceYaw,
        });
    }

    private async Task<Dictionary<string, object?>> HandleRoomLookAtAsync(JsonElement paramsEl, CancellationToken ct)
    {
        if (IsSettingsOpenNow())
        {
            return HeadBlockedBySettings();
        }
        if (await IsInteractiveWebAppOpenAsync(ct).ConfigureAwait(false))
        {
            return HeadBlockedByWebApp();
        }

        _idlePresence?.CancelActiveCycle("room.look_at", returnToRestIfDisabled: false);
        string query = ReadString(paramsEl, "landmark")
            ?? ReadString(paramsEl, "target")
            ?? ReadString(paramsEl, "name")
            ?? "";
        if (query.Length == 0)
        {
            return new Dictionary<string, object?>
            {
                ["ok"] = false,
                ["error"] = "Spécifie le repère à regarder (paramètre 'landmark').",
            };
        }

        var match = _roomMaps.FindLandmark(query);
        if (match is null)
        {
            MuseRoomEntry? cur = _roomMaps.GetCurrentRoom();
            string known = cur is { Landmarks.Count: > 0 }
                ? string.Join(", ", cur.Landmarks.Select(l => l.Label))
                : "aucun";
            DiagnosticLog?.Invoke($"RoomLookAt: NOT_FOUND query='{query}' room='{cur?.Name}' known=[{known}]");
            return Ok(new Dictionary<string, object?>
            {
                ["found"] = false,
                ["query"] = query,
                ["known_landmarks"] = cur?.Landmarks.Select(l => l.Label).ToList() ?? new List<string>(),
                ["message"] = $"Repère « {query} » inconnu dans la carte actuelle. Repères connus : {known}.",
            });
        }

        var (room, lm) = match.Value;
        bool isBehind = string.Equals(lm.Camera, "back", StringComparison.OrdinalIgnoreCase);
        if (isBehind)
        {
            MuseFaceFramer.CancelActiveSpeakerLook();
            DiagnosticLog?.Invoke($"RoomLookAt: BEHIND query='{query}' landmark='{lm.Label}' cam={lm.Camera} yaw={lm.Yaw:0}° pitch={lm.Pitch:0}°");
            return Ok(new Dictionary<string, object?>
            {
                ["found"] = true,
                ["behind"] = true,
                ["room_name"] = room.Name,
                ["landmark"] = lm.Label,
                ["camera"] = lm.Camera,
                ["yaw"] = lm.Yaw,
                ["pitch"] = lm.Pitch,
                ["description"] = lm.Description,
                ["message"] = $"« {lm.Label} » se trouve derrière moi (caméra arrière, hors portée de mon cou). Je peux en parler mais pas me retourner complètement.",
            });
        }

        MuseFaceFramer.CancelActiveSpeakerLook();
        double yawOffset = _roomMaps.CurrentYawOffsetDeg;
        double rawTargetYaw = lm.Yaw + yawOffset;
        if (rawTargetYaw < -105.0 || rawTargetYaw > 105.0)
        {
            DiagnosticLog?.Invoke(string.Create(
                CultureInfo.InvariantCulture,
                $"RoomLookAt: OUT_OF_RANGE query='{query}' landmark='{lm.Label}' baseYaw={lm.Yaw:0}° offset={yawOffset:+0.0;-0.0;0.0}° rawTarget={rawTargetYaw:0}°"));
            return Ok(new Dictionary<string, object?>
            {
                ["found"] = true,
                ["behind"] = true,
                ["out_of_range"] = true,
                ["room_name"] = room.Name,
                ["landmark"] = lm.Label,
                ["camera"] = lm.Camera,
                ["yaw"] = Math.Round(rawTargetYaw, 1),
                ["yaw_offset"] = yawOffset,
                ["pitch"] = Math.Round(lm.Pitch, 1),
                ["description"] = lm.Description,
                ["message"] = string.Create(
                    CultureInfo.InvariantCulture,
                    $"Avec le décalage actuel de la base ({yawOffset:+0.0;-0.0;0.0}°), « {lm.Label} » se retrouve hors de ma portée moteur ({rawTargetYaw:0}°)."),
            });
        }

        double targetYaw = Math.Round(Math.Clamp(rawTargetYaw, -85.0, 85.0), 1);
        double targetPitch = Math.Round(Math.Clamp(lm.Pitch, MuseHeadController.MinPitchDeg, 80.0), 1);
        MuseHeadCommandResult headRes = await _head.SendPoseAsync(targetYaw, targetPitch, null, ct).ConfigureAwait(false);
        if (headRes.Connected)
        {
            _head.GestureAnchorYawDeg = targetYaw;
            _head.GestureAnchorPitchDeg = targetPitch;
        }

        // Vérification visuelle naturelle post-mouvement (1 photo rapide avant, 0 token IA) :
        // si la base a été décalée doucement sur le bureau, calcule Δyaw et ajuste directement la tête !
        // Si le recalage local 32×24 échoue (ou return_photo=true), on joint directement la photo capturée
        // à Muse (boucle visuelle fermée en repli, 0 token IA tant que le local matche !).
        bool forceReturnPhoto = ReadBool(paramsEl, "return_photo") ?? false;
        double initialTargetYaw = targetYaw;
        double oldOffset = yawOffset;
        double? visualDelta = null;
        double? matchedScanYaw = null;
        double? visualMatchScore = null;
        double? visualRawMae = null;
        string visualDiag = "skipped";
        bool visualAdjusted = false;
        bool localStripConfirmed = false;
        byte[]? checkJpeg = null;
        if (headRes.Connected && (room.ReferenceYawThumbs is { Count: >= 2 } || forceReturnPhoto))
        {
            try
            {
                await _roomScanDelay(500, ct).ConfigureAwait(false);
                checkJpeg = await _quickRoomFrameCapturer("front", ct).ConfigureAwait(false);
                _roomMaps.SaveDebugJpeg("last-look-check.jpg", checkJpeg);
                byte[]? checkThumb = MuseRoomMapStore.ComputeThumbnail32x24(checkJpeg);
                if (checkThumb is null)
                {
                    visualDiag = "capture_failed";
                }
                else if (room.ReferenceYawThumbs is not { Count: >= 2 })
                {
                    visualDiag = "no_strip_thumbs";
                }
                else
                {
                    double expectedScanYaw = targetYaw - yawOffset;
                    var (ev, _) = _roomMaps.EvaluateYawInCurrentRoomStrip(
                        checkThumb,
                        maxZeroMeanMae: MuseRoomMapStore.DefaultStripMaxZeroMeanMae,
                        maxRawMae: MuseRoomMapStore.DefaultStripMaxRawMae,
                        maxSearchYawDeg: 50.0,
                        searchCenterYawDeg: expectedScanYaw);
                    matchedScanYaw = ev.BestScanYawDeg;
                    visualMatchScore = Math.Round(ev.BestZeroMeanMae, 2);
                    visualRawMae = Math.Round(ev.BestRawMae, 2);
                    if (!ev.Matched)
                    {
                        visualDiag = string.Create(
                            CultureInfo.InvariantCulture,
                            $"no_strip_match(bestYaw={ev.BestScanYawDeg:+0.0;-0.0;0.0}° dy={ev.BestShiftY} ncc={ev.BestNcc:F2}/{MuseRoomMapStore.DefaultStripMinNcc:F2} gncc={ev.BestGradNcc:F2}/{MuseRoomMapStore.DefaultStripMinGradNcc:F2} uniq={ev.Uniqueness:F2}/{MuseRoomMapStore.DefaultStripMinUniqueness:F2} zmae={ev.BestZeroMeanMae:F1}/{MuseRoomMapStore.DefaultStripMaxZeroMeanMae:F0} raw={ev.BestRawMae:F1}/{MuseRoomMapStore.DefaultStripMaxRawMae:F0})");
                    }
                    else
                    {
                        localStripConfirmed = true;
                        // La tête était à `targetYaw`, mais voit la scène enregistrée à `ev.BestScanYawDeg`.
                        // Le décalage global de la base vaut donc `newOffset = targetYaw - ev.BestScanYawDeg`.
                        double newOffset = Math.Round(Math.Clamp(targetYaw - ev.BestScanYawDeg, -85.0, 85.0), 1);
                        double delta = newOffset - yawOffset;
                        visualDelta = Math.Round(delta, 1);
                        if (Math.Abs(delta) >= 6.0 && Math.Abs(delta) <= 55.0)
                        {
                            _roomMaps.SetCurrentYawOffset(newOffset);
                            yawOffset = newOffset;
                            double correctedRawYaw = lm.Yaw + newOffset;
                            if (correctedRawYaw < -85.0 || correctedRawYaw > 85.0)
                            {
                                DiagnosticLog?.Invoke(string.Create(
                                    CultureInfo.InvariantCulture,
                                    $"RoomLookAt: ADJUST_OOR query='{query}' landmark='{lm.Label}' initYaw={initialTargetYaw:0}° seenYaw={ev.BestScanYawDeg:0}° zmae={ev.BestZeroMeanMae:F1} raw={ev.BestRawMae:F1} oldOff={oldOffset:+0.0;-0.0;0.0}° newOff={newOffset:+0.0;-0.0;0.0}° delta={delta:+0.0;-0.0;0.0}° corrYaw={correctedRawYaw:0}°"));
                                return Ok(new Dictionary<string, object?>
                                {
                                    ["found"] = true,
                                    ["behind"] = true,
                                    ["out_of_range"] = true,
                                    ["visual_adjusted"] = true,
                                    ["room_name"] = room.Name,
                                    ["landmark"] = lm.Label,
                                    ["yaw"] = Math.Round(correctedRawYaw, 1),
                                    ["yaw_offset"] = yawOffset,
                                    ["match_score"] = visualMatchScore,
                                    ["message"] = string.Create(
                                        CultureInfo.InvariantCulture,
                                        $"J'ai détecté que ma base a été décalée ({yawOffset:+0.0;-0.0;0.0}°) : « {lm.Label} » se retrouve maintenant hors de ma portée moteur ({correctedRawYaw:0}°)."),
                                });
                            }

                            targetYaw = Math.Round(correctedRawYaw, 1);
                            MuseHeadCommandResult corrRes = await _head.SendPoseAsync(targetYaw, targetPitch, null, ct).ConfigureAwait(false);
                            if (corrRes.Connected)
                            {
                                _head.GestureAnchorYawDeg = targetYaw;
                                _head.GestureAnchorPitchDeg = targetPitch;
                                visualAdjusted = true;
                                visualDiag = "adjusted";
                            }
                            else
                            {
                                visualDiag = $"adjust_head_failed({corrRes.ReplyOrReason})";
                            }
                        }
                        else
                        {
                            visualDiag = string.Create(CultureInfo.InvariantCulture, $"within_deadzone(delta={delta:+0.0;-0.0;0.0}°)");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                visualDiag = $"error({ex.Message})";
            }
        }
        else if (!headRes.Connected)
        {
            visualDiag = "head_offline";
        }
        else
        {
            visualDiag = "no_strip_thumbs";
        }

        bool attachFallbackPhoto = checkJpeg is { Length: > 0 } && (forceReturnPhoto || !localStripConfirmed);
        DiagnosticLog?.Invoke(string.Create(
            CultureInfo.InvariantCulture,
            $"RoomLookAt: query='{query}' landmark='{lm.Label}' baseYaw={lm.Yaw:0}° initYaw={initialTargetYaw:0}° finalYaw={targetYaw:0}° pitch={targetPitch:0}° oldOff={oldOffset:+0.0;-0.0;0.0}° newOff={yawOffset:+0.0;-0.0;0.0}° seenYaw={(matchedScanYaw.HasValue ? matchedScanYaw.Value.ToString("0.0", CultureInfo.InvariantCulture) : "?")}° zmae={(visualMatchScore.HasValue ? visualMatchScore.Value.ToString("F1", CultureInfo.InvariantCulture) : "?")} raw={(visualRawMae.HasValue ? visualRawMae.Value.ToString("F1", CultureInfo.InvariantCulture) : "?")} delta={(visualDelta.HasValue ? visualDelta.Value.ToString("+0.0;-0.0;0.0", CultureInfo.InvariantCulture) : "?")}° adjusted={visualAdjusted} fallbackPhoto={attachFallbackPhoto} diag={visualDiag}"));

        string? fallbackCaptureId = attachFallbackPhoto ? Guid.NewGuid().ToString("N")[..12] : null;
        string lookMsg = visualAdjusted
            ? string.Create(CultureInfo.InvariantCulture, $"Tête tournée puis réajustée vers « {lm.Label} » (yaw={targetYaw:0}°, décalage détecté={yawOffset:+0.0;-0.0;0.0}°, pitch={targetPitch:0}°).")
            : attachFallbackPhoto
                ? string.Create(CultureInfo.InvariantCulture, $"Tête tournée vers « {lm.Label} » (yaw={targetYaw:0}°, pitch={targetPitch:0}°), recalage local incertain : photo jointe (capture_id={fallbackCaptureId}) — lis l'image et ajuste avec head.move si le repère est décalé ou absent.")
                : string.Create(CultureInfo.InvariantCulture, $"Tête tournée vers « {lm.Label} » (yaw={targetYaw:0}°, décalage={yawOffset:+0.0;-0.0;0.0}°, pitch={targetPitch:0}°).");

        var lookPayload = new Dictionary<string, object?>
        {
            ["found"] = true,
            ["behind"] = false,
            ["room_name"] = room.Name,
            ["landmark"] = lm.Label,
            ["camera"] = lm.Camera,
            ["yaw"] = targetYaw,
            ["base_yaw"] = lm.Yaw,
            ["yaw_offset"] = yawOffset,
            ["visual_adjusted"] = visualAdjusted,
            ["visual_fallback"] = attachFallbackPhoto,
            ["match_score"] = visualMatchScore,
            ["pitch"] = targetPitch,
            ["description"] = lm.Description,
            ["head_connected"] = headRes.Connected,
            ["message"] = lookMsg,
        };
        if (attachFallbackPhoto && checkJpeg is { Length: > 0 })
        {
            byte[] fitted = FitJpegToControlBudget(checkJpeg, MaxCameraJpegBytes);
            byte[] spillSafe = EnsureMinimumJpegBytesForMuseSpillover(fitted);
            lookPayload["capture_id"] = fallbackCaptureId;
            lookPayload["hint"] = string.Create(
                CultureInfo.InvariantCulture,
                $"Photo de vérification prise à yaw={targetYaw:0}°, pitch={targetPitch:0}° (capture_id={fallbackCaptureId}, NE l'affiche PAS avec ui.show_image). Vérifie visuellement si « {lm.Label} » est bien cadré. Si l'objet est absent ou décalé sur un bord (rappel : +yaw = gauche du robot, -yaw = droite ; pitch de head.move = relatif à +45°, ex. -20 pour baisser à 25°), ajuste silencieusement avec head.move(...) puis vérifie si nécessaire. Si le repère a changé d'angle dans la pièce, mets à jour rooms.json avec room.save_map.");
            lookPayload["format"] = "jpeg-base64";
            lookPayload["bytes"] = spillSafe.Length;
            lookPayload["data_base64"] = Convert.ToBase64String(spillSafe);
        }
        return Ok(lookPayload);
    }

    private async Task<Dictionary<string, object?>> HandleRoomRecenterAsync(CancellationToken ct)
    {
        if (IsSettingsOpenNow())
        {
            return HeadBlockedBySettings();
        }
        if (await IsInteractiveWebAppOpenAsync(ct).ConfigureAwait(false))
        {
            return HeadBlockedByWebApp();
        }

        var (checkedOk, matched, room, diff, yawOffset) = await CheckRoomReferenceAsync(ct).ConfigureAwait(false);
        DiagnosticLog?.Invoke($"RoomRecenter: checked={checkedOk} matched={matched} room='{room?.Name}' score={diff:F1} yawOffset={yawOffset:+0.0;-0.0;0.0}°");
        if (!checkedOk)
        {
            return Ok(new Dictionary<string, object?>
            {
                ["matched"] = false,
                ["message"] = "Impossible de capturer une image de référence pour recalibrer l'orientation.",
            });
        }
        if (!matched || room is null)
        {
            return Ok(new Dictionary<string, object?>
            {
                ["matched"] = false,
                ["yaw_offset"] = 0.0,
                ["message"] = "Orientation non reconnue dans les cartes existantes : lance `room.scan(pitch=26)` puis `room.scan(pitch=45)` pour mettre à jour la pièce.",
            });
        }

        return Ok(new Dictionary<string, object?>
        {
            ["matched"] = true,
            ["room_name"] = room.Name,
            ["room_id"] = room.Id,
            ["yaw_offset"] = yawOffset,
            ["score"] = diff,
            ["dock_state"] = _dockDetector.StateLabel,
            ["message"] = string.Create(
                CultureInfo.InvariantCulture,
                $"Position recalibrée dans « {room.Name} » : décalage base {yawOffset:+0.0;-0.0;0.0}° (score={diff:F1})."),
        });
    }

    private Dictionary<string, object?> HandleRoomList()
    {
        var rooms = _roomMaps.ListRooms()
            .Select(r => new Dictionary<string, object?>
            {
                ["id"] = r.Id,
                ["name"] = r.Name,
                ["summary"] = r.Summary,
                ["ceiling_pitch"] = r.CeilingPitchDeg,
                ["updated_utc"] = r.UpdatedUtc.ToString("O"),
                ["has_reference_thumb"] = !string.IsNullOrWhiteSpace(r.ReferenceThumbBase64),
                ["landmarks"] = r.Landmarks.Select(l => new Dictionary<string, object?>
                {
                    ["label"] = l.Label,
                    ["camera"] = l.Camera,
                    ["yaw"] = l.Yaw,
                    ["pitch"] = l.Pitch,
                    ["description"] = l.Description,
                }).ToList(),
            })
            .ToList();
        MuseRoomEntry? cur = _roomMaps.GetCurrentRoom();
        return Ok(new Dictionary<string, object?>
        {
            ["current_room_id"] = cur?.Id,
            ["current_room_name"] = cur?.Name,
            ["current_room_summary"] = cur?.Summary,
            ["current_room_ceiling_pitch"] = cur?.CeilingPitchDeg,
            ["dock_state"] = _dockDetector.StateLabel,
            ["rooms"] = rooms,
        });
    }

    private async Task<Dictionary<string, object?>> HandleHeadLookAtFaceAsync(CancellationToken ct)
    {
        if (IsSettingsOpenNow())
        {
            return HeadBlockedBySettings();
        }
        if (await IsInteractiveWebAppOpenAsync(ct).ConfigureAwait(false))
        {
            return HeadBlockedByWebApp();
        }

        _idlePresence?.CancelActiveCycle("head.look_at_face", returnToRestIfDisabled: false);
        MuseSpeakerLookResult? res = await _speakerLookRunner(ct).ConfigureAwait(false);
        if (res is { FoundFace: true, FaceJpegBytes.Length: > 0 })
        {
            SpeakerFaceCaptured?.Invoke(res.FaceJpegBytes);
        }

        bool found = res?.FoundFace ?? false;
        bool connected = res?.HeadConnected ?? false;
        double yaw = res?.Yaw ?? _head.GestureAnchorYawDeg;
        double pitch = res?.Pitch ?? _head.GestureAnchorPitchDeg;
        return Ok(new Dictionary<string, object?>
        {
            ["found_face"] = found,
            ["head_connected"] = connected,
            ["yaw"] = Math.Round(yaw, 1),
            ["pitch"] = Math.Round(pitch, 1),
            ["note"] = "Tête orientée vers le visage sans prendre, sauvegarder ni afficher de photo (n'appelle PAS camera.capture ni ui.show_image).",
        });
    }

    private static Dictionary<string, object?> Ok(Dictionary<string, object?> payload) => new()
    {
        ["ok"] = true,
        ["payload"] = payload,
    };

    private static string? ReadString(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out JsonElement el))
        {
            return null;
        }
        return el.ValueKind == JsonValueKind.String ? el.GetString()?.Trim() : null;
    }

    private static int? ReadInt(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out JsonElement el))
        {
            return null;
        }
        if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out double d) && double.IsFinite(d))
        {
            return (int)Math.Round(d);
        }
        if (el.ValueKind == JsonValueKind.String
            && double.TryParse(el.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double ds)
            && double.IsFinite(ds))
        {
            return (int)Math.Round(ds);
        }
        return null;
    }

    private static bool? ReadBool(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out JsonElement el))
        {
            return null;
        }
        if (el.ValueKind == JsonValueKind.True) return true;
        if (el.ValueKind == JsonValueKind.False) return false;
        if (el.ValueKind == JsonValueKind.String && bool.TryParse(el.GetString(), out bool b)) return b;
        return null;
    }
}
