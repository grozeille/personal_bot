using System.Text;
using System.Text.Json;

namespace MuseSttServer;

/// <summary>
/// Archive glissante sur 24 h des phrases audio analysées (WAV PCM16 16 kHz mono)
/// + journal JSONL pour pouvoir réécouter et déboguer la qualité STT.
/// </summary>
public sealed class VoiceArchive24h
{
    private readonly object _lock = new();
    private DateTime _lastPruneUtc = DateTime.MinValue;

    public string RecordingsDirectory { get; }
    public TimeSpan Retention { get; }
    public string HistoryPath => Path.Combine(RecordingsDirectory, "history.jsonl");

    public VoiceArchive24h(string? recordingsDirectory = null, TimeSpan? retention = null)
    {
        RecordingsDirectory = string.IsNullOrWhiteSpace(recordingsDirectory)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "MuseSttServer",
                "recordings")
            : recordingsDirectory;
        Retention = retention ?? TimeSpan.FromHours(24);
        Directory.CreateDirectory(RecordingsDirectory);
        PruneExpired(DateTime.UtcNow, force: true);
    }

    public string SaveUtterance(
        byte[] pcm16k,
        string transcript,
        double rms,
        long inferMs,
        string source = "ws-stt",
        DateTime? nowUtc = null)
    {
        DateTime utc = nowUtc ?? DateTime.UtcNow;
        DateTime local = utc.ToLocalTime();
        string fileName = $"utt_{local:yyyyMMdd_HHmmss_fff}.wav";
        string fullPath = Path.Combine(RecordingsDirectory, fileName);
        byte[] wav = BuildWavPcm16Mono(pcm16k, 16000);

        lock (_lock)
        {
            Directory.CreateDirectory(RecordingsDirectory);
            File.WriteAllBytes(fullPath, wav);
            File.SetLastWriteTimeUtc(fullPath, utc);

            string entry = JsonSerializer.Serialize(new
            {
                ts = utc.ToString("O"),
                wav = fileName,
                durationSec = Math.Round(pcm16k.Length / 32000.0, 2),
                rms = Math.Round(rms, 1),
                inferMs,
                source,
                text = transcript,
            });
            File.AppendAllText(HistoryPath, entry + Environment.NewLine, Encoding.UTF8);
            PruneExpiredLocked(utc, force: false);
        }

        return fullPath;
    }

    public string SaveWakeAttempt(
        byte[] pcm16k,
        string transcript,
        bool confirmed,
        double rms,
        long inferMs,
        DateTime? nowUtc = null)
    {
        DateTime utc = nowUtc ?? DateTime.UtcNow;
        DateTime local = utc.ToLocalTime();
        string tag = confirmed ? "ok" : "rej";
        string fileName = $"wake_{tag}_{local:yyyyMMdd_HHmmss_fff}.wav";
        string fullPath = Path.Combine(RecordingsDirectory, fileName);
        byte[] wav = BuildWavPcm16Mono(pcm16k, 16000);

        lock (_lock)
        {
            Directory.CreateDirectory(RecordingsDirectory);
            File.WriteAllBytes(fullPath, wav);
            File.SetLastWriteTimeUtc(fullPath, utc);

            string entry = JsonSerializer.Serialize(new
            {
                ts = utc.ToString("O"),
                wav = fileName,
                durationSec = Math.Round(pcm16k.Length / 32000.0, 2),
                rms = Math.Round(rms, 1),
                inferMs,
                source = confirmed ? "wake-ok" : "wake-rej",
                text = transcript,
            });
            File.AppendAllText(HistoryPath, entry + Environment.NewLine, Encoding.UTF8);
            PruneExpiredLocked(utc, force: false);
        }

        return fullPath;
    }

    public int PruneExpired(DateTime? nowUtc = null, bool force = true)
    {
        lock (_lock)
        {
            return PruneExpiredLocked(nowUtc ?? DateTime.UtcNow, force);
        }
    }

    private int PruneExpiredLocked(DateTime utcNow, bool force)
    {
        if (!force && (utcNow - _lastPruneUtc).TotalMinutes < 10)
        {
            return 0;
        }
        _lastPruneUtc = utcNow;
        DateTime cutoff = utcNow - Retention;
        int deleted = 0;

        try
        {
            if (!Directory.Exists(RecordingsDirectory)) return 0;
            foreach (string pattern in new[] { "utt_*.wav", "wake_*.wav" })
            {
                foreach (string file in Directory.GetFiles(RecordingsDirectory, pattern))
                {
                    try
                    {
                        if (File.GetLastWriteTimeUtc(file) < cutoff)
                        {
                            File.Delete(file);
                            deleted++;
                        }
                    }
                    catch
                    {
                    }
                }
            }

            if (File.Exists(HistoryPath))
            {
                string[] lines = File.ReadAllLines(HistoryPath, Encoding.UTF8);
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
                    File.WriteAllLines(HistoryPath, kept, Encoding.UTF8);
                }
            }
        }
        catch
        {
        }

        return deleted;
    }

    public static byte[] BuildWavPcm16Mono(byte[] pcm16, int sampleRate)
    {
        int dataLen = pcm16.Length;
        byte[] wav = new byte[44 + dataLen];
        Encoding.ASCII.GetBytes("RIFF").CopyTo(wav, 0);
        BitConverter.GetBytes(36 + dataLen).CopyTo(wav, 4);
        Encoding.ASCII.GetBytes("WAVE").CopyTo(wav, 8);
        Encoding.ASCII.GetBytes("fmt ").CopyTo(wav, 12);
        BitConverter.GetBytes(16).CopyTo(wav, 16);
        BitConverter.GetBytes((short)1).CopyTo(wav, 20);
        BitConverter.GetBytes((short)1).CopyTo(wav, 22);
        BitConverter.GetBytes(sampleRate).CopyTo(wav, 24);
        BitConverter.GetBytes(sampleRate * 2).CopyTo(wav, 28);
        BitConverter.GetBytes((short)2).CopyTo(wav, 32);
        BitConverter.GetBytes((short)16).CopyTo(wav, 34);
        Encoding.ASCII.GetBytes("data").CopyTo(wav, 36);
        BitConverter.GetBytes(dataLen).CopyTo(wav, 40);
        Buffer.BlockCopy(pcm16, 0, wav, 44, dataLen);
        return wav;
    }
}
