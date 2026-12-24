using System.Net;
using System.Text;
using System.Text.Json;
using LocalVoiceServer;
using LocalVoiceServer.Llm;
using LocalVoiceServer.Protocol;
using LocalVoiceServer.Session;
using LocalVoiceServer.Tts;
using Xunit;

namespace LocalVoiceServer.Tests;

public sealed class ProtocolAndLlmTests
{
    [Fact]
    public void LiveProtocolCodec_ParsesSetupAudioVideoClientContentAndToolResponseWithJpeg()
    {
        string setupJson = """
        {
          "setup": {
            "model": "models/gemini-3.8-live",
            "generationConfig": {
              "responseModalities": ["AUDIO"],
              "speechConfig": { "languageCode": "fr-FR", "voiceConfig": { "prebuiltVoiceConfig": { "voiceName": "Sadaltager" } } }
            },
            "systemInstruction": { "parts": [{ "text": "Tu es Patate." }] },
            "tools": [{
              "functionDeclarations": [
                {
                  "name": "set_emotion",
                  "description": "Change le visage",
                  "behavior": "NON_BLOCKING",
                  "parameters": { "type": "OBJECT", "properties": { "emotion": { "type": "STRING", "enum": ["happy"] } }, "required": ["emotion"] }
                },
                { "name": "take_photo", "description": "Prend une photo" }
              ]
            }]
          }
        }
        """;

        ClientInboundMessage parsedSetup = LiveProtocolCodec.ParseClientMessage(setupJson);
        Assert.NotNull(parsedSetup.Setup);
        Assert.Equal("Tu es Patate.", parsedSetup.Setup!.SystemPrompt);
        Assert.Equal("Sadaltager", parsedSetup.Setup.VoiceName);
        Assert.Equal(2, parsedSetup.Setup.Tools.Count);
        Assert.True(parsedSetup.Setup.Tools[0].NonBlocking);
        Assert.False(parsedSetup.Setup.Tools[1].NonBlocking);

        byte[] jpeg = { 0xFF, 0xD8, 0xFF, 0xE0 };
        string toolRespJson = $$"""
        {
          "toolResponse": {
            "functionResponses": [{
              "id": "call_1",
              "name": "take_photo",
              "response": { "result": "Voici la photo." },
              "parts": [{ "inlineData": { "mimeType": "image/jpeg", "data": "{{Convert.ToBase64String(jpeg)}}" } }]
            }]
          }
        }
        """;

        ClientInboundMessage parsedTr = LiveProtocolCodec.ParseClientMessage(toolRespJson);
        Assert.NotNull(parsedTr.ToolResponses);
        Assert.Single(parsedTr.ToolResponses!);
        Assert.Equal("call_1", parsedTr.ToolResponses[0].Id);
        Assert.Equal("Voici la photo.", parsedTr.ToolResponses[0].ResultText);
        Assert.Single(parsedTr.ToolResponses[0].InlineImages);
        Assert.Equal(jpeg, parsedTr.ToolResponses[0].InlineImages[0]);

        string toolCallOut = LiveProtocolCodec.BuildToolCall(new[]
        {
            new LlmToolCall("c1", "set_emotion", new Dictionary<string, object?> { ["emotion"] = "happy" }),
        });
        Assert.Contains("\"toolCall\"", toolCallOut);
        Assert.Contains("\"set_emotion\"", toolCallOut);
        Assert.Contains("\"happy\"", toolCallOut);
    }

    [Fact]
    public async Task OllamaLlmClient_NormalizesToolsAndRoutesVisionToVisionModel()
    {
        var capturedBodies = new List<string>();
        var handler = new StubHttpHandler(req =>
        {
            string body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            capturedBodies.Add(body);
            if (capturedBodies.Count == 1)
            {
                return JsonResponse("""
                {
                  "message": {
                    "role": "assistant",
                    "content": "<think>réflexion cachée</think>",
                    "tool_calls": [{ "function": { "name": "take_photo", "arguments": { "camera": "front" } } }]
                  }
                }
                """);
            }
            return JsonResponse("""
            {
              "message": {
                "role": "assistant",
                "content": "Je vois une carte Uno 5 rouge !"
              }
            }
            """);
        });

        using var http = new HttpClient(handler);
        var client = new OllamaLlmClient(http, new LlmOptions
        {
            OllamaUrl = "http://127.0.0.1:11434",
            Model = "qwen3-8b-64k:latest",
            VisionModel = "qwen2.5vl:7b",
            Think = false,
        });

        using var schemaDoc = JsonDocument.Parse("""{"type":"OBJECT","properties":{"camera":{"type":"STRING"}}}""");
        var tools = new[] { new ToolDeclaration("take_photo", "Photo", schemaDoc.RootElement.Clone()) };

        // Tour 1 : texte -> qwen3-8b-64k avec tools normalisés en minuscules
        LlmResponse r1 = await client.CompleteAsync(
            new LlmRequest("SYS", new[] { new LlmMessage("user", "Regarde ça") }, tools),
            CancellationToken.None);
        Assert.Equal("", r1.Text);
        Assert.Single(r1.ToolCalls);
        Assert.Equal("take_photo", r1.ToolCalls[0].Name);
        Assert.Equal("front", r1.ToolCalls[0].Args["camera"]);
        Assert.Contains("\"qwen3-8b-64k:latest\"", capturedBodies[0]);
        Assert.Contains("\"type\":\"object\"", capturedBodies[0]);
        Assert.Contains("\"think\":false", capturedBodies[0]);

        // Tour 2 : réponse tool avec JPEG -> routé automatiquement vers VisionModel sans tools
        var messages = new List<LlmMessage>
        {
            new("user", "Regarde ça"),
            new("assistant", "", ToolCalls: r1.ToolCalls),
            new("tool", "Voici la photo.", Images: new[] { new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 } }, ToolCallId: r1.ToolCalls[0].Id, ToolName: "take_photo"),
        };
        LlmResponse r2 = await client.CompleteAsync(new LlmRequest("SYS", messages, tools), CancellationToken.None);
        Assert.Equal("Je vois une carte Uno 5 rouge !", r2.Text);
        Assert.Equal("ollama:qwen2.5vl:7b", r2.ProviderUsed);
        Assert.Contains("\"qwen2.5vl:7b\"", capturedBodies[1]);
        Assert.Contains("\"images\"", capturedBodies[1]);
        Assert.DoesNotContain("\"tools\"", capturedBodies[1]);

        // Tour 3 (texte après vision) : repasse sur qwen3-8b-64k SANS renvoyer les anciens JPEG
        messages.Add(new LlmMessage("assistant", r2.Text));
        messages.Add(new LlmMessage("user", "Et maintenant ?"));
        LlmResponse r3 = await client.CompleteAsync(new LlmRequest("SYS", messages, tools), CancellationToken.None);
        Assert.Equal("ollama:qwen3-8b-64k:latest", r3.ProviderUsed);
        Assert.Contains("\"qwen3-8b-64k:latest\"", capturedBodies[2]);
        Assert.DoesNotContain("\"images\"", capturedBodies[2]);
        Assert.Contains("\"tools\"", capturedBodies[2]);
    }

    [Fact]
    public async Task FallbackSttEngine_FallsBackWhenPrimaryThrows()
    {
        var failing = new DelegateStt("whisper", (_, _) => throw new HttpRequestException("offline"));
        var backup = new DelegateStt("windows", (_, _) => Task.FromResult<string?>("salut patate"));
        var stt = new LocalVoiceServer.Stt.FallbackSttEngine(failing, backup);

        string? text = await stt.TranscribeAsync(new byte[3200], CancellationToken.None);
        Assert.Equal("salut patate", text);
    }

    [Fact]
    public async Task HybridLlmClient_FallsBackToGeminiAndSkipsPrimaryDuringCooldown()
    {
        int localCalls = 0;
        var failingLocal = new DelegateLlmClient("ollama", (_, _) =>
        {
            localCalls++;
            throw new HttpRequestException("Ollama OOM");
        });
        var workingCloud = new DelegateLlmClient("gemini", (_, _) =>
            Task.FromResult(new LlmResponse("Coucou depuis le repli !", Array.Empty<LlmToolCall>(), "gemini:flash")));
        var hybrid = new HybridLlmClient(failingLocal, workingCloud, cooldown: TimeSpan.FromSeconds(30));

        var req = new LlmRequest("SYS", new[] { new LlmMessage("user", "Salut") }, Array.Empty<ToolDeclaration>());
        LlmResponse res1 = await hybrid.CompleteAsync(req, CancellationToken.None);
        LlmResponse res2 = await hybrid.CompleteAsync(req, CancellationToken.None);

        Assert.Equal("Coucou depuis le repli !", res1.Text);
        Assert.Equal("gemini:flash", res2.ProviderUsed);
        Assert.Equal(1, localCalls);
    }

    [Fact]
    public void GeminiLlmClient_GroupsMultipleToolResponsesIntoSingleUserTurn()
    {
        var req = new LlmRequest("SYS", new LlmMessage[]
        {
            new("user", "Bonjour"),
            new("assistant", "", ToolCalls: new[]
            {
                new LlmToolCall("1", "set_emotion", new Dictionary<string, object?> { ["emotion"] = "happy" }, ThoughtSignature: "sig_abc"),
                new LlmToolCall("2", "play_gesture", new Dictionary<string, object?> { ["gesture"] = "greet_wake" }),
            }),
            new("tool", "ok", ToolCallId: "1", ToolName: "set_emotion"),
            new("tool", "ok", ToolCallId: "2", ToolName: "play_gesture"),
        }, Array.Empty<ToolDeclaration>());

        string json = GeminiLlmClient.BuildRequestJson(req);
        Assert.Contains("\"thoughtSignature\":\"sig_abc\"", json);
        using var doc = JsonDocument.Parse(json);
        JsonElement contents = doc.RootElement.GetProperty("contents");
        Assert.Equal(3, contents.GetArrayLength());
        Assert.Equal("user", contents[2].GetProperty("role").GetString());
        Assert.Equal(2, contents[2].GetProperty("parts").GetArrayLength());
    }

    [Fact]
    public void GeminiLlmClient_ParsesTextAndFunctionCalls()
    {
        using var http = new HttpClient();
        var client = new GeminiLlmClient(http, "fake-key");
        LlmResponse res = client.ParseResponse("""
        {
          "candidates": [{
            "content": {
              "parts": [
                { "text": "Super ! " },
                { "functionCall": { "name": "set_emotion", "args": { "emotion": "happy" } } }
              ]
            }
          }]
        }
        """);
        Assert.Equal("Super !", res.Text);
        Assert.Single(res.ToolCalls);
        Assert.Equal("set_emotion", res.ToolCalls[0].Name);
        Assert.Equal("happy", res.ToolCalls[0].Args["emotion"]);
    }

    [Fact]
    public async Task WindowsTtsEngine_Produces24kPcmBytes_AndWindowsSttHandlesStreamEof()
    {
        var tts = new WindowsTtsEngine("Microsoft Hortense Desktop", rate: 1);
        byte[] pcm24 = await tts.SynthesizePcm24kAsync("Bonjour !", null, CancellationToken.None);
        Assert.True(pcm24.Length > 2000, $"Audio TTS trop court ({pcm24.Length} o).");
        Assert.Equal(0, pcm24.Length % 2);

        byte[] pcm16 = LocalVoiceServer.Audio.PcmAudio.ResampleMono16Bit(pcm24, 24000, 16000);
        var stt = new LocalVoiceServer.Stt.WindowsSttEngine("fr-FR");
        // Ne doit pas lever d'InvalidOperationException en fin de flux SAPI.
        _ = await stt.TranscribeAsync(pcm16, CancellationToken.None);
    }

    [Fact]
    public void SherpaEngines_FloatToPcm16AndMissingModelCheck_WorkCleanly()
    {
        byte[] pcm = SherpaTtsEngine.FloatToPcm16(new float[] { -1f, 0f, 1f });
        Assert.Equal(6, pcm.Length);
        short s0 = (short)(pcm[0] | (pcm[1] << 8));
        short s1 = (short)(pcm[2] | (pcm[3] << 8));
        short s2 = (short)(pcm[4] | (pcm[5] << 8));
        Assert.Equal(-32767, s0);
        Assert.Equal(0, s1);
        Assert.Equal(32767, s2);

        string missing = Path.Combine(Path.GetTempPath(), "patate-sherpa-absent-dir");
        Assert.False(LocalVoiceServer.Stt.SherpaParakeetSttEngine.IsModelAvailable(missing));
        Assert.False(SherpaTtsEngine.IsModelAvailable(SherpaTtsKind.Supertonic, missing));
        Assert.False(SherpaTtsEngine.IsModelAvailable(SherpaTtsKind.Kokoro, missing));
    }

    [Fact]
    public void VoiceSessionHandler_CleanForTts_StripsEmojisAndKeepsFrenchText()
    {
        Assert.Equal("Super, c'est parti !", VoiceSessionHandler.CleanForTts("Super, c'est parti ! 🃏🎶"));
        Assert.Equal("Je pose le 6 vert ! À toi.", VoiceSessionHandler.CleanForTts("😮 Je pose le 6 vert ! ✨❤️ À toi."));
        Assert.Equal("", VoiceSessionHandler.CleanForTts("🃏😮🎶"));
        Assert.Equal("Salut !", VoiceSessionHandler.CleanForTts("  Salut !  "));
    }

    [Fact]
    public async Task OpenAiCompatibleLlmClient_SendsBearerToolsReasoningAndStripsThink()
    {
        string? capturedAuth = null;
        string? capturedBody = null;
        var handler = new StubHttpHandler(req =>
        {
            capturedAuth = req.Headers.Authorization?.ToString();
            capturedBody = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return JsonResponse("""
            {
              "choices": [{
                "message": {
                  "role": "assistant",
                  "content": "<think>analyse secrète</think>Super idée !",
                  "tool_calls": [{
                    "id": "call_meta_1",
                    "type": "function",
                    "function": { "name": "uno_play_turn", "arguments": "{\"top\":\"6 bleu\"}" }
                  }]
                }
              }]
            }
            """);
        });

        using var http = new HttpClient(handler);
        var client = new OpenAiCompatibleLlmClient(
            http,
            "https://api.meta.ai/v1",
            "meta-secret-key",
            "muse-spark-1.3-contributor",
            providerLabel: "meta",
            think: true,
            reasoningEffort: "medium",
            allowImages: false);

        using var schemaDoc = JsonDocument.Parse("""{"type":"OBJECT","properties":{"top":{"type":"STRING"}}}""");
        var tools = new[] { new ToolDeclaration("uno_play_turn", "Joue Uno", schemaDoc.RootElement.Clone()) };

        LlmResponse res = await client.CompleteAsync(
            new LlmRequest("SYS", new[] { new LlmMessage("user", "6 bleu", Images: new[] { new byte[] { 0xFF, 0xD8 } }) }, tools),
            CancellationToken.None);

        Assert.Equal("Bearer meta-secret-key", capturedAuth);
        Assert.Contains("\"muse-spark-1.3-contributor\"", capturedBody);
        Assert.Contains("\"reasoning_effort\":\"medium\"", capturedBody);
        Assert.Contains("\"type\":\"object\"", capturedBody);
        Assert.DoesNotContain("image_url", capturedBody);
        Assert.Equal("Super idée !", res.Text);
        Assert.Single(res.ToolCalls);
        Assert.Equal("uno_play_turn", res.ToolCalls[0].Name);
        Assert.Equal("6 bleu", res.ToolCalls[0].Args["top"]);
    }

    [Fact]
    public void TrimHistoryAndOpenAiSanitizer_NeverLeaveOrphanedToolMessages()
    {
        // Reproduit le bug Meta HTTP 400 : une troncature tombe entre assistant(tool_calls) et tool.
        var history = new List<LlmMessage>
        {
            new("user", "Charge le jeu"),
            new("assistant", "", ToolCalls: new[] { new LlmToolCall("call_1", "load_skill", new Dictionary<string, object?>()) }),
            new("tool", "ok", ToolCallId: "call_1", ToolName: "load_skill"),
            new("assistant", "C'est parti !"),
            new("user", "Pingouin ou manchot ?"),
        };

        // Coupe à 3 messages -> la coupe brute laisserait role='tool' (call_1) en index 0 !
        VoiceSessionHandler.TrimHistory(history, maxMessages: 3);
        Assert.Equal(2, history.Count);
        Assert.DoesNotContain(history, m => m.Role == "tool");
        Assert.Equal("assistant", history[0].Role);
        Assert.Equal("user", history[1].Role);

        // Défense en profondeur côté OpenAiCompatibleLlmClient : tool orphelin et tool_call sans réponse filtrés.
        var dirty = new List<LlmMessage>
        {
            new("tool", "orphelin", ToolCallId: "call_orphan", ToolName: "load_skill"),
            new("user", "Salut"),
            new("assistant", "", ToolCalls: new[] { new LlmToolCall("call_unanswered", "search_wikipedia", new Dictionary<string, object?>()) }),
            new("user", "C'est quoi un manchot ?"),
            new("assistant", "", ToolCalls: new[] { new LlmToolCall("call_ok", "search_wikipedia", new Dictionary<string, object?>()) }),
            new("tool", "Un oiseau marin.", ToolCallId: "call_ok", ToolName: "search_wikipedia"),
        };
        string json = OpenAiCompatibleLlmClient.BuildRequestJson(
            "muse-spark-1.3-contributor",
            new LlmRequest("SYS", dirty, Array.Empty<ToolDeclaration>()),
            think: false,
            reasoningEffort: null,
            allowImages: false);

        Assert.DoesNotContain("call_orphan", json);
        Assert.DoesNotContain("call_unanswered", json);
        Assert.Contains("call_ok", json);

        // Sur Meta avec think=false, reasoning_effort="minimal" est envoyé automatiquement
        // afin d'éviter le raisonnement long par défaut (2-24 s) de Muse Spark.
        string metaFastJson = OpenAiCompatibleLlmClient.BuildRequestJson(
            "muse-spark-1.3-contributor",
            new LlmRequest("SYS", new[] { new LlmMessage("user", "Salut") }, Array.Empty<ToolDeclaration>()),
            think: false,
            reasoningEffort: null,
            allowImages: false,
            providerLabel: "meta");
        Assert.Contains("\"reasoning_effort\":\"minimal\"", metaFastJson);
    }

    [Fact]
    public async Task LlmFactory_MetaTextWithLocalOllamaVision_NeverSendsImagesToMeta()
    {
        var metaBodies = new List<string>();
        var ollamaBodies = new List<string>();
        var handler = new StubHttpHandler(req =>
        {
            string body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            if (req.RequestUri!.Host.Contains("meta.ai"))
            {
                metaBodies.Add(body);
                return JsonResponse("""{"choices":[{"message":{"role":"assistant","content":"Réponse Meta Spark !"}}]}""");
            }
            ollamaBodies.Add(body);
            return JsonResponse("""{"message":{"role":"assistant","content":"Je vois un dessin en local !"}}""");
        });

        using var http = new HttpClient(handler);
        var opts = new LlmOptions
        {
            Provider = "meta",
            Model = "muse-spark-1.3-contributor",
            VisionProvider = "ollama",
            VisionModel = "gemma4:12b",
            OllamaUrl = "http://127.0.0.1:11434",
            Think = true,
        };
        ILlmClient client = LlmFactory.Create(opts, geminiApiKey: null, metaApiKey: "meta-key", http);
        Assert.Contains("meta (muse-spark-1.3-contributor)", client.Name);
        Assert.Contains("vision:ollama", client.Name);

        // Pas de fallback silencieux : clé absente ou provider inconnu lève une erreur explicite.
        Assert.Throws<InvalidOperationException>(() =>
            LlmFactory.Create(new LlmOptions { Provider = "meta", Model = "muse-spark-1.3-contributor" }, null, null, http));
        Assert.Throws<InvalidOperationException>(() =>
            LlmFactory.Create(new LlmOptions { Provider = "gemini", Model = "gemini-3.8-flash" }, null, null, http));
        Assert.Throws<InvalidOperationException>(() =>
            LlmFactory.Create(new LlmOptions { Provider = "hybrid" }, "g-key", "m-key", http));

        // 1. Tour texte -> Meta Spark
        LlmResponse r1 = await client.CompleteAsync(
            new LlmRequest("SYS", new[] { new LlmMessage("user", "Bonjour !") }, Array.Empty<ToolDeclaration>()),
            CancellationToken.None);
        Assert.Equal("Réponse Meta Spark !", r1.Text);
        Assert.Single(metaBodies);
        Assert.Empty(ollamaBodies);

        // 2. Tour photo -> Ollama local uniquement (aucun octet JPEG envoyé à Meta !)
        var photoMsgs = new List<LlmMessage>
        {
            new("user", "Regarde mon dessin"),
            new("tool", "Voici la photo.", Images: new[] { new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 } }, ToolCallId: "p1", ToolName: "take_photo"),
        };
        LlmResponse r2 = await client.CompleteAsync(new LlmRequest("SYS", photoMsgs, Array.Empty<ToolDeclaration>()), CancellationToken.None);
        Assert.Equal("Je vois un dessin en local !", r2.Text);
        Assert.Single(metaBodies);
        Assert.Single(ollamaBodies);
        Assert.Contains("\"images\"", ollamaBodies[0]);

        // 3. Tour texte suivant -> retour sur Meta Spark avec les anciens JPEG retirés
        photoMsgs.Add(new LlmMessage("assistant", r2.Text));
        photoMsgs.Add(new LlmMessage("user", "Tu aimes ?"));
        LlmResponse r3 = await client.CompleteAsync(new LlmRequest("SYS", photoMsgs, Array.Empty<ToolDeclaration>()), CancellationToken.None);
        Assert.Equal("Réponse Meta Spark !", r3.Text);
        Assert.Equal(2, metaBodies.Count);
        Assert.DoesNotContain("image_url", metaBodies[1]);
        Assert.DoesNotContain("/9j/", metaBodies[1]);

        // 4. MetaApiKeyResolver lit depuis secrets.json
        string tmpSecrets = Path.Combine(Path.GetTempPath(), $"patate-meta-secrets-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(tmpSecrets, """{"Meta:ApiKey":"secret-from-file"}""");
            Assert.Equal("secret-from-file", MetaApiKeyResolver.Resolve(configuredKey: null, secretsPath: tmpSecrets));
        }
        finally
        {
            File.Delete(tmpSecrets);
        }
    }

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class StubHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _fn;
        public StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> fn) => _fn = fn;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(_fn(request));
    }

    private sealed class DelegateStt : LocalVoiceServer.Stt.ISttEngine
    {
        private readonly Func<byte[], CancellationToken, Task<string?>> _fn;
        public DelegateStt(string name, Func<byte[], CancellationToken, Task<string?>> fn)
        {
            Name = name;
            _fn = fn;
        }
        public string Name { get; }
        public Task<string?> TranscribeAsync(byte[] pcm16k, CancellationToken ct) => _fn(pcm16k, ct);
    }

    private sealed class DelegateLlmClient : ILlmClient
    {
        private readonly Func<LlmRequest, CancellationToken, Task<LlmResponse>> _fn;
        public DelegateLlmClient(string name, Func<LlmRequest, CancellationToken, Task<LlmResponse>> fn)
        {
            Name = name;
            _fn = fn;
        }
        public string Name { get; }
        public Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken ct) => _fn(request, ct);
    }
}
