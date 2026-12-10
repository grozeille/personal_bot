using System.Text.Json;

namespace LocalVoiceServer.Charm;

/// <summary>
/// Persistance JSON atomique des tâches proactives (%LOCALAPPDATA%\LocalVoiceServer\charm-tasks.json)
/// et du profil avatar (%LOCALAPPDATA%\LocalVoiceServer\charm-profile.json).
/// </summary>
public sealed class CharmTaskStore
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly object _lock = new();
    private readonly string _tasksPath;
    private readonly string _profilePath;
    private readonly int _maxActiveTasks;
    private readonly List<CharmTask> _tasks = new();
    private CharmProfile _profile = new();

    public string TasksFilePath => _tasksPath;
    public string ProfileFilePath => _profilePath;

    public CharmTaskStore(CharmServerOptions options)
    {
        string dir = string.IsNullOrWhiteSpace(options.DataDirectory)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LocalVoiceServer")
            : options.DataDirectory.Trim();
        Directory.CreateDirectory(dir);
        _tasksPath = Path.Combine(dir, "charm-tasks.json");
        _profilePath = Path.Combine(dir, "charm-profile.json");
        _maxActiveTasks = Math.Clamp(options.MaxActiveTasks, 1, 200);
        LoadFromDisk();
    }

    public IReadOnlyList<CharmTask> ListTasks(bool activeOnly = false)
    {
        lock (_lock)
        {
            IEnumerable<CharmTask> q = _tasks;
            if (activeOnly)
            {
                q = q.Where(t => t.Status is "pending" or "running");
            }
            return q.OrderBy(t => t.DueAtUtc).Select(CloneTask).ToList();
        }
    }

    public CharmTask AddTask(CharmTask task)
    {
        lock (_lock)
        {
            int activeCount = _tasks.Count(t => t.Status is "pending" or "running");
            if (activeCount >= _maxActiveTasks)
            {
                throw new InvalidOperationException($"Limite atteinte ({_maxActiveTasks} tâches actives maximum).");
            }

            if (string.IsNullOrWhiteSpace(task.Id))
            {
                task.Id = $"tsk_{Guid.NewGuid():N}"[..12];
            }
            task.Kind = NormalizeKind(task.Kind);
            task.Status = "pending";
            if (task.CreatedAtUtc == default)
            {
                task.CreatedAtUtc = DateTime.UtcNow;
            }
            if (task.DueAtUtc == default)
            {
                task.DueAtUtc = DateTime.UtcNow;
            }

            _tasks.Add(CloneTask(task));
            TrimHistoryLocked();
            SaveTasksLocked();
            return CloneTask(task);
        }
    }

    public IReadOnlyList<CharmTask> ClaimDueTasks(DateTime utcNow)
    {
        lock (_lock)
        {
            var due = new List<CharmTask>();
            bool changed = false;
            foreach (CharmTask task in _tasks)
            {
                if (task.Status == "pending" && task.DueAtUtc <= utcNow)
                {
                    task.Status = "running";
                    due.Add(CloneTask(task));
                    changed = true;
                }
            }
            if (changed)
            {
                SaveTasksLocked();
            }
            return due;
        }
    }

    public bool MarkCompleted(string id, string resultSummary)
    {
        lock (_lock)
        {
            CharmTask? t = _tasks.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));
            if (t is null)
            {
                return false;
            }
            t.Status = "completed";
            t.CompletedAtUtc = DateTime.UtcNow;
            t.ResultSummary = resultSummary;
            SaveTasksLocked();
            return true;
        }
    }

    public bool MarkFailed(string id, string reason)
    {
        lock (_lock)
        {
            CharmTask? t = _tasks.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));
            if (t is null)
            {
                return false;
            }
            t.Status = "failed";
            t.CompletedAtUtc = DateTime.UtcNow;
            t.ResultSummary = reason;
            SaveTasksLocked();
            return true;
        }
    }

    public CharmTask? CancelTask(string idOrTitle)
    {
        if (string.IsNullOrWhiteSpace(idOrTitle))
        {
            return null;
        }
        string needle = idOrTitle.Trim();
        lock (_lock)
        {
            CharmTask? match = _tasks.FirstOrDefault(t =>
                t.Status is "pending" or "running"
                && string.Equals(t.Id, needle, StringComparison.OrdinalIgnoreCase));

            match ??= _tasks.FirstOrDefault(t =>
                t.Status is "pending" or "running"
                && t.Title.Contains(needle, StringComparison.OrdinalIgnoreCase));

            if (match is null)
            {
                return null;
            }
            match.Status = "cancelled";
            match.CompletedAtUtc = DateTime.UtcNow;
            SaveTasksLocked();
            return CloneTask(match);
        }
    }

    public CharmProfile GetProfile()
    {
        lock (_lock)
        {
            return CloneProfile(_profile);
        }
    }

    public CharmProfile UpdateProfile(string? avatar = null, string? outfit = null, string? theme = null, string? name = null, string? voice = null)
    {
        lock (_lock)
        {
            if (!string.IsNullOrWhiteSpace(avatar)) _profile.Avatar = avatar.Trim().ToLowerInvariant();
            if (!string.IsNullOrWhiteSpace(outfit)) _profile.Outfit = outfit.Trim().ToLowerInvariant();
            if (!string.IsNullOrWhiteSpace(theme)) _profile.Theme = theme.Trim().ToLowerInvariant();
            if (!string.IsNullOrWhiteSpace(name)) _profile.Name = name.Trim();
            if (voice is not null) _profile.Voice = voice.Trim();
            SaveProfileLocked();
            return CloneProfile(_profile);
        }
    }

    private void LoadFromDisk()
    {
        try
        {
            if (File.Exists(_tasksPath))
            {
                List<CharmTask>? loaded = JsonSerializer.Deserialize<List<CharmTask>>(File.ReadAllText(_tasksPath), JsonOpts);
                if (loaded is not null)
                {
                    foreach (CharmTask t in loaded)
                    {
                        // Si le serveur s'était arrêté en plein milieu d'un "running", on le repasse en pending.
                        if (t.Status == "running")
                        {
                            t.Status = "pending";
                        }
                        _tasks.Add(t);
                    }
                }
            }
        }
        catch
        {
        }

        try
        {
            if (File.Exists(_profilePath))
            {
                CharmProfile? p = JsonSerializer.Deserialize<CharmProfile>(File.ReadAllText(_profilePath), JsonOpts);
                if (p is not null)
                {
                    _profile = p;
                }
            }
        }
        catch
        {
        }
    }

    private void TrimHistoryLocked()
    {
        const int maxTotal = 100;
        if (_tasks.Count <= maxTotal)
        {
            return;
        }
        var completed = _tasks
            .Where(t => t.Status is not ("pending" or "running"))
            .OrderBy(t => t.CompletedAtUtc ?? t.CreatedAtUtc)
            .Take(_tasks.Count - maxTotal)
            .ToHashSet();
        _tasks.RemoveAll(completed.Contains);
    }

    private void SaveTasksLocked() => WriteAtomicJson(_tasksPath, _tasks);
    private void SaveProfileLocked() => WriteAtomicJson(_profilePath, _profile);

    private static void WriteAtomicJson<T>(string path, T payload)
    {
        string tmp = path + ".tmp";
        string json = JsonSerializer.Serialize(payload, JsonOpts);
        File.WriteAllText(tmp, json);
        File.Move(tmp, path, overwrite: true);
    }

    private static string NormalizeKind(string? kind) =>
        (kind ?? "").Trim().ToLowerInvariant() switch
        {
            "weather_watch" or "weather" => "weather_watch",
            "web_research" or "research" => "web_research",
            _ => "reminder",
        };

    private static CharmTask CloneTask(CharmTask t) => new()
    {
        Id = t.Id,
        Kind = t.Kind,
        Title = t.Title,
        SpokenMessage = t.SpokenMessage,
        Query = t.Query,
        City = t.City,
        DueAtUtc = t.DueAtUtc,
        CreatedAtUtc = t.CreatedAtUtc,
        CompletedAtUtc = t.CompletedAtUtc,
        Status = t.Status,
        ResultSummary = t.ResultSummary,
        Emotion = t.Emotion,
        Sound = t.Sound,
        AutoSpeak = t.AutoSpeak,
    };

    private static CharmProfile CloneProfile(CharmProfile p) => new()
    {
        Name = p.Name,
        Avatar = p.Avatar,
        Outfit = p.Outfit,
        Theme = p.Theme,
        Voice = p.Voice,
    };
}
