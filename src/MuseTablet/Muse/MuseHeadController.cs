using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace MuseTablet.Muse;

internal sealed record MuseHeadGesture(
    string Name,
    string Expression,
    string MovesJson,
    string? Sound,
    int SoundAtMs);

internal sealed record MuseHeadCommandResult(
    bool Connected,
    string Target,
    string ReplyOrReason);

/// <summary>
/// Client TCP JSON-line pour la tête motorisée Raspberry Pi (ou simulateur Godot),
/// compatible 100 % avec le protocole TabletApp (HEAD_SIM_HOST / HEAD_SIM_PORT / motion-override.json, défaut 127.0.0.1:9080).
/// Une connexion par commande, timeout court (1,5 s) pour ne jamais bloquer la tablette si le Pi est éteint.
/// </summary>
internal sealed class MuseHeadController
{
    public const string DefaultHost = "127.0.0.1";
    public const int DefaultPort = 9080;

    private static readonly Lazy<Dictionary<string, MuseHeadGesture>> EmbeddedGestures = new(LoadEmbeddedGestures);

    private readonly Func<string, int, string, CancellationToken, Task<string>> _tcpSender;
    private readonly Func<(string Host, int Port)> _endpointResolver;

    public MuseHeadController(
        Func<string, int, string, CancellationToken, Task<string>>? tcpSender = null,
        Func<(string Host, int Port)>? endpointResolver = null)
    {
        _tcpSender = tcpSender ?? SendTcpLineAsync;
        _endpointResolver = endpointResolver ?? ResolveEndpoint;
    }

    public static IReadOnlyCollection<string> AvailableGestureNames => EmbeddedGestures.Value.Keys;

    public static bool TryGetGesture(string? name, out MuseHeadGesture gesture)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            gesture = null!;
            return false;
        }
        string key = name.Trim();
        if (EmbeddedGestures.Value.TryGetValue(key, out MuseHeadGesture? exact))
        {
            gesture = exact;
            return true;
        }
        // Synonymes courts FR/EN tolérés
        string alias = key.ToLowerInvariant() switch
        {
            "nod" or "yes" or "oui" => "nod_yes",
            "shake" or "no" or "non" => "shake_no",
            "curious" or "tilt" or "penche" => "tilt_curious",
            "wake" or "hello" or "salut" or "coucou" => "greet_wake",
            "shy" or "timide" => "look_away_shy",
            "wiggle" or "happy" or "joie" or "content" => "excited_wiggle",
            "sleepy" or "tired" or "fatigue" or "fatigué" or "dodo" => "sleepy_bow",
            "listen" or "ecoute" or "écoute" => "listening",
            _ => "",
        };
        if (alias.Length > 0 && EmbeddedGestures.Value.TryGetValue(alias, out MuseHeadGesture? mapped))
        {
            gesture = mapped;
            return true;
        }
        gesture = null!;
        return false;
    }

    public async Task<MuseHeadCommandResult> SendMovesAsync(string movesJson, CancellationToken ct = default)
    {
        using JsonDocument doc = JsonDocument.Parse(movesJson);
        string compact = JsonSerializer.Serialize(doc.RootElement);
        string line = "{\"moves\":" + compact + "}\n";
        return await SendLineGracefullyAsync(line, ct).ConfigureAwait(false);
    }

    public async Task<MuseHeadCommandResult> SendPoseAsync(double? yaw, double? pitch, double? roll, CancellationToken ct = default)
    {
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms))
        {
            writer.WriteStartObject();
            if (yaw.HasValue && double.IsFinite(yaw.Value)) writer.WriteNumber("yaw", yaw.Value);
            if (pitch.HasValue && double.IsFinite(pitch.Value)) writer.WriteNumber("pitch", pitch.Value);
            if (roll.HasValue && double.IsFinite(roll.Value)) writer.WriteNumber("roll", roll.Value);
            writer.WriteEndObject();
        }
        string line = Encoding.UTF8.GetString(ms.ToArray()) + "\n";
        return await SendLineGracefullyAsync(line, ct).ConfigureAwait(false);
    }

    private async Task<MuseHeadCommandResult> SendLineGracefullyAsync(string line, CancellationToken ct)
    {
        (string host, int port) = _endpointResolver();
        string target = $"{host}:{port}";
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(1800));
            string reply = await _tcpSender(host, port, line, timeoutCts.Token).ConfigureAwait(false);
            return new MuseHeadCommandResult(true, target, string.IsNullOrWhiteSpace(reply) ? "ok" : reply.Trim());
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException or IOException)
        {
            return new MuseHeadCommandResult(false, target, $"tête non joignable ({ex.GetType().Name})");
        }
    }

    private static async Task<string> SendTcpLineAsync(string host, int port, string line, CancellationToken ct)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(host, port, ct).ConfigureAwait(false);
        await using NetworkStream stream = client.GetStream();
        byte[] payload = Encoding.UTF8.GetBytes(line);
        await stream.WriteAsync(payload, ct).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
        return await reader.ReadLineAsync(ct).ConfigureAwait(false) ?? "";
    }

    internal static (string Host, int Port) ResolveEndpoint()
    {
        string? envHost = Environment.GetEnvironmentVariable("HEAD_SIM_HOST")?.Trim();
        int? envPort = int.TryParse(Environment.GetEnvironmentVariable("HEAD_SIM_PORT"), out int ep) && ep is > 0 and <= 65535
            ? ep : null;

        (string Host, int Port) fromFile = ReadMotionConfig(
            Path.Combine(MuseCredentialStore.DefaultStateDirectory, "motion.json"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TabletApp", "motion-override.json"),
            Path.Combine(AppContext.BaseDirectory, "appsettings.json"));

        return (
            !string.IsNullOrWhiteSpace(envHost) ? envHost : fromFile.Host,
            envPort ?? fromFile.Port);
    }

    private static (string Host, int Port) ReadMotionConfig(params string[] paths)
    {
        foreach (string path in paths)
        {
            try
            {
                if (!File.Exists(path)) continue;
                using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path));
                if (!doc.RootElement.TryGetProperty("Motion", out JsonElement motion) || motion.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }
                string host = motion.TryGetProperty("TargetHost", out JsonElement h) && h.ValueKind == JsonValueKind.String
                    ? (h.GetString()?.Trim() ?? "")
                    : "";
                int port = motion.TryGetProperty("Port", out JsonElement p) && p.TryGetInt32(out int n) && n is > 0 and <= 65535
                    ? n : -1;
                if (host.Length > 0 || port > 0)
                {
                    return (host.Length > 0 ? host : DefaultHost, port > 0 ? port : DefaultPort);
                }
            }
            catch
            {
            }
        }
        return (DefaultHost, DefaultPort);
    }

    private static Dictionary<string, MuseHeadGesture> LoadEmbeddedGestures()
    {
        var map = new Dictionary<string, MuseHeadGesture>(StringComparer.OrdinalIgnoreCase);
        try
        {
            Assembly asm = typeof(MuseHeadController).Assembly;
            using Stream? stream = asm.GetManifestResourceStream("MuseTablet.Gestures.gestures.json");
            if (stream is null) return map;
            using JsonDocument doc = JsonDocument.Parse(stream);
            if (!doc.RootElement.TryGetProperty("gestures", out JsonElement gestures) || gestures.ValueKind != JsonValueKind.Object)
            {
                return map;
            }
            foreach (JsonProperty prop in gestures.EnumerateObject())
            {
                JsonElement g = prop.Value;
                if (g.ValueKind != JsonValueKind.Object || !g.TryGetProperty("moves", out JsonElement moves))
                {
                    continue;
                }
                string expr = g.TryGetProperty("expression", out JsonElement e) && e.ValueKind == JsonValueKind.String
                    ? (e.GetString() ?? "neutral")
                    : "neutral";
                string? sound = null;
                int soundAtMs = 0;
                if (g.TryGetProperty("sound", out JsonElement s) && s.ValueKind == JsonValueKind.Object)
                {
                    if (s.TryGetProperty("name", out JsonElement sn) && sn.ValueKind == JsonValueKind.String)
                    {
                        sound = sn.GetString();
                    }
                    if (s.TryGetProperty("at_ms", out JsonElement sm) && sm.TryGetInt32(out int ms))
                    {
                        soundAtMs = Math.Max(0, ms);
                    }
                }
                map[prop.Name] = new MuseHeadGesture(prop.Name, expr, moves.GetRawText(), sound, soundAtMs);
            }
        }
        catch
        {
        }
        return map;
    }
}
