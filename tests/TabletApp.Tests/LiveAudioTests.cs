using System.Text.Json;
using TabletApp.AI;
using TabletApp.Tests.Support;
using Xunit;

namespace TabletApp.Tests;

public sealed class LiveAudioTests
{
    [Fact]
    public async Task LocalEndpoint_PreservesSoftAudioBelowGoogleSilenceFloor()
    {
        var socket = new FakeLiveSocket();
        var mic = new FakeLiveMic();
        var player = new FakeLivePlayer();
        socket.Script("""{"setupComplete":{}}""");

        using var cts = new CancellationTokenSource();
        var session = new LiveSession(
            "", "SYS", new[] { "happy" }, new[] { "giggle" }, new[] { "nod_yes" },
            socket, mic, player,
            new LiveCallbacks(_ => { }, _ => { }, _ => { }, _ => { }, _ => { }, _ => { }, _ => { }, () => { }, _ => { }),
            idleTimeout: TimeSpan.FromSeconds(30),
            turnTimeout: TimeSpan.FromSeconds(30),
            endpoint: "ws://127.0.0.1:8765");

        Task run = session.RunAsync(cts.Token);
        await WaitForAsync(() => socket.Sent.Any(j => j.Contains("\"turns\"")));
        await Task.Delay(50);

        // Signal doux (~RMS 80 < SilenceFloorRms 150) : ne doit PAS être mis à zéro vers LocalVoiceServer
        byte[] soft = new byte[320];
        for (int i = 0; i < 160; i++)
        {
            soft[i * 2] = 80;
        }
        mic.Push(soft);

        cts.Cancel();
        await run;

        string audioMsg = Assert.Single(socket.Sent, j => j.Contains("realtimeInput"));
        byte[] sentBytes = ExtractAudioBytes(audioMsg);
        Assert.Equal(soft, sentBytes);
    }

    [Fact]
    public async Task DrainTail_MutesMicForSpeakMuteTailAfterSpeakerFinishesDraining()
    {
        var socket = new FakeLiveSocket();
        var mic = new FakeLiveMic();
        var player = new FakeLivePlayer { Drained = false };
        socket.Script(
            """{"setupComplete":{}}""",
            """{"serverContent":{"modelTurn":{"parts":[{"inlineData":{"mimeType":"audio/pcm;rate=24000","data":"QUI="}}]}}}""",
            """{"serverContent":{"turnComplete":true}}""");

        bool turnEnded = false;
        using var cts = new CancellationTokenSource();
        var session = new LiveSession(
            "", "SYS", new[] { "happy" }, new[] { "giggle" }, new[] { "nod_yes" },
            socket, mic, player,
            new LiveCallbacks(
                OnEmotion: _ => { },
                OnSound: _ => { },
                OnGesture: _ => { },
                OnHeardTranscript: _ => { },
                OnRobotTranscript: _ => { },
                OnSpeaking: speaking => { if (!speaking) turnEnded = true; },
                OnGlow: _ => { },
                OnUserSpeech: () => { },
                OnLog: _ => { }),
            idleTimeout: TimeSpan.FromSeconds(30),
            turnTimeout: TimeSpan.FromMilliseconds(150),
            endpoint: "ws://127.0.0.1:8765");

        Task run = session.RunAsync(cts.Token);
        Assert.True(await WaitForAsync(() => turnEnded), "turnComplete aurait dû être traité.");

        // On attend plus que SpeakMuteTail PENDANT que le haut-parleur joue encore
        await Task.Delay(LiveSession.SpeakMuteTail + TimeSpan.FromMilliseconds(100));

        // Le haut-parleur finit de se vider : la queue anti-écho doit démarrer MAINTENANT
        player.Drained = true;
        int mark = socket.Sent.Count;
        byte[] loud = MakeLoudChunk();
        mic.Push(loud);
        string immediateAudio = Assert.Single(socket.Sent.Skip(mark), j => j.Contains("realtimeInput"));
        Assert.All(ExtractAudioBytes(immediateAudio), b => Assert.Equal(0, b));

        // Après SpeakMuteTail, le micro laisse passer la vraie voix
        await Task.Delay(LiveSession.SpeakMuteTail + TimeSpan.FromMilliseconds(100));
        mark = socket.Sent.Count;
        mic.Push(loud);
        string afterTailAudio = Assert.Single(socket.Sent.Skip(mark), j => j.Contains("realtimeInput"));
        Assert.Equal(loud, ExtractAudioBytes(afterTailAudio));

        cts.Cancel();
        await run;
    }

    private static byte[] MakeLoudChunk()
    {
        byte[] loud = new byte[320];
        for (int i = 0; i < loud.Length; i += 2)
        {
            loud[i] = 0x00;
            loud[i + 1] = 0x20; // +8192
        }
        return loud;
    }

    private static byte[] ExtractAudioBytes(string json)
    {
        using var doc = JsonDocument.Parse(json);
        string b64 = doc.RootElement.GetProperty("realtimeInput").GetProperty("audio").GetProperty("data").GetString()!;
        return Convert.FromBase64String(b64);
    }

    private static async Task<bool> WaitForAsync(Func<bool> predicate)
    {
        DateTime end = DateTime.UtcNow.AddSeconds(3);
        while (!predicate())
        {
            if (DateTime.UtcNow >= end)
            {
                return false;
            }
            await Task.Delay(20);
        }
        return true;
    }
}
