using System.Net;
using System.Text;
using LocalVoiceServer.Audio;
using LocalVoiceServer.Tts;
using Xunit;

namespace LocalVoiceServer.Tests;

public sealed class TtsEngineTests
{
    [Fact]
    public async Task QwenRustTtsEngine_ReadBinaryStreamFrames_DecodesAudioResamplesAndStopsAtEnd()
    {
        byte[] chunk1 = new byte[4800]; // 100 ms à 24 kHz
        for (int i = 0; i < chunk1.Length; i += 2)
        {
            chunk1[i] = 0x10;
            chunk1[i + 1] = 0x20;
        }
        byte[] chunk2Rate16k = new byte[3200]; // 100 ms à 16 kHz -> rééchantillonné en 24 kHz (~4800 o)
        for (int i = 0; i < chunk2Rate16k.Length; i += 2)
        {
            chunk2Rate16k[i] = 0x30;
            chunk2Rate16k[i + 1] = 0x05;
        }

        using var ms = new MemoryStream();
        WriteFrame(ms, 0, QwenRustTtsEngine.FrameMarkerAudio, 24000, chunk1);
        WriteFrame(ms, 1, QwenRustTtsEngine.FrameMarkerAudio, 16000, chunk2Rate16k);
        WriteFrame(ms, 2, QwenRustTtsEngine.FrameMarkerEnd, 24000, Array.Empty<byte>());
        // Une trame après END ne doit pas être lue
        WriteFrame(ms, 3, QwenRustTtsEngine.FrameMarkerAudio, 24000, new byte[100]);
        ms.Position = 0;

        var received = new List<byte[]>();
        int total = await QwenRustTtsEngine.ReadBinaryStreamFramesAsync(
            ms,
            (pcm, _) =>
            {
                received.Add(pcm);
                return Task.CompletedTask;
            },
            CancellationToken.None);

        Assert.Equal(2, received.Count);
        Assert.Equal(chunk1, received[0]);
        Assert.InRange(received[1].Length, 4790, 4810);
        Assert.Equal(received[0].Length + received[1].Length, total);
    }

    [Fact]
    public async Task QwenRustTtsEngine_ReadBinaryStreamFrames_ThrowsOnErrorMarker()
    {
        using var ms = new MemoryStream();
        WriteFrame(ms, 0, QwenRustTtsEngine.FrameMarkerError, 24000, Encoding.UTF8.GetBytes("CUDA OOM"));
        ms.Position = 0;

        InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            QwenRustTtsEngine.ReadBinaryStreamFramesAsync(ms, (_, _) => Task.CompletedTask, CancellationToken.None));
        Assert.Contains("CUDA OOM", ex.Message);
    }

    [Fact]
    public async Task FallbackTtsEngine_StreamingAndBatch_FallBackOnPrimaryFailureWithCooldown()
    {
        int primaryCalls = 0;
        var failingPrimary = new DelegateStreamingTts(
            "qwen-rust",
            (_, _, _, _) =>
            {
                primaryCalls++;
                throw new HttpRequestException("server down");
            });
        var backup = new DelegateBatchTts("piper", (_, _, _) => Task.FromResult(new byte[] { 1, 2, 3, 4 }));

        using var engine = new FallbackTtsEngine(failingPrimary, backup, cooldown: TimeSpan.FromSeconds(30));

        // 1er appel streaming -> primaire échoue avant le 1er chunk -> repli sur piper
        var streamed = new List<byte[]>();
        int total = await engine.SynthesizeStreamingPcm24kAsync(
            "Bonjour",
            null,
            (chunk, _) =>
            {
                streamed.Add(chunk);
                return Task.CompletedTask;
            },
            CancellationToken.None);

        Assert.Equal(4, total);
        Assert.Single(streamed);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, streamed[0]);
        Assert.Equal(1, primaryCalls);

        // 2e appel pendant le cooldown -> n'appelle plus le primaire
        byte[] batch = await engine.SynthesizePcm24kAsync("Rebonjour", null, CancellationToken.None);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, batch);
        Assert.Equal(1, primaryCalls);
    }

    [Fact]
    public async Task GeminiTtsEngine_RespectsOverrideClientVoiceOption()
    {
        byte[] wav = PcmAudio.WrapWav(new byte[480], 24000);
        string audioB64 = Convert.ToBase64String(wav);
        var capturedBodies = new List<string>();
        var handler = new StubHttpHandler(req =>
        {
            capturedBodies.Add(req.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    $$"""{"steps":[{"type":"model_output","content":[{"type":"audio","data":"{{audioB64}}"}]}]}""",
                    Encoding.UTF8,
                    "application/json"),
            };
        });

        using var http = new HttpClient(handler);

        // OverrideClientVoice = true -> garde "Puck" même si la tablette demande "Sadaltager"
        var forced = new GeminiTtsEngine(http, "k", "gemini-3.8-flash-lite-tts", "Puck", overrideClientVoice: true);
        byte[] pcm1 = await forced.SynthesizePcm24kAsync("Coucou", "Sadaltager", CancellationToken.None);
        Assert.Equal(480, pcm1.Length);
        Assert.Contains("\"voice\":\"Puck\"", capturedBodies[0]);

        // OverrideClientVoice = false -> respecte le voiceHint client
        var hinted = new GeminiTtsEngine(http, "k", "gemini-3.8-flash-lite-tts", "Puck", overrideClientVoice: false);
        byte[] pcm2 = await hinted.SynthesizePcm24kAsync("Coucou", "Sadaltager", CancellationToken.None);
        Assert.Equal(480, pcm2.Length);
        Assert.Contains("\"voice\":\"Sadaltager\"", capturedBodies[1]);
    }

    [Fact]
    public void TtsFactory_ResolvesAliasesAndWrapsFallbackProvider()
    {
        using var http = new HttpClient();

        // "cloud" -> GeminiTtsEngine + repli "windows"
        var cloudOpts = new TtsOptions
        {
            Provider = "cloud",
            FallbackProvider = "windows",
            Gemini = new GeminiTtsOptions { Model = "gemini-3.8-flash-lite-tts", Voice = "Puck", OverrideClientVoice = true },
        };
        ITtsEngine cloudEngine = TtsFactory.Create(cloudOpts, "fake-key", http);
        try
        {
            Assert.IsType<FallbackTtsEngine>(cloudEngine);
            Assert.Contains("gemini-tts (gemini-3.8-flash-lite-tts, Puck)", cloudEngine.Name);
            Assert.Contains("fallback:windows-sapi", cloudEngine.Name);
        }
        finally
        {
            (cloudEngine as IDisposable)?.Dispose();
        }

        // "gpu" avec AutoStart=false + Url définie -> QwenRustTtsEngine sans repli si FallbackProvider vide
        var gpuOpts = new TtsOptions
        {
            Provider = "gpu",
            FallbackProvider = "",
            QwenRust = new QwenRustTtsOptions { AutoStart = false, Url = "http://127.0.0.1:5051", Voice = "aiden", Device = "cuda" },
        };
        ITtsEngine gpuEngine = TtsFactory.Create(gpuOpts, null, http);
        try
        {
            Assert.IsType<QwenRustTtsEngine>(gpuEngine);
            Assert.Contains("qwen3-tts-rust (aiden, cuda)", gpuEngine.Name);
        }
        finally
        {
            (gpuEngine as IDisposable)?.Dispose();
        }
    }

    private static void WriteFrame(Stream s, uint chunkIndex, uint marker, uint sampleRate, byte[] payload)
    {
        WriteBeUInt32(s, chunkIndex);
        WriteBeUInt32(s, marker);
        WriteBeUInt32(s, sampleRate);
        WriteBeUInt32(s, (uint)payload.Length);
        if (payload.Length > 0)
        {
            s.Write(payload, 0, payload.Length);
        }
    }

    private static void WriteBeUInt32(Stream s, uint value)
    {
        s.WriteByte((byte)(value >> 24));
        s.WriteByte((byte)(value >> 16));
        s.WriteByte((byte)(value >> 8));
        s.WriteByte((byte)value);
    }

    private sealed class StubHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _fn;
        public StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> fn) => _fn = fn;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(_fn(request));
    }

    private sealed class DelegateBatchTts : ITtsEngine
    {
        private readonly Func<string, string?, CancellationToken, Task<byte[]>> _fn;
        public DelegateBatchTts(string name, Func<string, string?, CancellationToken, Task<byte[]>> fn)
        {
            Name = name;
            _fn = fn;
        }
        public string Name { get; }
        public Task<byte[]> SynthesizePcm24kAsync(string text, string? voiceHint, CancellationToken ct) => _fn(text, voiceHint, ct);
    }

    private sealed class DelegateStreamingTts : IStreamingTtsEngine
    {
        private readonly Func<string, string?, Func<byte[], CancellationToken, Task>, CancellationToken, Task<int>> _fn;
        public DelegateStreamingTts(string name, Func<string, string?, Func<byte[], CancellationToken, Task>, CancellationToken, Task<int>> fn)
        {
            Name = name;
            _fn = fn;
        }
        public string Name { get; }
        public Task<byte[]> SynthesizePcm24kAsync(string text, string? voiceHint, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<int> SynthesizeStreamingPcm24kAsync(string text, string? voiceHint, Func<byte[], CancellationToken, Task> onChunk, CancellationToken ct) =>
            _fn(text, voiceHint, onChunk, ct);
    }
}
