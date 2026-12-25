using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace MuseTablet.Muse;

internal sealed class MuseSpotifyConfig
{
    [JsonPropertyName("client_id")]
    public string ClientId { get; set; } = "";

    [JsonPropertyName("access_token")]
    public string? AccessToken { get; set; }

    [JsonPropertyName("refresh_token")]
    public string? RefreshToken { get; set; }

    [JsonPropertyName("expires_utc")]
    public DateTime AccessTokenExpiresUtc { get; set; }

    [JsonPropertyName("account_name")]
    public string? AccountName { get; set; }

    [JsonPropertyName("default_playlists")]
    public List<string> DefaultPlaylistUris { get; set; } = new();

    [JsonPropertyName("playlist_names")]
    public Dictionary<string, string> PlaylistNames { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonPropertyName("volume_percent")]
    public int? VolumePercent { get; set; }

    [JsonPropertyName("last_played")]
    public MuseSpotifyLastPlayed? LastPlayed { get; set; }

    [JsonPropertyName("last_music")]
    public MuseSpotifyLastPlayed? LastMusic { get; set; }

    [JsonPropertyName("last_story")]
    public MuseSpotifyLastPlayed? LastStory { get; set; }

    [JsonPropertyName("history")]
    public List<MuseSpotifyLastPlayed> History { get; set; } = new();
}

internal sealed class MuseSpotifyLastPlayed
{
    [JsonPropertyName("uri")]
    public string Uri { get; set; } = "";

    [JsonPropertyName("title")]
    public string? Title { get; set; }

    [JsonPropertyName("subtitle")]
    public string? Subtitle { get; set; }

    [JsonPropertyName("context_uri")]
    public string? ContextUri { get; set; }

    [JsonPropertyName("show_uri")]
    public string? ShowUri { get; set; }

    [JsonPropertyName("image_url")]
    public string? ImageUrl { get; set; }

    [JsonPropertyName("is_story")]
    public bool IsStory { get; set; }

    [JsonPropertyName("position_ms")]
    public int PositionMs { get; set; }

    [JsonPropertyName("duration_ms")]
    public int DurationMs { get; set; }

    [JsonPropertyName("updated_utc")]
    public DateTime UpdatedUtc { get; set; }

    public int GetResumePositionMs()
    {
        if (PositionMs <= 0) return 0;
        if (DurationMs > 0 && PositionMs >= DurationMs - 15_000) return 0;
        return PositionMs;
    }

    public MuseSpotifyLastPlayed Clone() => new()
    {
        Uri = Uri,
        Title = Title,
        Subtitle = Subtitle,
        ContextUri = ContextUri,
        ShowUri = ShowUri,
        ImageUrl = ImageUrl,
        IsStory = IsStory,
        PositionMs = PositionMs,
        DurationMs = DurationMs,
        UpdatedUtc = UpdatedUtc,
    };
}

internal sealed record MuseSpotifyFavoritePlaylist(string Uri, string Name);

internal sealed record MuseSpotifyItem(
    string Uri,
    string Name,
    string Subtitle,
    string Type, // "track" | "playlist" | "episode" | "show" | "album"
    string? ImageUrl = null,
    int DurationMs = 0,
    string? Description = null,
    string? ShowUri = null,
    string? ReleaseDate = null);

internal sealed record MuseSpotifyDevice(
    string Id,
    string Name,
    string Type,
    bool IsActive,
    int VolumePercent);

internal sealed record MuseSpotifyNowPlaying(
    bool IsPlaying,
    string? Title,
    string? Subtitle,
    string? Uri,
    string? DeviceName,
    string? ImageUrl = null);

internal sealed record MuseSpotifyActionResult(
    bool Ok,
    string Message,
    MuseSpotifyItem? Item = null,
    string? DeviceName = null,
    bool NeedsTabletPlayer = false,
    string? PlayUri = null,
    bool Shuffle = false);

/// <summary>
/// Client Spotify 100 % natif .NET 8 (OAuth 2.0 PKCE lecture seule + Web API + serveur HTTP loopback
/// `http://127.0.0.1:8771/` pour le callback OAuth et le lecteur tactile Spotify Web Playback SDK dans WebView2).
/// Aucun scope de modification de playlist n'est jamais demandé (`playlist-modify-*` absent).
/// </summary>
internal sealed class MuseSpotifyClient : IDisposable
{
    public const int LoopbackPort = 8771;
    public const int DefaultVolumePercent = 25;
    public const string RedirectUri = "http://127.0.0.1:8771/callback";
    public const string TabletPlayerName = "Patate (Tablette)";
    public const string DefaultMarket = "CA";

    // Scopes STRICTEMENT lecture seule + contrôle de lecture (jamais playlist-modify-public / private)
    public const string ReadOnlyScopes =
        "streaming user-read-email user-read-private user-read-playback-state user-modify-playback-state user-read-currently-playing playlist-read-private";

    public static readonly string[] DefaultMayssamPlaylists =
    {
        "spotify:playlist:0SotIeLMpGSAIMLwaUsszV",
        "spotify:playlist:1Il3UJgGTrQMzwhce16LT8",
    };

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static readonly Regex OpenSpotifyUrlRegex = new(
        @"open\.spotify\.com/(?:intl-[a-z]{2}/)?(track|playlist|album|episode|show)/([A-Za-z0-9]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SpotifyUriRegex = new(
        @"^spotify:(track|playlist|album|episode|show):([A-Za-z0-9]+)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly object _stateLock = new();
    private readonly object _serverLock = new();
    private readonly string _configPath;
    private readonly HttpClient _http;
    private readonly Random _rng;
    private readonly string _sessionSecret;
    private MuseSpotifyConfig _config;
    private TcpListener? _listener;
    private CancellationTokenSource? _serverCts;
    private TaskCompletionSource<(string? Code, string? State, string? Error)>? _pendingOAuthTcs;
    private string? _tabletDeviceId;
    private TaskCompletionSource<string>? _tabletReadyTcs;
    private readonly Dictionary<int, (List<MuseSpotifyItem> Items, bool HasMore, DateTime CachedUtc)> _cachedStoryPages = new();
    private bool _disposed;
    private volatile int _lastPlayRequestedPositionMs;
    private volatile bool _lastPlayRequestedIsStory;

    public int LastPlayRequestedPositionMs => _lastPlayRequestedPositionMs;
    public bool LastPlayRequestedIsStory => _lastPlayRequestedIsStory;

    public string ConfigPath => _configPath;
    public string ClientId { get { lock (_stateLock) return _config.ClientId; } }
    public string? AccountName { get { lock (_stateLock) return _config.AccountName; } }
    public bool IsConnected { get { lock (_stateLock) return !string.IsNullOrWhiteSpace(_config.ClientId) && !string.IsNullOrWhiteSpace(_config.RefreshToken); } }
    public bool HasClientId { get { lock (_stateLock) return !string.IsNullOrWhiteSpace(_config.ClientId); } }
    public string? TabletDeviceId { get { lock (_stateLock) return _tabletDeviceId; } }
    public IReadOnlyList<string> DefaultPlaylistUris { get { lock (_stateLock) return _config.DefaultPlaylistUris.ToList(); } }
    public int VolumePercent
    {
        get
        {
            lock (_stateLock)
            {
                return Math.Clamp(_config.VolumePercent ?? DefaultVolumePercent, 5, 100);
            }
        }
    }

    public int SetVolumePercent(int percent)
    {
        int clamped = Math.Clamp(percent, 5, 100);
        lock (_stateLock)
        {
            if (_config.VolumePercent != clamped)
            {
                _config.VolumePercent = clamped;
                SaveConfigLocked();
            }
        }
        return clamped;
    }

    public MuseSpotifyLastPlayed? LastPlayed
    {
        get { lock (_stateLock) return _config.LastPlayed?.Clone(); }
    }

    public MuseSpotifyLastPlayed? LastMusic
    {
        get { lock (_stateLock) return _config.LastMusic?.Clone(); }
    }

    public MuseSpotifyLastPlayed? LastStory
    {
        get { lock (_stateLock) return _config.LastStory?.Clone(); }
    }

    public IReadOnlyList<MuseSpotifyLastPlayed> GetHistory()
    {
        lock (_stateLock)
        {
            return _config.History.Select(h => h.Clone()).ToList();
        }
    }

    public void RememberLastPlayed(
        string rawUri,
        string? title = null,
        string? subtitle = null,
        string? contextUri = null,
        string? showUri = null,
        string? imageUrl = null,
        bool? isStoryOverride = null,
        int positionMs = 0,
        int durationMs = 0)
    {
        string? uri = NormalizeSpotifyUri(rawUri);
        if (uri is null) return;

        bool isStory = isStoryOverride
            ?? (uri.StartsWith("spotify:episode:", StringComparison.Ordinal)
                || uri.StartsWith("spotify:show:", StringComparison.Ordinal));
        string? normCtx = !string.IsNullOrWhiteSpace(contextUri) ? NormalizeSpotifyUri(contextUri) : null;
        string? normShow = !string.IsNullOrWhiteSpace(showUri) ? NormalizeSpotifyUri(showUri) : null;
        int safePos = Math.Max(0, positionMs);
        int safeDur = Math.Max(0, durationMs);
        string? cleanTitle = string.IsNullOrWhiteSpace(title) ? null : title.Trim();
        string? cleanSub = string.IsNullOrWhiteSpace(subtitle) ? null : subtitle.Trim();
        string? cleanImg = string.IsNullOrWhiteSpace(imageUrl) ? null : imageUrl.Trim();

        lock (_stateLock)
        {
            MuseSpotifyLastPlayed? prev = _config.LastPlayed;
            bool sameUri = prev is not null && string.Equals(prev.Uri, uri, StringComparison.Ordinal);

            // Conserve les métadonnées existantes si la mise à jour n'en fournit pas (ex: ping de position)
            if (sameUri && prev is not null)
            {
                cleanTitle ??= prev.Title;
                cleanSub ??= prev.Subtitle;
                normCtx ??= prev.ContextUri;
                normShow ??= prev.ShowUri;
                cleanImg ??= prev.ImageUrl;
                if (safeDur <= 0) safeDur = prev.DurationMs;

                bool posUnchanged = Math.Abs(prev.PositionMs - safePos) < 2000;
                bool metaUnchanged = prev.Title == cleanTitle
                    && prev.Subtitle == cleanSub
                    && prev.ContextUri == normCtx
                    && prev.ShowUri == normShow
                    && prev.ImageUrl == cleanImg
                    && prev.DurationMs == safeDur;
                if (posUnchanged && metaUnchanged) return;
            }

            var entry = new MuseSpotifyLastPlayed
            {
                Uri = uri,
                Title = cleanTitle,
                Subtitle = cleanSub,
                ContextUri = normCtx,
                ShowUri = normShow,
                ImageUrl = cleanImg,
                IsStory = isStory,
                PositionMs = safePos,
                DurationMs = safeDur,
                UpdatedUtc = DateTime.UtcNow,
            };

            _config.LastPlayed = entry;
            if (isStory) _config.LastStory = entry.Clone();
            else _config.LastMusic = entry.Clone();
            _config.History ??= new List<MuseSpotifyLastPlayed>();
            int existingIdx = _config.History.FindIndex(h => string.Equals(h.Uri, uri, StringComparison.Ordinal));
            if (existingIdx >= 0)
            {
                MuseSpotifyLastPlayed old = _config.History[existingIdx];
                if (string.IsNullOrWhiteSpace(entry.Title)) entry.Title = old.Title;
                if (string.IsNullOrWhiteSpace(entry.Subtitle)) entry.Subtitle = old.Subtitle;
                if (string.IsNullOrWhiteSpace(entry.ContextUri)) entry.ContextUri = old.ContextUri;
                if (string.IsNullOrWhiteSpace(entry.ShowUri)) entry.ShowUri = old.ShowUri;
                if (string.IsNullOrWhiteSpace(entry.ImageUrl)) entry.ImageUrl = old.ImageUrl;
                if (entry.DurationMs <= 0) entry.DurationMs = old.DurationMs;
                _config.History.RemoveAt(existingIdx);
            }
            _config.History.Insert(0, entry.Clone());
            if (_config.History.Count > 100)
            {
                _config.History.RemoveRange(100, _config.History.Count - 100);
            }
            SaveConfigLocked();
        }
    }

    public IReadOnlyList<MuseSpotifyFavoritePlaylist> GetFavoritePlaylists()
    {
        lock (_stateLock)
        {
            var list = new List<MuseSpotifyFavoritePlaylist>(_config.DefaultPlaylistUris.Count);
            for (int i = 0; i < _config.DefaultPlaylistUris.Count; i++)
            {
                string uri = _config.DefaultPlaylistUris[i];
                string name = _config.PlaylistNames.TryGetValue(uri, out string? cached) && !string.IsNullOrWhiteSpace(cached)
                    ? cached
                    : $"Playlist {i + 1} ({uri.Split(':').Last()})";
                list.Add(new MuseSpotifyFavoritePlaylist(uri, name));
            }
            return list;
        }
    }

    public string PlayerPageUrl => GetPlayerPageUrl(autoResumeLast: false);
    public string GetPlayerPageUrl(bool autoResumeLast, bool singBackground = false)
        => $"http://127.0.0.1:{LoopbackPort}/player?s={_sessionSecret}{(autoResumeLast ? "&auto_resume=1" : "")}{(singBackground ? "&bg=1" : "")}";

    public event Action<string>? LogMessage;

    public MuseSpotifyClient(string? stateDirectory = null, HttpMessageHandler? httpHandler = null, Random? rng = null)
    {
        string dir = string.IsNullOrWhiteSpace(stateDirectory)
            ? MuseCredentialStore.DefaultStateDirectory
            : stateDirectory.Trim();
        Directory.CreateDirectory(dir);
        _configPath = Path.Combine(dir, "spotify.json");
        _http = httpHandler is not null ? new HttpClient(httpHandler) : new HttpClient();
        _http.Timeout = TimeSpan.FromSeconds(15);
        _rng = rng ?? new Random();
        _sessionSecret = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        _config = LoadConfig();
    }

    public static string? NormalizeSpotifyUri(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string s = raw.Trim();
        Match mUri = SpotifyUriRegex.Match(s);
        if (mUri.Success)
        {
            return $"spotify:{mUri.Groups[1].Value.ToLowerInvariant()}:{mUri.Groups[2].Value}";
        }
        Match mUrl = OpenSpotifyUrlRegex.Match(s);
        if (mUrl.Success)
        {
            return $"spotify:{mUrl.Groups[1].Value.ToLowerInvariant()}:{mUrl.Groups[2].Value}";
        }
        return null;
    }

    public void SetClientId(string clientId)
    {
        string clean = (clientId ?? "").Trim();
        lock (_stateLock)
        {
            if (!string.Equals(_config.ClientId, clean, StringComparison.Ordinal))
            {
                _config.ClientId = clean;
                // Si le Client ID change, l'ancien refresh token n'est plus valide pour cette app
                _config.AccessToken = null;
                _config.RefreshToken = null;
                _config.AccountName = null;
                _config.AccessTokenExpiresUtc = DateTime.MinValue;
                SaveConfigLocked();
            }
        }
    }

    public bool AddOrSetDefaultPlaylist(string rawUrlOrUri, string? displayName = null)
    {
        string? norm = NormalizeSpotifyUri(rawUrlOrUri);
        if (norm is null || !norm.StartsWith("spotify:playlist:", StringComparison.Ordinal))
        {
            return false;
        }
        lock (_stateLock)
        {
            _config.DefaultPlaylistUris.RemoveAll(u => string.Equals(u, norm, StringComparison.OrdinalIgnoreCase));
            _config.DefaultPlaylistUris.Insert(0, norm);
            if (!string.IsNullOrWhiteSpace(displayName))
            {
                _config.PlaylistNames[norm] = displayName.Trim();
            }
            if (_config.DefaultPlaylistUris.Count > 16)
            {
                _config.DefaultPlaylistUris.RemoveRange(16, _config.DefaultPlaylistUris.Count - 16);
            }
            SaveConfigLocked();
        }
        return true;
    }

    public async Task<(bool Ok, string Message, MuseSpotifyFavoritePlaylist? Playlist)> AddFavoritePlaylistAsync(
        string? rawUrlOrUri,
        string? query = null,
        string? customName = null,
        CancellationToken ct = default)
    {
        string? normUri = NormalizeSpotifyUri(rawUrlOrUri);
        string? resolvedName = string.IsNullOrWhiteSpace(customName) ? null : customName.Trim();

        if (normUri is null && !string.IsNullOrWhiteSpace(query))
        {
            if (!IsConnected)
            {
                return (false, "Spotify n'est pas connecté : donne l'URL open.spotify.com/playlist/… ou connecte Spotify dans Paramètres.", null);
            }
            List<MuseSpotifyItem> found = await SearchAsync(query.Trim(), "playlist", limit: 6, ct: ct).ConfigureAwait(false);
            if (found.Count == 0)
            {
                return (false, $"Aucune playlist Spotify trouvée pour « {query} ».", null);
            }
            normUri = found[0].Uri;
            resolvedName ??= found[0].Name;
        }

        if (normUri is null || !normUri.StartsWith("spotify:playlist:", StringComparison.Ordinal))
        {
            return (false, "URL ou URI de playlist Spotify attendue (ex. https://open.spotify.com/playlist/…).", null);
        }

        if (string.IsNullOrWhiteSpace(resolvedName) && IsConnected)
        {
            resolvedName = await FetchPlaylistNameAsync(normUri, ct).ConfigureAwait(false);
        }

        AddOrSetDefaultPlaylist(normUri, resolvedName);
        MuseSpotifyFavoritePlaylist saved = GetFavoritePlaylists().First(p => string.Equals(p.Uri, normUri, StringComparison.OrdinalIgnoreCase));
        return (true, $"Playlist « {saved.Name} » ajoutée aux favoris !", saved);
    }

    public (bool Removed, string Message) RemoveFavoritePlaylist(string uriOrName)
    {
        if (string.IsNullOrWhiteSpace(uriOrName))
        {
            return (false, "Précise la playlist à retirer.");
        }
        string? normUri = NormalizeSpotifyUri(uriOrName);
        string normName = NormalizeText(uriOrName);

        lock (_stateLock)
        {
            string? targetUri = null;
            if (normUri is not null)
            {
                targetUri = _config.DefaultPlaylistUris.FirstOrDefault(u => string.Equals(u, normUri, StringComparison.OrdinalIgnoreCase));
            }
            if (targetUri is null)
            {
                foreach (string u in _config.DefaultPlaylistUris)
                {
                    if (_config.PlaylistNames.TryGetValue(u, out string? n) && NormalizeText(n).Contains(normName, StringComparison.Ordinal))
                    {
                        targetUri = u;
                        break;
                    }
                    if (u.Contains(uriOrName.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        targetUri = u;
                        break;
                    }
                }
            }
            if (targetUri is null)
            {
                return (false, $"Playlist favorite « {uriOrName} » introuvable.");
            }
            string removedName = _config.PlaylistNames.TryGetValue(targetUri, out string? rn) && !string.IsNullOrWhiteSpace(rn)
                ? rn
                : targetUri;
            _config.DefaultPlaylistUris.RemoveAll(u => string.Equals(u, targetUri, StringComparison.OrdinalIgnoreCase));
            _config.PlaylistNames.Remove(targetUri);
            SaveConfigLocked();
            return (true, $"Playlist « {removedName} » retirée des favoris.");
        }
    }

    public async Task<bool> RefreshMissingPlaylistNamesAsync(CancellationToken ct = default)
    {
        if (!IsConnected) return false;
        List<string> missing;
        lock (_stateLock)
        {
            missing = _config.DefaultPlaylistUris
                .Where(u => !_config.PlaylistNames.TryGetValue(u, out string? n) || string.IsNullOrWhiteSpace(n))
                .ToList();
        }
        if (missing.Count == 0) return false;

        bool changed = false;
        foreach (string uri in missing)
        {
            string? name = await FetchPlaylistNameAsync(uri, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(name))
            {
                lock (_stateLock)
                {
                    _config.PlaylistNames[uri] = name;
                    changed = true;
                }
            }
        }
        if (changed)
        {
            lock (_stateLock) SaveConfigLocked();
        }
        return changed;
    }

    private async Task<string?> FetchPlaylistNameAsync(string playlistUri, CancellationToken ct)
    {
        try
        {
            string pid = playlistUri.Split(':').Last();
            string? token = await GetValidAccessTokenAsync(ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(token)) return null;
            using HttpResponseMessage resp = await SendAuthedAsync(
                HttpMethod.Get,
                $"https://api.spotify.com/v1/playlists/{Uri.EscapeDataString(pid)}?fields=name",
                token,
                null,
                ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;
            using JsonDocument doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            return TryGetStr(doc.RootElement, "name");
        }
        catch
        {
            return null;
        }
    }

    public void Disconnect()
    {
        lock (_stateLock)
        {
            _config.AccessToken = null;
            _config.RefreshToken = null;
            _config.AccountName = null;
            _config.AccessTokenExpiresUtc = DateTime.MinValue;
            _tabletDeviceId = null;
            SaveConfigLocked();
        }
    }

    public void NotifyTabletPlayerReady(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return;
        TaskCompletionSource<string>? tcs;
        lock (_stateLock)
        {
            _tabletDeviceId = deviceId.Trim();
            tcs = _tabletReadyTcs;
        }
        tcs?.TrySetResult(deviceId.Trim());
        LogMessage?.Invoke($"Spotify Web Playback SDK ready: deviceId={deviceId.Trim()}");
    }

    public void NotifyTabletPlayerClosed()
    {
        lock (_stateLock)
        {
            _tabletDeviceId = null;
            _tabletReadyTcs?.TrySetCanceled();
            _tabletReadyTcs = null;
        }
    }

    public async Task<string?> WaitForTabletDeviceReadyAsync(TimeSpan timeout, CancellationToken ct)
    {
        TaskCompletionSource<string> tcs;
        lock (_stateLock)
        {
            if (!string.IsNullOrWhiteSpace(_tabletDeviceId))
            {
                return _tabletDeviceId;
            }
            _tabletReadyTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            tcs = _tabletReadyTcs;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(timeout);
        using var reg = linked.Token.Register(() => tcs.TrySetCanceled());
        try
        {
            return await tcs.Task.ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }

    public void EnsureLoopbackServerStarted()
    {
        lock (_serverLock)
        {
            if (_listener is not null || _disposed) return;
            var listener = new TcpListener(IPAddress.Loopback, LoopbackPort);
            listener.Start();
            _listener = listener;
            _serverCts = new CancellationTokenSource();
            CancellationToken ct = _serverCts.Token;
            _ = Task.Run(() => AcceptLoopAsync(listener, ct), ct);
            LogMessage?.Invoke($"Spotify loopback server listening on http://127.0.0.1:{LoopbackPort}/");
        }
    }

    public void CancelPendingAuthorization()
    {
        TaskCompletionSource<(string? Code, string? State, string? Error)>? tcs;
        lock (_serverLock)
        {
            tcs = _pendingOAuthTcs;
            _pendingOAuthTcs = null;
        }
        tcs?.TrySetCanceled();
    }

    /// <summary>
    /// Lance le flux OAuth 2.0 PKCE dans le navigateur système ou intégré (100 % lecture seule, zéro Client Secret).
    /// </summary>
    public async Task<(bool Ok, string Message)> AuthorizeInBrowserAsync(Action<string>? openBrowser = null, CancellationToken ct = default)
    {
        string clientId = ClientId;
        if (string.IsNullOrWhiteSpace(clientId))
        {
            return (false, "Colle d'abord ton Client ID Spotify dans l'onglet Spotify.");
        }

        EnsureLoopbackServerStarted();

        string verifier = GeneratePkceVerifier();
        string challenge = ComputePkceChallenge(verifier);
        string state = Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();

        var tcs = new TaskCompletionSource<(string? Code, string? State, string? Error)>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_serverLock)
        {
            _pendingOAuthTcs?.TrySetCanceled();
            _pendingOAuthTcs = tcs;
        }

        string authUrl =
            "https://accounts.spotify.com/authorize?" +
            $"client_id={Uri.EscapeDataString(clientId)}" +
            "&response_type=code" +
            $"&redirect_uri={Uri.EscapeDataString(RedirectUri)}" +
            "&code_challenge_method=S256" +
            $"&code_challenge={Uri.EscapeDataString(challenge)}" +
            $"&state={Uri.EscapeDataString(state)}" +
            $"&scope={Uri.EscapeDataString(ReadOnlyScopes)}";

        if (openBrowser is not null)
        {
            openBrowser(authUrl);
        }
        else
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = authUrl,
                UseShellExecute = true,
            });
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromMinutes(3));
        using var reg = timeoutCts.Token.Register(() => tcs.TrySetCanceled());

        (string? code, string? returnedState, string? err) cb;
        try
        {
            cb = await tcs.Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return (false, "Connexion Spotify expirée ou annulée.");
        }

        if (!string.IsNullOrWhiteSpace(cb.err))
        {
            return (false, $"Autorisation Spotify refusée : {cb.err}");
        }
        if (string.IsNullOrWhiteSpace(cb.code) || !string.Equals(cb.returnedState, state, StringComparison.Ordinal))
        {
            return (false, "Réponse OAuth Spotify invalide (state mismatch).");
        }

        return await ExchangeAuthCodeAsync(clientId, cb.code, verifier, ct).ConfigureAwait(false);
    }

    internal async Task<(bool Ok, string Message)> ExchangeAuthCodeAsync(string clientId, string code, string verifier, CancellationToken ct)
    {
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = clientId,
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = RedirectUri,
            ["code_verifier"] = verifier,
        });
        using HttpResponseMessage resp = await _http.PostAsync("https://accounts.spotify.com/api/token", content, ct).ConfigureAwait(false);
        string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            return (false, $"Échec échange token Spotify (HTTP {(int)resp.StatusCode}). Vérifie que {RedirectUri} est dans le Dashboard.");
        }

        using JsonDocument doc = JsonDocument.Parse(body);
        JsonElement root = doc.RootElement;
        string? access = TryGetStr(root, "access_token");
        string? refresh = TryGetStr(root, "refresh_token");
        int expiresIn = root.TryGetProperty("expires_in", out JsonElement expEl) && expEl.TryGetInt32(out int e) ? e : 3600;
        if (string.IsNullOrWhiteSpace(access))
        {
            return (false, "Spotify n'a pas renvoyé de token d'accès.");
        }

        string? displayName = await FetchAccountDisplayNameAsync(access, ct).ConfigureAwait(false);
        lock (_stateLock)
        {
            _config.ClientId = clientId;
            _config.AccessToken = access;
            if (!string.IsNullOrWhiteSpace(refresh)) _config.RefreshToken = refresh;
            _config.AccessTokenExpiresUtc = DateTime.UtcNow.AddSeconds(Math.Max(60, expiresIn));
            if (!string.IsNullOrWhiteSpace(displayName)) _config.AccountName = displayName;
            SaveConfigLocked();
        }

        string who = string.IsNullOrWhiteSpace(displayName) ? "compte connecté" : displayName;
        return (true, $"Spotify connecté ({who}) !");
    }

    public async Task<string?> GetValidAccessTokenAsync(CancellationToken ct = default)
    {
        string clientId;
        string? refresh;
        lock (_stateLock)
        {
            if (!string.IsNullOrWhiteSpace(_config.AccessToken)
                && DateTime.UtcNow < _config.AccessTokenExpiresUtc.AddMinutes(-2))
            {
                return _config.AccessToken;
            }
            clientId = _config.ClientId;
            refresh = _config.RefreshToken;
        }

        if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(refresh))
        {
            return null;
        }

        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = clientId,
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refresh,
        });
        using HttpResponseMessage resp = await _http.PostAsync("https://accounts.spotify.com/api/token", content, ct).ConfigureAwait(false);
        string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            LogMessage?.Invoke($"Spotify token refresh failed HTTP {(int)resp.StatusCode}");
            return null;
        }

        using JsonDocument doc = JsonDocument.Parse(body);
        JsonElement root = doc.RootElement;
        string? access = TryGetStr(root, "access_token");
        string? newRefresh = TryGetStr(root, "refresh_token");
        int expiresIn = root.TryGetProperty("expires_in", out JsonElement expEl) && expEl.TryGetInt32(out int e) ? e : 3600;
        if (string.IsNullOrWhiteSpace(access)) return null;

        lock (_stateLock)
        {
            _config.AccessToken = access;
            if (!string.IsNullOrWhiteSpace(newRefresh)) _config.RefreshToken = newRefresh;
            _config.AccessTokenExpiresUtc = DateTime.UtcNow.AddSeconds(Math.Max(60, expiresIn));
            SaveConfigLocked();
        }
        return access;
    }

    public async Task<List<MuseSpotifyItem>> SearchAsync(
        string query,
        string types = "track",
        int limit = 8,
        string market = DefaultMarket,
        CancellationToken ct = default,
        int offset = 0)
    {
        var results = new List<MuseSpotifyItem>();
        if (string.IsNullOrWhiteSpace(query)) return results;

        string? token = await GetValidAccessTokenAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(token)) return results;

        int clampedLimit = Math.Clamp(limit, 1, 10);
        int clampedOffset = Math.Clamp(offset, 0, 200);
        string url =
            $"https://api.spotify.com/v1/search?q={Uri.EscapeDataString(query.Trim())}" +
            $"&type={Uri.EscapeDataString(types)}" +
            $"&market={Uri.EscapeDataString(market)}" +
            $"&limit={clampedLimit}" +
            (clampedOffset > 0 ? $"&offset={clampedOffset}" : "");

        using HttpResponseMessage resp = await SendAuthedAsync(HttpMethod.Get, url, token, null, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) return results;

        string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;

        ExtractItems(root, "tracks", "track", results);
        ExtractItems(root, "episodes", "episode", results);
        ExtractItems(root, "shows", "show", results);
        ExtractItems(root, "playlists", "playlist", results);
        ExtractItems(root, "albums", "album", results);
        return results;
    }

    /// <summary>
    /// Recherche une histoire audio enfant sur Spotify Podcasts :
    /// - Sans sujet (`topic == null`) : cherche `histoire enfant` en podcasts/épisodes et choisit AU HASARD.
    /// - Avec sujet (ex. `Passe-Partout`) : cherche `histoire enfant Passe-Partout` et choisit le PLUS PERTINENT.
    /// </summary>
    public async Task<MuseSpotifyItem?> FindKidStoryAsync(string? topic, CancellationToken ct = default)
    {
        bool hasTopic = !string.IsNullOrWhiteSpace(topic);
        string query = hasTopic ? $"histoire enfant {topic!.Trim()}" : "histoire enfant";

        List<MuseSpotifyItem> found = await SearchAsync(query, "episode,show", limit: 10, market: DefaultMarket, ct: ct).ConfigureAwait(false);
        if (found.Count == 0 && hasTopic)
        {
            found = await SearchAsync(topic!.Trim(), "episode,show", limit: 10, market: DefaultMarket, ct: ct).ConfigureAwait(false);
        }
        if (found.Count == 0) return null;

        MuseSpotifyItem chosen;
        if (!hasTopic)
        {
            // Sans sujet précis : privilégie un podcast/épisode au hasard dans les résultats "histoire enfant"
            chosen = found[_rng.Next(found.Count)];
        }
        else
        {
            chosen = PickMostRelevantStory(found, topic!);
        }

        // Si on a sélectionné un podcast (show), on pioche un épisode concret à lancer
        if (string.Equals(chosen.Type, "show", StringComparison.OrdinalIgnoreCase))
        {
            string showId = chosen.Uri.Split(':').Last();
            List<MuseSpotifyItem> eps = await GetShowEpisodesAsync(showId, limit: 20, ct: ct).ConfigureAwait(false);
            if (eps.Count > 0)
            {
                return hasTopic ? PickMostRelevantStory(eps, topic!) : eps[_rng.Next(eps.Count)];
            }
        }
        return chosen;
    }

    /// <summary>
    /// Récupère une page du catalogue visuel d'histoires audio enfant (recherche Spotify
    /// « Histoire Enfant » onglet Podcasts : 10 podcasts + 10 épisodes par page avec pagination offset).
    /// </summary>
    public async Task<(List<MuseSpotifyItem> Items, bool HasMore)> GetKidStoriesCatalogPageAsync(int offset = 0, CancellationToken ct = default)
    {
        const int pageStep = 10;
        const int maxOffset = 100;
        int clampedOffset = Math.Clamp(offset, 0, maxOffset);

        lock (_stateLock)
        {
            if (_cachedStoryPages.TryGetValue(clampedOffset, out var cached)
                && (DateTime.UtcNow - cached.CachedUtc) < TimeSpan.FromMinutes(10))
            {
                return (cached.Items.ToList(), cached.HasMore);
            }
        }

        List<MuseSpotifyItem> shows = await SearchAsync("Histoire Enfant", "show", limit: pageStep, market: DefaultMarket, ct: ct, offset: clampedOffset).ConfigureAwait(false);
        List<MuseSpotifyItem> episodes = await SearchAsync("Histoire Enfant", "episode", limit: pageStep, market: DefaultMarket, ct: ct, offset: clampedOffset).ConfigureAwait(false);

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var combined = new List<MuseSpotifyItem>();
        foreach (MuseSpotifyItem item in shows.Concat(episodes))
        {
            if (seen.Add(item.Uri))
            {
                combined.Add(item);
            }
        }

        // Priorise les vignettes avec pochette bien visible
        combined.Sort((a, b) =>
        {
            int imgCmp = (!string.IsNullOrWhiteSpace(b.ImageUrl)).CompareTo(!string.IsNullOrWhiteSpace(a.ImageUrl));
            return imgCmp != 0 ? imgCmp : 0;
        });

        bool hasMore = (shows.Count >= pageStep || episodes.Count >= pageStep) && (clampedOffset + pageStep <= maxOffset);
        if (combined.Count > 0)
        {
            lock (_stateLock)
            {
                _cachedStoryPages[clampedOffset] = (combined.ToList(), hasMore, DateTime.UtcNow);
            }
        }
        return (combined, hasMore);
    }

    internal static MuseSpotifyItem PickMostRelevantStory(IReadOnlyList<MuseSpotifyItem> candidates, string topic)
    {
        string normTopic = NormalizeText(topic);
        string[] tokens = normTopic.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(t => t.Length >= 2 && t is not ("de" or "du" or "la" or "le" or "les" or "un" or "une" or "des" or "histoire" or "enfant"))
            .ToArray();

        MuseSpotifyItem best = candidates[0];
        int bestScore = int.MinValue;
        foreach (MuseSpotifyItem item in candidates)
        {
            string normName = NormalizeText(item.Name);
            string normSub = NormalizeText(item.Subtitle);
            string normDesc = NormalizeText(item.Description ?? "");
            int score = item.Type == "episode" ? 15 : 5;
            if (normName.Contains(normTopic, StringComparison.Ordinal)) score += 120;
            if (normSub.Contains(normTopic, StringComparison.Ordinal)) score += 70;
            if (normDesc.Contains(normTopic, StringComparison.Ordinal)) score += 40;
            foreach (string tok in tokens)
            {
                if (normName.Contains(tok, StringComparison.Ordinal)) score += 35;
                if (normSub.Contains(tok, StringComparison.Ordinal)) score += 20;
                if (normDesc.Contains(tok, StringComparison.Ordinal)) score += 10;
            }
            if (score > bestScore)
            {
                bestScore = score;
                best = item;
            }
        }
        return best;
    }

    private static readonly Regex ChapterNumberRegex = new(
        @"(?:\b(?:chapitre|chap\.?|partie|part\.?|épisode|episode|ep\.?|tome|vol\.?)\s*#?\s*(\d{1,3})\b|#(\d{1,3})\b|\((\d{1,3})\s*/\s*\d{1,3}\)|\b(\d{1,3})\s*/\s*\d{1,3}\b)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static int? ExtractChapterOrderNumber(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return null;
        Match m = ChapterNumberRegex.Match(title);
        if (!m.Success) return null;
        for (int g = 1; g < m.Groups.Count; g++)
        {
            if (m.Groups[g].Success && int.TryParse(m.Groups[g].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int num))
            {
                return num;
            }
        }
        return null;
    }

    /// <summary>
    /// Construit la file séquentielle d'épisodes/chapitres à partir de <paramref name="startEpisodeUri"/>
    /// dans l'ordre chronologique (du plus ancien au plus récent, ex. Chapitre 1 → Chapitre 2 → Chapitre 3).
    /// Retourne une liste vide si l'épisode de départ n'est pas présent dans <paramref name="showEpisodes"/>
    /// (l'appelant peut alors utiliser `context_uri: showUri` + `offset`).
    /// </summary>
    internal static List<string> BuildChronologicalStoryQueue(
        string startEpisodeUri,
        IReadOnlyList<MuseSpotifyItem> showEpisodes,
        int maxItems = 12)
    {
        var result = new List<string>();
        string? normStart = NormalizeSpotifyUri(startEpisodeUri);
        if (normStart is null || showEpisodes.Count == 0) return result;

        int cap = Math.Clamp(maxItems, 1, 30);
        // `/shows/{id}/episodes` renvoie les épisodes du plus récent (index 0) au plus ancien (index N-1).
        int total = showEpisodes.Count;
        var indexed = new List<(MuseSpotifyItem Item, int ChronoRank, string DateKey, int? ChapterNum)>(total);
        for (int i = 0; i < total; i++)
        {
            MuseSpotifyItem ep = showEpisodes[i];
            if (!ep.Uri.StartsWith("spotify:episode:", StringComparison.OrdinalIgnoreCase)) continue;
            string dateKey = string.IsNullOrWhiteSpace(ep.ReleaseDate) ? "9999-99-99" : ep.ReleaseDate.Trim();
            indexed.Add((ep, total - 1 - i, dateKey, ExtractChapterOrderNumber(ep.Name)));
        }

        indexed.Sort((a, b) =>
        {
            int dateCmp = string.CompareOrdinal(a.DateKey, b.DateKey);
            if (dateCmp != 0) return dateCmp;
            if (a.ChapterNum.HasValue && b.ChapterNum.HasValue)
            {
                int chCmp = a.ChapterNum.Value.CompareTo(b.ChapterNum.Value);
                if (chCmp != 0) return chCmp;
            }
            return a.ChronoRank.CompareTo(b.ChronoRank);
        });

        int startIdx = indexed.FindIndex(x => string.Equals(x.Item.Uri, normStart, StringComparison.OrdinalIgnoreCase));
        if (startIdx < 0) return result;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = startIdx; i < indexed.Count && result.Count < cap; i++)
        {
            if (seen.Add(indexed[i].Item.Uri)) result.Add(indexed[i].Item.Uri);
        }
        // Si on a démarré sur le dernier épisode publié, enchaîne quand même sur les autres épisodes du podcast
        // (dans l'ordre chronologique) pour continuer les histoires jusqu'au minuteur 30 min.
        for (int i = 0; i < startIdx && result.Count < cap; i++)
        {
            if (seen.Add(indexed[i].Item.Uri)) result.Add(indexed[i].Item.Uri);
        }
        return result;
    }

    public async Task<string?> ResolveEpisodeShowUriAsync(string episodeUri, CancellationToken ct = default)
    {
        string? norm = NormalizeSpotifyUri(episodeUri);
        if (norm is null || !norm.StartsWith("spotify:episode:", StringComparison.Ordinal)) return null;
        string epId = norm["spotify:episode:".Length..];
        string? token = await GetValidAccessTokenAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(token)) return null;

        try
        {
            string url = $"https://api.spotify.com/v1/episodes/{Uri.EscapeDataString(epId)}?market={DefaultMarket}";
            using HttpResponseMessage resp = await SendAuthedAsync(HttpMethod.Get, url, token, null, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;
            using JsonDocument doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            if (doc.RootElement.TryGetProperty("show", out JsonElement showEl) && showEl.ValueKind == JsonValueKind.Object)
            {
                return NormalizeSpotifyUri(TryGetStr(showEl, "uri"));
            }
        }
        catch
        {
        }
        return null;
    }

    public async Task<(List<string> Uris, string? ShowUri)> ResolveStoryPlaybackQueueAsync(
        string episodeUri,
        string? knownShowUri = null,
        int maxItems = 12,
        CancellationToken ct = default)
    {
        string? normEp = NormalizeSpotifyUri(episodeUri);
        if (normEp is null || !normEp.StartsWith("spotify:episode:", StringComparison.Ordinal))
        {
            return (normEp is not null ? new List<string> { normEp } : new List<string>(), NormalizeSpotifyUri(knownShowUri));
        }

        string? showUri = NormalizeSpotifyUri(knownShowUri);
        if (showUri is null || !showUri.StartsWith("spotify:show:", StringComparison.Ordinal))
        {
            showUri = await ResolveEpisodeShowUriAsync(normEp, ct).ConfigureAwait(false);
        }

        if (!string.IsNullOrWhiteSpace(showUri) && showUri.StartsWith("spotify:show:", StringComparison.Ordinal))
        {
            string showId = showUri["spotify:show:".Length..];
            List<MuseSpotifyItem> eps = await GetShowEpisodesAsync(showId, limit: 50, ct: ct).ConfigureAwait(false);
            List<string> queue = BuildChronologicalStoryQueue(normEp, eps, maxItems);
            if (queue.Count > 0)
            {
                return (queue, showUri);
            }
            // Épisode plus ancien que les 50 derniers du podcast : on retourne le showUri pour tenter context_uri + offset
            return (new List<string>(), showUri);
        }

        return (new List<string> { normEp }, null);
    }

    public async Task<List<MuseSpotifyItem>> GetShowEpisodesAsync(string showId, int limit = 50, CancellationToken ct = default)
    {
        var list = new List<MuseSpotifyItem>();
        string? token = await GetValidAccessTokenAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(token)) return list;

        string showUri = $"spotify:show:{showId}";
        string url = $"https://api.spotify.com/v1/shows/{Uri.EscapeDataString(showId)}/episodes?market={DefaultMarket}&limit={Math.Clamp(limit, 1, 50)}";
        using HttpResponseMessage resp = await SendAuthedAsync(HttpMethod.Get, url, token, null, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) return list;

        using JsonDocument doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        if (doc.RootElement.TryGetProperty("items", out JsonElement items) && items.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement el in items.EnumerateArray())
            {
                MuseSpotifyItem? item = ParseSingleItem(el, "episode", fallbackShowUri: showUri);
                if (item is not null) list.Add(item);
            }
        }
        return list;
    }

    public async Task<(string Name, List<MuseSpotifyItem> Tracks, bool HasMore, int Total)> GetPlaylistTracksAsync(
        string playlistUriOrUrl,
        int limit = 40,
        int offset = 0,
        CancellationToken ct = default)
    {
        string? norm = NormalizeSpotifyUri(playlistUriOrUrl);
        if (norm is null || !norm.StartsWith("spotify:playlist:", StringComparison.Ordinal))
        {
            return ("Playlist", new List<MuseSpotifyItem>(), false, 0);
        }
        string pid = norm["spotify:playlist:".Length..];
        string? token = await GetValidAccessTokenAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(token)) return ("Playlist", new List<MuseSpotifyItem>(), false, 0);

        string? cachedName;
        lock (_stateLock)
        {
            _config.PlaylistNames.TryGetValue(norm, out cachedName);
        }

        string name = !string.IsNullOrWhiteSpace(cachedName)
            ? cachedName!
            : (await FetchPlaylistNameAsync(norm, ct).ConfigureAwait(false) ?? "Playlist");

        if (!string.IsNullOrWhiteSpace(name) && !string.Equals(name, "Playlist", StringComparison.Ordinal))
        {
            lock (_stateLock)
            {
                if (!_config.PlaylistNames.TryGetValue(norm, out string? existing) || string.IsNullOrWhiteSpace(existing))
                {
                    _config.PlaylistNames[norm] = name;
                    SaveConfigLocked();
                }
            }
        }

        int clampedLimit = Math.Clamp(limit, 1, 50);
        int clampedOffset = Math.Max(0, offset);
        var tracks = new List<MuseSpotifyItem>();
        bool hasMore = false;
        int total = 0;

        // API Spotify 2026 : /playlists/{id}/items (avec champ "item" et pagination offset), repli legacy si offset == 0
        string itemsUrl = $"https://api.spotify.com/v1/playlists/{Uri.EscapeDataString(pid)}/items?market={DefaultMarket}&limit={clampedLimit}&offset={clampedOffset}";
        using HttpResponseMessage itemsResp = await SendAuthedAsync(HttpMethod.Get, itemsUrl, token, null, ct).ConfigureAwait(false);
        if (itemsResp.IsSuccessStatusCode)
        {
            using JsonDocument doc = JsonDocument.Parse(await itemsResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            JsonElement root = doc.RootElement;
            ExtractPlaylistEntries(root, tracks, clampedLimit);
            total = root.TryGetProperty("total", out JsonElement totEl) && totEl.TryGetInt32(out int t) ? t : (clampedOffset + tracks.Count);
            bool hasNext = root.TryGetProperty("next", out JsonElement nextEl) && nextEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(nextEl.GetString());
            hasMore = hasNext || (total > clampedOffset + clampedLimit && tracks.Count > 0);
        }

        if (tracks.Count == 0 && clampedOffset == 0)
        {
            string legacyUrl = $"https://api.spotify.com/v1/playlists/{Uri.EscapeDataString(pid)}?market={DefaultMarket}&fields=name,items.items(item(uri,name,type,duration_ms,artists(name),album(images))),tracks.items(track(uri,name,type,duration_ms,artists(name),album(images)))";
            using HttpResponseMessage legacyResp = await SendAuthedAsync(HttpMethod.Get, legacyUrl, token, null, ct).ConfigureAwait(false);
            if (legacyResp.IsSuccessStatusCode)
            {
                using JsonDocument doc = JsonDocument.Parse(await legacyResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
                JsonElement root = doc.RootElement;
                string? apiName = TryGetStr(root, "name");
                if (!string.IsNullOrWhiteSpace(apiName)) name = apiName;
                if (root.TryGetProperty("items", out JsonElement itemsObj) && itemsObj.ValueKind == JsonValueKind.Object)
                {
                    ExtractPlaylistEntries(itemsObj, tracks, clampedLimit);
                }
                if (tracks.Count == 0 && root.TryGetProperty("tracks", out JsonElement trObj) && trObj.ValueKind == JsonValueKind.Object)
                {
                    ExtractPlaylistEntries(trObj, tracks, clampedLimit);
                }
                total = tracks.Count;
            }
        }

        return (name, tracks, hasMore, total);
    }

    private static void ExtractPlaylistEntries(JsonElement container, List<MuseSpotifyItem> dest, int limit)
    {
        if (!container.TryGetProperty("items", out JsonElement items) || items.ValueKind != JsonValueKind.Array)
        {
            return;
        }
        foreach (JsonElement entry in items.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object) continue;
            JsonElement trEl;
            if (!entry.TryGetProperty("item", out trEl) || trEl.ValueKind != JsonValueKind.Object)
            {
                if (!entry.TryGetProperty("track", out trEl) || trEl.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }
            }
            string kind = TryGetStr(trEl, "type") ?? "track";
            MuseSpotifyItem? item = ParseSingleItem(trEl, kind);
            if (item is not null) dest.Add(item);
            if (dest.Count >= limit) break;
        }
    }

    public async Task<List<MuseSpotifyDevice>> GetDevicesAsync(CancellationToken ct = default)
    {
        var list = new List<MuseSpotifyDevice>();
        string? token = await GetValidAccessTokenAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(token)) return list;

        using HttpResponseMessage resp = await SendAuthedAsync(HttpMethod.Get, "https://api.spotify.com/v1/me/player/devices", token, null, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) return list;

        using JsonDocument doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        if (doc.RootElement.TryGetProperty("devices", out JsonElement arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement d in arr.EnumerateArray())
            {
                string? id = TryGetStr(d, "id");
                string? name = TryGetStr(d, "name");
                if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name)) continue;
                string type = TryGetStr(d, "type") ?? "";
                bool active = d.TryGetProperty("is_active", out JsonElement actEl) && actEl.ValueKind == JsonValueKind.True;
                int vol = d.TryGetProperty("volume_percent", out JsonElement vEl) && vEl.TryGetInt32(out int v) ? v : 70;
                list.Add(new MuseSpotifyDevice(id, name, type, active, vol));
            }
        }
        return list;
    }

    public async Task<MuseSpotifyActionResult> PlayUriAsync(
        string rawUri,
        string? targetDeviceQuery = null,
        bool shuffle = false,
        string? displayTitle = null,
        CancellationToken ct = default,
        string? showUriHint = null,
        int? positionMs = null,
        string? contextUriHint = null)
    {
        string? uri = NormalizeSpotifyUri(rawUri);
        if (uri is null)
        {
            return new MuseSpotifyActionResult(false, $"URI/URL Spotify invalide : {rawUri}");
        }

        string? token = await GetValidAccessTokenAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(token))
        {
            return new MuseSpotifyActionResult(false, "Spotify n'est pas connecté : ouvre Paramètres → Spotify pour autoriser ton compte Premium.");
        }

        string? deviceId = null;
        string? deviceName = null;
        bool targetIsOtherDevice = !string.IsNullOrWhiteSpace(targetDeviceQuery)
            && !targetDeviceQuery.Contains("tablette", StringComparison.OrdinalIgnoreCase)
            && !targetDeviceQuery.Contains("patate", StringComparison.OrdinalIgnoreCase);

        if (targetIsOtherDevice)
        {
            List<MuseSpotifyDevice> devices = await GetDevicesAsync(ct).ConfigureAwait(false);
            string normQ = NormalizeText(targetDeviceQuery!);
            MuseSpotifyDevice? match = devices.FirstOrDefault(d => NormalizeText(d.Name).Contains(normQ, StringComparison.Ordinal));
            if (match is null)
            {
                string avail = devices.Count > 0 ? string.Join(", ", devices.Select(d => d.Name)) : "aucun appareil actif";
                return new MuseSpotifyActionResult(false, $"Appareil Spotify « {targetDeviceQuery} » introuvable ({avail}).");
            }
            deviceId = match.Id;
            deviceName = match.Name;
        }
        else
        {
            deviceId = TabletDeviceId;
            deviceName = TabletPlayerName;
            if (string.IsNullOrWhiteSpace(deviceId))
            {
                // Signale à MuseTabletForm d'ouvrir d'abord le WebView2 lecteur Spotify pour enregistrer le deviceId
                return new MuseSpotifyActionResult(
                    Ok: true,
                    Message: "Ouverture du lecteur Spotify sur la tablette…",
                    DeviceName: TabletPlayerName,
                    NeedsTabletPlayer: true,
                    PlayUri: uri,
                    Shuffle: shuffle);
            }
        }

        bool isPlaylist = uri.StartsWith("spotify:playlist:", StringComparison.Ordinal);
        bool isShow = uri.StartsWith("spotify:show:", StringComparison.Ordinal);
        bool isEpisode = uri.StartsWith("spotify:episode:", StringComparison.Ordinal);
        bool isContext = isPlaylist || isShow || uri.StartsWith("spotify:album:", StringComparison.Ordinal);

        // Histoires/podcasts : toujours séquentiel (shuffle=false) pour respecter l'ordre des chapitres.
        // Playlists musique : shuffle selon le paramètre (activé par défaut).
        bool? desiredShuffle = (isEpisode || isShow)
            ? false
            : (isPlaylist ? shuffle : (bool?)null);

        if (desiredShuffle.HasValue)
        {
            await TrySetShuffleAsync(deviceId!, desiredShuffle.Value, token, ct).ConfigureAwait(false);
        }

        string playUrl = $"https://api.spotify.com/v1/me/player/play?device_id={Uri.EscapeDataString(deviceId!)}";
        object bodyObj;
        bool usedShowOffsetFallback = false;
        bool usedContextOffsetFallback = false;
        int safePosMs = Math.Max(0, positionMs ?? 0);
        _lastPlayRequestedPositionMs = safePosMs;
        _lastPlayRequestedIsStory = isEpisode || isShow;
        string? normCtxHint = !string.IsNullOrWhiteSpace(contextUriHint) ? NormalizeSpotifyUri(contextUriHint) : null;

        if (isEpisode)
        {
            var (storyQueue, resolvedShowUri) = await ResolveStoryPlaybackQueueAsync(uri, showUriHint, maxItems: 12, ct).ConfigureAwait(false);
            if (storyQueue.Count > 0)
            {
                bodyObj = safePosMs > 0
                    ? new { uris = storyQueue, position_ms = safePosMs }
                    : (object)new { uris = storyQueue };
            }
            else if (!string.IsNullOrWhiteSpace(resolvedShowUri))
            {
                bodyObj = safePosMs > 0
                    ? new { context_uri = resolvedShowUri, offset = new { uri }, position_ms = safePosMs }
                    : (object)new { context_uri = resolvedShowUri, offset = new { uri } };
                usedShowOffsetFallback = true;
            }
            else
            {
                bodyObj = safePosMs > 0
                    ? new { uris = new[] { uri }, position_ms = safePosMs }
                    : (object)new { uris = new[] { uri } };
            }
        }
        else if (isContext)
        {
            bodyObj = new { context_uri = uri };
        }
        else if (!string.IsNullOrWhiteSpace(normCtxHint)
            && (normCtxHint.StartsWith("spotify:playlist:", StringComparison.Ordinal)
                || normCtxHint.StartsWith("spotify:album:", StringComparison.Ordinal)))
        {
            bodyObj = safePosMs > 0
                ? new { context_uri = normCtxHint, offset = new { uri }, position_ms = safePosMs }
                : (object)new { context_uri = normCtxHint, offset = new { uri } };
            usedContextOffsetFallback = true;
        }
        else
        {
            bodyObj = safePosMs > 0
                ? new { uris = new[] { uri }, position_ms = safePosMs }
                : (object)new { uris = new[] { uri } };
        }

        HttpResponseMessage resp = await SendAuthedAsync(HttpMethod.Put, playUrl, token, JsonSerializer.Serialize(bodyObj), ct).ConfigureAwait(false);
        try
        {
            // Si Spotify refuse `context_uri + offset` sur un vieil épisode ou une piste retirée, repli propre sur l'URI seul
            if (!resp.IsSuccessStatusCode && (usedShowOffsetFallback || usedContextOffsetFallback) && (int)resp.StatusCode is 400 or 404)
            {
                resp.Dispose();
                object fallbackBody = safePosMs > 0
                    ? new { uris = new[] { uri }, position_ms = safePosMs }
                    : (object)new { uris = new[] { uri } };
                resp = await SendAuthedAsync(HttpMethod.Put, playUrl, token, JsonSerializer.Serialize(fallbackBody), ct).ConfigureAwait(false);
            }

            if (!resp.IsSuccessStatusCode)
            {
                string errBody = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                if ((int)resp.StatusCode == 403)
                {
                    return new MuseSpotifyActionResult(false, "Spotify a refusé la lecture (compte Spotify Premium requis).");
                }
                if ((int)resp.StatusCode == 404 && !targetIsOtherDevice)
                {
                    // Le deviceId Web Playback SDK a expiré -> réouvre le lecteur tablette
                    NotifyTabletPlayerClosed();
                    return new MuseSpotifyActionResult(true, "Réouverture du lecteur Spotify…", DeviceName: TabletPlayerName, NeedsTabletPlayer: true, PlayUri: uri, Shuffle: desiredShuffle ?? shuffle);
                }
                return new MuseSpotifyActionResult(false, $"Erreur lecture Spotify (HTTP {(int)resp.StatusCode}) : {errBody}");
            }
        }
        finally
        {
            resp.Dispose();
        }

        RememberLastPlayed(
            uri,
            title: displayTitle,
            contextUri: isContext ? uri : normCtxHint,
            showUri: isShow ? uri : showUriHint,
            isStoryOverride: isEpisode || isShow,
            positionMs: safePosMs);

        // Confirme l'état shuffle juste après `play` (indispensable au démarrage à froid du Web Playback SDK)
        if (desiredShuffle.HasValue)
        {
            await TrySetShuffleAsync(deviceId!, desiredShuffle.Value, token, ct).ConfigureAwait(false);
        }

        string label = string.IsNullOrWhiteSpace(displayTitle) ? "Lecture Spotify" : $"« {displayTitle} »";
        return new MuseSpotifyActionResult(true, $"{label} lancé sur {deviceName} !", DeviceName: deviceName, PlayUri: uri, Shuffle: desiredShuffle ?? shuffle);
    }

    private async Task TrySetShuffleAsync(string deviceId, bool state, string token, CancellationToken ct)
    {
        try
        {
            string s = state ? "true" : "false";
            using HttpResponseMessage _ = await SendAuthedAsync(
                HttpMethod.Put,
                $"https://api.spotify.com/v1/me/player/shuffle?state={s}&device_id={Uri.EscapeDataString(deviceId)}",
                token,
                null,
                ct).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    public async Task<MuseSpotifyActionResult> ControlPlaybackAsync(string action, int? volumePercent = null, CancellationToken ct = default)
    {
        string? token = await GetValidAccessTokenAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(token))
        {
            return new MuseSpotifyActionResult(false, "Spotify n'est pas connecté.");
        }

        string devQ = string.IsNullOrWhiteSpace(TabletDeviceId) ? "" : $"?device_id={Uri.EscapeDataString(TabletDeviceId)}";
        HttpMethod method;
        string url;
        string okMsg;

        switch (action.Trim().ToLowerInvariant())
        {
            case "pause":
                method = HttpMethod.Put;
                url = $"https://api.spotify.com/v1/me/player/pause{devQ}";
                okMsg = "Spotify mis en pause.";
                break;
            case "resume":
            case "play":
                method = HttpMethod.Put;
                url = $"https://api.spotify.com/v1/me/player/play{devQ}";
                okMsg = "Lecture Spotify reprise.";
                break;
            case "next":
                method = HttpMethod.Post;
                url = $"https://api.spotify.com/v1/me/player/next{devQ}";
                okMsg = "Morceau suivant sur Spotify.";
                break;
            case "previous":
            case "prev":
                method = HttpMethod.Post;
                url = $"https://api.spotify.com/v1/me/player/previous{devQ}";
                okMsg = "Morceau précédent sur Spotify.";
                break;
            case "volume":
                int vol = Math.Clamp(volumePercent ?? VolumePercent, 5, 100);
                method = HttpMethod.Put;
                string vDev = string.IsNullOrWhiteSpace(TabletDeviceId) ? "" : $"&device_id={Uri.EscapeDataString(TabletDeviceId)}";
                url = $"https://api.spotify.com/v1/me/player/volume?volume_percent={vol}{vDev}";
                okMsg = $"Volume Spotify réglé à {vol} %.";
                break;
            default:
                return new MuseSpotifyActionResult(false, $"Action Spotify inconnue : {action}");
        }

        using HttpResponseMessage resp = await SendAuthedAsync(method, url, token, null, ct).ConfigureAwait(false);
        if (resp.IsSuccessStatusCode && string.Equals(action.Trim(), "volume", StringComparison.OrdinalIgnoreCase))
        {
            SetVolumePercent(Math.Clamp(volumePercent ?? VolumePercent, 5, 100));
        }
        return resp.IsSuccessStatusCode
            ? new MuseSpotifyActionResult(true, okMsg)
            : new MuseSpotifyActionResult(false, $"Action Spotify « {action} » échouée (HTTP {(int)resp.StatusCode}).");
    }

    public async Task<MuseSpotifyNowPlaying?> GetNowPlayingAsync(CancellationToken ct = default)
    {
        string? token = await GetValidAccessTokenAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(token)) return null;

        using HttpResponseMessage resp = await SendAuthedAsync(
            HttpMethod.Get,
            $"https://api.spotify.com/v1/me/player?market={DefaultMarket}&additional_types=track,episode",
            token,
            null,
            ct).ConfigureAwait(false);
        if ((int)resp.StatusCode == 204 || !resp.IsSuccessStatusCode) return null;

        using JsonDocument doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        JsonElement root = doc.RootElement;
        bool isPlaying = root.TryGetProperty("is_playing", out JsonElement ip) && ip.ValueKind == JsonValueKind.True;
        string? devName = root.TryGetProperty("device", out JsonElement devEl) && devEl.ValueKind == JsonValueKind.Object
            ? TryGetStr(devEl, "name")
            : null;
        if (root.TryGetProperty("item", out JsonElement itemEl) && itemEl.ValueKind == JsonValueKind.Object)
        {
            string type = TryGetStr(itemEl, "type") ?? "track";
            MuseSpotifyItem? parsed = ParseSingleItem(itemEl, type);
            if (parsed is not null)
            {
                return new MuseSpotifyNowPlaying(isPlaying, parsed.Name, parsed.Subtitle, parsed.Uri, devName, parsed.ImageUrl);
            }
        }
        return new MuseSpotifyNowPlaying(isPlaying, null, null, null, devName);
    }

    // -------------------------------------------------------------------------
    // Serveur HTTP loopback 127.0.0.1:8771 (callback OAuth + lecteur Web Playback SDK)
    // -------------------------------------------------------------------------

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                break;
            }
            _ = Task.Run(() => HandleLoopbackClientAsync(client, ct), ct);
        }
    }

    private async Task HandleLoopbackClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                client.ReceiveTimeout = 4000;
                client.SendTimeout = 8000;
                using NetworkStream stream = client.GetStream();
                byte[] buf = new byte[4096];
                int n = await stream.ReadAsync(buf, ct).ConfigureAwait(false);
                if (n <= 0) return;

                string rawHead = Encoding.UTF8.GetString(buf, 0, n);
                int headerEndIdx = rawHead.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                string headerText = headerEndIdx >= 0 ? rawHead[..headerEndIdx] : rawHead;
                string firstLine = headerText.Split('\n')[0].Trim();
                string[] parts = firstLine.Split(' ');
                if (parts.Length < 2) return;
                string method = parts[0];

                string rawPathAndQuery = parts[1];
                string path = rawPathAndQuery;
                string query = "";
                int qIdx = rawPathAndQuery.IndexOf('?');
                if (qIdx >= 0)
                {
                    path = rawPathAndQuery[..qIdx];
                    query = rawPathAndQuery[(qIdx + 1)..];
                }
                Dictionary<string, string> qs = ParseQueryString(query);

                if (string.Equals(path, "/callback", StringComparison.OrdinalIgnoreCase))
                {
                    qs.TryGetValue("code", out string? code);
                    qs.TryGetValue("state", out string? state);
                    qs.TryGetValue("error", out string? err);
                    TaskCompletionSource<(string?, string?, string?)>? tcs;
                    lock (_serverLock)
                    {
                        tcs = _pendingOAuthTcs;
                        _pendingOAuthTcs = null;
                    }
                    tcs?.TrySetResult((code, state, err));

                    string html = string.IsNullOrWhiteSpace(err)
                        ? "<!DOCTYPE html><html><head><meta charset='utf-8'><title>Spotify Patate</title></head><body style='background:#0b1120;color:#eaf4ff;font-family:Segoe UI,sans-serif;text-align:center;padding:48px'><h1>Spotify connecté à Patate !</h1><p>Tu peux fermer cet onglet et revenir sur la tablette.</p></body></html>"
                        : $"<!DOCTYPE html><html><head><meta charset='utf-8'></head><body style='background:#0b1120;color:#ff9b9b;font-family:Segoe UI,sans-serif;text-align:center;padding:48px'><h1>Autorisation annulée</h1><p>{WebUtility.HtmlEncode(err)}</p></body></html>";
                    await WriteHttpResponseAsync(stream, 200, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(html), ct).ConfigureAwait(false);
                    return;
                }

                if (string.Equals(path, "/favicon.ico", StringComparison.OrdinalIgnoreCase))
                {
                    await WriteHttpResponseAsync(stream, 204, "image/x-icon", Array.Empty<byte>(), ct).ConfigureAwait(false);
                    return;
                }

                // Endpoints internes protégés par le secret de session
                if (!qs.TryGetValue("s", out string? sec) || !string.Equals(sec, _sessionSecret, StringComparison.Ordinal))
                {
                    await WriteHttpResponseAsync(stream, 403, "text/plain", Encoding.UTF8.GetBytes("Forbidden"), ct).ConfigureAwait(false);
                    return;
                }

                if (string.Equals(path, "/player", StringComparison.OrdinalIgnoreCase))
                {
                    bool autoResume = qs.TryGetValue("auto_resume", out string? ar) && ar == "1";
                    bool singBg = qs.TryGetValue("bg", out string? bg) && bg == "1";
                    string html = BuildPlayerHtml(_sessionSecret, TabletPlayerName, VolumePercent, LastPlayed, autoResume, GetHistory(), singBg);
                    await WriteHttpResponseAsync(stream, 200, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(html), ct).ConfigureAwait(false);
                    return;
                }

                if (string.Equals(path, "/last-played", StringComparison.OrdinalIgnoreCase) && string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase))
                {
                    int contentLen = 0;
                    foreach (string line in headerText.Split('\n'))
                    {
                        if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)
                            && int.TryParse(line["Content-Length:".Length..].Trim(), out int parsedLen))
                        {
                            contentLen = Math.Clamp(parsedLen, 0, 16 * 1024);
                        }
                    }

                    string bodyText = "";
                    if (headerEndIdx >= 0)
                    {
                        int bodyStartByte = Encoding.UTF8.GetByteCount(rawHead[..(headerEndIdx + 4)]);
                        using var ms = new MemoryStream();
                        if (n > bodyStartByte) ms.Write(buf, bodyStartByte, n - bodyStartByte);
                        while (ms.Length < contentLen)
                        {
                            int more = await stream.ReadAsync(buf, 0, Math.Min(buf.Length, contentLen - (int)ms.Length), ct).ConfigureAwait(false);
                            if (more <= 0) break;
                            ms.Write(buf, 0, more);
                        }
                        bodyText = Encoding.UTF8.GetString(ms.ToArray());
                    }

                    if (!string.IsNullOrWhiteSpace(bodyText))
                    {
                        using JsonDocument doc = JsonDocument.Parse(bodyText);
                        JsonElement root = doc.RootElement;
                        string? uri = root.TryGetProperty("uri", out JsonElement uEl) ? uEl.GetString() : null;
                        if (!string.IsNullOrWhiteSpace(uri))
                        {
                            string? title = root.TryGetProperty("title", out JsonElement tEl) ? tEl.GetString() : null;
                            string? sub = root.TryGetProperty("subtitle", out JsonElement sEl) ? sEl.GetString() : null;
                            string? ctx = root.TryGetProperty("context_uri", out JsonElement cEl) ? cEl.GetString() : null;
                            string? show = root.TryGetProperty("show_uri", out JsonElement shEl) ? shEl.GetString() : null;
                            string? img = root.TryGetProperty("image_url", out JsonElement iEl) ? iEl.GetString() : null;
                            bool? isStory = root.TryGetProperty("is_story", out JsonElement stEl) && (stEl.ValueKind == JsonValueKind.True || stEl.ValueKind == JsonValueKind.False)
                                ? stEl.GetBoolean()
                                : null;
                            int posMs = root.TryGetProperty("position_ms", out JsonElement pEl) && pEl.TryGetInt32(out int pVal) ? pVal : 0;
                            int durMs = root.TryGetProperty("duration_ms", out JsonElement dEl) && dEl.TryGetInt32(out int dVal) ? dVal : 0;
                            RememberLastPlayed(uri, title, sub, ctx, show, img, isStory, posMs, durMs);
                        }
                    }
                    await WriteHttpResponseAsync(stream, 200, "application/json", Encoding.UTF8.GetBytes("{\"ok\":true}"), ct).ConfigureAwait(false);
                    return;
                }

                if (string.Equals(path, "/volume", StringComparison.OrdinalIgnoreCase))
                {
                    int saved = VolumePercent;
                    if (qs.TryGetValue("v", out string? rawVol) && int.TryParse(rawVol, out int parsedVol))
                    {
                        saved = SetVolumePercent(parsedVol);
                    }
                    string json = JsonSerializer.Serialize(new { volume_percent = saved });
                    await WriteHttpResponseAsync(stream, 200, "application/json", Encoding.UTF8.GetBytes(json), ct).ConfigureAwait(false);
                    return;
                }

                if (string.Equals(path, "/token", StringComparison.OrdinalIgnoreCase))
                {
                    string? tok = await GetValidAccessTokenAsync(ct).ConfigureAwait(false);
                    string json = JsonSerializer.Serialize(new { access_token = tok ?? "" });
                    await WriteHttpResponseAsync(stream, 200, "application/json", Encoding.UTF8.GetBytes(json), ct).ConfigureAwait(false);
                    return;
                }

                if (string.Equals(path, "/playlists", StringComparison.OrdinalIgnoreCase))
                {
                    const int initialPageSize = 40;
                    var playlistsOut = new List<object>();
                    foreach (string pUri in DefaultPlaylistUris)
                    {
                        var (pName, tracks, hasMore, total) = await GetPlaylistTracksAsync(pUri, limit: initialPageSize, offset: 0, ct: ct).ConfigureAwait(false);
                        playlistsOut.Add(new
                        {
                            uri = pUri,
                            name = pName,
                            total,
                            next_offset = initialPageSize,
                            has_more = hasMore,
                            tracks = tracks.Select(t => new { uri = t.Uri, name = t.Name, subtitle = t.Subtitle, image = t.ImageUrl }).ToList(),
                        });
                    }
                    string json = JsonSerializer.Serialize(new { playlists = playlistsOut });
                    await WriteHttpResponseAsync(stream, 200, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(json), ct).ConfigureAwait(false);
                    return;
                }

                if (string.Equals(path, "/playlist-tracks", StringComparison.OrdinalIgnoreCase))
                {
                    const int pageSize = 40;
                    qs.TryGetValue("uri", out string? pUri);
                    int offset = qs.TryGetValue("offset", out string? rawOff) && int.TryParse(rawOff, out int parsedOff) ? Math.Max(0, parsedOff) : 0;
                    var (_, tracks, hasMore, total) = await GetPlaylistTracksAsync(pUri ?? "", limit: pageSize, offset: offset, ct: ct).ConfigureAwait(false);
                    string json = JsonSerializer.Serialize(new
                    {
                        uri = pUri ?? "",
                        offset,
                        next_offset = offset + pageSize,
                        has_more = hasMore,
                        total,
                        tracks = tracks.Select(t => new { uri = t.Uri, name = t.Name, subtitle = t.Subtitle, image = t.ImageUrl }).ToList(),
                    });
                    await WriteHttpResponseAsync(stream, 200, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(json), ct).ConfigureAwait(false);
                    return;
                }

                if (string.Equals(path, "/stories", StringComparison.OrdinalIgnoreCase))
                {
                    int offset = qs.TryGetValue("offset", out string? rawOff) && int.TryParse(rawOff, out int parsedOff) ? Math.Max(0, parsedOff) : 0;
                    var (stories, hasMore) = await GetKidStoriesCatalogPageAsync(offset, ct).ConfigureAwait(false);
                    var outList = stories.Select(s => new
                    {
                        uri = s.Uri,
                        name = s.Name,
                        subtitle = s.Subtitle,
                        type = s.Type,
                        image = s.ImageUrl,
                        show_uri = s.ShowUri,
                        duration_min = s.DurationMs > 0 ? Math.Max(1, (int)Math.Round(s.DurationMs / 60000.0)) : 0,
                    }).ToList();
                    string json = JsonSerializer.Serialize(new
                    {
                        stories = outList,
                        offset,
                        next_offset = offset + 10,
                        has_more = hasMore,
                    });
                    await WriteHttpResponseAsync(stream, 200, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(json), ct).ConfigureAwait(false);
                    return;
                }

                if (string.Equals(path, "/story-queue", StringComparison.OrdinalIgnoreCase))
                {
                    qs.TryGetValue("uri", out string? epUri);
                    qs.TryGetValue("show", out string? showHint);
                    var (uris, resolvedShow) = await ResolveStoryPlaybackQueueAsync(epUri ?? "", showHint, maxItems: 12, ct).ConfigureAwait(false);
                    string json = JsonSerializer.Serialize(new
                    {
                        uris,
                        show_uri = resolvedShow,
                    });
                    await WriteHttpResponseAsync(stream, 200, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(json), ct).ConfigureAwait(false);
                    return;
                }

                await WriteHttpResponseAsync(stream, 404, "text/plain", Encoding.UTF8.GetBytes("Not Found"), ct).ConfigureAwait(false);
            }
            catch
            {
            }
        }
    }

    internal static string BuildPlayerHtml(
        string sessionSecret,
        string deviceName,
        int initialVolumePercent = DefaultVolumePercent,
        MuseSpotifyLastPlayed? lastPlayed = null,
        bool autoResumeLast = false,
        IReadOnlyList<MuseSpotifyLastPlayed>? history = null,
        bool initialBackgroundMode = false)
    {
        string jsSecret = JsonSerializer.Serialize(sessionSecret);
        string jsName = JsonSerializer.Serialize(deviceName);
        int clampedInitVol = Math.Clamp(initialVolumePercent, 5, 100);
        string jsInitVol = (clampedInitVol / 100.0).ToString("0.00", CultureInfo.InvariantCulture);
        string jsHistory = JsonSerializer.Serialize((history ?? Array.Empty<MuseSpotifyLastPlayed>())
            .Where(h => !string.IsNullOrWhiteSpace(h.Uri))
            .Take(100)
            .Select(h => new
            {
                uri = h.Uri,
                title = h.Title ?? "",
                subtitle = h.Subtitle ?? "",
                context_uri = h.ContextUri ?? "",
                show_uri = h.ShowUri ?? "",
                image_url = h.ImageUrl ?? "",
                is_story = h.IsStory,
                position_ms = h.GetResumePositionMs(),
                duration_ms = Math.Max(0, h.DurationMs),
                updated_utc = h.UpdatedUtc.ToString("o", CultureInfo.InvariantCulture),
            }));
        string jsLastPlayed = lastPlayed is not null && !string.IsNullOrWhiteSpace(lastPlayed.Uri)
            ? JsonSerializer.Serialize(new
            {
                uri = lastPlayed.Uri,
                title = lastPlayed.Title ?? "",
                subtitle = lastPlayed.Subtitle ?? "",
                context_uri = lastPlayed.ContextUri ?? "",
                show_uri = lastPlayed.ShowUri ?? "",
                image_url = lastPlayed.ImageUrl ?? "",
                is_story = lastPlayed.IsStory,
                position_ms = lastPlayed.GetResumePositionMs(),
                duration_ms = Math.Max(0, lastPlayed.DurationMs),
            })
            : "null";
        string jsAutoResume = autoResumeLast ? "true" : "false";
        string jsInitialBg = initialBackgroundMode ? "true" : "false";
        string initialTitleHtml = WebUtility.HtmlEncode(!string.IsNullOrWhiteSpace(lastPlayed?.Title) ? lastPlayed!.Title! : "Spotify Patate");
        string initialSubHtml = WebUtility.HtmlEncode(!string.IsNullOrWhiteSpace(lastPlayed?.Subtitle) ? lastPlayed!.Subtitle! : "Prêt pour la musique et les histoires !");
        string initialStatusHtml = lastPlayed is not null && !string.IsNullOrWhiteSpace(lastPlayed.Uri)
            ? WebUtility.HtmlEncode("Connexion… reprise de la dernière écoute")
            : "Connexion au lecteur Spotify…";
        return $$"""
            <!DOCTYPE html>
            <html lang="fr">
            <head>
            <meta charset="utf-8">
            <meta name="viewport" content="width=device-width,initial-scale=1,user-scalable=no">
            <title>Spotify Patate</title>
            <style>
              * { box-sizing: border-box; -webkit-tap-highlight-color: transparent; }
              html, body {
                margin: 0; padding: 0; height: 100vh; overflow: hidden;
                background: radial-gradient(circle at top, #102a1d 0%, #070b14 70%);
                color: #f4f7ff; font-family: 'Segoe UI', system-ui, sans-serif;
                user-select: none;
              }
              body {
                display: flex; flex-direction: column;
                padding: 12px 16px 14px;
              }
              .stage {
                flex: 1; min-height: 0;
                display: flex; flex-direction: column;
                will-change: opacity, transform;
                opacity: 1; transform: scale(1);
                transition: opacity 240ms ease-out, transform 240ms cubic-bezier(0.22, 1, 0.36, 1);
              }
              .stage.fading {
                opacity: 0;
                transform: scale(0.972);
                transition: opacity 140ms ease-in, transform 140ms ease-in;
                pointer-events: none;
              }
              .now {
                display: flex; gap: 14px; align-items: center; flex-shrink: 0;
                background: rgba(18, 28, 44, 0.94);
                border: 1px solid rgba(30, 215, 96, 0.35);
                border-radius: 18px; padding: 11px 14px;
              }
              .cover {
                width: 92px; height: 92px; min-width: 92px; border-radius: 12px;
                object-fit: cover; background: linear-gradient(135deg, #1db954, #143624);
                cursor: pointer; transition: transform 0.15s ease, box-shadow 0.2s ease;
              }
              .cover:active { transform: scale(0.96); }
              .meta { flex: 1; min-width: 0; }
              .title { font-size: 20px; font-weight: 700; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
              .sub { font-size: 14px; color: #9ecbb0; margin-top: 2px; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
              .status { font-size: 12.5px; color: #7be8a2; margin-top: 4px; }
              .controls-wrap { display: flex; flex-direction: row; align-items: center; gap: 14px; margin-top: 8px; flex-wrap: wrap; }
              .controls { display: flex; gap: 10px; align-items: center; flex-wrap: nowrap; }
              .vol-controls { display: flex; gap: 8px; align-items: center; flex-wrap: nowrap; }
              .vol-controls button { padding: 8px 13px; font-size: 15px; }
              .btn-exit-fs {
                display: none; margin-top: 18px; align-self: flex-start;
                padding: 13px 22px; border-radius: 999px; font-size: 16px;
                background: rgba(255,255,255,0.14); border: 1px solid rgba(255,255,255,0.22); color: #eef5ff;
              }
              body.fullscreen {
                padding: 20px 28px;
                justify-content: center;
              }
              body.fullscreen .tabs,
              body.fullscreen .tracks {
                display: none;
              }
              body.fullscreen .now {
                flex: 1;
                gap: 38px;
                padding: 28px 36px;
                border-radius: 28px;
                background: radial-gradient(circle at 24% 50%, rgba(29, 185, 84, 0.20), rgba(14, 22, 38, 0.96) 62%);
                border-color: rgba(30, 215, 96, 0.45);
              }
              body.fullscreen .cover {
                width: min(68vh, 460px);
                height: min(68vh, 460px);
                min-width: min(68vh, 460px);
                border-radius: 26px;
                box-shadow: 0 22px 60px rgba(0, 0, 0, 0.65), 0 0 0 2px rgba(255, 255, 255, 0.12);
              }
              body.fullscreen .meta {
                display: flex; flex-direction: column; justify-content: center;
              }
              body.fullscreen .title {
                font-size: 32px; line-height: 1.2;
                white-space: normal; display: -webkit-box; -webkit-line-clamp: 3; -webkit-box-orient: vertical;
              }
              body.fullscreen .sub {
                font-size: 20px; margin-top: 10px; white-space: normal;
                display: -webkit-box; -webkit-line-clamp: 2; -webkit-box-orient: vertical;
              }
              body.fullscreen .status {
                font-size: 15px; margin-top: 12px;
              }
              body.fullscreen .controls-wrap {
                flex-direction: column; align-items: flex-start; gap: 14px; margin-top: 22px;
              }
              body.fullscreen .controls {
                gap: 14px;
              }
              body.fullscreen .controls button {
                padding: 16px 22px; font-size: 22px; border-radius: 18px;
              }
              body.fullscreen .controls .btn-play {
                min-width: 96px; font-size: 26px;
              }
              body.fullscreen .vol-controls {
                gap: 14px;
              }
              body.fullscreen .vol-controls button {
                padding: 14px 20px; font-size: 22px; border-radius: 18px;
              }
              body.fullscreen .btn-exit-fs {
                display: inline-flex; align-items: center; gap: 8px;
              }
              button {
                border: none; border-radius: 14px; padding: 10px 15px;
                font-size: 16px; font-weight: 700; cursor: pointer;
                background: rgba(255,255,255,0.11); color: #fff;
              }
              button:active { transform: scale(0.96); }
              .btn-play { background: #1db954; color: #06130b; min-width: 72px; font-size: 18px; }
              .vol-pill {
                font-size: 14px; font-weight: 700; color: #a7d7bc;
                min-width: 44px; text-align: center;
              }
              body.fullscreen .vol-pill { font-size: 18px; min-width: 56px; }
              .tabs {
                display: flex; gap: 9px; margin: 11px 0 10px; flex-wrap: wrap;
                align-items: center; flex-shrink: 0;
              }
              .tab { padding: 10px 16px; border-radius: 999px; font-size: 15px; background: rgba(255,255,255,0.10); }
              .tab.active { background: #1db954; color: #06130b; }
              .tab.story-tab.active { background: #8b5cf6; color: #ffffff; }
              .tab.action-tab { margin-left: auto; background: rgba(29, 185, 84, 0.22); border: 1px solid rgba(29, 185, 84, 0.55); color: #c7f9d7; }
              .tab.action-tab.story-action { background: rgba(139, 92, 246, 0.28); border-color: rgba(167, 139, 250, 0.65); color: #ede9fe; }
              .tracks {
                flex: 1; min-height: 0; overflow-y: auto;
                display: grid;
                grid-template-columns: repeat(auto-fill, minmax(168px, 1fr));
                gap: 12px;
                align-content: start;
                padding: 2px 4px 14px 2px;
                -webkit-overflow-scrolling: touch;
              }
              .card {
                display: flex; flex-direction: column; gap: 8px; padding: 10px;
                border-radius: 16px; background: rgba(20, 30, 48, 0.90);
                border: 2px solid rgba(255,255,255,0.08); text-align: left; width: 100%;
                transition: transform 0.08s ease, border-color 0.15s ease;
              }
              .card.playing {
                border-color: #1db954;
                background: rgba(20, 46, 36, 0.95);
              }
              .thumb-wrap {
                position: relative; width: 100%; aspect-ratio: 1 / 1;
                border-radius: 12px; overflow: hidden; background: #17243b;
              }
              .thumb-wrap img {
                width: 100%; height: 100%; object-fit: cover; display: block;
              }
              .badge {
                position: absolute; right: 6px; bottom: 6px;
                background: rgba(7, 11, 20, 0.84); color: #e9d5ff;
                border: 1px solid rgba(167, 139, 250, 0.55);
                border-radius: 8px; padding: 2px 7px; font-size: 11.5px; font-weight: 700;
              }
              .tmeta { width: 100%; min-width: 0; }
              .tn {
                font-size: 14.5px; font-weight: 700; color: #fff; line-height: 1.25;
                display: -webkit-box; -webkit-line-clamp: 2; -webkit-box-orient: vertical; overflow: hidden;
              }
              .ta {
                font-size: 12.5px; color: #9db2ce; margin-top: 3px;
                white-space: nowrap; overflow: hidden; text-overflow: ellipsis;
              }
              .tab.recent-tab.active { background: #38bdf8; color: #06131d; }
              .pager {
                grid-column: 1 / -1; display: flex; justify-content: center; align-items: center;
                gap: 12px; padding: 10px 0 6px;
              }
              .pager button { padding: 9px 16px; border-radius: 999px; font-size: 14px; background: rgba(255,255,255,0.12); }
              .pager button:disabled { opacity: 0.35; cursor: default; }
              .pager-info { font-size: 14px; font-weight: 700; color: #9db2ce; }
              .empty-msg {
                grid-column: 1 / -1; color: #9db2ce; padding: 28px 12px;
                text-align: center; font-size: 16px;
              }
            </style>
            </head>
            <body>
            <div class="stage" id="stage">
            <div class="now">
              <img class="cover" id="cover" onclick="toggleFullscreen()" title="Appuie pour agrandir / réduire" src="data:image/svg+xml;utf8,%3Csvg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 120 120'%3E%3Cdefs%3E%3ClinearGradient id='g' x1='0' y1='0' x2='1' y2='1'%3E%3Cstop offset='0%25' stop-color='%231db954'/%3E%3Cstop offset='100%25' stop-color='%23103622'/%3E%3C/linearGradient%3E%3C/defs%3E%3Crect width='120' height='120' rx='18' fill='url(%23g)'/%3E%3Cpath d='M52 80a10 10 0 1 1-6-9.2V40l36-8v38a10 10 0 1 1-6-9.2V45.5l-24 5.3V80z' fill='%23ffffff'/%3E%3C/svg%3E" alt="Pochette">
              <div class="meta">
                <div class="title" id="title">{{initialTitleHtml}}</div>
                <div class="sub" id="sub">{{initialSubHtml}}</div>
                <div class="status" id="status">{{initialStatusHtml}}</div>
                <div class="controls-wrap">
                  <div class="controls">
                    <button onclick="prevTrack()">⏮</button>
                    <button class="btn-play" id="btnPlay" onclick="togglePlay()">▶</button>
                    <button onclick="nextTrack()">⏭</button>
                  </div>
                  <div class="vol-controls">
                    <button onclick="changeVol(-0.08)">🔉</button>
                    <span class="vol-pill" id="volLabel">{{clampedInitVol}} %</span>
                    <button onclick="changeVol(0.08)">🔊</button>
                  </div>
                </div>
                <button class="btn-exit-fs" id="btnExitFs" onclick="setFullscreen(false)">← Voir les playlists &amp; histoires</button>
              </div>
            </div>
            <div class="tabs" id="tabs"></div>
            <div class="tracks" id="tracks"></div>
            </div>

            <script src="https://sdk.scdn.co/spotify-player.js"></script>
            <script>
              const SECRET = {{jsSecret}};
              const DEVICE_NAME = {{jsName}};
              const LAST_PLAYED = {{jsLastPlayed}};
              const HISTORY_DATA = {{jsHistory}};
              const RECENT_PAGE_SIZE = 12;
              let recentPage = 0;
              const AUTO_RESUME_LAST = {{jsAutoResume}};
              let isBackgroundMode = {{jsInitialBg}};
              let catalogLoaded = false;
              let singClockTimer = null;
              let widevineReady = false;
              let widevineWarmupPending = false;
              let widevineWarmupTargetPosMs = 0;
              let widevineWarmupTimer = null;
              let singFullVolumeOverride = false;
              let lastRequestedStartPosMs = 0;
              const DEFAULT_MUSIC_IMG = "data:image/svg+xml;utf8,%3Csvg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 120 120'%3E%3Cdefs%3E%3ClinearGradient id='g' x1='0' y1='0' x2='1' y2='1'%3E%3Cstop offset='0%25' stop-color='%231db954'/%3E%3Cstop offset='100%25' stop-color='%23103622'/%3E%3C/linearGradient%3E%3C/defs%3E%3Crect width='120' height='120' rx='18' fill='url(%23g)'/%3E%3Cpath d='M52 80a10 10 0 1 1-6-9.2V40l36-8v38a10 10 0 1 1-6-9.2V45.5l-24 5.3V80z' fill='%23ffffff'/%3E%3C/svg%3E";
              const DEFAULT_STORY_IMG = "data:image/svg+xml;utf8,%3Csvg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 120 120'%3E%3Cdefs%3E%3ClinearGradient id='s' x1='0' y1='0' x2='1' y2='1'%3E%3Cstop offset='0%25' stop-color='%238b5cf6'/%3E%3Cstop offset='100%25' stop-color='%232e1065'/%3E%3C/linearGradient%3E%3C/defs%3E%3Crect width='120' height='120' rx='18' fill='url(%23s)'/%3E%3Cpath d='M28 36c11-4 22-4 32 2 10-6 21-6 32-2v48c-11-4-22-4-32 2-10-6-21-6-32-2V36zm32 6v40' stroke='%23ffffff' stroke-width='5' fill='none' stroke-linejoin='round'/%3E%3C/svg%3E";
              let player = null;
              let deviceId = null;
              let curVol = {{jsInitVol}};
              let lastSavedVolPct = {{clampedInitVol}};
              let playlistsData = [];
              let storiesData = [];
              let seenStoryUris = new Set();
              let storiesOffset = 0;
              let storiesHasMore = true;
              let storiesLoading = false;
              let storiesLoaded = false;
              let activePlIdx = -2; // -2 = onglet Récent (premier), -1 = onglet Histoires
              let currentTrackUri = (LAST_PLAYED && LAST_PLAYED.uri) ? LAST_PLAYED.uri : '';
              let currentContextUri = (LAST_PLAYED && LAST_PLAYED.context_uri) ? LAST_PLAYED.context_uri : '';
              let currentShowUri = (LAST_PLAYED && LAST_PLAYED.show_uri) ? LAST_PLAYED.show_uri : '';
              let currentTitle = (LAST_PLAYED && LAST_PLAYED.title) ? LAST_PLAYED.title : '';
              let currentSubtitle = (LAST_PLAYED && LAST_PLAYED.subtitle) ? LAST_PLAYED.subtitle : '';
              let currentImage = (LAST_PLAYED && LAST_PLAYED.image_url) ? LAST_PLAYED.image_url : '';
              let currentIsStory = !!(LAST_PLAYED && LAST_PLAYED.is_story);
              let lastSavedTrackUri = '';
              let lastSavedPosMs = 0;
              let lastSavedAtMs = 0;
              let hasAutoResumed = false;
              let hasUserPlaybackAction = false;
              let isPlayingNow = false;
              let isFullscreen = false;
              let autoFsTimer = null;
              let fsFadeTimer = null;
              let lastPlayTapMs = 0;
              const AUTO_FS_DELAY_MS = 30000;
              if (LAST_PLAYED && LAST_PLAYED.image_url) {
                const cov = document.getElementById('cover');
                if (cov) cov.src = LAST_PLAYED.image_url;
              }

              function postLastPlayed(payload, force) {
                if (!payload || !payload.uri) return;
                const nowMs = Date.now();
                const pos = Math.max(0, Math.round(payload.position_ms || 0));
                if (!force) {
                  const sameUri = payload.uri === lastSavedTrackUri;
                  const tooSoon = (nowMs - lastSavedAtMs) < 20000;
                  const tinyMove = Math.abs(pos - lastSavedPosMs) < 5000;
                  if (sameUri && (tooSoon || tinyMove)) return;
                }
                lastSavedTrackUri = payload.uri;
                lastSavedPosMs = pos;
                lastSavedAtMs = nowMs;
                // Met à jour l'historique local en direct (tête de liste, sans doublon)
                const hIdx = HISTORY_DATA.findIndex(h => h.uri === payload.uri);
                const oldH = hIdx >= 0 ? HISTORY_DATA[hIdx] : null;
                const nextH = {
                  uri: payload.uri,
                  title: payload.title || (oldH ? oldH.title : ''),
                  subtitle: payload.subtitle || (oldH ? oldH.subtitle : ''),
                  context_uri: payload.context_uri || (oldH ? oldH.context_uri : ''),
                  show_uri: payload.show_uri || (oldH ? oldH.show_uri : ''),
                  image_url: payload.image_url || (oldH ? oldH.image_url : ''),
                  is_story: !!payload.is_story,
                  position_ms: pos,
                  duration_ms: Math.max(0, Math.round(payload.duration_ms || (oldH ? oldH.duration_ms : 0))),
                  updated_utc: new Date().toISOString()
                };
                if (hIdx >= 0) HISTORY_DATA.splice(hIdx, 1);
                HISTORY_DATA.unshift(nextH);
                if (HISTORY_DATA.length > 100) HISTORY_DATA.length = 100;
                fetch('/last-played?s=' + encodeURIComponent(SECRET), {
                  method: 'POST',
                  headers: { 'Content-Type': 'application/json' },
                  body: JSON.stringify(payload)
                }).catch(() => {});
              }

              async function resumeLastPlayedIfAny() {
                if (!LAST_PLAYED || !LAST_PLAYED.uri) return false;
                const uri = LAST_PLAYED.uri;
                const isCtx = uri.indexOf('spotify:playlist:') === 0
                  || uri.indexOf('spotify:album:') === 0
                  || uri.indexOf('spotify:show:') === 0;
                const ctx = !isCtx ? (LAST_PLAYED.context_uri || null) : null;
                const isStory = !!LAST_PLAYED.is_story
                  || uri.indexOf('spotify:episode:') === 0
                  || uri.indexOf('spotify:show:') === 0;
                const posMs = (!isCtx && isStory && LAST_PLAYED.position_ms > 0) ? Math.round(LAST_PLAYED.position_ms) : 0;
                await playUriOnTablet(uri, isCtx, ctx, isStory, LAST_PLAYED.show_uri || null, posMs);
                return true;
              }

              function clearAutoFullscreenTimer() {
                if (autoFsTimer) {
                  clearTimeout(autoFsTimer);
                  autoFsTimer = null;
                }
              }

              function scheduleAutoFullscreenIfPlaying() {
                clearAutoFullscreenTimer();
                if (isPlayingNow && !isFullscreen && !isBackgroundMode) {
                  autoFsTimer = setTimeout(() => {
                    if (isPlayingNow && !isFullscreen && !isBackgroundMode) {
                      setFullscreen(true);
                    }
                  }, AUTO_FS_DELAY_MS);
                }
              }

              function setFullscreen(on) {
                const next = !!on;
                if (next === isFullscreen) return;
                isFullscreen = next;
                if (isFullscreen) {
                  clearAutoFullscreenTimer();
                } else {
                  scheduleAutoFullscreenIfPlaying();
                }
                const stage = document.getElementById('stage');
                if (!stage) {
                  document.body.classList.toggle('fullscreen', isFullscreen);
                  return;
                }
                if (fsFadeTimer) {
                  clearTimeout(fsFadeTimer);
                  fsFadeTimer = null;
                }
                stage.classList.add('fading');
                fsFadeTimer = setTimeout(() => {
                  fsFadeTimer = null;
                  document.body.classList.toggle('fullscreen', isFullscreen);
                  requestAnimationFrame(() => {
                    requestAnimationFrame(() => {
                      stage.classList.remove('fading');
                    });
                  });
                }, 145);
              }

              function toggleFullscreen() {
                setFullscreen(!isFullscreen);
              }

              async function fetchToken() {
                const r = await fetch('/token?s=' + encodeURIComponent(SECRET));
                const j = await r.json();
                return j.access_token || '';
              }

              async function setSpotifyShuffle(tok, enabled) {
                if (!deviceId || !tok) return;
                try {
                  await fetch('https://api.spotify.com/v1/me/player/shuffle?state=' + (enabled ? 'true' : 'false') + '&device_id=' + encodeURIComponent(deviceId), {
                    method: 'PUT',
                    headers: { 'Authorization': 'Bearer ' + tok }
                  });
                } catch (e) {}
              }

              async function playUriOnTablet(uri, isContext, contextUri, isStory, showUri, positionMs) {
                hasUserPlaybackAction = true;
                const nowMs = Date.now();
                if (nowMs - lastPlayTapMs < 850) return;
                lastPlayTapMs = nowMs;
                if (!deviceId) {
                  document.getElementById('status').textContent = 'Lecteur en cours de connexion… réessaie dans 1 s';
                  return;
                }
                try { if (player && player.activateElement) await player.activateElement(); } catch (e) {}
                const tok = await fetchToken();
                if (!tok) {
                  document.getElementById('status').textContent = 'Session Spotify expirée — reconnecte dans Paramètres';
                  return;
                }

                const isPlaylistPlayback = !isStory && (
                  (isContext && typeof uri === 'string' && uri.indexOf('spotify:playlist:') === 0) ||
                  (typeof contextUri === 'string' && contextUri.indexOf('spotify:playlist:') === 0)
                );
                const safePosMs = (typeof positionMs === 'number' && positionMs > 0) ? Math.round(positionMs) : 0;
                lastRequestedStartPosMs = safePosMs;
                currentIsStory = !!isStory;

                if (!widevineReady && window.__patateBeginWidevineWarmup) {
                  window.__patateBeginWidevineWarmup(safePosMs);
                } else {
                  document.getElementById('status').textContent = isStory ? 'Lancement de l\'histoire…' : 'Lancement de la lecture…';
                }

                let body;
                let usedShowOffset = false;
                if (isStory) {
                  await setSpotifyShuffle(tok, false);
                  if (isContext) {
                    body = { context_uri: uri };
                  } else {
                    try {
                      const qUrl = '/story-queue?s=' + encodeURIComponent(SECRET)
                        + '&uri=' + encodeURIComponent(uri)
                        + (showUri ? ('&show=' + encodeURIComponent(showUri)) : '');
                      const qr = await fetch(qUrl);
                      const qj = qr.ok ? await qr.json() : null;
                      if (qj && Array.isArray(qj.uris) && qj.uris.length > 0) {
                        body = safePosMs > 0 ? { uris: qj.uris, position_ms: safePosMs } : { uris: qj.uris };
                      } else if (qj && qj.show_uri) {
                        body = safePosMs > 0
                          ? { context_uri: qj.show_uri, offset: { uri: uri }, position_ms: safePosMs }
                          : { context_uri: qj.show_uri, offset: { uri: uri } };
                        usedShowOffset = true;
                      } else {
                        body = safePosMs > 0 ? { uris: [uri], position_ms: safePosMs } : { uris: [uri] };
                      }
                    } catch (e) {
                      body = safePosMs > 0 ? { uris: [uri], position_ms: safePosMs } : { uris: [uri] };
                    }
                  }
                } else {
                  if (isPlaylistPlayback && isContext) {
                    await setSpotifyShuffle(tok, true);
                  }
                  if (isContext) {
                    body = { context_uri: uri };
                  } else if (contextUri) {
                    body = safePosMs > 0
                      ? { context_uri: contextUri, offset: { uri: uri }, position_ms: safePosMs }
                      : { context_uri: contextUri, offset: { uri: uri } };
                  } else {
                    body = safePosMs > 0 ? { uris: [uri], position_ms: safePosMs } : { uris: [uri] };
                  }
                }

                let resp = await fetch('https://api.spotify.com/v1/me/player/play?device_id=' + encodeURIComponent(deviceId), {
                  method: 'PUT',
                  headers: { 'Authorization': 'Bearer ' + tok, 'Content-Type': 'application/json' },
                  body: JSON.stringify(body)
                });
                if (!resp.ok && (usedShowOffset || (!isContext && contextUri)) && (resp.status === 400 || resp.status === 404)) {
                  const fallback = safePosMs > 0 ? { uris: [uri], position_ms: safePosMs } : { uris: [uri] };
                  resp = await fetch('https://api.spotify.com/v1/me/player/play?device_id=' + encodeURIComponent(deviceId), {
                    method: 'PUT',
                    headers: { 'Authorization': 'Bearer ' + tok, 'Content-Type': 'application/json' },
                    body: JSON.stringify(fallback)
                  });
                }
                if (!resp.ok) {
                  cancelWidevineWarmup(true);
                  let detail = '';
                  try { detail = await resp.text(); } catch (e) {}
                  document.getElementById('status').textContent = 'Erreur lecture (HTTP ' + resp.status + ')' + (detail ? ' : ' + detail.slice(0, 80) : '');
                  return;
                }
                const isSameTrack = uri === currentTrackUri;
                currentTrackUri = uri;
                currentContextUri = isContext ? uri : (contextUri || '');
                currentShowUri = showUri || '';
                currentIsStory = !!isStory;
                if (!isSameTrack) {
                  currentTitle = '';
                  currentSubtitle = '';
                  currentImage = '';
                }
                postLastPlayed({
                  uri: uri,
                  title: currentTitle,
                  subtitle: currentSubtitle,
                  context_uri: currentContextUri,
                  show_uri: currentShowUri,
                  image_url: currentImage,
                  is_story: currentIsStory,
                  position_ms: safePosMs
                }, true);
                // Confirme le mode aléatoire (ON pour playlist musique, OFF pour histoires) après démarrage du lecteur
                if (isStory) {
                  await setSpotifyShuffle(tok, false);
                } else if (isPlaylistPlayback) {
                  await setSpotifyShuffle(tok, true);
                }
                if (window.patate && window.patate.action) {
                  window.patate.action(isStory ? 'spotify_story_started' : 'spotify_music_started', { uri: uri });
                }
              }

              function effectiveTargetVol() {
                return singFullVolumeOverride ? 1.0 : curVol;
              }

              window.__patateSetSingFullVolume = function(enabled) {
                singFullVolumeOverride = !!enabled;
                if (!widevineWarmupPending && player && player.setVolume) {
                  try { player.setVolume(effectiveTargetVol()); } catch (e) {}
                }
              };

              function cancelWidevineWarmup(restoreVol) {
                if (widevineWarmupTimer) {
                  clearTimeout(widevineWarmupTimer);
                  widevineWarmupTimer = null;
                }
                const wasPending = widevineWarmupPending;
                widevineWarmupPending = false;
                if (wasPending && restoreVol && player && player.setVolume) {
                  try { player.setVolume(effectiveTargetVol()); } catch (e) {}
                }
              }

              window.__patateBeginWidevineWarmup = function(fallbackPosMs) {
                if (widevineReady) return;
                const nextTarget = lastRequestedStartPosMs > 0
                  ? lastRequestedStartPosMs
                  : Math.max(0, Math.round(fallbackPosMs || 0));
                if (widevineWarmupPending) {
                  widevineWarmupTargetPosMs = nextTarget;
                  return;
                }
                widevineWarmupPending = true;
                widevineWarmupTargetPosMs = nextTarget;
                try { if (player && player.setVolume) player.setVolume(0); } catch (e) {}
                const waitText = currentIsStory
                  ? "Chargement de l'histoire… (quelques secondes)"
                  : "Chargement de la musique… (quelques secondes)";
                const stEl = document.getElementById('status');
                if (stEl) stEl.textContent = waitText;
                if (window.patate && window.patate.action) {
                  window.patate.action('spotify_widevine_warming', {
                    is_story: !!currentIsStory,
                    target_pos_ms: widevineWarmupTargetPosMs
                  });
                }
                if (widevineWarmupTimer) clearTimeout(widevineWarmupTimer);
                widevineWarmupTimer = setTimeout(() => {
                  widevineWarmupTimer = null;
                  if (!widevineWarmupPending) return;
                  widevineWarmupPending = false;
                  try { if (player && player.setVolume) player.setVolume(effectiveTargetVol()); } catch (e) {}
                  if (window.patate && window.patate.action) {
                    window.patate.action('spotify_widevine_ready', { seek_ms: -1, fallback: true });
                  }
                }, 42000);
              };

              window.__patateOnWidevineReady = function() {
                widevineReady = true;
                if (widevineWarmupTimer) {
                  clearTimeout(widevineWarmupTimer);
                  widevineWarmupTimer = null;
                }
                if (!widevineWarmupPending) {
                  if (window.patate && window.patate.action) {
                    window.patate.action('spotify_widevine_ready', { seek_ms: -1 });
                  }
                  return;
                }
                widevineWarmupPending = false;
                const seekTarget = widevineWarmupTargetPosMs;
                lastRequestedStartPosMs = 0;
                setTimeout(async () => {
                  try {
                    if (player && player.seek) await player.seek(seekTarget);
                  } catch (e) {}
                  await new Promise(r => setTimeout(r, 150));
                  try {
                    if (player && player.setVolume) await player.setVolume(effectiveTargetVol());
                  } catch (e) {}
                  try {
                    if (player && player.resume) await player.resume();
                  } catch (e) {}
                  const stEl = document.getElementById('status');
                  if (stEl) stEl.textContent = 'En lecture sur la tablette';
                  if (window.patate && window.patate.action) {
                    window.patate.action('spotify_widevine_ready', { seek_ms: seekTarget });
                  }
                }, 450);
              };

              window.__patateSpotifyPause = function() {
                cancelWidevineWarmup(true);
                try { if (player) player.pause(); } catch (e) {}
              };
              window.__patateSpotifyResume = function() {
                try {
                  if (player) {
                    player.resume().catch(function() {
                      if (!deviceId) return;
                      fetchToken().then(function(tok) {
                        if (!tok) return;
                        fetch('https://api.spotify.com/v1/me/player/play?device_id=' + encodeURIComponent(deviceId), {
                          method: 'PUT',
                          headers: { 'Authorization': 'Bearer ' + tok }
                        }).catch(function() {});
                      });
                    });
                  }
                } catch (e) {}
              };

              window.__patateSetBackgroundMode = function(enabled) {
                isBackgroundMode = !!enabled;
                if (isBackgroundMode) {
                  clearAutoFullscreenTimer();
                } else {
                  if (singFullVolumeOverride && window.__patateSetSingFullVolume) {
                    window.__patateSetSingFullVolume(false);
                  }
                  ensureCatalogLoaded();
                  scheduleAutoFullscreenIfPlaying();
                }
              };
              window.__patateSetSingClockPoll = function(enabled) {
                if (singClockTimer) {
                  clearInterval(singClockTimer);
                  singClockTimer = null;
                }
                if (!enabled) return;
                const emitClock = () => {
                  if (!player || !player.getCurrentState) return;
                  player.getCurrentState().then(st => {
                    if (!st || !window.patate || !window.patate.action) return;
                    const tr = st.track_window && st.track_window.current_track;
                    window.patate.action('spotify_clock', {
                      playing: !st.paused,
                      loading: !!st.loading,
                      uri: (tr && tr.uri) ? tr.uri : '',
                      position_ms: Math.max(0, Math.round(st.position || 0)),
                      duration_ms: Math.max(0, Math.round(st.duration || 0)),
                      sdk_timestamp_ms: typeof st.timestamp === 'number' ? Math.round(st.timestamp) : Date.now()
                    });
                  }).catch(() => {});
                };
                emitClock();
                singClockTimer = setInterval(emitClock, 400);
              };
              window.addEventListener('beforeunload', () => {
                if (singClockTimer) {
                  clearInterval(singClockTimer);
                  singClockTimer = null;
                }
              });

              window.onSpotifyWebPlaybackSDKReady = () => {
                player = new Spotify.Player({
                  name: DEVICE_NAME,
                  getOAuthToken: cb => { fetchToken().then(cb); },
                  volume: curVol
                });

                player.addListener('ready', ({ device_id }) => {
                  deviceId = device_id;
                  document.getElementById('status').textContent = 'Lecteur prêt (lecture seule)';
                  if (window.patate && window.patate.action) {
                    window.patate.action('spotify_ready', { deviceId: device_id });
                  }
                  if (!widevineReady && navigator.requestMediaKeySystemAccess) {
                    const emeT0 = Date.now();
                    navigator.requestMediaKeySystemAccess('com.widevine.alpha', [{
                      initDataTypes: ['cenc'],
                      audioCapabilities: [{ contentType: 'audio/mp4; codecs="mp4a.40.2"' }]
                    }])
                      .then(access => access.createMediaKeys())
                      .then(mk => {
                        window.__patateMediaKeys = mk;
                        if (window.patate && window.patate.action) {
                          window.patate.action('spotify_eme_prewarm', { ok: true, elapsed_ms: Date.now() - emeT0 });
                        }
                      })
                      .catch(err => {
                        if (window.patate && window.patate.action) {
                          window.patate.action('spotify_eme_prewarm', { ok: false, elapsed_ms: Date.now() - emeT0, error: String(err && err.message ? err.message : err) });
                        }
                      });
                  }
                  if (AUTO_RESUME_LAST && LAST_PLAYED && LAST_PLAYED.uri && !hasAutoResumed) {
                    hasAutoResumed = true;
                    setTimeout(async () => {
                      if (hasUserPlaybackAction || !player) return;
                      try {
                        const st = await player.getCurrentState();
                        if (st) return;
                      } catch (e) {}
                      resumeLastPlayedIfAny().catch(() => {});
                    }, 700);
                  }
                });

                player.addListener('not_ready', ({ device_id }) => {
                  document.getElementById('status').textContent = 'Lecteur en veille…';
                  if (window.patate && window.patate.action) {
                    window.patate.action('spotify_error', { kind: 'not_ready', message: String(device_id || '') });
                  }
                });

                player.addListener('initialization_error', ({ message }) => {
                  document.getElementById('status').textContent = 'Erreur DRM/init : ' + message;
                  if (window.patate && window.patate.action) {
                    window.patate.action('spotify_error', { kind: 'initialization_error', message: String(message || '') });
                  }
                });
                player.addListener('authentication_error', ({ message }) => {
                  document.getElementById('status').textContent = 'Reconnecte Spotify dans Paramètres : ' + message;
                  if (window.patate && window.patate.action) {
                    window.patate.action('spotify_error', { kind: 'authentication_error', message: String(message || '') });
                  }
                });
                player.addListener('account_error', ({ message }) => {
                  document.getElementById('status').textContent = 'Compte Spotify Premium requis : ' + message;
                  if (window.patate && window.patate.action) {
                    window.patate.action('spotify_error', { kind: 'account_error', message: String(message || '') });
                  }
                });
                player.addListener('playback_error', ({ message }) => {
                  if (window.patate && window.patate.action) {
                    window.patate.action('spotify_error', { kind: 'playback_error', message: String(message || '') });
                  }
                });
                player.addListener('autoplay_failed', () => {
                  if (window.patate && window.patate.action) {
                    window.patate.action('spotify_error', { kind: 'autoplay_failed', message: 'autoplay_failed' });
                  }
                });

                player.addListener('player_state_changed', state => {
                  if (!state) return;
                  const tr = state.track_window && state.track_window.current_track;
                  if (tr) {
                    const prevUri = currentTrackUri;
                    currentTrackUri = tr.uri || '';
                    currentTitle = tr.name || 'Spotify';
                    document.getElementById('title').textContent = currentTitle;
                    const artists = (tr.artists || []).map(a => a.name).join(', ');
                    currentSubtitle = artists || (tr.album && tr.album.name) || '';
                    document.getElementById('sub').textContent = currentSubtitle;
                    const imgs = (tr.album && tr.album.images) || [];
                    const bestImg = imgs.reduce((best, cur) => (!best || (cur.width || 0) > (best.width || 0)) ? cur : best, null);
                    if (bestImg && bestImg.url) {
                      currentImage = bestImg.url;
                      document.getElementById('cover').src = currentImage;
                    }
                    if (state.context && state.context.uri) currentContextUri = state.context.uri;
                    currentIsStory = currentTrackUri.indexOf('spotify:episode:') === 0
                      || currentTrackUri.indexOf('spotify:show:') === 0
                      || (tr.type === 'episode');
                    highlightPlayingCard();
                    const uriChanged = currentTrackUri && currentTrackUri !== prevUri;
                    if (!widevineWarmupPending) {
                      postLastPlayed({
                        uri: currentTrackUri,
                        title: currentTitle,
                        subtitle: currentSubtitle,
                        context_uri: currentContextUri,
                        show_uri: currentShowUri,
                        image_url: currentImage,
                        is_story: currentIsStory,
                        position_ms: Math.max(0, Math.round(state.position || 0)),
                        duration_ms: Math.max(0, Math.round(state.duration || 0))
                      }, uriChanged || !!state.paused);
                    }
                  }
                  const wasPlaying = isPlayingNow;
                  isPlayingNow = !state.paused;
                  if (isPlayingNow && !wasPlaying && !isFullscreen) {
                    scheduleAutoFullscreenIfPlaying();
                  } else if (!isPlayingNow) {
                    clearAutoFullscreenTimer();
                  }
                  document.getElementById('btnPlay').textContent = state.paused ? '▶' : '⏸';
                  document.getElementById('status').textContent = widevineWarmupPending
                    ? (currentIsStory ? "Chargement de l'histoire… (quelques secondes)" : "Chargement de la musique… (quelques secondes)")
                    : (state.paused ? 'En pause' : 'En lecture sur la tablette');
                  if (!widevineWarmupPending && !singFullVolumeOverride && player && player.getVolume) {
                    const volNowMs = Date.now();
                    if (!window.__lastVolPollMs || (volNowMs - window.__lastVolPollMs) >= 10000) {
                      window.__lastVolPollMs = volNowMs;
                      player.getVolume().then(v => {
                        if (typeof v === 'number' && !isNaN(v)) {
                          const pct = Math.max(5, Math.min(100, Math.round(v * 100)));
                          curVol = pct / 100;
                          updateVolLabel(pct);
                          if (Math.abs(pct - lastSavedVolPct) >= 2) {
                            persistVolPct(pct);
                          }
                        }
                      }).catch(() => {});
                    }
                  }
                  if (window.patate && window.patate.action) {
                    window.patate.action('spotify_state', {
                      playing: !state.paused,
                      loading: !!state.loading,
                      uri: currentTrackUri || '',
                      position_ms: Math.max(0, Math.round(state.position || 0)),
                      duration_ms: Math.max(0, Math.round(state.duration || 0)),
                      sdk_timestamp_ms: typeof state.timestamp === 'number' ? Math.round(state.timestamp) : Date.now(),
                      quality: state.playback_quality || ''
                    });
                  }
                });

                player.connect();
              };

              async function togglePlay() {
                if (!player) return;
                try { if (player.activateElement) await player.activateElement(); } catch (e) {}
                try {
                  const st = await player.getCurrentState();
                  if (!st) {
                    if (await resumeLastPlayedIfAny()) return;
                    if (activePlIdx === -1 && storiesData.length > 0) {
                      const pick = storiesData[Math.floor(Math.random() * storiesData.length)];
                      await playUriOnTablet(pick.uri, pick.type === 'show', null, true, pick.show_uri);
                      return;
                    }
                    const cur = playlistsData[activePlIdx];
                    if (cur && cur.uri) {
                      await playUriOnTablet(cur.uri, true, null, false);
                      return;
                    }
                  }
                  if (widevineWarmupPending) {
                    cancelWidevineWarmup(true);
                  }
                  await player.togglePlay();
                } catch (e) {
                  document.getElementById('status').textContent = 'Erreur lecture : ' + (e && e.message ? e.message : e);
                }
              }
              function nextTrack() { if (player) player.nextTrack(); }
              function prevTrack() { if (player) player.previousTrack(); }
              function updateVolLabel(pct) {
                const el = document.getElementById('volLabel');
                if (el) el.textContent = pct + ' %';
              }
              function persistVolPct(pct) {
                lastSavedVolPct = pct;
                fetch('/volume?s=' + encodeURIComponent(SECRET) + '&v=' + pct).catch(() => {});
              }
              function changeVol(delta) {
                const pct = Math.max(5, Math.min(100, Math.round((curVol + delta) * 100)));
                curVol = pct / 100;
                updateVolLabel(pct);
                if (player) player.setVolume(curVol);
                persistVolPct(pct);
              }

              function highlightPlayingCard() {
                document.querySelectorAll('.card').forEach(el => {
                  el.classList.toggle('playing', !!(currentTrackUri && el.dataset.uri === currentTrackUri));
                });
              }

              function createTileCard(uri, name, subtitle, image, fallbackImg, badgeText, onClick) {
                const card = document.createElement('button');
                card.className = 'card' + (currentTrackUri && uri === currentTrackUri ? ' playing' : '');
                card.dataset.uri = uri;
                card.onclick = onClick;

                const wrap = document.createElement('div');
                wrap.className = 'thumb-wrap';
                const img = document.createElement('img');
                img.loading = 'lazy';
                img.src = image || fallbackImg;
                img.alt = '';
                img.onerror = () => { img.onerror = null; img.src = fallbackImg; };
                wrap.appendChild(img);

                if (badgeText) {
                  const badge = document.createElement('span');
                  badge.className = 'badge';
                  badge.textContent = badgeText;
                  wrap.appendChild(badge);
                }

                const meta = document.createElement('div');
                meta.className = 'tmeta';
                const tn = document.createElement('div');
                tn.className = 'tn';
                tn.textContent = name || '';
                const ta = document.createElement('div');
                ta.className = 'ta';
                ta.textContent = subtitle || '';
                meta.appendChild(tn);
                meta.appendChild(ta);

                card.appendChild(wrap);
                card.appendChild(meta);
                return card;
              }

              function renderPlaylists() {
                const tabs = document.getElementById('tabs');
                const list = document.getElementById('tracks');
                tabs.innerHTML = '';
                list.innerHTML = '';

                const recentTab = document.createElement('button');
                recentTab.className = 'tab recent-tab' + (activePlIdx === -2 ? ' active' : '');
                recentTab.textContent = 'Récent';
                recentTab.onclick = () => { activePlIdx = -2; recentPage = 0; renderPlaylists(); };
                tabs.appendChild(recentTab);

                playlistsData.forEach((pl, i) => {
                  const b = document.createElement('button');
                  b.className = 'tab' + (i === activePlIdx ? ' active' : '');
                  b.textContent = '♫ ' + pl.name;
                  b.onclick = () => { activePlIdx = i; renderPlaylists(); };
                  tabs.appendChild(b);
                });

                const storyTab = document.createElement('button');
                storyTab.className = 'tab story-tab' + (activePlIdx === -1 ? ' active' : '');
                storyTab.textContent = 'Histoires';
                storyTab.onclick = () => {
                  activePlIdx = -1;
                  renderPlaylists();
                  if (!storiesLoaded) loadMoreStories();
                };
                tabs.appendChild(storyTab);

                if (activePlIdx === -2) {
                  if (HISTORY_DATA.length === 0) {
                    const msg = document.createElement('div');
                    msg.className = 'empty-msg';
                    msg.textContent = 'Aucune écoute récente pour l’instant — lance une musique ou une histoire !';
                    list.appendChild(msg);
                    return;
                  }
                  const totalPages = Math.max(1, Math.ceil(HISTORY_DATA.length / RECENT_PAGE_SIZE));
                  if (recentPage >= totalPages) recentPage = totalPages - 1;
                  if (recentPage < 0) recentPage = 0;
                  const slice = HISTORY_DATA.slice(recentPage * RECENT_PAGE_SIZE, (recentPage + 1) * RECENT_PAGE_SIZE);
                  slice.forEach(item => {
                    const isCtx = item.uri.indexOf('spotify:playlist:') === 0
                      || item.uri.indexOf('spotify:album:') === 0
                      || item.uri.indexOf('spotify:show:') === 0;
                    const badge = item.is_story ? 'Histoire' : 'Musique';
                    const fallback = item.is_story ? DEFAULT_STORY_IMG : DEFAULT_MUSIC_IMG;
                    list.appendChild(createTileCard(
                      item.uri,
                      item.title || (item.is_story ? 'Histoire' : 'Musique'),
                      item.subtitle || '',
                      item.image_url,
                      fallback,
                      badge,
                      () => {
                        const posMs = (!isCtx && item.is_story && item.position_ms > 0) ? Math.round(item.position_ms) : 0;
                        playUriOnTablet(item.uri, isCtx, !isCtx ? (item.context_uri || null) : null, !!item.is_story, item.show_uri || null, posMs);
                      }
                    ));
                  });
                  if (totalPages > 1) {
                    const pager = document.createElement('div');
                    pager.className = 'pager';
                    const prevBtn = document.createElement('button');
                    prevBtn.textContent = '← Précédent';
                    prevBtn.disabled = recentPage <= 0;
                    prevBtn.onclick = () => { recentPage--; renderPlaylists(); };
                    const info = document.createElement('span');
                    info.className = 'pager-info';
                    info.textContent = 'Page ' + (recentPage + 1) + ' / ' + totalPages;
                    const nextBtn = document.createElement('button');
                    nextBtn.textContent = 'Suivant →';
                    nextBtn.disabled = recentPage >= totalPages - 1;
                    nextBtn.onclick = () => { recentPage++; renderPlaylists(); };
                    pager.appendChild(prevBtn);
                    pager.appendChild(info);
                    pager.appendChild(nextBtn);
                    list.appendChild(pager);
                  }
                  return;
                }

                if (activePlIdx === -1) {
                  if (storiesData.length > 0) {
                    const randBtn = document.createElement('button');
                    randBtn.className = 'tab action-tab story-action';
                    randBtn.textContent = 'Histoire au hasard';
                    randBtn.onclick = () => {
                      const pick = storiesData[Math.floor(Math.random() * storiesData.length)];
                      playUriOnTablet(pick.uri, pick.type === 'show', null, true, pick.show_uri);
                    };
                    tabs.appendChild(randBtn);
                  }
                  if (!storiesLoaded) {
                    const msg = document.createElement('div');
                    msg.className = 'empty-msg';
                    msg.textContent = 'Chargement des histoires pour enfants…';
                    list.appendChild(msg);
                    return;
                  }
                  if (storiesData.length === 0) {
                    const msg = document.createElement('div');
                    msg.className = 'empty-msg';
                    msg.textContent = 'Aucune histoire trouvée — vérifie ta connexion Spotify.';
                    list.appendChild(msg);
                    return;
                  }
                  // Trie les histoires : celles écoutées récemment en premier (selon l'historique local), puis les autres
                  const recentRank = new Map();
                  HISTORY_DATA.forEach((h, idx) => {
                    if (!h.is_story) return;
                    if (h.uri && !recentRank.has(h.uri)) recentRank.set(h.uri, idx);
                    if (h.show_uri && !recentRank.has(h.show_uri)) recentRank.set(h.show_uri, idx);
                  });
                  const sortedStories = storiesData.map((st, origIdx) => {
                    const r1 = recentRank.has(st.uri) ? recentRank.get(st.uri) : 999999;
                    const r2 = (st.show_uri && recentRank.has(st.show_uri)) ? recentRank.get(st.show_uri) : 999999;
                    return { st, origIdx, rank: Math.min(r1, r2) };
                  }).sort((a, b) => (a.rank !== b.rank ? a.rank - b.rank : a.origIdx - b.origIdx));
                  sortedStories.forEach(entry => list.appendChild(buildStoryCard(entry.st)));
                  updateStoriesFooter(list);
                  return;
                }

                const cur = playlistsData[activePlIdx];
                if (!cur) return;
                const playAll = document.createElement('button');
                playAll.className = 'tab action-tab';
                playAll.textContent = '▶ Tout jouer';
                playAll.onclick = () => playUriOnTablet(cur.uri, true, null, false);
                tabs.appendChild(playAll);

                (cur.tracks || []).forEach(tr => list.appendChild(buildPlaylistTrackCard(tr, cur.uri)));
                if (!cur.tracks || cur.tracks.length === 0) {
                  const empty = document.createElement('div');
                  empty.className = 'empty-msg';
                  empty.textContent = 'Appuie sur « ▶ Tout jouer » pour lancer cette playlist.';
                  list.appendChild(empty);
                } else {
                  updatePlaylistFooter(list, activePlIdx);
                }
              }

              function buildPlaylistTrackCard(tr, contextUri) {
                return createTileCard(
                  tr.uri,
                  tr.name,
                  tr.subtitle,
                  tr.image,
                  DEFAULT_MUSIC_IMG,
                  '',
                  () => playUriOnTablet(tr.uri, false, contextUri, false)
                );
              }

              function updatePlaylistFooter(list, plIdx) {
                const old = document.getElementById('playlistFooter');
                if (old) old.remove();
                if (activePlIdx !== plIdx) return;
                const pl = playlistsData[plIdx];
                if (!pl || (!pl.has_more && !pl.loading)) return;
                const f = document.createElement('div');
                f.id = 'playlistFooter';
                f.className = 'empty-msg';
                f.style.padding = '14px 8px';
                if (pl.loading) {
                  f.textContent = 'Chargement d\'autres titres…';
                } else {
                  const btn = document.createElement('button');
                  btn.className = 'tab action-tab';
                  btn.textContent = 'Charger plus de titres';
                  btn.onclick = () => loadMorePlaylistTracks(plIdx);
                  f.appendChild(btn);
                }
                list.appendChild(f);
              }

              function loadMorePlaylistTracks(plIdx) {
                const pl = playlistsData[plIdx];
                if (!pl || pl.loading || !pl.has_more) return;
                pl.loading = true;
                const list = document.getElementById('tracks');
                if (activePlIdx === plIdx) updatePlaylistFooter(list, plIdx);
                const reqOffset = typeof pl.next_offset === 'number' ? pl.next_offset : (pl.tracks ? pl.tracks.length : 0);
                fetch('/playlist-tracks?s=' + encodeURIComponent(SECRET) + '&uri=' + encodeURIComponent(pl.uri) + '&offset=' + reqOffset)
                  .then(r => r.json())
                  .then(j => {
                    const incoming = j.tracks || [];
                    const added = [];
                    if (!pl.seenUris) {
                      pl.seenUris = new Set((pl.tracks || []).map(x => x.uri));
                    }
                    incoming.forEach(tr => {
                      if (tr && tr.uri && !pl.seenUris.has(tr.uri)) {
                        pl.seenUris.add(tr.uri);
                        pl.tracks.push(tr);
                        added.push(tr);
                      }
                    });
                    pl.next_offset = typeof j.next_offset === 'number' ? j.next_offset : (reqOffset + 40);
                    pl.has_more = !!j.has_more && incoming.length > 0;
                    pl.loading = false;
                    if (activePlIdx === plIdx) {
                      const footer = document.getElementById('playlistFooter');
                      added.forEach(tr => {
                        const card = buildPlaylistTrackCard(tr, pl.uri);
                        if (footer) list.insertBefore(card, footer);
                        else list.appendChild(card);
                      });
                      updatePlaylistFooter(list, plIdx);
                    }
                  })
                  .catch(() => {
                    pl.loading = false;
                    if (activePlIdx === plIdx) updatePlaylistFooter(list, plIdx);
                  });
              }

              function buildStoryCard(st) {
                const badge = st.type === 'show'
                  ? 'Podcast'
                  : (st.duration_min > 0 ? (st.duration_min + ' min') : 'Épisode');
                return createTileCard(
                  st.uri,
                  st.name,
                  st.subtitle,
                  st.image,
                  DEFAULT_STORY_IMG,
                  badge,
                  () => playUriOnTablet(st.uri, st.type === 'show', null, true, st.show_uri)
                );
              }

              function updateStoriesFooter(list) {
                const old = document.getElementById('storiesFooter');
                if (old) old.remove();
                if (activePlIdx !== -1) return;
                if (!storiesHasMore && !storiesLoading) return;
                const f = document.createElement('div');
                f.id = 'storiesFooter';
                f.className = 'empty-msg';
                f.style.padding = '14px 8px';
                if (storiesLoading) {
                  f.textContent = 'Chargement d\'autres histoires…';
                } else {
                  const btn = document.createElement('button');
                  btn.className = 'tab action-tab story-action';
                  btn.textContent = 'Charger plus d\'histoires';
                  btn.onclick = () => loadMoreStories();
                  f.appendChild(btn);
                }
                list.appendChild(f);
              }

              function loadMoreStories() {
                if (storiesLoading || !storiesHasMore) return;
                storiesLoading = true;
                const list = document.getElementById('tracks');
                if (activePlIdx === -1 && storiesLoaded) updateStoriesFooter(list);
                const reqOffset = storiesOffset;
                fetch('/stories?s=' + encodeURIComponent(SECRET) + '&offset=' + reqOffset)
                  .then(r => r.json())
                  .then(j => {
                    const incoming = j.stories || [];
                    const added = [];
                    incoming.forEach(st => {
                      if (st && st.uri && !seenStoryUris.has(st.uri)) {
                        seenStoryUris.add(st.uri);
                        storiesData.push(st);
                        added.push(st);
                      }
                    });
                    storiesOffset = typeof j.next_offset === 'number' ? j.next_offset : (reqOffset + 10);
                    storiesHasMore = !!j.has_more && incoming.length > 0;
                    const wasFirst = !storiesLoaded;
                    storiesLoaded = true;
                    storiesLoading = false;
                    if (activePlIdx === -1) {
                      if (wasFirst) {
                        renderPlaylists();
                      } else {
                        const footer = document.getElementById('storiesFooter');
                        added.forEach(st => {
                          const card = buildStoryCard(st);
                          if (footer) list.insertBefore(card, footer);
                          else list.appendChild(card);
                        });
                        updateStoriesFooter(list);
                      }
                    }
                  })
                  .catch(() => {
                    storiesLoaded = true;
                    storiesLoading = false;
                    if (activePlIdx === -1) updateStoriesFooter(list);
                  });
              }

              document.getElementById('tracks').addEventListener('scroll', function() {
                if (isPlayingNow && !isFullscreen) scheduleAutoFullscreenIfPlaying();
                if (this.scrollTop + this.clientHeight < this.scrollHeight - 280) return;
                if (activePlIdx === -1) {
                  if (storiesHasMore && !storiesLoading) loadMoreStories();
                } else if (activePlIdx >= 0) {
                  loadMorePlaylistTracks(activePlIdx);
                }
              });

              document.getElementById('tabs').addEventListener('pointerdown', function() {
                if (isPlayingNow && !isFullscreen) scheduleAutoFullscreenIfPlaying();
              });
              document.getElementById('tracks').addEventListener('pointerdown', function() {
                if (isPlayingNow && !isFullscreen) scheduleAutoFullscreenIfPlaying();
              });

              setInterval(() => {
                if (widevineWarmupPending || !isPlayingNow || !player || !player.getCurrentState) return;
                player.getCurrentState().then(st => {
                  if (!st || st.paused) return;
                  const tr = st.track_window && st.track_window.current_track;
                  if (!tr || !tr.uri) return;
                  postLastPlayed({
                    uri: tr.uri,
                    title: tr.name || currentTitle,
                    subtitle: ((tr.artists || []).map(a => a.name).join(', ')) || currentSubtitle,
                    context_uri: (st.context && st.context.uri) || currentContextUri,
                    show_uri: currentShowUri,
                    image_url: currentImage,
                    is_story: tr.uri.indexOf('spotify:episode:') === 0 || tr.uri.indexOf('spotify:show:') === 0 || tr.type === 'episode',
                    position_ms: Math.max(0, Math.round(st.position || 0)),
                    duration_ms: Math.max(0, Math.round(st.duration || 0))
                  }, false);
                }).catch(() => {});
              }, 20000);

              function ensureCatalogLoaded() {
                if (catalogLoaded) return;
                catalogLoaded = true;
                fetch('/playlists?s=' + encodeURIComponent(SECRET))
                  .then(r => r.json())
                  .then(j => { playlistsData = j.playlists || []; renderPlaylists(); })
                  .catch(() => { renderPlaylists(); });
                loadMoreStories();
              }

              if (!isBackgroundMode) {
                ensureCatalogLoaded();
              }
            </script>
            </body>
            </html>
            """;
    }

    private static async Task WriteHttpResponseAsync(Stream stream, int statusCode, string contentType, byte[] body, CancellationToken ct)
    {
        string reason = statusCode switch
        {
            200 => "OK",
            204 => "No Content",
            403 => "Forbidden",
            _ => "Not Found",
        };
        string hdr = $"HTTP/1.1 {statusCode} {reason}\r\nContent-Type: {contentType}\r\nContent-Length: {body.Length}\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n";
        byte[] hdrBytes = Encoding.ASCII.GetBytes(hdr);
        await stream.WriteAsync(hdrBytes, ct).ConfigureAwait(false);
        if (body.Length > 0) await stream.WriteAsync(body, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static Dictionary<string, string> ParseQueryString(string query)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(query)) return dict;
        foreach (string part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=');
            if (eq <= 0) continue;
            string k = Uri.UnescapeDataString(part[..eq]);
            string v = Uri.UnescapeDataString(part[(eq + 1)..]);
            dict[k] = v;
        }
        return dict;
    }

    private async Task<HttpResponseMessage> SendAuthedAsync(HttpMethod method, string url, string token, string? jsonBody, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(method, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (jsonBody is not null)
        {
            req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
        }
        return await _http.SendAsync(req, ct).ConfigureAwait(false);
    }

    private async Task<string?> FetchAccountDisplayNameAsync(string accessToken, CancellationToken ct)
    {
        try
        {
            using HttpResponseMessage resp = await SendAuthedAsync(HttpMethod.Get, "https://api.spotify.com/v1/me", accessToken, null, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;
            using JsonDocument doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            return TryGetStr(doc.RootElement, "display_name") ?? TryGetStr(doc.RootElement, "id");
        }
        catch
        {
            return null;
        }
    }

    private static void ExtractItems(JsonElement root, string section, string kind, List<MuseSpotifyItem> dest)
    {
        if (!root.TryGetProperty(section, out JsonElement sec) || sec.ValueKind != JsonValueKind.Object) return;
        if (!sec.TryGetProperty("items", out JsonElement arr) || arr.ValueKind != JsonValueKind.Array) return;
        foreach (JsonElement el in arr.EnumerateArray())
        {
            MuseSpotifyItem? item = ParseSingleItem(el, kind);
            if (item is not null) dest.Add(item);
        }
    }

    private static MuseSpotifyItem? ParseSingleItem(JsonElement el, string kind, string? fallbackShowUri = null)
    {
        if (el.ValueKind != JsonValueKind.Object) return null;
        string? uri = TryGetStr(el, "uri");
        string? name = TryGetStr(el, "name");
        if (string.IsNullOrWhiteSpace(uri) || string.IsNullOrWhiteSpace(name)) return null;

        string subtitle = "";
        string? imageUrl = null;
        string? showUri = null;
        string? releaseDate = TryGetStr(el, "release_date");
        int durMs = el.TryGetProperty("duration_ms", out JsonElement dEl) && dEl.TryGetInt32(out int d) ? d : 0;
        string? desc = TryGetStr(el, "description");

        if (kind == "track")
        {
            if (el.TryGetProperty("artists", out JsonElement artists) && artists.ValueKind == JsonValueKind.Array)
            {
                subtitle = string.Join(", ", artists.EnumerateArray().Select(a => TryGetStr(a, "name")).Where(s => !string.IsNullOrWhiteSpace(s)));
            }
            if (el.TryGetProperty("album", out JsonElement alb) && alb.ValueKind == JsonValueKind.Object)
            {
                imageUrl = ExtractFirstImage(alb);
            }
        }
        else if (kind == "episode")
        {
            if (el.TryGetProperty("show", out JsonElement showEl) && showEl.ValueKind == JsonValueKind.Object)
            {
                subtitle = TryGetStr(showEl, "name") ?? TryGetStr(showEl, "publisher") ?? "Podcast";
                showUri = NormalizeSpotifyUri(TryGetStr(showEl, "uri"));
            }
            showUri ??= NormalizeSpotifyUri(fallbackShowUri);
            imageUrl = ExtractFirstImage(el);
        }
        else if (kind == "show")
        {
            subtitle = TryGetStr(el, "publisher") ?? "Podcast";
            imageUrl = ExtractFirstImage(el);
        }
        else if (kind == "playlist")
        {
            if (el.TryGetProperty("owner", out JsonElement own) && own.ValueKind == JsonValueKind.Object)
            {
                subtitle = TryGetStr(own, "display_name") ?? "Playlist";
            }
            imageUrl = ExtractFirstImage(el);
        }
        else
        {
            imageUrl = ExtractFirstImage(el);
        }

        return new MuseSpotifyItem(uri, name, subtitle, kind, imageUrl, durMs, desc, showUri, releaseDate);
    }

    private static string? ExtractFirstImage(JsonElement obj)
    {
        if (!obj.TryGetProperty("images", out JsonElement imgs) || imgs.ValueKind != JsonValueKind.Array) return null;
        foreach (JsonElement img in imgs.EnumerateArray())
        {
            string? url = TryGetStr(img, "url");
            if (!string.IsNullOrWhiteSpace(url)) return url;
        }
        return null;
    }

    private static string? TryGetStr(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out JsonElement el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()?.Trim()
            : null;

    internal static string GeneratePkceVerifier() =>
        Base64UrlEncode(RandomNumberGenerator.GetBytes(48));

    internal static string ComputePkceChallenge(string verifier) =>
        Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

    private static string Base64UrlEncode(byte[] data) =>
        Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string NormalizeText(string input)
    {
        string decomposed = input.Trim().ToLowerInvariant().Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (char c in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
            sb.Append(char.IsLetterOrDigit(c) ? c : ' ');
        }
        return Regex.Replace(sb.ToString(), @"\s+", " ").Trim();
    }

    private MuseSpotifyConfig LoadConfig()
    {
        try
        {
            if (File.Exists(_configPath))
            {
                MuseSpotifyConfig? loaded = JsonSerializer.Deserialize<MuseSpotifyConfig>(File.ReadAllText(_configPath, Encoding.UTF8), JsonOpts);
                if (loaded is not null)
                {
                    loaded.DefaultPlaylistUris ??= new();
                    loaded.PlaylistNames = loaded.PlaylistNames is null
                        ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                        : new Dictionary<string, string>(loaded.PlaylistNames, StringComparer.OrdinalIgnoreCase);
                    if (loaded.DefaultPlaylistUris.Count == 0)
                    {
                        loaded.DefaultPlaylistUris.AddRange(DefaultMayssamPlaylists);
                    }
                    return loaded;
                }
            }
        }
        catch
        {
        }

        var fresh = new MuseSpotifyConfig
        {
            DefaultPlaylistUris = DefaultMayssamPlaylists.ToList(),
        };
        try
        {
            File.WriteAllText(_configPath, JsonSerializer.Serialize(fresh, JsonOpts), new UTF8Encoding(false));
        }
        catch
        {
        }
        return fresh;
    }

    private void SaveConfigLocked()
    {
        try
        {
            string tmp = _configPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_config, JsonOpts), new UTF8Encoding(false));
            File.Move(tmp, _configPath, overwrite: true);
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_serverLock)
        {
            try { _serverCts?.Cancel(); } catch { }
            try { _listener?.Stop(); } catch { }
            _listener = null;
            _serverCts?.Dispose();
            _serverCts = null;
        }
        _http.Dispose();
    }
}

/// <summary>
/// Machine à états pour la mise en pause automatique de Spotify pendant une discussion
/// avec Patate (réveil « Hey Patate » ou bouton Parler) et la reprise automatique à la fin.
/// </summary>
internal sealed class MuseSpotifyConversationDucking
{
    private readonly object _lock = new();
    private bool _isPlaying;
    private bool _pausedForConversation;

    public bool IsPlaying
    {
        get { lock (_lock) return _isPlaying; }
    }

    public bool ShouldResumeOnConversationEnd
    {
        get { lock (_lock) return _pausedForConversation; }
    }

    /// <summary>Met à jour l'état de lecture réel remonté par le lecteur Web Playback SDK.</summary>
    public void OnPlayerStateChanged(bool isPlaying)
    {
        lock (_lock)
        {
            _isPlaying = isPlaying;
            if (isPlaying)
            {
                _pausedForConversation = false;
            }
        }
    }

    /// <summary>
    /// Appelé au début d'une nouvelle discussion (wake word ou tap Parler).
    /// Retourne true si Spotify était en lecture et devra reprendre en fin de discussion.
    /// </summary>
    public bool BeginConversationPause(bool spotifyOpen)
    {
        lock (_lock)
        {
            if (!spotifyOpen)
            {
                _pausedForConversation = false;
                return false;
            }
            if (_isPlaying)
            {
                _pausedForConversation = true;
                return true;
            }
            return _pausedForConversation;
        }
    }

    /// <summary>Appelé quand Muse exécute un tool Spotify pendant la discussion.</summary>
    public void OnSpotifyToolAction(string action)
    {
        string a = (action ?? "").Trim().ToLowerInvariant();
        lock (_lock)
        {
            switch (a)
            {
                case "pause":
                    _isPlaying = false;
                    _pausedForConversation = false;
                    break;
                case "play":
                case "play_story":
                case "resume":
                case "next":
                case "previous":
                case "prev":
                    _isPlaying = true;
                    _pausedForConversation = false;
                    break;
                case "volume":
                    // Seul le volume a changé : on conserve la reprise auto en fin de discussion
                    break;
            }
        }
    }

    /// <summary>Appelé quand le minuteur 30 min met volontairement l'histoire en pause.</summary>
    public void OnStoryTimerAutoPause()
    {
        lock (_lock)
        {
            _isPlaying = false;
            _pausedForConversation = false;
        }
    }

    /// <summary>Appelé quand le lecteur Spotify est fermé.</summary>
    public void OnPlayerClosed()
    {
        lock (_lock)
        {
            _isPlaying = false;
            _pausedForConversation = false;
        }
    }

    /// <summary>
    /// Consomme l'intention de reprise en fin de discussion.
    /// Retourne true si et seulement si Spotify doit reprendre maintenant.
    /// </summary>
    public bool ConsumeResumeOnConversationEnd(bool spotifyOpen)
    {
        lock (_lock)
        {
            if (!_pausedForConversation) return false;
            _pausedForConversation = false;
            return spotifyOpen;
        }
    }
}
