namespace LocalVoiceServer.Llm;

/// <summary>
/// Client LLM hybride : tente le modèle local (Ollama) en priorité, puis
/// bascule sur le repli cloud (Gemini) en cas d'indisponibilité ou d'erreur,
/// avec une période de refroidissement pour éviter de retenter un Ollama KO à chaque tour.
/// </summary>
public sealed class HybridLlmClient : ILlmClient
{
    private readonly ILlmClient _primary;
    private readonly ILlmClient? _fallback;
    private readonly TimeSpan _cooldown;
    private readonly ILogger<HybridLlmClient>? _logger;
    private DateTime _primarySkipUntil = DateTime.MinValue;

    public HybridLlmClient(
        ILlmClient primary,
        ILlmClient? fallback,
        ILogger<HybridLlmClient>? logger = null,
        TimeSpan? cooldown = null)
    {
        _primary = primary;
        _fallback = fallback;
        _logger = logger;
        _cooldown = cooldown ?? TimeSpan.FromSeconds(30);
    }

    public string Name => _fallback is null
        ? _primary.Name
        : $"{_primary.Name} -> fallback:{_fallback.Name}";

    public async Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken ct)
    {
        if (_fallback is not null && DateTime.UtcNow < _primarySkipUntil)
        {
            return await _fallback.CompleteAsync(request, ct).ConfigureAwait(false);
        }
        try
        {
            return await _primary.CompleteAsync(request, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && _fallback is not null)
        {
            _primarySkipUntil = DateTime.UtcNow + _cooldown;
            _logger?.LogWarning("LLM local ({Primary}) en échec ({Reason}), repli vers {Fallback} pendant {Sec} s.",
                _primary.Name, ex.Message, _fallback.Name, (int)_cooldown.TotalSeconds);
            return await _fallback.CompleteAsync(request, ct).ConfigureAwait(false);
        }
    }
}

/// <summary>
/// Route séparément les tours texte (vers le LLM choisi : local, Meta Spark, Gemini)
/// et les tours contenant une image (vers un modèle vision dédié, ex. Ollama en local),
/// tout en retirant les octets d'image de l'historique avant tout envoi au LLM texte.
/// </summary>
public sealed class VisionRoutingLlmClient : ILlmClient
{
    private readonly ILlmClient _textClient;
    private readonly ILlmClient _visionClient;

    public VisionRoutingLlmClient(ILlmClient textClient, ILlmClient visionClient)
    {
        _textClient = textClient;
        _visionClient = visionClient;
    }

    public string Name => $"{_textClient.Name} + vision:{_visionClient.Name}";

    public Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken ct)
    {
        if (OllamaLlmClient.HasPendingImages(request.Messages))
        {
            return _visionClient.CompleteAsync(request, ct);
        }
        LlmRequest textOnly = StripHistoricalImages(request);
        return _textClient.CompleteAsync(textOnly, ct);
    }

    internal static LlmRequest StripHistoricalImages(LlmRequest request)
    {
        if (!request.Messages.Any(m => m.Images is { Count: > 0 }))
        {
            return request;
        }
        var cleaned = request.Messages
            .Select(m => m.Images is { Count: > 0 } ? m with { Images = null } : m)
            .ToList();
        return request with { Messages = cleaned };
    }
}

public static class LlmFactory
{
    public static ILlmClient Create(
        LlmOptions options,
        string? geminiApiKey,
        HttpClient http,
        ILoggerFactory? loggerFactory = null) =>
        Create(options, geminiApiKey, metaApiKey: null, http, loggerFactory);

    public static ILlmClient Create(
        LlmOptions options,
        string? geminiApiKey,
        string? metaApiKey,
        HttpClient http,
        ILoggerFactory? loggerFactory = null)
    {
        string provider = NormalizeProvider(options.Provider);
        string visionProvider = NormalizeVisionProvider(options.VisionProvider, provider);
        bool textAllowsImages = visionProvider == "same" || visionProvider == provider;

        ILlmClient textClient = CreateSingleClient(
            provider, options, geminiApiKey, metaApiKey, http, loggerFactory, allowImages: textAllowsImages);

        if (visionProvider == "same" || visionProvider == provider)
        {
            return textClient;
        }

        ILlmClient visionClient = CreateVisionClient(visionProvider, options, geminiApiKey, metaApiKey, http);
        return new VisionRoutingLlmClient(textClient, visionClient);
    }

    private static string NormalizeProvider(string? raw) => (raw ?? "ollama").Trim().ToLowerInvariant() switch
    {
        "local" => "ollama",
        "meta-spark" or "metaspark" or "spark" or "openai" => "meta",
        "" => "ollama",
        string other => other,
    };

    private static string NormalizeVisionProvider(string? raw, string textProvider) => (raw ?? "").Trim().ToLowerInvariant() switch
    {
        "" => textProvider == "ollama" ? "same" : "ollama",
        "local" => "ollama",
        "meta-spark" or "metaspark" or "spark" or "openai" => "meta",
        string other => other,
    };

    private static string ResolveModel(string? configured, string provider)
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured.Trim();
        }
        return provider switch
        {
            "meta" => OpenAiCompatibleLlmClient.DefaultMetaModel,
            "gemini" => "gemini-3.8-flash",
            _ => "gemma4:12b",
        };
    }

    private static ILlmClient CreateSingleClient(
        string provider,
        LlmOptions options,
        string? geminiApiKey,
        string? metaApiKey,
        HttpClient http,
        ILoggerFactory? loggerFactory,
        bool allowImages)
    {
        string model = ResolveModel(options.Model, provider);
        return provider switch
        {
            "ollama" => new OllamaLlmClient(http, new LlmOptions
            {
                Provider = "ollama",
                Model = model,
                VisionProvider = options.VisionProvider,
                VisionModel = string.IsNullOrWhiteSpace(options.VisionModel) ? model : options.VisionModel,
                Think = options.Think,
                OllamaUrl = options.OllamaUrl,
                NumCtx = options.NumCtx,
                TimeoutSeconds = options.TimeoutSeconds,
                MaxToolRounds = options.MaxToolRounds,
            }),
            "meta" => !string.IsNullOrWhiteSpace(metaApiKey)
                ? new OpenAiCompatibleLlmClient(
                    http,
                    OpenAiCompatibleLlmClient.MetaBaseUrl,
                    metaApiKey,
                    model,
                    providerLabel: "meta",
                    think: options.Think,
                    reasoningEffort: options.ReasoningEffort,
                    allowImages: allowImages)
                : throw new InvalidOperationException(
                    "Llm:Provider=meta mais la clé Meta:ApiKey (ou variable META_API_KEY) est absente."),
            "gemini" => !string.IsNullOrWhiteSpace(geminiApiKey)
                ? new GeminiLlmClient(http, geminiApiKey, model)
                : throw new InvalidOperationException(
                    "Llm:Provider=gemini mais la clé Gemini:ApiKey (ou variable GEMINI_API_KEY) est absente."),
            _ => throw new InvalidOperationException(
                $"Llm:Provider '{options.Provider}' inconnu. Valeurs acceptées : ollama, meta, gemini."),
        };
    }

    private static ILlmClient CreateVisionClient(
        string visionProvider,
        LlmOptions options,
        string? geminiApiKey,
        string? metaApiKey,
        HttpClient http)
    {
        string visionModel = ResolveModel(options.VisionModel, visionProvider);
        return visionProvider switch
        {
            "ollama" => new OllamaLlmClient(http, new LlmOptions
            {
                Provider = "ollama",
                OllamaUrl = options.OllamaUrl,
                Model = visionModel,
                VisionModel = visionModel,
                Think = false,
                NumCtx = options.NumCtx,
                TimeoutSeconds = options.TimeoutSeconds,
                MaxToolRounds = options.MaxToolRounds,
            }),
            "meta" => !string.IsNullOrWhiteSpace(metaApiKey)
                ? new OpenAiCompatibleLlmClient(
                    http,
                    OpenAiCompatibleLlmClient.MetaBaseUrl,
                    metaApiKey,
                    visionModel,
                    providerLabel: "meta",
                    think: false,
                    allowImages: true)
                : throw new InvalidOperationException(
                    "Llm:VisionProvider=meta mais la clé Meta:ApiKey (ou variable META_API_KEY) est absente."),
            "gemini" => !string.IsNullOrWhiteSpace(geminiApiKey)
                ? new GeminiLlmClient(http, geminiApiKey, visionModel)
                : throw new InvalidOperationException(
                    "Llm:VisionProvider=gemini mais la clé Gemini:ApiKey (ou variable GEMINI_API_KEY) est absente."),
            _ => throw new InvalidOperationException(
                $"Llm:VisionProvider '{options.VisionProvider}' inconnu. Valeurs acceptées : ollama, same, meta, gemini."),
        };
    }
}
