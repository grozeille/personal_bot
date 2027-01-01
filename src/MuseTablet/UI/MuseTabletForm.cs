using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Channels;
using System.Windows.Forms;
using Microsoft.Win32;
using MuseTablet.Muse;
using SkiaSharp.Views.Desktop;

namespace MuseTablet.UI;

internal sealed class MuseTabletForm : Form
{
    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint esFlags);

    private const uint EsContinuous = 0x80000000;
    private const uint EsDisplayRequired = 0x00000002;
    private const uint EsSystemRequired = 0x00000001;

    private readonly MuseCredentialStore _store;
    private readonly MuseVoiceHistoryStore _voiceHistory;
    private readonly MusePetStore _petStore;
    private readonly MuseUpdater _updater;
    private readonly MuseApiClient _api = new();
    private readonly MuseAvatarSync _avatarSync;
    private readonly MuseCanvasRenderer _renderer = new();
    private readonly MuseTabletSensors _sensors = new();
    private readonly MuseSpeaker _speaker = new();
    private readonly MuseVoiceNoteClient _ttsPlayer = new();
    private readonly SKControl _canvas;
    private readonly MuseWebAppOverlay _webAppOverlay;
    private readonly MuseFaceTracker _faceTracker;
    private long _activeFacePushGen = -1;
    private readonly System.Windows.Forms.Timer _frameTimer;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly string? _requestedVmId;
    private readonly string? _sideChatSessionId;
    private readonly string _displayName;
    private readonly bool _wakeWordEnabled;
    private readonly float _wakeThreshold;

    private readonly Channel<MuseAssistantReply> _ttsQueue = Channel.CreateBounded<MuseAssistantReply>(new BoundedChannelOptions(16)
    {
        SingleReader = true,
        SingleWriter = false,
        FullMode = BoundedChannelFullMode.DropOldest,
    });
    private readonly CancellationTokenSource _appCts = new();

    private MuseLiveLink? _liveLink;
    private MuseWakeWordListener? _wakeListener;
    private Task? _ttsWorkerTask;
    private double _prevSec;
    private volatile bool _recording;
    private volatile bool _isFollowUpListening;
    private volatile bool _isThinkingListening;
    private volatile bool _lastSentWasFollowUp;
    private volatile bool _heardSpeechInRecording;
    private volatile bool _speaking;
    private volatile bool _agentBusy;
    private volatile bool _faceDown;
    private volatile bool _stopConversationRequested;
    private long _silentStopUntilTicks;
    private long _lastWebAppTurnUtcTicks;

    private bool IsSilentStopActive() => DateTime.UtcNow.Ticks < Interlocked.Read(ref _silentStopUntilTicks);
    private void ArmSilentStop(double seconds = 5.0) => Interlocked.Exchange(ref _silentStopUntilTicks, DateTime.UtcNow.AddSeconds(seconds).Ticks);
    private void ClearSilentStop() => Interlocked.Exchange(ref _silentStopUntilTicks, 0L);
    private void MarkWebAppTurnActivity()
    {
        Interlocked.Exchange(ref _lastWebAppTurnUtcTicks, DateTime.UtcNow.Ticks);
        _idlePresence?.NotifyActivity();
    }
    private DateTime GetLastWebAppTurnUtc()
    {
        long ticks = Interlocked.Read(ref _lastWebAppTurnUtcTicks);
        return ticks > 0 ? new DateTime(ticks, DateTimeKind.Utc) : DateTime.MinValue;
    }

    internal static bool ShouldPreserveSpeechOnSilentStop(
        bool webAppOpen,
        DateTime lastWebAppTurnUtc,
        DateTime nowUtc,
        bool isSpeaking,
        bool isTtsReplyInFlight,
        int deferredReplyCount,
        double recentWindowSeconds = 15.0)
    {
        if (!webAppOpen) return false;
        if (isSpeaking || isTtsReplyInFlight || deferredReplyCount > 0) return true;
        return lastWebAppTurnUtc != DateTime.MinValue
            && (nowUtc - lastWebAppTurnUtc).TotalSeconds < recentWindowSeconds;
    }
    private int _reinitInProgress;
    private DateTime _lastToolExpressionUtc = DateTime.MinValue;
    private DateTime _lastToolProutUtc = DateTime.MinValue;
    private DateTime _lastAgentActivityUtc = DateTime.MinValue;
    private CancellationTokenSource? _recordCts;
    private CancellationTokenSource? _playbackCts;
    private TaskCompletionSource? _finishRecordingTcs;
    private Point _downPoint;
    private int _panelScrollColumn = -1;
    private bool _panelScrolling;
    private DateTime _lastDeviceListRefreshUtc = DateTime.MinValue;
    private Point _lastDragPoint;
    private double _dragPathLen;
    private int _dragLastDirX;
    private int _dragLastDirY;
    private int _dragDirChanges;
    private bool _tickleTriggeredThisDrag;
    private DateTime _downAt;
    private bool _pointerDown;
    private DateTime _lastQuitTap = DateTime.MinValue;
    private DateTime _lastPowerPollUtc = DateTime.MinValue;
    private DateTime _lastUpdateCheckUtc = DateTime.MinValue;
    private DateTime _lastRoutineCheckUtc = DateTime.MinValue;
    private int _routineInProgress;
    private DateTime _lastEventRoutinePollUtc = DateTime.MinValue;
    private bool _headSleepSent; // dernier mode sommeil signalé au serveur de tête (synchro visage <-> cou)
    private readonly object _speakerFaceLock = new();
    private byte[]? _pendingSpeakerFaceJpeg;
    private DateTime _pendingSpeakerFaceUtc = DateTime.MinValue;
    private static readonly TimeSpan PendingSpeakerFaceTtl = TimeSpan.FromMinutes(3);
    private int _eventRoutinePollInProgress;
    private string? _youtubeCandidateVideoKey;
    private DateTime _youtubeCandidateFirstSeenUtc;
    private bool _inboxOfferedThisSession;
    private DateTime _lastColoringPrintTapUtc = DateTime.MinValue;
    private int _lastOverlayImageBytesLen;
    private DateTime? _storyAutoPauseDeadlineUtc;
    private bool _awaitingStoryContinueAnswer;
    private readonly MuseSpotifyConversationDucking _spotifyDucking = new();
    private readonly MuseSingController _singController = new();
    private readonly MuseLyricsStore _lyricsStore;
    private readonly MuseLoopbackEnergyMonitor _loopbackEnergy = new();
    private volatile MuseLyricsDocument? _activeSingLyrics;
    private volatile MuseMouthTrack? _activeMouthTrack;
    private int _singLyricsFetchInFlight;
    private bool _singHeadActive;
    private double _singHeadAnchorYaw;
    private double _singHeadAnchorPitch = MuseHeadController.ActiveRestPitchDeg;
    private DateTime _singHeadNextChunkUtc = DateTime.MinValue;
    private int _singHeadSendInFlight;
    private DateTime _lastSingClockLogUtc = DateTime.MinValue;
    private int _lastSingClockPosMs = -1;
    private bool _lastSingClockPlaying;
    private bool _lastSingClockLoading;
    private DateTime _lastSpotifyWarmupAnnouncementUtc = DateTime.MinValue;
    private volatile bool _ttsReplyInFlight;
    private DateTime _suppressFollowUpUntilUtc = DateTime.MinValue;
    private DateTime _handoffHoldUntilUtc = DateTime.MinValue;
    private DateTime _photoEnhancingUntilUtc = DateTime.MinValue;
    private DateTime _lastSettingsActivityUtc = DateTime.UtcNow;
    private DateTime _lastPinnedImageActivityUtc = DateTime.UtcNow;
    private DateTime _lastUnoActivityUtc = DateTime.UtcNow;
    internal static readonly TimeSpan StorySessionDuration = TimeSpan.FromMinutes(30);
    internal static readonly TimeSpan AppInactivityTimeout = TimeSpan.FromMinutes(10);
    internal static readonly TimeSpan SpotifyBackgroundKeepWarmTimeout = TimeSpan.FromHours(2);
    internal static readonly TimeSpan ExtendedInactivityTimeout = TimeSpan.FromMinutes(30);
    private int _updateCheckInProgress;
    private int _updateApplyInProgress;
    private readonly MuseDockDetector _dockDetector = new();
    private readonly MuseRoomMapStore _roomMapStore = new();
    private readonly MuseIdlePresenceService _idlePresence;
    private int _autoDockProbeInFlight;
    private int _roomScanPromptedForDock;
    private PowerLineStatus? _lastPowerLine;
    private bool _lowBatteryNotified;
    private bool _lowBatteryMuseNotified;
    private int _lowBatteryMuseAlertInProgress;
    internal const float LowBatteryMuseThreshold = 0.10f;
    internal const float LowBatteryMuseResetThreshold = 0.20f;
    private readonly object _deferredRepliesLock = new();
    private readonly List<(MuseAssistantReply Reply, DateTime QueuedUtc)> _deferredRepliesWhileRecording = new();
    private readonly HashSet<string> _voiceRepeatedMessageIds = new(StringComparer.Ordinal);
    private DateTime _voiceRepeatGuardUntilUtc = DateTime.MinValue;
    private readonly bool _autoTestPhoto;
    private readonly string? _previewEmotion;
    private int _autoTestPhotoFired;
    private int _conversationFaceLookDone;

    public MuseTabletForm(
        MuseCredentialStore store,
        Size? windowSize,
        string? vmId,
        string? sideChatSessionId,
        bool useEveFace = true,
        float pitchFactor = MuseVoiceNoteClient.DefaultPitchFactor,
        float robotMix = MuseVoiceNoteClient.DefaultRobotMix,
        bool wakeWordEnabled = true,
        float wakeThreshold = 0.70f,
        string displayName = "Patate",
        string? updateSource = null,
        string? sttUrl = null,
        bool autoTestPhoto = false,
        string? previewEmotion = null)
    {
        _store = store;
        _autoTestPhoto = autoTestPhoto;
        _previewEmotion = previewEmotion;
        _voiceHistory = new MuseVoiceHistoryStore(store.StateDirectory);
        _petStore = new MusePetStore(store.StateDirectory);
        _lyricsStore = new MuseLyricsStore(Path.Combine(store.StateDirectory, "sing-cache"));
        _ = Task.Run(() => _voiceHistory.PruneNow());
        MuseAudioSelection.Load(store.StateDirectory, sttUrl);
        string feed = string.IsNullOrWhiteSpace(updateSource) ? MuseUpdater.DefaultSource : updateSource.Trim();
        _updater = new MuseUpdater(new VelopackFileUpdateSource(feed));
        _requestedVmId = vmId;
        _sideChatSessionId = sideChatSessionId;
        _displayName = string.IsNullOrWhiteSpace(displayName) ? "Patate" : displayName.Trim();
        _wakeWordEnabled = wakeWordEnabled;
        _wakeThreshold = wakeThreshold;
        _avatarSync = new MuseAvatarSync(store);
        _ttsPlayer.PitchFactor = pitchFactor;
        _ttsPlayer.RobotMix = robotMix;
        _renderer.MuseName = _displayName;

        Text = "MuseTablet — Natif Meta Muse";
        BackColor = Color.Black;
        KeyPreview = true;

        if (windowSize is { } sz)
        {
            FormBorderStyle = FormBorderStyle.Sizable;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = sz;
        }
        else
        {
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            WindowState = FormWindowState.Maximized;
            TopMost = true;
        }

        _renderer.StateDirectory = _store.StateDirectory;
        _renderer.UseEveFace = useEveFace;
        _renderer.PreviewMode = previewEmotion is not null;

        _ttsPlayer.SpeechRms += rms => _renderer.TargetRms = rms;

        _canvas = new SKControl { Dock = DockStyle.Fill };
        _canvas.PaintSurface += OnPaintSurface;
        _canvas.MouseDown += OnCanvasMouseDown;
        _canvas.MouseMove += OnCanvasMouseMove;
        _canvas.MouseUp += OnCanvasMouseUp;
        Controls.Add(_canvas);

        _webAppOverlay = new MuseWebAppOverlay(_store.StateDirectory);
        _idlePresence = new MuseIdlePresenceService(
            _store.StateDirectory,
            log: AppendLog,
            roomCeilingPitchProvider: () => _roomMapStore.GetCurrentRoom()?.CeilingPitchDeg);
        _idlePresence.FaceConfirmed += (_, _) => Ui(() =>
        {
            if (!_recording && !_speaking && !_agentBusy && !_webAppOverlay.IsOpen && !_renderer.IsSleeping)
            {
                if (_renderer.IsIdleTired)
                {
                    _renderer.SetEmotionFromMuse("neutral", _clock.Elapsed, holdSeconds: 4.0);
                }
                _canvas.Invalidate();
            }
        });
        _idlePresence.ReunionDetected += evt =>
        {
            MuseLiveLink? link = _liveLink;
            if (link is not { IsConnected: true } || _recording || _speaking || _agentBusy || _webAppOverlay.IsOpen)
            {
                return;
            }
            string payloadJson = JsonSerializer.Serialize(new
            {
                type = "presence_reunion",
                last_seen_hours_ago = evt.LastSeenHoursAgo,
                yaw = evt.Yaw,
                pitch = evt.Pitch,
            });
            _ = Task.Run(async () =>
            {
                try
                {
                    string directive = $"Événement présence : {payloadJson}. Quelqu'un est de retour après {evt.LastSeenHoursAgo:F1} h d'absence. Tu peux montrer brièvement ton visage kawaii et saluer chaleureusement si approprié.";
                    await link.SendSystemDirectiveAsync("Retrouvaille", directive, voiceOutput: false, ct: _appCts.Token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Ui(() => AppendLog($"IdlePresence reunion directive error: {ex.Message}"));
                }
            });
        };
        _webAppOverlay.TalkRequested += HandleFaceTap;
        _webAppOverlay.LogMessage += AppendLog;
        _webAppOverlay.WebSiteOrAppOpenChanged += isWeb => Ui(() =>
        {
            if (isWeb)
            {
                _idlePresence.CancelActiveCycle("webapp_open", returnToRestIfDisabled: false);
                _wakeListener?.Pause();
                AppendLog("WakeWord paused (website/webapp open)");
            }
            else
            {
                ResumeWakeWordIfIdle();
            }
        });
        _webAppOverlay.SpotifyWarmupTargetPosProvider = () => _liveLink?.DeviceTools.Spotify.LastPlayRequestedPositionMs ?? 0;
        _webAppOverlay.MuseAssetFetcher = (fsPath, ct) =>
            _liveLink is { IsConnected: true } link
                ? link.FetchImageFromUrlOrNoiseAsync(fsPath, ct)
                : Task.FromResult<byte[]?>(null);
        _webAppOverlay.Closed += () =>
        {
            _liveLink?.DeviceTools.NotifyWebAppClosed();
            _renderer.WakeUp(_clock.Elapsed);
            ResumeWakeWordIfIdle();
            _canvas.Invalidate();
        };
        _webAppOverlay.SpotifyPlayerClosed += () =>
        {
            _storyAutoPauseDeadlineUtc = null;
            _awaitingStoryContinueAnswer = false;
            _singController.Stop("player_closed");
            _spotifyDucking.OnPlayerClosed();
            _liveLink?.DeviceTools.Spotify.NotifyTabletPlayerClosed();
        };
        _singController.BufferStarted += (posMs, durMs) => Ui(() =>
        {
            AppendLog($"Sing buffer started at pos={posMs}ms dur={durMs}ms (lyricsLines={_activeSingLyrics?.Lines.Count ?? 0})");
            _loopbackEnergy.Start();
            StartSingHeadDance();
            _renderer.StatusText = "La Patate";
            _canvas.Invalidate();
        });
        _singController.StateChanged += st => Ui(() =>
        {
            SyncSingRendererState(st);
            if (st == MuseSingState.Playing && !_singHeadActive)
            {
                StartSingHeadDance();
            }
            else if (st is MuseSingState.Paused or MuseSingState.Buffering or MuseSingState.Idle && _singHeadActive)
            {
                StopSingHeadDance(returnToAnchor: st != MuseSingState.Idle);
            }
            AppendLog($"Sing state -> {st}");
        });
        _singController.Stopped += reason => Ui(() =>
        {
            _webAppOverlay.SetSingClockPoll(false);
            _webAppOverlay.SetSingFullVolume(false);
            _loopbackEnergy.Stop();
            StopSingHeadDance(returnToAnchor: true);
            ClearSingVisuals();
            SyncSingRendererState(MuseSingState.Idle);
            AppendLog($"Sing stopped ({reason})");
            if (reason == "buffer_timeout")
            {
                _renderer.StatusText = "Chanson indisponible";
                if (_webAppOverlay.IsSpotifyBackground)
                {
                    _webAppOverlay.CloseApp();
                }
            }
            _canvas.Invalidate();
        });
        _singController.Ended += () => Ui(() =>
        {
            _webAppOverlay.SetSingClockPoll(false);
            _spotifyDucking.OnSpotifyToolAction("pause");
            _loopbackEnergy.Stop();
            StopSingHeadDance(returnToAnchor: true);
            ClearSingVisuals();
            SyncSingRendererState(MuseSingState.Idle);
            _renderer.StatusText = "C'était trop bien !";
            AppendLog("Sing ended naturally (keeping background WebView2 warm until inactivity timeout)");
            if (_webAppOverlay.IsSpotifyBackground)
            {
                _webAppOverlay.PauseSpotifyIfOpen();
                _webAppOverlay.TouchActivity();
            }
            _webAppOverlay.SetSingFullVolume(false);
            _canvas.Invalidate();
        });
        _webAppOverlay.SpotifyOAuthClosed += () =>
        {
            _liveLink?.DeviceTools.Spotify.CancelPendingAuthorization();
        };
        _webAppOverlay.WebMessageToPatate += text =>
        {
            MarkWebAppTurnActivity();
            MuseLiveLink? link = _liveLink;
            if (link is { IsConnected: true })
            {
                _ = Task.Run(async () =>
                {
                    try { await link.SendTextMessageAsync(text, _appCts.Token).ConfigureAwait(false); }
                    catch { }
                });
            }
        };
        _webAppOverlay.WebActionRequested += HandleWebOverlayAction;
        _faceTracker = new MuseFaceTracker(log: AppendLog);
        _faceTracker.SampleReady += sample =>
        {
            long gen = Volatile.Read(ref _activeFacePushGen);
            if (gen < 0) return;
            _webAppOverlay.PushFaceSample(sample, gen);
        };
        _webAppOverlay.FaceTrackingShouldStop += reason =>
        {
            if (Interlocked.Exchange(ref _activeFacePushGen, -1) >= 0 || _faceTracker.IsRunning)
            {
                AppendLog($"FaceTracker auto-stop ({reason})");
                _ = _faceTracker.StopAsync();
            }
        };
        _webAppOverlay.WebListenRequested += prompt => Ui(() =>
        {
            if (!_recording && !_speaking)
            {
                HandleFaceTap();
            }
        });
        Controls.Add(_webAppOverlay);

        // Framerate adaptatif pour ménager l'Atom Z3745D et laisser toute la marge au wake word ONNX :
        // ~30 FPS quand actif (parole/écoute/halo), ~15 FPS au repos éveillé, 5 FPS en veille / app web.
        _frameTimer = new System.Windows.Forms.Timer { Interval = 33 };
        _frameTimer.Tick += (_, _) =>
        {
            RefreshPetNeedIcons();
            if ((DateTime.UtcNow - _lastPowerPollUtc).TotalSeconds >= 5.0)
            {
                _lastPowerPollUtc = DateTime.UtcNow;
                CheckBatteryAndChargerState();
                if ((DateTime.UtcNow - _lastUpdateCheckUtc) >= MuseUpdater.DefaultCheckInterval)
                {
                    _lastUpdateCheckUtc = DateTime.UtcNow;
                    _ = Task.Run(CheckForUpdatesInBackground);
                }
                if (!_recording && !_speaking
                    && _renderer.CallState == MuseCallState.Connecting
                    && _liveLink is { IsConnected: true, IsRegistered: true })
                {
                    _agentBusy = false;
                    _renderer.IsOnline = true;
                    _renderer.CallState = MuseCallState.Idle;
                    _renderer.StatusText = _wakeListener is not null
                        ? "En ligne — dis « Hey Patate » ou appuie"
                        : "En ligne — appuie pour parler";
                    AppendLog("Cleared stale Connecting halo (link already registered)");
                }
                else if (!_recording && !_speaking
                    && (_agentBusy || _renderer.CallState == MuseCallState.Working)
                    && _lastAgentActivityUtc != DateTime.MinValue
                    && (DateTime.UtcNow - _lastAgentActivityUtc).TotalSeconds >= 45.0)
                {
                    _agentBusy = false;
                    _renderer.CallState = MuseCallState.Idle;
                    _renderer.StatusText = _wakeListener is not null
                        ? "En ligne — dis « Hey Patate » ou appuie"
                        : "En ligne — appuie pour parler";
                    AppendLog("Cleared stale Working halo after 45s timeout");
                    TryResumeSpotifyAfterConversation("working_timeout");
                }

                // Watchdog 0-trame : si WinMM cesse complètement d'appeler DataAvailable (> 6 s)
                if (!_recording && !_speaking && !_faceDown
                    && !MuseAudioRecovery.IsRecoveryInProgress
                    && _wakeListener is { IsListening: true } wl
                    && !wl.HasRecentFrames(6.0))
                {
                    _ = Task.Run(() => RecoverDeadMicInBackground(wl, "0 trame WinMM depuis > 6s"));
                }

                // Planificateur de routines proactives + expiration des messages orange en attente
                double routinePollSec = _renderer.HasPendingAnnouncement ? 10.0 : 30.0;
                if ((DateTime.UtcNow - _lastRoutineCheckUtc).TotalSeconds >= routinePollSec)
                {
                    _lastRoutineCheckUtc = DateTime.UtcNow;
                    TryTriggerDueRoutine();
                }

                // Routines événementielles (ex. `tv_youtube`) + rafraîchissement expiration boîte à messages
                if ((DateTime.UtcNow - _lastEventRoutinePollUtc).TotalSeconds >= 45.0)
                {
                    _lastEventRoutinePollUtc = DateTime.UtcNow;
                    TryPollEventRoutines();
                }

                // Minuteur 30 min en mode histoire Spotify : pause + "Veux-tu continuer ?"
                if (_storyAutoPauseDeadlineUtc is DateTime storyEnd && DateTime.UtcNow >= storyEnd)
                {
                    _storyAutoPauseDeadlineUtc = null;
                    TriggerStoryTimeoutCheck();
                }

                // Timeout de buffering en mode chanson « La Patate »
                if (_singController.IsBuffering)
                {
                    _singController.CheckBufferingTimeout();
                }

                // Retour auto sur le visage EVE après 10 min d'inactivité sur une app ouverte (Spotify en pause, webapp, site web, Paramètres)
                if (_webAppOverlay.IsOpen)
                {
                    if (_webAppOverlay.IsVideoPlaying || _spotifyDucking.IsPlaying || _recording || _speaking || _agentBusy)
                    {
                        _webAppOverlay.TouchActivity();
                    }
                    else if ((DateTime.UtcNow - _webAppOverlay.LastActivityUtc) >= AppInactivityTimeout)
                    {
                        AppendLog($"WebApp auto-closed after {AppInactivityTimeout.TotalMinutes:F0} min of inactivity -> returning to EVE face");
                        _webAppOverlay.CloseApp();
                    }
                }
                else if (_webAppOverlay.IsSpotifyBackground)
                {
                    if (_singController.IsPlaying || _singController.IsBuffering || _spotifyDucking.IsPlaying || _recording || _speaking || _agentBusy)
                    {
                        _webAppOverlay.TouchActivity();
                    }
                    else if ((DateTime.UtcNow - _webAppOverlay.LastActivityUtc) >= SpotifyBackgroundKeepWarmTimeout)
                    {
                        AppendLog($"Background Spotify auto-closed after {SpotifyBackgroundKeepWarmTimeout.TotalMinutes:F0} min of inactivity");
                        StopSingingAndBackgroundPlayer("bg_inactivity", pauseSpotify: true, closePlayer: true);
                    }
                }
                else if (_renderer.SettingsOpen
                    && !_recording && !_speaking && !_agentBusy
                    && (DateTime.UtcNow - _lastSettingsActivityUtc) >= AppInactivityTimeout)
                {
                    AppendLog($"Settings auto-closed after {AppInactivityTimeout.TotalMinutes:F0} min of inactivity -> returning to EVE face");
                    _renderer.SettingsOpen = false;
                    _renderer.SettingsPanel.RevealMetaApiKey = false;
                    _renderer.SettingsPanel.RevealSpotifyClientId = false;
                    _canvas.Invalidate();
                }

                // Couplage visage <-> tête motorisée : éveillée, Patate garde sa dernière pose pan+tilt ;
                // uniquement à l'endormissement (60 min ou « bonne nuit / dors ») -> descente à -66° puis coupure PWM (FULL_OFF).
                bool sleepingNow = _renderer.IsSleeping;
                if (sleepingNow != _headSleepSent)
                {
                    _headSleepSent = sleepingNow;
                    bool sentSleeping = sleepingNow;
                    if (sentSleeping)
                    {
                        _idlePresence.CancelActiveCycle("sleep", returnToRestIfDisabled: false);
                        MuseFaceFramer.CancelActiveSpeakerLook();
                        ResetConversationFaceLook();
                        ClearPendingSpeakerFace();
                        _wakeListener?.Pause();
                        AppendLog("WakeWord paused (sleep)");
                    }
                    else
                    {
                        ResumeWakeWordIfIdle();
                        AppendLog("WakeWord resume requested (wake up)");
                    }
                    _ = Task.Run(async () =>
                    {
                        MuseHeadCommandResult? res = null;
                        if (_liveLink?.DeviceTools is { } tools)
                        {
                            res = await tools.Head.SendSleepModeAsync(sentSleeping, _appCts.Token).ConfigureAwait(false);
                        }
                        Ui(() => AppendLog($"Head sleep sync: sleeping={sentSleeping} connected={res?.Connected} ({res?.ReplyOrReason})"));
                    });
                }

                // Retour auto sur le visage EVE après 30 min d'inactivité sur une image épinglée (dessin/coloriage) ou une table Uno
                if (!_webAppOverlay.IsOpen && !_recording && !_speaking && !_agentBusy)
                {
                    if (_renderer.HasOverlayImage && _renderer.IsOverlayPinned
                        && (DateTime.UtcNow - _lastPinnedImageActivityUtc) >= ExtendedInactivityTimeout)
                    {
                        AppendLog($"Pinned image auto-closed after {ExtendedInactivityTimeout.TotalMinutes:F0} min of inactivity -> returning to EVE face");
                        _renderer.ClearOverlayImage();
                        _canvas.Invalidate();
                    }
                    else if (_renderer.UnoTable is not null
                        && (DateTime.UtcNow - _lastUnoActivityUtc) >= ExtendedInactivityTimeout)
                    {
                        AppendLog($"Uno table auto-closed after {ExtendedInactivityTimeout.TotalMinutes:F0} min of inactivity -> returning to EVE face");
                        _liveLink?.DeviceTools.CloseUnoGame();
                        _renderer.UnoTable = null;
                        _canvas.Invalidate();
                    }
                }
            }

            int targetInterval = _webAppOverlay.IsOpen || _faceDown
                ? 200
                : (_renderer.CallState != MuseCallState.Idle || _renderer.UnoTable is not null || _singController.IsActive
                    ? 33
                    : (_renderer.InboxCount > 0 || !_renderer.IsSleeping ? 66 : 200));
            if (_frameTimer.Interval != targetInterval)
            {
                _frameTimer.Interval = targetInterval;
            }

            if (_webAppOverlay.IsOpen)
            {
                _webAppOverlay.SetTalkState(_recording, _agentBusy);
            }
            else
            {
                UpdateSingVisuals();
                TickSingHeadDance();
                _canvas.Invalidate();
            }
        };
        _frameTimer.Start();

        _sensors.Shaken += () => Ui(() =>
        {
            _dockDetector.MarkDetached("shaken");
            Interlocked.Exchange(ref _roomScanPromptedForDock, 0);
            if (SystemInformation.PowerStatus.PowerLineStatus == PowerLineStatus.Online)
            {
                _dockDetector.ArmReverify(DateTime.UtcNow);
            }
            _renderer.TriggerShake(_clock.Elapsed);
            PlayLocalSoundEffect("oops");
        });
        _sensors.AmbientDarkChanged += (dark, lux) => Ui(() =>
        {
            AppendLog($"AmbientLight: dark={dark} lux={lux:F1}");
            _renderer.SetAmbientDark(dark, _clock.Elapsed);
        });
        _sensors.FlipChanged += down => Ui(() =>
        {
            _faceDown = down;
            _renderer.SetFaceDown(down, _clock.Elapsed);
            if (down)
            {
                _dockDetector.MarkDetached("face_down");
                Interlocked.Exchange(ref _roomScanPromptedForDock, 0);
                _wakeListener?.Pause();
                InterruptSpeech();
                _recordCts?.Cancel();
                _renderer.StatusText = "Mode silencieux (face contre table)";
            }
            else
            {
                ResumeWakeWordIfIdle();
                if (_liveLink is { IsRegistered: true })
                {
                    _renderer.StatusText = "En ligne — dis « Hey Patate » ou appuie";
                }
            }
        });
        _sensors.Start();

        KeyDown += OnKeyDown;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        Shown += (_, _) =>
        {
            if (windowSize is null)
            {
                WindowState = FormWindowState.Normal;
                Bounds = Screen.FromControl(this).Bounds;
            }
            SetThreadExecutionState(EsContinuous | EsDisplayRequired | EsSystemRequired);
            _ttsWorkerTask = Task.Run(() => RunTtsPlaybackLoopAsync(_appCts.Token));
            StartOrRestartLiveLink();
            if (_previewEmotion is not null)
            {
                _renderer.SetEmotionFromMuse(_previewEmotion, _clock.Elapsed, holdSeconds: 3600);
                _renderer.StatusText = "Aperçu local (non appairé) : " + _previewEmotion;
            }
            // Préchauffe la WebView2 + le SDK Spotify en arrière-plan (mode bg=1 silencieux, sans catalogue)
            // 15 s après le boot (une fois AudioRecovery/WakeWord prêts) pour rendre la 1re musique/chanson quasi instantanée.
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(15), _appCts.Token).ConfigureAwait(false);
                    Ui(() =>
                    {
                        if (IsDisposed || _faceDown || _recording || _speaking || _agentBusy || _renderer.SettingsOpen) return;
                        if (_webAppOverlay.IsOpen || _webAppOverlay.IsSpotifyOpen) return;

                        MuseSpotifyClient? sp = _liveLink?.DeviceTools.Spotify;
                        if (sp is { IsConnected: true })
                        {
                            sp.EnsureLoopbackServerStarted();
                            EnsureSingLyricsLoadedInBackground(MuseSingController.TargetTrackUri);
                            AppendLog("Spotify background prewarm started (bg=1, silent, no catalog)");
                            _ = _webAppOverlay.ShowSpotifyPlayerInBackgroundAsync(
                                sp.GetPlayerPageUrl(autoResumeLast: false, singBackground: true),
                                "Spotify Patate");
                        }
                        else
                        {
                            _ = _webAppOverlay.PrewarmEnvironmentAsync();
                        }
                    });
                }
                catch
                {
                }
            });
            _ = Task.Run(() =>
            {
                MuseAudioRecovery.TryResetBeforeAudioInit(AppendLog);
                Ui(() =>
                {
                    if (IsDisposed) return;
                    InitWakeWord();
                    _speaker.Start();
                });
            });
        };
    }

    private void InitWakeWord()
    {
        if (!_wakeWordEnabled || _wakeListener is not null) return;
        try
        {
            // Quand un STT externe (PC Local ou Meta Voice) valide le wake word en début de stream, on peut abaisser le seuil
            // openWakeWord pour mieux capter les voix d'enfants ; si hors-ligne, le seuil strict (_wakeThreshold) filtre en local.
            bool extStt = MuseAudioSelection.AnyExternalSttEnabled;
            float engineThreshold = extStt ? Math.Min(_wakeThreshold, 0.52f) : _wakeThreshold;
            int wakePatience = extStt ? 2 : 3;
            var engine = OpenWakeWordEngine.CreateDefault(_store.StateDirectory, threshold: engineThreshold, patience: wakePatience);
            string wakeDebugDir = Path.Combine(_store.StateDirectory, "wake-debug");
            var listener = new MuseWakeWordListener(engine, wakeDebugDir)
            {
                InstantTriggerThreshold = extStt ? 0.60f : MuseWakeWordListener.HighConfidenceInstantThreshold,
            };
            listener.LogMessage += AppendLog;
            listener.MicDeadDetected += reason =>
            {
                if (_recording || _speaking || _faceDown || MuseAudioRecovery.IsRecoveryInProgress) return;
                _ = Task.Run(() => RecoverDeadMicInBackground(listener, reason));
            };
            listener.WakeDetected += (score, wakePcm) => Ui(() =>
            {
                if (_faceDown || _recording || _speaking)
                {
                    ResumeWakeWordIfIdle();
                    return;
                }
                AppendLog($"WakeWord detected: model={engine.ModelName} score={score:F3} prefixBytes={wakePcm.Length}");
                _idlePresence.NotifyActivity();
                // Plus de bip au réveil : on ouvre directement le flux d'écoute (avec vérif wake word côté PC STT ou fallback Muse)
                _ = RecordAndSendVoiceNoteAsync(wakePrefixPcm16k: wakePcm, wakeScore: score);
            });
            listener.AmbientSpikeDetected += (rms, threshold) => Ui(() =>
            {
                if (_liveLink?.DeviceTools is not { } presenceTools) return;
                IdlePresenceGuardInput guards = BuildIdlePresenceGuards();
                var (action, _) = _idlePresence.TryTriggerFromSound(guards, DateTime.UtcNow);
                if (action == IdlePresenceAction.StartScan)
                {
                    AppendLog($"IdlePresence sound trigger: rms={rms:F1} thr={threshold:F1} -> curious scan");
                    _ = Task.Run(() => _idlePresence.RunCycleAsync(presenceTools.Head, isWatchCheck: false, _appCts.Token));
                }
            });
            _wakeListener = listener;
            listener.Start();
            AppendLog($"WakeWord ready: model={engine.ModelName} threshold={engineThreshold:F2} (fallback={_wakeThreshold:F2}) patience={wakePatience} instant={listener.InstantTriggerThreshold:F2} listening={listener.IsListening} audioPitch={_ttsPlayer.PitchFactor:F2} robotMix={_ttsPlayer.RobotMix:F2}");
        }
        catch (Exception ex)
        {
            AppendLog($"WakeWord init failed: {ex.GetType().Name}: {ex.Message}");
            // Dégradation gracieuse : le tap tactile fonctionne toujours même sans wake word
        }
    }

    private void AppendLog(string msg)
    {
        try
        {
            string logPath = Path.Combine(_store.StateDirectory, "muse.log");
            File.AppendAllText(logPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {msg}{Environment.NewLine}");
        }
        catch
        {
        }
    }

    internal static bool CanResumeWakeWord(
        bool faceDown,
        bool isSleeping,
        bool recording,
        bool speaking,
        bool videoPlaying,
        bool webSiteOrAppOpen) =>
        !faceDown && !isSleeping && !recording && !speaking && !videoPlaying && !webSiteOrAppOpen;

    private void ResumeWakeWordIfIdle()
    {
        if (CanResumeWakeWord(
            _faceDown,
            _renderer.IsSleeping,
            _recording,
            _speaking,
            _webAppOverlay.IsVideoPlaying,
            _webAppOverlay.IsWebSiteOrAppOpen))
        {
            _wakeListener?.Resume();
        }
    }

    private void StartOrRestartLiveLink()
    {
        MusePairingRecord? pairing = _store.LoadPairing();
        _renderer.IsPaired = pairing is not null;
        var (_, cachedImg) = _avatarSync.LoadCached();
        _renderer.MuseName = _displayName;
        _renderer.SetAvatarBytes(cachedImg);
        _renderer.StatusText = pairing is not null ? $"Connexion à {_displayName}…" : "En attente d'appairage";

        MuseLiveLink? prev = _liveLink;
        _liveLink = null;
        if (prev is not null)
        {
            _ = prev.DisposeAsync();
        }

        if (pairing is null) return;

        var link = new MuseLiveLink(
            _store,
            _api,
            _avatarSync,
            requestedVmId: _requestedVmId,
            sideChatSessionId: _sideChatSessionId,
            displayName: "MuseTablet");
        link.DeviceTools.SetDockIntegration(_dockDetector, _sensors.ReadMotionSnapshot);
        link.DeviceTools.SetRoomMapStore(_roomMapStore);
        link.DeviceTools.SetIdlePresenceService(_idlePresence);
        link.DeviceTools.DiagnosticLog = msg => Ui(() => AppendLog(msg));

        link.ConnectionChanged += (connected, registered, status) => Ui(() =>
        {
            _renderer.IsOnline = connected && registered;
            if (!_recording && !_speaking)
            {
                _renderer.StatusText = status;
                if (!connected)
                {
                    _renderer.CallState = MuseCallState.Connecting;
                }
                else if (registered)
                {
                    _agentBusy = false;
                    _renderer.CallState = MuseCallState.Idle;
                    if (_autoTestPhoto && Interlocked.CompareExchange(ref _autoTestPhotoFired, 1, 0) == 0)
                    {
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                await Task.Delay(3000, _appCts.Token).ConfigureAwait(false);
                                AppendLog("AutoTestPhoto: triggering CaptureAndSendPhotoAsync('front')");
                                await CaptureAndSendPhotoAsync("front").ConfigureAwait(false);
                            }
                            catch (Exception ex)
                            {
                                AppendLog($"AutoTestPhoto error: {ex.Message}");
                            }
                        });
                    }
                }
            }
        });

        link.AvatarSynced += (_, imgBytes) => Ui(() =>
        {
            if (imgBytes is { Length: > 0 })
            {
                _renderer.SetAvatarBytes(imgBytes);
            }
        });

        link.ExpressionCommandReceived += emotion => Ui(() =>
        {
            _lastToolExpressionUtc = DateTime.UtcNow;
            bool applied = _renderer.SetEmotionFromMuse(emotion, _clock.Elapsed, holdSeconds: 15.0);
            AppendLog($"FaceExpression: raw='{emotion}' applied={applied} eveMode={_renderer.UseEveFace}");
        });

        link.DeviceTools.UnoTableChanged += table => Ui(() =>
        {
            _renderer.WakeUp(_clock.Elapsed);
            _renderer.UnoTable = table;
            if (table is not null) _lastUnoActivityUtc = DateTime.UtcNow;
        });
        link.DeviceTools.UnoTurnCompleted += () =>
        {
            SuppressFollowUpAfterToolAction("uno_turn");
        };

        link.DeviceTools.EmotionSuggested += emotion => Ui(() =>
        {
            _renderer.SetEmotionFromMuse(emotion, _clock.Elapsed, holdSeconds: 8.0);
        });

        // Pensée en attente : icône bulle synchronisée avec le store (set/expire/consommation)
        link.DeviceTools.ThoughtChanged += () => Ui(() =>
        {
            _renderer.HasPendingThought = link.DeviceTools.Thoughts.HasActiveThought(DateTime.UtcNow);
        });
        _renderer.HasPendingThought = link.DeviceTools.Thoughts.HasActiveThought(DateTime.UtcNow);

        link.DeviceTools.SpeakerFaceCaptured += faceBytes =>
        {
            SetPendingSpeakerFace(faceBytes);
            Ui(() => AppendLog($"head.look_at_face captured silent face crop ({faceBytes.Length} B) for next Muse turn"));
        };

        link.ActiveWebAppContextHintProvider = () => _webAppOverlay.BuildActiveWebAppContextHint();
        link.DeviceTools.WebAppActionCaller = (name, paramsJson, ct) => _webAppOverlay.CallActionAsync(name, paramsJson, ct);
        link.DeviceTools.WebAppActionInvoked += _ => MarkWebAppTurnActivity();
        link.DeviceTools.WebAppRequested += req => Ui(() =>
        {
            _renderer.WakeUp(_clock.Elapsed);
            SuppressFollowUpAfterToolAction("webapp_opened");
            _ = _webAppOverlay.ShowHtmlAsync(req.Html, req.Title);
        });

        link.DeviceTools.WebUrlRequested += req => Ui(() =>
        {
            _renderer.WakeUp(_clock.Elapsed);
            SuppressFollowUpAfterToolAction("weburl_opened");
            _ = _webAppOverlay.ShowUrlAsync(req.Url, req.Title);
        });

        link.DeviceTools.WebInitialDiagnosticsWaiter = async (settleMs, ct) =>
            await _webAppOverlay.WaitForInitialDiagnosticsAsync(settleMs, ct).ConfigureAwait(false);

        link.DeviceTools.WebDiagnosticsProvider = async (clear, ct) =>
            await _webAppOverlay.GetDiagnosticsAsync(clear, ct).ConfigureAwait(false);

        link.DeviceTools.SettingsOpenProvider = () => _renderer.SettingsOpen;
        link.DeviceTools.SpotifyWidevineReadyProvider = () => _webAppOverlay.IsSpotifyWidevineReady;

        link.DeviceTools.WebAppCloseRequested += () => Ui(() =>
        {
            _webAppOverlay.CloseApp();
            _renderer.ClearOverlayImage();
        });

        link.DeviceTools.ImageRequested += req => Ui(() =>
        {
            if (req.KeepOpen || DateTime.UtcNow < _photoEnhancingUntilUtc)
            {
                _photoEnhancingUntilUtc = DateTime.MinValue;
            }
            if (_webAppOverlay.IsOpen)
            {
                _webAppOverlay.CloseApp();
            }
            // Empêche un événement `delta.presentation` redondant (10 s après) de retirer `keep_open=true` sur la même image
            bool keepOpen = req.KeepOpen
                || (_renderer.HasOverlayImage && _renderer.IsOverlayPinned && req.ImageBytes.Length == _lastOverlayImageBytesLen);
            double duration = keepOpen ? 0.0 : req.DurationSeconds;
            bool ok = _renderer.SetOverlayImage(req.ImageBytes, req.Caption, _clock.Elapsed, duration, keepOpen);
            if (ok)
            {
                _lastOverlayImageBytesLen = req.ImageBytes.Length;
                _lastPinnedImageActivityUtc = DateTime.UtcNow;
            }
            AppendLog($"ImageOverlay shown={ok} bytes={req.ImageBytes.Length} duration={duration:F0}s keepOpen={keepOpen}");
        });

        link.DeviceTools.VideoRequested += req => Ui(() =>
        {
            _renderer.ClearOverlayImage();
            _renderer.WakeUp(_clock.Elapsed);
            _wakeListener?.Pause();
            _ = _webAppOverlay.ShowVideoAsync(req.VideoBytes, req.MimeType, req.Title, req.AutoCloseOnEnd);
        });

        link.DeviceTools.SoundRequested += req => Ui(() =>
        {
            if (_faceDown || req.Pcm24k.Length == 0) return;
            if (req.SoundName == "prout") _lastToolProutUtc = DateTime.UtcNow;
            _renderer.WakeUp(_clock.Elapsed);
            _wakeListener?.Pause();
            _speaker.WritePcm24k(req.Pcm24k);
            int ms = Math.Clamp((int)(req.Pcm24k.Length / (MuseVoiceCall.SampleRate * 2.0) * 1000.0) + 250, 400, 5000);
            AppendLog($"SoundEffect played: name={req.SoundName} bytes={req.Pcm24k.Length} ({ms}ms)");
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(ms, _appCts.Token).ConfigureAwait(false);
                    Ui(ResumeWakeWordIfIdle);
                }
                catch { }
            });
        });

        link.DeviceTools.VoiceToneChanged += (toneId, pitch, robotMix, vocoderHz) =>
        {
            _ttsPlayer.PitchFactor = pitch;
            _ttsPlayer.RobotMix = robotMix;
            _ttsPlayer.VocoderFreqHz = vocoderHz;
            Ui(() => AppendLog($"VoiceTone set: tone='{toneId}' pitch={pitch:F2} robot={robotMix:F2} vocoderHz={vocoderHz:F0}"));
        };

        link.DeviceTools.CameraPhotoCaptured += photo =>
        {
            AppendLog($"CameraPhotoCaptured: facing={photo.Facing} camera='{photo.DeviceName}' bytes={photo.JpegBytes.Length}");
            _photoEnhancingUntilUtc = DateTime.UtcNow.AddSeconds(40);
            Ui(() =>
            {
                _lastAgentActivityUtc = DateTime.UtcNow;
                if (!_recording && !_speaking)
                {
                    _renderer.CallState = MuseCallState.Working;
                    _renderer.StatusText = $"{_renderer.MuseName} prépare la photo améliorée…";
                }
                if (!_recording)
                {
                    _renderer.CaptionText = "Attends, je te prépare la photo améliorée…";
                }
            });
        };

        link.DeviceTools.StopConversationRequested += silent => Ui(() =>
        {
            _stopConversationRequested = true;
            _photoEnhancingUntilUtc = DateTime.MinValue;
            if (silent)
            {
                int deferredCount;
                lock (_deferredRepliesLock)
                {
                    deferredCount = _deferredRepliesWhileRecording.Count;
                }
                bool preserveSpeech = ShouldPreserveSpeechOnSilentStop(
                    _webAppOverlay.IsOpen,
                    GetLastWebAppTurnUtc(),
                    DateTime.UtcNow,
                    _speaking,
                    _ttsReplyInFlight,
                    deferredCount);
                if (preserveSpeech)
                {
                    // Sur un tour de jeu webapp (ex. Uno), Muse appelle parfois conversation.stop(silent=true)
                    // juste après avoir annoncé son coup -> on coupe l'écoute de suivi sans interrompre la phrase.
                    AppendLog("ConversationStop(silent=true) during active webapp turn -> suppressing follow-up only (keeping current/queued speech).");
                }
                else
                {
                    ArmSilentStop(5.0);
                    _agentBusy = false;
                    InterruptSpeech();
                    if (!_recording)
                    {
                        _renderer.CaptionText = "";
                        _renderer.CallState = MuseCallState.Idle;
                        _renderer.IsListeningActive = false;
                        _renderer.StatusText = _wakeListener is not null
                            ? "En ligne — dis « Hey Patate » ou appuie"
                            : "En ligne — appuie pour parler";
                    }
                    ResumeWakeWordIfIdle();
                    _canvas.Invalidate();
                    AppendLog("ConversationStop(silent=true) requested by Muse -> silent standby (no bye-bye).");
                    TryResumeSpotifyAfterConversation("conversation_stop_silent");
                }
            }
            else
            {
                AppendLog("ConversationStop(silent=false) requested by Muse -> will return to standby after reply.");
            }
            if (_recording && (_isFollowUpListening || (_isThinkingListening && !_heardSpeechInRecording)))
            {
                try { _recordCts?.Cancel(); } catch { }
            }
        });

        link.DeviceTools.SettingsRequested += tab => Ui(() =>
        {
            SettingsTab initialTab = (tab ?? "").ToLowerInvariant() switch
            {
                "spotify" => SettingsTab.Spotify,
                "routines" => SettingsTab.Routines,
                "tv" => SettingsTab.Tv,
                "stt" => SettingsTab.Stt,
                "head" => SettingsTab.Head,
                _ => SettingsTab.Audio,
            };
            OpenSettings(initialTab);
            AppendLog($"Settings opened by Muse (ui.show_settings tab={initialTab})");
        });
        link.DeviceTools.SpotifyPlayerRequested += playerUrl => Ui(() =>
        {
            _singController.Stop("spotify_player_opened");
            _webAppOverlay.SetSingClockPoll(false);
            _renderer.SettingsOpen = false;
            _renderer.ClearOverlayImage();
            _renderer.WakeUp(_clock.Elapsed);
            _ = _webAppOverlay.ShowSpotifyPlayerAsync(playerUrl, "Spotify Patate");
        });
        link.DeviceTools.PatateSingRequested += (trackUri, mode) => Ui(() =>
        {
            if (string.Equals(mode, "stop", StringComparison.OrdinalIgnoreCase))
            {
                StopSingingAndBackgroundPlayer("tool_stop", pauseSpotify: true);
                return;
            }
            _renderer.SettingsOpen = false;
            _renderer.ClearOverlayImage();
            _renderer.WakeUp(_clock.Elapsed);
            _lastSingClockPosMs = -1;
            _lastSingClockLogUtc = DateTime.MinValue;
            _lastSingClockPlaying = false;
            _lastSingClockLoading = false;
            bool waitForWidevine = !_webAppOverlay.IsSpotifyWidevineReady;
            if (waitForWidevine && _agentBusy)
            {
                _lastSpotifyWarmupAnnouncementUtc = DateTime.UtcNow;
            }
            _singController.BeginBuffering(trackUri, waitForWidevine);
            EnsureSingLyricsLoadedInBackground(trackUri);
            MuseSpotifyClient? sp = _liveLink?.DeviceTools.Spotify;
            if (sp is not null)
            {
                _ = _webAppOverlay.ShowSpotifyPlayerInBackgroundAsync(
                    sp.GetPlayerPageUrl(autoResumeLast: false, singBackground: true),
                    MuseSingController.TargetTrackTitle);
                if (_webAppOverlay.IsSpotifyOpen)
                {
                    _webAppOverlay.SetSingClockPoll(true);
                    _webAppOverlay.SetSingFullVolume(true);
                }
                if (waitForWidevine && _webAppOverlay.IsSpotifyOpen)
                {
                    _webAppOverlay.BeginSpotifyWidevineWarmup(0);
                }
            }
            _canvas.Invalidate();
        });
        link.DeviceTools.SpotifyStoryTimerChanged += active => Ui(() =>
        {
            _awaitingStoryContinueAnswer = false;
            _storyAutoPauseDeadlineUtc = active ? DateTime.UtcNow + StorySessionDuration : null;
            AppendLog(active
                ? $"Spotify story timer armed for {StorySessionDuration.TotalMinutes:F0} min (until {_storyAutoPauseDeadlineUtc:HH:mm} UTC)"
                : "Spotify story timer cleared");
        });
        link.DeviceTools.SpotifyPlaybackControlled += action =>
        {
            _spotifyDucking.OnSpotifyToolAction(action);
            string a = (action ?? "").Trim().ToLowerInvariant();
            if (a is "play" or "play_story" or "resume" or "next" or "previous" or "prev")
            {
                SuppressFollowUpAfterToolAction($"spotify_{a}");
                if (a is "play" or "play_story" && _agentBusy && !_webAppOverlay.IsSpotifyWidevineReady)
                {
                    _lastSpotifyWarmupAnnouncementUtc = DateTime.UtcNow;
                }
            }
        };
        link.DeviceTools.Spotify.LogMessage += AppendLog;
        link.DeviceTools.Inbox.CountChanged += count => Ui(() =>
        {
            _renderer.InboxCount = count;
            _canvas.Invalidate();
        });
        Ui(() => _renderer.InboxCount = link.DeviceTools.Inbox.CountActive(DateTime.UtcNow));

        link.TranscriptUpdated += (_, text, _) => Ui(() =>
        {
            if (IsSilentStopActive() || IsHiddenControlCaption(text) || IsUnsupportedLanguageReply(text) || IsContextLeakReply(text)) return;
            _lastAgentActivityUtc = DateTime.UtcNow;
            if (!_faceDown)
            {
                _renderer.WakeUp(_clock.Elapsed);
            }
            _renderer.CaptionText = text;
        });

        link.AgentActivityChanged += (activityText, isBusy) => Ui(() =>
        {
            _agentBusy = isBusy;
            bool photoEnhancing = DateTime.UtcNow < _photoEnhancingUntilUtc;
            bool effectiveBusy = isBusy || photoEnhancing;
            if (isBusy)
            {
                _lastAgentActivityUtc = DateTime.UtcNow;
            }
            if (!_recording && !_speaking)
            {
                _renderer.CallState = effectiveBusy ? MuseCallState.Working : MuseCallState.Idle;
                if (effectiveBusy)
                {
                    _renderer.StatusText = FormatAgentActivityStatus(_renderer.MuseName, activityText, photoEnhancing);
                }
                else
                {
                    _renderer.StatusText = _wakeListener is not null
                        ? "En ligne — dis « Hey Patate » ou appuie"
                        : "En ligne — appuie pour parler";
                }
            }
        });

        link.AssistantReplyCompleted += reply =>
        {
            _ttsQueue.Writer.TryWrite(reply);
        };

        link.DeviceUnpaired += () => Ui(() =>
        {
            _renderer.IsOnline = false;
            _renderer.StatusText = "Appareil dissocié depuis l'app Muse";
        });

        _liveLink = link;
        link.Start();
    }

    private async Task RunTtsPlaybackLoopAsync(CancellationToken ct)
    {
        try
        {
            await foreach (MuseAssistantReply reply in _ttsQueue.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                if (_faceDown) continue;
                _ttsReplyInFlight = true;
                try
                {
                // Si un 2e message proactif arrive pendant l'écoute de suivi / réflexion silencieuse, on cède la place à Patate.
                if (_recording && (_isFollowUpListening || _isThinkingListening) && !_heardSpeechInRecording)
                {
                    try { _recordCts?.Cancel(); } catch { }
                    for (int w = 0; w < 25 && _recording; w++)
                    {
                        await Task.Delay(20, ct).ConfigureAwait(false);
                    }
                }
                if (_recording)
                {
                    // Ne jamais jeter une réponse différée arrivée pendant un enregistrement / verify_wake :
                    // on la rejouera automatiquement dès la fin de l'enregistrement.
                    lock (_deferredRepliesLock)
                    {
                        if (_deferredRepliesWhileRecording.Count < 4)
                        {
                            _deferredRepliesWhileRecording.Add((reply, DateTime.UtcNow));
                        }
                    }
                    AppendLog($"Deferred assistant reply while recording (msgId={reply.MessageId})");
                    continue;
                }

                // Arrêt silencieux demandé par Muse (conversation.stop(silent=true)) -> zéro TTS ni bye-bye
                if (IsSilentStopActive())
                {
                    ClearSilentStop();
                    _stopConversationRequested = false;
                    AppendLog($"Suppressed reply after silent conversation.stop: {reply.Text}");
                    _agentBusy = false;
                    Ui(() =>
                    {
                        if (!_recording)
                        {
                            _renderer.CaptionText = "";
                            _renderer.CallState = MuseCallState.Idle;
                            _renderer.IsListeningActive = false;
                            _renderer.StatusText = _wakeListener is not null
                                ? "En ligne — dis « Hey Patate » ou appuie"
                                : "En ligne — appuie pour parler";
                        }
                    });
                    ResumeWakeWordIfIdle();
                    TryResumeSpotifyAfterConversation("silent_stop_reply", fromTtsLoopExit: true);
                    continue;
                }

                // Ignore silencieusement [SILENCE] (bruit de fond / hallucination Whisper) ou ponctuation seule
                if (IsNoiseOnlyReply(reply.Text))
                {
                    AppendLog($"Ignored silent/noise reply: {reply.Text}");
                    _agentBusy = false;
                    Ui(() =>
                    {
                        if (!_recording)
                        {
                            _renderer.CaptionText = "";
                            _renderer.CallState = MuseCallState.Idle;
                            _renderer.IsListeningActive = false;
                            _renderer.StatusText = "En ligne — dis « Hey Patate » ou appuie";
                        }
                    });
                    ResumeWakeWordIfIdle();
                    TryResumeSpotifyAfterConversation("noise_only_reply", fromTtsLoopExit: true);
                    continue;
                }

                // Filet anti-fuite : Muse a lu la note de contexte a voix haute (enregistrement
                // ambiant non adresse) -> jamais de TTS, retour en veille sans ecoute de suivi.
                if (IsContextLeakReply(reply.Text))
                {
                    AppendLog($"Ignored context-leak reply: {reply.Text}");
                    _agentBusy = false;
                    Ui(() =>
                    {
                        if (!_recording)
                        {
                            _renderer.CaptionText = "";
                            _renderer.CallState = MuseCallState.Idle;
                            _renderer.StatusText = "En ligne — dis « Hey Patate » ou appuie";
                        }
                    });
                    ResumeWakeWordIfIdle();
                    TryResumeSpotifyAfterConversation("context_leak_reply", fromTtsLoopExit: true);
                    continue;
                }

                // Intercepte le message anglais automatique de Meta ("Sorry, I can't chat in Icelandic yet...")
                // provoqué par du bruit de fond ou une voix d'enfant mal transcrite : jamais de TTS anglais ni de boucle d'écoute !
                if (IsUnsupportedLanguageReply(reply.Text))
                {
                    bool fromFollowUp = _lastSentWasFollowUp;
                    AppendLog($"Ignored unsupported-language reply (fromFollowUp={fromFollowUp}): {reply.Text}");
                    _agentBusy = false;
                    if (fromFollowUp)
                    {
                        Ui(() =>
                        {
                            if (!_recording)
                            {
                                _renderer.CaptionText = "";
                                _renderer.CallState = MuseCallState.Idle;
                                _renderer.StatusText = "En ligne — dis « Hey Patate » ou appuie";
                            }
                        });
                    }
                    else
                    {
                        if (TabletApp.AI.RobotSounds.Render("oops") is { Length: > 0 } oopsPcm)
                        {
                            _speaker.WritePcm24k(oopsPcm);
                        }
                        Ui(() =>
                        {
                            _renderer.WakeUp(_clock.Elapsed);
                            _renderer.SetEmotionFromMuse("thinking", _clock.Elapsed, holdSeconds: 4.0);
                            _renderer.CaptionText = "Je n'ai pas bien entendu…";
                            _renderer.CallState = MuseCallState.Idle;
                            _renderer.StatusText = "Je n'ai pas bien entendu — réessaie";
                        });
                    }
                    ResumeWakeWordIfIdle();
                    TryResumeSpotifyAfterConversation("unsupported_lang_reply", fromTtsLoopExit: true);
                    continue;
                }

                Ui(() =>
                {
                    _renderer.WakeUp(_clock.Elapsed);
                    _renderer.CaptionText = reply.Text;
                    // Filet de sécurité : si le mode vocal rapide de Muse n'a pas invoqué face.set_expression
                    // ou sound.play sur ce tour mais annonce explicitement une expression ou imite un prout, on applique quand même !
                    if ((DateTime.UtcNow - _lastToolExpressionUtc).TotalSeconds > 10.0
                        && TryInferFallbackExpression(reply.Text) is { } inferredExpr)
                    {
                        bool ok = _renderer.SetEmotionFromMuse(inferredExpr, _clock.Elapsed, holdSeconds: 15.0);
                        AppendLog($"FaceExpression fallback: inferred='{inferredExpr}' applied={ok}");
                    }
                });

                if ((DateTime.UtcNow - _lastToolProutUtc).TotalSeconds > 10.0
                    && LooksLikeRoleplayedProut(reply.Text)
                    && _liveLink is { DeviceTools: { } dt })
                {
                    _lastToolProutUtc = DateTime.UtcNow;
                    using JsonDocument pDoc = JsonDocument.Parse("""{"sound":"prout"}""");
                    _ = dt.TryExecuteAsync("sound.play", pDoc.RootElement, CancellationToken.None);
                }

                MuseLiveLink? link = _liveLink;
                if (link is null || !link.IsConnected) continue;

                byte[]? mp3 = null;
                try
                {
                    mp3 = await link.FetchTtsMp3Async(reply.MessageId, ct).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    AppendLog($"FetchTtsMp3Async error (msgId={reply.MessageId}): {ex.Message}");
                }

                if (mp3 is not { Length: > 0 } || _faceDown || _recording)
                {
                    bool requestedVoiceRepeat = false;
                    if (_stopConversationRequested || LooksLikeFarewell(reply.Text))
                    {
                        _stopConversationRequested = false;
                        _agentBusy = false;
                    }
                    else if (mp3 is not { Length: > 0 } && !_faceDown && !_recording
                        && CanRequestVoiceRepeat(reply.MessageId, reply.Text))
                    {
                        // 2e message asynchrone arrivé sans MP3 TTS : on demande 1 seule fois à Muse
                        // de le prononcer à voix haute avec sa vraie voix (`output_modality="voice"`).
                        requestedVoiceRepeat = true;
                        _voiceRepeatedMessageIds.Add(reply.MessageId);
                        _voiceRepeatGuardUntilUtc = DateTime.UtcNow.AddSeconds(14);
                        AppendLog($"No TTS MP3 for reply (msgId={reply.MessageId}) -> requesting single Muse voice repeat");
                        try
                        {
                            await link.RequestVoiceRepeatAsync(reply.Text, ct).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            AppendLog($"RequestVoiceRepeatAsync error: {ex.Message}");
                            requestedVoiceRepeat = false;
                        }
                    }

                    // Message texte proactif sans TTS (ou mode silencieux) : le sous-titre reste affiché.
                    if (!_recording && !_speaking)
                    {
                        ResumeWakeWordIfIdle();
                        if (!requestedVoiceRepeat && !_agentBusy)
                        {
                            TryResumeSpotifyAfterConversation("text_only_reply", fromTtsLoopExit: true);
                        }
                        Ui(() =>
                        {
                            _renderer.CallState = _agentBusy ? MuseCallState.Working : MuseCallState.Idle;
                            if (!_agentBusy)
                            {
                                _renderer.StatusText = _wakeListener is not null
                                    ? "En ligne — dis « Hey Patate » ou appuie"
                                    : "En ligne — appuie pour parler";
                            }
                        });
                    }
                    continue;
                }

                using var playCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                _playbackCts = playCts;
                _speaking = true;
                _wakeListener?.Pause();
                bool playedToEnd = false;
                Ui(() =>
                {
                    _renderer.IsListeningActive = false;
                    _renderer.CallState = MuseCallState.Speaking;
                    _renderer.StatusText = $"{_renderer.MuseName} parle… (appuie pour couper)";
                });

                // Réflexe de geste synchronisé avec la voix (spec §3) : classifieur local, geste joué
                // en léger retard (~200 ms) sans jamais retarder ni bloquer la synthèse vocale.
                if (_liveLink?.DeviceTools is { } reflexTools)
                {
                    string reflexText = reply.Text;
                    string reflexId = reply.MessageId;
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await Task.Delay(200, ct).ConfigureAwait(false);
                            await reflexTools.TryPlaySpeechReflexAsync(reflexText, reflexId, ct).ConfigureAwait(false);
                        }
                        catch { }
                    }, ct);
                }

                try
                {
                    await _ttsPlayer.PlayMp3Async(mp3, _speaker, playCts.Token).ConfigureAwait(false);
                    playedToEnd = !playCts.IsCancellationRequested;
                }
                catch (OperationCanceledException)
                {
                    _speaker.Flush();
                }
                catch
                {
                }
                finally
                {
                    _speaking = false;
                    _playbackCts = null;
                    _renderer.TargetRms = 0.0;

                    bool stopNow = _stopConversationRequested
                        || LooksLikeFarewell(reply.Text)
                        || IsNoiseOnlyReply(reply.Text);
                    _stopConversationRequested = false;
                    if (stopNow)
                    {
                        _agentBusy = false;
                    }

                    bool workingHandoff = !stopNow && LooksLikeWorkingHandoff(reply.Text);
                    if (workingHandoff)
                    {
                        _handoffHoldUntilUtc = DateTime.UtcNow.AddSeconds(75);
                        AppendLog($"Follow-up suppressed: Muse working handoff detected (holding routines 75s): \"{reply.Text}\"");
                    }
                    else
                    {
                        _handoffHoldUntilUtc = DateTime.MinValue;
                        _photoEnhancingUntilUtc = DateTime.MinValue;
                    }

                    bool actionSuppressesFollowUp = _spotifyDucking.IsPlaying || DateTime.UtcNow < _suppressFollowUpUntilUtc;
                    if (actionSuppressesFollowUp && !stopNow)
                    {
                        AppendLog("Follow-up suppressed: Spotify / WebApp / Uno turn already handled");
                    }

                    bool shouldFollowUp = playedToEnd
                        && !stopNow
                        && !workingHandoff
                        && !actionSuppressesFollowUp
                        && !_faceDown
                        && !_recording
                        && !_agentBusy
                        && !_webAppOverlay.IsVideoPlaying
                        && _ttsQueue.Reader.Count == 0
                        && !ct.IsCancellationRequested;

                    if (shouldFollowUp)
                    {
                        bool isQuestion = LooksLikeQuestion(reply.Text);
                        double timeoutSec = isQuestion ? 12.0 : 7.5;
                        _ = RecordAndSendVoiceNoteAsync(
                            delayBeforeMicMs: 260,
                            noSpeechTimeoutSeconds: timeoutSec,
                            isFollowUp: true,
                            isQuestionFollowUp: isQuestion);
                    }
                    else
                    {
                        ResumeWakeWordIfIdle();
                        if (!workingHandoff && !_agentBusy && !_recording && !_speaking)
                        {
                            TryResumeSpotifyAfterConversation(stopNow ? "conversation_stop" : "speech_finished", fromTtsLoopExit: true);
                        }
                        bool showWorking = !actionSuppressesFollowUp && (_agentBusy || workingHandoff);
                        if (workingHandoff && !actionSuppressesFollowUp)
                        {
                            _lastAgentActivityUtc = DateTime.UtcNow;
                        }
                        Ui(() =>
                        {
                            if (!_recording)
                            {
                                _renderer.CallState = showWorking ? MuseCallState.Working : MuseCallState.Idle;
                                _renderer.StatusText = showWorking
                                    ? (workingHandoff ? $"{_renderer.MuseName} s'en occupe…" : $"{_renderer.MuseName} travaille encore…")
                                    : "En ligne — dis « Hey Patate » ou appuie";
                            }
                        });
                        if (showWorking && !actionSuppressesFollowUp
                            && !_faceDown && !_recording && !_speaking
                            && !_webAppOverlay.IsVideoPlaying
                            && !ct.IsCancellationRequested)
                        {
                            _ = RecordAndSendVoiceNoteAsync(
                                delayBeforeMicMs: 250,
                                noSpeechTimeoutSeconds: 45.0,
                                isThinkingListen: true);
                        }
                    }
                }
                }
                finally
                {
                    _ttsReplyInFlight = false;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void InterruptSpeech()
    {
        try { _playbackCts?.Cancel(); } catch { }
        _speaker.Flush();
        _renderer.TargetRms = 0.0;
    }

    private void OnCanvasMouseDown(object? sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        _idlePresence.NotifyActivity();
        if (_renderer.SettingsOpen)
        {
            _lastSettingsActivityUtc = DateTime.UtcNow;
            _pointerDown = true;
            _downPoint = e.Location;
            _lastDragPoint = e.Location;
            _dragPathLen = 0.0;
            _panelScrolling = false;
            _panelScrollColumn = _renderer.SettingsPanel.HitTestListColumn(e.X, e.Y, ClientSize.Width, ClientSize.Height);
            _downAt = DateTime.UtcNow;
            return;
        }
        if (_renderer.HasOverlayImage) _lastPinnedImageActivityUtc = DateTime.UtcNow;
        if (_renderer.UnoTable is not null) _lastUnoActivityUtc = DateTime.UtcNow;
        _pointerDown = true;
        _downPoint = e.Location;
        _lastDragPoint = e.Location;
        _dragPathLen = 0.0;
        _dragLastDirX = 0;
        _dragLastDirY = 0;
        _dragDirChanges = 0;
        _tickleTriggeredThisDrag = false;
        _downAt = DateTime.UtcNow;
    }

    private void OnCanvasMouseMove(object? sender, MouseEventArgs e)
    {
        if (!_pointerDown || e.Button != MouseButtons.Left) return;
        if (_renderer.SettingsOpen)
        {
            if (_panelScrollColumn < 0) return;
            int dragDy = e.Y - _lastDragPoint.Y;
            _lastDragPoint = e.Location;
            double dist = Math.Sqrt(Math.Pow(e.X - _downPoint.X, 2) + Math.Pow(e.Y - _downPoint.Y, 2));
            if (!_panelScrolling && dist < 14.0) return;
            _panelScrolling = true;
            _renderer.SettingsPanel.ScrollBy(_panelScrollColumn, dragDy, ClientSize.Height);
            _canvas.Invalidate();
            return;
        }
        int dx = e.X - _lastDragPoint.X;
        int dy = e.Y - _lastDragPoint.Y;
        double step = Math.Sqrt(dx * dx + dy * dy);
        if (step < 8.0) return;

        _dragPathLen += step;
        _lastDragPoint = e.Location;

        int dirX = Math.Abs(dx) >= 8 ? Math.Sign(dx) : _dragLastDirX;
        int dirY = Math.Abs(dy) >= 8 ? Math.Sign(dy) : _dragLastDirY;
        if ((_dragLastDirX != 0 && dirX != 0 && dirX != _dragLastDirX)
            || (_dragLastDirY != 0 && dirY != 0 && dirY != _dragLastDirY))
        {
            _dragDirChanges++;
        }
        if (dirX != 0) _dragLastDirX = dirX;
        if (dirY != 0) _dragLastDirY = dirY;

        // Chatouille : cercle ou va-et-vient rapide sur le visage -> fou rire immédiat !
        if (!_tickleTriggeredThisDrag
            && _renderer.IsPaired
            && !_renderer.HasOverlayImage
            && _renderer.UnoTable is null
            && _dragPathLen >= 210.0
            && _dragDirChanges >= 2)
        {
            _tickleTriggeredThisDrag = true;
            _renderer.TriggerTickle(_clock.Elapsed);
            PlayLocalSoundEffect("giggle");
            AppendLog($"Touch gesture: tickle (path={_dragPathLen:F0}px turns={_dragDirChanges})");
        }
    }

    private void OnCanvasMouseUp(object? sender, MouseEventArgs e)
    {
        if (!_pointerDown || e.Button != MouseButtons.Left) return;
        _pointerDown = false;

        if (_renderer.SettingsOpen)
        {
            bool scrolled = _panelScrolling;
            _panelScrollColumn = -1;
            _panelScrolling = false;
            if (!scrolled)
            {
                HandleSettingsPanelTap(e.Location);
            }
            return;
        }

        Point up = e.Location;
        if (MuseCanvasRenderer.QuitButtonRect().Contains(up.X, up.Y))
        {
            if ((DateTime.UtcNow - _lastQuitTap).TotalSeconds < 2.5)
            {
                Close();
            }
            else
            {
                _lastQuitTap = DateTime.UtcNow;
                _renderer.StatusText = "Appuie encore sur × pour quitter";
            }
            return;
        }

        if (_renderer.HasOverlayImage
            && MuseCanvasRenderer.ColoringOverlayButtonRect(ClientSize.Width).Contains(up.X, up.Y))
        {
            if ((DateTime.UtcNow - _lastColoringPrintTapUtc).TotalSeconds < 8.0)
            {
                return;
            }
            MuseLiveLink? link = _liveLink;
            if (link is not null && link.IsConnected && link.DeviceTools.TryGetLastDisplayedImage() is { } lastImg)
            {
                _lastColoringPrintTapUtc = DateTime.UtcNow;
                _renderer.ExtendOverlayImage(_clock.Elapsed, 60.0, "Patate prépare la version coloriage…", pin: true);
                _agentBusy = true;
                _lastAgentActivityUtc = DateTime.UtcNow;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await link.SendColoringPrintRequestAsync(lastImg.Bytes, lastImg.Caption, _appCts.Token).ConfigureAwait(false);
                        AppendLog("Tactile ColoringPrint request sent to Muse.");
                    }
                    catch (Exception ex)
                    {
                        AppendLog($"Tactile ColoringPrint error: {ex.Message}");
                        Ui(() =>
                        {
                            _agentBusy = false;
                            if (_renderer.HasOverlayImage)
                            {
                                _renderer.ExtendOverlayImage(_clock.Elapsed, 10.0, $"Erreur coloriage : {ex.Message}");
                            }
                        });
                    }
                });
            }
            return;
        }

        if (_renderer.HasOverlayImage
            && MuseCanvasRenderer.PrintOverlayButtonRect(ClientSize.Width).Contains(up.X, up.Y))
        {
            MuseLiveLink? link = _liveLink;
            if (link is not null)
            {
                _renderer.ExtendOverlayImage(_clock.Elapsed, 15.0, "Impression en cours (couleur, Letter US)…");
                _ = Task.Run(() =>
                {
                    MusePrintResult res = link.DeviceTools.PrintLastDisplayedImage(color: true, copies: 1);
                    AppendLog($"Tactile PrintImage: ok={res.Ok} msg={res.Message}");
                    Ui(() =>
                    {
                        if (_renderer.HasOverlayImage)
                        {
                            _renderer.ExtendOverlayImage(_clock.Elapsed, 10.0, res.Ok ? "Impression lancée !" : res.Message);
                        }
                        else
                        {
                            _renderer.CaptionText = res.Ok ? "Impression lancée !" : res.Message;
                        }
                    });
                });
            }
            return;
        }

        if ((_renderer.HasOverlayImage || _renderer.UnoTable is not null)
            && MuseCanvasRenderer.CloseOverlayButtonRect(ClientSize.Width).Contains(up.X, up.Y))
        {
            if (_renderer.HasOverlayImage)
            {
                _renderer.ClearOverlayImage();
            }
            else if (_renderer.UnoTable is not null)
            {
                _liveLink?.DeviceTools.CloseUnoGame();
                _renderer.UnoTable = null;
            }
            return;
        }

        if (_renderer.IsPaired && !_renderer.HasOverlayImage && _renderer.InboxCount > 0
            && MuseCanvasRenderer.InboxButtonRect(ClientSize.Width).Contains(up.X, up.Y))
        {
            DeliverInboxMessagesOnTap();
            return;
        }

        if (_renderer.IsPaired && !_renderer.HasOverlayImage && MuseCanvasRenderer.PhotoButtonRect(ClientSize.Width).Contains(up.X, up.Y))
        {
            _ = CaptureAndSendPhotoAsync("front");
            return;
        }

        if (_renderer.IsPaired && !_renderer.HasOverlayImage && _renderer.IsSinging && MuseCanvasRenderer.StopSingButtonRect().Contains(up.X, up.Y))
        {
            StopSingingAndBackgroundPlayer("tap_stop", pauseSpotify: true);
            return;
        }

        if (_renderer.IsPaired && !_renderer.HasOverlayImage && MuseCanvasRenderer.SettingsButtonRect(ClientSize.Width).Contains(up.X, up.Y))
        {
            OpenSettings();
            return;
        }

        if (_renderer.IsPaired && !_renderer.HasOverlayImage && _renderer.UnoTable is null && MuseCanvasRenderer.GamesButtonRect(ClientSize.Width).Contains(up.X, up.Y))
        {
            OpenGamesMenu();
            return;
        }

        if (_renderer.IsPaired && !_renderer.HasOverlayImage && _renderer.UnoTable is null && MuseCanvasRenderer.SpotifyButtonRect(ClientSize.Width).Contains(up.X, up.Y))
        {
            MuseSpotifyClient? sp = _liveLink?.DeviceTools.Spotify;
            if (sp is { IsConnected: true })
            {
                OpenSpotifyPlayerFromPanel();
            }
            else
            {
                OpenSettings(SettingsTab.Spotify);
            }
            return;
        }

        if (_renderer.IsPaired && !_renderer.HasOverlayImage && _renderer.UnoTable is null && _renderer.HungerActive && MuseCanvasRenderer.HungerNeedRect(ClientSize.Width).Contains(up.X, up.Y))
        {
            LaunchFeedGame();
            return;
        }

        if (_renderer.IsPaired && !_renderer.HasOverlayImage && _renderer.UnoTable is null && _renderer.BathroomActive && MuseCanvasRenderer.BathroomNeedRect(ClientSize.Width).Contains(up.X, up.Y))
        {
            LaunchBathroomGame();
            return;
        }

        if (_renderer.IsPaired && !_renderer.HasOverlayImage && _renderer.UnoTable is null && _renderer.HasPendingThought && MuseCanvasRenderer.ThoughtButtonRect().Contains(up.X, up.Y))
        {
            HandleThoughtTap();
            return;
        }

        // Un clic sur l'image (temporaire ou épinglée `keep_open`) la referme pour revenir au visage EVE
        // (les boutons dédiés « Coloriage », « Imprimer » et « Fermer » sont déjà traités au-dessus).
        if (_renderer.HasOverlayImage)
        {
            _renderer.ClearOverlayImage();
            return;
        }

        if (!_renderer.IsPaired) return;
        if (_tickleTriggeredThisDrag) return;

        double dist = Math.Sqrt(Math.Pow(up.X - _downPoint.X, 2) + Math.Pow(up.Y - _downPoint.Y, 2));
        if (dist >= 75.0 || _dragPathLen >= 90.0)
        {
            _renderer.TriggerPet(_clock.Elapsed);
            PlayLocalSoundEffect("wow");
            AppendLog($"Touch gesture: pet (dist={dist:F0}px path={_dragPathLen:F0}px)");
            return;
        }

        if ((DateTime.UtcNow - _downAt).TotalMilliseconds < 380)
        {
            if (_renderer.IsSinging && _finishRecordingTcs is not { Task.IsCompleted: false })
            {
                if (_speaking)
                {
                    InterruptSpeech();
                }
                StopSingingAndBackgroundPlayer("tap_stop_face", pauseSpotify: true);
                return;
            }
            HandleFaceTap();
        }
    }

    private void OpenGamesMenu()
    {
        IReadOnlyList<string>? games = _liveLink?.DeviceTools.ShowGamesMenu();
        AppendLog($"Games menu opened ({games?.Count ?? 0} jeu(x) patate-*)");
    }

    private void RefreshPetNeedIcons()
    {
        DateTime now = DateTime.Now;
        bool hunger;
        bool bathroom;
        try
        {
            hunger = _petStore.IsHungry(now);
            bathroom = _petStore.IsBathroomDue(now);
        }
        catch
        {
            return;
        }
        if (_renderer.HungerActive != hunger || _renderer.BathroomActive != bathroom)
        {
            _renderer.HungerActive = hunger;
            _renderer.BathroomActive = bathroom;
            AppendLog($"Pet needs: hunger={hunger} bathroom={bathroom} energy={_petStore.Energy}/5");
            _canvas.Invalidate();
        }
    }

    private void LaunchFeedGame()
    {
        if (TryLoadWebAppFile(new[] { "patate-magic-recipe", "magic-recipe" }, out string title, out string html, out string slug))
        {
            AppendLog($"Pet hunger icon: launching feed game '{slug}'");
            _liveLink?.DeviceTools.SetCurrentAppSlug(slug);
            _ = _webAppOverlay.ShowHtmlAsync(html, title);
        }
        else
        {
            AppendLog("Pet hunger icon: feed game not found, opening games menu");
            OpenGamesMenu();
        }
    }

    private void LaunchBathroomGame()
    {
        if (MuseDeviceTools.TryLoadGameApp(Path.Combine(_store.StateDirectory, "apps"), "patate-runner", out string slug, out string title, out string html))
        {
            AppendLog($"Pet bathroom icon: launching runner '{slug}'");
            _liveLink?.DeviceTools.SetCurrentAppSlug(slug);
            _ = _webAppOverlay.ShowHtmlAsync(html, title);
        }
        else
        {
            AppendLog("Pet bathroom icon: patate-runner not installed yet, opening games menu");
            OpenGamesMenu();
        }
    }

    private bool TryLoadWebAppFile(string[] slugs, out string title, out string html, out string foundSlug)
    {
        title = "";
        html = "";
        foundSlug = "";
        foreach (string slug in slugs)
        {
            string path = Path.Combine(_store.StateDirectory, "apps", slug + ".html");
            try
            {
                if (!File.Exists(path)) continue;
                html = File.ReadAllText(path, System.Text.Encoding.UTF8);
                if (string.IsNullOrWhiteSpace(html)) continue;
                foundSlug = slug;
                title = MuseDeviceTools.ExtractHtmlTitle(html) ?? MuseDeviceTools.PrettifyGameSlug(slug);
                return true;
            }
            catch
            {
            }
        }
        return false;
    }

    private void OpenSettings(SettingsTab? tab = null)
    {
        _lastSettingsActivityUtc = DateTime.UtcNow;
        if (_webAppOverlay.IsOpen)
        {
            _webAppOverlay.CloseApp();
        }
        _renderer.ClearOverlayImage();
        if (tab.HasValue)
        {
            _renderer.SettingsPanel.ActiveTab = tab.Value;
        }
        _renderer.SettingsPanel.ClearDeleteConfirm();
        _renderer.SettingsPanel.RevealMetaApiKey = false;
        _renderer.SettingsPanel.RevealSpotifyClientId = false;
        _renderer.SettingsPanel.Refresh(AppendLog, _liveLink?.DeviceTools.Routines, _liveLink?.DeviceTools.Spotify, _liveLink?.DeviceTools.TvDevices);
        _renderer.SettingsOpen = true;
        AppendLog($"Settings opened (tab={_renderer.SettingsPanel.ActiveTab})");
        _canvas.Invalidate();
    }

    private void HandleSettingsPanelTap(Point at)
    {
        SettingsHit hit = _renderer.SettingsPanel.HitTest(at.X, at.Y, ClientSize.Width, ClientSize.Height);
        if (hit.Kind is not (SettingsHitKind.RoutineDelete or SettingsHitKind.SpotifyDeleteFavorite or SettingsHitKind.TvSavedDelete))
        {
            _renderer.SettingsPanel.ClearDeleteConfirm();
        }
        switch (hit.Kind)
        {
            case SettingsHitKind.Close:
                _renderer.SettingsPanel.RevealMetaApiKey = false;
                _renderer.SettingsPanel.RevealSpotifyClientId = false;
                _renderer.SettingsOpen = false;
                break;
            case SettingsHitKind.TabTv:
                _renderer.SettingsPanel.RevealMetaApiKey = false;
                _renderer.SettingsPanel.RevealSpotifyClientId = false;
                _renderer.SettingsPanel.ActiveTab = SettingsTab.Tv;
                _renderer.SettingsPanel.SyncTvState(_liveLink?.DeviceTools.TvDevices);
                break;
            case SettingsHitKind.TvDetect:
                DetectTvsInBackground();
                break;
            case SettingsHitKind.TvDetectedAdd:
                AddOrUpdateDetectedTvFromPanel(hit.DeviceNumber);
                break;
            case SettingsHitKind.TvSavedPairOrTest:
                PairOrTestSavedTvFromPanel(hit.TargetId);
                break;
            case SettingsHitKind.TvSavedRename:
                RenameSavedTvFromDialog(hit.TargetId);
                break;
            case SettingsHitKind.TvSavedDelete:
                DeleteSavedTvFromPanel(hit.TargetId);
                break;
            case SettingsHitKind.TabHead:
                _renderer.SettingsPanel.RevealMetaApiKey = false;
                _renderer.SettingsPanel.RevealSpotifyClientId = false;
                _renderer.SettingsPanel.ActiveTab = SettingsTab.Head;
                _renderer.SettingsPanel.SyncHeadState();
                break;
            case SettingsHitKind.HeadEdit:
                EditHeadHostFromDialog();
                break;
            case SettingsHitKind.HeadPaste:
                PasteHeadHostFromClipboard();
                break;
            case SettingsHitKind.HeadTest:
                TestHeadServerInBackground();
                break;
            case SettingsHitKind.HeadGoRest:
                SendHeadQuickActionInBackground("Repos (+45°)", head => head.SendSleepModeAsync(false, _appCts.Token));
                break;
            case SettingsHitKind.HeadGoSleep:
                SendHeadQuickActionInBackground("Dormir (OFF)", head => head.SendSleepModeAsync(true, _appCts.Token));
                break;
            case SettingsHitKind.HeadRelax:
                SendHeadQuickActionInBackground("Couper PWM", head => head.SendRelaxAsync(_appCts.Token));
                break;
            case SettingsHitKind.TabAudio:
                _renderer.SettingsPanel.RevealMetaApiKey = false;
                _renderer.SettingsPanel.RevealSpotifyClientId = false;
                _renderer.SettingsPanel.ActiveTab = SettingsTab.Audio;
                _renderer.SettingsPanel.Refresh(AppendLog, _liveLink?.DeviceTools.Routines, _liveLink?.DeviceTools.Spotify, _liveLink?.DeviceTools.TvDevices);
                break;
            case SettingsHitKind.TabStt:
            case SettingsHitKind.SttToggle:
                _renderer.SettingsPanel.RevealSpotifyClientId = false;
                _renderer.SettingsPanel.ActiveTab = SettingsTab.Stt;
                _renderer.SettingsPanel.Refresh(AppendLog, _liveLink?.DeviceTools.Routines, _liveLink?.DeviceTools.Spotify, _liveLink?.DeviceTools.TvDevices);
                break;
            case SettingsHitKind.TabRoutines:
                _renderer.SettingsPanel.RevealMetaApiKey = false;
                _renderer.SettingsPanel.RevealSpotifyClientId = false;
                _renderer.SettingsPanel.ActiveTab = SettingsTab.Routines;
                _renderer.SettingsPanel.Refresh(AppendLog, _liveLink?.DeviceTools.Routines, _liveLink?.DeviceTools.Spotify, _liveLink?.DeviceTools.TvDevices);
                break;
            case SettingsHitKind.TabSpotify:
                _renderer.SettingsPanel.RevealMetaApiKey = false;
                _renderer.SettingsPanel.ActiveTab = SettingsTab.Spotify;
                _renderer.SettingsPanel.Refresh(AppendLog, _liveLink?.DeviceTools.Routines, _liveLink?.DeviceTools.Spotify, _liveLink?.DeviceTools.TvDevices);
                RefreshSpotifyPlaylistNamesInBackground();
                break;
            case SettingsHitKind.SpotifyPasteClientId:
                PasteSpotifyClientIdFromClipboard();
                break;
            case SettingsHitKind.SpotifyToggleRevealClientId:
                _renderer.SettingsPanel.RevealSpotifyClientId = !_renderer.SettingsPanel.RevealSpotifyClientId;
                break;
            case SettingsHitKind.SpotifyConnect:
                ConnectSpotifyFromPanel();
                break;
            case SettingsHitKind.SpotifyDisconnect:
                DisconnectSpotifyFromPanel();
                break;
            case SettingsHitKind.SpotifyPastePlaylist:
                PasteSpotifyPlaylistFromClipboard();
                break;
            case SettingsHitKind.SpotifyPlayFavorite:
                PlaySpotifyFavoriteFromPanel(hit.TargetId);
                break;
            case SettingsHitKind.SpotifyDeleteFavorite:
                DeleteSpotifyFavoriteFromPanel(hit.TargetId);
                break;
            case SettingsHitKind.SpotifyOpenPlayer:
                OpenSpotifyPlayerFromPanel();
                break;
            case SettingsHitKind.Speaker:
                SwitchPanelSpeaker(hit.DeviceNumber);
                break;
            case SettingsHitKind.Mic:
                SwitchPanelMic(hit.DeviceNumber);
                break;
            case SettingsHitKind.TestSound:
                TestPanelSound();
                break;
            case SettingsHitKind.ResetAudio:
                ResetAudioDevicesInBackground();
                break;
            case SettingsHitKind.Reconnect:
                ReconnectFromPanel();
                break;
            case SettingsHitKind.Update:
                UpdateButtonTapped();
                break;
            case SettingsHitKind.PendingDeliver:
                _renderer.SettingsOpen = false;
                TryDeliverPendingRoutine(playChime: false);
                break;
            case SettingsHitKind.PendingDismiss:
                DismissPendingFromPanel();
                break;
            case SettingsHitKind.RoutinesFilterAll:
                _renderer.SettingsPanel.RoutinesFilter = RoutinesFilterKind.All;
                _renderer.SettingsPanel.ResetRoutinesScroll();
                break;
            case SettingsHitKind.RoutinesFilterRoutines:
                _renderer.SettingsPanel.RoutinesFilter = RoutinesFilterKind.Routines;
                _renderer.SettingsPanel.ResetRoutinesScroll();
                break;
            case SettingsHitKind.RoutinesFilterCommands:
                _renderer.SettingsPanel.RoutinesFilter = RoutinesFilterKind.Commands;
                _renderer.SettingsPanel.ResetRoutinesScroll();
                break;
            case SettingsHitKind.RoutineToggle:
                ToggleRoutineFromPanel(hit.TargetId);
                break;
            case SettingsHitKind.RoutineTest:
                TestRoutineFromPanel(hit.TargetId);
                break;
            case SettingsHitKind.RoutineDelete:
                DeleteRoutineFromPanel(hit.TargetId);
                break;
            case SettingsHitKind.SttPrimaryLocal:
                MuseAudioSelection.SetSttPrimary(SttProviderKind.Local);
                _renderer.SettingsPanel.SyncSttState();
                _renderer.SettingsPanel.ShowNotice($"Priorité : {MuseAudioSelection.DescribeFallbackChain()}");
                AppendLog($"Settings: sttPrimary -> Local ({MuseAudioSelection.DescribeFallbackChain()})");
                break;
            case SettingsHitKind.SttPrimaryMeta:
                MuseAudioSelection.SetSttPrimary(SttProviderKind.Meta);
                _renderer.SettingsPanel.SyncSttState();
                _renderer.SettingsPanel.ShowNotice($"Priorité : {MuseAudioSelection.DescribeFallbackChain()}");
                AppendLog($"Settings: sttPrimary -> Meta ({MuseAudioSelection.DescribeFallbackChain()})");
                break;
            case SettingsHitKind.SttLocalToggle:
                TogglePcSttFromPanel();
                break;
            case SettingsHitKind.SttLocalPaste:
                PasteLocalSttIpFromClipboard();
                break;
            case SettingsHitKind.SttLocalTest:
                TestLocalSttServerInBackground();
                break;
            case SettingsHitKind.SttMetaToggle:
                ToggleMetaAsrFromPanel();
                break;
            case SettingsHitKind.SttMetaPaste:
                PasteMetaApiKeyFromClipboard();
                break;
            case SettingsHitKind.SttMetaToggleReveal:
                _renderer.SettingsPanel.RevealMetaApiKey = !_renderer.SettingsPanel.RevealMetaApiKey;
                break;
            case SettingsHitKind.SttMetaBudgetDown:
                MuseAudioSelection.SetMetaAsrMonthlyBudgetUsd(MuseAudioSelection.MetaAsrMonthlyBudgetUsd - 1.0);
                _renderer.SettingsPanel.SyncSttState();
                _renderer.SettingsPanel.ShowNotice($"Budget max Meta : {MuseAudioSelection.MetaAsrMonthlyBudgetUsd:F0} $ / mois");
                break;
            case SettingsHitKind.SttMetaBudgetUp:
                MuseAudioSelection.SetMetaAsrMonthlyBudgetUsd(MuseAudioSelection.MetaAsrMonthlyBudgetUsd + 1.0);
                _renderer.SettingsPanel.SyncSttState();
                _renderer.SettingsPanel.ShowNotice($"Budget max Meta : {MuseAudioSelection.MetaAsrMonthlyBudgetUsd:F0} $ / mois");
                break;
            case SettingsHitKind.SttWakeCollect:
                LaunchWakeCollectorFromPanel();
                break;
            default:
                return;
        }
        _canvas.Invalidate();
    }

    private void DetectTvsInBackground()
    {
        MuseDeviceTools? tools = _liveLink?.DeviceTools;
        if (tools is null || _renderer.SettingsPanel.TvScanning) return;
        _renderer.SettingsPanel.TvScanning = true;
        _renderer.SettingsPanel.TvStatusLine = "Recherche des TV Samsung et Google TV sur le réseau…";
        _canvas.Invalidate();
        _ = Task.Run(async () =>
        {
            try
            {
                IReadOnlyList<MuseTvDiscoveryEntry> found = await tools.TvDevices
                    .DiscoverLanTvsAsync(tools.Chromecast, tools.SamsungTv, _appCts.Token)
                    .ConfigureAwait(false);
                Ui(() =>
                {
                    _renderer.SettingsPanel.TvScanning = false;
                    _renderer.SettingsPanel.SetDetectedTvs(found);
                    _renderer.SettingsPanel.TvStatusLine = found.Count == 0
                        ? "Aucune TV détectée (vérifie qu'elles sont allumées sur le même LAN/Wi-Fi)."
                        : $"{found.Count} TV détectée(s) — touche « + Ajouter » ou « Mettre à jour ».";
                    _renderer.SettingsPanel.ShowNotice($"{found.Count} TV détectée(s)");
                    _canvas.Invalidate();
                });
            }
            catch (Exception ex)
            {
                Ui(() =>
                {
                    _renderer.SettingsPanel.TvScanning = false;
                    _renderer.SettingsPanel.TvStatusLine = $"Erreur scan TV : {ex.Message}";
                    _canvas.Invalidate();
                });
            }
        });
    }

    private void AddOrUpdateDetectedTvFromPanel(int detectedIndex)
    {
        MuseDeviceTools? tools = _liveLink?.DeviceTools;
        if (tools is null) return;
        IReadOnlyList<MuseTvDiscoveryEntry> list = _renderer.SettingsPanel.DetectedTvs;
        if (detectedIndex < 0 || detectedIndex >= list.Count) return;
        MuseTvDiscoveryEntry entry = list[detectedIndex];

        try
        {
            MuseTvDevice saved = tools.TvDevices.Upsert(new MuseTvDevice
            {
                Id = entry.AlreadySavedId ?? "",
                Name = entry.Name,
                Type = entry.Type,
                Ip = entry.IpAddress,
                Mac = entry.MacAddress,
                AutoPowerOn = entry.Type == MuseTvDevice.TypeSamsung,
            });
            _renderer.SettingsPanel.SyncTvState(tools.TvDevices);
            _renderer.SettingsPanel.ShowNotice($"« {saved.Name} » enregistrée — vérification/association…");
            _canvas.Invalidate();
            PairOrTestSavedTvFromPanel(saved.Id);
        }
        catch (Exception ex)
        {
            _renderer.SettingsPanel.ShowNotice($"Erreur ajout TV : {ex.Message}");
            _canvas.Invalidate();
        }
    }

    private void PairOrTestSavedTvFromPanel(string? tvId)
    {
        MuseDeviceTools? tools = _liveLink?.DeviceTools;
        if (tools is null || string.IsNullOrWhiteSpace(tvId)) return;
        MuseTvDevice? device = tools.TvDevices.GetById(tvId);
        if (device is null) return;

        if (device.IsSamsung)
        {
            _renderer.SettingsPanel.TvStatusLine = $"Association Samsung « {device.Name} » : accepte le popup sur la TV…";
            _canvas.Invalidate();
            _ = Task.Run(async () =>
            {
                var (ok, msg, _) = await tools.SamsungTv.PairAsync(device.Ip, device.TokenFile, _appCts.Token).ConfigureAwait(false);
                if (ok) tools.TvDevices.SetPaired(device.Id, true);
                Ui(() =>
                {
                    _renderer.SettingsPanel.SyncTvState(tools.TvDevices);
                    _renderer.SettingsPanel.TvStatusLine = msg;
                    _renderer.SettingsPanel.ShowNotice(msg);
                    AppendLog($"Settings TV pair Samsung '{device.Name}' ok={ok}: {msg}");
                    _canvas.Invalidate();
                });
            });
        }
        else
        {
            _renderer.SettingsPanel.TvStatusLine = $"Test ADB sur « {device.Name} » ({device.Ip}:5555)…";
            _canvas.Invalidate();
            _ = Task.Run(async () =>
            {
                MuseTvLaunchResult res = await tools.AndroidTvAdb.TestConnectionAsync(device.Name, device.Ip, _appCts.Token).ConfigureAwait(false);
                if (res.Ok) tools.TvDevices.SetPaired(device.Id, true);
                Ui(() =>
                {
                    _renderer.SettingsPanel.SyncTvState(tools.TvDevices);
                    _renderer.SettingsPanel.TvStatusLine = res.Message;
                    _renderer.SettingsPanel.ShowNotice(res.Message);
                    AppendLog($"Settings TV test ADB '{device.Name}' ok={res.Ok}: {res.Message}");
                    _canvas.Invalidate();
                });
            });
        }
    }

    private void RenameSavedTvFromDialog(string? tvId)
    {
        MuseTvDeviceStore? store = _liveLink?.DeviceTools.TvDevices;
        if (store is null || string.IsNullOrWhiteSpace(tvId)) return;
        MuseTvDevice? device = store.GetById(tvId);
        if (device is null) return;

        using var dlg = new Form
        {
            Text = "Renommer la TV",
            Width = 420,
            Height = 180,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            StartPosition = FormStartPosition.CenterParent,
            MaximizeBox = false,
            MinimizeBox = false,
            TopMost = true,
            BackColor = Color.FromArgb(20, 26, 40),
            ForeColor = Color.White,
        };
        var label = new Label
        {
            Text = "Nom utilisé par Patate (ex. Samsung Frame, Télé du bas) :",
            Left = 18,
            Top = 16,
            Width = 370,
            Height = 24,
            Font = new Font("Segoe UI", 10f),
        };
        var box = new TextBox
        {
            Text = device.Name,
            Left = 18,
            Top = 48,
            Width = 368,
            Font = new Font("Segoe UI", 13f),
        };
        var okBtn = new Button
        {
            Text = "Enregistrer",
            DialogResult = DialogResult.OK,
            Left = 176,
            Top = 94,
            Width = 105,
            Height = 36,
            BackColor = Color.FromArgb(46, 98, 200),
            ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat,
        };
        var cancelBtn = new Button
        {
            Text = "Annuler",
            DialogResult = DialogResult.Cancel,
            Left = 291,
            Top = 94,
            Width = 95,
            Height = 36,
            BackColor = Color.FromArgb(45, 52, 68),
            ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat,
        };
        dlg.Controls.AddRange(new Control[] { label, box, okBtn, cancelBtn });
        dlg.AcceptButton = okBtn;
        dlg.CancelButton = cancelBtn;

        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        MuseTvDevice? updated = store.Rename(device.Id, box.Text);
        if (updated is not null)
        {
            _renderer.SettingsPanel.SyncTvState(store);
            _renderer.SettingsPanel.ShowNotice($"TV renommée en « {updated.Name} »");
            _canvas.Invalidate();
        }
    }

    private void DeleteSavedTvFromPanel(string? tvId)
    {
        MuseTvDeviceStore? store = _liveLink?.DeviceTools.TvDevices;
        if (store is null || string.IsNullOrWhiteSpace(tvId)) return;
        if (!_renderer.SettingsPanel.ConsumeOrArmDeleteConfirm("tv:" + tvId))
        {
            _renderer.SettingsPanel.ShowNotice("Appuie une 2ᵉ fois pour confirmer la suppression");
            return;
        }
        if (store.Delete(tvId))
        {
            _renderer.SettingsPanel.SyncTvState(store);
            _renderer.SettingsPanel.ShowNotice("TV supprimée");
            AppendLog($"Settings TV '{tvId}' deleted");
            _canvas.Invalidate();
        }
    }

    private void EditHeadHostFromDialog()
    {
        (string curHost, int curPort) = MuseHeadController.ResolveEndpoint();
        using var dlg = new Form
        {
            Text = "Adresse IP du Robot Controller",
            Width = 440,
            Height = 190,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            StartPosition = FormStartPosition.CenterParent,
            MaximizeBox = false,
            MinimizeBox = false,
            TopMost = true,
            BackColor = Color.FromArgb(20, 26, 40),
            ForeColor = Color.White,
        };
        var label = new Label
        {
            Text = "Hôte ou IP (ex. 192.168.0.137 ou 192.168.0.137:9080) :",
            Left = 18,
            Top = 16,
            Width = 390,
            Height = 24,
            Font = new Font("Segoe UI", 10f),
        };
        var box = new TextBox
        {
            Text = curPort == MuseHeadController.DefaultPort ? curHost : $"{curHost}:{curPort}",
            Left = 18,
            Top = 48,
            Width = 388,
            Font = new Font("Segoe UI", 13f),
        };
        var okBtn = new Button
        {
            Text = "Enregistrer",
            DialogResult = DialogResult.OK,
            Left = 196,
            Top = 98,
            Width = 105,
            Height = 36,
            BackColor = Color.FromArgb(46, 98, 200),
            ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat,
        };
        var cancelBtn = new Button
        {
            Text = "Annuler",
            DialogResult = DialogResult.Cancel,
            Left = 311,
            Top = 98,
            Width = 95,
            Height = 36,
            BackColor = Color.FromArgb(45, 52, 68),
            ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat,
        };
        dlg.Controls.AddRange(new Control[] { label, box, okBtn, cancelBtn });
        dlg.AcceptButton = okBtn;
        dlg.CancelButton = cancelBtn;

        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        ApplyHeadEndpoint(box.Text);
    }

    private void PasteHeadHostFromClipboard()
    {
        try
        {
            string clip = Clipboard.ContainsText() ? Clipboard.GetText().Trim() : "";
            if (string.IsNullOrWhiteSpace(clip))
            {
                _renderer.SettingsPanel.ShowNotice("Presse-papiers vide");
                return;
            }
            ApplyHeadEndpoint(clip);
        }
        catch (Exception ex)
        {
            _renderer.SettingsPanel.ShowNotice($"Erreur collage : {ex.Message}");
        }
    }

    private void ApplyHeadEndpoint(string raw)
    {
        if (!MuseHeadController.TryParseHostAndPort(raw, out string host, out int port))
        {
            _renderer.SettingsPanel.ShowNotice("IP / hôte invalide");
            return;
        }
        try
        {
            MuseHeadController.SaveMotionConfig(host, port);
            _renderer.SettingsPanel.SyncHeadState();
            _renderer.SettingsPanel.HeadTestOk = false;
            _renderer.SettingsPanel.HeadTestStatus = "Adresse enregistrée — touche « Tester »";
            _renderer.SettingsPanel.ShowNotice($"Robot Controller : {host}:{port}");
            AppendLog($"Settings: motion.json -> {host}:{port}");
        }
        catch (Exception ex)
        {
            _renderer.SettingsPanel.ShowNotice($"Erreur sauvegarde : {ex.Message}");
        }
    }

    private void TestHeadServerInBackground()
    {
        _renderer.SettingsPanel.SyncHeadState();
        string endpoint = _renderer.SettingsPanel.HeadEndpointLabel;
        _renderer.SettingsPanel.HeadTestOk = false;
        _renderer.SettingsPanel.HeadTestStatus = $"Test de {endpoint}…";
        _renderer.SettingsPanel.ShowNotice("Test du Robot Controller…");
        _ = Task.Run(async () =>
        {
            MuseHeadController? head = _liveLink?.DeviceTools.Head;
            if (head is null) return;
            MuseHeadCommandResult res = await head.PingAsync(_appCts.Token).ConfigureAwait(false);
            string status;
            if (res.Connected)
            {
                status = $"OK — {res.ReplyOrReason}";
            }
            else
            {
                status = $"Échec : {res.ReplyOrReason}";
            }
            AppendLog($"Settings: head ping {endpoint} connected={res.Connected} ({res.ReplyOrReason})");
            Ui(() =>
            {
                _renderer.SettingsPanel.HeadTestOk = res.Connected;
                _renderer.SettingsPanel.HeadTestStatus = status;
                _renderer.SettingsPanel.ShowNotice(res.Connected ? "Robot Controller OK" : "Robot Controller inaccessible");
                if (_renderer.SettingsOpen) _canvas.Invalidate();
            });
        });
    }

    private void SendHeadQuickActionInBackground(string label, Func<MuseHeadController, Task<MuseHeadCommandResult>> action)
    {
        _renderer.SettingsPanel.ShowNotice($"{label}…");
        _ = Task.Run(async () =>
        {
            MuseHeadController? head = _liveLink?.DeviceTools.Head;
            if (head is null) return;
            MuseHeadCommandResult res = await action(head).ConfigureAwait(false);
            AppendLog($"Settings: head action {label} connected={res.Connected} ({res.ReplyOrReason})");
            Ui(() =>
            {
                _renderer.SettingsPanel.HeadTestOk = res.Connected;
                _renderer.SettingsPanel.HeadTestStatus = res.Connected
                    ? $"{label} OK — {res.ReplyOrReason}"
                    : $"{label} échec : {res.ReplyOrReason}";
                _renderer.SettingsPanel.ShowNotice(res.Connected ? $"{label} envoyé" : res.ReplyOrReason);
                if (_renderer.SettingsOpen) _canvas.Invalidate();
            });
        });
    }

    private void PasteLocalSttIpFromClipboard()
    {
        try
        {
            string clip = Clipboard.ContainsText() ? Clipboard.GetText().Trim() : "";
            if (string.IsNullOrWhiteSpace(clip))
            {
                _renderer.SettingsPanel.ShowNotice("Presse-papiers vide");
                return;
            }
            if (!MuseAudioSelection.SetPcSttUrl(clip))
            {
                _renderer.SettingsPanel.ShowNotice("IP / URL invalide dans le presse-papiers");
                return;
            }
            _renderer.SettingsPanel.SyncSttState();
            _renderer.SettingsPanel.LocalTestStatus = "IP collée — clique sur « Tester »";
            _renderer.SettingsPanel.LocalTestOk = false;
            _renderer.SettingsPanel.ShowNotice($"Serveur local : {MuseAudioSelection.PcSttHostLabel}");
            AppendLog($"Settings: pcSttUrl pasted -> {MuseAudioSelection.PcSttUrl}");
        }
        catch (Exception ex)
        {
            _renderer.SettingsPanel.ShowNotice($"Erreur collage : {ex.Message}");
        }
    }

    private void TestLocalSttServerInBackground()
    {
        string healthUrl = MuseAudioSelection.PcSttHealthUrl;
        _renderer.SettingsPanel.LocalTestStatus = $"Test de {MuseAudioSelection.PcSttHostLabel}…";
        _renderer.SettingsPanel.LocalTestOk = false;
        _renderer.SettingsPanel.ShowNotice("Test du serveur local…");
        _ = Task.Run(async () =>
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromMilliseconds(2500) };
                using var resp = await http.GetAsync(healthUrl, _appCts.Token).ConfigureAwait(false);
                string body = await resp.Content.ReadAsStringAsync(_appCts.Token).ConfigureAwait(false);
                sw.Stop();
                if (!resp.IsSuccessStatusCode)
                {
                    Ui(() =>
                    {
                        _renderer.SettingsPanel.LocalTestOk = false;
                        _renderer.SettingsPanel.LocalTestStatus = $"Erreur HTTP {(int)resp.StatusCode} ({sw.ElapsedMilliseconds} ms)";
                        _renderer.SettingsPanel.ShowNotice("Serveur local en erreur");
                        if (_renderer.SettingsOpen) _canvas.Invalidate();
                    });
                    return;
                }
                string model = "";
                string runtime = "";
                try
                {
                    using var doc = System.Text.Json.JsonDocument.Parse(body);
                    model = doc.RootElement.TryGetProperty("model", out var m) ? (m.GetString() ?? "") : "";
                    runtime = doc.RootElement.TryGetProperty("runtime", out var r) ? (r.GetString() ?? "") : "";
                }
                catch { }
                string okMsg = $"OK ({sw.ElapsedMilliseconds} ms) — {runtime} · {model}".Trim();
                AppendLog($"Settings: local STT test {okMsg}");
                Ui(() =>
                {
                    _renderer.SettingsPanel.LocalTestOk = true;
                    _renderer.SettingsPanel.LocalTestStatus = okMsg;
                    _renderer.SettingsPanel.ShowNotice("Serveur local OK !");
                    if (_renderer.SettingsOpen) _canvas.Invalidate();
                });
            }
            catch (Exception ex)
            {
                sw.Stop();
                AppendLog($"Settings: local STT test failed ({healthUrl}): {ex.Message}");
                Ui(() =>
                {
                    _renderer.SettingsPanel.LocalTestOk = false;
                    _renderer.SettingsPanel.LocalTestStatus = $"Injoignable ({sw.ElapsedMilliseconds} ms) — PC éteint ou pare-feu ?";
                    _renderer.SettingsPanel.ShowNotice("Serveur local injoignable");
                    if (_renderer.SettingsOpen) _canvas.Invalidate();
                });
            }
        });
    }

    private void ToggleMetaAsrFromPanel()
    {
        bool next = !MuseAudioSelection.MetaAsrEnabled;
        if (next && !MuseAudioSelection.HasMetaAsrApiKey)
        {
            _renderer.SettingsPanel.ShowNotice("Colle d'abord ta clé API Meta pour l'activer");
            return;
        }
        MuseAudioSelection.SetMetaAsrEnabled(next);
        _renderer.SettingsPanel.SyncSttState();
        _renderer.SettingsPanel.ShowNotice(next
            ? $"Meta Voice activé ({MuseAudioSelection.DescribeFallbackChain()})"
            : $"Meta Voice désactivé ({MuseAudioSelection.DescribeFallbackChain()})");
        AppendLog($"Settings: metaAsrEnabled -> {next} (chain={MuseAudioSelection.DescribeFallbackChain()})");
    }

    private void PasteMetaApiKeyFromClipboard()
    {
        try
        {
            string clip = Clipboard.ContainsText() ? Clipboard.GetText().Trim() : "";
            if (string.IsNullOrWhiteSpace(clip))
            {
                _renderer.SettingsPanel.ShowNotice("Presse-papiers vide");
                return;
            }
            // Nettoie si l'utilisateur a copié toute la ligne "MODEL_API_KEY=..."
            if (clip.StartsWith("MODEL_API_KEY=", StringComparison.OrdinalIgnoreCase))
            {
                clip = clip["MODEL_API_KEY=".Length..].Trim().Trim('"', '\'');
            }
            MuseAudioSelection.SetMetaAsrApiKey(clip, autoEnableIfPresent: true);
            _renderer.SettingsPanel.SyncSttState();
            _renderer.SettingsPanel.ShowNotice($"Clé Meta enregistrée ({MuseAudioSelection.MaskApiKey(clip)})");
            AppendLog($"Settings: metaAsrApiKey updated (len={clip.Length}, chain={MuseAudioSelection.DescribeFallbackChain()})");
        }
        catch (Exception ex)
        {
            _renderer.SettingsPanel.ShowNotice($"Erreur collage : {ex.Message}");
        }
    }

    private void LaunchWakeCollectorFromPanel()
    {
        _renderer.SettingsPanel.RevealMetaApiKey = false;
        _renderer.SettingsOpen = false;
        _wakeListener?.Pause();
        AppendLog("WakeCollect: launching 5-trial collector from Settings");
        try
        {
            using var form = new MuseWakeCollectorForm(_store.StateDirectory, trialCount: 5, sharedMic: _wakeListener, log: AppendLog);
            form.ShowDialog(this);
        }
        finally
        {
            ResumeWakeWordIfIdle();
            _canvas.Invalidate();
        }
    }

    private void DismissPendingFromPanel()
    {
        MuseRoutineStore? store = _liveLink?.DeviceTools.Routines;
        if (store is null) return;
        store.ClearPending();
        _renderer.HasPendingAnnouncement = false;
        _renderer.SettingsPanel.Refresh(AppendLog, store);
        _renderer.SettingsPanel.ShowNotice("Annonce en attente ignorée");
        AppendLog("Settings: pending announcement dismissed");
    }

    private void ToggleRoutineFromPanel(string? routineId)
    {
        if (string.IsNullOrWhiteSpace(routineId)) return;
        MuseRoutineStore? store = _liveLink?.DeviceTools.Routines;
        if (store is null) return;
        MuseRoutine? current = store.List().FirstOrDefault(r => string.Equals(r.Id, routineId, StringComparison.OrdinalIgnoreCase));
        if (current is null) return;
        bool next = !current.Enabled;
        store.SetEnabled(routineId, next);
        if (!next && store.GetActivePending(DateTime.Now) is null)
        {
            _renderer.HasPendingAnnouncement = false;
        }
        _renderer.SettingsPanel.Refresh(AppendLog, store);
        _renderer.SettingsPanel.ShowNotice(next ? $"« {current.Label} » activée" : $"« {current.Label} » en pause");
        AppendLog($"Settings: routine '{routineId}' enabled -> {next}");
    }

    private void TestRoutineFromPanel(string? routineId)
    {
        if (string.IsNullOrWhiteSpace(routineId)) return;
        MuseLiveLink? link = _liveLink;
        if (link is null || !link.IsConnected || !link.IsRegistered)
        {
            _renderer.SettingsPanel.ShowNotice("Patate n'est pas encore connecté");
            return;
        }
        MuseRoutine? routine = link.DeviceTools.Routines.List()
            .FirstOrDefault(r => string.Equals(r.Id, routineId, StringComparison.OrdinalIgnoreCase));
        if (routine is null) return;
        if (Interlocked.CompareExchange(ref _routineInProgress, 1, 0) != 0)
        {
            _renderer.SettingsPanel.ShowNotice("Une routine est déjà en cours…");
            return;
        }

        _renderer.SettingsOpen = false;
        AppendLog($"Settings: manual test routine id={routine.Id} label='{routine.Label}'");
        _wakeListener?.Pause();
        _agentBusy = true;
        _lastAgentActivityUtc = DateTime.UtcNow;
        _renderer.WakeUp(_clock.Elapsed);
        _renderer.CallState = MuseCallState.Working;
        _renderer.StatusText = $"{routine.Label}…";
        _ = Task.Run(() => SendRoutineNowAsync(link, routine, fromPending: false));
    }

    private void DeleteRoutineFromPanel(string? routineId)
    {
        if (string.IsNullOrWhiteSpace(routineId)) return;
        MuseRoutineStore? store = _liveLink?.DeviceTools.Routines;
        if (store is null) return;
        if (!_renderer.SettingsPanel.ConsumeOrArmDeleteConfirm(routineId))
        {
            _renderer.SettingsPanel.ShowNotice("Appuie une 2ᵉ fois pour confirmer la suppression");
            return;
        }
        if (store.Delete(routineId))
        {
            if (store.GetActivePending(DateTime.Now) is null)
            {
                _renderer.HasPendingAnnouncement = false;
            }
            _renderer.SettingsPanel.Refresh(AppendLog, store);
            _renderer.SettingsPanel.ShowNotice($"Routine « {routineId} » supprimée");
            AppendLog($"Settings: routine '{routineId}' deleted");
        }
    }

    private void ReconnectFromPanel()
    {
        _renderer.SettingsPanel.ShowNotice("Reconnexion en cours…");
        AppendLog("Settings: manual reconnect");
        ReinitAudioAndReconnect();
    }

    private bool IsCalmForRoutine() =>
        !_recording && !_speaking && !_agentBusy && !_faceDown
        && DateTime.UtcNow >= _handoffHoldUntilUtc
        && !_webAppOverlay.IsOpen && !_renderer.SettingsOpen
        && _renderer.UnoTable is null
        && !_renderer.HasOverlayImage;

    private void SyncPendingAnnouncementState(MuseLiveLink link, DateTime localNow)
    {
        bool hadPendingUi = _renderer.HasPendingAnnouncement;
        MusePendingRoutine? active = link.DeviceTools.Routines.GetActivePending(localNow);
        if (active is null)
        {
            if (hadPendingUi)
            {
                _renderer.HasPendingAnnouncement = false;
                if (_renderer.CallState == MuseCallState.Idle)
                {
                    _renderer.StatusText = _wakeListener is not null
                        ? "En ligne — dis « Hey Patate » ou appuie"
                        : "En ligne — appuie pour parler";
                }
                AppendLog("Pending routine expired -> returning to normal blue face");
                _canvas.Invalidate();
            }
            return;
        }

        if (!hadPendingUi)
        {
            _renderer.HasPendingAnnouncement = true;
            if (_renderer.CallState == MuseCallState.Idle)
            {
                _renderer.StatusText = $"J'ai quelque chose à te dire ! ({active.Label})";
            }
            _canvas.Invalidate();
        }
    }

    private bool TryDeliverPendingRoutine(bool playChime)
    {
        MuseLiveLink? link = _liveLink;
        if (link is null || !link.IsConnected || !link.IsRegistered)
        {
            return false;
        }

        MusePendingRoutine? pending = link.DeviceTools.Routines.ConsumePending(DateTime.Now);
        if (_renderer.HasPendingAnnouncement)
        {
            _renderer.HasPendingAnnouncement = false;
            _canvas.Invalidate();
        }
        if (pending is null)
        {
            return false;
        }

        if (Interlocked.CompareExchange(ref _routineInProgress, 1, 0) != 0)
        {
            // Rare : une routine est déjà en transit, on ne lance pas d'écoute concurrente
            return true;
        }

        AppendLog($"Pending routine delivered on user trigger: id={pending.RoutineId} label='{pending.Label}'");
        if (playChime)
        {
            _speaker.WritePcm24k(MuseWakeWordListener.BuildWakeChimePcm24k());
        }
        _wakeListener?.Pause();
        _agentBusy = true;
        _lastAgentActivityUtc = DateTime.UtcNow;
        _renderer.WakeUp(_clock.Elapsed);
        _renderer.CallState = MuseCallState.Working;
        _renderer.StatusText = $"{pending.Label}…";
        _canvas.Invalidate();

        MuseRoutine routine = pending.ToRoutine();
        _ = Task.Run(() => SendRoutineNowAsync(link, routine, fromPending: true));
        return true;
    }

    private void TryTriggerDueRoutine()
    {
        MuseLiveLink? link = _liveLink;
        if (link is null || !link.IsConnected || !link.IsRegistered) return;

        DateTime localNow = DateTime.Now;
        SyncPendingAnnouncementState(link, localNow);

        // Si un message orange est déjà en attente ou si Patate est occupé, on attend
        if (_renderer.HasPendingAnnouncement || !IsCalmForRoutine()) return;
        if (Volatile.Read(ref _routineInProgress) != 0) return;

        MuseRoutine? due = link.DeviceTools.Routines.FindNextDue(localNow, _sensors.IsAmbientDark);
        if (due is null) return;
        if (Interlocked.CompareExchange(ref _routineInProgress, 1, 0) != 0) return;

        // Mode `delivery="queue"` : exécution 100 % silencieuse en arrière-plan -> boîte à messages inbox (sans son ni visage orange)
        if (due.IsQueuedDelivery)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    DateTime nowTrigger = DateTime.Now;
                    link.DeviceTools.Routines.MarkFired(due.Id, nowTrigger);
                    AppendLog($"Queued routine triggered silently: id={due.Id} time={due.Time} label='{due.Label}'");
                    await link.SendRoutinePromptAsync(due, fromPending: false, ct: _appCts.Token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    AppendLog($"Queued routine error (id={due.Id}): {ex.Message}");
                }
                finally
                {
                    Interlocked.Exchange(ref _routineInProgress, 0);
                }
            });
            return;
        }

        MuseWakeWordListener? listener = _wakeListener;
        _ = Task.Run(async () =>
        {
            bool handedOffToSend = false;
            try
            {
                // Vérifie s'il y a du bruit ambiant pendant ~5 s avant de parler (présence dans la pièce)
                (bool present, double peakRms, double thresholdRms, double floorRms) = listener is not null
                    ? await listener.ObserveAmbientPresenceAsync(TimeSpan.FromSeconds(5), _appCts.Token).ConfigureAwait(false)
                    : (false, 0.0, 0.0, 0.0);

                // Si une conversation/app a démarré entre-temps, on abandonne sans consommer la routine
                bool stillCalm = false;
                var calmCheck = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                Ui(() => calmCheck.TrySetResult(IsCalmForRoutine() && !_renderer.HasPendingAnnouncement));
                stillCalm = await calmCheck.Task.ConfigureAwait(false);
                if (!stillCalm) return;

                DateTime nowAfterProbe = DateTime.Now;
                if (nowAfterProbe >= MuseRoutineStore.ComputeExpiration(due, nowAfterProbe))
                {
                    AppendLog($"Routine expired during presence probe: id={due.Id}");
                    return;
                }

                link.DeviceTools.Routines.MarkFired(due.Id, nowAfterProbe);

                if (!present)
                {
                    MusePendingRoutine? queued = link.DeviceTools.Routines.SetPending(due, nowAfterProbe);
                    if (queued is not null)
                    {
                        AppendLog($"Routine queued as pending (room quiet 5s, peak={peakRms:F1} < thr={thresholdRms:F1}, floor={floorRms:F1}): id={due.Id} expires={queued.ExpiresAtLocal:HH:mm}");
                        Ui(() =>
                        {
                            _renderer.HasPendingAnnouncement = true;
                            _renderer.WakeUp(_clock.Elapsed);
                            _renderer.StatusText = $"J'ai quelque chose à te dire ! ({due.Label})";
                            _canvas.Invalidate();
                        });
                    }
                    return;
                }

                AppendLog($"Routine triggered immediately (presence peak={peakRms:F1} >= thr={thresholdRms:F1}, floor={floorRms:F1}): id={due.Id} time={due.Time} label='{due.Label}'");
                Ui(() =>
                {
                    _agentBusy = true;
                    _lastAgentActivityUtc = DateTime.UtcNow;
                    _renderer.WakeUp(_clock.Elapsed);
                    _renderer.CallState = MuseCallState.Working;
                    _renderer.StatusText = $"{due.Label}…";
                    _canvas.Invalidate();
                });

                handedOffToSend = true;
                await SendRoutineNowAsync(link, due, fromPending: false).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                AppendLog($"Routine error (id={due.Id}): {ex.Message}");
                Ui(() =>
                {
                    if (!_recording && !_speaking)
                    {
                        _agentBusy = false;
                        _renderer.CallState = MuseCallState.Idle;
                    }
                });
            }
            finally
            {
                if (!handedOffToSend)
                {
                    Interlocked.Exchange(ref _routineInProgress, 0);
                }
            }
        });
    }

    private async Task SendRoutineNowAsync(MuseLiveLink link, MuseRoutine routine, bool fromPending, string? eventContext = null)
    {
        try
        {
            ClearSilentStop();
            _stopConversationRequested = false;
            await link.SendRoutinePromptAsync(routine, fromPending, eventContext, _appCts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            AppendLog($"Routine send error (id={routine.Id}): {ex.Message}");
            Ui(() =>
            {
                if (!_recording && !_speaking)
                {
                    _agentBusy = false;
                    _renderer.CallState = MuseCallState.Idle;
                    ResumeWakeWordIfIdle();
                    _canvas.Invalidate();
                }
            });
        }
        finally
        {
            Interlocked.Exchange(ref _routineInProgress, 0);
        }
    }

    private void TogglePcSttFromPanel()
    {
        bool next = !MuseAudioSelection.PcSttEnabled;
        MuseAudioSelection.SetPcSttEnabled(next);
        _renderer.SettingsPanel.SyncSttState();
        _renderer.SettingsPanel.ShowNotice(next
            ? $"STT local activé ({MuseAudioSelection.DescribeFallbackChain()})"
            : $"STT local désactivé ({MuseAudioSelection.DescribeFallbackChain()})");
        AppendLog($"Settings: pcSttEnabled -> {next} (chain={MuseAudioSelection.DescribeFallbackChain()})");
    }

    private void UpdateButtonTapped()
    {
        if (_updater.UpdateAvailable)
        {
            if (Interlocked.CompareExchange(ref _updateApplyInProgress, 1, 0) != 0) return;
            _ = ApplyUpdatesInBackground();
        }
        else
        {
            _renderer.SettingsPanel.SetUpdateState("Vérification…", false);
            _lastUpdateCheckUtc = DateTime.UtcNow;
            _ = Task.Run(CheckForUpdatesInBackground);
        }
    }

    private async Task CheckForUpdatesInBackground()
    {
        if (Interlocked.CompareExchange(ref _updateCheckInProgress, 1, 0) != 0) return;
        try
        {
            await _updater.CheckAsync(_appCts.Token).ConfigureAwait(false);
            Ui(() =>
            {
                if (IsDisposed) return;
                if (_updater.UpdateAvailable)
                {
                    _renderer.SettingsPanel.SetUpdateState($"MAJ {_updater.PendingVersion} disponible — touche pour installer", true);
                    AppendLog($"Update available: {_updater.PendingVersion}");
                }
                else
                {
                    _renderer.SettingsPanel.SetUpdateState("À jour", false);
                }
                if (_renderer.SettingsOpen) _canvas.Invalidate();
            });
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            Interlocked.Exchange(ref _updateCheckInProgress, 0);
        }
    }

    private async Task ApplyUpdatesInBackground()
    {
        try
        {
            Ui(() =>
            {
                _renderer.SettingsPanel.SetUpdateState("Téléchargement 0 %…", false);
                _canvas.Invalidate();
            });
            bool ok = await _updater.DownloadAndApplyAsync(_appCts.Token, p => Ui(() =>
            {
                if (IsDisposed) return;
                _renderer.SettingsPanel.SetUpdateState($"Téléchargement {p} %…", false);
                if (_renderer.SettingsOpen) _canvas.Invalidate();
            })).ConfigureAwait(false);
            // Succès = Velopack a relancé l'app (on ne revient pas ici).
            if (!ok)
            {
                Ui(() =>
                {
                    _renderer.SettingsPanel.SetUpdateState("Échec de la MAJ — réessaie plus tard", false);
                    AppendLog("Update download/apply failed, staying on current version");
                    if (_renderer.SettingsOpen) _canvas.Invalidate();
                });
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            Interlocked.Exchange(ref _updateApplyInProgress, 0);
        }
    }

    private void SwitchPanelSpeaker(int deviceNumber)
    {
        string? name = _renderer.SettingsPanel.Speakers.FirstOrDefault(d => d.DeviceNumber == deviceNumber)?.Name;
        if (name is null) return;
        MuseAudioSelection.SetSpeaker(name);
        _speaker.Reinitialize();
        _renderer.SettingsPanel.Refresh(AppendLog);
        _renderer.SettingsPanel.ShowNotice($"Sortie : {ShortDeviceName(name)}");
        AppendLog($"Settings: speaker -> [{deviceNumber}] '{name}'");
    }

    private void SwitchPanelMic(int deviceNumber)
    {
        string? name = _renderer.SettingsPanel.Mics.FirstOrDefault(d => d.DeviceNumber == deviceNumber)?.Name;
        if (name is null) return;
        MuseAudioSelection.SetMic(name);
        AppendLog($"Settings: mic -> [{deviceNumber}] '{name}'");
        MuseWakeWordListener? listener = _wakeListener;
        if (listener is null)
        {
            _renderer.SettingsPanel.Refresh(AppendLog);
            _renderer.SettingsPanel.ShowNotice($"Micro : {ShortDeviceName(name)}");
            return;
        }
        _renderer.SettingsPanel.ShowNotice("Basculement du micro…");
        _ = Task.Run(() =>
        {
            bool ok = listener.TryFastDotNetReopen(AppendLog);
            Ui(() =>
            {
                if (IsDisposed) return;
                _renderer.SettingsPanel.Refresh(AppendLog);
                _renderer.SettingsPanel.ShowNotice(ok ? $"Micro : {ShortDeviceName(name)}" : "Micro indisponible — repli auto");
                _canvas.Invalidate();
            });
        });
    }

    private void TestPanelSound()
    {
        try
        {
            _speaker.Start();
            _speaker.WritePcm24k(MuseWakeWordListener.BuildWakeChimePcm24k());
            _renderer.SettingsPanel.ShowNotice("Bip !");
        }
        catch (Exception ex)
        {
            AppendLog($"Settings test sound failed: {ex.Message}");
            _renderer.SettingsPanel.ShowNotice("Sortie audio indisponible");
        }
    }

    private void ResetAudioDevicesInBackground()
    {
        if (Interlocked.CompareExchange(ref _reinitInProgress, 1, 0) != 0)
        {
            _renderer.SettingsPanel.ShowNotice("Réinitialisation déjà en cours…");
            return;
        }
        _recordCts?.Cancel();
        InterruptSpeech();
        _renderer.SettingsPanel.ShowNotice("Réinitialisation audio…");
        _canvas.Invalidate();
        _ = Task.Run(() =>
        {
            try
            {
                _wakeListener?.HardStop();
                _speaker.ReleaseDevice();
                MuseAudioRecovery.TryResetBeforeAudioInit(AppendLog);
                Ui(() =>
                {
                    if (IsDisposed) return;
                    if (_wakeListener is null) InitWakeWord();
                    else ResumeWakeWordIfIdle();
                    _speaker.Reinitialize();
                    _renderer.SettingsPanel.Refresh(AppendLog);
                    _renderer.SettingsPanel.ShowNotice("Audio réinitialisé");
                    _canvas.Invalidate();
                });
            }
            catch (Exception ex)
            {
                AppendLog($"Settings reset failed: {ex.Message}");
                Ui(() =>
                {
                    _renderer.SettingsPanel.ShowNotice("Échec de la réinitialisation");
                    _canvas.Invalidate();
                });
            }
            finally
            {
                Interlocked.Exchange(ref _reinitInProgress, 0);
            }
        });
    }

    private static string ShortDeviceName(string name) =>
        name.Trim() is { Length: > 42 } trimmed ? trimmed[..41] + "…" : name.Trim();

    private void HandleFaceTap()
    {
        _idlePresence.NotifyActivity();
        if (_finishRecordingTcs is { Task.IsCompleted: false } tcs)
        {
            tcs.TrySetResult();
            return;
        }

        if (_speaking)
        {
            InterruptSpeech();
            return;
        }

        if (_isThinkingListening && !_heardSpeechInRecording)
        {
            return;
        }

        if (!_recording && !_speaking)
        {
            if (TryDeliverPendingRoutine(playChime: false))
            {
                return;
            }
            if (_wakeListener is { } wl)
            {
                _ = Task.Run(() =>
                {
                    try
                    {
                        if (wl.TrySaveManualTapMissWav("face_tap") is { } miss)
                        {
                            Ui(() => AppendLog(
                                $"WakeWord miss-on-tap saved: {Path.GetFileName(miss.WavPath)} (dur={miss.DurationSeconds:F1}s maxScore={miss.MaxScore:F3} peakAbs={miss.PeakAbs} peakRms={miss.PeakRms:F1} peaks=[{miss.TopPeaksSummary}])"));
                        }
                    }
                    catch (Exception ex)
                    {
                        Ui(() => AppendLog($"WakeWord miss-on-tap save error: {ex.GetType().Name}: {ex.Message}"));
                    }
                });
            }
            _ = RecordAndSendVoiceNoteAsync();
        }
    }

    internal static string? TryInferFallbackExpression(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        string s = text.ToLowerInvariant();
        if (s.Contains("fatigué") || s.Contains("fatiguée") || s.Contains("bâille") || s.Contains("triste")) return "tired";
        if (s.Contains("clin d'œil") || s.Contains("clin d'oeil")) return "wink";
        if (s.Contains("fâché") || s.Contains("fâchée") || s.Contains("colère") || s.Contains("méchant") || s.Contains("grognon")) return "mean";
        if (s.Contains("amoureux") || s.Contains("amoureuse") || s.Contains("yeux en cœur") || s.Contains("yeux en coeur") || s.Contains("bisou")) return "love";
        if (s.Contains("choqué") || s.Contains("choquée") || s.Contains("surpris") || s.Contains("surprise")) return "shocked";
        if (s.Contains("étourdi") || s.Contains("étourdie") || s.Contains("tournis") || s.Contains("grimace")) return "dizzy";
        if (s.Contains("dodo") || s.Contains("m'endors") || s.Contains("bonne nuit") || s.Contains("ronfle")) return "sleep";
        if (s.Contains("rigole") || s.Contains("mort de rire") || s.Contains("hahaha") || s.Contains("hihihi")) return "laugh";
        if (s.Contains("sourire") || s.Contains("content") || s.Contains("contente") || s.Contains("joyeux")) return "happy";
        if (s.Contains("réfléchis") || s.Contains("réfléchit")) return "thinking";
        return null;
    }

    internal static bool LooksLikeRoleplayedProut(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        string s = text.ToLowerInvariant();
        return s.Contains("prrr") || s.Contains("pfff") || s.Contains("brrrt") || s.Contains("prout !");
    }

    internal static bool IsUnsupportedLanguageReply(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        string lower = text.Trim().ToLowerInvariant();
        return lower.Contains("can't chat in ")
            || lower.Contains("cannot chat in ")
            || (lower.Contains("sorry") && lower.Contains("english, french"));
    }

    internal static bool IsContextLeakReply(string? text)
    {
        // Fuite de la note de contexte vocal (injectee a chaque tour) lue a voix haute
        // par Muse sur un enregistrement ambiant non adresse : signatures inimitables.
        if (string.IsNullOrWhiteSpace(text)) return false;
        string lower = text.Trim().ToLowerInvariant();
        return lower.Contains("outils musetablet")
            || lower.Contains("ne mentionne jamais cette note")
            || lower.Contains("ne mentionne pas cette note")
            || lower.Contains("obligatoire de l'appeler")
            || lower.Contains("conversation.stop si l'utilisateur dit");
    }

    internal static bool IsNoiseOnlyReply(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return true;
        string trimmed = text.Trim();
        if (trimmed.Equals("[SILENCE]", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("[SLIENCE]", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("SILENCE", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("Thank you.", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("Thank you", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("Thanks.", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("Merci.", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("Merci", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        // Ex. "..." ou ponctuation seule générée sur du bruit de fond
        return !trimmed.Any(char.IsLetterOrDigit);
    }

    internal static bool IsHiddenControlCaption(string? text)
    {
        if (IsNoiseOnlyReply(text)) return true;
        string trimmed = text!.Trim();
        if (trimmed.StartsWith("[", StringComparison.Ordinal))
        {
            if ("[SILENCE]".StartsWith(trimmed, StringComparison.OrdinalIgnoreCase)
                || "[SLIENCE]".StartsWith(trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if (trimmed.Length <= 14
                && (trimmed.Contains("SILENCE", StringComparison.OrdinalIgnoreCase)
                    || trimmed.Contains("SLIENCE", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }
        return false;
    }

    internal static bool LooksLikeFarewell(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        string s = text.Trim().ToLowerInvariant();
        if (LooksLikeQuestion(s)) return false;
        return s.Contains("bye")
            || s.Contains("au revoir")
            || s.Contains("à tout à l'heure")
            || s.Contains("a tout a l'heure")
            || s.Contains("à bientôt")
            || s.Contains("a bientot")
            || s.Contains("à plus")
            || s.Contains("a plus")
            || s.Contains("bonne nuit")
            || s.Contains("bonne journée")
            || s.Contains("bonne soirée")
            || s.Contains("ciao")
            || s.Contains("tchao")
            || s.Contains("j'arrête d'écouter")
            || s.Contains("je n'écoute plus")
            || s.Contains("en veille");
    }

    internal static bool LooksLikeWorkingHandoff(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (LooksLikeQuestion(text)) return false;
        string s = text.Trim().ToLowerInvariant();
        return s.Contains("je regarde")
            || s.Contains("je vais regarder")
            || s.Contains("je vérifie")
            || s.Contains("je verifie")
            || s.Contains("je vais vérifier")
            || s.Contains("je vais verifier")
            || s.Contains("je cherche")
            || s.Contains("je vais chercher")
            || s.Contains("je m'en occupe")
            || s.Contains("je m'occupe")
            || s.Contains("je te reviens")
            || s.Contains("je reviens vers toi")
            || s.Contains("un instant")
            || s.Contains("une seconde")
            || s.Contains("quelques secondes")
            || s.Contains("patiente")
            || s.Contains("je lance")
            || s.Contains("je vais lancer")
            || s.Contains("je te lance")
            || s.Contains("je te mets")
            || s.Contains("je mets en route")
            || s.Contains("je prépare")
            || s.Contains("je prepare")
            || s.Contains("je te prépare")
            || s.Contains("je te prepare")
            || s.Contains("je vais préparer")
            || s.Contains("je vais preparer")
            || s.Contains("je vais te préparer")
            || s.Contains("je vais te preparer")
            || s.Contains("j'améliore")
            || s.Contains("j'ameliore")
            || s.Contains("je l'améliore")
            || s.Contains("je l'ameliore")
            || s.Contains("je te l'améliore")
            || s.Contains("je te l'ameliore")
            || s.Contains("photo améliorée")
            || s.Contains("photo amelioree")
            || s.Contains("version améliorée")
            || s.Contains("version amelioree")
            || s.Contains("je te prends en photo")
            || s.Contains("je prends une photo")
            || s.Contains("je reprends une photo")
            || s.Contains("je prends la photo")
            || s.Contains("je crée")
            || s.Contains("je cree")
            || s.Contains("je vais créer")
            || s.Contains("je vais creer")
            || s.Contains("je t'imprime")
            || s.Contains("je vais imprimer")
            || s.Contains("j'imprime")
            || s.Contains("en train de")
            || s.Contains("je vais voir")
            || s.Contains("je check");
    }

    internal static string FormatAgentActivityStatus(string museName, string? activityText, bool photoEnhancing)
    {
        string name = string.IsNullOrWhiteSpace(museName) ? "Patate" : museName.Trim();
        string raw = (activityText ?? "").Trim();
        string lower = raw.ToLowerInvariant();

        if (lower.Contains("improv") || lower.Contains("enhanc") || lower.Contains("edit"))
            return $"{name} prépare la photo améliorée…";
        if (lower.Contains("display") && lower.Contains("photo"))
            return $"{name} affiche la photo améliorée…";
        if (lower.Contains("reading photo"))
            return $"{name} regarde la photo…";
        if (lower.Contains("taking selfie") || lower.Contains("taking photo"))
            return photoEnhancing ? $"{name} prépare la photo améliorée…" : $"{name} prend la photo…";
        if (photoEnhancing && (raw.Length == 0 || lower is "is working" or "working" or "online" or "idle" || lower.Contains("photo")))
            return $"{name} prépare la photo améliorée…";
        if (raw.Length == 0 || lower is "is working" or "working")
            return $"{name} réfléchit…";
        if (lower is "is responding" or "responding")
            return $"{name} répond…";
        return raw;
    }

    internal static bool ShouldFallbackToWavOnEmptyStt(MusePcSttFinalResult finalStt, bool heardSpeech, double peakRms, double speechRmsThreshold) =>
        string.IsNullOrWhiteSpace(finalStt.Text)
        && heardSpeech
        && peakRms >= speechRmsThreshold
        && (string.Equals(finalStt.Reason, "server_close", StringComparison.OrdinalIgnoreCase)
            || string.Equals(finalStt.Reason, "eof", StringComparison.OrdinalIgnoreCase));

    internal static bool LooksLikeQuestion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        string trimmed = text.TrimEnd();
        // Retire guillemets / parenthèses / espaces finaux éventuels
        while (trimmed.Length > 0 && (trimmed[^1] is '"' or '\'' or '»' or ')' or ' ' or '\n' or '\r'))
        {
            trimmed = trimmed[..^1];
        }
        if (trimmed.EndsWith('?')) return true;
        int lastSep = trimmed.LastIndexOfAny(new[] { '.', '!', '\n' });
        string tail = lastSep >= 0 ? trimmed[(lastSep + 1)..] : trimmed;
        return tail.Contains('?');
    }

    private async Task RecordAndSendVoiceNoteAsync(
        int delayBeforeMicMs = 0,
        double noSpeechTimeoutSeconds = 10.0,
        bool isFollowUp = false,
        bool isQuestionFollowUp = false,
        byte[]? wakePrefixPcm16k = null,
        float wakeScore = 1.0f,
        bool isThinkingListen = false)
    {
        if (_recording) return;
        if (!isFollowUp && !isThinkingListen)
        {
            _inboxOfferedThisSession = false;
            _suppressFollowUpUntilUtc = DateTime.MinValue;
            _handoffHoldUntilUtc = DateTime.MinValue;
            string pauseReason = wakePrefixPcm16k is { Length: > 0 } ? "wake_word" : "manual_tap";
            Ui(() => PauseSpotifyForConversation(pauseReason));
        }
        if (MuseAudioRecovery.IsRecoveryInProgress)
        {
            Ui(() => _renderer.StatusText = "Réinitialisation du micro en cours…");
            if (!isThinkingListen) TryResumeSpotifyAfterConversation("audio_recovery");
            return;
        }
        MuseLiveLink? link = _liveLink;
        if (link is null || !link.IsConnected)
        {
            Ui(() => _renderer.StatusText = $"Connexion à {_displayName} en cours…");
            ResumeWakeWordIfIdle();
            if (!isThinkingListen) TryResumeSpotifyAfterConversation("link_offline");
            return;
        }

        bool fromWakeWord = wakePrefixPcm16k is { Length: > 0 };
        int captureSampleRate = _wakeListener is not null ? OpenWakeWordEngine.SampleRate : MuseVoiceCall.SampleRate;
        bool hasExternalStt = MuseAudioSelection.GetOrderedSttProviders().Count > 0;
        bool expectPcWakeVerify = fromWakeWord && hasExternalStt && captureSampleRate == OpenWakeWordEngine.SampleRate;

        // Si le wake word arrive sans aucun STT externe actif avec un score trop faible (hors seuil strict), on rejette sans bruit
        if (fromWakeWord && !hasExternalStt && wakeScore < _wakeThreshold)
        {
            AppendLog($"WakeWord weak score={wakeScore:F3} < threshold={_wakeThreshold:F2} (no external STT) -> ignored");
            ResumeWakeWordIfIdle();
            TryResumeSpotifyAfterConversation("wake_weak_ignored");
            return;
        }

        // Si PC STT désactivé et message orange en attente : on le délivre immédiatement sans bip
        if (fromWakeWord && !expectPcWakeVerify && TryDeliverPendingRoutine(playChime: false))
        {
            return;
        }

        _recording = true;
        if (!isThinkingListen)
        {
            MuseFaceFramer.CancelActiveSpeakerLook();
        }
        _stopConversationRequested = false;
        ClearSilentStop();
        _isFollowUpListening = isFollowUp;
        _isThinkingListening = isThinkingListen;
        _heardSpeechInRecording = false;
        if (!expectPcWakeVerify && !isThinkingListen)
        {
            InterruptSpeech();
        }
        using var recCts = CancellationTokenSource.CreateLinkedTokenSource(_appCts.Token);
        _recordCts = recCts;
        var finishTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _finishRecordingTcs = finishTcs;

        var pcmBuffer = new MemoryStream();
        object bufLock = new();
        var preSpeechRing = new Queue<byte[]>(10);
        bool heardSpeech = false;
        int speechFrames = 0;
        int capturedFrames = 0;
        double peakRms = 0.0;
        DateTime lastSpeechUtc = DateTime.UtcNow;
        DateTime speechStartedUtc = DateTime.MinValue;
        DateTime recordStartUtc = DateTime.UtcNow;
        bool wakeRejectedByPc = false;
        bool deliveredPendingAfterWake = false;
        bool sentToMuse = false;
        bool offeredInbox = false;
        int lazySttStarted = 0;
        Task? lazySttWireTask = null;

        // En mode vérification wake word sur PC STT, on reste visuellement discret pendant les ~200 ms de vérif.
        // En mode réflexion, on garde les yeux « Thinking » et le halo cyan uniquement quand la caméra/servos ne bougent pas.
        if (isThinkingListen)
        {
            Ui(() => _renderer.IsListeningActive = !MuseFaceFramer.IsCameraFramingActive);
        }
        else if (!expectPcWakeVerify)
        {
            Ui(() =>
            {
                _renderer.WakeUp(_clock.Elapsed);
                _renderer.CallState = MuseCallState.Listening;
                _renderer.IsListeningActive = true;
                _renderer.StatusText = isFollowUp
                    ? (isQuestionFollowUp ? $"{_renderer.MuseName} attend ta réponse…" : $"{_renderer.MuseName} t'écoute encore…")
                    : $"Parle à {_renderer.MuseName}… (appuie pour envoyer)";
            });
        }

        // Tap / Hey Patate : 2 trames (160 ms) >= 320 RMS ; suivi / réflexion : 3 trames (240 ms) >= 480 RMS
        int requiredConsecutiveFrames = (isFollowUp || isThinkingListen)
            ? (_wakeListener is not null ? 3 : 5)
            : (_wakeListener is not null ? 2 : 3);
        double speechRmsThreshold = (isFollowUp || isThinkingListen) ? 480.0 : 320.0;

        IMuseSttSession? pcStt = null;
        string lastLiveTranscript = "";
        var preConnectFrames = new Queue<byte[]>(48);
        object preConnectLock = new();

        void WireSttPartialHandler(IMuseSttSession sttSession)
        {
            sttSession.PartialReceived += partial =>
            {
                if (string.IsNullOrWhiteSpace(partial) || string.Equals(partial, lastLiveTranscript, StringComparison.Ordinal))
                {
                    return;
                }
                lastLiveTranscript = partial;
                Ui(() =>
                {
                    if (_recording)
                    {
                        _renderer.CaptionText = $"» {partial}";
                    }
                });
            };
        }

        void StartLazySttConnect()
        {
            if (Interlocked.CompareExchange(ref lazySttStarted, 1, 0) != 0) return;
            if (!hasExternalStt || captureSampleRate != OpenWakeWordEngine.SampleRate) return;
            lazySttWireTask = Task.Run(async () =>
            {
                try
                {
                    IMuseSttSession? connected = await MuseSttConnector.TryConnectOrderedAsync(
                        isFollowUp: true,
                        speechRmsThreshold,
                        noSpeechTimeoutSeconds,
                        wakePrefixPcm16k: null,
                        AppendLog,
                        recCts.Token).ConfigureAwait(false);
                    if (connected is not null)
                    {
                        lock (preConnectLock)
                        {
                            pcStt = connected;
                            while (preConnectFrames.TryDequeue(out byte[]? buffered))
                            {
                                connected.EnqueuePcmFrame(buffered);
                            }
                        }
                        WireSttPartialHandler(connected);
                    }
                    else
                    {
                        lock (preConnectLock) { preConnectFrames.Clear(); }
                    }
                }
                catch
                {
                    lock (preConnectLock) { preConnectFrames.Clear(); }
                }
            });
        }

        void OnMicFrame(byte[] pcm)
        {
            Interlocked.Increment(ref capturedFrames);
            if (isThinkingListen && !heardSpeech)
            {
                if (MuseFaceFramer.IsCameraFramingActive)
                {
                    speechFrames = 0;
                    _renderer.TargetRms = 0.0;
                    return;
                }
                double rmsIdle = ComputeMicRms(pcm);
                if (rmsIdle > peakRms) peakRms = rmsIdle;
                _renderer.TargetRms = 0.0;

                if (rmsIdle >= speechRmsThreshold)
                {
                    speechFrames++;
                    if (speechFrames >= requiredConsecutiveFrames)
                    {
                        heardSpeech = true;
                        _heardSpeechInRecording = true;
                        speechStartedUtc = DateTime.UtcNow;
                        lastSpeechUtc = speechStartedUtc;
                        MuseFaceFramer.CancelActiveSpeakerLook();
                        lock (bufLock)
                        {
                            foreach (byte[] prev in preSpeechRing)
                            {
                                if (pcmBuffer.Length + prev.Length <= MuseVoiceNoteClient.MaxVoiceBytes - 44)
                                {
                                    pcmBuffer.Write(prev, 0, prev.Length);
                                }
                            }
                            if (pcmBuffer.Length + pcm.Length <= MuseVoiceNoteClient.MaxVoiceBytes - 44)
                            {
                                pcmBuffer.Write(pcm, 0, pcm.Length);
                            }
                        }
                        if (captureSampleRate == OpenWakeWordEngine.SampleRate)
                        {
                            lock (preConnectLock)
                            {
                                foreach (byte[] prev in preSpeechRing)
                                {
                                    if (preConnectFrames.Count < 48) preConnectFrames.Enqueue(prev);
                                }
                                if (preConnectFrames.Count < 48) preConnectFrames.Enqueue(pcm);
                            }
                        }
                        preSpeechRing.Clear();
                        StartLazySttConnect();
                        Ui(() =>
                        {
                            _renderer.WakeUp(_clock.Elapsed);
                            _renderer.CallState = MuseCallState.Listening;
                            _renderer.IsListeningActive = true;
                            _renderer.StatusText = $"Parle à {_renderer.MuseName}… (appuie pour envoyer)";
                        });
                        return;
                    }
                }
                else
                {
                    speechFrames = 0;
                }

                preSpeechRing.Enqueue(pcm);
                while (preSpeechRing.Count > 8) preSpeechRing.Dequeue();
                return;
            }

            double rms = ComputeMicRms(pcm);
            if (rms > peakRms) peakRms = rms;
            if (!expectPcWakeVerify || pcStt is { IsWakeVerificationPending: false })
            {
                _renderer.TargetRms = Math.Clamp(rms / 4000.0, 0.0, 1.0);
            }

            if (rms >= speechRmsThreshold)
            {
                speechFrames++;
                if (speechFrames >= requiredConsecutiveFrames)
                {
                    if (!heardSpeech) speechStartedUtc = DateTime.UtcNow;
                    heardSpeech = true;
                    _heardSpeechInRecording = true;
                    lastSpeechUtc = DateTime.UtcNow;
                }
            }
            else
            {
                speechFrames = 0;
            }

            lock (bufLock)
            {
                if (pcmBuffer.Length + pcm.Length <= MuseVoiceNoteClient.MaxVoiceBytes - 44)
                {
                    pcmBuffer.Write(pcm, 0, pcm.Length);
                }
            }

            if (captureSampleRate == OpenWakeWordEngine.SampleRate)
            {
                IMuseSttSession? activeStt = pcStt;
                if (activeStt is not null)
                {
                    activeStt.EnqueuePcmFrame(pcm);
                }
                else
                {
                    lock (preConnectLock)
                    {
                        if (pcStt is not null)
                        {
                            pcStt.EnqueuePcmFrame(pcm);
                        }
                        else if (preConnectFrames.Count < 48)
                        {
                            preConnectFrames.Enqueue(pcm);
                        }
                    }
                }
            }
        }

        MuseWakeWordListener? sharedMic = _wakeListener;
        MuseMic24k? fallbackMic = null;
        bool recoveredStall = false;
        bool micStarted = false;

        try
        {
            // Tente les moteurs STT externes dans l'ordre choisi (en mode réflexion : connexion paresseuse seulement à la détection de voix)
            Task<IMuseSttSession?> pcSttConnectTask = (!isThinkingListen && hasExternalStt && captureSampleRate == OpenWakeWordEngine.SampleRate)
                ? MuseSttConnector.TryConnectOrderedAsync(
                    isFollowUp,
                    speechRmsThreshold,
                    noSpeechTimeoutSeconds,
                    expectPcWakeVerify ? wakePrefixPcm16k : null,
                    AppendLog,
                    recCts.Token)
                : Task.FromResult<IMuseSttSession?>(null);

            if (delayBeforeMicMs > 0)
            {
                await Task.Delay(delayBeforeMicMs, recCts.Token).ConfigureAwait(false);
            }

            if (sharedMic is not null)
            {
                if (!sharedMic.BeginRecording(OnMicFrame))
                {
                    AppendLog("Shared 16kHz mic unavailable -> auto AudioRecovery");
                    Ui(() => _renderer.StatusText = "Réinitialisation du micro…");
                    await Task.Run(() =>
                    {
                        sharedMic.HardStop();
                        _speaker.ReleaseDevice();
                        MuseAudioRecovery.TryResetBeforeAudioInit(AppendLog);
                        _speaker.Reinitialize();
                    }, recCts.Token).ConfigureAwait(false);
                    Ui(() => _renderer.StatusText = $"Parle à {_renderer.MuseName}… (appuie pour envoyer)");
                    if (!sharedMic.BeginRecording(OnMicFrame))
                    {
                        throw new IOException("Micro indisponible après réinitialisation.");
                    }
                    recoveredStall = true;
                }
            }
            else
            {
                fallbackMic = new MuseMic24k();
                fallbackMic.FrameCaptured += OnMicFrame;
                fallbackMic.Start();
            }
            micStarted = true;
            recordStartUtc = DateTime.UtcNow;

            if (!isThinkingListen)
            {
                IMuseSttSession? connectedStt = await pcSttConnectTask.ConfigureAwait(false);
                if (connectedStt is not null)
                {
                    lock (preConnectLock)
                    {
                        pcStt = connectedStt;
                        while (preConnectFrames.TryDequeue(out byte[]? buffered))
                        {
                            connectedStt.EnqueuePcmFrame(buffered);
                        }
                    }
                }
                else
                {
                    lock (preConnectLock)
                    {
                        preConnectFrames.Clear();
                    }
                }
            }

            // Repli si le PC est éteint / injoignable après un trigger wake word
            if (pcStt is null && expectPcWakeVerify)
            {
                if (wakeScore < _wakeThreshold)
                {
                    wakeRejectedByPc = true;
                    AppendLog($"WakeWord weak score={wakeScore:F3} < fallback threshold={_wakeThreshold:F2} (PC STT offline) -> discarded silently");
                    return;
                }

                var pendingCheckTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                Ui(() => pendingCheckTcs.TrySetResult(TryDeliverPendingRoutine(playChime: false)));
                if (await pendingCheckTcs.Task.ConfigureAwait(false))
                {
                    deliveredPendingAfterWake = true;
                    return;
                }

                expectPcWakeVerify = false;
                InterruptSpeech();
                Ui(() =>
                {
                    _renderer.WakeUp(_clock.Elapsed);
                    _renderer.CallState = MuseCallState.Listening;
                    _renderer.StatusText = $"Parle à {_renderer.MuseName}… (appuie pour envoyer)";
                });
            }

            if (pcStt is not null)
            {
                int wakeHandled = 0;
                void HandleWakeRejected(string rejectedText)
                {
                    if (Interlocked.Exchange(ref wakeHandled, 1) != 0) return;
                    wakeRejectedByPc = true;
                    AppendLog($"WakeWord rejected by PC STT: \"{rejectedText}\"");
                    try { recCts.Cancel(); } catch { }
                }
                void HandleWakeConfirmed(string confirmedText)
                {
                    if (Interlocked.Exchange(ref wakeHandled, 1) != 0) return;
                    AppendLog($"WakeWord confirmed by PC STT: \"{confirmedText}\"");
                    Ui(() =>
                    {
                        if (TryDeliverPendingRoutine(playChime: false))
                        {
                            deliveredPendingAfterWake = true;
                            try { recCts.Cancel(); } catch { }
                            return;
                        }
                        InterruptSpeech();
                        _renderer.WakeUp(_clock.Elapsed);
                        _renderer.CallState = MuseCallState.Listening;
                        _renderer.StatusText = $"Parle à {_renderer.MuseName}… (appuie pour envoyer)";
                        _canvas.Invalidate();
                    });
                }

                pcStt.WakeRejected += HandleWakeRejected;
                pcStt.WakeConfirmed += HandleWakeConfirmed;
                if (pcStt.WasWakeRejected) HandleWakeRejected(pcStt.WakeVerificationText);
                else if (pcStt.WasWakeConfirmed) HandleWakeConfirmed(pcStt.WakeVerificationText);
                WireSttPartialHandler(pcStt);
            }

            try
            {
                while (!recCts.IsCancellationRequested && !finishTcs.Task.IsCompleted)
                {
                    if (pcStt is { IsFinished: true })
                    {
                        break;
                    }
                    if (isThinkingListen && !heardSpeech)
                    {
                        if (_speaking) break;
                        bool stillThinking = _agentBusy
                            || DateTime.UtcNow < _photoEnhancingUntilUtc
                            || DateTime.UtcNow < _handoffHoldUntilUtc;
                        if (!stillThinking) break;
                        bool shouldGlow = !MuseFaceFramer.IsCameraFramingActive;
                        if (_renderer.IsListeningActive != shouldGlow)
                        {
                            Ui(() =>
                            {
                                if (_recording && _isThinkingListening && !heardSpeech)
                                {
                                    _renderer.IsListeningActive = shouldGlow;
                                }
                            });
                        }
                    }
                    await Task.Delay(80, recCts.Token).ConfigureAwait(false);
                    DateTime now = DateTime.UtcNow;

                    // Watchdog Intel SST : 0 trame OU signal plat (codec figé en bruit 1-bit ±1 -> peakRms < 1.5) en 1,6 s -> récupération auto !
                    int framesSoFar = Volatile.Read(ref capturedFrames);
                    bool skipWatchdog = isThinkingListen && !heardSpeech && MuseFaceFramer.IsCameraFramingActive;
                    bool stalled = !skipWatchdog && (framesSoFar == 0 || (framesSoFar >= 18 && peakRms < 1.5));
                    if (sharedMic is not null && !recoveredStall
                        && stalled
                        && (now - recordStartUtc).TotalMilliseconds >= 1600)
                    {
                        recoveredStall = true;
                        string cause = framesSoFar == 0 ? "0 frames" : $"peakRms={peakRms:F2} (<1.5) sur {framesSoFar} trames";
                        AppendLog($"Mic watchdog: {cause} in 1600ms -> Niveau 1 pur .NET reopen");
                        Ui(() => _renderer.StatusText = "Micro figé — réinitialisation…");

                        bool fastOk = await Task.Run(() => sharedMic.TryFastDotNetReopen(AppendLog), recCts.Token).ConfigureAwait(false);
                        if (fastOk)
                        {
                            Interlocked.Exchange(ref capturedFrames, 0);
                            peakRms = 0.0;
                            lock (bufLock) { pcmBuffer.SetLength(0); }
                            await Task.Delay(700, recCts.Token).ConfigureAwait(false);
                        }

                        if (!fastOk || Volatile.Read(ref capturedFrames) == 0 || peakRms < 1.5)
                        {
                            AppendLog("Mic watchdog: Niveau 1 toujours muet -> Niveau 2 (--reset-audio)");
                            await Task.Run(() =>
                            {
                                sharedMic.HardStop();
                                _speaker.ReleaseDevice();
                                MuseAudioRecovery.TryResetBeforeAudioInit(AppendLog);
                                _speaker.Reinitialize();
                            }, recCts.Token).ConfigureAwait(false);
                            if (!sharedMic.BeginRecording(OnMicFrame))
                            {
                                throw new IOException("Micro toujours indisponible après reset.");
                            }
                        }

                        Interlocked.Exchange(ref capturedFrames, 0);
                        peakRms = 0.0;
                        lock (bufLock) { pcmBuffer.SetLength(0); }
                        recordStartUtc = DateTime.UtcNow;
                        Ui(() => _renderer.StatusText = $"Parle à {_renderer.MuseName}… (appuie pour envoyer)");
                        continue;
                    }

                    double silenceCutoffMs = pcStt is not null ? 1400.0 : 1800.0;
                    if (heardSpeech && (now - lastSpeechUtc).TotalMilliseconds >= silenceCutoffMs)
                    {
                        break;
                    }
                    if (!heardSpeech && (now - recordStartUtc).TotalSeconds >= noSpeechTimeoutSeconds)
                    {
                        break;
                    }
                    if (heardSpeech && (now - speechStartedUtc).TotalSeconds >= 30)
                    {
                        break;
                    }
                    if (!isThinkingListen && (now - recordStartUtc).TotalSeconds >= 30)
                    {
                        break;
                    }
                }
            }
            finally
            {
                _finishRecordingTcs = null;
                if (micStarted)
                {
                    sharedMic?.EndRecording();
                    if (fallbackMic is not null)
                    {
                        fallbackMic.Stop();
                        fallbackMic.Dispose();
                        fallbackMic = null;
                    }
                    micStarted = false;
                }
                _renderer.TargetRms = 0.0;
            }

            recCts.Token.ThrowIfCancellationRequested();

            byte[] recordedPcm;
            lock (bufLock) { recordedPcm = pcmBuffer.ToArray(); }

            if (pcStt is { WasWakeRejected: true } || wakeRejectedByPc || deliveredPendingAfterWake)
            {
                return;
            }

            if (!heardSpeech || recordedPcm.Length < captureSampleRate / 2)
            {
                if (isThinkingListen && !heardSpeech)
                {
                    Ui(() =>
                    {
                        if (!_agentBusy && !_speaking && DateTime.UtcNow >= _photoEnhancingUntilUtc && DateTime.UtcNow >= _handoffHoldUntilUtc)
                        {
                            _renderer.CallState = MuseCallState.Idle;
                            _renderer.StatusText = _wakeListener is not null
                                ? "En ligne — dis « Hey Patate » ou appuie"
                                : "En ligne — appuie pour parler";
                        }
                    });
                    return;
                }
                AppendLog($"Recording discarded: isFollowUp={isFollowUp} heard={heardSpeech} frames={Volatile.Read(ref capturedFrames)} bytes={recordedPcm.Length} peakRms={peakRms:F1}");
                _agentBusy = false;
                Ui(() =>
                {
                    _renderer.CaptionText = "";
                    _renderer.CallState = MuseCallState.Idle;
                    _renderer.IsListeningActive = false;
                    _renderer.StatusText = _wakeListener is not null
                        ? "En ligne — dis « Hey Patate » ou appuie"
                        : "Aucun son capté — réessaie";
                });
                if (isFollowUp)
                {
                    if (_awaitingStoryContinueAnswer)
                    {
                        _awaitingStoryContinueAnswer = false;
                        AppendLog("Spotify story timeout: no reply -> keeping Spotify paused and closing player");
                        Ui(() =>
                        {
                            if (_webAppOverlay.IsSpotifyOpen) _webAppOverlay.CloseApp();
                        });
                    }
                    else
                    {
                        offeredInbox = TryOfferInboxAtEndOfConversation();
                    }
                }
                return;
            }

            if (lazySttWireTask is not null)
            {
                try { await lazySttWireTask.ConfigureAwait(false); } catch { }
            }

            // 1. Chemin rapide : résultat du serveur STT PC CUDA (transcript live + fin de phrase rapide)
            if (pcStt is not null)
            {
                MusePcSttFinalResult? finalStt = await pcStt.FinishAndWaitFinalAsync(recCts.Token).ConfigureAwait(false);
                if (finalStt is not null)
                {
                    if (string.Equals(finalStt.Reason, "wake_rejected", StringComparison.OrdinalIgnoreCase))
                    {
                        wakeRejectedByPc = true;
                        AppendLog($"WakeWord rejected on final {pcStt.ProviderName} result -> silent standby");
                        return;
                    }
                    if (ShouldFallbackToWavOnEmptyStt(finalStt, heardSpeech, peakRms, speechRmsThreshold))
                    {
                        AppendLog($"{pcStt.ProviderName} closed early with empty text ({finalStt.Reason}, {finalStt.ElapsedMs}ms, peakRms={peakRms:F1}) -> fallback to Muse WAV");
                    }
                    else if (string.IsNullOrWhiteSpace(finalStt.Text) || IsNoiseOnlyReply(finalStt.Text))
                    {
                        AppendLog($"{pcStt.ProviderName} discarded empty/noise ({finalStt.Reason}, {finalStt.ElapsedMs}ms, peakRms={peakRms:F1})");
                        _agentBusy = false;
                        Ui(() =>
                        {
                            _renderer.CaptionText = "";
                            _renderer.CallState = MuseCallState.Idle;
                            _renderer.StatusText = _wakeListener is not null
                                ? "En ligne — dis « Hey Patate » ou appuie"
                                : "En ligne — appuie pour parler";
                        });
                        return;
                    }
                    else
                    {
                        string finalText = finalStt.Text;
                        if (fromWakeWord && !expectPcWakeVerify)
                        {
                            string stripped = MuseWakePhraseMatcher.StripWakePrefix(finalText);
                            if (!string.IsNullOrWhiteSpace(stripped)) finalText = stripped;
                        }
                        AppendLog($"{pcStt.ProviderName} final ({finalStt.Reason}, {finalStt.ElapsedMs}ms, dur={finalStt.DurationSec:F1}s): \"{finalText}\"");
                        Ui(() =>
                        {
                            _lastAgentActivityUtc = DateTime.UtcNow;
                            _renderer.CaptionText = $"» {finalText}";
                            _renderer.CallState = MuseCallState.Working;
                            _renderer.StatusText = $"{_renderer.MuseName} réfléchit…";
                        });

                        _lastSentWasFollowUp = isFollowUp;
                        _agentBusy = true;
                        sentToMuse = true;
                        byte[]? speakerFace = TakePendingSpeakerFaceJpeg();
                        bool askingForRoomLandmark = link.DeviceTools.DockDetector.IsDocked
                            && link.DeviceTools.RoomMaps.TranscriptMentionsCurrentRoomLandmark(finalText);
                        if (!isFollowUp && !isThinkingListen && !askingForRoomLandmark)
                        {
                            TryStartConversationFaceLook(link);
                        }
                        else if (askingForRoomLandmark)
                        {
                            AppendLog($"SpeakerLook skipped (room landmark query: \"{finalText}\")");
                        }
                        await link.SendVoiceTranscriptAsync(finalText, recCts.Token, speakerFace).ConfigureAwait(false);
                        return;
                    }
                }
                else
                {
                    AppendLog($"{pcStt.ProviderName} disconnected mid-turn -> transparent fallback to Muse WAV");
                }
            }

            // 2. Fallback transparent (PC éteint ou mode « Muse direct ») : envoi WAV direct à Muse + archive 24 h tablette
            // Si déclenché par wake word, on préfixe le WAV par le pré-buffer (~2,5 s) et on demande à Muse d'appeler
            // conversation.stop(silent=true) si « Hey Patate » n'est pas entendu au début !
            Ui(() =>
            {
                _lastAgentActivityUtc = DateTime.UtcNow;
                _renderer.CallState = MuseCallState.Working;
                _renderer.StatusText = $"{_renderer.MuseName} réfléchit…";
            });

            _lastSentWasFollowUp = isFollowUp;
            byte[] pcmForMuse = recordedPcm;
            bool verifyWakeInMuse = false;
            if (fromWakeWord && captureSampleRate == OpenWakeWordEngine.SampleRate && wakePrefixPcm16k is { Length: > 0 })
            {
                pcmForMuse = new byte[wakePrefixPcm16k.Length + recordedPcm.Length];
                Buffer.BlockCopy(wakePrefixPcm16k, 0, pcmForMuse, 0, wakePrefixPcm16k.Length);
                Buffer.BlockCopy(recordedPcm, 0, pcmForMuse, wakePrefixPcm16k.Length, recordedPcm.Length);
                verifyWakeInMuse = true;
            }
            byte[] cleanPcm = MuseVoiceNoteClient.NormalizeVoicePcm16(pcmForMuse, captureSampleRate);
            byte[] wav = MuseVoiceNoteClient.BuildWavPcm16Mono(cleanPcm, captureSampleRate);
            _voiceHistory.TrySaveVoiceNote(wav, peakRms, MuseAudioSelection.PcSttEnabled ? "muse-fallback" : "muse-direct");
            _agentBusy = true;
            sentToMuse = true;
            byte[]? speakerFaceWav = TakePendingSpeakerFaceJpeg();
            if (!isFollowUp && !isThinkingListen) TryStartConversationFaceLook(link);
            await link.SendVoiceNoteAsync(wav, verifyWakeWordInAudio: verifyWakeInMuse, ct: recCts.Token, speakerFaceJpeg: speakerFaceWav).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            sentToMuse = false;
            if (!wakeRejectedByPc && !deliveredPendingAfterWake && !(isThinkingListen && !heardSpeech))
            {
                _agentBusy = false;
                Ui(() => _renderer.CallState = MuseCallState.Idle);
            }
        }
        catch (Exception ex)
        {
            sentToMuse = false;
            AppendLog($"RecordAndSendVoiceNote error: {ex.GetType().Name}: {ex.Message}");
            _agentBusy = false;
            Ui(() =>
            {
                _renderer.CallState = MuseCallState.Error;
                _renderer.StatusText = ex.Message;
            });
            await Task.Delay(2200).ConfigureAwait(false);
            Ui(() => _renderer.CallState = MuseCallState.Idle);
        }
        finally
        {
            if (micStarted)
            {
                sharedMic?.EndRecording();
                if (fallbackMic is not null)
                {
                    fallbackMic.Stop();
                    fallbackMic.Dispose();
                    fallbackMic = null;
                }
                micStarted = false;
            }
            if (pcStt is not null)
            {
                try { await pcStt.DisposeAsync().ConfigureAwait(false); } catch { }
            }
            _finishRecordingTcs = null;
            _recordCts = null;
            _isFollowUpListening = false;
            _isThinkingListening = false;
            _heardSpeechInRecording = false;
            _recording = false;
            Ui(() => _renderer.IsListeningActive = false);
            FlushDeferredRepliesToTtsQueue();

            bool keepThinkingListen = sentToMuse
                && !_faceDown
                && !_speaking
                && !IsSilentStopActive()
                && !_stopConversationRequested
                && !_webAppOverlay.IsVideoPlaying
                && !_spotifyDucking.IsPlaying
                && (_agentBusy || DateTime.UtcNow < _photoEnhancingUntilUtc || DateTime.UtcNow < _handoffHoldUntilUtc);

            if (keepThinkingListen)
            {
                _ = RecordAndSendVoiceNoteAsync(delayBeforeMicMs: 120, noSpeechTimeoutSeconds: 45.0, isThinkingListen: true);
            }
            else
            {
                ResumeWakeWordIfIdle();
            }

            if (!sentToMuse && !deliveredPendingAfterWake && !offeredInbox
                && !(isThinkingListen && (_agentBusy || _speaking || _ttsReplyInFlight)))
            {
                string endReason = wakeRejectedByPc
                    ? "wake_rejected"
                    : (isFollowUp ? "follow_up_silence" : "no_speech");
                TryResumeSpotifyAfterConversation(endReason);
            }
        }
    }

    private bool CanRequestVoiceRepeat(string messageId, string text)
    {
        if (string.IsNullOrWhiteSpace(messageId) || string.IsNullOrWhiteSpace(text)) return false;
        if (DateTime.UtcNow < _voiceRepeatGuardUntilUtc) return false;
        if (_voiceRepeatedMessageIds.Contains(messageId)) return false;
        if (text.Trim().Length < 3) return false;
        return true;
    }

    private void FlushDeferredRepliesToTtsQueue()
    {
        List<MuseAssistantReply>? pending = null;
        DateTime cutoff = DateTime.UtcNow.AddSeconds(-60);
        lock (_deferredRepliesLock)
        {
            if (_deferredRepliesWhileRecording.Count > 0)
            {
                pending = _deferredRepliesWhileRecording
                    .Where(x => x.QueuedUtc >= cutoff)
                    .Select(x => x.Reply)
                    .ToList();
                _deferredRepliesWhileRecording.Clear();
            }
        }
        if (pending is null) return;
        foreach (MuseAssistantReply r in pending)
        {
            _ttsQueue.Writer.TryWrite(r);
        }
    }

    private static double ComputeMicRms(byte[] pcm)
    {
        int samples = pcm.Length / 2;
        if (samples == 0) return 0;
        double sumSq = 0;
        for (int i = 0; i < samples; i++)
        {
            short s = (short)(pcm[i * 2] | (pcm[i * 2 + 1] << 8));
            sumSq += (double)s * s;
        }
        return Math.Sqrt(sumSq / samples);
    }

    private int _capturingPhoto;

    private async Task CaptureAndSendPhotoAsync(string facing)
    {
        MuseLiveLink? link = _liveLink;
        if (link is null || !link.IsConnected)
        {
            Ui(() => _renderer.StatusText = $"Connexion à {_displayName} en cours…");
            return;
        }
        if (Interlocked.CompareExchange(ref _capturingPhoto, 1, 0) != 0) return;

        try
        {
            Ui(() =>
            {
                _lastAgentActivityUtc = DateTime.UtcNow;
                _renderer.WakeUp(_clock.Elapsed);
                _renderer.CallState = MuseCallState.Working;
                _renderer.StatusText = "Photo en cours…";
            });

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(_appCts.Token);
            cts.CancelAfter(TimeSpan.FromSeconds(25));
            MuseCameraCaptureResult photo = await link.DeviceTools.CapturePhotoAsync(facing, showPreview: true, cts.Token).ConfigureAwait(false);

            Ui(() =>
            {
                _renderer.StatusText = $"{_renderer.MuseName} regarde et améliore ta photo…";
                if (_renderer.HasOverlayImage)
                {
                    _renderer.ExtendOverlayImage(_clock.Elapsed, 4.0, "Photo prise — amélioration IA en cours…");
                }
            });
            await link.SendImageAsync(photo.JpegBytes, "image/jpeg", message: null, filename: "photo.jpg", ct: cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            AppendLog($"CaptureAndSendPhoto error: {ex.GetType().Name}: {ex.Message}");
            Ui(() =>
            {
                _renderer.CallState = MuseCallState.Error;
                _renderer.StatusText = $"Photo impossible : {ex.Message}";
            });
            await Task.Delay(2200).ConfigureAwait(false);
            Ui(() => _renderer.CallState = MuseCallState.Idle);
        }
        finally
        {
            Volatile.Write(ref _capturingPhoto, 0);
        }
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        switch (e.KeyCode)
        {
            case Keys.Escape:
                if (_renderer.SettingsOpen)
                {
                    _renderer.SettingsOpen = false;
                }
                else if (_webAppOverlay.IsOpen)
                {
                    _webAppOverlay.CloseApp();
                }
                else if (_renderer.HasOverlayImage)
                {
                    _renderer.ClearOverlayImage();
                }
                else
                {
                    Close();
                }
                break;
            case Keys.Space:
            case Keys.D: HandleFaceTap(); break;
            case Keys.P: _ = CaptureAndSendPhotoAsync("front"); break;
            case Keys.R: StartOrRestartLiveLink(); break;
            case Keys.V: _renderer.UseEveFace = !_renderer.UseEveFace; break;
            case Keys.F6: _sensors.SimulateShake(); break;
            case Keys.F7: _sensors.SimulateFlipToggle(); break;
            case Keys.F8: _sensors.SimulateDarkToggle(); break;
        }
    }

    private void OnPaintSurface(object? sender, SKPaintSurfaceEventArgs e)
    {
        if (_renderer.UnoTable is not null && _liveLink is { DeviceTools.IsUnoTableVisible: false })
        {
            _renderer.UnoTable = null;
        }
        double now = _clock.Elapsed.TotalSeconds;
        double dt = Math.Clamp(now - _prevSec, 0.001, 0.1);
        _prevSec = now;
        _renderer.Draw(e.Surface.Canvas, e.Info.Width, e.Info.Height, now, dt);
    }

    private void Ui(Action action)
    {
        if (IsDisposed || !IsHandleCreated) return;
        if (InvokeRequired)
        {
            try { BeginInvoke(action); } catch { }
        }
        else
        {
            action();
        }
    }

    private void PlayLocalSoundEffect(string soundName)
    {
        if (_faceDown || _speaking) return;
        if (TabletApp.AI.RobotSounds.Render(soundName) is not { Length: > 0 } pcm) return;
        _wakeListener?.Pause();
        _speaker.WritePcm24k(pcm);
        int ms = Math.Clamp((int)(pcm.Length / (MuseVoiceCall.SampleRate * 2.0) * 1000.0) + 220, 350, 3000);
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(ms, _appCts.Token).ConfigureAwait(false);
                Ui(ResumeWakeWordIfIdle);
            }
            catch
            {
            }
        });
    }

    private void TriggerStoryTimeoutCheck()
    {
        MuseLiveLink? link = _liveLink;
        if (link is not { IsConnected: true, IsRegistered: true }) return;

        AppendLog("Spotify story 30-min timer elapsed -> pausing playback and asking if she wants to continue");
        _awaitingStoryContinueAnswer = true;
        _spotifyDucking.OnStoryTimerAutoPause();
        _webAppOverlay.PauseSpotifyIfOpen();
        _wakeListener?.Pause();
        _agentBusy = true;
        _lastAgentActivityUtc = DateTime.UtcNow;
        _renderer.WakeUp(_clock.Elapsed);

        _ = Task.Run(async () =>
        {
            try
            {
                await link.DeviceTools.Spotify.ControlPlaybackAsync("pause", ct: _appCts.Token).ConfigureAwait(false);
            }
            catch
            {
            }

            try
            {
                string directive =
                    "Ça fait 30 minutes que Mayssam écoute des histoires sur Spotify et la lecture vient d'être mise en pause automatiquement. " +
                    "Demande-lui doucement en une seule phrase courte : « Ça fait 30 minutes qu'on écoute des histoires, veux-tu continuer ? » " +
                    "Ne reprends PAS la lecture tout de suite : attends sa réponse. Si elle dit oui, appelle `spotify.control(action=\"resume\")`. Si elle dit non, dis simplement bonne nuit / à bientôt sans reprendre.";
                await link.SendSystemDirectiveAsync("Fin minuteur histoire 30 min", directive, voiceOutput: true, _appCts.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                AppendLog($"Spotify story timeout prompt error: {ex.Message}");
                _awaitingStoryContinueAnswer = false;
                Ui(() =>
                {
                    _agentBusy = false;
                    ResumeWakeWordIfIdle();
                });
            }
        });
    }

    private void PasteSpotifyClientIdFromClipboard()
    {
        MuseSpotifyClient? sp = _liveLink?.DeviceTools.Spotify;
        if (sp is null) return;
        try
        {
            string raw = Clipboard.ContainsText() ? Clipboard.GetText().Trim() : "";
            if (string.IsNullOrWhiteSpace(raw) || raw.Length < 16 || raw.Any(char.IsWhiteSpace))
            {
                _renderer.SettingsPanel.ShowNotice("Presse-papiers vide ou Client ID invalide");
                return;
            }
            sp.SetClientId(raw);
            _renderer.SettingsPanel.SyncSpotifyState(sp);
            _renderer.SettingsPanel.ShowNotice("Client ID Spotify enregistré ! Clique sur « Connecter Spotify »");
            AppendLog($"Settings: Spotify Client ID saved (len={raw.Length})");
        }
        catch (Exception ex)
        {
            _renderer.SettingsPanel.ShowNotice($"Erreur collage : {ex.Message}");
        }
    }

    private void ConnectSpotifyFromPanel()
    {
        MuseSpotifyClient? sp = _liveLink?.DeviceTools.Spotify;
        if (sp is null) return;
        if (!sp.HasClientId)
        {
            _renderer.SettingsPanel.ShowNotice("Colle d'abord ton Client ID Spotify");
            return;
        }
        _renderer.SettingsPanel.SpotifyStatusLine = "Connexion Spotify ouverte…";
        _renderer.SettingsPanel.ShowNotice("Connecte-toi à Spotify dans l'écran intégré");
        _canvas.Invalidate();
        _ = Task.Run(async () =>
        {
            var (ok, msg) = await sp.AuthorizeInBrowserAsync(
                openBrowser: authUrl => Ui(() => _ = _webAppOverlay.ShowSpotifyOAuthAsync(authUrl)),
                ct: _appCts.Token).ConfigureAwait(false);
            AppendLog($"Settings: Spotify OAuth ok={ok} msg={msg}");
            Ui(() =>
            {
                if (_webAppOverlay.IsSpotifyOAuthOpen)
                {
                    _webAppOverlay.CloseApp();
                }
                _renderer.SettingsPanel.SyncSpotifyState(sp);
                _renderer.SettingsPanel.SpotifyStatusLine = msg;
                _renderer.SettingsPanel.ShowNotice(msg);
                _canvas.Invalidate();
            });
            if (ok) RefreshSpotifyPlaylistNamesInBackground();
        });
    }

    private void DisconnectSpotifyFromPanel()
    {
        MuseSpotifyClient? sp = _liveLink?.DeviceTools.Spotify;
        if (sp is null) return;
        sp.Disconnect();
        _renderer.SettingsPanel.SyncSpotifyState(sp);
        _renderer.SettingsPanel.SpotifyStatusLine = "Spotify déconnecté.";
        _renderer.SettingsPanel.ShowNotice("Compte Spotify déconnecté");
        AppendLog("Settings: Spotify disconnected");
    }

    private void RefreshSpotifyPlaylistNamesInBackground()
    {
        MuseSpotifyClient? sp = _liveLink?.DeviceTools.Spotify;
        if (sp is null || !sp.IsConnected) return;
        _ = Task.Run(async () =>
        {
            try
            {
                bool changed = await sp.RefreshMissingPlaylistNamesAsync(_appCts.Token).ConfigureAwait(false);
                if (changed)
                {
                    Ui(() =>
                    {
                        _renderer.SettingsPanel.SyncSpotifyState(sp);
                        _canvas.Invalidate();
                    });
                }
            }
            catch
            {
            }
        });
    }

    private void PasteSpotifyPlaylistFromClipboard()
    {
        MuseSpotifyClient? sp = _liveLink?.DeviceTools.Spotify;
        if (sp is null) return;
        try
        {
            string raw = Clipboard.ContainsText() ? Clipboard.GetText().Trim() : "";
            if (!sp.AddOrSetDefaultPlaylist(raw))
            {
                _renderer.SettingsPanel.ShowNotice("Copie une URL open.spotify.com/playlist/… d'abord");
                return;
            }
            _renderer.SettingsPanel.SyncSpotifyState(sp);
            _renderer.SettingsPanel.ShowNotice("Playlist favorite ajoutée !");
            AppendLog("Settings: Spotify favorite playlist added");
            RefreshSpotifyPlaylistNamesInBackground();
        }
        catch (Exception ex)
        {
            _renderer.SettingsPanel.ShowNotice($"Erreur collage playlist : {ex.Message}");
        }
    }

    private void PlaySpotifyFavoriteFromPanel(string? uri)
    {
        MuseLiveLink? link = _liveLink;
        if (link is null || string.IsNullOrWhiteSpace(uri)) return;
        if (!link.DeviceTools.Spotify.IsConnected)
        {
            _renderer.SettingsPanel.ShowNotice("Connecte d'abord Spotify Premium");
            return;
        }
        _renderer.SettingsOpen = false;
        _ = Task.Run(async () =>
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(JsonSerializer.Serialize(new { uri, shuffle = true }));
                await link.DeviceTools.TryExecuteAsync("spotify.play", doc.RootElement, _appCts.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                AppendLog($"Settings Spotify play favorite error: {ex.Message}");
            }
        });
    }

    private void DeleteSpotifyFavoriteFromPanel(string? uri)
    {
        MuseSpotifyClient? sp = _liveLink?.DeviceTools.Spotify;
        if (sp is null || string.IsNullOrWhiteSpace(uri)) return;
        if (!_renderer.SettingsPanel.ConsumeOrArmDeleteConfirm("sp:" + uri))
        {
            _renderer.SettingsPanel.ShowNotice("Appuie une 2ᵉ fois pour retirer la playlist");
            return;
        }
        var (removed, msg) = sp.RemoveFavoritePlaylist(uri);
        _renderer.SettingsPanel.SyncSpotifyState(sp);
        _renderer.SettingsPanel.ShowNotice(msg);
        AppendLog($"Settings Spotify remove favorite (removed={removed}): {msg}");
    }

    private void EnsureSingLyricsLoadedInBackground(string? trackUri)
    {
        string uri = string.IsNullOrWhiteSpace(trackUri) ? MuseSingController.TargetTrackUri : trackUri.Trim();
        MuseMouthTrack? mouthTrack = _lyricsStore.LoadMouthTrack(uri);
        _activeMouthTrack = mouthTrack;
        if (mouthTrack is not null)
        {
            AppendLog($"Sing mouth track loaded: {mouthTrack.Segments.Count} segments (offset={mouthTrack.OffsetMs}ms)");
        }
        if (_activeSingLyrics is { Lines.Count: > 0 } existing && string.Equals(existing.TrackUri, uri, StringComparison.Ordinal))
        {
            return;
        }
        if (Interlocked.CompareExchange(ref _singLyricsFetchInFlight, 1, 0) != 0)
        {
            return;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                MuseLyricsDocument? doc = await _lyricsStore.GetOrFetchAsync(
                    uri,
                    MuseSingController.TargetTrackTitle,
                    MuseSingController.TargetTrackArtist,
                    MuseSingController.TargetTrackDurationSec,
                    _appCts.Token).ConfigureAwait(false);
                if (doc is not null)
                {
                    _activeSingLyrics = doc;
                    AppendLog($"Sing lyrics ready: {doc.Lines.Count} lines (cache={doc.FromCache}, offset={doc.SyncOffsetMs}ms)");
                }
                else
                {
                    AppendLog("Sing lyrics unavailable (LRCLIB/cache) -> fallback rhythmic lip-sync");
                }
            }
            catch (Exception ex)
            {
                AppendLog($"Sing lyrics fetch error: {ex.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref _singLyricsFetchInFlight, 0);
            }
        });
    }

    private void UpdateSingVisuals()
    {
        if (!_singController.IsActive)
        {
            ClearSingVisuals();
            return;
        }

        MuseSingVisualFrame frame = MuseSingLipSync.Evaluate(
            _singController.State,
            _singController.GetCurrentPositionMs(),
            _clock.Elapsed.TotalSeconds,
            _activeSingLyrics,
            _loopbackEnergy.CurrentRms,
            _loopbackEnergy.HasLiveSignal,
            _activeMouthTrack);
        _renderer.SingMouthOverride = frame.Mouth;
        _renderer.SingExpressionOverride = frame.Expression;
        _renderer.SingLyricText = frame.ActiveLyricLine;
    }

    private bool CanRunSingHeadDance() =>
        !_faceDown && !_renderer.SettingsOpen && !_webAppOverlay.IsOpen && _renderer.UnoTable is null;

    private void StartSingHeadDance()
    {
        if (!_singController.IsPlaying || !CanRunSingHeadDance()) return;
        MuseHeadController? head = _liveLink?.DeviceTools.Head;
        if (head is null) return;
        if (_singHeadActive) return;

        _singHeadActive = true;
        _singHeadNextChunkUtc = DateTime.UtcNow.AddSeconds(MuseSingHeadDance.ChunkResendIntervalSec);
        if (Interlocked.CompareExchange(ref _singHeadSendInFlight, 1, 0) != 0) return;

        _ = Task.Run(async () =>
        {
            try
            {
                MuseHeadPoseState pose = await head.TryPingPoseAsync(_appCts.Token).ConfigureAwait(false);
                if (!pose.Connected)
                {
                    AppendLog("Sing head dance skipped (head server unreachable or on battery)");
                    Ui(() => _singHeadActive = false);
                    return;
                }
                MuseSingHeadPose anchor = MuseSingHeadDance.ComputeSafeAnchor(pose.Yaw, pose.Pitch);
                _singHeadAnchorYaw = anchor.Yaw;
                _singHeadAnchorPitch = anchor.Pitch;
                AppendLog($"Sing head dance started around anchor=(yaw={anchor.Yaw:F1}, pitch={anchor.Pitch:F1})");

                if (!_singController.IsPlaying || !_singHeadActive) return;
                await SendNextSingHeadChunkAsync(head, pose.Yaw, pose.Pitch).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                AppendLog($"Sing head dance start error: {ex.Message}");
                Ui(() => _singHeadActive = false);
            }
            finally
            {
                Interlocked.Exchange(ref _singHeadSendInFlight, 0);
            }
        });
    }

    private void TickSingHeadDance()
    {
        if (!_singHeadActive) return;
        if (!_singController.IsPlaying || !CanRunSingHeadDance())
        {
            StopSingHeadDance(returnToAnchor: true);
            return;
        }
        if (DateTime.UtcNow < _singHeadNextChunkUtc) return;
        MuseHeadController? head = _liveLink?.DeviceTools.Head;
        if (head is null) return;
        if (Interlocked.CompareExchange(ref _singHeadSendInFlight, 1, 0) != 0) return;

        _singHeadNextChunkUtc = DateTime.UtcNow.AddSeconds(MuseSingHeadDance.ChunkResendIntervalSec);
        _ = Task.Run(async () =>
        {
            try
            {
                await SendNextSingHeadChunkAsync(head).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                AppendLog($"Sing head dance chunk error: {ex.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref _singHeadSendInFlight, 0);
            }
        });
    }

    private async Task SendNextSingHeadChunkAsync(MuseHeadController head, double? currentYaw = null, double? currentPitch = null)
    {
        MuseSingSnapshot snap = _singController.GetSnapshot();
        if (!snap.IsPlaying) return;
        double maxMs = snap.DurationMs > 0 ? snap.DurationMs : MuseSingController.TargetTrackDurationSec * 1000.0;
        string movesJson = MuseSingHeadDance.BuildMovesChunkJson(
            snap.PositionMs,
            maxMs,
            _singHeadAnchorYaw,
            _singHeadAnchorPitch,
            MuseSingHeadDance.DefaultChunkDurationMs,
            currentYaw,
            currentPitch);
        MuseHeadCommandResult res = await head.SendAbsoluteMovesJsonAsync(movesJson, _appCts.Token).ConfigureAwait(false);
        if (!res.Connected)
        {
            AppendLog($"Sing head dance stopped ({res.ReplyOrReason})");
            Ui(() => _singHeadActive = false);
        }
    }

    private void StopSingHeadDance(bool returnToAnchor)
    {
        if (!_singHeadActive) return;
        _singHeadActive = false;
        _singHeadNextChunkUtc = DateTime.MinValue;
        if (!returnToAnchor) return;

        MuseHeadController? head = _liveLink?.DeviceTools.Head;
        if (head is null) return;
        double yaw = _singHeadAnchorYaw;
        double pitch = _singHeadAnchorPitch;
        _ = Task.Run(async () =>
        {
            try
            {
                await head.SendPoseAsync(yaw, pitch, 0.0, _appCts.Token).ConfigureAwait(false);
            }
            catch
            {
            }
        });
    }

    private void ClearSingVisuals()
    {
        _renderer.SingMouthOverride = null;
        _renderer.SingExpressionOverride = null;
        _renderer.SingLyricText = "";
    }

    private void SyncSingRendererState(MuseSingState state)
    {
        _renderer.IsSinging = state != MuseSingState.Idle;
        _renderer.IsSingBuffering = state == MuseSingState.Buffering;
        if (state == MuseSingState.Buffering)
        {
            _renderer.StatusText = _singController.IsWaitingForWidevine
                ? "Attends un petit peu, je charge la chanson…"
                : "Patate prépare sa chanson…";
        }
        else if (state == MuseSingState.Paused)
        {
            _renderer.StatusText = "Chanson en pause";
        }
        else if (state == MuseSingState.Playing)
        {
            _renderer.StatusText = "La Patate";
        }
        _canvas.Invalidate();
    }

    private void StopSingingAndBackgroundPlayer(string reason, bool pauseSpotify, bool closePlayer = false)
    {
        _singController.Stop(reason);
        _webAppOverlay.SetSingClockPoll(false);
        if (pauseSpotify)
        {
            _spotifyDucking.OnSpotifyToolAction("pause");
            if (_webAppOverlay.IsSpotifyOpen)
            {
                _webAppOverlay.PauseSpotifyIfOpen();
            }
        }
        _webAppOverlay.SetSingFullVolume(false);
        if (_webAppOverlay.IsSpotifyBackground)
        {
            if (closePlayer)
            {
                _webAppOverlay.CloseApp();
            }
            else
            {
                _webAppOverlay.TouchActivity();
            }
        }
    }

    private void OpenSpotifyPlayerFromPanel()
    {
        MuseSpotifyClient? sp = _liveLink?.DeviceTools.Spotify;
        if (sp is null) return;
        if (!sp.IsConnected)
        {
            _renderer.SettingsPanel.ShowNotice("Connecte d'abord Spotify Premium");
            return;
        }
        if (_singController.IsActive)
        {
            _singController.Stop("opened_player_ui");
            _webAppOverlay.SetSingClockPoll(false);
            _webAppOverlay.SetSingFullVolume(false);
        }
        sp.EnsureLoopbackServerStarted();
        _renderer.SettingsOpen = false;
        _ = _webAppOverlay.ShowSpotifyPlayerAsync(sp.GetPlayerPageUrl(autoResumeLast: true), "Spotify Patate");
    }

    private bool HandlePetGameAction(string actionName, string dataJson)
    {
        bool isWon = string.Equals(actionName, "game_won", StringComparison.OrdinalIgnoreCase);
        bool isLost = string.Equals(actionName, "game_lost", StringComparison.OrdinalIgnoreCase);
        bool isEnergy = string.Equals(actionName, "energy_changed", StringComparison.OrdinalIgnoreCase);
        if (!isWon && !isLost && !isEnergy) return false;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(dataJson) ? "{}" : dataJson);
            JsonElement root = doc.RootElement;
            string? game = root.TryGetProperty("game", out JsonElement g) && g.ValueKind == JsonValueKind.String ? g.GetString() : null;
            DateTime now = DateTime.Now;
            if (isEnergy)
            {
                if (root.TryGetProperty("energy", out JsonElement e) && e.TryGetInt32(out int energy))
                {
                    bool increased = _petStore.SetEnergyMirror(energy, now);
                    AppendLog($"Pet energy_changed: energy={_petStore.Energy} (increased={increased})");
                }
                else
                {
                    return false;
                }
            }
            else if (isWon && string.Equals(game, "feed_patate", StringComparison.OrdinalIgnoreCase))
            {
                _petStore.RecordMeal(now);
                _renderer.HappyUntilUtc = DateTime.UtcNow.AddMinutes(10);
                AppendLog($"Pet meal recorded (feed_patate won): energy={_petStore.Energy}/5, bathroom due in 30 min, happy 10 min");
            }
            else if (isWon && string.Equals(game, "patate_runner", StringComparison.OrdinalIgnoreCase))
            {
                _petStore.ClearBathroom();
                _renderer.HappyUntilUtc = DateTime.UtcNow.AddMinutes(10);
                AppendLog("Pet bathroom done (patate_runner won), happy 10 min");
            }
            else if (isLost)
            {
                AppendLog($"Pet game_lost: {game} (no state change)");
            }
            else
            {
                return false;
            }
            RefreshPetNeedIcons();
            return true;
        }
        catch (Exception ex)
        {
            AppendLog($"Pet game action error: {ex.Message}");
            return true;
        }
    }

    private bool HandleFaceTrackingAction(string actionName, string dataJson)
    {
        if (string.Equals(actionName, "face_tracking_start", StringComparison.OrdinalIgnoreCase))
        {
            int? targetHz = null;
            int? intraOpNumThreads = null;
            int? inputWidth = null;
            int? inputHeight = null;
            try
            {
                using JsonDocument doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(dataJson) ? "{}" : dataJson);
                JsonElement root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object)
                {
                    if (root.TryGetProperty("targetHz", out JsonElement hzEl) && hzEl.ValueKind == JsonValueKind.Number)
                    {
                        if (hzEl.TryGetInt32(out int hzInt)) targetHz = hzInt;
                        else targetHz = (int)Math.Round(hzEl.GetDouble());
                    }
                    if (root.TryGetProperty("intraOpNumThreads", out JsonElement thEl)
                        && thEl.ValueKind == JsonValueKind.Number
                        && thEl.TryGetInt32(out int thInt))
                    {
                        intraOpNumThreads = thInt;
                    }
                    if (root.TryGetProperty("inputWidth", out JsonElement wEl)
                        && wEl.ValueKind == JsonValueKind.Number
                        && wEl.TryGetInt32(out int wInt))
                    {
                        inputWidth = wInt;
                    }
                    if (root.TryGetProperty("inputHeight", out JsonElement hEl)
                        && hEl.ValueKind == JsonValueKind.Number
                        && hEl.TryGetInt32(out int hInt))
                    {
                        inputHeight = hInt;
                    }
                }
            }
            catch (Exception ex)
            {
                AppendLog($"FaceTracker start parse warning: {ex.Message}");
            }

            AppendLog($"FaceTracker action: face_tracking_start (targetHz={targetHz?.ToString() ?? "default"}, threads={intraOpNumThreads?.ToString() ?? "default"})");
            _webAppOverlay.TouchActivity();
            Volatile.Write(ref _activeFacePushGen, _webAppOverlay.CurrentFaceStreamGeneration);
            _ = _faceTracker.StartAsync(targetHz, intraOpNumThreads, inputWidth, inputHeight, _appCts.Token);
            return true;
        }

        if (string.Equals(actionName, "face_tracking_stop", StringComparison.OrdinalIgnoreCase))
        {
            if (!_faceTracker.IsRunning && Volatile.Read(ref _activeFacePushGen) < 0)
            {
                return true;
            }
            AppendLog("FaceTracker action: face_tracking_stop");
            long gen = Interlocked.Exchange(ref _activeFacePushGen, -1);
            if (gen >= 0)
            {
                _webAppOverlay.PushFaceSample(FaceSample.ForStatus("stopped", 0), gen);
            }
            _ = _faceTracker.StopAsync();
            return true;
        }

        return false;
    }

    private void HandleWebOverlayAction(string actionName, string dataJson)
    {
        if (HandlePetGameAction(actionName, dataJson)) return;
        if (HandleFaceTrackingAction(actionName, dataJson)) return;

        MuseLiveLink? link = _liveLink;
        if (link is null) return;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(dataJson) ? "{}" : dataJson);
            JsonElement root = doc.RootElement;
            string? ReadStr(string key) =>
                root.TryGetProperty(key, out JsonElement el) && el.ValueKind == JsonValueKind.String
                    ? el.GetString()
                    : null;

            if (string.Equals(actionName, "open_game", StringComparison.OrdinalIgnoreCase))
            {
                string? gameName = ReadStr("name");
                if (MuseDeviceTools.TryLoadGameApp(Path.Combine(_store.StateDirectory, "apps"), gameName, out string slug, out string title, out string html))
                {
                    AppendLog($"Games menu: opening game '{slug}'");
                    _liveLink?.DeviceTools.SetCurrentAppSlug(slug);
                    _ = _webAppOverlay.ShowHtmlAsync(html, title);
                }
                else
                {
                    AppendLog($"Games menu: game not found or invalid prefix: '{gameName}'");
                }
            }
            else if (string.Equals(actionName, "spotify_ready", StringComparison.OrdinalIgnoreCase))
            {
                string? deviceId = ReadStr("deviceId");
                if (!string.IsNullOrWhiteSpace(deviceId))
                {
                    link.DeviceTools.Spotify.NotifyTabletPlayerReady(deviceId);
                }
                if (_singController.IsActive)
                {
                    _webAppOverlay.SetSingClockPoll(true);
                    _webAppOverlay.SetSingFullVolume(true);
                }
                if (_singController.IsWaitingForWidevine)
                {
                    _webAppOverlay.BeginSpotifyWidevineWarmup(0);
                }
            }
            else if (string.Equals(actionName, "spotify_eme_prewarm", StringComparison.OrdinalIgnoreCase))
            {
                bool ok = root.TryGetProperty("ok", out JsonElement okEl) && okEl.ValueKind == JsonValueKind.True;
                int ms = root.TryGetProperty("elapsed_ms", out JsonElement msEl) && msEl.TryGetInt32(out int mVal) ? mVal : -1;
                string err = ReadStr("error") ?? "";
                AppendLog(ok
                    ? $"Spotify EME prewarm ok ({ms} ms)"
                    : $"Spotify EME prewarm failed ({ms} ms): {err}");
            }
            else if (string.Equals(actionName, "spotify_widevine_warming", StringComparison.OrdinalIgnoreCase))
            {
                bool isStory = (root.TryGetProperty("is_story", out JsonElement stEl) && stEl.ValueKind == JsonValueKind.True)
                    || link.DeviceTools.Spotify.LastPlayRequestedIsStory;
                int targetPosMs = root.TryGetProperty("target_pos_ms", out JsonElement tpEl) && tpEl.TryGetInt32(out int tpVal) ? tpVal : 0;
                AppendLog($"Spotify Widevine warming (isStory={isStory}, singing={_singController.IsActive}, targetPos={targetPosMs}ms)");
                _webAppOverlay.TouchActivity();
                if (_singController.IsActive)
                {
                    _renderer.StatusText = "Attends un petit peu, je charge la chanson…";
                    _canvas.Invalidate();
                }

                bool canAnnounce = !_recording && !_speaking && !_agentBusy && !_faceDown
                    && link.IsConnected && link.IsRegistered
                    && (DateTime.UtcNow - _lastSpotifyWarmupAnnouncementUtc).TotalSeconds >= 25.0;
                if (canAnnounce)
                {
                    _lastSpotifyWarmupAnnouncementUtc = DateTime.UtcNow;
                    SuppressFollowUpAfterToolAction("spotify_warmup", 35);
                    string phrase = _singController.IsActive
                        ? "Attends un petit peu, je charge la chanson !"
                        : (isStory
                            ? "Attends un petit peu, je charge l'histoire !"
                            : "Attends un petit peu, je charge la musique !");
                    AppendLog($"Spotify Widevine warming -> requesting voice announcement: \"{phrase}\"");
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await link.RequestVoiceRepeatAsync(phrase, _appCts.Token).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            AppendLog($"Spotify warmup announcement error: {ex.Message}");
                        }
                    });
                }
            }
            else if (string.Equals(actionName, "spotify_widevine_ready", StringComparison.OrdinalIgnoreCase))
            {
                int seekMs = root.TryGetProperty("seek_ms", out JsonElement sEl) && sEl.TryGetInt32(out int sVal) ? sVal : -1;
                bool fallback = root.TryGetProperty("fallback", out JsonElement fEl) && fEl.ValueKind == JsonValueKind.True;
                AppendLog($"Spotify Widevine ready (seek_ms={seekMs}, fallback={fallback})");
                _webAppOverlay.TouchActivity();
                _singController.NotifyWidevineReady(expectSeekToStart: seekMs == 0 && !fallback);
            }
            else if (string.Equals(actionName, "spotify_error", StringComparison.OrdinalIgnoreCase))
            {
                string kind = ReadStr("kind") ?? "unknown";
                string msg = ReadStr("message") ?? "";
                AppendLog($"Spotify SDK event ({kind}): {msg}");
            }
            else if (string.Equals(actionName, "spotify_state", StringComparison.OrdinalIgnoreCase)
                || string.Equals(actionName, "spotify_clock", StringComparison.OrdinalIgnoreCase))
            {
                bool isStateEvent = string.Equals(actionName, "spotify_state", StringComparison.OrdinalIgnoreCase);
                bool hasPlaying = root.TryGetProperty("playing", out JsonElement playEl)
                    && (playEl.ValueKind == JsonValueKind.True || playEl.ValueKind == JsonValueKind.False);
                if (hasPlaying)
                {
                    bool playing = playEl.GetBoolean();
                    bool loading = root.TryGetProperty("loading", out JsonElement loadEl)
                        && (loadEl.ValueKind == JsonValueKind.True || loadEl.ValueKind == JsonValueKind.False)
                        && loadEl.GetBoolean();
                    string? uri = ReadStr("uri");
                    int posMs = root.TryGetProperty("position_ms", out JsonElement pEl) && pEl.TryGetInt32(out int pVal) ? pVal : 0;
                    int durMs = root.TryGetProperty("duration_ms", out JsonElement dEl) && dEl.TryGetInt32(out int dVal) ? dVal : 0;

                    if (_singController.IsActive)
                    {
                        bool jumpedBack = _lastSingClockPosMs >= 0 && posMs + 50 < _lastSingClockPosMs;
                        bool flagChanged = playing != _lastSingClockPlaying || loading != _lastSingClockLoading;
                        bool dueHeartbeat = (DateTime.UtcNow - _lastSingClockLogUtc).TotalSeconds >= 2.0;
                        if (isStateEvent || jumpedBack || flagChanged || dueHeartbeat)
                        {
                            _lastSingClockLogUtc = DateTime.UtcNow;
                            string q = ReadStr("quality") ?? "";
                            string qPart = q.Length > 0 ? $" q={q}" : "";
                            AppendLog($"Sing {(isStateEvent ? "state_ev" : "clock")}: playing={playing} loading={loading} pos={posMs} prevPos={_lastSingClockPosMs} dur={durMs} local={_singController.GetCurrentPositionMs():F0} back={jumpedBack}{qPart}");
                        }
                        _lastSingClockPosMs = posMs;
                        _lastSingClockPlaying = playing;
                        _lastSingClockLoading = loading;
                    }

                    _singController.UpdatePlaybackState(uri, playing, loading, posMs, durMs);

                    if (isStateEvent)
                    {
                        _spotifyDucking.OnPlayerStateChanged(playing);
                        if (playing)
                        {
                            _webAppOverlay.TouchActivity();
                            if (_recording && (_isFollowUpListening || _isThinkingListening) && !_heardSpeechInRecording)
                            {
                                try { _recordCts?.Cancel(); } catch { }
                            }
                        }
                    }
                }
            }
            else if (string.Equals(actionName, "spotify_story_started", StringComparison.OrdinalIgnoreCase))
            {
                _awaitingStoryContinueAnswer = false;
                _storyAutoPauseDeadlineUtc = DateTime.UtcNow + StorySessionDuration;
                AppendLog($"Spotify tactile story started -> 30-min timer armed (until {_storyAutoPauseDeadlineUtc:HH:mm} UTC)");
            }
            else if (string.Equals(actionName, "spotify_music_started", StringComparison.OrdinalIgnoreCase))
            {
                _awaitingStoryContinueAnswer = false;
                _storyAutoPauseDeadlineUtc = null;
            }
            else if (string.Equals(actionName, "tv_launch", StringComparison.OrdinalIgnoreCase))
            {
                string? device = ReadStr("device") ?? "Télé du bas";
                string? platform = ReadStr("platform");
                string? url = ReadStr("url");
                string? title = ReadStr("title");
                if (string.IsNullOrWhiteSpace(url)) return;

                AppendLog($"WebAction tv_launch: device={device} platform={platform} title={title} url={url}");
                _ = Task.Run(async () =>
                {
                    try
                    {
                        MuseTvLaunchResult res = await link.DeviceTools
                            .LaunchTvShowAsync(device, url, platform, title, _appCts.Token)
                            .ConfigureAwait(false);
                        AppendLog($"WebAction tv_launch result: ok={res.Ok} msg={res.Message}");
                        Ui(() => _renderer.StatusText = res.Message);
                    }
                    catch (Exception ex)
                    {
                        AppendLog($"WebAction tv_launch error: {ex.Message}");
                    }
                });
            }
        }
        catch (Exception ex)
        {
            AppendLog($"WebAction ({actionName}) parse error: {ex.Message}");
        }
    }

    /// <summary>Bulle de pensée touchée : l'agent lit la pensée (`thought.get`), la dit dans sa voix, puis la consomme (`thought.clear`).</summary>
    private void HandleThoughtTap()
    {
        _renderer.WakeUp(_clock.Elapsed);
        MuseLiveLink? link = _liveLink;
        if (link?.DeviceTools is not { } tools) return;
        var thought = tools.Thoughts.GetActive(DateTime.UtcNow);
        if (thought is null)
        {
            _renderer.HasPendingThought = false;
            return;
        }
        AppendLog($"Thought bubble tapped -> type={thought.Type}");
        if (link is not { IsConnected: true, IsRegistered: true })
        {
            // Agent injoignable : pas de voix native de repli — la pensée reste en attente et s'affiche en sous-titre.
            _renderer.CaptionText = thought.Text;
            AppendLog("Thought tap while Muse offline: pensée affichée en sous-titre, non consommée");
            return;
        }
        if (_recording || _speaking || _agentBusy) return;

        _agentBusy = true;
        _lastAgentActivityUtc = DateTime.UtcNow;
        _renderer.CallState = MuseCallState.Working;
        _renderer.StatusText = "Je te dis ce que j'ai en tête…";
        _canvas.Invalidate();
        _ = Task.Run(async () =>
        {
            try
            {
                string directive =
                    "L'enfant vient de toucher ta bulle de pensée : appelle thought.get() pour lire ta pensée en attente, " +
                    "dis-la à voix haute avec ton ton habituel en 1-2 phrases courtes en français, puis appelle thought.clear(reason=\"said\") pour éteindre la bulle. " +
                    "Si thought.get() renvoie null, dis simplement que tu n'as rien de spécial à dire.";
                await link.SendSystemDirectiveAsync("Pensée en attente", directive, voiceOutput: true, _appCts.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                AppendLog($"Thought tap delivery error: {ex.Message}");
                Ui(() =>
                {
                    _agentBusy = false;
                    _renderer.CallState = MuseCallState.Idle;
                    _renderer.CaptionText = thought.Text;
                    ResumeWakeWordIfIdle();
                });
            }
        });
    }

    private void DeliverInboxMessagesOnTap()
    {
        MuseLiveLink? link = _liveLink;
        if (link is not { IsConnected: true, IsRegistered: true }) return;
        if (_recording || _speaking || _agentBusy) return;

        IReadOnlyList<MuseInboxMessage> msgs = link.DeviceTools.Inbox.Consume(id: null, DateTime.UtcNow);
        if (msgs.Count == 0) return;

        AppendLog($"Inbox tapped -> delivering {msgs.Count} queued message(s)");
        _wakeListener?.Pause();
        _agentBusy = true;
        _lastAgentActivityUtc = DateTime.UtcNow;
        _renderer.WakeUp(_clock.Elapsed);
        _renderer.CallState = MuseCallState.Working;
        _renderer.StatusText = msgs.Count == 1 ? "Je te lis ton message…" : $"Je te lis tes {msgs.Count} messages…";
        _canvas.Invalidate();

        string joined = string.Join(" | ", msgs.Select((m, i) => $"{i + 1}. {m.Title} : {m.Message}"));
        _ = Task.Run(async () =>
        {
            try
            {
                string directive =
                    $"L'utilisateur vient de cliquer sur le badge de notification pour écouter ses {msgs.Count} message(s) en attente : {joined}. " +
                    "Lis-les naturellement et joyeusement en français (court et clair), puis demande si elle veut en savoir plus ou lancer quelque chose.";
                await link.SendSystemDirectiveAsync("Lecture boîte à messages", directive, voiceOutput: true, _appCts.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                AppendLog($"Inbox tap delivery error: {ex.Message}");
                Ui(() =>
                {
                    _agentBusy = false;
                    _renderer.CallState = MuseCallState.Idle;
                    ResumeWakeWordIfIdle();
                });
            }
        });
    }

    private void SuppressFollowUpAfterToolAction(string reason, int seconds = 30)
    {
        _suppressFollowUpUntilUtc = DateTime.UtcNow.AddSeconds(seconds);
        _handoffHoldUntilUtc = DateTime.MinValue;
        AppendLog($"Follow-up suppressed for {seconds}s after action ({reason})");
        Ui(() =>
        {
            if (_webAppOverlay.IsOpen)
            {
                _webAppOverlay.TouchActivity();
            }
            if (_recording && (_isFollowUpListening || _isThinkingListening) && !_heardSpeechInRecording)
            {
                try { _recordCts?.Cancel(); } catch { }
            }
        });
    }

    private void PauseSpotifyForConversation(string reason)
    {
        if (!_webAppOverlay.IsSpotifyOpen) return;
        bool armedResume = _spotifyDucking.BeginConversationPause(spotifyOpen: true);
        _webAppOverlay.PauseSpotifyIfOpen();
        if (armedResume)
        {
            AppendLog($"Spotify auto-paused for conversation ({reason}) -> will auto-resume when discussion ends");
        }
    }

    private void SetPendingSpeakerFace(byte[]? jpegBytes)
    {
        if (jpegBytes is not { Length: > 0 }) return;
        lock (_speakerFaceLock)
        {
            _pendingSpeakerFaceJpeg = jpegBytes;
            _pendingSpeakerFaceUtc = DateTime.UtcNow;
        }
    }

    private void ClearPendingSpeakerFace()
    {
        lock (_speakerFaceLock)
        {
            _pendingSpeakerFaceJpeg = null;
            _pendingSpeakerFaceUtc = DateTime.MinValue;
        }
    }

    private byte[]? TakePendingSpeakerFaceJpeg()
    {
        lock (_speakerFaceLock)
        {
            byte[]? data = _pendingSpeakerFaceJpeg;
            DateTime capturedAt = _pendingSpeakerFaceUtc;
            _pendingSpeakerFaceJpeg = null;
            _pendingSpeakerFaceUtc = DateTime.MinValue;
            if (data is { Length: > 0 } && (DateTime.UtcNow - capturedAt) <= PendingSpeakerFaceTtl)
            {
                return data;
            }
            return null;
        }
    }

    private void TryStartConversationFaceLook(MuseLiveLink link)
    {
        if (_faceDown || _renderer.SettingsOpen || _webAppOverlay.IsOpen) return;
        if (Interlocked.CompareExchange(ref _conversationFaceLookDone, 1, 0) != 0) return;
        MuseHeadController head = link.DeviceTools.Head;
        _ = Task.Run(async () =>
        {
            try
            {
                MuseSpeakerLookResult? lookRes = await MuseFaceFramer.LookAtSpeakerAsync(head, _appCts.Token, msg => Ui(() => AppendLog(msg)), adjustPitch: true).ConfigureAwait(false);
                if (lookRes is { FoundFace: true, FaceJpegBytes.Length: > 0 })
                {
                    SetPendingSpeakerFace(lookRes.FaceJpegBytes);
                    Ui(() => AppendLog($"SpeakerLook captured silent face crop ({lookRes.FaceJpegBytes.Length} B) for next Muse turn"));
                }
            }
            catch (Exception ex)
            {
                Ui(() => AppendLog($"SpeakerLook background error: {ex.GetType().Name}: {ex.Message}"));
            }
        }, CancellationToken.None);
    }

    private void ResetConversationFaceLook()
    {
        Interlocked.Exchange(ref _conversationFaceLookDone, 0);
        MuseFaceFramer.CancelActiveSpeakerLook();
    }

    private void TryResumeSpotifyAfterConversation(string reason, bool fromTtsLoopExit = false)
    {
        if (_faceDown || _recording || _speaking || _agentBusy || _awaitingStoryContinueAnswer) return;
        if (!fromTtsLoopExit && _ttsReplyInFlight) return;
        if (_ttsQueue.Reader.Count > 0) return;

        ResetConversationFaceLook();
        if (!_spotifyDucking.ShouldResumeOnConversationEnd) return;

        Ui(() =>
        {
            if (_faceDown || _recording || _speaking || _agentBusy || _awaitingStoryContinueAnswer) return;
            if (!fromTtsLoopExit && _ttsReplyInFlight) return;
            if (_ttsQueue.Reader.Count > 0) return;
            if (!_spotifyDucking.ConsumeResumeOnConversationEnd(_webAppOverlay.IsSpotifyOpen)) return;
            if (_webAppOverlay.ResumeSpotifyIfOpen())
            {
                AppendLog($"Spotify auto-resumed after conversation ({reason})");
            }
        });
    }

    private bool TryOfferInboxAtEndOfConversation()
    {
        if (_inboxOfferedThisSession) return false;
        MuseLiveLink? link = _liveLink;
        if (link is not { IsConnected: true, IsRegistered: true }) return false;
        if (_webAppOverlay.IsOpen || _renderer.SettingsOpen || _renderer.UnoTable is not null || _singController.IsActive) return false;

        int count = link.DeviceTools.Inbox.CountActive(DateTime.UtcNow);
        if (count <= 0) return false;

        _inboxOfferedThisSession = true;
        AppendLog($"EndOfConversation: offering {count} inbox message(s) to user");
        _agentBusy = true;
        _lastAgentActivityUtc = DateTime.UtcNow;
        _ = Task.Run(async () =>
        {
            try
            {
                string phrase = count == 1
                    ? "J'ai un message pour toi, veux-tu l'écouter ?"
                    : $"J'ai {count} messages pour toi, veux-tu les écouter ?";
                string directive =
                    $"La discussion vient de se terminer sur un silence, et il y a {count} message(s) en attente dans ta boîte (`inbox`). " +
                    $"Dis simplement et naturellement : « {phrase} » SANS appeler `inbox.consume` tout de suite (attends qu'elle dise oui pour appeler `inbox.consume` et les lire !).";
                await link.SendSystemDirectiveAsync("Fin de conversation — boîte à messages", directive, voiceOutput: true, _appCts.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                AppendLog($"EndOfConversation inbox offer error: {ex.Message}");
                Ui(() => _agentBusy = false);
            }
        });
        return true;
    }

    private void TryPollEventRoutines()
    {
        MuseLiveLink? link = _liveLink;
        if (link is not { IsConnected: true, IsRegistered: true }) return;

        // Purge périodique des messages inbox expirés pour éteindre le badge automatiquement
        int activeInbox = link.DeviceTools.Inbox.CountActive(DateTime.UtcNow);
        if (_renderer.InboxCount != activeInbox)
        {
            _renderer.InboxCount = activeInbox;
            _canvas.Invalidate();
        }

        // Ne sonde les Google TV QUE si au moins une routine événementielle `tv_youtube` est activée !
        if (!link.DeviceTools.Routines.HasEnabledEventTrigger(MuseRoutineStore.TriggerTvYouTube)) return;
        if (_recording || _speaking || _agentBusy || _faceDown || _webAppOverlay.IsOpen || _renderer.SettingsOpen || _singController.IsActive) return;
        if (Interlocked.CompareExchange(ref _eventRoutinePollInProgress, 1, 0) != 0) return;

        _ = Task.Run(async () =>
        {
            try
            {
                DateTime nowUtc = DateTime.UtcNow;
                DateTime localNow = DateTime.Now;

                IReadOnlyList<MuseCastDevice> devices = await link.DeviceTools.Chromecast
                    .DiscoverDevicesAsync(forceRefresh: false, _appCts.Token).ConfigureAwait(false);
                List<MuseCastDevice> googleTvs = devices
                    .Where(d => d.Name.Contains("Télé", StringComparison.OrdinalIgnoreCase)
                                || (d.Model?.Contains("Google TV", StringComparison.OrdinalIgnoreCase) ?? false))
                    .Take(3)
                    .ToList();
                if (googleTvs.Count == 0) return;

                MuseTvNowPlaying? activeYt = null;
                foreach (MuseCastDevice tv in googleTvs)
                {
                    MuseTvNowPlaying np = await link.DeviceTools.AndroidTvAdb
                        .GetNowPlayingAsync(tv.Name, tv.IpAddress, _appCts.Token).ConfigureAwait(false);
                    if (np.IsYouTubePlaying && !string.IsNullOrWhiteSpace(np.Title))
                    {
                        activeYt = np;
                        break;
                    }
                }

                if (activeYt is null)
                {
                    _youtubeCandidateVideoKey = null;
                    return;
                }

                // Exige >= 90 s de lecture YouTube continue (évite de déclencher sur un zapping rapide)
                if (!string.Equals(_youtubeCandidateVideoKey, activeYt.VideoKey, StringComparison.OrdinalIgnoreCase))
                {
                    _youtubeCandidateVideoKey = activeYt.VideoKey;
                    _youtubeCandidateFirstSeenUtc = nowUtc;
                    AppendLog($"EventTrigger(tv_youtube): YouTube started on {activeYt.DeviceName}: \"{activeYt.Title}\" ({activeYt.ChannelOrArtist ?? "?"})");
                    return;
                }

                if ((nowUtc - _youtubeCandidateFirstSeenUtc).TotalSeconds < 90.0) return;

                IReadOnlyList<MuseRoutine> dueEvents = link.DeviceTools.Routines.FindDueEventRoutines(
                    MuseRoutineStore.TriggerTvYouTube,
                    activeYt.VideoKey,
                    nowUtc,
                    localNow,
                    _sensors.IsAmbientDark);
                if (dueEvents.Count == 0) return;

                MuseRoutine r = dueEvents[0];
                link.DeviceTools.Routines.MarkEventFired(r.Id, activeYt.VideoKey, nowUtc);
                string evtCtx = $"Google TV « {activeYt.DeviceName} » diffuse YouTube depuis > 90 s : titre « {activeYt.Title} », chaîne « {activeYt.ChannelOrArtist ?? "inconnue"} »";
                AppendLog($"EventTrigger(tv_youtube) fired routine id={r.Id} delivery={r.Delivery}: {evtCtx}");

                if (!r.IsQueuedDelivery)
                {
                    Ui(() =>
                    {
                        _agentBusy = true;
                        _lastAgentActivityUtc = DateTime.UtcNow;
                        _renderer.WakeUp(_clock.Elapsed);
                        _renderer.CallState = MuseCallState.Working;
                        _renderer.StatusText = $"{r.Label}…";
                        _canvas.Invalidate();
                    });
                }

                await link.SendRoutinePromptAsync(r, fromPending: false, eventContext: evtCtx, ct: _appCts.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                AppendLog($"EventTrigger(tv_youtube) poll error: {ex.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref _eventRoutinePollInProgress, 0);
            }
        });
    }

    private void CheckBatteryAndChargerState()
    {
        try
        {
            PowerStatus ps = SystemInformation.PowerStatus;
            PowerLineStatus line = ps.PowerLineStatus;
            float pct = ps.BatteryLifePercent;
            bool hasBattery = (ps.BatteryChargeStatus & BatteryChargeStatus.NoSystemBattery) == 0
                && pct is >= 0f and <= 1f;

            if (_lastPowerLine is PowerLineStatus.Offline && line == PowerLineStatus.Online)
            {
                _lowBatteryNotified = false;
                _lowBatteryMuseNotified = false;
                _dockDetector.NotifyPowerState(pluggedIn: true, DateTime.UtcNow);
                AppendLog($"Power: charger plugged in (battery={pct * 100f:F0}%) -> dock check armed");
                _renderer.WakeUp(_clock.Elapsed);
                _renderer.SetEmotionFromMuse("happy", _clock.Elapsed, holdSeconds: 5.0);
                if (!_recording && !_speaking)
                {
                    _renderer.StatusText = "Miam, je recharge !";
                }
                PlayLocalSoundEffect("wow");
            }
            else if (hasBattery && line == PowerLineStatus.Offline)
            {
                _dockDetector.NotifyPowerState(pluggedIn: false, DateTime.UtcNow);
                Interlocked.Exchange(ref _roomScanPromptedForDock, 0);
                if (pct <= 0.15f && !_lowBatteryNotified)
                {
                    _lowBatteryNotified = true;
                    AppendLog($"Power: low battery ({pct * 100f:F0}%)");
                    _renderer.SetEmotionFromMuse("tired", _clock.Elapsed, holdSeconds: 8.0);
                    if (!_recording && !_speaking)
                    {
                        _renderer.StatusText = $"Batterie faible ({(int)Math.Round(pct * 100f)} %) — branche-moi bientôt";
                    }
                }
                else if (pct >= 0.25f)
                {
                    _lowBatteryNotified = false;
                }

                if (pct >= LowBatteryMuseResetThreshold)
                {
                    _lowBatteryMuseNotified = false;
                }
                else if (ShouldSendLowBatteryMuseAlert(hasBattery, line, pct, _lowBatteryMuseNotified, _recording || _speaking || _agentBusy)
                    && _liveLink is { IsConnected: true } link
                    && Interlocked.CompareExchange(ref _lowBatteryMuseAlertInProgress, 1, 0) == 0)
                {
                    int displayPct = Math.Clamp((int)Math.Round(pct * 100f), 0, 100);
                    AppendLog($"Power: sending low-battery alert to Muse ({displayPct}%)");
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            string directive = $"Ta batterie est faible ({displayPct} %) et la tablette n'est pas branchée. Préviens gentiment et brièvement à voix haute (1 phrase courte) qu'il faut te recharger bientôt.";
                            await link.SendSystemDirectiveAsync("Batterie faible", directive, voiceOutput: true, ct: _appCts.Token).ConfigureAwait(false);
                            Ui(() => _lowBatteryMuseNotified = true);
                        }
                        catch (Exception ex)
                        {
                            AppendLog($"Power: low-battery Muse alert failed: {ex.Message}");
                        }
                        finally
                        {
                            Interlocked.Exchange(ref _lowBatteryMuseAlertInProgress, 0);
                        }
                    });
                }
            }
            else if (line == PowerLineStatus.Online)
            {
                _lowBatteryNotified = false;
                _lowBatteryMuseNotified = false;
                _dockDetector.NotifyPowerState(pluggedIn: true, DateTime.UtcNow);
            }
            _lastPowerLine = line;

            // Présence en inactivité autonome (désactivée par défaut via head.idle_scan)
            _renderer.PresenceHeld = _idlePresence.IsPresenceHeld;
            if (_liveLink?.DeviceTools is { } presenceTools)
            {
                IdlePresenceGuardInput guards = BuildIdlePresenceGuards(line, hasBattery, pct);
                var (presenceAction, _) = _idlePresence.PollDue(guards, DateTime.UtcNow);
                if (presenceAction is IdlePresenceAction.StartScan or IdlePresenceAction.CheckWatch)
                {
                    bool isWatch = presenceAction == IdlePresenceAction.CheckWatch;
                    _ = Task.Run(() => _idlePresence.RunCycleAsync(presenceTools.Head, isWatch, _appCts.Token));
                }
            }

            // Pensée en attente (expiration + icône), veille météo (~30 min, événement seulement), micro-hochements d'écoute
            if (_liveLink?.DeviceTools is { } thoughtTools)
            {
                _ = thoughtTools.Thoughts.SweepExpired(DateTime.UtcNow);
                _renderer.HasPendingThought = thoughtTools.Thoughts.HasActiveThought(DateTime.UtcNow);
                bool weatherGuardsOk = _dockDetector.IsDocked
                    && !_renderer.IsSleeping
                    && !_webAppOverlay.IsOpen && !_renderer.SettingsOpen && _renderer.UnoTable is null
                    && !_recording && !_speaking && !_agentBusy
                    && !_sensors.IsAmbientDark && !_faceDown
                    && !_idlePresence.IsCycleActive
                    && !MuseFaceFramer.IsCameraFramingActive
                    && Volatile.Read(ref _autoDockProbeInFlight) == 0;
                _ = Task.Run(() => thoughtTools.PollWeatherOnceAsync(weatherGuardsOk, _appCts.Token));
                if (_recording)
                {
                    _ = Task.Run(() => thoughtTools.TryPlayListeningReflexAsync(DateTime.UtcNow, _appCts.Token));
                }
            }

            if (_dockDetector.ShouldRunAutoProbe(
                pluggedIn: line == PowerLineStatus.Online,
                isAmbientDark: _sensors.IsAmbientDark,
                faceDown: _faceDown,
                isSleeping: _renderer.IsSleeping,
                isBusy: _recording || _speaking || _agentBusy,
                overlayOpen: _webAppOverlay.IsOpen || _renderer.SettingsOpen || _renderer.UnoTable is not null,
                utcNow: DateTime.UtcNow,
                lastActivityUtc: _lastAgentActivityUtc)
                && _liveLink?.DeviceTools is { } dockTools)
            {
                _idlePresence.CancelActiveCycle("dock_probe", returnToRestIfDisabled: false);
                Interlocked.Exchange(ref _autoDockProbeInFlight, 1);
                _ = Task.Run(async () =>
                {
                    try
                    {
                        if (MuseFaceFramer.IsSpeakerLookActive)
                        {
                            MuseFaceFramer.CancelActiveSpeakerLook();
                            await Task.Delay(450, _appCts.Token).ConfigureAwait(false);
                        }
                        MuseDockProbeResult res = await _dockDetector.ProbeAsync(
                            dockTools.Head,
                            isPluggedIn: () => SystemInformation.PowerStatus.PowerLineStatus == PowerLineStatus.Online,
                            readMotion: _sensors.ReadMotionSnapshot,
                            ct: _appCts.Token).ConfigureAwait(false);
                        Ui(() => AppendLog(
                            $"DockCheck(auto): docked={res.Docked} state={_dockDetector.StateLabel} base={res.BaseDeg:F1}° plus={res.PlusDeg:F1}° minus={res.MinusDeg:F1}° return={res.ReturnDeg:F1}° n={res.SampleCount} — {res.Reason}"));
                        if (res.Docked && _dockDetector.State == MuseDockState.DockedUnknown)
                        {
                            await RunAutoRoomCheckAfterDockAsync(dockTools).ConfigureAwait(false);
                        }
                    }
                    catch (Exception ex)
                    {
                        Ui(() => AppendLog($"DockCheck(auto) error: {ex.Message}"));
                    }
                    finally
                    {
                        Interlocked.Exchange(ref _autoDockProbeInFlight, 0);
                    }
                });
            }
        }
        catch
        {
        }
    }

    private IdlePresenceGuardInput BuildIdlePresenceGuards(
        PowerLineStatus? lineOverride = null,
        bool? hasBatteryOverride = null,
        float? pctOverride = null)
    {
        PowerStatus ps = SystemInformation.PowerStatus;
        PowerLineStatus line = lineOverride ?? ps.PowerLineStatus;
        bool hasBattery = hasBatteryOverride ?? (ps.BatteryChargeStatus != BatteryChargeStatus.NoSystemBattery
            && ps.BatteryChargeStatus != BatteryChargeStatus.Unknown
            && ps.BatteryLifePercent is >= 0f and <= 1f);
        float pct = pctOverride ?? ps.BatteryLifePercent;
        bool onLowBattery = line != PowerLineStatus.Online && hasBattery && pct < 0.30f;
        return new IdlePresenceGuardInput(
            IsDocked: _dockDetector.IsDocked,
            IsSleeping: _renderer.IsSleeping,
            HeadReachable: true,
            OverlayOpen: _webAppOverlay.IsOpen || _renderer.SettingsOpen || _renderer.UnoTable is not null,
            MediaPlaying: _singController.IsActive || _spotifyDucking.IsPlaying || _webAppOverlay.IsVideoPlaying,
            IsBusy: _recording || _speaking || _agentBusy,
            IsAmbientDark: _sensors.IsAmbientDark,
            FaceDown: _faceDown,
            CameraBusy: MuseFaceFramer.IsCameraFramingActive,
            OnLowBattery: onLowBattery,
            QuietHoursActive: IdlePresenceMachine.IsWithinQuietHours(DateTime.Now, _idlePresence.GetSnapshot().QuietHours),
            ProbeActive: Volatile.Read(ref _autoDockProbeInFlight) != 0);
    }

    private async Task RunAutoRoomCheckAfterDockAsync(MuseDeviceTools dockTools)
    {
        if (Interlocked.CompareExchange(ref _roomScanPromptedForDock, 1, 0) != 0) return;
        if (_sensors.IsAmbientDark || _faceDown || _renderer.IsSleeping || _recording || _speaking || _agentBusy
            || _webAppOverlay.IsOpen || _renderer.SettingsOpen || _renderer.UnoTable is not null)
        {
            Interlocked.Exchange(ref _roomScanPromptedForDock, 0);
            return;
        }

        try
        {
            var (checkedOk, matched, room, diff, yawOffset) = await dockTools.CheckRoomReferenceAsync(_appCts.Token).ConfigureAwait(false);
            if (!checkedOk)
            {
                Interlocked.Exchange(ref _roomScanPromptedForDock, 0);
                return;
            }
            if (matched && room is not null)
            {
                Ui(() => AppendLog(
                    $"RoomCheck(auto): matched '{room.Name}' (score={diff:F1}, yawOffset={yawOffset:+0.0;-0.0;0.0}°) -> docked_mapped"));
                return;
            }

            if (_liveLink is not { IsConnected: true } link)
            {
                Interlocked.Exchange(ref _roomScanPromptedForDock, 0);
                return;
            }

            Ui(() => AppendLog("RoomCheck(auto): unknown room -> capturing 2 HD 5x2 mosaics (serpentine 26° -> 45°) for /chat/stream"));
            double scanReturnYaw = 0.0;
            double scanReturnPitch = MuseHeadController.ActiveRestPitchDeg;
            var hdMosaics = new List<(byte[] JpegBytes, string Filename)>(MuseRoomMapStore.ScanPitchLevels.Length);
            double[] pitchLevels = MuseRoomMapStore.ScanPitchLevels;
            for (int i = 0; i < pitchLevels.Length; i++)
            {
                double pitch = pitchLevels[i];
                bool reverseYaw = (i % 2) == 1; // serpentin : -80 -> +80 en bas, puis +80 -> -80 en haut
                bool isLastPass = i == pitchLevels.Length - 1;
                MuseDeviceTools.MuseRoomScanCaptureResult? scan = await dockTools.CaptureRoomScanMosaicAsync(
                    pitch,
                    MuseRoomMapStore.HdMosaicTargetMaxBytes,
                    _appCts.Token,
                    reverseYaw: reverseYaw,
                    returnToOriginalPose: isLastPass,
                    returnYawDeg: isLastPass ? scanReturnYaw : null,
                    returnPitchDeg: isLastPass ? scanReturnPitch : null).ConfigureAwait(false);
                if (scan is { MosaicJpeg.Length: > 0 })
                {
                    hdMosaics.Add((scan.MosaicJpeg, $"room-scan-p{Math.Round(scan.PitchDeg):0}.jpg"));
                    Ui(() => AppendLog($"RoomScan(auto HD): pitch={scan.PitchDeg:0}° rev={reverseYaw} tiles={scan.CapturedTiles}/10 bytes={scan.MosaicJpeg.Length} saved={scan.SavedPath}"));
                }
            }

            if (hdMosaics.Count == 0)
            {
                Interlocked.Exchange(ref _roomScanPromptedForDock, 0);
                return;
            }

            var knownNames = dockTools.RoomMaps.ListRooms().Select(r => $"{r.Name} (id={r.Id})").ToList();
            string knownText = knownNames.Count > 0 ? string.Join(", ", knownNames) : "aucune";
            string directive =
                "Tu viens d'être confirmée sur ton support motorisé dans une pièce non reconnue (ou dont le décor a changé) et tout est calme et éclairé. " +
                "Voici 2 mosaïques panoramiques 5×2 haute définition (ligne 1 = AVANT -80°/-40°/0°/+40°/+80°, ligne 2 = ARRIÈRE -80°/-40°/0°/+40°/+80°) : " +
                "image 1 à pitch=26° (horizon : murs, fenêtres, meubles), image 2 à pitch=45° (haut des murs, plafond, bureau proche). " +
                $"Pièces connues : {knownText}. " +
                "Appelle `room.save_map(room_name?, room_id?, summary?, landmarks)` en fournissant un court résumé (`summary`, 1 phrase) et en fusionnant les repères visibles des deux passes (avec camera, yaw, pitch, description). " +
                "IMPORTANT : si la base a été tournée ou déplacée, les anciens angles `yaw` ne sont PLUS valides ! Lis OBLIGATOIREMENT le badge `(AVANT/ARRIÈRE yaw°)` exact de la NOUVELLE tuile où chaque objet est réellement visible (ne recopie JAMAIS les anciens `yaw` sans les vérifier, et n'indique un repère comme la TV que sur le badge exact où il apparaît). " +
                "Si la pièce correspond à une pièce déjà connue, mets-la à jour silencieusement (réponds [SILENCE]). " +
                "Sinon, ajoute une courte question « Où suis-je ? » dans `inbox.add` (si la pièce est calme) ou demande-le brièvement.";
            await link.SendRoomScanMosaicsAsync(hdMosaics, directive, voiceOutput: false, ct: _appCts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Interlocked.Exchange(ref _roomScanPromptedForDock, 0);
            Ui(() => AppendLog($"RoomCheck(auto) error: {ex.Message}"));
        }
    }

    internal static bool ShouldSendLowBatteryMuseAlert(
        bool hasBattery,
        PowerLineStatus line,
        float percent,
        bool alreadyNotified,
        bool isBusy) =>
        hasBattery
        && line == PowerLineStatus.Offline
        && percent is >= 0f and <= LowBatteryMuseThreshold
        && !alreadyNotified
        && !isBusy;

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume)
        {
            AppendLog("PowerModes.Resume -> waiting 2.5s for Wi-Fi/audio then reinit");
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(2500, _appCts.Token).ConfigureAwait(false);
                    Ui(ReinitAudioAndReconnect);
                }
                catch
                {
                }
            });
        }
        else if (e.Mode == PowerModes.StatusChange)
        {
            Ui(CheckBatteryAndChargerState);
        }
    }

    private void RecoverDeadMicInBackground(MuseWakeWordListener listener, string reason)
    {
        if (Interlocked.CompareExchange(ref _reinitInProgress, 1, 0) != 0) return;
        try
        {
            AppendLog($"WakeWord watchdog ({reason}) -> Niveau 1 pur .NET reopen...");
            if (listener.TryFastDotNetReopen(AppendLog))
            {
                Thread.Sleep(2200);
                if (listener.HasLiveSignal)
                {
                    AppendLog("WakeWord watchdog: micro rétabli en pur .NET (Niveau 1).");
                    return;
                }
            }

            AppendLog("WakeWord watchdog: toujours 0 après Niveau 1 -> Niveau 2 (--reset-audio)...");
            listener.HardStop();
            _speaker.ReleaseDevice();
            MuseAudioRecovery.TryResetBeforeAudioInit(AppendLog);
            Ui(() =>
            {
                if (IsDisposed) return;
                ResumeWakeWordIfIdle();
                _speaker.Reinitialize();
            });
        }
        catch (Exception ex)
        {
            AppendLog($"WakeWord watchdog error: {ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _reinitInProgress, 0);
        }
    }

    private void ReinitAudioAndReconnect()
    {
        if (Interlocked.CompareExchange(ref _reinitInProgress, 1, 0) != 0)
        {
            return;
        }
        _agentBusy = false;
        _recordCts?.Cancel();
        InterruptSpeech();
        _speaker.ReleaseDevice();
        StartOrRestartLiveLink();
        _ = Task.Run(() =>
        {
            try
            {
                _wakeListener?.HardStop();
                MuseAudioRecovery.TryResetBeforeAudioInit(AppendLog);
                Ui(() =>
                {
                    if (IsDisposed) return;
                    if (_wakeListener is null)
                    {
                        InitWakeWord();
                    }
                    else
                    {
                        ResumeWakeWordIfIdle();
                    }
                    _speaker.Reinitialize();
                });
            }
            finally
            {
                Interlocked.Exchange(ref _reinitInProgress, 0);
            }
        });
    }

    protected override void WndProc(ref Message m)
    {
        base.WndProc(ref m);
        const int wmDeviceChange = 0x0219;
        if (m.Msg == wmDeviceChange)
        {
            OnSystemDeviceChange();
        }
    }

    /// <summary>
    /// Windows signale un ajout/retrait de périphérique (ex. Bluetooth) : si le panneau
    /// son est ouvert, sa liste se réénumère seule (anti-rebond 0,5 s contre les rafales).
    /// </summary>
    private void OnSystemDeviceChange()
    {
        DateTime now = DateTime.UtcNow;
        if (!DeviceChangeRefreshDue(_lastDeviceListRefreshUtc, now)) return;
        _lastDeviceListRefreshUtc = now;
        AppendLog("WM_DEVICECHANGE: device list changed");
        if (_renderer.SettingsOpen)
        {
            _renderer.SettingsPanel.Refresh(AppendLog);
            _renderer.SettingsPanel.ShowNotice("Liste mise à jour");
            _canvas.Invalidate();
        }
    }

    internal static bool DeviceChangeRefreshDue(DateTime lastRefreshUtc, DateTime nowUtc) =>
        lastRefreshUtc == DateTime.MinValue || (nowUtc - lastRefreshUtc).TotalSeconds >= 0.5;

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _appCts.Cancel();
        _recordCts?.Cancel();
        _wakeListener?.Dispose();
        _idlePresence.Dispose();
        Volatile.Write(ref _activeFacePushGen, -1);
        try { _faceTracker.DisposeAsync().AsTask().Wait(1500); } catch { }
        _webAppOverlay.Dispose();
        InterruptSpeech();
        _frameTimer.Stop();
        StopSingHeadDance(returnToAnchor: true);
        _loopbackEnergy.Dispose();
        _lyricsStore.Dispose();
        _sensors.Dispose();
        if (_liveLink is not null)
        {
            try { _liveLink.DisposeAsync().AsTask().Wait(1500); } catch { }
        }
        _speaker.Dispose();
        _renderer.Dispose();
        _api.Dispose();
        SetThreadExecutionState(EsContinuous);
        base.OnFormClosing(e);
    }
}
