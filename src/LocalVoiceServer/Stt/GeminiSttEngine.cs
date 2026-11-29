using System.Text;
using System.Text.Json;
using LocalVoiceServer.Audio;

namespace LocalVoiceServer.Stt;

/// <summary>
/// STT hybride réutilisant le protocole Gemini Interactions REST déjà validé dans TabletApp.
/// </summary>
public sealed class GeminiSttEngine : ISttEngine
{
    private const string Endpoint = "https://generativelanguage.googleapis.com/v1beta/interactions";
    private const string ApiRevision = "2026-05-20";

    private readonly HttpClient _http;
    private readonly string _apiKey;
    private readonly string _model;

    public GeminiSttEngine(HttpClient http, string apiKey, string model = "gemini-4-hydrogen")
    {
        _http = http;
        _apiKey = apiKey;
        _model = string.IsNullOrWhiteSpace(model) ? "gemini-4-hydrogen" : model;
    }

    public string Name => $"gemini-stt ({_model})";

    public async Task<string?> TranscribeAsync(byte[] pcm16k, CancellationToken ct)
    {
        if (pcm16k.Length < 640)
        {
            return null;
        }
        byte[] wav = PcmAudio.WrapWav(pcm16k, PcmAudio.InputSampleRate);
        string body = JsonSerializer.Serialize(new
        {
            model = _model,
            input = new object[]
            {
                new
                {
                    type = "text",
                    text = "Transcribe exactly what is said in this French audio clip. "
                        + "Reply with only the transcription, no commentary. "
                        + "If nothing is said, reply with nothing.",
                },
                new { type = "audio", data = Convert.ToBase64String(wav), mime_type = "audio/wav" },
            },
        });
        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint);
        request.Headers.Add("x-goog-api-key", _apiKey);
        request.Headers.Add("Api-Revision", ApiRevision);
        request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        using HttpResponseMessage response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        string json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return ParseTextResponse(json);
    }

    internal static string? ParseTextResponse(string json)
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
                            && itemKind.GetString() == "text"
                            && item.TryGetProperty("text", out JsonElement text)
                            && text.GetString() is { Length: > 0 } value)
                        {
                            return value.Trim();
                        }
                    }
                }
            }
        }
        return null;
    }
}
