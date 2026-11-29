namespace LocalVoiceServer.Tts;

/// <summary>
/// Moteur TTS avec repli automatique (ex. qwen_rust GPU ou gemini Cloud -> piper CPU local),
/// avec refroidissement temporaire si le moteur principal échoue, et prise en charge du streaming.
/// </summary>
public sealed class FallbackTtsEngine : IStreamingTtsEngine, IWarmupTtsEngine, IDisposable
{
    private readonly ITtsEngine _primary;
    private readonly ITtsEngine _fallback;
    private readonly TimeSpan _cooldown;
    private readonly ILogger<FallbackTtsEngine>? _logger;
    private DateTime _primarySkipUntil = DateTime.MinValue;

    public FallbackTtsEngine(
        ITtsEngine primary,
        ITtsEngine fallback,
        ILogger<FallbackTtsEngine>? logger = null,
        TimeSpan? cooldown = null)
    {
        _primary = primary;
        _fallback = fallback;
        _logger = logger;
        _cooldown = cooldown ?? TimeSpan.FromSeconds(120);
    }

    public string Name => $"{_primary.Name} -> fallback:{_fallback.Name}";

    public void StartWarmupInBackground()
    {
        if (_primary is IWarmupTtsEngine w1)
        {
            w1.StartWarmupInBackground();
        }
    }

    public async Task<byte[]> SynthesizePcm24kAsync(string text, string? voiceHint, CancellationToken ct)
    {
        if (DateTime.UtcNow < _primarySkipUntil)
        {
            return await _fallback.SynthesizePcm24kAsync(text, voiceHint, ct).ConfigureAwait(false);
        }
        try
        {
            return await _primary.SynthesizePcm24kAsync(text, voiceHint, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _primarySkipUntil = DateTime.UtcNow + _cooldown;
            _logger?.LogWarning("TTS principal ({Primary}) en échec ({Reason}), repli vers {Fallback} pendant {Sec} s.",
                _primary.Name, ex.Message, _fallback.Name, (int)_cooldown.TotalSeconds);
            return await _fallback.SynthesizePcm24kAsync(text, voiceHint, ct).ConfigureAwait(false);
        }
    }

    public async Task<int> SynthesizeStreamingPcm24kAsync(
        string text,
        string? voiceHint,
        Func<byte[], CancellationToken, Task> onChunk,
        CancellationToken ct)
    {
        if (DateTime.UtcNow < _primarySkipUntil)
        {
            return await StreamOrBufferAsync(_fallback, text, voiceHint, onChunk, ct).ConfigureAwait(false);
        }

        int emitted = 0;
        try
        {
            return await StreamOrBufferAsync(
                _primary,
                text,
                voiceHint,
                async (chunk, token) =>
                {
                    emitted += chunk.Length;
                    await onChunk(chunk, token).ConfigureAwait(false);
                },
                ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && emitted == 0)
        {
            _primarySkipUntil = DateTime.UtcNow + _cooldown;
            _logger?.LogWarning("TTS streaming ({Primary}) en échec avant 1er son ({Reason}), repli vers {Fallback} pendant {Sec} s.",
                _primary.Name, ex.Message, _fallback.Name, (int)_cooldown.TotalSeconds);
            return await StreamOrBufferAsync(_fallback, text, voiceHint, onChunk, ct).ConfigureAwait(false);
        }
    }

    private static async Task<int> StreamOrBufferAsync(
        ITtsEngine engine,
        string text,
        string? voiceHint,
        Func<byte[], CancellationToken, Task> onChunk,
        CancellationToken ct)
    {
        if (engine is IStreamingTtsEngine streaming)
        {
            return await streaming.SynthesizeStreamingPcm24kAsync(text, voiceHint, onChunk, ct).ConfigureAwait(false);
        }
        byte[] pcm = await engine.SynthesizePcm24kAsync(text, voiceHint, ct).ConfigureAwait(false);
        if (pcm.Length > 0)
        {
            await onChunk(pcm, ct).ConfigureAwait(false);
        }
        return pcm.Length;
    }

    public void Dispose()
    {
        if (_primary is IDisposable d1)
        {
            d1.Dispose();
        }
        if (_fallback is IDisposable d2)
        {
            d2.Dispose();
        }
    }
}

public static class TtsFactory
{
    public static ITtsEngine Create(
        TtsOptions options,
        string? geminiApiKey,
        HttpClient http,
        ILoggerFactory? loggerFactory = null)
    {
        string primaryName = NormalizeProvider(options.Provider);
        ITtsEngine primary = CreateSingle(primaryName, options, geminiApiKey, http, loggerFactory);

        string fallbackName = NormalizeProvider(options.FallbackProvider, defaultIfEmpty: "");
        if (fallbackName.Length > 0 && fallbackName != primaryName)
        {
            ITtsEngine fallback = CreateSingle(fallbackName, options, geminiApiKey, http, loggerFactory);
            if (fallback.Name != primary.Name)
            {
                return new FallbackTtsEngine(primary, fallback, loggerFactory?.CreateLogger<FallbackTtsEngine>());
            }
            if (fallback is IDisposable d)
            {
                d.Dispose();
            }
        }
        return primary;
    }

    private static string NormalizeProvider(string? raw, string defaultIfEmpty = "auto") =>
        (raw ?? "").Trim().ToLowerInvariant() switch
        {
            "" => defaultIfEmpty,
            "gpu" or "qwen" or "qwen3" or "qwen_candle" or "qwen3_rust" => "qwen_rust",
            "cpu" => "piper",
            "cloud" => "gemini",
            string other => other,
        };

    private static ITtsEngine CreateSingle(
        string provider,
        TtsOptions options,
        string? geminiApiKey,
        HttpClient http,
        ILoggerFactory? loggerFactory)
    {
        return provider switch
        {
            "qwen_rust" when QwenRustTtsEngine.IsAvailable(options.QwenRust) =>
                new QwenRustTtsEngine(http, options.QwenRust, loggerFactory?.CreateLogger<QwenRustTtsEngine>()),
            "piper" when PiperTtsEngine.IsAvailable(options) =>
                CreatePiper(options),
            "gemini" when !string.IsNullOrWhiteSpace(geminiApiKey) =>
                CreateGemini(options, geminiApiKey, http),
            "supertonic" when SherpaTtsEngine.IsModelAvailable(SherpaTtsKind.Supertonic, options.ModelDir) =>
                CreateSherpa(SherpaTtsKind.Supertonic, options),
            "kokoro" when SherpaTtsEngine.IsModelAvailable(SherpaTtsKind.Kokoro, options.ModelDir) =>
                CreateSherpa(SherpaTtsKind.Kokoro, options),
            "sherpa_vits" when SherpaTtsEngine.IsModelAvailable(SherpaTtsKind.Vits, options.ModelDir) =>
                CreateSherpa(SherpaTtsKind.Vits, options),
            "windows" =>
                new WindowsTtsEngine(options.Voice, options.Rate),
            "auto" => CreateAuto(options, loggerFactory, http),
            _ => CreateAuto(options, loggerFactory, http),
        };
    }

    private static ITtsEngine CreateAuto(TtsOptions options, ILoggerFactory? loggerFactory, HttpClient http)
    {
        if (QwenRustTtsEngine.IsAvailable(options.QwenRust))
        {
            return new QwenRustTtsEngine(http, options.QwenRust, loggerFactory?.CreateLogger<QwenRustTtsEngine>());
        }
        if (PiperTtsEngine.IsAvailable(options))
        {
            return CreatePiper(options);
        }
        if (SherpaTtsEngine.IsModelAvailable(SherpaTtsKind.Supertonic, options.ModelDir))
        {
            return CreateSherpa(SherpaTtsKind.Supertonic, options);
        }
        return new WindowsTtsEngine(options.Voice, options.Rate);
    }

    private static PiperTtsEngine CreatePiper(TtsOptions options)
    {
        string exe = PiperTtsEngine.ResolveExePath(options);
        string model = PiperTtsEngine.ResolveModelPath(options);
        int sampleRate = options.Piper.SampleRate > 0 ? options.Piper.SampleRate : options.PiperSampleRate;
        return new PiperTtsEngine(exe, model, sampleRate, options.Piper.SpeakerId, options.Piper.SentenceSilence);
    }

    private static GeminiTtsEngine CreateGemini(TtsOptions options, string apiKey, HttpClient http)
    {
        string model = !string.IsNullOrWhiteSpace(options.Gemini.Model)
            ? options.Gemini.Model
            : (!string.IsNullOrWhiteSpace(options.GeminiModel) ? options.GeminiModel : "gemini-3.8-flash-lite-tts");
        string voice = !string.IsNullOrWhiteSpace(options.Gemini.Voice)
            ? options.Gemini.Voice
            : (!string.IsNullOrWhiteSpace(options.GeminiVoice) ? options.GeminiVoice : "Puck");
        return new GeminiTtsEngine(http, apiKey, model, voice, options.Gemini.OverrideClientVoice);
    }

    private static SherpaTtsEngine CreateSherpa(SherpaTtsKind kind, TtsOptions options) =>
        new(
            kind,
            SherpaTtsEngine.ResolveModelDir(kind, options.ModelDir),
            options.Language,
            options.SpeakerId,
            options.Speed,
            options.NumSteps,
            options.NumThreads);
}
