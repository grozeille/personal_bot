using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MuseTablet.Muse;

internal sealed class MuseTvSuggestion
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Platform { get; set; } = "netflix"; // "netflix" | "crunchyroll"
    public string Url { get; set; } = "";
    public string? PosterUrl { get; set; }
    public string SummaryFr { get; set; } = "";
    public string? EpisodeNote { get; set; }
    public string AudioLanguage { get; set; } = "VF";
    public DateTime AddedUtc { get; set; } = DateTime.UtcNow;
    public DateTime? PresentedUtc { get; set; }
    public DateTime? DismissedUtc { get; set; }
}

internal sealed class MuseAnimeWatchState
{
    public List<string> LikedShows { get; set; } = new();
    public List<string> DislikedShows { get; set; } = new();
    public List<MuseTvSuggestion> Suggestions { get; set; } = new();
    public DateTime? LastSilentCheckUtc { get; set; }
    public DateTime? LastYouTubeInterventionUtc { get; set; }
    public string? LastYouTubeVideoKey { get; set; }
}

/// <summary>
/// Persistance locale des goûts de Mayssam (dessins animés / anime VF sur Netflix & Crunchyroll Canada),
/// historique des suggestions déjà mentionnées (jamais répétées deux fois) et cooldown anti-spam YouTube.
/// </summary>
internal sealed class MuseAnimeWatchStore
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static readonly string[] DefaultLikedShows =
    {
        "Demon Slayer",
        "The Apothecary Diaries (Les Carnets de l'apothicaire)",
        "Sœurs de sort",
        "SPY x FAMILY",
    };

    private readonly object _lock = new();
    private readonly string _filePath;
    private MuseAnimeWatchState _state;

    public MuseAnimeWatchStore(string? stateDirectory = null)
    {
        string dir = string.IsNullOrWhiteSpace(stateDirectory)
            ? MuseCredentialStore.DefaultStateDirectory
            : stateDirectory.Trim();
        Directory.CreateDirectory(dir);
        _filePath = Path.Combine(dir, "anime-watch.json");
        _state = LoadOrCreate();
    }

    public string FilePath => _filePath;

    public IReadOnlyList<string> GetLikedShows()
    {
        lock (_lock) return _state.LikedShows.ToList();
    }

    public IReadOnlyList<string> GetDislikedShows()
    {
        lock (_lock) return _state.DislikedShows.ToList();
    }

    public IReadOnlyList<MuseTvSuggestion> GetActiveSuggestions(bool onlyUnpresented = false)
    {
        lock (_lock)
        {
            return _state.Suggestions
                .Where(s => s.DismissedUtc is null
                            && !IsInList(_state.DislikedShows, s.Title)
                            && (!onlyUnpresented || s.PresentedUtc is null))
                .OrderByDescending(s => s.AddedUtc)
                .ToList();
        }
    }

    public bool IsDueForSilentDailyCheck(DateTime nowUtc)
    {
        lock (_lock)
        {
            return _state.LastSilentCheckUtc is null
                || (nowUtc - _state.LastSilentCheckUtc.Value) >= TimeSpan.FromHours(20);
        }
    }

    public void MarkSilentCheckStarted(DateTime nowUtc)
    {
        lock (_lock)
        {
            _state.LastSilentCheckUtc = nowUtc;
            SaveLocked();
        }
    }

    public bool CanTriggerYouTubeIntervention(string videoKey, DateTime nowUtc, TimeSpan cooldown)
    {
        lock (_lock)
        {
            if (string.Equals(_state.LastYouTubeVideoKey, videoKey, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            if (_state.LastYouTubeInterventionUtc is DateTime last && (nowUtc - last) < cooldown)
            {
                return false;
            }
            return true;
        }
    }

    public void RecordYouTubeIntervention(string videoKey, DateTime nowUtc)
    {
        lock (_lock)
        {
            _state.LastYouTubeVideoKey = videoKey;
            _state.LastYouTubeInterventionUtc = nowUtc;
            SaveLocked();
        }
    }

    public (bool Added, string Message, MuseTvSuggestion? Item) SaveSuggestion(
        string title,
        string platform,
        string url,
        string summaryFr,
        string? posterUrl = null,
        string? episodeNote = null)
    {
        string cleanTitle = title.Trim();
        if (cleanTitle.Length == 0)
        {
            return (false, "Titre manquant.", null);
        }

        if (!MuseAndroidTvAdbClient.TryValidateStreamingUrl(url, platform, out string normUrl, out string normPlatform, out _, out string err))
        {
            return (false, err, null);
        }

        lock (_lock)
        {
            if (IsInList(_state.DislikedShows, cleanTitle))
            {
                return (false, $"« {cleanTitle} » fait partie des titres refusés par Mayssam — ignoré.", null);
            }

            string key = NormalizeKey(cleanTitle);
            MuseTvSuggestion? existing = _state.Suggestions.FirstOrDefault(s =>
                NormalizeKey(s.Title) == key
                || string.Equals(s.Url, normUrl, StringComparison.OrdinalIgnoreCase));

            if (existing is not null)
            {
                bool isNewEpisode = !string.IsNullOrWhiteSpace(episodeNote)
                    && !string.Equals(existing.EpisodeNote?.Trim(), episodeNote.Trim(), StringComparison.OrdinalIgnoreCase);

                existing.Url = normUrl;
                existing.Platform = normPlatform;
                if (!string.IsNullOrWhiteSpace(summaryFr)) existing.SummaryFr = summaryFr.Trim();
                if (!string.IsNullOrWhiteSpace(posterUrl)) existing.PosterUrl = posterUrl.Trim();
                if (isNewEpisode)
                {
                    existing.EpisodeNote = episodeNote!.Trim();
                    existing.AddedUtc = DateTime.UtcNow;
                    existing.PresentedUtc = null; // Nouvel épisode -> redevient "nouveau"
                    existing.DismissedUtc = null;
                }
                SaveLocked();
                return (true, isNewEpisode
                    ? $"Nouvel épisode enregistré pour « {existing.Title} » ({existing.EpisodeNote})."
                    : $"Suggestion « {existing.Title} » déjà connue (ne sera pas répétée).", existing);
            }

            var item = new MuseTvSuggestion
            {
                Id = MakeSlug(cleanTitle),
                Title = cleanTitle,
                Platform = normPlatform,
                Url = normUrl,
                PosterUrl = string.IsNullOrWhiteSpace(posterUrl) ? null : posterUrl.Trim(),
                SummaryFr = string.IsNullOrWhiteSpace(summaryFr) ? "Disponible en français (VF)." : summaryFr.Trim(),
                EpisodeNote = string.IsNullOrWhiteSpace(episodeNote) ? null : episodeNote.Trim(),
                AudioLanguage = "VF",
                AddedUtc = DateTime.UtcNow,
            };

            _state.Suggestions.Insert(0, item);
            if (_state.Suggestions.Count > 25)
            {
                _state.Suggestions.RemoveRange(25, _state.Suggestions.Count - 25);
            }
            SaveLocked();
            return (true, $"Suggestion VF « {item.Title} » ({item.Platform}) enregistrée.", item);
        }
    }

    public void MarkPresented(IEnumerable<string> idsOrTitles, DateTime nowUtc)
    {
        var keys = idsOrTitles
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(NormalizeKey)
            .ToHashSet(StringComparer.Ordinal);
        if (keys.Count == 0) return;

        lock (_lock)
        {
            bool changed = false;
            foreach (MuseTvSuggestion s in _state.Suggestions)
            {
                if (s.PresentedUtc is null && (keys.Contains(NormalizeKey(s.Id)) || keys.Contains(NormalizeKey(s.Title))))
                {
                    s.PresentedUtc = nowUtc;
                    changed = true;
                }
            }
            if (changed) SaveLocked();
        }
    }

    public string RecordPreference(string title, bool liked)
    {
        string clean = title.Trim();
        if (clean.Length == 0) return "Titre manquant.";

        lock (_lock)
        {
            string key = NormalizeKey(clean);
            if (liked)
            {
                _state.DislikedShows.RemoveAll(x => NormalizeKey(x) == key);
                if (!IsInList(_state.LikedShows, clean)) _state.LikedShows.Add(clean);
            }
            else
            {
                _state.LikedShows.RemoveAll(x => NormalizeKey(x) == key);
                if (!IsInList(_state.DislikedShows, clean)) _state.DislikedShows.Add(clean);
                foreach (MuseTvSuggestion s in _state.Suggestions.Where(x => NormalizeKey(x.Title) == key || NormalizeKey(x.Id) == key))
                {
                    s.DismissedUtc = DateTime.UtcNow;
                }
            }
            SaveLocked();
            return liked
                ? $"Noté ! Mayssam aime « {clean} »."
                : $"Noté ! « {clean} » ne sera plus proposé à Mayssam.";
        }
    }

    public string BuildProfileSummaryForPrompt()
    {
        lock (_lock)
        {
            string likes = _state.LikedShows.Count > 0 ? string.Join(", ", _state.LikedShows) : "aucun";
            string dislikes = _state.DislikedShows.Count > 0 ? string.Join(", ", _state.DislikedShows) : "aucun";
            string already = _state.Suggestions.Count > 0
                ? string.Join(", ", _state.Suggestions.Take(12).Select(s => string.IsNullOrWhiteSpace(s.EpisodeNote) ? s.Title : $"{s.Title} ({s.EpisodeNote})"))
                : "aucun";
            return $"Aimés : {likes}. Refusés (NE PAS proposer) : {dislikes}. Déjà connus/proposés : {already}.";
        }
    }

    /// <summary>
    /// Génère une belle page HTML tactile plein écran pour présenter les suggestions VF avec boutons 1-tap
    /// (« Télé du bas », « Télé du haut », « Je n'aime pas », « Plus tard ») reliés à window.patate.action(...).
    /// </summary>
    public static string BuildSuggestionsHtml(IReadOnlyList<MuseTvSuggestion> suggestions, IReadOnlyList<MuseCastDevice> tvs)
    {
        var sb = new StringBuilder();
        sb.Append("""
            <!DOCTYPE html>
            <html lang="fr">
            <head>
            <meta charset="utf-8">
            <meta name="viewport" content="width=device-width,initial-scale=1,user-scalable=no">
            <style>
              * { box-sizing: border-box; -webkit-tap-highlight-color: transparent; }
              body {
                margin: 0; padding: 16px 20px 28px;
                background: radial-gradient(circle at top, #121d38 0%, #070b14 75%);
                color: #f4f7ff; font-family: 'Segoe UI', system-ui, sans-serif;
                user-select: none;
              }
              h1 { margin: 0 0 6px; font-size: 24px; font-weight: 700; color: #7ce8ff; }
              .sub { margin: 0 0 16px; font-size: 14px; color: #9eb3d6; }
              .grid { display: flex; flex-direction: column; gap: 16px; }
              .card {
                display: flex; gap: 16px; padding: 14px;
                background: rgba(20, 31, 56, 0.92);
                border: 1px solid rgba(110, 210, 255, 0.25);
                border-radius: 18px;
                box-shadow: 0 10px 28px rgba(0,0,0,0.45);
              }
              .poster {
                width: 112px; min-width: 112px; height: 160px; border-radius: 12px;
                object-fit: cover; background: linear-gradient(135deg, #253b6e, #121a30);
                display: flex; align-items: center; justify-content: center;
                font-size: 36px; font-weight: 800; color: #7ce8ff; text-align: center;
              }
              .info { flex: 1; display: flex; flex-direction: column; gap: 8px; min-width: 0; }
              .top { display: flex; align-items: center; gap: 8px; flex-wrap: wrap; }
              .title { font-size: 20px; font-weight: 700; color: #ffffff; }
              .badge {
                padding: 3px 9px; border-radius: 999px; font-size: 12px; font-weight: 700; letter-spacing: 0.4px;
              }
              .netflix { background: #e50914; color: #fff; }
              .crunchyroll { background: #f47521; color: #111; }
              .vf { background: #1e9e62; color: #fff; }
              .ep { background: #36508a; color: #e2eeff; }
              .summary { font-size: 14px; line-height: 1.4; color: #cfe0ff; }
              .actions { display: flex; flex-wrap: wrap; gap: 8px; margin-top: auto; padding-top: 6px; }
              button {
                border: none; border-radius: 12px; padding: 11px 14px;
                font-size: 14px; font-weight: 700; cursor: pointer;
                transition: transform 0.08s ease, opacity 0.15s ease;
              }
              button:active { transform: scale(0.96); }
              .btn-tv { background: linear-gradient(135deg, #1ea7e1, #276ef1); color: #fff; }
              .btn-nope { background: rgba(255, 92, 108, 0.18); color: #ff9ba6; border: 1px solid rgba(255,92,108,0.4); }
              .btn-later { background: rgba(255,255,255,0.09); color: #d5e2ff; }
              .toast {
                position: fixed; bottom: 16px; left: 50%; transform: translateX(-50%);
                background: #142847; border: 1px solid #4ecbff; color: #fff;
                padding: 10px 18px; border-radius: 999px; font-size: 14px; font-weight: 600;
                display: none; z-index: 99; box-shadow: 0 8px 24px rgba(0,0,0,0.6);
              }
              .empty {
                padding: 32px; text-align: center; border-radius: 18px;
                background: rgba(20, 31, 56, 0.7); color: #b7cbec; font-size: 16px;
              }
            </style>
            </head>
            <body>
            <h1>Dessins animés VF pour toi</h1>
            <p class="sub">En français sur Netflix et Crunchyroll (Canada) — touche une télé pour lancer !</p>
            <div class="grid">
            """);

        // Préfère Télé du bas et Télé du haut comme boutons rapides
        var tvButtons = new List<string>();
        foreach (string preferred in new[] { "Télé du bas", "Télé du haut" })
        {
            if (tvs.Any(t => string.Equals(t.Name, preferred, StringComparison.OrdinalIgnoreCase)))
            {
                tvButtons.Add(preferred);
            }
        }
        if (tvButtons.Count == 0)
        {
            tvButtons.Add("Télé du bas");
            tvButtons.Add("Télé du haut");
        }

        if (suggestions.Count == 0)
        {
            sb.Append("""<div class="empty">Aucune nouvelle suggestion VF en attente pour l'instant. Demande à Patate de chercher !</div>""");
        }
        else
        {
            int idx = 0;
            foreach (MuseTvSuggestion s in suggestions.Take(6))
            {
                idx++;
                string cardId = $"card-{idx}";
                string titleHtml = System.Net.WebUtility.HtmlEncode(s.Title);
                string summaryHtml = System.Net.WebUtility.HtmlEncode(s.SummaryFr);
                string platClass = string.Equals(s.Platform, "crunchyroll", StringComparison.OrdinalIgnoreCase) ? "crunchyroll" : "netflix";
                string platLabel = platClass == "crunchyroll" ? "Crunchyroll" : "Netflix";
                string epHtml = string.IsNullOrWhiteSpace(s.EpisodeNote)
                    ? ""
                    : $"<span class=\"badge ep\">{System.Net.WebUtility.HtmlEncode(s.EpisodeNote)}</span>";

                sb.Append($"<div class=\"card\" id=\"{cardId}\">");
                if (!string.IsNullOrWhiteSpace(s.PosterUrl) && s.PosterUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    string posterEsc = System.Net.WebUtility.HtmlEncode(s.PosterUrl);
                    sb.Append($"<img class=\"poster\" src=\"{posterEsc}\" alt=\"{titleHtml}\" onerror=\"this.style.display='none'\">");
                }
                else
                {
                    string initials = s.Title.Length > 0 ? System.Net.WebUtility.HtmlEncode(s.Title[..1].ToUpperInvariant()) : "★";
                    sb.Append($"<div class=\"poster\">{initials}</div>");
                }

                sb.Append("<div class=\"info\">");
                sb.Append($"<div class=\"top\"><span class=\"title\">{titleHtml}</span><span class=\"badge {platClass}\">{platLabel}</span><span class=\"badge vf\">VF</span>{epHtml}</div>");
                sb.Append($"<div class=\"summary\">{summaryHtml}</div>");
                sb.Append("<div class=\"actions\">");

                string jsTitle = JsonSerializer.Serialize(s.Title);
                string jsPlatform = JsonSerializer.Serialize(s.Platform);
                string jsUrl = JsonSerializer.Serialize(s.Url);

                foreach (string tvName in tvButtons)
                {
                    string jsTv = JsonSerializer.Serialize(tvName);
                    string tvHtml = System.Net.WebUtility.HtmlEncode(tvName);
                    sb.Append($"<button class=\"btn-tv\" onclick='launchShow({jsTv},{jsPlatform},{jsUrl},{jsTitle})'>▶ {tvHtml}</button>");
                }
                sb.Append($"<button class=\"btn-nope\" onclick='dislikeShow({jsTitle},\"{cardId}\")'>✕ Je n&apos;aime pas</button>");
                sb.Append("<button class=\"btn-later\" onclick='window.patate && window.patate.close()'>Plus tard</button>");
                sb.Append("</div></div></div>");
            }
        }

        sb.Append("""
            </div>
            <div class="toast" id="toast"></div>
            <script>
              function showToast(msg) {
                var t = document.getElementById('toast');
                t.textContent = msg;
                t.style.display = 'block';
                clearTimeout(window._toastTimer);
                window._toastTimer = setTimeout(function(){ t.style.display = 'none'; }, 3200);
              }
              function launchShow(device, platform, url, title) {
                showToast('Lancement de ' + title + ' sur ' + device + '...');
                if (window.patate && window.patate.action) {
                  window.patate.action('tv_launch', { device: device, platform: platform, url: url, title: title });
                }
              }
              function dislikeShow(title, cardId) {
                var el = document.getElementById(cardId);
                if (el) el.style.display = 'none';
                showToast('Noté ! Je ne proposerai plus ' + title + '.');
                if (window.patate && window.patate.action) {
                  window.patate.action('tv_dislike', { title: title });
                }
              }
            </script>
            </body>
            </html>
            """);

        return sb.ToString();
    }

    private MuseAnimeWatchState LoadOrCreate()
    {
        try
        {
            if (File.Exists(_filePath))
            {
                MuseAnimeWatchState? loaded = JsonSerializer.Deserialize<MuseAnimeWatchState>(File.ReadAllText(_filePath), JsonOpts);
                if (loaded is not null)
                {
                    loaded.LikedShows ??= new();
                    loaded.DislikedShows ??= new();
                    loaded.Suggestions ??= new();
                    if (loaded.LikedShows.Count == 0)
                    {
                        loaded.LikedShows.AddRange(DefaultLikedShows);
                    }
                    return loaded;
                }
            }
        }
        catch
        {
        }

        var fresh = new MuseAnimeWatchState
        {
            LikedShows = DefaultLikedShows.ToList(),
        };
        try
        {
            File.WriteAllText(_filePath, JsonSerializer.Serialize(fresh, JsonOpts));
        }
        catch
        {
        }
        return fresh;
    }

    private void SaveLocked()
    {
        try
        {
            string tmp = _filePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_state, JsonOpts));
            File.Move(tmp, _filePath, overwrite: true);
        }
        catch
        {
        }
    }

    private static bool IsInList(List<string> list, string value)
    {
        string key = NormalizeKey(value);
        return list.Any(x => NormalizeKey(x) == key);
    }

    internal static string NormalizeKey(string input)
    {
        string decomposed = input.Trim().ToLowerInvariant().Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (char c in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
            if (char.IsLetterOrDigit(c)) sb.Append(c);
        }
        return sb.ToString();
    }

    private static string MakeSlug(string input)
    {
        string key = NormalizeKey(input);
        return key.Length > 32 ? key[..32] : (key.Length == 0 ? "show" : key);
    }
}
