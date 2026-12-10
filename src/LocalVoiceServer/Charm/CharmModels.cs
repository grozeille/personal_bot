using System.Globalization;

namespace LocalVoiceServer.Charm;

public sealed class CharmTask
{
    public string Id { get; set; } = "";
    /// <summary>reminder | weather_watch | web_research</summary>
    public string Kind { get; set; } = "reminder";
    public string Title { get; set; } = "";
    public string SpokenMessage { get; set; } = "";
    public string Query { get; set; } = "";
    public string City { get; set; } = "";
    public DateTime DueAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? CompletedAtUtc { get; set; }
    /// <summary>pending | running | completed | cancelled | failed</summary>
    public string Status { get; set; } = "pending";
    public string? ResultSummary { get; set; }
    public string Emotion { get; set; } = "happy";
    public string? Sound { get; set; } = "giggle";
    public bool AutoSpeak { get; set; }
}

public sealed class CharmProfile
{
    public string Name { get; set; } = "Patate";
    public string Avatar { get; set; } = "squirtle";
    public string Outfit { get; set; } = "none";
    public string Theme { get; set; } = "auto_time";
    public string Voice { get; set; } = "";
}

public sealed record CharmTabletContext(
    int BatteryPct,
    bool Plugged,
    string AmbientState,
    DateTime UpdatedAtUtc);

public enum ApprovalOutcome
{
    Approved,
    Rejected,
    Expired,
}

public sealed record ApprovalResult(
    string Id,
    ApprovalOutcome Outcome,
    string Title,
    string Summary,
    string? ActionPayload);

/// <summary>
/// Évalue si une heure locale donnée tombe dans la fenêtre des heures calmes (ex. 21:00 - 07:30).
/// </summary>
public static class QuietHoursEvaluator
{
    public static bool IsQuietTime(TimeOnly localTime, string? startText, string? endText)
    {
        if (!TryParseTime(startText, out TimeOnly start) || !TryParseTime(endText, out TimeOnly end))
        {
            return false;
        }
        if (start == end)
        {
            return false;
        }
        if (start < end)
        {
            return localTime >= start && localTime < end;
        }
        // Plage nocturne à cheval sur minuit (ex. 21:00 -> 07:30).
        return localTime >= start || localTime < end;
    }

    public static bool TryParseTime(string? text, out TimeOnly time)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            time = default;
            return false;
        }
        return TimeOnly.TryParseExact(text.Trim(), new[] { "HH:mm", "H:mm" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out time);
    }
}
