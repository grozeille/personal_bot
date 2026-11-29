using System.Text.Json;
using LocalVoiceServer.Llm;

namespace LocalVoiceServer.Protocol;

public sealed record ClientSetup(
    string SystemPrompt,
    string? VoiceName,
    IReadOnlyList<ToolDeclaration> Tools);

public sealed record ClientContentMessage(
    IReadOnlyList<string> Texts,
    bool TurnComplete);

public sealed record ClientToolResponse(
    string Id,
    string Name,
    string ResultText,
    IReadOnlyList<byte[]> InlineImages);

public sealed record ClientInboundMessage(
    ClientSetup? Setup = null,
    byte[]? AudioPcm16k = null,
    byte[]? VideoJpeg = null,
    ClientContentMessage? ClientContent = null,
    IReadOnlyList<ClientToolResponse>? ToolResponses = null);

/// <summary>
/// Codec JSON compatible avec le protocole WebSocket Gemini Live (BidiGenerateContent)
/// tel qu'utilisé par TabletApp.AI.LiveProtocol.
/// </summary>
public static class LiveProtocolCodec
{
    public static ClientInboundMessage ParseClientMessage(string json)
    {
        using var doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;

        if (root.TryGetProperty("setup", out JsonElement setupEl))
        {
            return new ClientInboundMessage(Setup: ParseSetup(setupEl));
        }

        if (root.TryGetProperty("realtimeInput", out JsonElement rt))
        {
            byte[]? audio = null;
            byte[]? video = null;
            if (rt.TryGetProperty("audio", out JsonElement audioEl)
                && audioEl.TryGetProperty("data", out JsonElement audioData)
                && audioData.GetString() is { Length: > 0 } audioB64)
            {
                audio = TryFromBase64(audioB64);
            }
            if (rt.TryGetProperty("video", out JsonElement videoEl)
                && videoEl.TryGetProperty("data", out JsonElement videoData)
                && videoData.GetString() is { Length: > 0 } videoB64)
            {
                video = TryFromBase64(videoB64);
            }
            // Format alternatif mediaChunks (autres clients Gemini Live)
            if (audio is null && video is null
                && rt.TryGetProperty("mediaChunks", out JsonElement chunks)
                && chunks.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement chunk in chunks.EnumerateArray())
                {
                    string mime = chunk.TryGetProperty("mimeType", out JsonElement m) ? m.GetString() ?? "" : "";
                    string? data = chunk.TryGetProperty("data", out JsonElement d) ? d.GetString() : null;
                    if (string.IsNullOrEmpty(data))
                    {
                        continue;
                    }
                    if (mime.StartsWith("audio/", StringComparison.OrdinalIgnoreCase))
                    {
                        audio = TryFromBase64(data);
                    }
                    else if (mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                    {
                        video = TryFromBase64(data);
                    }
                }
            }
            return new ClientInboundMessage(AudioPcm16k: audio, VideoJpeg: video);
        }

        if (root.TryGetProperty("clientContent", out JsonElement cc))
        {
            var texts = new List<string>();
            if (cc.TryGetProperty("turns", out JsonElement turns) && turns.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement turn in turns.EnumerateArray())
                {
                    if (turn.TryGetProperty("parts", out JsonElement parts) && parts.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement part in parts.EnumerateArray())
                        {
                            if (part.TryGetProperty("text", out JsonElement textEl)
                                && textEl.GetString() is { Length: > 0 } text)
                            {
                                texts.Add(text);
                            }
                        }
                    }
                }
            }
            bool turnComplete = cc.TryGetProperty("turnComplete", out JsonElement tc)
                && tc.ValueKind == JsonValueKind.True;
            return new ClientInboundMessage(ClientContent: new ClientContentMessage(texts, turnComplete));
        }

        if (root.TryGetProperty("toolResponse", out JsonElement tr)
            && tr.TryGetProperty("functionResponses", out JsonElement responses)
            && responses.ValueKind == JsonValueKind.Array)
        {
            var list = new List<ClientToolResponse>();
            foreach (JsonElement resp in responses.EnumerateArray())
            {
                string id = resp.TryGetProperty("id", out JsonElement idEl) ? idEl.GetString() ?? "" : "";
                string name = resp.TryGetProperty("name", out JsonElement nameEl) ? nameEl.GetString() ?? "" : "";
                string resultText = "ok";
                if (resp.TryGetProperty("response", out JsonElement respObj))
                {
                    if (respObj.ValueKind == JsonValueKind.Object
                        && respObj.TryGetProperty("result", out JsonElement resEl))
                    {
                        resultText = resEl.ValueKind == JsonValueKind.String
                            ? resEl.GetString() ?? "ok"
                            : resEl.GetRawText();
                    }
                    else
                    {
                        resultText = respObj.GetRawText();
                    }
                }
                var images = new List<byte[]>();
                if (resp.TryGetProperty("parts", out JsonElement parts) && parts.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement part in parts.EnumerateArray())
                    {
                        if (part.TryGetProperty("inlineData", out JsonElement inlineData)
                            && inlineData.TryGetProperty("data", out JsonElement dataEl)
                            && dataEl.GetString() is { Length: > 0 } b64
                            && TryFromBase64(b64) is { Length: > 0 } imgBytes)
                        {
                            images.Add(imgBytes);
                        }
                    }
                }
                list.Add(new ClientToolResponse(id, name, resultText, images));
            }
            return new ClientInboundMessage(ToolResponses: list);
        }

        return new ClientInboundMessage();
    }

    private static ClientSetup ParseSetup(JsonElement setup)
    {
        var promptParts = new List<string>();
        if (setup.TryGetProperty("systemInstruction", out JsonElement sys)
            && sys.TryGetProperty("parts", out JsonElement parts)
            && parts.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement p in parts.EnumerateArray())
            {
                if (p.TryGetProperty("text", out JsonElement t) && t.GetString() is { Length: > 0 } txt)
                {
                    promptParts.Add(txt);
                }
            }
        }

        string? voiceName = null;
        if (setup.TryGetProperty("generationConfig", out JsonElement gen)
            && gen.TryGetProperty("speechConfig", out JsonElement speech)
            && speech.TryGetProperty("voiceConfig", out JsonElement vc)
            && vc.TryGetProperty("prebuiltVoiceConfig", out JsonElement prebuilt)
            && prebuilt.TryGetProperty("voiceName", out JsonElement vn)
            && vn.GetString() is { Length: > 0 } v)
        {
            voiceName = v;
        }

        var tools = new List<ToolDeclaration>();
        if (setup.TryGetProperty("tools", out JsonElement toolsArr) && toolsArr.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement toolGroup in toolsArr.EnumerateArray())
            {
                if (!toolGroup.TryGetProperty("functionDeclarations", out JsonElement decls)
                    || decls.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }
                foreach (JsonElement decl in decls.EnumerateArray())
                {
                    string name = decl.TryGetProperty("name", out JsonElement n) ? n.GetString() ?? "" : "";
                    if (string.IsNullOrWhiteSpace(name))
                    {
                        continue;
                    }
                    string desc = decl.TryGetProperty("description", out JsonElement d) ? d.GetString() ?? "" : "";
                    JsonElement? parameters = decl.TryGetProperty("parameters", out JsonElement p)
                        ? p.Clone()
                        : null;
                    bool nonBlocking = decl.TryGetProperty("behavior", out JsonElement b)
                        && string.Equals(b.GetString(), "NON_BLOCKING", StringComparison.OrdinalIgnoreCase);
                    tools.Add(new ToolDeclaration(name, desc, parameters, nonBlocking));
                }
            }
        }

        return new ClientSetup(string.Join("\n", promptParts), voiceName, tools);
    }

    private static byte[]? TryFromBase64(string b64)
    {
        try
        {
            return Convert.FromBase64String(b64);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    public static string BuildSetupComplete() => "{\"setupComplete\":{}}";

    public static string BuildInputTranscription(string text) => JsonSerializer.Serialize(new
    {
        serverContent = new
        {
            inputTranscription = new { text },
        },
    });

    public static string BuildOutputTranscription(string text, bool turnComplete = false) =>
        turnComplete
            ? JsonSerializer.Serialize(new
            {
                serverContent = new
                {
                    outputTranscription = new { text },
                    turnComplete = true,
                },
            })
            : JsonSerializer.Serialize(new
            {
                serverContent = new
                {
                    outputTranscription = new { text },
                },
            });

    public static string BuildAudioChunk(byte[] pcm24k) => JsonSerializer.Serialize(new
    {
        serverContent = new
        {
            modelTurn = new
            {
                parts = new[]
                {
                    new
                    {
                        inlineData = new
                        {
                            mimeType = "audio/pcm;rate=24000",
                            data = Convert.ToBase64String(pcm24k),
                        },
                    },
                },
            },
        },
    });

    public static string BuildToolCall(IReadOnlyList<LlmToolCall> calls) => JsonSerializer.Serialize(new
    {
        toolCall = new
        {
            functionCalls = calls.Select(c => new
            {
                id = c.Id,
                name = c.Name,
                args = c.Args,
            }).ToArray(),
        },
    });

    public static string BuildInterrupted() => "{\"serverContent\":{\"interrupted\":true}}";

    public static string BuildTurnComplete() => "{\"serverContent\":{\"turnComplete\":true}}";

    public static string BuildGoAway() => "{\"goAway\":{}}";
}
