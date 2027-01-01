using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using SkiaSharp;

namespace MuseTablet.Muse;

internal sealed class MuseRoomLandmark
{
    [JsonPropertyName("label")]
    public string Label { get; set; } = "";

    [JsonPropertyName("camera")]
    public string Camera { get; set; } = "front";

    [JsonPropertyName("yaw")]
    public double Yaw { get; set; }

    [JsonPropertyName("pitch")]
    public double Pitch { get; set; } = MuseHeadController.ActiveRestPitchDeg;

    [JsonPropertyName("description")]
    public string Description { get; set; } = "";

    public MuseRoomLandmark Clone() => new()
    {
        Label = Label,
        Camera = Camera,
        Yaw = Yaw,
        Pitch = Pitch,
        Description = Description,
    };
}

internal sealed class MuseRoomYawThumb
{
    [JsonPropertyName("yaw")]
    public double Yaw { get; set; }

    [JsonPropertyName("thumb_32x24_base64")]
    public string ThumbBase64 { get; set; } = "";

    public MuseRoomYawThumb Clone() => new() { Yaw = Yaw, ThumbBase64 = ThumbBase64 };
}

internal sealed class MuseRoomEntry
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("summary")]
    public string? Summary { get; set; }

    [JsonPropertyName("ceiling_pitch")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? CeilingPitchDeg { get; set; }

    [JsonPropertyName("updated_utc")]
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;

    [JsonPropertyName("reference_thumb_32x24_base64")]
    public string? ReferenceThumbBase64 { get; set; }

    [JsonPropertyName("reference_yaw_thumbs")]
    public List<MuseRoomYawThumb>? ReferenceYawThumbs { get; set; }

    [JsonPropertyName("landmarks")]
    public List<MuseRoomLandmark> Landmarks { get; set; } = new();

    public MuseRoomEntry Clone() => new()
    {
        Id = Id,
        Name = Name,
        Summary = Summary,
        CeilingPitchDeg = CeilingPitchDeg,
        UpdatedUtc = UpdatedUtc,
        ReferenceThumbBase64 = ReferenceThumbBase64,
        ReferenceYawThumbs = ReferenceYawThumbs?.Select(t => t.Clone()).ToList(),
        Landmarks = Landmarks.Select(l => l.Clone()).ToList(),
    };
}

internal sealed class MuseRoomsFile
{
    [JsonPropertyName("current_room_id")]
    public string? CurrentRoomId { get; set; }

    [JsonPropertyName("rooms")]
    public List<MuseRoomEntry> Rooms { get; set; } = new();
}

internal sealed record MuseRoomScanTile(
    string Camera,
    double Yaw,
    double Pitch,
    string Label,
    byte[]? JpegBytes);

internal sealed record MuseRoomMatchResult(
    MuseRoomEntry Room,
    double MeanAbsDiff,
    double YawOffsetDeg = 0.0,
    bool UsedPanoramicStrip = false,
    double RawMae = 0.0);

internal sealed record MuseRoomStripEval(
    bool Matched,
    double BestScanYawDeg,
    double BestZeroMeanMae,
    double BestRawMae,
    int ValidPixels = 0,
    double BestNcc = 0.0,
    int BestShiftY = 0,
    double Uniqueness = 0.0,
    double BestGradNcc = 0.0);

/// <summary>
/// Persistance locale de la cartographie des pièces (`%LOCALAPPDATA%\MuseTablet\rooms.json`),
/// filtre visuel local Niveau 2 (vignette 32×24 + bande panoramique 5 vignettes avec recherche ±105° et gradient horizontal, 0 token IA),
/// et assemblage SkiaSharp de la mosaïque panoramique 5×2 multi-pitch pour le scan Niveau 3 (`room.scan`).
/// </summary>
internal sealed class MuseRoomMapStore
{
    public const string FileName = "rooms.json";
    public const string LastScanFileName = "last-room-scan.jpg";
    public const double MinScanPitchDeg = MuseHeadController.MinPitchDeg; // +24° (contact table ~21° + 3° marge)
    public const double DefaultScanPitchDeg = 26.0; // horizon murs/meubles (+2° marge au-dessus de MinPitchDeg)
    public static readonly double[] ScanPitchLevels = [26.0, 45.0]; // horizon + haut/bureau
    public const int ThumbWidth = 32;
    public const int ThumbHeight = 24;
    public const int ThumbByteCount = ThumbWidth * ThumbHeight; // 768 octets
    public const double DefaultMatchMaxMae = 28.0; // écart moyen absolu 0..255
    public const double DefaultStripMaxZeroMeanMae = 32.0; // tolère variations lumière/fenêtre si NCC+unicité nets
    public const double DefaultStripMaxRawMae = 45.0;
    public const double DefaultStripMinNcc = 0.70; // corrélation structurelle standard (rejette 0.40/0.58)
    public const double DefaultStripMinUniqueness = 0.08; // exige un pic horizontal net vs ailleurs (>= 25° loin)
    public const double DefaultStripStrongPeakMinNcc = 0.65; // accepté si pic horizontal très distinct (uniq >= 0.18)
    public const double DefaultStripStrongPeakMinUniqueness = 0.18;
    public const double DefaultStripStrongPeakMaeBonus = 4.0; // marge MAE (+4) quand le pic est ultra-distinct
    public const double DefaultStripMinGradNcc = 0.25; // rejette les murs lisses sans structure horizontale
    public const double DefaultStripMinOverlapFraction = 0.55; // autorise recalage en bord de bande (±80° -> ±105°)
    public const double FrontCameraHorizontalFovDeg = 60.0;
    public const double StripMinYawDeg = -110.0;
    public const double StripMaxYawDeg = 110.0;
    public const double MaxYawShiftSearchDeg = 45.0;
    public const int MosaicTargetMaxBytes = 135 * 1024; // marge sûre sous 150 Ko / 256 Ko control stream
    public const int HdMosaicTargetMaxBytes = 1024 * 1024; // 1 Mo via POST /chat/stream (pas de limite 256 Ko)
    public const int MosaicTileWidth = 640;
    public const int MosaicTileHeight = 480;
    public static readonly double[] ScanYawAngles = [-80.0, -40.0, 0.0, 40.0, 80.0]; // 5×2 = 10 photos/pitch, recouvrement ~20°

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly object _lock = new();
    private readonly string _filePath;
    private MuseRoomsFile _data = new();
    private bool _loaded;
    private byte[]? _pendingReferenceThumb;
    private List<MuseRoomYawThumb>? _pendingYawThumbs;
    private double _currentYawOffsetDeg;

    public string FilePath => _filePath;
    public double CurrentYawOffsetDeg
    {
        get { lock (_lock) return _currentYawOffsetDeg; }
    }

    public void SetCurrentYawOffset(double yawOffsetDeg)
    {
        lock (_lock)
        {
            _currentYawOffsetDeg = double.IsFinite(yawOffsetDeg)
                ? Math.Round(Math.Clamp(yawOffsetDeg, -85.0, 85.0), 1)
                : 0.0;
        }
    }
    public string LastScanFilePath => Path.Combine(Path.GetDirectoryName(_filePath) ?? MuseCredentialStore.DefaultStateDirectory, LastScanFileName);

    public string GetLastScanFilePathForPitch(double pitchDeg)
    {
        string dir = Path.GetDirectoryName(_filePath) ?? MuseCredentialStore.DefaultStateDirectory;
        return Path.Combine(dir, string.Create(CultureInfo.InvariantCulture, $"last-room-scan-p{Math.Round(pitchDeg):0}.jpg"));
    }

    public string? SaveDebugJpeg(string fileName, byte[]? jpegBytes)
    {
        if (jpegBytes is not { Length: > 0 } || string.IsNullOrWhiteSpace(fileName)) return null;
        try
        {
            string dir = Path.GetDirectoryName(_filePath) ?? MuseCredentialStore.DefaultStateDirectory;
            Directory.CreateDirectory(dir);
            string target = Path.Combine(dir, fileName);
            string tmp = target + ".tmp";
            File.WriteAllBytes(tmp, jpegBytes);
            File.Move(tmp, target, overwrite: true);
            return target;
        }
        catch
        {
            return null;
        }
    }

    public string? SaveLastScanJpeg(byte[]? mosaicJpeg, double? pitchDeg = null)
    {
        if (mosaicJpeg is not { Length: > 0 }) return null;
        try
        {
            string target = LastScanFilePath;
            string? dir = Path.GetDirectoryName(target);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
            string tmp = target + ".tmp";
            File.WriteAllBytes(tmp, mosaicJpeg);
            File.Move(tmp, target, overwrite: true);

            if (pitchDeg.HasValue && double.IsFinite(pitchDeg.Value))
            {
                string pitchTarget = GetLastScanFilePathForPitch(pitchDeg.Value);
                string pitchTmp = pitchTarget + ".tmp";
                File.WriteAllBytes(pitchTmp, mosaicJpeg);
                File.Move(pitchTmp, pitchTarget, overwrite: true);
                return pitchTarget;
            }
            return target;
        }
        catch
        {
            return null;
        }
    }

    public MuseRoomMapStore(string? stateDirectory = null)
    {
        string dir = string.IsNullOrWhiteSpace(stateDirectory)
            ? MuseCredentialStore.DefaultStateDirectory
            : stateDirectory.Trim();
        _filePath = Path.Combine(dir, FileName);
    }

    public byte[]? GetPendingReferenceThumb()
    {
        lock (_lock) return _pendingReferenceThumb is null ? null : (byte[])_pendingReferenceThumb.Clone();
    }

    public void SetPendingReferenceThumb(byte[]? thumb)
    {
        lock (_lock)
        {
            _pendingReferenceThumb = thumb is { Length: ThumbByteCount } ? (byte[])thumb.Clone() : null;
        }
    }

    public void SetPendingYawThumbs(IReadOnlyList<(double Yaw, byte[] Thumb)>? thumbs)
    {
        lock (_lock)
        {
            if (thumbs is null || thumbs.Count == 0)
            {
                _pendingYawThumbs = null;
                return;
            }
            _pendingYawThumbs = thumbs
                .Where(t => t.Thumb is { Length: ThumbByteCount } && double.IsFinite(t.Yaw))
                .Select(t => new MuseRoomYawThumb
                {
                    Yaw = Math.Round(t.Yaw, 1),
                    ThumbBase64 = Convert.ToBase64String(t.Thumb),
                })
                .ToList();
        }
    }

    public string? CurrentRoomId
    {
        get
        {
            lock (_lock)
            {
                EnsureLoadedLocked();
                return _data.CurrentRoomId;
            }
        }
    }

    public IReadOnlyList<MuseRoomEntry> ListRooms()
    {
        lock (_lock)
        {
            EnsureLoadedLocked();
            return _data.Rooms.Select(r => r.Clone()).ToList();
        }
    }

    public MuseRoomEntry? GetCurrentRoom()
    {
        lock (_lock)
        {
            EnsureLoadedLocked();
            if (string.IsNullOrWhiteSpace(_data.CurrentRoomId)) return null;
            return _data.Rooms
                .FirstOrDefault(r => string.Equals(r.Id, _data.CurrentRoomId, StringComparison.OrdinalIgnoreCase))
                ?.Clone();
        }
    }

    public (MuseRoomMatchResult? Match, string Diagnostic) FindMatchingRoomWithDiagnostic(
        byte[]? thumb32x24,
        double maxMeanAbsDiff = DefaultMatchMaxMae,
        double maxStripZeroMeanMae = DefaultStripMaxZeroMeanMae,
        double maxStripRawMae = DefaultStripMaxRawMae)
    {
        if (thumb32x24 is not { Length: ThumbByteCount }) return (null, "invalid_probe_thumb");
        lock (_lock)
        {
            EnsureLoadedLocked();
            if (_data.Rooms.Count == 0) return (null, "no_saved_rooms");

            MuseRoomMatchResult? best = null;
            var diagParts = new List<string>(_data.Rooms.Count);

            foreach (MuseRoomEntry room in _data.Rooms)
            {
                // 1) Si on a les 5 vignettes panoramiques avant (pitch=26°), cherche aussi le décalage horizontal Δyaw !
                if (room.ReferenceYawThumbs is { Count: >= 2 })
                {
                    var decoded = new List<(double Yaw, byte[] Thumb)>(room.ReferenceYawThumbs.Count);
                    foreach (MuseRoomYawThumb yt in room.ReferenceYawThumbs)
                    {
                        if (string.IsNullOrWhiteSpace(yt.ThumbBase64)) continue;
                        try
                        {
                            byte[] b = Convert.FromBase64String(yt.ThumbBase64);
                            if (b.Length == ThumbByteCount) decoded.Add((yt.Yaw, b));
                        }
                        catch
                        {
                        }
                    }

                    if (decoded.Count >= 2)
                    {
                        MuseRoomStripEval ev = EvaluateYawOffsetInStrip(thumb32x24, decoded, maxStripZeroMeanMae, maxStripRawMae);
                        diagParts.Add(string.Create(
                            CultureInfo.InvariantCulture,
                            $"{room.Name}[strip:{(ev.Matched ? "HIT" : "MISS")} scanYaw={ev.BestScanYawDeg:+0.0;-0.0;0.0}° dy={ev.BestShiftY} ncc={ev.BestNcc:F2}/{DefaultStripMinNcc:F2} uniq={ev.Uniqueness:F2}/{DefaultStripMinUniqueness:F2} zmae={ev.BestZeroMeanMae:F1}/{maxStripZeroMeanMae:F0} raw={ev.BestRawMae:F1}/{maxStripRawMae:F0}]"));
                        if (ev.Matched)
                        {
                            double offsetDeg = Math.Round(-ev.BestScanYawDeg, 1);
                            if (best is null || ev.BestZeroMeanMae < best.MeanAbsDiff)
                            {
                                best = new MuseRoomMatchResult(room.Clone(), Math.Round(ev.BestZeroMeanMae, 2), offsetDeg, UsedPanoramicStrip: true, RawMae: Math.Round(ev.BestRawMae, 2));
                            }
                            continue;
                        }
                    }
                }

                // 2) Repli classique sur la vignette unique 32×24 (anciennes cartes rooms.json)
                if (string.IsNullOrWhiteSpace(room.ReferenceThumbBase64))
                {
                    diagParts.Add($"{room.Name}[no_ref]");
                    continue;
                }
                byte[] refBytes;
                try
                {
                    refBytes = Convert.FromBase64String(room.ReferenceThumbBase64);
                }
                catch
                {
                    diagParts.Add($"{room.Name}[bad_ref]");
                    continue;
                }
                if (refBytes.Length != ThumbByteCount)
                {
                    diagParts.Add($"{room.Name}[bad_len]");
                    continue;
                }

                double mae = ComputeThumbnailMeanAbsDiff(thumb32x24, refBytes);
                bool hit = mae <= maxMeanAbsDiff;
                diagParts.Add(string.Create(CultureInfo.InvariantCulture, $"{room.Name}[thumb:{(hit ? "HIT" : "MISS")} mae={mae:F1}/{maxMeanAbsDiff:F0}]"));
                if (hit && (best is null || mae < best.MeanAbsDiff))
                {
                    best = new MuseRoomMatchResult(room.Clone(), Math.Round(mae, 2), 0.0, UsedPanoramicStrip: false, RawMae: Math.Round(mae, 2));
                }
            }
            return (best, string.Join("; ", diagParts));
        }
    }

    public MuseRoomMatchResult? FindMatchingRoom(
        byte[]? thumb32x24,
        double maxMeanAbsDiff = DefaultMatchMaxMae,
        double maxStripZeroMeanMae = DefaultStripMaxZeroMeanMae,
        double maxStripRawMae = DefaultStripMaxRawMae)
        => FindMatchingRoomWithDiagnostic(thumb32x24, maxMeanAbsDiff, maxStripZeroMeanMae, maxStripRawMae).Match;

    public (MuseRoomStripEval Eval, string? RoomName) EvaluateYawInCurrentRoomStrip(
        byte[]? probeThumb32x24,
        double maxZeroMeanMae = DefaultStripMaxZeroMeanMae,
        double maxRawMae = DefaultStripMaxRawMae,
        double maxSearchYawDeg = 110.0,
        double searchCenterYawDeg = 0.0)
    {
        if (probeThumb32x24 is not { Length: ThumbByteCount })
        {
            return (new MuseRoomStripEval(false, 0.0, 255.0, 255.0, 0), null);
        }
        lock (_lock)
        {
            EnsureLoadedLocked();
            MuseRoomEntry? current = GetCurrentRoomLocked();
            if (current?.ReferenceYawThumbs is not { Count: >= 2 })
            {
                return (new MuseRoomStripEval(false, 0.0, 255.0, 255.0, 0), current?.Name);
            }

            var decoded = new List<(double Yaw, byte[] Thumb)>(current.ReferenceYawThumbs.Count);
            foreach (MuseRoomYawThumb yt in current.ReferenceYawThumbs)
            {
                if (string.IsNullOrWhiteSpace(yt.ThumbBase64)) continue;
                try
                {
                    byte[] b = Convert.FromBase64String(yt.ThumbBase64);
                    if (b.Length == ThumbByteCount) decoded.Add((yt.Yaw, b));
                }
                catch
                {
                }
            }
            if (decoded.Count < 2)
            {
                return (new MuseRoomStripEval(false, 0.0, 255.0, 255.0, 0), current.Name);
            }
            return (EvaluateYawOffsetInStrip(probeThumb32x24, decoded, maxZeroMeanMae, maxRawMae, FrontCameraHorizontalFovDeg, maxSearchYawDeg, searchCenterYawDeg), current.Name);
        }
    }

    public (double MatchedScanYawDeg, double ZeroMeanMae, double RawMae)? MatchYawInCurrentRoomStrip(
        byte[]? probeThumb32x24,
        double maxZeroMeanMae = DefaultStripMaxZeroMeanMae,
        double maxRawMae = DefaultStripMaxRawMae,
        double maxSearchYawDeg = 110.0)
    {
        var (ev, _) = EvaluateYawInCurrentRoomStrip(probeThumb32x24, maxZeroMeanMae, maxRawMae, maxSearchYawDeg);
        return ev.Matched ? (ev.BestScanYawDeg, ev.BestZeroMeanMae, ev.BestRawMae) : null;
    }

    private MuseRoomEntry? GetCurrentRoomLocked()
    {
        if (string.IsNullOrWhiteSpace(_data.CurrentRoomId)) return null;
        return _data.Rooms
            .FirstOrDefault(r => string.Equals(r.Id, _data.CurrentRoomId, StringComparison.OrdinalIgnoreCase));
    }

    internal static (double MatchedScanYawDeg, double ZeroMeanMae, double RawMae)? FindBestYawOffsetInStrip(
        byte[] probeThumb,
        IReadOnlyList<(double Yaw, byte[] Thumb)> refYawThumbs,
        double maxZeroMeanMae = DefaultStripMaxZeroMeanMae,
        double maxRawMae = DefaultStripMaxRawMae,
        double fovDeg = FrontCameraHorizontalFovDeg,
        double maxSearchYawDeg = MaxYawShiftSearchDeg)
    {
        MuseRoomStripEval ev = EvaluateYawOffsetInStrip(probeThumb, refYawThumbs, maxZeroMeanMae, maxRawMae, fovDeg, maxSearchYawDeg);
        return ev.Matched ? (ev.BestScanYawDeg, ev.BestZeroMeanMae, ev.BestRawMae) : null;
    }

    internal static MuseRoomStripEval EvaluateYawOffsetInStrip(
        byte[] probeThumb,
        IReadOnlyList<(double Yaw, byte[] Thumb)> refYawThumbs,
        double maxZeroMeanMae = DefaultStripMaxZeroMeanMae,
        double maxRawMae = DefaultStripMaxRawMae,
        double fovDeg = FrontCameraHorizontalFovDeg,
        double maxSearchYawDeg = MaxYawShiftSearchDeg,
        double searchCenterYawDeg = 0.0)
    {
        if (probeThumb.Length != ThumbByteCount || refYawThumbs.Count == 0)
        {
            return new MuseRoomStripEval(false, 0.0, 255.0, 255.0, 0);
        }

        double degPerPixel = fovDeg / ThumbWidth;
        int stripW = Math.Max(ThumbWidth, (int)Math.Round((StripMaxYawDeg - StripMinYawDeg) / degPerPixel));
        double[] strip = new double[stripW * ThumbHeight];
        double[] weight = new double[stripW * ThumbHeight];
        double halfFov = fovDeg * 0.5;

        // Convention géométrique réelle de la caméra avant (vérifiée sur les mosaïques) :
        // yaw positif = rotation vers la gauche -> un objet fixe défile de gauche (tx=0) vers droite (tx=W-1).
        // Donc bord gauche (tx=0) = centerYaw + halfFov, bord droit (tx=W-1) = centerYaw - halfFov.
        // La bande suit le même sens gauche -> droite : sx=0 = StripMaxYawDeg (+110°), sx=stripW-1 = StripMinYawDeg (-110°).
        foreach (var (centerYaw, thumb) in refYawThumbs)
        {
            if (thumb.Length != ThumbByteCount) continue;
            for (int sx = 0; sx < stripW; sx++)
            {
                double worldYaw = StripMaxYawDeg - (sx + 0.5) * degPerPixel;
                double relYaw = worldYaw - centerYaw;
                if (Math.Abs(relYaw) > halfFov) continue;

                double tx = ((halfFov - relYaw) / fovDeg) * (ThumbWidth - 1);
                int tx0 = Math.Clamp((int)Math.Floor(tx), 0, ThumbWidth - 1);
                int tx1 = Math.Clamp(tx0 + 1, 0, ThumbWidth - 1);
                double frac = tx - tx0;
                double w = Math.Max(0.05, 1.0 - Math.Abs(relYaw) / (halfFov + 5.0));

                for (int y = 0; y < ThumbHeight; y++)
                {
                    double val = thumb[y * ThumbWidth + tx0] * (1.0 - frac) + thumb[y * ThumbWidth + tx1] * frac;
                    int idx = y * stripW + sx;
                    strip[idx] += val * w;
                    weight[idx] += w;
                }
            }
        }

        int minValidPixels = (int)Math.Round(ThumbByteCount * DefaultStripMinOverlapFraction);
        MuseRoomStripEval? bestMatched = null;
        MuseRoomStripEval? bestAny = null;
        var allCandidates = new List<(double Yaw, double Ncc)>(stripW + ThumbWidth);
        // Autorise le glissement partiel au-delà des bords ±80° (jusqu'à ±105° avec >= 55 % de recouvrement),
        // indispensable quand un repère est en bord de scan (ex. TV à +80°) et que la base pivote vers l'extérieur.
        int minStart = -(ThumbWidth / 2);
        int maxStart = stripW - ((ThumbWidth + 1) / 2);
        for (int startX = minStart; startX <= maxStart; startX++)
        {
            double patchCenterYaw = StripMaxYawDeg - (startX + ThumbWidth * 0.5) * degPerPixel;
            if (Math.Abs(patchCenterYaw) > 105.0 || Math.Abs(patchCenterYaw - searchCenterYawDeg) > maxSearchYawDeg)
            {
                continue;
            }

            double bestNccForX = double.NegativeInfinity;
            for (int shiftY = -1; shiftY <= 1; shiftY++)
            {
                double patchSum = 0.0;
                double probeSum = 0.0;
                int valid = 0;
                for (int y = 0; y < ThumbHeight; y++)
                {
                    int sy = y + shiftY;
                    if (sy < 0 || sy >= ThumbHeight) continue;
                    int rowStripBase = sy * stripW;
                    int rowProbeBase = y * ThumbWidth;
                    for (int x = 0; x < ThumbWidth; x++)
                    {
                        int sx = startX + x;
                        if (sx < 0 || sx >= stripW) continue;
                        double wt = weight[rowStripBase + sx];
                        if (wt > 0.0)
                        {
                            patchSum += strip[rowStripBase + sx] / wt;
                            probeSum += probeThumb[rowProbeBase + x];
                            valid++;
                        }
                    }
                }
                if (valid < minValidPixels) continue;
                double patchMean = patchSum / valid;
                double probeMean = probeSum / valid;

                double rawSum = 0.0;
                double zmSum = 0.0;
                double patchVar = 0.0;
                double probeVar = 0.0;
                double cov = 0.0;
                double gpSum = 0.0;
                double gqSum = 0.0;
                int gCount = 0;
                for (int y = 0; y < ThumbHeight; y++)
                {
                    int sy = y + shiftY;
                    if (sy < 0 || sy >= ThumbHeight) continue;
                    int rowStripBase = sy * stripW;
                    int rowProbeBase = y * ThumbWidth;
                    for (int x = 0; x < ThumbWidth; x++)
                    {
                        int sx = startX + x;
                        if (sx < 0 || sx >= stripW) continue;
                        double wt = weight[rowStripBase + sx];
                        if (wt <= 0.0) continue;
                        double pVal = strip[rowStripBase + sx] / wt;
                        double qVal = probeThumb[rowProbeBase + x];
                        double dp = pVal - patchMean;
                        double dq = qVal - probeMean;
                        rawSum += Math.Abs(qVal - pVal);
                        zmSum += Math.Abs(dq - dp);
                        patchVar += dp * dp;
                        probeVar += dq * dq;
                        cov += dp * dq;

                        if (x >= 1 && x < ThumbWidth - 1 && sx >= 1 && sx < stripW - 1)
                        {
                            double wl = weight[rowStripBase + sx - 1];
                            double wr = weight[rowStripBase + sx + 1];
                            if (wl > 0.0 && wr > 0.0)
                            {
                                gpSum += (strip[rowStripBase + sx + 1] / wr) - (strip[rowStripBase + sx - 1] / wl);
                                gqSum += probeThumb[rowProbeBase + x + 1] - probeThumb[rowProbeBase + x - 1];
                                gCount++;
                            }
                        }
                    }
                }

                double gradNcc = 0.0;
                if (gCount >= 64)
                {
                    double gpMean = gpSum / gCount;
                    double gqMean = gqSum / gCount;
                    double gpVar = 0.0;
                    double gqVar = 0.0;
                    double gCov = 0.0;
                    for (int y = 0; y < ThumbHeight; y++)
                    {
                        int sy = y + shiftY;
                        if (sy < 0 || sy >= ThumbHeight) continue;
                        int rowStripBase = sy * stripW;
                        int rowProbeBase = y * ThumbWidth;
                        for (int x = 1; x < ThumbWidth - 1; x++)
                        {
                            int sx = startX + x;
                            if (sx < 1 || sx >= stripW - 1) continue;
                            double wl = weight[rowStripBase + sx - 1];
                            double wr = weight[rowStripBase + sx + 1];
                            if (wl <= 0.0 || wr <= 0.0) continue;
                            double gp = ((strip[rowStripBase + sx + 1] / wr) - (strip[rowStripBase + sx - 1] / wl)) - gpMean;
                            double gq = (probeThumb[rowProbeBase + x + 1] - probeThumb[rowProbeBase + x - 1]) - gqMean;
                            gpVar += gp * gp;
                            gqVar += gq * gq;
                            gCov += gp * gq;
                        }
                    }
                    double gDenom = Math.Sqrt(gpVar * gqVar);
                    gradNcc = gDenom > 1e-3 ? gCov / gDenom : 0.0;
                }

                double rawMae = rawSum / valid;
                double zmMae = zmSum / valid;
                double denom = Math.Sqrt(probeVar * patchVar);
                double ncc = denom > 1e-3 ? cov / denom : 0.0;
                if (ncc > bestNccForX) bestNccForX = ncc;
                bool ok = rawMae <= maxRawMae
                    && zmMae <= maxZeroMeanMae
                    && ncc >= DefaultStripMinNcc
                    && gradNcc >= DefaultStripMinGradNcc;
                var cand = new MuseRoomStripEval(ok, Math.Round(patchCenterYaw, 1), zmMae, rawMae, valid, ncc, shiftY, 0.0, Math.Round(gradNcc, 3));
                if (bestAny is null || cand.BestNcc > bestAny.BestNcc) bestAny = cand;
                if (ok && (bestMatched is null || cand.BestNcc > bestMatched.BestNcc)) bestMatched = cand;
            }
            if (double.IsFinite(bestNccForX))
            {
                allCandidates.Add((patchCenterYaw, bestNccForX));
            }
        }

        MuseRoomStripEval winner = bestMatched ?? bestAny ?? new MuseRoomStripEval(false, 0.0, 255.0, 255.0, 0);
        if (allCandidates.Count > 0)
        {
            double bestFarNcc = -1.0;
            foreach (var (cy, cn) in allCandidates)
            {
                if (Math.Abs(cy - winner.BestScanYawDeg) >= 25.0 && cn > bestFarNcc)
                {
                    bestFarNcc = cn;
                }
            }
            double uniqueness = bestFarNcc > -0.5 ? Math.Max(0.0, winner.BestNcc - bestFarNcc) : winner.BestNcc;
            bool gradOk = winner.BestGradNcc >= DefaultStripMinGradNcc;
            bool standardOk = gradOk
                && winner.BestNcc >= DefaultStripMinNcc
                && uniqueness >= DefaultStripMinUniqueness
                && winner.BestZeroMeanMae <= maxZeroMeanMae
                && winner.BestRawMae <= maxRawMae;
            bool strongPeakOk = gradOk
                && winner.BestNcc >= DefaultStripStrongPeakMinNcc
                && uniqueness >= DefaultStripStrongPeakMinUniqueness
                && winner.BestZeroMeanMae <= (maxZeroMeanMae + DefaultStripStrongPeakMaeBonus)
                && winner.BestRawMae <= (maxRawMae + DefaultStripStrongPeakMaeBonus);
            winner = winner with
            {
                Matched = winner.ValidPixels > 0 && (standardOk || strongPeakOk),
                Uniqueness = Math.Round(uniqueness, 3),
            };
        }
        return winner;
    }

    public void SetCurrentRoom(string roomId)
    {
        lock (_lock)
        {
            EnsureLoadedLocked();
            if (_data.Rooms.Any(r => string.Equals(r.Id, roomId, StringComparison.OrdinalIgnoreCase)))
            {
                _data.CurrentRoomId = roomId;
                SaveLocked();
            }
        }
    }

    public (MuseRoomEntry Room, bool MatchedExisting) SaveRoom(
        string? roomName,
        IReadOnlyList<MuseRoomLandmark> landmarks,
        byte[]? referenceThumb32x24 = null,
        string? roomId = null,
        DateTime? utcNowOverride = null,
        string? summary = null,
        double? ceilingPitch = null)
    {
        DateTime nowUtc = utcNowOverride ?? DateTime.UtcNow;
        string cleanName = (roomName ?? "").Trim();
        if (cleanName.Length > 80) cleanName = cleanName[..80].Trim();
        string? cleanSummary = string.IsNullOrWhiteSpace(summary) ? null : summary.Trim();
        if (cleanSummary is { Length: > 240 }) cleanSummary = cleanSummary[..240].Trim();

        List<MuseRoomLandmark> cleanLandmarks = (landmarks ?? Array.Empty<MuseRoomLandmark>())
            .Where(l => !string.IsNullOrWhiteSpace(l.Label))
            .Take(24)
            .Select(l => new MuseRoomLandmark
            {
                Label = l.Label.Trim().Length > 60 ? l.Label.Trim()[..60].Trim() : l.Label.Trim(),
                Camera = NormalizeCamera(l.Camera),
                Yaw = Math.Round(Math.Clamp(double.IsFinite(l.Yaw) ? l.Yaw : 0.0, -85.0, 85.0), 1),
                Pitch = Math.Round(Math.Clamp(double.IsFinite(l.Pitch) ? l.Pitch : MuseHeadController.ActiveRestPitchDeg, MuseHeadController.MinPitchDeg, 90.0), 1),
                Description = (l.Description ?? "").Trim().Length > 200
                    ? l.Description!.Trim()[..200].Trim()
                    : (l.Description ?? "").Trim(),
            })
            .ToList();

        lock (_lock)
        {
            EnsureLoadedLocked();
            byte[]? effectiveThumb = referenceThumb32x24 is { Length: ThumbByteCount }
                ? referenceThumb32x24
                : _pendingReferenceThumb;

            MuseRoomEntry? existing = null;
            if (!string.IsNullOrWhiteSpace(roomId))
            {
                existing = _data.Rooms.FirstOrDefault(r => string.Equals(r.Id, roomId.Trim(), StringComparison.OrdinalIgnoreCase));
            }
            if (existing is null && cleanName.Length > 0)
            {
                existing = _data.Rooms.FirstOrDefault(r => string.Equals(r.Name, cleanName, StringComparison.OrdinalIgnoreCase));
            }

            bool matchedExisting = existing is not null;
            if (existing is null)
            {
                existing = new MuseRoomEntry
                {
                    Id = BuildRoomId(cleanName),
                    Name = cleanName.Length > 0 ? cleanName : "Pièce inconnue",
                };
                _data.Rooms.Add(existing);
            }
            else if (cleanName.Length > 0)
            {
                existing.Name = cleanName;
            }

            existing.UpdatedUtc = nowUtc;
            existing.Landmarks = cleanLandmarks;
            if (cleanSummary is not null)
            {
                existing.Summary = cleanSummary;
            }
            if (ceilingPitch.HasValue && double.IsFinite(ceilingPitch.Value))
            {
                existing.CeilingPitchDeg = Math.Round(
                    Math.Clamp(ceilingPitch.Value, MinScanPitchDeg, MuseHeadController.MaxPitchDeg),
                    1);
            }
            if (effectiveThumb is { Length: ThumbByteCount })
            {
                existing.ReferenceThumbBase64 = Convert.ToBase64String(effectiveThumb);
            }
            if (_pendingYawThumbs is { Count: >= 2 })
            {
                existing.ReferenceYawThumbs = _pendingYawThumbs.Select(t => t.Clone()).ToList();
            }

            _data.CurrentRoomId = existing.Id;
            _currentYawOffsetDeg = 0.0; // carte fraîchement scannée -> décalage remis à 0°
            _pendingReferenceThumb = null;
            _pendingYawThumbs = null;
            SaveLocked();
            return (existing.Clone(), matchedExisting);
        }
    }

    /// <summary>
    /// Mémorise l'angle de pitch où se trouve le plafond pour la pièce active (ou <paramref name="roomId"/>)
    /// sans écraser les repères ni le résumé. Repère informatif uniquement : ne limite pas le suivi vers le haut.
    /// </summary>
    public MuseRoomEntry? SetCeilingPitch(
        double ceilingPitchDeg,
        string? roomId = null,
        DateTime? utcNowOverride = null)
    {
        if (!double.IsFinite(ceilingPitchDeg)) return null;
        double clamped = Math.Round(
            Math.Clamp(ceilingPitchDeg, MinScanPitchDeg, MuseHeadController.MaxPitchDeg),
            1);
        DateTime nowUtc = utcNowOverride ?? DateTime.UtcNow;

        lock (_lock)
        {
            EnsureLoadedLocked();
            MuseRoomEntry? target = null;
            if (!string.IsNullOrWhiteSpace(roomId))
            {
                target = _data.Rooms.FirstOrDefault(r => string.Equals(r.Id, roomId.Trim(), StringComparison.OrdinalIgnoreCase));
            }
            else if (!string.IsNullOrWhiteSpace(_data.CurrentRoomId))
            {
                target = _data.Rooms.FirstOrDefault(r => string.Equals(r.Id, _data.CurrentRoomId, StringComparison.OrdinalIgnoreCase));
            }
            if (target is null) return null;

            target.CeilingPitchDeg = clamped;
            target.UpdatedUtc = nowUtc;
            SaveLocked();
            return target.Clone();
        }
    }

    public (MuseRoomEntry Room, MuseRoomLandmark Landmark)? FindLandmark(string? query)
    {
        MuseRoomEntry? current = GetCurrentRoom();
        if (current is null || current.Landmarks.Count == 0 || string.IsNullOrWhiteSpace(query)) return null;

        string normQuery = NormalizeMatchText(query);
        if (normQuery.Length == 0) return null;
        string[] queryTokens = ExtractMatchTokens(normQuery);

        MuseRoomLandmark? best = null;
        int bestScore = 0;

        foreach (MuseRoomLandmark lm in current.Landmarks)
        {
            string normLabel = NormalizeMatchText(lm.Label);
            string normDesc = NormalizeMatchText(lm.Description);
            int score = 0;

            if (normLabel == normQuery) score += 100;
            else if (normLabel.Contains(normQuery, StringComparison.Ordinal)) score += 60;
            else if (normQuery.Contains(normLabel, StringComparison.Ordinal) && normLabel.Length >= 3) score += 50;

            foreach (string rawTok in queryTokens)
            {
                foreach (string tok in ExpandSynonyms(rawTok))
                {
                    if (normLabel.Contains(tok, StringComparison.Ordinal)) score += 20;
                    else if (normDesc.Contains(tok, StringComparison.Ordinal)) score += 8;
                }
            }

            if (score > bestScore)
            {
                bestScore = score;
                best = lm;
            }
        }

        return best is not null && bestScore >= 16 ? (current, best) : null;
    }

    public bool TranscriptMentionsCurrentRoomLandmark(string? transcript)
    {
        if (string.IsNullOrWhiteSpace(transcript)) return false;
        MuseRoomEntry? current = GetCurrentRoom();
        if (current is null || current.Landmarks.Count == 0) return false;

        string norm = NormalizeMatchText(transcript);
        string[] tokens = ExtractMatchTokens(norm);
        if (tokens.Length == 0) return false;

        foreach (MuseRoomLandmark lm in current.Landmarks)
        {
            string[] lmTokens = ExtractMatchTokens(NormalizeMatchText(lm.Label));
            foreach (string t in tokens)
            {
                foreach (string expanded in ExpandSynonyms(t))
                {
                    if (lmTokens.Any(lt => lt == expanded || (expanded.Length >= 4 && lt.StartsWith(expanded, StringComparison.Ordinal))))
                    {
                        return true;
                    }
                }
            }
        }
        return false;
    }

    public string? BuildContextSummary()
    {
        MuseRoomEntry? current = GetCurrentRoom();
        if (current is null) return null;

        var parts = new List<string>(4);
        string header = string.IsNullOrWhiteSpace(current.Summary)
            ? $"Pièce actuelle : {current.Name}"
            : $"Pièce actuelle : {current.Name} ({current.Summary})";
        parts.Add(header);

        var front = current.Landmarks.Where(l => NormalizeCamera(l.Camera) == "front").Take(6).ToList();
        var back = current.Landmarks.Where(l => NormalizeCamera(l.Camera) == "back").Take(5).ToList();
        double yawOffset = CurrentYawOffsetDeg;
        if (Math.Abs(yawOffset) >= 2.0)
        {
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"Décalage base détecté : {yawOffset:+0.0;-0.0;0.0}° (appliqué automatiquement par room.look_at)"));
        }
        if (current.CeilingPitchDeg.HasValue)
        {
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"Plafond ≈ {current.CeilingPitchDeg.Value:0}° (repère, pas une limite pour suivre quelqu'un debout)"));
        }
        if (front.Count > 0)
        {
            string fText = string.Join(", ", front.Select(l =>
                string.Create(CultureInfo.InvariantCulture, $"{l.Label} (yaw={Math.Clamp(l.Yaw + yawOffset, -85.0, 85.0):0}°, pitch={l.Pitch:0}°)")));
            parts.Add($"Devant (appelle `room.look_at(landmark)` pour regarder ; si `visual_fallback=true`, lis la photo via `capture_id` et ajuste avec `head.move` si le repère est décalé ou absent) : {fText}");
        }
        if (back.Count > 0)
        {
            string bText = string.Join(", ", back.Select(l => l.Label));
            parts.Add($"Derrière (hors portée moteur) : {bText}");
        }
        return string.Join(" | ", parts);
    }

    private static string NormalizeMatchText(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return "";
        string formD = input.Trim().ToLowerInvariant().Normalize(System.Text.NormalizationForm.FormD);
        var sb = new System.Text.StringBuilder(formD.Length);
        foreach (char c in formD)
        {
            var cat = CharUnicodeInfo.GetUnicodeCategory(c);
            if (cat == UnicodeCategory.NonSpacingMark) continue;
            sb.Append(char.IsLetterOrDigit(c) ? c : ' ');
        }
        return string.Join(' ', sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    private static string[] ExtractMatchTokens(string norm)
    {
        if (norm.Length == 0) return Array.Empty<string>();
        return norm.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(t => t.Length >= 2 && t is not ("le" or "la" or "les" or "un" or "une" or "des" or "du" or "de" or "au" or "aux" or "et" or "ou" or "en" or "est" or "sur" or "par" or "ton" or "ta" or "ma" or "mon"))
            .ToArray();
    }

    private static IEnumerable<string> ExpandSynonyms(string token)
    {
        yield return token;
        if (token is "tele" or "television" or "ecran") yield return "tv";
        else if (token is "tv") yield return "tele";
        else if (token is "divan" or "sofa") yield return "canape";
        else if (token is "pi" or "rpi") yield return "raspberry";
        else if (token is "cheminee") yield return "foyer";
        else if (token is "baie") yield return "fenetre";
    }

    /// <summary>
    /// Réduit un JPEG en vignette 32×24 niveaux de gris (768 octets) pour comparaison locale à 0 token IA.
    /// </summary>
    public static byte[]? ComputeThumbnail32x24(byte[]? jpegBytes)
    {
        if (jpegBytes is not { Length: > 0 }) return null;
        using SKBitmap? src = SKBitmap.Decode(jpegBytes);
        if (src is null || src.Width <= 0 || src.Height <= 0) return null;
        using SKBitmap? resized = src.Resize(new SKImageInfo(ThumbWidth, ThumbHeight, SKColorType.Bgra8888, SKAlphaType.Premul), SKSamplingOptions.Default);
        if (resized is null) return null;

        byte[] gray = new byte[ThumbByteCount];
        int idx = 0;
        for (int y = 0; y < ThumbHeight; y++)
        {
            for (int x = 0; x < ThumbWidth; x++)
            {
                SKColor px = resized.GetPixel(x, y);
                int luma = (int)Math.Round(0.299 * px.Red + 0.587 * px.Green + 0.114 * px.Blue);
                gray[idx++] = (byte)Math.Clamp(luma, 0, 255);
            }
        }
        return gray;
    }

    /// <summary>
    /// Écart moyen absolu (0..255) entre deux vignettes 32×24 niveaux de gris.
    /// </summary>
    public static double ComputeThumbnailMeanAbsDiff(byte[] a, byte[] b)
    {
        if (a.Length != ThumbByteCount || b.Length != ThumbByteCount) return 255.0;
        long sum = 0;
        for (int i = 0; i < ThumbByteCount; i++)
        {
            sum += Math.Abs(a[i] - b[i]);
        }
        return (double)sum / ThumbByteCount;
    }

    public static string FormatTileLabel(string camera, double yaw, double? pitch = null)
    {
        string camFr = NormalizeCamera(camera) == "back" ? "ARRIÈRE" : "AVANT";
        string yawText = yaw > 0.0
            ? string.Create(CultureInfo.InvariantCulture, $"+{yaw:0}°")
            : string.Create(CultureInfo.InvariantCulture, $"{yaw:0}°");
        if (pitch.HasValue && double.IsFinite(pitch.Value))
        {
            string pitchText = string.Create(CultureInfo.InvariantCulture, $"P{pitch.Value:0}°");
            return $"{camFr} {yawText} ({pitchText})";
        }
        return $"{camFr} {yawText}";
    }

    /// <summary>
    /// Assemble une grille de tuiles panoramiques (ligne 0 = AVANT, ligne 1 = ARRIÈRE,
    /// colonnes = angles yaw ordonnés) dans une seule mosaïque JPEG SkiaSharp étiquetée sous <paramref name="maxBytes"/>.
    /// </summary>
    public static byte[] BuildMosaic3x2Jpeg(
        IReadOnlyList<MuseRoomScanTile> tiles,
        int maxBytes = MosaicTargetMaxBytes,
        int tileWidth = MosaicTileWidth,
        int tileHeight = MosaicTileHeight,
        IReadOnlyList<double>? yawAngles = null)
    {
        IReadOnlyList<double> yaws = yawAngles is { Count: > 0 } ? yawAngles : ScanYawAngles;
        int cols = yaws.Count;
        int w = Math.Max(160, tileWidth) * cols;
        int h = Math.Max(120, tileHeight) * 2;
        using var bmp = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(bmp))
        {
            canvas.Clear(new SKColor(18, 22, 28));

            using var badgePaint = new SKPaint { Color = new SKColor(0, 0, 0, 185), IsAntialias = true };
            using var borderPaint = new SKPaint { Color = new SKColor(255, 255, 255, 110), IsStroke = true, StrokeWidth = 2f, IsAntialias = true };
            using var textPaint = new SKPaint { Color = SKColors.White, IsAntialias = true };
            using var missingTextPaint = new SKPaint { Color = new SKColor(200, 210, 225), IsAntialias = true };
            float fontSize = Math.Max(18f, tileHeight * 0.056f);
            using var labelFont = new SKFont(SKTypeface.FromFamilyName("Segoe UI", SKFontStyle.Bold) ?? SKTypeface.Default, fontSize);
            using var missingFont = new SKFont(SKTypeface.Default, Math.Max(14f, tileHeight * 0.045f));

            // Ordre canonique : ligne 0 = AVANT, ligne 1 = ARRIÈRE
            for (int row = 0; row < 2; row++)
            {
                string cam = row == 0 ? "front" : "back";
                for (int col = 0; col < cols; col++)
                {
                    double yaw = yaws[col];
                    float x0 = col * tileWidth;
                    float y0 = row * tileHeight;
                    var dest = new SKRect(x0, y0, x0 + tileWidth, y0 + tileHeight);

                    MuseRoomScanTile? tile = tiles.FirstOrDefault(t =>
                        NormalizeCamera(t.Camera) == cam && Math.Abs(t.Yaw - yaw) < 1.0);
                    string label = !string.IsNullOrWhiteSpace(tile?.Label)
                        ? tile!.Label
                        : FormatTileLabel(cam, yaw, tile?.Pitch);

                    bool drewImage = false;
                    if (tile?.JpegBytes is { Length: > 0 } jpg)
                    {
                        using SKBitmap? decoded = SKBitmap.Decode(jpg);
                        if (decoded is not null && decoded.Width > 0 && decoded.Height > 0)
                        {
                            canvas.DrawBitmap(decoded, dest, new SKSamplingOptions(SKFilterMode.Linear));
                            drewImage = true;
                        }
                    }

                    if (!drewImage)
                    {
                        canvas.DrawText("indisponible", dest.MidX, dest.MidY, SKTextAlign.Center, missingFont, missingTextPaint);
                    }

                    // Bordure fine entre les tuiles
                    canvas.DrawRect(dest, borderPaint);

                    // Badge texte incrusté en haut à gauche
                    float textWidth = labelFont.MeasureText(label);
                    float padX = 12f;
                    float badgeH = fontSize + 14f;
                    var badgeRect = new SKRect(x0 + 10f, y0 + 10f, x0 + 10f + textWidth + padX * 2f, y0 + 10f + badgeH);
                    canvas.DrawRoundRect(badgeRect, 8f, 8f, badgePaint);
                    canvas.DrawText(label, badgeRect.Left + padX, badgeRect.MidY + fontSize * 0.35f, SKTextAlign.Left, labelFont, textPaint);
                }
            }
        }

        byte[]? encoded = MuseDeviceTools.EncodeBitmapUnderBudget(bmp, maxBytes);
        if (encoded is { Length: > 0 }) return encoded;
        using SKData fallback = bmp.Encode(SKEncodedImageFormat.Jpeg, 45);
        return fallback.ToArray();
    }

    private static string NormalizeCamera(string? camera)
    {
        string c = (camera ?? "").Trim().ToLowerInvariant();
        return c is "back" or "rear" or "arriere" or "arrière" ? "back" : "front";
    }

    private static string BuildRoomId(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "room-" + Guid.NewGuid().ToString("N")[..8];
        }
        var sb = new System.Text.StringBuilder(name.Length);
        bool prevDash = false;
        foreach (char ch in name.Trim().ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(ch);
                prevDash = false;
            }
            else if (!prevDash && sb.Length > 0)
            {
                sb.Append('-');
                prevDash = true;
            }
        }
        string slug = sb.ToString().Trim('-');
        return slug.Length > 0 ? slug : "room-" + Guid.NewGuid().ToString("N")[..8];
    }

    private void EnsureLoadedLocked()
    {
        if (_loaded) return;
        _loaded = true;
        try
        {
            if (File.Exists(_filePath))
            {
                string json = File.ReadAllText(_filePath);
                _data = JsonSerializer.Deserialize<MuseRoomsFile>(json) ?? new MuseRoomsFile();
                _data.Rooms ??= new List<MuseRoomEntry>();
            }
        }
        catch
        {
            _data = new MuseRoomsFile();
        }
    }

    private void SaveLocked()
    {
        string? dir = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        string tmp = _filePath + ".tmp";
        string json = JsonSerializer.Serialize(_data, JsonOpts);
        File.WriteAllText(tmp, json);
        File.Move(tmp, _filePath, overwrite: true);
    }
}
