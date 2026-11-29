using System.Globalization;
using System.Speech.AudioFormat;
using System.Speech.Recognition;
using System.Text;

namespace LocalVoiceServer.Stt;

/// <summary>
/// STT hors-ligne Windows (System.Speech, MS-1036-80-DESK fr-FR).
/// Zéro téléchargement pour prototyper immédiatement.
/// </summary>
public sealed class WindowsSttEngine : ISttEngine
{
    private readonly string _language;

    public WindowsSttEngine(string language = "fr-FR")
    {
        _language = string.IsNullOrWhiteSpace(language) ? "fr-FR" : language;
    }

    public string Name => $"windows-sapi ({_language})";

    public Task<string?> TranscribeAsync(byte[] pcm16k, CancellationToken ct)
    {
        if (pcm16k.Length < 640)
        {
            return Task.FromResult<string?>(null);
        }
        return Task.Run(() => RecognizeSync(pcm16k, ct), ct);
    }

    private string? RecognizeSync(byte[] pcm16k, CancellationToken ct)
    {
        CultureInfo culture = ResolveCulture(_language);
        using var engine = new SpeechRecognitionEngine(culture);
        engine.LoadGrammar(new DictationGrammar());
        using var stream = new MemoryStream(pcm16k, writable: false);
        var format = new SpeechAudioFormatInfo(16000, AudioBitsPerSample.Sixteen, AudioChannel.Mono);
        engine.SetInputToAudioStream(stream, format);

        var sb = new StringBuilder();
        while (!ct.IsCancellationRequested && stream.Position < stream.Length)
        {
            RecognitionResult? result;
            try
            {
                result = engine.Recognize();
            }
            catch (InvalidOperationException)
            {
                // SAPI détache le flux audio dès la fin du MemoryStream.
                break;
            }
            if (result is null)
            {
                break;
            }
            if (!string.IsNullOrWhiteSpace(result.Text))
            {
                if (sb.Length > 0)
                {
                    sb.Append(' ');
                }
                sb.Append(result.Text.Trim());
            }
        }
        string text = sb.ToString().Trim();
        return text.Length > 0 ? text : null;
    }

    private static CultureInfo ResolveCulture(string preferred)
    {
        var installed = SpeechRecognitionEngine.InstalledRecognizers();
        var exact = installed.FirstOrDefault(r =>
            r.Culture.Name.Equals(preferred, StringComparison.OrdinalIgnoreCase));
        if (exact is not null)
        {
            return exact.Culture;
        }
        string prefix = preferred.Split('-')[0];
        var partial = installed.FirstOrDefault(r =>
            r.Culture.TwoLetterISOLanguageName.Equals(prefix, StringComparison.OrdinalIgnoreCase));
        if (partial is not null)
        {
            return partial.Culture;
        }
        if (installed.Count > 0)
        {
            return installed[0].Culture;
        }
        throw new InvalidOperationException("Aucun moteur Windows Speech Recognition installé.");
    }
}
