using LocalVoiceServer.Audio;
using LocalVoiceServer.Session;
using LocalVoiceServer.Stt;
using Xunit;

namespace LocalVoiceServer.Tests;

public sealed class SpeakerAndRecordingTests
{
    [Fact]
    public void SessionSpeakerGuard_LocksFirstSpeakerRejectsDistantAndOtherVoicesAndAllowsHandoff()
    {
        float[] alice = SherpaSpeakerEmbeddingExtractor.NormalizeL2(new float[] { 1f, 0f, 0f, 0f })!;
        float[] alice2 = SherpaSpeakerEmbeddingExtractor.NormalizeL2(new float[] { 0.96f, 0.25f, 0f, 0f })!;
        float[] bob = SherpaSpeakerEmbeddingExtractor.NormalizeL2(new float[] { 0f, 1f, 0f, 0f })!;

        float[] nextEmb = alice;
        var fakeExtractor = new DelegateExtractor(_ => nextEmb);
        var opts = new SpeakerLockOptions
        {
            Enabled = true,
            SimilarityThreshold = 0.45f,
            ShortUtteranceThreshold = 0.30f,
            MinEnrollDurationSec = 0.5,
            RelativeProximityRatio = 0.35,
            MaxRelativeProximityFloorRms = 1100.0,
            AllowWakeWordHandoff = true,
            HandoffKeyword = "patate",
            HandoffMinRms = 1000.0,
        };
        var guard = new SessionSpeakerGuard(fakeExtractor, opts);
        byte[] oneSec = new byte[32000]; // 1,0 s @ 16 kHz

        // 1. Premier énoncé (Alice à RMS 3000) -> accepté et verrouillé après STT
        SpeakerDecision d1 = guard.Evaluate(oneSec, utteranceRms: 3000);
        Assert.Equal(SpeakerDecisionKind.Accept, d1.Kind);
        Assert.NotNull(d1.Embedding);
        Assert.True(guard.CommitSpeaker(d1.Embedding, utteranceRms: 3000));
        Assert.True(guard.IsLocked);

        // 2. Même voix (Alice à RMS 2200) -> reconnu
        nextEmb = alice2;
        SpeakerDecision d2 = guard.Evaluate(oneSec, utteranceRms: 2200);
        Assert.Equal(SpeakerDecisionKind.Matched, d2.Kind);
        Assert.True(d2.Similarity > 0.9f);

        // 3. Voix lointaine (RMS 700 < 35% de 3000 = 1050) -> rejetée par proximité sans même appeler le STT
        nextEmb = bob;
        SpeakerDecision d3 = guard.Evaluate(oneSec, utteranceRms: 700);
        Assert.Equal(SpeakerDecisionKind.RejectedTooFar, d3.Kind);
        Assert.False(d3.ShouldRunStt);

        // 4. Autre voix proche (Bob à RMS 2500) -> CheckHandoffOnly (vérifie si Bob dit "Patate")
        nextEmb = bob;
        SpeakerDecision d4 = guard.Evaluate(oneSec, utteranceRms: 2500);
        Assert.Equal(SpeakerDecisionKind.CheckHandoffOnly, d4.Kind);
        Assert.False(guard.MatchesHandoffKeyword("Tu veux un café ?"));
        Assert.True(guard.MatchesHandoffKeyword("Hey Patate, à mon tour !"));

        // 5. Reprise de main par Bob -> le verrou passe à Bob
        Assert.True(guard.CommitSpeaker(d4.Embedding, utteranceRms: 2500, forceReplace: true));
        SpeakerDecision d5 = guard.Evaluate(oneSec, utteranceRms: 2400);
        Assert.Equal(SpeakerDecisionKind.Matched, d5.Kind);
    }

    [Fact]
    public void SherpaWhisperSttEngine_NormalizesLanguageAndFiltersHallucinations()
    {
        Assert.Equal("fr", SherpaWhisperSttEngine.NormalizeLanguage("fr-FR"));
        Assert.Equal("en", SherpaWhisperSttEngine.NormalizeLanguage("en_US"));
        Assert.Equal("fr", SherpaWhisperSttEngine.NormalizeLanguage(""));

        Assert.Null(SherpaWhisperSttEngine.FilterHallucinations(""));
        Assert.Null(SherpaWhisperSttEngine.FilterHallucinations("[musique]"));
        Assert.Null(SherpaWhisperSttEngine.FilterHallucinations("(rires) ..."));
        Assert.Null(SherpaWhisperSttEngine.FilterHallucinations("Sous-titrage ST' 501"));
        Assert.Null(SherpaWhisperSttEngine.FilterHallucinations("Merci d'avoir regardé !"));
        Assert.Equal("Bonjour Patate !", SherpaWhisperSttEngine.FilterHallucinations("  Bonjour Patate ! [bruit] "));
    }

    [Fact]
    public void SherpaParakeetSttEngine_CleanTranscriptAndPadding_WorkAsExpected()
    {
        Assert.Null(SherpaParakeetSttEngine.CleanTranscript(""));
        Assert.Null(SherpaParakeetSttEngine.CleanTranscript("Ha ha ha!"));
        Assert.Null(SherpaParakeetSttEngine.CleanTranscript("hahaha"));
        Assert.Null(SherpaParakeetSttEngine.CleanTranscript("Mm-hmm."));
        Assert.Null(SherpaParakeetSttEngine.CleanTranscript("Yeah."));
        Assert.Null(SherpaParakeetSttEngine.CleanTranscript("Uh..."));
        Assert.Equal("Comment ça va ?", SherpaParakeetSttEngine.CleanTranscript("Mm-hmm. Comment ça va ?"));
        Assert.Equal("Calibration.", SherpaParakeetSttEngine.CleanTranscript("Calibration."));
        Assert.Equal("Oui.", SherpaParakeetSttEngine.CleanTranscript("Oui."));

        float[] shortClip = { 0.1f, 0.2f };
        float[] padded = SherpaParakeetSttEngine.PadTrailingSilence(shortClip, 10);
        Assert.Equal(10, padded.Length);
        Assert.Equal(0.1f, padded[0]);
        Assert.Equal(0.2f, padded[1]);
        Assert.Equal(0f, padded[9]);
    }

    [Fact]
    public void VoiceSessionHandler_IsIgnoreReply_MatchesExactTokenOnly()
    {
        Assert.True(VoiceSessionHandler.IsIgnoreReply("[IGNORE]"));
        Assert.True(VoiceSessionHandler.IsIgnoreReply("  [ignore]. "));
        Assert.False(VoiceSessionHandler.IsIgnoreReply("Je vais ignorer ça."));
        Assert.False(VoiceSessionHandler.IsIgnoreReply(""));
    }

    [Fact]
    public void SessionRecorder_WritesValidWavUtterancesEventsAndPrunesOldSessions()
    {
        string tmpRoot = Path.Combine(Path.GetTempPath(), $"patate-rec-test-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(tmpRoot);
            // Crée 3 vieux dossiers pour vérifier la purge à MaxSessionsToKeep = 2
            for (int i = 1; i <= 3; i++)
            {
                string oldDir = Path.Combine(tmpRoot, $"session-2020010{i}-000000-000{i}");
                Directory.CreateDirectory(oldDir);
                Directory.SetCreationTimeUtc(oldDir, new DateTime(2020, 1, i, 0, 0, 0, DateTimeKind.Utc));
            }

            string sessionDir;
            using (SessionRecorder? rec = SessionRecorder.TryStart(new RecordingOptions
            {
                Enabled = true,
                Directory = tmpRoot,
                MaxSessionsToKeep = 2,
            }))
            {
                Assert.NotNull(rec);
                sessionDir = rec!.SessionDir;
                byte[] chunk = VadAndAudioTests.MakeSinePcm16(16000, 100);
                rec.AppendRawMic(chunk);
                rec.AppendRawMic(chunk);
                string? utt = rec.SaveUtterance(chunk);
                Assert.Equal("utt-001.wav", utt);
                rec.LogEvent("stt", new { text = "Bonjour" });
            }

            byte[] rawWav = File.ReadAllBytes(Path.Combine(sessionDir, "raw-mic.wav"));
            byte[] extracted = PcmAudio.ExtractPcmFromWav(rawWav, out int rate);
            Assert.Equal(16000, rate);
            Assert.Equal(6400, extracted.Length);
            Assert.True(File.Exists(Path.Combine(sessionDir, "utt-001.wav")));
            Assert.Contains("Bonjour", File.ReadAllText(Path.Combine(sessionDir, "events.jsonl")));

            // 1 ancien dossier conservé + la nouvelle session = 2 max
            Assert.Equal(2, Directory.GetDirectories(tmpRoot, "session-*").Length);
        }
        finally
        {
            if (Directory.Exists(tmpRoot))
            {
                Directory.Delete(tmpRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task LocalModels_WhisperFrenchAndSpeakerExtractor_RunCleanlyWhenInstalled()
    {
        if (!SherpaWhisperSttEngine.IsModelAvailable(null) || !SherpaSpeakerEmbeddingExtractor.IsModelAvailable(null))
        {
            return;
        }

        // Génère 2 phrases françaises synthétisées par Windows SAPI (même voix) pour valider Whisper FR + CAM++
        var tts = new LocalVoiceServer.Tts.WindowsTtsEngine("Microsoft Hortense Desktop", rate: 0);
        byte[] pcm24a = await tts.SynthesizePcm24kAsync("Bonjour Patate, comment ça va aujourd'hui ?", null, CancellationToken.None);
        byte[] pcm24b = await tts.SynthesizePcm24kAsync("On joue au Uno ensemble tout de suite ?", null, CancellationToken.None);
        byte[] pcm16a = PcmAudio.ResampleMono16Bit(pcm24a, 24000, 16000);
        byte[] pcm16b = PcmAudio.ResampleMono16Bit(pcm24b, 24000, 16000);

        using var whisper = new SherpaWhisperSttEngine(SherpaWhisperSttEngine.ResolveModelDir(null), "fr-FR", numThreads: 4);
        string? tx = await whisper.TranscribeAsync(pcm16a, CancellationToken.None);
        Assert.NotNull(tx);
        Assert.Contains("Bonjour", tx!, StringComparison.OrdinalIgnoreCase);

        using var spk = new SherpaSpeakerEmbeddingExtractor(SherpaSpeakerEmbeddingExtractor.ResolveModelPath(null), numThreads: 2);
        float[]? embA = spk.ExtractEmbedding(pcm16a);
        float[]? embB = spk.ExtractEmbedding(pcm16b);
        Assert.NotNull(embA);
        Assert.NotNull(embB);
        float sim = SherpaSpeakerEmbeddingExtractor.CosineSimilarity(embA!, embB!);
        Assert.True(sim > 0.50f, $"Similarité même voix attendue > 0.50, obtenu {sim:F2}");
    }

    [Fact]
    public void SmartTurnVad_HoldsIncompletePauseMergesContinuationAndEmitsOnComplete()
    {
        float nextProb = 0.20f;
        var detector = new DelegateTurnDetector(_ => nextProb);
        var inner = new EnergyVad(new VadOptions
        {
            SpeechRmsThreshold = 500,
            VoiceZcrThreshold = 0.25,
            MinSpeechChunks = 2,
            SilenceTimeoutMs = 200,
            PreRollMs = 0,
        });
        using var vad = new SmartTurnVad(inner, detector, new SmartTurnOptions
        {
            Enabled = true,
            ShortSilenceMs = 200,
            MaxIncompleteSilenceMs = 800,
            CompleteThreshold = 0.50f,
        });

        byte[] voice = VadAndAudioTests.MakeSinePcm16(16000, 100);
        byte[] silence = new byte[3200];

        // 1ère partie de phrase + silence court -> SmartTurn dit incomplet (0.20 < 0.50) -> retenu !
        Assert.False(vad.Feed(voice).SpeechStarted);
        Assert.True(vad.Feed(voice).SpeechStarted);
        Assert.Null(vad.Feed(silence).CompletedUtterance);
        Assert.Null(vad.Feed(silence).CompletedUtterance);
        Assert.True(vad.InSpeech);

        // Suite de la phrase + silence court -> SmartTurn dit complet (0.90 >= 0.50) -> émis fusionné !
        nextProb = 0.90f;
        vad.Feed(voice);
        vad.Feed(voice);
        Assert.Null(vad.Feed(silence).CompletedUtterance);
        VadResult done = vad.Feed(silence);
        Assert.NotNull(done.CompletedUtterance);
        Assert.True(done.CompletedUtterance!.Length > 12800, "Doit contenir les deux segments fusionnés.");
        Assert.False(vad.InSpeech);
    }

    [Fact]
    public async Task LocalModels_GtcrnVoxLockAndSmartTurn_RunCleanlyWhenInstalled()
    {
        var tts = new LocalVoiceServer.Tts.WindowsTtsEngine("Microsoft Hortense Desktop", rate: 0);
        byte[] pcm24 = await tts.SynthesizePcm24kAsync("Bonjour Patate, est-ce que tu aimes les calamars ?", null, CancellationToken.None);
        byte[] pcm16 = PcmAudio.ResampleMono16Bit(pcm24, 24000, 16000);

        if (SherpaSpeechEnhancer.IsGtcrnAvailable(null) && SherpaSpeechEnhancer.IsVoxLockAvailable(null))
        {
            using var enhancer = new SherpaSpeechEnhancer(new EnhancementOptions
            {
                Denoiser = "gtcrn",
                VoxLockEnabled = true,
                NumThreads = 1,
                VoxLockMinEnrollSeconds = 0.5,
            });
            Assert.Equal("gtcrn", enhancer.ActiveMode);

            byte[] gtOut = enhancer.ProcessChunk(pcm16.AsSpan(0, Math.Min(6400, pcm16.Length)));
            Assert.True(gtOut.Length > 0);

            bool activated = enhancer.TryActivateVoxLock(pcm16);
            Assert.True(activated, "VoxLock doit s'activer sur un extrait 16 kHz valide.");
            Assert.Equal("voxlock", enhancer.ActiveMode);

            // Traite plusieurs chunks de 100 ms en streaming VoxLock
            int totalOut = 0;
            for (int off = 0; off + 3200 <= pcm16.Length; off += 3200)
            {
                totalOut += enhancer.ProcessChunk(pcm16.AsSpan(off, 3200)).Length;
            }
            Assert.True(totalOut > 0, "VoxLock streaming doit produire de l'audio de la voix cible.");
        }

        if (SmartTurnOnnxDetector.IsModelAvailable(null))
        {
            using var smartTurn = new SmartTurnOnnxDetector(SmartTurnOnnxDetector.ResolveModelPath(null));
            float prob = smartTurn.PredictCompletionProbability(pcm16);
            Assert.InRange(prob, 0f, 1f);
        }
    }

    [Fact]
    public void SessionSpeakerGuard_AppliesShortUtteranceAndVoxLockToleranceWithoutBreakingRejection()
    {
        float[] aliceRaw = SherpaSpeakerEmbeddingExtractor.NormalizeL2(new float[] { 1f, 0f, 0f, 0f })!;
        // Simule la même voix après VoxLock sur une question courte (~1,2 s) : similarité ~0,26
        float[] aliceVox = SherpaSpeakerEmbeddingExtractor.NormalizeL2(new float[] { 0.26f, 0.9656f, 0f, 0f })!;
        // Autre personne orthogonale : similarité 0,0
        float[] bob = SherpaSpeakerEmbeddingExtractor.NormalizeL2(new float[] { 0f, 0f, 1f, 0f })!;

        float[] nextEmb = aliceRaw;
        var guard = new SessionSpeakerGuard(new DelegateExtractor(_ => nextEmb), new SpeakerLockOptions
        {
            Enabled = true,
            SimilarityThreshold = 0.28f,
            ShortUtteranceThreshold = 0.20f,
            MinEnrollDurationSec = 0.6,
            RelativeProximityRatio = 0.35,
            MaxRelativeProximityFloorRms = 1100.0,
            AllowWakeWordHandoff = true,
            HandoffKeyword = "patate",
            HandoffMinRms = 1000.0,
        });

        byte[] shortUtt = new byte[(int)(1.2 * 32000)]; // 1,2 s (< 1,8 s)
        SpeakerDecision d1 = guard.Evaluate(shortUtt, utteranceRms: 2800, voxLockActive: false);
        Assert.Equal(SpeakerDecisionKind.Accept, d1.Kind);
        Assert.True(guard.CommitSpeaker(d1.Embedding, utteranceRms: 2800));

        // Même voix traitée par VoxLock (sim ~0,26) : acceptée et consolide l'empreinte
        nextEmb = aliceVox;
        SpeakerDecision d2 = guard.Evaluate(shortUtt, utteranceRms: 2400, voxLockActive: true);
        Assert.Equal(SpeakerDecisionKind.Matched, d2.Kind);

        // Autre voix (sim = 0,0) : toujours bloquée (CheckHandoffOnly) même avec VoxLock actif
        nextEmb = bob;
        SpeakerDecision d3 = guard.Evaluate(shortUtt, utteranceRms: 2400, voxLockActive: true);
        Assert.Equal(SpeakerDecisionKind.CheckHandoffOnly, d3.Kind);
    }

    [Fact]
    public void OpenAiCompatibleLlmClient_SkipsThinkingPartsInArrayContent()
    {
        var client = new LocalVoiceServer.Llm.OpenAiCompatibleLlmClient(
            new HttpClient(), "http://127.0.0.1:1", "k", "muse-spark");
        const string json = """
        {
          "choices": [{
            "message": {
              "role": "assistant",
              "content": [
                { "type": "thinking", "text": "Je mets une émotion joyeuse et je réponds vite." },
                { "type": "text", "text": "Salut ! Ça va super bien !" }
              ]
            }
          }]
        }
        """;
        var resp = client.ParseResponse(json);
        Assert.Equal("Salut ! Ça va super bien !", resp.Text);
    }

    private sealed class DelegateTurnDetector : ITurnCompletionDetector
    {
        private readonly Func<byte[], float> _fn;
        public DelegateTurnDetector(Func<byte[], float> fn) => _fn = fn;
        public string Name => "fake-smart-turn";
        public float PredictCompletionProbability(ReadOnlySpan<byte> pcm16k) => _fn(pcm16k.ToArray());
    }

    private sealed class DelegateExtractor : ISpeakerEmbeddingExtractor
    {
        private readonly Func<byte[], float[]?> _fn;
        public DelegateExtractor(Func<byte[], float[]?> fn) => _fn = fn;
        public string Name => "fake-speaker";
        public float[]? ExtractEmbedding(byte[] pcm16k) => _fn(pcm16k);
    }
}
