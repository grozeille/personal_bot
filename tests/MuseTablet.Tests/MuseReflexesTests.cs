using System.Text.Json;
using MuseTablet.Muse;
using Xunit;

namespace MuseTablet.Tests;

/// <summary>
/// Spec `docs/spec-reflexes-pensee-en-attente-patate.md` §8.1-6 :
/// classifieur conservateur, gate à temps injecté, journal à cooldowns,
/// pensée unique, météo sur changement, intégration outils (head.reflexes / thought.*).
/// </summary>
public sealed class MuseReflexesTests
{
    private static readonly DateTime T0 = new(2027, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    private static string NewTempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "musetablet-reflexes-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void DeleteTempDir(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
    }

    /// <summary>Les tests xUnit tournent en parallèle : attendre que les gardes statiques partagées se libèrent.</summary>
    private static async Task WaitForStaticGuardsFreeAsync()
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline
            && (MuseFaceFramer.IsSpeakerLookActive || MuseFaceFramer.IsCameraFramingActive))
        {
            await Task.Delay(20);
        }
    }

    private static (MuseDeviceTools Tools, List<string> Sent) MakeTools(string dir, MuseRoomMapStore? roomMaps = null)
    {
        var sent = new List<string>();
        var head = new MuseHeadController(
            tcpSender: (_, _, line, _) => { lock (sent) sent.Add(line); return Task.FromResult("{\"ok\":true}"); },
            endpointResolver: () => ("192.168.0.99", 9080),
            isOnExternalPower: () => true);
        var tools = new MuseDeviceTools(
            appsDirectory: Path.Combine(dir, "apps"),
            headController: head,
            roomMapStore: roomMaps,
            roomScanDelay: (_, _) => Task.CompletedTask);
        return (tools, sent);
    }

    // ---------- 8.1 Classifieur ----------

    [Theory]
    [InlineData("Oui, bien sûr !")]
    [InlineData("Bien sûr que oui.")]
    [InlineData("Exactement, c'est ça.")]
    [InlineData("C'est ça !")]
    [InlineData("D'accord, allons-y.")]
    [InlineData("Bravo, tu as réussi !")]
    public void Classifier_ObviousYes_StartsNod(string text)
    {
        Assert.Equal(MuseReflexClassifier.NodYes, MuseReflexClassifier.Classify(text));
    }

    [Theory]
    [InlineData("Non, pas du tout !")]
    [InlineData("Jamais de la vie !")]
    [InlineData("Pas du tout, désolé.")]
    public void Classifier_ObviousNo_StartsShake(string text)
    {
        Assert.Equal(MuseReflexClassifier.ShakeNo, MuseReflexClassifier.Classify(text));
    }

    [Theory]
    [InlineData("Je ne sais pas, désolé.")]
    [InlineData("Hmm, laisse-moi réfléchir.")]
    public void Classifier_Unsure_StartsTilt(string text)
    {
        Assert.Equal(MuseReflexClassifier.TiltCurious, MuseReflexClassifier.Classify(text));
    }

    [Theory]
    [InlineData("Youpi, tu as gagné !")]
    public void Classifier_ExplicitVictory_StartsExcited(string text)
    {
        Assert.Equal(MuseReflexClassifier.ExcitedWiggle, MuseReflexClassifier.Classify(text));
    }

    [Theory]
    [InlineData("Oui ou non ?")]                    // ambigu oui+non
    [InlineData("Non mais oui en fait.")]           // ambigu oui+non
    [InlineData("Je ne dis pas non, je dis oui.")]  // double négation + oui/non
    [InlineData("Pas non plus.")]                   // double négation collée
    [InlineData("Tu veux jouer avec moi ?")]        // question générique
    [InlineData("On a mangé une pizza ce soir.")]   // réponse neutre
    [InlineData("[SILENCE]")]
    [InlineData("")]
    [InlineData("   ")]
    public void Classifier_AmbiguousOrQuestion_NoGesture(string? text)
    {
        Assert.Null(MuseReflexClassifier.Classify(text));
    }

    [Fact]
    public void Classifier_QuestionBackWithUnsureMarker_Tilts()
    {
        Assert.Equal(MuseReflexClassifier.TiltCurious, MuseReflexClassifier.Classify("Et toi, tu préfères quoi ?"));
    }

    // ---------- 8.2 Gate (temps injecté) ----------

    [Fact]
    public void Gate_OneGesturePerResponse_AndSameGestureCooldown()
    {
        var gate = new MuseReflexGate();
        Assert.True(gate.TryDecide("nod_yes", "r1", null, T0, out string reason));
        Assert.Equal("ok", reason);
        // Même réponse : refusé même après le cooldown.
        Assert.False(gate.TryDecide("shake_no", "r1", null, T0.AddMinutes(5), out reason));
        Assert.Equal("already_decided_for_response", reason);
        // Réponse suivante, même geste à +10 s : cooldown 20 s.
        Assert.False(gate.TryDecide("nod_yes", "r2", null, T0.AddSeconds(10), out reason));
        Assert.Equal("cooldown_same_gesture", reason);
        // À +21 s : autorisé.
        Assert.True(gate.TryDecide("nod_yes", "r2", null, T0.AddSeconds(21), out _));
    }

    [Fact]
    public void Gate_AgentGestureRecent_BlocksReflex()
    {
        var gate = new MuseReflexGate();
        Assert.False(gate.TryDecide("nod_yes", "r1", T0, T0.AddSeconds(3), out string reason));
        Assert.Equal("agent_gesture_recent", reason);
        Assert.True(gate.TryDecide("nod_yes", "r1", T0, T0.AddSeconds(9), out _));
    }

    [Fact]
    public void Gate_ExcitedSpacingAndDailyCap()
    {
        var gate = new MuseReflexGate();
        Assert.True(gate.TryDecide("excited_wiggle", "r1", null, T0, out _));
        Assert.False(gate.TryDecide("excited_wiggle", "r2", null, T0.AddMinutes(30), out string reason));
        Assert.Equal("excited_spacing", reason);
        Assert.True(gate.TryDecide("excited_wiggle", "r2", null, T0.AddHours(2), out _));
        Assert.True(gate.TryDecide("excited_wiggle", "r3", null, T0.AddHours(4), out _));
        Assert.False(gate.TryDecide("excited_wiggle", "r4", null, T0.AddHours(6), out reason));
        Assert.Equal("excited_daily_cap", reason);
        // Jour suivant : le compteur journalier repart.
        Assert.True(gate.TryDecide("excited_wiggle", "r5", null, T0.AddDays(1), out _));
    }

    [Fact]
    public void Gate_ListeningSpacing()
    {
        var gate = new MuseReflexGate();
        Assert.True(gate.TryDecide("listening", null, null, T0, out _));
        Assert.False(gate.TryDecide("listening", null, null, T0.AddSeconds(5), out string reason));
        Assert.Equal("listening_spacing", reason);
        Assert.True(gate.TryDecide("listening", null, null, T0.AddSeconds(13), out _));
    }

    [Fact]
    public void ReflexSettings_PersistEnabled()
    {
        string dir = NewTempDir();
        try
        {
            var store = new MuseReflexSettingsStore(dir);
            Assert.True(store.Enabled); // activé par défaut (spec §3.3)
            store.SetEnabled(false);
            Assert.False(new MuseReflexSettingsStore(dir).Enabled);
        }
        finally { DeleteTempDir(dir); }
    }

    // ---------- 8.5 Journal ----------

    [Fact]
    public void Journal_CooldownPurgeAndVariety()
    {
        string dir = NewTempDir();
        try
        {
            var journal = new MuseInteractionJournal(dir);
            journal.Record("weather.snow_started", "look", T0, T0.AddHours(6));
            Assert.True(journal.IsCoolingDown("weather.snow_started", T0.AddHours(1)));
            Assert.False(journal.IsCoolingDown("weather.snow_started", T0.AddHours(7)));
            Assert.False(journal.IsCoolingDown("weather.rain_started", T0.AddHours(1)));

            // Variété : même type de pensée que la dernière (24 h) → répétition.
            journal.Record("thought.weather", "shown", T0);
            Assert.True(journal.WouldRepeatThoughtType("weather", T0.AddHours(2)));
            Assert.False(journal.WouldRepeatThoughtType("memory", T0.AddHours(2)));
            Assert.False(journal.WouldRepeatThoughtType("weather", T0.AddHours(25)));
            Assert.Equal("weather", journal.LastThoughtType(T0.AddHours(2)));

            // Purge 30 jours glissants.
            journal.Record("old.entry", "shown", T0.AddDays(-31));
            Assert.True(journal.Prune(T0) >= 1);
            Assert.DoesNotContain(journal.Recent(30, T0), e => e.Type == "old.entry");

            // Résumé agrégé.
            var summary = journal.Summary(7, T0);
            var counts = Assert.IsType<Dictionary<string, int>>(summary["counts"]);
            Assert.Equal(1, counts["weather.snow_started|look"]);
            Assert.Equal(1, counts["thought.weather|shown"]);
        }
        finally { DeleteTempDir(dir); }
    }

    [Fact]
    public void Journal_GestureAggregatePerDay()
    {
        string dir = NewTempDir();
        try
        {
            var journal = new MuseInteractionJournal(dir);
            journal.RecordGestureAggregate("reflex.nod_yes", T0);
            journal.RecordGestureAggregate("reflex.nod_yes", T0.AddMinutes(3));
            journal.RecordGestureAggregate("reflex.nod_yes", T0.AddMinutes(9));
            var recent = journal.Recent(7, T0.AddMinutes(10));
            var agg = Assert.Single(recent, e => e.Type == "reflex.nod_yes");
            Assert.Equal(3, agg.Count);

            journal.RecordGestureAggregate("reflex.nod_yes", T0.AddDays(1));
            var recent2 = journal.Recent(7, T0.AddDays(1));
            Assert.Equal(2, recent2.Count(e => e.Type == "reflex.nod_yes"));
        }
        finally { DeleteTempDir(dir); }
    }

    // ---------- 8.4 Pensée ----------

    [Fact]
    public void Thought_SetReplaceExpireConsume()
    {
        string dir = NewTempDir();
        try
        {
            var journal = new MuseInteractionJournal(dir);
            var thoughts = new MuseThoughtStore(dir, journal);

            var (ok1, _, t1) = thoughts.Set("Il neige !", "weather", 2.0, "weather.snow_started", T0);
            Assert.True(ok1);
            Assert.NotNull(t1);
            Assert.Equal("Il neige !", thoughts.GetActive(T0)!.Text);
            Assert.True(thoughts.HasActiveThought(T0));

            // Une seule en attente : set remplace (ancienne journalisée ignorée).
            var (ok2, _, _) = thoughts.Set("Tu as montré un beau dessin hier.", "memory", 2.0, "test", T0.AddMinutes(1));
            Assert.True(ok2);
            Assert.Equal("memory", thoughts.GetActive(T0.AddMinutes(1))!.Type);

            // Expiration silencieuse.
            Assert.Null(thoughts.GetActive(T0.AddHours(3)));
            Assert.False(thoughts.HasActiveThought(T0.AddHours(3)));
            var counts = Assert.IsType<Dictionary<string, int>>(journal.Summary(7, T0.AddHours(3))["counts"]);
            Assert.Equal(1, counts["thought.memory|expired"]);
            Assert.Equal(1, counts["thought.weather|ignored"]);

            // Même type que la pensée expirée juste avant : refusé (variété, §6).
            Assert.False(thoughts.Set("Encore.", "memory", 2.0, "test", T0.AddHours(4)).Ok);

            // Consommation : dite → cooldown du type armé.
            Assert.True(thoughts.Set("Petit message.", "reminder", 2.0, "test", T0.AddHours(4)).Ok);
            Assert.True(thoughts.Consume(T0.AddHours(4).AddMinutes(5), "said"));
            Assert.Null(thoughts.GetActive(T0.AddHours(4).AddMinutes(6)));
            Assert.True(journal.IsCoolingDown("thought.reminder", T0.AddHours(5)));
        }
        finally { DeleteTempDir(dir); }
    }

    [Fact]
    public void Thought_SameTypeTwiceRejected_Variety()
    {
        string dir = NewTempDir();
        try
        {
            var journal = new MuseInteractionJournal(dir);
            var thoughts = new MuseThoughtStore(dir, journal);
            Assert.True(thoughts.Set("Un.", "weather", 2.0, "test", T0).Ok);
            Assert.True(thoughts.Consume(T0.AddMinutes(1), "said"));
            var (ok, reason, _) = thoughts.Set("Deux.", "weather", 2.0, "test", T0.AddHours(1));
            Assert.False(ok);
            Assert.Equal("same_type_as_last_thought", reason);
            Assert.True(thoughts.Set("Autre type.", "memory", 2.0, "test", T0.AddHours(1)).Ok);
        }
        finally { DeleteTempDir(dir); }
    }

    [Fact]
    public void Thought_PersistsAcrossInstances()
    {
        string dir = NewTempDir();
        try
        {
            var journal = new MuseInteractionJournal(dir);
            var first = new MuseThoughtStore(dir, journal);
            Assert.True(first.Set("Persistée.", "general", 2.0, "test", T0).Ok);
            var second = new MuseThoughtStore(dir, journal);
            Assert.Equal("Persistée.", second.GetActive(T0.AddMinutes(5))!.Text);
        }
        finally { DeleteTempDir(dir); }
    }

    // ---------- 8.6 Météo ----------

    private static MuseWeatherSnapshot Snap(int code, double precip = 0, double snow = 0, bool isDay = true, double? sunsetMins = null)
        => new(code, precip, snow, isDay, sunsetMins);

    [Theory]
    [InlineData(0, 0, 0, true, null, 71, 0, 2.0, true, null, MuseWeatherChangeDetector.SnowStarted)]
    [InlineData(0, 0, 0, true, null, 61, 1.5, 0, true, null, MuseWeatherChangeDetector.RainStarted)]
    [InlineData(61, 1.5, 0, true, null, 0, 0, 0, true, null, MuseWeatherChangeDetector.Clearing)]
    [InlineData(71, 0, 1.0, true, null, 1, 0, 0, true, null, MuseWeatherChangeDetector.Clearing)]
    [InlineData(0, 0, 0, true, null, 0, 0, 0, false, null, MuseWeatherChangeDetector.SunsetApproaching)]
    [InlineData(0, 0, 0, true, 120.0, 0, 0, 0, true, 30.0, MuseWeatherChangeDetector.SunsetApproaching)]
    public void WeatherDetector_ChangesFireEvents(
        int c1, double p1, double s1, bool d1, double? m1,
        int c2, double p2, double s2, bool d2, double? m2, string expected)
    {
        Assert.Equal(expected, MuseWeatherChangeDetector.DetectChange(Snap(c1, p1, s1, d1, m1), Snap(c2, p2, s2, d2, m2)));
    }

    [Theory]
    [InlineData(0, 0, 0, true, null, 2, 0, 0, true, null)]        // dégagé → dégagé
    [InlineData(71, 0, 1.0, true, null, 73, 0, 3.0, true, null)] // neige → neige
    [InlineData(0, 0, 0, true, 180.0, 0, 0, 0, true, 90.0)]          // sunset encore loin
    public void WeatherDetector_NoChange_NoEvent(
        int c1, double p1, double s1, bool d1, double? m1,
        int c2, double p2, double s2, bool d2, double? m2)
    {
        Assert.Null(MuseWeatherChangeDetector.DetectChange(Snap(c1, p1, s1, d1, m1), Snap(c2, p2, s2, d2, m2)));
        Assert.Null(MuseWeatherChangeDetector.DetectChange(null, Snap(c2, p2, s2, d2, m2)));
    }

    [Fact]
    public void WeatherSnapshotParser_ReadsOpenMeteoFields()
    {
        const string json = """
            {"current":{"weather_code":71,"precipitation":0.0,"snowfall":1.8,"is_day":1},
             "daily":{"sunset":["2027-01-01T16:42"]}}
            """;
        var snap = MuseWeatherSnapshotParser.Parse(json, new DateTime(2027, 1, 1, 16, 0, 0));
        Assert.NotNull(snap);
        Assert.Equal(71, snap!.Code);
        Assert.Equal(1.8, snap.SnowCm);
        Assert.True(snap.IsDay);
        Assert.NotNull(snap.MinutesToSunset);
        Assert.InRange(snap.MinutesToSunset!.Value, 41.0, 43.0);
        Assert.Equal(MuseWeatherCategory.Snow, MuseWeatherChangeDetector.Categorize(snap));
    }

    // ---------- Intégration outils / réflexes ----------

    [Fact]
    public async Task Reflex_PlaysNodOnce_ThenCooldownBlocks()
    {
        string dir = NewTempDir();
        try
        {
            var (tools, sent) = MakeTools(dir);
            await WaitForStaticGuardsFreeAsync();
            Assert.True(await tools.TryPlaySpeechReflexAsync("Oui bien sûr !", "r1", CancellationToken.None));
            Assert.Single(sent);
            Assert.StartsWith("{\"moves\":[", sent[0]);
            // Même réponse évidente immédiatement après : aucun second geste.
            Assert.False(await tools.TryPlaySpeechReflexAsync("Oui bien sûr !", "r2", CancellationToken.None));
            Assert.Single(sent);
            // Réponse ambiguë : rien.
            Assert.False(await tools.TryPlaySpeechReflexAsync("Tu veux jouer ?", "r3", CancellationToken.None));
            Assert.Single(sent);
        }
        finally { DeleteTempDir(dir); }
    }

    [Fact]
    public async Task Reflex_BlockedBySettings_AndByAgentGesture()
    {
        string dir = NewTempDir();
        try
        {
            var (tools, sent) = MakeTools(dir);
            tools.SettingsOpenProvider = () => true;
            Assert.False(await tools.TryPlaySpeechReflexAsync("Oui !", "r1", CancellationToken.None));
            Assert.Empty(sent);
            tools.SettingsOpenProvider = () => false;

            // L'agent joue un geste explicite : le réflexe s'abstient juste après (anti-double).
            using JsonDocument g = JsonDocument.Parse("""{"gesture":"shake_no"}""");
            var gRes = await tools.TryExecuteAsync("head.gesture", g.RootElement, CancellationToken.None);
            Assert.Equal(true, gRes!["ok"]);
            Assert.Single(sent);
            Assert.False(await tools.TryPlaySpeechReflexAsync("Non !", "r2", CancellationToken.None));
            Assert.Single(sent);
        }
        finally { DeleteTempDir(dir); }
    }

    [Fact]
    public async Task HeadReflexesTool_TogglesAndPersists()
    {
        string dir = NewTempDir();
        try
        {
            var (tools, sent) = MakeTools(dir);
            using JsonDocument off = JsonDocument.Parse("""{"enabled":false}""");
            var offRes = await tools.TryExecuteAsync("head.reflexes", off.RootElement, CancellationToken.None);
            Assert.Equal(true, offRes!["ok"]);
            var offPayload = Assert.IsType<Dictionary<string, object?>>(offRes["payload"]);
            Assert.Equal(false, offPayload["enabled"]);
            Assert.False(await tools.TryPlaySpeechReflexAsync("Oui !", "r1", CancellationToken.None));
            Assert.Empty(sent);

            using JsonDocument state = JsonDocument.Parse("""{}""");
            var stateRes = await tools.TryExecuteAsync("head.reflexes", state.RootElement, CancellationToken.None);
            var statePayload = Assert.IsType<Dictionary<string, object?>>(stateRes!["payload"]);
            Assert.Equal(false, statePayload["enabled"]);
        }
        finally { DeleteTempDir(dir); }
    }

    [Fact]
    public async Task ThoughtTools_SetGetClearJournal()
    {
        string dir = NewTempDir();
        try
        {
            var (tools, _) = MakeTools(dir);
            using JsonDocument set = JsonDocument.Parse("""{"text":"Il neige, viens voir !","type":"weather","source_event":"weather.snow_started"}""");
            var setRes = await tools.TryExecuteAsync("thought.set", set.RootElement, CancellationToken.None);
            Assert.Equal(true, setRes!["ok"]);
            Assert.True(tools.Thoughts.HasActiveThought(DateTime.UtcNow));

            using JsonDocument empty = JsonDocument.Parse("""{}""");
            var getRes = await tools.TryExecuteAsync("thought.get", empty.RootElement, CancellationToken.None);
            var getPayload = Assert.IsType<Dictionary<string, object?>>(getRes!["payload"]);
            var thought = Assert.IsType<Dictionary<string, object?>>(getPayload["thought"]);
            Assert.Equal("Il neige, viens voir !", thought["text"]);

            using JsonDocument clear = JsonDocument.Parse("""{"reason":"said"}""");
            var clearRes = await tools.TryExecuteAsync("thought.clear", clear.RootElement, CancellationToken.None);
            var clearPayload = Assert.IsType<Dictionary<string, object?>>(clearRes!["payload"]);
            Assert.Equal(true, clearPayload["cleared"]);
            Assert.False(tools.Thoughts.HasActiveThought(DateTime.UtcNow));

            var journalRes = await tools.TryExecuteAsync("thought.journal", empty.RootElement, CancellationToken.None);
            Assert.Equal(true, journalRes!["ok"]);
            var journalPayload = Assert.IsType<Dictionary<string, object?>>(journalRes["payload"]);
            var counts = Assert.IsType<Dictionary<string, int>>(journalPayload["counts"]);
            Assert.Equal(1, counts["thought.weather|said"]);
        }
        finally { DeleteTempDir(dir); }
    }

    [Fact]
    public async Task WeatherGaze_WindowLandmark_ThoughtAndEpisodeCooldown()
    {
        string dir = NewTempDir();
        try
        {
            var roomMaps = new MuseRoomMapStore(dir);
            var (room, _) = roomMaps.SaveRoom("Bureau", new[]
            {
                new MuseRoomLandmark { Label = "Fenêtre en baie", Camera = "front", Yaw = 30.0, Pitch = 45.0, Description = "Grande fenêtre" },
            });
            roomMaps.SetCurrentRoom(room.Id);

            var (tools, sent) = MakeTools(dir, roomMaps);
            await WaitForStaticGuardsFreeAsync();
            var dry = Snap(0);
            var snow = Snap(71, 0, 2.0);

            // Premier passage : référence seulement, aucun événement.
            Assert.Null(await tools.ProcessWeatherSnapshotAsync(dry, externalGuardsOk: true, T0, CancellationToken.None));
            Assert.Empty(sent);

            // La neige commence : regard fenêtre (yaw 30), retour à la pose précédente, pensée créée.
            string? evt = await tools.ProcessWeatherSnapshotAsync(snow, externalGuardsOk: true, T0.AddMinutes(30), CancellationToken.None);
            Assert.Equal(MuseWeatherChangeDetector.SnowStarted, evt);
            Assert.Contains(sent, l => l.Contains("\"yaw\":30"));
            Assert.Contains(sent, l => l.Contains("\"yaw\":0"));
            var thought = tools.Thoughts.GetActive(T0.AddMinutes(31));
            Assert.NotNull(thought);
            Assert.Contains("neige", thought!.Text, StringComparison.OrdinalIgnoreCase);

            // Éclaircie à +40 min : événement distinct (clearing), traité normalement.
            Assert.Equal(MuseWeatherChangeDetector.Clearing,
                await tools.ProcessWeatherSnapshotAsync(dry, externalGuardsOk: true, T0.AddMinutes(40), CancellationToken.None));

            // Neige à nouveau à +1 h : cooldown d'épisode snow_started (6 h) → ignorée, aucun nouveau regard.
            int sentBefore = sent.Count;
            Assert.Null(await tools.ProcessWeatherSnapshotAsync(snow, externalGuardsOk: true, T0.AddHours(1), CancellationToken.None));
            Assert.Equal(sentBefore, sent.Count);
        }
        finally { DeleteTempDir(dir); }
    }

    [Fact]
    public async Task Weather_NoWindowLandmark_ThoughtOnly_NoGaze()
    {
        string dir = NewTempDir();
        try
        {
            var (tools, sent) = MakeTools(dir); // aucune pièce/repère
            Assert.Null(await tools.ProcessWeatherSnapshotAsync(Snap(0), externalGuardsOk: true, T0, CancellationToken.None));
            string? evt = await tools.ProcessWeatherSnapshotAsync(Snap(61, 1.5), externalGuardsOk: true, T0.AddMinutes(30), CancellationToken.None);
            Assert.Equal(MuseWeatherChangeDetector.RainStarted, evt);
            Assert.Empty(sent);
            Assert.NotNull(tools.Thoughts.GetActive(T0.AddMinutes(31)));
        }
        finally { DeleteTempDir(dir); }
    }

    [Fact]
    public async Task Weather_GuardsBlockGaze_ThoughtStillCreated()
    {
        string dir = NewTempDir();
        try
        {
            var roomMaps = new MuseRoomMapStore(dir);
            var (room, _) = roomMaps.SaveRoom("Bureau", new[]
            {
                new MuseRoomLandmark { Label = "Fenêtre", Camera = "front", Yaw = 30.0, Pitch = 45.0 },
            });
            roomMaps.SetCurrentRoom(room.Id);
            var (tools, sent) = MakeTools(dir, roomMaps);

            Assert.Null(await tools.ProcessWeatherSnapshotAsync(Snap(0), externalGuardsOk: false, T0, CancellationToken.None));
            string? evt = await tools.ProcessWeatherSnapshotAsync(Snap(71, 0, 1.0), externalGuardsOk: false, T0.AddMinutes(30), CancellationToken.None);
            Assert.Equal(MuseWeatherChangeDetector.SnowStarted, evt);
            Assert.Empty(sent); // pas de regard inventé quand les garde-fous bloquent
            Assert.NotNull(tools.Thoughts.GetActive(T0.AddMinutes(31)));
        }
        finally { DeleteTempDir(dir); }
    }
}
