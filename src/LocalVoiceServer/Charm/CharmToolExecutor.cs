using System.Globalization;
using System.Text.Json;
using LocalVoiceServer.Llm;
using LocalVoiceServer.Protocol;

namespace LocalVoiceServer.Charm;

/// <summary>
/// Exécute côté PC les outils LLM Muse Charm :
/// schedule_reminder, create_research_task, list_tasks, cancel_task, customize_avatar, request_user_approval.
/// </summary>
public sealed class CharmToolExecutor
{
    private static readonly HashSet<string> ServerSideTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "schedule_reminder",
        "create_research_task",
        "list_tasks",
        "cancel_task",
        "customize_avatar",
        "request_user_approval",
    };

    private readonly CharmTaskStore _store;
    private readonly ApprovalManager _approvals;
    private readonly CharmEventsHub _eventsHub;
    private readonly ICharmAvatarBridge _avatarBridge;

    public CharmToolExecutor(
        CharmTaskStore store,
        ApprovalManager approvals,
        CharmEventsHub eventsHub,
        ICharmAvatarBridge avatarBridge)
    {
        _store = store;
        _approvals = approvals;
        _eventsHub = eventsHub;
        _avatarBridge = avatarBridge;
    }

    public bool IsServerTool(string name) => ServerSideTools.Contains(name);

    public async Task<ClientToolResponse> ExecuteAsync(LlmToolCall call, CancellationToken ct)
    {
        string name = call.Name.Trim().ToLowerInvariant();
        string result = name switch
        {
            "schedule_reminder" => await HandleScheduleReminderAsync(call.Args, ct).ConfigureAwait(false),
            "create_research_task" => await HandleCreateResearchTaskAsync(call.Args, ct).ConfigureAwait(false),
            "list_tasks" => HandleListTasks(),
            "cancel_task" => await HandleCancelTaskAsync(call.Args, ct).ConfigureAwait(false),
            "customize_avatar" => await HandleCustomizeAvatarAsync(call.Args, ct).ConfigureAwait(false),
            "request_user_approval" => await HandleRequestUserApprovalAsync(call.Args, ct).ConfigureAwait(false),
            _ => $"Outil Charm inconnu : {call.Name}.",
        };
        return new ClientToolResponse(call.Id, call.Name, result, Array.Empty<byte[]>());
    }

    private async Task<string> HandleScheduleReminderAsync(IReadOnlyDictionary<string, object?> args, CancellationToken ct)
    {
        string title = GetString(args, "title") ?? "Rappel";
        string spoken = GetString(args, "spoken_message") ?? $"Coucou ! N'oublie pas : {title}.";
        double? delayMin = GetDouble(args, "delay_minutes");
        string? atIso = GetString(args, "at_iso");

        DateTime dueUtc;
        if (delayMin is { } mins and > 0)
        {
            dueUtc = DateTime.UtcNow.AddMinutes(mins);
        }
        else if (!string.IsNullOrWhiteSpace(atIso)
            && DateTimeOffset.TryParse(atIso, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out DateTimeOffset parsed))
        {
            dueUtc = parsed.UtcDateTime;
        }
        else
        {
            dueUtc = DateTime.UtcNow.AddMinutes(5);
        }

        CharmTask created = _store.AddTask(new CharmTask
        {
            Kind = "reminder",
            Title = title,
            SpokenMessage = spoken,
            DueAtUtc = dueUtc,
            Emotion = "happy",
            Sound = "giggle",
        });
        await _eventsHub.BroadcastTasksUpdatedAsync(_store.ListTasks(activeOnly: true), ct).ConfigureAwait(false);
        string localHour = dueUtc.ToLocalTime().ToString("HH'h'mm", CultureInfo.InvariantCulture);
        return $"Rappel '{created.Title}' programmé pour {localHour} (id {created.Id}).";
    }

    private async Task<string> HandleCreateResearchTaskAsync(IReadOnlyDictionary<string, object?> args, CancellationToken ct)
    {
        string query = GetString(args, "query") ?? "";
        string title = GetString(args, "title") ?? (string.IsNullOrWhiteSpace(query) ? "Recherche" : $"Infos : {query}");
        if (string.IsNullOrWhiteSpace(query))
        {
            return "Précise le sujet de recherche (query).";
        }

        CharmTask created = _store.AddTask(new CharmTask
        {
            Kind = "web_research",
            Title = title,
            Query = query,
            DueAtUtc = DateTime.UtcNow,
            Emotion = "happy",
            Sound = "curious",
        });
        await _eventsHub.BroadcastTasksUpdatedAsync(_store.ListTasks(activeOnly: true), ct).ConfigureAwait(false);
        return $"Recherche lancée en arrière-plan sur « {query} » (id {created.Id}). Je te préviendrai dès que c'est prêt !";
    }

    private string HandleListTasks()
    {
        IReadOnlyList<CharmTask> active = _store.ListTasks(activeOnly: true);
        if (active.Count == 0)
        {
            return "Il n'y a aucune tâche ni rappel programmé pour le moment.";
        }
        IEnumerable<string> lines = active.Take(10).Select(t =>
            $"- [{t.Id}] {t.Title} ({t.Kind}, prévu à {t.DueAtUtc.ToLocalTime():HH\\hmm})");
        return $"Tâches actives ({active.Count}) :\n" + string.Join("\n", lines);
    }

    private async Task<string> HandleCancelTaskAsync(IReadOnlyDictionary<string, object?> args, CancellationToken ct)
    {
        string? needle = GetString(args, "id_or_title") ?? GetString(args, "id") ?? GetString(args, "title");
        if (string.IsNullOrWhiteSpace(needle))
        {
            return "Indique l'identifiant ou le titre de la tâche à annuler.";
        }
        CharmTask? cancelled = _store.CancelTask(needle);
        if (cancelled is null)
        {
            return $"Je n'ai trouvé aucune tâche active correspondant à « {needle} ».";
        }
        await _eventsHub.BroadcastTasksUpdatedAsync(_store.ListTasks(activeOnly: true), ct).ConfigureAwait(false);
        return $"Tâche « {cancelled.Title} » annulée.";
    }

    private async Task<string> HandleCustomizeAvatarAsync(IReadOnlyDictionary<string, object?> args, CancellationToken ct)
    {
        string? avatar = GetString(args, "avatar");
        string? outfit = GetString(args, "outfit");
        string? theme = GetString(args, "theme");

        CharmProfile updated = _store.UpdateProfile(avatar: avatar, outfit: outfit, theme: theme);
        await _avatarBridge.SendCustomizeAsync(avatar, outfit, theme, ct).ConfigureAwait(false);
        return $"Avatar mis à jour : avatar={updated.Avatar}, tenue={updated.Outfit}, ambiance={updated.Theme}.";
    }

    private async Task<string> HandleRequestUserApprovalAsync(IReadOnlyDictionary<string, object?> args, CancellationToken ct)
    {
        string title = GetString(args, "title") ?? "Confirmation demandée";
        string summary = GetString(args, "summary") ?? title;
        string? payload = GetString(args, "action_payload");

        ApprovalResult res = await _approvals.RequestApprovalAsync(title, summary, payload, ct: ct).ConfigureAwait(false);
        return res.Outcome switch
        {
            ApprovalOutcome.Approved => $"Action approuvée par l'utilisateur (id {res.Id}). Tu peux confirmer que c'est validé.",
            ApprovalOutcome.Rejected => $"Action refusée par l'utilisateur (id {res.Id}). N'exécute rien.",
            _ => $"Demande expirée sans confirmation (fail-safe, id {res.Id}). L'action a été annulée par sécurité.",
        };
    }

    private static string? GetString(IReadOnlyDictionary<string, object?> args, string key)
    {
        if (!args.TryGetValue(key, out object? val) || val is null)
        {
            return null;
        }
        if (val is string s) return string.IsNullOrWhiteSpace(s) ? null : s.Trim();
        if (val is JsonElement el)
        {
            return el.ValueKind == JsonValueKind.String ? el.GetString()?.Trim() : el.ToString();
        }
        return val.ToString()?.Trim();
    }

    private static double? GetDouble(IReadOnlyDictionary<string, object?> args, string key)
    {
        if (!args.TryGetValue(key, out object? val) || val is null)
        {
            return null;
        }
        if (val is double d) return double.IsFinite(d) ? d : null;
        if (val is int i) return i;
        if (val is long l) return l;
        if (val is JsonElement el)
        {
            if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out double num)) return num;
            if (el.ValueKind == JsonValueKind.String && double.TryParse(el.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed)) return parsed;
        }
        if (double.TryParse(val.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double sNum))
        {
            return sNum;
        }
        return null;
    }
}
