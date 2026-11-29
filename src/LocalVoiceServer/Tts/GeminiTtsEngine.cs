using System.Text;
using System.Text.Json;
using LocalVoiceServer.Audio;

namespace LocalVoiceServer.Tts;

/// <summary>
/// TTS hybride réutilisant Gemini Interactions REST (même format que TabletApp.AI.GeminiSpeech).
/// </summary>
public sealed class GeminiTtsEngine : ITtsEngine
{
    private const string Endpoint = "https://generativelanguage.googleapis.com/v1beta/interactions";

    private readonly HttpClient _http;
    private readonly string _apiKey;
    private readonly string _model;
    private readonly string _defaultVoice;
    private readonly bool _overrideClientVoice;

    public GeminiTtsEngine(
        HttpClient http,
        string apiKey,
        string model = "gemini-3.8-flash-lite-tts",
        string defaultVoice = "Puck",
        bool overrideClientVoice = false)
    {
        _http = http;
        _apiKey = apiKey;
        _model = string.IsNullOrWhiteSpace(model) ? "gemini-3.8-flash-lite-tts" : model;
        _defaultVoice = string.IsNullOrWhiteSpace(defaultVoice) ? "Puck" : defaultVoice;
        _overrideClientVoice = overrideClientVoice;
    }

    public string Name => $"gemini-tts ({_model}, {_defaultVoice})";

    public async Task<byte[]> SynthesizePcm24kAsync(string text, string? voiceHint, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return Array.Empty<byte>();
        }
        string voice = _overrideClientVoice || string.IsNullOrWhiteSpace(voiceHint)
            ? _defaultVoice
            : voiceHint;
        string body = JsonSerializer.Serialize(new
        {
            model = _model,
            input = new[]
            {
                new
                {
                    type = "user_input",
                    content = new[]
                    {
                        new { type = "text", text },
                    },
                },
            },
            response_format = new { type = "audio" },
            generation_config = new { speech_config = new[] { new { voice } } },
        });
        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint);
        request.Headers.Add("x-goog-api-key", _apiKey);
        request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        using HttpResponseMessage response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        string json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        byte[] wav = ParseAudioResponse(json);
        byte[] pcm = PcmAudio.ExtractPcmFromWav(wav, out int rate);
        return PcmAudio.ResampleMono16Bit(pcm, rate, PcmAudio.OutputSampleRate);
    }

    internal static byte[] ParseAudioResponse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.TryGetProperty("steps", out JsonElement steps))
        {
            foreach (JsonElement step in steps.EnumerateArray().Reverse())
            {
                if (step.TryGetProperty("type", out JsonElement kind)
                    && kind.GetString() == "model_output"
                    && step.TryGetProperty("content", out JsonElement content))
                {
                    foreach (JsonElement item in content.EnumerateArray().Reverse())
                    {
                        if (item.TryGetProperty("type", out JsonElement itemKind)
                            && itemKind.GetString() == "audio"
                            && item.TryGetProperty("data", out JsonElement data)
                            && data.GetString() is { Length: > 0 } audio)
                        {
                            return Convert.FromBase64String(audio);
                        }
                    }
                }
            }
        }
        throw new InvalidDataException("Réponse Gemini TTS sans bloc audio.");
    }
}
