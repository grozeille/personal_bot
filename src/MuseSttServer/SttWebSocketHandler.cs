using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace MuseSttServer;

/// <summary>
/// Gère une session WebSocket `/stt` pour un tour vocal de la tablette :
/// - Reçoit les trames PCM16LE 16 kHz mono (80 ms) en binaire
/// - Renvoie des transcriptions partielles live toutes les ~350 ms (`{"type":"partial","text":"..."}`)
/// - Détecte la fin de parole (~950 ms de silence après parole) ou reçoit `{"type":"end"}`
/// - Exécute la passe finale GPU, archive le WAV 24 h si parole réelle, renvoie `{"type":"final","text":"..."}`.
/// </summary>
public static class SttWebSocketHandler
{
    private const int SampleRate = 16000;
    private const int BytesPerSecond = SampleRate * 2;
    private const int MaxTurnBytes = BytesPerSecond * 30;
    private const double PartialIntervalMs = 450.0;
    private const int MinPartialBytes = BytesPerSecond / 2; // 0,5 s

    public static async Task HandleAsync(
        WebSocket ws,
        WhisperCudaEngine engine,
        VoiceArchive24h archive,
        ILogger logger,
        CancellationToken ct,
        Action<bool, string?>? onActivity = null)
    {
        onActivity?.Invoke(true, null);
        using var pcm = new MemoryStream(BytesPerSecond * 8);
        byte[] recvBuf = new byte[16384];
        bool isFollowUp = false;
        double speechRmsThreshold = 320.0;
        double silenceEndMs = 950.0;
        double noSpeechTimeoutMs = 9000.0;

        bool heardSpeech = false;
        int speechConsecutive = 0;
        double peakRms = 0.0;
        DateTime startedUtc = DateTime.UtcNow;
        DateTime lastSpeechUtc = DateTime.UtcNow;
        DateTime lastPartialUtc = DateTime.MinValue;
        int lastPartialBytes = 0;
        string lastPartialText = "";
        string endReason = "client_end";

        using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        sessionCts.CancelAfter(TimeSpan.FromSeconds(35));

        try
        {
            while (ws.State == WebSocketState.Open && !sessionCts.IsCancellationRequested)
            {
                WebSocketReceiveResult res = await ws.ReceiveAsync(recvBuf, sessionCts.Token).ConfigureAwait(false);
                if (res.MessageType == WebSocketMessageType.Close)
                {
                    endReason = "client_close";
                    break;
                }

                if (res.MessageType == WebSocketMessageType.Text)
                {
                    string json = Encoding.UTF8.GetString(recvBuf, 0, res.Count);
                    if (TryParseControlMessage(json, ref isFollowUp, ref speechRmsThreshold, ref silenceEndMs, ref noSpeechTimeoutMs, out bool shouldEnd))
                    {
                        if (shouldEnd)
                        {
                            endReason = "client_end";
                            break;
                        }
                    }
                    continue;
                }

                if (res.MessageType != WebSocketMessageType.Binary || res.Count <= 0)
                {
                    continue;
                }

                byte[] chunk = new byte[res.Count];
                Buffer.BlockCopy(recvBuf, 0, chunk, 0, res.Count);
                if (pcm.Length + chunk.Length <= MaxTurnBytes)
                {
                    pcm.Write(chunk, 0, chunk.Length);
                }

                double rms = WhisperCudaEngine.ComputeRms(chunk);
                if (rms > peakRms) peakRms = rms;
                DateTime now = DateTime.UtcNow;

                int requiredFrames = isFollowUp ? 3 : 2;
                if (rms >= speechRmsThreshold)
                {
                    speechConsecutive++;
                    if (speechConsecutive >= requiredFrames)
                    {
                        heardSpeech = true;
                        lastSpeechUtc = now;
                    }
                }
                else
                {
                    speechConsecutive = 0;
                }

                // Détection de fin de parole rapide (~950 ms après la dernière syllabe)
                if (heardSpeech && (now - lastSpeechUtc).TotalMilliseconds >= silenceEndMs)
                {
                    endReason = "silence_end";
                    break;
                }
                if (!heardSpeech && (now - startedUtc).TotalMilliseconds >= noSpeechTimeoutMs)
                {
                    endReason = "no_speech_timeout";
                    break;
                }
                if (pcm.Length >= MaxTurnBytes)
                {
                    endReason = "max_duration";
                    break;
                }

                // Transcript partiel temps réel façon Nest Hub toutes les ~350 ms
                if (heardSpeech
                    && pcm.Length >= MinPartialBytes
                    && (pcm.Length - lastPartialBytes) >= BytesPerSecond / 4
                    && (now - lastPartialUtc).TotalMilliseconds >= PartialIntervalMs)
                {
                    lastPartialUtc = now;
                    lastPartialBytes = (int)pcm.Length;
                    byte[] snapshot = pcm.ToArray();
                    SttTranscriptionResult partial = await engine.TranscribePcm16Async(snapshot, isFinal: false, sessionCts.Token).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(partial.Text) && !string.Equals(partial.Text, lastPartialText, StringComparison.Ordinal))
                    {
                        lastPartialText = partial.Text;
                        await SendJsonAsync(ws, new
                        {
                            type = "partial",
                            text = partial.Text,
                            ms = partial.ElapsedMs,
                        }, sessionCts.Token).ConfigureAwait(false);
                    }
                }
            }

            // Passe finale propre
            byte[] fullAudio = pcm.ToArray();
            string finalText = "";
            long finalMs = 0;
            double durSec = fullAudio.Length / (double)BytesPerSecond;

            if (heardSpeech && fullAudio.Length >= BytesPerSecond / 3)
            {
                SttTranscriptionResult finalRes = await engine.TranscribePcm16Async(fullAudio, isFinal: true, sessionCts.Token).ConfigureAwait(false);
                finalText = finalRes.Text;
                finalMs = finalRes.ElapsedMs;
                durSec = finalRes.DurationSec;

                if (!string.IsNullOrWhiteSpace(finalText))
                {
                    string saved = archive.SaveUtterance(fullAudio, finalText, peakRms, finalMs, source: "ws-stt");
                    onActivity?.Invoke(false, finalText);
                    logger.LogInformation("STT final ({Reason}, {Dur:F1}s, rms={Rms:F0}, {Ms}ms) -> \"{Text}\" [{File}]",
                        endReason, durSec, peakRms, finalMs, finalText, Path.GetFileName(saved));
                }
                else
                {
                    onActivity?.Invoke(false, null);
                    logger.LogInformation("STT discarded ({Reason}, {Dur:F1}s, rms={Rms:F0}, {Ms}ms) -> empty/hallucination",
                        endReason, durSec, peakRms, finalMs);
                }
            }
            else
            {
                onActivity?.Invoke(false, null);
                logger.LogInformation("STT no speech ({Reason}, {Dur:F1}s, peakRms={Rms:F0})", endReason, durSec, peakRms);
            }

            if (ws.State == WebSocketState.Open)
            {
                await SendJsonAsync(ws, new
                {
                    type = "final",
                    text = finalText,
                    ms = finalMs,
                    duration_sec = Math.Round(durSec, 2),
                    reason = endReason,
                }, CancellationToken.None).ConfigureAwait(false);

                try
                {
                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (WebSocketException ex)
        {
            logger.LogDebug("STT WebSocket closed: {Msg}", ex.Message);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "STT WebSocket error");
        }
        finally
        {
            onActivity?.Invoke(false, null);
        }
    }

    private static bool TryParseControlMessage(
        string json,
        ref bool isFollowUp,
        ref double speechRmsThreshold,
        ref double silenceEndMs,
        ref double noSpeechTimeoutMs,
        out bool shouldEnd)
    {
        shouldEnd = false;
        try
        {
            using var doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            string? type = root.TryGetProperty("type", out JsonElement t) ? t.GetString() : null;
            if (string.Equals(type, "end", StringComparison.OrdinalIgnoreCase))
            {
                shouldEnd = true;
                return true;
            }
            if (string.Equals(type, "start", StringComparison.OrdinalIgnoreCase))
            {
                if (root.TryGetProperty("is_follow_up", out JsonElement fu) && fu.ValueKind is JsonValueKind.True or JsonValueKind.False)
                {
                    isFollowUp = fu.GetBoolean();
                    speechRmsThreshold = isFollowUp ? 480.0 : 320.0;
                }
                if (root.TryGetProperty("speech_rms_threshold", out JsonElement rmsEl) && rmsEl.TryGetDouble(out double r) && r >= 50)
                {
                    speechRmsThreshold = r;
                }
                if (root.TryGetProperty("silence_end_ms", out JsonElement silEl) && silEl.TryGetDouble(out double s) && s is >= 350 and <= 4000)
                {
                    silenceEndMs = s;
                }
                if (root.TryGetProperty("no_speech_timeout_ms", out JsonElement nsEl) && nsEl.TryGetDouble(out double ns) && ns is >= 2000 and <= 25000)
                {
                    noSpeechTimeoutMs = ns;
                }
                return true;
            }
        }
        catch
        {
        }
        return false;
    }

    private static Task SendJsonAsync(WebSocket ws, object payload, CancellationToken ct)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        return ws.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, ct);
    }
}
