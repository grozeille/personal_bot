using System.Text;
using System.Text.Json;
using MuseTablet.Protocol;
using NAudio.Wave;

namespace MuseTablet.Muse;

internal sealed record MuseVoiceNoteReply(string MessageId, string Text, byte[]? Mp3Audio);

/// <summary>
/// Client vocal natif Meta Muse conforme à musegadget/link_client.py + muse_turn.py :
/// - Envoie une note vocale WAV 24 kHz via POST /chat/stream (output_modality="voice", device="mcu-wearable")
/// - Suit les événements temps réel sur POST /chat/subscribe (sous-titres en direct + statut agent)
/// - Récupère la vraie voix TTS officielle de ta Muse via GET /api/voice/tts-stream?message_id=... (repli /voice/tts-stream)
/// Fonctionne sur tous les comptes Muse, même quand /voice/realtime renvoie HTTP 404 (Issue #310).
/// </summary>
internal sealed class MuseVoiceNoteClient
{
    public const int MaxVoiceBytes = 2 * 1024 * 1024;
    public const float DefaultPitchFactor = 1.28f; // ~+4,3 demi-tons en WSOLA temporel pur (pitch du WAV 07, naturel sans effet robot)
    public const float DefaultRobotMix = 0.0f;     // Effet robot désactivé par défaut (ajustable via --robot 0..1)
    private static readonly string[] TerminalStatuses = { "completed", "failed", "errored", "cancelled", "canceled" };

    /// <summary>Facteur de transposition de hauteur (1.0 = normal, 1.15 = plus aigu naturel type Patate, plage 0.5..2.0).</summary>
    public float PitchFactor { get; set; } = DefaultPitchFactor;

    /// <summary>Dosage de l'effet petit robot (0.0 = aucun, 0.24 = léger timbre robot mignon, 1.0 = fort).</summary>
    public float RobotMix { get; set; } = DefaultRobotMix;

    /// <summary>Fréquence porteuse du vocoder à canaux « Petit ordi » en Hz (0 = désactivé, 165 = Mi3).</summary>
    public float VocoderFreqHz { get; set; } = 0.0f;

    public event Action<MuseCallState>? StateChanged;
    public event Action<string, bool>? TranscriptReceived;
    public event Action<string>? ActivityChanged;
    public event Action<double>? SpeechRms;

    /// <summary>Encapsule du PCM16LE mono dans un conteneur WAV standard (44 octets d'en-tête).</summary>
    public static byte[] BuildWavPcm16Mono(ReadOnlySpan<byte> pcm16, int sampleRate = MuseVoiceCall.SampleRate)
    {
        int maxPcmBytes = MaxVoiceBytes - 44;
        int len = Math.Min(pcm16.Length, maxPcmBytes);
        len -= len % 2;

        byte[] wav = new byte[44 + len];
        using var ms = new MemoryStream(wav, writable: true);
        using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);

        bw.Write("RIFF"u8);
        bw.Write(36 + len);
        bw.Write("WAVE"u8);
        bw.Write("fmt "u8);
        bw.Write(16);                     // PCM chunk size
        bw.Write((short)1);               // PCM format
        bw.Write((short)1);               // Mono
        bw.Write(sampleRate);             // Sample rate
        bw.Write(sampleRate * 2);         // Byte rate
        bw.Write((short)2);               // Block align
        bw.Write((short)16);              // Bits per sample
        bw.Write("data"u8);
        bw.Write(len);
        pcm16[..len].CopyTo(wav.AsSpan(44, len));
        return wav;
    }

    /// <summary>
    /// Nettoie et normalise la voix captée sur le micro tablette avant envoi à Whisper/Muse :
    /// filtre passe-haut 100 Hz (supprime les bruits sourds de table) + normalisation douce (max 6x, crête ~-4 dB).
    /// </summary>
    internal static byte[] NormalizeVoicePcm16(byte[] pcm16, int sampleRate = OpenWakeWordEngine.SampleRate)
    {
        int n = pcm16.Length / 2;
        if (n == 0) return Array.Empty<byte>();

        // Filtre passe-haut 1er ordre (~100 Hz)
        float rc = 1.0f / (2.0f * MathF.PI * 100.0f);
        float dt = 1.0f / sampleRate;
        float alpha = rc / (rc + dt);

        var filtered = new float[n];
        float prevIn = 0f, prevOut = 0f;
        float peak = 0f;
        for (int i = 0; i < n; i++)
        {
            short s = (short)(pcm16[i * 2] | (pcm16[i * 2 + 1] << 8));
            float x = s;
            float y = alpha * (prevOut + x - prevIn);
            prevIn = x;
            prevOut = y;
            filtered[i] = y;
            float ay = MathF.Abs(y);
            if (ay > peak) peak = ay;
        }

        // Ne jamais amplifier le silence pur (seuil de crête minimal 400)
        float gain = peak > 400f ? Math.Clamp(20000f / peak, 1.0f, 6.0f) : 1.0f;
        byte[] output = new byte[n * 2];
        for (int i = 0; i < n; i++)
        {
            int val = Math.Clamp((int)MathF.Round(filtered[i] * gain), -32768, 32767);
            output[i * 2] = (byte)(val & 0xFF);
            output[i * 2 + 1] = (byte)((val >> 8) & 0xFF);
        }
        return output;
    }

    public async Task<MuseVoiceNoteReply> SendVoiceAndPlayReplyAsync(
        IMuseNoiseSession session,
        string deviceId,
        ReadOnlyMemory<byte> pcm24k,
        IMuseAudioSink? speaker,
        string? sessionId = null,
        CancellationToken ct = default)
    {
        byte[] wavBytes = BuildWavPcm16Mono(pcm24k.Span, MuseVoiceCall.SampleRate);
        MuseVoiceNoteReply reply = await SendVoiceAndWaitReplyAsync(session, deviceId, wavBytes, sessionId, ct).ConfigureAwait(false);

        if (reply.Mp3Audio is { Length: > 0 } && speaker is not null)
        {
            StateChanged?.Invoke(MuseCallState.Speaking);
            try
            {
                await PlayMp3Async(reply.Mp3Audio, speaker, ct).ConfigureAwait(false);
            }
            finally
            {
                SpeechRms?.Invoke(0.0);
            }
        }

        return reply;
    }

    public async Task<MuseVoiceNoteReply> SendVoiceAndWaitReplyAsync(
        IMuseNoiseSession session,
        string deviceId,
        byte[] wavBytes,
        string? sessionId = null,
        CancellationToken ct = default)
    {
        StateChanged?.Invoke(MuseCallState.Working);

        // 1. S'abonner au flux NDJSON /chat/subscribe AVANT d'envoyer la note vocale.
        byte[] subBody = string.IsNullOrWhiteSpace(sessionId)
            ? Encoding.UTF8.GetBytes("{}")
            : JsonSerializer.SerializeToUtf8Bytes(new { session_id = sessionId });

        await using IMuseStream subStream = await session.StartHttpStreamAsync(
            "POST",
            "/chat/subscribe",
            subBody,
            MuseServiceType.ServiceDaemon,
            new[]
            {
                new MuseHeader("Content-Type", "application/json"),
                new MuseHeader("Accept", "application/x-ndjson"),
            },
            ct).ConfigureAwait(false);

        int subStatus = await subStream.WaitResponseStatusAsync(ct).ConfigureAwait(false);
        if (subStatus < 200 || subStatus >= 300)
        {
            throw new IOException($"Muse /chat/subscribe refusé (HTTP {subStatus}).");
        }

        // 2. Envoyer la note vocale WAV à POST /chat/stream avec output_modality="voice".
        var payload = new Dictionary<string, object?>
        {
            ["message"] = "",
            ["device_id"] = deviceId,
            ["output_modality"] = "voice",
            ["device"] = "mcu-wearable",
            ["items"] = new object[]
            {
                new
                {
                    type = "file",
                    mime_type = "audio/wav",
                    filename = "voice_note.wav",
                    data_base64 = Convert.ToBase64String(wavBytes),
                },
            },
        };
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            payload["session_id"] = sessionId;
        }

        MuseHttpReply ackReply = await session.RequestAsync(
            "POST",
            "/chat/stream",
            JsonSerializer.SerializeToUtf8Bytes(payload),
            MuseServiceType.ServiceDaemon,
            new[] { new MuseHeader("Content-Type", "application/json") },
            ct).ConfigureAwait(false);

        if (!ackReply.IsSuccess)
        {
            throw new IOException($"Muse /chat/stream refusé (HTTP {ackReply.Status}).");
        }

        var (userIds, ackSessionId) = ParseAck(ackReply.BodyText);
        string? effectiveSessionId = sessionId ?? ackSessionId;

        // 3. Lire les événements NDJSON jusqu'à la réponse finale de l'assistant.
        var (replyMessageId, replyText) = await ReadTurnReplyAsync(subStream, userIds, effectiveSessionId, ct).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(replyText))
        {
            TranscriptReceived?.Invoke(replyText, true);
        }

        // 4. Télécharger le flux TTS officiel (MP3) pour ce message_id.
        byte[]? mp3Bytes = null;
        if (!string.IsNullOrWhiteSpace(replyMessageId))
        {
            mp3Bytes = await FetchTtsMp3Async(session, replyMessageId, ct).ConfigureAwait(false);
        }

        return new MuseVoiceNoteReply(replyMessageId, replyText, mp3Bytes);
    }

    public async Task<byte[]?> FetchTtsMp3Async(IMuseNoiseSession session, string messageId, CancellationToken ct = default)
    {
        string encoded = Uri.EscapeDataString(messageId);
        string[] prefixes = { "/api/voice/tts-stream", "/voice/tts-stream" };
        foreach (string prefix in prefixes)
        {
            MuseHttpReply reply = await session.RequestAsync(
                "GET",
                $"{prefix}?message_id={encoded}",
                body: null,
                service: MuseServiceType.ServiceDaemon,
                headers: new[] { new MuseHeader("Accept", "audio/mpeg") },
                ct: ct).ConfigureAwait(false);

            if (reply.Status == 404 && prefix == "/api/voice/tts-stream")
            {
                continue;
            }
            if (reply.IsSuccess && reply.Body.Length > 0)
            {
                return reply.Body;
            }
            return null;
        }
        return null;
    }

    public async Task PlayMp3Async(byte[] mp3Bytes, IMuseAudioSink speaker, CancellationToken ct)
    {
        byte[] pcm24k = DecodeMp3ToPcm24kMono(mp3Bytes, PitchFactor, RobotMix, VocoderFreqHz);
        if (pcm24k.Length == 0) return;

        // Pré-calcul de l'enveloppe RMS par tranches de 40 ms.
        int frameBytes = MuseVoiceCall.FrameBytes;
        int frameCount = Math.Max(1, (pcm24k.Length + frameBytes - 1) / frameBytes);
        double[] rmsEnvelope = new double[frameCount];
        for (int i = 0; i < frameCount; i++)
        {
            int offset = i * frameBytes;
            int len = Math.Min(frameBytes, pcm24k.Length - offset);
            rmsEnvelope[i] = ComputeNormalizedRms(pcm24k.AsSpan(offset, len));
        }

        // Envoi en un seul bloc au BufferedWaveProvider (zéro sous-alimentation / zéro saccade sur Windows 15,6 ms).
        speaker.WritePcm24k(pcm24k);

        double totalMs = (pcm24k.Length / 2.0) * 1000.0 / MuseVoiceCall.SampleRate;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            while (sw.Elapsed.TotalMilliseconds < totalMs)
            {
                ct.ThrowIfCancellationRequested();
                int idx = Math.Clamp((int)(sw.Elapsed.TotalMilliseconds / 40.0), 0, frameCount - 1);
                SpeechRms?.Invoke(rmsEnvelope[idx]);
                await Task.Delay(33, ct).ConfigureAwait(false);
            }
            await Task.Delay(120, ct).ConfigureAwait(false);
        }
        finally
        {
            SpeechRms?.Invoke(0.0);
        }
    }

    internal static byte[] DecodeMp3ToPcm24kMono(byte[] mp3Bytes, float pitchFactor = 1.0f, float robotMix = 0.0f, float vocoderFreqHz = 0.0f)
    {
        var targetFormat = new WaveFormat(MuseVoiceCall.SampleRate, 16, 1);
        byte[] pcm;
        try
        {
            using var ms = new MemoryStream(mp3Bytes);
            using var reader = new Mp3FileReader(ms);
            pcm = ResampleToPcm(reader, targetFormat);
        }
        catch
        {
            using var ms = new MemoryStream(mp3Bytes);
            using var reader = new StreamMediaFoundationReader(ms);
            pcm = ResampleToPcm(reader, targetFormat);
        }
        if (vocoderFreqHz >= 40.0f)
        {
            return ApplyChannelVocoderPcm16(pcm, MuseVoiceCall.SampleRate, f0: vocoderFreqHz);
        }
        byte[] pitched = ApplyPitchShiftPcm16(pcm, MuseVoiceCall.SampleRate, pitchFactor);
        return ApplySubtleRobotTimbrePcm16(pitched, MuseVoiceCall.SampleRate, robotMix);
    }

    /// <summary>
    /// Vocoder à canaux harmonique (« Petit ordi », style voicechanger.io/computer) :
    /// porteuse dent-de-scie passe-bas à <paramref name="f0"/> Hz (ex. 165 Hz = Mi3),
    /// banc logarithmique de filtres passe-bande biquad, suiveur d'enveloppe lissé,
    /// léger renfort des sifflantes et limiteur doux tanh.
    /// </summary>
    internal static byte[] ApplyChannelVocoderPcm16(
        byte[] pcm16,
        int sampleRate,
        float f0 = 165.0f,
        int bands = 24,
        float q = 5.0f,
        float sibilance = 0.10f,
        float dry = 0.0f)
    {
        int n = pcm16.Length / 2;
        if (n < 128 || f0 < 40.0f || bands < 1)
        {
            return pcm16;
        }

        float[] src = new float[n];
        for (int i = 0; i < n; i++)
        {
            short raw = (short)(pcm16[i * 2] | (pcm16[i * 2 + 1] << 8));
            src[i] = raw * (1.0f / 32768.0f);
        }

        // 1. Porteuse dent-de-scie filtrée passe-bas (~5,2 kHz)
        float[] carrier = new float[n];
        float lp = 0f;
        float lpAlpha = 1.0f - MathF.Exp(-2.0f * MathF.PI * 5200.0f / sampleRate);
        double invSr = 1.0 / sampleRate;
        for (int i = 0; i < n; i++)
        {
            double ph = (i * invSr * f0) % 1.0;
            float saw = (float)(2.0 * ph - 1.0);
            lp += lpAlpha * (saw - lp);
            carrier[i] = lp;
        }

        // 2. Passe-haut léger pour préserver la clarté des sifflantes
        float[]? hpSig = null;
        if (sibilance > 0.001f)
        {
            hpSig = new float[n];
            float prevX = 0f, prevY = 0f;
            const float a = 0.85f;
            for (int i = 0; i < n; i++)
            {
                float y = a * (prevY + src[i] - prevX);
                prevX = src[i];
                prevY = y;
                hpSig[i] = y;
            }
        }

        // 3. Banc de canaux logarithmiques (modulateur -> enveloppe -> porteuse filtrée)
        float[] outBuf = new float[n];
        double fMin = 105.0;
        double fMax = Math.Min(7200.0, sampleRate * 0.42);
        float atk = MathF.Exp(-1.0f / (sampleRate * 0.006f));
        float rel = MathF.Exp(-1.0f / (sampleRate * 0.035f));

        for (int b = 0; b < bands; b++)
        {
            double frac = bands == 1 ? 0.5 : (double)b / (bands - 1);
            double fc = fMin * Math.Pow(fMax / fMin, frac);
            double w0 = 2.0 * Math.PI * fc / sampleRate;
            double alpha = Math.Sin(w0) / (2.0 * q);
            double cosw0 = Math.Cos(w0);
            double a0 = 1.0 + alpha;
            float b0 = (float)(alpha / a0);
            float b2 = (float)(-alpha / a0);
            float a1 = (float)((-2.0 * cosw0) / a0);
            float a2 = (float)((1.0 - alpha) / a0);
            float gain = 1.0f + 0.55f * (float)frac;

            float mx1 = 0f, mx2 = 0f, my1 = 0f, my2 = 0f;
            float cx1 = 0f, cx2 = 0f, cy1 = 0f, cy2 = 0f;
            float env = 0f;

            for (int i = 0; i < n; i++)
            {
                float x = src[i];
                float mod = b0 * x + b2 * mx2 - a1 * my1 - a2 * my2;
                mx2 = mx1; mx1 = x; my2 = my1; my1 = mod;

                float absM = MathF.Abs(mod);
                env = absM > env ? (atk * env + (1f - atk) * absM) : (rel * env + (1f - rel) * absM);

                float cx = carrier[i];
                float car = b0 * cx + b2 * cx2 - a1 * cy1 - a2 * cy2;
                cx2 = cx1; cx1 = cx; cy2 = cy1; cy1 = car;

                outBuf[i] += car * env * gain;
            }
        }

        // Normalisation RMS au niveau d'origine + mix sifflantes/dry + limiteur doux tanh
        double sumIn = 0.0, sumOut = 0.0;
        for (int i = 0; i < n; i++)
        {
            sumIn += src[i] * (double)src[i];
            sumOut += outBuf[i] * (double)outBuf[i];
        }
        double rmsIn = Math.Sqrt(sumIn / n) + 1e-6;
        double rmsOut = Math.Sqrt(sumOut / n) + 1e-6;
        float normGain = (float)((rmsIn / rmsOut) * 1.15);
        float dryMix = Math.Clamp(dry, 0f, 1f);

        byte[] output = new byte[n * 2];
        for (int i = 0; i < n; i++)
        {
            float wet = outBuf[i] * normGain;
            float sibSample = hpSig is not null ? sibilance * hpSig[i] : 0f;
            float mixed = (1f - dryMix) * wet + dryMix * src[i] + sibSample;
            float y = MathF.Tanh(mixed * 1.15f) * 0.92f;
            short s = (short)Math.Round(Math.Clamp(y, -1f, 1f) * 32767f);
            output[i * 2] = (byte)(s & 0xFF);
            output[i * 2 + 1] = (byte)((s >> 8) & 0xFF);
        }
        return output;
    }

    /// <summary>
    /// Ajoute un timbre « petit robot compagnon » net mais 100 % intelligible :
    /// mixe en parallèle la voix claire (dry) avec une vraie modulation en anneau 85 Hz
    /// et un résonateur métallique en peigne court (5,2 ms, Q élevé), sans artefact STFT.
    /// </summary>
    internal static byte[] ApplySubtleRobotTimbrePcm16(byte[] pcm16, int sampleRate, float mix)
    {
        float wet = Math.Clamp(mix, 0.0f, 1.0f);
        int n = pcm16.Length / 2;
        if (n < 128 || wet < 0.01f)
        {
            return pcm16;
        }

        // Résonateur métallique court (~5,2 ms -> fondamentale 192 Hz, Q élevé)
        int delay = Math.Max(16, (int)Math.Round(sampleRate * 0.00520));
        float[] combBuf = new float[delay];
        int pos = 0;
        const float fb = 0.78f;

        // Vraie modulation en anneau (bandes latérales f ± 85 Hz -> signature robot immédiatement audible)
        double carrierStep = 2.0 * Math.PI * 85.0 / sampleRate;
        double carrierPhase = 0.0;

        float dryGain = 1.0f - wet * 0.55f;
        float wetGain = wet * 1.20f;

        byte[] output = new byte[n * 2];
        for (int i = 0; i < n; i++)
        {
            short raw = (short)(pcm16[i * 2] | (pcm16[i * 2 + 1] << 8));
            float x = raw * (1.0f / 32768.0f);

            float delayed = combBuf[pos];
            float combState = x + delayed * fb;
            combBuf[pos] = combState;
            if (++pos >= delay) pos = 0;
            float combOut = delayed * 0.36f;

            float ringMod = x * (float)Math.Sin(carrierPhase);
            carrierPhase += carrierStep;

            float robot = 0.58f * ringMod + 0.42f * combOut;
            // Limiteur doux tanh pour éviter tout écrêtage dur
            float y = MathF.Tanh(dryGain * x + wetGain * robot);

            short s = (short)Math.Round(Math.Clamp(y, -1.0f, 1.0f) * 32767.0f);
            output[i * 2] = (byte)(s & 0xFF);
            output[i * 2 + 1] = (byte)((s >> 8) & 0xFF);
        }
        return output;
    }

    /// <summary>
    /// Transposition de hauteur dans le domaine temporel par WSOLA (Waveform Similarity Overlap-Add)
    /// + rééchantillonnage cubique Catmull-Rom : conserve exactement la durée de parole sans aucun
    /// artefact métallique/robotique de phase vocoder STFT.
    /// </summary>
    internal static byte[] ApplyPitchShiftPcm16(byte[] pcm16, int sampleRate, float pitchFactor)
    {
        int n = pcm16.Length / 2;
        if (n < 1024 || Math.Abs(pitchFactor - 1.0f) < 0.01f)
        {
            return pcm16;
        }

        float stretch = Math.Clamp(pitchFactor, 0.5f, 2.0f);
        float[] src = new float[n];
        for (int i = 0; i < n; i++)
        {
            short s = (short)(pcm16[i * 2] | (pcm16[i * 2 + 1] << 8));
            src[i] = s * (1.0f / 32768.0f);
        }

        // 1. Étirement temporel WSOLA par facteur `stretch` (fenêtre 25 ms, recouvrement 50 %, recherche ±5 ms)
        int frameLen = Math.Max(256, (sampleRate / 40) & ~1); // 600 @ 24 kHz
        int hopOut = frameLen / 2;                            // 300 @ 24 kHz
        int searchRadius = Math.Max(32, frameLen / 5);        // ±120 @ 24 kHz (±5 ms)
        if (n <= frameLen + searchRadius)
        {
            return pcm16;
        }

        float[] win = new float[frameLen];
        for (int i = 0; i < frameLen; i++)
        {
            win[i] = 0.5f * (1.0f - MathF.Cos(2.0f * MathF.PI * i / frameLen));
        }

        int stretchedLen = Math.Max(frameLen, (int)Math.Round(n * (double)stretch));
        float[] stretched = new float[stretchedLen + frameLen];
        float[] norm = new float[stretchedLen + frameLen];

        // Première trame ancrée au début
        int prevSrcStart = 0;
        for (int i = 0; i < frameLen; i++)
        {
            stretched[i] = src[i] * win[i];
            norm[i] = win[i];
        }

        int maxSrcStart = n - frameLen;
        for (int outPos = hopOut; outPos < stretchedLen; outPos += hopOut)
        {
            int targetPos = Math.Clamp((int)Math.Round(outPos / (double)stretch), 0, maxSrcStart);
            int naturalPos = prevSrcStart + hopOut;

            int bestPos = targetPos;
            if (naturalPos >= 0 && naturalPos + hopOut <= n)
            {
                int minCand = Math.Max(0, targetPos - searchRadius);
                int maxCand = Math.Min(maxSrcStart, targetPos + searchRadius);

                float refEnergy = 0f;
                for (int k = 0; k < hopOut; k += 2)
                {
                    float r = src[naturalPos + k];
                    refEnergy += r * r;
                }

                if (refEnergy > 1e-6f)
                {
                    float bestScore = float.NegativeInfinity;
                    for (int cand = minCand; cand <= maxCand; cand++)
                    {
                        float dot = 0f;
                        float candEnergy = 0f;
                        for (int k = 0; k < hopOut; k += 2)
                        {
                            float a = src[naturalPos + k];
                            float b = src[cand + k];
                            dot += a * b;
                            candEnergy += b * b;
                        }
                        float score = dot / MathF.Sqrt(refEnergy * candEnergy + 1e-9f);
                        if (score > bestScore)
                        {
                            bestScore = score;
                            bestPos = cand;
                        }
                    }
                }
            }

            for (int i = 0; i < frameLen; i++)
            {
                stretched[outPos + i] += src[bestPos + i] * win[i];
                norm[outPos + i] += win[i];
            }
            prevSrcStart = bestPos;
        }

        for (int i = 0; i < stretchedLen; i++)
        {
            if (norm[i] > 1e-4f)
            {
                stretched[i] /= norm[i];
            }
        }

        // 2. Rééchantillonnage cubique Catmull-Rom pour revenir à la durée exacte d'origine (pitch * stretch)
        byte[] output = new byte[n * 2];
        int lastIdx = stretchedLen - 1;
        for (int i = 0; i < n; i++)
        {
            double pos = i * (double)stretch;
            int i1 = (int)pos;
            float t = (float)(pos - i1);

            float y0 = stretched[Math.Clamp(i1 - 1, 0, lastIdx)];
            float y1 = stretched[Math.Clamp(i1, 0, lastIdx)];
            float y2 = stretched[Math.Clamp(i1 + 1, 0, lastIdx)];
            float y3 = stretched[Math.Clamp(i1 + 2, 0, lastIdx)];

            float t2 = t * t;
            float t3 = t2 * t;
            float v = 0.5f * (
                (2.0f * y1)
                + (-y0 + y2) * t
                + (2.0f * y0 - 5.0f * y1 + 4.0f * y2 - y3) * t2
                + (-y0 + 3.0f * y1 - 3.0f * y2 + y3) * t3);

            v = Math.Clamp(v, -1.0f, 1.0f);
            short s = (short)Math.Round(v * 32767.0f);
            output[i * 2] = (byte)(s & 0xFF);
            output[i * 2 + 1] = (byte)((s >> 8) & 0xFF);
        }

        return output;
    }

    private static byte[] ResampleToPcm(WaveStream source, WaveFormat targetFormat)
    {
        using var resampler = new MediaFoundationResampler(source, targetFormat) { ResamplerQuality = 60 };
        using var output = new MemoryStream();
        byte[] buffer = new byte[8192];
        int read;
        while ((read = resampler.Read(buffer, 0, buffer.Length)) > 0)
        {
            output.Write(buffer, 0, read);
        }
        return output.ToArray();
    }

    private async Task<(string MessageId, string Text)> ReadTurnReplyAsync(
        IMuseStream subStream,
        HashSet<string> userIds,
        string? sessionId,
        CancellationToken ct)
    {
        using var turnCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        turnCts.CancelAfter(TimeSpan.FromSeconds(60));

        var replies = new Dictionary<string, (StringBuilder Buf, string FinalText, bool Done)>(StringComparer.Ordinal);
        string? lastMessageId = null;
        bool taskFinished = false;

        await using var enumerator = subStream.ReadLinesAsync(turnCts.Token).GetAsyncEnumerator(turnCts.Token);
        while (true)
        {
            // Une fois au moins une réponse reçue et terminée, on attend au plus 2,5 s pour d'éventuels événements tardifs.
            bool hasDoneReply = lastMessageId is not null && replies.TryGetValue(lastMessageId, out var r0) && r0.Done && !string.IsNullOrWhiteSpace(GetBestText(r0));
            if (hasDoneReply && taskFinished)
            {
                break;
            }

            Task<bool> moveTask = enumerator.MoveNextAsync().AsTask();
            if (hasDoneReply)
            {
                Task completed = await Task.WhenAny(moveTask, Task.Delay(TimeSpan.FromMilliseconds(1500), turnCts.Token)).ConfigureAwait(false);
                if (completed != moveTask)
                {
                    break;
                }
            }

            if (!await moveTask.ConfigureAwait(false))
            {
                break;
            }

            string line = enumerator.Current;
            try
            {
                using JsonDocument doc = JsonDocument.Parse(line);
                JsonElement root = doc.RootElement;
                if (TryGetString(root, "type") != "event") continue;
                if (!root.TryGetProperty("payload", out JsonElement payload) || payload.ValueKind != JsonValueKind.Object) continue;

                string? evSession = TryGetString(payload, "session_id") ?? TryGetString(root, "session_id");
                if (!string.IsNullOrWhiteSpace(sessionId) && !string.IsNullOrWhiteSpace(evSession) && evSession != sessionId)
                {
                    continue;
                }

                string evName = TryGetString(root, "event") ?? "";
                string? parent = TryGetString(payload, "reply_to_message_id") ?? TryGetString(payload, "parent_message_id");

                if (evName is "agent.status" or "task.status")
                {
                    if (!string.IsNullOrWhiteSpace(parent) && userIds.Count > 0 && !userIds.Contains(parent) && !replies.ContainsKey(parent))
                    {
                        continue;
                    }
                    string? actText = TryGetString(payload, "activity_text");
                    if (!string.IsNullOrWhiteSpace(actText))
                    {
                        ActivityChanged?.Invoke(actText);
                    }
                    string? st = TryGetString(payload, "status");
                    if (evName == "task.status" && !string.IsNullOrWhiteSpace(st) && TerminalStatuses.Contains(st))
                    {
                        taskFinished = true;
                        if (lastMessageId is not null && replies.TryGetValue(lastMessageId, out var cur) && cur.Done)
                        {
                            break;
                        }
                    }
                    continue;
                }

                if (evName is not ("delta.message_start" or "delta.text_append" or "delta.message_done" or "message.assistant"))
                {
                    continue;
                }

                if (TryGetString(payload, "role") == "user") continue;

                string? msgId = TryGetString(payload, "message_id") ?? TryGetString(root, "message_id") ?? TryGetString(payload, "id");
                if (string.IsNullOrWhiteSpace(msgId)) continue;

                if (!string.IsNullOrWhiteSpace(parent) && userIds.Count > 0 && !userIds.Contains(parent) && !replies.ContainsKey(parent))
                {
                    continue;
                }

                if (!replies.TryGetValue(msgId, out var entry))
                {
                    entry = (new StringBuilder(), "", false);
                }

                if (evName == "delta.text_append" && !entry.Done)
                {
                    string? delta = TryGetRawString(payload, "text");
                    if (!string.IsNullOrEmpty(delta))
                    {
                        entry.Buf.Append(delta);
                        replies[msgId] = entry;
                        lastMessageId = msgId;
                        TranscriptReceived?.Invoke(entry.Buf.ToString(), false);
                    }
                }
                else if (evName is "delta.message_done" or "message.assistant")
                {
                    string? completedText = ExtractCompletedText(payload, msgId);
                    if (!string.IsNullOrEmpty(completedText))
                    {
                        entry.FinalText = completedText;
                    }
                    bool ready = evName == "delta.message_done"
                        || !(payload.TryGetProperty("display_text_ready", out JsonElement readyEl) && readyEl.ValueKind == JsonValueKind.False);
                    if (ready)
                    {
                        entry.Done = true;
                    }
                    replies[msgId] = entry;
                    lastMessageId = msgId;

                    string best = GetBestText(entry);
                    if (!string.IsNullOrWhiteSpace(best))
                    {
                        TranscriptReceived?.Invoke(best, entry.Done);
                    }
                }
                else
                {
                    replies[msgId] = entry;
                    lastMessageId = msgId;
                }
            }
            catch (JsonException)
            {
            }
        }

        if (lastMessageId is not null && replies.TryGetValue(lastMessageId, out var finalEntry))
        {
            return (lastMessageId, GetBestText(finalEntry));
        }
        return ("", "");
    }

    private static string GetBestText((StringBuilder Buf, string FinalText, bool Done) entry) =>
        !string.IsNullOrWhiteSpace(entry.FinalText) ? entry.FinalText : entry.Buf.ToString();

    private static (HashSet<string> UserIds, string? SessionId) ParseAck(string json)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        string? sessionId = null;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            if (root.TryGetProperty("result", out JsonElement resEl) && resEl.ValueKind == JsonValueKind.Object)
            {
                root = resEl;
            }
            foreach (string key in new[] { "message_id", "reply_to_message_id" })
            {
                string? id = TryGetString(root, key);
                if (!string.IsNullOrWhiteSpace(id)) ids.Add(id);
            }
            sessionId = TryGetString(root, "session_id");
        }
        catch (JsonException)
        {
        }
        return (ids, sessionId);
    }

    private static string? ExtractCompletedText(JsonElement payload, string messageId)
    {
        string? display = TryGetRawString(payload, "display_text");
        if (!string.IsNullOrEmpty(display)) return display;

        if (payload.TryGetProperty("transcript", out JsonElement trEl))
        {
            if (trEl.ValueKind == JsonValueKind.String)
            {
                return trEl.GetString();
            }
            if (trEl.ValueKind == JsonValueKind.Object
                && trEl.TryGetProperty("messages", out JsonElement msgsEl)
                && msgsEl.ValueKind == JsonValueKind.Array)
            {
                JsonElement? lastAssistant = null;
                foreach (JsonElement m in msgsEl.EnumerateArray())
                {
                    if (m.ValueKind != JsonValueKind.Object) continue;
                    if (TryGetString(m, "role") != "assistant") continue;
                    string? mid = TryGetString(m, "id");
                    if (mid == messageId || lastAssistant is null)
                    {
                        lastAssistant = m;
                    }
                }
                if (lastAssistant is { } asst && asst.TryGetProperty("content", out JsonElement contentEl) && contentEl.ValueKind == JsonValueKind.Array)
                {
                    var parts = new List<string>();
                    foreach (JsonElement item in contentEl.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.Object && TryGetString(item, "type") == "text")
                        {
                            string? txt = TryGetRawString(item, "text");
                            if (!string.IsNullOrEmpty(txt)) parts.Add(txt);
                        }
                    }
                    if (parts.Count > 0) return string.Join("\n", parts);
                }
            }
        }

        return TryGetRawString(payload, "content");
    }

    private static double ComputeNormalizedRms(ReadOnlySpan<byte> pcm)
    {
        int samples = pcm.Length / 2;
        if (samples == 0) return 0;
        double sumSq = 0;
        for (int i = 0; i < samples; i++)
        {
            short s = (short)(pcm[i * 2] | (pcm[i * 2 + 1] << 8));
            sumSq += (double)s * s;
        }
        double rms = Math.Sqrt(sumSq / samples);
        return Math.Clamp(rms / 6500.0, 0.0, 1.0);
    }

    private static string? TryGetString(JsonElement obj, string key) =>
        obj.TryGetProperty(key, out JsonElement el) && el.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(el.GetString())
            ? el.GetString()!.Trim()
            : null;

    private static string? TryGetRawString(JsonElement obj, string key) =>
        obj.TryGetProperty(key, out JsonElement el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;
}
