using System.Diagnostics;

namespace MuseTablet.Muse;

internal enum MuseSingState
{
    Idle,
    Buffering,
    Playing,
    Paused,
}

internal readonly record struct MuseSingSnapshot(
    MuseSingState State,
    string? TargetUri,
    double PositionMs,
    int DurationMs,
    bool IsActive,
    bool IsPlaying);

/// <summary>
/// Machine à états et horloge locale interpolée pour le mode chanson « La Patate ».
/// Ne passe en <see cref="MuseSingState.Playing"/> qu'une fois que le buffer Spotify
/// a réellement commencé à avancer (uri cible, lecture non en pause, loading=false,
/// et deux échantillons consécutifs avec position_ms en progression stricte),
/// évitant tout faux départ pendant le pré-chargement DRM ou sur une position périmée.
/// </summary>
internal sealed class MuseSingController
{
    public const string TargetTrackUri = "spotify:track:5BG9emFWI1TYbDldCYAtnj";
    public const string TargetTrackTitle = "La Patate";
    public const string TargetTrackArtist = "La Patate";
    public const double TargetTrackDurationSec = 94.2;
    public const int DefaultEndThresholdMs = 300;
    public const int MinStartConfirmPositionMs = 500;
    public const int SeekStartConfirmThresholdMs = 3000;
    public const double SeekToStartTimeoutMs = 4000.0;
    public const double ReanchorDriftThresholdMs = 40.0;
    public static readonly TimeSpan BufferingTimeout = TimeSpan.FromSeconds(55);

    private readonly object _lock = new();
    private readonly Func<long> _timestampProvider;
    private readonly double _ticksPerMs;

    private MuseSingState _state = MuseSingState.Idle;
    private string? _targetUri;
    private int _durationMs;
    private int? _lastConfirmedSamplePosMs;
    private double _anchorPosMs;
    private long _anchorTimestamp;
    private double _frozenPosMs;
    private long _bufferingStartedTimestamp;
    private bool _hasStartedPlayingOnce;
    private bool _waitingForWidevine;
    private bool _awaitingSeekToStart;
    private long _seekWaitStartedTimestamp;

    public event Action<int, int>? BufferStarted; // (positionMs, durationMs)
    public event Action<MuseSingState>? StateChanged;
    public event Action<string>? Stopped;
    public event Action? Ended;

    public MuseSingController(Func<long>? timestampProvider = null, long? frequency = null)
    {
        _timestampProvider = timestampProvider ?? Stopwatch.GetTimestamp;
        long freq = frequency ?? Stopwatch.Frequency;
        _ticksPerMs = freq / 1000.0;
    }

    public MuseSingState State
    {
        get { lock (_lock) return _state; }
    }

    public bool IsActive
    {
        get { lock (_lock) return _state != MuseSingState.Idle; }
    }

    public bool IsPlaying
    {
        get { lock (_lock) return _state == MuseSingState.Playing; }
    }

    public bool IsBuffering
    {
        get { lock (_lock) return _state == MuseSingState.Buffering; }
    }

    public bool IsWaitingForWidevine
    {
        get { lock (_lock) return _state == MuseSingState.Buffering && _waitingForWidevine; }
    }

    public string? TargetUri
    {
        get { lock (_lock) return _targetUri; }
    }

    public MuseSingSnapshot GetSnapshot()
    {
        lock (_lock)
        {
            double pos = GetCurrentPositionMsLocked(_timestampProvider());
            return new MuseSingSnapshot(
                _state,
                _targetUri,
                pos,
                _durationMs,
                _state != MuseSingState.Idle,
                _state == MuseSingState.Playing);
        }
    }

    public double GetCurrentPositionMs()
    {
        lock (_lock)
        {
            return GetCurrentPositionMsLocked(_timestampProvider());
        }
    }

    public void BeginBuffering(string? trackUri = null, bool waitForWidevine = false)
    {
        string uri = string.IsNullOrWhiteSpace(trackUri) ? TargetTrackUri : trackUri.Trim();
        long now = _timestampProvider();
        bool changed;
        lock (_lock)
        {
            changed = _state != MuseSingState.Buffering || !string.Equals(_targetUri, uri, StringComparison.Ordinal);
            _state = MuseSingState.Buffering;
            _targetUri = uri;
            _durationMs = 0;
            _lastConfirmedSamplePosMs = null;
            _anchorPosMs = 0;
            _anchorTimestamp = now;
            _frozenPosMs = 0;
            _bufferingStartedTimestamp = now;
            _hasStartedPlayingOnce = false;
            _waitingForWidevine = waitForWidevine;
            _awaitingSeekToStart = false;
            _seekWaitStartedTimestamp = 0;
        }
        if (changed)
        {
            StateChanged?.Invoke(MuseSingState.Buffering);
        }
    }

    /// <summary>
    /// Déverrouille le passage en Playing une fois que la licence Widevine est chargée
    /// et que le lecteur a remis la position au début (seek 0 + volume restauré).
    /// </summary>
    public void NotifyWidevineReady(bool expectSeekToStart = false)
    {
        long now = _timestampProvider();
        lock (_lock)
        {
            if (_state == MuseSingState.Idle) return;
            _waitingForWidevine = false;
            _lastConfirmedSamplePosMs = null;
            _bufferingStartedTimestamp = now;
            _awaitingSeekToStart = expectSeekToStart && !_hasStartedPlayingOnce;
            _seekWaitStartedTimestamp = _awaitingSeekToStart ? now : 0;
        }
    }

    public void Stop(string reason = "stopped")
    {
        bool wasActive;
        lock (_lock)
        {
            wasActive = _state != MuseSingState.Idle;
            ResetLocked();
        }
        if (wasActive)
        {
            StateChanged?.Invoke(MuseSingState.Idle);
            Stopped?.Invoke(reason);
        }
    }

    /// <summary>
    /// Vérifie si l'attente du buffer Spotify a expiré. Retourne true si la session a été annulée.
    /// </summary>
    public bool CheckBufferingTimeout()
    {
        bool timedOut = false;
        long now = _timestampProvider();
        lock (_lock)
        {
            if (_state == MuseSingState.Buffering && _bufferingStartedTimestamp > 0)
            {
                double elapsedMs = (now - _bufferingStartedTimestamp) / _ticksPerMs;
                if (elapsedMs >= BufferingTimeout.TotalMilliseconds)
                {
                    ResetLocked();
                    timedOut = true;
                }
            }
        }
        if (timedOut)
        {
            StateChanged?.Invoke(MuseSingState.Idle);
            Stopped?.Invoke("buffer_timeout");
        }
        return timedOut;
    }

    /// <summary>
    /// Ingère un snapshot `player_state_changed` ou un ping `spotify_clock` provenant du Web Playback SDK.
    /// </summary>
    public void UpdatePlaybackState(string? uri, bool playing, bool loading, int positionMs, int durationMs)
    {
        long now = _timestampProvider();
        int safePos = Math.Max(0, positionMs);
        int safeDur = Math.Max(0, durationMs);

        bool notifyBufferStarted = false;
        int startedPos = 0;
        int startedDur = 0;
        MuseSingState? newState = null;
        string? stopReason = null;
        bool notifyEnded = false;

        lock (_lock)
        {
            if (_state == MuseSingState.Idle || string.IsNullOrWhiteSpace(_targetUri))
            {
                return;
            }

            if (!string.IsNullOrWhiteSpace(uri) && !string.Equals(uri.Trim(), _targetUri, StringComparison.Ordinal))
            {
                // Pendant le buffering initial, ignore la piste précédente qui s'arrête encore.
                if (_state == MuseSingState.Buffering && !_hasStartedPlayingOnce)
                {
                    return;
                }
                ResetLocked();
                newState = MuseSingState.Idle;
                stopReason = "track_changed";
            }
            else if (string.IsNullOrWhiteSpace(uri))
            {
                return;
            }
            else
            {
                if (safeDur > 0)
                {
                    _durationMs = safeDur;
                }

                // Détection de fin de piste (seulement après avoir réellement joué).
                if (_hasStartedPlayingOnce
                    && _durationMs > 0
                    && safePos >= _durationMs - DefaultEndThresholdMs)
                {
                    ResetLocked();
                    newState = MuseSingState.Idle;
                    notifyEnded = true;
                }
                else if (loading)
                {
                    if (_state == MuseSingState.Playing)
                    {
                        _frozenPosMs = GetCurrentPositionMsLocked(now);
                        _state = MuseSingState.Buffering;
                        _bufferingStartedTimestamp = now;
                        newState = MuseSingState.Buffering;
                    }
                    _lastConfirmedSamplePosMs = null;
                }
                else if (!playing)
                {
                    if (_state == MuseSingState.Playing)
                    {
                        _frozenPosMs = Math.Max(safePos, 0);
                        _state = MuseSingState.Paused;
                        newState = MuseSingState.Paused;
                    }
                    else if (_state == MuseSingState.Paused)
                    {
                        _frozenPosMs = safePos;
                    }
                    _lastConfirmedSamplePosMs = null;
                }
                else
                {
                    // uri == targetUri, playing == true, loading == false
                    if (_state is MuseSingState.Buffering or MuseSingState.Paused)
                    {
                        if (_waitingForWidevine)
                        {
                            // Reste en Buffering tant que Widevine chauffe en muet avant seek(0)
                            _lastConfirmedSamplePosMs = null;
                        }
                        else if (_awaitingSeekToStart)
                        {
                            bool seekTimedOut = _seekWaitStartedTimestamp > 0
                                && ((now - _seekWaitStartedTimestamp) / _ticksPerMs) >= SeekToStartTimeoutMs;
                            if (safePos < SeekStartConfirmThresholdMs)
                            {
                                _awaitingSeekToStart = false;
                                _seekWaitStartedTimestamp = 0;
                                _lastConfirmedSamplePosMs = safePos;
                            }
                            else if (seekTimedOut)
                            {
                                _awaitingSeekToStart = false;
                                _seekWaitStartedTimestamp = 0;
                                _lastConfirmedSamplePosMs = safePos;
                            }
                            else
                            {
                                // Ignore la position pré-seek (ex. 23 s pendant le warmup Widevine)
                                _lastConfirmedSamplePosMs = null;
                            }
                        }
                        else
                        {
                            bool pastInitialBurst = _hasStartedPlayingOnce || safePos >= MinStartConfirmPositionMs;
                            if (pastInitialBurst && _lastConfirmedSamplePosMs is int prevPos && safePos > prevPos)
                            {
                                bool firstStart = !_hasStartedPlayingOnce;
                                _hasStartedPlayingOnce = true;
                                _state = MuseSingState.Playing;
                                _anchorPosMs = safePos;
                                _anchorTimestamp = now;
                                _frozenPosMs = safePos;
                                _lastConfirmedSamplePosMs = safePos;
                                newState = MuseSingState.Playing;
                                if (firstStart)
                                {
                                    notifyBufferStarted = true;
                                    startedPos = safePos;
                                    startedDur = _durationMs;
                                }
                            }
                            else
                            {
                                // Attend une vraie progression avant de déclarer le buffer démarré
                                // (absorbe les frames figées à 0 ms ou les positions périmées avant seek).
                                _lastConfirmedSamplePosMs = safePos;
                                if (_state == MuseSingState.Paused)
                                {
                                    _frozenPosMs = safePos;
                                }
                            }
                        }
                    }
                    else if (_state == MuseSingState.Playing)
                    {
                        double localPos = GetCurrentPositionMsLocked(now);
                        if (Math.Abs(safePos - localPos) > ReanchorDriftThresholdMs)
                        {
                            _anchorPosMs = safePos;
                            _anchorTimestamp = now;
                        }
                        _frozenPosMs = safePos;
                        _lastConfirmedSamplePosMs = safePos;
                    }
                }
            }
        }

        if (newState.HasValue)
        {
            StateChanged?.Invoke(newState.Value);
        }
        if (notifyBufferStarted)
        {
            BufferStarted?.Invoke(startedPos, startedDur);
        }
        if (stopReason is not null)
        {
            Stopped?.Invoke(stopReason);
        }
        if (notifyEnded)
        {
            Ended?.Invoke();
        }
    }

    private double GetCurrentPositionMsLocked(long now)
    {
        if (_state == MuseSingState.Playing)
        {
            double elapsedMs = Math.Max(0.0, (now - _anchorTimestamp) / _ticksPerMs);
            double pos = _anchorPosMs + elapsedMs;
            if (_durationMs > 0 && pos > _durationMs)
            {
                return _durationMs;
            }
            return pos;
        }
        if (_state is MuseSingState.Paused or MuseSingState.Buffering)
        {
            return _frozenPosMs;
        }
        return 0.0;
    }

    private void ResetLocked()
    {
        _state = MuseSingState.Idle;
        _targetUri = null;
        _durationMs = 0;
        _lastConfirmedSamplePosMs = null;
        _anchorPosMs = 0;
        _anchorTimestamp = 0;
        _frozenPosMs = 0;
        _bufferingStartedTimestamp = 0;
        _hasStartedPlayingOnce = false;
        _waitingForWidevine = false;
        _awaitingSeekToStart = false;
        _seekWaitStartedTimestamp = 0;
    }
}
