using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MuseTablet.Muse;

internal sealed class MuseInboxMessage
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("title")]
    public string Title { get; set; } = "";

    [JsonPropertyName("message")]
    public string Message { get; set; } = "";

    [JsonPropertyName("source_routine_id")]
    public string? SourceRoutineId { get; set; }

    [JsonPropertyName("created_utc")]
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;

    [JsonPropertyName("expires_at_utc")]
    public DateTime ExpiresAtUtc { get; set; } = DateTime.UtcNow.AddHours(48);

    public MuseInboxMessage Clone() => new()
    {
        Id = Id,
        Title = Title,
        Message = Message,
        SourceRoutineId = SourceRoutineId,
        CreatedUtc = CreatedUtc,
        ExpiresAtUtc = ExpiresAtUtc,
    };
}

internal sealed class MuseInboxFile
{
    [JsonPropertyName("messages")]
    public List<MuseInboxMessage> Messages { get; set; } = new();
}

/// <summary>
/// File d'attente générique de messages/notifications (« boîte aux lettres » de Patate,
/// persistée atomiquement dans `%LOCALAPPDATA%\MuseTablet\inbox.json`).
/// Alimentée par n'importe quelle routine en mode `delivery="queue"` ou par Muse via `inbox.add(...)`,
/// signalée par un badge enveloppe clignotant sur le visage EVE, et dépilée au tap, à la demande
/// ou en fin de conversation (« J'ai des messages pour toi, veux-tu les écouter ? »).
/// </summary>
internal sealed class MuseInboxStore
{
    public const string FileName = "inbox.json";
    public const int DefaultExpiresAfterHours = 48;
    private const int MaxMessages = 20;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly object _lock = new();
    private readonly string _filePath;
    private List<MuseInboxMessage> _messages = new();
    private bool _loaded;

    public string FilePath => _filePath;

    public event Action<int>? CountChanged;

    public MuseInboxStore(string? stateDirectory = null)
    {
        string dir = string.IsNullOrWhiteSpace(stateDirectory)
            ? MuseCredentialStore.DefaultStateDirectory
            : stateDirectory.Trim();
        _filePath = Path.Combine(dir, FileName);
    }

    public IReadOnlyList<MuseInboxMessage> ListActive(DateTime utcNow)
    {
        int? changedCount = null;
        List<MuseInboxMessage> result;
        lock (_lock)
        {
            EnsureLoadedLocked();
            if (PruneExpiredLocked(utcNow))
            {
                SaveLocked();
                changedCount = _messages.Count;
            }
            result = _messages.Select(m => m.Clone()).ToList();
        }
        if (changedCount.HasValue) CountChanged?.Invoke(changedCount.Value);
        return result;
    }

    public int CountActive(DateTime utcNow) => ListActive(utcNow).Count;

    public (bool Added, string Summary, MuseInboxMessage? Item) Add(
        string title,
        string message,
        double? expiresAfterHours = null,
        string? sourceRoutineId = null,
        DateTime? utcNowOverride = null)
    {
        string cleanTitle = (title ?? "").Trim();
        string cleanMsg = (message ?? "").Trim();
        if (cleanMsg.Length == 0)
        {
            return (false, "Message vide.", null);
        }
        if (cleanTitle.Length == 0)
        {
            cleanTitle = cleanMsg.Length > 36 ? cleanMsg[..36].Trim() + "…" : cleanMsg;
        }
        if (cleanTitle.Length > 80) cleanTitle = cleanTitle[..80].Trim();
        if (cleanMsg.Length > 800) cleanMsg = cleanMsg[..800].Trim();

        DateTime nowUtc = utcNowOverride ?? DateTime.UtcNow;
        double hours = Math.Clamp(expiresAfterHours ?? DefaultExpiresAfterHours, 0.25, 24 * 14);
        DateTime expiresUtc = nowUtc.AddHours(hours);

        int countAfter;
        MuseInboxMessage? created = null;
        string summary;
        bool added;

        lock (_lock)
        {
            EnsureLoadedLocked();
            PruneExpiredLocked(nowUtc);

            string dedupKey = NormalizeKey(cleanTitle + "|" + cleanMsg);
            MuseInboxMessage? dup = _messages.FirstOrDefault(m => NormalizeKey(m.Title + "|" + m.Message) == dedupKey);
            if (dup is not null)
            {
                dup.ExpiresAtUtc = expiresUtc;
                SaveLocked();
                countAfter = _messages.Count;
                created = dup.Clone();
                added = true;
                summary = $"Message « {dup.Title} » déjà présent dans la boîte (expiration rafraîchie).";
            }
            else
            {
                var item = new MuseInboxMessage
                {
                    Id = Guid.NewGuid().ToString("N")[..8],
                    Title = cleanTitle,
                    Message = cleanMsg,
                    SourceRoutineId = string.IsNullOrWhiteSpace(sourceRoutineId) ? null : sourceRoutineId.Trim(),
                    CreatedUtc = nowUtc,
                    ExpiresAtUtc = expiresUtc,
                };
                _messages.Add(item);
                while (_messages.Count > MaxMessages)
                {
                    _messages.RemoveAt(0);
                }
                SaveLocked();
                countAfter = _messages.Count;
                created = item.Clone();
                added = true;
                summary = $"Message « {item.Title} » mis en attente ({countAfter} en boîte).";
            }
        }

        CountChanged?.Invoke(countAfter);
        return (added, summary, created);
    }

    public IReadOnlyList<MuseInboxMessage> Consume(string? id, DateTime utcNow)
    {
        List<MuseInboxMessage> consumed;
        int remaining;
        lock (_lock)
        {
            EnsureLoadedLocked();
            PruneExpiredLocked(utcNow);

            if (string.IsNullOrWhiteSpace(id))
            {
                consumed = _messages.Select(m => m.Clone()).ToList();
                _messages.Clear();
            }
            else
            {
                string cleanId = id.Trim();
                consumed = _messages
                    .Where(m => string.Equals(m.Id, cleanId, StringComparison.OrdinalIgnoreCase))
                    .Select(m => m.Clone())
                    .ToList();
                _messages.RemoveAll(m => string.Equals(m.Id, cleanId, StringComparison.OrdinalIgnoreCase));
            }
            SaveLocked();
            remaining = _messages.Count;
        }

        CountChanged?.Invoke(remaining);
        return consumed;
    }

    public int Clear()
    {
        int removed;
        lock (_lock)
        {
            EnsureLoadedLocked();
            removed = _messages.Count;
            if (removed > 0)
            {
                _messages.Clear();
                SaveLocked();
            }
        }
        if (removed > 0) CountChanged?.Invoke(0);
        return removed;
    }

    private bool PruneExpiredLocked(DateTime utcNow)
    {
        int removed = _messages.RemoveAll(m => utcNow >= m.ExpiresAtUtc);
        return removed > 0;
    }

    private void EnsureLoadedLocked()
    {
        if (_loaded) return;
        _loaded = true;
        try
        {
            if (File.Exists(_filePath))
            {
                MuseInboxFile? parsed = JsonSerializer.Deserialize<MuseInboxFile>(File.ReadAllText(_filePath, Encoding.UTF8), JsonOpts);
                if (parsed?.Messages is not null)
                {
                    _messages = parsed.Messages;
                    return;
                }
            }
        }
        catch
        {
        }
        _messages = new List<MuseInboxMessage>();
    }

    private void SaveLocked()
    {
        try
        {
            string? dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
            string tmp = _filePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(new MuseInboxFile { Messages = _messages }, JsonOpts), new UTF8Encoding(false));
            File.Move(tmp, _filePath, overwrite: true);
        }
        catch
        {
        }
    }

    private static string NormalizeKey(string input)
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
}
