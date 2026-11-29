using System.Buffers.Binary;
using System.Text;

namespace LocalVoiceServer.Audio;

/// <summary>
/// Utilitaires PCM 16 bits mono partagés entre VAD, STT et TTS
/// (reprend les formules RMS / ZCR de TabletApp.AI.NAudioVoice).
/// </summary>
public static class PcmAudio
{
    public const int InputSampleRate = 16000;
    public const int OutputSampleRate = 24000;
    public const int BytesPerSample = 2;

    /// <summary>Niveau RMS d'un buffer PCM 16 bits mono (0 = silence, 32767 = pleine échelle).</summary>
    public static double ComputeRms(ReadOnlySpan<byte> buffer)
    {
        int samples = buffer.Length / 2;
        if (samples == 0)
        {
            return 0;
        }
        double sum = 0;
        for (int i = 0; i < samples; i++)
        {
            short sample = (short)(buffer[i * 2] | (buffer[i * 2 + 1] << 8));
            sum += (double)sample * sample;
        }
        return Math.Sqrt(sum / samples);
    }

    /// <summary>Taux de passages par zéro (0..1) : voyelle basse (~0.05-0.15), bruit/claquement haut (~0.5-1.0).</summary>
    public static double ComputeZcr(ReadOnlySpan<byte> buffer)
    {
        int samples = buffer.Length / 2;
        if (samples < 2)
        {
            return 1.0;
        }
        int crossings = 0;
        short previous = (short)(buffer[0] | (buffer[1] << 8));
        for (int i = 1; i < samples; i++)
        {
            short current = (short)(buffer[i * 2] | (buffer[i * 2 + 1] << 8));
            if ((previous >= 0) != (current >= 0))
            {
                crossings++;
            }
            previous = current;
        }
        return (double)crossings / (samples - 1);
    }

    /// <summary>Emballe du PCM 16 bits mono dans un conteneur WAV RIFF standard.</summary>
    public static byte[] WrapWav(ReadOnlySpan<byte> pcm16, int sampleRate = InputSampleRate)
    {
        byte[] wav = new byte[44 + pcm16.Length];
        Encoding.ASCII.GetBytes("RIFF").CopyTo(wav, 0);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(4), 36 + pcm16.Length);
        Encoding.ASCII.GetBytes("WAVE").CopyTo(wav, 8);
        Encoding.ASCII.GetBytes("fmt ").CopyTo(wav, 12);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(16), 16);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(20), 1); // PCM
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(22), 1); // mono
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(24), sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(28), sampleRate * BytesPerSample);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(32), BytesPerSample);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(34), 16);
        Encoding.ASCII.GetBytes("data").CopyTo(wav, 36);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(40), pcm16.Length);
        pcm16.CopyTo(wav.AsSpan(44));
        return wav;
    }

    /// <summary>Extrait les octets PCM d'un WAV (mono 16 bits) et renvoie sa fréquence.</summary>
    public static byte[] ExtractPcmFromWav(ReadOnlySpan<byte> wav, out int sampleRate)
    {
        sampleRate = OutputSampleRate;
        if (wav.Length < 44
            || wav[0] != (byte)'R' || wav[1] != (byte)'I' || wav[2] != (byte)'F' || wav[3] != (byte)'F')
        {
            return wav.ToArray();
        }
        int offset = 12;
        while (offset + 8 <= wav.Length)
        {
            string chunkId = Encoding.ASCII.GetString(wav.Slice(offset, 4));
            int chunkSize = BinaryPrimitives.ReadInt32LittleEndian(wav.Slice(offset + 4, 4));
            offset += 8;
            if (chunkSize < 0 || offset + chunkSize > wav.Length)
            {
                break;
            }
            if (chunkId == "fmt " && chunkSize >= 16)
            {
                sampleRate = BinaryPrimitives.ReadInt32LittleEndian(wav.Slice(offset + 4, 4));
            }
            else if (chunkId == "data")
            {
                // Si le WAV a été capturé pendant un enregistrement encore ouvert (taille data=0), on lit jusqu'à la fin.
                int available = wav.Length - offset;
                int len = (chunkSize == 0 && available > 0) ? available : chunkSize;
                return wav.Slice(offset, Math.Min(len, available)).ToArray();
            }
            offset += chunkSize + (chunkSize & 1);
        }
        return wav.Slice(44).ToArray();
    }

    /// <summary>Rééchantillonne du PCM 16 bits mono (interpolation linéaire) vers la fréquence cible.</summary>
    public static byte[] ResampleMono16Bit(ReadOnlySpan<byte> pcm16, int srcRate, int dstRate)
    {
        if (srcRate <= 0 || dstRate <= 0 || srcRate == dstRate || pcm16.Length < 4)
        {
            return pcm16.ToArray();
        }
        int srcSamples = pcm16.Length / 2;
        int dstSamples = Math.Max(1, (int)Math.Round((double)srcSamples * dstRate / srcRate));
        byte[] output = new byte[dstSamples * 2];
        double ratio = (double)(srcSamples - 1) / Math.Max(1, dstSamples - 1);
        for (int i = 0; i < dstSamples; i++)
        {
            double pos = i * ratio;
            int idx = (int)pos;
            double frac = pos - idx;
            int next = Math.Min(idx + 1, srcSamples - 1);
            short s0 = (short)(pcm16[idx * 2] | (pcm16[idx * 2 + 1] << 8));
            short s1 = (short)(pcm16[next * 2] | (pcm16[next * 2 + 1] << 8));
            short mixed = (short)Math.Clamp(Math.Round(s0 + (s1 - s0) * frac), short.MinValue, short.MaxValue);
            output[i * 2] = (byte)(mixed & 0xFF);
            output[i * 2 + 1] = (byte)((mixed >> 8) & 0xFF);
        }
        return output;
    }

    /// <summary>
    /// Supprime l'offset DC et normalise doucement un énoncé (float -1..1) avant STT
    /// afin d'améliorer la reconnaissance des voix faibles ou éloignées sans saturer ni amplifier le silence pur.
    /// </summary>
    public static void NormalizeSpeech(
        float[] samples,
        float targetPeak = 0.85f,
        float maxGain = 6.0f,
        float minRms = 0.002f)
    {
        if (samples.Length == 0)
        {
            return;
        }

        double mean = 0;
        for (int i = 0; i < samples.Length; i++)
        {
            mean += samples[i];
        }
        float dc = (float)(mean / samples.Length);

        double sumSq = 0;
        float peak = 0;
        for (int i = 0; i < samples.Length; i++)
        {
            float s = samples[i] - dc;
            samples[i] = s;
            sumSq += (double)s * s;
            float abs = Math.Abs(s);
            if (abs > peak)
            {
                peak = abs;
            }
        }

        float rms = (float)Math.Sqrt(sumSq / samples.Length);
        if (rms < minRms || peak <= 1e-6f || peak >= targetPeak)
        {
            return;
        }

        float gain = Math.Min(maxGain, targetPeak / peak);
        if (gain <= 1.01f)
        {
            return;
        }
        for (int i = 0; i < samples.Length; i++)
        {
            samples[i] = Math.Clamp(samples[i] * gain, -0.98f, 0.98f);
        }
    }
}

/// <summary>
/// Pré-traitement temps réel léger avant VAD : filtre passe-haut DC (~13 Hz @ 16 kHz)
/// + contrôle de gain automatique borné et protégé par un plancher de bruit (n'amplifie pas le souffle).
/// </summary>
public sealed class SoftAutoGain
{
    private const float DcAlpha = 0.995f;
    private const float TargetRms = 0.09f;      // ~2950 en PCM 16 bits (-21 dBFS)
    private const float NoiseFloorRms = 0.0025f; // ~82 en PCM 16 bits (au-dessus du bruit de fond calme)

    private readonly bool _enabled;
    private readonly float _maxGain;
    private float _prevIn;
    private float _prevOut;
    private float _gain = 1.0f;

    public SoftAutoGain(bool enabled = true, float maxGain = 4.0f)
    {
        _enabled = enabled;
        _maxGain = Math.Clamp(maxGain, 1.0f, 10.0f);
    }

    public float CurrentGain => _gain;

    public void ProcessWindow(float[] samples)
    {
        if (samples.Length == 0)
        {
            return;
        }

        // 1. Suppression de l'offset DC et des grondements sub-audibles (< 13 Hz)
        double sumSq = 0;
        float peak = 0;
        for (int i = 0; i < samples.Length; i++)
        {
            float x = samples[i];
            float y = x - _prevIn + DcAlpha * _prevOut;
            _prevIn = x;
            _prevOut = y;
            samples[i] = y;
            sumSq += (double)y * y;
            float abs = Math.Abs(y);
            if (abs > peak)
            {
                peak = abs;
            }
        }

        if (!_enabled || _maxGain <= 1.01f)
        {
            return;
        }

        float rms = (float)Math.Sqrt(sumSq / samples.Length);
        if (rms < NoiseFloorRms)
        {
            // Sous le plancher de bruit : retour progressif vers 1.0x (ne booste jamais le souffle).
            _gain = _gain * 0.92f + 0.08f;
        }
        else
        {
            float desired = Math.Clamp(TargetRms / rms, 1.0f, _maxGain);
            if (peak > 1e-6f)
            {
                desired = Math.Max(1.0f, Math.Min(desired, 0.92f / peak));
            }
            float alpha = desired < _gain ? 0.5f : 0.25f;
            _gain += (desired - _gain) * alpha;
        }

        if (_gain <= 1.01f)
        {
            return;
        }
        for (int i = 0; i < samples.Length; i++)
        {
            samples[i] = Math.Clamp(samples[i] * _gain, -0.98f, 0.98f);
        }
    }

    public void Reset()
    {
        _prevIn = 0;
        _prevOut = 0;
        _gain = 1.0f;
    }
}
