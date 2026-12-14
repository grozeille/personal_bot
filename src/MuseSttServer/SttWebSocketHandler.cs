using System.Globalization;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MuseSttServer;

/// <summary>
/// Validation souple et nettoyage du préfixe wake word (« Hey Patate ») sur les transcripts Whisper FR.
/// </summary>
public static class WakePhraseMatcher
{
    private static readonly Regex LeadingWakeRegex = new(
        @"^\s*(?:(?:hey|he|eh|et|a|ah|oh|ok|okay|salut|coucou|dis|dites|est|elle|il|alors|bon|ben)\s*[,!\.\-:\s]*)*\b(?:patat\w*|potat\w*|batat\w*|padat\w*)\b[\s,!\.\-:\?]*",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Retourne true si le texte contient une variante phonétique crédible de « patate »
    /// (ex. "Hey patate", "Hé patate !", "Eh patates", "Hey potato", "batate").
    /// </summary>
    public static bool MatchesPatate(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        string norm = NormalizeAsciiLower(text);
        if (norm.Contains("patat") || norm.Contains("potat") || norm.Contains("batat") || norm.Contains("padat"))
        {
            return true;
        }
        // Tolérance 1 faute sur un mot de 5..8 lettres (ex. "patat" / "pataf" / "patat")
        foreach (string tok in norm.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (tok.Length is >= 5 and <= 8 && Levenshtein(tok, "patate") <= 1)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Retire un éventuel préfixe « Hey Patate, » en début de phrase pour n'envoyer que la vraie question à Muse.
    /// </summary>
    public static string StripWakePrefix(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        string cleaned = text.Trim();
        // On applique la regex sur une version sans accents alignée index-par-index via FormD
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
            UnicodeCategory cat = CharUnicodeInfo.GetUnicodeCategory(c);
            if (cat == UnicodeCategory.NonSpacingMark) continue;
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
/// Gère une session WebSocket `/stt` pour un tour vocal de la tablette :
/// - Reçoit les trames PCM16LE 16 kHz mono (80 ms) en binaire
/// - Optionnellement (`verify_wake: true` + `wake_prefix_bytes`) vérifie en ~200 ms que le pré-buffer
///   contient bien « Hey Patate » : renvoie `wake_rejected` (fermeture immédiate) ou `wake_confirmed`
///   puis poursuit la transcription sans coupure audio (avec pause ou enchaînée)
/// - Renvoie des transcriptions partielles live (`{"type":"partial","text":"..."}`)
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
    // Marge de 320 ms après le trigger openWakeWord pour capturer la fin de « -tate » avant la vérif Whisper
    private const int WakeTailBytes = (BytesPerSecond * 32) / 100;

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
        bool verifyWake = false;
        int wakePrefixBytes = 0;
        bool wakeChecked = false;
        bool wakeRejected = false;
        int speechStartOffset = 0;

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
                    if (TryParseControlMessage(
                        json,
                        ref isFollowUp,
                        ref verifyWake,
                        ref wakePrefixBytes,
                        ref speechRmsThreshold,
                        ref silenceEndMs,
                        ref noSpeechTimeoutMs,
                        out bool shouldEnd))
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

                DateTime now = DateTime.UtcNow;

                // Phase 1 (optionnelle) : vérification immédiate du pré-buffer « Hey Patate » + 320 ms de queue live
                if (verifyWake && !wakeChecked)
                {
                    int basePrefix = wakePrefixBytes > 0 ? wakePrefixBytes : BytesPerSecond * 2;
                    int targetBytes = basePrefix + WakeTailBytes;
                    bool enoughForCheck = pcm.Length >= targetBytes
                        || (pcm.Length >= basePrefix && (now - startedUtc).TotalMilliseconds >= 650.0);
                    if (!enoughForCheck)
                    {
                        continue;
                    }

                    wakeChecked = true;
                    int checkLen = (int)Math.Min(pcm.Length, targetBytes);
                    byte[] wakeSlice = new byte[checkLen];
                    Buffer.BlockCopy(pcm.GetBuffer(), 0, wakeSlice, 0, checkLen);
                    double wakeRms = WhisperCudaEngine.ComputeRms(wakeSlice);

                    SttTranscriptionResult wakeRes = await engine.TranscribeWakePcm16Async(wakeSlice, sessionCts.Token).ConfigureAwait(false);
                    bool ok = WakePhraseMatcher.MatchesPatate(wakeRes.Text);
                    string savedWake = archive.SaveWakeAttempt(wakeSlice, wakeRes.Text, ok, wakeRms, wakeRes.ElapsedMs);

                    if (!ok)
                    {
                        wakeRejected = true;
                        endReason = "wake_rejected";
                        logger.LogInformation("STT wake_rejected ({Ms}ms, rms={Rms:F0}) -> \"{Text}\" [{File}]",
                            wakeRes.ElapsedMs, wakeRms, wakeRes.Text, Path.GetFileName(savedWake));
                        if (ws.State == WebSocketState.Open)
                        {
                            await SendJsonAsync(ws, new
                            {
                                type = "wake_rejected",
                                text = wakeRes.Text,
                                ms = wakeRes.ElapsedMs,
                            }, sessionCts.Token).ConfigureAwait(false);
                        }
                        break;
                    }

                    logger.LogInformation("STT wake_confirmed ({Ms}ms, rms={Rms:F0}) -> \"{Text}\" [{File}]",
                        wakeRes.ElapsedMs, wakeRms, wakeRes.Text, Path.GetFileName(savedWake));
                    if (ws.State == WebSocketState.Open)
                    {
                        await SendJsonAsync(ws, new
                        {
                            type = "wake_confirmed",
                            text = wakeRes.Text,
                            ms = wakeRes.ElapsedMs,
                        }, sessionCts.Token).ConfigureAwait(false);
                    }

                    // On démarre la détection de la vraie question APRES le pré-buffer du wake word
                    // tout en gardant intactes les trames live déjà arrivées pendant la vérif (~200 ms).
                    speechStartOffset = checkLen;
                    startedUtc = DateTime.UtcNow;
                    lastSpeechUtc = startedUtc;
                    heardSpeech = false;
                    speechConsecutive = 0;
                    peakRms = 0.0;
                    lastPartialBytes = speechStartOffset;

                    // Si l'utilisateur a enchaîné sa phrase sans pause juste après "Hey Patate",
                    // on analyse tout de suite l'excédent déjà bufferisé après checkLen.
                    int trailingBytes = (int)pcm.Length - speechStartOffset;
                    if (trailingBytes >= 2560)
                    {
                        byte[] trailing = new byte[trailingBytes];
                        Buffer.BlockCopy(pcm.GetBuffer(), speechStartOffset, trailing, 0, trailingBytes);
                        double tRms = WhisperCudaEngine.ComputeRms(trailing);
                        if (tRms > peakRms) peakRms = tRms;
                        if (tRms >= speechRmsThreshold)
                        {
                            heardSpeech = true;
                            speechConsecutive = 2;
                            lastSpeechUtc = DateTime.UtcNow;
                        }
                    }
                    continue;
                }

                double rms = WhisperCudaEngine.ComputeRms(chunk);
                if (rms > peakRms) peakRms = rms;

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

                // Transcript partiel temps réel façon Nest Hub toutes les ~450 ms
                int spokenBytes = (int)pcm.Length - speechStartOffset;
                if (heardSpeech
                    && spokenBytes >= MinPartialBytes
                    && ((int)pcm.Length - lastPartialBytes) >= BytesPerSecond / 4
                    && (now - lastPartialUtc).TotalMilliseconds >= PartialIntervalMs)
                {
                    lastPartialUtc = now;
                    lastPartialBytes = (int)pcm.Length;
                    byte[] snapshot = SliceUtteranceAudio(pcm, speechStartOffset, includeOverlap: verifyWake);
                    SttTranscriptionResult partial = await engine.TranscribePcm16Async(snapshot, isFinal: false, sessionCts.Token).ConfigureAwait(false);
                    string cleanedPartial = verifyWake ? WakePhraseMatcher.StripWakePrefix(partial.Text) : partial.Text;
                    if (!string.IsNullOrWhiteSpace(cleanedPartial) && !string.Equals(cleanedPartial, lastPartialText, StringComparison.Ordinal))
                    {
                        lastPartialText = cleanedPartial;
                        await SendJsonAsync(ws, new
                        {
                            type = "partial",
                            text = cleanedPartial,
                            ms = partial.ElapsedMs,
                        }, sessionCts.Token).ConfigureAwait(false);
                    }
                }
            }

            // Si le client a fermé avant même d'atteindre wakePrefixBytes en mode verifyWake, on vérifie maintenant
            if (verifyWake && !wakeChecked && pcm.Length >= BytesPerSecond / 2)
            {
                wakeChecked = true;
                byte[] wakeSlice = pcm.ToArray();
                SttTranscriptionResult wakeRes = await engine.TranscribePcm16Async(wakeSlice, isFinal: false, sessionCts.Token).ConfigureAwait(false);
                if (!WakePhraseMatcher.MatchesPatate(wakeRes.Text))
                {
                    wakeRejected = true;
                    endReason = "wake_rejected";
                    logger.LogInformation("STT wake_rejected (short, {Ms}ms) -> \"{Text}\"", wakeRes.ElapsedMs, wakeRes.Text);
                }
            }

            // Passe finale propre (sautée si wake_rejected)
            byte[] fullAudio = wakeRejected
                ? Array.Empty<byte>()
                : SliceUtteranceAudio(pcm, speechStartOffset, includeOverlap: verifyWake);
            string finalText = "";
            long finalMs = 0;
            double durSec = fullAudio.Length / (double)BytesPerSecond;

            if (!wakeRejected && heardSpeech && fullAudio.Length >= BytesPerSecond / 3)
            {
                SttTranscriptionResult finalRes = await engine.TranscribePcm16Async(fullAudio, isFinal: true, sessionCts.Token).ConfigureAwait(false);
                finalText = verifyWake ? WakePhraseMatcher.StripWakePrefix(finalRes.Text) : finalRes.Text;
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
            else if (!wakeRejected)
            {
                onActivity?.Invoke(false, null);
                logger.LogInformation("STT no speech ({Reason}, {Dur:F1}s, peakRms={Rms:F0})", endReason, durSec, peakRms);
            }
            else
            {
                onActivity?.Invoke(false, null);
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

    private static byte[] SliceUtteranceAudio(MemoryStream pcm, int speechStartOffset, bool includeOverlap)
    {
        int total = (int)pcm.Length;
        if (total <= 0) return Array.Empty<byte>();
        if (speechStartOffset <= 0) return pcm.ToArray();
        // Petite marge de 0,30 s avant la fin du pré-buffer si l'utilisateur a enchaîné sans pause
        int overlap = includeOverlap ? (BytesPerSecond * 3) / 10 : 0;
        int start = Math.Max(0, speechStartOffset - overlap) & ~1;
        if (start >= total) return Array.Empty<byte>();
        byte[] slice = new byte[total - start];
        Buffer.BlockCopy(pcm.GetBuffer(), start, slice, 0, slice.Length);
        return slice;
    }

    private static bool TryParseControlMessage(
        string json,
        ref bool isFollowUp,
        ref bool verifyWake,
        ref int wakePrefixBytes,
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
                if (root.TryGetProperty("verify_wake", out JsonElement vw) && vw.ValueKind is JsonValueKind.True or JsonValueKind.False)
                {
                    verifyWake = vw.GetBoolean();
                }
                if (root.TryGetProperty("wake_prefix_bytes", out JsonElement wb) && wb.TryGetInt32(out int wBytes) && wBytes >= 0)
                {
                    wakePrefixBytes = Math.Min(wBytes, BytesPerSecond * 5);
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
