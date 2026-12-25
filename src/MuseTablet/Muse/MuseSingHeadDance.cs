using System.Text;
using System.Text.Json;

namespace MuseTablet.Muse;

internal readonly record struct MuseSingHeadPose(double Yaw, double Pitch);

/// <summary>
/// Génère le petit mouvement de tête rythmique en arc pour « La Patate » :
/// bas-gauche → haut-centre → bas-droite → haut-centre → bas-gauche,
/// en demi-temps (~137 BPM) autour de la pose courante de la tête,
/// avec garde-fous stricts sur les limites mécaniques (pitch &gt;= MinGesturePitchDeg).
/// </summary>
internal static class MuseSingHeadDance
{
    public const double DefaultBpm = 137.0;
    public const double BeatMs = 60_000.0 / DefaultBpm; // ~437.96 ms (1 temps)
    /// <summary>Durée d'un quart de cycle (BL → HC, HC → BR...) : demi-temps (2 beats ≈ 876 ms) pour un balancement calme et constant.</summary>
    public const double StepMs = BeatMs * 2.0;          // ~875.91 ms
    public const double CycleMs = StepMs * 4.0;         // ~3503.65 ms (BL -> HC -> BR -> HC -> BL)
    public const double YawAmplitudeDeg = 14.0;
    public const double PitchAmplitudeDeg = 3.5;
    /// <summary>Marge de sécurité supplémentaire pour la danse rythmique (évite tout choc sur la planche en bas à yaw élevé).</summary>
    public const double MinDancePitchDeg = MuseHeadController.MinGesturePitchDeg + 5.0; // +45°
    /// <summary>Envoie la chorégraphie entière d'un seul bloc (~4 Ko &lt; 64 Ko) : zéro re-déclenchement, rythme 100 % constant.</summary>
    public const double DefaultChunkDurationMs = 120_000.0;
    public const double ChunkResendIntervalSec = 120.0;

    public static MuseSingHeadPose ComputeSafeAnchor(double currentYaw, double currentPitch)
    {
        double rawYaw = double.IsFinite(currentYaw) ? currentYaw : 0.0;
        double rawPitch = double.IsFinite(currentPitch) ? currentPitch : MuseHeadController.ActiveRestPitchDeg;
        double safeYaw = Math.Clamp(rawYaw, -90.0 + YawAmplitudeDeg, 90.0 - YawAmplitudeDeg);
        double safePitch = Math.Clamp(
            rawPitch,
            MinDancePitchDeg + PitchAmplitudeDeg,
            MuseHeadController.MaxPitchDeg - PitchAmplitudeDeg);
        return new MuseSingHeadPose(Math.Round(safeYaw, 1), Math.Round(safePitch, 1));
    }

    /// <summary>
    /// Pose absolue à un instant donné de la chanson (interpolation smoothstep identique à PiServoServer).
    /// Sommets par temps (beat % 4) :
    /// 0 = bas-gauche, 1 = haut-centre, 2 = bas-droite, 3 = haut-centre.
    /// </summary>
    public static MuseSingHeadPose EvaluateArcPose(double songPositionMs, double anchorYaw, double anchorPitch)
    {
        MuseSingHeadPose anchor = ComputeSafeAnchor(anchorYaw, anchorPitch);
        double pos = Math.Max(0.0, songPositionMs);
        double stepFloat = pos / StepMs;
        int stepIdx = (int)Math.Floor(stepFloat);
        double frac = stepFloat - stepIdx;
        double s = frac * frac * (3.0 - 2.0 * frac);

        MuseSingHeadPose p0 = VertexPose(stepIdx, anchor.Yaw, anchor.Pitch);
        MuseSingHeadPose p1 = VertexPose(stepIdx + 1, anchor.Yaw, anchor.Pitch);

        double yaw = Math.Clamp(p0.Yaw + (p1.Yaw - p0.Yaw) * s, -90.0, 90.0);
        double pitch = Math.Clamp(
            p0.Pitch + (p1.Pitch - p0.Pitch) * s,
            MinDancePitchDeg,
            MuseHeadController.MaxPitchDeg);
        return new MuseSingHeadPose(Math.Round(yaw, 1), Math.Round(pitch, 1));
    }

    private static MuseSingHeadPose VertexPose(int beatIndex, double anchorYaw, double anchorPitch)
    {
        int step = ((beatIndex % 4) + 4) % 4;
        return step switch
        {
            0 => new MuseSingHeadPose(anchorYaw - YawAmplitudeDeg, anchorPitch - PitchAmplitudeDeg), // bas-gauche
            1 => new MuseSingHeadPose(anchorYaw, anchorPitch + PitchAmplitudeDeg),                   // haut-centre
            2 => new MuseSingHeadPose(anchorYaw + YawAmplitudeDeg, anchorPitch - PitchAmplitudeDeg), // bas-droite
            _ => new MuseSingHeadPose(anchorYaw, anchorPitch + PitchAmplitudeDeg),                   // haut-centre
        };
    }

    /// <summary>
    /// Construit un tableau JSON de keyframes absolues <c>[{"yaw":...,"pitch":...,"roll":0,"t":...}]</c>
    /// à partir de <paramref name="songPositionMs"/> sur <paramref name="chunkDurationMs"/>,
    /// aligné sur la grille rythmique exacte de la chanson.
    /// </summary>
    public static string BuildMovesChunkJson(
        double songPositionMs,
        double maxSongPositionMs,
        double anchorYaw,
        double anchorPitch,
        double chunkDurationMs = DefaultChunkDurationMs,
        double? currentYaw = null,
        double? currentPitch = null)
    {
        MuseSingHeadPose anchor = ComputeSafeAnchor(anchorYaw, anchorPitch);
        double startPos = Math.Max(0.0, songPositionMs);
        double hardEnd = maxSongPositionMs > startPos ? maxSongPositionMs : startPos + chunkDurationMs;
        double endPos = Math.Min(hardEnd, startPos + Math.Max(StepMs, chunkDurationMs));

        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms))
        {
            writer.WriteStartArray();

            // Keyframe t=0 : part de la vraie pose courante pour éviter tout coup brusque au démarrage
            MuseSingHeadPose arcStart = EvaluateArcPose(startPos, anchor.Yaw, anchor.Pitch);
            double leadMs = 0.0;
            if (currentYaw.HasValue && currentPitch.HasValue
                && (Math.Abs(currentYaw.Value - arcStart.Yaw) > 1.5 || Math.Abs(currentPitch.Value - arcStart.Pitch) > 1.5))
            {
                WriteKeyframe(writer, currentYaw.Value, currentPitch.Value, 0);
                leadMs = 900.0;
                WriteKeyframe(writer, arcStart.Yaw, arcStart.Pitch, leadMs);
            }
            else
            {
                WriteKeyframe(writer, arcStart.Yaw, arcStart.Pitch, 0);
            }

            int nextStep = (int)Math.Floor(startPos / StepMs) + 1;
            double lastT = leadMs;
            while (true)
            {
                double stepPos = nextStep * StepMs;
                if (stepPos >= endPos - 80.0) break;
                double relT = Math.Round(leadMs + (stepPos - startPos));
                if (relT > lastT + 20.0)
                {
                    MuseSingHeadPose v = VertexPose(nextStep, anchor.Yaw, anchor.Pitch);
                    WriteKeyframe(writer, v.Yaw, v.Pitch, relT);
                    lastT = relT;
                }
                nextStep++;
            }

            // Si la fin du morceau est dans ce chunk, revient doucement sur la pose d'ancre
            double tailT = Math.Round(leadMs + (endPos - startPos));
            if (tailT > lastT + 40.0)
            {
                MuseSingHeadPose finalPose = endPos >= hardEnd - 50.0
                    ? anchor
                    : EvaluateArcPose(endPos, anchor.Yaw, anchor.Pitch);
                WriteKeyframe(writer, finalPose.Yaw, finalPose.Pitch, tailT);
            }

            writer.WriteEndArray();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static void WriteKeyframe(Utf8JsonWriter writer, double yaw, double pitch, double tMs)
    {
        double clampedYaw = Math.Round(Math.Clamp(yaw, -90.0, 90.0), 1);
        double clampedPitch = Math.Round(Math.Clamp(pitch, MinDancePitchDeg, MuseHeadController.MaxPitchDeg), 1);
        writer.WriteStartObject();
        writer.WriteNumber("yaw", clampedYaw);
        writer.WriteNumber("pitch", clampedPitch);
        writer.WriteNumber("roll", 0);
        writer.WriteNumber("t", Math.Max(0, (int)Math.Round(tMs)));
        writer.WriteEndObject();
    }
}
