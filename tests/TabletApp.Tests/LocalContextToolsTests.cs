using TabletApp.AI;
using TabletApp.Tests.Support;
using Xunit;

namespace TabletApp.Tests;

public sealed class LocalContextToolsTests
{
    [Fact]
    public void LocalDateTimeTool_FormatsFrenchDateTimeAndPeriod()
    {
        TimeZoneInfo utc = TimeZoneInfo.Utc;
        var morning = new DateTimeOffset(2026, 11, 29, 8, 5, 0, TimeSpan.Zero);
        string text = LocalDateTimeTool.FormatNow(morning, utc);

        Assert.Contains("Dimanche 29 novembre 2026", text);
        Assert.Contains("8h05", text);
        Assert.Contains("matin", text);
        Assert.Contains("UTC+00:00", text);

        var evening = new DateTimeOffset(2026, 11, 29, 20, 30, 0, TimeSpan.Zero);
        Assert.Contains("soir", LocalDateTimeTool.FormatNow(evening, utc));

        var night = new DateTimeOffset(2026, 11, 29, 23, 15, 0, TimeSpan.Zero);
        Assert.Contains("nuit", LocalDateTimeTool.FormatNow(night, utc));
    }

    [Fact]
    public async Task DeviceLocationService_UsesWinRtFix_ReverseGeocodesAndCaches()
    {
        int fixCalls = 0;
        int httpCalls = 0;
        var now = new DateTime(2026, 11, 29, 21, 0, 0, DateTimeKind.Utc);

        var service = new DeviceLocationService(
            fixProvider: _ =>
            {
                fixCalls++;
                return Task.FromResult<GeoFix?>(new GeoFix(45.5017, -73.5673, 83.2, "WiFi"));
            },
            httpGet: (url, _) =>
            {
                httpCalls++;
                Assert.Contains("nominatim.openstreetmap.org/reverse", url);
                Assert.Contains("zoom=10", url);
                return Task.FromResult("""
                    {
                      "address": {
                        "road": "Rue Secrète 123",
                        "city": "Montréal",
                        "state": "Québec",
                        "country": "Canada"
                      }
                    }
                    """);
            },
            clock: () => now);

        DeviceLocation? loc1 = await service.GetLocationAsync(CancellationToken.None);
        Assert.NotNull(loc1);
        Assert.Equal("Montréal, Québec, Canada", loc1!.PlaceLabel);
        string summary = loc1.FormatSummary();
        Assert.Contains("Montréal, Québec, Canada", summary);
        Assert.Contains("83 m", summary);
        Assert.DoesNotContain("Rue Secrète", summary);

        // Second appel dans les 30 min -> servi depuis le cache.
        now = now.AddMinutes(10);
        DeviceLocation? loc2 = await service.GetLocationAsync(CancellationToken.None);
        Assert.Same(loc1, loc2);
        Assert.Equal(1, fixCalls);
        Assert.Equal(1, httpCalls);
    }

    [Fact]
    public async Task DeviceLocationService_FallsBackToIpWhenWinRtFails()
    {
        var service = new DeviceLocationService(
            fixProvider: _ => throw new UnauthorizedAccessException("Location disabled"),
            httpGet: (url, _) =>
            {
                Assert.Contains("geojs.io", url);
                return Task.FromResult("""
                    {
                      "latitude": "48.8566",
                      "longitude": "2.3522",
                      "city": "Paris",
                      "region": "Île-de-France",
                      "country": "France"
                    }
                    """);
            });

        DeviceLocation? loc = await service.GetLocationAsync(CancellationToken.None);
        Assert.NotNull(loc);
        Assert.Equal("Paris, Île-de-France, France", loc!.PlaceLabel);
        Assert.Equal("IP", loc.Source);
    }

    [Fact]
    public async Task WeatherService_LocalAndCityForecasts_FormatFrenchWithFeelsLikeAndSnow()
    {
        var fakeLoc = new FakeLocationService(
            new DeviceLocation(45.5017, -73.5673, 80, "WiFi", "Montréal", "Québec", "Canada"));

        int calls = 0;
        var weather = new WeatherService(
            fakeLoc,
            httpGet: (url, _) =>
            {
                calls++;
                if (url.Contains("geocoding-api.open-meteo.com"))
                {
                    return Task.FromResult("""
                        {
                          "results": [
                            { "name": "Lyon", "admin1": "Auvergne-Rhône-Alpes", "country": "France", "latitude": 45.764, "longitude": 4.8357 }
                          ]
                        }
                        """);
                }
                return Task.FromResult("""
                    {
                      "current": {
                        "temperature_2m": -4.2,
                        "apparent_temperature": -10.4,
                        "precipitation": 0.0,
                        "rain": 0.0,
                        "snowfall": 1.5,
                        "weather_code": 73,
                        "wind_speed_10m": 22.3
                      },
                      "daily": {
                        "weather_code": [73, 0],
                        "temperature_2m_min": [-8.1, -6.0],
                        "temperature_2m_max": [-1.2, 2.4],
                        "apparent_temperature_min": [-14.0, -18.2],
                        "apparent_temperature_max": [-6.5, -10.0],
                        "precipitation_probability_max": [80, 10],
                        "snowfall_sum": [5.2, 0.0]
                      }
                    }
                    """);
            },
            localClock: () => new DateTimeOffset(2026, 11, 30, 15, 0, 0, TimeSpan.Zero));

        // Après-midi (15h) pour aujourd'hui -> PAS de conseil d'habillement.
        string local = await weather.GetWeatherSummaryAsync(null, CancellationToken.None);
        Assert.Contains("Montréal, Québec, Canada", local);
        Assert.Contains("neige modérée", local);
        Assert.Contains("-4°C", local);
        Assert.Contains("ressenti -10°C", local);
        Assert.Contains("vent 22 km/h", local);
        Assert.Contains("Aujourd'hui", local);
        Assert.Contains("80% de risque", local);
        Assert.Contains("neige prévue (5.2 cm)", local);
        Assert.Contains("Demain : ciel dégagé", local);
        Assert.DoesNotContain("Conseil habillement", local);

        // Cache hit pour la météo locale.
        string localCached = await weather.GetWeatherSummaryAsync("", CancellationToken.None);
        Assert.Equal(local, localCached);
        Assert.Equal(1, calls);

        // Ville explicite -> géocodage Open-Meteo + météo.
        string lyon = await weather.GetWeatherSummaryAsync("Lyon", CancellationToken.None);
        Assert.Contains("Lyon, Auvergne-Rhône-Alpes, France", lyon);
        Assert.Equal(3, calls);

        // Demain (même en après-midi/soir) -> INCLUT le conseil d'habillement pour demain.
        string tomorrow = await weather.GetWeatherSummaryAsync(null, CancellationToken.None, "tomorrow");
        Assert.Contains("Demain : ciel dégagé", tomorrow);
        Assert.Contains("Conseil habillement pour demain", tomorrow);
        Assert.Contains("tuque", tomorrow);
    }

    [Fact]
    public async Task WeatherService_MorningToday_IncludesSchoolClothingGuide_AndAllBracketsMatch()
    {
        // Vérifie les 5 paliers du guide scolaire (#30).
        Assert.Contains("t-shirt", ClothingGuide.Recommend(22));
        Assert.Contains("manteau ou veste", ClothingGuide.Recommend(13));
        Assert.Contains("bottillons", ClothingGuide.Recommend(4, hasSnow: false));
        Assert.Contains("bottes (neige)", ClothingGuide.Recommend(4, hasSnow: true));
        Assert.Contains("pour aller sur la neige", ClothingGuide.Recommend(-8));
        Assert.Contains("pour aller dehors", ClothingGuide.Recommend(-20));

        var fakeLoc = new FakeLocationService(
            new DeviceLocation(45.5017, -73.5673, 80, "WiFi", "Montréal", "Québec", "Canada"));

        var morningWeather = new WeatherService(
            fakeLoc,
            httpGet: (_, _) => Task.FromResult("""
                {
                  "current": {
                    "temperature_2m": -5.0,
                    "apparent_temperature": -12.0,
                    "precipitation": 0.0,
                    "rain": 0.0,
                    "snowfall": 0.0,
                    "weather_code": 2,
                    "wind_speed_10m": 18.0
                  },
                  "daily": {
                    "weather_code": [2, 0],
                    "temperature_2m_min": [-9.0, -3.0],
                    "temperature_2m_max": [-2.0, 1.0],
                    "apparent_temperature_min": [-14.0, -8.0],
                    "apparent_temperature_max": [-6.0, -2.0],
                    "precipitation_probability_max": [10, 5],
                    "snowfall_sum": [0.0, 0.0]
                  }
                }
                """),
            localClock: () => new DateTimeOffset(2026, 11, 30, 8, 10, 0, TimeSpan.Zero));

        // Matin (8h10) + météo d'aujourd'hui -> INCLUT le conseil d'habillement.
        string morningSummary = await morningWeather.GetWeatherSummaryAsync(null, CancellationToken.None, "today");
        Assert.Contains("Conseil habillement pour aujourd'hui (-12°C ressenti)", morningSummary);
        Assert.Contains("manteau attaché en tout temps", morningSummary);
    }

    [Fact]
    public async Task LiveSession_ContextTools_DeclaredParsedAndDispatched()
    {
        string setup = LiveProtocol.BuildSetup("SYS", new[] { "happy" }, new[] { "giggle" }, new[] { "nod_yes" });
        Assert.Contains("\"get_datetime\"", setup);
        Assert.Contains("\"get_location\"", setup);
        Assert.Contains("\"get_weather\"", setup);
        Assert.Contains("\"tomorrow\"", setup);

        var socket = new FakeLiveSocket();
        socket.Script(
            """{"setupComplete":{}}""",
            """{"toolCall":{"functionCalls":[{"id":"dt1","name":"get_datetime"},{"id":"loc1","name":"get_location"},{"id":"w1","name":"get_weather","args":{"city":"Québec","day":"tomorrow"}}]}}""",
            """{"serverContent":{"outputTranscription":{"text":"Il fait -5°C à Québec !"},"turnComplete":true}}""");

        string? requestedCity = null;
        string? requestedDay = null;
        bool weatherDone = false;

        var session = new LiveSession(
            "", "SYS", new[] { "happy" }, new[] { "giggle" }, new[] { "nod_yes" },
            socket, new FakeLiveMic(), new FakeLivePlayer(),
            new LiveCallbacks(
                _ => { }, _ => { }, _ => { }, _ => { }, _ => { }, _ => { }, _ => { }, () => { }, _ => { },
                OnGetDateTime: () => "Dimanche 29 novembre 2026, 23h15.",
                OnGetLocation: _ => Task.FromResult("Localisation actuelle : Montréal, Québec, Canada."),
                OnGetWeather: (city, day, _) =>
                {
                    requestedCity = city;
                    requestedDay = day;
                    weatherDone = true;
                    return Task.FromResult("Météo à Québec — Demain : ciel dégagé, -5°C.");
                }),
            idleTimeout: TimeSpan.FromSeconds(30),
            endpoint: "ws://127.0.0.1:8765");

        using var cts = new CancellationTokenSource();
        Task run = session.RunAsync(cts.Token);
        DateTime deadline = DateTime.UtcNow.AddSeconds(3);
        while (!weatherDone && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        Assert.True(weatherDone);
        Assert.Equal("Québec", requestedCity);
        Assert.Equal("tomorrow", requestedDay);
        Assert.Contains(socket.Sent, j => j.Contains("\"dt1\"") && j.Contains("23h15"));
        Assert.Contains(socket.Sent, j => j.Contains("\"loc1\"") && j.Contains("Montr"));
        Assert.Contains(socket.Sent, j => j.Contains("\"w1\"") && j.Contains("-5"));

        cts.Cancel();
        await run;
    }

    private sealed class FakeLocationService : IDeviceLocationService
    {
        private readonly DeviceLocation? _location;
        public FakeLocationService(DeviceLocation? location) => _location = location;
        public Task<DeviceLocation?> GetLocationAsync(CancellationToken ct) => Task.FromResult(_location);
    }
}
