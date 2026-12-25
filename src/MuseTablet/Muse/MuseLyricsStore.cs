using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace MuseTablet.Muse;

internal readonly record struct MuseLyricSyllable(
    double StartMs,
    double EndMs,
    double PeakOpenness,
    bool IsAccent);

internal sealed record MuseLyricLine(
    double StartMs,
    double EndMs,
    string Text,
    bool IsChantChorus,
    IReadOnlyList<MuseLyricSyllable> Syllables);

internal readonly record struct MuseMouthSegment(double StartMs, double EndMs);

internal sealed class MuseMouthTrack
{
    public string TrackUri { get; init; } = "";
    public int DurationMs { get; init; }
    public int OffsetMs { get; init; }
    public IReadOnlyList<MuseMouthSegment> Segments { get; init; } = Array.Empty<MuseMouthSegment>();
}

internal sealed class MuseMouthTrackFile
{
    [JsonPropertyName("track_uri")]
    public string TrackUri { get; set; } = "";

    [JsonPropertyName("duration_ms")]
    public int DurationMs { get; set; }

    [JsonPropertyName("offset_ms")]
    public int OffsetMs { get; set; }

    [JsonPropertyName("segments")]
    public List<double[]> Segments { get; set; } = new();
}

internal sealed class MuseLyricsDocument
{
    public string TrackUri { get; init; } = "";
    public string TrackName { get; init; } = "";
    public string ArtistName { get; init; } = "";
    public double DurationSec { get; init; }
    public int SyncOffsetMs { get; init; }
    public IReadOnlyList<MuseLyricLine> Lines { get; init; } = Array.Empty<MuseLyricLine>();
    public bool FromCache { get; init; }
}

internal sealed class MuseLyricsCacheFile
{
    [JsonPropertyName("track_uri")]
    public string TrackUri { get; set; } = "";

    [JsonPropertyName("track_name")]
    public string TrackName { get; set; } = "";

    [JsonPropertyName("artist_name")]
    public string ArtistName { get; set; } = "";

    [JsonPropertyName("duration_sec")]
    public double DurationSec { get; set; }

    [JsonPropertyName("sync_offset_ms")]
    public int SyncOffsetMs { get; set; }

    [JsonPropertyName("synced_lyrics")]
    public string SyncedLyrics { get; set; } = "";

    [JsonPropertyName("fetched_utc")]
    public DateTime FetchedUtc { get; set; }
}

/// <summary>
/// Télécharge et met en cache localement (dans %LOCALAPPDATA%\MuseTablet\sing-cache\)
/// les paroles synchronisées LRC depuis lrclib.net, sans jamais les stocker dans Git.
/// </summary>
internal sealed class MuseLyricsStore : IDisposable
{
    private const double MaxDefaultLineDurationMs = 7000.0;
    private const double LastLineFallbackDurationMs = 4200.0;
    private const double MaxDurationDiffSec = 8.0;
    private const double DefaultSungSyllableMs = 235.0;
    private const double DefaultPunctuationPauseMs = 175.0;

    private static readonly Regex LrcTimestampRegex = new(
        @"\[(\d{1,3}):(\d{2})(?:[.:](\d{1,3}))?\]",
        RegexOptions.Compiled);

    private static readonly Regex LrcOffsetTagRegex = new(
        @"^\[offset:\s*([+-]?\d+)\s*\]$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex LrcMetaTagRegex = new(
        @"^\[[a-zA-Z]{2,8}:.*\]$",
        RegexOptions.Compiled);

    private static readonly Regex WordTokenRegex = new(
        @"[\p{L}\p{N}]+(?:['’][\p{L}\p{N}]+)*",
        RegexOptions.Compiled);

    private static readonly HashSet<char> FrenchVowels = new()
    {
        'a', 'à', 'â', 'ä',
        'e', 'é', 'è', 'ê', 'ë',
        'i', 'î', 'ï',
        'o', 'ô', 'ö',
        'u', 'ù', 'û', 'ü',
        'y', 'ÿ', 'œ', 'æ',
    };

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string _cacheDir;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly object _memLock = new();
    private readonly Dictionary<string, MuseLyricsDocument> _memoryCache = new(StringComparer.Ordinal);

    public MuseLyricsStore(string cacheDirectory, HttpClient? httpClient = null)
    {
        _cacheDir = cacheDirectory;
        if (httpClient is not null)
        {
            _http = httpClient;
            _ownsHttp = false;
        }
        else
        {
            _http = new HttpClient { Timeout = TimeSpan.FromSeconds(6) };
            _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("MuseTablet", "1.0"));
            _ownsHttp = true;
        }
    }

    public string GetCacheFilePath(string trackUri)
    {
        string safeId = Regex.Replace(trackUri.Trim(), @"[^a-zA-Z0-9_-]", "_");
        if (safeId.Length > 80) safeId = safeId[^80..];
        return Path.Combine(_cacheDir, $"lyrics-{safeId}.json");
    }

    public string GetMouthTrackFilePath(string trackUri)
    {
        string safeId = Regex.Replace(trackUri.Trim(), @"[^a-zA-Z0-9_-]", "_");
        if (safeId.Length > 80) safeId = safeId[^80..];
        return Path.Combine(_cacheDir, $"mouth-track-{safeId}.json");
    }

    public MuseMouthTrack? LoadMouthTrack(string trackUri)
    {
        if (string.IsNullOrWhiteSpace(trackUri)) return null;
        try
        {
            string path = GetMouthTrackFilePath(trackUri);
            if (!File.Exists(path)) return null;
            string json = File.ReadAllText(path, Encoding.UTF8);
            return ParseMouthTrackJson(json, trackUri);
        }
        catch
        {
            return null;
        }
    }

    internal static MuseMouthTrack? ParseMouthTrackJson(string json, string fallbackTrackUri = "")
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        MuseMouthTrackFile? file = JsonSerializer.Deserialize<MuseMouthTrackFile>(json, JsonOpts);
        if (file?.Segments is null || file.Segments.Count == 0) return null;

        var segs = new List<MuseMouthSegment>(file.Segments.Count);
        foreach (double[] pair in file.Segments)
        {
            if (pair is null || pair.Length < 2) continue;
            double s = pair[0];
            double e = pair[1];
            if (!double.IsFinite(s) || !double.IsFinite(e) || e <= s) continue;
            segs.Add(new MuseMouthSegment(Math.Max(0.0, s), e));
        }
        if (segs.Count == 0) return null;
        segs.Sort((a, b) => a.StartMs.CompareTo(b.StartMs));

        return new MuseMouthTrack
        {
            TrackUri = string.IsNullOrWhiteSpace(file.TrackUri) ? fallbackTrackUri : file.TrackUri.Trim(),
            DurationMs = Math.Max(0, file.DurationMs),
            OffsetMs = file.OffsetMs,
            Segments = segs,
        };
    }

    public async Task<MuseLyricsDocument?> GetOrFetchAsync(
        string trackUri,
        string trackName,
        string artistName,
        double expectedDurationSec,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(trackUri) || string.IsNullOrWhiteSpace(trackName))
        {
            return null;
        }

        string uri = trackUri.Trim();
        lock (_memLock)
        {
            if (_memoryCache.TryGetValue(uri, out MuseLyricsDocument? cached))
            {
                return cached;
            }
        }

        // 1. Cache disque local (instantane, hors-ligne OK)
        MuseLyricsDocument? diskDoc = TryLoadFromDisk(uri);
        if (diskDoc is { Lines.Count: > 0 })
        {
            lock (_memLock)
            {
                _memoryCache[uri] = diskDoc;
            }
            return diskDoc;
        }

        // 2. Téléchargement LRCLIB (en tâche de fond, ne bloque jamais Spotify)
        try
        {
            string url =
                $"https://lrclib.net/api/search?track_name={Uri.EscapeDataString(trackName.Trim())}&artist_name={Uri.EscapeDataString(artistName.Trim())}";
            using HttpResponseMessage resp = await _http.GetAsync(url, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return null;
            }

            string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            MuseLyricsCacheFile? chosen = PickBestLrclibMatch(json, uri, trackName, artistName, expectedDurationSec);
            if (chosen is null || string.IsNullOrWhiteSpace(chosen.SyncedLyrics))
            {
                return null;
            }

            double durMs = (chosen.DurationSec > 0 ? chosen.DurationSec : expectedDurationSec) * 1000.0;
            IReadOnlyList<MuseLyricLine> lines = ParseLrc(chosen.SyncedLyrics, durMs);
            if (lines.Count == 0)
            {
                return null;
            }

            TrySaveToDisk(chosen);

            var doc = new MuseLyricsDocument
            {
                TrackUri = uri,
                TrackName = chosen.TrackName,
                ArtistName = chosen.ArtistName,
                DurationSec = chosen.DurationSec > 0 ? chosen.DurationSec : expectedDurationSec,
                SyncOffsetMs = chosen.SyncOffsetMs,
                Lines = lines,
                FromCache = false,
            };
            lock (_memLock)
            {
                _memoryCache[uri] = doc;
            }
            return doc;
        }
        catch
        {
            return null;
        }
    }

    internal static MuseLyricsCacheFile? PickBestLrclibMatch(
        string lrclibJson,
        string trackUri,
        string trackName,
        string artistName,
        double expectedDurationSec)
    {
        if (string.IsNullOrWhiteSpace(lrclibJson)) return null;
        using JsonDocument doc = JsonDocument.Parse(lrclibJson);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;

        MuseLyricsCacheFile? best = null;
        double bestScore = double.MaxValue;

        foreach (JsonElement el in doc.RootElement.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object) continue;
            string synced = el.TryGetProperty("syncedLyrics", out JsonElement sl) && sl.ValueKind == JsonValueKind.String
                ? (sl.GetString() ?? "")
                : "";
            if (string.IsNullOrWhiteSpace(synced)) continue;

            double durSec = el.TryGetProperty("duration", out JsonElement dEl) && dEl.TryGetDouble(out double dv) ? dv : 0.0;
            double diff = expectedDurationSec > 0 && durSec > 0 ? Math.Abs(durSec - expectedDurationSec) : 0.0;
            if (expectedDurationSec > 0 && durSec > 0 && diff > MaxDurationDiffSec) continue;

            string tName = el.TryGetProperty("trackName", out JsonElement tn) && tn.ValueKind == JsonValueKind.String
                ? (tn.GetString() ?? trackName)
                : trackName;
            string aName = el.TryGetProperty("artistName", out JsonElement an) && an.ValueKind == JsonValueKind.String
                ? (an.GetString() ?? artistName)
                : artistName;

            double score = diff;
            if (!string.Equals(tName.Trim(), trackName.Trim(), StringComparison.OrdinalIgnoreCase)) score += 3.0;
            if (!string.Equals(aName.Trim(), artistName.Trim(), StringComparison.OrdinalIgnoreCase)) score += 3.0;

            if (score < bestScore)
            {
                bestScore = score;
                best = new MuseLyricsCacheFile
                {
                    TrackUri = trackUri,
                    TrackName = tName,
                    ArtistName = aName,
                    DurationSec = durSec > 0 ? durSec : expectedDurationSec,
                    SyncOffsetMs = 0,
                    SyncedLyrics = synced,
                    FetchedUtc = DateTime.UtcNow,
                };
            }
        }

        return best;
    }

    internal static IReadOnlyList<MuseLyricLine> ParseLrc(string syncedLyrics, double durationMs = 0.0)
    {
        if (string.IsNullOrWhiteSpace(syncedLyrics))
        {
            return Array.Empty<MuseLyricLine>();
        }

        int offsetMs = 0;
        var rawEntries = new List<(double StartMs, string Text)>();
        string[] rawLines = syncedLyrics.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');

        foreach (string rawLine in rawLines)
        {
            string line = rawLine.Trim();
            if (line.Length == 0) continue;

            Match offsetMatch = LrcOffsetTagRegex.Match(line);
            if (offsetMatch.Success && int.TryParse(offsetMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedOffset))
            {
                offsetMs = parsedOffset;
                continue;
            }

            MatchCollection matches = LrcTimestampRegex.Matches(line);
            if (matches.Count == 0)
            {
                if (LrcMetaTagRegex.IsMatch(line)) continue;
                continue;
            }

            int textStart = matches[^1].Index + matches[^1].Length;
            string lyricText = textStart < line.Length ? line[textStart..].Trim() : "";
            if (lyricText.Length == 0) continue;

            foreach (Match m in matches)
            {
                int minutes = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                int seconds = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
                double fracMs = 0.0;
                if (m.Groups[3].Success)
                {
                    string frac = m.Groups[3].Value;
                    fracMs = frac.Length switch
                    {
                        1 => int.Parse(frac, CultureInfo.InvariantCulture) * 100.0,
                        2 => int.Parse(frac, CultureInfo.InvariantCulture) * 10.0,
                        _ => int.Parse(frac[..3], CultureInfo.InvariantCulture),
                    };
                }
                double ms = minutes * 60_000.0 + seconds * 1000.0 + fracMs;
                rawEntries.Add((ms, lyricText));
            }
        }

        if (rawEntries.Count == 0)
        {
            return Array.Empty<MuseLyricLine>();
        }

        rawEntries.Sort((a, b) => a.StartMs.CompareTo(b.StartMs));

        var result = new List<MuseLyricLine>(rawEntries.Count);
        for (int i = 0; i < rawEntries.Count; i++)
        {
            double startMs = Math.Max(0.0, rawEntries[i].StartMs - offsetMs);
            double nextStartMs = i + 1 < rawEntries.Count
                ? Math.Max(startMs + 250.0, rawEntries[i + 1].StartMs - offsetMs)
                : (durationMs > startMs + 400.0 ? Math.Min(durationMs - 300.0, startMs + MaxDefaultLineDurationMs) : startMs + LastLineFallbackDurationMs);

            // Garde un léger battement avant la ligne suivante et plafonne les phrases courtes à leur durée
            // chantée estimée pour ne pas animer la bouche pendant les pauses instrumentales inter-phrases.
            double spanMs = Math.Min(nextStartMs - startMs, MaxDefaultLineDurationMs);
            double maxByGap = Math.Max(300.0, spanMs - (i + 1 < rawEntries.Count ? 200.0 : 0.0));
            string text = rawEntries[i].Text;
            bool isChant = IsChantChorusLine(text);
            double activeEndMs = isChant
                ? startMs + maxByGap
                : startMs + Math.Min(maxByGap, EstimateSungLineDurationMs(text));
            IReadOnlyList<MuseLyricSyllable> syllables = BuildSyllables(text, startMs, activeEndMs, isChant);
            result.Add(new MuseLyricLine(startMs, activeEndMs, text, isChant, syllables));
        }

        return result;
    }

    internal static double EstimateSungLineDurationMs(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return 900.0;
        MatchCollection matches = WordTokenRegex.Matches(text);
        int syllables = 0;
        int pauses = 0;
        for (int wi = 0; wi < matches.Count; wi++)
        {
            syllables += EstimateFrenchSyllableCount(matches[wi].Value);
            int afterIdx = matches[wi].Index + matches[wi].Length;
            if (wi + 1 < matches.Count && afterIdx < text.Length && text[afterIdx] is ',' or ';' or '.' or '!' or '?' or '…')
            {
                pauses++;
            }
        }
        return Math.Max(900.0, syllables * DefaultSungSyllableMs + pauses * DefaultPunctuationPauseMs);
    }

    internal static bool IsChantChorusLine(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        MatchCollection words = WordTokenRegex.Matches(text);
        if (words.Count < 4) return false;

        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        int maxCount = 0;
        foreach (Match m in words)
        {
            string w = m.Value;
            int c = counts.TryGetValue(w, out int prev) ? prev + 1 : 1;
            counts[w] = c;
            if (c > maxCount) maxCount = c;
        }
        return maxCount >= 3 && maxCount >= words.Count * 0.6;
    }

    internal static IReadOnlyList<MuseLyricSyllable> BuildSyllables(
        string text,
        double startMs,
        double endMs,
        bool isChantChorus)
    {
        double totalMs = Math.Max(200.0, endMs - startMs);
        var weights = new List<(double Weight, double Peak, bool Accent)>();

        if (isChantChorus)
        {
            // Pour les refrains scandés type "X, X X, X X...", on cale chaque mot comme une pulsation franche.
            MatchCollection chantWords = WordTokenRegex.Matches(text);
            for (int i = 0; i < chantWords.Count; i++)
            {
                bool accent = i % 2 == 0;
                weights.Add((1.0, accent ? 0.96 : 0.80, accent));
            }
        }
        else
        {
            MatchCollection matches = WordTokenRegex.Matches(text);
            for (int wi = 0; wi < matches.Count; wi++)
            {
                string word = matches[wi].Value;
                int syllCount = EstimateFrenchSyllableCount(word);
                int afterIdx = matches[wi].Index + matches[wi].Length;
                bool hasPauseAfter = afterIdx < text.Length && text[afterIdx] is ',' or ';' or '.' or '!' or '?' or '…';

                for (int si = 0; si < syllCount; si++)
                {
                    bool lastOfWord = si == syllCount - 1;
                    bool strong = lastOfWord && (wi == matches.Count - 1 || hasPauseAfter || syllCount >= 2);
                    double peak = strong ? 0.92 : (si == 0 ? 0.78 : 0.66);
                    double weight = hasPauseAfter && lastOfWord ? 1.35 : (syllCount == 1 && word.Length <= 2 ? 0.78 : 1.0);
                    weights.Add((weight, peak, strong));
                }

                // Petite pause de respiration après virgule/point
                if (hasPauseAfter && wi + 1 < matches.Count)
                {
                    weights.Add((0.45, 0.0, false));
                }
            }
        }

        if (weights.Count == 0)
        {
            return new[] { new MuseLyricSyllable(startMs, endMs, 0.75, false) };
        }

        double sumWeight = 0.0;
        foreach (var w in weights) sumWeight += w.Weight;

        var result = new List<MuseLyricSyllable>(weights.Count);
        double cursor = startMs;
        foreach (var w in weights)
        {
            double segMs = totalMs * (w.Weight / sumWeight);
            double segEnd = cursor + segMs;
            if (w.Peak > 0.01)
            {
                result.Add(new MuseLyricSyllable(cursor, segEnd, w.Peak, w.Accent));
            }
            cursor = segEnd;
        }

        return result;
    }

    internal static int EstimateFrenchSyllableCount(string word)
    {
        if (string.IsNullOrWhiteSpace(word)) return 1;
        string lower = word.ToLowerInvariant();
        int groups = 0;
        bool prevVowel = false;

        foreach (char c in lower)
        {
            bool isVowel = FrenchVowels.Contains(c);
            if (isVowel && !prevVowel)
            {
                groups++;
            }
            prevVowel = isVowel;
        }

        if (groups == 0) return 1;

        // Retire le 'e' / 'es' / 'ent' muet final courant sur les mots de >= 2 groupes (ex. "patate" -> 2, "paroles" -> 2).
        if (groups >= 2 && lower.Length >= 4)
        {
            if (lower.EndsWith("e", StringComparison.Ordinal) && !lower.EndsWith("ée", StringComparison.Ordinal))
            {
                groups--;
            }
            else if (lower.EndsWith("es", StringComparison.Ordinal) && !lower.EndsWith("ées", StringComparison.Ordinal))
            {
                groups--;
            }
        }

        return Math.Max(1, groups);
    }

    private MuseLyricsDocument? TryLoadFromDisk(string trackUri)
    {
        try
        {
            string path = GetCacheFilePath(trackUri);
            if (!File.Exists(path)) return null;
            string json = File.ReadAllText(path, Encoding.UTF8);
            MuseLyricsCacheFile? file = JsonSerializer.Deserialize<MuseLyricsCacheFile>(json, JsonOpts);
            if (file is null || string.IsNullOrWhiteSpace(file.SyncedLyrics)) return null;

            IReadOnlyList<MuseLyricLine> lines = ParseLrc(file.SyncedLyrics, file.DurationSec * 1000.0);
            if (lines.Count == 0) return null;

            return new MuseLyricsDocument
            {
                TrackUri = string.IsNullOrWhiteSpace(file.TrackUri) ? trackUri : file.TrackUri,
                TrackName = file.TrackName,
                ArtistName = file.ArtistName,
                DurationSec = file.DurationSec,
                SyncOffsetMs = file.SyncOffsetMs,
                Lines = lines,
                FromCache = true,
            };
        }
        catch
        {
            return null;
        }
    }

    private void TrySaveToDisk(MuseLyricsCacheFile file)
    {
        try
        {
            Directory.CreateDirectory(_cacheDir);
            string path = GetCacheFilePath(file.TrackUri);
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(file, JsonOpts), new UTF8Encoding(false));
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        if (_ownsHttp)
        {
            _http.Dispose();
        }
    }
}
