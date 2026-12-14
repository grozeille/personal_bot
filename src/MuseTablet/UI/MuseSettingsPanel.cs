using MuseTablet.Muse;
using SkiaSharp;

namespace MuseTablet.UI;

internal enum SettingsTab
{
    Audio = 0,
    Routines = 1,
}

internal enum SettingsHitKind
{
    None,
    Close,
    TabAudio,
    TabRoutines,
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
}

internal readonly record struct SettingsHit(SettingsHitKind Kind, int DeviceNumber, string? TargetId = null);

/// <summary>
/// Panneau tactile natif « Paramètres » (SkiaSharp, zéro WebView) :
/// - Onglet Audio : 2 colonnes scrollables au doigt (Speakers / Micros), bascule STT PC,
///   Tester le son, Reset audio, Reconnecter, MAJ NAS.
/// - Onglet Routines : bandeau orange si un message est en attente (Dire / Ignorer) +
///   cartes scrollables au doigt (ON/OFF, Tester, Supprimer avec 2e tap de confirmation).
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
    internal const float RoutineCardHeight = 148f;
    internal const float RoutineCardGap = 12f;
    internal const int RoutinesScrollColumn = 2;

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
    private readonly SKPaint _scrollPaint = new() { Color = new SKColor(120, 150, 200, 130), IsAntialias = true };
    private readonly SKPaint _iconStroke = new()
    {
        Color = SKColors.White,
        Style = SKPaintStyle.Stroke,
        StrokeWidth = 2.6f,
        StrokeCap = SKStrokeCap.Round,
        StrokeJoin = SKStrokeJoin.Round,
        IsAntialias = true,
    };

    private float _speakerScroll;
    private float _micScroll;
    private float _routineScroll;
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
    public bool PcSttEnabled { get; private set; } = true;
    public string PcSttHostLabel { get; private set; } = "";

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

    /// <summary>Ré-énumère les périphériques WinMM (quelques ms) et recalcule l'actif + le repli auto.</summary>
    public void Refresh(Action<string>? log = null, MuseRoutineStore? routineStore = null)
    {
        Speakers = MuseAudioSelection.ListSpeakers(log);
        Mics = MuseAudioSelection.ListMics(log);
        SpeakerFallback = MuseAudioSelection.IsSpeakerFallbackActive();
        MicFallback = MuseAudioSelection.IsMicFallbackActive();
        PcSttEnabled = MuseAudioSelection.PcSttEnabled;
        PcSttHostLabel = MuseAudioSelection.PcSttHostLabel;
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

    /// <summary>
    /// Confirmation en 2 taps sur le bouton Supprimer :
    /// 1er tap armé (retourne false + affiche « Confirmer ? » 4 s), 2e tap confirme (retourne true).
    /// </summary>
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
        const float routinesW = 152f;
        const float audioW = 112f;
        const float gap = 8f;
        float right = width - Margin;
        if (tab == SettingsTab.Routines)
        {
            return new SKRect(right - routinesW, 16f, right, 68f);
        }
        float audioRight = right - routinesW - gap;
        return new SKRect(audioRight - audioW, 16f, audioRight, 68f);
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

    public SKRect RoutinesViewport(int width, int height) =>
        RoutinesViewport(width, height, PendingRoutine is not null);

    public static SKRect RoutinesViewport(int width, int height, bool hasPending)
    {
        float top = hasPending ? HeaderY0 + PendingBannerHeight + 12f : HeaderY0;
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

    /// <summary>Bouton bascule STT : PC local CUDA (avec repli auto Muse) ou Muse direct.</summary>
    public static SKRect SttButtonRect(int width, int height)
    {
        float y1 = BonusButtonRect(width, height, 0).Top - RowGap;
        return new SKRect(Margin, y1 - SttHeight, width - Margin, y1);
    }

    /// <summary>Ligne de 3 boutons : 0 = Tester le son, 1 = Reset audio, 2 = Reconnecter.</summary>
    public static SKRect BonusButtonRect(int width, int height, int index)
    {
        float y1 = UpdateButtonRect(width, height).Top - RowGap;
        float total = (width - 2 * Margin) - 2 * ColumnGap;
        float w = total / 3f;
        float x0 = Margin + index * (w + ColumnGap);
        return new SKRect(x0, y1 - BonusHeight, x0 + w, y1);
    }

    /// <summary>Bouton MAJ pleine largeur (état + action) juste au-dessus du pied de page.</summary>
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

    /// <returns>0 = colonne speakers, 1 = colonne micros, 2 = liste routines, -1 = hors listes.</returns>
    public int HitTestListColumn(float x, float y, int width, int height)
    {
        if (ActiveTab == SettingsTab.Routines)
        {
            return RoutinesViewport(width, height).Contains(x, y) ? RoutinesScrollColumn : -1;
        }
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
        if (CloseRect().Contains(x, y))
        {
            return new SettingsHit(SettingsHitKind.Close, -1);
        }
        if (TabRect(width, SettingsTab.Audio).Contains(x, y))
        {
            return new SettingsHit(SettingsHitKind.TabAudio, -1);
        }
        if (TabRect(width, SettingsTab.Routines).Contains(x, y))
        {
            return new SettingsHit(SettingsHitKind.TabRoutines, -1);
        }

        if (ActiveTab == SettingsTab.Routines)
        {
            return HitTestRoutinesTab(x, y, width, height);
        }

        if (SttButtonRect(width, height).Contains(x, y))
        {
            return new SettingsHit(SettingsHitKind.SttToggle, -1);
        }
        if (BonusButtonRect(width, height, 0).Contains(x, y))
        {
            return new SettingsHit(SettingsHitKind.TestSound, -1);
        }
        if (BonusButtonRect(width, height, 1).Contains(x, y))
        {
            return new SettingsHit(SettingsHitKind.ResetAudio, -1);
        }
        if (BonusButtonRect(width, height, 2).Contains(x, y))
        {
            return new SettingsHit(SettingsHitKind.Reconnect, -1);
        }
        if (UpdateButtonRect(width, height).Contains(x, y))
        {
            return new SettingsHit(SettingsHitKind.Update, -1);
        }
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

    private SettingsHit HitTestRoutinesTab(float x, float y, int width, int height)
    {
        if (PendingRoutine is not null)
        {
            if (PendingDeliverRect(width).Contains(x, y))
            {
                return new SettingsHit(SettingsHitKind.PendingDeliver, -1, PendingRoutine.RoutineId);
            }
            if (PendingDismissRect(width).Contains(x, y))
            {
                return new SettingsHit(SettingsHitKind.PendingDismiss, -1, PendingRoutine.RoutineId);
            }
        }

        SKRect view = RoutinesViewport(width, height);
        if (!view.Contains(x, y)) return new SettingsHit(SettingsHitKind.None, -1);

        int index = (int)Math.Floor((y - view.Top + _routineScroll) / (RoutineCardHeight + RoutineCardGap));
        if (index < 0 || index >= Routines.Count) return new SettingsHit(SettingsHitKind.None, -1);

        SKRect card = RoutineCardRect(index, width, height);
        if (!card.Contains(x, y)) return new SettingsHit(SettingsHitKind.None, -1);

        MuseRoutine r = Routines[index];
        if (RoutineActionRect(card, 0).Contains(x, y))
        {
            return new SettingsHit(SettingsHitKind.RoutineToggle, index, r.Id);
        }
        if (RoutineActionRect(card, 1).Contains(x, y))
        {
            return new SettingsHit(SettingsHitKind.RoutineTest, index, r.Id);
        }
        if (RoutineActionRect(card, 2).Contains(x, y))
        {
            return new SettingsHit(SettingsHitKind.RoutineDelete, index, r.Id);
        }
        return new SettingsHit(SettingsHitKind.None, -1);
    }

    /// <param name="dy">Déplacement tactile vertical en px (doigt vers le bas = positif).</param>
    public void ScrollBy(int column, float dy, int height)
    {
        LastHeight = height;
        if (column == RoutinesScrollColumn)
        {
            _routineScroll = ClampRoutineScroll(_routineScroll - dy, Routines.Count, height, PendingRoutine is not null);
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
        string subtitle = ActiveTab == SettingsTab.Routines
            ? "Active, teste ou supprime les routines de Patate"
            : "Touche un appareil pour basculer sans redémarrer";
        float subMaxW = Math.Max(120f, TabRect(width, SettingsTab.Audio).Left - 96f);
        canvas.DrawText(Ellipsize(subtitle, _subtitleFont, subMaxW), 84f, 66f, SKTextAlign.Left, _subtitleFont, _mutedPaint);

        DrawTabs(canvas, width);

        if (ActiveTab == SettingsTab.Routines)
        {
            DrawRoutinesTab(canvas, width, height);
            return;
        }

        DrawColumn(canvas, width, height, column: 0, title: "HAUT-PARLEURS", Speakers, _speakerScroll, SpeakerFallback);
        DrawColumn(canvas, width, height, column: 1, title: "MICROS", Mics, _micScroll, MicFallback);

        SKRect sttBtn = SttButtonRect(width, height);
        canvas.DrawRoundRect(sttBtn, 16f, 16f, PcSttEnabled ? _activeBgPaint : _idleBgPaint);
        canvas.DrawRoundRect(sttBtn, 16f, 16f, PcSttEnabled ? _activeBorderPaint : _idleBorderPaint);
        string sttLabel = PcSttEnabled
            ? (string.IsNullOrWhiteSpace(PcSttHostLabel) ? "STT : PC local (auto → Muse)" : $"STT : PC local ({PcSttHostLabel}) → repli Muse")
            : "STT : Muse direct (cloud seul)";
        canvas.DrawText(Ellipsize(sttLabel, _bonusFont, sttBtn.Width - 36f), sttBtn.MidX, sttBtn.MidY + 6f,
            SKTextAlign.Center, _bonusFont, PcSttEnabled ? _whitePaint : _idleTextPaint);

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
        SKRect audioTab = TabRect(width, SettingsTab.Audio);
        bool audioActive = ActiveTab == SettingsTab.Audio;
        canvas.DrawRoundRect(audioTab, 14f, 14f, audioActive ? _activeBgPaint : _idleBgPaint);
        canvas.DrawRoundRect(audioTab, 14f, 14f, audioActive ? _activeBorderPaint : _idleBorderPaint);
        canvas.DrawText("Audio", audioTab.MidX, audioTab.MidY + 6f, SKTextAlign.Center, _itemFont,
            audioActive ? _whitePaint : _idleTextPaint);

        SKRect routTab = TabRect(width, SettingsTab.Routines);
        bool routActive = ActiveTab == SettingsTab.Routines;
        canvas.DrawRoundRect(routTab, 14f, 14f, routActive ? _activeBgPaint : _idleBgPaint);
        canvas.DrawRoundRect(routTab, 14f, 14f, routActive ? _activeBorderPaint : _idleBorderPaint);
        string routLabel = Routines.Count > 0 ? $"Routines ({Routines.Count})" : "Routines";
        canvas.DrawText(routLabel, routTab.MidX, routTab.MidY + 6f, SKTextAlign.Center, _itemFont,
            routActive ? _whitePaint : _idleTextPaint);

        if (PendingRoutine is not null)
        {
            canvas.DrawCircle(routTab.Right - 10f, routTab.Top + 10f, 6.5f, _orangeDotPaint);
        }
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

        SKRect view = RoutinesViewport(width, height);
        if (Routines.Count == 0)
        {
            canvas.DrawText("Aucune routine configurée", view.MidX, view.MidY - 12f, SKTextAlign.Center, _cardTitleFont, _whitePaint);
            canvas.DrawText("Dis à Patate « ajoute une routine à 8h30 » pour en créer une !", view.MidX, view.MidY + 18f, SKTextAlign.Center, _subtitleFont, _mutedPaint);
        }
        else
        {
            canvas.Save();
            canvas.ClipRect(view, SKClipOperation.Intersect, antialias: true);
            try
            {
                int first = Math.Max(0, (int)Math.Floor(_routineScroll / (RoutineCardHeight + RoutineCardGap)) - 1);
                int last = Math.Min(Routines.Count - 1, first + (int)Math.Ceiling(view.Height / (RoutineCardHeight + RoutineCardGap)) + 2);
                for (int i = first; i <= last; i++)
                {
                    DrawRoutineCard(canvas, Routines[i], RoutineCardRect(i, width, height));
                }
            }
            finally
            {
                canvas.Restore();
            }

            float contentH = Routines.Count * (RoutineCardHeight + RoutineCardGap) - RoutineCardGap;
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
            : "Dis à Patate « ajoute une routine à … » pour en créer ou modifier une";
        canvas.DrawText(footer, width * 0.5f, height - Margin - 8f, SKTextAlign.Center, _footerFont, _mutedPaint);
    }

    private void DrawRoutineCard(SKCanvas canvas, MuseRoutine r, SKRect card)
    {
        canvas.DrawRoundRect(card, 16f, 16f, _idleBgPaint);
        canvas.DrawRoundRect(card, 16f, 16f, r.Enabled ? _activeBorderPaint : _idleBorderPaint);

        string timePill = string.IsNullOrWhiteSpace(r.ExpiresAt)
            ? r.Time
            : $"{r.Time}  ·  exp. {r.ExpiresAt}";
        float pillW = _subtitleFont.MeasureText(timePill) + 22f;
        var pillRect = new SKRect(card.Right - 14f - pillW, card.Top + 12f, card.Right - 14f, card.Top + 40f);
        canvas.DrawRoundRect(pillRect, 10f, 10f, _pillBgPaint);
        canvas.DrawText(timePill, pillRect.MidX, pillRect.MidY + 5f, SKTextAlign.Center, _subtitleFont,
            r.Enabled ? _whitePaint : _idleTextPaint);

        string title = string.IsNullOrWhiteSpace(r.Label) ? r.Id : r.Label;
        float titleMaxW = Math.Max(100f, pillRect.Left - card.Left - 26f);
        canvas.DrawText(Ellipsize(title, _cardTitleFont, titleMaxW),
            card.Left + 16f, card.Top + 32f, SKTextAlign.Left, _cardTitleFont,
            r.Enabled ? _whitePaint : _idleTextPaint);

        string meta = FormatDaysFrench(r.Days);
        if (r.RequireLight) meta += "  ·  Lumière requise";
        if (!string.IsNullOrWhiteSpace(r.LastFiredDate)) meta += $"  ·  Dernière : {r.LastFiredDate}";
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
        canvas.DrawRoundRect(testBtn, 12f, 12f, _activeBgPaint);
        canvas.DrawText("Tester", testBtn.MidX, testBtn.MidY + 5f, SKTextAlign.Center, _cardActionFont, _whitePaint);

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
        string clean = (text ?? "").Trim();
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
        _scrollPaint.Dispose();
        _iconStroke.Dispose();
    }
}
