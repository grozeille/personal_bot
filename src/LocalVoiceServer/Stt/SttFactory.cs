namespace LocalVoiceServer.Stt;

/// <summary>
/// STT avec repli automatique (ex. Whisper HTTP ou Gemini → Windows SAPI hors-ligne).
/// </summary>
public sealed class FallbackSttEngine : ISttEngine
{
    private readonly ISttEngine _primary;
    private readonly ISttEngine _fallback;
    private readonly ILogger<FallbackSttEngine>? _logger;

    public FallbackSttEngine(ISttEngine primary, ISttEngine fallback, ILogger<FallbackSttEngine>? logger = null)
    {
        _primary = primary;
        _fallback = fallback;
        _logger = logger;
    }

    public string Name => $"{_primary.Name} -> fallback:{_fallback.Name}";

    public async Task<string?> TranscribeAsync(byte[] pcm16k, CancellationToken ct)
    {
        try
        {
            return await _primary.TranscribeAsync(pcm16k, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.LogWarning("STT principal ({Primary}) en échec ({Reason}), repli vers {Fallback}.",
                _primary.Name, ex.Message, _fallback.Name);
            return await _fallback.TranscribeAsync(pcm16k, ct).ConfigureAwait(false);
        }
    }
}

public static class SttFactory
{
    public static ISttEngine Create(
        SttOptions options,
        string? geminiApiKey,
        HttpClient http,
        ILoggerFactory? loggerFactory = null)
    {
        string provider = (options.Provider ?? "auto").Trim().ToLowerInvariant();
        return provider switch
        {
            "whisper" or "whisper_local" or "sherpa_whisper" when SherpaWhisperSttEngine.IsModelAvailable(options.ModelDir) =>
                new SherpaWhisperSttEngine(
                    SherpaWhisperSttEngine.ResolveModelDir(options.ModelDir),
                    options.Language,
                    options.NumThreads),
            "parakeet" when SherpaParakeetSttEngine.IsModelAvailable(options.ModelDir) =>
                new SherpaParakeetSttEngine(
                    SherpaParakeetSttEngine.ResolveModelDir(options.ModelDir),
                    options.NumThreads),
            "whisper_http" when !string.IsNullOrWhiteSpace(options.WhisperUrl) =>
                new WhisperHttpSttEngine(http, options.WhisperUrl, options.WhisperModel, options.Language),
            "gemini" when !string.IsNullOrWhiteSpace(geminiApiKey) =>
                new GeminiSttEngine(http, geminiApiKey, options.GeminiModel),
            "windows" =>
                new WindowsSttEngine(options.Language),
            "auto" => CreateAuto(options, geminiApiKey, http, loggerFactory),
            _ => CreateAuto(options, geminiApiKey, http, loggerFactory),
        };
    }

    private static ISttEngine CreateAuto(
        SttOptions options,
        string? geminiApiKey,
        HttpClient http,
        ILoggerFactory? loggerFactory)
    {
        var fallback = new WindowsSttEngine(options.Language);
        ILogger<FallbackSttEngine>? log = loggerFactory?.CreateLogger<FallbackSttEngine>();
        if (SherpaWhisperSttEngine.IsModelAvailable(options.ModelDir))
        {
            var whisper = new SherpaWhisperSttEngine(
                SherpaWhisperSttEngine.ResolveModelDir(options.ModelDir),
                options.Language,
                options.NumThreads);
            return new FallbackSttEngine(whisper, fallback, log);
        }
        if (SherpaParakeetSttEngine.IsModelAvailable(options.ModelDir))
        {
            var parakeet = new SherpaParakeetSttEngine(
                SherpaParakeetSttEngine.ResolveModelDir(options.ModelDir),
                options.NumThreads);
            return new FallbackSttEngine(parakeet, fallback, log);
        }
        if (!string.IsNullOrWhiteSpace(options.WhisperUrl))
        {
            var whisper = new WhisperHttpSttEngine(http, options.WhisperUrl, options.WhisperModel, options.Language);
            return new FallbackSttEngine(whisper, fallback, log);
        }
        if (!string.IsNullOrWhiteSpace(geminiApiKey))
        {
            var gemini = new GeminiSttEngine(http, geminiApiKey, options.GeminiModel);
            return new FallbackSttEngine(gemini, fallback, log);
        }
        return fallback;
    }
}
