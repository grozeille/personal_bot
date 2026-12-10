using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace TabletApp.AI;

/// <summary>Socket WebSocket injectable (réel ou fake en tests).</summary>
internal interface ILiveSocket : IAsyncDisposable
{
    string? LastError { get; }
    string? LastCloseStatus { get; }
    Task ConnectAsync(string url, string apiKey, CancellationToken ct);
    Task SendAsync(string json, CancellationToken ct);
    Task<string?> ReceiveAsync(CancellationToken ct);
    Task CloseAsync(CancellationToken ct);
}

/// <summary>Micro streaming injectable (16 kHz mono 16 bits).</summary>
internal interface ILiveMic : IDisposable
{
    event Action<byte[]>? Chunk;
    void Start();
    void Stop();
}

/// <summary>Compteurs audio d'un tour modèle (diagnostic des coupures).</summary>
internal sealed record PlayerTurnStats(int BufferedBytes, int PeakBytes, int DroppedChunks);

/// <summary>Haut-parleur streaming injectable (PCM 24 kHz).</summary>
internal interface ILivePlayer : IDisposable
{
    void PlayChunk(byte[] pcm24k);
    void PlayRaw(byte[] pcm24k);
    void Clear();
    bool IsDrained { get; }
    PlayerTurnStats TakeTurnStats();
    void Start();
    void Stop();
}

/// <summary>Événements de session vers l'app (sur threads de fond !).</summary>
internal sealed record LiveCallbacks(
    Action<string> OnEmotion,
    Action<string> OnSound,
    Action<string> OnGesture,
    Action<string> OnHeardTranscript,
    Action<string> OnRobotTranscript,
    Action<bool> OnSpeaking,
    Action<TabletApp.UI.VoiceGlow> OnGlow,
    Action OnUserSpeech,
    Action<string> OnLog,
    Action? OnCalibrationRequested = null,
    Action<double?, double?, double?>? OnMoveHead = null,
    Func<string, CancellationToken, Task<string>>? OnSearchWikipedia = null,
    Func<string, string>? OnLoadSkill = null,
    Func<string, string>? OnSearchPokemon = null,
    Func<string>? OnDrawPokemon = null,
    Func<string, CancellationToken, Task<byte[]>>? OnTakePhoto = null,
    Func<double?, string>? OnUnoNewGame = null,
    Func<double?, string>? OnUnoSetPlayers = null,
    Func<string?, double?, string?, double?, string>? OnUnoTurn = null,
    Func<double?, bool?, string?, string?, string>? OnUnoUndo = null,
    Func<string?, string?, double?, string?, string>? OnUnoPlay = null,
    Func<double?, string?, string>? OnUnoDraw = null,
    Func<string?, string?, string>? OnUnoSetPile = null,
    Func<string>? OnUnoEndGame = null,
    Func<string>? OnGetDateTime = null,
    Func<CancellationToken, Task<string>>? OnGetLocation = null,
    Func<string?, string?, CancellationToken, Task<string>>? OnGetWeather = null,
    Action<double>? OnSpeechRms = null,
    Action<string?, string?, string?>? OnCustomizeAvatar = null);

/// <summary>
/// Session vocale Live : micro streamé, audio modèle joué, tools exécutés,
/// interruptions gérées, fin sur silence local prolongé. Transport injecté.
/// </summary>
internal sealed class LiveSession
{
    internal const string GreetingPrompt =
        "L'enfant vient d'arriver. Salue-le en un seul mot : Salut !";

    /// <summary>Reprise (mémoire courte active &lt; 10 min) : pas de re-salutation, juste "Oui ?".</summary>
    internal const string ResumePrompt =
        "L'enfant revient peu de temps après votre dernier échange. Ne le resalue pas (pas de bonjour ni salut) : dis UNIQUEMENT « Oui ? » ou « Je t'écoute » en deux ou trois mots maximum, sans rien ajouter.";

    /// <summary>Reprise en plein milieu d'une partie de Uno : demande la carte jouée.</summary>
    internal const string UnoResumePrompt =
        "On est en train de jouer au Uno et c'est de nouveau ton tour ! Ne dis ni bonjour, ni salut, ni « je t'écoute », et ne propose PAS un autre sujet. Dis simplement en une très courte phrase : « OK à mon tour, tu as joué quoi ? »";

    internal static string SelectGreeting(bool shortMemoryActive, bool resumingUno = false) =>
        resumingUno ? UnoResumePrompt : (shortMemoryActive ? ResumePrompt : GreetingPrompt);

    private readonly string _apiKey;
    private readonly string _systemPrompt;
    private readonly IReadOnlyList<string> _emotions;
    private readonly IReadOnlyList<string> _sounds;
    private readonly IReadOnlyList<string> _gestures;
    private readonly ILiveSocket _socket;
    private readonly ILiveMic _mic;
    private readonly ILivePlayer _player;
    private readonly LiveCallbacks _events;
    private TimeSpan _idleTimeout;
    private readonly TimeSpan _turnTimeout;
    private readonly TimeSpan _maxTurnTimeout;
    private readonly string? _voiceName;
    private readonly string _endpoint;
    private readonly bool _isCustomEndpoint;

    private readonly object _sync = new();
    private DateTime _lastSpeech = DateTime.UtcNow;
    private DateTime _turnStartedAt = DateTime.UtcNow;
    private bool _wasSpeech;
    private DateTime _lastModelActivity = DateTime.MinValue;
    private bool _turnCompleteSent;
    private bool _heardSpeech;
    private volatile bool _speaking;
    private DateTime _speakEndedAt = DateTime.MinValue;
    private bool _awaitingDrainTail;
    private volatile bool _mutedTurn;
    private volatile bool _dropAudio;
    private readonly HashSet<string> _seenToolIds = new();
    private int _speechChunks;
    private long _turnModelBytes;
    private int _turnModelMsgs;
    private int _turnAudioChunks;
    private double _turnPeakRms;
    private DateTime _lastAudioAt = DateTime.MinValue;
    private readonly TimeSpan _watchdogTimeout;
    private int _sendFailures;
    private CancellationTokenSource? _stop;
    private volatile bool _pauseAfterTurn;
    private volatile bool _pausing;

    public LiveSession(
        string apiKey, string systemPrompt, IReadOnlyList<string> emotions, IReadOnlyList<string> sounds, IReadOnlyList<string> gestures,
        ILiveSocket socket, ILiveMic mic, ILivePlayer player,
        LiveCallbacks events, TimeSpan? idleTimeout = null, TimeSpan? turnTimeout = null,
        TimeSpan? maxTurnTimeout = null, string? voiceName = null, TimeSpan? watchdogTimeout = null,
        string? endpoint = null)
    {
        _apiKey = apiKey;
        _systemPrompt = systemPrompt;
        _emotions = emotions;
        _sounds = sounds;
        _gestures = gestures;
        _socket = socket;
        _mic = mic;
        _player = player;
        _events = events;
        _idleTimeout = idleTimeout ?? TimeSpan.FromSeconds(60);
        _turnTimeout = turnTimeout ?? DefaultTurnTimeout;
        _maxTurnTimeout = maxTurnTimeout ?? TimeSpan.FromSeconds(12);
        _voiceName = voiceName;
        _watchdogTimeout = watchdogTimeout ?? TimeSpan.FromSeconds(10);
        _endpoint = string.IsNullOrWhiteSpace(endpoint) ? LiveProtocol.ResolveEndpoint() : endpoint.Trim();
        _isCustomEndpoint = LiveProtocol.IsCustomEndpoint(_endpoint);
    }

    public async Task RunAsync(CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _stop = stop;
        var setupWatch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            string connectKey = LiveProtocol.IsCustomEndpoint(_endpoint) ? "" : _apiKey;
            await _socket.ConnectAsync(
                _endpoint, connectKey, stop.Token).ConfigureAwait(false);
            string setupJson = LiveProtocol.BuildSetup(_systemPrompt, _emotions, _sounds, _gestures, _voiceName);
            await _socket.SendAsync(setupJson, stop.Token).ConfigureAwait(false);
            await WaitForSetupAsync(setupJson, stop.Token, ct).ConfigureAwait(false);
            _events.OnLog($"Live : session prête en {setupWatch.Elapsed.TotalSeconds:F1} s.");
            _events.OnGlow(TabletApp.UI.VoiceGlow.Listening);
            await _socket.SendAsync(
                LiveProtocol.BuildClientTurn(Greeting), stop.Token).ConfigureAwait(false);
            _mic.Chunk += OnMicChunk;
            _mic.Start();
            _player.Start();
            try
            {
                await ReceiveLoopAsync(stop).ConfigureAwait(false);
            }
            finally
            {
                _mic.Stop();
            }
        }
        finally
        {
            Recorder?.Finish();
            _events.OnSpeaking(false);
            _events.OnGlow(TabletApp.UI.VoiceGlow.None);
            try
            {
                await _socket.CloseAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
            }
        }
    }

    /// <summary>Vrai si les envois ont lâché (repli unaire demandé).</summary>
    public bool SendFailed { get; private set; }

    /// <summary>Vrai si la session s'est terminée par pause_conversation ou fin de tour Uno (reprise possible).</summary>
    public bool PausedByTool { get; private set; }

    /// <summary>Vrai si la session s'est terminée explicitement par end_conversation.</summary>
    public bool EndedByTool { get; private set; }

    /// <summary>Demande une mise en pause automatique dès la fin du tour de parole courant (ex. après un coup Uno).</summary>
    public void PauseAfterCurrentTurn() => _pauseAfterTurn = true;

    /// <summary>Consigne du premier tour (bonjour ou reprise). Posée avant RunAsync.</summary>
    public string Greeting { get; set; } = GreetingPrompt;

    /// <summary>Enregistreur debug (nul en temps normal). Posé avant RunAsync.</summary>
    public ITurnRecorder? Recorder { get; set; }

    /// <summary>Délai d'inactivité courant avant fin de session.</summary>
    public TimeSpan IdleTimeout
    {
        get
        {
            lock (_sync)
            {
                return _idleTimeout;
            }
        }
    }

    /// <summary>Modifie le délai d'inactivité en cours de session (ex. 15 min pendant le Uno).</summary>
    public void SetIdleTimeout(TimeSpan timeout)
    {
        lock (_sync)
        {
            _idleTimeout = timeout;
            _lastSpeech = DateTime.UtcNow;
        }
    }

    public void RequestStop()
    {
        try
        {
            _stop?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async Task WaitForPlayerDrainAsync(CancellationToken ct)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(12);
        while (!_player.IsDrained && DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(50, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>
    /// Tap : coupe la réponse en cours et revient à l'écoute, sans couper
    /// la session. La fin du tour serveur est ignorée ; le prochain tour
    /// utilisateur réarme normalement.
    /// </summary>
    public void InterruptToListening()
    {
        _player.Clear();
        lock (_sync)
        {
            _speaking = false;
            _speakEndedAt = DateTime.MinValue;
            _awaitingDrainTail = false;
            _dropAudio = true;
            _lastModelActivity = DateTime.UtcNow;
            ResetTurnTracking();
        }
        _events.OnSpeaking(false);
        _events.OnGlow(TabletApp.UI.VoiceGlow.Listening);
        _events.OnLog("Live : réponse coupée, retour à l'écoute.");
    }

    private async Task WaitForSetupAsync(string setupJson, CancellationToken linked, CancellationToken user)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(linked);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            while (true)
            {
                string? message = await _socket.ReceiveAsync(timeout.Token).ConfigureAwait(false);
                if (message is null)
                {
                    _events.OnLog($"Live : setup rejeté ({_socket.LastError ?? _socket.LastCloseStatus ?? "sans détail"}).");
                    _events.OnLog("Live : setup envoyé : " + setupJson);
                    throw new InvalidOperationException("Live fermé pendant le setup.");
                }
                if (LiveProtocol.ParseUpdate(message).SetupComplete)
                {
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (!user.IsCancellationRequested)
        {
            throw new TimeoutException("Live : setup sans réponse (20 s).");
        }
    }

    private async Task ReceiveLoopAsync(CancellationTokenSource stop)
    {
        var robotText = new StringBuilder();
        while (!stop.IsCancellationRequested)
        {
            string? message;
            try
            {
                message = await _socket.ReceiveAsync(stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            if (message is null)
            {
                break;
            }
            LiveServerUpdate update;
            try
            {
                update = LiveProtocol.ParseUpdate(message);
            }
            catch (JsonException)
            {
                _events.OnLog("Live : message illisible ignoré.");
                continue;
            }
            if (update.Audio is { Length: > 0 } pcm)
            {
                double lag;
                lock (_sync)
                {
                    _lastModelActivity = DateTime.UtcNow;
                    _lastAudioAt = DateTime.UtcNow;
                    ResetTurnTracking();
                    lag = (DateTime.UtcNow - _lastSpeech).TotalSeconds;
                }
                _turnModelBytes += pcm.Length;
                _turnModelMsgs++;
                if (!_speaking)
                {
                    _speaking = true;
                    _events.OnSpeaking(true);
                    _events.OnGlow(TabletApp.UI.VoiceGlow.Thinking);
                    _events.OnLog($"Live : réponse vocale après {lag:F1} s.");
                }
                if (!_mutedTurn && !_dropAudio)
                {
                    _player.PlayChunk(pcm);
                    Recorder?.AppendRobot(pcm);
                    _events.OnSpeechRms?.Invoke(ComputeNormalizedRms(pcm));
                }
            }
            if (update.InputTranscript is { } heard)
            {
                lock (_sync)
                {
                    _lastSpeech = DateTime.UtcNow;
                }
                _events.OnHeardTranscript(heard);
                Recorder?.NoteHeard(heard);
            }
            if (update.OutputTranscript is { } said)
            {
                lock (_sync)
                {
                    _lastModelActivity = DateTime.UtcNow;
                    ResetTurnTracking();
                }
                if (!_mutedTurn && !_dropAudio)
                {
                    robotText.Append(said);
                    Recorder?.NoteSaid(said);
                    if (IsEmptyTurnPrefix(robotText))
                    {
                        // Tour vide serveur (« <no speech>... ») : coupe le blip
                        // en vol, ignore la fin du tour (le micro reste sourd).
                        _player.Clear();
                        _dropAudio = true;
                        _events.OnLog("Live : tour vide ignoré.");
                    }
                }
            }
            if (update.ToolCalls.Count > 0)
            {
                lock (_sync)
                {
                    _lastModelActivity = DateTime.UtcNow;
                    ResetTurnTracking();
                }
            }
            bool endByTool = false;
            bool calibrateByTool = false;
            bool pauseByTool = false;
            foreach (LiveToolCall call in update.ToolCalls)
            {
                _events.OnLog($"Live : outil {call.Name} ({call.Id}).");
                if (call.Id.Length > 0 && !_seenToolIds.Add(call.Id))
                {
                    _events.OnLog($"Live : outil {call.Id} déjà traité, ignoré.");
                    await _socket.SendAsync(
                        LiveProtocol.BuildToolResponse(new[] { (call.Id, call.Name) }),
                        stop.Token).ConfigureAwait(false);
                    continue;
                }
                if (_seenToolIds.Count > 100)
                {
                    _seenToolIds.Clear();
                }
                if (call.Name == "search_wikipedia" && call.Query is { Length: > 0 } query)
                {
                    // Recherche web : bloque la réception quelques secondes
                    // (micro et lecture continuent sur leurs propres fils).
                    string answer;
                    if (_events.OnSearchWikipedia is { } search)
                    {
                        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                        timeout.CancelAfter(TimeSpan.FromSeconds(15));
                        try
                        {
                            answer = await search(query, timeout.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (!stop.IsCancellationRequested)
                        {
                            answer = "Recherche expirée, réessaie.";
                        }
                        catch (Exception ex)
                        {
                            _events.OnLog($"Live : recherche en échec : {ex.Message}.");
                            answer = "Recherche impossible pour le moment.";
                        }
                    }
                    else
                    {
                        answer = "Recherche non disponible.";
                    }
                    await _socket.SendAsync(
                        LiveProtocol.BuildToolResponse(call.Id, call.Name, answer),
                        stop.Token).ConfigureAwait(false);
                    continue;
                }
                if (call.Name == "get_datetime")
                {
                    string text = _events.OnGetDateTime?.Invoke() ?? LocalDateTimeTool.FormatNow();
                    await _socket.SendAsync(
                        LiveProtocol.BuildToolResponse(call.Id, call.Name, text),
                        stop.Token).ConfigureAwait(false);
                    continue;
                }
                if (call.Name == "get_location")
                {
                    string answer;
                    if (_events.OnGetLocation is { } locate)
                    {
                        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                        timeout.CancelAfter(TimeSpan.FromSeconds(15));
                        try
                        {
                            answer = await locate(timeout.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (!stop.IsCancellationRequested)
                        {
                            answer = "Localisation expirée, réessaie.";
                        }
                        catch (Exception ex)
                        {
                            _events.OnLog($"Live : localisation en échec : {ex.Message}.");
                            answer = "Localisation indisponible pour le moment.";
                        }
                    }
                    else
                    {
                        answer = "Localisation non disponible.";
                    }
                    await _socket.SendAsync(
                        LiveProtocol.BuildToolResponse(call.Id, call.Name, answer),
                        stop.Token).ConfigureAwait(false);
                    continue;
                }
                if (call.Name == "get_weather")
                {
                    string answer;
                    if (_events.OnGetWeather is { } weather)
                    {
                        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                        timeout.CancelAfter(TimeSpan.FromSeconds(15));
                        try
                        {
                            answer = await weather(call.City, call.Day, timeout.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (!stop.IsCancellationRequested)
                        {
                            answer = "Météo expirée, réessaie.";
                        }
                        catch (Exception ex)
                        {
                            _events.OnLog($"Live : météo en échec : {ex.Message}.");
                            answer = "Météo indisponible pour le moment.";
                        }
                    }
                    else
                    {
                        answer = "Météo non disponible.";
                    }
                    await _socket.SendAsync(
                        LiveProtocol.BuildToolResponse(call.Id, call.Name, answer),
                        stop.Token).ConfigureAwait(false);
                    continue;
                }
                if (call.Name == "load_skill" && call.Query is { Length: > 0 } slug)
                {
                    string text = _events.OnLoadSkill?.Invoke(slug.Trim()) ?? "ok";
                    await _socket.SendAsync(
                        LiveProtocol.BuildToolResponse(call.Id, call.Name, text),
                        stop.Token).ConfigureAwait(false);
                    continue;
                }
                if (call.Name == "search_pokemon" && call.Query is { Length: > 0 } wanted)
                {
                    string text = _events.OnSearchPokemon?.Invoke(wanted.Trim()) ?? "ok";
                    await _socket.SendAsync(
                        LiveProtocol.BuildToolResponse(call.Id, call.Name, text),
                        stop.Token).ConfigureAwait(false);
                    continue;
                }
                if (call.Name == "draw_pokemon")
                {
                    string text = _events.OnDrawPokemon?.Invoke() ?? "ok";
                    await _socket.SendAsync(
                        LiveProtocol.BuildToolResponse(call.Id, call.Name, text),
                        stop.Token).ConfigureAwait(false);
                    continue;
                }
                if (call.Name == "uno_new_game")
                {
                    string text = _events.OnUnoNewGame?.Invoke(call.Players) ?? "ok";
                    await _socket.SendAsync(
                        LiveProtocol.BuildToolResponse(call.Id, call.Name, text),
                        stop.Token).ConfigureAwait(false);
                    continue;
                }
                if (call.Name == "uno_set_players")
                {
                    string text = _events.OnUnoSetPlayers?.Invoke(call.Players) ?? "ok";
                    await _socket.SendAsync(
                        LiveProtocol.BuildToolResponse(call.Id, call.Name, text),
                        stop.Token).ConfigureAwait(false);
                    continue;
                }
                if (call.Name == "uno_play_turn")
                {
                    string text = _events.OnUnoTurn?.Invoke(call.Top, call.Stack, call.Color, call.Players) ?? "ok";
                    await _socket.SendAsync(
                        LiveProtocol.BuildToolResponse(call.Id, call.Name, text),
                        stop.Token).ConfigureAwait(false);
                    continue;
                }
                if (call.Name == "uno_undo_turn")
                {
                    string text = _events.OnUnoUndo?.Invoke(call.Players, call.Retry, call.Top, call.Color) ?? "ok";
                    await _socket.SendAsync(
                        LiveProtocol.BuildToolResponse(call.Id, call.Name, text),
                        stop.Token).ConfigureAwait(false);
                    continue;
                }
                if (call.Name == "uno_play_cards")
                {
                    string text = _events.OnUnoPlay?.Invoke(call.Cards, call.Top, call.Stack, call.Color) ?? "ok";
                    await _socket.SendAsync(
                        LiveProtocol.BuildToolResponse(call.Id, call.Name, text),
                        stop.Token).ConfigureAwait(false);
                    continue;
                }
                if (call.Name == "uno_draw")
                {
                    string text = _events.OnUnoDraw?.Invoke(call.Count, call.Top) ?? "ok";
                    await _socket.SendAsync(
                        LiveProtocol.BuildToolResponse(call.Id, call.Name, text),
                        stop.Token).ConfigureAwait(false);
                    continue;
                }
                if (call.Name == "uno_set_pile")
                {
                    string text = _events.OnUnoSetPile?.Invoke(call.Top, call.Color) ?? "ok";
                    await _socket.SendAsync(
                        LiveProtocol.BuildToolResponse(call.Id, call.Name, text),
                        stop.Token).ConfigureAwait(false);
                    continue;
                }
                if (call.Name == "uno_end_game")
                {
                    string text = _events.OnUnoEndGame?.Invoke() ?? "ok";
                    await _socket.SendAsync(
                        LiveProtocol.BuildToolResponse(call.Id, call.Name, text),
                        stop.Token).ConfigureAwait(false);
                    continue;
                }
                if (call.Name is "take_photo" or "capture_camera")
                {
                    string requestedCam = call.Name == "capture_camera"
                        ? (call.Facing ?? "back")
                        : (call.Camera ?? "front");
                    string camera = string.Equals(requestedCam, "back", StringComparison.OrdinalIgnoreCase)
                        ? "back"
                        : "front";
                    string answer;
                    if (_events.OnTakePhoto is { } takePhoto)
                    {
                        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                        timeout.CancelAfter(TimeSpan.FromSeconds(15));
                        try
                        {
                            byte[] jpeg = await takePhoto(camera, timeout.Token).ConfigureAwait(false);
                            string promptNote = string.IsNullOrWhiteSpace(call.Question)
                                ? "Voici la photo prise à l'instant. Décris ce que tu vois directement."
                                : $"Voici la photo prise à l'instant. Réponds directement à : {call.Question}";
                            await _socket.SendAsync(
                                LiveProtocol.BuildToolResponse(
                                    call.Id, call.Name,
                                    promptNote,
                                    jpeg),
                                stop.Token).ConfigureAwait(false);
                            continue;
                        }
                        catch (OperationCanceledException) when (!stop.IsCancellationRequested)
                        {
                            answer = "La caméra a mis trop de temps à répondre.";
                        }
                        catch (Exception ex)
                        {
                            _events.OnLog($"Live : photo en échec : {ex.Message}.");
                            answer = "Impossible de prendre une photo pour le moment.";
                        }
                    }
                    else
                    {
                        answer = "Caméra non disponible.";
                    }
                    await _socket.SendAsync(
                        LiveProtocol.BuildToolResponse(call.Id, call.Name, answer),
                        stop.Token).ConfigureAwait(false);
                    continue;
                }
                if (call.Name == "customize_avatar")
                {
                    _events.OnCustomizeAvatar?.Invoke(call.Avatar, call.Outfit, call.Theme);
                    await _socket.SendAsync(
                        LiveProtocol.BuildToolResponse(call.Id, call.Name, "Avatar mis à jour !"),
                        stop.Token).ConfigureAwait(false);
                    continue;
                }
                if (call.Name == "end_conversation")
                {
                    _events.OnLog("Live : fin de discussion demandée.");
                    endByTool = true;
                }
                if (call.Name == "pause_conversation")
                {
                    _events.OnLog("Live : pause demandée.");
                    pauseByTool = true;
                }
                if (call.Name == "run_calibration")
                {
                    _events.OnLog("Live : calibration demandée.");
                    calibrateByTool = true;
                }
                if (call.Name == "move_head")
                {
                    if (call.Yaw is null && call.Pitch is null && call.Roll is null)
                    {
                        _events.OnLog("Live : move_head sans axe ignoré.");
                    }
                    else
                    {
                        _events.OnMoveHead?.Invoke(call.Yaw, call.Pitch, call.Roll);
                    }
                }
                if (call.Name == "set_emotion" && call.Emotion is { } feeling)
                {
                    _events.OnEmotion(feeling);
                }
                if (call.Name == "play_sound" && call.Sound is { } sfx)
                {
                    _events.OnSound(sfx);
                }
                if (call.Name == "play_fart")
                {
                    _events.OnSound("prout");
                    _mutedTurn = true;
                }
                if (call.Name == "play_gesture" && call.Gesture is { } g)
                {
                    _events.OnGesture(g);
                }
                await _socket.SendAsync(
                    LiveProtocol.BuildToolResponse(new[] { (call.Id, call.Name) }),
                    stop.Token).ConfigureAwait(false);
            }
            if (endByTool)
            {
                // Après l'acquittement : le "Bye !" déjà en file se joue.
                EndedByTool = true;
                RequestStop();
            }
            if (pauseByTool)
            {
                PausedByTool = true;
                RequestStop();
            }
            if (calibrateByTool)
            {
                // Fin de session puis enrôlement (micro partagé : jamais en parallèle).
                _events.OnCalibrationRequested?.Invoke();
                RequestStop();
            }
            if (update.CancelledIds.Count > 0)
            {
                _events.OnLog($"Live : {update.CancelledIds.Count} appel(s) annulé(s).");
            }
            if (update.Interrupted)
            {
                _player.Clear();
                lock (_sync)
                {
                    _speakEndedAt = DateTime.UtcNow;
                    _awaitingDrainTail = false;
                    _mutedTurn = false;
                    _dropAudio = false;
                }
                _speaking = false;
                _events.OnSpeaking(false);
                _events.OnGlow(TabletApp.UI.VoiceGlow.Listening);
                FlushRobotText(robotText, coupé: true);
                LogModelTurnStats("coupé");
            }
            if (update.TurnComplete)
            {
                bool dropped;
                lock (_sync)
                {
                    if (_player.IsDrained)
                    {
                        _speakEndedAt = DateTime.UtcNow;
                        _awaitingDrainTail = false;
                    }
                    else
                    {
                        // LocalVoiceServer envoie turnComplete avant la fin de lecture du haut-parleur :
                        // la queue anti-écho démarre dès que le tampon audio est réellement vidé.
                        _awaitingDrainTail = true;
                    }
                    _mutedTurn = false;
                    dropped = _dropAudio;
                    _dropAudio = false;
                }
                _speaking = false;
                _events.OnSpeaking(false);
                bool autoPause = _pauseAfterTurn;
                _events.OnGlow(autoPause ? TabletApp.UI.VoiceGlow.None : TabletApp.UI.VoiceGlow.Listening);
                if (dropped)
                {
                    robotText.Clear();
                }
                else
                {
                    FlushRobotText(robotText, coupé: false);
                }
                LogModelTurnStats("reçu");
                if (autoPause)
                {
                    _pauseAfterTurn = false;
                    _pausing = true;
                    await WaitForPlayerDrainAsync(stop.Token).ConfigureAwait(false);
                    PausedByTool = true;
                    _events.OnLog("Live : tour Uno terminé, micro coupé jusqu'au prochain appel.");
                    RequestStop();
                }
            }
            if (update.GoAway)
            {
                _events.OnLog("Live : serveur partant, fin de session.");
                break;
            }
        }

        void FlushRobotText(StringBuilder sb, bool coupé)
        {
            if (sb.Length > 0)
            {
                _events.OnRobotTranscript(sb.ToString() + (coupé ? " (coupé)" : ""));
                sb.Clear();
            }
        }

        /// <summary>Tour vide serveur : préfixe exact « &lt;no » en début de tour.</summary>
        static bool IsEmptyTurnPrefix(StringBuilder sb) =>
            sb.Length >= 3 && sb[0] == '<' && sb[1] == 'n' && sb[2] == 'o';

        void LogModelTurnStats(string kind)
        {
            PlayerTurnStats stats = _player.TakeTurnStats();
            _events.OnLog($"Live : tour {kind} : {_turnModelMsgs} msg, " +
                $"{_turnModelBytes} octets ({_turnModelBytes / 48000.0:F1} s), " +
                $"buffer {stats.BufferedBytes} o (pic {stats.PeakBytes} o), perdus {stats.DroppedChunks}.");
            _turnModelBytes = 0;
            _turnModelMsgs = 0;
        }
    }

    // Semi-duplex strict : le micro est sourd pendant la parole du robot,
    // plus une queue couvrant la fin du buffer audio (pas d'auto-écoute).
    internal static readonly TimeSpan SpeakMuteTail = TimeSpan.FromMilliseconds(400);
    internal const int MinSpeechChunks = 4;
    /// <summary>Sous ce RMS, on envoie du silence numérique vers Google Live (sur serveur local, Silero VAD gère le bruit sans hacher les consonnes).</summary>
    internal const double SilenceFloorRms = 150.0;
    /// <summary>ZCR max d'une voix (tolère sifflantes/fricatives fr ; claquement = 0,6-1,0). Zéro coût Atom.</summary>
    internal const double VoiceZcrThreshold = 0.35;
    /// <summary>Silence avant fin de phrase (le VAD serveur, plus rapide, mène ; filet à 2,5 s).</summary>
    internal static readonly TimeSpan DefaultTurnTimeout = TimeSpan.FromMilliseconds(2500);

    internal static bool ShouldMuteMic(bool speaking, DateTime speakEndedAt, DateTime now, TimeSpan tail)
    {
        return speaking || now - speakEndedAt < tail;
    }

    internal static bool ShouldSendTurnComplete(
        bool sent, bool heardSpeech, DateTime lastSpeech, DateTime lastModel,
        DateTime now, TimeSpan silence, int speechChunks, int minSpeechChunks,
        DateTime turnStarted, TimeSpan maxTurn)
    {
        if (sent || !heardSpeech || speechChunks < minSpeechChunks)
        {
            return false;
        }
        return (lastSpeech > lastModel && now - lastSpeech >= silence)
            || now - turnStarted >= maxTurn;
    }

    /// <summary>Couture de diagnostic : injecte un chunk micro (outil --live-sim).</summary>
    internal void FeedTestChunk(byte[] pcm16k) => OnMicChunk(pcm16k);

    /// <summary>Couture de diagnostic : simule une réponse modèle (réarme les tours).</summary>
    internal void SimulateModelActivity()
    {
        lock (_sync)
        {
            _lastModelActivity = DateTime.UtcNow;
            _turnCompleteSent = false;
            _speechChunks = 0;
        }
    }

    /// <summary>Réarme le suivi de tour (sous verrou).</summary>
    private void ResetTurnTracking()
    {
        _turnCompleteSent = false;
        _speechChunks = 0;
        _turnAudioChunks = 0;
        _turnPeakRms = 0;
        _heardSpeech = false;
    }

    /// <summary>Compteur d'audio envoyé pour le diagnostic par tour (sous verrou).</summary>
    private void NoteSent(byte[] chunk, double? rms = null)
    {
        _turnAudioChunks++;
        double level = rms ?? NAudioVoice.ComputeRms(chunk, chunk.Length);
        if (level > _turnPeakRms)
        {
            _turnPeakRms = level;
        }
    }

    private void OnMicChunk(byte[] pcm16k)
    {
        double rms = NAudioVoice.ComputeRms(pcm16k, pcm16k.Length);
        List<byte[]> toSend = new();
        bool endTurn = false;
        bool endSession = false;
        bool watchdog = false;
        lock (_sync)
        {
            DateTime now = DateTime.UtcNow;
            bool draining = !_player.IsDrained;
            if (!draining && _awaitingDrainTail)
            {
                _awaitingDrainTail = false;
                _speakEndedAt = now;
            }
            bool muted = _pausing || draining || ShouldMuteMic(_speaking, _speakEndedAt, now, SpeakMuteTail);
            bool speech = !muted && rms >= NAudioVoice.SpeechRmsThreshold
                && NAudioVoice.ComputeZcr(pcm16k, pcm16k.Length) < VoiceZcrThreshold;
            Recorder?.AppendMic(pcm16k, rms, speech, muted);
            // Flux continu exigé par le serveur : ne jamais affamer le stream
            // (sinon les tours suivant le premier reviennent vides). Sourdine
            // = silence numérique (pas d'écho), jamais un trou.
            if (muted)
            {
                _wasSpeech = false;
                toSend.Add(new byte[pcm16k.Length]);
            }
            else
            {
                if (speech)
                {
                    if (_speechChunks == 0)
                    {
                        _turnStartedAt = now;
                    }
                    _lastSpeech = now;
                    _heardSpeech = true;
                    _speechChunks++;
                    if (!_wasSpeech)
                    {
                        _wasSpeech = true;
                        _events.OnUserSpeech();
                    }
                }
                else
                {
                    _wasSpeech = false;
                }
                byte[] outgoing = !_isCustomEndpoint && rms < SilenceFloorRms ? new byte[pcm16k.Length] : pcm16k;
                toSend.Add(outgoing);
                NoteSent(outgoing, rms);
            }
            if (_speaking && now - _lastAudioAt >= _watchdogTimeout)
            {
                _speaking = false;
                _speakEndedAt = DateTime.MinValue;
                watchdog = true;
            }
            if (!muted && now - _lastSpeech > _idleTimeout)
            {
                endSession = true;
            }
            else if (!muted && ShouldSendTurnComplete(
                _turnCompleteSent, _heardSpeech, _lastSpeech, _lastModelActivity,
                now, _turnTimeout, _speechChunks, MinSpeechChunks,
                _turnStartedAt, _maxTurnTimeout))
            {
                _turnCompleteSent = true;
                _speechChunks = 0;
                _dropAudio = false;
                _mutedTurn = false;
                endTurn = true;
            }
        }
        foreach (byte[] chunk in toSend)
        {
            _ = SendAsync(LiveProtocol.BuildAudioChunk(chunk));
        }
        if (endTurn)
        {
            _events.OnLog("Live : fin de phrase détectée (client).");
            _events.OnLog($"Live : tour envoyé : {_turnAudioChunks} chunks, RMS max {_turnPeakRms:F0}.");
            Recorder?.EndTurn(_turnAudioChunks, _turnPeakRms);
            _turnAudioChunks = 0;
            _turnPeakRms = 0;
            _ = SendAsync(LiveProtocol.BuildTurnComplete());
        }
        if (endSession)
        {
            _events.OnLog("Live : silence prolongé, fin de session.");
            RequestStop();
        }
        if (watchdog)
        {
            _player.Clear();
            _events.OnSpeaking(false);
            _events.OnGlow(TabletApp.UI.VoiceGlow.Listening);
            _events.OnLog("Live : réponse bloquée, micro rouvert.");
        }
    }

    /// <summary>Injecte une photo rapide (bouton caméra / swipe bas) directement dans la discussion vocale active.</summary>
    public async Task SendQuickPhotoAsync(byte[] jpegBytes, string prompt = "Regarde ce que je te montre !")
    {
        if (jpegBytes is not { Length: > 0 })
        {
            return;
        }
        await SendAsync(LiveProtocol.BuildVideoFrame(jpegBytes)).ConfigureAwait(false);
        await SendAsync(LiveProtocol.BuildClientTurn(prompt)).ConfigureAwait(false);
    }

    internal static double ComputeNormalizedRms(byte[] pcm16)
    {
        int samples = pcm16.Length / 2;
        if (samples <= 0)
        {
            return 0.0;
        }
        double sumSq = 0.0;
        for (int i = 0; i + 1 < pcm16.Length; i += 2)
        {
            short s = (short)(pcm16[i] | (pcm16[i + 1] << 8));
            double norm = s / 32768.0;
            sumSq += norm * norm;
        }
        double rms = Math.Sqrt(sumSq / samples);
        // Normalise la voix parlée (~0.05..0.28) sur [0..1] pour un lip-sync vif et expressif.
        return Math.Clamp(rms * 3.8, 0.0, 1.0);
    }

    private async Task SendAsync(string json)
    {
        try
        {
            await _socket.SendAsync(json, CancellationToken.None).ConfigureAwait(false);
            _sendFailures = 0;
        }
        catch
        {
            if (++_sendFailures == 1)
            {
                _events.OnLog("Live : échec d'envoi (1er).");
            }
            if (_sendFailures >= 5)
            {
                SendFailed = true;
                _events.OnLog("Live : envois en échec répétés, fin de session.");
                RequestStop();
            }
        }
    }
}
