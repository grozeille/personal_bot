using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MuseTablet.UI;
using NAudio.Wave;
using SkiaSharp;
using TabletApp.AI;
using TabletApp.UI;
using TabletApp.Uno;
using TabletApp.Vision;
using Windows.Graphics.Imaging;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Media.MediaProperties;

namespace MuseTablet.Muse;

internal sealed record MuseImageDisplayRequest(byte[] ImageBytes, string? Caption, double DurationSeconds, bool KeepOpen = false);
internal sealed record MuseVideoDisplayRequest(byte[] VideoBytes, string MimeType, string? Title, bool AutoCloseOnEnd);
internal sealed record MuseSoundEffectRequest(string SoundName, byte[] Pcm24k);
internal sealed record MuseCameraCaptureResult(byte[] JpegBytes, string Facing, string DeviceName);

/// <summary>
/// Exécuteur des outils locaux exposés par MuseTablet à Meta Muse (via link.register / commands_v2) :
/// - Heure locale, localisation WinRT et météo Open-Meteo + guide d'habillement (LocalContextTools)
/// - Jeu de Uno Express complet avec affichage des cartes plein écran sur la tablette (UnoEngine + UnoTable)
/// - Mini-apps Web interactives vibe-codées affichées dans WebView2 sandboxé (ui.*)
/// - Affichage plein écran d'images générées (ui.show_image) et lecture plein écran de vidéos générées (ui.show_video).
/// </summary>
internal sealed class MuseDeviceTools
{
    private const int MaxAppHtmlBytes = 256 * 1024;
    private const int MaxImageBytes = 12 * 1024 * 1024;
    private const int MaxVideoBytes = 32 * 1024 * 1024;
    // Fenêtre idéale JPEG pour camera.capture sur `/api/gadget/control` :
    // - Planche à 48 Ko (~65 Ko base64 > ~50 Ko spillover Muse VM -> toujours un fichier `device.invoke-*.json` neuf)
    // - Plafond officiel Meta `JPEG_MAX_BYTES = 150 * 1024` (~200 Ko base64 < 256 Ko `MAX_CONTROL_MESSAGE_BYTES`
    //   du flux `/api/gadget/control`, sinon le serveur coupe la connexion avec EOF !).
    internal const int MinMuseSpilloverJpegBytes = 49_152;
    internal const int MaxCameraJpegBytes = 150 * 1024;
    private static readonly SemaphoreSlim HighResCameraGate = new(1, 1);
    private readonly IDeviceLocationService _location;
    private readonly IWeatherService _weather;
    private readonly UnoGame _uno = new();
    private readonly UnoSessionTracker _unoSession = new();
    private readonly Random _rng;
    private readonly Func<DateTime> _now;
    private readonly string _appsDir;
    private readonly Func<string, CancellationToken, Task<byte[]?>> _imageFetcher;
    private readonly Func<string, CancellationToken, Task<MuseCameraCaptureResult>> _cameraCapturer;
    private readonly MuseHeadController _head;
    private readonly MuseRoutineStore _routines;
    private readonly MuseUrlSafetyFilter _urlFilter;
    private readonly MuseImagePrinter _printer;
    private readonly MuseChromecastClient _cast;
    private readonly MuseAndroidTvAdbClient _adb;
    private readonly MuseInboxStore _inbox;
    private readonly MuseSpotifyClient _spotify;
    private readonly object _unoLock = new();
    private readonly object _lastImageLock = new();
    private byte[]? _lastDisplayedImageBytes;
    private string? _lastDisplayedImageCaption;

    public MuseRoutineStore Routines => _routines;
    public MuseUrlSafetyFilter UrlFilter => _urlFilter;
    public MuseImagePrinter Printer => _printer;
    public MuseChromecastClient Chromecast => _cast;
    public MuseAndroidTvAdbClient AndroidTvAdb => _adb;
    public MuseInboxStore Inbox => _inbox;
    public MuseSpotifyClient Spotify => _spotify;

    /// <summary>Fournisseurs optionnels branchés par MuseTabletForm sur MuseWebAppOverlay pour diagnostiquer les mini-apps.</summary>
    public Func<int, CancellationToken, Task<MuseWebDiagnostics?>>? WebInitialDiagnosticsWaiter { get; set; }
    public Func<bool, CancellationToken, Task<MuseWebDiagnostics?>>? WebDiagnosticsProvider { get; set; }

    private static readonly Lazy<IReadOnlyList<byte[]>> EmbeddedProutSamples = new(LoadEmbeddedProutSamples);
    private int _lastProutIndex = -1;

    public event Action<UnoTableState?>? UnoTableChanged;
    public event Action? UnoTurnCompleted; // Patate vient de poser une carte ou piocher -> au tour de l'humain (pas d'écoute de suivi)
    public event Action<string>? EmotionSuggested;
    public event Action<MuseWebAppRequest>? WebAppRequested;
    public event Action<MuseWebUrlRequest>? WebUrlRequested;
    public event Action? WebAppCloseRequested;
    public event Action<MuseImageDisplayRequest>? ImageRequested;
    public event Action<MuseVideoDisplayRequest>? VideoRequested;
    public event Action<MuseSoundEffectRequest>? SoundRequested;
    public event Action<MuseCameraCaptureResult>? CameraPhotoCaptured;
    public event Action<bool>? StopConversationRequested;
    public event Action<string?>? SettingsRequested;
    public event Action<string>? SpotifyPlayerRequested;
    public event Action<bool>? SpotifyStoryTimerChanged; // true = démarrer/relancer 30 min, false = annuler
    public event Action<string>? SpotifyPlaybackControlled; // play, play_story, pause, resume, next, previous, volume
    private bool _spotifyStoryModeActive;

    public MuseDeviceTools(
        IDeviceLocationService? location = null,
        IWeatherService? weather = null,
        Random? rng = null,
        Func<DateTime>? now = null,
        string? appsDirectory = null,
        Func<string, CancellationToken, Task<byte[]?>>? imageFetcher = null,
        Func<string, CancellationToken, Task<MuseCameraCaptureResult>>? cameraCapturer = null,
        MuseHeadController? headController = null,
        MuseRoutineStore? routineStore = null,
        MuseUrlSafetyFilter? urlSafetyFilter = null,
        MuseImagePrinter? imagePrinter = null,
        MuseChromecastClient? chromecastClient = null,
        MuseAndroidTvAdbClient? androidTvAdbClient = null,
        MuseInboxStore? inboxStore = null,
        MuseSpotifyClient? spotifyClient = null)
    {
        _location = location ?? new DeviceLocationService();
        _weather = weather ?? new WeatherService(_location);
        _rng = rng ?? new Random();
        _now = now ?? (() => DateTime.Now);
        _appsDir = string.IsNullOrWhiteSpace(appsDirectory)
            ? Path.Combine(MuseCredentialStore.DefaultStateDirectory, "apps")
            : appsDirectory;
        _imageFetcher = imageFetcher ?? DefaultFetchImageAsync;
        _cameraCapturer = cameraCapturer ?? DefaultCaptureCameraAsync;
        _head = headController ?? new MuseHeadController();
        string stateDir = Path.GetDirectoryName(_appsDir) ?? MuseCredentialStore.DefaultStateDirectory;
        _routines = routineStore ?? new MuseRoutineStore(stateDir);
        _urlFilter = urlSafetyFilter ?? new MuseUrlSafetyFilter(stateDir);
        _printer = imagePrinter ?? new MuseImagePrinter();
        _cast = chromecastClient ?? new MuseChromecastClient();
        _adb = androidTvAdbClient ?? new MuseAndroidTvAdbClient(stateDir);
        _inbox = inboxStore ?? new MuseInboxStore(stateDir);
        _spotify = spotifyClient ?? new MuseSpotifyClient(stateDir, rng: _rng);
    }

    public bool IsUnoTableVisible
    {
        get
        {
            lock (_unoLock)
            {
                return _unoSession.ShouldKeepTableVisible(_uno, _now());
            }
        }
    }

    public UnoTableState? CurrentUnoTable
    {
        get
        {
            lock (_unoLock)
            {
                return _unoSession.ShouldKeepTableVisible(_uno, _now()) ? _unoSession.LastTable : null;
            }
        }
    }

    public string? BuildUnoResumeHint()
    {
        lock (_unoLock)
        {
            return _unoSession.BuildResumeContext(_uno, _now());
        }
    }

    public void CloseUnoGame()
    {
        lock (_unoLock)
        {
            _uno.Reset();
            _unoSession.Clear();
        }
        UnoTableChanged?.Invoke(null);
    }

    public async Task<Dictionary<string, object?>?> TryExecuteAsync(
        string command,
        JsonElement paramsEl,
        CancellationToken ct)
    {
        switch (command)
        {
            case "device.time":
                return Ok(new Dictionary<string, object?>
                {
                    ["datetime"] = LocalDateTimeTool.FormatNow(),
                });

            case "device.location":
            {
                DeviceLocation? loc = await _location.GetLocationAsync(ct).ConfigureAwait(false);
                return Ok(new Dictionary<string, object?>
                {
                    ["location"] = loc?.FormatSummary() ?? "Je n'arrive pas à déterminer la localisation actuelle.",
                });
            }

            case "device.weather":
            {
                string? city = ReadString(paramsEl, "city");
                string? day = ReadString(paramsEl, "day");
                string summary = await _weather.GetWeatherSummaryAsync(city, ct, day).ConfigureAwait(false);
                return Ok(new Dictionary<string, object?>
                {
                    ["weather"] = summary,
                });
            }

            case "uno.new_game":
                return HandleUnoNewGame(paramsEl);

            case "uno.set_players":
                return HandleUnoSetPlayers(paramsEl);

            case "uno.play_turn":
                return HandleUnoPlayTurn(paramsEl);

            case "uno.undo_turn":
                return HandleUnoUndoTurn(paramsEl);

            case "uno.end_game":
                CloseUnoGame();
                return Ok(new Dictionary<string, object?>
                {
                    ["message"] = "Les cartes de Uno sont rangées et ton visage EVE est de nouveau affiché.",
                });

            case "ui.show_html":
                return await HandleUiShowHtmlAsync(paramsEl, ct).ConfigureAwait(false);

            case "ui.open_url":
                return await HandleUiOpenUrlAsync(paramsEl, ct).ConfigureAwait(false);

            case "ui.get_logs":
                return await HandleUiGetLogsAsync(paramsEl, ct).ConfigureAwait(false);

            case "ui.save_app":
                return HandleUiSaveApp(paramsEl);

            case "ui.open_app":
                return await HandleUiOpenAppAsync(paramsEl, ct).ConfigureAwait(false);

            case "ui.list_apps":
                return HandleUiListApps();

            case "ui.close":
                WebAppCloseRequested?.Invoke();
                return Ok(new Dictionary<string, object?>
                {
                    ["message"] = "Affichage Web/image fermé, ton visage EVE est de nouveau affiché.",
                });

            case "ui.show_image":
                return await HandleUiShowImageAsync(paramsEl, ct).ConfigureAwait(false);

            case "printer.print_image":
                return await HandlePrintImageAsync(paramsEl, ct).ConfigureAwait(false);

            case "cast.list_devices":
                return await HandleCastListDevicesAsync(paramsEl, ct).ConfigureAwait(false);

            case "cast.show_image":
                return await HandleCastShowImageAsync(paramsEl, ct).ConfigureAwait(false);

            case "cast.stop":
                return await HandleCastStopAsync(paramsEl, ct).ConfigureAwait(false);

            case "tv.now_playing":
                return await HandleTvNowPlayingAsync(paramsEl, ct).ConfigureAwait(false);

            case "tv.launch_show":
                return await HandleTvLaunchShowAsync(paramsEl, ct).ConfigureAwait(false);

            case "inbox.add":
                return HandleInboxAdd(paramsEl);

            case "inbox.list":
                return HandleInboxList();

            case "inbox.consume":
                return HandleInboxConsume(paramsEl);

            case "spotify.search":
                return await HandleSpotifySearchAsync(paramsEl, ct).ConfigureAwait(false);

            case "spotify.play":
                return await HandleSpotifyPlayAsync(paramsEl, ct).ConfigureAwait(false);

            case "spotify.play_story":
                return await HandleSpotifyPlayStoryAsync(paramsEl, ct).ConfigureAwait(false);

            case "spotify.control":
                return await HandleSpotifyControlAsync(paramsEl, ct).ConfigureAwait(false);

            case "spotify.add_favorite_playlist":
                return await HandleSpotifyAddFavoritePlaylistAsync(paramsEl, ct).ConfigureAwait(false);

            case "spotify.list_favorite_playlists":
                return HandleSpotifyListFavoritePlaylists();

            case "spotify.remove_favorite_playlist":
                return HandleSpotifyRemoveFavoritePlaylist(paramsEl);

            case "ui.show_video":
                return await HandleUiShowVideoAsync(paramsEl, ct).ConfigureAwait(false);

            case "sound.play":
                return HandleSoundPlay(paramsEl);

            case "camera.capture":
                return await HandleCameraCaptureAsync(paramsEl, ct).ConfigureAwait(false);

            case "head.gesture":
                return await HandleHeadGestureAsync(paramsEl, ct).ConfigureAwait(false);

            case "head.move":
                return await HandleHeadMoveAsync(paramsEl, ct).ConfigureAwait(false);

            case "conversation.stop":
            {
                bool silent = ReadBool(paramsEl, "silent") ?? false;
                StopConversationRequested?.Invoke(silent);
                return Ok(new Dictionary<string, object?>
                {
                    ["silent"] = silent,
                    ["message"] = silent
                        ? "Arrêt silencieux activé (faux positif / bruit de fond) : la tablette coupe tout son et repasse en veille immédiatement. Réponds exactement [SILENCE] sans rien dire."
                        : "Écoute de suivi arrêtée : la tablette repassera en veille 'Hey Patate' dès la fin de ta réponse (dis simplement 'Bye bye !').",
                });
            }

            case "ui.show_settings":
            {
                string? tab = ReadString(paramsEl, "tab")?.Trim().ToLowerInvariant();
                if (tab is not ("audio" or "stt" or "routines" or "spotify")) tab = null;
                SettingsRequested?.Invoke(tab);
                string desc = tab switch
                {
                    "spotify" => "Panneau « Paramètres > Spotify » ouvert sur la tablette : Client ID, connexion OAuth lecture seule et playlists par défaut.",
                    "routines" => "Panneau « Paramètres > Routines » ouvert sur la tablette : liste des routines avec boutons ON/OFF, Tester et Supprimer.",
                    "stt" => "Panneau « Paramètres > STT » ouvert sur la tablette : choix Local / Meta Voice Transcribe, clé API, IP et budget.",
                    _ => "Panneau « Paramètres » ouvert sur la tablette (onglets Audio, STT, Routines et Spotify).",
                };
                return Ok(new Dictionary<string, object?>
                {
                    ["tab"] = tab ?? "audio",
                    ["message"] = desc,
                });
            }

            case "routine.list":
                return HandleRoutineList();

            case "routine.set":
                return HandleRoutineSet(paramsEl);

            case "routine.delete":
                return HandleRoutineDelete(paramsEl);

            default:
                return null;
        }
    }

    private Dictionary<string, object?> HandleRoutineList()
    {
        IReadOnlyList<MuseRoutine> list = _routines.List();
        MusePendingRoutine? pending = _routines.GetActivePending(DateTime.Now);
        return Ok(new Dictionary<string, object?>
        {
            ["count"] = list.Count,
            ["pending"] = pending is null ? null : new Dictionary<string, object?>
            {
                ["routine_id"] = pending.RoutineId,
                ["label"] = pending.Label,
                ["expires_at"] = pending.ExpiresAtLocal.ToString("HH:mm"),
            },
            ["inbox_count"] = _inbox.CountActive(DateTime.UtcNow),
            ["routines"] = list.Select(r => new Dictionary<string, object?>
            {
                ["id"] = r.Id,
                ["label"] = r.Label,
                ["trigger"] = r.Trigger,
                ["delivery"] = r.Delivery,
                ["time"] = r.Time,
                ["days"] = r.Days,
                ["enabled"] = r.Enabled,
                ["require_light"] = r.RequireLight,
                ["window_minutes"] = r.WindowMinutes,
                ["cooldown_minutes"] = r.CooldownMinutes,
                ["expires_at"] = r.ExpiresAt,
                ["expires_after_minutes"] = r.ExpiresAfterMinutes,
                ["prompt"] = r.Prompt,
                ["last_fired_date"] = r.LastFiredDate,
            }).ToList(),
        });
    }

    private Dictionary<string, object?> HandleRoutineSet(JsonElement paramsEl)
    {
        string id = ReadString(paramsEl, "id") ?? ReadString(paramsEl, "label") ?? "";
        string? time = ReadString(paramsEl, "time");
        string prompt = ReadString(paramsEl, "prompt") ?? "";
        string? label = ReadString(paramsEl, "label");
        string? trigger = ReadString(paramsEl, "trigger");
        string? delivery = ReadString(paramsEl, "delivery");
        int? cooldownMinutes = ReadInt(paramsEl, "cooldown_minutes");
        bool? enabled = ReadBool(paramsEl, "enabled");
        bool? requireLight = ReadBool(paramsEl, "require_light");
        int? windowMinutes = ReadInt(paramsEl, "window_minutes");
        string? expiresAt = ReadString(paramsEl, "expires_at");
        int? expiresAfterMinutes = ReadInt(paramsEl, "expires_after_minutes");
        var days = new List<string>();
        if (paramsEl.ValueKind == JsonValueKind.Object && paramsEl.TryGetProperty("days", out JsonElement daysEl))
        {
            if (daysEl.ValueKind == JsonValueKind.String && daysEl.GetString() is { } s)
            {
                days.Add(s);
            }
            else if (daysEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in daysEl.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is { } d)
                    {
                        days.Add(d);
                    }
                }
            }
        }

        try
        {
            MuseRoutine saved = _routines.Upsert(
                id, time, days, prompt, label, enabled, requireLight, windowMinutes, expiresAt, expiresAfterMinutes,
                trigger, delivery, cooldownMinutes);
            string whenDesc = saved.IsEventTrigger
                ? $"événement « {saved.Trigger} »"
                : $"{saved.Time} ({string.Join(", ", saved.Days)})";
            string modeDesc = saved.IsQueuedDelivery ? "en file d'attente (notification)" : "immédiat";
            return Ok(new Dictionary<string, object?>
            {
                ["id"] = saved.Id,
                ["trigger"] = saved.Trigger,
                ["delivery"] = saved.Delivery,
                ["time"] = saved.Time,
                ["days"] = saved.Days,
                ["enabled"] = saved.Enabled,
                ["require_light"] = saved.RequireLight,
                ["window_minutes"] = saved.WindowMinutes,
                ["cooldown_minutes"] = saved.CooldownMinutes,
                ["expires_at"] = saved.ExpiresAt,
                ["expires_after_minutes"] = saved.ExpiresAfterMinutes,
                ["message"] = $"Routine « {saved.Label} » ({saved.Id}) enregistrée ({whenDesc}, livraison {modeDesc}).",
            });
        }
        catch (ArgumentException ex)
        {
            return new Dictionary<string, object?> { ["ok"] = false, ["error"] = ex.Message };
        }
    }

    private Dictionary<string, object?> HandleRoutineDelete(JsonElement paramsEl)
    {
        string id = ReadString(paramsEl, "id") ?? "";
        bool removed = _routines.Delete(id);
        return Ok(new Dictionary<string, object?>
        {
            ["deleted"] = removed,
            ["id"] = id,
            ["message"] = removed ? $"Routine « {id} » supprimée." : $"Aucune routine trouvée avec l'id « {id} ».",
        });
    }

    internal static int EmbeddedProutCount => EmbeddedProutSamples.Value.Count;

    private static IReadOnlyList<byte[]> LoadEmbeddedProutSamples()
    {
        var list = new List<byte[]>();
        Assembly asm = typeof(MuseDeviceTools).Assembly;
        foreach (string resName in asm.GetManifestResourceNames()
            .Where(n => n.StartsWith("MuseTablet.Sounds.prout-", StringComparison.OrdinalIgnoreCase)
                && n.EndsWith(".wav", StringComparison.OrdinalIgnoreCase))
            .OrderBy(n => n, StringComparer.Ordinal))
        {
            try
            {
                using Stream? stream = asm.GetManifestResourceStream(resName);
                if (stream is null) continue;
                using var reader = new WaveFileReader(stream);
                if (reader.WaveFormat.Encoding != WaveFormatEncoding.Pcm
                    || reader.WaveFormat.BitsPerSample != 16
                    || reader.WaveFormat.Channels != 1
                    || reader.WaveFormat.SampleRate != MuseVoiceCall.SampleRate)
                {
                    continue;
                }
                byte[] pcm = new byte[reader.Length];
                int read = reader.Read(pcm, 0, pcm.Length);
                if (read > 1000)
                {
                    list.Add(pcm[..read]);
                }
            }
            catch
            {
            }
        }
        return list;
    }

    private Dictionary<string, object?> HandleSoundPlay(JsonElement paramsEl)
    {
        string raw = (ReadString(paramsEl, "sound") ?? ReadString(paramsEl, "name") ?? "prout").Trim().ToLowerInvariant();
        string normalized = raw switch
        {
            "" or "prout" or "proute" or "fart" or "pet" or "pêt" or "pét" or "bruit de prout" => "prout",
            "rire" or "rigole" => "giggle",
            "oups" => "oops",
            "curieux" => "curious",
            "triste" => "sad",
            "ronfle" or "ronflement" => "snore",
            _ => raw,
        };

        byte[]? pcm = null;
        if (normalized == "prout")
        {
            IReadOnlyList<byte[]> samples = EmbeddedProutSamples.Value;
            if (samples.Count > 0)
            {
                int idx;
                lock (_unoLock)
                {
                    idx = samples.Count == 1 ? 0 : _rng.Next(samples.Count);
                    if (samples.Count > 1 && idx == _lastProutIndex)
                    {
                        idx = (idx + 1 + _rng.Next(samples.Count - 1)) % samples.Count;
                    }
                    _lastProutIndex = idx;
                }
                pcm = (byte[])samples[idx].Clone();
            }
            else
            {
                pcm = RobotSounds.Render("prout");
            }
        }
        else
        {
            pcm = RobotSounds.Render(normalized);
        }

        if (pcm is not { Length: > 0 })
        {
            return new Dictionary<string, object?>
            {
                ["ok"] = false,
                ["error"] = $"unknown sound '{raw}'. Supported: prout, giggle, wow, oops, curious, sad, snore.",
            };
        }

        SoundRequested?.Invoke(new MuseSoundEffectRequest(normalized, pcm));
        if (normalized == "prout")
        {
            EmotionSuggested?.Invoke("laugh");
        }
        else if (normalized == "giggle")
        {
            EmotionSuggested?.Invoke("laugh");
        }

        double durationMs = Math.Round(pcm.Length / (MuseVoiceCall.SampleRate * 2.0) * 1000.0);
        return Ok(new Dictionary<string, object?>
        {
            ["message"] = normalized == "prout"
                ? "Un vrai gros bruit de prout aléatoire vient d'être joué sur le haut-parleur de la tablette !"
                : $"Effet sonore « {normalized} » joué sur le haut-parleur de la tablette.",
            ["sound"] = normalized,
            ["duration_ms"] = durationMs,
        });
    }

    private static readonly HttpClient ImageHttp = new() { Timeout = TimeSpan.FromSeconds(45) };

    private static async Task<byte[]?> DefaultFetchImageAsync(string url, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            return null;
        }
        using HttpResponseMessage resp = await ImageHttp.GetAsync(uri, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) return null;
        byte[] bytes = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        return bytes.Length is > 0 and <= MaxVideoBytes ? bytes : null;
    }

    private async Task<Dictionary<string, object?>> HandleUiShowVideoAsync(JsonElement paramsEl, CancellationToken ct)
    {
        string? b64 = ReadString(paramsEl, "video_base64") ?? ReadString(paramsEl, "data_base64") ?? ReadString(paramsEl, "base64");
        string? url = ReadString(paramsEl, "url") ?? ReadString(paramsEl, "video_url") ?? ReadString(paramsEl, "path");
        string? title = ReadString(paramsEl, "title") ?? ReadString(paramsEl, "caption") ?? ReadString(paramsEl, "label");
        string mime = ReadString(paramsEl, "mime") ?? ReadString(paramsEl, "mime_type") ?? InferVideoMime(url);
        bool autoClose = ReadBool(paramsEl, "auto_close") ?? true;

        byte[]? bytes = null;
        if (!string.IsNullOrWhiteSpace(b64))
        {
            bytes = TryDecodeBase64Bytes(b64, MaxVideoBytes);
        }
        else if (!string.IsNullOrWhiteSpace(url))
        {
            if (url.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                bytes = TryDecodeBase64Bytes(url, MaxVideoBytes);
            }
            else
            {
                bytes = await _imageFetcher(url, ct).ConfigureAwait(false);
            }
        }

        if (bytes is not { Length: > 0 } || bytes.Length > MaxVideoBytes)
        {
            return new Dictionary<string, object?>
            {
                ["ok"] = false,
                ["error"] = "unable to load video: provide valid video_base64 or reachable url/path",
            };
        }

        VideoRequested?.Invoke(new MuseVideoDisplayRequest(bytes, mime, title, autoClose));
        return Ok(new Dictionary<string, object?>
        {
            ["message"] = "Vidéo lancée en plein écran sur la tablette (avec son et bouton « ← Retour Patate »).",
            ["bytes"] = bytes.Length,
            ["mime"] = mime,
            ["auto_close"] = autoClose,
        });
    }

    internal static string InferVideoMime(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return "video/mp4";
        if (url.Contains(".webm", StringComparison.OrdinalIgnoreCase)) return "video/webm";
        if (url.Contains(".ogv", StringComparison.OrdinalIgnoreCase) || url.Contains(".ogg", StringComparison.OrdinalIgnoreCase)) return "video/ogg";
        return "video/mp4";
    }

    private async Task<Dictionary<string, object?>> HandleUiShowImageAsync(JsonElement paramsEl, CancellationToken ct)
    {
        string? b64 = ReadString(paramsEl, "image_base64") ?? ReadString(paramsEl, "data_base64") ?? ReadString(paramsEl, "base64");
        string? url = ReadString(paramsEl, "url") ?? ReadString(paramsEl, "image_url") ?? ReadString(paramsEl, "path");
        string? caption = ReadString(paramsEl, "caption") ?? ReadString(paramsEl, "title");
        bool keepOpen = ReadBool(paramsEl, "keep_open") ?? ReadBool(paramsEl, "pin") ?? false;
        double? rawDuration = ReadDouble(paramsEl, "duration_seconds") ?? ReadDouble(paramsEl, "duration");
        if (rawDuration is <= 0)
        {
            keepOpen = true;
        }
        double duration = keepOpen ? 0.0 : Math.Clamp(rawDuration ?? 12.0, 3.0, 120.0);

        byte[]? bytes = null;
        if (!string.IsNullOrWhiteSpace(b64))
        {
            bytes = TryDecodeBase64Image(b64);
        }
        else if (!string.IsNullOrWhiteSpace(url))
        {
            if (url.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                bytes = TryDecodeBase64Image(url);
            }
            else
            {
                bytes = await _imageFetcher(url, ct).ConfigureAwait(false);
            }
        }

        if (bytes is not { Length: > 0 } || bytes.Length > MaxImageBytes)
        {
            return new Dictionary<string, object?>
            {
                ["ok"] = false,
                ["error"] = "unable to load image: provide valid image_base64 or reachable url",
            };
        }

        RememberDisplayedImage(bytes, caption);
        ImageRequested?.Invoke(new MuseImageDisplayRequest(bytes, caption, duration, keepOpen));
        return Ok(new Dictionary<string, object?>
        {
            ["message"] = keepOpen
                ? "Image affichée en plein écran et maintenue ouverte sans minuteur (boutons Imprimer, Coloriage et Fermer disponibles)."
                : $"Image affichée en plein écran sur la tablette pendant {Math.Round(duration)} secondes (fermeture tactile ou impression possible).",
            ["bytes"] = bytes.Length,
            ["duration_seconds"] = duration,
            ["keep_open"] = keepOpen,
            ["hint"] = "Actions possibles sur cette image affichée : printer.print_image(color=true|false) (version coloriage = génère N&B contours noirs nets sur fond blanc pur, affiche keep_open=true puis imprime color=false) ou cast.show_image(device='Télé du haut'|'Télé du bas').",
        });
    }

    public (byte[] Bytes, string? Caption)? TryGetLastDisplayedImage()
    {
        lock (_lastImageLock)
        {
            return _lastDisplayedImageBytes is { Length: > 0 } b
                ? (b, _lastDisplayedImageCaption)
                : null;
        }
    }

    public void RememberDisplayedImage(byte[] imageBytes, string? caption = null)
    {
        if (imageBytes is not { Length: > 0 }) return;
        lock (_lastImageLock)
        {
            _lastDisplayedImageBytes = imageBytes;
            _lastDisplayedImageCaption = string.IsNullOrWhiteSpace(caption) ? null : caption.Trim();
        }
    }

    public MusePrintResult PrintLastDisplayedImage(bool color = true, int copies = 1)
    {
        byte[]? bytes;
        string? caption;
        lock (_lastImageLock)
        {
            bytes = _lastDisplayedImageBytes;
            caption = _lastDisplayedImageCaption;
        }
        if (bytes is not { Length: > 0 })
        {
            return new MusePrintResult(false, "Aucune image affichée récemment à imprimer.");
        }
        return _printer.PrintImageBytes(bytes, color: color, copies: copies, title: caption);
    }

    private async Task<Dictionary<string, object?>> HandlePrintImageAsync(JsonElement paramsEl, CancellationToken ct)
    {
        string? b64 = ReadString(paramsEl, "image_base64") ?? ReadString(paramsEl, "data_base64") ?? ReadString(paramsEl, "base64");
        string? url = ReadString(paramsEl, "url") ?? ReadString(paramsEl, "image_url") ?? ReadString(paramsEl, "path");
        string? title = ReadString(paramsEl, "title") ?? ReadString(paramsEl, "caption");
        bool color = ReadBool(paramsEl, "color") ?? true;
        string? colorMode = ReadString(paramsEl, "color_mode");
        if (!string.IsNullOrWhiteSpace(colorMode)
            && (colorMode.Equals("grayscale", StringComparison.OrdinalIgnoreCase)
                || colorMode.Equals("bw", StringComparison.OrdinalIgnoreCase)
                || colorMode.Equals("mono", StringComparison.OrdinalIgnoreCase)))
        {
            color = false;
        }
        int copies = ReadInt(paramsEl, "copies") ?? 1;

        byte[]? bytes = null;
        if (!string.IsNullOrWhiteSpace(b64))
        {
            bytes = TryDecodeBase64Image(b64);
        }
        else if (!string.IsNullOrWhiteSpace(url))
        {
            bytes = url.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
                ? TryDecodeBase64Image(url)
                : await _imageFetcher(url, ct).ConfigureAwait(false);
        }
        else
        {
            lock (_lastImageLock)
            {
                bytes = _lastDisplayedImageBytes;
                title ??= _lastDisplayedImageCaption;
            }
        }

        if (bytes is not { Length: > 0 } || bytes.Length > MaxImageBytes)
        {
            return new Dictionary<string, object?>
            {
                ["ok"] = false,
                ["error"] = "Aucune image disponible à imprimer : affiche d'abord une image avec ui.show_image ou fournis url/image_base64.",
            };
        }

        MusePrintResult res = await Task.Run(
            () => _printer.PrintImageBytes(bytes, color: color, copies: copies, title: title),
            ct).ConfigureAwait(false);

        if (!res.Ok)
        {
            return new Dictionary<string, object?>
            {
                ["ok"] = false,
                ["error"] = res.Message,
                ["printer"] = res.PrinterName,
            };
        }

        return Ok(new Dictionary<string, object?>
        {
            ["message"] = res.Message,
            ["printer"] = res.PrinterName,
            ["paper"] = res.Paper,
            ["color"] = res.Color,
            ["orientation"] = res.Orientation,
            ["copies"] = res.Copies,
        });
    }

    private async Task<Dictionary<string, object?>> HandleCastListDevicesAsync(JsonElement paramsEl, CancellationToken ct)
    {
        bool refresh = ReadBool(paramsEl, "refresh") ?? true;
        IReadOnlyList<MuseCastDevice> devices = await _cast.DiscoverDevicesAsync(forceRefresh: refresh, ct).ConfigureAwait(false);
        var list = devices.Select(d => new Dictionary<string, object?>
        {
            ["name"] = d.Name,
            ["ip"] = d.IpAddress,
            ["port"] = d.Port,
            ["model"] = d.Model,
        }).ToList();

        return Ok(new Dictionary<string, object?>
        {
            ["count"] = list.Count,
            ["devices"] = list,
            ["message"] = list.Count == 0
                ? "Aucune TV / Chromecast détectée sur le Wi-Fi."
                : $"TV disponibles : {string.Join(", ", devices.Select(d => d.Name))}.",
        });
    }

    private async Task<Dictionary<string, object?>> HandleCastShowImageAsync(JsonElement paramsEl, CancellationToken ct)
    {
        string? device = ReadString(paramsEl, "device") ?? ReadString(paramsEl, "tv") ?? ReadString(paramsEl, "target");
        string? b64 = ReadString(paramsEl, "image_base64") ?? ReadString(paramsEl, "data_base64") ?? ReadString(paramsEl, "base64");
        string? url = ReadString(paramsEl, "url") ?? ReadString(paramsEl, "image_url") ?? ReadString(paramsEl, "path");
        string? title = ReadString(paramsEl, "title") ?? ReadString(paramsEl, "caption");

        byte[]? bytes = null;
        if (!string.IsNullOrWhiteSpace(b64))
        {
            bytes = TryDecodeBase64Image(b64);
        }
        else if (!string.IsNullOrWhiteSpace(url))
        {
            bytes = url.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
                ? TryDecodeBase64Image(url)
                : await _imageFetcher(url, ct).ConfigureAwait(false);
        }
        else
        {
            lock (_lastImageLock)
            {
                bytes = _lastDisplayedImageBytes;
                title ??= _lastDisplayedImageCaption;
            }
        }

        if (bytes is not { Length: > 0 } || bytes.Length > MaxImageBytes)
        {
            return new Dictionary<string, object?>
            {
                ["ok"] = false,
                ["error"] = "Aucune image disponible à caster : affiche d'abord une image avec ui.show_image ou fournis url/image_base64.",
            };
        }

        MuseCastResult res = await _cast.CastImageAsync(bytes, device, title, ct).ConfigureAwait(false);
        if (!res.Ok)
        {
            return new Dictionary<string, object?>
            {
                ["ok"] = false,
                ["error"] = res.Message,
                ["device"] = res.DeviceName,
            };
        }

        return Ok(new Dictionary<string, object?>
        {
            ["message"] = res.Message,
            ["device"] = res.DeviceName,
            ["ip"] = res.DeviceIp,
        });
    }

    private async Task<Dictionary<string, object?>> HandleCastStopAsync(JsonElement paramsEl, CancellationToken ct)
    {
        string? device = ReadString(paramsEl, "device") ?? ReadString(paramsEl, "tv") ?? ReadString(paramsEl, "target");
        MuseCastResult res = await _cast.StopCastAsync(device, ct).ConfigureAwait(false);
        if (!res.Ok)
        {
            return new Dictionary<string, object?>
            {
                ["ok"] = false,
                ["error"] = res.Message,
            };
        }
        return Ok(new Dictionary<string, object?>
        {
            ["message"] = res.Message,
            ["device"] = res.DeviceName,
        });
    }

    public async Task<MuseTvLaunchResult> LaunchTvShowAsync(
        string? deviceQuery,
        string url,
        string? platformHint = null,
        string? title = null,
        CancellationToken ct = default)
    {
        IReadOnlyList<MuseCastDevice> devices = await _cast.DiscoverDevicesAsync(forceRefresh: false, ct).ConfigureAwait(false);
        MuseCastDevice? target = MuseChromecastClient.ResolveDevice(devices, deviceQuery);
        if (target is null && !string.IsNullOrWhiteSpace(deviceQuery))
        {
            devices = await _cast.DiscoverDevicesAsync(forceRefresh: true, ct).ConfigureAwait(false);
            target = MuseChromecastClient.ResolveDevice(devices, deviceQuery);
        }
        if (target is null)
        {
            string names = devices.Count > 0 ? string.Join(", ", devices.Select(d => d.Name)) : "aucune";
            return new MuseTvLaunchResult(false, $"TV « {deviceQuery ?? "(non précisée)"} » introuvable. TV disponibles : {names}.");
        }

        return await _adb.LaunchStreamingUrlAsync(target.Name, target.IpAddress, url, platformHint, title, ct).ConfigureAwait(false);
    }

    private async Task<Dictionary<string, object?>> HandleTvNowPlayingAsync(JsonElement paramsEl, CancellationToken ct)
    {
        string? deviceQuery = ReadString(paramsEl, "device") ?? ReadString(paramsEl, "tv");
        IReadOnlyList<MuseCastDevice> devices = await _cast.DiscoverDevicesAsync(forceRefresh: false, ct).ConfigureAwait(false);

        List<MuseCastDevice> targets;
        if (!string.IsNullOrWhiteSpace(deviceQuery))
        {
            MuseCastDevice? resolved = MuseChromecastClient.ResolveDevice(devices, deviceQuery);
            targets = resolved is not null ? new List<MuseCastDevice> { resolved } : new List<MuseCastDevice>();
        }
        else
        {
            // Sonde en priorité les Google TV (Télé du bas / Télé du haut)
            targets = devices
                .Where(d => d.Name.Contains("Télé", StringComparison.OrdinalIgnoreCase)
                            || (d.Model?.Contains("Google TV", StringComparison.OrdinalIgnoreCase) ?? false))
                .ToList();
            if (targets.Count == 0) targets = devices.Take(4).ToList();
        }

        if (targets.Count == 0)
        {
            return Ok(new Dictionary<string, object?>
            {
                ["count"] = 0,
                ["tvs"] = Array.Empty<object>(),
                ["message"] = "Aucune Google TV détectée sur le réseau local.",
            });
        }

        MuseTvNowPlaying[] statuses = await Task.WhenAll(
            targets.Select(t => _adb.GetNowPlayingAsync(t.Name, t.IpAddress, ct))).ConfigureAwait(false);

        var list = statuses.Select(s => new Dictionary<string, object?>
        {
            ["device"] = s.DeviceName,
            ["ip"] = s.IpAddress,
            ["reachable"] = s.Reachable,
            ["foreground_app"] = s.ForegroundPackage,
            ["media_app"] = s.MediaPackage,
            ["state"] = s.PlaybackState,
            ["title"] = s.Title,
            ["channel_or_artist"] = s.ChannelOrArtist,
            ["youtube_playing"] = s.IsYouTubePlaying,
            ["error"] = s.Error,
        }).ToList();

        return Ok(new Dictionary<string, object?>
        {
            ["count"] = list.Count,
            ["tvs"] = list,
        });
    }

    private async Task<Dictionary<string, object?>> HandleTvLaunchShowAsync(JsonElement paramsEl, CancellationToken ct)
    {
        string? device = ReadString(paramsEl, "device") ?? ReadString(paramsEl, "tv") ?? "Télé du bas";
        string? url = ReadString(paramsEl, "url");
        string? platform = ReadString(paramsEl, "platform");
        string? title = ReadString(paramsEl, "title");

        if (string.IsNullOrWhiteSpace(url))
        {
            return new Dictionary<string, object?>
            {
                ["ok"] = false,
                ["error"] = "URL Netflix (https://www.netflix.com/title/<id> ou /watch/<id>) ou Crunchyroll (https://www.crunchyroll.com/series/<id> ou /watch/<id>) requise.",
            };
        }

        MuseTvLaunchResult res = await LaunchTvShowAsync(device, url, platform, title, ct).ConfigureAwait(false);
        if (!res.Ok)
        {
            return new Dictionary<string, object?>
            {
                ["ok"] = false,
                ["error"] = res.Message,
                ["device"] = res.DeviceName,
            };
        }

        return Ok(new Dictionary<string, object?>
        {
            ["message"] = res.Message,
            ["device"] = res.DeviceName,
            ["ip"] = res.DeviceIp,
            ["platform"] = res.Platform,
            ["url"] = res.Url,
        });
    }

    private Dictionary<string, object?> HandleInboxAdd(JsonElement paramsEl)
    {
        string title = ReadString(paramsEl, "title") ?? "";
        string message = ReadString(paramsEl, "message") ?? ReadString(paramsEl, "text") ?? "";
        double? expiresHours = ReadDouble(paramsEl, "expires_after_hours");
        string? sourceId = ReadString(paramsEl, "source_routine_id");

        var (added, summary, item) = _inbox.Add(title, message, expiresHours, sourceId);
        if (!added)
        {
            return new Dictionary<string, object?> { ["ok"] = false, ["error"] = summary };
        }
        return Ok(new Dictionary<string, object?>
        {
            ["id"] = item?.Id,
            ["title"] = item?.Title,
            ["count"] = _inbox.CountActive(DateTime.UtcNow),
            ["message"] = summary,
        });
    }

    private Dictionary<string, object?> HandleInboxList()
    {
        IReadOnlyList<MuseInboxMessage> list = _inbox.ListActive(DateTime.UtcNow);
        return Ok(new Dictionary<string, object?>
        {
            ["count"] = list.Count,
            ["messages"] = list.Select(m => new Dictionary<string, object?>
            {
                ["id"] = m.Id,
                ["title"] = m.Title,
                ["message"] = m.Message,
                ["source_routine_id"] = m.SourceRoutineId,
                ["created_local"] = m.CreatedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm"),
            }).ToList(),
        });
    }

    private Dictionary<string, object?> HandleInboxConsume(JsonElement paramsEl)
    {
        string? id = ReadString(paramsEl, "id");
        IReadOnlyList<MuseInboxMessage> consumed = _inbox.Consume(id, DateTime.UtcNow);
        return Ok(new Dictionary<string, object?>
        {
            ["consumed_count"] = consumed.Count,
            ["remaining_count"] = _inbox.CountActive(DateTime.UtcNow),
            ["messages"] = consumed.Select(m => new Dictionary<string, object?>
            {
                ["id"] = m.Id,
                ["title"] = m.Title,
                ["message"] = m.Message,
            }).ToList(),
        });
    }

    private async Task<Dictionary<string, object?>> HandleSpotifySearchAsync(JsonElement paramsEl, CancellationToken ct)
    {
        if (!_spotify.IsConnected)
        {
            return new Dictionary<string, object?>
            {
                ["ok"] = false,
                ["error"] = "Spotify n'est pas encore connecté. Ouvre Paramètres → Spotify pour connecter ton compte Premium.",
            };
        }

        string query = ReadString(paramsEl, "query") ?? "";
        string type = ReadString(paramsEl, "type") ?? "track";
        int limit = ReadInt(paramsEl, "limit") ?? 6;
        if (string.IsNullOrWhiteSpace(query))
        {
            return new Dictionary<string, object?> { ["ok"] = false, ["error"] = "Paramètre requis : query." };
        }

        List<MuseSpotifyItem> items = await _spotify.SearchAsync(query, type, limit, ct: ct).ConfigureAwait(false);
        return Ok(new Dictionary<string, object?>
        {
            ["count"] = items.Count,
            ["items"] = items.Select(i => new Dictionary<string, object?>
            {
                ["uri"] = i.Uri,
                ["name"] = i.Name,
                ["subtitle"] = i.Subtitle,
                ["type"] = i.Type,
            }).ToList(),
            ["message"] = items.Count == 0
                ? $"Aucun résultat Spotify trouvé pour « {query} »."
                : $"{items.Count} résultat(s) Spotify trouvé(s) pour « {query} ».",
        });
    }

    private async Task<Dictionary<string, object?>> HandleSpotifyPlayAsync(JsonElement paramsEl, CancellationToken ct)
    {
        if (!_spotify.IsConnected)
        {
            return new Dictionary<string, object?>
            {
                ["ok"] = false,
                ["error"] = "Spotify n'est pas encore connecté. Ouvre Paramètres → Spotify pour connecter ton compte Premium.",
            };
        }

        string? rawUri = ReadString(paramsEl, "uri") ?? ReadString(paramsEl, "url");
        string? query = ReadString(paramsEl, "query");
        string type = ReadString(paramsEl, "type") ?? "track";
        string? device = ReadString(paramsEl, "device");
        bool? explicitShuffle = ReadBool(paramsEl, "shuffle");
        bool shuffle = explicitShuffle ?? false;
        string? displayTitle = ReadString(paramsEl, "title");

        if (string.IsNullOrWhiteSpace(rawUri) && !string.IsNullOrWhiteSpace(query))
        {
            List<MuseSpotifyItem> found = await _spotify.SearchAsync(query, type, limit: 6, ct: ct).ConfigureAwait(false);
            if (found.Count == 0)
            {
                return new Dictionary<string, object?>
                {
                    ["ok"] = false,
                    ["error"] = $"Impossible de trouver « {query} » sur Spotify.",
                };
            }
            MuseSpotifyItem pick = found[0];
            rawUri = pick.Uri;
            displayTitle ??= string.IsNullOrWhiteSpace(pick.Subtitle) ? pick.Name : $"{pick.Name} — {pick.Subtitle}";
        }
        else if (string.IsNullOrWhiteSpace(rawUri))
        {
            IReadOnlyList<string> defaults = _spotify.DefaultPlaylistUris;
            if (defaults.Count == 0)
            {
                return new Dictionary<string, object?>
                {
                    ["ok"] = false,
                    ["error"] = "Aucune playlist par défaut configurée dans Paramètres → Spotify.",
                };
            }
            rawUri = defaults[_rng.Next(defaults.Count)];
            shuffle = explicitShuffle ?? true;
            displayTitle ??= "Playlist de Mayssam";
        }

        // Playlists musique : aléatoire activé par défaut (sauf si shuffle=false explicite).
        if (explicitShuffle is null
            && MuseSpotifyClient.NormalizeSpotifyUri(rawUri)?.StartsWith("spotify:playlist:", StringComparison.Ordinal) == true)
        {
            shuffle = true;
        }

        Dictionary<string, object?> res = await ExecuteSpotifyPlayWithTabletWakeAsync(rawUri, device, shuffle, displayTitle, ct).ConfigureAwait(false);
        if (res.TryGetValue("ok", out object? okObj) && okObj is true)
        {
            _spotifyStoryModeActive = false;
            SpotifyStoryTimerChanged?.Invoke(false);
            SpotifyPlaybackControlled?.Invoke("play");
        }
        return res;
    }

    private async Task<Dictionary<string, object?>> HandleSpotifyPlayStoryAsync(JsonElement paramsEl, CancellationToken ct)
    {
        if (!_spotify.IsConnected)
        {
            return new Dictionary<string, object?>
            {
                ["ok"] = false,
                ["error"] = "Spotify n'est pas encore connecté. Ouvre Paramètres → Spotify pour connecter ton compte Premium.",
            };
        }

        string? topic = ReadString(paramsEl, "topic") ?? ReadString(paramsEl, "query") ?? ReadString(paramsEl, "subject");
        string? device = ReadString(paramsEl, "device");

        MuseSpotifyItem? story = await _spotify.FindKidStoryAsync(topic, ct).ConfigureAwait(false);
        if (story is null)
        {
            return new Dictionary<string, object?>
            {
                ["ok"] = false,
                ["error"] = string.IsNullOrWhiteSpace(topic)
                    ? "Je n'ai pas trouvé d'histoire enfant sur Spotify Podcasts."
                    : $"Je n'ai pas trouvé d'histoire sur « {topic} » sur Spotify Podcasts.",
            };
        }

        string label = string.IsNullOrWhiteSpace(story.Subtitle) ? story.Name : $"{story.Name} ({story.Subtitle})";
        Dictionary<string, object?> res = await ExecuteSpotifyPlayWithTabletWakeAsync(story.Uri, device, shuffle: false, label, ct, showUriHint: story.ShowUri).ConfigureAwait(false);
        if (res.TryGetValue("ok", out object? okObj) && okObj is true)
        {
            _spotifyStoryModeActive = true;
            SpotifyStoryTimerChanged?.Invoke(true);
            SpotifyPlaybackControlled?.Invoke("play_story");
        }
        return res;
    }

    private async Task<Dictionary<string, object?>> ExecuteSpotifyPlayWithTabletWakeAsync(
        string uri,
        string? device,
        bool shuffle,
        string? displayTitle,
        CancellationToken ct,
        string? showUriHint = null)
    {
        MuseSpotifyActionResult res = await _spotify.PlayUriAsync(uri, device, shuffle, displayTitle, ct, showUriHint).ConfigureAwait(false);
        if (res.Ok && res.NeedsTabletPlayer)
        {
            _spotify.EnsureLoopbackServerStarted();
            SpotifyPlayerRequested?.Invoke(_spotify.PlayerPageUrl);
            string? readyId = await _spotify.WaitForTabletDeviceReadyAsync(TimeSpan.FromSeconds(28), ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(readyId))
            {
                return new Dictionary<string, object?>
                {
                    ["ok"] = false,
                    ["error"] = "Le lecteur Spotify sur la tablette n'a pas pu s'initialiser à temps (vérifie la connexion Spotify Premium).",
                };
            }
            res = await _spotify.PlayUriAsync(uri, device, shuffle, displayTitle, ct, showUriHint).ConfigureAwait(false);
            // Spotify Connect met parfois ~500 ms à enregistrer le nouveau deviceId côté cloud après l'événement SDK `ready`
            if (res.NeedsTabletPlayer || !res.Ok)
            {
                try { await Task.Delay(900, ct).ConfigureAwait(false); } catch { }
                if (!string.IsNullOrWhiteSpace(readyId) && string.IsNullOrWhiteSpace(_spotify.TabletDeviceId))
                {
                    _spotify.NotifyTabletPlayerReady(readyId);
                }
                res = await _spotify.PlayUriAsync(uri, device, shuffle, displayTitle, ct, showUriHint).ConfigureAwait(false);
            }
        }

        if (!res.Ok)
        {
            return new Dictionary<string, object?>
            {
                ["ok"] = false,
                ["error"] = res.Message,
            };
        }

        return Ok(new Dictionary<string, object?>
        {
            ["message"] = res.Message,
            ["uri"] = res.PlayUri ?? uri,
            ["device"] = res.DeviceName,
            ["title"] = displayTitle,
        });
    }

    private async Task<Dictionary<string, object?>> HandleSpotifyControlAsync(JsonElement paramsEl, CancellationToken ct)
    {
        if (!_spotify.IsConnected)
        {
            return new Dictionary<string, object?> { ["ok"] = false, ["error"] = "Spotify n'est pas connecté." };
        }

        string action = (ReadString(paramsEl, "action") ?? "now_playing").Trim().ToLowerInvariant();
        if (action == "now_playing")
        {
            MuseSpotifyNowPlaying? np = await _spotify.GetNowPlayingAsync(ct).ConfigureAwait(false);
            if (np is null || string.IsNullOrWhiteSpace(np.Title))
            {
                return Ok(new Dictionary<string, object?>
                {
                    ["playing"] = false,
                    ["message"] = "Rien ne joue sur Spotify en ce moment.",
                });
            }
            return Ok(new Dictionary<string, object?>
            {
                ["playing"] = np.IsPlaying,
                ["title"] = np.Title,
                ["subtitle"] = np.Subtitle,
                ["device"] = np.DeviceName,
                ["uri"] = np.Uri,
                ["message"] = $"{(np.IsPlaying ? "En lecture" : "En pause")} : « {np.Title} » ({np.Subtitle}) sur {np.DeviceName}.",
            });
        }

        int? vol = ReadInt(paramsEl, "volume");
        MuseSpotifyActionResult res = await _spotify.ControlPlaybackAsync(action, vol, ct).ConfigureAwait(false);
        if (res.Ok)
        {
            SpotifyPlaybackControlled?.Invoke(action);
            if (action is "resume" or "play" && _spotifyStoryModeActive)
            {
                SpotifyStoryTimerChanged?.Invoke(true);
            }
            else if (action == "pause")
            {
                SpotifyStoryTimerChanged?.Invoke(false);
            }
        }
        return res.Ok
            ? Ok(new Dictionary<string, object?> { ["message"] = res.Message })
            : new Dictionary<string, object?> { ["ok"] = false, ["error"] = res.Message };
    }

    private async Task<Dictionary<string, object?>> HandleSpotifyAddFavoritePlaylistAsync(JsonElement paramsEl, CancellationToken ct)
    {
        string? url = ReadString(paramsEl, "url") ?? ReadString(paramsEl, "uri");
        string? query = ReadString(paramsEl, "query");
        string? name = ReadString(paramsEl, "name") ?? ReadString(paramsEl, "label");

        var (ok, msg, pl) = await _spotify.AddFavoritePlaylistAsync(url, query, name, ct).ConfigureAwait(false);
        if (!ok)
        {
            return new Dictionary<string, object?> { ["ok"] = false, ["error"] = msg };
        }
        return Ok(new Dictionary<string, object?>
        {
            ["message"] = msg,
            ["uri"] = pl?.Uri,
            ["name"] = pl?.Name,
            ["count"] = _spotify.GetFavoritePlaylists().Count,
        });
    }

    private Dictionary<string, object?> HandleSpotifyListFavoritePlaylists()
    {
        IReadOnlyList<MuseSpotifyFavoritePlaylist> list = _spotify.GetFavoritePlaylists();
        return Ok(new Dictionary<string, object?>
        {
            ["count"] = list.Count,
            ["playlists"] = list.Select(p => new Dictionary<string, object?>
            {
                ["uri"] = p.Uri,
                ["name"] = p.Name,
            }).ToList(),
            ["message"] = list.Count == 0
                ? "Aucune playlist favorite Spotify enregistrée."
                : $"Playlists favorites : {string.Join(", ", list.Select(p => p.Name))}.",
        });
    }

    private Dictionary<string, object?> HandleSpotifyRemoveFavoritePlaylist(JsonElement paramsEl)
    {
        string? target = ReadString(paramsEl, "uri") ?? ReadString(paramsEl, "url") ?? ReadString(paramsEl, "name");
        var (removed, msg) = _spotify.RemoveFavoritePlaylist(target ?? "");
        if (!removed)
        {
            return new Dictionary<string, object?> { ["ok"] = false, ["error"] = msg };
        }
        return Ok(new Dictionary<string, object?>
        {
            ["message"] = msg,
            ["count"] = _spotify.GetFavoritePlaylists().Count,
        });
    }

    internal static byte[]? TryDecodeBase64Image(string raw) => TryDecodeBase64Bytes(raw, MaxImageBytes);

    internal static byte[]? TryDecodeBase64Bytes(string raw, int maxBytes)
    {
        try
        {
            string s = raw.Trim();
            int comma = s.IndexOf(',');
            if (s.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && comma >= 0)
            {
                s = s[(comma + 1)..];
            }
            byte[] decoded = Convert.FromBase64String(s);
            return decoded.Length > 0 && decoded.Length <= maxBytes ? decoded : null;
        }
        catch
        {
            return null;
        }
    }

    private static double? ReadDouble(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out JsonElement el))
        {
            return null;
        }
        if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out double d) && double.IsFinite(d)) return d;
        if (el.ValueKind == JsonValueKind.String
            && double.TryParse(el.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double ds)
            && double.IsFinite(ds))
        {
            return ds;
        }
        return null;
    }

    private async Task<Dictionary<string, object?>> HandleUiShowHtmlAsync(JsonElement paramsEl, CancellationToken ct)
    {
        string? html = ReadString(paramsEl, "html");
        if (string.IsNullOrWhiteSpace(html))
        {
            return new Dictionary<string, object?> { ["ok"] = false, ["error"] = "missing required parameter: html" };
        }
        if (Encoding.UTF8.GetByteCount(html) > MaxAppHtmlBytes)
        {
            return new Dictionary<string, object?> { ["ok"] = false, ["error"] = $"html exceeds {MaxAppHtmlBytes} bytes limit" };
        }

        string title = ReadString(paramsEl, "title") ?? "Mini-app Patate";
        string? saveAs = ReadString(paramsEl, "save_as");
        string? savedSlug = null;
        if (!string.IsNullOrWhiteSpace(saveAs))
        {
            savedSlug = SaveAppFile(saveAs, html);
        }

        WebAppRequested?.Invoke(new MuseWebAppRequest(title, html));
        var payload = new Dictionary<string, object?>
        {
            ["message"] = $"Mini-app « {title} » affichée en plein écran sur la tablette.",
            ["title"] = title,
            ["saved_as"] = savedSlug,
        };
        await AppendInitialWebDiagnosticsAsync(payload, settleMs: 1200, ct).ConfigureAwait(false);
        return Ok(payload);
    }

    private async Task<Dictionary<string, object?>> HandleUiOpenUrlAsync(JsonElement paramsEl, CancellationToken ct)
    {
        string? rawUrl = ReadString(paramsEl, "url");
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            return new Dictionary<string, object?> { ["ok"] = false, ["error"] = "missing required parameter: url" };
        }

        UrlSafetyVerdict verdict = await _urlFilter.ValidateNavigationUrlAsync(rawUrl, ct).ConfigureAwait(false);
        if (!verdict.Allowed || string.IsNullOrWhiteSpace(verdict.NormalizedUrl))
        {
            return new Dictionary<string, object?>
            {
                ["ok"] = false,
                ["error"] = $"URL refusée par le filtre child-safe : {verdict.Reason}",
                ["blocked"] = true,
            };
        }

        string title = ReadString(paramsEl, "title") ?? verdict.Host ?? "Site Web";
        WebUrlRequested?.Invoke(new MuseWebUrlRequest(verdict.NormalizedUrl, title));

        var payload = new Dictionary<string, object?>
        {
            ["message"] = $"Site « {title} » ouvert en plein écran sur la tablette (navigation encadrée sur {verdict.Host}).",
            ["title"] = title,
            ["url"] = verdict.NormalizedUrl,
            ["host"] = verdict.Host,
        };
        await AppendInitialWebDiagnosticsAsync(payload, settleMs: 1400, ct).ConfigureAwait(false);
        return Ok(payload);
    }

    private async Task<Dictionary<string, object?>> HandleUiGetLogsAsync(JsonElement paramsEl, CancellationToken ct)
    {
        bool clear = ReadBool(paramsEl, "clear") ?? false;
        MuseWebDiagnostics? diag = WebDiagnosticsProvider is not null
            ? await WebDiagnosticsProvider(clear, ct).ConfigureAwait(false)
            : null;
        if (diag is null)
        {
            return Ok(new Dictionary<string, object?>
            {
                ["open"] = false,
                ["error_count"] = 0,
                ["logs"] = Array.Empty<object>(),
                ["blocked_urls"] = Array.Empty<string>(),
            });
        }

        return Ok(FormatWebDiagnostics(diag, includeAllLogs: true));
    }

    private async Task AppendInitialWebDiagnosticsAsync(Dictionary<string, object?> payload, int settleMs, CancellationToken ct)
    {
        if (WebInitialDiagnosticsWaiter is null) return;
        try
        {
            MuseWebDiagnostics? diag = await WebInitialDiagnosticsWaiter(settleMs, ct).ConfigureAwait(false);
            if (diag is null) return;
            payload["error_count"] = diag.ErrorCount;
            if (diag.DomSummary is not null) payload["dom_summary"] = diag.DomSummary;
            if (diag.BlockedUrls.Count > 0) payload["blocked_urls"] = diag.BlockedUrls;
            var errors = diag.Logs
                .Where(l => string.Equals(l.Level, "error", StringComparison.OrdinalIgnoreCase))
                .TakeLast(15)
                .Select(l => new Dictionary<string, object?>
                {
                    ["time"] = l.Time,
                    ["level"] = l.Level,
                    ["source"] = l.Source,
                    ["message"] = l.Message,
                })
                .ToList();
            if (errors.Count > 0)
            {
                payload["errors"] = errors;
                payload["hint"] = "Des erreurs JS/ressources ont été détectées au démarrage. Corrige-les et relance ui.show_html si nécessaire.";
            }
        }
        catch
        {
        }
    }

    private static Dictionary<string, object?> FormatWebDiagnostics(MuseWebDiagnostics diag, bool includeAllLogs)
    {
        var logs = (includeAllLogs ? diag.Logs : diag.Logs.Where(l => l.Level == "error"))
            .TakeLast(40)
            .Select(l => new Dictionary<string, object?>
            {
                ["time"] = l.Time,
                ["level"] = l.Level,
                ["source"] = l.Source,
                ["message"] = l.Message,
            })
            .ToList();

        return new Dictionary<string, object?>
        {
            ["open"] = diag.Open,
            ["mode"] = diag.Mode,
            ["title"] = diag.Title,
            ["url"] = diag.Url,
            ["error_count"] = diag.ErrorCount,
            ["logs"] = logs,
            ["blocked_urls"] = diag.BlockedUrls,
            ["dom_summary"] = diag.DomSummary,
        };
    }

    private Dictionary<string, object?> HandleUiSaveApp(JsonElement paramsEl)
    {
        string? name = ReadString(paramsEl, "name");
        string? html = ReadString(paramsEl, "html");
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(html))
        {
            return new Dictionary<string, object?> { ["ok"] = false, ["error"] = "missing required parameters: name and html" };
        }
        if (Encoding.UTF8.GetByteCount(html) > MaxAppHtmlBytes)
        {
            return new Dictionary<string, object?> { ["ok"] = false, ["error"] = $"html exceeds {MaxAppHtmlBytes} bytes limit" };
        }

        string slug = SaveAppFile(name, html);
        return Ok(new Dictionary<string, object?>
        {
            ["message"] = $"Mini-app « {slug} » sauvegardée sur la tablette.",
            ["name"] = slug,
        });
    }

    private async Task<Dictionary<string, object?>> HandleUiOpenAppAsync(JsonElement paramsEl, CancellationToken ct)
    {
        string? name = ReadString(paramsEl, "name");
        if (string.IsNullOrWhiteSpace(name))
        {
            return new Dictionary<string, object?> { ["ok"] = false, ["error"] = "missing required parameter: name" };
        }

        string slug = SanitizeAppSlug(name);
        string path = Path.Combine(_appsDir, slug + ".html");
        string? html = null;
        if (File.Exists(path))
        {
            html = File.ReadAllText(path, Encoding.UTF8);
        }
        else
        {
            // Repli : tente de charger un Muse Space natif depuis /fs/raw/workspace/ts-spaces/{slug}/index.html
            byte[]? remote = await _imageFetcher($"/fs/raw/workspace/ts-spaces/{slug}/index.html", ct).ConfigureAwait(false);
            if (remote is { Length: > 0 and <= MaxAppHtmlBytes })
            {
                html = Encoding.UTF8.GetString(remote);
                SaveAppFile(slug, html);
            }
        }

        if (string.IsNullOrWhiteSpace(html))
        {
            return new Dictionary<string, object?>
            {
                ["ok"] = false,
                ["error"] = $"saved app not found: {slug}",
            };
        }

        string title = ReadString(paramsEl, "title") ?? slug.Replace('-', ' ');
        WebAppRequested?.Invoke(new MuseWebAppRequest(title, html));
        var payload = new Dictionary<string, object?>
        {
            ["message"] = $"Mini-app « {title} » ouverte sur la tablette.",
            ["name"] = slug,
        };
        await AppendInitialWebDiagnosticsAsync(payload, settleMs: 1200, ct).ConfigureAwait(false);
        return Ok(payload);
    }

    private Dictionary<string, object?> HandleUiListApps()
    {
        var names = new List<string>();
        if (Directory.Exists(_appsDir))
        {
            foreach (string file in Directory.GetFiles(_appsDir, "*.html").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                names.Add(Path.GetFileNameWithoutExtension(file));
            }
        }
        return Ok(new Dictionary<string, object?>
        {
            ["apps"] = names,
            ["count"] = names.Count,
        });
    }

    private string SaveAppFile(string rawName, string html)
    {
        Directory.CreateDirectory(_appsDir);
        string slug = SanitizeAppSlug(rawName);
        string path = Path.Combine(_appsDir, slug + ".html");
        File.WriteAllText(path, html, new UTF8Encoding(false));
        return slug;
    }

    internal static string SanitizeAppSlug(string rawName)
    {
        string normalized = rawName.Trim().ToLowerInvariant().Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(normalized.Length);
        foreach (char c in normalized)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
            if ((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9'))
            {
                sb.Append(c);
            }
            else if (c is ' ' or '-' or '_')
            {
                if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
            }
        }
        string slug = Regex.Replace(sb.ToString(), "-+", "-").Trim('-');
        if (slug.Length == 0) slug = "app";
        if (slug.Length > 48) slug = slug[..48].TrimEnd('-');
        return slug;
    }

    private Dictionary<string, object?> HandleUnoNewGame(JsonElement paramsEl)
    {
        int? players = ReadInt(paramsEl, "players");
        int? validPlayers = players is >= 2 ? players : null;

        UnoTableState table;
        int playerCount;
        int handCount;
        lock (_unoLock)
        {
            DateTime ts = _now();
            IReadOnlyList<UnoCard> hand = _uno.NewGame(_rng, validPlayers);
            table = _unoSession.RecordNewGame(hand.Count, ts);
            playerCount = _uno.PlayerCount;
            handCount = hand.Count;
        }

        UnoTableChanged?.Invoke(table);

        string message = validPlayers is { } p
            ? $"Super, c'est parti pour un Uno à {p} joueurs ! J'ai mes {handCount} cartes secrètes affichées à l'écran. Qui commence ?"
            : $"Super, c'est parti pour le Uno ! J'ai mes {handCount} cartes secrètes affichées à l'écran. On est combien de joueurs avec moi, et qui commence ?";

        return Ok(new Dictionary<string, object?>
        {
            ["message"] = message,
            ["players"] = playerCount,
            ["hand_count"] = handCount,
            ["next_step"] = "Au prochain tour (y compris si tu commences), appelle OBLIGATOIREMENT uno.play_turn(...) pour jouer et mettre à jour la pile et les cartes à l'écran.",
        });
    }

    private Dictionary<string, object?> HandleUnoSetPlayers(JsonElement paramsEl)
    {
        int? players = ReadInt(paramsEl, "players");
        if (players is null or < 2)
        {
            return Ok(new Dictionary<string, object?>
            {
                ["message"] = "Dis-moi combien de joueurs on est en me comptant, par exemple 2 ou 3 !",
            });
        }

        int finalCount;
        bool hasTop;
        lock (_unoLock)
        {
            _uno.SetPlayerCount(players.Value);
            finalCount = _uno.PlayerCount;
            hasTop = _unoSession.EffectiveTop is not null;
        }

        string msg = hasTop
            ? $"Compris, on joue à {finalCount} joueurs !"
            : $"Compris, on joue à {finalCount} joueurs ! Qui commence ?";

        return Ok(new Dictionary<string, object?>
        {
            ["message"] = msg,
            ["players"] = finalCount,
        });
    }

    private Dictionary<string, object?> HandleUnoPlayTurn(JsonElement paramsEl)
    {
        string? topText = ReadString(paramsEl, "top");
        string? colorText = ReadString(paramsEl, "color");
        int stack = ReadInt(paramsEl, "stack") ?? 0;
        int? players = ReadInt(paramsEl, "players");

        UnoCard? top = null;
        UnoColor? color = null;
        if (!string.IsNullOrWhiteSpace(topText))
        {
            if (!UnoCard.TryParseTopWithColor(topText, out UnoCard parsed, out UnoColor? implicitColor))
            {
                return Ok(new Dictionary<string, object?>
                {
                    ["message"] = $"Pardon, je n'ai pas bien compris quelle carte est sur la pile (« {topText} »). Tu peux me la redire ?",
                    ["needs_input"] = true,
                });
            }
            top = parsed;
            color = implicitColor;
        }
        if (!string.IsNullOrWhiteSpace(colorText)
            && UnoCard.TryParseColor(colorText, out UnoColor parsedColor)
            && parsedColor != UnoColor.Wild)
        {
            color = parsedColor;
        }

        UnoAutoTurnResult turn;
        UnoTableState table;
        int playerCount;
        lock (_unoLock)
        {
            DateTime ts = _now();
            if (!_uno.Started)
            {
                IReadOnlyList<UnoCard> hand = _uno.NewGame(_rng, players is >= 2 ? players : null);
                _unoSession.RecordNewGame(hand.Count, ts);
            }
            else if (players is >= 2)
            {
                _uno.SetPlayerCount(players.Value);
            }

            if (top is null && _unoSession.EffectiveTop is not null)
            {
                top = _unoSession.EffectiveTop;
                color ??= _unoSession.EffectiveColor;
            }

            turn = _uno.PlayAutoTurn(top, color, stack, _rng);
            table = _unoSession.RecordAutoTurn(turn, ts);
            playerCount = _uno.PlayerCount;
        }

        UnoTableChanged?.Invoke(table);
        if (!turn.NeedsInput)
        {
            UnoTurnCompleted?.Invoke();
            if (turn.Won)
            {
                EmotionSuggested?.Invoke("happy");
            }
        }

        return Ok(new Dictionary<string, object?>
        {
            ["message"] = turn.SpokenLine,
            ["hand_count"] = turn.HandCount,
            ["players"] = playerCount,
            ["won"] = turn.Won,
            ["needs_input"] = turn.NeedsInput,
        });
    }

    private Dictionary<string, object?> HandleUnoUndoTurn(JsonElement paramsEl)
    {
        int? players = ReadInt(paramsEl, "players");
        bool retry = ReadBool(paramsEl, "retry") ?? false;
        string? topText = ReadString(paramsEl, "top");
        string? colorText = ReadString(paramsEl, "color");

        UnoTableState? tableToPublish = null;
        string message;
        int handCount;
        int playerCount;
        bool won = false;
        bool replayedTurn = false;

        lock (_unoLock)
        {
            DateTime ts = _now();
            if (players is >= 2)
            {
                _uno.SetPlayerCount(players.Value);
            }

            UnoTurnSnapshot? snap = _uno.UndoLastTurn();
            if (snap is null)
            {
                playerCount = _uno.PlayerCount;
                handCount = _uno.Hand.Count;
                message = players is >= 2
                    ? $"Compris, je note qu'on est {playerCount} joueurs ! Par contre je n'ai pas de coup précédent à annuler."
                    : "Je n'ai pas de dernier coup à annuler.";
                return Ok(new Dictionary<string, object?>
                {
                    ["message"] = message,
                    ["players"] = playerCount,
                    ["hand_count"] = handCount,
                });
            }

            tableToPublish = _unoSession.RestorePreviousTurn(_uno.Hand.Count, ts);
            playerCount = _uno.PlayerCount;
            handCount = _uno.Hand.Count;

            if (retry)
            {
                UnoCard? top = snap.InputTop;
                UnoColor? color = snap.InputColor;
                int stack = snap.InputStack;

                if (!string.IsNullOrWhiteSpace(topText))
                {
                    if (!UnoCard.TryParseTopWithColor(topText, out UnoCard parsed, out UnoColor? implicitColor))
                    {
                        UnoTableChanged?.Invoke(tableToPublish);
                        return Ok(new Dictionary<string, object?>
                        {
                            ["message"] = "J'ai annulé mon dernier coup, mais je n'ai pas compris la carte sur la pile. Tu peux me la redire ?",
                            ["players"] = playerCount,
                            ["hand_count"] = handCount,
                            ["needs_input"] = true,
                        });
                    }
                    top = parsed;
                    color = implicitColor;
                    stack = 0;
                }
                if (!string.IsNullOrWhiteSpace(colorText)
                    && UnoCard.TryParseColor(colorText, out UnoColor parsedColor)
                    && parsedColor != UnoColor.Wild)
                {
                    color = parsedColor;
                }

                UnoAutoTurnResult turn = _uno.PlayAutoTurn(top, color, stack, _rng);
                tableToPublish = _unoSession.RecordAutoTurn(turn, ts);
                handCount = turn.HandCount;
                won = turn.Won;
                replayedTurn = !turn.NeedsInput;
                message = $"Oups pardon, je corrige ! {turn.SpokenLine}";
            }
            else
            {
                message = $"Oups pardon, j'ai annulé mon dernier coup et repris mes cartes ! Il me reste {handCount} cartes. On fait quoi ?";
            }
        }

        UnoTableChanged?.Invoke(tableToPublish);
        if (replayedTurn)
        {
            UnoTurnCompleted?.Invoke();
        }
        if (won)
        {
            EmotionSuggested?.Invoke("happy");
        }

        return Ok(new Dictionary<string, object?>
        {
            ["message"] = message,
            ["players"] = playerCount,
            ["hand_count"] = handCount,
            ["won"] = won,
        });
    }

    internal static string NormalizeCameraFacing(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "front";
        string s = raw.Trim().ToLowerInvariant();
        if (s is "back" or "rear" or "arrière" or "arriere" or "derrière" or "derriere" or "dos" or "environment")
        {
            return "back";
        }
        return "front";
    }

    /// <summary>Déclencheur photo court et net (double clic mécanique doux, PCM16 mono 24 kHz, 65 ms).</summary>
    internal static byte[] BuildShutterClickPcm24k()
    {
        const int sr = MuseVoiceCall.SampleRate;
        int totalSamples = (int)(sr * 0.065);
        byte[] pcm = new byte[totalSamples * 2];
        int click2Start = (int)(sr * 0.028);
        for (int i = 0; i < totalSamples; i++)
        {
            double sample = 0.0;
            if (i < 260)
            {
                double env = Math.Exp(-i / 55.0);
                double t = (double)i / sr;
                sample += (Math.Sin(2.0 * Math.PI * 1900.0 * t) * 0.6 + Math.Sin(2.0 * Math.PI * 3400.0 * t) * 0.4) * env;
            }
            if (i >= click2Start && i < click2Start + 340)
            {
                int j = i - click2Start;
                double env = Math.Exp(-j / 75.0);
                double t = (double)j / sr;
                sample += (Math.Sin(2.0 * Math.PI * 1400.0 * t) * 0.65 + Math.Sin(2.0 * Math.PI * 2600.0 * t) * 0.35) * env * 0.85;
            }
            short v = (short)Math.Clamp((int)Math.Round(sample * 9500.0), -32768, 32767);
            pcm[i * 2] = (byte)(v & 0xFF);
            pcm[i * 2 + 1] = (byte)((v >> 8) & 0xFF);
        }
        return pcm;
    }

    private static async Task<MuseCameraCaptureResult> DefaultCaptureCameraAsync(string facing, CancellationToken ct)
    {
        CameraFacing camFacing = string.Equals(facing, "back", StringComparison.OrdinalIgnoreCase)
            ? CameraFacing.Back
            : CameraFacing.Front;
        string facingName = camFacing == CameraFacing.Back ? "back" : "front";

        MuseCameraCaptureResult? highRes = await TryCaptureMaxResolutionJpegAsync(camFacing, ct).ConfigureAwait(false);
        if (highRes is { JpegBytes.Length: > 0 })
        {
            return highRes;
        }

        // Repli sur CameraCapture en pleine résolution/haute qualité (sans upscale)
        TabletApp.Vision.CapturedPhoto photo = await CameraCapture.CaptureJpegWithInfoAsync(
            facing: camFacing,
            maxDimension: 2592,
            quality: 95,
            preferredName: null,
            ct: ct).ConfigureAwait(false);
        return new MuseCameraCaptureResult(photo.Jpeg, facingName, photo.DeviceName);
    }

    /// <summary>
    /// Ouvre la caméra dans sa plus haute résolution couleur native disponible (ex. 1280×960 avant / 2592×1944 arrière
    /// sur Dell Venue 8 Pro au lieu du 640×480 par défaut) et encode en JPEG haute qualité (95 %, plafonné à 1,4 Mo).
    /// </summary>
    private static async Task<MuseCameraCaptureResult?> TryCaptureMaxResolutionJpegAsync(CameraFacing facing, CancellationToken ct)
    {
        await HighResCameraGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            IReadOnlyList<CameraDeviceInfo> devices = await CameraCapture.ListCamerasAsync(ct).ConfigureAwait(false);
            string? preferred = CameraCapture.ResolvePreferredName(facing);
            CameraDeviceInfo? selected = CameraCapture.SelectDevice(devices, facing, preferred);
            if (selected is null) return null;

            using var capture = new MediaCapture();
            var settings = new MediaCaptureInitializationSettings
            {
                VideoDeviceId = selected.Id,
                StreamingCaptureMode = StreamingCaptureMode.Video,
                MemoryPreference = MediaCaptureMemoryPreference.Cpu,
            };
            await capture.InitializeAsync(settings).AsTask(ct).ConfigureAwait(false);
            try { capture.VideoDeviceController?.Exposure?.TrySetAuto(true); } catch { }
            try { capture.VideoDeviceController?.WhiteBalance?.TrySetAuto(true); } catch { }

            MediaFrameSource? source = capture.FrameSources.Values
                .FirstOrDefault(s => s.Info.SourceKind == MediaFrameSourceKind.Color);
            if (source is null) return null;

            // Sélectionne la meilleure résolution couleur supportée (<= 2592×1944, >= 5 fps si disponible)
            MediaFrameFormat? bestFormat = source.SupportedFormats
                .Where(f => f.VideoFormat is not null && f.VideoFormat.Width > 0 && f.VideoFormat.Height > 0
                    && f.VideoFormat.Width <= 2592 && f.VideoFormat.Height <= 1944)
                .OrderByDescending(f =>
                {
                    double fps = f.FrameRate is { Denominator: > 0 } ? (double)f.FrameRate.Numerator / f.FrameRate.Denominator : 0.0;
                    return fps >= 5.0 ? 1 : 0;
                })
                .ThenByDescending(f => (long)f.VideoFormat.Width * f.VideoFormat.Height)
                .ThenByDescending(f => f.FrameRate is { Denominator: > 0 } ? (double)f.FrameRate.Numerator / f.FrameRate.Denominator : 0.0)
                .FirstOrDefault();

            if (bestFormat is not null)
            {
                try { await source.SetFormatAsync(bestFormat).AsTask(ct).ConfigureAwait(false); } catch { }
            }

            using MediaFrameReader reader = await capture.CreateFrameReaderAsync(source, MediaEncodingSubtypes.Bgra8)
                .AsTask(ct).ConfigureAwait(false);

            var tcs = new TaskCompletionSource<(byte[] Pixels, int W, int H, double Luma)>(TaskCreationOptions.RunContinuationsAsynchronously);
            DateTime started = DateTime.UtcNow;
            int framesSeen = 0;
            (byte[] Pixels, int W, int H, double Luma)? lastFrame = null;

            reader.FrameArrived += (sender, _) =>
            {
                if (tcs.Task.IsCompleted) return;
                using MediaFrameReference? frame = sender.TryAcquireLatestFrame();
                using SoftwareBitmap? sb = frame?.VideoMediaFrame?.SoftwareBitmap;
                if (sb is null) return;

                framesSeen++;
                using SoftwareBitmap bgra = sb.BitmapPixelFormat == BitmapPixelFormat.Bgra8
                    ? sb
                    : SoftwareBitmap.Convert(sb, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);

                int w = bgra.PixelWidth;
                int h = bgra.PixelHeight;
                byte[] pixels = new byte[w * h * 4];
                bgra.CopyToBuffer(System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsBuffer(pixels));
                double avgLuma = CameraCapture.MeasureAverageLuma(pixels);
                var raw = (pixels, w, h, avgLuma);
                lastFrame = raw;

                bool warmedUp = framesSeen >= 12 && (DateTime.UtcNow - started).TotalMilliseconds >= 1000;
                if (warmedUp && avgLuma >= 15.0)
                {
                    tcs.TrySetResult(raw);
                }
                else if (framesSeen >= 40 || (framesSeen >= 16 && (DateTime.UtcNow - started).TotalMilliseconds >= 2200))
                {
                    tcs.TrySetResult(raw);
                }
            };

            MediaFrameReaderStartStatus status = await reader.StartAsync().AsTask(ct).ConfigureAwait(false);
            if (status != MediaFrameReaderStartStatus.Success) return null;

            (byte[] Pixels, int W, int H, double Luma)? chosen = null;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(3.5));
                using var reg = timeout.Token.Register(() =>
                {
                    if (lastFrame is { } lf) tcs.TrySetResult(lf);
                    else tcs.TrySetCanceled(timeout.Token);
                });
                chosen = await tcs.Task.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                chosen = lastFrame;
            }
            finally
            {
                try { await reader.StopAsync().AsTask(CancellationToken.None).ConfigureAwait(false); } catch { }
            }

            if (chosen is not { } c) return null;

            CameraCapture.ApplyAutoGammaIfDark(c.Pixels, c.Luma);
            var info = new SKImageInfo(c.W, c.H, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var bitmap = new SKBitmap(info);
            Marshal.Copy(c.Pixels, 0, bitmap.GetPixels(), c.Pixels.Length);

            byte[]? jpeg = EncodeBitmapUnderBudget(bitmap, MaxCameraJpegBytes);
            if (jpeg is not { Length: > 0 }) return null;
            return new MuseCameraCaptureResult(jpeg, facing == CameraFacing.Back ? "back" : "front", selected.Name);
        }
        catch
        {
            return null;
        }
        finally
        {
            HighResCameraGate.Release();
        }
    }

    /// <summary>
    /// Encode un bitmap en JPEG dans la plus haute qualité possible sous <paramref name="maxBytes"/>
    /// (ex. 150 Ko pour tenir sous la limite 256 Ko du flux `/api/gadget/control` en base64),
    /// en abaissant d'abord la qualité (92 → 50) puis la résolution seulement si nécessaire (caméra 5 MP).
    /// </summary>
    internal static byte[]? EncodeBitmapUnderBudget(SKBitmap source, int maxBytes = MaxCameraJpegBytes)
    {
        if (source is null || source.Width <= 0 || source.Height <= 0) return null;
        byte[]? last = null;
        foreach (int q in new[] { 92, 86, 80, 72, 64, 55, 45 })
        {
            using SKData? data = source.Encode(SKEncodedImageFormat.Jpeg, q);
            if (data is null) continue;
            last = data.ToArray();
            if (last.Length <= maxBytes) return last;
        }

        // Si un capteur haute définition (ex. 5 MP) ou une scène très bruitée dépasse encore 150 Ko, réduit progressivement la taille
        foreach (int maxDim in new[] { 1280, 1024, 800, 640 })
        {
            int longest = Math.Max(source.Width, source.Height);
            if (longest <= maxDim) continue;
            float scale = (float)maxDim / longest;
            int nw = Math.Max(1, (int)Math.Round(source.Width * scale));
            int nh = Math.Max(1, (int)Math.Round(source.Height * scale));
            using SKBitmap? resized = source.Resize(new SKImageInfo(nw, nh, source.ColorType, source.AlphaType), SKSamplingOptions.Default);
            if (resized is null) continue;
            foreach (int q in new[] { 86, 76, 65, 52, 38, 25 })
            {
                using SKData? data = resized.Encode(SKEncodedImageFormat.Jpeg, q);
                if (data is null) continue;
                last = data.ToArray();
                if (last.Length <= maxBytes) return last;
            }
        }
        return last;
    }

    internal static byte[] FitJpegToControlBudget(byte[] jpegBytes, int maxBytes = MaxCameraJpegBytes)
    {
        if (jpegBytes is not { Length: > 0 } || jpegBytes.Length <= maxBytes) return jpegBytes;
        try
        {
            using SKBitmap? bmp = SKBitmap.Decode(jpegBytes);
            if (bmp is not null && EncodeBitmapUnderBudget(bmp, maxBytes) is { Length: > 0 } fitted)
            {
                return fitted;
            }
        }
        catch
        {
        }
        return jpegBytes;
    }

    /// <summary>
    /// Garantit qu'un JPEG destiné à `camera.capture` dépasse <paramref name="minBytes"/> en insérant
    /// un segment commentaire JPEG standard (`COM 0xFF 0xFE`) juste avant le marqueur de fin `0xFF 0xD9`.
    /// 100 % conforme ISO JPEG (zéro pixel modifié), afin que Meta Muse sauve toujours le résultat
    /// dans un fichier `device.invoke-*.json` neuf au lieu de le tronquer inline.
    /// </summary>
    internal static byte[] EnsureMinimumJpegBytesForMuseSpillover(byte[] jpegBytes, int minBytes = MinMuseSpilloverJpegBytes)
    {
        if (jpegBytes is not { Length: >= 4 } || jpegBytes.Length >= minBytes)
        {
            return jpegBytes;
        }
        // Vérifie la signature SOI (FF D8) et EOI (FF D9)
        if (jpegBytes[0] != 0xFF || jpegBytes[1] != 0xD8
            || jpegBytes[^2] != 0xFF || jpegBytes[^1] != 0xD9)
        {
            return jpegBytes;
        }

        int need = minBytes - jpegBytes.Length;
        using var ms = new MemoryStream(minBytes + 16);
        ms.Write(jpegBytes, 0, jpegBytes.Length - 2);

        const int maxSegmentPayload = 65000;
        byte[] headerTag = Encoding.ASCII.GetBytes("MuseTablet capture ");
        while (need > 0)
        {
            // Chaque segment COM ajoute 4 octets d'en-tête (FF FE lenHi lenLo) + payloadLen octets
            int payloadLen = Math.Clamp(need - 4, 1, maxSegmentPayload);
            int segLenField = payloadLen + 2; // inclut les 2 octets de longueur
            ms.WriteByte(0xFF);
            ms.WriteByte(0xFE);
            ms.WriteByte((byte)((segLenField >> 8) & 0xFF));
            ms.WriteByte((byte)(segLenField & 0xFF));

            int written = 0;
            if (headerTag.Length <= payloadLen)
            {
                ms.Write(headerTag, 0, headerTag.Length);
                written = headerTag.Length;
            }
            for (int i = written; i < payloadLen; i++)
            {
                ms.WriteByte((byte)' ');
            }
            need -= (payloadLen + 4);
        }

        // Marqueur EOI final
        ms.WriteByte(0xFF);
        ms.WriteByte(0xD9);
        return ms.ToArray();
    }

    public async Task<MuseCameraCaptureResult> CapturePhotoAsync(
        string facing = "front",
        bool showPreview = true,
        CancellationToken ct = default)
    {
        string normalizedFacing = NormalizeCameraFacing(facing);
        MuseCameraCaptureResult captured = await _cameraCapturer(normalizedFacing, ct).ConfigureAwait(false);
        if (captured.JpegBytes is not { Length: > 0 })
        {
            throw new IOException("La caméra n'a retourné aucune image.");
        }

        SoundRequested?.Invoke(new MuseSoundEffectRequest("shutter", BuildShutterClickPcm24k()));
        EmotionSuggested?.Invoke("wink");
        if (showPreview)
        {
            string caption = captured.Facing == "back" ? "Photo (caméra arrière)" : "Photo (caméra avant)";
            ImageRequested?.Invoke(new MuseImageDisplayRequest(captured.JpegBytes, caption, 3.5));
        }
        CameraPhotoCaptured?.Invoke(captured);
        return captured;
    }

    private async Task<Dictionary<string, object?>> HandleCameraCaptureAsync(JsonElement paramsEl, CancellationToken ct)
    {
        string facing = NormalizeCameraFacing(ReadString(paramsEl, "facing") ?? ReadString(paramsEl, "camera"));
        bool showPreview = ReadBool(paramsEl, "show_preview") ?? true;

        MuseCameraCaptureResult captured = await CapturePhotoAsync(facing, showPreview, ct).ConfigureAwait(false);
        byte[] fittedJpeg = FitJpegToControlBudget(captured.JpegBytes, MaxCameraJpegBytes);
        byte[] spillSafeJpeg = EnsureMinimumJpegBytesForMuseSpillover(fittedJpeg);
        string captureId = Guid.NewGuid().ToString("N")[..12];
        string capturedAtUtc = DateTime.UtcNow.ToString("O");
        return Ok(new Dictionary<string, object?>
        {
            ["format"] = "jpeg-base64",
            ["data_base64"] = Convert.ToBase64String(spillSafeJpeg),
            ["facing"] = captured.Facing,
            ["camera"] = captured.DeviceName,
            ["bytes"] = spillSafeJpeg.Length,
            ["raw_bytes"] = captured.JpegBytes.Length,
            ["capture_id"] = captureId,
            ["captured_at_utc"] = capturedAtUtc,
            ["hint"] = "Nouvelle photo capturée (vérifie capture_id/captured_at_utc, ne lis JAMAIS une ancienne photo). La caméra de la tablette est de qualité moyenne : utilise ton outil d'édition/amélioration d'image IA pour produire une version améliorée (plus nette, bien éclairée, fidèle au sujet réel sans inventer de détails). Si la photo montre un DESSIN tenu à la main ou sur feuille : extrais UNIQUEMENT le dessin recadré et redressé (retire complètement les mains, la personne et le décor en fond) et nettoie au mieux les ombres, plis et reflets sur un fond de feuille propre. Affiche ensuite le résultat avec ui.show_image(url=..., keep_open=true) (sauf si un coloriage N&B est demandé).",
        });
    }

    private async Task<Dictionary<string, object?>> HandleHeadGestureAsync(JsonElement paramsEl, CancellationToken ct)
    {
        string? rawName = ReadString(paramsEl, "gesture") ?? ReadString(paramsEl, "name");
        if (!MuseHeadController.TryGetGesture(rawName, out MuseHeadGesture gesture))
        {
            string allowed = string.Join(", ", MuseHeadController.AvailableGestureNames);
            return new Dictionary<string, object?>
            {
                ["ok"] = false,
                ["error"] = $"Geste inconnu '{rawName}'. Gestes disponibles : {allowed}",
            };
        }

        if (!string.IsNullOrWhiteSpace(gesture.Expression))
        {
            EmotionSuggested?.Invoke(gesture.Expression);
        }
        if (!string.IsNullOrWhiteSpace(gesture.Sound))
        {
            string soundAlias = gesture.Sound.ToLowerInvariant() switch
            {
                "reveil" => "wow",
                "baillement" => "snore",
                var other => other,
            };
            if (RobotSounds.Render(soundAlias) is { Length: > 0 } pcm)
            {
                SoundRequested?.Invoke(new MuseSoundEffectRequest(soundAlias, pcm));
            }
        }

        MuseHeadCommandResult headRes = await _head.SendMovesAsync(gesture.MovesJson, ct).ConfigureAwait(false);
        return Ok(new Dictionary<string, object?>
        {
            ["gesture"] = gesture.Name,
            ["expression"] = gesture.Expression,
            ["head_connected"] = headRes.Connected,
            ["target"] = headRes.Target,
            ["detail"] = headRes.ReplyOrReason,
        });
    }

    private async Task<Dictionary<string, object?>> HandleHeadMoveAsync(JsonElement paramsEl, CancellationToken ct)
    {
        double? yaw = ReadDouble(paramsEl, "yaw");
        double? pitch = ReadDouble(paramsEl, "pitch");
        double? roll = ReadDouble(paramsEl, "roll");
        if (yaw is null && pitch is null && roll is null)
        {
            return new Dictionary<string, object?>
            {
                ["ok"] = false,
                ["error"] = "Spécifie au moins un angle parmi yaw, pitch ou roll (en degrés).",
            };
        }

        MuseHeadCommandResult headRes = await _head.SendPoseAsync(yaw, pitch, roll, ct).ConfigureAwait(false);
        return Ok(new Dictionary<string, object?>
        {
            ["yaw"] = yaw,
            ["pitch"] = pitch,
            ["roll"] = roll,
            ["head_connected"] = headRes.Connected,
            ["target"] = headRes.Target,
            ["detail"] = headRes.ReplyOrReason,
        });
    }

    private static Dictionary<string, object?> Ok(Dictionary<string, object?> payload) => new()
    {
        ["ok"] = true,
        ["payload"] = payload,
    };

    private static string? ReadString(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out JsonElement el))
        {
            return null;
        }
        return el.ValueKind == JsonValueKind.String ? el.GetString()?.Trim() : null;
    }

    private static int? ReadInt(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out JsonElement el))
        {
            return null;
        }
        if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out double d) && double.IsFinite(d))
        {
            return (int)Math.Round(d);
        }
        if (el.ValueKind == JsonValueKind.String
            && double.TryParse(el.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double ds)
            && double.IsFinite(ds))
        {
            return (int)Math.Round(ds);
        }
        return null;
    }

    private static bool? ReadBool(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out JsonElement el))
        {
            return null;
        }
        if (el.ValueKind == JsonValueKind.True) return true;
        if (el.ValueKind == JsonValueKind.False) return false;
        if (el.ValueKind == JsonValueKind.String && bool.TryParse(el.GetString(), out bool b)) return b;
        return null;
    }
}
