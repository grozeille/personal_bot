using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using MuseTablet.Protocol;

namespace MuseTablet.Muse;

internal sealed class MuseRealtimeUnavailableException : IOException
{
    public int StatusCode { get; }

    public MuseRealtimeUnavailableException(int statusCode, string message) : base(message)
    {
        StatusCode = statusCode;
    }
}

internal enum MuseCallState
{
    Idle,
    Connecting,
    Listening,
    Working,
    Speaking,
    Error,
}

internal interface IMuseAudioSink
{
    void WritePcm24k(byte[] pcm24k);
    void Flush();
}

/// <summary>
/// Appel vocal temps réel natif Meta Muse conforme à musegadget/voice_call.py :
/// - POST /voice/realtime?call_id=... (NDJSON sur Noise_XX, PCM16LE mono 24 kHz, trames 40 ms / 960 échantillons)
/// - Half-duplex par défaut (ou full-duplex optionnel), barge-in (`response.cancel` + flush immédiat)
/// - Sous-titres temps réel (`response.output_audio_transcript.delta`/`done`), RMS live pour animation avatar
/// - Arrêt propre systématique via POST /voice/end-call.
/// </summary>
internal sealed class MuseVoiceCall
{
    public const int SampleRate = 24000;
    public const int FrameSamples = 960;      // 40 ms @ 24 kHz
    public const int FrameBytes = FrameSamples * 2;

    private readonly IMuseNoiseSession _session;
    private readonly string _deviceId;
    private readonly bool _halfDuplex;
    private readonly int _micThreshold;
    private readonly string? _threadIdInit;

    private readonly Channel<byte[]> _micChannel = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(16)
    {
        SingleReader = true,
        SingleWriter = false,
        FullMode = BoundedChannelFullMode.DropOldest,
    });

    private IMuseStream? _stream;
    private string _callId = "";
    private string? _sessionId;
    private string? _threadId;
    private string? _openResponseId;
    private DateTimeOffset _startedAt;
    private bool _admissionSent;
    private volatile bool _ready;
    private volatile bool _held;
    private volatile bool _speaking;
    private volatile bool _working;
    private long _playingUntilTicks;
    private readonly TaskCompletionSource _readyTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public string CallId => _callId;
    public string? SessionId => _sessionId;
    public string? ThreadId => _threadId;
    public bool EndCallAcknowledged { get; private set; }
    public string StopReason { get; private set; } = "";

    public event Action<MuseCallState>? StateChanged;
    public event Action<string, bool>? TranscriptReceived; // (text, isFinal)
    public event Action<double>? SpeechRms;                // [0..1]
    public event Action<string>? Log;

    public MuseVoiceCall(
        IMuseNoiseSession session,
        string deviceId,
        bool halfDuplex = true,
        int micThreshold = 250,
        string? threadId = null)
    {
        _session = session;
        _deviceId = deviceId;
        _halfDuplex = halfDuplex;
        _micThreshold = Math.Clamp(micThreshold, 0, 32767);
        _threadIdInit = threadId;
    }

    /// <summary>Alimente le flux micro (PCM16LE mono 24 kHz, idéalement 1920 octets = 40 ms).</summary>
    public void PushMicPcm24k(byte[] pcm24k)
    {
        if (pcm24k.Length == 0 || !_ready || IsInputGated())
        {
            return;
        }
        _micChannel.Writer.TryWrite(pcm24k);
    }

    public async Task BargeInAsync(IMuseAudioSink sink, CancellationToken ct = default)
    {
        sink.Flush();
        _speaking = false;
        Interlocked.Exchange(ref _playingUntilTicks, 0);
        StateChanged?.Invoke(MuseCallState.Listening);

        string? respId = _openResponseId;
        if (_stream is not null && !string.IsNullOrEmpty(respId))
        {
            try
            {
                await SendNdjsonAsync(new { type = "response.cancel", response_id = respId }, ct).ConfigureAwait(false);
            }
            catch
            {
            }
        }
    }

    public async Task<string> RunAsync(IMuseAudioSink sink, CancellationToken ct)
    {
        _callId = Guid.NewGuid().ToString();
        _threadId = _threadIdInit;
        _startedAt = DateTimeOffset.UtcNow;
        StateChanged?.Invoke(MuseCallState.Connecting);

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            _stream = await _session.StartStreamRequestAsync(
                "POST",
                $"/voice/realtime?call_id={Uri.EscapeDataString(_callId)}",
                MuseServiceType.ServiceDaemon,
                new[] { new MuseHeader("Content-Type", "application/x-ndjson; charset=utf-8") },
                linked.Token).ConfigureAwait(false);

            var startPayload = new Dictionary<string, object?>
            {
                ["type"] = "hatch.voice.call.start",
                ["call_id"] = _callId,
                ["device_id"] = _deviceId,
                ["call_media_type"] = "audio",
                ["proactive_greeting_enabled"] = false,
            };
            if (!string.IsNullOrWhiteSpace(_threadId))
            {
                startPayload["thread_id"] = _threadId;
            }

            _admissionSent = true;
            await SendNdjsonAsync(startPayload, linked.Token).ConfigureAwait(false);
            await SendNdjsonAsync(new { type = "hatch.voice.capability.offer", end_call_stop = 1 }, linked.Token).ConfigureAwait(false);

            int status = await _stream.WaitResponseStatusAsync(linked.Token).ConfigureAwait(false);
            if (status == 404)
            {
                throw new MuseRealtimeUnavailableException(status, $"Muse /voice/realtime non activé sur ce compte (HTTP {status}).");
            }
            if (status < 200 || status >= 300)
            {
                throw new IOException($"Muse /voice/realtime refusé (HTTP {status}).");
            }

            Task rxTask = ReceiveLoopAsync(sink, linked.Token);
            Task txTask = SendMicLoopAsync(linked.Token);

            Task first = await Task.WhenAny(rxTask, txTask).ConfigureAwait(false);
            linked.Cancel();
            try { await Task.WhenAll(rxTask, txTask).ConfigureAwait(false); } catch (OperationCanceledException) { }
            if (first.IsFaulted && first.Exception?.InnerException is { } ex and not OperationCanceledException)
            {
                throw ex;
            }
            return string.IsNullOrEmpty(StopReason) ? "ended" : StopReason;
        }
        finally
        {
            _micChannel.Writer.TryComplete();
            sink.Flush();
            SpeechRms?.Invoke(0.0);
            await SendEndCallBestEffortAsync().ConfigureAwait(false);
            if (_stream is not null)
            {
                await _stream.DisposeAsync().ConfigureAwait(false);
                _stream = null;
            }
            StateChanged?.Invoke(MuseCallState.Idle);
        }
    }

    private async Task ReceiveLoopAsync(IMuseAudioSink sink, CancellationToken ct)
    {
        var transcriptBuf = new StringBuilder();
        await foreach (string line in _stream!.ReadLinesAsync(ct).ConfigureAwait(false))
        {
            using JsonDocument doc = JsonDocument.Parse(line);
            JsonElement ev = doc.RootElement;
            string kind = ev.TryGetProperty("type", out JsonElement tEl) ? tEl.GetString() ?? "" : "";

            switch (kind)
            {
                case "hatch.voice.session":
                    _sessionId = ev.TryGetProperty("session_id", out JsonElement sEl) ? sEl.GetString() : null;
                    if (ev.TryGetProperty("thread_id", out JsonElement thEl) && !string.IsNullOrWhiteSpace(thEl.GetString()))
                    {
                        _threadId = thEl.GetString();
                    }
                    _ready = true;
                    _readyTcs.TrySetResult();
                    StateChanged?.Invoke(MuseCallState.Listening);
                    Log?.Invoke($"Muse prêt (session={_sessionId}, thread={_threadId}).");
                    break;

                case "hatch.voice.switch_input_hold":
                    if (ev.TryGetProperty("held", out JsonElement hEl))
                    {
                        _held = hEl.ValueKind == JsonValueKind.True;
                    }
                    break;

                case "hatch.voice.turn_started":
                    _working = true;
                    if (!_speaking) StateChanged?.Invoke(MuseCallState.Working);
                    break;

                case "hatch.voice.turn_settled":
                    _working = false;
                    if (!_speaking) StateChanged?.Invoke(MuseCallState.Listening);
                    break;

                case "response.created":
                    if (ev.TryGetProperty("response", out JsonElement rEl) && rEl.TryGetProperty("id", out JsonElement idEl))
                    {
                        _openResponseId = idEl.GetString();
                    }
                    transcriptBuf.Clear();
                    break;

                case "response.done":
                case "response.completed":
                    _openResponseId = null;
                    _speaking = false;
                    SpeechRms?.Invoke(0.0);
                    StateChanged?.Invoke(_working ? MuseCallState.Working : MuseCallState.Listening);
                    break;

                case "response.output_audio_transcript.delta":
                    if (ev.TryGetProperty("delta", out JsonElement dEl) && dEl.GetString() is { Length: > 0 } delta)
                    {
                        transcriptBuf.Append(delta);
                        TranscriptReceived?.Invoke(transcriptBuf.ToString(), false);
                    }
                    break;

                case "response.output_audio_transcript.done":
                    if (ev.TryGetProperty("transcript", out JsonElement trEl) && trEl.GetString() is { } fullText)
                    {
                        TranscriptReceived?.Invoke(fullText, true);
                    }
                    break;

                case "conversation.item.added":
                    if (ev.TryGetProperty("item", out JsonElement itemEl)
                        && itemEl.TryGetProperty("type", out JsonElement itEl)
                        && string.Equals(itEl.GetString(), "session_control", StringComparison.OrdinalIgnoreCase)
                        && itemEl.TryGetProperty("name", out JsonElement nEl)
                        && string.Equals(nEl.GetString()?.Trim(), "stop", StringComparison.OrdinalIgnoreCase))
                    {
                        StopReason = "remote_stop";
                        return;
                    }
                    break;

                case "error":
                    string? code = ev.TryGetProperty("error", out JsonElement eEl) && eEl.TryGetProperty("code", out JsonElement cEl)
                        ? cEl.GetString() : null;
                    if (!_ready || string.Equals(code, "session_dead", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new IOException($"Erreur vocale Muse ({code ?? "unknown"}).");
                    }
                    break;
            }

            byte[]? pcm = ExtractAudioFromEvent(ev);
            if (pcm is { Length: > 0 } && _ready)
            {
                double rms = ComputeRms(pcm);
                if (rms >= 300.0)
                {
                    if (!_speaking)
                    {
                        _speaking = true;
                        StateChanged?.Invoke(MuseCallState.Speaking);
                    }
                    double durationMs = (pcm.Length / (double)(SampleRate * 2)) * 1000.0;
                    long until = Environment.TickCount64 + (long)Math.Ceiling(durationMs) + 220;
                    Interlocked.Exchange(ref _playingUntilTicks, until);
                }
                SpeechRms?.Invoke(Math.Clamp(rms / 8500.0, 0.0, 1.0));
                sink.WritePcm24k(pcm);
            }
        }
        StopReason = "remote_end";
    }

    private async Task SendMicLoopAsync(CancellationToken ct)
    {
        await _readyTcs.Task.WaitAsync(ct).ConfigureAwait(false);
        byte[] silenceFrame = new byte[FrameBytes];
        long lastSpeechTicks = 0;

        while (!ct.IsCancellationRequested)
        {
            byte[] frame;
            if (_micChannel.Reader.TryRead(out byte[]? micPcm))
            {
                frame = micPcm;
            }
            else
            {
                try
                {
                    using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    waitCts.CancelAfter(40);
                    frame = await _micChannel.Reader.ReadAsync(waitCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    frame = silenceFrame;
                }
                catch (ChannelClosedException)
                {
                    break;
                }
            }

            if (IsInputGated())
            {
                continue;
            }

            double rms = ComputeRms(frame);
            long now = Environment.TickCount64;
            if (rms >= Math.Max(300, _micThreshold))
            {
                lastSpeechTicks = now;
            }
            bool muted = _micThreshold > 0 && rms < _micThreshold && (now - lastSpeechTicks) > 400;
            byte[] payloadPcm = muted ? silenceFrame : frame;

            // Découpe en trames <= 960 échantillons (1920 octets) selon le contrat voice_call.py.
            for (int off = 0; off < payloadPcm.Length; off += FrameBytes)
            {
                int len = Math.Min(FrameBytes, payloadPcm.Length - off);
                string b64 = Convert.ToBase64String(payloadPcm, off, len);
                await SendNdjsonAsync(new
                {
                    type = "input_audio_buffer.append",
                    audio = b64,
                    send_timestamp_ms = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                }, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task SendEndCallBestEffortAsync()
    {
        if (!_admissionSent) return;
        try
        {
            DateTimeOffset ended = DateTimeOffset.UtcNow;
            if (ended <= _startedAt) ended = _startedAt.AddMilliseconds(1);

            var body = new Dictionary<string, object?>
            {
                ["call_id"] = _callId,
                ["call_started_at"] = _startedAt.ToString("yyyy-MM-ddTHH:mm:ss.fffzzz"),
                ["call_ended_at"] = ended.ToString("yyyy-MM-ddTHH:mm:ss.fffzzz"),
            };
            if (!string.IsNullOrWhiteSpace(_threadId))
            {
                body["thread_id"] = _threadId;
            }
            byte[] json = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(body));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            MuseHttpReply reply = await _session.RequestAsync(
                "POST", "/voice/end-call", json,
                MuseServiceType.ServiceDaemon,
                new[] { new MuseHeader("Content-Type", "application/json") },
                timeout.Token).ConfigureAwait(false);
            EndCallAcknowledged = reply.IsSuccess;
        }
        catch
        {
        }
    }

    private Task SendNdjsonAsync(object payload, CancellationToken ct)
    {
        byte[] data = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload) + "\n");
        return _stream!.SendBodyAsync(data, endBody: false, ct);
    }

    private bool IsInputGated() =>
        _held || (_halfDuplex && Environment.TickCount64 < Interlocked.Read(ref _playingUntilTicks));

    internal static byte[]? ExtractAudioFromEvent(JsonElement ev)
    {
        string kind = ev.TryGetProperty("type", out JsonElement tEl) ? tEl.GetString() ?? "" : "";
        string? b64 = null;
        if (kind == "continuous_audio_video.delta")
        {
            if (ev.TryGetProperty("audio_delta", out JsonElement ad) && ad.ValueKind == JsonValueKind.Object
                && ad.TryGetProperty("audio_frames", out JsonElement af) && af.ValueKind == JsonValueKind.String)
            {
                b64 = af.GetString();
            }
        }
        else if (kind is "response.output_audio.delta" or "response.audio.delta")
        {
            if (ev.TryGetProperty("delta", out JsonElement dEl) && dEl.ValueKind == JsonValueKind.String)
            {
                b64 = dEl.GetString();
            }
        }
        if (string.IsNullOrEmpty(b64)) return null;
        try
        {
            byte[] pcm = Convert.FromBase64String(b64);
            return pcm.Length % 2 == 0 ? pcm : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    internal static double ComputeRms(byte[] pcm16)
    {
        int samples = pcm16.Length / 2;
        if (samples <= 0) return 0.0;
        double sum = 0.0;
        for (int i = 0; i + 1 < pcm16.Length; i += 2)
        {
            short s = (short)(pcm16[i] | (pcm16[i + 1] << 8));
            sum += (double)s * s;
        }
        return Math.Sqrt(sum / samples);
    }
}
