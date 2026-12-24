using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using LocalVoiceServer.Audio;
using LocalVoiceServer.Llm;
using LocalVoiceServer.Protocol;
using LocalVoiceServer.Stt;
using LocalVoiceServer.Tts;

namespace LocalVoiceServer.Session;

/// <summary>
/// Gère une session WebSocket compatible Gemini Live (BidiGenerateContent) :
/// setup → VAD sur PCM 16 kHz → STT → LLM (local/hybride + boucle tools + vision) → TTS PCM 24 kHz.
/// </summary>
public sealed class VoiceSessionHandler
{
    /// <summary>
    /// Préfixe renvoyé par un outil client quand le texte doit être prononcé directement
    /// en TTS sans second appel LLM (ex. tour Uno calculé en C#, zéro hallucination).
    /// </summary>
    public const string DirectSpeakPrefix = "[SPEAK]";
    public const string IgnoreReplyToken = "[IGNORE]";

    private const string ToolCallReminderSuffix =
        "\n\n[RÈGLE OUTILS]\n" +
        "Quand une demande nécessite un outil (run_calibration, end_conversation, pause_conversation, take_photo, play_fart, get_datetime, get_location, get_weather, uno_new_game, uno_set_players, uno_play_turn, uno_undo_turn, uno_end_game, etc.), tu DOIS émettre l'appel d'outil (tool_calls) dans CETTE MÊME réponse (ne te contente jamais de dire que tu le fais sans appeler l'outil). Tout texte écrit dans ta réponse (y compris avec set_emotion ou play_gesture) est lu directement à voix haute à l'enfant : n'écris JAMAIS de note interne, de réflexion ou de commentaire sur tes outils (ex. « Je mets une émotion joyeuse... »), écris uniquement ta vraie réplique parlée.";

    private const string IgnoreInstructionSuffix =
        "\n\n[RÈGLE DE FILTRAGE PIÈCE ANIMÉE]\n" +
        "Si le dernier message utilisateur est manifestement un bruit, une bribe incompréhensible, ou une discussion entre d'autres personnes de la pièce qui ne s'adresse PAS à toi (Patate), réponds UNIQUEMENT par le jeton exact [IGNORE] (aucun autre mot, aucun appel d'outil). En cas de doute, réponds normalement.";

    private static readonly HashSet<string> SilentTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "play_fart",
        "pause_conversation",
    };

    private static readonly HashSet<string> TerminalTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "end_conversation",
        "pause_conversation",
        "run_calibration",
    };

    private static readonly HashSet<string> FireAndForgetTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "set_emotion",
        "play_gesture",
        "play_sound",
        "play_fart",
        "move_head",
        "end_conversation",
        "pause_conversation",
        "run_calibration",
        "uno_end_game",
    };

    private readonly IVad _vad;
    private readonly ISttEngine _stt;
    private readonly ILlmClient _llm;
    private readonly ITtsEngine _tts;
    private readonly VoiceServerConfig _config;
    private readonly ILogger<VoiceSessionHandler> _logger;
    private readonly SessionSpeakerGuard _speakerGuard;
    private readonly ISessionAudioEnhancer? _enhancer;
    private readonly ToolAckAudioCache _ackCache;
    private SessionRecorder? _recorder;

    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly SemaphoreSlim _turnLock = new(1, 1);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<ClientToolResponse>> _pendingTools = new();
    private readonly List<LlmMessage> _history = new();

    private string _systemPrompt = "";
    private string? _voiceName;
    private IReadOnlyList<ToolDeclaration> _tools = Array.Empty<ToolDeclaration>();
    private HashSet<string> _nonBlockingTools = new(StringComparer.OrdinalIgnoreCase);
    private byte[]? _latestVideoJpeg;
    private bool _unoGameActive;

    private readonly object _turnSync = new();
    private CancellationTokenSource? _activeTurnCts;
    private Task? _activeTurnTask;
    private double _recentAudioPeakRms;
    private DateTime _lastAudioDiagAt = DateTime.UtcNow;
    private bool _ignoringAudioForTurn;

    public VoiceSessionHandler(
        IVad vad,
        ISttEngine stt,
        ILlmClient llm,
        ITtsEngine tts,
        VoiceServerConfig config,
        ILogger<VoiceSessionHandler> logger,
        ISpeakerEmbeddingExtractor? speakerExtractor = null,
        ISessionAudioEnhancer? enhancer = null,
        ToolAckAudioCache? ackCache = null)
    {
        _vad = vad;
        _stt = stt;
        _llm = llm;
        _tts = tts;
        _config = config;
        _logger = logger;
        _speakerGuard = new SessionSpeakerGuard(speakerExtractor, config.SpeakerLock);
        _enhancer = enhancer;
        _ackCache = ackCache ?? new ToolAckAudioCache();
    }

    public async Task RunAsync(WebSocket socket, CancellationToken ct)
    {
        _recorder = SessionRecorder.TryStart(_config.Recording, _logger);
        _logger.LogInformation("Session WebSocket ouverte (VAD={Vad}, Enhancer={Enh}, STT={Stt}, LLM={Llm}, TTS={Tts}, SpeakerLock={Spk}).",
            _vad.Name, _enhancer?.ActiveMode ?? "off", _stt.Name, _llm.Name, _tts.Name, _speakerGuard.IsEnabled);
        try
        {
            while (socket.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                string? raw = await ReceiveTextAsync(socket, ct).ConfigureAwait(false);
                if (raw is null)
                {
                    break;
                }
                ClientInboundMessage msg;
                try
                {
                    msg = LiveProtocolCodec.ParseClientMessage(raw);
                }
                catch (JsonException ex)
                {
                    _logger.LogWarning("Message client JSON invalide ignoré : {Msg}", ex.Message);
                    continue;
                }

                if (msg.Setup is { } setup)
                {
                    _systemPrompt = setup.SystemPrompt;
                    _voiceName = setup.VoiceName;
                    _tools = setup.Tools;
                    _nonBlockingTools = new HashSet<string>(
                        setup.Tools.Where(t => t.NonBlocking).Select(t => t.Name),
                        StringComparer.OrdinalIgnoreCase);
                    _unoGameActive = _systemPrompt.Contains("[Partie de Uno en cours", StringComparison.OrdinalIgnoreCase);
                    _logger.LogInformation("Setup reçu : voix={Voice}, {ToolCount} tools, prompt={PromptLen} car.",
                        _voiceName ?? "(défaut)", _tools.Count, _systemPrompt.Length);
                    await SendJsonAsync(socket, LiveProtocolCodec.BuildSetupComplete(), ct).ConfigureAwait(false);
                    continue;
                }

                if (msg.ToolResponses is { Count: > 0 } toolResponses)
                {
                    foreach (ClientToolResponse tr in toolResponses)
                    {
                        if (_pendingTools.TryRemove(tr.Id, out TaskCompletionSource<ClientToolResponse>? tcs))
                        {
                            tcs.TrySetResult(tr);
                        }
                    }
                    continue;
                }

                if (msg.VideoJpeg is { Length: > 0 } frame)
                {
                    _latestVideoJpeg = frame;
                }

                if (msg.AudioPcm16k is { Length: > 0 } pcm)
                {
                    _recorder?.AppendRawMic(pcm);

                    if (!_config.Vad.AllowBargeIn && HasActiveTurn())
                    {
                        if (!_ignoringAudioForTurn)
                        {
                            _vad.Reset();
                            _enhancer?.Reset();
                            _recentAudioPeakRms = 0;
                            _ignoringAudioForTurn = true;
                        }
                        continue;
                    }
                    _ignoringAudioForTurn = false;

                    byte[] processed = _enhancer is not null ? _enhancer.ProcessChunk(pcm) : pcm;
                    if (processed.Length < 2)
                    {
                        continue;
                    }

                    double chunkRms = PcmAudio.ComputeRms(processed);
                    if (chunkRms > _recentAudioPeakRms)
                    {
                        _recentAudioPeakRms = chunkRms;
                    }
                    VadResult vad = _vad.Feed(processed);
                    if (vad.SpeechStarted)
                    {
                        _logger.LogInformation("VAD ({Vad}) : début de parole détecté (RMS={Rms:F0}).", _vad.Name, chunkRms);
                        _recentAudioPeakRms = 0;
                        _lastAudioDiagAt = DateTime.UtcNow;
                        if (chunkRms >= _config.Vad.BargeInMinRms)
                        {
                            await CancelActiveTurnIfRunningAsync(socket, ct).ConfigureAwait(false);
                        }
                        else if (HasActiveTurn())
                        {
                            _logger.LogInformation(
                                "VAD ({Vad}) : bruit/voix faible (RMS={Rms:F0} < {Min:F0}), tour en cours conservé.",
                                _vad.Name, chunkRms, _config.Vad.BargeInMinRms);
                        }
                    }
                    if (vad.CompletedUtterance is { Length: > 0 } utterance)
                    {
                        double utteranceRms = PcmAudio.ComputeRms(utterance);
                        _logger.LogInformation("VAD ({Vad}) : fin de parole ({Dur:F2} s, RMS={Rms:F0}).",
                            _vad.Name, utterance.Length / 32000.0, utteranceRms);
                        _recentAudioPeakRms = 0;
                        _lastAudioDiagAt = DateTime.UtcNow;
                        if (HasActiveTurn() && utteranceRms < _config.Vad.BargeInMinRms)
                        {
                            _logger.LogInformation(
                                "VAD ({Vad}) : énoncé faible (RMS={Rms:F0} < {Min:F0}) ignoré pendant le tour en cours.",
                                _vad.Name, utteranceRms, _config.Vad.BargeInMinRms);
                        }
                        else if (_config.Vad.MinSpeechRms > 0 && utteranceRms < _config.Vad.MinSpeechRms)
                        {
                            _logger.LogInformation(
                                "VAD ({Vad}) : énoncé trop faible (RMS={Rms:F0} < {Min:F0}) ignoré.",
                                _vad.Name, utteranceRms, _config.Vad.MinSpeechRms);
                        }
                        else
                        {
                            StartAudioTurn(socket, utterance, ct);
                        }
                    }
                    else if (!_vad.InSpeech && (DateTime.UtcNow - _lastAudioDiagAt).TotalSeconds >= 5.0)
                    {
                        if (_recentAudioPeakRms >= 80.0)
                        {
                            _logger.LogInformation("VAD ({Vad}) : audio reçu sans détection sur 5 s (pic RMS={Peak:F0}).",
                                _vad.Name, _recentAudioPeakRms);
                        }
                        _recentAudioPeakRms = 0;
                        _lastAudioDiagAt = DateTime.UtcNow;
                    }
                }

                if (msg.ClientContent is { } cc)
                {
                    if (cc.Texts.Count > 0)
                    {
                        string text = string.Join("\n", cc.Texts).Trim();
                        if (text.Length > 0)
                        {
                            await CancelActiveTurnIfRunningAsync(socket, ct).ConfigureAwait(false);
                            StartTextTurn(socket, text, isSpokenByUser: false, ct);
                        }
                    }
                    else if (cc.TurnComplete)
                    {
                        if (!_config.Vad.AllowBargeIn && HasActiveTurn())
                        {
                            continue;
                        }
                        // Fin de phrase explicite du client : on vide ce que le VAD a déjà capté.
                        byte[]? utterance = _vad.Flush();
                        if (utterance is { Length: > 0 })
                        {
                            _logger.LogInformation("Client turnComplete : flush VAD ({Dur:F2} s, RMS={Rms:F0}).",
                                utterance.Length / 32000.0, PcmAudio.ComputeRms(utterance));
                            _recentAudioPeakRms = 0;
                            StartAudioTurn(socket, utterance, ct);
                        }
                        else if (_recentAudioPeakRms >= 80.0)
                        {
                            _logger.LogInformation("Client turnComplete : VAD vide (pic RMS récent={Peak:F0}).", _recentAudioPeakRms);
                            _recentAudioPeakRms = 0;
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (WebSocketException ex)
        {
            _logger.LogInformation("WebSocket fermé : {Msg}", ex.Message);
        }
        finally
        {
            CancelPendingTools();
            CancellationTokenSource? active;
            Task? task;
            lock (_turnSync)
            {
                active = _activeTurnCts;
                task = _activeTurnTask;
            }
            if (active is not null)
            {
                try
                {
                    active.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }
            if (task is not null)
            {
                try
                {
                    await task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                }
                catch
                {
                }
            }
            if (_vad is IDisposable disposableVad)
            {
                disposableVad.Dispose();
            }
            _enhancer?.Dispose();
            _recorder?.Dispose();
            _recorder = null;
            _logger.LogInformation("Session WebSocket terminée.");
        }
    }

    private void StartAudioTurn(WebSocket socket, byte[] pcm16k, CancellationToken sessionCt)
    {
        var turnCts = CancellationTokenSource.CreateLinkedTokenSource(sessionCt);
        CancellationTokenSource? previous;
        lock (_turnSync)
        {
            previous = _activeTurnCts;
            _activeTurnCts = turnCts;
            _activeTurnTask = Task.Run(() => ProcessAudioTurnAsync(socket, pcm16k, turnCts.Token), CancellationToken.None);
        }
        DisposeCtsSafe(previous);
    }

    private void StartTextTurn(WebSocket socket, string userText, bool isSpokenByUser, CancellationToken sessionCt)
    {
        var turnCts = CancellationTokenSource.CreateLinkedTokenSource(sessionCt);
        CancellationTokenSource? previous;
        lock (_turnSync)
        {
            previous = _activeTurnCts;
            _activeTurnCts = turnCts;
            _activeTurnTask = Task.Run(() => ProcessTextTurnAsync(socket, userText, isSpokenByUser, turnCts.Token), CancellationToken.None);
        }
        DisposeCtsSafe(previous);
    }

    private static void DisposeCtsSafe(CancellationTokenSource? cts)
    {
        if (cts is null)
        {
            return;
        }
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        try
        {
            cts.Dispose();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private bool HasActiveTurn()
    {
        lock (_turnSync)
        {
            return _activeTurnTask is not null && !_activeTurnTask.IsCompleted;
        }
    }

    private async Task CancelActiveTurnIfRunningAsync(WebSocket socket, CancellationToken sessionCt)
    {
        CancellationTokenSource? prevCts;
        Task? prevTask;
        lock (_turnSync)
        {
            prevCts = _activeTurnCts;
            prevTask = _activeTurnTask;
            _activeTurnCts = null;
            _activeTurnTask = null;
        }
        if (prevCts is null || prevTask is null || prevTask.IsCompleted)
        {
            prevCts?.Dispose();
            return;
        }
        _logger.LogInformation("Interruption d'un tour en cours.");
        try
        {
            prevCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        CancelPendingTools();
        try
        {
            await prevTask.WaitAsync(TimeSpan.FromSeconds(2), sessionCt).ConfigureAwait(false);
        }
        catch
        {
        }
        finally
        {
            prevCts.Dispose();
        }
        await TrySendJsonAsync(socket, LiveProtocolCodec.BuildInterrupted(), sessionCt).ConfigureAwait(false);
    }

    private async Task ProcessAudioTurnAsync(WebSocket socket, byte[] pcm16k, CancellationToken ct)
    {
        await _turnLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            double durSec = pcm16k.Length / 32000.0;
            double rms = PcmAudio.ComputeRms(pcm16k);

            bool voxLockActive = _enhancer is { IsVoxLockActive: true };
            SpeakerDecision spk = _speakerGuard.Evaluate(pcm16k, rms, voxLockActive);
            if (spk.Kind == SpeakerDecisionKind.RejectedTooFar)
            {
                string? rejFile = _recorder?.SaveUtterance(pcm16k, "rej-far");
                _logger.LogInformation(
                    "SpeakerLock : voix trop lointaine (RMS={Rms:F0} < {Min:F0}, réf={Ref:F0}), ignorée.",
                    rms, spk.MinProximityRms ?? 0, _speakerGuard.ReferenceRms);
                _recorder?.LogEvent("proximity_rejected", new { file = rejFile, durSec = Math.Round(durSec, 2), rms = Math.Round(rms), minRms = Math.Round(spk.MinProximityRms ?? 0) });
                return;
            }
            if (spk.Kind == SpeakerDecisionKind.RejectedDifferentSpeaker)
            {
                string? rejFile = _recorder?.SaveUtterance(pcm16k, "rej-spk");
                _logger.LogInformation(
                    "SpeakerLock : autre voix ignorée (score={Sim:F2}, RMS={Rms:F0}).",
                    spk.Similarity ?? 0, rms);
                _recorder?.LogEvent("speaker_rejected", new { file = rejFile, durSec = Math.Round(durSec, 2), rms = Math.Round(rms), score = Math.Round(spk.Similarity ?? 0, 3) });
                return;
            }

            string? uttFile = _recorder?.SaveUtterance(pcm16k, "utt");

            var sw = System.Diagnostics.Stopwatch.StartNew();
            string? transcript = await _stt.TranscribeAsync(pcm16k, ct).ConfigureAwait(false);
            _logger.LogInformation("STT ({Engine}, {Dur:F1} s audio, {Ms} ms, spk={Spk}) : '{Text}'",
                _stt.Name, durSec, sw.ElapsedMilliseconds,
                spk.Similarity.HasValue ? $"{spk.Similarity.Value:F2}" : spk.Kind.ToString(),
                transcript ?? "(rien)");
            _recorder?.LogEvent("stt", new
            {
                file = uttFile,
                durSec = Math.Round(durSec, 2),
                rms = Math.Round(rms),
                sttMs = sw.ElapsedMilliseconds,
                speakerDecision = spk.Kind.ToString(),
                speakerScore = spk.Similarity.HasValue ? Math.Round(spk.Similarity.Value, 3) : (double?)null,
                text = transcript ?? "",
            });

            if (string.IsNullOrWhiteSpace(transcript))
            {
                return;
            }

            bool shouldActivateVoxLock = false;
            if (spk.Kind == SpeakerDecisionKind.CheckHandoffOnly)
            {
                if (!_speakerGuard.MatchesHandoffKeyword(transcript))
                {
                    _logger.LogInformation(
                        "SpeakerLock : autre voix sans mot-clé '{Kw}' (score={Sim:F2}) ignorée : '{Text}'.",
                        _config.SpeakerLock.HandoffKeyword, spk.Similarity ?? 0, transcript);
                    _recorder?.LogEvent("speaker_handoff_rejected", new { file = uttFile, score = Math.Round(spk.Similarity ?? 0, 3), text = transcript });
                    return;
                }
                _speakerGuard.CommitSpeaker(spk.Embedding, rms, forceReplace: true);
                _logger.LogInformation(
                    "SpeakerLock : reprise de main sur '{Kw}' (RMS réf={Rms:F0}).",
                    _config.SpeakerLock.HandoffKeyword, rms);
                _recorder?.LogEvent("speaker_handoff", new { file = uttFile, rms = Math.Round(rms), text = transcript });
            }
            else if (_speakerGuard.CommitSpeaker(spk.Embedding, rms))
            {
                _logger.LogInformation("SpeakerLock : voix du locuteur verrouillée (RMS réf={Rms:F0}).", rms);
                _recorder?.LogEvent("speaker_locked", new { file = uttFile, rms = Math.Round(rms) });
                shouldActivateVoxLock = _enhancer is { IsVoxLockActive: false };
            }
            else if (_enhancer is { IsVoxLockActive: false })
            {
                shouldActivateVoxLock = true;
            }

            // Envoie inputTranscription immédiatement (déclenche le halo de réflexion côté tablette)
            // et lance l'initialisation ONNX de VoxLock (~1,9 s) en arrière-plan pour 0 ms de latence sur le 1er tour.
            await SendJsonAsync(socket, LiveProtocolCodec.BuildInputTranscription(transcript), ct).ConfigureAwait(false);
            if (shouldActivateVoxLock && _enhancer is { } enhancerToActivate)
            {
                string? capturedUttFile = uttFile;
                double capturedDurSec = durSec;
                _ = Task.Run(() =>
                {
                    if (enhancerToActivate.TryActivateVoxLock(pcm16k))
                    {
                        _recorder?.LogEvent("voxlock_activated", new { file = capturedUttFile, durSec = Math.Round(capturedDurSec, 2) });
                    }
                });
            }
            await RunLlmAndSpeakLockedAsync(socket, transcript, isAudioTurn: true, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            ClearPendingImagesFromHistory();
            _logger.LogError(ex, "Erreur pendant le traitement audio.");
            await TrySendJsonAsync(socket, LiveProtocolCodec.BuildTurnComplete(), CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            _turnLock.Release();
        }
    }

    private async Task ProcessTextTurnAsync(WebSocket socket, string userText, bool isSpokenByUser, CancellationToken ct)
    {
        await _turnLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (isSpokenByUser)
            {
                await SendJsonAsync(socket, LiveProtocolCodec.BuildInputTranscription(userText), ct).ConfigureAwait(false);
            }
            await RunLlmAndSpeakLockedAsync(socket, userText, isAudioTurn: false, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            ClearPendingImagesFromHistory();
            _logger.LogError(ex, "Erreur pendant le traitement du tour texte.");
            await TrySendJsonAsync(socket, LiveProtocolCodec.BuildTurnComplete(), CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            _turnLock.Release();
        }
    }

    public static bool IsIgnoreReply(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }
        string trimmed = text.Trim().Trim('.', '!', '?', '"', '\'');
        return string.Equals(trimmed, IgnoreReplyToken, StringComparison.OrdinalIgnoreCase);
    }

    public static bool ShouldForceCalibrationToolCall(
        string? userText,
        string? assistantReply,
        IReadOnlyList<ToolDeclaration> tools)
    {
        if (!tools.Any(t => string.Equals(t.Name, "run_calibration", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }
        string reply = assistantReply ?? "";
        if (reply.Contains("recalibr", StringComparison.OrdinalIgnoreCase)
            || reply.Contains("calibr", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        string user = userText ?? "";
        return user.Contains("calibr", StringComparison.OrdinalIgnoreCase)
            || user.Contains("enrôl", StringComparison.OrdinalIgnoreCase)
            || user.Contains("enrol", StringComparison.OrdinalIgnoreCase);
    }

    public static bool ShouldForceEndUnoToolCall(
        string? userText,
        string? assistantReply,
        bool unoGameActive,
        IReadOnlyList<ToolDeclaration> tools)
    {
        if (!unoGameActive
            || !tools.Any(t => string.Equals(t.Name, "uno_end_game", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }
        string user = NormalizeForIntentMatch(userText);
        if (user.Length == 0)
        {
            return false;
        }
        // Ne jamais déclencher sur une demande de nouvelle partie / revanche.
        if (user.Contains("nouvelle partie") || user.Contains("revanche") || user.Contains("recommenc"))
        {
            return false;
        }

        if (user.Contains("arret")
            && (user.Contains("jou") || user.Contains("jeu") || user.Contains("uno")
                || user.Contains("partie") || user.Contains("carte") || user.Contains("la") || user.Contains("ca")))
        {
            return true;
        }
        if (user.Contains("stop")
            && (user.Contains("uno") || user.Contains("jou") || user.Contains("jeu")
                || user.Contains("partie") || user.Contains("carte")))
        {
            return true;
        }
        if (user.Contains("fini")
            && (user.Contains("jou") || user.Contains("uno") || user.Contains("partie")))
        {
            return true;
        }
        if (user.Contains("plus jouer") || user.Contains("joue plus") || user.Contains("jouer plus")
            || user.Contains("ne joue plus") || user.Contains("veux plus jouer"))
        {
            return true;
        }
        if ((user.Contains("enlev") || user.Contains("rang") || user.Contains("ferm") || user.Contains("quitt"))
            && (user.Contains("carte") || user.Contains("uno") || user.Contains("jeu")
                || user.Contains("partie") || user.Contains("plateau")))
        {
            return true;
        }
        if ((user.Contains("visage") || user.Contains("tete"))
            && (user.Contains("affich") || user.Contains("remet") || user.Contains("montr")
                || user.Contains("revien") || user.Contains("retour")))
        {
            return true;
        }
        if (user.Contains("changer de jeu") || user.Contains("change de jeu") || user.Contains("autre jeu"))
        {
            return true;
        }

        // Forme courte ("on arrête", "j'arrête") confirmée par la réponse du LLM ("on arrête", "je range", "visage").
        if (user.Contains("arret"))
        {
            string reply = NormalizeForIntentMatch(assistantReply);
            if (reply.Contains("arret") || reply.Contains("rang") || reply.Contains("visage") || reply.Contains("fini"))
            {
                return true;
            }
        }
        return false;
    }

    private static string NormalizeForIntentMatch(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return "";
        }
        string decomposed = text.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (char c in decomposed)
        {
            if (System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c)
                != System.Globalization.UnicodeCategory.NonSpacingMark)
            {
                sb.Append(char.ToLowerInvariant(c));
            }
        }
        return sb.ToString();
    }

    private async Task RunLlmAndSpeakLockedAsync(WebSocket socket, string userText, bool isAudioTurn, CancellationToken ct)
    {
        IReadOnlyList<byte[]>? attachedImages = null;
        if (_latestVideoJpeg is { Length: > 0 } videoFrame)
        {
            attachedImages = new[] { videoFrame };
            _latestVideoJpeg = null;
        }
        var userMessage = new LlmMessage("user", userText, attachedImages);
        _history.Add(userMessage);
        TrimHistory();

        string effectiveSystemPrompt = _systemPrompt + ToolCallReminderSuffix;
        if (isAudioTurn && _config.Llm.AllowIgnoreResponse)
        {
            effectiveSystemPrompt += IgnoreInstructionSuffix;
        }

        int maxRounds = Math.Max(1, _config.Llm.MaxToolRounds);
        bool turnCompletedSent = false;
        bool pendingUnoAction = false;
        string lastUnoToolResult = "";
        int unoActionRetries = 0;
        Task? pendingAckTask = null;

        try
        {
        for (int round = 0; round < maxRounds; round++)
        {
            ct.ThrowIfCancellationRequested();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            LlmResponse reply;
            try
            {
                reply = await _llm.CompleteAsync(
                    new LlmRequest(effectiveSystemPrompt, _history, _tools), ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && OllamaLlmClient.HasPendingImages(_history))
            {
                _logger.LogWarning(ex,
                    "Échec LLM vision : purge des images en attente et repli vers le LLM texte pour éviter tout blocage de session.");
                ClearPendingImagesFromHistory(replaceFailedVisionNote: true);
                sw.Restart();
                reply = await _llm.CompleteAsync(
                    new LlmRequest(effectiveSystemPrompt, _history, _tools), ct).ConfigureAwait(false);
            }
            _logger.LogInformation("LLM ({Provider}, {Ms} ms) : texte='{Text}', tools=[{Tools}]",
                reply.ProviderUsed, sw.ElapsedMilliseconds, reply.Text,
                string.Join(", ", reply.ToolCalls.Select(t => t.Name)));

            if (reply.ToolCalls.Count == 0 && ShouldForceCalibrationToolCall(userText, reply.Text, _tools))
            {
                _logger.LogInformation("Calibration demandée sans tool_call LLM : déclenchement automatique de run_calibration.");
                string spoken = string.IsNullOrWhiteSpace(reply.Text) ? "Je me recalibre !" : reply.Text;
                reply = new LlmResponse(
                    spoken,
                    new[] { new LlmToolCall($"srv_cal_{Guid.NewGuid():N}", "run_calibration", new Dictionary<string, object?>()) },
                    reply.ProviderUsed);
            }

            bool alreadyEndsUnoOrSession = reply.ToolCalls.Any(t =>
                string.Equals(t.Name, "uno_end_game", StringComparison.OrdinalIgnoreCase)
                || string.Equals(t.Name, "end_conversation", StringComparison.OrdinalIgnoreCase));
            if (!alreadyEndsUnoOrSession && ShouldForceEndUnoToolCall(userText, reply.Text, _unoGameActive, _tools))
            {
                _logger.LogInformation("Fin de partie Uno demandée sans tool_call LLM : déclenchement automatique de uno_end_game.");
                string spoken = string.IsNullOrWhiteSpace(reply.Text) ? "D'accord, on range les cartes !" : reply.Text;
                var augmented = reply.ToolCalls.ToList();
                augmented.Add(new LlmToolCall($"srv_uno_end_{Guid.NewGuid():N}", "uno_end_game", new Dictionary<string, object?>()));
                reply = new LlmResponse(spoken, augmented, reply.ProviderUsed);
            }

            if (reply.ToolCalls.Count == 0)
            {
                if (round == 0 && isAudioTurn && _config.Llm.AllowIgnoreResponse && IsIgnoreReply(reply.Text))
                {
                    // Phrase jugée hors-sujet / destinée à d'autres personnes : on la retire de l'historique et on reste silencieux.
                    _history.Remove(userMessage);
                    _logger.LogInformation("LLM : phrase ignorée ([IGNORE]) : '{Text}'.", userText);
                    _recorder?.LogEvent("llm_ignored", new { userText });
                    await SendJsonAsync(socket, LiveProtocolCodec.BuildTurnComplete(), ct).ConfigureAwait(false);
                    turnCompletedSent = true;
                    break;
                }
                if (pendingUnoAction && unoActionRetries < 2 && round < maxRounds - 1)
                {
                    unoActionRetries++;
                    _logger.LogWarning("LLM a parlé sans jouer/piocher après outil Uno (brouillon rejeté : '{Text}'), relance #{Retry}.",
                        reply.Text, unoActionRetries);
                    _history.Add(new LlmMessage("user",
                        "STOP : aucune carte n'a encore été posée ni piochée dans le jeu ! " +
                        $"Résultat de l'outil Uno : {lastUnoToolResult} " +
                        "NE PARLE PAS encore et n'invente AUCUNE carte : appelle OBLIGATOIREMENT uno_play_cards avec UNE des cartes jouables exactes listées ci-dessus et top=<carte de la pile> (ou uno_draw si aucune carte n'est jouable)."));
                    continue;
                }
                _history.Add(new LlmMessage("assistant", reply.Text));
                await AwaitPendingAckAsync(pendingAckTask).ConfigureAwait(false);
                pendingAckTask = null;
                await SpeakAndFinishTurnAsync(socket, reply.Text, ct).ConfigureAwait(false);
                turnCompletedSent = true;
                break;
            }

            bool hasSilent = reply.ToolCalls.Any(t => SilentTools.Contains(t.Name));
            bool hasTerminal = reply.ToolCalls.Any(t => TerminalTools.Contains(t.Name));
            bool allFireAndForget = reply.ToolCalls.All(t =>
                FireAndForgetTools.Contains(t.Name) || _nonBlockingTools.Contains(t.Name));
            // Meta (Muse Spark) émet souvent une courte note d'intention dans content lors d'un tool_call
            // (ex. « Je mets une émotion joyeuse... ») et attend le Round 2 pour formuler la vraie réplique.
            bool allowFireAndForgetShortcut = allFireAndForget
                && !reply.ProviderUsed.StartsWith("meta:", StringComparison.OrdinalIgnoreCase);

            // Si le modèle dit au revoir + appelle end_conversation, on envoie la voix AVANT
            // le toolCall car TabletApp coupe la session juste après avoir acquitté end_conversation.
            bool spokenBeforeTools = false;
            if (hasTerminal && !hasSilent && !string.IsNullOrWhiteSpace(reply.Text))
            {
                await AwaitPendingAckAsync(pendingAckTask).ConfigureAwait(false);
                pendingAckTask = null;
                await SpeakAudioAndTranscriptAsync(socket, reply.Text, ct).ConfigureAwait(false);
                spokenBeforeTools = true;
            }

            // Ne pas conserver dans l'historique un brouillon de texte spéculatif non prononcé
            // émis avec un appel d'outil (sinon un LLM local répète son brouillon même si l'outil échoue).
            // On n'insère la paire assistant(tool_calls) + tool qu'une fois les réponses reçues pour éviter
            // qu'un barge-in ou une erreur ne laisse un tool_call orphelin rejeté en 400 par l'API OpenAI/Meta.
            string assistantHistoryText = (spokenBeforeTools || allowFireAndForgetShortcut) ? reply.Text : "";
            ToolExecutionPlan toolPlan = (!hasSilent && !hasTerminal && !spokenBeforeTools)
                ? ToolForegroundPolicy.Plan(reply.ToolCalls)
                : ToolExecutionPlan.Immediate;

            // Si un accusé vocal est déjà en cache mémoire, on pousse ses chunks PCM (~2 ms) juste avant
            // le toolCall : la tablette lance immédiatement la lecture NAudio en fond pendant que l'outil
            // lent (ex. take_photo) s'exécute. En cas de cache froid, on envoie le toolCall sans attendre
            // et on synthétise+stream le filler en parallèle pour ne jamais ralentir l'outil client.
            bool ackSentBeforeTool = false;
            if (toolPlan.Mode == ToolExecutionMode.ForegroundWithAck
                && !string.IsNullOrWhiteSpace(toolPlan.AckPhrase)
                && _ackCache.TryGetCached(_tts, toolPlan.AckPhrase, _voiceName, out byte[] cachedAckPcm))
            {
                await AwaitPendingAckAsync(pendingAckTask).ConfigureAwait(false);
                pendingAckTask = null;
                await SendAckPcmAsync(socket, cachedAckPcm, toolPlan.PrimaryToolName!, toolPlan.AckPhrase, fromCache: true, ct).ConfigureAwait(false);
                ackSentBeforeTool = true;
            }

            Task? coldAckTask = null;
            List<ClientToolResponse> responses = await ExecuteClientToolsAsync(
                socket,
                reply.ToolCalls,
                onToolCallSent: (!ackSentBeforeTool
                    && toolPlan.Mode == ToolExecutionMode.ForegroundWithAck
                    && !string.IsNullOrWhiteSpace(toolPlan.AckPhrase))
                    ? () =>
                    {
                        coldAckTask = SendSlowToolAckAsync(socket, toolPlan, pendingAckTask, ct);
                        pendingAckTask = coldAckTask;
                    }
                    : null,
                ct).ConfigureAwait(false);
            foreach (LlmToolCall tc in reply.ToolCalls)
            {
                if (string.Equals(tc.Name, "uno_end_game", StringComparison.OrdinalIgnoreCase))
                {
                    _unoGameActive = false;
                }
                else if (tc.Name.StartsWith("uno_", StringComparison.OrdinalIgnoreCase))
                {
                    _unoGameActive = true;
                }
            }
            _history.Add(new LlmMessage("assistant", assistantHistoryText, ToolCalls: reply.ToolCalls));
            foreach (ClientToolResponse tr in responses)
            {
                string preview = tr.ResultText.Length > 140 ? tr.ResultText[..140] + "…" : tr.ResultText;
                _logger.LogInformation("Tool {Name} -> {Result}", tr.Name, preview);
                _history.Add(new LlmMessage(
                    "tool",
                    tr.ResultText,
                    Images: tr.InlineImages.Count > 0 ? tr.InlineImages : null,
                    ToolCallId: tr.Id,
                    ToolName: tr.Name));
            }
            ClientToolResponse? directSpeak = responses.LastOrDefault(r =>
                r.ResultText.StartsWith(DirectSpeakPrefix, StringComparison.OrdinalIgnoreCase));
            if (directSpeak is not null)
            {
                string spokenLine = directSpeak.ResultText[DirectSpeakPrefix.Length..].Trim();
                TrimHistory();
                if (spokenLine.Length > 0)
                {
                    _history.Add(new LlmMessage("assistant", spokenLine));
                    await AwaitPendingAckAsync(pendingAckTask).ConfigureAwait(false);
                    pendingAckTask = null;
                    await SpeakAndFinishTurnAsync(socket, spokenLine, ct).ConfigureAwait(false);
                    turnCompletedSent = true;
                    break;
                }
            }
            bool playedOrDrewOk = responses.Any(r =>
                (string.Equals(r.Name, "uno_play_cards", StringComparison.OrdinalIgnoreCase)
                    && !r.ResultText.StartsWith("Coup refusé", StringComparison.OrdinalIgnoreCase)
                    && !r.ResultText.StartsWith("Je n'ai pas compris", StringComparison.OrdinalIgnoreCase)
                    && !r.ResultText.StartsWith("Aucune partie", StringComparison.OrdinalIgnoreCase))
                || (string.Equals(r.Name, "uno_draw", StringComparison.OrdinalIgnoreCase)
                    && !r.ResultText.StartsWith("Aucune partie", StringComparison.OrdinalIgnoreCase)));
            if (playedOrDrewOk)
            {
                pendingUnoAction = false;
                lastUnoToolResult = "";
            }
            else
            {
                ClientToolResponse? unoNeedsFollowUp = responses.LastOrDefault(r =>
                    (string.Equals(r.Name, "uno_play_cards", StringComparison.OrdinalIgnoreCase)
                        && (r.ResultText.StartsWith("Coup refusé", StringComparison.OrdinalIgnoreCase)
                            || r.ResultText.StartsWith("Je n'ai pas compris", StringComparison.OrdinalIgnoreCase)))
                    || (string.Equals(r.Name, "uno_set_pile", StringComparison.OrdinalIgnoreCase)
                        && r.ResultText.StartsWith("Compris, la pile est", StringComparison.OrdinalIgnoreCase)
                        && !r.ResultText.Contains("Demande la couleur", StringComparison.OrdinalIgnoreCase)));
                if (unoNeedsFollowUp is not null)
                {
                    pendingUnoAction = true;
                    lastUnoToolResult = unoNeedsFollowUp.ResultText;
                }
            }
            TrimHistory();

            if (hasTerminal)
            {
                await TrySendJsonAsync(socket, LiveProtocolCodec.BuildTurnComplete(), ct).ConfigureAwait(false);
                turnCompletedSent = true;
                break;
            }

            if (hasSilent)
            {
                await SendJsonAsync(socket, LiveProtocolCodec.BuildTurnComplete(), ct).ConfigureAwait(false);
                turnCompletedSent = true;
                break;
            }

            if (allowFireAndForgetShortcut && !string.IsNullOrWhiteSpace(reply.Text))
            {
                await AwaitPendingAckAsync(pendingAckTask).ConfigureAwait(false);
                pendingAckTask = null;
                if (!spokenBeforeTools)
                {
                    await SpeakAndFinishTurnAsync(socket, reply.Text, ct).ConfigureAwait(false);
                }
                else
                {
                    await SendJsonAsync(socket, LiveProtocolCodec.BuildTurnComplete(), ct).ConfigureAwait(false);
                }
                turnCompletedSent = true;
                break;
            }
        }

        if (!turnCompletedSent)
        {
            await AwaitPendingAckAsync(pendingAckTask).ConfigureAwait(false);
            pendingAckTask = null;
            await TrySendJsonAsync(socket, LiveProtocolCodec.BuildTurnComplete(), ct).ConfigureAwait(false);
        }
        }
        finally
        {
            await AwaitPendingAckAsync(pendingAckTask).ConfigureAwait(false);
        }
    }

    private async Task SendSlowToolAckAsync(
        WebSocket socket,
        ToolExecutionPlan plan,
        Task? previousAckTask,
        CancellationToken ct)
    {
        try
        {
            await AwaitPendingAckAsync(previousAckTask).ConfigureAwait(false);
            if (ct.IsCancellationRequested || string.IsNullOrWhiteSpace(plan.AckPhrase))
            {
                return;
            }
            byte[] pcm24k = await _ackCache.GetOrSynthesizeAsync(_tts, plan.AckPhrase, _voiceName, ct).ConfigureAwait(false);
            if (pcm24k.Length == 0 || ct.IsCancellationRequested)
            {
                return;
            }
            await SendAckPcmAsync(socket, pcm24k, plan.PrimaryToolName ?? "tool", plan.AckPhrase, fromCache: false, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Accusé vocal d'attente ignoré pour {Tool}.", plan.PrimaryToolName);
        }
    }

    private async Task SendAckPcmAsync(
        WebSocket socket,
        byte[] pcm24k,
        string toolName,
        string phrase,
        bool fromCache,
        CancellationToken ct)
    {
        int chunkSize = Math.Max(1920, _config.Tts.ChunkSizeBytes) & ~1;
        await SendPcmInChunksAsync(socket, pcm24k, chunkSize, ct).ConfigureAwait(false);
        _logger.LogInformation("Accusé vocal outil lent ({Tool}, cache={Cache}) : '{Phrase}' ({Bytes} o, {Dur:F1} s).",
            toolName, fromCache, phrase, pcm24k.Length, pcm24k.Length / 48000.0);
    }

    private static async Task AwaitPendingAckAsync(Task? ackTask)
    {
        if (ackTask is null)
        {
            return;
        }
        try
        {
            await ackTask.ConfigureAwait(false);
        }
        catch
        {
            // L'erreur ou annulation du filler ne doit jamais perturber le tour principal.
        }
    }

    private async Task<List<ClientToolResponse>> ExecuteClientToolsAsync(
        WebSocket socket,
        IReadOnlyList<LlmToolCall> calls,
        Action? onToolCallSent,
        CancellationToken ct)
    {
        var waiters = new List<(LlmToolCall Call, TaskCompletionSource<ClientToolResponse> Tcs)>(calls.Count);
        foreach (LlmToolCall call in calls)
        {
            var tcs = new TaskCompletionSource<ClientToolResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pendingTools[call.Id] = tcs;
            waiters.Add((call, tcs));
        }

        await SendJsonAsync(socket, LiveProtocolCodec.BuildToolCall(calls), ct).ConfigureAwait(false);
        onToolCallSent?.Invoke();

        var results = new List<ClientToolResponse>(calls.Count);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(25));

        foreach ((LlmToolCall call, TaskCompletionSource<ClientToolResponse> tcs) in waiters)
        {
            try
            {
                ClientToolResponse resp = await tcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
                results.Add(resp);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                _pendingTools.TryRemove(call.Id, out _);
                _logger.LogWarning("Timeout toolResponse pour {Name} ({Id}).", call.Name, call.Id);
                results.Add(new ClientToolResponse(call.Id, call.Name, "timeout", Array.Empty<byte[]>()));
            }
        }
        return results;
    }

    private async Task SpeakAndFinishTurnAsync(WebSocket socket, string text, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(text))
        {
            await SpeakAudioAndTranscriptAsync(socket, text, ct).ConfigureAwait(false);
        }
        await SendJsonAsync(socket, LiveProtocolCodec.BuildTurnComplete(), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Retire les émojis et symboles décoratifs avant envoi au TTS (ex. 🃏, 😮, 🎶)
    /// tout en conservant le texte original pour la transcription.
    /// </summary>
    public static string CleanForTts(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return "";
        }
        var sb = new StringBuilder(text.Length);
        bool prevSpace = false;
        foreach (Rune rune in text.EnumerateRunes())
        {
            int v = rune.Value;
            bool isEmojiOrSymbol =
                (v >= 0x1F000 && v <= 0x1FAFF) // Cartes, émoticônes, pictogrammes, drapeaux...
                || (v >= 0x2600 && v <= 0x27BF) // Symboles divers & dingbats
                || v == 0xFE0E || v == 0xFE0F   // Sélecteurs de variation
                || v == 0x200D                  // Zero-Width Joiner
                || v == 0x20E3;                 // Combining Enclosing Keycap
            if (isEmojiOrSymbol)
            {
                if (sb.Length > 0 && !prevSpace)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
                continue;
            }
            if (Rune.IsWhiteSpace(rune))
            {
                if (sb.Length > 0 && !prevSpace)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
                continue;
            }
            sb.Append(rune.ToString());
            prevSpace = false;
        }
        return sb.ToString().Trim();
    }

    private async Task SpeakAudioAndTranscriptAsync(WebSocket socket, string text, CancellationToken ct)
    {
        string spoken = CleanForTts(text);
        if (spoken.Length > 0)
        {
            int chunkSize = Math.Max(1920, _config.Tts.ChunkSizeBytes) & ~1;
            var sw = System.Diagnostics.Stopwatch.StartNew();

            if (_tts is IStreamingTtsEngine streaming)
            {
                long ttfaMs = -1;
                long totalBytes = 0;

                await streaming.SynthesizeStreamingPcm24kAsync(
                    spoken,
                    _voiceName,
                    async (pcmChunk, token) =>
                    {
                        if (pcmChunk.Length == 0)
                        {
                            return;
                        }
                        if (ttfaMs < 0)
                        {
                            ttfaMs = sw.ElapsedMilliseconds;
                        }
                        totalBytes += pcmChunk.Length;
                        await SendPcmInChunksAsync(socket, pcmChunk, chunkSize, token).ConfigureAwait(false);
                    },
                    ct).ConfigureAwait(false);

                _logger.LogInformation("TTS stream ({Engine}, TTFA {Ttfa} ms, total {Ms} ms) : {Bytes} o ({Dur:F1} s).",
                    _tts.Name, ttfaMs, sw.ElapsedMilliseconds, totalBytes, totalBytes / 48000.0);
            }
            else
            {
                byte[] pcm24k = await _tts.SynthesizePcm24kAsync(spoken, _voiceName, ct).ConfigureAwait(false);
                _logger.LogInformation("TTS ({Engine}, {Ms} ms) : {Bytes} o ({Dur:F1} s).",
                    _tts.Name, sw.ElapsedMilliseconds, pcm24k.Length, pcm24k.Length / 48000.0);

                await SendPcmInChunksAsync(socket, pcm24k, chunkSize, ct).ConfigureAwait(false);
            }
        }
        await SendJsonAsync(socket, LiveProtocolCodec.BuildOutputTranscription(text), ct).ConfigureAwait(false);
    }

    private async Task SendPcmInChunksAsync(WebSocket socket, byte[] pcm24k, int chunkSize, CancellationToken ct)
    {
        for (int offset = 0; offset < pcm24k.Length; offset += chunkSize)
        {
            ct.ThrowIfCancellationRequested();
            int len = Math.Min(chunkSize, pcm24k.Length - offset);
            byte[] slice = new byte[len];
            Buffer.BlockCopy(pcm24k, offset, slice, 0, len);
            await SendJsonAsync(socket, LiveProtocolCodec.BuildAudioChunk(slice), ct).ConfigureAwait(false);
        }
    }

    private void ClearPendingImagesFromHistory(bool replaceFailedVisionNote = false)
    {
        for (int i = 0; i < _history.Count; i++)
        {
            LlmMessage msg = _history[i];
            if (msg.Images is { Count: > 0 })
            {
                string content = replaceFailedVisionNote && string.Equals(msg.Role, "tool", StringComparison.OrdinalIgnoreCase)
                    ? "La photo n'a pas pu être analysée (erreur temporaire du module vision). Excuse-toi brièvement et demande à l'enfant de te décrire ou redire à l'oral."
                    : msg.Content;
                _history[i] = msg with { Content = content, Images = null };
            }
        }
    }

    private void TrimHistory() => TrimHistory(_history, maxMessages: 30);

    /// <summary>
    /// Limite l'historique tout en préservant l'intégrité des paires assistant(tool_calls) / tool
    /// (ne jamais laisser un message role='tool' orphelin en tête après troncature).
    /// </summary>
    public static void TrimHistory(List<LlmMessage> history, int maxMessages = 30)
    {
        if (history.Count <= maxMessages)
        {
            return;
        }
        int remove = history.Count - maxMessages;
        history.RemoveRange(0, remove);

        // Si la coupe tombe au milieu d'une séquence d'outils, on retire les messages 'tool' orphelins en tête.
        while (history.Count > 0 && string.Equals(history[0].Role, "tool", StringComparison.OrdinalIgnoreCase))
        {
            history.RemoveAt(0);
        }
    }

    private void CancelPendingTools()
    {
        foreach (string id in _pendingTools.Keys)
        {
            if (_pendingTools.TryRemove(id, out TaskCompletionSource<ClientToolResponse>? tcs))
            {
                tcs.TrySetCanceled();
            }
        }
    }

    private async Task SendJsonAsync(WebSocket socket, string json, CancellationToken ct)
    {
        if (socket.State != WebSocketState.Open)
        {
            return;
        }
        byte[] bytes = Encoding.UTF8.GetBytes(json);
        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (socket.State == WebSocketState.Open)
            {
                await socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private async Task TrySendJsonAsync(WebSocket socket, string json, CancellationToken ct)
    {
        try
        {
            await SendJsonAsync(socket, json, ct).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private static async Task<string?> ReceiveTextAsync(WebSocket socket, CancellationToken ct)
    {
        byte[] buffer = new byte[16384];
        using var ms = new MemoryStream();
        WebSocketReceiveResult result;
        do
        {
            result = await socket.ReceiveAsync(buffer, ct).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                if (socket.State == WebSocketState.CloseReceived)
                {
                    try
                    {
                        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None).ConfigureAwait(false);
                    }
                    catch
                    {
                    }
                }
                return null;
            }
            ms.Write(buffer, 0, result.Count);
        }
        while (!result.EndOfMessage);

        return Encoding.UTF8.GetString(ms.ToArray());
    }
}
