using System.Globalization;
using System.Text;
using System.Text.Json;
using MuseTablet.Muse;
using Windows.Devices.Geolocation;

namespace TabletApp.AI;

/// <summary>Date et heure locales formatées en français pour le modèle (0 réseau).</summary>
internal static class LocalDateTimeTool
{
    private static readonly CultureInfo French = CultureInfo.GetCultureInfo("fr-FR");

    public static string FormatNow(DateTimeOffset? now = null, TimeZoneInfo? timeZone = null)
    {
        TimeZoneInfo tz = timeZone ?? TimeZoneInfo.Local;
        DateTimeOffset local = now is { } provided
            ? TimeZoneInfo.ConvertTime(provided, tz)
            : TimeZoneInfo.ConvertTime(DateTimeOffset.Now, tz);

        string dayDate = local.ToString("dddd d MMMM yyyy", French);
        if (dayDate.Length > 0)
        {
            dayDate = char.ToUpper(dayDate[0], French) + dayDate[1..];
        }
        string time = $"{local.Hour}h{local.Minute:00}";
        string period = local.Hour switch
        {
            >= 5 and < 12 => "matin",
            >= 12 and < 14 => "midi",
            >= 14 and < 18 => "après-midi",
            >= 18 and < 22 => "soir",
            _ => "nuit",
        };
        TimeSpan offset = local.Offset;
        string sign = offset < TimeSpan.Zero ? "-" : "+";
        string utcOffset = $"UTC{sign}{Math.Abs(offset.Hours):00}:{Math.Abs(offset.Minutes):00}";
        string tzName = tz.IsDaylightSavingTime(local) ? tz.DaylightName : tz.StandardName;
        return $"{dayDate}, {time} ({period}, fuseau : {tzName}, {utcOffset}).";
    }
}

/// <summary>Position brute renvoyée par un capteur (WinRT Wi-Fi/GNSS ou repli IP).</summary>
internal sealed record GeoFix(
    double Latitude,
    double Longitude,
    double? AccuracyMeters,
    string Source,
    string? City = null,
    string? Region = null,
    string? Country = null);

/// <summary>Position résolue (ville/région/pays uniquement, jamais d'adresse exacte).</summary>
internal sealed record DeviceLocation(
    double Latitude,
    double Longitude,
    double? AccuracyMeters,
    string Source,
    string? City,
    string? Region,
    string? Country)
{
    public string PlaceLabel
    {
        get
        {
            var parts = new List<string>(3);
            if (!string.IsNullOrWhiteSpace(City))
            {
                parts.Add(City!);
            }
            if (!string.IsNullOrWhiteSpace(Region)
                && !string.Equals(Region, City, StringComparison.OrdinalIgnoreCase))
            {
                parts.Add(Region!);
            }
            if (!string.IsNullOrWhiteSpace(Country))
            {
                parts.Add(Country!);
            }
            return parts.Count > 0
                ? string.Join(", ", parts)
                : $"{Latitude.ToString("F2", CultureInfo.InvariantCulture)}°, {Longitude.ToString("F2", CultureInfo.InvariantCulture)}°";
        }
    }

    public string FormatSummary()
    {
        string accuracy = AccuracyMeters is { } acc and > 0
            ? $" (précision ~{Math.Round(acc)} m via {Source})"
            : $" (via {Source})";
        return $"Localisation actuelle : {PlaceLabel}{accuracy}. Ne donne jamais d'adresse de rue.";
    }
}

/// <summary>Service de géolocalisation locale injectable.</summary>
internal interface IDeviceLocationService
{
    Task<DeviceLocation?> GetLocationAsync(CancellationToken ct);
}

/// <summary>
/// Localise la tablette via WinRT Windows.Devices.Geolocation.Geolocator
/// (triangulation Wi-Fi, 0 clé), avec repli IP HTTPS (geojs.io) si indisponible,
/// puis géocodage inversé ville/région/pays via Nominatim (zoom=10, jamais d'adresse de rue).
/// </summary>
internal sealed class DeviceLocationService : IDeviceLocationService
{
    private const string NominatimReverseUrl = "https://nominatim.openstreetmap.org/reverse";
    private const string GeoJsIpUrl = "https://get.geojs.io/v1/ip/geo.json";
    private static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(30);

    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("PersonalBot/1.0 (robot jouet personnel)");
        return http;
    }

    private readonly Func<CancellationToken, Task<GeoFix?>> _getFix;
    private readonly Func<string, CancellationToken, Task<string>> _httpGet;
    private readonly Func<DateTime> _clock;
    private readonly object _cacheLock = new();
    private DeviceLocation? _cached;
    private DateTime _cachedAt = DateTime.MinValue;

    public DeviceLocationService(
        Func<CancellationToken, Task<GeoFix?>>? fixProvider = null,
        Func<string, CancellationToken, Task<string>>? httpGet = null,
        Func<DateTime>? clock = null)
    {
        _getFix = fixProvider ?? GetWinRtFixAsync;
        _httpGet = httpGet ?? ((url, ct) => Http.GetStringAsync(url, ct));
        _clock = clock ?? (() => DateTime.UtcNow);
    }

    public async Task<DeviceLocation?> GetLocationAsync(CancellationToken ct)
    {
        DateTime now = _clock();
        lock (_cacheLock)
        {
            if (_cached is not null && now - _cachedAt < CacheDuration)
            {
                return _cached;
            }
        }

        GeoFix? fix = null;
        try
        {
            fix = await _getFix(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Repli IP juste en dessous.
        }

        if (fix is null)
        {
            fix = await TryIpGeoFallbackAsync(ct).ConfigureAwait(false);
        }
        if (fix is null)
        {
            return null;
        }

        string? city = fix.City;
        string? region = fix.Region;
        string? country = fix.Country;

        if (string.IsNullOrWhiteSpace(city))
        {
            (string? revCity, string? revRegion, string? revCountry) =
                await TryReverseGeocodeAsync(fix.Latitude, fix.Longitude, ct).ConfigureAwait(false);
            city ??= revCity;
            region ??= revRegion;
            country ??= revCountry;
        }

        var location = new DeviceLocation(
            fix.Latitude, fix.Longitude, fix.AccuracyMeters, fix.Source, city, region, country);

        lock (_cacheLock)
        {
            _cached = location;
            _cachedAt = _clock();
        }
        return location;
    }

    private static async Task<GeoFix?> GetWinRtFixAsync(CancellationToken ct)
    {
        var geolocator = new Geolocator
        {
            DesiredAccuracy = PositionAccuracy.Default,
        };
        Geoposition pos = await geolocator
            .GetGeopositionAsync(TimeSpan.FromMinutes(15), TimeSpan.FromSeconds(10))
            .AsTask(ct)
            .ConfigureAwait(false);
        BasicGeoposition p = pos.Coordinate.Point.Position;
        string source = pos.Coordinate.PositionSource.ToString();
        double? accuracy = double.IsFinite(pos.Coordinate.Accuracy) && pos.Coordinate.Accuracy > 0
            ? pos.Coordinate.Accuracy
            : null;
        return new GeoFix(p.Latitude, p.Longitude, accuracy, source);
    }

    private async Task<GeoFix?> TryIpGeoFallbackAsync(CancellationToken ct)
    {
        try
        {
            string json = await _httpGet(GeoJsIpUrl, ct).ConfigureAwait(false);
            return ParseGeoJsIp(json);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private async Task<(string? City, string? Region, string? Country)> TryReverseGeocodeAsync(
        double lat, double lon, CancellationToken ct)
    {
        try
        {
            string latStr = lat.ToString("F4", CultureInfo.InvariantCulture);
            string lonStr = lon.ToString("F4", CultureInfo.InvariantCulture);
            // zoom=10 : niveau ville/agglomération uniquement (jamais d'adresse de rue).
            string url = $"{NominatimReverseUrl}?format=jsonv2&lat={latStr}&lon={lonStr}&zoom=10&accept-language=fr";
            string json = await _httpGet(url, ct).ConfigureAwait(false);
            return ParseNominatimReverse(json);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return (null, null, null);
        }
    }

    internal static GeoFix? ParseGeoJsIp(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            if (!TryReadFlexibleDouble(root, "latitude", out double lat)
                || !TryReadFlexibleDouble(root, "longitude", out double lon))
            {
                return null;
            }
            string? city = ReadString(root, "city");
            string? region = ReadString(root, "region");
            string? country = ReadString(root, "country");
            return new GeoFix(lat, lon, null, "IP", city, region, country);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static (string? City, string? Region, string? Country) ParseNominatimReverse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("address", out JsonElement addr))
            {
                return (null, null, null);
            }
            string? city = ReadString(addr, "city")
                ?? ReadString(addr, "town")
                ?? ReadString(addr, "village")
                ?? ReadString(addr, "municipality")
                ?? ReadString(addr, "suburb");
            string? region = ReadString(addr, "state") ?? ReadString(addr, "region");
            string? country = ReadString(addr, "country");
            return (city, region, country);
        }
        catch (JsonException)
        {
            return (null, null, null);
        }
    }

    private static bool TryReadFlexibleDouble(JsonElement root, string name, out double value)
    {
        value = 0;
        if (!root.TryGetProperty(name, out JsonElement el))
        {
            return false;
        }
        if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out value) && double.IsFinite(value))
        {
            return true;
        }
        if (el.ValueKind == JsonValueKind.String
            && double.TryParse(el.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out value)
            && double.IsFinite(value))
        {
            return true;
        }
        return false;
    }

    private static string? ReadString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out JsonElement el)
        && el.ValueKind == JsonValueKind.String
        && el.GetString() is { Length: > 0 } s
            ? s.Trim()
            : null;
}

/// <summary>
/// Guide d'habillement scolaire selon la température ressentie (issue #30).
/// </summary>
internal static class ClothingGuide
{
    public static string Recommend(double apparentTempC, bool hasSnow = false)
    {
        int t = (int)Math.Round(apparentTempC);
        return t switch
        {
            >= 17 => "t-shirt, shorts et souliers ou sandales",
            >= 10 => "manteau ou veste (peut être entrouvert) et souliers",
            >= 0 => hasSnow
                ? "manteau (peut être entrouvert), bottes (neige), gants et tuque optionnels"
                : "manteau (peut être entrouvert), bottillons ou bottes, gants et tuque optionnels",
            >= -15 => "tuque, manteau attaché en tout temps, foulard ou cache-cou, mitaines ou gants, et salopette avec bottes pour aller sur la neige",
            _ => "tuque, manteau attaché en tout temps, foulard ou cache-cou, mitaines ou gants, et salopette avec bottes pour aller dehors",
        };
    }

    public static bool IsMorning(DateTimeOffset localNow) => localNow.Hour is >= 5 and < 12;
}

/// <summary>Service météo injectable (Open-Meteo, gratuit, sans clé API).</summary>
internal interface IWeatherService
{
    Task<string> GetWeatherSummaryAsync(string? city, CancellationToken ct, string? day = null);

    /// <summary>Instantané structuré local pour la détection de changement (spec réflexes §4.1) ; null si non supporté.</summary>
    Task<MuseWeatherSnapshot?> GetCurrentSnapshotAsync(CancellationToken ct)
        => Task.FromResult<MuseWeatherSnapshot?>(null);
}

/// <summary>
/// Météo locale ou par ville via Open-Meteo (gratuit, sans clé).
/// Fournit température réelle + ressentie (facteur vent), conditions,
/// vent, pluie/neige, prévisions aujourd'hui/demain, et le guide d'habillement
/// uniquement le matin pour aujourd'hui ou pour demain.
/// </summary>
internal sealed class WeatherService : IWeatherService
{
    private const string ForecastUrl = "https://api.open-meteo.com/v1/forecast";
    private const string GeocodingUrl = "https://geocoding-api.open-meteo.com/v1/search";
    private static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(10);

    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("PersonalBot/1.0 (robot jouet personnel)");
        return http;
    }

    private readonly IDeviceLocationService _location;
    private readonly Func<string, CancellationToken, Task<string>> _httpGet;
    private readonly Func<DateTime> _clock;
    private readonly Func<DateTimeOffset> _localClock;
    private readonly object _cacheLock = new();
    private readonly Dictionary<string, (string Summary, DateTime At)> _cache = new(StringComparer.OrdinalIgnoreCase);

    public WeatherService(
        IDeviceLocationService location,
        Func<string, CancellationToken, Task<string>>? httpGet = null,
        Func<DateTime>? clock = null,
        Func<DateTimeOffset>? localClock = null)
    {
        _location = location;
        _httpGet = httpGet ?? ((url, ct) => Http.GetStringAsync(url, ct));
        _clock = clock ?? (() => DateTime.UtcNow);
        _localClock = localClock ?? (() => DateTimeOffset.Now);
    }

    public async Task<string> GetWeatherSummaryAsync(string? city, CancellationToken ct, string? day = null)
    {
        bool isTomorrow = IsTomorrowRequest(day);
        bool isMorning = ClothingGuide.IsMorning(_localClock());
        bool includeClothing = isTomorrow || isMorning;
        string cityKey = string.IsNullOrWhiteSpace(city) ? "__local__" : city.Trim();
        string cacheKey = $"{cityKey}|{(isTomorrow ? "tomorrow" : "today")}|{(includeClothing ? "cloth" : "plain")}";
        DateTime now = _clock();
        lock (_cacheLock)
        {
            if (_cache.TryGetValue(cacheKey, out var cached) && now - cached.At < CacheDuration)
            {
                return cached.Summary;
            }
        }

        double lat;
        double lon;
        string placeLabel;

        if (!string.IsNullOrWhiteSpace(city))
        {
            (double Lat, double Lon, string Label)? geo = await TryGeocodeCityAsync(city.Trim(), ct).ConfigureAwait(false);
            if (geo is null)
            {
                return $"Je n'ai pas trouvé la ville « {city.Trim()} » pour la météo.";
            }
            lat = geo.Value.Lat;
            lon = geo.Value.Lon;
            placeLabel = geo.Value.Label;
        }
        else
        {
            DeviceLocation? loc = await _location.GetLocationAsync(ct).ConfigureAwait(false);
            if (loc is null)
            {
                return "Je n'arrive pas à me localiser pour récupérer la météo locale.";
            }
            lat = loc.Latitude;
            lon = loc.Longitude;
            placeLabel = loc.PlaceLabel;
        }

        try
        {
            string latStr = lat.ToString("F4", CultureInfo.InvariantCulture);
            string lonStr = lon.ToString("F4", CultureInfo.InvariantCulture);
            string url = $"{ForecastUrl}?latitude={latStr}&longitude={lonStr}"
                + "&current=temperature_2m,apparent_temperature,precipitation,rain,snowfall,weather_code,wind_speed_10m"
                + "&daily=weather_code,temperature_2m_max,temperature_2m_min,apparent_temperature_max,apparent_temperature_min,precipitation_probability_max,snowfall_sum"
                + "&timezone=auto&forecast_days=2";
            string json = await _httpGet(url, ct).ConfigureAwait(false);
            string? summary = FormatOpenMeteoForecast(placeLabel, json, isTomorrow, includeClothing);
            if (summary is null)
            {
                return $"Météo indisponible pour {placeLabel} pour le moment.";
            }
            lock (_cacheLock)
            {
                if (_cache.Count > 30)
                {
                    _cache.Clear();
                }
                _cache[cacheKey] = (summary, _clock());
            }
            return summary;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return $"Impossible de récupérer la météo pour {placeLabel} pour le moment.";
        }
    }

    public async Task<MuseWeatherSnapshot?> GetCurrentSnapshotAsync(CancellationToken ct)
    {
        DeviceLocation? loc = await _location.GetLocationAsync(ct).ConfigureAwait(false);
        if (loc is null) return null;
        try
        {
            string latStr = loc.Latitude.ToString("F4", CultureInfo.InvariantCulture);
            string lonStr = loc.Longitude.ToString("F4", CultureInfo.InvariantCulture);
            string url = $"{ForecastUrl}?latitude={latStr}&longitude={lonStr}"
                + "&current=temperature_2m,precipitation,rain,snowfall,weather_code,is_day"
                + "&daily=sunset&timezone=auto&forecast_days=1";
            string json = await _httpGet(url, ct).ConfigureAwait(false);
            return MuseWeatherSnapshotParser.Parse(json, _localClock().DateTime);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    internal static bool IsTomorrowRequest(string? day)
    {
        if (string.IsNullOrWhiteSpace(day))
        {
            return false;
        }
        string norm = day.Trim().ToLowerInvariant();
        return norm is "tomorrow" or "demain";
    }

    private async Task<(double Lat, double Lon, string Label)?> TryGeocodeCityAsync(string city, CancellationToken ct)
    {
        try
        {
            string url = $"{GeocodingUrl}?name={Uri.EscapeDataString(city)}&count=1&language=fr&format=json";
            string json = await _httpGet(url, ct).ConfigureAwait(false);
            return ParseOpenMeteoGeocoding(json);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    internal static (double Lat, double Lon, string Label)? ParseOpenMeteoGeocoding(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("results", out JsonElement results)
                || results.ValueKind != JsonValueKind.Array
                || results.GetArrayLength() == 0)
            {
                return null;
            }
            JsonElement first = results[0];
            if (!first.TryGetProperty("latitude", out JsonElement latEl) || !latEl.TryGetDouble(out double lat)
                || !first.TryGetProperty("longitude", out JsonElement lonEl) || !lonEl.TryGetDouble(out double lon))
            {
                return null;
            }
            var parts = new List<string>(3);
            if (first.TryGetProperty("name", out JsonElement n) && n.GetString() is { Length: > 0 } name)
            {
                parts.Add(name);
            }
            if (first.TryGetProperty("admin1", out JsonElement a) && a.GetString() is { Length: > 0 } admin1
                && (parts.Count == 0 || !string.Equals(admin1, parts[0], StringComparison.OrdinalIgnoreCase)))
            {
                parts.Add(admin1);
            }
            if (first.TryGetProperty("country", out JsonElement c) && c.GetString() is { Length: > 0 } country)
            {
                parts.Add(country);
            }
            return (lat, lon, parts.Count > 0 ? string.Join(", ", parts) : "lieu demandé");
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static string? FormatOpenMeteoForecast(
        string placeLabel, string json, bool isTomorrow = false, bool includeClothing = false)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            if (!root.TryGetProperty("current", out JsonElement cur))
            {
                return null;
            }

            double temp = ReadDoubleOrNaN(cur, "temperature_2m");
            double feels = ReadDoubleOrNaN(cur, "apparent_temperature");
            double wind = ReadDoubleOrNaN(cur, "wind_speed_10m");
            double precip = ReadDoubleOrNaN(cur, "precipitation");
            double snow = ReadDoubleOrNaN(cur, "snowfall");
            int code = ReadInt(cur, "weather_code", -1);

            if (double.IsNaN(temp))
            {
                return null;
            }

            var sb = new StringBuilder();
            bool hasDaily = root.TryGetProperty("daily", out JsonElement daily);
            if (isTomorrow && hasDaily)
            {
                string? tomorrowPart = FormatDailySlice("Demain", daily, 1);
                if (tomorrowPart is not null)
                {
                    sb.Append($"Météo à {placeLabel} — {tomorrowPart}");
                    if (includeClothing)
                    {
                        double tomFeelsMin = ReadArrayDouble(daily, "apparent_temperature_min", 1);
                        double tomFeelsMax = ReadArrayDouble(daily, "apparent_temperature_max", 1);
                        double tomMin = ReadArrayDouble(daily, "temperature_2m_min", 1);
                        double tomSnow = ReadArrayDouble(daily, "snowfall_sum", 1);
                        double refTemp = !double.IsNaN(tomFeelsMin) ? tomFeelsMin : tomMin;
                        if (!double.IsNaN(refTemp))
                        {
                            bool snowTomorrow = !double.IsNaN(tomSnow) && tomSnow >= 0.5;
                            string recMin = ClothingGuide.Recommend(refTemp, snowTomorrow);
                            string? recMax = !double.IsNaN(tomFeelsMax)
                                ? ClothingGuide.Recommend(tomFeelsMax, snowTomorrow)
                                : null;
                            if (recMax is not null && !string.Equals(recMin, recMax, StringComparison.Ordinal))
                            {
                                sb.Append($" Conseil habillement pour demain : le matin ({Math.Round(refTemp)}°C ressenti), {recMin} ; plus tard ({Math.Round(tomFeelsMax)}°C ressenti), {recMax}.");
                            }
                            else
                            {
                                sb.Append($" Conseil habillement pour demain ({Math.Round(refTemp)}°C ressenti) : {recMin}.");
                            }
                        }
                    }
                    return sb.ToString();
                }
            }

            sb.Append($"Météo à {placeLabel} : {DescribeWmoCode(code)}, {Math.Round(temp)}°C");
            if (!double.IsNaN(feels))
            {
                sb.Append($" (ressenti {Math.Round(feels)}°C)");
            }
            if (!double.IsNaN(wind) && wind >= 1)
            {
                sb.Append($", vent {Math.Round(wind)} km/h");
            }
            if (!double.IsNaN(snow) && snow > 0)
            {
                sb.Append($", neige en cours ({snow.ToString("0.#", CultureInfo.InvariantCulture)} cm/h)");
            }
            else if (!double.IsNaN(precip) && precip > 0)
            {
                sb.Append($", pluie en cours ({precip.ToString("0.#", CultureInfo.InvariantCulture)} mm/h)");
            }
            sb.Append('.');

            if (hasDaily)
            {
                string? todayPart = FormatDailySlice("Aujourd'hui", daily, 0);
                if (todayPart is not null)
                {
                    sb.Append(' ').Append(todayPart);
                }
                string? tomorrowPart = FormatDailySlice("Demain", daily, 1);
                if (tomorrowPart is not null)
                {
                    sb.Append(' ').Append(tomorrowPart);
                }
            }

            if (includeClothing)
            {
                double todaySnow = hasDaily ? ReadArrayDouble(daily, "snowfall_sum", 0) : double.NaN;
                bool hasSnow = (!double.IsNaN(snow) && snow > 0) || (!double.IsNaN(todaySnow) && todaySnow >= 0.5);
                double refTemp = !double.IsNaN(feels) ? feels : temp;
                sb.Append($" Conseil habillement pour aujourd'hui ({Math.Round(refTemp)}°C ressenti) : {ClothingGuide.Recommend(refTemp, hasSnow)}.");
            }

            return sb.ToString();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? FormatDailySlice(string label, JsonElement daily, int index)
    {
        double min = ReadArrayDouble(daily, "temperature_2m_min", index);
        double max = ReadArrayDouble(daily, "temperature_2m_max", index);
        if (double.IsNaN(min) || double.IsNaN(max))
        {
            return null;
        }
        double feelsMin = ReadArrayDouble(daily, "apparent_temperature_min", index);
        double feelsMax = ReadArrayDouble(daily, "apparent_temperature_max", index);
        int code = ReadArrayInt(daily, "weather_code", index, -1);
        double prob = ReadArrayDouble(daily, "precipitation_probability_max", index);
        double snowSum = ReadArrayDouble(daily, "snowfall_sum", index);

        var sb = new StringBuilder();
        sb.Append($"{label} : {DescribeWmoCode(code)}, {Math.Round(min)}°C à {Math.Round(max)}°C");
        if (!double.IsNaN(feelsMin) && !double.IsNaN(feelsMax))
        {
            sb.Append($" (ressenti {Math.Round(feelsMin)}°C à {Math.Round(feelsMax)}°C)");
        }
        if (!double.IsNaN(prob) && prob >= 15)
        {
            sb.Append($", {Math.Round(prob)}% de risque de précipitations");
        }
        if (!double.IsNaN(snowSum) && snowSum >= 0.5)
        {
            sb.Append($", neige prévue ({snowSum.ToString("0.#", CultureInfo.InvariantCulture)} cm)");
        }
        sb.Append('.');
        return sb.ToString();
    }

    internal static string DescribeWmoCode(int code) => code switch
    {
        0 => "ciel dégagé",
        1 => "principalement dégagé",
        2 => "partiellement nuageux",
        3 => "couvert",
        45 or 48 => "brouillard",
        51 or 53 or 55 => "bruine",
        56 or 57 => "bruine verglaçante",
        61 => "pluie faible",
        63 => "pluie modérée",
        65 => "forte pluie",
        66 or 67 => "pluie verglaçante",
        71 => "neige faible",
        73 => "neige modérée",
        75 => "forte neige",
        77 => "grains de neige",
        80 or 81 or 82 => "averses de pluie",
        85 or 86 => "averses de neige",
        95 => "orage",
        96 or 99 => "orage avec grêle",
        _ => "temps variable",
    };

    private static double ReadDoubleOrNaN(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out JsonElement el) && el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out double v)
            ? v
            : double.NaN;

    private static int ReadInt(JsonElement obj, string prop, int fallback) =>
        obj.TryGetProperty(prop, out JsonElement el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int v)
            ? v
            : fallback;

    private static double ReadArrayDouble(JsonElement obj, string prop, int index)
    {
        if (!obj.TryGetProperty(prop, out JsonElement arr)
            || arr.ValueKind != JsonValueKind.Array
            || index >= arr.GetArrayLength())
        {
            return double.NaN;
        }
        JsonElement el = arr[index];
        return el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out double v) ? v : double.NaN;
    }

    private static int ReadArrayInt(JsonElement obj, string prop, int index, int fallback)
    {
        if (!obj.TryGetProperty(prop, out JsonElement arr)
            || arr.ValueKind != JsonValueKind.Array
            || index >= arr.GetArrayLength())
        {
            return fallback;
        }
        JsonElement el = arr[index];
        return el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int v) ? v : fallback;
    }
}
