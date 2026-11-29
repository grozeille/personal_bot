using System.Diagnostics;
using System.Globalization;
using System.Text;
using LocalVoiceServer.Audio;

namespace LocalVoiceServer.Tts;

/// <summary>
/// TTS 100 % local CPU via piper.exe (piper-tts >= 1.8 : --model xxx.onnx --output-raw),
/// rééchantillonné en PCM 24 kHz mono 16 bits.
/// </summary>
public sealed class PiperTtsEngine : ITtsEngine
{
    public const string DefaultModelFolder = "vits-piper-fr_FR-siwis-medium";
    public const string DefaultModelFile = "fr_FR-siwis-medium.onnx";

    private readonly string _piperExe;
    private readonly string _modelPath;
    private readonly int _sampleRate;
    private readonly int _speakerId;
    private readonly double _sentenceSilence;

    public PiperTtsEngine(
        string piperExe,
        string modelPath,
        int sampleRate = 22050,
        int speakerId = 0,
        double sentenceSilence = 0.15)
    {
        _piperExe = piperExe;
        _modelPath = modelPath;
        _sampleRate = sampleRate > 0 ? sampleRate : 22050;
        _speakerId = Math.Max(0, speakerId);
        _sentenceSilence = Math.Clamp(sentenceSilence, 0.0, 2.0);
    }

    public string Name => _speakerId > 0
        ? $"piper ({Path.GetFileName(_modelPath)}, sid={_speakerId})"
        : $"piper ({Path.GetFileName(_modelPath)})";

    public static string ResolveExePath(TtsOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.Piper.ExePath))
        {
            return options.Piper.ExePath.Trim();
        }
        if (!string.IsNullOrWhiteSpace(options.PiperExe))
        {
            return options.PiperExe.Trim();
        }
        string uvTool = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".local", "bin", "piper.exe");
        return File.Exists(uvTool) ? uvTool : "";
    }

    public static string ResolveModelPath(TtsOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.Piper.ModelPath))
        {
            return options.Piper.ModelPath.Trim();
        }
        if (!string.IsNullOrWhiteSpace(options.PiperModel))
        {
            return options.PiperModel.Trim();
        }
        string defaultModel = Path.Combine(
            SherpaTtsEngine.ModelsRoot, DefaultModelFolder, DefaultModelFile);
        return File.Exists(defaultModel) ? defaultModel : "";
    }

    public static bool IsAvailable(TtsOptions options)
    {
        string exe = ResolveExePath(options);
        string model = ResolveModelPath(options);
        return !string.IsNullOrWhiteSpace(exe)
            && File.Exists(exe)
            && !string.IsNullOrWhiteSpace(model)
            && File.Exists(model);
    }

    public async Task<byte[]> SynthesizePcm24kAsync(string text, string? voiceHint, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return Array.Empty<byte>();
        }
        string silenceArg = _sentenceSilence.ToString("0.##", CultureInfo.InvariantCulture);
        string speakerArg = _speakerId > 0 ? $" --speaker {_speakerId}" : "";
        var psi = new ProcessStartInfo
        {
            FileName = _piperExe,
            Arguments = $"--model \"{_modelPath}\" --output-raw --sentence-silence {silenceArg}{speakerArg}",
            WorkingDirectory = Path.GetDirectoryName(_piperExe) ?? "",
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException($"Impossible de lancer Piper : {_piperExe}");
        using CancellationTokenRegistration cancelKill = ct.Register(() =>
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
            }
        });
        await using (var writer = new StreamWriter(process.StandardInput.BaseStream, new UTF8Encoding(false)))
        {
            await writer.WriteLineAsync(text.AsMemory(), ct).ConfigureAwait(false);
        }
        using var ms = new MemoryStream();
        Task copyOut = process.StandardOutput.BaseStream.CopyToAsync(ms, ct);
        Task<string> readErr = process.StandardError.ReadToEndAsync(ct);
        await Task.WhenAll(copyOut, readErr).ConfigureAwait(false);
        await process.WaitForExitAsync(ct).ConfigureAwait(false);
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"Piper a échoué ({process.ExitCode}) : {readErr.Result.Trim()}");
        }
        return PcmAudio.ResampleMono16Bit(ms.ToArray(), _sampleRate, PcmAudio.OutputSampleRate);
    }
}
