using LocalVoiceServer;
using LocalVoiceServer.Audio;
using Xunit;

namespace LocalVoiceServer.Tests;

public sealed class VadAndAudioTests
{
    internal static byte[] MakeSinePcm16(int sampleRate, int durationMs, double freqHz = 220, short amplitude = 5000)
    {
        int samples = sampleRate * durationMs / 1000;
        byte[] pcm = new byte[samples * 2];
        for (int i = 0; i < samples; i++)
        {
            short v = (short)(amplitude * Math.Sin(2.0 * Math.PI * freqHz * i / sampleRate));
            pcm[i * 2] = (byte)(v & 0xFF);
            pcm[i * 2 + 1] = (byte)((v >> 8) & 0xFF);
        }
        return pcm;
    }

    internal static byte[] MakeBangPcm16(int durationMs, short amplitude = 10000)
    {
        int samples = PcmAudio.InputSampleRate * durationMs / 1000;
        byte[] pcm = new byte[samples * 2];
        for (int i = 0; i < samples; i++)
        {
            short v = (i % 2 == 0) ? amplitude : (short)-amplitude;
            pcm[i * 2] = (byte)(v & 0xFF);
            pcm[i * 2 + 1] = (byte)((v >> 8) & 0xFF);
        }
        return pcm;
    }

    [Fact]
    public void PcmAudio_RmsZcrWavAndResample_WorkAsExpected()
    {
        byte[] silence = new byte[3200];
        Assert.Equal(0, PcmAudio.ComputeRms(silence));

        byte[] voice = MakeSinePcm16(16000, 100, freqHz: 220, amplitude: 6000);
        Assert.InRange(PcmAudio.ComputeRms(voice), 3500, 4500);
        Assert.InRange(PcmAudio.ComputeZcr(voice), 0.01, 0.10);

        byte[] bang = MakeBangPcm16(100);
        Assert.True(PcmAudio.ComputeZcr(bang) > 0.9);

        byte[] wav = PcmAudio.WrapWav(voice, 16000);
        byte[] extracted = PcmAudio.ExtractPcmFromWav(wav, out int rate);
        Assert.Equal(16000, rate);
        Assert.Equal(voice, extracted);

        byte[] resampled = PcmAudio.ResampleMono16Bit(voice, 16000, 24000);
        Assert.Equal(voice.Length * 3 / 2, resampled.Length);
    }

    [Fact]
    public void EnergyVad_DetectsVoicedSpeechAndFlushesOnSilence()
    {
        var vad = new EnergyVad(new VadOptions
        {
            SpeechRmsThreshold = 500,
            VoiceZcrThreshold = 0.25,
            MinSpeechChunks = 3,
            SilenceTimeoutMs = 300,
            PreRollMs = 100,
        });

        byte[] silence = new byte[3200]; // 100 ms
        byte[] voice = MakeSinePcm16(16000, 100);

        // Pré-roulement silencieux
        Assert.False(vad.Feed(silence).SpeechStarted);

        // 3 chunks voisés -> parole confirmée au 3e
        Assert.False(vad.Feed(voice).SpeechStarted);
        Assert.False(vad.Feed(voice).SpeechStarted);
        VadResult started = vad.Feed(voice);
        Assert.True(started.SpeechStarted);
        Assert.Null(started.CompletedUtterance);
        Assert.True(vad.InSpeech);

        // 300 ms de silence -> fin d'énoncé
        Assert.Null(vad.Feed(silence).CompletedUtterance);
        Assert.Null(vad.Feed(silence).CompletedUtterance);
        VadResult done = vad.Feed(silence);
        Assert.NotNull(done.CompletedUtterance);
        // 100 ms pre-roll + 300 ms voice + 300 ms silence = 700 ms = 22400 octets
        Assert.Equal(22400, done.CompletedUtterance!.Length);
        Assert.False(vad.InSpeech);
    }

    [Fact]
    public void EnergyVad_IgnoresHighZcrBangsAndBriefNoise()
    {
        var vad = new EnergyVad(new VadOptions { MinSpeechChunks = 3, SilenceTimeoutMs = 200 });
        byte[] bang = MakeBangPcm16(100);
        byte[] voice = MakeSinePcm16(16000, 100);
        byte[] silence = new byte[3200];

        for (int i = 0; i < 6; i++)
        {
            VadResult r = vad.Feed(bang);
            Assert.False(r.SpeechStarted);
            Assert.Null(r.CompletedUtterance);
        }

        // Bruit bref (2 chunks < 3) suivi de silence -> ignoré
        vad.Feed(voice);
        vad.Feed(voice);
        vad.Feed(silence);
        Assert.False(vad.InSpeech);
        Assert.Null(vad.Flush());
    }

    [Fact]
    public void EnergyVad_ManualFlushReturnsConfirmedSpeech()
    {
        var vad = new EnergyVad(new VadOptions { MinSpeechChunks = 2, SilenceTimeoutMs = 2000, PreRollMs = 0 });
        byte[] voice = MakeSinePcm16(16000, 100);

        vad.Feed(voice);
        vad.Feed(voice);
        Assert.True(vad.InSpeech);

        byte[]? flushed = vad.Flush();
        Assert.NotNull(flushed);
        Assert.Equal(6400, flushed!.Length);
        Assert.False(vad.InSpeech);
    }

    [Fact]
    public void VadFactory_FallsBackToEnergyWhenSileroMissing_AndLoadsSileroWhenPresent()
    {
        IVad fallback = VadFactory.Create(new VadOptions
        {
            Provider = "silero",
            ModelPath = Path.Combine(Path.GetTempPath(), "silero-absent.onnx"),
        });
        Assert.Equal("energy-rms-zcr", fallback.Name);

        if (SherpaSileroVad.IsModelAvailable(null))
        {
            IVad silero = VadFactory.Create(new VadOptions { Provider = "silero" });
            using (silero as IDisposable)
            {
                Assert.Equal("silero-vad", silero.Name);
                // Silence pur ne déclenche pas la parole
                byte[] silence = new byte[3200];
                VadResult r = silero.Feed(silence);
                Assert.False(r.SpeechStarted);
                Assert.Null(r.CompletedUtterance);
            }
        }
    }

    [Fact]
    public void NormalizeSpeech_BoostsQuietVoiceWithoutAmplifyingSilenceOrClippingLoud()
    {
        // Silence pur ou très léger souffle -> non amplifié
        float[] quietNoise = new float[1600];
        for (int i = 0; i < quietNoise.Length; i++)
        {
            quietNoise[i] = 0.0005f * MathF.Sin(2f * MathF.PI * 220f * i / 16000f);
        }
        PcmAudio.NormalizeSpeech(quietNoise);
        Assert.True(quietNoise.Max(MathF.Abs) < 0.001f);

        // Voix faible avec offset DC -> DC retiré et amplifié (borné à maxGain=6x)
        float[] softVoice = new float[1600];
        for (int i = 0; i < softVoice.Length; i++)
        {
            softVoice[i] = 0.05f + 0.03f * MathF.Sin(2f * MathF.PI * 220f * i / 16000f);
        }
        PcmAudio.NormalizeSpeech(softVoice);
        Assert.InRange(softVoice.Average(), -0.001f, 0.001f);
        Assert.InRange(softVoice.Max(MathF.Abs), 0.17f, 0.19f); // 0.03 * 6 = 0.18

        // Voix déjà forte -> non saturée
        float[] loudVoice = new float[1600];
        for (int i = 0; i < loudVoice.Length; i++)
        {
            loudVoice[i] = 0.90f * MathF.Sin(2f * MathF.PI * 220f * i / 16000f);
        }
        PcmAudio.NormalizeSpeech(loudVoice);
        Assert.InRange(loudVoice.Max(MathF.Abs), 0.89f, 0.91f);
    }

    [Fact]
    public void SoftAutoGain_BoostsQuietVoiceAndIgnoresLowAmbientNoise()
    {
        var agc = new SoftAutoGain(enabled: true, maxGain: 4.0f);

        // Bruit ambiant très faible (~RMS 0.0007, comme ambient.wav) -> gain reste ~1.0
        for (int w = 0; w < 6; w++)
        {
            float[] ambient = new float[512];
            for (int i = 0; i < ambient.Length; i++)
            {
                ambient[i] = 0.001f * MathF.Sin(2f * MathF.PI * 180f * (w * 512 + i) / 16000f);
            }
            agc.ProcessWindow(ambient);
        }
        Assert.InRange(agc.CurrentGain, 0.99f, 1.05f);

        // Voix douce (~RMS 0.015, ~500 en 16 bits) -> le gain monte doucement vers 4x sans saturer
        float peakOut = 0;
        for (int w = 0; w < 10; w++)
        {
            float[] soft = new float[512];
            for (int i = 0; i < soft.Length; i++)
            {
                soft[i] = 0.02f * MathF.Sin(2f * MathF.PI * 220f * (w * 512 + i) / 16000f);
            }
            agc.ProcessWindow(soft);
            peakOut = soft.Max(MathF.Abs);
        }
        Assert.True(agc.CurrentGain > 3.0f, $"Gain attendu > 3.0, obtenu {agc.CurrentGain:F2}");
        Assert.InRange(peakOut, 0.06f, 0.09f);

        agc.Reset();
        Assert.Equal(1.0f, agc.CurrentGain);
    }

    [Fact]
    public void SherpaSileroVad_SlicePreRoll_ExtractsExactSamplesBeforeSegmentStart()
    {
        float[] history = Enumerable.Range(100, 50).Select(i => (float)i).ToArray(); // indices absolus [100..149]
        // Segment démarre à 130, on demande 10 samples de pre-roll -> [120..129]
        float[] pre = SherpaSileroVad.SlicePreRoll(history, historyStart: 100, segmentStart: 130, preRollSamples: 10);
        Assert.Equal(10, pre.Length);
        Assert.Equal(120f, pre[0]);
        Assert.Equal(129f, pre[9]);

        // Si preRoll dépasse historyStart -> tronque proprement à historyStart
        float[] clamped = SherpaSileroVad.SlicePreRoll(history, historyStart: 100, segmentStart: 105, preRollSamples: 20);
        Assert.Equal(5, clamped.Length);
        Assert.Equal(100f, clamped[0]);
        Assert.Equal(104f, clamped[4]);

        // Aucun chevauchement ni crash si segmentStart <= historyStart
        Assert.Empty(SherpaSileroVad.SlicePreRoll(history, historyStart: 100, segmentStart: 90, preRollSamples: 10));
    }
}
