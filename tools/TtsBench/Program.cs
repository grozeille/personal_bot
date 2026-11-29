using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using LocalVoiceServer;
using LocalVoiceServer.Audio;
using LocalVoiceServer.Session;
using LocalVoiceServer.Tts;

// Programme indépendant de comparaison TTS :
// Rejoue les réponses de la session précédente (ou extraites via --log <fichier>)
// sur tous les moteurs TTS disponibles (locaux + Gemini), génère les WAV bruts
// ET filtrés façon robot Patate (+3 demi-tons), et produit une page HTML interactive.

string outDir = Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
    "LocalVoiceServer", "tts-bench");
string? logPath = null;
double pitchSemitones = 3.0;
bool skipGemini = false;
string? openAiTtsUrl = null;
string openAiTtsModel = "qwen3-tts";
string openAiTtsVoice = "alloy";

for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--out" when i + 1 < args.Length:
            outDir = args[++i];
            break;
        case "--log" when i + 1 < args.Length:
            logPath = args[++i];
            break;
        case "--pitch" when i + 1 < args.Length && double.TryParse(args[++i], out double p):
            pitchSemitones = Math.Clamp(p, 0, 6);
            break;
        case "--no-gemini":
            skipGemini = true;
            break;
        case "--openai-tts-url" when i + 1 < args.Length:
            openAiTtsUrl = args[++i];
            break;
        case "--openai-tts-model" when i + 1 < args.Length:
            openAiTtsModel = args[++i];
            break;
        case "--openai-tts-voice" when i + 1 < args.Length:
            openAiTtsVoice = args[++i];
            break;
    }
}

List<string> phrases = logPath is not null && File.Exists(logPath)
    ? ExtractPhrasesFromLog(File.ReadAllText(logPath))
    : new List<string>
    {
        "Ok on arrête le Uno ! On fait quoi d'autre, une devinette ?",
        "Je connais trop les Pokémon — je charge mon jeu pour deviner !",
        "Bien sûr que je connais les Pokémon, je suis trop fort ! Tu veux que je te fasse deviner ou c'est toi qui fais deviner ?",
        "Ouais on les range, on a arrêté ! Du coup c'est toi ou moi qui fait deviner le Pokémon ?",
        "Trop stylé, je vais le trouver direct ! Il vole ou pas ton Pokémon ?",
        "Ok noté, il vole pas ! Il est de quelle couleur ?",
    };

if (phrases.Count == 0)
{
    Console.WriteLine("Aucune phrase trouvée.");
    return 1;
}

string wavDir = Path.Combine(outDir, "wav");
Directory.CreateDirectory(wavDir);

using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(45) };
string? geminiKey = skipGemini ? null : GeminiApiKeyResolver.Resolve();
string modelsRoot = SherpaTtsEngine.ModelsRoot;
string piperExe = Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
    ".local", "bin", "piper.exe");

var engines = new List<BenchEngine>();

void TryAdd(string id, string label, string badge, string configSnippet, Func<ITtsEngine> factory)
{
    try
    {
        ITtsEngine engine = factory();
        engines.Add(new BenchEngine(id, label, badge, configSnippet, engine));
        Console.WriteLine($"[OK]   {label}");
    }
    catch (Exception ex)
    {
        Console.WriteLine($"[SKIP] {label} : {ex.Message}");
    }
}

// 1. Supertonic 3 int8 (actuel)
if (SherpaTtsEngine.IsModelAvailable(SherpaTtsKind.Supertonic, null))
{
    string dir = SherpaTtsEngine.ResolveModelDir(SherpaTtsKind.Supertonic, null);
    TryAdd(
        "supertonic-5",
        "Supertonic 3 int8 (actuel, 5 steps)",
        "Local CPU",
        "\"Provider\": \"supertonic\", \"SpeakerId\": 0, \"NumSteps\": 5",
        () => new SherpaTtsEngine(SherpaTtsKind.Supertonic, dir, lang: "fr", speakerId: 0, speed: 1.0f, numSteps: 5, numThreads: 4));

    TryAdd(
        "supertonic-10",
        "Supertonic 3 int8 (10 steps)",
        "Local CPU",
        "\"Provider\": \"supertonic\", \"SpeakerId\": 0, \"NumSteps\": 10",
        () => new SherpaTtsEngine(SherpaTtsKind.Supertonic, dir, lang: "fr", speakerId: 0, speed: 1.0f, numSteps: 10, numThreads: 4));
}

// 2. Piper FR natifs via piper.exe (inclut espeak-ng nativement, compatible PiperTtsEngine de LocalVoiceServer)
if (File.Exists(piperExe))
{
    void AddPiper(string id, string label, string folder, string onnxName, int speakerId = 0)
    {
        string modelPath = Path.Combine(modelsRoot, folder, onnxName);
        if (!File.Exists(modelPath))
        {
            return;
        }
        int rate = ReadPiperSampleRate(modelPath + ".json");
        string escExe = piperExe.Replace("\\", "\\\\");
        string escModel = modelPath.Replace("\\", "\\\\");
        string cfg = $"\"Provider\": \"piper\", \"PiperExe\": \"{escExe}\", \"PiperModel\": \"{escModel}\", \"PiperSampleRate\": {rate}"
            + (speakerId > 0 ? $" (speaker={speakerId})" : "");
        TryAdd(id, label, "Local CPU (FR natif)", cfg, () => new PiperCliBenchEngine(piperExe, modelPath, rate, speakerId));
    }

    AddPiper("piper-siwis", "Piper FR — siwis-medium", "vits-piper-fr_FR-siwis-medium", "fr_FR-siwis-medium.onnx");
    AddPiper("piper-miro-high", "Piper FR — miro-high (haute qualité)", "vits-piper-fr_FR-miro-high", "fr_FR-miro-high.onnx");
    AddPiper("piper-upmc-jessica", "Piper FR — upmc-medium (Jessica)", "vits-piper-fr_FR-upmc-medium", "fr_FR-upmc-medium.onnx", speakerId: 0);
    AddPiper("piper-upmc-pierre", "Piper FR — upmc-medium (Pierre)", "vits-piper-fr_FR-upmc-medium", "fr_FR-upmc-medium.onnx", speakerId: 1);
}

// 3. Gemini TTS (déjà intégré dans LocalVoiceServer)
if (!string.IsNullOrWhiteSpace(geminiKey))
{
    TryAdd(
        "gemini-sadaltager",
        "Gemini TTS — Sadaltager",
        "Cloud Gemini",
        "\"Provider\": \"gemini\", \"GeminiModel\": \"gemini-3.8-flash-lite-tts\", \"GeminiVoice\": \"Sadaltager\"",
        () => new GeminiTtsEngine(http, geminiKey, "gemini-3.8-flash-lite-tts", "Sadaltager"));

    TryAdd(
        "gemini-puck",
        "Gemini TTS — Puck (espiègle)",
        "Cloud Gemini",
        "\"Provider\": \"gemini\", \"GeminiModel\": \"gemini-3.8-flash-lite-tts\", \"GeminiVoice\": \"Puck\"",
        () => new GeminiTtsEngine(http, geminiKey, "gemini-3.8-flash-lite-tts", "Puck"));
}

// 4. Optionnel : serveur HTTP compatible OpenAI (/v1/audio/speech) ex. Qwen3-TTS / Kokoro-FastAPI
if (!string.IsNullOrWhiteSpace(openAiTtsUrl))
{
    TryAdd(
        "openai-http-tts",
        $"HTTP TTS ({openAiTtsModel} / {openAiTtsVoice})",
        "HTTP Local/GPU",
        $"URL: {openAiTtsUrl}",
        () => new OpenAiSpeechTtsEngine(http, openAiTtsUrl, openAiTtsModel, openAiTtsVoice));
}

// 5. Windows SAPI (référence système)
TryAdd(
    "windows-hortense",
    "Windows SAPI (Microsoft Hortense Desktop)",
    "Local Windows",
    "\"Provider\": \"windows\", \"Voice\": \"Microsoft Hortense Desktop\", \"Rate\": 1",
    () => new WindowsTtsEngine("Microsoft Hortense Desktop", rate: 1));

Console.WriteLine();
Console.WriteLine($"Génération de {phrases.Count} phrases × {engines.Count} moteurs (filtre robot +{pitchSemitones:0.#} demi-tons)...");
Console.WriteLine();

var results = new Dictionary<(string EngineId, int PhraseIdx), SampleResult>();

foreach (BenchEngine eng in engines)
{
    Console.WriteLine($"=== {eng.Label} ===");
    if (!eng.Id.StartsWith("gemini", StringComparison.OrdinalIgnoreCase))
    {
        try
        {
            await eng.Engine.SynthesizePcm24kAsync("Bonjour.", null, CancellationToken.None);
        }
        catch
        {
        }
    }

    for (int pIdx = 0; pIdx < phrases.Count; pIdx++)
    {
        string rawPhrase = phrases[pIdx];
        string spoken = VoiceSessionHandler.CleanForTts(rawPhrase);
        var sw = Stopwatch.StartNew();
        try
        {
            byte[] pcm24k = await eng.Engine.SynthesizePcm24kAsync(spoken, null, CancellationToken.None);
            sw.Stop();
            if (pcm24k.Length == 0)
            {
                throw new InvalidOperationException("Audio vide (0 octet).");
            }

            double rawDurSec = pcm24k.Length / 48000.0;
            string rawFile = $"{eng.Id}_p{pIdx + 1}_raw.wav";
            string robotFile = $"{eng.Id}_p{pIdx + 1}_robot.wav";

            await File.WriteAllBytesAsync(Path.Combine(wavDir, rawFile), PcmAudio.WrapWav(pcm24k, PcmAudio.OutputSampleRate));

            byte[] robotBuf = (byte[])pcm24k.Clone();
            var filter = new RobotFilterCopy(pitchSemitones);
            int robotBytes = filter.Apply(robotBuf, 0, robotBuf.Length, PcmAudio.OutputSampleRate);
            byte[] robotPcm = new byte[robotBytes];
            Buffer.BlockCopy(robotBuf, 0, robotPcm, 0, robotBytes);
            double robotDurSec = robotPcm.Length / 48000.0;
            await File.WriteAllBytesAsync(Path.Combine(wavDir, robotFile), PcmAudio.WrapWav(robotPcm, PcmAudio.OutputSampleRate));

            results[(eng.Id, pIdx)] = new SampleResult(sw.ElapsedMilliseconds, rawDurSec, robotDurSec, rawFile, robotFile, null);
            Console.WriteLine($"  P{pIdx + 1}: {sw.ElapsedMilliseconds,5} ms | brut={rawDurSec:F2}s | robot={robotDurSec:F2}s");
        }
        catch (Exception ex)
        {
            sw.Stop();
            results[(eng.Id, pIdx)] = new SampleResult(sw.ElapsedMilliseconds, 0, 0, null, null, ex.Message);
            Console.WriteLine($"  P{pIdx + 1}: ERREUR ({ex.Message})");
        }
    }
}

foreach (BenchEngine eng in engines)
{
    if (eng.Engine is IDisposable d)
    {
        d.Dispose();
    }
}

string htmlPath = Path.Combine(outDir, "index.html");
await File.WriteAllTextAsync(htmlPath, BuildHtmlReport(phrases, engines, results, pitchSemitones), Encoding.UTF8);

Console.WriteLine();
Console.WriteLine("========================================");
Console.WriteLine($"Rapport HTML généré : {htmlPath}");
Console.WriteLine($"Dossier WAV         : {wavDir}");
Console.WriteLine("========================================");
return 0;

static int ReadPiperSampleRate(string configJsonPath)
{
    try
    {
        if (File.Exists(configJsonPath))
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(configJsonPath));
            if (doc.RootElement.TryGetProperty("audio", out JsonElement audio)
                && audio.TryGetProperty("sample_rate", out JsonElement sr)
                && sr.TryGetInt32(out int rate) && rate > 0)
            {
                return rate;
            }
        }
    }
    catch
    {
    }
    return 22050;
}

static List<string> ExtractPhrasesFromLog(string content)
{
    var list = new List<string>();
    string unfolded = Regex.Replace(content, @"\r?\n(?!info:|warn:|fail:|dbug:|trce:|      )", "");
    foreach (Match m in Regex.Matches(unfolded, @"LLM \([^)]+\) : texte='(?<txt>.*?)', tools=\["))
    {
        string txt = m.Groups["txt"].Value.Trim();
        if (txt.Length > 0 && !list.Contains(txt))
        {
            list.Add(txt);
        }
    }
    return list;
}

static string BuildHtmlReport(
    List<string> phrases,
    List<BenchEngine> engines,
    Dictionary<(string EngineId, int PhraseIdx), SampleResult> results,
    double pitchSemitones)
{
    var sb = new StringBuilder();
    sb.AppendLine("""
<!DOCTYPE html>
<html lang="fr">
<head>
<meta charset="utf-8" />
<meta name="viewport" content="width=device-width, initial-scale=1" />
<title>Comparatif TTS Patate</title>
<style>
  :root { --bg:#0f1117; --card:#171a23; --border:#272c3a; --text:#eef1f7; --muted:#9aa3b2; --accent:#58a6ff; --ok:#3fb950; --err:#f85149; }
  * { box-sizing: border-box; }
  body { margin:0; padding:24px; background:var(--bg); color:var(--text); font-family: system-ui, -apple-system, Segoe UI, sans-serif; line-height:1.45; }
  h1 { margin:0 0 6px; font-size:24px; }
  .sub { color:var(--muted); margin-bottom:14px; font-size:14px; }
  .note { background:#1d2230; border-left:3px solid var(--accent); padding:10px 14px; border-radius:6px; font-size:13px; color:#d0d7e3; margin-bottom:18px; }
  .toolbar { display:flex; gap:10px; align-items:center; flex-wrap:wrap; margin-bottom:20px; position:sticky; top:0; background:rgba(15,17,23,.95); padding:10px 0; z-index:10; border-bottom:1px solid var(--border); }
  .btn { background:#232838; color:var(--text); border:1px solid var(--border); border-radius:8px; padding:8px 14px; cursor:pointer; font-weight:600; font-size:13px; }
  .btn.active { background:var(--accent); color:#09101c; border-color:var(--accent); }
  table { width:100%; border-collapse:collapse; margin-bottom:26px; background:var(--card); border:1px solid var(--border); border-radius:10px; overflow:hidden; font-size:13px; }
  th, td { padding:10px 12px; border-bottom:1px solid var(--border); text-align:left; vertical-align:top; }
  th { background:#1d2230; color:var(--muted); font-weight:600; }
  code { background:#10131b; padding:2px 6px; border-radius:4px; font-size:11px; color:#c9d1d9; word-break:break-all; }
  .badge { display:inline-block; padding:2px 8px; border-radius:999px; font-size:11px; background:#232838; color:var(--accent); white-space:nowrap; }
  .phrase-card { background:var(--card); border:1px solid var(--border); border-radius:12px; padding:16px; margin-bottom:18px; }
  .phrase-title { font-size:16px; font-weight:600; margin-bottom:12px; }
  .phrase-num { color:var(--accent); margin-right:6px; }
  .grid { display:grid; grid-template-columns: repeat(auto-fill, minmax(310px, 1fr)); gap:12px; }
  .sample { background:#12151e; border:1px solid var(--border); border-radius:10px; padding:10px 12px; }
  .sample-head { display:flex; justify-content:space-between; align-items:center; gap:8px; margin-bottom:6px; font-size:13px; font-weight:600; }
  .meta { color:var(--muted); font-size:12px; margin-bottom:6px; }
  audio { width:100%; height:34px; }
  .err { color:var(--err); font-size:12px; }
</style>
</head>
<body>
""");
    sb.AppendLine("<h1>Comparatif TTS — Réponses de la session précédente</h1>");
    sb.AppendLine($"<div class='sub'>{phrases.Count} phrases réelles × {engines.Count} moteurs • Filtre robot Patate : +{pitchSemitones:0.#} demi-tons + grain métallique EVE (55 Hz / 400–3400 Hz)</div>");
    sb.AppendLine("<div class='note'><strong>Note technique :</strong> <code>sherpa-onnx 2.0.2</code> a retiré <code>espeak-ng</code> intégré (ce qui bloque <code>kokoro</code> et <code>sherpa_vits</code> sans phonémiseur externe). Les voix <strong>Piper FR</strong> ci-dessous utilisent le vrai binaire <code>piper.exe</code> (qui embarque <code>espeak-ng</code> et est déjà supporté nativement par <code>LocalVoiceServer</code> via <code>\"Provider\": \"piper\"</code>).</div>");
    sb.AppendLine("""
<div class="toolbar">
  <button id="modeRobot" class="btn active" onclick="setMode('robot')">🤖 Mode Robot Patate (comme sur la tablette)</button>
  <button id="modeRaw" class="btn" onclick="setMode('raw')">🎙️ Mode Voix Brute (sans filtre)</button>
</div>
""");

    sb.AppendLine("<table><thead><tr><th>Moteur</th><th>Type</th><th>Latence moy.</th><th>Durée moy. (brut)</th><th>Durée moy. (robot)</th><th>Config <code>appsettings.json</code></th></tr></thead><tbody>");
    foreach (BenchEngine eng in engines)
    {
        var okSamples = Enumerable.Range(0, phrases.Count)
            .Select(i => results[(eng.Id, i)])
            .Where(r => r.Error is null)
            .ToList();
        string avgMs = okSamples.Count > 0 ? $"{okSamples.Average(r => r.SynthMs):F0} ms" : "Erreur";
        string avgRaw = okSamples.Count > 0 ? $"{okSamples.Average(r => r.RawDurationSec):F2} s" : "-";
        string avgRob = okSamples.Count > 0 ? $"{okSamples.Average(r => r.RobotDurationSec):F2} s" : "-";
        sb.AppendLine($"<tr><td><strong>{WebUtility.HtmlEncode(eng.Label)}</strong></td><td><span class='badge'>{WebUtility.HtmlEncode(eng.Badge)}</span></td><td>{avgMs}</td><td>{avgRaw}</td><td>{avgRob}</td><td><code>{WebUtility.HtmlEncode(eng.ConfigSnippet)}</code></td></tr>");
    }
    sb.AppendLine("</tbody></table>");

    for (int pIdx = 0; pIdx < phrases.Count; pIdx++)
    {
        sb.AppendLine("<div class='phrase-card'>");
        sb.AppendLine($"<div class='phrase-title'><span class='phrase-num'>#{pIdx + 1}</span>« {WebUtility.HtmlEncode(phrases[pIdx])} »</div>");
        sb.AppendLine("<div class='grid'>");
        foreach (BenchEngine eng in engines)
        {
            SampleResult r = results[(eng.Id, pIdx)];
            sb.AppendLine("<div class='sample'>");
            sb.AppendLine($"<div class='sample-head'><span>{WebUtility.HtmlEncode(eng.Label)}</span><span class='badge'>{WebUtility.HtmlEncode(eng.Badge)}</span></div>");
            if (r.Error is not null)
            {
                sb.AppendLine($"<div class='err'>Erreur : {WebUtility.HtmlEncode(r.Error)}</div>");
            }
            else
            {
                sb.AppendLine($"<div class='meta'>Synthèse : <strong>{r.SynthMs} ms</strong> • Brut : {r.RawDurationSec:F2} s • Robot : {r.RobotDurationSec:F2} s</div>");
                sb.AppendLine($"<audio controls preload='none' data-robot='wav/{r.RobotFile}' data-raw='wav/{r.RawFile}' src='wav/{r.RobotFile}'></audio>");
            }
            sb.AppendLine("</div>");
        }
        sb.AppendLine("</div></div>");
    }

    sb.AppendLine("""
<script>
function setMode(mode) {
  document.getElementById('modeRobot').classList.toggle('active', mode === 'robot');
  document.getElementById('modeRaw').classList.toggle('active', mode === 'raw');
  document.querySelectorAll('audio').forEach(a => {
    a.pause();
    a.src = a.dataset[mode];
    a.load();
  });
}
</script>
</body>
</html>
""");
    return sb.ToString();
}

sealed record BenchEngine(string Id, string Label, string Badge, string ConfigSnippet, ITtsEngine Engine);
sealed record SampleResult(long SynthMs, double RawDurationSec, double RobotDurationSec, string? RawFile, string? RobotFile, string? Error);

/// <summary>Wrapper Piper CLI avec support --speaker et --sentence_silence.</summary>
sealed class PiperCliBenchEngine : ITtsEngine
{
    private readonly string _piperExe;
    private readonly string _modelPath;
    private readonly int _sampleRate;
    private readonly int _speakerId;

    public PiperCliBenchEngine(string piperExe, string modelPath, int sampleRate, int speakerId = 0)
    {
        _piperExe = piperExe;
        _modelPath = modelPath;
        _sampleRate = sampleRate > 0 ? sampleRate : 22050;
        _speakerId = speakerId;
    }

    public string Name => $"piper ({Path.GetFileName(_modelPath)}, sid={_speakerId})";

    public async Task<byte[]> SynthesizePcm24kAsync(string text, string? voiceHint, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return Array.Empty<byte>();
        }
        string speakerArg = _speakerId > 0 ? $" --speaker {_speakerId}" : "";
        var psi = new ProcessStartInfo
        {
            FileName = _piperExe,
            Arguments = $"--model \"{_modelPath}\" --output-raw --sentence-silence 0.15{speakerArg}",
            WorkingDirectory = Path.GetDirectoryName(_piperExe) ?? "",
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException($"Impossible de lancer Piper : {_piperExe}");
        await using (var writer = new StreamWriter(process.StandardInput.BaseStream, new UTF8Encoding(false)))
        {
            await writer.WriteLineAsync(text.AsMemory(), ct).ConfigureAwait(false);
        }
        using var ms = new MemoryStream();
        await process.StandardOutput.BaseStream.CopyToAsync(ms, ct).ConfigureAwait(false);
        await process.WaitForExitAsync(ct).ConfigureAwait(false);
        if (process.ExitCode != 0)
        {
            string err = await process.StandardError.ReadToEndAsync(ct).ConfigureAwait(false);
            throw new InvalidOperationException($"Piper a échoué ({process.ExitCode}) : {err.Trim()}");
        }
        return PcmAudio.ResampleMono16Bit(ms.ToArray(), _sampleRate, PcmAudio.OutputSampleRate);
    }
}

sealed class OpenAiSpeechTtsEngine : ITtsEngine
{
    private readonly HttpClient _http;
    private readonly string _url;
    private readonly string _model;
    private readonly string _voice;

    public OpenAiSpeechTtsEngine(HttpClient http, string url, string model, string voice)
    {
        _http = http;
        _url = url.TrimEnd('/');
        _model = model;
        _voice = voice;
    }

    public string Name => $"openai-tts ({_model})";

    public async Task<byte[]> SynthesizePcm24kAsync(string text, string? voiceHint, CancellationToken ct)
    {
        string body = JsonSerializer.Serialize(new
        {
            model = _model,
            input = text,
            voice = string.IsNullOrWhiteSpace(voiceHint) ? _voice : voiceHint,
            response_format = "wav",
        });
        using var req = new HttpRequestMessage(HttpMethod.Post, _url)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        using HttpResponseMessage resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        byte[] wav = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        byte[] pcm = PcmAudio.ExtractPcmFromWav(wav, out int rate);
        return PcmAudio.ResampleMono16Bit(pcm, rate, PcmAudio.OutputSampleRate);
    }
}

sealed class RobotFilterCopy
{
    private const double CarrierHz = 55.0;
    private const double Depth = 0.12;
    private const double HighpassHz = 400.0;
    private const double LowpassHz = 3400.0;

    private readonly double _step;
    private double _carry;
    private double _phase;
    private double _hpPrevIn;
    private double _hpPrevOut;
    private double _lpPrevOut;

    public RobotFilterCopy(double pitchSemitones)
    {
        _step = Math.Pow(2.0, Math.Clamp(pitchSemitones, 0.0, 6.0) / 12.0);
    }

    public int Apply(byte[] buffer, int offset, int count, int sampleRate)
    {
        int start = Math.Max(0, offset);
        int samples = Math.Max(0, Math.Min(count, buffer.Length - start) / 2);
        double step = 2.0 * Math.PI * CarrierHz / sampleRate;
        double dt = 1.0 / sampleRate;
        double hpAlpha = 1.0 / (1.0 + 2.0 * Math.PI * HighpassHz * dt);
        double lpAlpha = dt / (1.0 / (2.0 * Math.PI * LowpassHz) + dt);
        double src = _carry;
        int produced = 0;
        while (true)
        {
            int i = (int)src;
            if (i >= samples)
            {
                break;
            }
            double frac = src - i;
            short a = (short)(buffer[start + i * 2] | (buffer[start + i * 2 + 1] << 8));
            short b = i + 1 < samples ? (short)(buffer[start + (i + 1) * 2] | (buffer[start + (i + 1) * 2 + 1] << 8)) : a;
            double sample = a + (b - a) * frac;
            double ring = sample * (1.0 - Depth + Depth * Math.Sin(_phase));
            _phase += step;
            if (_phase > 2.0 * Math.PI)
            {
                _phase -= 2.0 * Math.PI;
            }
            double hp = hpAlpha * (_hpPrevOut + ring - _hpPrevIn);
            _hpPrevIn = ring;
            _hpPrevOut = hp;
            double lp = _lpPrevOut + lpAlpha * (hp - _lpPrevOut);
            _lpPrevOut = lp;
            short shaped = (short)Math.Clamp(lp, short.MinValue, short.MaxValue);
            buffer[start + produced * 2] = (byte)(shaped & 0xFF);
            buffer[start + produced * 2 + 1] = (byte)((shaped >> 8) & 0xFF);
            produced++;
            src += _step;
        }
        _carry = src - samples;
        return produced * 2;
    }
}
