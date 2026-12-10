using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace LocalVoiceServer.Charm;

/// <summary>
/// Pont TCP JSON (\n) best-effort vers CharmAvatarServer (:9060) depuis LocalVoiceServer
/// (alertes proactives, personnalisation avatar, humeur). Ne lève jamais d'exception si Godot est arrêté.
/// </summary>
public interface ICharmAvatarBridge
{
    Task SendAlertAsync(bool active, string kind = "reminder", string priority = "normal", CancellationToken ct = default);
    Task SendCustomizeAsync(string? avatar, string? outfit, string? theme, CancellationToken ct = default);
    Task SendEmotionAsync(string emotion, int durationMs = 0, CancellationToken ct = default);
}

public sealed class CharmAvatarBridge : ICharmAvatarBridge
{
    private readonly CharmServerOptions _options;

    public CharmAvatarBridge(CharmServerOptions options)
    {
        _options = options;
    }

    public Task SendAlertAsync(bool active, string kind = "reminder", string priority = "normal", CancellationToken ct = default) =>
        SendLineAsync(JsonSerializer.Serialize(new { type = "alert", active, kind, priority }), ct);

    public Task SendCustomizeAsync(string? avatar, string? outfit, string? theme, CancellationToken ct = default)
    {
        var dict = new Dictionary<string, object?> { ["type"] = "customize" };
        if (!string.IsNullOrWhiteSpace(avatar)) dict["avatar"] = avatar.Trim().ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(outfit)) dict["outfit"] = outfit.Trim().ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(theme)) dict["theme"] = theme.Trim().ToLowerInvariant();
        return SendLineAsync(JsonSerializer.Serialize(dict), ct);
    }

    public Task SendEmotionAsync(string emotion, int durationMs = 0, CancellationToken ct = default) =>
        SendLineAsync(JsonSerializer.Serialize(new { type = "emotion", name = emotion, duration_ms = durationMs }), ct);

    private async Task SendLineAsync(string jsonLine, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_options.AvatarControlHost) || _options.AvatarControlPort <= 0)
        {
            return;
        }
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(800));
            using var tcp = new TcpClient { NoDelay = true };
            await tcp.ConnectAsync(_options.AvatarControlHost, _options.AvatarControlPort, timeoutCts.Token).ConfigureAwait(false);
            using NetworkStream stream = tcp.GetStream();
            byte[] payload = Encoding.UTF8.GetBytes(jsonLine + "\n");
            await stream.WriteAsync(payload, timeoutCts.Token).ConfigureAwait(false);
            await stream.FlushAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch
        {
            // Serveur Godot optionnel/éteint : best-effort silencieux.
        }
    }
}
