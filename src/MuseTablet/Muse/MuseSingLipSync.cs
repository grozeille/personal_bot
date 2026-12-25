using TabletApp.UI;

namespace MuseTablet.Muse;

internal readonly record struct MuseSingVisualFrame(
    MouthOverride? Mouth,
    RobotExpression? Expression,
    string ActiveLyricLine);

/// <summary>
/// Calcule l'expression et l'ouverture de bouche de Patate à 30 FPS pendant la chanson « La Patate »,
/// en combinant les syllabes synchronisées LRC (prioritaires pour ne jamais ouvrir la bouche pendant un silence)
/// et l'énergie loopback WASAPI optionnelle pour nuancer l'amplitude vocale.
/// </summary>
internal static class MuseSingLipSync
{
    public const double DefaultBpm = 137.0;
    public const double BeatMs = 60_000.0 / DefaultBpm; // ~438 ms
    public const double ClosedThreshold = 0.05;

    public static MuseSingVisualFrame Evaluate(
        MuseSingState state,
        double positionMs,
        double timeSec,
        MuseLyricsDocument? lyrics,
        double loopbackRms = 0.0,
        bool hasLoopbackSignal = false,
        MuseMouthTrack? mouthTrack = null)
    {
        if (state == MuseSingState.Idle)
        {
            return new MuseSingVisualFrame(null, null, "");
        }

        if (state == MuseSingState.Buffering)
        {
            return new MuseSingVisualFrame(null, RobotExpression.Neutral, "");
        }

        if (state == MuseSingState.Paused)
        {
            return new MuseSingVisualFrame(null, RobotExpression.Neutral, "");
        }

        // state == Playing
        double pos = Math.Max(0.0, positionMs + (lyrics?.SyncOffsetMs ?? 0));
        double audioMod = hasLoopbackSignal
            ? Math.Clamp(0.68 + loopbackRms * 0.55, 0.58, 1.15)
            : 1.0;

        // Bouche fermée par défaut = sourire fermé (mouth-smile.svg de RobotExpression.Neutral).
        // Attention : RobotExpression.Happy utilise mouth-open-d.svg (ouverte), donc on force
        // Neutral pour la bouche quand aucun segment/syllabe n'est actif.
        MouthOverride closedSmile = new(RobotExpression.Neutral, 1.0);

        // Si une piste bouche calibrée à la main existe, elle est prioritaire à 100 % pour ouvrir/fermer la bouche !
        if (mouthTrack is { Segments.Count: > 0 })
        {
            double mouthPos = Math.Max(0.0, positionMs - mouthTrack.OffsetMs);
            double manualOpen = EvaluateManualSegments(mouthTrack.Segments, mouthPos);
            bool isOpen = manualOpen >= ClosedThreshold;
            MouthOverride mouth = isOpen
                ? new MouthOverride(RobotExpression.Laugh, Math.Clamp(manualOpen, 0.10, 0.96))
                : closedSmile;

            string lyricText = "";
            RobotExpression exprFromLyrics = RobotExpression.Neutral;
            if (lyrics is { Lines.Count: > 0 })
            {
                MuseLyricLine firstLine = lyrics.Lines[0];
                MuseLyricLine lastLine = lyrics.Lines[^1];
                if (pos > lastLine.EndMs)
                {
                    exprFromLyrics = RobotExpression.Love;
                }
                else if (pos >= firstLine.StartMs)
                {
                    for (int i = 0; i < lyrics.Lines.Count; i++)
                    {
                        MuseLyricLine line = lyrics.Lines[i];
                        if (pos >= line.StartMs && pos <= line.EndMs)
                        {
                            lyricText = line.Text;
                            exprFromLyrics = ChooseExpression(line, i);
                            break;
                        }
                        if (pos < line.StartMs)
                        {
                            // Garde les yeux ^^ pendant les courtes transitions entre deux lignes consécutives de Gna
                            if (i > 0 && lyrics.Lines[i - 1].IsChantChorus && line.IsChantChorus)
                            {
                                exprFromLyrics = RobotExpression.Laugh;
                            }
                            break;
                        }
                    }
                }
            }
            return new MuseSingVisualFrame(mouth, exprFromLyrics, lyricText);
        }

        if (lyrics is null || lyrics.Lines.Count == 0)
        {
            // Repli gracieux si LRCLIB est injoignable : pulsation joyeuse au tempo (~137 BPM)
            double phase = (pos % BeatMs) / BeatMs;
            double fallbackOpen = Math.Clamp(0.14 + 0.58 * Math.Sin(phase * Math.PI) * audioMod, 0.08, 0.88);
            return new MuseSingVisualFrame(
                new MouthOverride(RobotExpression.Laugh, fallbackOpen),
                RobotExpression.Neutral,
                "");
        }

        IReadOnlyList<MuseLyricLine> lines = lyrics.Lines;
        MuseLyricLine first = lines[0];
        MuseLyricLine last = lines[^1];

        // Intro instrumentale avant la 1re ligne
        if (pos < first.StartMs)
        {
            return new MuseSingVisualFrame(closedSmile, RobotExpression.Neutral, "");
        }

        // Outro après la dernière ligne
        if (pos > last.EndMs)
        {
            return new MuseSingVisualFrame(closedSmile, RobotExpression.Love, "");
        }

        MuseLyricLine? activeLine = null;
        int activeIdx = -1;
        for (int i = 0; i < lines.Count; i++)
        {
            MuseLyricLine line = lines[i];
            if (pos >= line.StartMs && pos <= line.EndMs)
            {
                activeLine = line;
                activeIdx = i;
                break;
            }
            if (pos < line.StartMs)
            {
                break;
            }
        }

        if (activeLine is null)
        {
            // Silence court entre deux phrases : sourire fermé
            return new MuseSingVisualFrame(closedSmile, RobotExpression.Neutral, "");
        }

        double openAmount = EvaluateSyllables(activeLine.Syllables, pos, audioMod);
        MouthOverride mouthForLine = openAmount >= ClosedThreshold
            ? new MouthOverride(RobotExpression.Laugh, Math.Clamp(openAmount, 0.08, 0.98))
            : closedSmile;
        RobotExpression expr = ChooseExpression(activeLine, activeIdx);

        return new MuseSingVisualFrame(mouthForLine, expr, activeLine.Text);
    }

    private static RobotExpression ChooseExpression(MuseLyricLine line, int lineIndex)
    {
        if (line.IsChantChorus)
        {
            // Garde le visage ^^ (yeux ArcUp de Laugh) de façon stable sur toute la séquence chantée
            return RobotExpression.Laugh;
        }

        // Légère variation vivante au fil des couplets (tous avec bouche fermée Smile par défaut)
        return (lineIndex % 8) switch
        {
            5 => RobotExpression.Wink,
            _ => RobotExpression.Neutral,
        };
    }

    private static double EvaluateManualSegments(IReadOnlyList<MuseMouthSegment> segments, double posMs)
    {
        for (int i = 0; i < segments.Count; i++)
        {
            MuseMouthSegment seg = segments[i];
            if (posMs < seg.StartMs) break;
            if (posMs > seg.EndMs) continue;

            double span = Math.Max(1.0, seg.EndMs - seg.StartMs);
            double elapsed = posMs - seg.StartMs;
            double remaining = seg.EndMs - posMs;

            // Ouverture vive (~35 ms), maintien ouvert (légère respiration si long maintien), fermeture nette (~45 ms)
            const double attackMs = 35.0;
            const double releaseMs = 45.0;
            double env = 1.0;
            if (elapsed < attackMs && span > attackMs)
            {
                env = Math.Sin((elapsed / attackMs) * (Math.PI * 0.5));
            }
            else if (remaining < releaseMs && span > releaseMs)
            {
                env = Math.Sin((remaining / releaseMs) * (Math.PI * 0.5));
            }

            double baseOpen = span > 450.0
                ? 0.80 + 0.12 * Math.Sin((elapsed / 180.0) * Math.PI * 2.0)
                : 0.88;
            return Math.Clamp(baseOpen * env, 0.0, 0.96);
        }

        return 0.0;
    }

    private static double EvaluateSyllables(IReadOnlyList<MuseLyricSyllable> syllables, double posMs, double audioMod)
    {
        for (int i = 0; i < syllables.Count; i++)
        {
            MuseLyricSyllable syl = syllables[i];
            if (posMs < syl.StartMs) break;
            if (posMs > syl.EndMs) continue;

            double span = Math.Max(1.0, syl.EndMs - syl.StartMs);
            double t = Math.Clamp((posMs - syl.StartMs) / span, 0.0, 1.0);

            // Enveloppe nette façon chant : attaque vive (0..20%), maintien (20..62%), fermeture (62..82%), bouche fermée (82..100%).
            if (t >= 0.82)
            {
                return 0.0;
            }
            double env;
            if (t < 0.20)
            {
                env = Math.Sin((t / 0.20) * (Math.PI * 0.5));
            }
            else if (t < 0.62)
            {
                env = 1.0 - 0.14 * ((t - 0.20) / 0.42);
            }
            else
            {
                env = 0.86 * Math.Cos(((t - 0.62) / 0.20) * (Math.PI * 0.5));
            }

            double minFloor = syl.IsAccent ? 0.16 : 0.08;
            return Math.Clamp((minFloor + env * (syl.PeakOpenness - minFloor)) * audioMod, 0.0, 0.98);
        }

        return 0.0;
    }
}
