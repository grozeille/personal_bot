using SkiaSharp;

namespace TabletApp.Charm;

/// <summary>Ping proactif reçu depuis /charm/events en attente d'ouverture au tap.</summary>
internal sealed record CharmProactivePing(
    string Id,
    string Kind,
    string Title,
    string SpokenSummary,
    string Emotion,
    string? Sound,
    bool AutoSpeak,
    DateTime ReceivedAtUtc);

/// <summary>Demande d'approbation tactile ✗ / ✓ reçue depuis /charm/events.</summary>
internal sealed record CharmApprovalRequest(
    string Id,
    string Title,
    string Summary,
    int TimeoutSeconds,
    DateTime ReceivedAtUtc)
{
    public double RemainingRatio(DateTime nowUtc)
    {
        double total = Math.Max(1.0, TimeoutSeconds);
        double elapsed = (nowUtc - ReceivedAtUtc).TotalSeconds;
        return Math.Clamp(1.0 - elapsed / total, 0.0, 1.0);
    }

    public bool IsExpired(DateTime nowUtc) =>
        (nowUtc - ReceivedAtUtc).TotalSeconds >= Math.Max(1.0, TimeoutSeconds);
}

/// <summary>Carte résumée d'une tâche active affichée dans le panneau tactile droit.</summary>
internal sealed record CharmTaskCard(string Id, string Kind, string Title, string Status, string? DueLabel);

/// <summary>Snapshot thread-safe de l'état de l'overlay Muse Charm.</summary>
internal sealed class CharmOverlayState
{
    private readonly object _lock = new();

    public CharmProactivePing? PendingPing { get; private set; }
    public CharmApprovalRequest? ActiveApproval { get; private set; }
    public bool DrawerOpen { get; private set; }
    public bool DebugHud { get; private set; }
    public bool InConversation { get; private set; }
    public bool UpdateAvailable { get; private set; }
    public bool Fallback2DIndicator { get; private set; }
    public string ActiveAvatar { get; private set; } = "squirtle";
    public string ActiveOutfit { get; private set; } = "none";
    public string ActiveTheme { get; private set; } = "auto_time";
    public IReadOnlyList<CharmTaskCard> Tasks { get; private set; } = Array.Empty<CharmTaskCard>();
    public string DebugText { get; private set; } = "";

    public bool HasAnyVisibleOverlay
    {
        get
        {
            lock (_lock)
            {
                return PendingPing is not null
                    || ActiveApproval is not null
                    || DrawerOpen
                    || DebugHud
                    || InConversation
                    || UpdateAvailable
                    || Fallback2DIndicator;
            }
        }
    }

    public void Update(Action<CharmOverlayState> mutator)
    {
        lock (_lock)
        {
            mutator(this);
        }
    }

    public void SetPendingPing(CharmProactivePing? ping) { lock (_lock) { PendingPing = ping; } }
    public void SetActiveApproval(CharmApprovalRequest? approval) { lock (_lock) { ActiveApproval = approval; } }
    public void SetDrawerOpen(bool open) { lock (_lock) { DrawerOpen = open; } }
    public void SetDebugHud(bool enabled) { lock (_lock) { DebugHud = enabled; } }
    public void SetInConversation(bool active) { lock (_lock) { InConversation = active; } }
    public void SetUpdateAvailable(bool available) { lock (_lock) { UpdateAvailable = available; } }
    public void SetFallback2DIndicator(bool show) { lock (_lock) { Fallback2DIndicator = show; } }
    public void SetCustomization(string avatar, string outfit, string theme)
    {
        lock (_lock)
        {
            if (!string.IsNullOrWhiteSpace(avatar)) ActiveAvatar = avatar;
            if (!string.IsNullOrWhiteSpace(outfit)) ActiveOutfit = outfit;
            if (!string.IsNullOrWhiteSpace(theme)) ActiveTheme = theme;
        }
    }
    public void SetTasks(IReadOnlyList<CharmTaskCard> tasks) { lock (_lock) { Tasks = tasks; } }
    public void SetDebugText(string text) { lock (_lock) { DebugText = text; } }

    public Snapshot Capture()
    {
        lock (_lock)
        {
            return new Snapshot(
                PendingPing, ActiveApproval, DrawerOpen, DebugHud, InConversation,
                UpdateAvailable, Fallback2DIndicator, ActiveAvatar, ActiveOutfit, ActiveTheme,
                Tasks, DebugText);
        }
    }

    internal sealed record Snapshot(
        CharmProactivePing? PendingPing,
        CharmApprovalRequest? ActiveApproval,
        bool DrawerOpen,
        bool DebugHud,
        bool InConversation,
        bool UpdateAvailable,
        bool Fallback2DIndicator,
        string ActiveAvatar,
        string ActiveOutfit,
        string ActiveTheme,
        IReadOnlyList<CharmTaskCard> Tasks,
        string DebugText);
}

/// <summary>Résultat du hit-testing sur les contrôles de l'overlay Muse Charm.</summary>
internal enum CharmOverlayHitKind
{
    None,
    ApprovalReject,
    ApprovalConfirm,
    BellBadge,
    QuickPhotoButton,
    DrawerClose,
    SelectAvatar,
    SelectOutfit,
    SelectTheme,
    CancelTask,
}

internal readonly record struct CharmOverlayHit(CharmOverlayHitKind Kind, string? Value = null);

/// <summary>
/// Peintre SkiaSharp unifié + hit-tester pur pour l'overlay Muse Charm
/// (utilisé aussi bien en texture GPU sur le flux 3D D3D11 que sur le repli 2D SkiaSharp).
/// </summary>
internal static class CharmOverlayPainter
{
    public static readonly string[] Avatars = { "squirtle", "robot" };
    public static readonly string[] Outfits = { "none", "cap_red", "glasses", "crown", "headphones" };
    public static readonly string[] Themes = { "auto_time", "morning", "day", "evening", "night" };

    public static SKRect BellRect(int width, bool hasUpdateIcon)
    {
        float size = 68f;
        float right = hasUpdateIcon ? width - 132f : width - 22f;
        return new SKRect(right - size, 18f, right, 18f + size);
    }

    public static SKRect CameraButtonRect(int width, int height)
    {
        float size = 76f;
        return new SKRect(width - size - 24f, height - size - 24f, width - 24f, height - 24f);
    }

    public static (SKRect Reject, SKRect Confirm) ApprovalButtonRects(int width, int height)
    {
        float cardW = Math.Min(width * 0.78f, 760f);
        float cardH = Math.Min(height * 0.56f, 360f);
        float left = (width - cardW) * 0.5f;
        float top = (height - cardH) * 0.5f;
        float btnW = (cardW - 72f) * 0.5f;
        float btnH = 84f;
        float btnY = top + cardH - btnH - 26f;
        return (
            new SKRect(left + 24f, btnY, left + 24f + btnW, btnY + btnH),
            new SKRect(left + 48f + btnW, btnY, left + 48f + btnW * 2f, btnY + btnH));
    }

    public static SKRect DrawerRect(int width, int height)
    {
        float w = Math.Min(360f, width * 0.45f);
        return new SKRect(width - w, 0, width, height);
    }

    public static CharmOverlayHit HitTest(CharmOverlayState state, float x, float y, int width, int height)
    {
        CharmOverlayState.Snapshot snap = state.Capture();

        if (snap.ActiveApproval is not null)
        {
            (SKRect rej, SKRect ok) = ApprovalButtonRects(width, height);
            if (rej.Contains(x, y)) return new CharmOverlayHit(CharmOverlayHitKind.ApprovalReject);
            if (ok.Contains(x, y)) return new CharmOverlayHit(CharmOverlayHitKind.ApprovalConfirm);
            return new CharmOverlayHit(CharmOverlayHitKind.None);
        }

        if (snap.DrawerOpen)
        {
            SKRect drawer = DrawerRect(width, height);
            if (!drawer.Contains(x, y))
            {
                return new CharmOverlayHit(CharmOverlayHitKind.DrawerClose);
            }
            return HitTestDrawer(snap, drawer, x, y);
        }

        if (snap.PendingPing is not null)
        {
            SKRect bell = BellRect(width, snap.UpdateAvailable);
            if (bell.Contains(x, y))
            {
                return new CharmOverlayHit(CharmOverlayHitKind.BellBadge);
            }
        }

        if (snap.InConversation)
        {
            SKRect cam = CameraButtonRect(width, height);
            if (cam.Contains(x, y))
            {
                return new CharmOverlayHit(CharmOverlayHitKind.QuickPhotoButton);
            }
        }

        return new CharmOverlayHit(CharmOverlayHitKind.None);
    }

    private static CharmOverlayHit HitTestDrawer(CharmOverlayState.Snapshot snap, SKRect drawer, float x, float y)
    {
        float pad = 18f;
        float cursorY = 58f;

        // Avatars (2 boutons)
        float avW = (drawer.Width - pad * 3f) * 0.5f;
        for (int i = 0; i < Avatars.Length; i++)
        {
            var r = new SKRect(drawer.Left + pad + i * (avW + pad), cursorY, drawer.Left + pad + i * (avW + pad) + avW, cursorY + 44f);
            if (r.Contains(x, y)) return new CharmOverlayHit(CharmOverlayHitKind.SelectAvatar, Avatars[i]);
        }
        cursorY += 78f;

        // Accessoires (2 lignes)
        float chipW = (drawer.Width - pad * 4f) / 3f;
        for (int i = 0; i < Outfits.Length; i++)
        {
            int col = i % 3;
            int row = i / 3;
            var r = new SKRect(drawer.Left + pad + col * (chipW + pad * 0.5f), cursorY + row * 48f,
                drawer.Left + pad + col * (chipW + pad * 0.5f) + chipW, cursorY + row * 48f + 40f);
            if (r.Contains(x, y)) return new CharmOverlayHit(CharmOverlayHitKind.SelectOutfit, Outfits[i]);
        }
        cursorY += 126f;

        // Thèmes (5 chips sur 2 lignes)
        for (int i = 0; i < Themes.Length; i++)
        {
            int col = i % 3;
            int row = i / 3;
            var r = new SKRect(drawer.Left + pad + col * (chipW + pad * 0.5f), cursorY + row * 44f,
                drawer.Left + pad + col * (chipW + pad * 0.5f) + chipW, cursorY + row * 44f + 36f);
            if (r.Contains(x, y)) return new CharmOverlayHit(CharmOverlayHitKind.SelectTheme, Themes[i]);
        }
        cursorY += 116f;

        // Tâches actives (max 5 cartes, tap = annuler sur le petit bouton X à droite)
        int maxCards = Math.Min(5, snap.Tasks.Count);
        for (int i = 0; i < maxCards; i++)
        {
            float cardTop = cursorY + i * 54f;
            var cancelRect = new SKRect(drawer.Right - pad - 38f, cardTop + 6f, drawer.Right - pad, cardTop + 42f);
            if (cancelRect.Contains(x, y))
            {
                return new CharmOverlayHit(CharmOverlayHitKind.CancelTask, snap.Tasks[i].Id);
            }
        }

        return new CharmOverlayHit(CharmOverlayHitKind.None);
    }

    public static void Draw(SKCanvas canvas, int width, int height, CharmOverlayState state, double timeSeconds)
    {
        CharmOverlayState.Snapshot snap = state.Capture();

        // 1. Petit indicateur discret en mode repli 2D
        if (snap.Fallback2DIndicator)
        {
            using var dotPaint = new SKPaint { Color = new SKColor(255, 190, 60, 150), IsAntialias = true };
            canvas.DrawCircle(18f, height - 18f, 6f, dotPaint);
        }

        // 2. Badge cloche animé (haut-droite, à côté de l'icône MAJ)
        if (snap.PendingPing is { } ping && snap.ActiveApproval is null)
        {
            DrawBellBadge(canvas, BellRect(width, snap.UpdateAvailable), ping, timeSeconds);
        }

        // 3. Bouton photo rapide discret (bas-droite pendant discussion)
        if (snap.InConversation && snap.ActiveApproval is null && !snap.DrawerOpen)
        {
            DrawCameraButton(canvas, CameraButtonRect(width, height));
        }

        // 4. Panneau tactile droit (personnalisation + tâches actives)
        if (snap.DrawerOpen && snap.ActiveApproval is null)
        {
            DrawDrawer(canvas, DrawerRect(width, height), snap);
        }

        // 5. Dialogue d'approbation tactile ✗ / ✓ (prioritaire)
        if (snap.ActiveApproval is { } approval)
        {
            DrawApprovalOverlay(canvas, width, height, approval, DateTime.UtcNow);
        }

        // 6. HUD Debug optionnel (F3)
        if (snap.DebugHud && !string.IsNullOrEmpty(snap.DebugText))
        {
            DrawDebugHud(canvas, snap.DebugText);
        }
    }

    private static void DrawBellBadge(SKCanvas canvas, SKRect rect, CharmProactivePing ping, double time)
    {
        float pulse = 1.0f + 0.08f * (float)Math.Sin(time * 7.0);
        float cx = rect.MidX;
        float cy = rect.MidY;
        float r = rect.Width * 0.48f * pulse;

        using var bgPaint = new SKPaint { Color = new SKColor(255, 175, 20, 230), IsAntialias = true };
        using var stroke = new SKPaint { Color = SKColors.White, Style = SKPaintStyle.Stroke, StrokeWidth = 3f, IsAntialias = true };
        canvas.DrawCircle(cx, cy, r, bgPaint);
        canvas.DrawCircle(cx, cy, r, stroke);

        // Cloche vectorielle simple
        using var bellPaint = new SKPaint { Color = new SKColor(28, 22, 12), IsAntialias = true };
        canvas.Save();
        canvas.RotateDegrees((float)(Math.Sin(time * 9.0) * 14.0), cx, cy - 10f);
        using var path = new SKPath();
        path.MoveTo(cx, cy - 16f);
        path.CubicTo(cx - 14f, cy - 16f, cx - 16f, cy + 4f, cx - 18f, cy + 10f);
        path.LineTo(cx + 18f, cy + 10f);
        path.CubicTo(cx + 16f, cy + 4f, cx + 14f, cy - 16f, cx, cy - 16f);
        path.Close();
        canvas.DrawPath(path, bellPaint);
        canvas.DrawCircle(cx, cy + 14f, 4.5f, bellPaint);
        canvas.Restore();

        // Pilule titre à gauche de la cloche
        if (!string.IsNullOrWhiteSpace(ping.Title))
        {
            using var textFont = new SKFont(SKTypeface.Default, 18f);
            string label = ping.Title.Length > 34 ? ping.Title[..34] + "…" : ping.Title;
            float tw = textFont.MeasureText(label);
            var pill = new SKRect(rect.Left - tw - 32f, rect.MidY - 20f, rect.Left - 10f, rect.MidY + 20f);
            using var pillPaint = new SKPaint { Color = new SKColor(16, 22, 34, 215), IsAntialias = true };
            using var textPaint = new SKPaint { Color = SKColors.White, IsAntialias = true };
            canvas.DrawRoundRect(pill, 16f, 16f, pillPaint);
            canvas.DrawText(label, pill.Left + 12f, pill.MidY + 6f, SKTextAlign.Left, textFont, textPaint);
        }
    }

    private static void DrawCameraButton(SKCanvas canvas, SKRect rect)
    {
        using var bg = new SKPaint { Color = new SKColor(18, 28, 44, 190), IsAntialias = true };
        using var border = new SKPaint { Color = new SKColor(90, 220, 255, 220), Style = SKPaintStyle.Stroke, StrokeWidth = 2.5f, IsAntialias = true };
        canvas.DrawCircle(rect.MidX, rect.MidY, rect.Width * 0.48f, bg);
        canvas.DrawCircle(rect.MidX, rect.MidY, rect.Width * 0.48f, border);

        using var icon = new SKPaint { Color = SKColors.White, Style = SKPaintStyle.Stroke, StrokeWidth = 2.6f, IsAntialias = true };
        var body = new SKRect(rect.MidX - 18f, rect.MidY - 10f, rect.MidX + 18f, rect.MidY + 14f);
        canvas.DrawRoundRect(body, 5f, 5f, icon);
        canvas.DrawCircle(rect.MidX, rect.MidY + 2f, 7f, icon);
        canvas.DrawRect(rect.MidX - 8f, rect.MidY - 15f, 16f, 5f, icon);
    }

    private static void DrawApprovalOverlay(SKCanvas canvas, int width, int height, CharmApprovalRequest approval, DateTime nowUtc)
    {
        using var dim = new SKPaint { Color = new SKColor(0, 0, 0, 165) };
        canvas.DrawRect(0, 0, width, height, dim);

        float cardW = Math.Min(width * 0.78f, 760f);
        float cardH = Math.Min(height * 0.56f, 360f);
        var card = new SKRect((width - cardW) * 0.5f, (height - cardH) * 0.5f, (width + cardW) * 0.5f, (height + cardH) * 0.5f);

        using var cardBg = new SKPaint { Color = new SKColor(16, 24, 38, 245), IsAntialias = true };
        using var cardBorder = new SKPaint { Color = new SKColor(90, 210, 255), Style = SKPaintStyle.Stroke, StrokeWidth = 3f, IsAntialias = true };
        canvas.DrawRoundRect(card, 24f, 24f, cardBg);
        canvas.DrawRoundRect(card, 24f, 24f, cardBorder);

        using var titleFont = new SKFont(SKTypeface.Default, 28f);
        using var bodyFont = new SKFont(SKTypeface.Default, 20f);
        using var white = new SKPaint { Color = SKColors.White, IsAntialias = true };
        using var muted = new SKPaint { Color = new SKColor(195, 215, 235), IsAntialias = true };

        canvas.DrawText(approval.Title, card.Left + 28f, card.Top + 48f, SKTextAlign.Left, titleFont, white);

        // Résumé sur 2 lignes max
        string summary = approval.Summary ?? "";
        int split = summary.Length > 58 ? summary.LastIndexOf(' ', 58) : -1;
        if (split > 20)
        {
            canvas.DrawText(summary[..split], card.Left + 28f, card.Top + 92f, SKTextAlign.Left, bodyFont, muted);
            string line2 = summary[(split + 1)..];
            if (line2.Length > 62) line2 = line2[..62] + "…";
            canvas.DrawText(line2, card.Left + 28f, card.Top + 122f, SKTextAlign.Left, bodyFont, muted);
        }
        else
        {
            canvas.DrawText(summary, card.Left + 28f, card.Top + 96f, SKTextAlign.Left, bodyFont, muted);
        }

        // Barre de compte à rebours fail-safe 30 s
        double ratio = approval.RemainingRatio(nowUtc);
        var barBgRect = new SKRect(card.Left + 28f, card.Top + 150f, card.Right - 28f, card.Top + 162f);
        var barFgRect = new SKRect(barBgRect.Left, barBgRect.Top, barBgRect.Left + (float)(barBgRect.Width * ratio), barBgRect.Bottom);
        using var barBg = new SKPaint { Color = new SKColor(42, 54, 72), IsAntialias = true };
        using var barFg = new SKPaint { Color = ratio > 0.3 ? new SKColor(70, 215, 255) : new SKColor(255, 110, 80), IsAntialias = true };
        canvas.DrawRoundRect(barBgRect, 6f, 6f, barBg);
        canvas.DrawRoundRect(barFgRect, 6f, 6f, barFg);

        // Boutons ✗ (gauche) et ✓ (droite)
        (SKRect rej, SKRect ok) = ApprovalButtonRects(width, height);
        using var rejPaint = new SKPaint { Color = new SKColor(215, 58, 68, 235), IsAntialias = true };
        using var okPaint = new SKPaint { Color = new SKColor(36, 184, 102, 235), IsAntialias = true };
        using var btnFont = new SKFont(SKTypeface.Default, 38f);
        canvas.DrawRoundRect(rej, 18f, 18f, rejPaint);
        canvas.DrawRoundRect(ok, 18f, 18f, okPaint);
        canvas.DrawText("✗  Refuser", rej.MidX - btnFont.MeasureText("✗  Refuser") * 0.5f, rej.MidY + 13f, SKTextAlign.Left, btnFont, white);
        canvas.DrawText("✓  Valider", ok.MidX - btnFont.MeasureText("✓  Valider") * 0.5f, ok.MidY + 13f, SKTextAlign.Left, btnFont, white);
    }

    private static void DrawDrawer(SKCanvas canvas, SKRect drawer, CharmOverlayState.Snapshot snap)
    {
        using var bg = new SKPaint { Color = new SKColor(12, 18, 30, 235), IsAntialias = true };
        using var line = new SKPaint { Color = new SKColor(70, 195, 245, 180), StrokeWidth = 2f };
        canvas.DrawRect(drawer, bg);
        canvas.DrawLine(drawer.Left, drawer.Top, drawer.Left, drawer.Bottom, line);

        float pad = 18f;
        using var hdrFont = new SKFont(SKTypeface.Default, 18f);
        using var chipFont = new SKFont(SKTypeface.Default, 15f);
        using var white = new SKPaint { Color = SKColors.White, IsAntialias = true };
        using var accent = new SKPaint { Color = new SKColor(110, 225, 255), IsAntialias = true };

        float y = 36f;
        canvas.DrawText("Avatar", drawer.Left + pad, y, SKTextAlign.Left, hdrFont, accent);
        y += 22f;
        float avW = (drawer.Width - pad * 3f) * 0.5f;
        for (int i = 0; i < Avatars.Length; i++)
        {
            var r = new SKRect(drawer.Left + pad + i * (avW + pad), y, drawer.Left + pad + i * (avW + pad) + avW, y + 44f);
            bool active = string.Equals(snap.ActiveAvatar, Avatars[i], StringComparison.OrdinalIgnoreCase);
            DrawChip(canvas, r, Avatars[i], active, chipFont, white);
        }
        y += 78f;

        canvas.DrawText("Accessoires", drawer.Left + pad, y - 10f, SKTextAlign.Left, hdrFont, accent);
        float chipW = (drawer.Width - pad * 4f) / 3f;
        for (int i = 0; i < Outfits.Length; i++)
        {
            int col = i % 3;
            int row = i / 3;
            var r = new SKRect(drawer.Left + pad + col * (chipW + pad * 0.5f), y + row * 48f,
                drawer.Left + pad + col * (chipW + pad * 0.5f) + chipW, y + row * 48f + 40f);
            bool active = string.Equals(snap.ActiveOutfit, Outfits[i], StringComparison.OrdinalIgnoreCase);
            DrawChip(canvas, r, Outfits[i], active, chipFont, white);
        }
        y += 126f;

        canvas.DrawText("Ambiance", drawer.Left + pad, y - 10f, SKTextAlign.Left, hdrFont, accent);
        for (int i = 0; i < Themes.Length; i++)
        {
            int col = i % 3;
            int row = i / 3;
            var r = new SKRect(drawer.Left + pad + col * (chipW + pad * 0.5f), y + row * 44f,
                drawer.Left + pad + col * (chipW + pad * 0.5f) + chipW, y + row * 44f + 36f);
            bool active = string.Equals(snap.ActiveTheme, Themes[i], StringComparison.OrdinalIgnoreCase);
            DrawChip(canvas, r, Themes[i], active, chipFont, white);
        }
        y += 116f;

        canvas.DrawText($"Tâches actives ({snap.Tasks.Count})", drawer.Left + pad, y - 10f, SKTextAlign.Left, hdrFont, accent);
        int maxCards = Math.Min(5, snap.Tasks.Count);
        for (int i = 0; i < maxCards; i++)
        {
            CharmTaskCard t = snap.Tasks[i];
            float top = y + i * 54f;
            var card = new SKRect(drawer.Left + pad, top, drawer.Right - pad, top + 46f);
            using var cardPaint = new SKPaint { Color = new SKColor(28, 38, 56, 220), IsAntialias = true };
            canvas.DrawRoundRect(card, 10f, 10f, cardPaint);
            string title = t.Title.Length > 22 ? t.Title[..22] + "…" : t.Title;
            canvas.DrawText(title, card.Left + 10f, card.Top + 21f, SKTextAlign.Left, chipFont, white);
            if (!string.IsNullOrWhiteSpace(t.DueLabel))
            {
                using var subFont = new SKFont(SKTypeface.Default, 12f);
                using var subPaint = new SKPaint { Color = new SKColor(175, 200, 225), IsAntialias = true };
                canvas.DrawText(t.DueLabel, card.Left + 10f, card.Top + 38f, SKTextAlign.Left, subFont, subPaint);
            }
            var cancelRect = new SKRect(drawer.Right - pad - 38f, top + 6f, drawer.Right - pad, top + 42f);
            using var xPaint = new SKPaint { Color = new SKColor(205, 68, 78, 220), IsAntialias = true };
            canvas.DrawRoundRect(cancelRect, 8f, 8f, xPaint);
            canvas.DrawText("✗", cancelRect.MidX - 5f, cancelRect.MidY + 5f, SKTextAlign.Left, chipFont, white);
        }
    }

    private static void DrawChip(SKCanvas canvas, SKRect rect, string label, bool active, SKFont font, SKPaint textPaint)
    {
        using var bg = new SKPaint
        {
            Color = active ? new SKColor(32, 148, 205, 240) : new SKColor(32, 42, 62, 220),
            IsAntialias = true,
        };
        canvas.DrawRoundRect(rect, 10f, 10f, bg);
        float tw = font.MeasureText(label);
        canvas.DrawText(label, rect.MidX - tw * 0.5f, rect.MidY + 5f, SKTextAlign.Left, font, textPaint);
    }

    private static void DrawDebugHud(SKCanvas canvas, string text)
    {
        string[] lines = text.Split('\n');
        using var font = new SKFont(SKTypeface.Default, 14f);
        float maxW = 0f;
        foreach (string line in lines)
        {
            maxW = Math.Max(maxW, font.MeasureText(line));
        }
        var box = new SKRect(12f, 12f, 28f + maxW, 24f + lines.Length * 19f);
        using var bg = new SKPaint { Color = new SKColor(0, 0, 0, 175), IsAntialias = true };
        using var fg = new SKPaint { Color = new SKColor(135, 250, 200), IsAntialias = true };
        canvas.DrawRoundRect(box, 8f, 8f, bg);
        for (int i = 0; i < lines.Length; i++)
        {
            canvas.DrawText(lines[i], 20f, 30f + i * 19f, SKTextAlign.Left, font, fg);
        }
    }
}
