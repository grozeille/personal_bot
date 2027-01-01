using System.Globalization;
using System.Text.Json;

namespace MuseTablet.Muse;

/// <summary>Instantané météo structuré pour la détection de changement (spec §4.1).</summary>
internal sealed record MuseWeatherSnapshot(
    int Code,
    double PrecipMm,
    double SnowCm,
    bool IsDay,
    double? MinutesToSunset);

internal enum MuseWeatherCategory { Dry, Rain, Snow }

/// <summary>
/// Détecteur d'événements météo « seulement sur changement » (pur, testable) :
/// neige qui commence, pluie qui commence, éclaircie après pluie/neige,
/// coucher de soleil proche ou passé.
/// </summary>
internal static class MuseWeatherChangeDetector
{
    public const string SnowStarted = "weather.snow_started";
    public const string RainStarted = "weather.rain_started";
    public const string Clearing = "weather.clearing";
    public const string SunsetApproaching = "weather.sunset";

    /// <summary>Cooldown par épisode armé dans le journal à chaque événement traité.</summary>
    public static readonly TimeSpan EpisodeCooldown = TimeSpan.FromHours(6);

    public static MuseWeatherCategory Categorize(MuseWeatherSnapshot s)
    {
        if (s.SnowCm > 0 || s.Code is 71 or 73 or 75 or 77 or 85 or 86) return MuseWeatherCategory.Snow;
        if (s.PrecipMm > 0 || s.Code is 51 or 53 or 55 or 56 or 57 or 61 or 63 or 65 or 66 or 67 or 80 or 81 or 82 or 95 or 96 or 99)
        {
            return MuseWeatherCategory.Rain;
        }
        return MuseWeatherCategory.Dry;
    }

    /// <summary>Type d'événement si la catégorie (ou le jour) a changé entre deux instantanés, sinon null.</summary>
    public static string? DetectChange(MuseWeatherSnapshot? previous, MuseWeatherSnapshot current)
    {
        if (previous is null) return null;
        var prevCat = Categorize(previous);
        var currCat = Categorize(current);
        if (prevCat != currCat)
        {
            return currCat switch
            {
                MuseWeatherCategory.Snow => SnowStarted,
                MuseWeatherCategory.Rain => RainStarted,
                _ => Clearing,
            };
        }

        // Jour → nuit : le soleil vient de se coucher.
        if (previous.IsDay && !current.IsDay) return SunsetApproaching;

        // Coucher de soleil proche : franchissement du seuil de 45 min à la baisse.
        if (previous.MinutesToSunset is { } prevMin && current.MinutesToSunset is { } currMin
            && prevMin > 45.0 && currMin <= 45.0 && currMin >= 0.0)
        {
            return SunsetApproaching;
        }

        return null;
    }

    /// <summary>Texte de la pensée associée à un événement (dite seulement sur demande, §5).</summary>
    public static string ThoughtTextFor(string eventType) => eventType switch
    {
        SnowStarted => "Il neige ! Tu veux regarder par la fenêtre avec moi ?",
        RainStarted => "Il pleut ! Tu veux regarder par la fenêtre avec moi ?",
        Clearing => "Le soleil revient ! Tu veux regarder par la fenêtre avec moi ?",
        SunsetApproaching => "Le soleil se couche… tu veux regarder par la fenêtre avec moi ?",
        _ => "Viens voir par la fenêtre avec moi !",
    };
}

/// <summary>Parsing Open-Meteo des champs utiles au détecteur (current + sunset du jour).</summary>
internal static class MuseWeatherSnapshotParser
{
    public static MuseWeatherSnapshot? Parse(string? json, DateTime localNow)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            if (!root.TryGetProperty("current", out JsonElement cur)) return null;

            int code = ReadInt(cur, "weather_code", -1);
            double precip = ReadDouble(cur, "precipitation");
            double snow = ReadDouble(cur, "snowfall");
            bool isDay = ReadInt(cur, "is_day", 1) != 0;

            double? minutesToSunset = null;
            if (root.TryGetProperty("daily", out JsonElement daily)
                && daily.TryGetProperty("sunset", out JsonElement sunsetEl)
                && sunsetEl.ValueKind == JsonValueKind.Array && sunsetEl.GetArrayLength() > 0
                && sunsetEl[0].ValueKind == JsonValueKind.String
                && DateTime.TryParse(sunsetEl[0].GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime sunsetLocal))
            {
                double mins = (sunsetLocal - localNow).TotalMinutes;
                minutesToSunset = mins;
            }

            return new MuseWeatherSnapshot(code, double.IsNaN(precip) ? 0 : precip, double.IsNaN(snow) ? 0 : snow, isDay, minutesToSunset);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static int ReadInt(JsonElement obj, string name, int fallback)
    {
        return obj.TryGetProperty(name, out JsonElement el) && el.TryGetInt32(out int v) ? v : fallback;
    }

    private static double ReadDouble(JsonElement obj, string name)
    {
        return obj.TryGetProperty(name, out JsonElement el) && el.TryGetDouble(out double v) ? v : double.NaN;
    }
}
