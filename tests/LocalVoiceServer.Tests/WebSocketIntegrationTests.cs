using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using LocalVoiceServer;
using LocalVoiceServer.Audio;
using LocalVoiceServer.Llm;
using LocalVoiceServer.Session;
using LocalVoiceServer.Stt;
using LocalVoiceServer.Tts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace LocalVoiceServer.Tests;

public sealed class WebSocketIntegrationTests
{
    [Fact]
    public async Task FullVoiceSession_SetupGreetingAudioVisionToolAndResponse_WorksEndToEnd()
    {
        var llmCalls = new List<LlmRequest>();
        int llmStep = 0;
        var fakeLlm = new FakeLlm((req, _) =>
        {
            llmCalls.Add(req);
            llmStep++;
            return llmStep switch
            {
                // 1. Greeting
                1 => Task.FromResult(new LlmResponse("Bonjour !", Array.Empty<LlmToolCall>(), "fake")),
                // 2. Utilisateur dit "Regarde ma carte" -> le LLM appelle take_photo
                2 => Task.FromResult(new LlmResponse("", new[]
                {
                    new LlmToolCall("tc_photo", "take_photo", new Dictionary<string, object?> { ["camera"] = "back" }),
                }, "fake")),
                // 3. Après réception du JPEG -> set_emotion + réponse parlée
                _ => Task.FromResult(new LlmResponse("C'est un 5 rouge !", new[]
                {
                    new LlmToolCall("tc_emo", "set_emotion", new Dictionary<string, object?> { ["emotion"] = "happy" }),
                }, "fake")),
            };
        });

        var fakeStt = new FakeStt("Regarde ma carte");
        var fakeTts = new FakeTts(new byte[4800]); // 100 ms à 24 kHz

        await using TestVoiceHost host = await TestVoiceHost.StartAsync(fakeStt, fakeLlm, fakeTts);

        // Vérifie /health
        using var http = new HttpClient();
        string health = await http.GetStringAsync($"{host.HttpUrl}/health");
        Assert.Contains("\"status\":\"ok\"", health);

        // Connexion WebSocket directe (comme TabletApp vers ws://<IP>:8765)
        using var ws = new ClientWebSocket();
        await ws.ConnectAsync(new Uri(host.WsUrl), CancellationToken.None);

        // 1. Setup -> setupComplete
        await SendTextAsync(ws, """
        {
          "setup": {
            "systemInstruction": { "parts": [{ "text": "Tu es Patate" }] },
            "tools": [{
              "functionDeclarations": [
                { "name": "set_emotion", "description": "Emotion", "behavior": "NON_BLOCKING" },
                { "name": "take_photo", "description": "Photo" }
              ]
            }]
          }
        }
        """);
        string setupReply = await ReceiveTextAsync(ws);
        Assert.Contains("\"setupComplete\"", setupReply);

        // 2. Greeting via clientContent -> audio 24 kHz + outputTranscription + turnComplete
        await SendTextAsync(ws, """
        { "clientContent": { "turns": [{ "role": "user", "parts": [{ "text": "Dis Bonjour." }] }], "turnComplete": true } }
        """);
        List<string> greetingMsgs = await ReceiveUntilTurnCompleteAsync(ws);
        Assert.Contains(greetingMsgs, m => m.Contains("audio/pcm;rate=24000"));
        Assert.Contains(greetingMsgs, m => m.Contains("\"outputTranscription\"") && m.Contains("Bonjour !"));
        Assert.Contains(greetingMsgs, m => m.Contains("\"turnComplete\":true"));

        // 3. Parole PCM 16 kHz + silence -> VAD -> STT -> inputTranscription -> toolCall take_photo
        byte[] voice = VadAndAudioTests.MakeSinePcm16(16000, 100);
        byte[] silence = new byte[3200];
        for (int i = 0; i < 4; i++)
        {
            await SendTextAsync(ws, BuildAudioMsg(voice));
        }
        for (int i = 0; i < 4; i++)
        {
            await SendTextAsync(ws, BuildAudioMsg(silence));
        }

        string? inputTx = null;
        string? photoToolCall = null;
        for (int i = 0; i < 5 && photoToolCall is null; i++)
        {
            string msg = await ReceiveTextAsync(ws);
            if (msg.Contains("inputTranscription"))
            {
                inputTx = msg;
            }
            if (msg.Contains("\"take_photo\""))
            {
                photoToolCall = msg;
            }
        }
        Assert.NotNull(inputTx);
        Assert.Contains("Regarde ma carte", inputTx);
        Assert.NotNull(photoToolCall);

        // 4. Client renvoie toolResponse avec JPEG inlineData
        byte[] jpeg = { 0xFF, 0xD8, 0xFF, 0xE0, 0x01, 0x02 };
        await SendTextAsync(ws, $$"""
        {
          "toolResponse": {
            "functionResponses": [{
              "id": "tc_photo",
              "name": "take_photo",
              "response": { "result": "Voici la photo." },
              "parts": [{ "inlineData": { "mimeType": "image/jpeg", "data": "{{Convert.ToBase64String(jpeg)}}" } }]
            }]
          }
        }
        """);

        // Serveur envoie set_emotion (après éventuels chunks d'accusé vocal take_photo) -> client acquitte -> audio + transcript + turnComplete
        string? emoCall = null;
        for (int i = 0; i < 6 && emoCall is null; i++)
        {
            string msg = await ReceiveTextAsync(ws);
            if (msg.Contains("\"set_emotion\""))
            {
                emoCall = msg;
            }
        }
        Assert.NotNull(emoCall);
        await SendTextAsync(ws, """
        { "toolResponse": { "functionResponses": [{ "id": "tc_emo", "name": "set_emotion", "response": { "result": "ok" } }] } }
        """);

        List<string> visionMsgs = await ReceiveUntilTurnCompleteAsync(ws);
        Assert.Contains(visionMsgs, m => m.Contains("audio/pcm;rate=24000"));
        Assert.Contains(visionMsgs, m => m.Contains("C'est un 5 rouge !") || m.Contains("C\\u0027est un 5 rouge !"));

        // Vérifie que le LLM a bien reçu le JPEG au tour 3
        Assert.Equal(3, llmCalls.Count);
        Assert.Contains(llmCalls[2].Messages, m => m.Role == "tool" && m.Images is { Count: 1 } && m.Images[0].SequenceEqual(jpeg));
    }

    [Fact]
    public async Task SilentToolPlayFart_EmitsToolCallAndTurnCompleteWithoutAudio()
    {
        var fakeLlm = new FakeLlm((_, _) => Task.FromResult(new LlmResponse(
            "Oups",
            new[] { new LlmToolCall("tc_fart", "play_fart", new Dictionary<string, object?>()) },
            "fake")));

        await using TestVoiceHost host = await TestVoiceHost.StartAsync(new FakeStt("Fais un prout"), fakeLlm, new FakeTts(new byte[4800]));
        using var ws = new ClientWebSocket();
        await ws.ConnectAsync(new Uri(host.WsUrl), CancellationToken.None);

        await SendTextAsync(ws, """{"setup":{"systemInstruction":{"parts":[{"text":"SYS"}]}}}""");
        _ = await ReceiveTextAsync(ws);

        await SendTextAsync(ws, """{"clientContent":{"turns":[{"role":"user","parts":[{"text":"Fais un prout"}]}],"turnComplete":true}}""");

        string toolMsg = await ReceiveTextAsync(ws);
        Assert.Contains("\"play_fart\"", toolMsg);
        await SendTextAsync(ws, """{"toolResponse":{"functionResponses":[{"id":"tc_fart","name":"play_fart","response":{"result":"ok"}}]}}""");

        List<string> tail = await ReceiveUntilTurnCompleteAsync(ws);
        Assert.DoesNotContain(tail, m => m.Contains("audio/pcm;rate=24000"));
    }

    [Fact]
    public async Task TerminalToolEndConversation_SendsAudioBeforeToolCall()
    {
        var fakeLlm = new FakeLlm((_, _) => Task.FromResult(new LlmResponse(
            "Bye !",
            new[] { new LlmToolCall("tc_end", "end_conversation", new Dictionary<string, object?>()) },
            "fake")));

        await using TestVoiceHost host = await TestVoiceHost.StartAsync(new FakeStt("Au revoir"), fakeLlm, new FakeTts(new byte[4800]));
        using var ws = new ClientWebSocket();
        await ws.ConnectAsync(new Uri(host.WsUrl), CancellationToken.None);

        await SendTextAsync(ws, """{"setup":{"systemInstruction":{"parts":[{"text":"SYS"}]}}}""");
        _ = await ReceiveTextAsync(ws);

        await SendTextAsync(ws, """{"clientContent":{"turns":[{"role":"user","parts":[{"text":"Au revoir"}]}],"turnComplete":true}}""");

        var seen = new List<string>();
        while (true)
        {
            string msg = await ReceiveTextAsync(ws);
            seen.Add(msg);
            if (msg.Contains("\"end_conversation\""))
            {
                await SendTextAsync(ws, """{"toolResponse":{"functionResponses":[{"id":"tc_end","name":"end_conversation","response":{"result":"ok"}}]}}""");
                break;
            }
        }
        int audioIdx = seen.FindIndex(m => m.Contains("audio/pcm;rate=24000"));
        int toolIdx = seen.FindIndex(m => m.Contains("\"end_conversation\""));
        Assert.True(audioIdx >= 0 && toolIdx > audioIdx, "L'audio 'Bye !' doit partir avant end_conversation.");
    }

    [Fact]
    public async Task BargeInSpeech_CancelsInFlightTurnAndEmitsInterrupted()
    {
        var firstTurnStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int callCount = 0;
        var fakeLlm = new FakeLlm(async (_, ct) =>
        {
            int n = Interlocked.Increment(ref callCount);
            if (n == 1)
            {
                firstTurnStarted.TrySetResult();
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
                return new LlmResponse("Ne doit pas partir", Array.Empty<LlmToolCall>(), "fake");
            }
            return new LlmResponse("Nouvelle réponse !", Array.Empty<LlmToolCall>(), "fake");
        });

        await using TestVoiceHost host = await TestVoiceHost.StartAsync(new FakeStt("Attends"), fakeLlm, new FakeTts(new byte[4800]));
        using var ws = new ClientWebSocket();
        await ws.ConnectAsync(new Uri(host.WsUrl), CancellationToken.None);

        await SendTextAsync(ws, """{"setup":{"systemInstruction":{"parts":[{"text":"SYS"}]}}}""");
        _ = await ReceiveTextAsync(ws);

        // Tour 1 lent en cours
        await SendTextAsync(ws, """{"clientContent":{"turns":[{"role":"user","parts":[{"text":"Raconte une longue histoire"}]}],"turnComplete":true}}""");
        await firstTurnStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));

        // Nouvelle parole utilisateur -> doit interrompre le tour 1 puis répondre au tour 2
        byte[] voice = VadAndAudioTests.MakeSinePcm16(16000, 100);
        byte[] silence = new byte[3200];
        for (int i = 0; i < 4; i++)
        {
            await SendTextAsync(ws, BuildAudioMsg(voice));
        }
        for (int i = 0; i < 4; i++)
        {
            await SendTextAsync(ws, BuildAudioMsg(silence));
        }

        List<string> msgs = await ReceiveUntilTurnCompleteAsync(ws);
        Assert.Contains(msgs, m => m.Contains("\"interrupted\":true"));
        Assert.Contains(msgs, m => m.Contains("Nouvelle r"));
    }

    [Fact]
    public async Task LowRmsBackgroundSpeech_DoesNotInterruptInFlightTurn()
    {
        var llmStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLlm = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fakeLlm = new FakeLlm(async (_, ct) =>
        {
            llmStarted.TrySetResult();
            await releaseLlm.Task.WaitAsync(ct);
            return new LlmResponse("J'adore les calamars !", Array.Empty<LlmToolCall>(), "fake");
        });

        await using TestVoiceHost host = await TestVoiceHost.StartAsync(
            new FakeStt("bruit"),
            fakeLlm,
            new FakeTts(new byte[4800]),
            bargeInMinRms: 2000);
        using var ws = new ClientWebSocket();
        await ws.ConnectAsync(new Uri(host.WsUrl), CancellationToken.None);

        await SendTextAsync(ws, """{"setup":{"systemInstruction":{"parts":[{"text":"SYS"}]}}}""");
        _ = await ReceiveTextAsync(ws);

        await SendTextAsync(ws, """{"clientContent":{"turns":[{"role":"user","parts":[{"text":"Tu aimes les calamars ?"}]}],"turnComplete":true}}""");
        await llmStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));

        // Bruit de fond faible (~RMS 707 < BargeInMinRms 2000) qui déclenche quand même le VAD (> 500) :
        // NE DOIT PAS interrompre la réponse LLM en cours.
        byte[] softBackground = VadAndAudioTests.MakeSinePcm16(16000, 100, amplitude: 1000);
        byte[] silence = new byte[3200];
        for (int i = 0; i < 4; i++)
        {
            await SendTextAsync(ws, BuildAudioMsg(softBackground));
        }
        for (int i = 0; i < 4; i++)
        {
            await SendTextAsync(ws, BuildAudioMsg(silence));
        }

        releaseLlm.TrySetResult();
        List<string> msgs = await ReceiveUntilTurnCompleteAsync(ws);
        Assert.DoesNotContain(msgs, m => m.Contains("\"interrupted\":true"));
        Assert.Contains(msgs, m => m.Contains("calamars"));
    }

    [Fact]
    public async Task AllowBargeInFalse_IgnoresLoudSpeechDuringActiveTurnAndResumesListeningAfter()
    {
        int llmCalls = 0;
        var turn1Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTurn1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fakeLlm = new FakeLlm(async (_, ct) =>
        {
            int n = Interlocked.Increment(ref llmCalls);
            if (n == 1)
            {
                turn1Started.TrySetResult();
                await releaseTurn1.Task.WaitAsync(ct);
                return new LlmResponse("Reponse 1 complete !", Array.Empty<LlmToolCall>(), "fake");
            }
            return new LlmResponse("Reponse 2 apres ecoute !", Array.Empty<LlmToolCall>(), "fake");
        });

        await using TestVoiceHost host = await TestVoiceHost.StartAsync(
            new FakeStt("Question suivante"),
            fakeLlm,
            new FakeTts(new byte[4800]),
            allowBargeIn: false);
        using var ws = new ClientWebSocket();
        await ws.ConnectAsync(new Uri(host.WsUrl), CancellationToken.None);

        await SendTextAsync(ws, """{"setup":{"systemInstruction":{"parts":[{"text":"SYS"}]}}}""");
        _ = await ReceiveTextAsync(ws);

        await SendTextAsync(ws, """{"clientContent":{"turns":[{"role":"user","parts":[{"text":"Question 1"}]}],"turnComplete":true}}""");
        await turn1Started.Task.WaitAsync(TimeSpan.FromSeconds(3));

        // Même une voix TRÈS forte pendant le tour 1 est totalement ignorée (pas d'interruption, pas de mise en file)
        byte[] loudVoice = VadAndAudioTests.MakeSinePcm16(16000, 100, amplitude: 12000);
        byte[] silence = new byte[3200];
        for (int i = 0; i < 4; i++)
        {
            await SendTextAsync(ws, BuildAudioMsg(loudVoice));
        }
        for (int i = 0; i < 4; i++)
        {
            await SendTextAsync(ws, BuildAudioMsg(silence));
        }

        releaseTurn1.TrySetResult();
        List<string> msgs1 = await ReceiveUntilTurnCompleteAsync(ws);
        Assert.DoesNotContain(msgs1, m => m.Contains("\"interrupted\":true"));
        Assert.Contains(msgs1, m => m.Contains("Reponse 1 complete !"));
        Assert.Equal(1, llmCalls);

        // Une fois le tour 1 terminé, une nouvelle phrase est bien écoutée et traitée.
        for (int i = 0; i < 4; i++)
        {
            await SendTextAsync(ws, BuildAudioMsg(loudVoice));
        }
        for (int i = 0; i < 4; i++)
        {
            await SendTextAsync(ws, BuildAudioMsg(silence));
        }

        List<string> msgs2 = await ReceiveUntilTurnCompleteAsync(ws);
        Assert.Contains(msgs2, m => m.Contains("Reponse 2 apres ecoute !"));
        Assert.Equal(2, llmCalls);
    }

    [Fact]
    public async Task LlmIgnoreToken_SilencesResponseAndRemovesIgnoredTurnFromHistory()
    {
        var seenHistories = new List<int>();
        int call = 0;
        var fakeLlm = new FakeLlm((req, _) =>
        {
            call++;
            seenHistories.Add(req.Messages.Count);
            if (call == 1)
            {
                Assert.Contains("[IGNORE]", req.SystemPrompt);
                return Task.FromResult(new LlmResponse("[IGNORE]", Array.Empty<LlmToolCall>(), "fake"));
            }
            return Task.FromResult(new LlmResponse("Salut toi !", Array.Empty<LlmToolCall>(), "fake"));
        });

        await using TestVoiceHost host = await TestVoiceHost.StartAsync(
            new FakeStt("Passe-moi le sel"),
            fakeLlm,
            new FakeTts(new byte[4800]),
            allowIgnoreResponse: true);
        using var ws = new ClientWebSocket();
        await ws.ConnectAsync(new Uri(host.WsUrl), CancellationToken.None);

        await SendTextAsync(ws, """{"setup":{"systemInstruction":{"parts":[{"text":"SYS"}]}}}""");
        _ = await ReceiveTextAsync(ws);

        byte[] voice = VadAndAudioTests.MakeSinePcm16(16000, 100);
        byte[] silence = new byte[3200];
        for (int i = 0; i < 4; i++)
        {
            await SendTextAsync(ws, BuildAudioMsg(voice));
        }
        for (int i = 0; i < 4; i++)
        {
            await SendTextAsync(ws, BuildAudioMsg(silence));
        }

        List<string> ignoredMsgs = await ReceiveUntilTurnCompleteAsync(ws);
        Assert.DoesNotContain(ignoredMsgs, m => m.Contains("audio/pcm;rate=24000"));
        Assert.DoesNotContain(ignoredMsgs, m => m.Contains("outputTranscription"));

        // Tour suivant : l'historique ne contient PAS la phrase ignorée (toujours 1 seul message user).
        await SendTextAsync(ws, """{"clientContent":{"turns":[{"role":"user","parts":[{"text":"Coucou Patate"}]}],"turnComplete":true}}""");
        List<string> realMsgs = await ReceiveUntilTurnCompleteAsync(ws);
        Assert.Contains(realMsgs, m => m.Contains("Salut toi !"));
        Assert.Equal(new[] { 1, 1 }, seenHistories);
    }

    [Fact]
    public async Task CalibrationTextWithoutToolCall_AutoTriggersRunCalibrationAfterSpeaking()
    {
        // Reproduit le bug Meta Spark : l'utilisateur dit "calibration", le LLM répond "Je me recalibre !" avec tools=[]
        var fakeLlm = new FakeLlm((_, _) => Task.FromResult(new LlmResponse(
            "Je me recalibre !",
            Array.Empty<LlmToolCall>(),
            "fake")));

        await using TestVoiceHost host = await TestVoiceHost.StartAsync(new FakeStt("calibration"), fakeLlm, new FakeTts(new byte[4800]));
        using var ws = new ClientWebSocket();
        await ws.ConnectAsync(new Uri(host.WsUrl), CancellationToken.None);

        await SendTextAsync(ws, """
        {
          "setup": {
            "systemInstruction": { "parts": [{ "text": "SYS" }] },
            "tools": [{ "functionDeclarations": [{ "name": "run_calibration", "description": "Calibrer" }] }]
          }
        }
        """);
        _ = await ReceiveTextAsync(ws);

        await SendTextAsync(ws, """{"clientContent":{"turns":[{"role":"user","parts":[{"text":"calibration"}]}],"turnComplete":true}}""");

        var seen = new List<string>();
        while (true)
        {
            string msg = await ReceiveTextAsync(ws);
            seen.Add(msg);
            if (msg.Contains("\"run_calibration\""))
            {
                using var doc = JsonDocument.Parse(msg);
                string callId = doc.RootElement.GetProperty("toolCall").GetProperty("functionCalls")[0].GetProperty("id").GetString()!;
                string respJson = JsonSerializer.Serialize(new
                {
                    toolResponse = new
                    {
                        functionResponses = new[]
                        {
                            new { id = callId, name = "run_calibration", response = new { result = "ok" } },
                        },
                    },
                });
                await SendTextAsync(ws, respJson);
                break;
            }
        }

        int audioIdx = seen.FindIndex(m => m.Contains("audio/pcm;rate=24000"));
        int toolIdx = seen.FindIndex(m => m.Contains("\"run_calibration\""));
        Assert.True(audioIdx >= 0 && toolIdx > audioIdx, "L'audio 'Je me recalibre !' doit partir avant run_calibration.");
    }

    [Fact]
    public async Task UnoPlayRefusal_ForcesRetryWhenLlmIgnoresRefusal()
    {
        int call = 0;
        var fakeLlm = new FakeLlm((req, _) =>
        {
            call++;
            if (call == 1)
            {
                return Task.FromResult(new LlmResponse(
                    "Je pose le 6 vert !",
                    new[] { new LlmToolCall("u1", "uno_play_cards", new Dictionary<string, object?> { ["cards"] = "6 vert", ["top"] = "6 bleu" }) },
                    "fake"));
            }
            if (call == 2)
            {
                // Le LLM tente d'ignorer le refus et de parler sans appeler d'outil : le serveur doit bloquer et relancer.
                return Task.FromResult(new LlmResponse("Je pose le 6 vert ! À toi !", Array.Empty<LlmToolCall>(), "fake"));
            }
            if (call == 3)
            {
                Assert.Contains(req.Messages, m => m.Role == "user" && m.Content.Contains("STOP"));
                return Task.FromResult(new LlmResponse(
                    "",
                    new[] { new LlmToolCall("u2", "uno_play_cards", new Dictionary<string, object?> { ["cards"] = "3 bleu", ["top"] = "6 bleu" }) },
                    "fake"));
            }
            return Task.FromResult(new LlmResponse("Je pose le 3 bleu ! À toi !", Array.Empty<LlmToolCall>(), "fake"));
        });

        await using TestVoiceHost host = await TestVoiceHost.StartAsync(new FakeStt("6 bleu"), fakeLlm, new FakeTts(new byte[4800]));
        using var ws = new ClientWebSocket();
        await ws.ConnectAsync(new Uri(host.WsUrl), CancellationToken.None);

        await SendTextAsync(ws, """{"setup":{"systemInstruction":{"parts":[{"text":"SYS"}]}}}""");
        _ = await ReceiveTextAsync(ws);

        await SendTextAsync(ws, """{"clientContent":{"turns":[{"role":"user","parts":[{"text":"J'ai posé un 6 bleu"}]}],"turnComplete":true}}""");

        string tool1 = await ReceiveTextAsync(ws);
        Assert.Contains("\"uno_play_cards\"", tool1);
        await SendTextAsync(ws, """{"toolResponse":{"functionResponses":[{"id":"u1","name":"uno_play_cards","response":{"result":"Coup refusé : « 6 vert » n'est pas en main. Cartes jouables sur « 6 bleu » : « 3 bleu »."}}]}}""");

        string tool2 = await ReceiveTextAsync(ws);
        Assert.Contains("\"3 bleu\"", tool2);
        await SendTextAsync(ws, """{"toolResponse":{"functionResponses":[{"id":"u2","name":"uno_play_cards","response":{"result":"Tu poses « 3 bleu ». Il te reste 7 cartes."}}]}}""");

        List<string> tail = await ReceiveUntilTurnCompleteAsync(ws);
        Assert.Contains(tail, m => m.Contains("Je pose le 3 bleu"));
        Assert.DoesNotContain(tail, m => m.Contains("6 vert"));
    }

    [Fact]
    public async Task UnoSetPileWithoutPlay_ForcesUnoPlayCardsBeforeSpeaking()
    {
        int call = 0;
        var fakeLlm = new FakeLlm((req, _) =>
        {
            call++;
            if (call == 1)
            {
                return Task.FromResult(new LlmResponse(
                    "",
                    new[] { new LlmToolCall("p1", "uno_set_pile", new Dictionary<string, object?> { ["top"] = "6 bleu" }) },
                    "fake"));
            }
            if (call == 2)
            {
                // Le LLM hallucine une pose sans appeler uno_play_cards : le serveur doit bloquer et forcer l'appel outil.
                return Task.FromResult(new LlmResponse("Je pose un 6 vert ! À ton tour !", Array.Empty<LlmToolCall>(), "fake"));
            }
            if (call == 3)
            {
                Assert.Contains(req.Messages, m => m.Role == "user" && m.Content.Contains("STOP"));
                return Task.FromResult(new LlmResponse(
                    "",
                    new[] { new LlmToolCall("u1", "uno_play_cards", new Dictionary<string, object?> { ["cards"] = "8 bleu", ["top"] = "6 bleu" }) },
                    "fake"));
            }
            return Task.FromResult(new LlmResponse("Je pose le 8 bleu ! À toi !", Array.Empty<LlmToolCall>(), "fake"));
        });

        await using TestVoiceHost host = await TestVoiceHost.StartAsync(new FakeStt("6 bleu"), fakeLlm, new FakeTts(new byte[4800]));
        using var ws = new ClientWebSocket();
        await ws.ConnectAsync(new Uri(host.WsUrl), CancellationToken.None);

        await SendTextAsync(ws, """{"setup":{"systemInstruction":{"parts":[{"text":"SYS"}]}}}""");
        _ = await ReceiveTextAsync(ws);

        await SendTextAsync(ws, """{"clientContent":{"turns":[{"role":"user","parts":[{"text":"J'ai posé le 6 bleu"}]}],"turnComplete":true}}""");

        string tool1 = await ReceiveTextAsync(ws);
        Assert.Contains("\"uno_set_pile\"", tool1);
        await SendTextAsync(ws, """{"toolResponse":{"functionResponses":[{"id":"p1","name":"uno_set_pile","response":{"result":"Compris, la pile est « 6 bleu ». Cartes jouables de ta main (8) : « 8 bleu », « 3 bleu ». Appelle uno_play_cards avec l'une d'elles et top='6 bleu'."}}]}}""");

        string tool2 = await ReceiveTextAsync(ws);
        Assert.Contains("\"uno_play_cards\"", tool2);
        Assert.Contains("\"8 bleu\"", tool2);
        await SendTextAsync(ws, """{"toolResponse":{"functionResponses":[{"id":"u1","name":"uno_play_cards","response":{"result":"Tu poses « 8 bleu ». Il te reste 7 cartes."}}]}}""");

        List<string> tail = await ReceiveUntilTurnCompleteAsync(ws);
        Assert.Contains(tail, m => m.Contains("Je pose le 8 bleu"));
        Assert.DoesNotContain(tail, m => m.Contains("6 vert"));
    }

    [Fact]
    public async Task DirectSpeakToolResponse_SpeaksDirectlyWithoutSecondLlmRound()
    {
        int llmCalls = 0;
        var fakeLlm = new FakeLlm((_, _) =>
        {
            llmCalls++;
            return Task.FromResult(new LlmResponse(
                "",
                new[] { new LlmToolCall("t1", "uno_play_turn", new Dictionary<string, object?> { ["top"] = "6 bleu" }) },
                "fake"));
        });

        await using TestVoiceHost host = await TestVoiceHost.StartAsync(new FakeStt("6 bleu"), fakeLlm, new FakeTts(new byte[4800]));
        using var ws = new ClientWebSocket();
        await ws.ConnectAsync(new Uri(host.WsUrl), CancellationToken.None);

        await SendTextAsync(ws, """{"setup":{"systemInstruction":{"parts":[{"text":"SYS"}]}}}""");
        _ = await ReceiveTextAsync(ws);

        await SendTextAsync(ws, """{"clientContent":{"turns":[{"role":"user","parts":[{"text":"J'ai posé un 6 bleu"}]}],"turnComplete":true}}""");

        string toolMsg = await ReceiveTextAsync(ws);
        Assert.Contains("\"uno_play_turn\"", toolMsg);
        await SendTextAsync(ws, """{"toolResponse":{"functionResponses":[{"id":"t1","name":"uno_play_turn","response":{"result":"[SPEAK] Hop, je pose le 8 bleu ! À toi !"}}]}}""");

        List<string> tail = await ReceiveUntilTurnCompleteAsync(ws);
        Assert.Equal(1, llmCalls);
        Assert.Contains(tail, m => m.Contains("audio/pcm;rate=24000"));
        Assert.Contains(tail, m => m.Contains("Hop, je pose le 8 bleu"));
        Assert.DoesNotContain(tail, m => m.Contains("[SPEAK]"));
    }

    [Fact]
    public async Task ClientTurnComplete_FlushesBufferedSpeechBeforeVadSilenceTimeout()
    {
        var fakeLlm = new FakeLlm((_, _) => Task.FromResult(new LlmResponse("Reçu !", Array.Empty<LlmToolCall>(), "fake")));
        await using TestVoiceHost host = await TestVoiceHost.StartAsync(new FakeStt("Coucou"), fakeLlm, new FakeTts(new byte[4800]));
        using var ws = new ClientWebSocket();
        await ws.ConnectAsync(new Uri(host.WsUrl), CancellationToken.None);

        await SendTextAsync(ws, """{"setup":{"systemInstruction":{"parts":[{"text":"SYS"}]}}}""");
        _ = await ReceiveTextAsync(ws);

        // Parole confirmée (3 chunks) SANS attendre le silence VAD -> turnComplete explicite client
        byte[] voice = VadAndAudioTests.MakeSinePcm16(16000, 100);
        for (int i = 0; i < 3; i++)
        {
            await SendTextAsync(ws, BuildAudioMsg(voice));
        }
        await SendTextAsync(ws, """{"clientContent":{"turnComplete":true}}""");

        List<string> msgs = await ReceiveUntilTurnCompleteAsync(ws);
        Assert.Contains(msgs, m => m.Contains("\"inputTranscription\"") && m.Contains("Coucou"));
        Assert.Contains(msgs, m => m.Contains("Re"));
    }

    [Fact]
    public async Task StreamingTtsEngine_StreamsChunksIncrementallyOverWebSocket()
    {
        var fakeLlm = new FakeLlm((_, _) => Task.FromResult(new LlmResponse("Salut en streaming !", Array.Empty<LlmToolCall>(), "fake")));
        var streamingTts = new FakeStreamingTts(new byte[][] { new byte[2400], new byte[2400], new byte[2400] });

        await using TestVoiceHost host = await TestVoiceHost.StartAsync(new FakeStt("Hi"), fakeLlm, streamingTts);
        using var ws = new ClientWebSocket();
        await ws.ConnectAsync(new Uri(host.WsUrl), CancellationToken.None);

        await SendTextAsync(ws, """{"setup":{"systemInstruction":{"parts":[{"text":"SYS"}]}}}""");
        _ = await ReceiveTextAsync(ws);

        await SendTextAsync(ws, """{"clientContent":{"turns":[{"role":"user","parts":[{"text":"Dis salut"}]}],"turnComplete":true}}""");
        List<string> msgs = await ReceiveUntilTurnCompleteAsync(ws);

        int audioChunks = msgs.Count(m => m.Contains("audio/pcm;rate=24000"));
        Assert.Equal(3, audioChunks);
        Assert.True(streamingTts.StreamingUsed);
        Assert.Contains(msgs, m => m.Contains("Salut en streaming !"));
    }

    [Fact]
    public void ShouldForceEndUnoToolCall_DetectsStopPlayingAndAvoidsFalsePositives()
    {
        var tools = new[]
        {
            new ToolDeclaration("uno_end_game", "Termine le Uno", null, NonBlocking: true),
        };

        Assert.True(VoiceSessionHandler.ShouldForceEndUnoToolCall("On va arrêter de jouer. Ok?", "Ouais ok, on arrête !", true, tools));
        Assert.True(VoiceSessionHandler.ShouldForceEndUnoToolCall("Range les cartes s'il te plaît", "Ok !", true, tools));
        Assert.True(VoiceSessionHandler.ShouldForceEndUnoToolCall("Remets ton visage", "Voilà !", true, tools));
        Assert.True(VoiceSessionHandler.ShouldForceEndUnoToolCall("On joue plus au uno", "D'accord", true, tools));

        // Pas de faux positif hors Uno, sur coup normal ou demande de revanche
        Assert.False(VoiceSessionHandler.ShouldForceEndUnoToolCall("On va arrêter de jouer. Ok?", "Ok", false, tools));
        Assert.False(VoiceSessionHandler.ShouldForceEndUnoToolCall("J'ai posé un 6 bleu", "À moi !", true, tools));
        Assert.False(VoiceSessionHandler.ShouldForceEndUnoToolCall("On fait une nouvelle partie ?", "Oui !", true, tools));
    }

    [Fact]
    public async Task ResumedUnoSession_ForcesUnoEndGameWhenLlmForgetsToolCall()
    {
        var fakeLlm = new FakeLlm((_, _) =>
            Task.FromResult(new LlmResponse("Ouais ok, on arrête !", Array.Empty<LlmToolCall>(), "fake")));
        var fakeTts = new FakeTts(new byte[2400]);

        await using TestVoiceHost host = await TestVoiceHost.StartAsync(new FakeStt("On va arrêter de jouer. Ok?"), fakeLlm, fakeTts);
        using var ws = new ClientWebSocket();
        await ws.ConnectAsync(new Uri(host.WsUrl), CancellationToken.None);

        string setup = """
        {
          "setup": {
            "systemInstruction": { "parts": [{ "text": "SYS\n\n[Partie de Uno en cours — REPRISE]\nUne partie de Uno est déjà en cours." }] },
            "tools": [{ "functionDeclarations": [{ "name": "uno_end_game", "description": "Termine le Uno", "behavior": "NON_BLOCKING" }] }]
          }
        }
        """;
        await SendTextAsync(ws, setup);
        _ = await ReceiveTextAsync(ws);

        await SendTextAsync(ws, """{"clientContent":{"turns":[{"role":"user","parts":[{"text":"On va arrêter de jouer. Ok?"}]}],"turnComplete":true}}""");

        // Le serveur doit envoyer un toolCall uno_end_game avant de prononcer la réponse
        string toolCallMsg = await ReceiveTextAsync(ws);
        Assert.Contains("\"toolCall\"", toolCallMsg);
        Assert.Contains("uno_end_game", toolCallMsg);

        using var doc = JsonDocument.Parse(toolCallMsg);
        string callId = doc.RootElement.GetProperty("toolCall").GetProperty("functionCalls")[0].GetProperty("id").GetString()!;
        string toolResp = JsonSerializer.Serialize(new
        {
            toolResponse = new
            {
                functionResponses = new[]
                {
                    new { id = callId, name = "uno_end_game", response = new { result = "ok" } },
                },
            },
        });
        await SendTextAsync(ws, toolResp);

        List<string> rest = await ReceiveUntilTurnCompleteAsync(ws);
        Assert.Contains(rest, m => m.Contains("Ouais ok, on arr"));
        Assert.Contains(rest, m => m.Contains("audio/pcm;rate=24000"));
    }

    [Fact]
    public async Task VisionFailure_ClearsPendingImagesAndFallsBackToTextWithoutPoisoningSession()
    {
        int calls = 0;
        var seenPendingImages = new List<bool>();
        var llm = new FakeLlm((req, _) =>
        {
            calls++;
            bool hasImages = OllamaLlmClient.HasPendingImages(req.Messages);
            seenPendingImages.Add(hasImages);
            if (calls == 1)
            {
                return Task.FromResult(new LlmResponse(
                    "Je regarde.",
                    new[] { new LlmToolCall("cam1", "take_photo", new Dictionary<string, object?>()) },
                    "meta"));
            }
            if (hasImages)
            {
                throw new HttpRequestException("Ollama (gemma4:12b) a répondu 500 : cudaMalloc failed: out of memory");
            }
            if (calls == 3)
            {
                return Task.FromResult(new LlmResponse("Oups, je n'ai pas vu la photo, dis-moi la carte !", Array.Empty<LlmToolCall>(), "meta"));
            }
            return Task.FromResult(new LlmResponse("Super, on continue !", Array.Empty<LlmToolCall>(), "meta"));
        });
        var tts = new FakeTts(new byte[4800]);
        await using var host = await TestVoiceHost.StartAsync(new FakeStt(null), llm, tts);

        using var ws = new ClientWebSocket();
        await ws.ConnectAsync(new Uri(host.WsUrl + "/ws"), CancellationToken.None);

        await SendTextAsync(ws, """
            {"setup":{"generationConfig":{"speechConfig":{"voiceConfig":{"prebuiltVoiceConfig":{"voiceName":"Puck"}}}},"systemInstruction":{"parts":[{"text":"Tu es Patate."}]},"tools":[{"functionDeclarations":[{"name":"take_photo","description":"Photo"}]}]}}
            """);
        Assert.Contains("setupComplete", await ReceiveTextAsync(ws));

        // Tour 1 : demande photo -> vision OOM -> purge images + repli texte immédiat.
        await SendTextAsync(ws, """{"clientContent":{"turns":[{"role":"user","parts":[{"text":"Regarde ma carte"}]}],"turnComplete":true}}""");
        string toolCallMsg = await ReceiveTextAsync(ws);
        Assert.Contains("\"take_photo\"", toolCallMsg);

        string fakeJpegB64 = Convert.ToBase64String(new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 });
        string photoResp = JsonSerializer.Serialize(new
        {
            toolResponse = new
            {
                functionResponses = new[]
                {
                    new
                    {
                        id = "cam1",
                        name = "take_photo",
                        response = new { result = "Voici la photo prise à l'instant." },
                        parts = new[]
                        {
                            new { inlineData = new { mimeType = "image/jpeg", data = fakeJpegB64 } },
                        },
                    },
                },
            },
        });
        await SendTextAsync(ws, photoResp);

        List<string> turn1 = await ReceiveUntilTurnCompleteAsync(ws);
        Assert.Contains(turn1, m => m.Contains("pas vu la photo"));

        // Tour 2 : la session n'est plus bloquée sur l'image et passe directement au LLM texte.
        await SendTextAsync(ws, """{"clientContent":{"turns":[{"role":"user","parts":[{"text":"C'est un zéro bleu"}]}],"turnComplete":true}}""");
        List<string> turn2 = await ReceiveUntilTurnCompleteAsync(ws);
        Assert.Contains(turn2, m => m.Contains("Super, on continue"));

        Assert.Equal(new[] { false, true, false, false }, seenPendingImages);
    }

    [Fact]
    public void ToolForegroundPolicy_ClassifiesSlowAndFastToolsCleanly()
    {
        ToolExecutionPlan photo = ToolForegroundPolicy.Plan(new[]
        {
            new LlmToolCall("c1", "take_photo", new Dictionary<string, object?>()),
        });
        Assert.Equal(ToolExecutionMode.ForegroundWithAck, photo.Mode);
        Assert.Equal("take_photo", photo.PrimaryToolName);
        Assert.Equal("Attends, je regarde !", photo.AckPhrase);

        ToolExecutionPlan wiki = ToolForegroundPolicy.Plan(new[]
        {
            new LlmToolCall("c2", "search_wikipedia", new Dictionary<string, object?> { ["query"] = "Mars" }),
        });
        Assert.Equal(ToolExecutionMode.ForegroundWithAck, wiki.Mode);
        Assert.Equal("Je regarde ça !", wiki.AckPhrase);

        ToolExecutionPlan mixed = ToolForegroundPolicy.Plan(new[]
        {
            new LlmToolCall("c3", "set_emotion", new Dictionary<string, object?> { ["emotion"] = "curious" }),
            new LlmToolCall("c4", "get_weather", new Dictionary<string, object?>()),
        });
        Assert.Equal(ToolExecutionMode.ForegroundWithAck, mixed.Mode);
        Assert.Equal("get_weather", mixed.PrimaryToolName);

        ToolExecutionPlan fast = ToolForegroundPolicy.Plan(new[]
        {
            new LlmToolCall("c5", "set_emotion", new Dictionary<string, object?> { ["emotion"] = "happy" }),
            new LlmToolCall("c6", "uno_play_turn", new Dictionary<string, object?>()),
        });
        Assert.Equal(ToolExecutionMode.ForegroundImmediate, fast.Mode);
        Assert.Null(fast.AckPhrase);
    }

    [Fact]
    public async Task ToolAckAudioCache_SynthesizesOnceAndServesFromMemoryCache()
    {
        var cache = new ToolAckAudioCache();
        int ttsCalls = 0;
        var tts = new CallbackTts((text, _) =>
        {
            Interlocked.Increment(ref ttsCalls);
            return Task.FromResult(new byte[2400]);
        });

        byte[] first = await cache.GetOrSynthesizeAsync(tts, "Attends, je regarde !", "Sadaltager", CancellationToken.None);
        byte[] second = await cache.GetOrSynthesizeAsync(tts, "Attends, je regarde !", "Puck", CancellationToken.None);

        Assert.Equal(2400, first.Length);
        Assert.Same(first, second);
        Assert.Equal(1, ttsCalls);
        Assert.True(cache.TryGetCached(tts, "Attends, je regarde !", null, out byte[] cached));
        Assert.Same(first, cached);
    }

    [Fact]
    public async Task SlowTool_TakePhoto_StreamsAckAudioWhileToolRuns_DoesNotPolluteHistory_AndCachesOnSecondCall()
    {
        var ackPcm = Enumerable.Repeat((byte)0x5A, 2400).ToArray();
        var finalPcm = Enumerable.Repeat((byte)0x3C, 2400).ToArray();
        var ttsTexts = new List<string>();
        var tts = new CallbackTts((text, _) =>
        {
            lock (ttsTexts)
            {
                ttsTexts.Add(text);
            }
            return Task.FromResult(text.Contains("Attends") ? ackPcm : finalPcm);
        });

        int llmCall = 0;
        var historiesSeen = new List<IReadOnlyList<LlmMessage>>();
        var llm = new FakeLlm((req, _) =>
        {
            llmCall++;
            historiesSeen.Add(req.Messages.ToList());
            return llmCall switch
            {
                1 => Task.FromResult(new LlmResponse(
                    "",
                    new[] { new LlmToolCall("p1", "take_photo", new Dictionary<string, object?> { ["camera"] = "front" }) },
                    "meta")),
                2 => Task.FromResult(new LlmResponse("Je vois un dino vert !", Array.Empty<LlmToolCall>(), "ollama")),
                3 => Task.FromResult(new LlmResponse(
                    "",
                    new[] { new LlmToolCall("p2", "take_photo", new Dictionary<string, object?> { ["camera"] = "front" }) },
                    "meta")),
                _ => Task.FromResult(new LlmResponse("Et maintenant un chat !", Array.Empty<LlmToolCall>(), "ollama")),
            };
        });

        await using var host = await TestVoiceHost.StartAsync(new FakeStt(null), llm, tts, allowBargeIn: false);
        using var ws = new ClientWebSocket();
        await ws.ConnectAsync(new Uri(host.WsUrl + "/ws"), CancellationToken.None);

        await SendTextAsync(ws, """
            {"setup":{"generationConfig":{"speechConfig":{"voiceConfig":{"prebuiltVoiceConfig":{"voiceName":"Sadaltager"}}}},"systemInstruction":{"parts":[{"text":"Tu es Patate."}]},"tools":[{"functionDeclarations":[{"name":"take_photo","description":"Photo"}]}]}}
            """);
        Assert.Contains("setupComplete", await ReceiveTextAsync(ws));

        // --- Appel 1 (cache froid) : toolCall part tout de suite, puis l'audio d'attente arrive PENDANT que la photo se prend ---
        await SendTextAsync(ws, """{"clientContent":{"turns":[{"role":"user","parts":[{"text":"Regarde ça"}]}],"turnComplete":true}}""");

        string firstMsg = await ReceiveTextAsync(ws);
        Assert.Contains("\"take_photo\"", firstMsg);

        // Avant même d'envoyer toolResponse (simulation d'un take_photo lent), l'audio d'attente doit arriver sans turnComplete !
        string ackMsg = await ReceiveTextAsync(ws);
        Assert.Contains("audio/pcm;rate=24000", ackMsg);
        Assert.Contains(Convert.ToBase64String(ackPcm), ackMsg);
        Assert.DoesNotContain("\"turnComplete\":true", ackMsg);
        Assert.DoesNotContain("\"outputTranscription\"", ackMsg);

        string jpegB64 = Convert.ToBase64String(new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 });
        await SendTextAsync(ws, $$$"""
            {"toolResponse":{"functionResponses":[{"id":"p1","name":"take_photo","response":{"result":"Voici la photo."},"parts":[{"inlineData":{"mimeType":"image/jpeg","data":"{{{jpegB64}}}"}}]}]}}
            """);

        List<string> turn1Final = await ReceiveUntilTurnCompleteAsync(ws);
        Assert.Contains(turn1Final, m => m.Contains(Convert.ToBase64String(finalPcm)));
        Assert.Contains(turn1Final, m => m.Contains("\"outputTranscription\"") && m.Contains("Je vois un dino vert !"));
        Assert.Contains(turn1Final, m => m.Contains("\"turnComplete\":true"));

        // Le filler ne doit JAMAIS polluer _history.
        Assert.All(historiesSeen[1], m => Assert.DoesNotContain("Attends, je regarde", m.Content));

        // --- Appel 2 (cache chaud) : le PCM d'attente part instantanément depuis le cache (0 appel TTS supplémentaire), suivi du toolCall ---
        await SendTextAsync(ws, """{"clientContent":{"turns":[{"role":"user","parts":[{"text":"Et là ?"}]}],"turnComplete":true}}""");

        string cachedAckMsg = await ReceiveTextAsync(ws);
        Assert.Contains("audio/pcm;rate=24000", cachedAckMsg);
        Assert.Contains(Convert.ToBase64String(ackPcm), cachedAckMsg);
        Assert.DoesNotContain("\"turnComplete\":true", cachedAckMsg);

        string secondToolMsg = await ReceiveTextAsync(ws);
        Assert.Contains("\"take_photo\"", secondToolMsg);

        await SendTextAsync(ws, $$$"""
            {"toolResponse":{"functionResponses":[{"id":"p2","name":"take_photo","response":{"result":"Voici la photo."},"parts":[{"inlineData":{"mimeType":"image/jpeg","data":"{{{jpegB64}}}"}}]}]}}
            """);

        List<string> turn2Final = await ReceiveUntilTurnCompleteAsync(ws);
        Assert.Contains(turn2Final, m => m.Contains("Et maintenant un chat !"));
        Assert.Contains(turn2Final, m => m.Contains("\"turnComplete\":true"));

        // Le filler n'a été synthétisé qu'UNE SEULE FOIS (cache mémoire réutilisé au 2e appel).
        Assert.Equal(1, ttsTexts.Count(t => t.Contains("Attends, je regarde")));
    }

    [Fact]
    public async Task SlowTool_SearchWikipedia_AckStreamsDuringToolAndRespectsHalfDuplex()
    {
        var ackPcm = Enumerable.Repeat((byte)0x42, 2400).ToArray();
        var finalPcm = Enumerable.Repeat((byte)0x19, 2400).ToArray();
        var tts = new CallbackTts((text, _) =>
            Task.FromResult(text.Contains("Je regarde ça") ? ackPcm : finalPcm));

        int llmCall = 0;
        var llm = new FakeLlm((req, _) =>
        {
            llmCall++;
            return llmCall == 1
                ? Task.FromResult(new LlmResponse(
                    "",
                    new[] { new LlmToolCall("w1", "search_wikipedia", new Dictionary<string, object?> { ["query"] = "Mars" }) },
                    "meta"))
                : Task.FromResult(new LlmResponse("Mars est la planète rouge !", Array.Empty<LlmToolCall>(), "meta"));
        });

        await using var host = await TestVoiceHost.StartAsync(new FakeStt("bruit"), llm, tts, allowBargeIn: false);
        using var ws = new ClientWebSocket();
        await ws.ConnectAsync(new Uri(host.WsUrl + "/ws"), CancellationToken.None);

        await SendTextAsync(ws, """
            {"setup":{"generationConfig":{"speechConfig":{"voiceConfig":{"prebuiltVoiceConfig":{"voiceName":"Sadaltager"}}}},"systemInstruction":{"parts":[{"text":"Tu es Patate."}]},"tools":[{"functionDeclarations":[{"name":"search_wikipedia","description":"Wiki"}]}]}}
            """);
        Assert.Contains("setupComplete", await ReceiveTextAsync(ws));

        await SendTextAsync(ws, """{"clientContent":{"turns":[{"role":"user","parts":[{"text":"C'est quoi Mars ?"}]}],"turnComplete":true}}""");

        string toolMsg = await ReceiveTextAsync(ws);
        Assert.Contains("\"search_wikipedia\"", toolMsg);

        // L'accusé vocal arrive pendant l'attente de Wikipédia.
        string ackMsg = await ReceiveTextAsync(ws);
        Assert.Contains(Convert.ToBase64String(ackPcm), ackMsg);
        Assert.DoesNotContain("\"turnComplete\":true", ackMsg);

        // En half-duplex (AllowBargeIn=false), de l'audio micro reçu pendant l'outil lent ne doit PAS couper le tour.
        byte[] loud = VadAndAudioTests.MakeSinePcm16(16000, 100);
        await SendTextAsync(ws, BuildAudioMsg(loud));

        await SendTextAsync(ws, """
            {"toolResponse":{"functionResponses":[{"id":"w1","name":"search_wikipedia","response":{"result":"Mars est la quatrième planète du Système solaire."}}]}}
            """);

        List<string> rest = await ReceiveUntilTurnCompleteAsync(ws);
        Assert.DoesNotContain(rest, m => m.Contains("\"interrupted\":true"));
        Assert.Contains(rest, m => m.Contains("\"outputTranscription\"") && m.Contains("Mars est la plan"));
        Assert.Contains(rest, m => m.Contains("\"turnComplete\":true"));
    }

    private static string BuildAudioMsg(byte[] pcm16k) => JsonSerializer.Serialize(new
    {
        realtimeInput = new
        {
            audio = new
            {
                data = Convert.ToBase64String(pcm16k),
                mimeType = "audio/pcm;rate=16000",
            },
        },
    });

    private static async Task SendTextAsync(ClientWebSocket ws, string text)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        await ws.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None);
    }

    private static async Task<string> ReceiveTextAsync(ClientWebSocket ws)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        byte[] buf = new byte[16384];
        using var ms = new MemoryStream();
        WebSocketReceiveResult res;
        do
        {
            res = await ws.ReceiveAsync(buf, cts.Token);
            ms.Write(buf, 0, res.Count);
        }
        while (!res.EndOfMessage);
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static async Task<List<string>> ReceiveUntilTurnCompleteAsync(ClientWebSocket ws)
    {
        var list = new List<string>();
        for (int i = 0; i < 20; i++)
        {
            string msg = await ReceiveTextAsync(ws);
            list.Add(msg);
            if (msg.Contains("\"turnComplete\":true"))
            {
                break;
            }
        }
        return list;
    }

    private sealed class TestVoiceHost : IAsyncDisposable
    {
        private readonly WebApplication _app;
        public string HttpUrl { get; }
        public string WsUrl { get; }

        private TestVoiceHost(WebApplication app, string httpUrl)
        {
            _app = app;
            HttpUrl = httpUrl;
            WsUrl = httpUrl.Replace("http://", "ws://");
        }

        public static async Task<TestVoiceHost> StartAsync(
            ISttEngine stt,
            ILlmClient llm,
            ITtsEngine tts,
            double bargeInMinRms = 1000,
            bool allowBargeIn = true,
            bool allowIgnoreResponse = false)
        {
            var config = new VoiceServerConfig
            {
                Vad = new VadOptions
                {
                    Provider = "energy",
                    SpeechRmsThreshold = 500,
                    AllowBargeIn = allowBargeIn,
                    BargeInMinRms = bargeInMinRms,
                    VoiceZcrThreshold = 0.25,
                    MinSpeechChunks = 3,
                    SilenceTimeoutMs = 300,
                    PreRollMs = 100,
                },
                Llm = new LlmOptions { AllowIgnoreResponse = allowIgnoreResponse },
                Tts = new TtsOptions { ChunkSizeBytes = 2400 },
            };

            WebApplicationBuilder builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            VoiceServerHost.ConfigureServices(builder.Services, config);
            builder.Services.AddSingleton<ISttEngine>(stt);
            builder.Services.AddSingleton<ILlmClient>(llm);
            builder.Services.AddSingleton<ITtsEngine>(tts);

            WebApplication app = builder.Build();
            VoiceServerHost.ConfigurePipeline(app, config);
            await app.StartAsync();

            string address = app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!
                .Addresses.First();
            return new TestVoiceHost(app, address);
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }

    private sealed class FakeStt : ISttEngine
    {
        private readonly string? _text;
        public FakeStt(string? text) => _text = text;
        public string Name => "fake-stt";
        public Task<string?> TranscribeAsync(byte[] pcm16k, CancellationToken ct) => Task.FromResult(_text);
    }

    private sealed class FakeLlm : ILlmClient
    {
        private readonly Func<LlmRequest, CancellationToken, Task<LlmResponse>> _fn;
        public FakeLlm(Func<LlmRequest, CancellationToken, Task<LlmResponse>> fn) => _fn = fn;
        public string Name => "fake-llm";
        public Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken ct) => _fn(request, ct);
    }

    private sealed class FakeTts : ITtsEngine
    {
        private readonly byte[] _pcm;
        public FakeTts(byte[] pcm) => _pcm = pcm;
        public string Name => "fake-tts";
        public Task<byte[]> SynthesizePcm24kAsync(string text, string? voiceHint, CancellationToken ct) => Task.FromResult(_pcm);
    }

    private sealed class CallbackTts : ITtsEngine
    {
        private readonly Func<string, string?, Task<byte[]>> _fn;
        public CallbackTts(Func<string, string?, Task<byte[]>> fn) => _fn = fn;
        public string Name => "callback-tts";
        public Task<byte[]> SynthesizePcm24kAsync(string text, string? voiceHint, CancellationToken ct) => _fn(text, voiceHint);
    }

    private sealed class FakeStreamingTts : IStreamingTtsEngine
    {
        private readonly byte[][] _chunks;
        public bool StreamingUsed { get; private set; }
        public FakeStreamingTts(byte[][] chunks) => _chunks = chunks;
        public string Name => "fake-streaming-tts";
        public Task<byte[]> SynthesizePcm24kAsync(string text, string? voiceHint, CancellationToken ct) =>
            Task.FromResult(Array.Empty<byte>());
        public async Task<int> SynthesizeStreamingPcm24kAsync(
            string text,
            string? voiceHint,
            Func<byte[], CancellationToken, Task> onChunk,
            CancellationToken ct)
        {
            StreamingUsed = true;
            int total = 0;
            foreach (byte[] chunk in _chunks)
            {
                await onChunk(chunk, ct);
                total += chunk.Length;
            }
            return total;
        }
    }
}
