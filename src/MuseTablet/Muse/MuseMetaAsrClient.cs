using System.Diagnostics;
using System.Globalization;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;

namespace MuseTablet.Muse;

/// <summary>
/// Validation souple et nettoyage du préfixe « Hey Patate » sur les transcripts STT côté tablette
/// (utilisé par <see cref="MuseMetaAsrSession"/> et par le collecteur d'échantillons wake word).
/// </summary>
internal static class MuseWakePhraseMatcher
{
    private static readonly Regex LeadingWakeRegex = new(
        @"^\s*(?:(?:hey|he|eh|et|a|ah|oh|ok|okay|salut|coucou|dis|dites|est|elle|il|alors|bon|ben)\s*[,!\.\-:\s]*)*\b(?:patat\w*|potat\w*|batat\w*|padat\w*)\b[\s,!\.\-:\?]*",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HashSet<string> PotentialWakeIntroTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "hey", "he", "eh", "et", "a", "ah", "ay", "oh", "ok", "okay", "salut", "coucou", "dis", "pa", "pat", "pata",
    };

    /// <summary>
    /// Retourne true si un transcript partiel ne contient encore que le début du wake word
    /// (ex. « hey », « eh », « et », « hey pa ») afin d'éviter un rejet prématuré avant l'arrivée de « Patate ».
    /// </summary>
    public static bool IsPotentialWakePrefix(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return true;
        string norm = NormalizeAsciiLower(text).Trim();
        if (norm.Length == 0) return true;
        string[] tokens = norm.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0 || tokens.Length > 2) return false;
        foreach (string tok in tokens)
        {
            if (!PotentialWakeIntroTokens.Contains(tok)) return false;
        }
        return true;
    }

    public static bool MatchesPatate(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        string norm = NormalizeAsciiLower(text);
        if (norm.Contains("patat") || norm.Contains("potat") || norm.Contains("batat") || norm.Contains("padat"))
        {
            return true;
        }
        foreach (string tok in norm.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (tok.Length is >= 5 and <= 8 && Levenshtein(tok, "patate") <= 1)
            {
                return true;
            }
        }
        return false;
    }

    public static string StripWakePrefix(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        string cleaned = text.Trim();
        string ascii = NormalizeAsciiPreservingLength(cleaned);
        Match m = LeadingWakeRegex.Match(ascii);
        if (m.Success && m.Length > 0 && m.Length <= cleaned.Length)
        {
            cleaned = cleaned[m.Length..].TrimStart(' ', ',', '.', '!', '?', ':', ';', '-', '—', '»', '"');
        }
        return cleaned.Trim();
    }

    private static string NormalizeAsciiLower(string raw)
    {
        string formD = raw.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(formD.Length);
        foreach (char c in formD)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
            if (char.IsLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
            else sb.Append(' ');
        }
        return sb.ToString();
    }

    private static string NormalizeAsciiPreservingLength(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw)
        {
            string d = c.ToString().Normalize(NormalizationForm.FormD);
            char baseChar = c;
            foreach (char dc in d)
            {
                if (CharUnicodeInfo.GetUnicodeCategory(dc) != UnicodeCategory.NonSpacingMark)
                {
                    baseChar = dc;
                    break;
                }
            }
            sb.Append(char.ToLowerInvariant(baseChar));
        }
        return sb.ToString();
    }

    private static int Levenshtein(string a, string b)
    {
        int n = a.Length, m = b.Length;
        int[] prev = new int[m + 1];
        int[] curr = new int[m + 1];
        for (int j = 0; j <= m; j++) prev[j] = j;
        for (int i = 1; i <= n; i++)
        {
            curr[0] = i;
            for (int j = 1; j <= m; j++)
            {
                int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                curr[j] = Math.Min(Math.Min(curr[j - 1] + 1, prev[j] + 1), prev[j - 1] + cost);
            }
            (prev, curr) = (curr, prev);
        }
        return prev[m];
    }
}

/// <summary>
/// Client WebSocket temps réel vers Meta `muse-voice-transcribe-1.0` (`wss://api.meta.ai/v1/asr/realtime`) :
/// - Sous-titres mot-à-mot temps réel + détection de fin de parole (`ENDPOINTING`, ~500 ms après la dernière syllabe)
/// - Vérification wake word en flux unique (envoie le pré-buffer ~2,5 s en rafale + suit la vraie phrase sans coupure)
/// - Comptabilise automatiquement les secondes traitées contre le plafond mensuel (`MetaAsrMonthlyBudgetUsd`).
/// </summary>
internal sealed class MuseMetaAsrSession : IMuseSttSession
{
    public const string RealtimeEndpoint = "wss://api.meta.ai/v1/asr/realtime";
    public const string ModelName = "muse-voice-transcribe-1.0";
    internal static readonly string[] DefaultLanguageBias = { "French" };
    internal static readonly string[] DefaultKeywords = { "Hey Patate", "Patate", "Demon Slayer", "Apothecary Diaries", "Uno" };

    private readonly string _apiKey;
    private readonly SemaphoreSlim _wsSendGate = new(1, 1);
    private ClientWebSocket _ws;
    private readonly Channel<byte[]> _sendQueue = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(64)
    {
        SingleReader = true,
        SingleWriter = false,
        FullMode = BoundedChannelFullMode.DropOldest,
    });
    private readonly TaskCompletionSource<MusePcSttFinalResult?> _finalTcs =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _cts = new();
    private readonly Stopwatch _sessionSw = Stopwatch.StartNew();
    private bool _verifyWake;
    private bool _reconnectAfterWakeOnly;
    private readonly int _wakeCheckAudioMs;
    private readonly Action<string>? _log;
    private readonly Task _sendTask;
    private readonly Task _recvTask;

    private int _endSent;
    private int _usageRecorded;
    private long _lastAudioProcessedMs;
    private string _latestTranscript = "";
    private bool _wakeEvaluated;

    public string ProviderName => "MetaAsr";
    public event Action<string>? PartialReceived;
    public event Action<string>? WakeConfirmed;
    public event Action<string>? WakeRejected;
    public Task<MusePcSttFinalResult?> FinalResultTask => _finalTcs.Task;
    public bool IsFinished => _finalTcs.Task.IsCompleted;
    public bool IsWakeVerificationPending { get; private set; }
    public bool WasWakeConfirmed { get; private set; }
    public bool WasWakeRejected { get; private set; }
    public string WakeVerificationText { get; private set; } = "";

    private MuseMetaAsrSession(ClientWebSocket ws, string apiKey, bool verifyWake, int wakePrefixBytes, Action<string>? log)
    {
        _ws = ws;
        _apiKey = apiKey;
        _verifyWake = verifyWake;
        // 32000 B/s = 32 B/ms -> +320 ms de marge pour la fin de "-tate"
        _wakeCheckAudioMs = verifyWake ? Math.Max(800, (wakePrefixBytes / 32) + 320) : 0;
        _log = log;
        IsWakeVerificationPending = verifyWake;
        _sendTask = Task.Run(() => RunSendLoopAsync(_cts.Token));
        _recvTask = Task.Run(() => RunRecvLoopAsync(_cts.Token));
    }

    public static async Task<MuseMetaAsrSession?> TryConnectAsync(
        string? apiKey,
        int connectTimeoutMs = 1500,
        Action<string>? log = null,
        CancellationToken ct = default,
        byte[]? wakePrefixPcm16k = null)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return null;
        }
        if (!MuseAudioSelection.IsMetaAsrBudgetAvailable)
        {
            log?.Invoke($"MetaAsr skipped: monthly budget reached (${MuseAudioSelection.MetaAsrCurrentMonthUsd:F2}/${MuseAudioSelection.MetaAsrMonthlyBudgetUsd:F0})");
            return null;
        }

        bool verifyWake = wakePrefixPcm16k is { Length: > 0 };
        var ws = new ClientWebSocket();
        try
        {
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(Math.Clamp(connectTimeoutMs, 400, 5000));
            await ws.ConnectAsync(new Uri(RealtimeEndpoint), connectCts.Token).ConfigureAwait(false);

            byte[] handshake = BuildHandshakeBytes(apiKey);
            await ws.SendAsync(handshake, WebSocketMessageType.Text, endOfMessage: true, connectCts.Token).ConfigureAwait(false);

            // Envoie en rafale le pré-buffer wake word (~2,56 s) pour que Meta le traite quasi instantanément
            if (verifyWake)
            {
                const int chunkSize = 8192;
                for (int offset = 0; offset < wakePrefixPcm16k!.Length; offset += chunkSize)
                {
                    int len = Math.Min(chunkSize, wakePrefixPcm16k.Length - offset);
                    await ws.SendAsync(new ArraySegment<byte>(wakePrefixPcm16k, offset, len), WebSocketMessageType.Binary, endOfMessage: true, connectCts.Token).ConfigureAwait(false);
                }
            }

            return new MuseMetaAsrSession(ws, apiKey.Trim(), verifyWake, verifyWake ? wakePrefixPcm16k!.Length : 0, log);
        }
        catch (Exception ex)
        {
            log?.Invoke($"MetaAsr connect fallback: {ex.GetType().Name}: {ex.Message}");
            try { ws.Dispose(); } catch { }
            return null;
        }
    }

    internal static byte[] BuildHandshakeBytes(string apiKey) =>
        JsonSerializer.SerializeToUtf8Bytes(new
        {
            authorization = new { accessToken = $"Bearer {apiKey.Trim()}" },
            model = ModelName,
            audioEncoding = "PCM_16KHZ",
            mode = "ENDPOINTING",
            languageBias = DefaultLanguageBias,
            keywords = DefaultKeywords,
        });

    public void EnqueuePcmFrame(byte[] pcm16k)
    {
        if (pcm16k.Length == 0 || Volatile.Read(ref _endSent) != 0 || _finalTcs.Task.IsCompleted) return;
        _sendQueue.Writer.TryWrite(pcm16k);
    }

    public async Task<MusePcSttFinalResult?> FinishAndWaitFinalAsync(CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _endSent, 1) == 0)
        {
            _sendQueue.Writer.TryComplete();
            try
            {
                await _sendTask.WaitAsync(TimeSpan.FromMilliseconds(500), ct).ConfigureAwait(false);
            }
            catch
            {
            }

            await _wsSendGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (_ws.State == WebSocketState.Open && !_finalTcs.Task.IsCompleted)
                {
                    try
                    {
                        // Envoie 480 ms de silence puis ferme proprement la sortie pour déclencher le dernier speechComplete
                        byte[] silence = new byte[2560];
                        for (int i = 0; i < 6 && _ws.State == WebSocketState.Open && !_finalTcs.Task.IsCompleted; i++)
                        {
                            await _ws.SendAsync(silence, WebSocketMessageType.Binary, endOfMessage: true, ct).ConfigureAwait(false);
                        }
                        if (_ws.State == WebSocketState.Open && !_finalTcs.Task.IsCompleted)
                        {
                            await _ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "done", ct).ConfigureAwait(false);
                        }
                    }
                    catch
                    {
                    }
                }
            }
            finally
            {
                _wsSendGate.Release();
            }
        }

        try
        {
            MusePcSttFinalResult? res = await _finalTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
            RecordUsageOnce();
            return res;
        }
        catch
        {
            RecordUsageOnce();
            if (!WasWakeRejected && !string.IsNullOrWhiteSpace(_latestTranscript))
            {
                string cleaned = _verifyWake ? MuseWakePhraseMatcher.StripWakePrefix(_latestTranscript) : _latestTranscript;
                return new MusePcSttFinalResult(cleaned, _sessionSw.ElapsedMilliseconds, _lastAudioProcessedMs / 1000.0, "timeout_partial");
            }
            return null;
        }
    }

    private async Task RunSendLoopAsync(CancellationToken ct)
    {
        try
        {
            await foreach (byte[] frame in _sendQueue.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                await _wsSendGate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (_ws.State != WebSocketState.Open || _finalTcs.Task.IsCompleted) break;
                    await _ws.SendAsync(frame, WebSocketMessageType.Binary, endOfMessage: true, ct).ConfigureAwait(false);
                }
                finally
                {
                    _wsSendGate.Release();
                }
            }
        }
        catch
        {
        }
    }

    private async Task<bool> ReconnectFreshPostWakeSocketAsync(CancellationToken ct)
    {
        await _wsSendGate.WaitAsync(ct).ConfigureAwait(false);
        ClientWebSocket? fresh = null;
        try
        {
            fresh = new ClientWebSocket();
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(1500);
            await fresh.ConnectAsync(new Uri(RealtimeEndpoint), connectCts.Token).ConfigureAwait(false);
            byte[] handshake = BuildHandshakeBytes(_apiKey);
            await fresh.SendAsync(handshake, WebSocketMessageType.Text, endOfMessage: true, connectCts.Token).ConfigureAwait(false);

            ClientWebSocket old = _ws;
            _ws = fresh;
            fresh = null;
            _verifyWake = false;
            _reconnectAfterWakeOnly = false;
            try { old.Dispose(); } catch { }
            _log?.Invoke("MetaAsr reconnected cleanly for post-wake question.");
            return true;
        }
        catch (Exception ex)
        {
            _log?.Invoke($"MetaAsr post-wake reconnect failed: {ex.GetType().Name}: {ex.Message}");
            try { fresh?.Dispose(); } catch { }
            return false;
        }
        finally
        {
            _wsSendGate.Release();
        }
    }

    private async Task RunRecvLoopAsync(CancellationToken ct)
    {
        byte[] buf = new byte[16384];
        var ms = new MemoryStream();
        try
        {
            while (_ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                ms.SetLength(0);
                WebSocketReceiveResult res;
                do
                {
                    res = await _ws.ReceiveAsync(buf, ct).ConfigureAwait(false);
                    if (res.MessageType == WebSocketMessageType.Close)
                    {
                        FinalizeFromLatest(Volatile.Read(ref _endSent) != 0 && _lastAudioProcessedMs >= 500 ? "clean_empty" : "server_close");
                        return;
                    }
                    if (res.Count > 0) ms.Write(buf, 0, res.Count);
                }
                while (!res.EndOfMessage);

                if (res.MessageType != WebSocketMessageType.Text || ms.Length == 0) continue;
                HandleServerJson(Encoding.UTF8.GetString(ms.ToArray()));
                if (_finalTcs.Task.IsCompleted) return;
                if (_reconnectAfterWakeOnly && Volatile.Read(ref _endSent) == 0 && !ct.IsCancellationRequested)
                {
                    bool reconnected = await ReconnectFreshPostWakeSocketAsync(ct).ConfigureAwait(false);
                    if (!reconnected)
                    {
                        _finalTcs.TrySetResult(null);
                        return;
                    }
                }
            }
        }
        catch
        {
        }
        finally
        {
            FinalizeFromLatest(Volatile.Read(ref _endSent) != 0 && _lastAudioProcessedMs >= 500 ? "clean_empty" : "eof");
        }
    }

    internal void HandleServerJson(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;

            if (root.TryGetProperty("audioProcessedMs", out JsonElement apEl) && apEl.TryGetInt64(out long apMs) && apMs > _lastAudioProcessedMs)
            {
                _lastAudioProcessedMs = apMs;
            }

            if (root.TryGetProperty("error", out JsonElement errEl) && errEl.ValueKind == JsonValueKind.Object)
            {
                string msg = errEl.TryGetProperty("message", out JsonElement mEl) ? (mEl.GetString() ?? "error") : "error";
                _log?.Invoke($"MetaAsr server error: {msg}");
                _finalTcs.TrySetResult(null);
                return;
            }

            string? type = root.TryGetProperty("type", out JsonElement tEl) ? tEl.GetString() : null;
            string transcript = root.TryGetProperty("transcript", out JsonElement trEl) ? (trEl.GetString() ?? "").Trim() : "";

            if (string.Equals(type, "audioProgress", StringComparison.OrdinalIgnoreCase))
            {
                // Laisse le temps au décodeur Meta de traiter le pré-buffer envoyé en rafale (+1600 ms)
                // et encore davantage (+2200 ms) si un début de wake word (« hey ») est déjà apparu.
                long marginMs = !string.IsNullOrWhiteSpace(_latestTranscript) && MuseWakePhraseMatcher.IsPotentialWakePrefix(_latestTranscript)
                    ? 2200
                    : 1600;
                if (_verifyWake && !_wakeEvaluated && _lastAudioProcessedMs >= _wakeCheckAudioMs + marginMs)
                {
                    EvaluateWakePrefix(_latestTranscript);
                }
                return;
            }

            if (string.Equals(type, "transcript", StringComparison.OrdinalIgnoreCase))
            {
                if (!string.IsNullOrWhiteSpace(transcript))
                {
                    _latestTranscript = transcript;
                    if (_verifyWake && !_wakeEvaluated)
                    {
                        if (MuseWakePhraseMatcher.MatchesPatate(transcript))
                        {
                            ConfirmWake(transcript);
                        }
                        else if (_lastAudioProcessedMs >= _wakeCheckAudioMs + 700
                            && !MuseWakePhraseMatcher.IsPotentialWakePrefix(transcript))
                        {
                            EvaluateWakePrefix(transcript);
                        }
                    }

                    if (!WasWakeRejected && (!_verifyWake || WasWakeConfirmed))
                    {
                        string display = _verifyWake ? MuseWakePhraseMatcher.StripWakePrefix(transcript) : transcript;
                        if (!string.IsNullOrWhiteSpace(display))
                        {
                            PartialReceived?.Invoke(display);
                        }
                    }
                }
                return;
            }

            if (string.Equals(type, "speechComplete", StringComparison.OrdinalIgnoreCase))
            {
                string text = !string.IsNullOrWhiteSpace(transcript) ? transcript : _latestTranscript;
                if (_verifyWake && !_wakeEvaluated)
                {
                    EvaluateWakePrefix(text);
                    if (WasWakeRejected) return;
                }

                string cleaned = _verifyWake ? MuseWakePhraseMatcher.StripWakePrefix(text) : text;
                // Si l'utilisateur a dit "Hey Patate" puis fait une pause, le 1er speechComplete ne contient
                // que "Hey Patate" (cleaned == "") -> Meta ENDPOINTING ferme le socket : on en ouvre un neuf pour la question !
                if (_verifyWake && WasWakeConfirmed && string.IsNullOrWhiteSpace(cleaned))
                {
                    _latestTranscript = "";
                    _reconnectAfterWakeOnly = true;
                    return;
                }

                RecordUsageOnce();
                _finalTcs.TrySetResult(new MusePcSttFinalResult(
                    cleaned,
                    _sessionSw.ElapsedMilliseconds,
                    _lastAudioProcessedMs / 1000.0,
                    "meta_endpointing"));
            }
        }
        catch
        {
        }
    }

    private void EvaluateWakePrefix(string text)
    {
        if (_wakeEvaluated) return;
        if (MuseWakePhraseMatcher.MatchesPatate(text))
        {
            ConfirmWake(text);
            return;
        }
        _wakeEvaluated = true;
        IsWakeVerificationPending = false;
        WasWakeRejected = true;
        WakeVerificationText = text;
        RecordUsageOnce();
        WakeRejected?.Invoke(text);
        _finalTcs.TrySetResult(new MusePcSttFinalResult("", _sessionSw.ElapsedMilliseconds, _lastAudioProcessedMs / 1000.0, "wake_rejected"));
    }

    private void ConfirmWake(string text)
    {
        if (_wakeEvaluated) return;
        _wakeEvaluated = true;
        IsWakeVerificationPending = false;
        WasWakeConfirmed = true;
        WakeVerificationText = text;
        WakeConfirmed?.Invoke(text);
    }

    private void FinalizeFromLatest(string reason)
    {
        RecordUsageOnce();
        if (_finalTcs.Task.IsCompleted) return;
        if (_verifyWake && !_wakeEvaluated)
        {
            EvaluateWakePrefix(_latestTranscript);
            if (_finalTcs.Task.IsCompleted) return;
        }
        string cleaned = _verifyWake ? MuseWakePhraseMatcher.StripWakePrefix(_latestTranscript) : _latestTranscript;
        _finalTcs.TrySetResult(new MusePcSttFinalResult(cleaned, _sessionSw.ElapsedMilliseconds, _lastAudioProcessedMs / 1000.0, reason));
    }

    private void RecordUsageOnce()
    {
        if (Interlocked.Exchange(ref _usageRecorded, 1) != 0) return;
        if (_lastAudioProcessedMs > 0)
        {
            MuseAudioSelection.RecordMetaAsrUsage(_lastAudioProcessedMs / 1000.0);
        }
    }

    public async ValueTask DisposeAsync()
    {
        RecordUsageOnce();
        _sendQueue.Writer.TryComplete();
        try { _cts.Cancel(); } catch { }
        try { await _sendTask.WaitAsync(TimeSpan.FromMilliseconds(250)).ConfigureAwait(false); } catch { }
        try { await _recvTask.WaitAsync(TimeSpan.FromMilliseconds(250)).ConfigureAwait(false); } catch { }
        _ws.Dispose();
        _cts.Dispose();
        _wsSendGate.Dispose();
    }
}

/// <summary>
/// Connecteur STT ordonné : essaie les moteurs dans l'ordre choisi par l'utilisateur
/// (ex. PC Local → Meta Voice, ou Meta Voice → PC Local) avant de retourner null (fallback ultime Muse WAV).
/// </summary>
internal static class MuseSttConnector
{
    public static async Task<IMuseSttSession?> TryConnectOrderedAsync(
        bool isFollowUp,
        double speechRmsThreshold,
        double noSpeechTimeoutSeconds,
        byte[]? wakePrefixPcm16k,
        Action<string>? log,
        CancellationToken ct)
    {
        IReadOnlyList<SttProviderKind> order = MuseAudioSelection.GetOrderedSttProviders();
        foreach (SttProviderKind provider in order)
        {
            if (ct.IsCancellationRequested) return null;
            if (provider == SttProviderKind.Local)
            {
                MusePcSttSession? pc = await MusePcSttSession.TryConnectAsync(
                    MuseAudioSelection.PcSttUrl,
                    isFollowUp,
                    speechRmsThreshold,
                    noSpeechTimeoutSeconds,
                    silenceEndMs: 950.0,
                    connectTimeoutMs: 350,
                    log: log,
                    ct: ct,
                    wakePrefixPcm16k: wakePrefixPcm16k).ConfigureAwait(false);
                if (pc is not null) return pc;
            }
            else if (provider == SttProviderKind.Meta)
            {
                MuseMetaAsrSession? meta = await MuseMetaAsrSession.TryConnectAsync(
                    MuseAudioSelection.MetaAsrApiKey,
                    connectTimeoutMs: 1500,
                    log: log,
                    ct: ct,
                    wakePrefixPcm16k: wakePrefixPcm16k).ConfigureAwait(false);
                if (meta is not null) return meta;
            }
        }
        return null;
    }
}
