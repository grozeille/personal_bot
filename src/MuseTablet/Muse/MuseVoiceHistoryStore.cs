using System.Text;
using System.Text.Json;

namespace MuseTablet.Muse;

/// <summary>
/// Historique glissant sur 24 h des notes vocales envoyées directement à Muse depuis la tablette
/// (mode fallback ou « Muse seul ») dans `%LOCALAPPDATA%\MuseTablet\voice-history\`,
/// avec plafond disque de 50 Mo pour protéger le stockage de la Dell.
/// </summary>
internal sealed class MuseVoiceHistoryStore
{
    public const long DefaultMaxBytes = 50L * 1024 * 1024;

    private readonly object _lock = new();
    private DateTime _lastPruneUtc = DateTime.MinValue;

    public string HistoryDirectory { get; }
    public TimeSpan Retention { get; }
    public long MaxBytes { get; }
    public string LogPath => Path.Combine(HistoryDirectory, "history.jsonl");

    public MuseVoiceHistoryStore(string stateDirectory, TimeSpan? retention = null, long maxBytes = DefaultMaxBytes)
    {
        HistoryDirectory = Path.Combine(stateDirectory, "voice-history");
        Retention = retention ?? TimeSpan.FromHours(24);
        MaxBytes = Math.Max(1024 * 1024, maxBytes);
    }

    public string? TrySaveVoiceNote(
        byte[] wavBytes,
        double peakRms,
        string mode,
        string? transcript = null,
        DateTime? nowUtc = null)
    {
        if (wavBytes is not { Length: > 44 }) return null;
        try
        {
            DateTime utc = nowUtc ?? DateTime.UtcNow;
            DateTime local = utc.ToLocalTime();
            string fileName = $"voice_{local:yyyyMMdd_HHmmss_fff}.wav";
            string fullPath = Path.Combine(HistoryDirectory, fileName);

            lock (_lock)
            {
                Directory.CreateDirectory(HistoryDirectory);
                File.WriteAllBytes(fullPath, wavBytes);
                File.SetLastWriteTimeUtc(fullPath, utc);

                string line = JsonSerializer.Serialize(new
                {
                    ts = utc.ToString("O"),
                    wav = fileName,
                    bytes = wavBytes.Length,
                    peakRms = Math.Round(peakRms, 1),
                    mode,
                    text = transcript,
                });
                File.AppendAllText(LogPath, line + Environment.NewLine, Encoding.UTF8);
                PruneLocked(utc, force: false);
            }

            return fullPath;
        }
        catch
        {
            return null;
        }
    }

    public int PruneNow(DateTime? nowUtc = null)
    {
        lock (_lock)
        {
            return PruneLocked(nowUtc ?? DateTime.UtcNow, force: true);
        }
    }

    private int PruneLocked(DateTime utcNow, bool force)
    {
        if (!force && (utcNow - _lastPruneUtc).TotalMinutes < 10)
        {
            return 0;
        }
        _lastPruneUtc = utcNow;
        if (!Directory.Exists(HistoryDirectory)) return 0;

        DateTime cutoff = utcNow - Retention;
        int deleted = 0;
        var remaining = new List<FileInfo>();

        foreach (string path in Directory.GetFiles(HistoryDirectory, "voice_*.wav"))
        {
            try
            {
                var fi = new FileInfo(path);
                if (fi.LastWriteTimeUtc < cutoff)
                {
                    fi.Delete();
                    deleted++;
                }
                else
                {
                    remaining.Add(fi);
                }
            }
            catch
            {
            }
        }

        // Plafond disque de sécurité (supprime les plus anciens d'abord)
        long totalBytes = remaining.Sum(f => f.Length);
        if (totalBytes > MaxBytes)
        {
            foreach (FileInfo fi in remaining.OrderBy(f => f.LastWriteTimeUtc))
            {
                if (totalBytes <= MaxBytes) break;
                try
                {
                    totalBytes -= fi.Length;
                    fi.Delete();
                    deleted++;
                }
                catch
                {
                }
            }
        }

        try
        {
            if (File.Exists(LogPath))
            {
                string[] lines = File.ReadAllLines(LogPath, Encoding.UTF8);
                var kept = new List<string>(lines.Length);
                foreach (string line in lines)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    try
                    {
                        using var doc = JsonDocument.Parse(line);
                        if (doc.RootElement.TryGetProperty("ts", out JsonElement tsEl)
                            && DateTime.TryParse(tsEl.GetString(), null, System.Globalization.DateTimeStyles.RoundtripKind, out DateTime ts)
                            && ts.ToUniversalTime() < cutoff)
                        {
                            continue;
                        }
                    }
                    catch
                    {
                    }
                    kept.Add(line);
                }
                if (kept.Count != lines.Length)
                {
                    File.WriteAllLines(LogPath, kept, Encoding.UTF8);
                }
            }
        }
        catch
        {
        }

        return deleted;
    }
}
