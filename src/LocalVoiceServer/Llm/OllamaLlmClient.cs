using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LocalVoiceServer.Llm;

/// <summary>
/// Client Ollama (/api/chat) avec support des tools natifs, mode think=false
/// et routage automatique vers VisionModel lorsqu'une image JPEG est présente.
/// </summary>
public sealed partial class OllamaLlmClient : ILlmClient
{
    private readonly HttpClient _http;
    private readonly LlmOptions _options;
    private int _callSeq;

    public OllamaLlmClient(HttpClient http, LlmOptions options)
    {
        _http = http;
        _options = options;
    }

    public string Name => $"ollama ({_options.Model}" +
        (!string.IsNullOrWhiteSpace(_options.VisionModel) && _options.VisionModel != _options.Model
            ? $" + vision:{_options.VisionModel}"
            : "") + ")";

    public async Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken ct)
    {
        bool hasImages = HasPendingImages(request.Messages);
        bool useDedicatedVision = hasImages
            && !string.IsNullOrWhiteSpace(_options.VisionModel)
            && !string.Equals(_options.VisionModel, _options.Model, StringComparison.OrdinalIgnoreCase);

        string model = useDedicatedVision ? _options.VisionModel : _options.Model;
        bool includeTools = !useDedicatedVision && request.Tools.Count > 0;

        string payload = BuildRequestJson(model, request, includeTools, hasImages, _options.Think, _options.NumCtx);
        string url = $"{_options.OllamaUrl.TrimEnd('/')}/api/chat";
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json"),
        };
        using HttpResponseMessage response = await _http.SendAsync(req, ct).ConfigureAwait(false);
        string body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            string snippet = body.Length > 300 ? body[..300] + "…" : body;
            throw new HttpRequestException($"Ollama ({model}) a répondu {(int)response.StatusCode} : {snippet}");
        }
        return ParseResponse(body, model);
    }

    internal static bool HasPendingImages(IReadOnlyList<LlmMessage> messages)
    {
        // On route vers le modèle vision dès que le dernier message utilisateur ou tool porte une image.
        for (int i = messages.Count - 1; i >= 0; i--)
        {
            LlmMessage m = messages[i];
            if (m.Images is { Count: > 0 })
            {
                return true;
            }
            if (m.Role == "assistant")
            {
                break;
            }
        }
        return false;
    }

    internal static int FindCurrentTurnStart(IReadOnlyList<LlmMessage> messages)
    {
        for (int i = messages.Count - 1; i >= 0; i--)
        {
            if (messages[i].Role == "assistant")
            {
                return i + 1;
            }
        }
        return 0;
    }

    internal static string BuildRequestJson(
        string model,
        LlmRequest request,
        bool includeTools,
        bool hasImages,
        bool think,
        int numCtx)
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

        int currentTurnStart = FindCurrentTurnStart(request.Messages);

        for (int i = 0; i < request.Messages.Count; i++)
        {
            LlmMessage msg = request.Messages[i];
            bool allowImagesHere = hasImages && i >= currentTurnStart;

            if (msg.Role == "tool")
            {
                if (includeTools)
                {
                    var toolObj = new Dictionary<string, object?>
                    {
                        ["role"] = "tool",
                        ["content"] = msg.Content,
                    };
                    if (!string.IsNullOrWhiteSpace(msg.ToolName))
                    {
                        toolObj["tool_name"] = msg.ToolName;
                    }
                    messages.Add(toolObj);
                }
                else
                {
                    // Modèle vision-only sans support tool : on transmet le contexte en message user.
                    var userVision = new Dictionary<string, object?>
                    {
                        ["role"] = "user",
                        ["content"] = string.IsNullOrWhiteSpace(msg.Content)
                            ? "Voici la photo prise à l'instant. Décris ce que tu vois simplement en français."
                            : msg.Content,
                    };
                    if (allowImagesHere && msg.Images is { Count: > 0 })
                    {
                        userVision["images"] = msg.Images.Select(Convert.ToBase64String).ToArray();
                    }
                    messages.Add(userVision);
                    continue;
                }

                if (allowImagesHere && msg.Images is { Count: > 0 })
                {
                    // Ollama attend le champ images sur un message role=user.
                    messages.Add(new Dictionary<string, object?>
                    {
                        ["role"] = "user",
                        ["content"] = "Voici l'image renvoyée par l'outil. Réponds maintenant à l'enfant.",
                        ["images"] = msg.Images.Select(Convert.ToBase64String).ToArray(),
                    });
                }
                continue;
            }

            if (msg.Role == "assistant" && msg.ToolCalls is { Count: > 0 })
            {
                if (!includeTools)
                {
                    if (!string.IsNullOrWhiteSpace(msg.Content))
                    {
                        messages.Add(new Dictionary<string, object?>
                        {
                            ["role"] = "assistant",
                            ["content"] = msg.Content,
                        });
                    }
                    continue;
                }
                messages.Add(new Dictionary<string, object?>
                {
                    ["role"] = "assistant",
                    ["content"] = msg.Content ?? "",
                    ["tool_calls"] = msg.ToolCalls.Select(tc => new Dictionary<string, object?>
                    {
                        ["function"] = new Dictionary<string, object?>
                        {
                            ["name"] = tc.Name,
                            ["arguments"] = tc.Args,
                        },
                    }).ToArray(),
                });
                continue;
            }

            var entry = new Dictionary<string, object?>
            {
                ["role"] = msg.Role,
                ["content"] = msg.Content ?? "",
            };
            if (allowImagesHere && msg.Images is { Count: > 0 })
            {
                entry["images"] = msg.Images.Select(Convert.ToBase64String).ToArray();
            }
            messages.Add(entry);
        }

        var root = new Dictionary<string, object?>
        {
            ["model"] = model,
            ["stream"] = false,
            ["think"] = think,
            ["messages"] = messages,
            ["options"] = new Dictionary<string, object?>
            {
                ["num_ctx"] = numCtx > 0 ? numCtx : 8192,
            },
        };

        if (includeTools)
        {
            root["tools"] = request.Tools.Select(ConvertToolToOllama).ToArray();
        }

        return JsonSerializer.Serialize(root);
    }

    internal static Dictionary<string, object?> ConvertToolToOllama(ToolDeclaration tool)
    {
        object parameters = tool.ParametersSchema is { } schema
            ? NormalizeSchema(schema)
            : new Dictionary<string, object?>
            {
                ["type"] = "object",
                ["properties"] = new Dictionary<string, object?>(),
            };

        return new Dictionary<string, object?>
        {
            ["type"] = "function",
            ["function"] = new Dictionary<string, object?>
            {
                ["name"] = tool.Name,
                ["description"] = tool.Description,
                ["parameters"] = parameters,
            },
        };
    }

    internal static object NormalizeSchema(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var dict = new Dictionary<string, object?>();
                foreach (JsonProperty prop in element.EnumerateObject())
                {
                    if (prop.Name == "type" && prop.Value.ValueKind == JsonValueKind.String)
                    {
                        dict["type"] = (prop.Value.GetString() ?? "object").ToLowerInvariant();
                    }
                    else
                    {
                        dict[prop.Name] = NormalizeSchema(prop.Value);
                    }
                }
                return dict;
            case JsonValueKind.Array:
                return element.EnumerateArray().Select(NormalizeSchema).ToList();
            case JsonValueKind.String:
                return element.GetString() ?? "";
            case JsonValueKind.Number:
                return element.TryGetInt64(out long l) ? l : element.GetDouble();
            case JsonValueKind.True:
                return true;
            case JsonValueKind.False:
                return false;
            default:
                return "";
        }
    }

    internal LlmResponse ParseResponse(string json, string model)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("message", out JsonElement msg))
        {
            return new LlmResponse("", Array.Empty<LlmToolCall>(), $"ollama:{model}");
        }
        string rawText = msg.TryGetProperty("content", out JsonElement contentEl)
            ? contentEl.GetString() ?? ""
            : "";
        string cleanText = StripThinkBlocks(rawText).Trim();

        var calls = new List<LlmToolCall>();
        if (msg.TryGetProperty("tool_calls", out JsonElement tcArray)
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
                    : $"ollama_{Interlocked.Increment(ref _callSeq)}";
                var args = ParseArgs(fn.TryGetProperty("arguments", out JsonElement argsEl) ? argsEl : default);
                calls.Add(new LlmToolCall(id, name, args));
            }
        }
        return new LlmResponse(cleanText, calls, $"ollama:{model}");
    }

    internal static Dictionary<string, object?> ParseArgs(JsonElement element)
    {
        var result = new Dictionary<string, object?>();
        if (element.ValueKind == JsonValueKind.String && element.GetString() is { Length: > 0 } raw)
        {
            try
            {
                using var parsed = JsonDocument.Parse(raw);
                return ParseArgs(parsed.RootElement);
            }
            catch (JsonException)
            {
                return result;
            }
        }
        if (element.ValueKind != JsonValueKind.Object)
        {
            return result;
        }
        foreach (JsonProperty prop in element.EnumerateObject())
        {
            result[prop.Name] = ReadPrimitive(prop.Value);
        }
        return result;
    }

    private static object? ReadPrimitive(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.String => el.GetString(),
        JsonValueKind.Number => el.TryGetInt64(out long l) ? l : el.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Null => null,
        _ => JsonSerializer.Deserialize<object>(el.GetRawText()),
    };

    internal static string StripThinkBlocks(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return "";
        }
        return ThinkTagRegex().Replace(text, "");
    }

    [GeneratedRegex(@"<think>.*?</think>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex ThinkTagRegex();
}
