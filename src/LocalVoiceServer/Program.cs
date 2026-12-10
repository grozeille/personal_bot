using System.Net.WebSockets;
using LocalVoiceServer;
using LocalVoiceServer.Audio;
using LocalVoiceServer.Charm;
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
        configuration.GetSection("Charm").Bind(config.Charm);
        config.GeminiApiKey = GeminiApiKeyResolver.Resolve(configuration["Gemini:ApiKey"]);
        config.MetaApiKey = MetaApiKeyResolver.Resolve(configuration["Meta:ApiKey"]);
        return config;
    }

    public static void ConfigureServices(IServiceCollection services, VoiceServerConfig config)
    {
        services.AddSingleton(config);
        services.AddSingleton(config.Charm);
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

        // Muse Charm : cerveau proactif, tâches de fond, approbations et bus /charm/events.
        services.AddSingleton<ICharmAvatarBridge, CharmAvatarBridge>();
        services.AddSingleton<CharmTaskStore>();
        services.AddSingleton<CharmEventsHub>();
        services.AddSingleton<ApprovalManager>();
        services.AddSingleton<CharmToolExecutor>();
        services.AddSingleton<ProactiveTaskRunner>();
        services.AddHostedService(sp => sp.GetRequiredService<ProactiveTaskRunner>());

        services.AddTransient<VoiceSessionHandler>();
    }

    public static void ConfigurePipeline(WebApplication app, VoiceServerConfig config)
    {
        app.Lifetime.ApplicationStarted.Register(() =>
        {
            if (app.Services.GetService<ITtsEngine>() is IWarmupTtsEngine warmup)
            {
                warmup.StartWarmupInBackground();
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

        // Endpoints REST Muse Charm (/charm/tasks, /charm/profile, /charm/approvals, /charm/ping/test).
        app.MapGet("/charm/tasks", (CharmTaskStore store, bool? activeOnly) =>
            Results.Ok(new { tasks = store.ListTasks(activeOnly ?? false) }));

        app.MapPost("/charm/tasks", async (HttpContext ctx, CharmTaskStore store, CharmEventsHub hub) =>
        {
            using var doc = await System.Text.Json.JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted).ConfigureAwait(false);
            var root = doc.RootElement;
            string kind = root.TryGetProperty("kind", out var kEl) ? (kEl.GetString() ?? "reminder") : "reminder";
            string title = root.TryGetProperty("title", out var tEl) ? (tEl.GetString() ?? "Rappel") : "Rappel";
            string spoken = root.TryGetProperty("spoken_message", out var sEl) ? (sEl.GetString() ?? "") : "";
            string query = root.TryGetProperty("query", out var qEl) ? (qEl.GetString() ?? "") : "";
            string city = root.TryGetProperty("city", out var cEl) ? (cEl.GetString() ?? "") : "";
            DateTime dueUtc = DateTime.UtcNow;
            if (root.TryGetProperty("delay_minutes", out var dmEl) && dmEl.TryGetDouble(out double mins) && mins > 0)
            {
                dueUtc = DateTime.UtcNow.AddMinutes(mins);
            }
            else if (root.TryGetProperty("at_iso", out var isoEl)
                && DateTimeOffset.TryParse(isoEl.GetString(), out DateTimeOffset parsed))
            {
                dueUtc = parsed.UtcDateTime;
            }
            try
            {
                CharmTask created = store.AddTask(new CharmTask
                {
                    Kind = kind,
                    Title = title,
                    SpokenMessage = spoken,
                    Query = query,
                    City = city,
                    DueAtUtc = dueUtc,
                });
                await hub.BroadcastTasksUpdatedAsync(store.ListTasks(activeOnly: true), ctx.RequestAborted).ConfigureAwait(false);
                return Results.Created($"/charm/tasks/{created.Id}", created);
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        app.MapDelete("/charm/tasks/{id}", async (string id, CharmTaskStore store, CharmEventsHub hub, CancellationToken ct) =>
        {
            CharmTask? cancelled = store.CancelTask(id);
            if (cancelled is null)
            {
                return Results.NotFound(new { error = "tâche introuvable" });
            }
            await hub.BroadcastTasksUpdatedAsync(store.ListTasks(activeOnly: true), ct).ConfigureAwait(false);
            return Results.Ok(cancelled);
        });

        app.MapGet("/charm/profile", (CharmTaskStore store) => Results.Ok(store.GetProfile()));

        app.MapPost("/charm/profile", async (HttpContext ctx, CharmTaskStore store, ICharmAvatarBridge bridge) =>
        {
            using var doc = await System.Text.Json.JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted).ConfigureAwait(false);
            var root = doc.RootElement;
            string? avatar = root.TryGetProperty("avatar", out var aEl) ? aEl.GetString() : null;
            string? outfit = root.TryGetProperty("outfit", out var oEl) ? oEl.GetString() : null;
            string? theme = root.TryGetProperty("theme", out var thEl) ? thEl.GetString() : null;
            string? name = root.TryGetProperty("name", out var nEl) ? nEl.GetString() : null;
            string? voice = root.TryGetProperty("voice", out var vEl) ? vEl.GetString() : null;
            CharmProfile updated = store.UpdateProfile(avatar, outfit, theme, name, voice);
            await bridge.SendCustomizeAsync(avatar, outfit, theme, ctx.RequestAborted).ConfigureAwait(false);
            return Results.Ok(updated);
        });

        app.MapGet("/charm/approvals", (ApprovalManager mgr) =>
            Results.Ok(new { pending = mgr.GetPendingApprovals() }));

        app.MapPost("/charm/approvals/{id}/respond", async (string id, HttpContext ctx, ApprovalManager mgr) =>
        {
            using var doc = await System.Text.Json.JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted).ConfigureAwait(false);
            bool approved = doc.RootElement.TryGetProperty("approved", out var apEl) && apEl.ValueKind == System.Text.Json.JsonValueKind.True;
            bool ok = mgr.TryResolve(id, approved);
            return ok ? Results.Ok(new { ok = true, id, approved }) : Results.NotFound(new { ok = false, error = "approbation introuvable ou expirée" });
        });

        app.MapPost("/charm/ping/test", async (HttpContext ctx, CharmEventsHub hub, ICharmAvatarBridge bridge) =>
        {
            string title = "Coucou proactif !";
            string spoken = "Coucou ! Tout fonctionne bien, ton compagnon Muse Charm est bien connecté !";
            using (var reader = new StreamReader(ctx.Request.Body))
            {
                string body = await reader.ReadToEndAsync(ctx.RequestAborted).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(body))
                {
                    using var doc = System.Text.Json.JsonDocument.Parse(body);
                    if (doc.RootElement.TryGetProperty("title", out var tEl) && !string.IsNullOrWhiteSpace(tEl.GetString()))
                        title = tEl.GetString()!;
                    if (doc.RootElement.TryGetProperty("spoken_summary", out var sEl) && !string.IsNullOrWhiteSpace(sEl.GetString()))
                        spoken = sEl.GetString()!;
                }
            }
            string id = $"evt_{Guid.NewGuid():N}"[..10];
            await hub.BroadcastProactivePingAsync(id, "reminder", title, spoken, "happy", "giggle", autoSpeak: false, ctx.RequestAborted).ConfigureAwait(false);
            await bridge.SendAlertAsync(true, "reminder", "normal", ctx.RequestAborted).ConfigureAwait(false);
            return Results.Ok(new { ok = true, id, clients = hub.ConnectedClients });
        });

        // WebSocket dédié /charm/events (bus proactif & approbations) + WebSocket voix sur /, /ws et BidiGenerateContent.
        app.Use(async (context, next) =>
        {
            if (context.WebSockets.IsWebSocketRequest)
            {
                if (context.Request.Path.StartsWithSegments("/charm/events", StringComparison.OrdinalIgnoreCase))
                {
                    using WebSocket charmSocket = await context.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
                    CharmEventsHub hub = context.RequestServices.GetRequiredService<CharmEventsHub>();
                    await hub.HandleConnectionAsync(charmSocket, context.RequestAborted).ConfigureAwait(false);
                    return;
                }

                using WebSocket socket = await context.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
                VoiceSessionHandler handler = context.RequestServices.GetRequiredService<VoiceSessionHandler>();
                await handler.RunAsync(socket, context.RequestAborted).ConfigureAwait(false);
                return;
            }
            await next().ConfigureAwait(false);
        });
    }
}
