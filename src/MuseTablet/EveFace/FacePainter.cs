using SkiaSharp;

namespace TabletApp.UI;

/// <summary>
/// Forçage de bouche : sommeil (bâillement = bouche en O qui grandit,
/// réveil = bouche plate gardée) et parole (bouche grande ouverte).
/// </summary>
internal sealed record MouthOverride(RobotExpression Expression, double Openness);

internal enum FacePart
{
    LeftEye,
    RightEye,
    Mouth,
}

/// <summary>Halo voix autour de l'écran : fixe en écoute, pulsé en réflexion.</summary>
internal enum VoiceGlow
{
    None,
    Listening,
    Thinking,
}

/// <summary>
/// Dessin du visage à partir des SVG embarqués (docs/faces, un par émotion),
/// découpés en 3 parties (œil gauche, œil droit, bouche) pour l'animation :
/// clignement (squash vertical des yeux), regard (translation, bouche en
/// parallaxe), bâillement, et transition par squash-swap-stretch (~300 ms) :
/// chaque partie s'aplatit, bascule sur la nouvelle forme, se redéploie.
/// Les parties déclarées identiques ne bougent pas.
/// Le glow est ajouté au rendu (flou), les SVG restent plats.
/// Règle : seuls neutral et happy clignent ; le sommeil ferme tous les yeux.
/// </summary>
internal static class FacePainter
{
    private const float ViewW = 800f;
    private const float ViewH = 550f;
    private const float FaceCenterX = 400f;

    /// <summary>
    /// Convertit des pixels écran en coordonnées vue 800×550 (inverse de la
    /// mise à l'échelle du dessin), pour les zones de tap.
    /// </summary>
    public static (float X, float Y) ToView(float x, float y, int width, int height)
    {
        float scale = Math.Min(width / ViewW, height / ViewH);
        float ox = (width - ViewW * scale) / 2;
        float oy = (height - ViewH * scale) / 2;
        return ((x - ox) / scale, (y - oy) / scale);
    }

    /// <summary>Nombre de points d'attente (1-2-3 en boucle, 400 ms par cran).</summary>
    internal static int BusyDotCount(double timeSeconds) =>
        1 + ((int)(timeSeconds / 0.4) % 3);

    /// <summary>Points d'attente centrés à la place du visage (mise à jour).</summary>
    private static void DrawBusyDots(SKCanvas canvas, int width, int height, double timeSeconds)
    {
        string dots = new('.', BusyDotCount(timeSeconds));
        using var font = new SKFont { Size = height * 0.22f };
        using var paint = new SKPaint
        {
            Color = new SKColor(142, 220, 233),
            IsAntialias = true,
        };
        canvas.DrawText(dots, width / 2f, height / 2f + height * 0.08f, SKTextAlign.Center, font, paint);
    }

    public static void DrawFace(
        SKCanvas canvas, int width, int height,
        double openAmount, double gazeX, double gazeY,
        double yawn, double timeSeconds,
        RobotExpression expression, RobotExpression previous, double progress,
        MouthOverride? mouthOverride = null, bool awake = true, bool enableGlow = true,
        bool updateAvailable = false, VoiceGlow glow = VoiceGlow.None, bool busyDots = false)
    {
        canvas.Clear(SKColors.Black);
        if (busyDots)
        {
            DrawBusyDots(canvas, width, height, timeSeconds);
            return;
        }
        var face = SvgFaceLoader.For(expression);

        float scale = Math.Min(width / ViewW, height / ViewH);
        float ox = (width - ViewW * scale) / 2;
        float oy = (height - ViewH * scale) / 2;


        double open = awake && !Blinks(expression) ? 1.0 : openAmount;
        float squash = (float)Math.Max(0.02, open);
        float squeeze = (float)(1 - 0.1 * yawn);
        // Pas de tremblement : une oscillation faisait vibrer le visage (voir test SteadyYawn).
        float ex = (float)(gazeX * ViewW * 0.0375);
        float ey = (float)(-gazeY * ViewH * 0.045);
        const float mouthParallax = 0.55f;

        SKPaint? glowPaint = enableGlow
            ? new SKPaint { MaskFilter = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 26f) }
            : null;
        using (glowPaint)
        {
            bool settled = progress >= 1.0 || previous == expression;
            var old = settled ? null : SvgFaceLoader.For(previous);
            SvgFaceLoader.PartLayer? busyMouth = mouthOverride is null && expression == RobotExpression.Busy
                ? SvgFaceLoader.BusyMouth(timeSeconds)
                : null;
            bool santaSpeaking = expression == RobotExpression.Santa
                && mouthOverride?.Expression == RobotExpression.Laugh
                && face.DarkMouthSpeaking is not null;
            bool isSanta = expression == RobotExpression.Santa && face.Hat is not null && face.Beard is not null;

            // Kawaii qui parle : le ω reste fixe (non aplati), seule la langue
            // suit l'ouverture vocale — le forçage "parole" (Laugh) ne remplace
            // donc pas la bouche kawaii, il anime seulement sa langue.
            bool kawaiiSpeaking = expression == RobotExpression.Kawaii
                && mouthOverride?.Expression == RobotExpression.Laugh
                && face.Tongue is not null;
            SKPicture mouthPic = kawaiiSpeaking
                ? face.Mouth
                : santaSpeaking
                    ? face.DarkMouthSpeaking!.Picture
                    : mouthOverride is null
                        ? busyMouth?.Picture ?? face.Mouth
                        : isSanta
                            ? face.Mouth
                            : SvgFaceLoader.For(mouthOverride.Expression).Mouth;
            float mouthSY = kawaiiSpeaking ? 1f : (float)(mouthOverride?.Openness ?? 1.0);
            RobotExpression mouthExpr = (kawaiiSpeaking || santaSpeaking || isSanta) ? expression : mouthOverride?.Expression ?? expression;
            float mouthPivotY = kawaiiSpeaking
                ? face.MouthPivotY
                : santaSpeaking
                    ? face.DarkMouthSpeaking!.PivotY
                    : mouthOverride is null
                        ? busyMouth?.PivotY ?? face.MouthPivotY
                        : isSanta
                            ? face.MouthPivotY
                            : SvgFaceLoader.For(mouthOverride.Expression).MouthPivotY;

            // Pour Santa, la bouche est noire (#000) : on la dessine SANS glowPaint sinon le flou noir bave.
            SKPaint? mouthGlow = isSanta ? null : glowPaint;

            float prevGaze = LooksAround(previous) ? 1f : 0f;
            float nextGaze = LooksAround(expression) ? 1f : 0f;
            float mouthNextGaze = LooksAround(mouthExpr) ? 1f : 0f;
            const float hatParallax = 0.35f;

            // Bonnet et barbe Père Noël : dessinés en fond (ne clignent ni ne se déforment pas).
            // La barbe suit exactement le parallaxe de la bouche (0.55) pour que la découpe noire
            // reste toujours parfaitement centrée dessus ; le bonnet suit à 0.35 pour l'effet 3D.
            if (isSanta)
            {
                float santaScale = settled || previous == RobotExpression.Santa ? 1f : (float)Smooth(progress);
                if (santaScale > 0.01f)
                {
                    DrawInstance(canvas, face.Hat!.Picture, ox, oy, scale,
                        ex * hatParallax * nextGaze, ey * hatParallax * nextGaze,
                        santaScale, santaScale, FaceCenterX, face.Hat.PivotY, glowPaint);
                    DrawInstance(canvas, face.Beard!.Picture, ox, oy, scale,
                        ex * mouthParallax * mouthNextGaze, ey * mouthParallax * mouthNextGaze,
                        santaScale, santaScale, FaceCenterX, face.Beard.PivotY, glowPaint);
                }
            }
            else if (old?.Hat is not null && old.Beard is not null && !settled && progress < 0.5)
            {
                float santaScale = (float)(1 - Smooth(progress * 2));
                if (santaScale > 0.01f)
                {
                    DrawInstance(canvas, old.Hat.Picture, ox, oy, scale,
                        ex * hatParallax * prevGaze, ey * hatParallax * prevGaze,
                        santaScale, santaScale, FaceCenterX, old.Hat.PivotY, glowPaint);
                    DrawInstance(canvas, old.Beard.Picture, ox, oy, scale,
                        ex * mouthParallax * prevGaze, ey * mouthParallax * prevGaze,
                        santaScale, santaScale, FaceCenterX, old.Beard.PivotY, glowPaint);
                }
            }

            // Langue kawaii (sous le ω) : pleine au repos, animée par la voix
            // en parole, masquée pendant bâillement/réveil (forçages Sleep/Shocked).
            if (expression == RobotExpression.Kawaii && face.Tongue is not null
                && mouthOverride?.Expression is not (RobotExpression.Sleep or RobotExpression.Shocked))
            {
                float tongueSY;
                if (kawaiiSpeaking)
                {
                    tongueSY = (float)mouthOverride!.Openness;
                }
                else if (settled || previous == RobotExpression.Kawaii)
                {
                    tongueSY = 1f;
                }
                else
                {
                    tongueSY = progress < 0.5 ? 0f : (float)Smooth((progress - 0.5) * 2);
                }
                if (tongueSY > 0.01)
                {
                    DrawInstance(canvas, face.Tongue.Picture, ox, oy, scale,
                        ex * mouthParallax * nextGaze, ey * mouthParallax * nextGaze,
                        1f, tongueSY, FaceCenterX, 360f, glowPaint);
                }
            }

            DrawMorphPart(canvas, mouthPic, old?.Mouth,
                settled || SvgFaceLoader.PartsMatch(FacePart.Mouth, previous, mouthExpr),
                ox, oy, scale,
                ex * mouthParallax * mouthNextGaze, ey * mouthParallax * mouthNextGaze,
                ex * mouthParallax * prevGaze, ey * mouthParallax * prevGaze,
                1f, mouthSY, FaceCenterX, mouthPivotY,
                old?.MouthPivotY ?? mouthPivotY, progress, mouthGlow);
            DrawMorphPart(canvas, face.EyesLeft, old?.EyesLeft,
                settled || SvgFaceLoader.PartsMatch(FacePart.LeftEye, previous, expression),
                ox, oy, scale,
                ex * nextGaze, ey * nextGaze, ex * prevGaze, ey * prevGaze,
                squeeze, squash, 250f, face.LeftPivotY,
                old?.LeftPivotY ?? face.LeftPivotY, progress, glowPaint);
            DrawMorphPart(canvas, face.EyesRight, old?.EyesRight,
                settled || SvgFaceLoader.PartsMatch(FacePart.RightEye, previous, expression),
                ox, oy, scale,
                ex * nextGaze, ey * nextGaze, ex * prevGaze, ey * prevGaze,
                squeeze, squash, 550f, face.RightPivotY,
                old?.RightPivotY ?? face.RightPivotY, progress, glowPaint);

            // Joues kawaii : calque séparé, elles suivent le regard mais PAS le
            // squash de clignement (sy=1 toujours) — elles ne clignent pas.
            if (face.LeftCheek is not null && face.RightCheek is not null)
            {
                float cheekScale = settled || previous == RobotExpression.Kawaii
                    ? 1f
                    : (float)Smooth(progress);
                if (cheekScale > 0.01)
                {
                    DrawInstance(canvas, face.LeftCheek.Picture, ox, oy, scale,
                        ex * nextGaze, ey * nextGaze, cheekScale, cheekScale,
                        250f, face.LeftCheek.PivotY, glowPaint);
                    DrawInstance(canvas, face.RightCheek.Picture, ox, oy, scale,
                        ex * nextGaze, ey * nextGaze, cheekScale, cheekScale,
                        550f, face.RightCheek.PivotY, glowPaint);
                }
            }
            else if (old?.LeftCheek is not null && old.RightCheek is not null && !settled && progress < 0.5)
            {
                float cheekScale = (float)(1 - Smooth(progress * 2));
                if (cheekScale > 0.01)
                {
                    DrawInstance(canvas, old.LeftCheek.Picture, ox, oy, scale,
                        ex * prevGaze, ey * prevGaze, cheekScale, cheekScale,
                        250f, old.LeftCheek.PivotY, glowPaint);
                    DrawInstance(canvas, old.RightCheek.Picture, ox, oy, scale,
                        ex * prevGaze, ey * prevGaze, cheekScale, cheekScale,
                        550f, old.RightCheek.PivotY, glowPaint);
                }
            }

            if (updateAvailable)
            {
                float size = Math.Min(width, height) * 0.09f;
                UpdateIcon.Draw(canvas, width - 14, 14, size, timeSeconds);
            }
            if (glow != VoiceGlow.None)
            {
                DrawGlow(canvas, width, height, glow, timeSeconds);
            }
        }
    }

    internal static void DrawGlow(SKCanvas canvas, int width, int height, VoiceGlow glow, double timeSeconds)
    {
        // Halo seul, sans trait : fixe en écoute, respirant (taille) à 1 Hz en réflexion.
        float margin = Math.Min(width, height) * 0.02f;
        double breathe = glow == VoiceGlow.Thinking
            ? 0.5 + 0.5 * Math.Sin(timeSeconds * 2 * Math.PI)
            : 0.5;
        float stroke = Math.Max(6, Math.Min(width, height) * 0.02f) * (float)(0.7 + 0.6 * breathe);
        using var halo = new SKPaint
        {
            Style = SKPaintStyle.Stroke,
            StrokeWidth = stroke,
            Color = new SKColor(142, 220, 233, 150),
            IsAntialias = true,
            MaskFilter = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 18f),
        };
        canvas.DrawRoundRect(
            new SKRect(margin, margin, width - margin, height - margin), 24, 24, halo);
    }

    internal static bool Blinks(RobotExpression expression) => expression switch
    {
        RobotExpression.Neutral => true,
        RobotExpression.Happy => true,
        RobotExpression.Kawaii => true,
        RobotExpression.Santa => true,
        _ => false,
    };


    internal static bool LooksAround(RobotExpression expression) => expression switch
    {
        RobotExpression.Dead => false,
        RobotExpression.Dizzy => false,
        RobotExpression.Tired => false,
        RobotExpression.Wink => false,
        RobotExpression.Sleep => false,
        RobotExpression.Confirm => false,
        RobotExpression.Busy => false,
        _ => true,
    };


    private static void DrawMorphPart(SKCanvas canvas,
        SKPicture picNew, SKPicture? picOld, bool same,
        float ox, float oy, float scale,
        float tx, float ty, float txOld, float tyOld, float sx, float syBase,
        float pivotX, float pivotY, float pivotOldY, double progress, SKPaint? glowPaint)
    {
        if (same || picOld is null)
        {
            DrawInstance(canvas, picNew, ox, oy, scale, tx, ty, sx, syBase,
                pivotX, pivotY, glowPaint);
            return;
        }
        if (progress < 0.5)
        {
            double s = 1.0 - Smooth(progress * 2);
            if (s > 0.01)
            {
                DrawInstance(canvas, picOld, ox, oy, scale, txOld, tyOld, sx, (float)(syBase * s),
                    pivotX, pivotOldY, glowPaint);
            }
        }
        else
        {
            double s = Smooth((progress - 0.5) * 2);
            if (s > 0.01)
            {
                DrawInstance(canvas, picNew, ox, oy, scale, tx, ty, sx, (float)(syBase * s),
                    pivotX, pivotY, glowPaint);
            }
        }
    }

    private static double Smooth(double t)
    {
        t = Math.Clamp(t, 0, 1);
        return t * t * (3 - 2 * t);
    }

    private static void DrawInstance(SKCanvas canvas, SKPicture picture,
        float ox, float oy, float scale,
        float tx, float ty, float sx, float sy,
        float pivotX, float pivotY, SKPaint? glowPaint)
    {
        if (sx < 0.01 || sy < 0.01)
        {
            return;
        }
        canvas.Save();
        canvas.Translate(ox, oy);
        canvas.Scale(scale);
        canvas.Translate(tx, ty);
        canvas.Translate(pivotX, pivotY);
        canvas.Scale(sx, sy);
        canvas.Translate(-pivotX, -pivotY);
        if (glowPaint is not null)
        {
            canvas.DrawPicture(picture, glowPaint);
        }
        canvas.DrawPicture(picture);
        canvas.Restore();
    }
}
