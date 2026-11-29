using System.Text;
using System.Text.Json;

namespace LocalVoiceServer.Llm;

/// <summary>
/// Client Gemini REST (generateContent) utilisé en mode cloud ou en repli hybride
/// si Ollama est indisponible / saturé. Supporte nativement les tools et la vision JPEG.
/// </summary>
public sealed class GeminiLlmClient : ILlmClient
{
    private readonly HttpClient _http;
    private readonly string _apiKey;
    private readonly string _model;
    private int _callSeq;

    public GeminiLlmClient(HttpClient http, string apiKey, string model = "gemini-3.8-flash")
    {
        _http = http;
        _apiKey = apiKey;
        _model = string.IsNullOrWhiteSpace(model) ? "gemini-3.8-flash" : model;
    }

    public string Name => $"gemini ({_model})";

    public async Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken ct)
    {
        string url = $"https://generativelanguage.googleapis.com/v1beta/models/{_model}:generateContent";
        string payload = BuildRequestJson(request);
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json"),
        };
        req.Headers.Add("x-goog-api-key", _apiKey);
        using HttpResponseMessage response = await _http.SendAsync(req, ct).ConfigureAwait(false);
        string body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            string snippet = body.Length > 300 ? body[..300] + "…" : body;
            throw new HttpRequestException($"Gemini ({_model}) a répondu {(int)response.StatusCode} : {snippet}");
        }
        return ParseResponse(body);
    }

    internal static string BuildRequestJson(LlmRequest request)
    {
        var contents = new List<object>();
        for (int i = 0; i < request.Messages.Count; i++)
        {
            LlmMessage msg = request.Messages[i];
            if (msg.Role == "tool")
            {
                // Gemini exige que toutes les functionResponse d'un même tour
                // d'appels d'outils soient regroupées dans un seul bloc role=user.
                var parts = new List<object>();
                while (i < request.Messages.Count && request.Messages[i].Role == "tool")
                {
                    LlmMessage toolMsg = request.Messages[i];
                    parts.Add(new Dictionary<string, object?>
                    {
                        ["functionResponse"] = new Dictionary<string, object?>
                        {
                            ["name"] = toolMsg.ToolName ?? "tool",
                            ["response"] = new Dictionary<string, object?> { ["result"] = toolMsg.Content },
                        },
                    });
                    if (toolMsg.Images is { Count: > 0 })
                    {
                        foreach (byte[] img in toolMsg.Images)
                        {
                            parts.Add(new Dictionary<string, object?>
                            {
                                ["inlineData"] = new Dictionary<string, object?>
                                {
                                    ["mimeType"] = "image/jpeg",
                                    ["data"] = Convert.ToBase64String(img),
                                },
                            });
                        }
                    }
                    i++;
                }
                i--; // Compensate for outer loop increment
                contents.Add(new Dictionary<string, object?>
                {
                    ["role"] = "user",
                    ["parts"] = parts,
                });
                continue;
            }

            if (msg.Role == "assistant")
            {
                var parts = new List<object>();
                if (!string.IsNullOrWhiteSpace(msg.Content))
                {
                    parts.Add(new Dictionary<string, object?> { ["text"] = msg.Content });
                }
                if (msg.ToolCalls is { Count: > 0 })
                {
                    foreach (LlmToolCall tc in msg.ToolCalls)
                    {
                        var fcPart = new Dictionary<string, object?>
                        {
                            ["functionCall"] = new Dictionary<string, object?>
                            {
                                ["name"] = tc.Name,
                                ["args"] = tc.Args,
                            },
                        };
                        if (!string.IsNullOrEmpty(tc.ThoughtSignature))
                        {
                            fcPart["thoughtSignature"] = tc.ThoughtSignature;
                        }
                        parts.Add(fcPart);
                    }
                }
                if (parts.Count > 0)
                {
                    contents.Add(new Dictionary<string, object?>
                    {
                        ["role"] = "model",
                        ["parts"] = parts,
                    });
                }
                continue;
            }

            var userParts = new List<object>();
            if (!string.IsNullOrWhiteSpace(msg.Content))
            {
                userParts.Add(new Dictionary<string, object?> { ["text"] = msg.Content });
            }
            if (msg.Images is { Count: > 0 })
            {
                foreach (byte[] img in msg.Images)
                {
                    userParts.Add(new Dictionary<string, object?>
                    {
                        ["inlineData"] = new Dictionary<string, object?>
                        {
                            ["mimeType"] = "image/jpeg",
                            ["data"] = Convert.ToBase64String(img),
                        },
                    });
                }
            }
            if (userParts.Count > 0)
            {
                contents.Add(new Dictionary<string, object?>
                {
                    ["role"] = "user",
                    ["parts"] = userParts,
                });
            }
        }

        var root = new Dictionary<string, object?>
        {
            ["contents"] = contents,
        };
        if (!string.IsNullOrWhiteSpace(request.SystemPrompt))
        {
            root["systemInstruction"] = new Dictionary<string, object?>
            {
                ["parts"] = new[] { new Dictionary<string, object?> { ["text"] = request.SystemPrompt } },
            };
        }
        if (request.Tools.Count > 0)
        {
            root["tools"] = new[]
            {
                new Dictionary<string, object?>
                {
                    ["functionDeclarations"] = request.Tools.Select(t =>
                    {
                        var decl = new Dictionary<string, object?>
                        {
                            ["name"] = t.Name,
                            ["description"] = t.Description,
                        };
                        if (t.ParametersSchema is { } schema)
                        {
                            decl["parameters"] = schema;
                        }
                        return decl;
                    }).ToArray(),
                },
            };
        }
        return JsonSerializer.Serialize(root);
    }

    internal LlmResponse ParseResponse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var textBuilder = new StringBuilder();
        var calls = new List<LlmToolCall>();

        if (doc.RootElement.TryGetProperty("candidates", out JsonElement candidates)
            && candidates.ValueKind == JsonValueKind.Array
            && candidates.GetArrayLength() > 0)
        {
            JsonElement first = candidates[0];
            if (first.TryGetProperty("content", out JsonElement content)
                && content.TryGetProperty("parts", out JsonElement parts)
                && parts.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement part in parts.EnumerateArray())
                {
                    if (part.TryGetProperty("text", out JsonElement textEl)
                        && textEl.GetString() is { Length: > 0 } chunk)
                    {
                        textBuilder.Append(chunk);
                    }
                    if (part.TryGetProperty("functionCall", out JsonElement fc))
                    {
                        string name = fc.TryGetProperty("name", out JsonElement nameEl)
                            ? nameEl.GetString() ?? ""
                            : "";
                        if (string.IsNullOrWhiteSpace(name))
                        {
                            continue;
                        }
                        string id = $"gem_{Interlocked.Increment(ref _callSeq)}";
                        var args = fc.TryGetProperty("args", out JsonElement argsEl)
                            ? OllamaLlmClient.ParseArgs(argsEl)
                            : new Dictionary<string, object?>();
                        string? sig = null;
                        if (part.TryGetProperty("thoughtSignature", out JsonElement sigEl)
                            && sigEl.GetString() is { Length: > 0 } s1)
                        {
                            sig = s1;
                        }
                        else if (part.TryGetProperty("thought_signature", out JsonElement sigEl2)
                            && sigEl2.GetString() is { Length: > 0 } s2)
                        {
                            sig = s2;
                        }
                        calls.Add(new LlmToolCall(id, name, args, sig));
                    }
                }
            }
        }
        return new LlmResponse(textBuilder.ToString().Trim(), calls, $"gemini:{_model}");
    }
}
