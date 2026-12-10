using System.Globalization;
using System.Text.Json;
using LocalVoiceServer.Llm;

namespace LocalVoiceServer.Charm;

/// <summary>
/// BackgroundService ASP.NET Core vérifiant toutes les 10 s les tâches proactives échues
/// (reminder, weather_watch, web_research), respectant les heures calmes (Quiet Hours),
/// diffusant proactive_ping sur /charm/events et réveillant CharmAvatarServer (:9060).
/// </summary>
public sealed class ProactiveTaskRunner : BackgroundService
{
    private readonly CharmTaskStore _store;
    private readonly CharmEventsHub _eventsHub;
    private readonly ICharmAvatarBridge _avatarBridge;
    private readonly CharmServerOptions _options;
    private readonly ILlmClient? _llm;
    private readonly Func<string, CancellationToken, Task<string>> _httpGet;
    private readonly Func<DateTime> _localNowProvider;
    private readonly ILogger<ProactiveTaskRunner>? _logger;

    public ProactiveTaskRunner(
        CharmTaskStore store,
        CharmEventsHub eventsHub,
        ICharmAvatarBridge avatarBridge,
        VoiceServerConfig config,
        ILlmClient? llm = null,
        HttpClient? httpClient = null,
        ILogger<ProactiveTaskRunner>? logger = null,
        Func<string, CancellationToken, Task<string>>? httpGetOverride = null,
        Func<DateTime>? localNowProvider = null)
    {
        _store = store;
        _eventsHub = eventsHub;
        _avatarBridge = avatarBridge;
        _options = config.Charm;
        _llm = llm;
        _logger = logger;
        _localNowProvider = localNowProvider ?? (() => DateTime.Now);

        if (httpGetOverride is not null)
        {
            _httpGet = httpGetOverride;
        }
        else
        {
            HttpClient client = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            _httpGet = async (url, ct) =>
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.UserAgent.ParseAdd("MuseCharm/1.0 (personal companion)");
                using HttpResponseMessage resp = await client.SendAsync(req, ct).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();
                return await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            };
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        TimeSpan poll = TimeSpan.FromSeconds(Math.Clamp(_options.PollIntervalSeconds, 1, 60));
        _logger?.LogInformation("ProactiveTaskRunner démarré (poll={Sec}s, quiet={Start}-{End}).",
            poll.TotalSeconds, _options.QuietHoursStart, _options.QuietHoursEnd);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ProcessDueTasksOnceAsync(DateTime.UtcNow, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "ProactiveTaskRunner : erreur de cycle.");
            }

            try
            {
                await Task.Delay(poll, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>Exécute immédiatement toutes les tâches échues à <paramref name="utcNow"/> (testable directement).</summary>
    public async Task<int> ProcessDueTasksOnceAsync(DateTime utcNow, CancellationToken ct = default)
    {
        IReadOnlyList<CharmTask> due = _store.ClaimDueTasks(utcNow);
        if (due.Count == 0)
        {
            return 0;
        }

        bool quietNow = QuietHoursEvaluator.IsQuietTime(
            TimeOnly.FromDateTime(_localNowProvider()),
            _options.QuietHoursStart,
            _options.QuietHoursEnd);

        int executed = 0;
        foreach (CharmTask task in due)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                string spoken = task.Kind switch
                {
                    "weather_watch" => await RunWeatherWatchAsync(task, ct).ConfigureAwait(false),
                    "web_research" => await RunWebResearchAsync(task, ct).ConfigureAwait(false),
                    _ => BuildReminderMessage(task),
                };

                _store.MarkCompleted(task.Id, spoken);
                executed++;

                // Heures calmes : aucun son ni auto_speak, seul le badge discret s'affiche.
                bool autoSpeak = !quietNow && task.AutoSpeak;
                string? sound = quietNow ? null : (string.IsNullOrWhiteSpace(task.Sound) ? "giggle" : task.Sound);
                string emotion = string.IsNullOrWhiteSpace(task.Emotion) ? "happy" : task.Emotion;

                await _eventsHub.BroadcastProactivePingAsync(
                    id: $"evt_{task.Id}",
                    kind: task.Kind,
                    title: string.IsNullOrWhiteSpace(task.Title) ? "Rappel" : task.Title,
                    spokenSummary: spoken,
                    emotion: emotion,
                    sound: sound,
                    autoSpeak: autoSpeak,
                    ct: ct).ConfigureAwait(false);

                await _eventsHub.BroadcastTasksUpdatedAsync(_store.ListTasks(activeOnly: true), ct).ConfigureAwait(false);
                await _avatarBridge.SendAlertAsync(active: true, kind: task.Kind, priority: quietNow ? "low" : "normal", ct: ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger?.LogWarning(ex, "Échec exécution tâche proactive {Id} ({Kind}).", task.Id, task.Kind);
                _store.MarkFailed(task.Id, ex.Message);
            }
        }
        return executed;
    }

    private static string BuildReminderMessage(CharmTask task)
    {
        if (!string.IsNullOrWhiteSpace(task.SpokenMessage))
        {
            return task.SpokenMessage.Trim();
        }
        return $"Coucou ! C'est l'heure de ton rappel : {task.Title}.";
    }

    private async Task<string> RunWeatherWatchAsync(CharmTask task, CancellationToken ct)
    {
        string city = string.IsNullOrWhiteSpace(task.City) ? "Paris" : task.City.Trim();
        try
        {
            string geoJson = await _httpGet(
                $"https://geocoding-api.open-meteo.com/v1/search?name={Uri.EscapeDataString(city)}&count=1&language=fr&format=json",
                ct).ConfigureAwait(false);

            using var geoDoc = JsonDocument.Parse(geoJson);
            if (!geoDoc.RootElement.TryGetProperty("results", out JsonElement results)
                || results.GetArrayLength() == 0)
            {
                return $"Je n'ai pas trouvé la météo pour {city}.";
            }

            JsonElement first = results[0];
            double lat = first.GetProperty("latitude").GetDouble();
            double lon = first.GetProperty("longitude").GetDouble();
            string resolvedCity = first.TryGetProperty("name", out JsonElement n) ? n.GetString() ?? city : city;

            string fcUrl = string.Format(
                CultureInfo.InvariantCulture,
                "https://api.open-meteo.com/v1/forecast?latitude={0:F4}&longitude={1:F4}&current=temperature_2m,apparent_temperature,precipitation,weather_code&timezone=auto",
                lat, lon);
            string fcJson = await _httpGet(fcUrl, ct).ConfigureAwait(false);
            using var fcDoc = JsonDocument.Parse(fcJson);
            JsonElement cur = fcDoc.RootElement.GetProperty("current");
            double temp = cur.GetProperty("temperature_2m").GetDouble();
            double feels = cur.TryGetProperty("apparent_temperature", out JsonElement fEl) ? fEl.GetDouble() : temp;
            double rain = cur.TryGetProperty("precipitation", out JsonElement pEl) ? pEl.GetDouble() : 0.0;

            string rainNote = rain > 0.1 ? "Il pleut un peu, pense à prendre un parapluie !" : "Pas de pluie pour l'instant.";
            return $"Point météo pour {resolvedCity} : il fait {Math.Round(temp)} degrés, ressenti {Math.Round(feels)}. {rainNote}";
        }
        catch
        {
            return $"Je n'ai pas réussi à vérifier la météo pour {city} pour le moment.";
        }
    }

    private async Task<string> RunWebResearchAsync(CharmTask task, CancellationToken ct)
    {
        string query = string.IsNullOrWhiteSpace(task.Query) ? task.Title : task.Query.Trim();
        if (string.IsNullOrWhiteSpace(query))
        {
            return "Ta recherche est prête, mais je n'avais pas de sujet précis.";
        }

        string? rawExtract = await FetchWikipediaIntroAsync(query, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(rawExtract))
        {
            return $"J'ai cherché des infos sur {query}, mais je n'ai rien trouvé de concluant.";
        }

        // Synthèse courte par le LLM si disponible (sinon extrait brut proprement tronqué).
        if (_llm is not null)
        {
            try
            {
                var req = new LlmRequest(
                    SystemPrompt: "Résume ces informations en 2 phrases très simples, vivantes et en français pour une annonce vocale.",
                    Messages: new[] { new LlmMessage("user", $"Sujet : {query}\n\nInformations :\n{rawExtract}") },
                    Tools: Array.Empty<ToolDeclaration>());
                LlmResponse resp = await _llm.CompleteAsync(req, ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(resp.Text))
                {
                    return resp.Text.Trim();
                }
            }
            catch
            {
            }
        }

        string trimmed = rawExtract.Length > 260 ? rawExtract[..260].TrimEnd() + "…" : rawExtract;
        return $"J'ai trouvé des infos sur {query} : {trimmed}";
    }

    private async Task<string?> FetchWikipediaIntroAsync(string query, CancellationToken ct)
    {
        const string api = "https://fr.wikipedia.org/w/api.php";
        try
        {
            string direct = await _httpGet(
                $"{api}?action=query&format=json&prop=extracts&exintro&explaintext&redirects=1&titles={Uri.EscapeDataString(query)}",
                ct).ConfigureAwait(false);
            string? extract = ExtractWikiText(direct);
            if (!string.IsNullOrWhiteSpace(extract))
            {
                return extract;
            }

            string open = await _httpGet(
                $"{api}?action=opensearch&search={Uri.EscapeDataString(query)}&limit=1&namespace=0&format=json",
                ct).ConfigureAwait(false);
            using var openDoc = JsonDocument.Parse(open);
            if (openDoc.RootElement.ValueKind == JsonValueKind.Array && openDoc.RootElement.GetArrayLength() >= 2)
            {
                JsonElement titles = openDoc.RootElement[1];
                if (titles.GetArrayLength() > 0 && titles[0].GetString() is { Length: > 0 } title)
                {
                    string page = await _httpGet(
                        $"{api}?action=query&format=json&prop=extracts&exintro&explaintext&redirects=1&titles={Uri.EscapeDataString(title)}",
                        ct).ConfigureAwait(false);
                    return ExtractWikiText(page);
                }
            }
        }
        catch
        {
        }
        return null;
    }

    private static string? ExtractWikiText(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("query", out JsonElement q)
                || !q.TryGetProperty("pages", out JsonElement pages))
            {
                return null;
            }
            foreach (JsonProperty p in pages.EnumerateObject())
            {
                if (p.Value.TryGetProperty("extract", out JsonElement ext) && ext.GetString() is { Length: > 0 } txt)
                {
                    return txt.Trim();
                }
            }
        }
        catch
        {
        }
        return null;
    }
}
