using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using MuseSttServer;
using Whisper.net.Ggml;

internal static class Program
{
    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int processId);

    [STAThread]
    private static int Main(string[] args)
    {
        bool consoleMode = args.Contains("--console") || args.Contains("--bench");
        if (consoleMode)
        {
            AttachConsole(-1);
        }

        int port = ParseIntArg(args, "--port", int.TryParse(Environment.GetEnvironmentVariable("MUSE_STT_PORT"), out int ep) ? ep : 8766);
        string? modelsDir = ReadArg(args, "--models-dir");
        string? recordingsDir = ReadArg(args, "--recordings-dir");
        string language = ReadArg(args, "--lang") ?? "fr";
        string? benchTarget = ReadArg(args, "--bench");
        string modelArg = (ReadArg(args, "--model") ?? "large-v2").ToLowerInvariant();
        GgmlType ggmlType = modelArg switch
        {
            "medium" => GgmlType.Medium,
            "small" => GgmlType.Small,
            "large-v2" => GgmlType.LargeV2,
            "turbo" or "large-v3-turbo" => GgmlType.LargeV3Turbo,
            _ => GgmlType.LargeV2,
        };

        string appDataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MuseSttServer");
        Directory.CreateDirectory(appDataDir);
        string logPath = Path.Combine(appDataDir, "server.log");
        var archive = new VoiceArchive24h(recordingsDir);

        // Mode benchmark CLI pur (pas de systray ni de mutex serveur)
        if (!string.IsNullOrWhiteSpace(benchTarget))
        {
            RunBenchSync(modelsDir, ggmlType, language, benchTarget, logPath);
            return 0;
        }

        // Instance unique pour éviter de charger 2 fois le modèle CUDA en VRAM
        using var singleInstance = new Mutex(initiallyOwned: true, @"Local\MuseSttServer_SingleInstance", out bool createdNew);
        if (!createdNew)
        {
            AppendFileLog(logPath, "MuseSttServer deja en cours d'execution — fermeture du doublon.");
            return 0;
        }

        using var cts = new CancellationTokenSource();
        if (consoleMode)
        {
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
            RunServerAsync(args, port, modelsDir, ggmlType, language, archive, logPath, tray: null, cts.Token)
                .GetAwaiter().GetResult();
            return 0;
        }

        ApplicationConfiguration.Initialize();
        using var tray = new SttTrayContext(archive.RecordingsDirectory, logPath, () =>
        {
            try { cts.Cancel(); } catch { }
        });

        Task serverTask = Task.Run(() =>
            RunServerAsync(args, port, modelsDir, ggmlType, language, archive, logPath, tray, cts.Token));

        Application.Run(tray);

        try { cts.Cancel(); } catch { }
        try { serverTask.Wait(TimeSpan.FromSeconds(4)); } catch { }
        return 0;
    }

    private static async Task RunServerAsync(
        string[] args,
        int port,
        string? modelsDir,
        GgmlType ggmlType,
        string language,
        VoiceArchive24h archive,
        string logPath,
        SttTrayContext? tray,
        CancellationToken ct)
    {
        using var loggerFactory = LoggerFactory.Create(b =>
        {
            b.AddProvider(new RollingFileLoggerProvider(logPath));
            b.AddSimpleConsole(o =>
            {
                o.SingleLine = true;
                o.TimestampFormat = "HH:mm:ss ";
            });
        });
        ILogger log = loggerFactory.CreateLogger("MuseSttServer");

        try
        {
            tray?.UpdateState(TrayState.Loading, $"MuseSttServer — Chargement {ggmlType} CUDA…");
            using WhisperCudaEngine engine = await WhisperCudaEngine.CreateAsync(
                modelsDir,
                ggmlType,
                QuantizationType.NoQuantization,
                language,
                logger: log,
                ct: ct).ConfigureAwait(false);

            log.LogInformation("Archive WAV 24 h : {Dir}", archive.RecordingsDirectory);

            WebApplicationBuilder builder = WebApplication.CreateBuilder(args);
            builder.Logging.ClearProviders();
            builder.Logging.AddProvider(new RollingFileLoggerProvider(logPath));
            builder.Logging.SetMinimumLevel(LogLevel.Warning);
            builder.WebHost.UseUrls($"http://0.0.0.0:{port}");

            WebApplication app = builder.Build();
            app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20) });

            string readyLabel = $"MuseSttServer — {engine.LoadedRuntime} :{port} ({engine.ModelName})";

            app.MapGet("/health", () => Results.Json(new
            {
                ok = true,
                model = engine.ModelName,
                runtime = engine.LoadedRuntime,
                recordingsDir = archive.RecordingsDirectory,
            }));

            app.MapPost("/transcribe", async (HttpContext ctx) =>
            {
                tray?.UpdateState(TrayState.Busy, $"MuseSttServer — Transcription ({engine.LoadedRuntime})…");
                try
                {
                    using var ms = new MemoryStream();
                    await ctx.Request.Body.CopyToAsync(ms, ctx.RequestAborted);
                    byte[] pcm = StripWavHeaderIfPresent(ms.ToArray());
                    double rms = WhisperCudaEngine.ComputeRms(pcm);
                    SttTranscriptionResult res = await engine.TranscribePcm16Async(pcm, isFinal: true, ctx.RequestAborted);
                    if (!string.IsNullOrWhiteSpace(res.Text))
                    {
                        archive.SaveUtterance(pcm, res.Text, rms, res.ElapsedMs, source: "http");
                    }
                    tray?.UpdateState(TrayState.Ready, readyLabel, string.IsNullOrWhiteSpace(res.Text) ? null : res.Text);
                    return Results.Json(new { text = res.Text, ms = res.ElapsedMs, duration_sec = Math.Round(res.DurationSec, 2) });
                }
                catch
                {
                    tray?.UpdateState(TrayState.Ready, readyLabel);
                    throw;
                }
            });

            app.Map("/stt", async (HttpContext ctx) =>
            {
                if (!ctx.WebSockets.IsWebSocketRequest)
                {
                    ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                    return;
                }
                using WebSocket ws = await ctx.WebSockets.AcceptWebSocketAsync();
                await SttWebSocketHandler.HandleAsync(ws, engine, archive, log, ctx.RequestAborted, (busy, finalText) =>
                {
                    tray?.UpdateState(busy ? TrayState.Busy : TrayState.Ready,
                        busy ? $"MuseSttServer — Écoute / transcription ({engine.LoadedRuntime})…" : readyLabel,
                        finalText);
                });
            });

            log.LogInformation("MuseSttServer pret sur ws://0.0.0.0:{Port}/stt (runtime={Runtime}, model={Model})",
                port, engine.LoadedRuntime, engine.ModelName);
            tray?.UpdateState(TrayState.Ready, readyLabel);

            await app.RunAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            log.LogInformation("MuseSttServer arrete proprement.");
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Erreur fatale MuseSttServer");
            tray?.UpdateState(TrayState.Error, $"MuseSttServer — Erreur : {ex.Message}");
        }
    }

    private static void RunBenchSync(string? modelsDir, GgmlType ggmlType, string language, string target, string logPath)
    {
        using var lf = LoggerFactory.Create(b => b.AddSimpleConsole(o => { o.SingleLine = true; o.TimestampFormat = "HH:mm:ss "; }));
        ILogger log = lf.CreateLogger("MuseSttServer");
        using WhisperCudaEngine engine = WhisperCudaEngine.CreateAsync(
            modelsDir, ggmlType, QuantizationType.NoQuantization, language, logger: log).GetAwaiter().GetResult();

        string[] files = Directory.Exists(target)
            ? Directory.GetFiles(target, "*.wav", SearchOption.AllDirectories)
                .OrderByDescending(f => f, StringComparer.OrdinalIgnoreCase)
                .Take(12)
                .ToArray()
            : File.Exists(target) ? new[] { target } : Array.Empty<string>();

        Console.WriteLine($"=== Benchmark Whisper.net ({engine.ModelName}, runtime={engine.LoadedRuntime}) sur {files.Length} WAV ===");
        for (int i = 0; i < files.Length; i++)
        {
            byte[] pcm = StripWavHeaderIfPresent(File.ReadAllBytes(files[i]));
            bool isWake = Path.GetFileName(files[i]).StartsWith("wake_", StringComparison.OrdinalIgnoreCase);
            SttTranscriptionResult res = isWake
                ? engine.TranscribeWakePcm16Async(pcm, CancellationToken.None).GetAwaiter().GetResult()
                : engine.TranscribePcm16Async(pcm, isFinal: true, CancellationToken.None).GetAwaiter().GetResult();
            string wakeTag = isWake ? (WakePhraseMatcher.MatchesPatate(res.Text) ? " [WAKE_OK]" : " [WAKE_REJ]") : "";
            Console.WriteLine($"[{i + 1:D2}] {res.ElapsedMs,4} ms | dur={res.DurationSec,4:F1}s | {Path.GetFileName(files[i])} -> \"{res.Text}\"{wakeTag}");
        }
        AppendFileLog(logPath, $"Bench {files.Length} WAVs completed.");
    }

    private static byte[] StripWavHeaderIfPresent(byte[] data)
    {
        if (data.Length > 44 && data[0] == 'R' && data[1] == 'I' && data[2] == 'F' && data[3] == 'F')
        {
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

    private static string? ReadArg(string[] args, string flag)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase)) return args[i + 1];
        }
        return null;
    }

    private static int ParseIntArg(string[] args, string flag, int fallback) =>
        int.TryParse(ReadArg(args, flag), out int v) && v is > 0 and < 65536 ? v : fallback;

    private static readonly object LogLock = new();

    internal static void AppendFileLog(string path, string message)
    {
        try
        {
            lock (LogLock)
            {
                if (File.Exists(path) && new FileInfo(path).Length > 512 * 1024)
                {
                    File.WriteAllText(path, "");
                }
                File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {message}{Environment.NewLine}", Encoding.UTF8);
            }
        }
        catch
        {
        }
    }

    private sealed class RollingFileLoggerProvider(string path) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new FileLogger(path, categoryName);
        public void Dispose() { }

        private sealed class FileLogger(string path, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (!IsEnabled(logLevel)) return;
                string msg = $"[{logLevel}] {category}: {formatter(state, exception)}";
                if (exception is not null) msg += $" | {exception.GetType().Name}: {exception.Message}";
                AppendFileLog(path, msg);
            }
        }
    }
}
