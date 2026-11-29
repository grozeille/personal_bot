using System.Speech.AudioFormat;
using System.Speech.Synthesis;
using LocalVoiceServer.Audio;

namespace LocalVoiceServer.Tts;

/// <summary>
/// TTS hors-ligne Windows (System.Speech, ex. Microsoft Hortense Desktop fr-FR),
/// sortie directe en PCM 24 kHz mono 16 bits sans téléchargement.
/// </summary>
public sealed class WindowsTtsEngine : ITtsEngine
{
    private readonly string _preferredVoice;
    private readonly int _rate;

    public WindowsTtsEngine(string preferredVoice = "Microsoft Hortense Desktop", int rate = 1)
    {
        _preferredVoice = preferredVoice;
        _rate = Math.Clamp(rate, -10, 10);
    }

    public string Name => $"windows-sapi ({_preferredVoice})";

    public Task<byte[]> SynthesizePcm24kAsync(string text, string? voiceHint, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return Task.FromResult(Array.Empty<byte>());
        }
        return Task.Run(() => SynthesizeSync(text, voiceHint), ct);
    }

    private byte[] SynthesizeSync(string text, string? voiceHint)
    {
        using var synth = new SpeechSynthesizer();
        SelectBestVoice(synth, voiceHint);
        synth.Rate = _rate;
        using var ms = new MemoryStream();
        var format = new SpeechAudioFormatInfo(
            PcmAudio.OutputSampleRate, AudioBitsPerSample.Sixteen, AudioChannel.Mono);
        synth.SetOutputToAudioStream(ms, format);
        synth.Speak(text);
        return ms.ToArray();
    }

    private void SelectBestVoice(SpeechSynthesizer synth, string? voiceHint)
    {
        var voices = synth.GetInstalledVoices().Where(v => v.Enabled).ToList();
        if (voices.Count == 0)
        {
            return;
        }
        // Priorité : indice exact si c'est une voix Windows, puis voix configurée, puis toute voix fr-FR.
        InstalledVoice? chosen =
            (!string.IsNullOrWhiteSpace(voiceHint)
                ? voices.FirstOrDefault(v => v.VoiceInfo.Name.Equals(voiceHint, StringComparison.OrdinalIgnoreCase))
                : null)
            ?? (!string.IsNullOrWhiteSpace(_preferredVoice)
                ? voices.FirstOrDefault(v => v.VoiceInfo.Name.Contains(_preferredVoice, StringComparison.OrdinalIgnoreCase))
                : null)
            ?? voices.FirstOrDefault(v => v.VoiceInfo.Culture.TwoLetterISOLanguageName.Equals("fr", StringComparison.OrdinalIgnoreCase))
            ?? voices[0];
        synth.SelectVoice(chosen.VoiceInfo.Name);
    }
}
