using System.Globalization;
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

internal sealed record MuseHeadPoseState(
    bool Connected,
    double Yaw,
    double Pitch,
    double Roll);

/// <summary>
/// Client TCP JSON-line pour la tête motorisée Raspberry Pi (ou simulateur Godot),
/// compatible 100 % avec le protocole TabletApp (HEAD_SIM_HOST / HEAD_SIM_PORT / motion-override.json, défaut 127.0.0.1:9080).
/// Une connexion par commande, timeout court (1,5 s) pour ne jamais bloquer la tablette si le Pi est éteint.
/// </summary>
internal sealed class MuseHeadController
{
    public const string DefaultHost = "127.0.0.1";
    public const int DefaultPort = 9080;

    /// <summary>
    /// Limites de sécurité absolues du Tilt (synchronisées avec PiServoServer).
    /// Aligné sur le repère physique réel à l'accéléromètre (0° = horizon, +90° = plafond).
    /// Contact table mesuré à ~+21° + marge de sécurité de 3° → MinPitchDeg = +24°.
    /// Les gestes et le suivi visage gardent une marge élargie (MinGesturePitchDeg = +40°,
    /// soit 19° au-dessus de la table) pour éviter tout contact dû à l'inertie de la pince.
    /// </summary>
    public const double MinPitchDeg = 24.0;
    public const double MinGesturePitchDeg = 40.0;
    public const double MaxPitchDeg = 90.0;

    /// <summary>
    /// Posture de repos actif du cou réel : pitch +45° (0° = horizon, +90° = plafond).
    /// Les gestes de la bibliothèque sont écrits **relativement à ce repos**, avec un pitch
    /// positif = inclinaison vers l'avant (acquiescement) ; à l'envoi, chaque pitch de geste
    /// est donc converti en pitch absolu du protocole (positif = vers le haut) : envoyé = anchorPitchDeg − geste.
    /// Le yaw et le roll sont transmis tels quels. `head.move` reste absolu.
    /// </summary>
    public const double ActiveRestPitchDeg = 45.0;

    private static readonly Lazy<Dictionary<string, MuseHeadGesture>> EmbeddedGestures = new(LoadEmbeddedGestures);

    private readonly Func<string, int, string, CancellationToken, Task<string>> _tcpSender;
    private readonly Func<(string Host, int Port)> _endpointResolver;
    private readonly Func<bool> _isOnExternalPower;
    private readonly object _anchorLock = new();
    private double _gestureAnchorYawDeg;
    private double _gestureAnchorPitchDeg = ActiveRestPitchDeg;

    public double GestureAnchorYawDeg
    {
        get { lock (_anchorLock) return _gestureAnchorYawDeg; }
        set
        {
            lock (_anchorLock)
            {
                _gestureAnchorYawDeg = double.IsFinite(value) ? Math.Clamp(value, -90.0, 90.0) : 0.0;
            }
        }
    }

    public double GestureAnchorPitchDeg
    {
        get { lock (_anchorLock) return _gestureAnchorPitchDeg; }
        set
        {
            lock (_anchorLock)
            {
                _gestureAnchorPitchDeg = double.IsFinite(value) ? Math.Clamp(value, MinPitchDeg, MaxPitchDeg) : ActiveRestPitchDeg;
            }
        }
    }

    public void ResetGestureAnchorYaw() => GestureAnchorYawDeg = 0.0;

    public void ResetGestureAnchor()
    {
        lock (_anchorLock)
        {
            _gestureAnchorYawDeg = 0.0;
            _gestureAnchorPitchDeg = ActiveRestPitchDeg;
        }
    }

    public MuseHeadController(
        Func<string, int, string, CancellationToken, Task<string>>? tcpSender = null,
        Func<(string Host, int Port)>? endpointResolver = null,
        Func<bool>? isOnExternalPower = null)
    {
        _tcpSender = tcpSender ?? SendTcpLineAsync;
        _endpointResolver = endpointResolver ?? ResolveEndpoint;
        _isOnExternalPower = isOnExternalPower ?? DefaultIsOnExternalPower;
    }

    private static bool DefaultIsOnExternalPower()
    {
        try
        {
            return System.Windows.Forms.SystemInformation.PowerStatus.PowerLineStatus != System.Windows.Forms.PowerLineStatus.Offline;
        }
        catch
        {
            return true;
        }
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
            "dodo" or "dors" or "nuit" => "sleep",
            "reveille" or "réveille" or "wake_up" => "wake_up",
            "sleepy" or "tired" or "fatigue" or "fatigué" => "sleepy_bow",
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

    public async Task<MuseHeadCommandResult> SendMovesAsync(
        string movesJson,
        CancellationToken ct = default,
        bool applyAnchorYaw = true,
        string? gestureName = null)
    {
        using JsonDocument doc = JsonDocument.Parse(movesJson);
        double anchorYaw = applyAnchorYaw ? GestureAnchorYawDeg : 0.0;
        double anchorPitch = applyAnchorYaw ? GestureAnchorPitchDeg : ActiveRestPitchDeg;
        string compact = ApplyActiveRestPose(doc.RootElement, anchorYaw, anchorPitch, gestureName);
        string line = "{\"moves\":" + compact + "}\n";
        return await SendLineGracefullyAsync(line, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Envoie une piste <c>moves</c> déjà exprimée en coordonnées absolues (positif pitch = vers le haut),
    /// sans réappliquer l'inversion de signe relative de <c>gestures.json</c>.
    /// </summary>
    public Task<MuseHeadCommandResult> SendAbsoluteMovesJsonAsync(string movesArrayJson, CancellationToken ct = default)
    {
        string line = "{\"moves\":" + movesArrayJson.Trim() + "}\n";
        return SendLineGracefullyAsync(line, ct);
    }

    /// <summary>
    /// Convertit une piste de la bibliothèque (pitch relatif au repos actif,
    /// positif = vers l'avant) en pitch absolus du protocole
    /// (positif = vers le haut) : envoyé = anchorPitchDeg − geste.
    /// Si la tête est déjà basse et qu'un hochement <c>nod_yes</c> descendrait sous
    /// <see cref="MinGesturePitchDeg"/>, le sens vertical du hochement est inversé
    /// pour commencer en levant la tête au lieu de taper la table.
    /// Si <paramref name="anchorYawDeg"/> est non nul, décale également les
    /// keyframes yaw vers l'angle courant de l'interlocuteur (clampé à ±90°).
    /// </summary>
    internal static string ApplyActiveRestPose(
        JsonElement movesRoot,
        double anchorYawDeg = 0.0,
        double anchorPitchDeg = ActiveRestPitchDeg,
        string? gestureName = null)
    {
        if (movesRoot.ValueKind != JsonValueKind.Array)
        {
            return JsonSerializer.Serialize(movesRoot);
        }
        bool applyYawOffset = double.IsFinite(anchorYawDeg) && Math.Abs(anchorYawDeg) >= 0.1;
        double basePitch = double.IsFinite(anchorPitchDeg) ? Math.Clamp(anchorPitchDeg, MinPitchDeg, MaxPitchDeg) : ActiveRestPitchDeg;
        bool isSleep = string.Equals(gestureName, "sleep", StringComparison.OrdinalIgnoreCase);
        double pitchFloor = isSleep ? MinPitchDeg : MinGesturePitchDeg;

        // Pour un hochement (nod_yes) : si le mouvement vers le bas dépasserait la marge table,
        // inverser le signe pour lever la tête en premier (plus naturel et sans collision).
        double pitchSign = 1.0;
        if (string.Equals(gestureName, "nod_yes", StringComparison.OrdinalIgnoreCase))
        {
            double maxDown = 0.0;
            foreach (JsonElement kf in movesRoot.EnumerateArray())
            {
                if (kf.ValueKind == JsonValueKind.Object
                    && kf.TryGetProperty("pitch", out JsonElement pEl)
                    && pEl.ValueKind == JsonValueKind.Number
                    && pEl.TryGetDouble(out double gp)
                    && gp > maxDown)
                {
                    maxDown = gp;
                }
            }
            if (maxDown > 0.0 && basePitch - maxDown < MinGesturePitchDeg)
            {
                pitchSign = -1.0;
            }
        }

        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms))
        {
            writer.WriteStartArray();
            foreach (JsonElement kf in movesRoot.EnumerateArray())
            {
                if (kf.ValueKind != JsonValueKind.Object)
                {
                    kf.WriteTo(writer);
                    continue;
                }
                writer.WriteStartObject();
                foreach (JsonProperty prop in kf.EnumerateObject())
                {
                    if (prop.Name == "pitch" && prop.Value.ValueKind == JsonValueKind.Number
                        && prop.Value.TryGetDouble(out double gesturePitch))
                    {
                        writer.WriteNumber("pitch", Math.Round(Math.Clamp(basePitch - pitchSign * gesturePitch, pitchFloor, MaxPitchDeg), 1));
                    }
                    else if (applyYawOffset && prop.Name == "yaw" && prop.Value.ValueKind == JsonValueKind.Number
                        && prop.Value.TryGetDouble(out double gestureYaw))
                    {
                        writer.WriteNumber("yaw", Math.Round(Math.Clamp(anchorYawDeg + gestureYaw, -90.0, 90.0), 1));
                    }
                    else
                    {
                        prop.WriteTo(writer);
                    }
                }
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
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

    /// <summary>Signale au serveur Go le mode sommeil du visage : true = retour à
    /// (Pan 0°, Tilt 0°), false = réveil depuis le sommeil (pitch +45° = repos actif, yaw préservé).</summary>
    public async Task<MuseHeadCommandResult> SendSleepModeAsync(bool sleeping, CancellationToken ct = default)
    {
        if (sleeping) ResetGestureAnchor();
        string line = sleeping ? "{\"sleep\":true}\n" : "{\"sleep\":false}\n";
        return await SendLineGracefullyAsync(line, ct).ConfigureAwait(false);
    }

    /// <summary>Coupe le signal PWM (FULL_OFF) sur les servos côté PiServoServer.</summary>
    public async Task<MuseHeadCommandResult> SendRelaxAsync(CancellationToken ct = default)
    {
        return await SendLineGracefullyAsync("{\"relax\":true}\n", ct).ConfigureAwait(false);
    }

    /// <summary>Teste la connexion au PiServoServer et retourne la pose + limites éventuelles.</summary>
    public async Task<MuseHeadCommandResult> PingAsync(CancellationToken ct = default)
    {
        return await SendLineGracefullyAsync("{\"ping\":1}\n", ct).ConfigureAwait(false);
    }

    /// <summary>Interroge la pose courante via {"ping":1} pour démarrer un cadrage sans à-coup.</summary>
    public async Task<MuseHeadPoseState> TryPingPoseAsync(CancellationToken ct = default)
    {
        MuseHeadCommandResult res = await SendLineGracefullyAsync("{\"ping\":1}\n", ct).ConfigureAwait(false);
        if (!res.Connected)
        {
            return new MuseHeadPoseState(false, 0.0, ActiveRestPitchDeg, 0.0);
        }

        double yaw = 0.0;
        double pitch = ActiveRestPitchDeg;
        double roll = 0.0;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(res.ReplyOrReason);
            if (doc.RootElement.TryGetProperty("state", out JsonElement state) && state.ValueKind == JsonValueKind.Object)
            {
                if (state.TryGetProperty("yaw", out JsonElement yEl) && yEl.TryGetDouble(out double y) && double.IsFinite(y)) yaw = y;
                if (state.TryGetProperty("pitch", out JsonElement pEl) && pEl.TryGetDouble(out double p) && double.IsFinite(p)) pitch = p;
                if (state.TryGetProperty("roll", out JsonElement rEl) && rEl.TryGetDouble(out double r) && double.IsFinite(r)) roll = r;
            }
        }
        catch
        {
        }
        return new MuseHeadPoseState(true, yaw, pitch, roll);
    }

    private async Task<MuseHeadCommandResult> SendLineGracefullyAsync(string line, CancellationToken ct)
    {
        (string host, int port) = _endpointResolver();
        string target = $"{host}:{port}";
        if (!_isOnExternalPower())
        {
            return new MuseHeadCommandResult(false, target, "tablette débranchée (sur batterie) — moteurs désactivés");
        }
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

    public static string MotionConfigPath => Path.Combine(MuseCredentialStore.DefaultStateDirectory, "motion.json");

    public static bool TryParseHostAndPort(string? raw, out string host, out int port)
    {
        host = "";
        port = DefaultPort;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string s = raw.Trim();
        if (s.StartsWith("tcp://", StringComparison.OrdinalIgnoreCase)) s = s[6..];
        else if (s.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) s = s[7..];
        else if (s.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) s = s[8..];
        int slash = s.IndexOf('/');
        if (slash >= 0) s = s[..slash];
        s = s.Trim();
        if (s.Length == 0 || s.Any(char.IsWhiteSpace) || s.Any(char.IsControl)) return false;

        int colon = s.LastIndexOf(':');
        if (colon > 0 && colon == s.IndexOf(':'))
        {
            string hPart = s[..colon].Trim();
            string pPart = s[(colon + 1)..].Trim();
            if (hPart.Length == 0 || !int.TryParse(pPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedPort)
                || parsedPort is <= 0 or > 65535)
            {
                return false;
            }
            host = hPart;
            port = parsedPort;
            return true;
        }

        host = s;
        port = DefaultPort;
        return true;
    }

    public static void SaveMotionConfig(string host, int port = DefaultPort, string? pathOverride = null)
    {
        string targetPath = pathOverride ?? MotionConfigPath;
        string? dir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string payload = JsonSerializer.Serialize(new
        {
            Motion = new
            {
                Port = port is > 0 and <= 65535 ? port : DefaultPort,
                TargetHost = host.Trim(),
            },
        });
        string tmp = targetPath + ".tmp";
        File.WriteAllText(tmp, payload, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(tmp, targetPath, overwrite: true);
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
