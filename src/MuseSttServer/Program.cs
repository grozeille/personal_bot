using System.Net.WebSockets;
using MuseSttServer;
using Whisper.net.Ggml;

int port = ParseIntArg(args, "--port", int.TryParse(Environment.GetEnvironmentVariable("MUSE_STT_PORT"), out int ep) ? ep : 8766);
string? modelsDir = ReadArg(args, "--models-dir");
string? recordingsDir = ReadArg(args, "--recordings-dir");
string language = ReadArg(args, "--lang") ?? "fr";
string? benchTarget = ReadArg(args, "--bench");

using var loggerFactory = LoggerFactory.Create(b => b.AddSimpleConsole(o =>
{
    o.SingleLine = true;
    o.TimestampFormat = "HH:mm:ss ";
}));
ILogger log = loggerFactory.CreateLogger("MuseSttServer");

string modelArg = (ReadArg(args, "--model") ?? "large-v2").ToLowerInvariant();
GgmlType ggmlType = modelArg switch
{
    "medium" => GgmlType.Medium,
    "small" => GgmlType.Small,
    "large-v2" => GgmlType.LargeV2,
    "turbo" or "large-v3-turbo" => GgmlType.LargeV3Turbo,
    _ => GgmlType.LargeV2,
};

using WhisperCudaEngine engine = await WhisperCudaEngine.CreateAsync(
    modelsDir,
    ggmlType,
    QuantizationType.NoQuantization,
    language,
    logger: log);

if (!string.IsNullOrWhiteSpace(benchTarget))
{
    await RunBenchAsync(engine, benchTarget);
    return;
}

var archive = new VoiceArchive24h(recordingsDir);
log.LogInformation("Archive WAV 24 h : {Dir}", archive.RecordingsDirectory);

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.AddSimpleConsole(o =>
{
    o.SingleLine = true;
    o.TimestampFormat = "HH:mm:ss ";
});
builder.WebHost.UseUrls($"http://0.0.0.0:{port}");

WebApplication app = builder.Build();
app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20) });

app.MapGet("/health", () => Results.Json(new
{
    ok = true,
    model = engine.ModelName,
    runtime = engine.LoadedRuntime,
    recordingsDir = archive.RecordingsDirectory,
}));

app.MapPost("/transcribe", async (HttpContext ctx) =>
{
    using var ms = new MemoryStream();
    await ctx.Request.Body.CopyToAsync(ms, ctx.RequestAborted);
    byte[] raw = ms.ToArray();
    byte[] pcm = StripWavHeaderIfPresent(raw);
    double rms = WhisperCudaEngine.ComputeRms(pcm);
    SttTranscriptionResult res = await engine.TranscribePcm16Async(pcm, isFinal: true, ctx.RequestAborted);
    if (!string.IsNullOrWhiteSpace(res.Text))
    {
        archive.SaveUtterance(pcm, res.Text, rms, res.ElapsedMs, source: "http");
    }
    return Results.Json(new { text = res.Text, ms = res.ElapsedMs, duration_sec = Math.Round(res.DurationSec, 2) });
});

app.Map("/stt", async (HttpContext ctx) =>
{
    if (!ctx.WebSockets.IsWebSocketRequest)
    {
        ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
    }
    using WebSocket ws = await ctx.WebSockets.AcceptWebSocketAsync();
    await SttWebSocketHandler.HandleAsync(ws, engine, archive, log, ctx.RequestAborted);
});

log.LogInformation("MuseSttServer pret sur ws://0.0.0.0:{Port}/stt (health: http://0.0.0.0:{Port}/health, runtime={Runtime})",
    port, port, engine.LoadedRuntime);

await app.RunAsync();

static async Task RunBenchAsync(WhisperCudaEngine engine, string target)
{
    string[] files = Directory.Exists(target)
        ? Directory.GetFiles(target, "utt-*.wav", SearchOption.AllDirectories)
            .OrderByDescending(f => f, StringComparer.OrdinalIgnoreCase)
            .Take(10)
            .ToArray()
        : File.Exists(target) ? new[] { target } : Array.Empty<string>();

    Console.WriteLine($"=== Benchmark Whisper.net ({engine.ModelName}, runtime={engine.LoadedRuntime}) sur {files.Length} WAV ===");
    for (int i = 0; i < files.Length; i++)
    {
        byte[] pcm = StripWavHeaderIfPresent(await File.ReadAllBytesAsync(files[i]));
        SttTranscriptionResult res = await engine.TranscribePcm16Async(pcm, isFinal: true, CancellationToken.None);
        Console.WriteLine($"[{i + 1:D2}] {res.ElapsedMs,4} ms | dur={res.DurationSec,4:F1}s | {Path.GetFileName(files[i])} -> \"{res.Text}\"");
    }
}

static byte[] StripWavHeaderIfPresent(byte[] data)
{
    if (data.Length > 44 && data[0] == 'R' && data[1] == 'I' && data[2] == 'F' && data[3] == 'F')
    {
        // Cherche le chunk "data" (certains WAV ont des chunks extra avant data)
        int pos = 12;
        while (pos + 8 <= data.Length)
        {
            int chunkSize = BitConverter.ToInt32(data, pos + 4);
            if (data[pos] == 'd' && data[pos + 1] == 'a' && data[pos + 2] == 't' && data[pos + 3] == 'a')
            {
                int start = pos + 8;
                int len = Math.Min(Math.Max(0, chunkSize), data.Length - start);
                byte[] pcm = new byte[len];
                Buffer.BlockCopy(data, start, pcm, 0, len);
                return pcm;
            }
            pos += 8 + Math.Max(0, chunkSize) + (chunkSize % 2);
        }
        return data[44..];
    }
    return data;
}

static string? ReadArg(string[] args, string flag)
{
    for (int i = 0; i < args.Length - 1; i++)
    {
        if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase)) return args[i + 1];
    }
    return null;
}

static int ParseIntArg(string[] args, string flag, int fallback) =>
    int.TryParse(ReadArg(args, flag), out int v) && v is > 0 and < 65536 ? v : fallback;
