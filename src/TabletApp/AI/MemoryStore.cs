using System.Globalization;
using System.Text;

namespace TabletApp.AI;

/// <summary>
/// Mémoire durable du robot : journal quotidien des tours (entendu + dit)
/// et carnet MEMORY.md consolidé par le LLM en fin de discussion.
/// Local uniquement (%LOCALAPPDATA%/TabletApp/memory).
/// </summary>
internal sealed class MemoryStore
{
    public static string DefaultDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "TabletApp", "memory");

    private readonly string _dir;
    private readonly object _sync = new();
    private DateTime? _lastActivityAt;

    public MemoryStore(string? dir = null, int keepDays = 30)
    {
        _dir = dir ?? DefaultDir;
        KeepDays = keepDays;
        Directory.CreateDirectory(_dir);
        Prune();
    }

    public int KeepDays { get; }

    public void AppendHeard(string text) => Append("Enfant", text, DateTime.Now);

    public void AppendRobot(string text) => Append("Patate", text, DateTime.Now);

    internal void AppendHeard(string text, DateTime at) => Append("Enfant", text, at);

    internal void AppendRobot(string text, DateTime at) => Append("Patate", text, at);

    /// <summary>Vrai si un échange a eu lieu dans la fenêtre de mémoire courte (ex. 10 min).</summary>
    public bool HasRecentActivity(DateTime now, TimeSpan window)
    {
        DateTime? last = GetLastActivityAt(now.Date);
        return last.HasValue && now >= last.Value && now - last.Value < window;
    }

    private DateTime? GetLastActivityAt(DateTime today)
    {
        lock (_sync)
        {
            if (_lastActivityAt.HasValue)
            {
                return _lastActivityAt;
            }
            foreach (DateTime day in new[] { today, today.AddDays(-1) })
            {
                string path = JournalPath(day);
                if (!File.Exists(path))
                {
                    continue;
                }
                try
                {
                    string[] lines = File.ReadAllLines(path);
                    for (int i = lines.Length - 1; i >= 0; i--)
                    {
                        string line = lines[i];
                        if (line.StartsWith("- [", StringComparison.Ordinal) && line.Length >= 12 && line[11] == ']'
                            && TimeSpan.TryParseExact(line.Substring(3, 8), @"hh\:mm\:ss", CultureInfo.InvariantCulture, out TimeSpan tod))
                        {
                            _lastActivityAt = day.Add(tod);
                            return _lastActivityAt;
                        }
                    }
                }
                catch
                {
                }
            }
            return null;
        }
    }

    private void Append(string who, string text, DateTime at)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }
        string line = $"- [{at:HH:mm:ss}] {who} : {OneLine(text)}{Environment.NewLine}";
        lock (_sync)
        {
            _lastActivityAt = at;
            File.AppendAllText(JournalPath(at.Date), line);
        }
    }

    /// <summary>Derniers tours (hier + aujourd'hui), plafonnés.</summary>
    public string ReadRecent(int maxChars = 4000)
    {
        var sb = new StringBuilder();
        foreach (DateTime day in new[] { DateTime.Today.AddDays(-1), DateTime.Today })
        {
            string path = JournalPath(day);
            if (!File.Exists(path))
            {
                continue;
            }
            try
            {
                sb.AppendLine($"### {day:yyyy-MM-dd}");
                sb.Append(File.ReadAllText(path));
            }
            catch
            {
            }
        }
        string all = sb.ToString().Trim();
        return all.Length <= maxChars ? all : all.Substring(all.Length - maxChars);
    }

    public string ReadMemory()
    {
        try
        {
            string path = Path.Combine(_dir, "MEMORY.md");
            return File.Exists(path) ? File.ReadAllText(path).Trim() : "";
        }
        catch
        {
            return "";
        }
    }

    public void SaveMemory(string text)
    {
        try
        {
            File.WriteAllText(Path.Combine(_dir, "MEMORY.md"), text.Trim() + Environment.NewLine);
        }
        catch
        {
        }
    }

    /// <summary>Bloc mémoire pour le prompt (vide si rien à dire).</summary>
    public string BuildBlock()
    {
        string memory = ReadMemory();
        string recent = ReadRecent();
        if (memory.Length == 0 && recent.Length == 0)
        {
            return "";
        }
        var sb = new StringBuilder(" Voici ce que tu sais déjà (mémoire locale, ne la relis jamais à voix haute) : ");
        if (memory.Length > 0)
        {
            sb.Append("Carnet : ").Append(memory).Append(' ');
        }
        if (recent.Length > 0)
        {
            sb.Append("Échanges récents : ").Append(recent);
        }
        return sb.ToString();
    }

    /// <summary>
    /// Consolide : journal → carnet via le LLM (null si rien à faire).
    /// Le résumé est injecté (réel en prod, factice en tests).
    /// </summary>
    public static async Task<string?> ConsolidateAsync(
        MemoryStore store,
        Func<string, string, CancellationToken, Task<string>> summarize,
        CancellationToken ct)
    {
        string journal = store.ReadRecent(8000);
        if (journal.Length == 0)
        {
            return null;
        }
        string updated = (await summarize(store.ReadMemory(), journal, ct).ConfigureAwait(false)).Trim();
        if (updated.Length == 0)
        {
            return null;
        }
        store.SaveMemory(updated.Length <= 4000 ? updated : updated.Substring(0, 4000));
        return updated;
    }

    private string JournalPath(DateTime day) => Path.Combine(_dir, $"journal-{day:yyyy-MM-dd}.md");

    private void Prune()
    {
        string[] files;
        try
        {
            files = Directory.GetFiles(_dir, "journal-*.md");
        }
        catch
        {
            return;
        }
        foreach (string file in files)
        {
            try
            {
                string name = Path.GetFileNameWithoutExtension(file);
                if (name.Length > "journal-".Length
                    && DateTime.TryParseExact(name.Substring("journal-".Length), "yyyy-MM-dd",
                        CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime day)
                    && (DateTime.Today - day).TotalDays > KeepDays)
                {
                    File.Delete(file);
                }
            }
            catch
            {
            }
        }
    }

    private static string OneLine(string text) =>
        text.Replace("\r", " ").Replace("\n", " ").Trim();
}
