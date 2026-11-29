using System.Net.Http.Headers;
using System.Text.Json;
using LocalVoiceServer.Audio;

namespace LocalVoiceServer.Stt;

/// <summary>
/// STT HTTP compatible OpenAI Whisper (/v1/audio/transcriptions) :
/// fonctionne avec faster-whisper-server, whisper.cpp server, Speaches, etc.
/// </summary>
public sealed class WhisperHttpSttEngine : ISttEngine
{
    private readonly HttpClient _http;
    private readonly string _url;
    private readonly string _model;
    private readonly string _language;

    public WhisperHttpSttEngine(HttpClient http, string url, string model = "whisper-1", string language = "fr")
    {
        _http = http;
        _url = url.TrimEnd('/');
        _model = string.IsNullOrWhiteSpace(model) ? "whisper-1" : model;
        _language = string.IsNullOrWhiteSpace(language) ? "fr" : language.Split('-')[0];
    }

    public string Name => $"whisper-http ({_url})";

    public async Task<string?> TranscribeAsync(byte[] pcm16k, CancellationToken ct)
    {
        if (pcm16k.Length < 640)
        {
            return null;
        }
        byte[] wav = PcmAudio.WrapWav(pcm16k, PcmAudio.InputSampleRate);
        using var form = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(wav);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        form.Add(fileContent, "file", "audio.wav");
        form.Add(new StringContent(_model), "model");
        form.Add(new StringContent(_language), "language");

        string endpoint = _url.EndsWith("/audio/transcriptions", StringComparison.OrdinalIgnoreCase)
            ? _url
            : $"{_url}/v1/audio/transcriptions";
        using HttpResponseMessage response = await _http.PostAsync(endpoint, form, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        string json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.TryGetProperty("text", out JsonElement textEl)
            && textEl.GetString() is { Length: > 0 } value)
        {
            string trimmed = value.Trim();
            return trimmed.Length > 0 ? trimmed : null;
        }
        return null;
    }
}
