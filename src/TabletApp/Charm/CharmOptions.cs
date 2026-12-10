using System.Text.Json;

namespace TabletApp.Charm;

/// <summary>
/// Configuration du mode Muse Charm (tablette Dell Venue 8 Pro ↔ PC RTX).
/// Chargée depuis appsettings.json ("Charm") avec surcharges CLI (--charm &lt;host&gt;, --no-charm) et env.
/// </summary>
internal sealed record CharmOptions(
    bool Enabled = true,
    string ServerHost = "192.168.0.42",
    int AvatarControlPort = 9060,
    int AvatarVideoPort = 9061,
    string EventsUrl = "ws://192.168.0.42:8765/charm/events",
    int StreamWidth = 960,
    int StreamHeight = 600,
    int StreamFps = 60,
    int FallbackTimeoutSeconds = 3,
    bool SensorsEnabled = true,
    double ShakeThresholdG = 1.35,
    bool DebugHud = false)
{
    public static CharmOptions Default { get; } = new();

    public TimeSpan FallbackTimeout => TimeSpan.FromSeconds(Math.Clamp(FallbackTimeoutSeconds, 1, 30));

    public string RestBaseUrl
    {
        get
        {
            if (Uri.TryCreate(EventsUrl, UriKind.Absolute, out Uri? wsUri))
            {
                string scheme = wsUri.Scheme.Equals("wss", StringComparison.OrdinalIgnoreCase) ? "https" : "http";
                return $"{scheme}://{wsUri.Authority}";
            }
            return $"http://{ServerHost}:8765";
        }
    }

    public static CharmOptions Load(string? configPath = null, string? cliHostOverride = null, bool cliDisabled = false)
    {
        CharmOptions opts = Default;
        try
        {
            string path = configPath ?? Path.Combine(AppContext.BaseDirectory, "appsettings.json");
            if (File.Exists(path))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                if (doc.RootElement.TryGetProperty("Charm", out JsonElement c) && c.ValueKind == JsonValueKind.Object)
                {
                    opts = new CharmOptions(
                        Enabled: ReadBool(c, "Enabled", opts.Enabled),
                        ServerHost: ReadString(c, "ServerHost", opts.ServerHost),
                        AvatarControlPort: ReadInt(c, "AvatarControlPort", opts.AvatarControlPort, 1024, 65535),
                        AvatarVideoPort: ReadInt(c, "AvatarVideoPort", opts.AvatarVideoPort, 1024, 65535),
                        EventsUrl: ReadString(c, "EventsUrl", opts.EventsUrl),
                        StreamWidth: ReadInt(c, "StreamWidth", opts.StreamWidth, 320, 1920) & ~1,
                        StreamHeight: ReadInt(c, "StreamHeight", opts.StreamHeight, 200, 1200) & ~1,
                        StreamFps: ReadInt(c, "StreamFps", opts.StreamFps, 10, 60),
                        FallbackTimeoutSeconds: ReadInt(c, "FallbackTimeoutSeconds", opts.FallbackTimeoutSeconds, 1, 30),
                        SensorsEnabled: ReadBool(c, "SensorsEnabled", opts.SensorsEnabled),
                        ShakeThresholdG: ReadDouble(c, "ShakeThresholdG", opts.ShakeThresholdG, 0.5, 4.0),
                        DebugHud: ReadBool(c, "DebugHud", opts.DebugHud));
                }
            }
        }
        catch
        {
        }

        string? envHost = configPath is null ? Environment.GetEnvironmentVariable("CHARM_SERVER_HOST") : null;
        string? hostOverride = !string.IsNullOrWhiteSpace(cliHostOverride) ? cliHostOverride.Trim() : envHost?.Trim();
        if (!string.IsNullOrWhiteSpace(hostOverride))
        {
            opts = opts with
            {
                Enabled = true,
                ServerHost = hostOverride,
                EventsUrl = $"ws://{hostOverride}:8765/charm/events",
            };
        }

        if (cliDisabled)
        {
            opts = opts with { Enabled = false };
        }

        return opts;
    }

    private static bool ReadBool(JsonElement obj, string key, bool fallback) =>
        obj.TryGetProperty(key, out JsonElement el) && (el.ValueKind == JsonValueKind.True || el.ValueKind == JsonValueKind.False)
            ? el.GetBoolean()
            : fallback;

    private static string ReadString(JsonElement obj, string key, string fallback) =>
        obj.TryGetProperty(key, out JsonElement el) && el.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(el.GetString())
            ? el.GetString()!.Trim()
            : fallback;

    private static int ReadInt(JsonElement obj, string key, int fallback, int min, int max) =>
        obj.TryGetProperty(key, out JsonElement el) && el.TryGetInt32(out int val)
            ? Math.Clamp(val, min, max)
            : fallback;

    private static double ReadDouble(JsonElement obj, string key, double fallback, double min, double max) =>
        obj.TryGetProperty(key, out JsonElement el) && el.TryGetDouble(out double val) && double.IsFinite(val)
            ? Math.Clamp(val, min, max)
            : fallback;
}
