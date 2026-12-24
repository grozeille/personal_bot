using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace LocalVoiceServer.Llm;

/// <summary>
/// Client LLM compatible OpenAI (/chat/completions) : Meta Model API (Muse Spark),
/// OpenRouter, Groq, etc. Supporte les tool calls natifs, le paramètre optionnel
/// reasoning_effort et le contrôle strict de l'envoi d'images (désactivé par défaut
/// lorsque la vision est routée en local sur Ollama).
/// </summary>
public sealed class OpenAiCompatibleLlmClient : ILlmClient
{
    public const string MetaBaseUrl = "https://api.meta.ai/v1";
    public const string DefaultMetaModel = "muse-spark-1.3-contributor";

    private readonly HttpClient _http;
    private readonly string _baseUrl;
    private readonly string _apiKey;
    private readonly string _model;
    private readonly string _providerLabel;
    private readonly bool _think;
    private readonly string? _reasoningEffort;
    private readonly bool _allowImages;
    private int _callSeq;

    public OpenAiCompatibleLlmClient(
        HttpClient http,
        string baseUrl,
        string apiKey,
        string model,
        string providerLabel = "meta",
        bool think = false,
        string? reasoningEffort = null,
        bool allowImages = false)
    {
        _http = http;
        _baseUrl = baseUrl.TrimEnd('/');
        _apiKey = apiKey;
        _model = model;
        _providerLabel = providerLabel;
        _think = think;
        _reasoningEffort = string.IsNullOrWhiteSpace(reasoningEffort) ? null : reasoningEffort.Trim();
        _allowImages = allowImages;
    }

    public string Name => $"{_providerLabel} ({_model})";

    public async Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken ct)
    {
        string payload = BuildRequestJson(_model, request, _think, _reasoningEffort, _allowImages, _providerLabel);
        string url = $"{_baseUrl}/chat/completions";
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json"),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);

        using HttpResponseMessage response = await _http.SendAsync(req, ct).ConfigureAwait(false);
        string body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            string snippet = body.Length > 300 ? body[..300] + "…" : body;
            throw new HttpRequestException($"{_providerLabel} ({_model}) a répondu {(int)response.StatusCode} : {snippet}");
        }
        return ParseResponse(body);
    }

    internal static string BuildRequestJson(
        string model,
        LlmRequest request,
        bool think,
        string? reasoningEffort,
        bool allowImages,
        string? providerLabel = null)
    {
        var messages = new List<object>();
        if (!string.IsNullOrWhiteSpace(request.SystemPrompt))
        {
            messages.Add(new Dictionary<string, object?>
            {
                ["role"] = "system",
                ["content"] = request.SystemPrompt,
            });
        }

        IReadOnlyList<LlmMessage> sanitized = SanitizeMessagesForOpenAi(request.Messages);
        int currentTurnStart = OllamaLlmClient.FindCurrentTurnStart(sanitized);

        for (int i = 0; i < sanitized.Count; i++)
        {
            LlmMessage msg = sanitized[i];
            bool includeImagesHere = allowImages && i >= currentTurnStart && msg.Images is { Count: > 0 };

            if (msg.Role == "tool")
            {
                var toolMsg = new Dictionary<string, object?>
                {
                    ["role"] = "tool",
                    ["tool_call_id"] = string.IsNullOrWhiteSpace(msg.ToolCallId) ? $"call_{i}" : msg.ToolCallId,
                    ["content"] = msg.Content ?? "",
                };
                messages.Add(toolMsg);

                if (includeImagesHere)
                {
                    // Les images issues d'un outil (take_photo) sont jointes dans un message user multimodal.
                    messages.Add(BuildMultimodalUserMessage(
                        "Voici l'image renvoyée par l'outil. Réponds maintenant à l'enfant.",
                        msg.Images!));
                }
                continue;
            }

            if (msg.Role == "assistant" && msg.ToolCalls is { Count: > 0 })
            {
                messages.Add(new Dictionary<string, object?>
                {
                    ["role"] = "assistant",
                    ["content"] = string.IsNullOrWhiteSpace(msg.Content) ? null : msg.Content,
                    ["tool_calls"] = msg.ToolCalls.Select(tc => new Dictionary<string, object?>
                    {
                        ["id"] = tc.Id,
                        ["type"] = "function",
                        ["function"] = new Dictionary<string, object?>
                        {
                            ["name"] = tc.Name,
                            ["arguments"] = JsonSerializer.Serialize(tc.Args),
                        },
                    }).ToArray(),
                });
                continue;
            }

            if (msg.Role == "user" && includeImagesHere)
            {
                messages.Add(BuildMultimodalUserMessage(msg.Content ?? "", msg.Images!));
                continue;
            }

            messages.Add(new Dictionary<string, object?>
            {
                ["role"] = msg.Role,
                ["content"] = msg.Content ?? "",
            });
        }

        var root = new Dictionary<string, object?>
        {
            ["model"] = model,
            ["messages"] = messages,
        };

        if (request.Tools.Count > 0)
        {
            root["tools"] = request.Tools.Select(OllamaLlmClient.ConvertToolToOllama).ToArray();
        }

        string? effectiveEffort = !string.IsNullOrWhiteSpace(reasoningEffort)
            ? reasoningEffort.Trim()
            : (!think && string.Equals(providerLabel, "meta", StringComparison.OrdinalIgnoreCase)
                ? "minimal"
                : null);
        if (!string.IsNullOrWhiteSpace(effectiveEffort))
        {
            root["reasoning_effort"] = effectiveEffort;
        }

        return JsonSerializer.Serialize(root);
    }

    /// <summary>
    /// Garantit l'invariant strict OpenAI/Meta : chaque message role='tool' correspond à un
    /// assistant(tool_calls) immédiatement précédent, et chaque assistant(tool_calls) possède
    /// bien toutes ses réponses role='tool' juste après.
    /// </summary>
    internal static IReadOnlyList<LlmMessage> SanitizeMessagesForOpenAi(IReadOnlyList<LlmMessage> source)
    {
        var result = new List<LlmMessage>(source.Count);
        int i = 0;
        while (i < source.Count)
        {
            LlmMessage msg = source[i];
            if (msg.Role == "tool")
            {
                // Message 'tool' orphelin (sans assistant(tool_calls) parent) -> ignoré.
                i++;
                continue;
            }

            if (msg.Role == "assistant" && msg.ToolCalls is { Count: > 0 })
            {
                var expectedIds = new HashSet<string>(msg.ToolCalls.Select(tc => tc.Id), StringComparer.Ordinal);
                var followingTools = new List<LlmMessage>();
                int j = i + 1;
                while (j < source.Count && source[j].Role == "tool")
                {
                    if (!string.IsNullOrWhiteSpace(source[j].ToolCallId)
                        && expectedIds.Contains(source[j].ToolCallId!))
                    {
                        followingTools.Add(source[j]);
                    }
                    j++;
                }

                var answeredIds = new HashSet<string>(
                    followingTools.Select(t => t.ToolCallId!).Where(id => !string.IsNullOrWhiteSpace(id)),
                    StringComparer.Ordinal);

                if (answeredIds.Count == expectedIds.Count)
                {
                    result.Add(msg);
                    result.AddRange(followingTools);
                }
                else if (answeredIds.Count > 0)
                {
                    var matchedCalls = msg.ToolCalls.Where(tc => answeredIds.Contains(tc.Id)).ToList();
                    result.Add(msg with { ToolCalls = matchedCalls });
                    result.AddRange(followingTools);
                }
                else if (!string.IsNullOrWhiteSpace(msg.Content))
                {
                    result.Add(msg with { ToolCalls = null });
                }

                i = j;
                continue;
            }

            result.Add(msg);
            i++;
        }
        return result;
    }

    private static Dictionary<string, object?> BuildMultimodalUserMessage(string text, IReadOnlyList<byte[]> images)
    {
        var parts = new List<object>();
        if (!string.IsNullOrWhiteSpace(text))
        {
            parts.Add(new Dictionary<string, object?>
            {
                ["type"] = "text",
                ["text"] = text,
            });
        }
        foreach (byte[] img in images)
        {
            parts.Add(new Dictionary<string, object?>
            {
                ["type"] = "image_url",
                ["image_url"] = new Dictionary<string, object?>
                {
                    ["url"] = "data:image/jpeg;base64," + Convert.ToBase64String(img),
                },
            });
        }
        return new Dictionary<string, object?>
        {
            ["role"] = "user",
            ["content"] = parts,
        };
    }

    internal LlmResponse ParseResponse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("choices", out JsonElement choices)
            || choices.ValueKind != JsonValueKind.Array
            || choices.GetArrayLength() == 0)
        {
            return new LlmResponse("", Array.Empty<LlmToolCall>(), $"{_providerLabel}:{_model}");
        }

        JsonElement message = choices[0].GetProperty("message");
        string rawText = "";
        if (message.TryGetProperty("content", out JsonElement contentEl))
        {
            if (contentEl.ValueKind == JsonValueKind.String)
            {
                rawText = contentEl.GetString() ?? "";
            }
            else if (contentEl.ValueKind == JsonValueKind.Array)
            {
                var sb = new StringBuilder();
                foreach (JsonElement part in contentEl.EnumerateArray())
                {
                    // Ignorer les blocs de raisonnement interne (ex. type="thinking" / "reasoning").
                    if (part.TryGetProperty("type", out JsonElement typeEl)
                        && typeEl.ValueKind == JsonValueKind.String
                        && typeEl.GetString() is { Length: > 0 } partType
                        && !string.Equals(partType, "text", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(partType, "output_text", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    if (part.TryGetProperty("text", out JsonElement textEl)
                        && textEl.ValueKind == JsonValueKind.String
                        && textEl.GetString() is { Length: > 0 } chunk)
                    {
                        if (sb.Length > 0 && !char.IsWhiteSpace(sb[^1]) && !char.IsWhiteSpace(chunk[0]))
                        {
                            sb.Append(' ');
                        }
                        sb.Append(chunk);
                    }
                }
                rawText = sb.ToString();
            }
        }
        string cleanText = OllamaLlmClient.StripThinkBlocks(rawText).Trim();

        var calls = new List<LlmToolCall>();
        if (message.TryGetProperty("tool_calls", out JsonElement tcArray)
            && tcArray.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement tc in tcArray.EnumerateArray())
            {
                if (!tc.TryGetProperty("function", out JsonElement fn))
                {
                    continue;
                }
                string name = fn.TryGetProperty("name", out JsonElement nameEl)
                    ? nameEl.GetString() ?? ""
                    : "";
                if (string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }
                string id = tc.TryGetProperty("id", out JsonElement idEl)
                    && idEl.GetString() is { Length: > 0 } existingId
                    ? existingId
                    : $"oai_{Interlocked.Increment(ref _callSeq)}";
                var args = OllamaLlmClient.ParseArgs(
                    fn.TryGetProperty("arguments", out JsonElement argsEl) ? argsEl : default);
                calls.Add(new LlmToolCall(id, name, args));
            }
        }
        return new LlmResponse(cleanText, calls, $"{_providerLabel}:{_model}");
    }
}
