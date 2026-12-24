using System.Net.WebSockets;
using LocalVoiceServer;
using LocalVoiceServer.Audio;
using LocalVoiceServer.Llm;
using LocalVoiceServer.Session;
using LocalVoiceServer.Stt;
using LocalVoiceServer.Tts;

if (args.Contains("--tts-demo"))
{
    await VoiceServerHost.RunTtsDemoAsync();
    return;
}

int replayIdx = Array.IndexOf(args, "--replay");
if (replayIdx >= 0)
{
    string target = replayIdx + 1 < args.Length ? args[replayIdx + 1] : "";
    var replayConfigBuilder = new ConfigurationBuilder()
        .SetBasePath(File.Exists(Path.Combine(Directory.GetCurrentDirectory(), "appsettings.json"))
            ? Directory.GetCurrentDirectory()
            : AppContext.BaseDirectory)
        .AddJsonFile("appsettings.json", optional: true)
        .AddEnvironmentVariables();
    VoiceServerConfig replayCfg = VoiceServerHost.BindConfig(replayConfigBuilder.Build());
    await VoiceServerHost.RunReplayAsync(target, replayCfg);
    return;
}

WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = File.Exists(Path.Combine(Directory.GetCurrentDirectory(), "appsettings.json"))
        ? Directory.GetCurrentDirectory()
        : AppContext.BaseDirectory,
});
VoiceServerConfig config = VoiceServerHost.BindConfig(builder.Configuration);
builder.WebHost.UseUrls($"http://{config.Server.Host}:{config.Server.Port}");
VoiceServerHost.ConfigureServices(builder.Services, config);

WebApplication app = builder.Build();
VoiceServerHost.ConfigurePipeline(app, config);

app.Logger.LogInformation("LocalVoiceServer prêt sur ws://{Host}:{Port} (health : http://{Host}:{Port}/health)",
    config.Server.Host, config.Server.Port, config.Server.Host, config.Server.Port);

await app.RunAsync();

public static class VoiceServerHost
{
    public static async Task RunTtsDemoAsync()
    {
        const string sample = "Bonjour ! Je m'appelle Patate, ton petit robot compagnon. On joue ensemble ?";
        string temp = Path.GetTempPath();
        if (SherpaTtsEngine.IsModelAvailable(SherpaTtsKind.Supertonic, null))
        {
            using var st = new SherpaTtsEngine(SherpaTtsKind.Supertonic, SherpaTtsEngine.ResolveModelDir(SherpaTtsKind.Supertonic, null), lang: "fr", speakerId: 0, speed: 1.0f, numSteps: 5);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            byte[] pcm = await st.SynthesizePcm24kAsync(sample, null, CancellationToken.None);
            sw.Stop();
            string outPath = Path.Combine(temp, "tts-supertonic.wav");
            await File.WriteAllBytesAsync(outPath, PcmAudio.WrapWav(pcm, PcmAudio.OutputSampleRate));
            Console.WriteLine($"SUPERTONIC (sid=0, fr): {sw.ElapsedMilliseconds} ms, {pcm.Length / 48000.0:F2} s -> {outPath}");
        }
        if (SherpaTtsEngine.IsModelAvailable(SherpaTtsKind.Kokoro, null))
        {
            using var kk = new SherpaTtsEngine(SherpaTtsKind.Kokoro, SherpaTtsEngine.ResolveModelDir(SherpaTtsKind.Kokoro, null), lang: "fr", speakerId: 31, speed: 1.0f);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            byte[] pcm = await kk.SynthesizePcm24kAsync(sample, null, CancellationToken.None);
            sw.Stop();
            string outPath = Path.Combine(temp, "tts-kokoro.wav");
            await File.WriteAllBytesAsync(outPath, PcmAudio.WrapWav(pcm, PcmAudio.OutputSampleRate));
            Console.WriteLine($"KOKORO (ff_siwis sid=31, fr): {sw.ElapsedMilliseconds} ms, {pcm.Length / 48000.0:F2} s -> {outPath}");
        }
    }

    public static async Task RunReplayAsync(string targetPath, VoiceServerConfig config)
    {
        string wavPath = targetPath;
        if (string.IsNullOrWhiteSpace(wavPath))
        {
            string root = string.IsNullOrWhiteSpace(config.Recording.Directory)
                ? SessionRecorder.DefaultRootDir
                : config.Recording.Directory.Trim();
            if (Directory.Exists(root))
            {
                string? latest = Directory.GetDirectories(root, "session-*")
                    .OrderByDescending(d => Directory.GetCreationTimeUtc(d))
                    .FirstOrDefault();
                if (latest is not null)
                {
                    wavPath = Path.Combine(latest, "raw-mic.wav");
                }
            }
        }
        else if (Directory.Exists(wavPath))
        {
            wavPath = Path.Combine(wavPath, "raw-mic.wav");
        }

        if (string.IsNullOrWhiteSpace(wavPath) || !File.Exists(wavPath))
        {
            Console.WriteLine($"Fichier WAV introuvable pour --replay : '{wavPath}'.");
            return;
        }

        byte[] wav;
        using (var fs = new FileStream(wavPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        using (var ms = new MemoryStream())
        {
            await fs.CopyToAsync(ms);
            wav = ms.ToArray();
        }
        byte[] pcm = PcmAudio.ExtractPcmFromWav(wav, out int rate);
        if (rate != PcmAudio.InputSampleRate)
        {
            pcm = PcmAudio.ResampleMono16Bit(pcm, rate, PcmAudio.InputSampleRate);
        }

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        ITurnCompletionDetector? smartTurn = config.SmartTurn.Enabled && SmartTurnOnnxDetector.IsModelAvailable(config.SmartTurn.ModelPath)
            ? new SmartTurnOnnxDetector(SmartTurnOnnxDetector.ResolveModelPath(config.SmartTurn.ModelPath))
            : null;
        ISessionAudioEnhancer? enhancer = (config.Enhancement.VoxLockEnabled || !string.Equals(config.Enhancement.Denoiser, "off", StringComparison.OrdinalIgnoreCase))
            ? new SherpaSpeechEnhancer(config.Enhancement)
            : null;
        IVad vad = VadFactory.Create(config.Vad, config.SmartTurn, smartTurn);
        ISttEngine stt = SttFactory.Create(config.Stt, config.GeminiApiKey, http);
        ISpeakerEmbeddingExtractor? spkExt = config.SpeakerLock.Enabled && SherpaSpeakerEmbeddingExtractor.IsModelAvailable(config.SpeakerLock.ModelPath)
            ? new SherpaSpeakerEmbeddingExtractor(
                SherpaSpeakerEmbeddingExtractor.ResolveModelPath(config.SpeakerLock.ModelPath),
                config.SpeakerLock.NumThreads)
            : null;
        var guard = new SessionSpeakerGuard(spkExt, config.SpeakerLock);

        try
        {
            Console.WriteLine($"=== REPLAY : {wavPath} ({pcm.Length / 32000.0:F1} s) ===");
            Console.WriteLine($"Enhancer={enhancer?.ActiveMode ?? "off"} (VoxLock={config.Enhancement.VoxLockEnabled}) | VAD={vad.Name} (thr={config.Vad.SileroThreshold}, minRms={config.Vad.MinSpeechRms}) | STT={stt.Name} | SpeakerLock={(guard.IsEnabled ? spkExt!.Name : "off")}");

            const int chunkBytes = 3200; // 100 ms @ 16 kHz
            int uttIdx = 0;

            async Task ProcessUtterance(byte[] utt, double tSec)
            {
                uttIdx++;
                double dur = utt.Length / 32000.0;
                double rms = PcmAudio.ComputeRms(utt);
                if (config.Vad.MinSpeechRms > 0 && rms < config.Vad.MinSpeechRms)
                {
                    Console.WriteLine($"[{tSec,6:F1}s] #{uttIdx:D2} ({dur:F2}s, RMS={rms:F0}, enh={enhancer?.ActiveMode ?? "off"}) -> IGNORÉ (RMS < {config.Vad.MinSpeechRms})");
                    return;
                }
                SpeakerDecision dec = guard.Evaluate(utt, rms);
                if (dec.Kind == SpeakerDecisionKind.RejectedTooFar)
                {
                    Console.WriteLine($"[{tSec,6:F1}s] #{uttIdx:D2} ({dur:F2}s, RMS={rms:F0}, enh={enhancer?.ActiveMode ?? "off"}) -> REJETÉ PROXIMITÉ (< {dec.MinProximityRms:F0}, réf={guard.ReferenceRms:F0})");
                    return;
                }
                if (dec.Kind == SpeakerDecisionKind.RejectedDifferentSpeaker)
                {
                    Console.WriteLine($"[{tSec,6:F1}s] #{uttIdx:D2} ({dur:F2}s, RMS={rms:F0}, enh={enhancer?.ActiveMode ?? "off"}) -> REJETÉ AUTRE VOIX (score={dec.Similarity:F2})");
                    return;
                }
                var sw = System.Diagnostics.Stopwatch.StartNew();
                string? text = await stt.TranscribeAsync(utt, CancellationToken.None);
                sw.Stop();
                if (string.IsNullOrWhiteSpace(text))
                {
                    Console.WriteLine($"[{tSec,6:F1}s] #{uttIdx:D2} ({dur:F2}s, RMS={rms:F0}, {sw.ElapsedMilliseconds}ms, enh={enhancer?.ActiveMode ?? "off"}) -> (rien)");
                    return;
                }
                if (dec.Kind == SpeakerDecisionKind.CheckHandoffOnly)
                {
                    if (!guard.MatchesHandoffKeyword(text))
                    {
                        Console.WriteLine($"[{tSec,6:F1}s] #{uttIdx:D2} ({dur:F2}s, RMS={rms:F0}, score={dec.Similarity:F2}) -> REJETÉ AUTRE VOIX SANS MOT-CLÉ : '{text}'");
                        return;
                    }
                    guard.CommitSpeaker(dec.Embedding, rms, forceReplace: true);
                    Console.WriteLine($"[{tSec,6:F1}s] #{uttIdx:D2} ({dur:F2}s, RMS={rms:F0}, {sw.ElapsedMilliseconds}ms) -> [REPRISE MAIN] '{text}'");
                    return;
                }
                bool lockedNow = guard.CommitSpeaker(dec.Embedding, rms);
                bool voxNow = enhancer is { IsVoxLockActive: false } && enhancer.TryActivateVoxLock(utt);
                string tag = lockedNow ? "LOCK" : (dec.Similarity.HasValue ? $"OK spk={dec.Similarity:F2}" : "OK");
                if (voxNow)
                {
                    tag += "+VOXLOCK";
                }
                Console.WriteLine($"[{tSec,6:F1}s] #{uttIdx:D2} ({dur:F2}s, RMS={rms:F0}, {sw.ElapsedMilliseconds}ms, enh={enhancer?.ActiveMode ?? "off"}) -> [{tag}] '{text}'");
            }

            for (int off = 0; off < pcm.Length; off += chunkBytes)
            {
                int len = Math.Min(chunkBytes, pcm.Length - off);
                byte[] processed = enhancer is not null
                    ? enhancer.ProcessChunk(pcm.AsSpan(off, len))
                    : pcm.AsSpan(off, len).ToArray();
                if (processed.Length < 2)
                {
                    continue;
                }
                VadResult res = vad.Feed(processed);
                if (res.CompletedUtterance is { Length: > 0 } utt)
                {
                    await ProcessUtterance(utt, (off + len) / 32000.0);
                }
            }
            if (vad.Flush() is { Length: > 0 } tail)
            {
                await ProcessUtterance(tail, pcm.Length / 32000.0);
            }
            Console.WriteLine($"=== Fin replay ({uttIdx} énoncés) ===");
        }
        finally
        {
            (vad as IDisposable)?.Dispose();
            enhancer?.Dispose();
            (smartTurn as IDisposable)?.Dispose();
            (stt as IDisposable)?.Dispose();
            (spkExt as IDisposable)?.Dispose();
        }
    }

    public static VoiceServerConfig BindConfig(IConfiguration configuration)
    {
        var config = new VoiceServerConfig();
        configuration.GetSection("Server").Bind(config.Server);
        configuration.GetSection("Vad").Bind(config.Vad);
        configuration.GetSection("Enhancement").Bind(config.Enhancement);
        configuration.GetSection("SmartTurn").Bind(config.SmartTurn);
        configuration.GetSection("SpeakerLock").Bind(config.SpeakerLock);
        configuration.GetSection("Recording").Bind(config.Recording);
        configuration.GetSection("Stt").Bind(config.Stt);
        configuration.GetSection("Llm").Bind(config.Llm);
        configuration.GetSection("Tts").Bind(config.Tts);
        config.GeminiApiKey = GeminiApiKeyResolver.Resolve(configuration["Gemini:ApiKey"]);
        config.MetaApiKey = MetaApiKeyResolver.Resolve(configuration["Meta:ApiKey"]);
        return config;
    }

    public static void ConfigureServices(IServiceCollection services, VoiceServerConfig config)
    {
        services.AddSingleton(config);
        services.AddSingleton(_ => new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(Math.Max(10, config.Llm.TimeoutSeconds)),
        });
        if (config.SmartTurn.Enabled && SmartTurnOnnxDetector.IsModelAvailable(config.SmartTurn.ModelPath))
        {
            services.AddSingleton<ITurnCompletionDetector>(_ =>
                new SmartTurnOnnxDetector(SmartTurnOnnxDetector.ResolveModelPath(config.SmartTurn.ModelPath)));
        }
        services.AddTransient<IVad>(sp =>
            VadFactory.Create(
                config.Vad,
                config.SmartTurn,
                sp.GetService<ITurnCompletionDetector>(),
                sp.GetService<ILoggerFactory>()?.CreateLogger<SmartTurnVad>()));
        if (config.Enhancement.VoxLockEnabled
            || !string.Equals(config.Enhancement.Denoiser, "off", StringComparison.OrdinalIgnoreCase))
        {
            services.AddTransient<ISessionAudioEnhancer>(sp =>
                new SherpaSpeechEnhancer(
                    config.Enhancement,
                    sp.GetService<ILoggerFactory>()?.CreateLogger<SherpaSpeechEnhancer>()));
        }
        if (config.SpeakerLock.Enabled && SherpaSpeakerEmbeddingExtractor.IsModelAvailable(config.SpeakerLock.ModelPath))
        {
            services.AddSingleton<ISpeakerEmbeddingExtractor>(_ =>
                new SherpaSpeakerEmbeddingExtractor(
                    SherpaSpeakerEmbeddingExtractor.ResolveModelPath(config.SpeakerLock.ModelPath),
                    config.SpeakerLock.NumThreads));
        }
        services.AddSingleton<ISttEngine>(sp =>
            SttFactory.Create(config.Stt, config.GeminiApiKey, sp.GetRequiredService<HttpClient>(), sp.GetService<ILoggerFactory>()));
        services.AddSingleton<ILlmClient>(sp =>
            LlmFactory.Create(config.Llm, config.GeminiApiKey, config.MetaApiKey, sp.GetRequiredService<HttpClient>(), sp.GetService<ILoggerFactory>()));
        services.AddSingleton<ITtsEngine>(sp =>
            TtsFactory.Create(config.Tts, config.GeminiApiKey, sp.GetRequiredService<HttpClient>(), sp.GetService<ILoggerFactory>()));
        services.AddSingleton<ToolAckAudioCache>();
        services.AddTransient<VoiceSessionHandler>();
    }

    public static void ConfigurePipeline(WebApplication app, VoiceServerConfig config)
    {
        app.Lifetime.ApplicationStarted.Register(() =>
        {
            ITtsEngine? tts = app.Services.GetService<ITtsEngine>();
            if (tts is IWarmupTtsEngine warmup)
            {
                warmup.StartWarmupInBackground();
                ToolAckAudioCache? ackCache = app.Services.GetService<ToolAckAudioCache>();
                ILogger? ackLogger = app.Services.GetService<ILoggerFactory>()?.CreateLogger<ToolAckAudioCache>();
                if (ackCache is not null)
                {
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            // Laisse le démarrage/préchauffage du serveur TTS s'initier avant de pré-cacher les fillers.
                            await Task.Delay(TimeSpan.FromSeconds(2), app.Lifetime.ApplicationStopping).ConfigureAwait(false);
                            await ackCache.PrewarmDefaultPhrasesAsync(tts, voiceHint: null, ackLogger, app.Lifetime.ApplicationStopping).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                        }
                    });
                }
            }
        });

        app.UseWebSockets(new WebSocketOptions
        {
            KeepAliveInterval = TimeSpan.FromSeconds(20),
        });

        app.MapGet("/health", (IVad vad, ISttEngine stt, ILlmClient llm, ITtsEngine tts, IServiceProvider sp) =>
        {
            string vadName = vad.Name;
            if (vad is IDisposable d)
            {
                d.Dispose();
            }
            ISpeakerEmbeddingExtractor? spk = sp.GetService<ISpeakerEmbeddingExtractor>();
            ITurnCompletionDetector? st = sp.GetService<ITurnCompletionDetector>();
            return Results.Ok(new
            {
                status = "ok",
                listen = $"ws://{config.Server.Host}:{config.Server.Port}",
                vad = vadName,
                enhancement = SherpaSpeechEnhancer.DescribeCapabilities(config.Enhancement),
                smartTurn = config.SmartTurn.Enabled && st is not null ? st.Name : "off",
                sileroThreshold = config.Vad.SileroThreshold,
                minSpeechDurationSec = config.Vad.MinSpeechDurationSec,
                autoGain = config.Vad.AutoGain,
                allowBargeIn = config.Vad.AllowBargeIn,
                speakerLock = config.SpeakerLock.Enabled && spk is not null ? spk.Name : "off",
                recording = config.Recording.Enabled,
                stt = stt.Name,
                llm = llm.Name,
                allowIgnoreResponse = config.Llm.AllowIgnoreResponse,
                think = config.Llm.Think,
                visionProvider = config.Llm.VisionProvider,
                tts = tts.Name,
                ttsProvider = config.Tts.Provider,
                ttsFallback = config.Tts.FallbackProvider,
                geminiKeyConfigured = !string.IsNullOrWhiteSpace(config.GeminiApiKey),
                metaKeyConfigured = !string.IsNullOrWhiteSpace(config.MetaApiKey),
            });
        });

        app.MapPost("/api/tts", async (HttpContext ctx, ITtsEngine tts) =>
        {
            using var doc = await System.Text.Json.JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted).ConfigureAwait(false);
            string text = doc.RootElement.TryGetProperty("text", out var tEl) ? (tEl.GetString() ?? "") : "";
            string? voice = doc.RootElement.TryGetProperty("voice", out var vEl) ? vEl.GetString() : null;
            string cleaned = VoiceSessionHandler.CleanForTts(text);
            if (string.IsNullOrWhiteSpace(cleaned))
            {
                return Results.BadRequest(new { error = "text requis" });
            }
            byte[] pcm24k = await tts.SynthesizePcm24kAsync(cleaned, voice, ctx.RequestAborted).ConfigureAwait(false);
            byte[] wav = PcmAudio.WrapWav(pcm24k, PcmAudio.OutputSampleRate);
            return Results.File(wav, "audio/wav");
        });

        // Accepte les connexions WebSocket sur /, /ws et le chemin Google BidiGenerateContent.
        app.Use(async (context, next) =>
        {
            if (context.WebSockets.IsWebSocketRequest)
            {
                using WebSocket socket = await context.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
                VoiceSessionHandler handler = context.RequestServices.GetRequiredService<VoiceSessionHandler>();
                await handler.RunAsync(socket, context.RequestAborted).ConfigureAwait(false);
                return;
            }
            await next().ConfigureAwait(false);
        });
    }
}
