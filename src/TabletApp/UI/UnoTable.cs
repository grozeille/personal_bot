using SkiaSharp;
using TabletApp.Uno;

namespace TabletApp.UI;

/// <summary>Table de Uno : pile annoncée + cartes posées + éventail dos.</summary>
internal sealed record UnoTableState(
    UnoCard? Pile,
    UnoColor? PileColor,
    IReadOnlyList<UnoCard> Played,
    bool Drew,
    int HandCount,
    UnoColor? PlayedColor = null);

/// <summary>
/// Suit l'état d'affichage d'une partie de Uno d'une session vocale à l'autre :
/// conserve la dernière table (pile, cartes jouées, main) pour réafficher les
/// cartes dès la reprise et prolonger le délai d'inactivité à 15 minutes.
/// </summary>
internal sealed class UnoSessionTracker
{
    /// <summary>Durée pendant laquelle les cartes restent affichées en attente entre deux tours avant retour au visage.</summary>
    public static readonly TimeSpan TableDisplayTimeout = TimeSpan.FromMinutes(15);

    /// <summary>Délai d'inactivité (compatibilité).</summary>
    public static readonly TimeSpan IdleTimeout = TableDisplayTimeout;

    /// <summary>Fenêtre pendant laquelle une partie inachevée est automatiquement restaurée.</summary>
    public static readonly TimeSpan ResumeWindow = TimeSpan.FromMinutes(30);

    public UnoTableState? LastTable { get; private set; }

    /// <summary>Vraie carte au sommet de la pile après le dernier coup (y compris le dernier coup du robot).</summary>
    public UnoCard? EffectiveTop { get; private set; }

    /// <summary>Couleur active si EffectiveTop est un joker.</summary>
    public UnoColor? EffectiveColor { get; private set; }

    public DateTime LastActivityAt { get; private set; } = DateTime.MinValue;

    public bool GameOver { get; private set; }

    private UnoTableState? _prevTable;
    private UnoCard? _prevEffectiveTop;
    private UnoColor? _prevEffectiveColor;
    private bool _prevGameOver;
    private bool _hasPrevSnapshot;

    /// <summary>Vrai tant que la table Uno doit rester affichée à l'écran entre deux tours (&lt; 15 min).</summary>
    public bool ShouldKeepTableVisible(UnoGame game, DateTime now) =>
        !GameOver
        && game.Started
        && game.Hand.Count > 0
        && LastTable is not null
        && now - LastActivityAt < TableDisplayTimeout;

    public bool CanResume(UnoGame game, DateTime now) =>
        !GameOver
        && game.Started
        && game.Hand.Count > 0
        && LastTable is not null
        && now - LastActivityAt < ResumeWindow;

    public UnoTableState RecordNewGame(int handCount, DateTime now)
    {
        GameOver = false;
        LastActivityAt = now;
        EffectiveTop = null;
        EffectiveColor = null;
        _prevTable = null;
        _prevEffectiveTop = null;
        _prevEffectiveColor = null;
        _prevGameOver = false;
        _hasPrevSnapshot = false;
        LastTable = new UnoTableState(null, null, Array.Empty<UnoCard>(), false, handCount);
        return LastTable;
    }

    public UnoTableState RecordSetPile(UnoCard top, UnoColor? color, int handCount, DateTime now)
    {
        GameOver = false;
        LastActivityAt = now;
        LastTable = new UnoTableState(
            top, top.IsWild ? color : null,
            Array.Empty<UnoCard>(), false, handCount);
        return LastTable;
    }

    public UnoTableState RecordPlay(
        IReadOnlyList<UnoCard> cards, UnoCard? top, UnoColor? color, UnoPlayResult result, DateTime now)
    {
        if (result.Ok)
        {
            SaveUndoSnapshot();
        }
        UnoTableState? old = LastTable;
        UnoCard? pile = top ?? old?.Pile;
        UnoColor? pileColor = top is null ? old?.PileColor : (top.IsWild ? color : null);
        IReadOnlyList<UnoCard> played = result.Ok
            ? cards
            : old?.Played ?? Array.Empty<UnoCard>();
        UnoColor? playedColor = result.Ok
            ? (cards.Count > 0 && cards[^1].IsWild ? result.TopColor : null)
            : old?.PlayedColor;
        LastTable = new UnoTableState(pile, pileColor, played, false, result.Hand.Count, playedColor);
        LastActivityAt = now;
        GameOver = result.Won;
        return LastTable;
    }

    public UnoTableState RecordDraw(UnoCard? top, int handCount, DateTime now)
    {
        SaveUndoSnapshot();
        UnoTableState? old = LastTable;
        LastTable = new UnoTableState(
            top ?? old?.Pile,
            top is null ? old?.PileColor : null,
            Array.Empty<UnoCard>(), true, handCount, null);
        LastActivityAt = now;
        return LastTable;
    }

    public UnoTableState RecordAutoTurn(UnoAutoTurnResult turn, DateTime now)
    {
        if (!turn.NeedsInput)
        {
            SaveUndoSnapshot();
        }
        UnoTableState? old = LastTable;
        UnoCard? pile = turn.Pile ?? old?.Pile;
        UnoColor? pileColor = turn.Pile is null ? old?.PileColor : turn.PileColor;
        IReadOnlyList<UnoCard> played = turn.NeedsInput
            ? old?.Played ?? Array.Empty<UnoCard>()
            : turn.Played;
        UnoColor? playedColor = turn.NeedsInput
            ? old?.PlayedColor
            : (turn.Played.Count > 0 && turn.Played[^1].IsWild ? turn.EffectiveColor : null);
        LastTable = new UnoTableState(pile, pileColor, played, turn.Drew, turn.HandCount, playedColor);
        if (!turn.NeedsInput && turn.EffectiveTop is not null)
        {
            EffectiveTop = turn.EffectiveTop;
            EffectiveColor = turn.EffectiveTop.IsWild ? turn.EffectiveColor : null;
        }
        LastActivityAt = now;
        GameOver = turn.Won;
        return LastTable;
    }

    /// <summary>Restaure l'affichage du plateau d'avant le dernier coup (pour uno_undo_turn).</summary>
    public UnoTableState RestorePreviousTurn(int handCount, DateTime now)
    {
        if (_hasPrevSnapshot)
        {
            LastTable = _prevTable is not null
                ? _prevTable with { HandCount = handCount }
                : new UnoTableState(null, null, Array.Empty<UnoCard>(), false, handCount);
            EffectiveTop = _prevEffectiveTop;
            EffectiveColor = _prevEffectiveColor;
            GameOver = _prevGameOver;
            _hasPrevSnapshot = false;
            _prevTable = null;
            _prevEffectiveTop = null;
            _prevEffectiveColor = null;
            _prevGameOver = false;
        }
        else
        {
            LastTable = LastTable is not null
                ? LastTable with { Played = Array.Empty<UnoCard>(), Drew = false, HandCount = handCount, PlayedColor = null }
                : new UnoTableState(null, null, Array.Empty<UnoCard>(), false, handCount);
            GameOver = false;
        }
        LastActivityAt = now;
        return LastTable;
    }

    private void SaveUndoSnapshot()
    {
        _prevTable = LastTable;
        _prevEffectiveTop = EffectiveTop;
        _prevEffectiveColor = EffectiveColor;
        _prevGameOver = GameOver;
        _hasPrevSnapshot = true;
    }

    public void Clear()
    {
        LastTable = null;
        EffectiveTop = null;
        EffectiveColor = null;
        LastActivityAt = DateTime.MinValue;
        GameOver = false;
        _prevTable = null;
        _prevEffectiveTop = null;
        _prevEffectiveColor = null;
        _prevGameOver = false;
        _hasPrevSnapshot = false;
    }

    /// <summary>Bloc injecté dans le prompt à la reprise pour rappeler la partie en cours.</summary>
    public string? BuildResumeContext(UnoGame game, DateTime now)
    {
        if (!CanResume(game, now) || LastTable is null)
        {
            return null;
        }
        UnoCard? activeTop = EffectiveTop ?? LastTable.Pile;
        UnoColor? activeColor = EffectiveTop is not null ? EffectiveColor : LastTable.PileColor;
        string pile = activeTop is { } p
            ? (p.IsWild && activeColor is { } pc
                ? $"« {p.ToFrench()} » (couleur {UnoCard.ColorToFrench(pc)})"
                : $"« {p.ToFrench()} »")
            : "inconnue";
        return
            "[Partie de Uno en cours — REPRISE]\n" +
            $"Une partie de Uno est déjà en cours ({game.PlayerCount} joueurs en te comptant ; il te reste {game.Hand.Count} cartes, déjà affichées à l'écran ; sommet actuel de la pile : {pile}).\n" +
            "N'appelle PAS uno_new_game sauf si on demande une nouvelle partie.\n" +
            "Si le joueur précise ou corrige le nombre de joueurs (ex. 'on est 3'), appelle uno_set_players(players=...).\n" +
            "Si le joueur dit que tu t'es trompé, que tu dois annuler, reprendre tes cartes ou corriger ton dernier coup (ex. mauvais nombre de joueurs ou mauvaise carte comprise), appelle OBLIGATOIREMENT uno_undo_turn(players=..., retry=true/false) : ne fais JAMAIS semblant de corriger à l'oral sans appeler cet outil.\n" +
            "Si le joueur annonce une carte posée, appelle uno_play_turn(top=\"...\", color=\"...\", stack=...). " +
            "Si le joueur dit qu'il a pioché ou passé son tour sans poser de carte, appelle uno_play_turn() SANS paramètre top (le jeu reprendra automatiquement le sommet actuel). " +
            "Si l'enfant veut arrêter le Uno, enlever les cartes ou changer de sujet, appelle uno_end_game pour ranger les cartes et réafficher ton visage.";
    }
}

/// <summary>
/// Table de Uno sur fond noir : carte du dessus en grand (vraie face
/// Uno Express) + éventail de dos (le compte, jamais les faces) +
/// compteur. Mêmes coordonnées vue 800×550 que FacePainter. La couleur
/// choisie d'un joker est rappelée en bordure.
/// </summary>
internal static class UnoTablePainter
{
    private const float ViewW = 800f;
    private const float ViewH = 550f;

    public static void DrawTable(SKCanvas canvas, int width, int height, UnoTableState table)
    {
        canvas.Clear(SKColors.Black);
        float scale = Math.Min(width / ViewW, height / ViewH);
        float ox = (width - ViewW * scale) / 2;
        float oy = (height - ViewH * scale) / 2;
        canvas.Save();
        canvas.Translate(ox, oy);
        canvas.Scale(scale);
        if (table.Pile is { } pile)
        {
            DrawCardFace(canvas, 250f, 205f, 150f, 218f, pile, table.PileColor);
        }
        else
        {
            DrawCardBackFace(canvas, 250f, 205f, 150f, 218f);
        }
        DrawLabel(canvas, "pile", 250f);
        DrawPlayedFan(canvas, table);
        bool showWildChoice = table.Played.Count > 0
            && table.Played[^1].IsWild
            && table.PlayedColor is { } pc
            && pc != UnoColor.Wild;
        if (showWildChoice)
        {
            DrawLabel(canvas, $"moi — {UnoCard.ColorToFrench(table.PlayedColor!.Value)}", 550f, CardColor(table.PlayedColor.Value));
        }
        else
        {
            DrawLabel(canvas, table.Drew && table.Played.Count == 0 ? "pioche" : "moi", 550f);
        }
        DrawFan(canvas, Math.Clamp(table.HandCount, 0, 24));
        DrawCounter(canvas, table.HandCount);
        canvas.Restore();
    }

    private static void DrawCardFace(SKCanvas canvas, float cx, float cy, float w, float h,
        UnoCard card, UnoColor? chosen)
    {
        var rect = new SKRect(cx - w / 2, cy - h / 2, cx + w / 2, cy + h / 2);
        (SKBitmap atlas, SKRectI src) = UnoAtlas.Face(card);
        Blit(canvas, atlas, src, rect);
        // Bordure = couleur choisie pour un joker, blanche sinon.
        SKColor border = card.IsWild && chosen is { } pick && pick != UnoColor.Wild
            ? CardColor(pick)
            : SKColors.White;
        using var frame = new SKPaint
        {
            Style = SKPaintStyle.Stroke,
            StrokeWidth = card.IsWild ? 10 : 5,
            Color = border,
            IsAntialias = true,
        };
        canvas.DrawRoundRect(rect, 18, 18, frame);
    }

    private static void DrawCardBackFace(SKCanvas canvas, float cx, float cy, float w, float h)
    {
        var rect = new SKRect(cx - w / 2, cy - h / 2, cx + w / 2, cy + h / 2);
        (SKBitmap atlas, SKRectI src) = UnoAtlas.Back();
        Blit(canvas, atlas, src, rect);
        using var frame = new SKPaint
        {
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 5,
            Color = SKColors.White,
            IsAntialias = true,
        };
        canvas.DrawRoundRect(rect, 18, 18, frame);
    }

    private static readonly SKSamplingOptions CardSampling =
        new(SKFilterMode.Linear, SKMipmapMode.Linear);

    /// <summary>Blit une région d'atlas, clippée arrondie (coins blancs sinon).</summary>
    private static void Blit(SKCanvas canvas, SKBitmap atlas, SKRectI src, SKRect dest)
    {
        canvas.Save();
        canvas.ClipRoundRect(new SKRoundRect(dest, 18, 18), SKClipOperation.Intersect, true);
        canvas.DrawBitmap(atlas,
            new SKRect(src.Left, src.Top, src.Right, src.Bottom), dest,
            CardSampling);
        canvas.Restore();
    }

    /// <summary>Éventail faces visibles des cartes posées (ou dos si pioche).</summary>
    private static void DrawPlayedFan(SKCanvas canvas, UnoTableState table)
    {
        const float cy = 205f;
        if (table.Played.Count == 0)
        {
            if (table.Drew)
            {
                DrawCardBackFace(canvas, 550f, cy, 110f, 160f);
            }
            return;
        }
        const float w = 110f;
        const float h = 160f;
        int n = Math.Min(table.Played.Count, 4);
        float step = n == 1 ? 0 : Math.Min(55f, 260f / (n - 1));
        float startX = 550f - step * (n - 1) / 2;
        for (int i = 0; i < n; i++)
        {
            UnoColor? chosen = (i == n - 1) ? table.PlayedColor : null;
            DrawCardFace(canvas, startX + i * step, cy, w, h, table.Played[i], chosen);
        }
    }

    private static void DrawLabel(SKCanvas canvas, string text, float cx, SKColor? color = null)
    {
        using var font = new SKFont { Size = 20 };
        using var textPaint = new SKPaint { Color = color ?? new SKColor(130, 130, 130), IsAntialias = true };
        canvas.DrawText(text, cx, 340f, SKTextAlign.Center, font, textPaint);
    }

    private static void DrawFan(SKCanvas canvas, int count)
    {
        if (count <= 0)
        {
            return;
        }
        const float w = 96f;
        const float h = 140f;
        const float cy = 430f;
        float step = count == 1 ? 0 : Math.Min(w * 0.5f, 700f / (count - 1));
        float startX = 400f - step * (count - 1) / 2;
        (SKBitmap atlas, SKRectI src) = UnoAtlas.Back();
        var srcRect = new SKRect(src.Left, src.Top, src.Right, src.Bottom);
        for (int i = 0; i < count; i++)
        {
            float cx = startX + i * step;
            var rect = new SKRect(cx - w / 2, cy - h / 2, cx + w / 2, cy + h / 2);
            canvas.Save();
            canvas.ClipRoundRect(new SKRoundRect(rect, 12, 12), SKClipOperation.Intersect, true);
            canvas.DrawBitmap(atlas, srcRect, rect, CardSampling);
            canvas.Restore();
        }
    }

    private static void DrawCounter(SKCanvas canvas, int count)
    {
        string label = count switch
        {
            0 => "GAGNÉ !",
            1 => "1 carte — UNO !",
            _ => $"{count} cartes",
        };
        using var font = new SKFont { Size = 26 };
        using var text = new SKPaint { Color = SKColors.White, IsAntialias = true };
        canvas.DrawText(label, 400f, 532f, SKTextAlign.Center, font, text);
    }

    private static SKColor CardColor(UnoColor color) => color switch
    {
        UnoColor.Red => new SKColor(229, 57, 53),
        UnoColor.Yellow => new SKColor(251, 192, 45),
        UnoColor.Green => new SKColor(67, 160, 71),
        UnoColor.Blue => new SKColor(30, 136, 229),
        _ => SKColors.White,
    };
}
