using System.Globalization;
using MuseTablet.Muse;
using SkiaSharp;

namespace MuseTablet.UI;

internal enum SettingsTab
{
    Audio = 0,
    Stt = 1,
    Routines = 2,
    Spotify = 3,
    Head = 4,
    Tv = 5,
}

internal enum SettingsHitKind
{
    None,
    Close,
    TabAudio,
    TabStt,
    TabRoutines,
    TabSpotify,
    Speaker,
    Mic,
    SttToggle,
    TestSound,
    ResetAudio,
    Reconnect,
    Update,
    PendingDeliver,
    PendingDismiss,
    RoutineToggle,
    RoutineTest,
    RoutineDelete,
    SttPrimaryLocal,
    SttPrimaryMeta,
    SttLocalToggle,
    SttLocalPaste,
    SttLocalTest,
    SttMetaToggle,
    SttMetaPaste,
    SttMetaToggleReveal,
    SttMetaBudgetDown,
    SttMetaBudgetUp,
    SttWakeCollect,
    SpotifyPasteClientId,
    SpotifyToggleRevealClientId,
    SpotifyConnect,
    SpotifyDisconnect,
    SpotifyPastePlaylist,
    SpotifyOpenPlayer,
    SpotifyPlayFavorite,
    SpotifyDeleteFavorite,
    TabHead,
    HeadEdit,
    HeadPaste,
    HeadTest,
    HeadGoRest,
    HeadGoSleep,
    HeadRelax,
    TabTv,
    TvDetect,
    TvSavedPairOrTest,
    TvSavedRename,
    TvSavedDelete,
    TvDetectedAdd,
    RoutinesFilterAll,
    RoutinesFilterRoutines,
    RoutinesFilterCommands,
}

internal enum RoutinesFilterKind
{
    All = 0,
    Routines = 1,
    Commands = 2,
}

internal readonly record struct SettingsHit(SettingsHitKind Kind, int DeviceNumber, string? TargetId = null);

/// <summary>
/// Panneau tactile natif « Paramètres » (SkiaSharp, zéro WebView) :
/// - Onglet Audio : 2 colonnes scrollables au doigt (Speakers / Micros), accès STT, Tester le son, Reset audio, Reconnecter, MAJ NAS.
/// - Onglet STT : choix principal Local vs Meta Voice Transcribe (avec fallback croisé + fallback final Muse WAV),
///   IP locale (Coller / Tester), clé API Meta (Coller / Afficher-Masquer), budget max mensuel (5 $ par défaut), collecte 5× Hey Patate.
/// - Onglet Routines : bandeau orange si un message est en attente + cartes scrollables au doigt (ON/OFF, Tester, Supprimer).
/// </summary>
internal sealed class MuseSettingsPanel : IDisposable
{
    internal const float Margin = 20f;
    internal const float ColumnGap = 12f;
    internal const float HeaderY0 = 96f;
    internal const float ListY0 = 142f;
    internal const float ItemHeight = 74f;
    internal const float ItemGap = 10f;
    internal const float SttHeight = 56f;
    internal const float BonusHeight = 66f;
    internal const float UpdateHeight = 58f;
    internal const float RowGap = 10f;
    internal const float FooterHeight = 34f;
    internal const float PendingBannerHeight = 82f;
    internal const float RoutinesFilterHeight = 40f;
    internal const float RoutineCardHeight = 148f;
    internal const float RoutineCardGap = 12f;
    internal const int RoutinesScrollColumn = 2;
    internal const int SpotifyPlaylistsScrollColumn = 3;
    internal const int TvScrollColumn = 4;
    internal const float SpotifyPlaylistRowHeight = 52f;
    internal const float SpotifyPlaylistRowGap = 8f;
    internal const float TvRowHeight = 82f;
    internal const float TvRowGap = 10f;

    private readonly SKFont _titleFont = new(SKTypeface.Default, 26f);
    private readonly SKFont _subtitleFont = new(SKTypeface.Default, 15f);
    private readonly SKFont _columnFont = new(SKTypeface.Default, 17f);
    private readonly SKFont _itemFont = new(SKTypeface.Default, 17f);
    private readonly SKFont _bonusFont = new(SKTypeface.Default, 19f);
    private readonly SKFont _footerFont = new(SKTypeface.Default, 14f);
    private readonly SKFont _cardTitleFont = new(SKTypeface.Default, 20f);
    private readonly SKFont _cardActionFont = new(SKTypeface.Default, 16f);
    private readonly SKPaint _dimPaint = new() { Color = new SKColor(4, 6, 12, 236) };
    private readonly SKPaint _chipBgPaint = new() { Color = new SKColor(22, 32, 52, 235), IsAntialias = true };
    private readonly SKPaint _activeBgPaint = new() { Color = new SKColor(46, 98, 200), IsAntialias = true };
    private readonly SKPaint _activeBorderPaint = new() { Color = new SKColor(140, 200, 255), Style = SKPaintStyle.Stroke, StrokeWidth = 2.5f, IsAntialias = true };
    private readonly SKPaint _idleBgPaint = new() { Color = new SKColor(24, 32, 50), IsAntialias = true };
    private readonly SKPaint _idleBorderPaint = new() { Color = new SKColor(62, 74, 100), Style = SKPaintStyle.Stroke, StrokeWidth = 1.5f, IsAntialias = true };
    private readonly SKPaint _fieldBgPaint = new() { Color = new SKColor(12, 18, 30), IsAntialias = true };
    private readonly SKPaint _resetBgPaint = new() { Color = new SKColor(64, 30, 26), IsAntialias = true };
    private readonly SKPaint _resetBorderPaint = new() { Color = new SKColor(235, 150, 90), Style = SKPaintStyle.Stroke, StrokeWidth = 2f, IsAntialias = true };
    private readonly SKPaint _onBgPaint = new() { Color = new SKColor(28, 118, 86), IsAntialias = true };
    private readonly SKPaint _onBorderPaint = new() { Color = new SKColor(102, 230, 178), Style = SKPaintStyle.Stroke, StrokeWidth = 2f, IsAntialias = true };
    private readonly SKPaint _orangeBannerBgPaint = new() { Color = new SKColor(72, 40, 14, 240), IsAntialias = true };
    private readonly SKPaint _orangeBorderPaint = new() { Color = new SKColor(255, 154, 42), Style = SKPaintStyle.Stroke, StrokeWidth = 2.5f, IsAntialias = true };
    private readonly SKPaint _orangeButtonBgPaint = new() { Color = new SKColor(218, 112, 20), IsAntialias = true };
    private readonly SKPaint _orangeDotPaint = new() { Color = new SKColor(255, 156, 36), IsAntialias = true };
    private readonly SKPaint _dangerConfirmBgPaint = new() { Color = new SKColor(178, 42, 42), IsAntialias = true };
    private readonly SKPaint _dangerConfirmBorderPaint = new() { Color = new SKColor(255, 130, 130), Style = SKPaintStyle.Stroke, StrokeWidth = 2.2f, IsAntialias = true };
    private readonly SKPaint _pillBgPaint = new() { Color = new SKColor(32, 48, 76), IsAntialias = true };
    private readonly SKPaint _whitePaint = new() { Color = SKColors.White, IsAntialias = true };
    private readonly SKPaint _mutedPaint = new() { Color = new SKColor(175, 200, 230), IsAntialias = true };
    private readonly SKPaint _idleTextPaint = new() { Color = new SKColor(150, 165, 190), IsAntialias = true };
    private readonly SKPaint _warnPaint = new() { Color = new SKColor(255, 190, 90), IsAntialias = true };
    private readonly SKPaint _okTextPaint = new() { Color = new SKColor(118, 238, 180), IsAntialias = true };
    private readonly SKPaint _scrollPaint = new() { Color = new SKColor(120, 150, 200, 130), IsAntialias = true };
    private readonly SKPaint _iconStroke = new()
    {
        Color = SKColors.White,
        Style = SKPaintStyle.Stroke,
        StrokeWidth = 2.4f,
        StrokeCap = SKStrokeCap.Round,
        StrokeJoin = SKStrokeJoin.Round,
        IsAntialias = true,
    };

    private float _speakerScroll;
    private float _micScroll;
    private float _routineScroll;
    public RoutinesFilterKind RoutinesFilter { get; set; } = RoutinesFilterKind.All;

    public IReadOnlyList<MuseRoutine> FilteredRoutines => RoutinesFilter switch
    {
        RoutinesFilterKind.Routines => Routines.Where(r => !r.IsCommandTrigger).ToList(),
        RoutinesFilterKind.Commands => Routines.Where(r => r.IsCommandTrigger).ToList(),
        _ => Routines,
    };

    public void ResetRoutinesScroll() => _routineScroll = 0f;
    private float _spotifyPlaylistScroll;
    private float _tvScroll;
    private string? _notice;
    private DateTime _noticeUtc;
    private string? _confirmDeleteRoutineId;
    private DateTime _confirmDeleteUntilUtc;

    public SettingsTab ActiveTab { get; set; } = SettingsTab.Audio;
    public IReadOnlyList<MuseAudioDeviceInfo> Speakers { get; private set; } = Array.Empty<MuseAudioDeviceInfo>();
    public IReadOnlyList<MuseAudioDeviceInfo> Mics { get; private set; } = Array.Empty<MuseAudioDeviceInfo>();
    public IReadOnlyList<MuseRoutine> Routines { get; private set; } = Array.Empty<MuseRoutine>();
    public MusePendingRoutine? PendingRoutine { get; private set; }
    public bool SpeakerFallback { get; private set; }
    public bool MicFallback { get; private set; }
    public string UpdateLine { get; private set; } = "Mises à jour : vérification…";
    public bool UpdateActionAvailable { get; private set; }

    // État STT (synchronisé depuis MuseAudioSelection dans Refresh)
    public bool PcSttEnabled { get; private set; } = true;
    public string PcSttHostLabel { get; private set; } = "";
    public string LocalTestStatus { get; set; } = "Clique sur « Tester » pour vérifier le serveur LAN";
    public bool LocalTestOk { get; set; }
    public bool MetaAsrEnabled { get; private set; }
    public string? MetaAsrApiKey { get; private set; }
    public bool RevealMetaApiKey { get; set; }
    public double MetaAsrMonthlyBudgetUsd { get; private set; } = MuseAudioSelection.DefaultMetaMonthlyBudgetUsd;
    public double MetaAsrCurrentMonthUsd { get; private set; }
    public SttProviderKind SttPrimary { get; private set; } = SttProviderKind.Local;
    public string FallbackChainLabel { get; private set; } = "PC Local → Muse WAV";

    // État Spotify (synchronisé depuis MuseSpotifyClient)
    public string SpotifyClientId { get; private set; } = "";
    public bool RevealSpotifyClientId { get; set; }
    public bool SpotifyConnected { get; private set; }
    public string? SpotifyAccountName { get; private set; }
    public IReadOnlyList<MuseSpotifyFavoritePlaylist> SpotifyFavoritePlaylists { get; private set; } = Array.Empty<MuseSpotifyFavoritePlaylist>();
    public string SpotifyStatusLine { get; set; } = $"Redirect URI : {MuseSpotifyClient.RedirectUri}";

    // État Tête / PiServoServer (synchronisé depuis motion.json)
    public string HeadEndpointLabel { get; private set; } = "127.0.0.1:9080";
    public string HeadTestStatus { get; set; } = "Touche « Tester » pour vérifier la connexion au Robot Controller";
    public bool HeadTestOk { get; set; }

    // État TV (synchronisé depuis tv-devices.json + scan LAN)
    public IReadOnlyList<MuseTvDevice> SavedTvs { get; private set; } = Array.Empty<MuseTvDevice>();
    public IReadOnlyList<MuseTvDiscoveryEntry> DetectedTvs { get; private set; } = Array.Empty<MuseTvDiscoveryEntry>();
    public bool TvScanning { get; set; }
    public string TvStatusLine { get; set; } = "Touche « Détecter » pour trouver les TV Samsung et Google TV allumées";

    public void SyncTvState(MuseTvDeviceStore? tvDevices)
    {
        if (tvDevices is null) return;
        SavedTvs = tvDevices.List();
        _tvScroll = ClampTvScroll(_tvScroll, SavedTvs.Count + DetectedTvs.Count, LastHeight);
    }

    public void SetDetectedTvs(IReadOnlyList<MuseTvDiscoveryEntry> detected)
    {
        DetectedTvs = detected ?? Array.Empty<MuseTvDiscoveryEntry>();
        _tvScroll = ClampTvScroll(_tvScroll, SavedTvs.Count + DetectedTvs.Count, LastHeight);
    }

    public void SyncHeadState()
    {
        (string host, int port) = MuseHeadController.ResolveEndpoint();
        HeadEndpointLabel = $"{host}:{port}";
    }

    public void SyncSpotifyState(MuseSpotifyClient? spotify)
    {
        if (spotify is null) return;
        SpotifyClientId = spotify.ClientId;
        SpotifyConnected = spotify.IsConnected;
        SpotifyAccountName = spotify.AccountName;
        SpotifyFavoritePlaylists = spotify.GetFavoritePlaylists();
        _spotifyPlaylistScroll = ClampSpotifyPlaylistScroll(_spotifyPlaylistScroll, SpotifyFavoritePlaylists.Count, LastHeight);
    }

    public void SetUpdateState(string line, bool actionAvailable)
    {
        UpdateLine = string.IsNullOrWhiteSpace(line) ? "Mises à jour" : line.Trim();
        UpdateActionAvailable = actionAvailable;
    }

    public void SetRoutines(IReadOnlyList<MuseRoutine> routines, MusePendingRoutine? pending)
    {
        Routines = routines ?? Array.Empty<MuseRoutine>();
        PendingRoutine = pending;
        _routineScroll = ClampRoutineScroll(_routineScroll, Routines.Count, LastHeight, PendingRoutine is not null);
    }

    /// <summary>Ré-énumère les périphériques WinMM (quelques ms) et synchronise l'état STT + routines + TV.</summary>
    public void Refresh(Action<string>? log = null, MuseRoutineStore? routineStore = null, MuseSpotifyClient? spotify = null, MuseTvDeviceStore? tvDevices = null)
    {
        Speakers = MuseAudioSelection.ListSpeakers(log);
        Mics = MuseAudioSelection.ListMics(log);
        SpeakerFallback = MuseAudioSelection.IsSpeakerFallbackActive();
        MicFallback = MuseAudioSelection.IsMicFallbackActive();
        SyncSttState();
        SyncSpotifyState(spotify);
        SyncHeadState();
        SyncTvState(tvDevices);
        if (routineStore is not null)
        {
            DateTime now = DateTime.Now;
            Routines = routineStore.List();
            PendingRoutine = routineStore.GetActivePending(now);
        }
        _speakerScroll = ClampScroll(_speakerScroll, Speakers.Count, LastHeight);
        _micScroll = ClampScroll(_micScroll, Mics.Count, LastHeight);
        _routineScroll = ClampRoutineScroll(_routineScroll, Routines.Count, LastHeight, PendingRoutine is not null);
    }

    public void SyncSttState()
    {
        PcSttEnabled = MuseAudioSelection.PcSttEnabled;
        PcSttHostLabel = MuseAudioSelection.PcSttHostLabel;
        MetaAsrEnabled = MuseAudioSelection.MetaAsrEnabled;
        MetaAsrApiKey = MuseAudioSelection.MetaAsrApiKey;
        MetaAsrMonthlyBudgetUsd = MuseAudioSelection.MetaAsrMonthlyBudgetUsd;
        MetaAsrCurrentMonthUsd = MuseAudioSelection.MetaAsrCurrentMonthUsd;
        SttPrimary = MuseAudioSelection.SttPrimary;
        FallbackChainLabel = MuseAudioSelection.DescribeFallbackChain();
    }

    internal void SetDevicesForTests(
        IReadOnlyList<MuseAudioDeviceInfo> speakers,
        IReadOnlyList<MuseAudioDeviceInfo> mics,
        int height)
    {
        Speakers = speakers;
        Mics = mics;
        LastHeight = height;
    }

    internal int LastHeight { get; private set; } = 1280;

    public void ShowNotice(string text)
    {
        _notice = text;
        _noticeUtc = DateTime.UtcNow;
    }

    public bool ConsumeOrArmDeleteConfirm(string routineId)
    {
        DateTime now = DateTime.UtcNow;
        if (string.Equals(_confirmDeleteRoutineId, routineId, StringComparison.OrdinalIgnoreCase)
            && now <= _confirmDeleteUntilUtc)
        {
            _confirmDeleteRoutineId = null;
            _confirmDeleteUntilUtc = DateTime.MinValue;
            return true;
        }
        _confirmDeleteRoutineId = routineId;
        _confirmDeleteUntilUtc = now.AddSeconds(4.0);
        return false;
    }

    public void ClearDeleteConfirm()
    {
        _confirmDeleteRoutineId = null;
        _confirmDeleteUntilUtc = DateTime.MinValue;
    }

    private bool IsDeleteArmed(string routineId) =>
        string.Equals(_confirmDeleteRoutineId, routineId, StringComparison.OrdinalIgnoreCase)
        && DateTime.UtcNow <= _confirmDeleteUntilUtc;

    public static SKRect CloseRect() => new(16f, 16f, 68f, 68f);

    public static SKRect TabRect(int width, SettingsTab tab)
    {
        const float spotifyW = 80f;
        const float routinesW = 104f;
        const float tvW = 48f;
        const float sttW = 54f;
        const float audioW = 68f;
        const float headW = 60f;
        const float gap = 6f;
        float right = width - Margin;
        if (tab == SettingsTab.Spotify)
        {
            return new SKRect(right - spotifyW, 16f, right, 68f);
        }
        float routRight = right - spotifyW - gap;
        if (tab == SettingsTab.Routines)
        {
            return new SKRect(routRight - routinesW, 16f, routRight, 68f);
        }
        float tvRight = routRight - routinesW - gap;
        if (tab == SettingsTab.Tv)
        {
            return new SKRect(tvRight - tvW, 16f, tvRight, 68f);
        }
        float sttRight = tvRight - tvW - gap;
        if (tab == SettingsTab.Stt)
        {
            return new SKRect(sttRight - sttW, 16f, sttRight, 68f);
        }
        float audioRight = sttRight - sttW - gap;
        if (tab == SettingsTab.Audio)
        {
            return new SKRect(audioRight - audioW, 16f, audioRight, 68f);
        }
        float headRight = audioRight - audioW - gap;
        return new SKRect(headRight - headW, 16f, headRight, 68f);
    }

    // --- Géométrie onglet TV ---

    public static SKRect TvHeaderCardRect(int width) => new(Margin, HeaderY0, width - Margin, HeaderY0 + 78f);

    public static SKRect TvDetectButtonRect(int width)
    {
        SKRect card = TvHeaderCardRect(width);
        return new SKRect(card.Right - 186f, card.Top + 14f, card.Right - 14f, card.Bottom - 14f);
    }

    public static SKRect TvListViewport(int width, int height)
    {
        SKRect header = TvHeaderCardRect(width);
        float bottom = height - Margin - FooterHeight - 8f;
        return new SKRect(Margin, header.Bottom + 12f, width - Margin, Math.Max(header.Bottom + 13f, bottom));
    }

    public SKRect TvRowRect(int index, int width, int height)
    {
        SKRect view = TvListViewport(width, height);
        float y = view.Top + index * (TvRowHeight + TvRowGap) - _tvScroll;
        return new SKRect(view.Left, y, view.Right - 12f, y + TvRowHeight);
    }

    public static SKRect TvSavedActionRect(SKRect row, int btnIndex)
    {
        // btnIndex: 0 = Associer/Tester, 1 = Renommer, 2 = Supprimer
        const float h = 42f;
        float top = row.MidY - h * 0.5f;
        if (btnIndex == 2) return new SKRect(row.Right - 110f, top, row.Right - 12f, top + h);
        if (btnIndex == 1) return new SKRect(row.Right - 220f, top, row.Right - 118f, top + h);
        return new SKRect(row.Right - 354f, top, row.Right - 228f, top + h);
    }

    public static SKRect TvDetectedAddRect(SKRect row)
    {
        const float h = 42f;
        float top = row.MidY - h * 0.5f;
        return new SKRect(row.Right - 156f, top, row.Right - 12f, top + h);
    }

    // --- Géométrie onglet Tête ---

    public static SKRect HeadCardRect(int width) => new(Margin, HeaderY0, width - Margin, HeaderY0 + 168f);

    public static SKRect HeadTestRect(int width)
    {
        SKRect card = HeadCardRect(width);
        return new SKRect(card.Right - 116f, card.Top + 56f, card.Right - 14f, card.Top + 106f);
    }

    public static SKRect HeadPasteRect(int width)
    {
        SKRect test = HeadTestRect(width);
        return new SKRect(test.Left - 112f, test.Top, test.Left - 8f, test.Bottom);
    }

    public static SKRect HeadEditRect(int width)
    {
        SKRect paste = HeadPasteRect(width);
        return new SKRect(paste.Left - 106f, paste.Top, paste.Left - 8f, paste.Bottom);
    }

    public static SKRect HeadFieldRect(int width)
    {
        SKRect card = HeadCardRect(width);
        SKRect edit = HeadEditRect(width);
        return new SKRect(card.Left + 14f, edit.Top, edit.Left - 10f, edit.Bottom);
    }

    public static SKRect HeadActionsCardRect(int width) => new(Margin, HeaderY0 + 186f, width - Margin, HeaderY0 + 318f);

    public static SKRect HeadActionButtonRect(int width, int index)
    {
        SKRect card = HeadActionsCardRect(width);
        const float padX = 14f;
        const float gap = 12f;
        float w = (card.Width - 2 * padX - 2 * gap) / 3f;
        float x0 = card.Left + padX + index * (w + gap);
        return new SKRect(x0, card.Top + 54f, x0 + w, card.Bottom - 16f);
    }

    public static void ColumnX(int width, int column, out float x0, out float x1)
    {
        float mid = width * 0.5f;
        if (column == 0)
        {
            x0 = Margin;
            x1 = mid - ColumnGap * 0.5f;
        }
        else
        {
            x0 = mid + ColumnGap * 0.5f;
            x1 = width - Margin;
        }
    }

    public static SKRect ListViewport(int width, int height, int column)
    {
        ColumnX(width, column, out float x0, out float x1);
        return new SKRect(x0, ListY0, x1, SttButtonRect(width, height).Top - RowGap);
    }

    // --- Géométrie onglet STT ---

    public static SKRect SttPrimaryRect(int width, SttProviderKind kind)
    {
        float total = width - 2 * Margin - ColumnGap;
        float w = total * 0.5f;
        float x0 = kind == SttProviderKind.Local ? Margin : Margin + w + ColumnGap;
        return new SKRect(x0, HeaderY0, x0 + w, HeaderY0 + 50f);
    }

    public static SKRect SttLocalCardRect(int width) => new(Margin, 178f, width - Margin, 314f);

    public static SKRect SttLocalToggleRect(int width)
    {
        SKRect card = SttLocalCardRect(width);
        return new SKRect(card.Right - 134f, card.Top + 10f, card.Right - 14f, card.Top + 44f);
    }

    public static SKRect SttLocalTestRect(int width)
    {
        SKRect card = SttLocalCardRect(width);
        return new SKRect(card.Right - 116f, card.Top + 54f, card.Right - 14f, card.Top + 98f);
    }

    public static SKRect SttLocalPasteRect(int width)
    {
        SKRect test = SttLocalTestRect(width);
        return new SKRect(test.Left - 112f, test.Top, test.Left - 8f, test.Bottom);
    }

    public static SKRect SttLocalFieldRect(int width)
    {
        SKRect card = SttLocalCardRect(width);
        SKRect paste = SttLocalPasteRect(width);
        return new SKRect(card.Left + 14f, paste.Top, paste.Left - 10f, paste.Bottom);
    }

    public static SKRect SttMetaCardRect(int width) => new(Margin, 326f, width - Margin, 514f);

    public static SKRect SttMetaToggleRect(int width)
    {
        SKRect card = SttMetaCardRect(width);
        return new SKRect(card.Right - 134f, card.Top + 10f, card.Right - 14f, card.Top + 44f);
    }

    public static SKRect SttMetaRevealRect(int width)
    {
        SKRect card = SttMetaCardRect(width);
        return new SKRect(card.Right - 120f, card.Top + 54f, card.Right - 14f, card.Top + 98f);
    }

    public static SKRect SttMetaPasteRect(int width)
    {
        SKRect rev = SttMetaRevealRect(width);
        return new SKRect(rev.Left - 112f, rev.Top, rev.Left - 8f, rev.Bottom);
    }

    public static SKRect SttMetaKeyFieldRect(int width)
    {
        SKRect card = SttMetaCardRect(width);
        SKRect paste = SttMetaPasteRect(width);
        return new SKRect(card.Left + 14f, paste.Top, paste.Left - 10f, paste.Bottom);
    }

    public static SKRect SttMetaBudgetUpRect(int width)
    {
        SKRect card = SttMetaCardRect(width);
        return new SKRect(card.Right - 78f, card.Top + 124f, card.Right - 14f, card.Top + 168f);
    }

    public static SKRect SttMetaBudgetDownRect(int width)
    {
        SKRect up = SttMetaBudgetUpRect(width);
        return new SKRect(up.Left - 72f, up.Top, up.Left - 8f, up.Bottom);
    }

    public static SKRect SttWakeCollectRect(int width, int height)
    {
        float y0 = Math.Min(528f, height - Margin - FooterHeight - 66f);
        return new SKRect(Margin, y0, width - Margin, y0 + 56f);
    }

    // --- Géométrie onglet Spotify ---

    public static SKRect SpotifyClientCardRect(int width) => new(Margin, 102f, width - Margin, 276f);

    public static SKRect SpotifyClientRevealRect(int width)
    {
        SKRect card = SpotifyClientCardRect(width);
        return new SKRect(card.Right - 120f, card.Top + 52f, card.Right - 14f, card.Top + 96f);
    }

    public static SKRect SpotifyClientPasteRect(int width)
    {
        SKRect rev = SpotifyClientRevealRect(width);
        return new SKRect(rev.Left - 112f, rev.Top, rev.Left - 8f, rev.Bottom);
    }

    public static SKRect SpotifyClientFieldRect(int width)
    {
        SKRect card = SpotifyClientCardRect(width);
        SKRect paste = SpotifyClientPasteRect(width);
        return new SKRect(card.Left + 14f, paste.Top, paste.Left - 10f, paste.Bottom);
    }

    public static SKRect SpotifyConnectRect(int width)
    {
        SKRect card = SpotifyClientCardRect(width);
        float w = (card.Width - 28f - 10f) * 0.65f;
        return new SKRect(card.Left + 14f, card.Top + 108f, card.Left + 14f + w, card.Top + 156f);
    }

    public static SKRect SpotifyDisconnectRect(int width)
    {
        SKRect card = SpotifyClientCardRect(width);
        SKRect conn = SpotifyConnectRect(width);
        return new SKRect(conn.Right + 10f, conn.Top, card.Right - 14f, conn.Bottom);
    }

    public static SKRect SpotifyPlaylistsCardRect(int width, int height)
    {
        SKRect openBtn = SpotifyOpenPlayerRect(width, height);
        return new SKRect(Margin, 288f, width - Margin, Math.Max(430f, openBtn.Top - 12f));
    }

    public static SKRect SpotifyPastePlaylistRect(int width, int height)
    {
        SKRect card = SpotifyPlaylistsCardRect(width, height);
        return new SKRect(card.Right - 178f, card.Top + 10f, card.Right - 14f, card.Top + 48f);
    }

    public static SKRect SpotifyPlaylistsViewport(int width, int height)
    {
        SKRect card = SpotifyPlaylistsCardRect(width, height);
        return new SKRect(card.Left + 12f, card.Top + 56f, card.Right - 12f, card.Bottom - 30f);
    }

    public SKRect SpotifyPlaylistRowRect(int index, int width, int height)
    {
        SKRect view = SpotifyPlaylistsViewport(width, height);
        float y = view.Top + index * (SpotifyPlaylistRowHeight + SpotifyPlaylistRowGap) - _spotifyPlaylistScroll;
        return new SKRect(view.Left, y, view.Right - 8f, y + SpotifyPlaylistRowHeight);
    }

    public static SKRect SpotifyPlaylistDeleteRect(SKRect row) =>
        new(row.Right - 110f, row.Top + 6f, row.Right - 6f, row.Bottom - 6f);

    public static SKRect SpotifyPlaylistPlayRect(SKRect row)
    {
        SKRect del = SpotifyPlaylistDeleteRect(row);
        return new SKRect(del.Left - 72f, row.Top + 6f, del.Left - 8f, row.Bottom - 6f);
    }

    public static SKRect SpotifyOpenPlayerRect(int width, int height)
    {
        float y0 = height - Margin - FooterHeight - 62f;
        return new SKRect(Margin, y0, width - Margin, y0 + 54f);
    }

    // --- Géométrie onglet Routines ---

    public static SKRect PendingBannerRect(int width) =>
        new(Margin, HeaderY0, width - Margin, HeaderY0 + PendingBannerHeight);

    public static SKRect PendingDismissRect(int width)
    {
        SKRect banner = PendingBannerRect(width);
        return new SKRect(banner.Right - 108f, banner.Top + 17f, banner.Right - 14f, banner.Bottom - 17f);
    }

    public static SKRect PendingDeliverRect(int width)
    {
        SKRect dismiss = PendingDismissRect(width);
        return new SKRect(dismiss.Left - 118f, dismiss.Top, dismiss.Left - 10f, dismiss.Bottom);
    }

    public static SKRect RoutinesFilterRect(int width, int index, bool hasPending)
    {
        float top = hasPending ? HeaderY0 + PendingBannerHeight + 10f : HeaderY0;
        const float gap = 10f;
        float w = (width - 2 * Margin - 2 * gap) / 3f;
        float x0 = Margin + index * (w + gap);
        return new SKRect(x0, top, x0 + w, top + RoutinesFilterHeight);
    }

    public SKRect RoutinesViewport(int width, int height) =>
        RoutinesViewport(width, height, PendingRoutine is not null);

    public static SKRect RoutinesViewport(int width, int height, bool hasPending)
    {
        float top = (hasPending ? HeaderY0 + PendingBannerHeight + 10f : HeaderY0) + RoutinesFilterHeight + 10f;
        float bottom = height - Margin - FooterHeight - 8f;
        return new SKRect(Margin, top, width - Margin, Math.Max(top + 60f, bottom));
    }

    public SKRect RoutineCardRect(int index, int width, int height)
    {
        LastHeight = height;
        SKRect view = RoutinesViewport(width, height);
        float y = view.Top + index * (RoutineCardHeight + RoutineCardGap) - _routineScroll;
        return new SKRect(view.Left, y, view.Right, y + RoutineCardHeight);
    }

    public static SKRect RoutineActionRect(SKRect card, int actionIndex)
    {
        const float padX = 14f;
        const float gap = 10f;
        const float btnH = 40f;
        float totalW = card.Width - 2 * padX - 2 * gap;
        float w = totalW / 3f;
        float x0 = card.Left + padX + actionIndex * (w + gap);
        float y1 = card.Bottom - 12f;
        return new SKRect(x0, y1 - btnH, x0 + w, y1);
    }

    // --- Géométrie onglet Audio ---

    public static SKRect SttButtonRect(int width, int height)
    {
        float y1 = BonusButtonRect(width, height, 0).Top - RowGap;
        return new SKRect(Margin, y1 - SttHeight, width - Margin, y1);
    }

    public static SKRect BonusButtonRect(int width, int height, int index)
    {
        float y1 = UpdateButtonRect(width, height).Top - RowGap;
        float total = (width - 2 * Margin) - 2 * ColumnGap;
        float w = total / 3f;
        float x0 = Margin + index * (w + ColumnGap);
        return new SKRect(x0, y1 - BonusHeight, x0 + w, y1);
    }

    public static SKRect UpdateButtonRect(int width, int height)
    {
        float y1 = height - Margin - FooterHeight;
        return new SKRect(Margin, y1 - UpdateHeight, width - Margin, y1);
    }

    public SKRect ItemRect(int column, int index, int width, int height)
    {
        LastHeight = height;
        ColumnX(width, column, out float x0, out float x1);
        float scroll = column == 0 ? _speakerScroll : _micScroll;
        float y = ListY0 + index * (ItemHeight + ItemGap) - scroll;
        return new SKRect(x0, y, x1, y + ItemHeight);
    }

    /// <returns>0 = speakers, 1 = micros, 2 = routines, -1 = hors listes.</returns>
    public int HitTestListColumn(float x, float y, int width, int height)
    {
        if (ActiveTab == SettingsTab.Routines)
        {
            return RoutinesViewport(width, height).Contains(x, y) ? RoutinesScrollColumn : -1;
        }
        if (ActiveTab == SettingsTab.Spotify)
        {
            return SpotifyPlaylistsViewport(width, height).Contains(x, y) ? SpotifyPlaylistsScrollColumn : -1;
        }
        if (ActiveTab == SettingsTab.Tv)
        {
            return TvListViewport(width, height).Contains(x, y) ? TvScrollColumn : -1;
        }
        if (ActiveTab == SettingsTab.Stt || ActiveTab == SettingsTab.Head) return -1;
        for (int col = 0; col < 2; col++)
        {
            if (ListViewport(width, height, col).Contains(x, y))
            {
                return col;
            }
        }
        return -1;
    }

    public SettingsHit HitTest(float x, float y, int width, int height)
    {
        if (CloseRect().Contains(x, y)) return new SettingsHit(SettingsHitKind.Close, -1);
        if (TabRect(width, SettingsTab.Head).Contains(x, y)) return new SettingsHit(SettingsHitKind.TabHead, -1);
        if (TabRect(width, SettingsTab.Audio).Contains(x, y)) return new SettingsHit(SettingsHitKind.TabAudio, -1);
        if (TabRect(width, SettingsTab.Stt).Contains(x, y)) return new SettingsHit(SettingsHitKind.TabStt, -1);
        if (TabRect(width, SettingsTab.Tv).Contains(x, y)) return new SettingsHit(SettingsHitKind.TabTv, -1);
        if (TabRect(width, SettingsTab.Routines).Contains(x, y)) return new SettingsHit(SettingsHitKind.TabRoutines, -1);
        if (TabRect(width, SettingsTab.Spotify).Contains(x, y)) return new SettingsHit(SettingsHitKind.TabSpotify, -1);

        if (ActiveTab == SettingsTab.Head) return HitTestHeadTab(x, y, width);
        if (ActiveTab == SettingsTab.Tv) return HitTestTvTab(x, y, width, height);
        if (ActiveTab == SettingsTab.Routines) return HitTestRoutinesTab(x, y, width, height);
        if (ActiveTab == SettingsTab.Stt) return HitTestSttTab(x, y, width, height);
        if (ActiveTab == SettingsTab.Spotify) return HitTestSpotifyTab(x, y, width, height);

        if (SttButtonRect(width, height).Contains(x, y)) return new SettingsHit(SettingsHitKind.SttToggle, -1);
        if (BonusButtonRect(width, height, 0).Contains(x, y)) return new SettingsHit(SettingsHitKind.TestSound, -1);
        if (BonusButtonRect(width, height, 1).Contains(x, y)) return new SettingsHit(SettingsHitKind.ResetAudio, -1);
        if (BonusButtonRect(width, height, 2).Contains(x, y)) return new SettingsHit(SettingsHitKind.Reconnect, -1);
        if (UpdateButtonRect(width, height).Contains(x, y)) return new SettingsHit(SettingsHitKind.Update, -1);

        for (int col = 0; col < 2; col++)
        {
            SKRect view = ListViewport(width, height, col);
            if (!view.Contains(x, y)) continue;
            IReadOnlyList<MuseAudioDeviceInfo> list = col == 0 ? Speakers : Mics;
            float scroll = col == 0 ? _speakerScroll : _micScroll;
            int index = (int)Math.Floor((y - ListY0 + scroll) / (ItemHeight + ItemGap));
            if (index < 0 || index >= list.Count) return new SettingsHit(SettingsHitKind.None, -1);
            float itemTop = ListY0 + index * (ItemHeight + ItemGap) - scroll;
            if (y > itemTop + ItemHeight) return new SettingsHit(SettingsHitKind.None, -1);
            return new SettingsHit(col == 0 ? SettingsHitKind.Speaker : SettingsHitKind.Mic, list[index].DeviceNumber);
        }
        return new SettingsHit(SettingsHitKind.None, -1);
    }

    private SettingsHit HitTestTvTab(float x, float y, int width, int height)
    {
        if (TvDetectButtonRect(width).Contains(x, y)) return new SettingsHit(SettingsHitKind.TvDetect, -1);
        SKRect view = TvListViewport(width, height);
        if (!view.Contains(x, y)) return new SettingsHit(SettingsHitKind.None, -1);

        int idx = (int)Math.Floor((y - view.Top + _tvScroll) / (TvRowHeight + TvRowGap));
        int total = SavedTvs.Count + DetectedTvs.Count;
        if (idx < 0 || idx >= total) return new SettingsHit(SettingsHitKind.None, -1);
        SKRect row = TvRowRect(idx, width, height);
        if (!row.Contains(x, y)) return new SettingsHit(SettingsHitKind.None, -1);

        if (idx < SavedTvs.Count)
        {
            MuseTvDevice d = SavedTvs[idx];
            if (TvSavedActionRect(row, 0).Contains(x, y)) return new SettingsHit(SettingsHitKind.TvSavedPairOrTest, idx, d.Id);
            if (TvSavedActionRect(row, 1).Contains(x, y)) return new SettingsHit(SettingsHitKind.TvSavedRename, idx, d.Id);
            if (TvSavedActionRect(row, 2).Contains(x, y)) return new SettingsHit(SettingsHitKind.TvSavedDelete, idx, d.Id);
            return new SettingsHit(SettingsHitKind.None, -1);
        }

        int dIdx = idx - SavedTvs.Count;
        if (TvDetectedAddRect(row).Contains(x, y))
        {
            return new SettingsHit(SettingsHitKind.TvDetectedAdd, dIdx, DetectedTvs[dIdx].IpAddress);
        }
        return new SettingsHit(SettingsHitKind.None, -1);
    }

    private static SettingsHit HitTestHeadTab(float x, float y, int width)
    {
        if (HeadEditRect(width).Contains(x, y)) return new SettingsHit(SettingsHitKind.HeadEdit, -1);
        if (HeadPasteRect(width).Contains(x, y)) return new SettingsHit(SettingsHitKind.HeadPaste, -1);
        if (HeadTestRect(width).Contains(x, y)) return new SettingsHit(SettingsHitKind.HeadTest, -1);
        if (HeadActionButtonRect(width, 0).Contains(x, y)) return new SettingsHit(SettingsHitKind.HeadGoRest, -1);
        if (HeadActionButtonRect(width, 1).Contains(x, y)) return new SettingsHit(SettingsHitKind.HeadGoSleep, -1);
        if (HeadActionButtonRect(width, 2).Contains(x, y)) return new SettingsHit(SettingsHitKind.HeadRelax, -1);
        return new SettingsHit(SettingsHitKind.None, -1);
    }

    private static SettingsHit HitTestSttTab(float x, float y, int width, int height)
    {
        if (SttPrimaryRect(width, SttProviderKind.Local).Contains(x, y)) return new SettingsHit(SettingsHitKind.SttPrimaryLocal, -1);
        if (SttPrimaryRect(width, SttProviderKind.Meta).Contains(x, y)) return new SettingsHit(SettingsHitKind.SttPrimaryMeta, -1);
        if (SttLocalToggleRect(width).Contains(x, y)) return new SettingsHit(SettingsHitKind.SttLocalToggle, -1);
        if (SttLocalPasteRect(width).Contains(x, y)) return new SettingsHit(SettingsHitKind.SttLocalPaste, -1);
        if (SttLocalTestRect(width).Contains(x, y)) return new SettingsHit(SettingsHitKind.SttLocalTest, -1);
        if (SttMetaToggleRect(width).Contains(x, y)) return new SettingsHit(SettingsHitKind.SttMetaToggle, -1);
        if (SttMetaPasteRect(width).Contains(x, y)) return new SettingsHit(SettingsHitKind.SttMetaPaste, -1);
        if (SttMetaRevealRect(width).Contains(x, y)) return new SettingsHit(SettingsHitKind.SttMetaToggleReveal, -1);
        if (SttMetaBudgetDownRect(width).Contains(x, y)) return new SettingsHit(SettingsHitKind.SttMetaBudgetDown, -1);
        if (SttMetaBudgetUpRect(width).Contains(x, y)) return new SettingsHit(SettingsHitKind.SttMetaBudgetUp, -1);
        if (SttWakeCollectRect(width, height).Contains(x, y)) return new SettingsHit(SettingsHitKind.SttWakeCollect, -1);
        return new SettingsHit(SettingsHitKind.None, -1);
    }

    private SettingsHit HitTestSpotifyTab(float x, float y, int width, int height)
    {
        if (SpotifyClientPasteRect(width).Contains(x, y)) return new SettingsHit(SettingsHitKind.SpotifyPasteClientId, -1);
        if (SpotifyClientRevealRect(width).Contains(x, y)) return new SettingsHit(SettingsHitKind.SpotifyToggleRevealClientId, -1);
        if (SpotifyConnectRect(width).Contains(x, y)) return new SettingsHit(SettingsHitKind.SpotifyConnect, -1);
        if (SpotifyDisconnectRect(width).Contains(x, y)) return new SettingsHit(SettingsHitKind.SpotifyDisconnect, -1);
        if (SpotifyPastePlaylistRect(width, height).Contains(x, y)) return new SettingsHit(SettingsHitKind.SpotifyPastePlaylist, -1);
        if (SpotifyOpenPlayerRect(width, height).Contains(x, y)) return new SettingsHit(SettingsHitKind.SpotifyOpenPlayer, -1);

        SKRect view = SpotifyPlaylistsViewport(width, height);
        if (view.Contains(x, y))
        {
            int idx = (int)Math.Floor((y - view.Top + _spotifyPlaylistScroll) / (SpotifyPlaylistRowHeight + SpotifyPlaylistRowGap));
            if (idx >= 0 && idx < SpotifyFavoritePlaylists.Count)
            {
                SKRect row = SpotifyPlaylistRowRect(idx, width, height);
                if (row.Contains(x, y))
                {
                    string uri = SpotifyFavoritePlaylists[idx].Uri;
                    if (SpotifyPlaylistDeleteRect(row).Contains(x, y))
                    {
                        return new SettingsHit(SettingsHitKind.SpotifyDeleteFavorite, idx, uri);
                    }
                    if (SpotifyPlaylistPlayRect(row).Contains(x, y))
                    {
                        return new SettingsHit(SettingsHitKind.SpotifyPlayFavorite, idx, uri);
                    }
                }
            }
        }
        return new SettingsHit(SettingsHitKind.None, -1);
    }

    private SettingsHit HitTestRoutinesTab(float x, float y, int width, int height)
    {
        bool hasPending = PendingRoutine is not null;
        if (hasPending)
        {
            if (PendingDeliverRect(width).Contains(x, y))
                return new SettingsHit(SettingsHitKind.PendingDeliver, -1, PendingRoutine!.RoutineId);
            if (PendingDismissRect(width).Contains(x, y))
                return new SettingsHit(SettingsHitKind.PendingDismiss, -1, PendingRoutine!.RoutineId);
        }

        if (RoutinesFilterRect(width, 0, hasPending).Contains(x, y)) return new SettingsHit(SettingsHitKind.RoutinesFilterAll, -1);
        if (RoutinesFilterRect(width, 1, hasPending).Contains(x, y)) return new SettingsHit(SettingsHitKind.RoutinesFilterRoutines, -1);
        if (RoutinesFilterRect(width, 2, hasPending).Contains(x, y)) return new SettingsHit(SettingsHitKind.RoutinesFilterCommands, -1);

        SKRect view = RoutinesViewport(width, height);
        if (!view.Contains(x, y)) return new SettingsHit(SettingsHitKind.None, -1);

        IReadOnlyList<MuseRoutine> visible = FilteredRoutines;
        int index = (int)Math.Floor((y - view.Top + _routineScroll) / (RoutineCardHeight + RoutineCardGap));
        if (index < 0 || index >= visible.Count) return new SettingsHit(SettingsHitKind.None, -1);

        SKRect card = RoutineCardRect(index, width, height);
        if (!card.Contains(x, y)) return new SettingsHit(SettingsHitKind.None, -1);

        MuseRoutine r = visible[index];
        if (RoutineActionRect(card, 0).Contains(x, y)) return new SettingsHit(SettingsHitKind.RoutineToggle, index, r.Id);
        if (RoutineActionRect(card, 1).Contains(x, y)) return new SettingsHit(SettingsHitKind.RoutineTest, index, r.Id);
        if (RoutineActionRect(card, 2).Contains(x, y)) return new SettingsHit(SettingsHitKind.RoutineDelete, index, r.Id);
        return new SettingsHit(SettingsHitKind.None, -1);
    }

    public void ScrollBy(int column, float dy, int height)
    {
        LastHeight = height;
        if (column == RoutinesScrollColumn)
        {
            _routineScroll = ClampRoutineScroll(_routineScroll - dy, FilteredRoutines.Count, height, PendingRoutine is not null);
            return;
        }
        if (column == TvScrollColumn)
        {
            _tvScroll = ClampTvScroll(_tvScroll - dy, SavedTvs.Count + DetectedTvs.Count, height);
            return;
        }
        if (column == SpotifyPlaylistsScrollColumn)
        {
            _spotifyPlaylistScroll = ClampSpotifyPlaylistScroll(_spotifyPlaylistScroll - dy, SpotifyFavoritePlaylists.Count, height);
            return;
        }
        int count = column == 0 ? Speakers.Count : Mics.Count;
        float next = (column == 0 ? _speakerScroll : _micScroll) - dy;
        next = ClampScroll(next, count, height);
        if (column == 0) _speakerScroll = next;
        else _micScroll = next;
    }

    private static float ClampScroll(float value, int count, int height)
    {
        float viewBottom = height - Margin - FooterHeight - UpdateHeight - RowGap - BonusHeight - RowGap - SttHeight - RowGap;
        float viewportH = Math.Max(1f, viewBottom - ListY0);
        float contentH = count * (ItemHeight + ItemGap) - ItemGap;
        return Math.Clamp(value, 0f, Math.Max(0f, contentH - viewportH));
    }

    private static float ClampRoutineScroll(float value, int count, int height, bool hasPending)
    {
        SKRect view = RoutinesViewport(800, height, hasPending);
        float contentH = count * (RoutineCardHeight + RoutineCardGap) - RoutineCardGap;
        return Math.Clamp(value, 0f, Math.Max(0f, contentH - view.Height));
    }

    private static float ClampTvScroll(float value, int count, int height)
    {
        SKRect view = TvListViewport(800, height);
        float contentH = count * (TvRowHeight + TvRowGap) - TvRowGap;
        return Math.Clamp(value, 0f, Math.Max(0f, contentH - view.Height));
    }

    private static float ClampSpotifyPlaylistScroll(float value, int count, int height)
    {
        SKRect view = SpotifyPlaylistsViewport(800, height);
        float contentH = count * (SpotifyPlaylistRowHeight + SpotifyPlaylistRowGap) - SpotifyPlaylistRowGap;
        return Math.Clamp(value, 0f, Math.Max(0f, contentH - view.Height));
    }

    public void Draw(SKCanvas canvas, int width, int height)
    {
        LastHeight = height;
        canvas.DrawRect(0f, 0f, width, height, _dimPaint);

        SKRect close = CloseRect();
        canvas.DrawRoundRect(close, 14f, 14f, _chipBgPaint);
        float qx = close.MidX;
        float qy = close.MidY;
        const float qr = 8.5f;
        canvas.DrawLine(qx - qr, qy - qr, qx + qr, qy + qr, _iconStroke);
        canvas.DrawLine(qx + qr, qy - qr, qx - qr, qy + qr, _iconStroke);

        canvas.DrawText("Paramètres", 84f, 44f, SKTextAlign.Left, _titleFont, _whitePaint);
        string subtitle = ActiveTab switch
        {
            SettingsTab.Head => "Adresse IP du Robot Controller et tests moteurs",
            SettingsTab.Tv => "Détecte et associe tes TV Samsung et Google TV",
            SettingsTab.Spotify => "Spotify Premium (lecture seule — playlists protégées)",
            SettingsTab.Routines => "Routines planifiées et outils / commandes à la demande",
            SettingsTab.Stt => "Reconnaissance vocale : Local, Meta Voice et repli Muse WAV",
            _ => "Touche un appareil pour basculer sans redémarrer",
        };
        float subMaxW = Math.Max(100f, TabRect(width, SettingsTab.Head).Left - 96f);
        canvas.DrawText(Ellipsize(subtitle, _subtitleFont, subMaxW), 84f, 66f, SKTextAlign.Left, _subtitleFont, _mutedPaint);

        DrawTabs(canvas, width);

        if (ActiveTab == SettingsTab.Head)
        {
            DrawHeadTab(canvas, width, height);
            return;
        }
        if (ActiveTab == SettingsTab.Tv)
        {
            DrawTvTab(canvas, width, height);
            return;
        }
        if (ActiveTab == SettingsTab.Spotify)
        {
            DrawSpotifyTab(canvas, width, height);
            return;
        }
        if (ActiveTab == SettingsTab.Routines)
        {
            DrawRoutinesTab(canvas, width, height);
            return;
        }
        if (ActiveTab == SettingsTab.Stt)
        {
            DrawSttTab(canvas, width, height);
            return;
        }

        DrawColumn(canvas, width, height, column: 0, title: "HAUT-PARLEURS", Speakers, _speakerScroll, SpeakerFallback);
        DrawColumn(canvas, width, height, column: 1, title: "MICROS", Mics, _micScroll, MicFallback);

        SKRect sttBtn = SttButtonRect(width, height);
        bool anyExt = PcSttEnabled || (MetaAsrEnabled && !string.IsNullOrWhiteSpace(MetaAsrApiKey));
        canvas.DrawRoundRect(sttBtn, 16f, 16f, anyExt ? _activeBgPaint : _idleBgPaint);
        canvas.DrawRoundRect(sttBtn, 16f, 16f, anyExt ? _activeBorderPaint : _idleBorderPaint);
        string sttLabel = $"STT : {FallbackChainLabel}  (configurer →)";
        canvas.DrawText(Ellipsize(sttLabel, _bonusFont, sttBtn.Width - 36f), sttBtn.MidX, sttBtn.MidY + 6f,
            SKTextAlign.Center, _bonusFont, anyExt ? _whitePaint : _idleTextPaint);

        SKRect testBtn = BonusButtonRect(width, height, 0);
        SKRect resetBtn = BonusButtonRect(width, height, 1);
        SKRect reconnectBtn = BonusButtonRect(width, height, 2);
        canvas.DrawRoundRect(testBtn, 16f, 16f, _chipBgPaint);
        canvas.DrawRoundRect(resetBtn, 16f, 16f, _resetBgPaint);
        canvas.DrawRoundRect(resetBtn, 16f, 16f, _resetBorderPaint);
        canvas.DrawRoundRect(reconnectBtn, 16f, 16f, _chipBgPaint);
        canvas.DrawText("Tester le son", testBtn.MidX, testBtn.MidY + 6f, SKTextAlign.Center, _bonusFont, _whitePaint);
        canvas.DrawText("Reset audio", resetBtn.MidX, resetBtn.MidY + 6f, SKTextAlign.Center, _bonusFont, _whitePaint);
        canvas.DrawText("Reconnecter", reconnectBtn.MidX, reconnectBtn.MidY + 6f, SKTextAlign.Center, _bonusFont, _whitePaint);

        SKRect updateBtn = UpdateButtonRect(width, height);
        canvas.DrawRoundRect(updateBtn, 16f, 16f, UpdateActionAvailable ? _activeBgPaint : _chipBgPaint);
        if (UpdateActionAvailable)
        {
            canvas.DrawRoundRect(updateBtn, 16f, 16f, _activeBorderPaint);
        }
        string updateLabel = Ellipsize(UpdateLine, _bonusFont, updateBtn.Width - 40f);
        canvas.DrawText(updateLabel, updateBtn.MidX, updateBtn.MidY + 6f, SKTextAlign.Center, _bonusFont, _whitePaint);

        string footer = _notice is not null && (DateTime.UtcNow - _noticeUtc).TotalSeconds < 5.0
            ? _notice
            : "Choix sauvegardé — repli auto si le Bluetooth est débranché";
        canvas.DrawText(footer, width * 0.5f, height - Margin - 8f, SKTextAlign.Center, _footerFont, _mutedPaint);
    }

    private void DrawTabs(SKCanvas canvas, int width)
    {
        DrawSingleTab(canvas, TabRect(width, SettingsTab.Head), "Tête", ActiveTab == SettingsTab.Head, orangeDot: false);
        DrawSingleTab(canvas, TabRect(width, SettingsTab.Audio), "Audio", ActiveTab == SettingsTab.Audio, orangeDot: false);
        DrawSingleTab(canvas, TabRect(width, SettingsTab.Stt), "STT", ActiveTab == SettingsTab.Stt, orangeDot: false);
        DrawSingleTab(canvas, TabRect(width, SettingsTab.Tv), "TV", ActiveTab == SettingsTab.Tv, orangeDot: false);
        string routLabel = Routines.Count > 0 ? $"Routines ({Routines.Count})" : "Routines";
        DrawSingleTab(canvas, TabRect(width, SettingsTab.Routines), routLabel, ActiveTab == SettingsTab.Routines, orangeDot: PendingRoutine is not null);
        DrawSingleTab(canvas, TabRect(width, SettingsTab.Spotify), "Spotify", ActiveTab == SettingsTab.Spotify, orangeDot: false);
    }

    private void DrawTvTab(SKCanvas canvas, int width, int height)
    {
        SKRect hdr = TvHeaderCardRect(width);
        canvas.DrawRoundRect(hdr, 16f, 16f, _idleBgPaint);
        canvas.DrawRoundRect(hdr, 16f, 16f, _idleBorderPaint);

        SKRect detectBtn = TvDetectButtonRect(width);
        float maxW = Math.Max(120f, detectBtn.Left - hdr.Left - 28f);
        canvas.DrawText($"TV enregistrées ({SavedTvs.Count}) · Détectées ({DetectedTvs.Count})",
            hdr.Left + 16f, hdr.Top + 31f, SKTextAlign.Left, _cardTitleFont, _whitePaint);
        canvas.DrawText(Ellipsize(TvStatusLine, _subtitleFont, maxW),
            hdr.Left + 16f, hdr.Bottom - 16f, SKTextAlign.Left, _subtitleFont, _mutedPaint);

        canvas.DrawRoundRect(detectBtn, 12f, 12f, TvScanning ? _orangeBannerBgPaint : _activeBgPaint);
        canvas.DrawRoundRect(detectBtn, 12f, 12f, TvScanning ? _orangeBorderPaint : _activeBorderPaint);
        canvas.DrawText(TvScanning ? "Scan en cours…" : "Détecter les TV",
            detectBtn.MidX, detectBtn.MidY + 6f, SKTextAlign.Center, _cardActionFont, _whitePaint);

        SKRect view = TvListViewport(width, height);
        int total = SavedTvs.Count + DetectedTvs.Count;
        if (total == 0)
        {
            canvas.DrawText("Aucune TV enregistrée", view.MidX, view.MidY - 12f, SKTextAlign.Center, _cardTitleFont, _whitePaint);
            canvas.DrawText("Allume ta Samsung Frame ou Google TV puis touche « Détecter les TV ».",
                view.MidX, view.MidY + 18f, SKTextAlign.Center, _subtitleFont, _mutedPaint);
        }
        else
        {
            canvas.Save();
            canvas.ClipRect(view, SKClipOperation.Intersect, antialias: true);
            try
            {
                for (int i = 0; i < total; i++)
                {
                    SKRect row = TvRowRect(i, width, height);
                    if (row.Bottom < view.Top || row.Top > view.Bottom) continue;
                    if (i < SavedTvs.Count)
                    {
                        DrawSavedTvRow(canvas, SavedTvs[i], row);
                    }
                    else
                    {
                        DrawDetectedTvRow(canvas, DetectedTvs[i - SavedTvs.Count], row);
                    }
                }
            }
            finally
            {
                canvas.Restore();
            }

            float contentH = total * (TvRowHeight + TvRowGap) - TvRowGap;
            if (contentH > view.Height)
            {
                float frac = view.Height / contentH;
                float thumbH = Math.Max(28f, view.Height * frac);
                float maxScroll = contentH - view.Height;
                float thumbY = view.Top + (maxScroll > 0 ? (_tvScroll / maxScroll) * (view.Height - thumbH) : 0f);
                canvas.DrawRoundRect(new SKRect(view.Right - 7f, thumbY, view.Right - 1f, thumbY + thumbH), 3f, 3f, _scrollPaint);
            }
        }

        string footer = _notice is not null && (DateTime.UtcNow - _noticeUtc).TotalSeconds < 5.0
            ? _notice
            : "Sauvegardé dans tv-devices.json — aucune IP/MAC à coder en dur";
        canvas.DrawText(Ellipsize(footer, _footerFont, width - 2 * Margin), width * 0.5f, height - Margin - 8f, SKTextAlign.Center, _footerFont, _mutedPaint);
    }

    private void DrawSavedTvRow(SKCanvas canvas, MuseTvDevice d, SKRect row)
    {
        canvas.DrawRoundRect(row, 14f, 14f, _idleBgPaint);
        canvas.DrawRoundRect(row, 14f, 14f, d.Paired ? _onBorderPaint : _activeBorderPaint);

        SKRect pairBtn = TvSavedActionRect(row, 0);
        float textMaxW = Math.Max(100f, pairBtn.Left - row.Left - 24f);
        string typeTag = d.IsSamsung ? "Samsung" : "Google TV";
        canvas.DrawText(Ellipsize($"{d.Name}  [{typeTag}]", _itemFont, textMaxW),
            row.Left + 14f, row.Top + 31f, SKTextAlign.Left, _itemFont, _whitePaint);

        string wolBadge = !string.IsNullOrWhiteSpace(d.Mac) ? $"WoL {d.Mac}" : "Sans MAC";
        string pairBadge = d.IsSamsung
            ? (d.Paired ? "Token OK" : "À associer")
            : (d.Paired ? "ADB OK" : "ADB à tester");
        string meta = $"{d.Ip}  ·  {wolBadge}  ·  {pairBadge}";
        canvas.DrawText(Ellipsize(meta, _footerFont, textMaxW),
            row.Left + 14f, row.Top + 57f, SKTextAlign.Left, _footerFont, d.Paired ? _okTextPaint : _mutedPaint);

        canvas.DrawRoundRect(pairBtn, 10f, 10f, d.Paired ? _chipBgPaint : _activeBgPaint);
        canvas.DrawRoundRect(pairBtn, 10f, 10f, d.Paired ? _onBorderPaint : _activeBorderPaint);
        canvas.DrawText(d.IsSamsung ? (d.Paired ? "Réassocier" : "Associer") : "Tester ADB",
            pairBtn.MidX, pairBtn.MidY + 5f, SKTextAlign.Center, _cardActionFont, _whitePaint);

        SKRect renBtn = TvSavedActionRect(row, 1);
        canvas.DrawRoundRect(renBtn, 10f, 10f, _chipBgPaint);
        canvas.DrawRoundRect(renBtn, 10f, 10f, _idleBorderPaint);
        canvas.DrawText("Renommer", renBtn.MidX, renBtn.MidY + 5f, SKTextAlign.Center, _cardActionFont, _whitePaint);

        SKRect delBtn = TvSavedActionRect(row, 2);
        bool armed = IsDeleteArmed("tv:" + d.Id);
        canvas.DrawRoundRect(delBtn, 10f, 10f, armed ? _dangerConfirmBgPaint : _resetBgPaint);
        canvas.DrawRoundRect(delBtn, 10f, 10f, armed ? _dangerConfirmBorderPaint : _resetBorderPaint);
        canvas.DrawText(armed ? "Confirmer ?" : "Suppr.", delBtn.MidX, delBtn.MidY + 5f, SKTextAlign.Center, _cardActionFont, _whitePaint);
    }

    private void DrawDetectedTvRow(SKCanvas canvas, MuseTvDiscoveryEntry e, SKRect row)
    {
        canvas.DrawRoundRect(row, 14f, 14f, _fieldBgPaint);
        canvas.DrawRoundRect(row, 14f, 14f, e.AlreadySavedId is null ? _orangeBorderPaint : _idleBorderPaint);

        SKRect addBtn = TvDetectedAddRect(row);
        float textMaxW = Math.Max(100f, addBtn.Left - row.Left - 24f);
        string typeTag = e.Type == MuseTvDevice.TypeSamsung ? "Samsung" : "Google TV";
        canvas.DrawText(Ellipsize($"Détectée : {e.Name}  [{typeTag}]", _itemFont, textMaxW),
            row.Left + 14f, row.Top + 31f, SKTextAlign.Left, _itemFont, _whitePaint);

        string macText = string.IsNullOrWhiteSpace(e.MacAddress) ? "MAC inconnue" : $"MAC {e.MacAddress}";
        string stateText = e.AlreadySavedId is not null ? "Déjà enregistrée (MAJ IP/MAC)" : "Nouvelle TV détectée";
        canvas.DrawText(Ellipsize($"{e.IpAddress}  ·  {macText}  ·  {stateText}", _footerFont, textMaxW),
            row.Left + 14f, row.Top + 57f, SKTextAlign.Left, _footerFont, e.AlreadySavedId is null ? _warnPaint : _mutedPaint);

        canvas.DrawRoundRect(addBtn, 10f, 10f, e.AlreadySavedId is null ? _onBgPaint : _chipBgPaint);
        canvas.DrawRoundRect(addBtn, 10f, 10f, e.AlreadySavedId is null ? _onBorderPaint : _idleBorderPaint);
        canvas.DrawText(e.AlreadySavedId is null ? "+ Ajouter" : "Mettre à jour",
            addBtn.MidX, addBtn.MidY + 5f, SKTextAlign.Center, _cardActionFont, _whitePaint);
    }

    private void DrawHeadTab(SKCanvas canvas, int width, int height)
    {
        SKRect card = HeadCardRect(width);
        canvas.DrawRoundRect(card, 16f, 16f, _idleBgPaint);
        canvas.DrawRoundRect(card, 16f, 16f, HeadTestOk ? _onBorderPaint : _idleBorderPaint);
        canvas.DrawText("Robot Controller (TCP 9080)", card.Left + 16f, card.Top + 34f, SKTextAlign.Left, _cardTitleFont, _whitePaint);

        SKRect field = HeadFieldRect(width);
        canvas.DrawRoundRect(field, 10f, 10f, _fieldBgPaint);
        canvas.DrawRoundRect(field, 10f, 10f, _idleBorderPaint);
        canvas.DrawText(Ellipsize(HeadEndpointLabel, _itemFont, field.Width - 22f),
            field.Left + 12f, field.MidY + 6f, SKTextAlign.Left, _itemFont, _whitePaint);

        SKRect editBtn = HeadEditRect(width);
        canvas.DrawRoundRect(editBtn, 10f, 10f, _chipBgPaint);
        canvas.DrawRoundRect(editBtn, 10f, 10f, _idleBorderPaint);
        canvas.DrawText("Saisir", editBtn.MidX, editBtn.MidY + 6f, SKTextAlign.Center, _cardActionFont, _whitePaint);

        DrawClipboardButton(canvas, HeadPasteRect(width), "Coller");

        SKRect testBtn = HeadTestRect(width);
        canvas.DrawRoundRect(testBtn, 10f, 10f, _activeBgPaint);
        canvas.DrawRoundRect(testBtn, 10f, 10f, _activeBorderPaint);
        canvas.DrawText("Tester", testBtn.MidX, testBtn.MidY + 6f, SKTextAlign.Center, _cardActionFont, _whitePaint);

        canvas.DrawText(Ellipsize(HeadTestStatus, _subtitleFont, card.Width - 32f),
            card.Left + 16f, card.Bottom - 22f, SKTextAlign.Left, _subtitleFont, HeadTestOk ? _okTextPaint : _mutedPaint);

        SKRect actCard = HeadActionsCardRect(width);
        canvas.DrawRoundRect(actCard, 16f, 16f, _idleBgPaint);
        canvas.DrawRoundRect(actCard, 16f, 16f, _idleBorderPaint);
        canvas.DrawText("Tests rapides moteurs (requiert la tablette branchée sur secteur)",
            actCard.Left + 16f, actCard.Top + 34f, SKTextAlign.Left, _cardTitleFont, _whitePaint);

        SKRect restBtn = HeadActionButtonRect(width, 0);
        SKRect sleepBtn = HeadActionButtonRect(width, 1);
        SKRect relaxBtn = HeadActionButtonRect(width, 2);

        canvas.DrawRoundRect(restBtn, 12f, 12f, _onBgPaint);
        canvas.DrawRoundRect(restBtn, 12f, 12f, _onBorderPaint);
        canvas.DrawText("Repos (+45°)", restBtn.MidX, restBtn.MidY + 6f, SKTextAlign.Center, _itemFont, _whitePaint);

        canvas.DrawRoundRect(sleepBtn, 12f, 12f, _activeBgPaint);
        canvas.DrawRoundRect(sleepBtn, 12f, 12f, _activeBorderPaint);
        canvas.DrawText("Dormir (OFF)", sleepBtn.MidX, sleepBtn.MidY + 6f, SKTextAlign.Center, _itemFont, _whitePaint);

        canvas.DrawRoundRect(relaxBtn, 12f, 12f, _resetBgPaint);
        canvas.DrawRoundRect(relaxBtn, 12f, 12f, _resetBorderPaint);
        canvas.DrawText("Couper PWM", relaxBtn.MidX, relaxBtn.MidY + 6f, SKTextAlign.Center, _itemFont, _whitePaint);

        string footer = _notice is not null && (DateTime.UtcNow - _noticeUtc).TotalSeconds < 5.0
            ? _notice
            : "Sauvegardé dans motion.json — actif immédiatement sans redémarrer";
        canvas.DrawText(Ellipsize(footer, _footerFont, width - 2 * Margin), width * 0.5f, height - Margin - 8f, SKTextAlign.Center, _footerFont, _mutedPaint);
    }

    private void DrawSpotifyTab(SKCanvas canvas, int width, int height)
    {
        // 1. Carte Client ID + OAuth PKCE
        SKRect cCard = SpotifyClientCardRect(width);
        canvas.DrawRoundRect(cCard, 16f, 16f, _idleBgPaint);
        canvas.DrawRoundRect(cCard, 16f, 16f, SpotifyConnected ? _onBorderPaint : _idleBorderPaint);
        string statusBadge = SpotifyConnected
            ? $"Connecté : {SpotifyAccountName ?? "Spotify Premium"}"
            : "Non connecté";
        canvas.DrawText("Compte Spotify (OAuth PKCE — lecture seule)", cCard.Left + 16f, cCard.Top + 34f, SKTextAlign.Left, _cardTitleFont, _whitePaint);
        canvas.DrawText(Ellipsize(statusBadge, _subtitleFont, 260f), cCard.Right - 16f, cCard.Top + 34f, SKTextAlign.Right, _subtitleFont,
            SpotifyConnected ? _okTextPaint : _warnPaint);

        SKRect idField = SpotifyClientFieldRect(width);
        canvas.DrawRoundRect(idField, 10f, 10f, _fieldBgPaint);
        canvas.DrawRoundRect(idField, 10f, 10f, _idleBorderPaint);
        string idDisplay = string.IsNullOrWhiteSpace(SpotifyClientId)
            ? "Client ID : (non défini — colle depuis le presse-papiers)"
            : (RevealSpotifyClientId
                ? $"Client ID : {SpotifyClientId}"
                : $"Client ID : {new string('•', Math.Min(16, SpotifyClientId.Length))} ({SpotifyClientId.Length} car.)");
        canvas.DrawText(Ellipsize(idDisplay, _itemFont, idField.Width - 22f),
            idField.Left + 12f, idField.MidY + 6f, SKTextAlign.Left, _itemFont,
            string.IsNullOrWhiteSpace(SpotifyClientId) ? _idleTextPaint : _whitePaint);

        DrawClipboardButton(canvas, SpotifyClientPasteRect(width), "Coller");

        SKRect revBtn = SpotifyClientRevealRect(width);
        canvas.DrawRoundRect(revBtn, 10f, 10f, RevealSpotifyClientId ? _activeBgPaint : _chipBgPaint);
        canvas.DrawRoundRect(revBtn, 10f, 10f, RevealSpotifyClientId ? _activeBorderPaint : _idleBorderPaint);
        canvas.DrawText(RevealSpotifyClientId ? "Masquer" : "Afficher", revBtn.MidX, revBtn.MidY + 6f, SKTextAlign.Center, _cardActionFont, _whitePaint);

        SKRect connBtn = SpotifyConnectRect(width);
        canvas.DrawRoundRect(connBtn, 12f, 12f, SpotifyConnected ? _onBgPaint : _activeBgPaint);
        canvas.DrawRoundRect(connBtn, 12f, 12f, SpotifyConnected ? _onBorderPaint : _activeBorderPaint);
        canvas.DrawText(SpotifyConnected ? "Reconnecter Spotify" : "Connecter Spotify (navigateur)",
            connBtn.MidX, connBtn.MidY + 6f, SKTextAlign.Center, _itemFont, _whitePaint);

        SKRect discBtn = SpotifyDisconnectRect(width);
        canvas.DrawRoundRect(discBtn, 12f, 12f, _resetBgPaint);
        canvas.DrawRoundRect(discBtn, 12f, 12f, _resetBorderPaint);
        canvas.DrawText("Déconnecter", discBtn.MidX, discBtn.MidY + 6f, SKTextAlign.Center, _cardActionFont, _whitePaint);

        // 2. Carte Playlists favorites (scrollable, lecture + suppression 2 taps)
        SKRect pCard = SpotifyPlaylistsCardRect(width, height);
        canvas.DrawRoundRect(pCard, 16f, 16f, _idleBgPaint);
        canvas.DrawRoundRect(pCard, 16f, 16f, _idleBorderPaint);
        canvas.DrawText($"Playlists favorites ({SpotifyFavoritePlaylists.Count})", pCard.Left + 16f, pCard.Top + 34f, SKTextAlign.Left, _cardTitleFont, _whitePaint);
        DrawClipboardButton(canvas, SpotifyPastePlaylistRect(width, height), "Ajouter URL");

        SKRect view = SpotifyPlaylistsViewport(width, height);
        canvas.Save();
        canvas.ClipRect(view);
        if (SpotifyFavoritePlaylists.Count == 0)
        {
            canvas.DrawText("Aucune playlist favorite — ajoute une URL ou demande à Patate à l'oral.",
                view.MidX, view.MidY + 5f, SKTextAlign.Center, _subtitleFont, _idleTextPaint);
        }
        else
        {
            for (int i = 0; i < SpotifyFavoritePlaylists.Count; i++)
            {
                MuseSpotifyFavoritePlaylist pl = SpotifyFavoritePlaylists[i];
                SKRect row = SpotifyPlaylistRowRect(i, width, height);
                if (row.Bottom < view.Top - 8f || row.Top > view.Bottom + 8f) continue;

                canvas.DrawRoundRect(row, 12f, 12f, _fieldBgPaint);
                canvas.DrawRoundRect(row, 12f, 12f, _idleBorderPaint);

                SKRect playBtn = SpotifyPlaylistPlayRect(row);
                SKRect delBtn = SpotifyPlaylistDeleteRect(row);
                DrawMusicNoteIcon(canvas, row.Left + 14f, row.MidY, _okTextPaint);
                float textMaxW = Math.Max(60f, playBtn.Left - (row.Left + 36f) - 10f);
                canvas.DrawText(Ellipsize(pl.Name, _itemFont, textMaxW),
                    row.Left + 36f, row.MidY + 6f, SKTextAlign.Left, _itemFont, _whitePaint);

                canvas.DrawRoundRect(playBtn, 10f, 10f, SpotifyConnected ? _onBgPaint : _chipBgPaint);
                DrawPlayIcon(canvas, playBtn, SpotifyConnected ? _whitePaint : _idleTextPaint);

                bool armed = IsDeleteArmed("sp:" + pl.Uri);
                canvas.DrawRoundRect(delBtn, 10f, 10f, armed ? _dangerConfirmBgPaint : _resetBgPaint);
                canvas.DrawRoundRect(delBtn, 10f, 10f, armed ? _dangerConfirmBorderPaint : _resetBorderPaint);
                canvas.DrawText(armed ? "Confirmer ?" : "Suppr.", delBtn.MidX, delBtn.MidY + 6f, SKTextAlign.Center, _cardActionFont, _whitePaint);
            }
        }
        canvas.Restore();

        // Barre de scroll discrète si la liste dépasse
        float totalH = SpotifyFavoritePlaylists.Count * (SpotifyPlaylistRowHeight + SpotifyPlaylistRowGap) - SpotifyPlaylistRowGap;
        if (totalH > view.Height + 1f)
        {
            float barH = Math.Max(26f, view.Height * (view.Height / totalH));
            float ratio = _spotifyPlaylistScroll / Math.Max(1f, totalH - view.Height);
            float barY = view.Top + ratio * (view.Height - barH);
            canvas.DrawRoundRect(new SKRect(view.Right - 4f, barY, view.Right, barY + barH), 2f, 2f, _scrollPaint);
        }

        canvas.DrawText(Ellipsize(SpotifyStatusLine, _footerFont, pCard.Width - 36f),
            pCard.Left + 16f, pCard.Bottom - 10f, SKTextAlign.Left, _footerFont, _okTextPaint);

        // 3. Bouton ouvrir le lecteur tactile
        SKRect openBtn = SpotifyOpenPlayerRect(width, height);
        canvas.DrawRoundRect(openBtn, 14f, 14f, SpotifyConnected ? _onBgPaint : _chipBgPaint);
        canvas.DrawRoundRect(openBtn, 14f, 14f, SpotifyConnected ? _onBorderPaint : _idleBorderPaint);
        const string openLabel = "Ouvrir le lecteur Spotify tactile";
        float openTextW = _bonusFont.MeasureText(openLabel);
        float openStartX = openBtn.MidX - (openTextW + 24f) * 0.5f;
        SKPaint openPaint = SpotifyConnected ? _whitePaint : _idleTextPaint;
        DrawMusicNoteIcon(canvas, openStartX, openBtn.MidY, openPaint);
        canvas.DrawText(openLabel, openStartX + 24f, openBtn.MidY + 6f,
            SKTextAlign.Left, _bonusFont, openPaint);

        string footer = _notice is not null && (DateTime.UtcNow - _noticeUtc).TotalSeconds < 5.0
            ? _notice
            : "Aucune permission de modification de playlist — histoires & musiques sur demande vocale";
        canvas.DrawText(Ellipsize(footer, _footerFont, width - 2 * Margin), width * 0.5f, height - Margin - 8f, SKTextAlign.Center, _footerFont, _mutedPaint);
    }

    private void DrawSingleTab(SKCanvas canvas, SKRect rect, string label, bool active, bool orangeDot)
    {
        canvas.DrawRoundRect(rect, 14f, 14f, active ? _activeBgPaint : _idleBgPaint);
        canvas.DrawRoundRect(rect, 14f, 14f, active ? _activeBorderPaint : _idleBorderPaint);
        canvas.DrawText(label, rect.MidX, rect.MidY + 6f, SKTextAlign.Center, _cardActionFont,
            active ? _whitePaint : _idleTextPaint);
        if (orangeDot)
        {
            canvas.DrawCircle(rect.Right - 10f, rect.Top + 10f, 6f, _orangeDotPaint);
        }
    }

    private void DrawSttTab(SKCanvas canvas, int width, int height)
    {
        // 1. Sélecteur de priorité principal
        SKRect pLocal = SttPrimaryRect(width, SttProviderKind.Local);
        SKRect pMeta = SttPrimaryRect(width, SttProviderKind.Meta);
        bool localFirst = SttPrimary == SttProviderKind.Local;

        canvas.DrawRoundRect(pLocal, 14f, 14f, localFirst ? _activeBgPaint : _idleBgPaint);
        canvas.DrawRoundRect(pLocal, 14f, 14f, localFirst ? _activeBorderPaint : _idleBorderPaint);
        canvas.DrawText("1er choix : PC Local", pLocal.MidX, pLocal.MidY + 6f, SKTextAlign.Center, _itemFont,
            localFirst ? _whitePaint : _idleTextPaint);

        canvas.DrawRoundRect(pMeta, 14f, 14f, !localFirst ? _activeBgPaint : _idleBgPaint);
        canvas.DrawRoundRect(pMeta, 14f, 14f, !localFirst ? _activeBorderPaint : _idleBorderPaint);
        canvas.DrawText("1er choix : Meta Voice", pMeta.MidX, pMeta.MidY + 6f, SKTextAlign.Center, _itemFont,
            !localFirst ? _whitePaint : _idleTextPaint);

        canvas.DrawText($"Chaîne active : {FallbackChainLabel}", width * 0.5f, 168f, SKTextAlign.Center, _subtitleFont, _mutedPaint);

        // 2. Carte Serveur Local
        SKRect lCard = SttLocalCardRect(width);
        canvas.DrawRoundRect(lCard, 16f, 16f, _idleBgPaint);
        canvas.DrawRoundRect(lCard, 16f, 16f, PcSttEnabled ? _activeBorderPaint : _idleBorderPaint);
        canvas.DrawText("Serveur Local (MuseSttServer LAN)", lCard.Left + 16f, lCard.Top + 34f, SKTextAlign.Left, _cardTitleFont,
            PcSttEnabled ? _whitePaint : _idleTextPaint);

        SKRect lToggle = SttLocalToggleRect(width);
        canvas.DrawRoundRect(lToggle, 12f, 12f, PcSttEnabled ? _onBgPaint : _chipBgPaint);
        canvas.DrawRoundRect(lToggle, 12f, 12f, PcSttEnabled ? _onBorderPaint : _idleBorderPaint);
        canvas.DrawText(PcSttEnabled ? "Activé (ON)" : "Inactif", lToggle.MidX, lToggle.MidY + 5f,
            SKTextAlign.Center, _cardActionFont, PcSttEnabled ? _whitePaint : _idleTextPaint);

        SKRect lField = SttLocalFieldRect(width);
        canvas.DrawRoundRect(lField, 10f, 10f, _fieldBgPaint);
        canvas.DrawRoundRect(lField, 10f, 10f, _idleBorderPaint);
        canvas.DrawText(Ellipsize($"IP : {PcSttHostLabel}", _itemFont, lField.Width - 22f),
            lField.Left + 12f, lField.MidY + 6f, SKTextAlign.Left, _itemFont, _whitePaint);

        SKRect lPaste = SttLocalPasteRect(width);
        DrawClipboardButton(canvas, lPaste, "Coller");

        SKRect lTest = SttLocalTestRect(width);
        canvas.DrawRoundRect(lTest, 10f, 10f, _activeBgPaint);
        canvas.DrawText("Tester", lTest.MidX, lTest.MidY + 6f, SKTextAlign.Center, _cardActionFont, _whitePaint);

        canvas.DrawText(Ellipsize(LocalTestStatus, _footerFont, lCard.Width - 32f),
            lCard.Left + 16f, lCard.Bottom - 12f, SKTextAlign.Left, _footerFont, LocalTestOk ? _okTextPaint : _mutedPaint);

        // 3. Carte Meta Voice Transcribe
        SKRect mCard = SttMetaCardRect(width);
        canvas.DrawRoundRect(mCard, 16f, 16f, _idleBgPaint);
        canvas.DrawRoundRect(mCard, 16f, 16f, MetaAsrEnabled ? _activeBorderPaint : _idleBorderPaint);
        canvas.DrawText("Meta Voice Transcribe (muse-voice-transcribe-1.0)", mCard.Left + 16f, mCard.Top + 34f, SKTextAlign.Left, _cardTitleFont,
            MetaAsrEnabled ? _whitePaint : _idleTextPaint);

        SKRect mToggle = SttMetaToggleRect(width);
        canvas.DrawRoundRect(mToggle, 12f, 12f, MetaAsrEnabled ? _onBgPaint : _chipBgPaint);
        canvas.DrawRoundRect(mToggle, 12f, 12f, MetaAsrEnabled ? _onBorderPaint : _idleBorderPaint);
        canvas.DrawText(MetaAsrEnabled ? "Activé (ON)" : "Inactif", mToggle.MidX, mToggle.MidY + 5f,
            SKTextAlign.Center, _cardActionFont, MetaAsrEnabled ? _whitePaint : _idleTextPaint);

        SKRect mField = SttMetaKeyFieldRect(width);
        canvas.DrawRoundRect(mField, 10f, 10f, _fieldBgPaint);
        canvas.DrawRoundRect(mField, 10f, 10f, _idleBorderPaint);
        string keyDisplay = RevealMetaApiKey
            ? (string.IsNullOrWhiteSpace(MetaAsrApiKey) ? "(aucune clé)" : MetaAsrApiKey)
            : MuseAudioSelection.MaskApiKey(MetaAsrApiKey);
        canvas.DrawText(Ellipsize($"Clé : {keyDisplay}", _itemFont, mField.Width - 22f),
            mField.Left + 12f, mField.MidY + 6f, SKTextAlign.Left, _itemFont,
            string.IsNullOrWhiteSpace(MetaAsrApiKey) ? _idleTextPaint : _whitePaint);

        DrawClipboardButton(canvas, SttMetaPasteRect(width), "Coller");
        DrawEyeButton(canvas, SttMetaRevealRect(width), RevealMetaApiKey);

        // Ligne budget mensuel
        SKRect bDown = SttMetaBudgetDownRect(width);
        SKRect bUp = SttMetaBudgetUpRect(width);
        bool overBudget = MetaAsrCurrentMonthUsd >= MetaAsrMonthlyBudgetUsd;
        string budgetLine = string.Format(
            CultureInfo.InvariantCulture,
            "Budget max / mois : {0:F0} $   (utilisé : {1:F2} $)",
            MetaAsrMonthlyBudgetUsd,
            MetaAsrCurrentMonthUsd);
        canvas.DrawText(Ellipsize(budgetLine, _itemFont, bDown.Left - mCard.Left - 24f),
            mCard.Left + 16f, bDown.MidY + 6f, SKTextAlign.Left, _itemFont, overBudget ? _warnPaint : _whitePaint);

        canvas.DrawRoundRect(bDown, 10f, 10f, _chipBgPaint);
        canvas.DrawRoundRect(bDown, 10f, 10f, _idleBorderPaint);
        canvas.DrawText("-1 $", bDown.MidX, bDown.MidY + 6f, SKTextAlign.Center, _cardActionFont, _whitePaint);

        canvas.DrawRoundRect(bUp, 10f, 10f, _chipBgPaint);
        canvas.DrawRoundRect(bUp, 10f, 10f, _idleBorderPaint);
        canvas.DrawText("+1 $", bUp.MidX, bUp.MidY + 6f, SKTextAlign.Center, _cardActionFont, _whitePaint);

        // 4. Bouton collecte 5x « Hey Patate »
        SKRect collect = SttWakeCollectRect(width, height);
        canvas.DrawRoundRect(collect, 14f, 14f, _orangeBannerBgPaint);
        canvas.DrawRoundRect(collect, 14f, 14f, _orangeBorderPaint);
        canvas.DrawText("Collecter 5× « Hey Patate » (enregistrer WAV pour analyse)",
            collect.MidX, collect.MidY + 6f, SKTextAlign.Center, _itemFont, _whitePaint);

        string footer = _notice is not null && (DateTime.UtcNow - _noticeUtc).TotalSeconds < 5.0
            ? _notice
            : "Si les 2 sont actifs, le 2e sert de fallback — sinon repli final WAV vers Muse";
        canvas.DrawText(footer, width * 0.5f, height - Margin - 8f, SKTextAlign.Center, _footerFont, _mutedPaint);
    }

    private void DrawClipboardButton(SKCanvas canvas, SKRect rect, string label)
    {
        canvas.DrawRoundRect(rect, 10f, 10f, _chipBgPaint);
        canvas.DrawRoundRect(rect, 10f, 10f, _idleBorderPaint);
        // Icône vectorielle presse-papiers (pas d'émoji)
        float ix = rect.Left + 13f;
        float iy = rect.MidY - 8f;
        canvas.DrawRoundRect(new SKRect(ix, iy + 2f, ix + 13f, iy + 17f), 2.5f, 2.5f, _iconStroke);
        canvas.DrawRoundRect(new SKRect(ix + 3f, iy - 1f, ix + 10f, iy + 4f), 1.5f, 1.5f, _iconStroke);
        canvas.DrawText(label, ix + 20f, rect.MidY + 6f, SKTextAlign.Left, _cardActionFont, _whitePaint);
    }

    private void DrawEyeButton(SKCanvas canvas, SKRect rect, bool revealed)
    {
        canvas.DrawRoundRect(rect, 10f, 10f, revealed ? _activeBgPaint : _chipBgPaint);
        canvas.DrawRoundRect(rect, 10f, 10f, revealed ? _activeBorderPaint : _idleBorderPaint);
        float cx = rect.Left + 20f;
        float cy = rect.MidY;
        // Icône vectorielle œil (barré si affiché en clair pour indiquer « masquer »)
        using (var path = new SKPath())
        {
            path.MoveTo(cx - 10f, cy);
            path.QuadTo(cx, cy - 8f, cx + 10f, cy);
            path.QuadTo(cx, cy + 8f, cx - 10f, cy);
            canvas.DrawPath(path, _iconStroke);
        }
        canvas.DrawCircle(cx, cy, 3f, _whitePaint);
        if (revealed)
        {
            canvas.DrawLine(cx - 9f, cy + 7f, cx + 9f, cy - 7f, _iconStroke);
        }
        canvas.DrawText(revealed ? "Masquer" : "Voir", rect.Left + 36f, rect.MidY + 6f, SKTextAlign.Left, _cardActionFont, _whitePaint);
    }

    private static void DrawPlayIcon(SKCanvas canvas, SKRect rect, SKPaint fillPaint)
    {
        float cx = rect.MidX + 1.5f;
        float cy = rect.MidY;
        using var path = new SKPath();
        path.MoveTo(cx - 6f, cy - 7.5f);
        path.LineTo(cx + 7.5f, cy);
        path.LineTo(cx - 6f, cy + 7.5f);
        path.Close();
        canvas.DrawPath(path, fillPaint);
    }

    private static void DrawMusicNoteIcon(SKCanvas canvas, float leftX, float midY, SKPaint paint)
    {
        using var stemPaint = new SKPaint
        {
            Color = paint.Color,
            IsAntialias = true,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 2f,
            StrokeCap = SKStrokeCap.Round,
        };
        // Deux croches liées (vectoriel pur, zéro glyphe manquant sous Segoe UI)
        float x1 = leftX + 3.5f;
        float y1 = midY + 5.5f;
        float x2 = leftX + 13.5f;
        float y2 = midY + 3.5f;
        canvas.DrawCircle(x1, y1, 3.0f, paint);
        canvas.DrawCircle(x2, y2, 3.0f, paint);
        canvas.DrawLine(x1 + 2.5f, y1, x1 + 2.5f, midY - 6.0f, stemPaint);
        canvas.DrawLine(x2 + 2.5f, y2, x2 + 2.5f, midY - 8.0f, stemPaint);
        using var beamPaint = new SKPaint
        {
            Color = paint.Color,
            IsAntialias = true,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 3f,
            StrokeCap = SKStrokeCap.Butt,
        };
        canvas.DrawLine(x1 + 2.5f, midY - 6.0f, x2 + 2.5f, midY - 8.0f, beamPaint);
    }

    private void DrawRoutinesTab(SKCanvas canvas, int width, int height)
    {
        if (PendingRoutine is { } pending)
        {
            SKRect banner = PendingBannerRect(width);
            canvas.DrawRoundRect(banner, 16f, 16f, _orangeBannerBgPaint);
            canvas.DrawRoundRect(banner, 16f, 16f, _orangeBorderPaint);

            SKRect deliver = PendingDeliverRect(width);
            SKRect dismiss = PendingDismissRect(width);
            float textMaxW = Math.Max(100f, deliver.Left - banner.Left - 24f);
            canvas.DrawText(Ellipsize($"En attente : {pending.Label}", _cardTitleFont, textMaxW),
                banner.Left + 16f, banner.Top + 34f, SKTextAlign.Left, _cardTitleFont, _whitePaint);
            canvas.DrawText($"Expire à {pending.ExpiresAtLocal:HH:mm} — visage orange actif",
                banner.Left + 16f, banner.Top + 60f, SKTextAlign.Left, _subtitleFont, _warnPaint);

            canvas.DrawRoundRect(deliver, 12f, 12f, _orangeButtonBgPaint);
            canvas.DrawText("Dire", deliver.MidX, deliver.MidY + 6f, SKTextAlign.Center, _cardActionFont, _whitePaint);

            canvas.DrawRoundRect(dismiss, 12f, 12f, _resetBgPaint);
            canvas.DrawRoundRect(dismiss, 12f, 12f, _resetBorderPaint);
            canvas.DrawText("Ignorer", dismiss.MidX, dismiss.MidY + 6f, SKTextAlign.Center, _cardActionFont, _whitePaint);
        }

        bool hasPending = PendingRoutine is not null;
        int routineCount = Routines.Count(r => !r.IsCommandTrigger);
        int commandCount = Routines.Count(r => r.IsCommandTrigger);
        DrawSingleTab(canvas, RoutinesFilterRect(width, 0, hasPending), $"Toutes ({Routines.Count})", RoutinesFilter == RoutinesFilterKind.All, orangeDot: false);
        DrawSingleTab(canvas, RoutinesFilterRect(width, 1, hasPending), $"Routines ({routineCount})", RoutinesFilter == RoutinesFilterKind.Routines, orangeDot: false);
        DrawSingleTab(canvas, RoutinesFilterRect(width, 2, hasPending), $"Outils ({commandCount})", RoutinesFilter == RoutinesFilterKind.Commands, orangeDot: false);

        SKRect view = RoutinesViewport(width, height);
        IReadOnlyList<MuseRoutine> visible = FilteredRoutines;
        if (visible.Count == 0)
        {
            string emptyTitle = RoutinesFilter == RoutinesFilterKind.Commands
                ? "Aucun outil / commande configuré"
                : "Aucune routine configurée";
            string emptySub = RoutinesFilter == RoutinesFilterKind.Commands
                ? "Dis à Patate « apprends que … veut dire … » pour en créer un !"
                : "Dis à Patate « ajoute une routine à 8h30 » pour en créer une !";
            canvas.DrawText(emptyTitle, view.MidX, view.MidY - 12f, SKTextAlign.Center, _cardTitleFont, _whitePaint);
            canvas.DrawText(emptySub, view.MidX, view.MidY + 18f, SKTextAlign.Center, _subtitleFont, _mutedPaint);
        }
        else
        {
            canvas.Save();
            canvas.ClipRect(view, SKClipOperation.Intersect, antialias: true);
            try
            {
                int first = Math.Max(0, (int)Math.Floor(_routineScroll / (RoutineCardHeight + RoutineCardGap)) - 1);
                int last = Math.Min(visible.Count - 1, first + (int)Math.Ceiling(view.Height / (RoutineCardHeight + RoutineCardGap)) + 2);
                for (int i = first; i <= last; i++)
                {
                    DrawRoutineCard(canvas, visible[i], RoutineCardRect(i, width, height));
                }
            }
            finally
            {
                canvas.Restore();
            }

            float contentH = visible.Count * (RoutineCardHeight + RoutineCardGap) - RoutineCardGap;
            if (contentH > view.Height)
            {
                float frac = view.Height / contentH;
                float thumbH = Math.Max(28f, view.Height * frac);
                float maxScroll = contentH - view.Height;
                float thumbY = view.Top + (maxScroll > 0 ? (_routineScroll / maxScroll) * (view.Height - thumbH) : 0f);
                canvas.DrawRoundRect(new SKRect(view.Right - 7f, thumbY, view.Right - 1f, thumbY + thumbH), 3f, 3f, _scrollPaint);
            }
        }

        string footer = _notice is not null && (DateTime.UtcNow - _noticeUtc).TotalSeconds < 5.0
            ? _notice
            : "Routines = horaire / TV YouTube · Outils = commandes à la demande";
        canvas.DrawText(footer, width * 0.5f, height - Margin - 8f, SKTextAlign.Center, _footerFont, _mutedPaint);
    }

    private void DrawRoutineCard(SKCanvas canvas, MuseRoutine r, SKRect card)
    {
        bool isTool = r.IsCommandTrigger;
        canvas.DrawRoundRect(card, 16f, 16f, _idleBgPaint);
        canvas.DrawRoundRect(card, 16f, 16f, r.Enabled ? (isTool ? _orangeBorderPaint : _activeBorderPaint) : _idleBorderPaint);

        string baseTime = isTool
            ? "Outil"
            : (r.IsEventTrigger
                ? "TV YouTube"
                : (string.IsNullOrWhiteSpace(r.ExpiresAt) ? r.Time : $"{r.Time}  ·  exp. {r.ExpiresAt}"));
        string timePill = r.IsQueuedDelivery && !isTool ? $"{baseTime}  ·  file" : baseTime;
        float pillW = _subtitleFont.MeasureText(timePill) + 22f;
        var pillRect = new SKRect(card.Right - 14f - pillW, card.Top + 12f, card.Right - 14f, card.Top + 40f);
        canvas.DrawRoundRect(pillRect, 10f, 10f, isTool && r.Enabled ? _orangeBannerBgPaint : _pillBgPaint);
        canvas.DrawText(timePill, pillRect.MidX, pillRect.MidY + 5f, SKTextAlign.Center, _subtitleFont,
            r.Enabled ? (isTool ? _warnPaint : _whitePaint) : _idleTextPaint);

        string title = string.IsNullOrWhiteSpace(r.Label) ? r.Id : r.Label;
        float titleMaxW = Math.Max(100f, pillRect.Left - card.Left - 26f);
        canvas.DrawText(Ellipsize(title, _cardTitleFont, titleMaxW),
            card.Left + 16f, card.Top + 32f, SKTextAlign.Left, _cardTitleFont,
            r.Enabled ? _whitePaint : _idleTextPaint);

        string meta = isTool
            ? (r.Triggers.Count > 0 ? $"Déclencheurs : {string.Join(", ", r.Triggers)}" : "Commande à la demande")
            : FormatDaysFrench(r.Days);
        if (!isTool && r.RequireLight) meta += "  ·  Lumière requise";
        if (!isTool && !string.IsNullOrWhiteSpace(r.LastFiredDate)) meta += $"  ·  Dernière : {r.LastFiredDate}";
        canvas.DrawText(Ellipsize(meta, _subtitleFont, card.Width - 32f),
            card.Left + 16f, card.Top + 56f, SKTextAlign.Left, _subtitleFont, _mutedPaint);

        canvas.DrawText(Ellipsize(r.Prompt, _footerFont, card.Width - 32f),
            card.Left + 16f, card.Top + 80f, SKTextAlign.Left, _footerFont, _idleTextPaint);

        SKRect toggleBtn = RoutineActionRect(card, 0);
        canvas.DrawRoundRect(toggleBtn, 12f, 12f, r.Enabled ? _onBgPaint : _chipBgPaint);
        canvas.DrawRoundRect(toggleBtn, 12f, 12f, r.Enabled ? _onBorderPaint : _idleBorderPaint);
        canvas.DrawText(r.Enabled ? "Activée (ON)" : "En pause (OFF)", toggleBtn.MidX, toggleBtn.MidY + 5f,
            SKTextAlign.Center, _cardActionFont, r.Enabled ? _whitePaint : _idleTextPaint);

        SKRect testBtn = RoutineActionRect(card, 1);
        canvas.DrawRoundRect(testBtn, 12f, 12f, isTool ? _orangeButtonBgPaint : _activeBgPaint);
        canvas.DrawText(isTool ? "Lancer" : "Tester", testBtn.MidX, testBtn.MidY + 5f, SKTextAlign.Center, _cardActionFont, _whitePaint);

        SKRect delBtn = RoutineActionRect(card, 2);
        bool armed = IsDeleteArmed(r.Id);
        canvas.DrawRoundRect(delBtn, 12f, 12f, armed ? _dangerConfirmBgPaint : _resetBgPaint);
        canvas.DrawRoundRect(delBtn, 12f, 12f, armed ? _dangerConfirmBorderPaint : _resetBorderPaint);
        canvas.DrawText(armed ? "Confirmer ?" : "Supprimer", delBtn.MidX, delBtn.MidY + 5f,
            SKTextAlign.Center, _cardActionFont, _whitePaint);
    }

    internal static string FormatDaysFrench(IReadOnlyList<string>? days)
    {
        if (days is null || days.Count == 0) return "Tous les jours";
        if (days.Contains("once", StringComparer.OrdinalIgnoreCase)) return "Une fois";
        var set = new HashSet<string>(days, StringComparer.OrdinalIgnoreCase);
        if (set.Count >= 7) return "Tous les jours";
        if (set.Count == 5 && set.Contains("mon") && set.Contains("tue") && set.Contains("wed") && set.Contains("thu") && set.Contains("fri"))
            return "Lun–Ven";
        if (set.Count == 2 && set.Contains("sat") && set.Contains("sun"))
            return "Sam–Dim";

        (string Code, string Label)[] order =
        {
            ("mon", "Lun"), ("tue", "Mar"), ("wed", "Mer"),
            ("thu", "Jeu"), ("fri", "Ven"), ("sat", "Sam"), ("sun", "Dim"),
        };
        var labels = new List<string>();
        foreach (var (code, label) in order)
        {
            if (set.Contains(code)) labels.Add(label);
        }
        return labels.Count > 0 ? string.Join(", ", labels) : string.Join(", ", days);
    }

    private void DrawColumn(SKCanvas canvas, int width, int height, int column, string title,
        IReadOnlyList<MuseAudioDeviceInfo> list, float scroll, bool fallback)
    {
        ColumnX(width, column, out float x0, out float x1);
        canvas.DrawText(title, x0 + 4f, HeaderY0 + 24f, SKTextAlign.Left, _columnFont, _whitePaint);
        if (fallback)
        {
            float tw = _columnFont.MeasureText(title);
            canvas.DrawText("(repli auto)", x0 + 8f + tw, HeaderY0 + 24f, SKTextAlign.Left, _subtitleFont, _warnPaint);
        }

        SKRect view = ListViewport(width, height, column);
        if (list.Count == 0)
        {
            canvas.DrawText("Aucun appareil détecté", (x0 + x1) * 0.5f, ListY0 + 40f, SKTextAlign.Center, _subtitleFont, _mutedPaint);
            return;
        }

        canvas.Save();
        canvas.ClipRect(view, SKClipOperation.Intersect, antialias: true);
        try
        {
            int first = Math.Max(0, (int)Math.Floor(scroll / (ItemHeight + ItemGap)) - 1);
            int last = Math.Min(list.Count - 1, first + (int)Math.Ceiling(view.Height / (ItemHeight + ItemGap)) + 2);
            for (int i = first; i <= last; i++)
            {
                float y = ListY0 + i * (ItemHeight + ItemGap) - scroll;
                var rect = new SKRect(x0, y, x1, y + ItemHeight);
                bool active = list[i].IsActive;
                canvas.DrawRoundRect(rect, 14f, 14f, active ? _activeBgPaint : _idleBgPaint);
                canvas.DrawRoundRect(rect, 14f, 14f, active ? _activeBorderPaint : _idleBorderPaint);
                string label = Ellipsize(list[i].Name, _itemFont, rect.Width - 28f);
                canvas.DrawText(label, x0 + 14f, y + ItemHeight * 0.5f + 6f, SKTextAlign.Left, _itemFont,
                    active ? _whitePaint : _idleTextPaint);
            }
        }
        finally
        {
            canvas.Restore();
        }

        float contentH = list.Count * (ItemHeight + ItemGap) - ItemGap;
        if (contentH > view.Height)
        {
            float frac = view.Height / contentH;
            float thumbH = Math.Max(28f, view.Height * frac);
            float maxScroll = contentH - view.Height;
            float thumbY = view.Top + (maxScroll > 0 ? (scroll / maxScroll) * (view.Height - thumbH) : 0f);
            canvas.DrawRoundRect(new SKRect(view.Right - 7f, thumbY, view.Right - 1f, thumbY + thumbH), 3f, 3f, _scrollPaint);
        }
    }

    private static string Ellipsize(string text, SKFont font, float maxWidth)
    {
        string clean = MuseCanvasRenderer.SanitizeSingleLine(text);
        if (string.IsNullOrEmpty(clean)) return "—";
        if (font.MeasureText(clean) <= maxWidth) return clean;
        const string dots = "…";
        int lo = 1;
        int hi = clean.Length;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) / 2;
            if (font.MeasureText(clean[..mid] + dots) <= maxWidth) lo = mid;
            else hi = mid - 1;
        }
        return clean[..lo] + dots;
    }

    public void Dispose()
    {
        _titleFont.Dispose();
        _subtitleFont.Dispose();
        _columnFont.Dispose();
        _itemFont.Dispose();
        _bonusFont.Dispose();
        _footerFont.Dispose();
        _cardTitleFont.Dispose();
        _cardActionFont.Dispose();
        _dimPaint.Dispose();
        _chipBgPaint.Dispose();
        _activeBgPaint.Dispose();
        _activeBorderPaint.Dispose();
        _idleBgPaint.Dispose();
        _idleBorderPaint.Dispose();
        _fieldBgPaint.Dispose();
        _resetBgPaint.Dispose();
        _resetBorderPaint.Dispose();
        _onBgPaint.Dispose();
        _onBorderPaint.Dispose();
        _orangeBannerBgPaint.Dispose();
        _orangeBorderPaint.Dispose();
        _orangeButtonBgPaint.Dispose();
        _orangeDotPaint.Dispose();
        _dangerConfirmBgPaint.Dispose();
        _dangerConfirmBorderPaint.Dispose();
        _pillBgPaint.Dispose();
        _whitePaint.Dispose();
        _mutedPaint.Dispose();
        _idleTextPaint.Dispose();
        _warnPaint.Dispose();
        _okTextPaint.Dispose();
        _scrollPaint.Dispose();
        _iconStroke.Dispose();
    }
}
