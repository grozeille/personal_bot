using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace MuseTablet.Muse;

internal sealed record MusePcSttFinalResult(string Text, long ElapsedMs, double DurationSec, string Reason);

/// <summary>
/// Contrat commun aux sessions STT streaming temps réel (PC local `MuseSttServer` ou Meta `muse-voice-transcribe-1.0`).
/// </summary>
internal interface IMuseSttSession : IAsyncDisposable
{
    string ProviderName { get; }
    event Action<string>? PartialReceived;
    event Action<string>? WakeConfirmed;
    event Action<string>? WakeRejected;
    Task<MusePcSttFinalResult?> FinalResultTask { get; }
    bool IsFinished { get; }
    bool IsWakeVerificationPending { get; }
    bool WasWakeConfirmed { get; }
    bool WasWakeRejected { get; }
    string WakeVerificationText { get; }
    void EnqueuePcmFrame(byte[] pcm16k);
    Task<MusePcSttFinalResult?> FinishAndWaitFinalAsync(CancellationToken ct);
}

/// <summary>
/// Client WebSocket léger vers `MuseSttServer` (PC LAN avec GPU CUDA) :
/// - Connexion rapide (&lt; 300 ms) : si le PC est éteint, retourne null pour basculer
///   immédiatement sur le fallback configuré (Meta Voice Transcribe ou WAV direct à Muse).
/// - Streame les trames PCM16 16 kHz (80 ms) sans bloquer le thread WinMM.
/// - Remonte les transcripts partiels en direct (`PartialReceived`) façon Nest Hub.
/// - Reçoit le transcript final dès la détection de fin de parole serveur (~950 ms) ou sur `SendEndAsync()`.
/// </summary>
internal sealed class MusePcSttSession : IMuseSttSession
{
    public string ProviderName => "PcStt";
    private readonly ClientWebSocket _ws;
    private readonly Channel<byte[]> _sendQueue = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(48)
    {
        SingleReader = true,
        SingleWriter = false,
        FullMode = BoundedChannelFullMode.DropOldest,
    });
    private readonly TaskCompletionSource<MusePcSttFinalResult?> _finalTcs =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _sendTask;
    private readonly Task _recvTask;
    private int _endSent;

    public event Action<string>? PartialReceived;
    public event Action<string>? WakeConfirmed;
    public event Action<string>? WakeRejected;
    public Task<MusePcSttFinalResult?> FinalResultTask => _finalTcs.Task;
    public bool IsFinished => _finalTcs.Task.IsCompleted;
    public bool IsWakeVerificationPending { get; private set; }
    public bool WasWakeConfirmed { get; private set; }
    public bool WasWakeRejected { get; private set; }
    public string WakeVerificationText { get; private set; } = "";

    private MusePcSttSession(ClientWebSocket ws, bool verifyWake)
    {
        _ws = ws;
        IsWakeVerificationPending = verifyWake;
        _sendTask = Task.Run(() => RunSendLoopAsync(_cts.Token));
        _recvTask = Task.Run(() => RunRecvLoopAsync(_cts.Token));
    }

    public static async Task<MusePcSttSession?> TryConnectAsync(
        string wsUrl,
        bool isFollowUp,
        double speechRmsThreshold,
        double noSpeechTimeoutSeconds,
        double silenceEndMs = 950.0,
        int connectTimeoutMs = 350,
        Action<string>? log = null,
        CancellationToken ct = default,
        byte[]? wakePrefixPcm16k = null)
    {
        if (string.IsNullOrWhiteSpace(wsUrl) || !Uri.TryCreate(wsUrl.Trim(), UriKind.Absolute, out Uri? uri))
        {
            return null;
        }

        bool verifyWake = wakePrefixPcm16k is { Length: > 0 };
        var ws = new ClientWebSocket();
        try
        {
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(Math.Clamp(connectTimeoutMs, 150, 3000));
            await ws.ConnectAsync(uri, connectCts.Token).ConfigureAwait(false);

            byte[] startJson = JsonSerializer.SerializeToUtf8Bytes(new
            {
                type = "start",
                language = "fr",
                is_follow_up = isFollowUp,
                verify_wake = verifyWake,
                wake_prefix_bytes = verifyWake ? wakePrefixPcm16k!.Length : 0,
                speech_rms_threshold = speechRmsThreshold,
                silence_end_ms = silenceEndMs,
                no_speech_timeout_ms = noSpeechTimeoutSeconds * 1000.0,
            });
            await ws.SendAsync(startJson, WebSocketMessageType.Text, endOfMessage: true, connectCts.Token).ConfigureAwait(false);

            // Envoie immédiatement le pré-buffer wake word (~2,5 s) en blocs de 8 Ko pour déclencher la vérif Whisper sans délai
            if (verifyWake)
            {
                const int chunkSize = 8192;
                for (int offset = 0; offset < wakePrefixPcm16k!.Length; offset += chunkSize)
                {
                    int len = Math.Min(chunkSize, wakePrefixPcm16k.Length - offset);
                    await ws.SendAsync(new ArraySegment<byte>(wakePrefixPcm16k, offset, len), WebSocketMessageType.Binary, endOfMessage: true, connectCts.Token).ConfigureAwait(false);
                }
            }

            return new MusePcSttSession(ws, verifyWake);
        }
        catch (Exception ex)
        {
            log?.Invoke($"PcStt connect fallback ({wsUrl}): {ex.GetType().Name}: {ex.Message}");
            try { ws.Dispose(); } catch { }
            return null;
        }
    }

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
                // Laisse le send loop vider les dernières trames PCM avant d'envoyer {"type":"end"}
                await _sendTask.WaitAsync(TimeSpan.FromMilliseconds(500), ct).ConfigureAwait(false);
            }
            catch
            {
            }

            if (_ws.State == WebSocketState.Open && !_finalTcs.Task.IsCompleted)
            {
                try
                {
                    byte[] endMsg = Encoding.UTF8.GetBytes("""{"type":"end"}""");
                    await _ws.SendAsync(endMsg, WebSocketMessageType.Text, endOfMessage: true, ct).ConfigureAwait(false);
                }
                catch
                {
                }
            }
        }

        try
        {
            return await _finalTcs.Task.WaitAsync(TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }

    private async Task RunSendLoopAsync(CancellationToken ct)
    {
        try
        {
            await foreach (byte[] frame in _sendQueue.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                if (_ws.State != WebSocketState.Open || _finalTcs.Task.IsCompleted) break;
                await _ws.SendAsync(frame, WebSocketMessageType.Binary, endOfMessage: true, ct).ConfigureAwait(false);
            }
        }
        catch
        {
        }
    }

    private async Task RunRecvLoopAsync(CancellationToken ct)
    {
        byte[] buf = new byte[8192];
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
                        _finalTcs.TrySetResult(null);
                        return;
                    }
                    if (res.Count > 0)
                    {
                        ms.Write(buf, 0, res.Count);
                    }
                }
                while (!res.EndOfMessage);

                if (res.MessageType != WebSocketMessageType.Text || ms.Length == 0) continue;
                HandleServerJson(Encoding.UTF8.GetString(ms.ToArray()));
                if (_finalTcs.Task.IsCompleted) return;
            }
        }
        catch
        {
        }
        finally
        {
            _finalTcs.TrySetResult(null);
        }
    }

    private void HandleServerJson(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            string? type = root.TryGetProperty("type", out JsonElement tEl) ? tEl.GetString() : null;
            string text = root.TryGetProperty("text", out JsonElement txtEl) ? (txtEl.GetString() ?? "") : "";

            if (string.Equals(type, "wake_confirmed", StringComparison.OrdinalIgnoreCase))
            {
                IsWakeVerificationPending = false;
                WasWakeConfirmed = true;
                WakeVerificationText = text.Trim();
                WakeConfirmed?.Invoke(WakeVerificationText);
            }
            else if (string.Equals(type, "wake_rejected", StringComparison.OrdinalIgnoreCase))
            {
                IsWakeVerificationPending = false;
                WasWakeRejected = true;
                WakeVerificationText = text.Trim();
                long ms = root.TryGetProperty("ms", out JsonElement msEl) && msEl.TryGetInt64(out long m) ? m : 0;
                WakeRejected?.Invoke(WakeVerificationText);
                _finalTcs.TrySetResult(new MusePcSttFinalResult("", ms, 0, "wake_rejected"));
            }
            else if (string.Equals(type, "partial", StringComparison.OrdinalIgnoreCase))
            {
                if (!string.IsNullOrWhiteSpace(text))
                {
                    PartialReceived?.Invoke(text.Trim());
                }
            }
            else if (string.Equals(type, "final", StringComparison.OrdinalIgnoreCase))
            {
                long ms = root.TryGetProperty("ms", out JsonElement msEl) && msEl.TryGetInt64(out long m) ? m : 0;
                double dur = root.TryGetProperty("duration_sec", out JsonElement dEl) && dEl.TryGetDouble(out double d) ? d : 0;
                string reason = root.TryGetProperty("reason", out JsonElement rEl) ? (rEl.GetString() ?? "done") : "done";
                _finalTcs.TrySetResult(new MusePcSttFinalResult(text.Trim(), ms, dur, reason));
            }
        }
        catch
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        _sendQueue.Writer.TryComplete();
        try { _cts.Cancel(); } catch { }
        try { await _sendTask.WaitAsync(TimeSpan.FromMilliseconds(250)).ConfigureAwait(false); } catch { }
        try { await _recvTask.WaitAsync(TimeSpan.FromMilliseconds(250)).ConfigureAwait(false); } catch { }
        _ws.Dispose();
        _cts.Dispose();
    }
}
