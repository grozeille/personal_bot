using System.Text.Json;

namespace TabletApp.Charm;

/// <summary>Accusé de réception renvoyé par CharmAvatarServer sur TCP :9060.</summary>
internal sealed record CharmAck(
    bool Ok,
    bool Streaming,
    int Fps,
    string Avatar,
    string Outfit,
    string Theme,
    string Emotion,
    bool Sleeping,
    string? Error = null);

/// <summary>
/// Sérialisation/désérialisation pure du protocole TCP JSON délimité par '\n' (port 9060)
/// entre TabletApp / LocalVoiceServer et CharmAvatarServer (Godot 4.4).
/// </summary>
internal static class CharmProtocol
{
    public static string BuildHello(string client, string videoIp, int videoPort, int width, int height, int fps) =>
        JsonSerializer.Serialize(new
        {
            type = "hello",
            client,
            video_ip = videoIp,
            video_port = videoPort,
            width,
            height,
            fps,
        });

    public static string BuildEmotion(string name, int durationMs = 0) =>
        JsonSerializer.Serialize(new
        {
            type = "emotion",
            name,
            duration_ms = durationMs,
        });

    public static string BuildSpeech(bool speaking, double rms) =>
        JsonSerializer.Serialize(new
        {
            type = "speech",
            speaking,
            rms = Math.Round(Math.Clamp(rms, 0.0, 1.0), 3),
        });

    public static string BuildListening(bool active) =>
        JsonSerializer.Serialize(new
        {
            type = "listening",
            active,
        });

    public static string BuildTouch(string gesture, double x, double y) =>
        JsonSerializer.Serialize(new
        {
            type = "touch",
            gesture,
            x = Math.Round(Math.Clamp(x, 0.0, 1.0), 3),
            y = Math.Round(Math.Clamp(y, 0.0, 1.0), 3),
        });

    public static string BuildShake(double intensity) =>
        JsonSerializer.Serialize(new
        {
            type = "sensor",
            @event = "shake",
            intensity = Math.Round(Math.Max(0.0, intensity), 2),
        });

    public static string BuildFlip(bool faceDown) =>
        JsonSerializer.Serialize(new
        {
            type = "sensor",
            @event = "flip",
            face_down = faceDown,
        });

    public static string BuildOrientation(int angle) =>
        JsonSerializer.Serialize(new
        {
            type = "sensor",
            @event = "orientation",
            angle,
        });

    public static string BuildPower(bool plugged, int batteryPct) =>
        JsonSerializer.Serialize(new
        {
            type = "sensor",
            @event = "power",
            plugged,
            battery_pct = Math.Clamp(batteryPct, 0, 100),
        });

    public static string BuildCustomize(string? avatar = null, string? outfit = null, string? theme = null)
    {
        var dict = new Dictionary<string, object?> { ["type"] = "customize" };
        if (!string.IsNullOrWhiteSpace(avatar))
        {
            dict["avatar"] = avatar.Trim().ToLowerInvariant();
        }
        if (!string.IsNullOrWhiteSpace(outfit))
        {
            dict["outfit"] = outfit.Trim().ToLowerInvariant();
        }
        if (!string.IsNullOrWhiteSpace(theme))
        {
            dict["theme"] = theme.Trim().ToLowerInvariant();
        }
        return JsonSerializer.Serialize(dict);
    }

    public static string BuildAlert(bool active, string kind = "reminder", string priority = "normal") =>
        JsonSerializer.Serialize(new
        {
            type = "alert",
            active,
            kind,
            priority,
        });

    public static string BuildSleepMode(bool sleeping) =>
        JsonSerializer.Serialize(new
        {
            type = "sleep_mode",
            sleeping,
        });

    public static string BuildPing() =>
        JsonSerializer.Serialize(new { type = "ping" });

    public static bool TryParseAck(string json, out CharmAck ack)
    {
        ack = new CharmAck(false, false, 0, "squirtle", "none", "auto_time", "neutral", false);
        if (string.IsNullOrWhiteSpace(json))
        {
            return false;
        }
        try
        {
            using var doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            if (!root.TryGetProperty("type", out JsonElement t)
                || !string.Equals(t.GetString(), "ack", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            bool ok = root.TryGetProperty("ok", out JsonElement okEl) && okEl.ValueKind == JsonValueKind.True;
            bool streaming = root.TryGetProperty("streaming", out JsonElement stEl) && stEl.ValueKind == JsonValueKind.True;
            int fps = root.TryGetProperty("fps", out JsonElement fpsEl) && fpsEl.TryGetInt32(out int f) ? f : 0;
            string avatar = root.TryGetProperty("avatar", out JsonElement avEl) ? avEl.GetString() ?? "squirtle" : "squirtle";
            string outfit = root.TryGetProperty("outfit", out JsonElement outEl) ? outEl.GetString() ?? "none" : "none";
            string theme = root.TryGetProperty("theme", out JsonElement thEl) ? thEl.GetString() ?? "auto_time" : "auto_time";
            string emotion = root.TryGetProperty("emotion", out JsonElement emEl) ? emEl.GetString() ?? "neutral" : "neutral";
            bool sleeping = root.TryGetProperty("sleeping", out JsonElement slEl) && slEl.ValueKind == JsonValueKind.True;
            string? error = root.TryGetProperty("error", out JsonElement errEl) ? errEl.GetString() : null;
            ack = new CharmAck(ok, streaming, fps, avatar, outfit, theme, emotion, sleeping, error);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
