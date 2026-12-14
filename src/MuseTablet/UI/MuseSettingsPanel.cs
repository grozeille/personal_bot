using MuseTablet.Muse;
using SkiaSharp;

namespace MuseTablet.UI;

internal enum SettingsHitKind
{
    None,
    Close,
    Speaker,
    Mic,
    SttToggle,
    TestSound,
    ResetAudio,
    Reconnect,
    Update,
}

internal readonly record struct SettingsHit(SettingsHitKind Kind, int DeviceNumber);

/// <summary>
/// Panneau tactile natif « Paramètres » (SkiaSharp, zéro WebView) :
/// 2 colonnes scrollables au doigt (Speakers à gauche, Micros à droite),
/// bouton actif en bleu, bouton × en haut à gauche, bonus « Tester le son » et « Reset audio ».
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

    private readonly SKFont _titleFont = new(SKTypeface.Default, 26f);
    private readonly SKFont _subtitleFont = new(SKTypeface.Default, 15f);
    private readonly SKFont _columnFont = new(SKTypeface.Default, 17f);
    private readonly SKFont _itemFont = new(SKTypeface.Default, 17f);
    private readonly SKFont _bonusFont = new(SKTypeface.Default, 19f);
    private readonly SKFont _footerFont = new(SKTypeface.Default, 14f);
    private readonly SKPaint _dimPaint = new() { Color = new SKColor(4, 6, 12, 236) };
    private readonly SKPaint _chipBgPaint = new() { Color = new SKColor(22, 32, 52, 235), IsAntialias = true };
    private readonly SKPaint _activeBgPaint = new() { Color = new SKColor(46, 98, 200), IsAntialias = true };
    private readonly SKPaint _activeBorderPaint = new() { Color = new SKColor(140, 200, 255), Style = SKPaintStyle.Stroke, StrokeWidth = 2.5f, IsAntialias = true };
    private readonly SKPaint _idleBgPaint = new() { Color = new SKColor(24, 32, 50), IsAntialias = true };
    private readonly SKPaint _idleBorderPaint = new() { Color = new SKColor(62, 74, 100), Style = SKPaintStyle.Stroke, StrokeWidth = 1.5f, IsAntialias = true };
    private readonly SKPaint _resetBgPaint = new() { Color = new SKColor(64, 30, 26), IsAntialias = true };
    private readonly SKPaint _resetBorderPaint = new() { Color = new SKColor(235, 150, 90), Style = SKPaintStyle.Stroke, StrokeWidth = 2f, IsAntialias = true };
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
    private string? _notice;
    private DateTime _noticeUtc;

    public IReadOnlyList<MuseAudioDeviceInfo> Speakers { get; private set; } = Array.Empty<MuseAudioDeviceInfo>();
    public IReadOnlyList<MuseAudioDeviceInfo> Mics { get; private set; } = Array.Empty<MuseAudioDeviceInfo>();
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

    /// <summary>Ré-énumère les périphériques WinMM (quelques ms) et recalcule l'actif + le repli auto.</summary>
    public void Refresh(Action<string>? log = null)
    {
        Speakers = MuseAudioSelection.ListSpeakers(log);
        Mics = MuseAudioSelection.ListMics(log);
        SpeakerFallback = MuseAudioSelection.IsSpeakerFallbackActive();
        MicFallback = MuseAudioSelection.IsMicFallbackActive();
        PcSttEnabled = MuseAudioSelection.PcSttEnabled;
        PcSttHostLabel = MuseAudioSelection.PcSttHostLabel;
        _speakerScroll = ClampScroll(_speakerScroll, Speakers.Count, LastHeight);
        _micScroll = ClampScroll(_micScroll, Mics.Count, LastHeight);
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

    public static SKRect CloseRect() => new(16f, 16f, 68f, 68f);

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

    /// <returns>0 = colonne speakers, 1 = colonne micros, -1 = hors listes.</returns>
    public int HitTestListColumn(float x, float y, int width, int height)
    {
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

    /// <param name="dy">Déplacement tactile vertical en px (doigt vers le bas = positif).</param>
    public void ScrollBy(int column, float dy, int height)
    {
        LastHeight = height;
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
        canvas.DrawText("Touche un appareil pour basculer sans redémarrer", 84f, 66f, SKTextAlign.Left, _subtitleFont, _mutedPaint);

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
        _dimPaint.Dispose();
        _chipBgPaint.Dispose();
        _activeBgPaint.Dispose();
        _activeBorderPaint.Dispose();
        _idleBgPaint.Dispose();
        _idleBorderPaint.Dispose();
        _resetBgPaint.Dispose();
        _resetBorderPaint.Dispose();
        _whitePaint.Dispose();
        _mutedPaint.Dispose();
        _idleTextPaint.Dispose();
        _warnPaint.Dispose();
        _scrollPaint.Dispose();
        _iconStroke.Dispose();
    }
}
