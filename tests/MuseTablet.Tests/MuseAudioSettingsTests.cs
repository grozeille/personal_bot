using System.Text;
using System.Text.Json;
using MuseTablet.Muse;
using MuseTablet.UI;
using SkiaSharp;
using Xunit;

namespace MuseTablet.Tests;

public sealed class MuseAudioSettingsTests
{
    private const int W = 800;
    private const int H = 1280;

    // -------------------------------------------------------------------------
    // 1. audio-prefs.json : persistance du choix speaker/micro
    // -------------------------------------------------------------------------

    [Fact]
    public void AudioPrefs_SaveLoad_Roundtrip()
    {
        string dir = NewTempDir();
        try
        {
            MuseAudioSelection.ResetForTests();
            MuseAudioSelection.Load(dir);
            Assert.Null(MuseAudioSelection.PreferredSpeakerName);
            Assert.Null(MuseAudioSelection.PreferredMicName);

            MuseAudioSelection.SetSpeaker("Bose SoundLink Stereo");
            MuseAudioSelection.SetMic("Microphone (Intel SST DMIC)");
            Assert.True(File.Exists(Path.Combine(dir, MuseAudioSelection.PrefsFileName)));

            MuseAudioSelection.Load(dir);
            Assert.Equal("Bose SoundLink Stereo", MuseAudioSelection.PreferredSpeakerName);
            Assert.Equal("Microphone (Intel SST DMIC)", MuseAudioSelection.PreferredMicName);
        }
        finally
        {
            MuseAudioSelection.ResetForTests();
            DeleteTempDir(dir);
        }
    }

    [Fact]
    public void AudioPrefs_CorruptFile_FallsBackToAuto()
    {
        string dir = NewTempDir();
        try
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, MuseAudioSelection.PrefsFileName), "{not valid json");
            MuseAudioSelection.ResetForTests();
            MuseAudioSelection.Load(dir);
            Assert.Null(MuseAudioSelection.PreferredSpeakerName);
            Assert.Null(MuseAudioSelection.PreferredMicName);
        }
        finally
        {
            MuseAudioSelection.ResetForTests();
            DeleteTempDir(dir);
        }
    }

    // -------------------------------------------------------------------------
    // 2. Appariement préférence -> périphérique (exact, insensible casse, inclusion)
    // -------------------------------------------------------------------------

    [Fact]
    public void FindDeviceIndex_ExactCaseInsensitive_ThenContains_ThenMissing()
    {
        var names = new List<string>
        {
            "Haut-parleurs (Realtek I2S)",
            "Bose SoundLink (Stereo)",
            "Microphone (Intel SST DMIC)",
        };

        Assert.Equal(1, MuseAudioSelection.FindDeviceIndex(names, "bose soundlink (stereo)"));
        Assert.Equal(2, MuseAudioSelection.FindDeviceIndex(names, "Intel SST"));
        Assert.Equal(-1, MuseAudioSelection.FindDeviceIndex(names, "Enceinte absente"));
        Assert.Equal(-1, MuseAudioSelection.FindDeviceIndex(names, null));
        Assert.Equal(-1, MuseAudioSelection.FindDeviceIndex(names, "   "));
    }

    [Fact]
    public void ResolveSpeaker_PreferredWins_MissingFallsBackToAutoStereo()
    {
        var names = new List<string>
        {
            "Haut-parleurs (Realtek I2S)",
            "Bose SoundLink (Stereo)",
            "Bose Hands-Free AG Audio",
        };
        try
        {
            MuseAudioSelection.ResetForTests();

            MuseAudioSelection.SetSpeaker("Haut-parleurs (Realtek I2S)");
            Assert.Equal(0, MuseAudioSelection.ResolveSpeakerDeviceNumber(null, names));

            MuseAudioSelection.SetSpeaker("Enceinte débranchée");
            Assert.Equal(1, MuseAudioSelection.ResolveSpeakerDeviceNumber(null, names));

            MuseAudioSelection.SetSpeaker(null);
            Assert.Equal(1, MuseAudioSelection.ResolveSpeakerDeviceNumber(null, names));
        }
        finally
        {
            MuseAudioSelection.ResetForTests();
        }
    }

    [Fact]
    public void ResolveMic_PreferredWins_MissingFallsBackToBuiltIn()
    {
        var names = new List<string>
        {
            "Microphone (Intel SST DMIC)",
            "Bose Hands-Free AG Audio",
        };
        try
        {
            MuseAudioSelection.ResetForTests();

            // Choix explicite (même HFP) > évitement auto du Hands-Free
            MuseAudioSelection.SetMic("Bose Hands-Free AG Audio");
            Assert.Equal(1, MuseAudioSelection.ResolveMicDeviceNumber(null, names));

            // Préférence absente (BT débranché) -> micro interne Intel SST
            MuseAudioSelection.SetMic("Micro débranché");
            Assert.Equal(0, MuseAudioSelection.ResolveMicDeviceNumber(null, names));

            MuseAudioSelection.SetMic(null);
            Assert.Equal(0, MuseAudioSelection.ResolveMicDeviceNumber(null, names));
        }
        finally
        {
            MuseAudioSelection.ResetForTests();
        }
    }

    // -------------------------------------------------------------------------
    // 3. Guide Muse : 1 ligne outil réglages, toujours ≤ 4096 octets + migration
    // -------------------------------------------------------------------------

    [Fact]
    public void Guide_ContainsSettingsLine_And_Fits4096Bytes()
    {
        Assert.Contains("ui.show_settings", MuseCredentialStore.DefaultGuideMarkdown);
        Assert.Contains("école et service de garde", MuseCredentialStore.DefaultGuideMarkdown);
        Assert.True(
            Encoding.UTF8.GetByteCount(MuseCredentialStore.DefaultGuideMarkdown) <= MuseCredentialStore.MaxGuideUtf8Bytes,
            $"DefaultGuideMarkdown exceeds {MuseCredentialStore.MaxGuideUtf8Bytes} UTF-8 bytes");
    }

    [Fact]
    public void GuideMigration_RewritesOldDefaultGuide_ButPreservesCustomGuide()
    {
        string dir = NewTempDir();
        try
        {
            var store = new MuseCredentialStore(dir);

            // Ancien guide géré par l'app (sans le panneau) -> remplacé par le guide courant
            File.WriteAllText(store.GuidePath, "# MuseTablet — Patate (fil `muse-tablet` uniquement)\n\nAncien contenu.", new UTF8Encoding(false));
            string loaded = store.EnsureAndLoadGuideMarkdown();
            Assert.Contains("ui.show_settings", loaded);
            Assert.Contains("ui.show_settings", File.ReadAllText(store.GuidePath));

            // Guide personnalisé -> préservé tel quel
            const string custom = "# Ma personnalité\nPatate custom.";
            File.WriteAllText(store.GuidePath, custom, new UTF8Encoding(false));
            Assert.Equal(custom, store.EnsureAndLoadGuideMarkdown());
        }
        finally
        {
            DeleteTempDir(dir);
        }
    }

    // -------------------------------------------------------------------------
    // 4. link.register + tool local ui.show_settings
    // -------------------------------------------------------------------------

    [Fact]
    public void RegisterMessage_ExposesSettingsCommand()
    {
        Dictionary<string, object?> msg = MuseLiveLink.BuildRegisterMessage("req-1", "node-1", "MuseTablet");
        var p = Assert.IsType<Dictionary<string, object?>>(msg["params"]);
        var cmds = Assert.IsType<Dictionary<string, object?>>(p["commands_v2"]);
        Assert.True(cmds.ContainsKey("ui.show_settings"));
    }

    [Fact]
    public async Task DeviceTools_ShowSettings_RaisesEventAndOk()
    {
        using var doc = JsonDocument.Parse("""{"tab":"routines"}""");
        var tools = new MuseDeviceTools();
        string? requestedTab = null;
        bool raised = false;
        tools.SettingsRequested += tab =>
        {
            raised = true;
            requestedTab = tab;
        };

        Dictionary<string, object?>? res = await tools.TryExecuteAsync("ui.show_settings", doc.RootElement, CancellationToken.None);

        Assert.NotNull(res);
        Assert.Equal(true, res["ok"]);
        Assert.True(raised);
        Assert.Equal("routines", requestedTab);
    }

    // -------------------------------------------------------------------------
    // 5. Panneau tactile : hit-test, scroll, rendu
    // -------------------------------------------------------------------------

    [Fact]
    public void Panel_HitTest_CloseItemsButtonsAndGaps()
    {
        using var panel = new MuseSettingsPanel();
        panel.SetDevicesForTests(
            new List<MuseAudioDeviceInfo>
            {
                new(0, "Haut-parleurs (Realtek I2S)", true),
                new(1, "Bose SoundLink (Stereo)", false),
            },
            new List<MuseAudioDeviceInfo>
            {
                new(0, "Microphone (Intel SST DMIC)", true),
                new(1, "Bose Hands-Free AG Audio", false),
            },
            H);

        SKRect close = MuseSettingsPanel.CloseRect();
        Assert.Equal(SettingsHitKind.Close, panel.HitTest(close.MidX, close.MidY, W, H).Kind);

        SKRect spk1 = panel.ItemRect(0, 1, W, H);
        SettingsHit spkHit = panel.HitTest(spk1.MidX, spk1.MidY, W, H);
        Assert.Equal(SettingsHitKind.Speaker, spkHit.Kind);
        Assert.Equal(1, spkHit.DeviceNumber);

        SKRect mic0 = panel.ItemRect(1, 0, W, H);
        SettingsHit micHit = panel.HitTest(mic0.MidX, mic0.MidY, W, H);
        Assert.Equal(SettingsHitKind.Mic, micHit.Kind);
        Assert.Equal(0, micHit.DeviceNumber);

        SKRect testBtn = MuseSettingsPanel.BonusButtonRect(W, H, 0);
        Assert.Equal(SettingsHitKind.TestSound, panel.HitTest(testBtn.MidX, testBtn.MidY, W, H).Kind);
        SKRect resetBtn = MuseSettingsPanel.BonusButtonRect(W, H, 1);
        Assert.Equal(SettingsHitKind.ResetAudio, panel.HitTest(resetBtn.MidX, resetBtn.MidY, W, H).Kind);
        SKRect reconnectBtn = MuseSettingsPanel.BonusButtonRect(W, H, 2);
        Assert.Equal(SettingsHitKind.Reconnect, panel.HitTest(reconnectBtn.MidX, reconnectBtn.MidY, W, H).Kind);
        SKRect sttBtn = MuseSettingsPanel.SttButtonRect(W, H);
        Assert.Equal(SettingsHitKind.SttToggle, panel.HitTest(sttBtn.MidX, sttBtn.MidY, W, H).Kind);

        // Zone entre deux boutons (gap) -> aucun clic
        float gapY = MuseSettingsPanel.ListY0 + MuseSettingsPanel.ItemHeight + 2f;
        Assert.Equal(SettingsHitKind.None, panel.HitTest(W * 0.25f, gapY, W, H).Kind);
    }

    [Fact]
    public void Panel_ScrollBy_MovesListAndClamps()
    {
        using var panel = new MuseSettingsPanel();
        var speakers = Enumerable.Range(0, 20)
            .Select(i => new MuseAudioDeviceInfo(i, $"Speaker {i}", i == 0))
            .ToList();
        panel.SetDevicesForTests(speakers, Array.Empty<MuseAudioDeviceInfo>(), H);

        float top0 = panel.ItemRect(0, 0, W, H).Top;
        Assert.Equal(MuseSettingsPanel.ListY0, top0);

        // Doigt vers le haut -> la liste remonte (premier item hors champ)
        panel.ScrollBy(0, -400f, H);
        Assert.True(panel.ItemRect(0, 0, W, H).Top < top0);
        SettingsHit hit = panel.HitTest(W * 0.25f, MuseSettingsPanel.ListY0 + 10f, W, H);
        Assert.Equal(SettingsHitKind.Speaker, hit.Kind);
        Assert.True(hit.DeviceNumber > 0);

        // Scroll excessif vers le bas -> replaqué à 0
        panel.ScrollBy(0, 100000f, H);
        Assert.Equal(MuseSettingsPanel.ListY0, panel.ItemRect(0, 0, W, H).Top);

        // Scroll excessif vers le haut -> clampé (dernier item visible en bas)
        panel.ScrollBy(0, -100000f, H);
        SKRect view = MuseSettingsPanel.ListViewport(W, H, 0);
        SettingsHit bottom = panel.HitTest(W * 0.25f, view.Bottom - 10f, W, H);
        Assert.Equal(SettingsHitKind.Speaker, bottom.Kind);
        Assert.Equal(19, bottom.DeviceNumber);
    }

    [Fact]
    public void DeviceChangeRefreshDue_DebouncesBursts()
    {
        DateTime now = new(2026, 12, 11, 12, 0, 0, DateTimeKind.Utc);
        Assert.True(MuseTabletForm.DeviceChangeRefreshDue(DateTime.MinValue, now));
        Assert.False(MuseTabletForm.DeviceChangeRefreshDue(now, now.AddMilliseconds(200)));
        Assert.True(MuseTabletForm.DeviceChangeRefreshDue(now, now.AddMilliseconds(500)));
    }

    [Fact]
    public void Panel_Draw_RendersWithoutThrowing()
    {
        using var panel = new MuseSettingsPanel();
        panel.SetDevicesForTests(
            new List<MuseAudioDeviceInfo> { new(0, "Haut-parleurs (Realtek I2S) avec un très très long nom pour tester l'ellipse", true) },
            new List<MuseAudioDeviceInfo>(),
            H);
        panel.ShowNotice("Bip !");
        using var surface = SKSurface.Create(new SKImageInfo(W, H));
        Assert.NotNull(surface);
        panel.Draw(surface.Canvas, W, H);
        using var snap = surface.Snapshot();
        Assert.Equal(W, snap.Width);
    }

    // -------------------------------------------------------------------------
    // 6. STT PC hybride : préférences, note phonétique, fallback rapide et historique 24 h
    // -------------------------------------------------------------------------

    [Fact]
    public async Task PcStt_PrefsPersistence_TranscriptNote_FallbackAndVoiceHistory24h()
    {
        string dir = NewTempDir();
        try
        {
            MuseAudioSelection.ResetForTests();
            MuseAudioSelection.Load(dir);
            Assert.True(MuseAudioSelection.PcSttEnabled);
            Assert.Equal(MuseAudioSelection.DefaultPcSttUrl, MuseAudioSelection.PcSttUrl);

            MuseAudioSelection.SetPcSttEnabled(false);
            MuseAudioSelection.SetPcSttUrl("ws://192.168.0.99:8766/stt");
            MuseAudioSelection.Load(dir);
            Assert.False(MuseAudioSelection.PcSttEnabled);
            Assert.Equal("ws://192.168.0.99:8766/stt", MuseAudioSelection.PcSttUrl);

            // CLI override wins without erasing saved URL
            MuseAudioSelection.Load(dir, cliSttUrlOverride: "ws://10.0.0.5:9000/stt");
            Assert.Equal("ws://10.0.0.5:9000/stt", MuseAudioSelection.PcSttUrl);

            // STT transcript message embeds phonetic-correction note + user text
            string msg = MuseLiveLink.BuildSttTranscriptMessage("[Note]", "On va dessiner des poissons");
            Assert.Contains("STT locale", msg);
            Assert.Contains("approximations phonétiques", msg);
            Assert.EndsWith("On va dessiner des poissons", msg);

            // Unreachable PC STT returns null quickly -> transparent fallback to Muse WAV
            MusePcSttSession? unreachable = await MusePcSttSession.TryConnectAsync(
                "ws://127.0.0.1:1/stt",
                isFollowUp: false,
                speechRmsThreshold: 320,
                noSpeechTimeoutSeconds: 8,
                connectTimeoutMs: 200);
            Assert.Null(unreachable);

            // 24h rolling WAV archive saves valid files and prunes entries older than 24h
            var history = new MuseVoiceHistoryStore(dir);
            byte[] wav = MuseVoiceNoteClient.BuildWavPcm16Mono(new byte[3200], 16000);
            DateTime now = new(2026, 12, 13, 20, 0, 0, DateTimeKind.Utc);
            string? oldFile = history.TrySaveVoiceNote(wav, 800, "muse-fallback", nowUtc: now.AddHours(-26));
            string? recentFile = history.TrySaveVoiceNote(wav, 1100, "muse-direct", nowUtc: now.AddHours(-1));
            Assert.NotNull(oldFile);
            Assert.NotNull(recentFile);

            history.PruneNow(now);
            Assert.False(File.Exists(oldFile!));
            Assert.True(File.Exists(recentFile!));
        }
        finally
        {
            MuseAudioSelection.ResetForTests();
            DeleteTempDir(dir);
        }
    }

    // -------------------------------------------------------------------------
    // 7. Routines proactives : persistance routines.json, fenêtre, lumière, tools
    // -------------------------------------------------------------------------

    [Fact]
    public async Task Routines_DefaultMorningBriefing_DarkGating_OnceAutoDisable_AndTools()
    {
        string dir = NewTempDir();
        try
        {
            var store = new MuseRoutineStore(dir);
            IReadOnlyList<MuseRoutine> initial = store.List();
            Assert.Single(initial);
            Assert.Contains(initial, r => r.Id == "briefing-matin" && r.Time == "07:15" && r.ExpiresAt == "08:00");
            Assert.True(File.Exists(store.FilePath));

            // Lundi 07:20 dans le noir -> bloqué par require_light=true
            DateTime monday720 = new(2026, 12, 14, 7, 20, 0);
            Assert.Null(store.FindNextDue(monday720, isAmbientDark: true));

            // Rattrapage complet jusqu'à expires_at (07:55 < 08:00 -> toujours dû, 08:00 -> expiré)
            DateTime monday755 = new(2026, 12, 14, 7, 55, 0);
            Assert.Null(store.FindNextDue(new DateTime(2026, 12, 14, 8, 0, 0), isAmbientDark: false));
            MuseRoutine? due = store.FindNextDue(monday755, isAmbientDark: false);
            Assert.NotNull(due);
            Assert.Equal("briefing-matin", due!.Id);

            // Une fois marqué exécuté -> plus de doublon le même jour
            store.MarkFired(due.Id, monday755);
            Assert.Null(store.FindNextDue(monday755.AddMinutes(2), isAmbientDark: false));

            // Samedi 07:20 -> hors jours de semaine
            DateTime saturday720 = new(2026, 12, 19, 7, 20, 0);
            Assert.Null(store.FindNextDue(saturday720, isAmbientDark: false));

            // Outils routine.set (once + expires_at) + routine.list + routine.delete
            var tools = new MuseDeviceTools(appsDirectory: Path.Combine(dir, "apps"), routineStore: store);
            using JsonDocument setDoc = JsonDocument.Parse("""{"id":"pyjama","time":"20h00","days":"once","expires_at":"21:00","prompt":"Dis bonne nuit !","require_light":false}""");
            var setRes = await tools.TryExecuteAsync("routine.set", setDoc.RootElement, CancellationToken.None);
            Assert.NotNull(setRes);
            Assert.Equal(true, setRes!["ok"]);
            Assert.Equal("21:00", store.List().First(r => r.Id == "pyjama").ExpiresAt);

            DateTime monday2005 = new(2026, 12, 14, 20, 5, 0);
            MuseRoutine? onceDue = store.FindNextDue(monday2005, isAmbientDark: true);
            Assert.NotNull(onceDue);
            Assert.Equal("pyjama", onceDue!.Id);
            store.MarkFired("pyjama", monday2005);
            Assert.False(store.List().First(r => r.Id == "pyjama").Enabled);

            using JsonDocument listDoc = JsonDocument.Parse("{}");
            var listRes = await tools.TryExecuteAsync("routine.list", listDoc.RootElement, CancellationToken.None);
            Assert.Equal(true, listRes!["ok"]);

            using JsonDocument delDoc = JsonDocument.Parse("""{"id":"pyjama"}""");
            var delRes = await tools.TryExecuteAsync("routine.delete", delDoc.RootElement, CancellationToken.None);
            Assert.Equal(true, delRes!["ok"]);
            Assert.Single(store.List());

            // link.register + guide.md exposent routine.set + expires_at sous 4096 octets
            Assert.Contains("routine.set", MuseCredentialStore.DefaultGuideMarkdown);
            Assert.True(Encoding.UTF8.GetByteCount(MuseCredentialStore.DefaultGuideMarkdown) <= MuseCredentialStore.MaxGuideUtf8Bytes);
            string regJson = JsonSerializer.Serialize(MuseLiveLink.BuildRegisterMessage("r1", "n1", "Patate"));
            Assert.Contains("\"routine.set\"", regJson);
            Assert.Contains("\"expires_at\"", regJson);
            Assert.Contains("\"routine.list\"", regJson);
            Assert.Contains("\"routine.delete\"", regJson);
        }
        finally
        {
            DeleteTempDir(dir);
        }
    }

    [Fact]
    public void Routines_PendingQueue_Expiration_Migration_AndAnimeVf()
    {
        string dir = NewTempDir();
        try
        {
            // 1. Ancien routines.json (uniquement briefing-matin sans expires_at) -> migration douce
            string legacyJson = """
            {
              "routines": [
                {
                  "id": "briefing-matin",
                  "label": "Briefing du matin",
                  "time": "08:30",
                  "days": ["mon", "tue", "wed", "thu", "fri"],
                  "window_minutes": 45,
                  "require_light": true,
                  "enabled": true,
                  "prompt": "Briefing !"
                }
              ]
            }
            """;
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, MuseRoutineStore.FileName), legacyJson, Encoding.UTF8);

            var store = new MuseRoutineStore(dir);
            IReadOnlyList<MuseRoutine> migrated = store.List();
            Assert.Single(migrated);
            MuseRoutine morning = migrated.First(r => r.Id == "briefing-matin");
            Assert.Equal("09:00", morning.ExpiresAt);
            Assert.Equal("schedule", morning.Trigger);
            Assert.Equal("immediate", morning.Delivery);

            // 2. Passé 09:00 -> briefing-matin n'est plus déclenchable même si window_minutes=45
            DateTime monday901 = new(2026, 12, 14, 9, 1, 0);
            Assert.Null(store.FindNextDue(monday901, isAmbientDark: false));

            // 3. Mise en attente à 08:35 (personne dans la pièce) -> valide jusqu'à 09:00, persiste au redémarrage
            DateTime monday835 = new(2026, 12, 14, 8, 35, 0);
            MusePendingRoutine? queued = store.SetPending(morning, monday835);
            Assert.NotNull(queued);
            Assert.Equal(new DateTime(2026, 12, 14, 9, 0, 0), queued!.ExpiresAtLocal);

            var reloaded = new MuseRoutineStore(dir);
            Assert.NotNull(reloaded.GetActivePending(new DateTime(2026, 12, 14, 8, 59, 0)));
            // Consommation sur réveil avant 09:00 -> délivre puis efface
            MusePendingRoutine? consumed = reloaded.ConsumePending(new DateTime(2026, 12, 14, 8, 50, 0));
            Assert.NotNull(consumed);
            Assert.Equal("briefing-matin", consumed!.RoutineId);
            Assert.Null(reloaded.GetActivePending(new DateTime(2026, 12, 14, 8, 51, 0)));

            // 4. Expiration automatique à 09:00
            reloaded.SetPending(morning, monday835);
            Assert.True(reloaded.ClearExpiredPending(new DateTime(2026, 12, 14, 9, 0, 0)));
            Assert.Null(reloaded.GetActivePending(new DateTime(2026, 12, 14, 9, 0, 1)));

            // 5. Routine événementielle tv_youtube + cooldown + déduplication eventKey
            MuseRoutine ytRoutine = reloaded.Upsert(
                id: "youtube-enfant",
                time: null,
                days: Array.Empty<string>(),
                prompt: "Si vidéo enfant, propose une alternative.",
                label: "Surveillance YouTube",
                trigger: "tv_youtube",
                delivery: "queue",
                cooldownMinutes: 30);
            Assert.True(ytRoutine.IsEventTrigger);
            Assert.True(ytRoutine.IsQueuedDelivery);
            Assert.True(reloaded.HasEnabledEventTrigger("tv_youtube"));
            DateTime t0 = new(2026, 12, 15, 17, 0, 0, DateTimeKind.Utc);
            Assert.Single(reloaded.FindDueEventRoutines("tv_youtube", "vid1", t0, t0.ToLocalTime(), isAmbientDark: false));
            reloaded.MarkEventFired("youtube-enfant", "vid1", t0);
            Assert.Empty(reloaded.FindDueEventRoutines("tv_youtube", "vid1", t0.AddHours(2), t0.AddHours(2).ToLocalTime(), isAmbientDark: false));
            Assert.Empty(reloaded.FindDueEventRoutines("tv_youtube", "vid2", t0.AddMinutes(10), t0.AddMinutes(10).ToLocalTime(), isAmbientDark: false));
            Assert.Single(reloaded.FindDueEventRoutines("tv_youtube", "vid2", t0.AddMinutes(31), t0.AddMinutes(31).ToLocalTime(), isAmbientDark: false));
        }
        finally
        {
            DeleteTempDir(dir);
        }
    }

    [Fact]
    public void WakeWord_AmbientPresence_StatsAndThreshold()
    {
        // Trame silencieuse vs voix
        byte[] quiet = new byte[2560];
        var (qRms, qMax) = MuseWakeWordListener.ComputePcm16Stats(quiet);
        Assert.Equal(0.0, qRms);
        Assert.Equal(0, qMax);

        byte[] loud = new byte[2560];
        for (int i = 0; i < 1280; i++)
        {
            short v = (short)(i % 2 == 0 ? 400 : -400);
            loud[i * 2] = (byte)(v & 0xFF);
            loud[i * 2 + 1] = (byte)((v >> 8) & 0xFF);
        }
        var (lRms, lMax) = MuseWakeWordListener.ComputePcm16Stats(loud);
        Assert.InRange(lRms, 399.0, 401.0);
        Assert.Equal(400, lMax);

        // Plancher réel de la Dell (~33,6 RMS) -> seuil autour de 70,6 : calme ignoré, voix détectée
        double thr = MuseWakeWordListener.ComputePresenceThreshold(33.65);
        Assert.InRange(thr, 65.0, 80.0);
        Assert.True(33.65 < thr);
        Assert.True(lRms > thr);
    }

    [Fact]
    public void CanvasRenderer_PendingOrangeAnnouncement_DrawsSurprisedOrangeFace()
    {
        using var renderer = new MuseCanvasRenderer
        {
            IsPaired = true,
            IsOnline = true,
            UseEveFace = true,
            CallState = MuseCallState.Idle,
            HasPendingAnnouncement = true,
            StatusText = "J'ai quelque chose à te dire !",
        };

        using var surface = SKSurface.Create(new SKImageInfo(640, 400));
        Assert.NotNull(surface);
        // Deux frames pour stabiliser la transition d'expression vers Shocked
        renderer.Draw(surface.Canvas, 640, 400, 1.0, 0.033);
        renderer.Draw(surface.Canvas, 640, 400, 1.5, 0.5);

        Assert.Equal(TabletApp.UI.RobotExpression.Shocked, renderer.CurrentExpression);

        using var snap = surface.Snapshot();
        using var bmp = SKBitmap.FromImage(snap);
        int orangePixels = 0;
        int cyanPixels = 0;
        for (int y = 60; y < 340; y += 2)
        {
            for (int x = 80; x < 560; x += 2)
            {
                SKColor c = bmp.GetPixel(x, y);
                if (c.Red > 180 && c.Green > 90 && c.Green < 200 && c.Blue < 70) orangePixels++;
                if (c.Blue > 180 && c.Green > 170 && c.Red < 160) cyanPixels++;
            }
        }
        Assert.True(orangePixels > 100, $"Expected vivid orange face pixels, got {orangePixels}");
        Assert.Equal(0, cyanPixels);
    }

    [Fact]
    public void Panel_RoutinesTab_HitTest_TwoTapDelete_PendingBanner_AndRender()
    {
        using var panel = new MuseSettingsPanel();
        MuseRoutine morning = MuseRoutineStore.CreateDefaultMorningBriefing();
        var tvEvent = new MuseRoutine
        {
            Id = "youtube-tv",
            Label = "Surveillance YouTube",
            Trigger = MuseRoutineStore.TriggerTvYouTube,
            Delivery = MuseRoutineStore.DeliveryQueue,
            Enabled = true,
            Prompt = "Si vidéo enfant, propose une alternative.",
        };
        var pending = new MusePendingRoutine
        {
            RoutineId = morning.Id,
            Label = morning.Label,
            Prompt = morning.Prompt,
            QueuedAtLocal = new DateTime(2026, 12, 14, 8, 30, 0),
            ExpiresAtLocal = new DateTime(2026, 12, 14, 9, 0, 0),
        };
        panel.SetRoutines(new[] { morning, tvEvent }, pending);

        // Onglets en haut à droite
        SKRect routTab = MuseSettingsPanel.TabRect(W, SettingsTab.Routines);
        Assert.Equal(SettingsHitKind.TabRoutines, panel.HitTest(routTab.MidX, routTab.MidY, W, H).Kind);
        panel.ActiveTab = SettingsTab.Routines;
        SKRect audioTab = MuseSettingsPanel.TabRect(W, SettingsTab.Audio);
        Assert.Equal(SettingsHitKind.TabAudio, panel.HitTest(audioTab.MidX, audioTab.MidY, W, H).Kind);

        // Bandeau orange en attente : Dire / Ignorer
        SKRect deliver = MuseSettingsPanel.PendingDeliverRect(W);
        SKRect dismiss = MuseSettingsPanel.PendingDismissRect(W);
        Assert.Equal(SettingsHitKind.PendingDeliver, panel.HitTest(deliver.MidX, deliver.MidY, W, H).Kind);
        Assert.Equal(SettingsHitKind.PendingDismiss, panel.HitTest(dismiss.MidX, dismiss.MidY, W, H).Kind);

        // Boutons de la 1re carte : ON/OFF, Tester, Supprimer
        SKRect card0 = panel.RoutineCardRect(0, W, H);
        SKRect toggle0 = MuseSettingsPanel.RoutineActionRect(card0, 0);
        SKRect test0 = MuseSettingsPanel.RoutineActionRect(card0, 1);
        SKRect del0 = MuseSettingsPanel.RoutineActionRect(card0, 2);

        SettingsHit hToggle = panel.HitTest(toggle0.MidX, toggle0.MidY, W, H);
        Assert.Equal(SettingsHitKind.RoutineToggle, hToggle.Kind);
        Assert.Equal("briefing-matin", hToggle.TargetId);

        SettingsHit hTest = panel.HitTest(test0.MidX, test0.MidY, W, H);
        Assert.Equal(SettingsHitKind.RoutineTest, hTest.Kind);
        Assert.Equal("briefing-matin", hTest.TargetId);

        SettingsHit hDel = panel.HitTest(del0.MidX, del0.MidY, W, H);
        Assert.Equal(SettingsHitKind.RoutineDelete, hDel.Kind);
        Assert.Equal("briefing-matin", hDel.TargetId);

        // Confirmation suppression en 2 taps
        Assert.False(panel.ConsumeOrArmDeleteConfirm("briefing-matin"));
        Assert.True(panel.ConsumeOrArmDeleteConfirm("briefing-matin"));

        // Formatage des jours en français
        Assert.Equal("Lun–Ven", MuseSettingsPanel.FormatDaysFrench(morning.Days));
        Assert.Equal("Mer, Sam, Dim", MuseSettingsPanel.FormatDaysFrench(new[] { "wed", "sat", "sun" }));
        Assert.Equal("Une fois", MuseSettingsPanel.FormatDaysFrench(new[] { "once" }));

        // Rendu Skia complet de l'onglet Routines sans erreur
        using var surface = SKSurface.Create(new SKImageInfo(W, H));
        Assert.NotNull(surface);
        panel.Draw(surface.Canvas, W, H);
        using var snap = surface.Snapshot();
        Assert.Equal(W, snap.Width);

        // BuildVoiceContextNote mentionne bien routine.list et ui.show_settings
        string dir = NewTempDir();
        try
        {
            var store = new MuseCredentialStore(dir);
            using var api = new MuseApiClient();
            var link = new MuseLiveLink(store, api, new MuseAvatarSync(store));
            string note = link.BuildVoiceContextNote();
            Assert.Contains("routine.list", note);
            Assert.Contains("ui.show_settings", note);
            Assert.Contains("conversation.stop(silent=true)", note);

            string wakeNote = link.BuildVoiceContextNote(verifyWakeWordInAudio: true);
            Assert.Contains("Vérification wake word", wakeNote);
            Assert.Contains("conversation.stop(silent=true)", wakeNote);
        }
        finally
        {
            DeleteTempDir(dir);
        }
    }

    [Fact]
    public async Task ConversationStop_SilentFlag_PassedThroughEventAndRegisterSchema()
    {
        var tools = new MuseDeviceTools();
        var received = new List<bool>();
        tools.StopConversationRequested += silent => received.Add(silent);

        using (var d1 = JsonDocument.Parse("{}"))
        {
            var r1 = await tools.TryExecuteAsync("conversation.stop", d1.RootElement, CancellationToken.None);
            Assert.Equal(true, r1!["ok"]);
        }
        using (var d2 = JsonDocument.Parse("""{"silent":true}"""))
        {
            var r2 = await tools.TryExecuteAsync("conversation.stop", d2.RootElement, CancellationToken.None);
            Assert.Equal(true, r2!["ok"]);
        }

        Assert.Equal(new[] { false, true }, received);
        string regJson = JsonSerializer.Serialize(MuseLiveLink.BuildRegisterMessage("r1", "n1", "Patate"));
        Assert.Contains("\"silent\"", regJson);
    }

    [Fact]
    public void SttSelection_Priority_CrossFallback_BudgetCap_AndPersistence()
    {
        string dir = NewTempDir();
        try
        {
            MuseAudioSelection.ResetForTests();
            MuseAudioSelection.Load(dir);

            // Défauts : Local actif, Meta inactif, budget 5 $/mois
            Assert.True(MuseAudioSelection.PcSttEnabled);
            Assert.False(MuseAudioSelection.MetaAsrEnabled);
            Assert.Equal(5.0, MuseAudioSelection.MetaAsrMonthlyBudgetUsd);
            Assert.Equal(new[] { SttProviderKind.Local }, MuseAudioSelection.GetOrderedSttProviders());
            Assert.Equal("PC Local → Muse WAV", MuseAudioSelection.DescribeFallbackChain());

            // Normalisation IP -> ws://.../stt
            Assert.Equal("ws://192.168.0.99:8766/stt", MuseAudioSelection.NormalizePcSttUrl("192.168.0.99"));
            Assert.Equal("ws://192.168.0.99:9000/stt", MuseAudioSelection.NormalizePcSttUrl("192.168.0.99:9000"));
            Assert.True(MuseAudioSelection.SetPcSttUrl("192.168.0.99"));
            Assert.Equal("192.168.0.99:8766", MuseAudioSelection.PcSttHostLabel);
            Assert.Equal("http://192.168.0.99:8766/health", MuseAudioSelection.PcSttHealthUrl);

            // Collage clé API Meta -> active Meta + fallback croisé Local -> Meta -> Muse WAV
            MuseAudioSelection.SetMetaAsrApiKey("meta_secret_key_9876", autoEnableIfPresent: true);
            Assert.EndsWith("9876", MuseAudioSelection.MaskApiKey(MuseAudioSelection.MetaAsrApiKey));
            Assert.DoesNotContain("secret", MuseAudioSelection.MaskApiKey(MuseAudioSelection.MetaAsrApiKey));
            Assert.Equal(new[] { SttProviderKind.Local, SttProviderKind.Meta }, MuseAudioSelection.GetOrderedSttProviders());
            Assert.Equal("PC Local → Meta Voice → Muse WAV", MuseAudioSelection.DescribeFallbackChain());

            // Bascule priorité vers Meta -> Meta -> Local -> Muse WAV
            MuseAudioSelection.SetSttPrimary(SttProviderKind.Meta);
            Assert.Equal(new[] { SttProviderKind.Meta, SttProviderKind.Local }, MuseAudioSelection.GetOrderedSttProviders());
            Assert.Equal("Meta Voice → PC Local → Muse WAV", MuseAudioSelection.DescribeFallbackChain());

            // Désactive Local -> Meta -> Muse WAV
            MuseAudioSelection.SetPcSttEnabled(false);
            Assert.Equal(new[] { SttProviderKind.Meta }, MuseAudioSelection.GetOrderedSttProviders());

            // Plafond budget mensuel : à 1 $/mois (20 000 s à 0,003 $/min), le budget coupe Meta automatiquement
            MuseAudioSelection.SetMetaAsrMonthlyBudgetUsd(1.0);
            DateTime dec = new(2026, 12, 14, 12, 0, 0);
            for (int i = 0; i < 170; i++) MuseAudioSelection.RecordMetaAsrUsage(120.0, dec); // 20 400 s = 340 min = 1,02 $
            Assert.Empty(MuseAudioSelection.GetOrderedSttProviders(dec));

            // Mois suivant (janvier) -> compteur remis à 0 automatiquement !
            DateTime jan = new(2027, 1, 2, 9, 0, 0);
            Assert.Equal(new[] { SttProviderKind.Meta }, MuseAudioSelection.GetOrderedSttProviders(jan));

            // Persistance sur disque
            MuseAudioSelection.Load(dir);
            Assert.Equal("192.168.0.99:8766", MuseAudioSelection.PcSttHostLabel);
            Assert.Equal(SttProviderKind.Meta, MuseAudioSelection.SttPrimary);
            Assert.Equal(1.0, MuseAudioSelection.MetaAsrMonthlyBudgetUsd);
            Assert.Equal("meta_secret_key_9876", MuseAudioSelection.MetaAsrApiKey);
        }
        finally
        {
            MuseAudioSelection.ResetForTests();
            DeleteTempDir(dir);
        }
    }

    [Fact]
    public void Panel_SttTab_HitTests_WakeMatcher_AndRender()
    {
        MuseAudioSelection.ResetForTests();
        MuseAudioSelection.SetMetaAsrApiKey("meta_test_1234", autoEnableIfPresent: true);

        using var panel = new MuseSettingsPanel();
        panel.SyncSttState();

        SKRect sttTab = MuseSettingsPanel.TabRect(W, SettingsTab.Stt);
        Assert.Equal(SettingsHitKind.TabStt, panel.HitTest(sttTab.MidX, sttTab.MidY, W, H).Kind);
        panel.ActiveTab = SettingsTab.Stt;

        Assert.Equal(SettingsHitKind.SttPrimaryLocal, panel.HitTest(MuseSettingsPanel.SttPrimaryRect(W, SttProviderKind.Local).MidX, MuseSettingsPanel.SttPrimaryRect(W, SttProviderKind.Local).MidY, W, H).Kind);
        Assert.Equal(SettingsHitKind.SttPrimaryMeta, panel.HitTest(MuseSettingsPanel.SttPrimaryRect(W, SttProviderKind.Meta).MidX, MuseSettingsPanel.SttPrimaryRect(W, SttProviderKind.Meta).MidY, W, H).Kind);
        Assert.Equal(SettingsHitKind.SttLocalToggle, panel.HitTest(MuseSettingsPanel.SttLocalToggleRect(W).MidX, MuseSettingsPanel.SttLocalToggleRect(W).MidY, W, H).Kind);
        Assert.Equal(SettingsHitKind.SttLocalPaste, panel.HitTest(MuseSettingsPanel.SttLocalPasteRect(W).MidX, MuseSettingsPanel.SttLocalPasteRect(W).MidY, W, H).Kind);
        Assert.Equal(SettingsHitKind.SttLocalTest, panel.HitTest(MuseSettingsPanel.SttLocalTestRect(W).MidX, MuseSettingsPanel.SttLocalTestRect(W).MidY, W, H).Kind);
        Assert.Equal(SettingsHitKind.SttMetaToggle, panel.HitTest(MuseSettingsPanel.SttMetaToggleRect(W).MidX, MuseSettingsPanel.SttMetaToggleRect(W).MidY, W, H).Kind);
        Assert.Equal(SettingsHitKind.SttMetaPaste, panel.HitTest(MuseSettingsPanel.SttMetaPasteRect(W).MidX, MuseSettingsPanel.SttMetaPasteRect(W).MidY, W, H).Kind);
        Assert.Equal(SettingsHitKind.SttMetaToggleReveal, panel.HitTest(MuseSettingsPanel.SttMetaRevealRect(W).MidX, MuseSettingsPanel.SttMetaRevealRect(W).MidY, W, H).Kind);
        Assert.Equal(SettingsHitKind.SttMetaBudgetDown, panel.HitTest(MuseSettingsPanel.SttMetaBudgetDownRect(W).MidX, MuseSettingsPanel.SttMetaBudgetDownRect(W).MidY, W, H).Kind);
        Assert.Equal(SettingsHitKind.SttMetaBudgetUp, panel.HitTest(MuseSettingsPanel.SttMetaBudgetUpRect(W).MidX, MuseSettingsPanel.SttMetaBudgetUpRect(W).MidY, W, H).Kind);
        Assert.Equal(SettingsHitKind.SttWakeCollect, panel.HitTest(MuseSettingsPanel.SttWakeCollectRect(W, H).MidX, MuseSettingsPanel.SttWakeCollectRect(W, H).MidY, W, H).Kind);

        // Rendu Skia portrait (800x1280) et paysage (1280x800) avec clé masquée puis en clair
        foreach (var (rw, rh) in new[] { (800, 1280), (1280, 800) })
        {
            using var surface = SKSurface.Create(new SKImageInfo(rw, rh));
            Assert.NotNull(surface);
            panel.RevealMetaApiKey = false;
            panel.Draw(surface.Canvas, rw, rh);
            panel.RevealMetaApiKey = true;
            panel.Draw(surface.Canvas, rw, rh);
        }

        // WakePhraseMatcher côté tablette
        Assert.True(MuseWakePhraseMatcher.MatchesPatate("Hey patate !"));
        Assert.True(MuseWakePhraseMatcher.MatchesPatate("et patate, quelle heure il est ?"));
        Assert.False(MuseWakePhraseMatcher.MatchesPatate("Merci Julie au revoir"));
        Assert.Equal("quelle heure il est ?", MuseWakePhraseMatcher.StripWakePrefix("Hey Patate, quelle heure il est ?"));
        MuseAudioSelection.ResetForTests();
    }

    [Fact]
    public void AdaptiveWakeGain_MetaHandshakeKeywords_AndVm502WakeDetection()
    {
        // 1. Gain adaptatif : silence (<150) -> 1.0x, voix forte (>=6000) -> 1.0x sans saturation, voix douce (2000) -> boost <=2.4x
        byte[] MakeConstFrame(short val)
        {
            byte[] b = new byte[256];
            for (int i = 0; i < 128; i++)
            {
                b[i * 2] = (byte)(val & 0xFF);
                b[i * 2 + 1] = (byte)((val >> 8) & 0xFF);
            }
            return b;
        }

        Assert.Equal(1.0f, MuseWakeWordListener.ApplyAdaptiveWakeGainInPlace(MakeConstFrame(40)));
        Assert.Equal(1.0f, MuseWakeWordListener.ApplyAdaptiveWakeGainInPlace(MakeConstFrame(17000)));
        byte[] quietVoice = MakeConstFrame(2000);
        float boost = MuseWakeWordListener.ApplyAdaptiveWakeGainInPlace(quietVoice);
        Assert.InRange(boost, 2.3f, 2.41f);
        short boostedSample = (short)(quietVoice[0] | (quietVoice[1] << 8));
        Assert.InRange(boostedSample, 4700, 4900);

        // 2. Handshake Meta Voice Transcribe contient languageBias=French + keywords Hey Patate
        string hsJson = Encoding.UTF8.GetString(MuseMetaAsrSession.BuildHandshakeBytes("fake-key"));
        Assert.Contains("\"French\"", hsJson);
        Assert.Contains("\"Hey Patate\"", hsJson);
        Assert.Contains("\"PCM_16KHZ\"", hsJson);

        // 3. Détection réveil VM sur 502 / 503 + gestion SUSPENDED (issue muse-gadget-sdk#701)
        Assert.True(MuseLiveLink.IsVmWakingError(new System.Net.WebSockets.WebSocketException("The server returned status code '502' when status code '101' was expected.")));
        Assert.True(MuseLiveLink.IsVmWakingError(new IOException("HTTP 503 Service Unavailable")));
        Assert.False(MuseLiveLink.IsVmWakingError(new InvalidOperationException("Session Muse expirée")));

        var (d1, s1) = MuseLiveLink.ComputeVmWakeRetry("STARTING", 1);
        Assert.Equal(3000, d1);
        Assert.Contains("Réveil", s1);

        var (d2, s2) = MuseLiveLink.ComputeVmWakeRetry("SUSPENDED", 2);
        Assert.Equal(15000, d2);
        Assert.Contains("app Muse", s2);

        var (d3, _) = MuseLiveLink.ComputeVmWakeRetry("RUNNING", 6);
        Assert.Equal(10000, d3);
    }

    [Fact]
    public void CaptionWrapText_HandlesNewlinesAndStripsControlChars()
    {
        using var font = new SKFont(SKTypeface.Default, 20f);
        List<string> lines = MuseCanvasRenderer.WrapText(
            "Salut !\r\n\nVoici la\tdeuxième ligne.\nEt une troisième.",
            font,
            maxWidth: 900f,
            maxLines: 3);

        Assert.Equal(3, lines.Count);
        Assert.Equal("Salut !", lines[0]);
        Assert.Equal("Voici la deuxième ligne.", lines[1]);
        Assert.Equal("Et une troisième.", lines[2]);
        foreach (string line in lines)
        {
            Assert.DoesNotContain('\n', line);
            Assert.DoesNotContain('\r', line);
            Assert.DoesNotContain('\t', line);
            Assert.All(line, c => Assert.False(char.IsControl(c)));
        }

        Assert.Equal("Bonjour monde", MuseCanvasRenderer.SanitizeSingleLine("  Bonjour\r\n\t monde \u0007 "));

        // Nettoyage Markdown (complet + partiel en cours de streaming) sans abîmer 2 * 3 ni hey_patate
        Assert.Equal("Voici un message en gras et en italique !",
            MuseCanvasRenderer.StripMarkdownForCaption("Voici **un message en gras** et *en italique* !"));
        Assert.Equal("Titre\n• Point 1 avec code et lien",
            MuseCanvasRenderer.StripMarkdownForCaption("### Titre\n- Point 1 avec `code` et [lien](https://example.com)"));
        Assert.Equal("Calcul : 2 * 3 = 6 (hey_patate)",
            MuseCanvasRenderer.StripMarkdownForCaption("Calcul : 2 * 3 = 6 (hey_patate)"));
        Assert.Equal("En cours de streaming gras",
            MuseCanvasRenderer.StripMarkdownForCaption("En cours de streaming **gras"));
    }

    [Fact]
    public async Task UrlSafetyFilter_WebToolsDiagnostics_AndWakePrefixGuards()
    {
        // 1. Filtre Child-Safe Option 1 (HTTPS + pas LAN/IP + blocklist + Cloudflare Family DoH + verrouillage domaine)
        var filter = new MuseUrlSafetyFilter(
            stateDirectory: null,
            dohBlockedCheckerOverride: (host, _) => Task.FromResult(host.Contains("cf-blocked", StringComparison.OrdinalIgnoreCase)));

        Assert.False((await filter.ValidateNavigationUrlAsync("http://poki.com")).Allowed);
        Assert.False((await filter.ValidateNavigationUrlAsync("https://192.168.0.42/admin")).Allowed);
        Assert.False((await filter.ValidateNavigationUrlAsync("https://localhost/test")).Allowed);
        Assert.False((await filter.ValidateNavigationUrlAsync("https://www.tiktok.com/@foo")).Allowed);
        Assert.False((await filter.ValidateNavigationUrlAsync("https://www.youtube.com/watch?v=dQw4w9WgXcQ")).Allowed);
        Assert.False((await filter.ValidateNavigationUrlAsync("https://youtu.be/abc123")).Allowed);
        Assert.False((await filter.ValidateNavigationUrlAsync("https://www.netflix.com/browse")).Allowed);
        Assert.False((await filter.ValidateNavigationUrlAsync("https://www.crunchyroll.com/")).Allowed);
        Assert.False((await filter.ValidateNavigationUrlAsync("https://www.disneyplus.com/")).Allowed);
        Assert.True(filter.IsSubresourceBlocked("https://www.youtube-nocookie.com/embed/abc123"));
        Assert.False((await filter.ValidateNavigationUrlAsync("https://cf-blocked-adult.example.org/")).Allowed);

        UrlSafetyVerdict okPoki = await filter.ValidateNavigationUrlAsync("https://poki.com/fr/g/angry-birds");
        Assert.True(okPoki.Allowed);
        Assert.Equal("poki.com", okPoki.Host);

        // Sous-ressources : CDN normaux autorisés, pubs/trackers bloqués
        Assert.False(filter.IsSubresourceBlocked("https://cdn.jsdelivr.net/npm/phaser/dist/phaser.min.js"));
        Assert.True(filter.IsSubresourceBlocked("https://pagead2.googlesyndication.com/pagead/js/adsbygoogle.js"));
        Assert.True(filter.IsSubresourceBlocked("https://securepubads.g.doubleclick.net/tag/js/gpt.js"));

        // Verrouillage au domaine de base (même site autorisé, sortie vers un autre site refusée)
        Assert.True(filter.IsAllowedInSiteNavigation("https://games.poki.com/play", "poki.com"));
        Assert.False(filter.IsAllowedInSiteNavigation("https://other-site.example.com/ad", "poki.com"));

        // Parseur réponse Cloudflare Family DoH
        Assert.True(MuseUrlSafetyFilter.ParseCloudflareFamilyResponseIsBlocked("""{"Status":0,"Answer":[{"data":"0.0.0.0"}]}"""));
        Assert.False(MuseUrlSafetyFilter.ParseCloudflareFamilyResponseIsBlocked("""{"Status":0,"Answer":[{"data":"104.21.10.5"}]}"""));

        // 2. Outils ui.open_url / ui.get_logs / ui.show_html avec diagnostics WebView2
        string dir = NewTempDir();
        try
        {
            var tools = new MuseDeviceTools(appsDirectory: Path.Combine(dir, "apps"), urlSafetyFilter: filter);
            MuseWebUrlRequest? openedUrl = null;
            tools.WebUrlRequested += r => openedUrl = r;
            var fakeDiag = new MuseWebDiagnostics(
                Open: true,
                Mode: "html",
                Title: "Test",
                Url: null,
                ErrorCount: 1,
                Logs: new List<MuseWebLogEntry> { new("08:00:00.000", "error", "ReferenceError: pig is not defined", "app.html:42:5") },
                BlockedUrls: new List<string> { "doubleclick.net" },
                DomSummary: new Dictionary<string, object?> { ["viewport"] = "1280x728", ["canvasCount"] = 1 });
            tools.WebInitialDiagnosticsWaiter = (_, _) => Task.FromResult<MuseWebDiagnostics?>(fakeDiag);
            tools.WebDiagnosticsProvider = (_, _) => Task.FromResult<MuseWebDiagnostics?>(fakeDiag);

            using (JsonDocument badDoc = JsonDocument.Parse("""{"url":"https://tiktok.com/abc"}"""))
            {
                var res = await tools.TryExecuteAsync("ui.open_url", badDoc.RootElement, CancellationToken.None);
                Assert.NotNull(res);
                Assert.Equal(false, res!["ok"]);
                Assert.Null(openedUrl);
            }
            using (JsonDocument okDoc = JsonDocument.Parse("""{"url":"https://poki.com/fr","title":"Poki"}"""))
            {
                var res = await tools.TryExecuteAsync("ui.open_url", okDoc.RootElement, CancellationToken.None);
                Assert.NotNull(res);
                Assert.Equal(true, res!["ok"]);
                Assert.Equal("https://poki.com/fr", openedUrl?.Url);
            }
            using (JsonDocument logsDoc = JsonDocument.Parse("""{"clear":false}"""))
            {
                var res = await tools.TryExecuteAsync("ui.get_logs", logsDoc.RootElement, CancellationToken.None);
                Assert.NotNull(res);
                Assert.Equal(true, res!["ok"]);
                var p = (Dictionary<string, object?>)res!["payload"]!;
                Assert.Equal(1, p["error_count"]);
            }
        }
        finally
        {
            DeleteTempDir(dir);
        }

        // 3. Garde partiel wake word ("hey" seul ne doit pas être rejeté avant "Patate")
        Assert.True(MuseWakePhraseMatcher.IsPotentialWakePrefix("hey"));
        Assert.True(MuseWakePhraseMatcher.IsPotentialWakePrefix("eh"));
        Assert.True(MuseWakePhraseMatcher.IsPotentialWakePrefix("Hey pa"));
        Assert.False(MuseWakePhraseMatcher.IsPotentialWakePrefix("merci julie"));

        // 4. Guide <= 4096 octets UTF-8
        Assert.True(Encoding.UTF8.GetByteCount(MuseCredentialStore.DefaultGuideMarkdown) <= MuseCredentialStore.MaxGuideUtf8Bytes);
    }

    [Fact]
    public async Task ImagePrinter_ResolutionGeometryCooldown_AndPrintTool()
    {
        // 1. Filtrage des imprimantes virtuelles + priorité EPSON ET-2980
        DateTime fakeNow = new(2026, 12, 15, 13, 0, 0, DateTimeKind.Utc);
        int executedCount = 0;
        bool lastColor = false;
        int lastCopies = 0;
        string? lastPrinter = null;

        var printer = new MuseImagePrinter(
            utcNow: () => fakeNow,
            installedPrintersProvider: () => new[]
            {
                "Microsoft Print to PDF",
                "OneNote for Windows 10",
                "Fax",
                "EPSON ET-2980 Series",
            },
            printExecutorOverride: (_, pName, color, copies, _) =>
            {
                executedCount++;
                lastPrinter = pName;
                lastColor = color;
                lastCopies = copies;
            });

        Assert.Equal("EPSON ET-2980 Series", printer.ResolvePrinterName());
        Assert.True(MuseImagePrinter.IsVirtualPrinter("Microsoft Print to PDF"));
        Assert.False(MuseImagePrinter.IsVirtualPrinter("EPSON ET-2980 Series"));

        // 2. Orientation auto & calcul de ratio Letter US
        Assert.False(MuseImagePrinter.ShouldUseLandscape(800, 1000));
        Assert.True(MuseImagePrinter.ShouldUseLandscape(1600, 900));
        var fit = MuseImagePrinter.ComputeFitRect(1000, 500, new System.Drawing.RectangleF(40, 40, 770, 1020));
        Assert.Equal(770f, fit.Width, 1);
        Assert.Equal(385f, fit.Height, 1);

        // 3. Génère un vrai mini PNG via SkiaSharp et teste l'outil printer.print_image
        byte[] pngBytes;
        using (var surf = SKSurface.Create(new SKImageInfo(64, 48)))
        {
            surf.Canvas.Clear(SKColors.DeepSkyBlue);
            using SKImage img = surf.Snapshot();
            using SKData data = img.Encode(SKEncodedImageFormat.Png, 90);
            pngBytes = data.ToArray();
        }

        string dir = NewTempDir();
        try
        {
            var tools = new MuseDeviceTools(appsDirectory: Path.Combine(dir, "apps"), imagePrinter: printer);

            // Sans image préalable -> erreur claire
            using (JsonDocument emptyDoc = JsonDocument.Parse("{}"))
            {
                var r0 = await tools.TryExecuteAsync("printer.print_image", emptyDoc.RootElement, CancellationToken.None);
                Assert.NotNull(r0);
                Assert.Equal(false, r0!["ok"]);
            }

            // Affiche une image -> mémorisée -> printer.print_image sans argument l'imprime en couleur Letter US (copies clampées à 3)
            using (JsonDocument showDoc = JsonDocument.Parse(JsonSerializer.Serialize(new
            {
                image_base64 = Convert.ToBase64String(pngBytes),
                caption = "Coloriage Pikachu",
            })))
            {
                var rShow = await tools.TryExecuteAsync("ui.show_image", showDoc.RootElement, CancellationToken.None);
                Assert.Equal(true, rShow!["ok"]);
            }

            using (JsonDocument printDoc = JsonDocument.Parse("""{"copies":9}"""))
            {
                var rPrint = await tools.TryExecuteAsync("printer.print_image", printDoc.RootElement, CancellationToken.None);
                Assert.NotNull(rPrint);
                Assert.Equal(true, rPrint!["ok"]);
                Assert.Equal(1, executedCount);
                Assert.Equal("EPSON ET-2980 Series", lastPrinter);
                Assert.True(lastColor);
                Assert.Equal(3, lastCopies); // clampé à MaxCopiesPerJob
            }

            // Cooldown anti-spam 8 s -> refuse une 2e impression immédiate, accepte après 10 s
            using (JsonDocument printAgain = JsonDocument.Parse("""{"color":false}"""))
            {
                var rBlocked = await tools.TryExecuteAsync("printer.print_image", printAgain.RootElement, CancellationToken.None);
                Assert.Equal(false, rBlocked!["ok"]);

                fakeNow = fakeNow.AddSeconds(10);
                var rOk2 = await tools.TryExecuteAsync("printer.print_image", printAgain.RootElement, CancellationToken.None);
                Assert.Equal(true, rOk2!["ok"]);
                Assert.Equal(2, executedCount);
                Assert.False(lastColor);
            }
        }
        finally
        {
            DeleteTempDir(dir);
        }

        // 4. Boutons tactiles Coloriage / Fermer / Imprimer ne se chevauchent pas + mode keep_open sans timer
        SKRect colorBtn = MuseCanvasRenderer.ColoringOverlayButtonRect(1280);
        SKRect closeBtn = MuseCanvasRenderer.CloseOverlayButtonRect(1280);
        SKRect printBtn = MuseCanvasRenderer.PrintOverlayButtonRect(1280);
        Assert.False(colorBtn.IntersectsWith(closeBtn));
        Assert.False(closeBtn.IntersectsWith(printBtn));
        Assert.False(colorBtn.IntersectsWith(printBtn));

        using (var renderer = new MuseCanvasRenderer())
        {
            Assert.True(renderer.SetOverlayImage(pngBytes, "Modèle dessin", TimeSpan.FromSeconds(1), durationSeconds: 0, keepOpen: true));
            Assert.True(renderer.HasOverlayImage);
            Assert.True(renderer.IsOverlayPinned);
            // Ne doit PAS expirer après 1 heure de dessin !
            using var surf = SKSurface.Create(new SKImageInfo(1280, 800));
            renderer.Draw(surf.Canvas, 1280, 800, timeSec: 3600.0, dtSec: 0.033);
            Assert.True(renderer.HasOverlayImage);
            renderer.ClearOverlayImage();
            Assert.False(renderer.HasOverlayImage);
        }

        Assert.Equal(("image/png", "image.png"), MuseLiveLink.DetectImageMimeAndName(pngBytes));
        Assert.True(Encoding.UTF8.GetByteCount(MuseCredentialStore.DefaultGuideMarkdown) <= MuseCredentialStore.MaxGuideUtf8Bytes);
    }

    [Fact]
    public async Task ChromecastClient_ProtobufMatching_AndCastTools()
    {
        // 1. Round-trip Protobuf CastMessage
        byte[] encoded = MuseChromecastClient.EncodeCastMessage("sender-0", "receiver-0", "urn:x-cast:com.google.cast.receiver", """{"type":"LAUNCH","appId":"CC1AD845"}""");
        var decoded = MuseChromecastClient.DecodeCastMessage(encoded);
        Assert.NotNull(decoded);
        Assert.Equal("sender-0", decoded!.SourceId);
        Assert.Equal("receiver-0", decoded.DestinationId);
        Assert.Equal("urn:x-cast:com.google.cast.receiver", decoded.Namespace);
        Assert.Contains("CC1AD845", decoded.PayloadUtf8);

        // 2. Extraction transportId depuis RECEIVER_STATUS
        const string statusJson = """{"type":"RECEIVER_STATUS","status":{"applications":[{"appId":"CC1AD845","transportId":"web-42","sessionId":"sess-1"}]}}""";
        Assert.True(MuseChromecastClient.TryExtractAppTransportId(statusJson, "CC1AD845", out string? tid));
        Assert.Equal("web-42", tid);

        // 3. Matching souple français (« Télé du haut » / « Télé du bas »)
        var tvs = new List<MuseCastDevice>
        {
            new("Télé du haut", "192.168.0.16", 8009),
            new("Télé du bas", "192.168.0.22", 8009),
            new("Grande Télé", "192.168.0.41", 8009),
        };
        Assert.Equal("192.168.0.16", MuseChromecastClient.ResolveDevice(tvs, "télé du haut")?.IpAddress);
        Assert.Equal("192.168.0.16", MuseChromecastClient.ResolveDevice(tvs, "en haut")?.IpAddress);
        Assert.Equal("192.168.0.22", MuseChromecastClient.ResolveDevice(tvs, "la télé du bas")?.IpAddress);
        Assert.Equal("192.168.0.22", MuseChromecastClient.ResolveDevice(tvs, "bas")?.IpAddress);
        Assert.Null(MuseChromecastClient.ResolveDevice(tvs, null)); // ambigu -> Muse demande laquelle

        // 3b. Un Google Cast Group audio (ex. "TV et Nest Hub", port 32077, ca=198692) ne doit JAMAIS écraser la TV (port 8009) sur la même IP
        Assert.True(MuseChromecastClient.IsAudioOnlyCastTarget("Google Cast Group", 32077, 198692));
        Assert.False(MuseChromecastClient.IsAudioOnlyCastTarget("Google TV Streamer", 8009, 464901));
        var merged = new System.Collections.Concurrent.ConcurrentDictionary<string, MuseCastDevice>(StringComparer.OrdinalIgnoreCase);
        MuseChromecastClient.MergeDiscoveredDevice(merged, new MuseCastDevice("Télé du haut", "192.168.0.16", 8009, "Google TV Streamer"));
        MuseChromecastClient.MergeDiscoveredDevice(merged, new MuseCastDevice("TV et Nest Hub", "192.168.0.16", 32077, "Google Cast Group"));
        MuseChromecastClient.MergeDiscoveredDevice(merged, new MuseCastDevice("Télé du haut", "192.168.0.16", 8009, null));
        Assert.Single(merged);
        Assert.Equal("Télé du haut", merged["192.168.0.16"].Name);
        Assert.Equal(8009, merged["192.168.0.16"].Port);
        Assert.Equal("Google TV Streamer", merged["192.168.0.16"].Model);

        // 3c. Balayage eureka du /24 local (TV sur Ethernet jamais contactée -> absente du cache ARP) :
        // toutes les IP du sous-réseau sauf celle de la tablette elle-même.
        var subnet = MuseChromecastClient.SubnetCandidates("192.168.0.52");
        Assert.Equal(253, subnet.Count);
        Assert.Contains("192.168.0.22", subnet);
        Assert.DoesNotContain("192.168.0.52", subnet);
        Assert.Empty(MuseChromecastClient.SubnetCandidates("127.0.0.1"));
        Assert.Empty(MuseChromecastClient.SubnetCandidates("pas-une-ip"));

        // 4. Outils cast.list_devices / cast.show_image / cast.stop
        string? castedTv = null;
        string? stoppedTv = null;
        using var cast = new MuseChromecastClient(
            discoverOverride: _ => Task.FromResult<IReadOnlyList<MuseCastDevice>>(tvs),
            castImageOverride: (dev, _, _, _, _) =>
            {
                castedTv = dev.Name;
                return Task.FromResult(new MuseCastResult(true, $"Image affichée sur {dev.Name}", dev.Name, dev.IpAddress));
            },
            stopCastOverride: (dev, _) =>
            {
                stoppedTv = dev.Name;
                return Task.FromResult(new MuseCastResult(true, $"Cast arrêté sur {dev.Name}", dev.Name, dev.IpAddress));
            });

        byte[] pngBytes;
        using (var surf = SKSurface.Create(new SKImageInfo(32, 32)))
        {
            surf.Canvas.Clear(SKColors.MediumPurple);
            using SKImage img = surf.Snapshot();
            using SKData data = img.Encode(SKEncodedImageFormat.Png, 90);
            pngBytes = data.ToArray();
        }

        string dir = NewTempDir();
        try
        {
            var tools = new MuseDeviceTools(appsDirectory: Path.Combine(dir, "apps"), chromecastClient: cast);

            using (JsonDocument listDoc = JsonDocument.Parse("{}"))
            {
                var rList = await tools.TryExecuteAsync("cast.list_devices", listDoc.RootElement, CancellationToken.None);
                Assert.Equal(true, rList!["ok"]);
                var payload = (Dictionary<string, object?>)rList["payload"]!;
                Assert.Equal(3, payload["count"]);
            }

            tools.RememberDisplayedImage(pngBytes, "Pikachu");
            using (JsonDocument castDoc = JsonDocument.Parse("""{"device":"Télé du haut"}"""))
            {
                var rCast = await tools.TryExecuteAsync("cast.show_image", castDoc.RootElement, CancellationToken.None);
                Assert.Equal(true, rCast!["ok"]);
                Assert.Equal("Télé du haut", castedTv);
            }

            using (JsonDocument stopDoc = JsonDocument.Parse("""{"device":"en bas"}"""))
            {
                var rStop = await tools.TryExecuteAsync("cast.stop", stopDoc.RootElement, CancellationToken.None);
                Assert.Equal(true, rStop!["ok"]);
                Assert.Equal("Télé du bas", stoppedTv);
            }
        }
        finally
        {
            DeleteTempDir(dir);
        }

        Assert.True(Encoding.UTF8.GetByteCount(MuseCredentialStore.DefaultGuideMarkdown) <= MuseCredentialStore.MaxGuideUtf8Bytes);
    }

    [Fact]
    public async Task AndroidTvAdb_InboxStore_EventRoutines_AndTvTools()
    {
        // 1. Validation stricte URLs streaming (anti-injection shell + whitelist Netflix/Crunchyroll uniquement)
        Assert.True(MuseAndroidTvAdbClient.TryValidateStreamingUrl("https://www.netflix.com/watch/81091393", "netflix", out _, out string p1, out string pkg1, out _));
        Assert.Equal("netflix", p1);
        Assert.Equal("com.netflix.ninja", pkg1);

        Assert.True(MuseAndroidTvAdbClient.TryValidateStreamingUrl("https://www.crunchyroll.com/fr/series/G4PH0WXVJ/spy-x-family", "crunchyroll", out _, out string p2, out string pkg2, out _));
        Assert.Equal("crunchyroll", p2);
        Assert.Equal("com.crunchyroll.crunchyroid", pkg2);

        Assert.False(MuseAndroidTvAdbClient.TryValidateStreamingUrl("https://www.youtube.com/watch?v=abc", null, out _, out _, out _, out _));
        Assert.False(MuseAndroidTvAdbClient.TryValidateStreamingUrl("https://www.netflix.com/title/81091393';reboot", "netflix", out _, out _, out _, out _));
        Assert.False(MuseAndroidTvAdbClient.TryValidateStreamingUrl("http://www.netflix.com/title/81091393", "netflix", out _, out _, out _, out _));

        // 2. Parsing réel dumpsys media_session (YouTube + virgules dans le titre)
        const string sampleDump = """
            topResumedActivity=ActivityRecord{8990459 u0 com.google.android.youtube.tv/com.google.android.apps.youtube.tv.activity.MainActivity t12037}
            ===MS===
            package=com.google.android.youtube.tv
                  active=true
                  state=PlaybackState {state=PLAYING(3), position=309, speed=1.0}
                  metadata: size=5, description=L'espion qui pétait, e-penser 2.0, null
            package=com.spotify.tv.android
                  active=true
                  state=PlaybackState {state=PAUSED(2), position=187234, speed=0.0}
                  metadata: size=24, description=O Come, All Ye Faithful, Pentatonix, null
            """;
        MuseTvNowPlaying np = MuseAndroidTvAdbClient.ParseNowPlaying("Télé du bas", "192.168.0.22", sampleDump);
        Assert.True(np.Reachable);
        Assert.True(np.IsYouTubePlaying);
        Assert.Equal("com.google.android.youtube.tv", np.ForegroundPackage);
        Assert.Equal("L'espion qui pétait", np.Title);
        Assert.Equal("e-penser 2.0", np.ChannelOrArtist);

        MuseAndroidTvAdbClient.ParseMediaDescription("O Come, All Ye Faithful, Pentatonix, null", out string? songTitle, out string? songArtist);
        Assert.Equal("O Come, All Ye Faithful", songTitle);
        Assert.Equal("Pentatonix", songArtist);

        // 3. Boîte à messages générique (inbox.add/list/consume) + outils tv.* + routine.set événementielle
        string dir = NewTempDir();
        try
        {
            var tvs = new List<MuseCastDevice>
            {
                new("Télé du bas", "192.168.0.22", 8009, "Google TV Streamer"),
                new("Télé du haut", "192.168.0.16", 8009, "Google TV Streamer"),
            };
            string? launchedCmd = null;
            using var cast = new MuseChromecastClient(discoverOverride: _ => Task.FromResult<IReadOnlyList<MuseCastDevice>>(tvs));
            var adb = new MuseAndroidTvAdbClient(dir, (ip, cmd, _) =>
            {
                if (cmd.Contains("am start"))
                {
                    launchedCmd = $"{ip}|{cmd}";
                    return Task.FromResult("Starting: Intent { act=android.intent.action.VIEW }");
                }
                return Task.FromResult(sampleDump);
            });
            var inbox = new MuseInboxStore(dir);
            int lastBadgeCount = -1;
            inbox.CountChanged += c => lastBadgeCount = c;

            var tools = new MuseDeviceTools(
                appsDirectory: Path.Combine(dir, "apps"),
                chromecastClient: cast,
                androidTvAdbClient: adb,
                inboxStore: inbox);

            using (JsonDocument addDoc = JsonDocument.Parse("""{"title":"Nouvel épisode VF","message":"L'épisode 9 des Carnets de l'apothicaire vient de sortir sur Crunchyroll !","expires_after_hours":24}"""))
            {
                var rAdd = await tools.TryExecuteAsync("inbox.add", addDoc.RootElement, CancellationToken.None);
                Assert.Equal(true, rAdd!["ok"]);
                Assert.Equal(1, lastBadgeCount);
            }
            // Déduplication sur ajout identique
            using (JsonDocument addDup = JsonDocument.Parse("""{"title":"Nouvel épisode VF","message":"L'épisode 9 des Carnets de l'apothicaire vient de sortir sur Crunchyroll !"}"""))
            {
                await tools.TryExecuteAsync("inbox.add", addDup.RootElement, CancellationToken.None);
                Assert.Equal(1, inbox.CountActive(DateTime.UtcNow));
            }
            using (JsonDocument listDoc = JsonDocument.Parse("{}"))
            {
                var rList = await tools.TryExecuteAsync("inbox.list", listDoc.RootElement, CancellationToken.None);
                Assert.Equal(true, rList!["ok"]);
            }
            using (JsonDocument consumeDoc = JsonDocument.Parse("{}"))
            {
                var rCons = await tools.TryExecuteAsync("inbox.consume", consumeDoc.RootElement, CancellationToken.None);
                Assert.Equal(true, rCons!["ok"]);
                Assert.Equal(0, lastBadgeCount);
            }

            // Routine générique trigger=tv_youtube + delivery=queue via routine.set
            using (JsonDocument rSetDoc = JsonDocument.Parse("""{"id":"yt-alternative","trigger":"tv_youtube","delivery":"queue","cooldown_minutes":45,"prompt":"Si vidéo enfant, mets une alternative VF en file."}"""))
            {
                var rSet = await tools.TryExecuteAsync("routine.set", rSetDoc.RootElement, CancellationToken.None);
                Assert.Equal(true, rSet!["ok"]);
                Assert.True(tools.Routines.HasEnabledEventTrigger("tv_youtube"));
            }

            using (JsonDocument launchDoc = JsonDocument.Parse("""{"device":"Télé du bas","url":"https://www.crunchyroll.com/series/G4PH0WXVJ/spy-x-family","title":"SPY x FAMILY"}"""))
            {
                var rLaunch = await tools.TryExecuteAsync("tv.launch_show", launchDoc.RootElement, CancellationToken.None);
                Assert.Equal(true, rLaunch!["ok"]);
                Assert.Contains("192.168.0.22|", launchedCmd);
                Assert.Contains("com.crunchyroll.crunchyroid", launchedCmd);
            }

            using (JsonDocument npDoc = JsonDocument.Parse("""{"device":"Télé du bas"}"""))
            {
                var rNp = await tools.TryExecuteAsync("tv.now_playing", npDoc.RootElement, CancellationToken.None);
                Assert.Equal(true, rNp!["ok"]);
            }
        }
        finally
        {
            DeleteTempDir(dir);
        }

        Assert.True(Encoding.UTF8.GetByteCount(MuseCredentialStore.DefaultGuideMarkdown) <= MuseCredentialStore.MaxGuideUtf8Bytes);

        // 4. Nettoyage VoiceRepeat : ne jamais épeler de base64, UUID, lien markdown ou chemin sandbox
        string cleaned = MuseLiveLink.SanitizeTextForVoiceRepeat(
            "Super, ton coloriage est lancé ! ![Nezuko](sandbox://workspace/imagine_media/media-generation-nezuko-coloriage-nouveau-0-02ef839c-fa53-46f3-a9bd-2e2329d2c8b9.png) data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJ");
        Assert.Equal("Super, ton coloriage est lancé !", cleaned);
        Assert.Equal("", MuseLiveLink.SanitizeTextForVoiceRepeat("02ef839c-fa53-46f3-a9bd-2e2329d2c8b9"));
    }

    [Fact]
    public async Task SpotifyClient_ReadOnlyScopes_StorySearch_Playlists_SettingsTab_AndTools()
    {
        // 1. Garantie lecture seule stricte (zéro scope playlist-modify-*)
        Assert.DoesNotContain("playlist-modify", MuseSpotifyClient.ReadOnlyScopes, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("streaming", MuseSpotifyClient.ReadOnlyScopes);
        Assert.Equal("spotify:playlist:0SotIeLMpGSAIMLwaUsszV",
            MuseSpotifyClient.NormalizeSpotifyUri("https://open.spotify.com/playlist/0SotIeLMpGSAIMLwaUsszV?si=abc123"));
        Assert.Equal("spotify:playlist:1Il3UJgGTrQMzwhce16LT8",
            MuseSpotifyClient.NormalizeSpotifyUri("https://open.spotify.com/playlist/1Il3UJgGTrQMzwhce16LT8"));
        Assert.True(MuseWebAppOverlay.IsTrustedSpotifyHost("http://127.0.0.1:8771/player?s=abc"));
        Assert.True(MuseWebAppOverlay.IsTrustedSpotifyHost("https://sdk.scdn.co/spotify-player.js"));
        Assert.False(MuseWebAppOverlay.IsTrustedSpotifyHost("https://www.youtube.com/watch?v=123"));

        // 2. Sélection d'histoire la plus pertinente (Passe-Partout)
        var storyCandidates = new List<MuseSpotifyItem>
        {
            new("spotify:episode:111", "Le petit dragon bleu", "Histoires du soir", "episode", Description: "Une aventure de dragon"),
            new("spotify:episode:222", "Les aventures de Passe-Partout et Cannelle", "Contes Québec", "episode", Description: "Histoire enfant de Passe-Partout"),
        };
        MuseSpotifyItem picked = MuseSpotifyClient.PickMostRelevantStory(storyCandidates, "Passe-Partout");
        Assert.Equal("spotify:episode:222", picked.Uri);

        // 3. Mock API Spotify : token refresh + recherche histoire + lecture playlist par défaut + chanson libre
        string? lastPlayBody = null;
        string? lastSearchUrl = null;
        var handler = new StubHttpHandler(req =>
        {
            string url = req.RequestUri!.AbsoluteUri;
            if (url.Contains("accounts.spotify.com/api/token"))
            {
                return StubHttpHandler.Json("""{"access_token":"tok-123","expires_in":3600}""");
            }
            if (url.Contains("/v1/playlists/"))
            {
                return StubHttpHandler.Json("""{"name":"Disney en français"}""");
            }
            if (url.Contains("/v1/search"))
            {
                lastSearchUrl = url;
                if (url.Contains("type=playlist"))
                {
                    return StubHttpHandler.Json("""
                    {
                      "playlists": {
                        "items": [
                          { "uri": "spotify:playlist:999abc", "name": "Histoires Disney VF", "owner": { "display_name": "Disney" } }
                        ]
                      }
                    }
                    """);
                }
                if (url.Contains("type=episode"))
                {
                    return StubHttpHandler.Json("""
                    {
                      "episodes": {
                        "items": [
                          { "uri": "spotify:episode:ep1", "name": "Le nuage rigolo", "description": "Histoire enfant", "show": { "name": "Histoires pour enfants" } },
                          { "uri": "spotify:episode:ep2", "name": "Histoire de Passe-Partout", "description": "Passe-Partout raconte une histoire enfant", "show": { "name": "Passe-Partout" } }
                        ]
                      }
                    }
                    """);
                }
                return StubHttpHandler.Json("""
                {
                  "tracks": {
                    "items": [
                      { "uri": "spotify:track:aya1", "name": "Djadja", "artists": [{ "name": "Aya Nakamura" }], "album": { "images": [] } }
                    ]
                  }
                }
                """);
            }
            if (url.Contains("/v1/me/player/play"))
            {
                lastPlayBody = req.Content?.ReadAsStringAsync().GetAwaiter().GetResult();
                return new HttpResponseMessage(System.Net.HttpStatusCode.NoContent);
            }
            if (url.Contains("/v1/me/player/shuffle") || url.Contains("/v1/me/player/pause"))
            {
                return new HttpResponseMessage(System.Net.HttpStatusCode.NoContent);
            }
            return StubHttpHandler.Json("{}");
        });

        string dir = NewTempDir();
        try
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "spotify.json"), """
            {
              "client_id": "testclientid1234567890",
              "refresh_token": "ref-xyz",
              "account_name": "Mathias"
            }
            """);

            using var sp = new MuseSpotifyClient(dir, handler, new Random(7));
            Assert.True(sp.IsConnected);
            Assert.Equal(2, sp.DefaultPlaylistUris.Count);
            Assert.Contains("spotify:playlist:0SotIeLMpGSAIMLwaUsszV", sp.DefaultPlaylistUris);
            Assert.Contains("spotify:playlist:1Il3UJgGTrQMzwhce16LT8", sp.DefaultPlaylistUris);
            sp.NotifyTabletPlayerReady("dev-tablet-1");

            var tools = new MuseDeviceTools(appsDirectory: Path.Combine(dir, "apps"), spotifyClient: sp, rng: new Random(7));
            bool? lastStoryTimerActive = null;
            tools.SpotifyStoryTimerChanged += active => lastStoryTimerActive = active;

            // Histoire avec sujet ("Passe-Partout") -> choisit ep2 et arme le minuteur 30 min
            using (JsonDocument doc = JsonDocument.Parse("""{"topic":"Passe-Partout"}"""))
            {
                var r = await tools.TryExecuteAsync("spotify.play_story", doc.RootElement, CancellationToken.None);
                Assert.Equal(true, r!["ok"]);
                Assert.Contains("histoire%20enfant%20Passe-Partout", lastSearchUrl, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("spotify:episode:ep2", lastPlayBody);
                Assert.Equal(true, lastStoryTimerActive);
                Assert.Equal(TimeSpan.FromMinutes(30), MuseTabletForm.StorySessionDuration);
            }

            // Histoire sans sujet -> cherche "histoire enfant" et choisit un épisode au hasard
            using (JsonDocument doc = JsonDocument.Parse("{}"))
            {
                var r = await tools.TryExecuteAsync("spotify.play_story", doc.RootElement, CancellationToken.None);
                Assert.Equal(true, r!["ok"]);
                Assert.Contains("histoire%20enfant", lastSearchUrl, StringComparison.OrdinalIgnoreCase);
            }

            // Musique sans query -> joue une des playlists par défaut de Mayssam et désactive le minuteur histoire
            using (JsonDocument doc = JsonDocument.Parse("{}"))
            {
                var r = await tools.TryExecuteAsync("spotify.play", doc.RootElement, CancellationToken.None);
                Assert.Equal(true, r!["ok"]);
                Assert.Contains("context_uri", lastPlayBody);
                Assert.Contains("spotify:playlist:", lastPlayBody);
                Assert.Equal(false, lastStoryTimerActive);
            }

            // Chanson précise hors playlist -> cherche dans tout Spotify
            using (JsonDocument doc = JsonDocument.Parse("""{"query":"Aya Nakamura Djadja"}"""))
            {
                var r = await tools.TryExecuteAsync("spotify.play", doc.RootElement, CancellationToken.None);
                Assert.Equal(true, r!["ok"]);
                Assert.Contains("spotify:track:aya1", lastPlayBody);
            }

            // Contrôle pause
            using (JsonDocument doc = JsonDocument.Parse("""{"action":"pause"}"""))
            {
                var r = await tools.TryExecuteAsync("spotify.control", doc.RootElement, CancellationToken.None);
                Assert.Equal(true, r!["ok"]);
            }

            // Outils favoris : ajout par URL (nom résolu via API), ajout par recherche, liste, suppression
            using (JsonDocument doc = JsonDocument.Parse("""{"url":"https://open.spotify.com/playlist/777xyz"}"""))
            {
                var r = await tools.TryExecuteAsync("spotify.add_favorite_playlist", doc.RootElement, CancellationToken.None);
                Assert.Equal(true, r!["ok"]);
                var p = (Dictionary<string, object?>)r["payload"]!;
                Assert.Equal("Disney en français", p["name"]);
            }
            using (JsonDocument doc = JsonDocument.Parse("""{"query":"Disney VF"}"""))
            {
                var r = await tools.TryExecuteAsync("spotify.add_favorite_playlist", doc.RootElement, CancellationToken.None);
                Assert.Equal(true, r!["ok"]);
            }
            using (JsonDocument doc = JsonDocument.Parse("{}"))
            {
                var r = await tools.TryExecuteAsync("spotify.list_favorite_playlists", doc.RootElement, CancellationToken.None);
                Assert.Equal(true, r!["ok"]);
                var p = (Dictionary<string, object?>)r["payload"]!;
                Assert.Equal(4, p["count"]);
            }
            using (JsonDocument doc = JsonDocument.Parse("""{"name":"Disney en français"}"""))
            {
                var r = await tools.TryExecuteAsync("spotify.remove_favorite_playlist", doc.RootElement, CancellationToken.None);
                Assert.Equal(true, r!["ok"]);
            }
            Assert.Equal(3, sp.GetFavoritePlaylists().Count);

            // 4. Onglet Paramètres Spotify (hit-test + liste favoris Jouer/Suppr. + rendu Skia sans erreur)
            using var panel = new MuseSettingsPanel();
            panel.SyncSpotifyState(sp);
            SKRect spTab = MuseSettingsPanel.TabRect(W, SettingsTab.Spotify);
            Assert.Equal(SettingsHitKind.TabSpotify, panel.HitTest(spTab.MidX, spTab.MidY, W, H).Kind);
            panel.ActiveTab = SettingsTab.Spotify;
            SKRect pasteBtn = MuseSettingsPanel.SpotifyClientPasteRect(W);
            Assert.Equal(SettingsHitKind.SpotifyPasteClientId, panel.HitTest(pasteBtn.MidX, pasteBtn.MidY, W, H).Kind);
            SKRect connBtn = MuseSettingsPanel.SpotifyConnectRect(W);
            Assert.Equal(SettingsHitKind.SpotifyConnect, panel.HitTest(connBtn.MidX, connBtn.MidY, W, H).Kind);
            SKRect firstRow = panel.SpotifyPlaylistRowRect(0, W, H);
            SKRect rowPlay = MuseSettingsPanel.SpotifyPlaylistPlayRect(firstRow);
            SKRect rowDel = MuseSettingsPanel.SpotifyPlaylistDeleteRect(firstRow);
            Assert.Equal(SettingsHitKind.SpotifyPlayFavorite, panel.HitTest(rowPlay.MidX, rowPlay.MidY, W, H).Kind);
            SettingsHit delHit = panel.HitTest(rowDel.MidX, rowDel.MidY, W, H);
            Assert.Equal(SettingsHitKind.SpotifyDeleteFavorite, delHit.Kind);
            Assert.False(panel.ConsumeOrArmDeleteConfirm("sp:" + delHit.TargetId));
            Assert.True(panel.ConsumeOrArmDeleteConfirm("sp:" + delHit.TargetId));

            using var surface = SKSurface.Create(new SKImageInfo(W, H));
            panel.Draw(surface.Canvas, W, H);
            using var snap = surface.Snapshot();
            Assert.Equal(W, snap.Width);
        }
        finally
        {
            DeleteTempDir(dir);
        }

        Assert.True(Encoding.UTF8.GetByteCount(MuseCredentialStore.DefaultGuideMarkdown) <= MuseCredentialStore.MaxGuideUtf8Bytes);
    }

    private sealed class StubHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(_responder(request));
        public static HttpResponseMessage Json(string body) => new(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
    }

    [Fact]
    public void SpotifyConversationDucking_AutoPause_AutoResume_AndEdgeCases()
    {
        var duck = new MuseSpotifyConversationDucking();

        // 1. Spotify en lecture -> réveil Hey Patate -> SDK confirme pause -> fin de discussion -> reprise auto (1 seule fois)
        duck.OnPlayerStateChanged(isPlaying: true);
        Assert.True(duck.BeginConversationPause(spotifyOpen: true));
        Assert.True(duck.ShouldResumeOnConversationEnd);
        duck.OnPlayerStateChanged(isPlaying: false); // callback SDK après notre pause()
        Assert.True(duck.ShouldResumeOnConversationEnd);
        Assert.True(duck.ConsumeResumeOnConversationEnd(spotifyOpen: true));
        Assert.False(duck.ShouldResumeOnConversationEnd);
        Assert.False(duck.ConsumeResumeOnConversationEnd(spotifyOpen: true));

        // 2. Spotify déjà en pause manuellement -> réveil -> fin de discussion -> reste en pause
        duck.OnPlayerStateChanged(isPlaying: false);
        Assert.False(duck.BeginConversationPause(spotifyOpen: true));
        Assert.False(duck.ConsumeResumeOnConversationEnd(spotifyOpen: true));

        // 3. Pendant la discussion, l'utilisateur demande explicitement pause -> NE reprend PAS
        duck.OnPlayerStateChanged(isPlaying: true);
        Assert.True(duck.BeginConversationPause(spotifyOpen: true));
        duck.OnSpotifyToolAction("pause");
        Assert.False(duck.ShouldResumeOnConversationEnd);
        Assert.False(duck.ConsumeResumeOnConversationEnd(spotifyOpen: true));

        // 4. Pendant la discussion, l'utilisateur change de musique/histoire -> pas de reprise redondante
        duck.OnPlayerStateChanged(isPlaying: true);
        Assert.True(duck.BeginConversationPause(spotifyOpen: true));
        duck.OnSpotifyToolAction("play_story");
        Assert.False(duck.ShouldResumeOnConversationEnd);
        Assert.True(duck.IsPlaying);

        // 5. Pendant la discussion, l'utilisateur ajuste uniquement le volume -> reprend bien à la fin
        Assert.True(duck.BeginConversationPause(spotifyOpen: true));
        duck.OnSpotifyToolAction("volume");
        Assert.True(duck.ShouldResumeOnConversationEnd);
        Assert.True(duck.ConsumeResumeOnConversationEnd(spotifyOpen: true));

        // 6. Pause automatique du minuteur 30 min histoire -> jamais de reprise auto sans "oui"
        duck.OnPlayerStateChanged(isPlaying: true);
        duck.OnStoryTimerAutoPause();
        Assert.False(duck.ShouldResumeOnConversationEnd);
        Assert.False(duck.ConsumeResumeOnConversationEnd(spotifyOpen: true));

        // 7. Fermeture du lecteur pendant la discussion -> pas de reprise
        duck.OnPlayerStateChanged(isPlaying: true);
        Assert.True(duck.BeginConversationPause(spotifyOpen: true));
        duck.OnPlayerClosed();
        Assert.False(duck.ConsumeResumeOnConversationEnd(spotifyOpen: false));

        // 8. HTML lecteur expose pause, resume (avec fallback Web API), spotify_state, SVG cover (jamais src=""), auto-play et persistance volume
        string html = MuseSpotifyClient.BuildPlayerHtml("sec123", "Tablette Patate", initialVolumePercent: 20);
        Assert.Contains("__patateSpotifyPause", html);
        Assert.Contains("__patateSpotifyResume", html);
        Assert.Contains("spotify_state", html);
        Assert.Contains("data:image/svg+xml", html);
        Assert.DoesNotContain("src=\"\"", html);
        Assert.Contains("getCurrentState()", html);
        Assert.Contains("/stories?s=", html);
        Assert.Contains("/playlist-tracks?s=", html);
        Assert.Contains("/volume?s=", html);
        Assert.Contains("curVol = 0.20", html);
        Assert.Contains("20 %", html);
        Assert.Contains("&offset=", html);
        Assert.Contains("loadMoreStories", html);
        Assert.Contains("loadMorePlaylistTracks", html);
        Assert.Contains("toggleFullscreen()", html);
        Assert.Contains("AUTO_FS_DELAY_MS = 30000", html);
        Assert.Contains("stage.classList.add('fading')", html);
        Assert.Contains("btnExitFs", html);
        int playControlsIdx = html.IndexOf("<div class=\"controls\">", StringComparison.Ordinal);
        int volControlsIdx = html.IndexOf("<div class=\"vol-controls\">", StringComparison.Ordinal);
        Assert.True(playControlsIdx >= 0 && volControlsIdx > playControlsIdx);
        Assert.Contains("changeVol(-0.08)", html);
        Assert.Contains("changeVol(0.08)", html);
        Assert.Contains("Histoires", html);
        Assert.Contains("spotify_story_started", html);
        Assert.Contains("aspect-ratio: 1 / 1", html);

        // 9. Allowlist OAuth embarquée (Spotify + callback loopback + SSO Google/Apple, bloque hors périmètre)
        Assert.True(MuseWebAppOverlay.IsTrustedSpotifyOAuthHost("https://accounts.spotify.com/authorize?client_id=abc"));
        Assert.True(MuseWebAppOverlay.IsTrustedSpotifyOAuthHost("http://127.0.0.1:8771/callback?code=123"));
        Assert.True(MuseWebAppOverlay.IsTrustedSpotifyOAuthHost("https://accounts.google.com/o/oauth2/auth"));
        Assert.False(MuseWebAppOverlay.IsTrustedSpotifyOAuthHost("https://www.youtube.com/watch?v=123"));

        // 10. Handoff de tâche asynchrone Muse -> supprime l'écoute de suivi (sauf si Muse pose une question !)
        Assert.True(MuseTabletForm.LooksLikeWorkingHandoff("D'accord, je regarde les activités à l'école aujourd'hui et je te reviens !"));
        Assert.True(MuseTabletForm.LooksLikeWorkingHandoff("Je m'en occupe tout de suite, un instant !"));
        Assert.True(MuseTabletForm.LooksLikeWorkingHandoff("Je te lance une histoire sur Spotify !"));
        Assert.False(MuseTabletForm.LooksLikeWorkingHandoff("Je regarde ça, tu préfères Passe-Partout ou Pat'Patrouille ?"));
        Assert.False(MuseTabletForm.LooksLikeWorkingHandoff("Il fait 12 degrés et grand soleil aujourd'hui."));
        Assert.Equal(TimeSpan.FromMinutes(10), MuseTabletForm.AppInactivityTimeout);
        Assert.Equal(TimeSpan.FromMinutes(30), MuseTabletForm.ExtendedInactivityTimeout);
        Assert.Equal(TimeSpan.FromMinutes(45), MuseCanvasRenderer.IdleTiredAfter);
        Assert.Equal(TimeSpan.FromMinutes(60), MuseCanvasRenderer.IdleSleepAfter);

        // 11. UnoTurnCompleted se déclenche quand Patate joue son tour (pas sur new_game où il demande qui commence)
        int unoTurnDoneCount = 0;
        var unoTools = new MuseDeviceTools(appsDirectory: Path.Combine(NewTempDir(), "apps"), rng: new Random(42));
        unoTools.UnoTurnCompleted += () => unoTurnDoneCount++;
        using (var d1 = JsonDocument.Parse("""{"players":2}"""))
            _ = unoTools.TryExecuteAsync("uno.new_game", d1.RootElement, CancellationToken.None).GetAwaiter().GetResult();
        Assert.Equal(0, unoTurnDoneCount);
        using (var d2 = JsonDocument.Parse("""{"top_card":"7 rouge"}"""))
            _ = unoTools.TryExecuteAsync("uno.play_turn", d2.RootElement, CancellationToken.None).GetAwaiter().GetResult();
        Assert.Equal(1, unoTurnDoneCount);
    }

    [Fact]
    public void SpotifyPlayback_SequentialStoryChapters_And_PlaylistShuffle()
    {
        // 1. Extraction des numéros de chapitre / partie / épisode
        Assert.Equal(1, MuseSpotifyClient.ExtractChapterOrderNumber("Le Petit Prince — Chapitre 1"));
        Assert.Equal(2, MuseSpotifyClient.ExtractChapterOrderNumber("Passe-Partout (Partie 2)"));
        Assert.Equal(3, MuseSpotifyClient.ExtractChapterOrderNumber("Épisode 3 : Le dragon"));
        Assert.Equal(4, MuseSpotifyClient.ExtractChapterOrderNumber("Conte magique (4/6)"));
        Assert.Null(MuseSpotifyClient.ExtractChapterOrderNumber("Histoire du soir sans numéro"));

        // 2. File chronologique d'un podcast découpé en chapitres (l'API Spotify renvoie du plus récent au plus ancien)
        var showEpisodesNewestFirst = new List<MuseSpotifyItem>
        {
            new("spotify:episode:ep3", "Le dragon - Chapitre 3", "Contes", "episode", ShowUri: "spotify:show:s1", ReleaseDate: "2026-01-03"),
            new("spotify:episode:ep2", "Le dragon - Chapitre 2", "Contes", "episode", ShowUri: "spotify:show:s1", ReleaseDate: "2026-01-02"),
            new("spotify:episode:ep1", "Le dragon - Chapitre 1", "Contes", "episode", ShowUri: "spotify:show:s1", ReleaseDate: "2026-01-01"),
        };
        List<string> fromCh1 = MuseSpotifyClient.BuildChronologicalStoryQueue("spotify:episode:ep1", showEpisodesNewestFirst);
        Assert.Equal(new[] { "spotify:episode:ep1", "spotify:episode:ep2", "spotify:episode:ep3" }, fromCh1);

        List<string> fromCh2 = MuseSpotifyClient.BuildChronologicalStoryQueue("spotify:episode:ep2", showEpisodesNewestFirst);
        Assert.Equal(new[] { "spotify:episode:ep2", "spotify:episode:ep3", "spotify:episode:ep1" }, fromCh2);

        // 3. Chapitres publiés le même jour : départage par numéro de chapitre croissant
        var sameDayChapters = new List<MuseSpotifyItem>
        {
            new("spotify:episode:b", "Aventure - Chapitre 2", "Contes", "episode", ReleaseDate: "2026-05-10"),
            new("spotify:episode:c", "Aventure - Chapitre 3", "Contes", "episode", ReleaseDate: "2026-05-10"),
            new("spotify:episode:a", "Aventure - Chapitre 1", "Contes", "episode", ReleaseDate: "2026-05-10"),
        };
        List<string> orderedSameDay = MuseSpotifyClient.BuildChronologicalStoryQueue("spotify:episode:a", sameDayChapters);
        Assert.Equal(new[] { "spotify:episode:a", "spotify:episode:b", "spotify:episode:c" }, orderedSameDay);

        // 4. Épisode absent de la page -> liste vide pour déclencher le fallback `context_uri + offset`
        Assert.Empty(MuseSpotifyClient.BuildChronologicalStoryQueue("spotify:episode:older99", showEpisodesNewestFirst));

        // 5. Lecteur HTML tactile : `/story-queue` pour enchaîner les chapitres + shuffle OFF histoires / ON playlists
        string html = MuseSpotifyClient.BuildPlayerHtml("sec123", "Patate (Tablette)", 25);
        Assert.Contains("/story-queue?s=", html, StringComparison.Ordinal);
        Assert.Contains("setSpotifyShuffle(tok, false)", html, StringComparison.Ordinal);
        Assert.Contains("setSpotifyShuffle(tok, true)", html, StringComparison.Ordinal);
    }

    [Fact]
    public void SpotifyLastPlayed_PersistsMusicAndStory_AndResumesSafely()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "musetablet-sp-last-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            using (var sp = new MuseSpotifyClient(tmpDir))
            {
                Assert.Null(sp.LastPlayed);
                Assert.Null(sp.LastMusic);
                Assert.Null(sp.LastStory);
                Assert.DoesNotContain("auto_resume=1", sp.GetPlayerPageUrl(autoResumeLast: false), StringComparison.Ordinal);
                Assert.Contains("auto_resume=1", sp.GetPlayerPageUrl(autoResumeLast: true), StringComparison.Ordinal);

                // 1. Mémorise une musique dans une playlist
                sp.RememberLastPlayed(
                    "spotify:track:1111111111111111111111",
                    title: "Libérée, Délivrée",
                    subtitle: "Anaïs Delva",
                    contextUri: "spotify:playlist:0SotIeLMpGSAIMLwaUsszV",
                    positionMs: 42_000,
                    durationMs: 220_000);

                // 2. Mémorise ensuite une histoire en cours (devient LastPlayed & LastStory sans écraser LastMusic)
                sp.RememberLastPlayed(
                    "spotify:episode:2222222222222222222222",
                    title: "Peppa Pig S02E03",
                    subtitle: "Paul à la crème",
                    showUri: "spotify:show:3333333333333333333333",
                    positionMs: 125_000,
                    durationMs: 300_000);

                // 3. Ping de position sans métadonnées -> conserve titre/show existants
                sp.RememberLastPlayed(
                    "spotify:episode:2222222222222222222222",
                    positionMs: 160_000);
            }

            // Rechargement à froid depuis spotify.json
            using var reloaded = new MuseSpotifyClient(tmpDir);
            Assert.NotNull(reloaded.LastMusic);
            Assert.Equal("spotify:track:1111111111111111111111", reloaded.LastMusic!.Uri);
            Assert.Equal("spotify:playlist:0SotIeLMpGSAIMLwaUsszV", reloaded.LastMusic.ContextUri);
            Assert.Equal(42_000, reloaded.LastMusic.GetResumePositionMs());

            Assert.NotNull(reloaded.LastStory);
            Assert.Equal("spotify:episode:2222222222222222222222", reloaded.LastStory!.Uri);
            Assert.Equal("Peppa Pig S02E03", reloaded.LastStory.Title);
            Assert.Equal("spotify:show:3333333333333333333333", reloaded.LastStory.ShowUri);
            Assert.Equal(160_000, reloaded.LastStory.GetResumePositionMs());

            Assert.NotNull(reloaded.LastPlayed);
            Assert.Equal("spotify:episode:2222222222222222222222", reloaded.LastPlayed!.Uri);

            // Près de la fin (<= 15 s) -> repart du début (0 ms)
            reloaded.RememberLastPlayed("spotify:episode:2222222222222222222222", positionMs: 292_000, durationMs: 300_000);
            Assert.Equal(0, reloaded.LastStory!.GetResumePositionMs());

            // HTML embarque l'état mémorisé, l'endpoint POST /last-played et le drapeau autoResume
            string html = MuseSpotifyClient.BuildPlayerHtml("sec", "Patate", 15, reloaded.LastPlayed, autoResumeLast: true);
            Assert.Contains("AUTO_RESUME_LAST = true", html, StringComparison.Ordinal);
            Assert.Contains("/last-played?s=", html, StringComparison.Ordinal);
            Assert.Contains("Peppa Pig S02E03", html, StringComparison.Ordinal);
            Assert.Contains("spotify:episode:2222222222222222222222", html, StringComparison.Ordinal);
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task CameraSpilloverJpegPadding_And_AgentTraceLog_WorkCleanly()
    {
        // 1. Padding JPEG COM standard : sort de la zone morte Muse (> 48 Ko) tout en restant 100 % décodable
        byte[] tinyRealJpeg;
        using (var bmp = new SKBitmap(64, 48))
        {
            using (var c = new SKCanvas(bmp)) c.Clear(new SKColor(245, 160, 195));
            using SKData data = bmp.Encode(SKEncodedImageFormat.Jpeg, 85);
            tinyRealJpeg = data.ToArray();
        }
        Assert.True(tinyRealJpeg.Length < MuseDeviceTools.MinMuseSpilloverJpegBytes);

        byte[] padded = MuseDeviceTools.EnsureMinimumJpegBytesForMuseSpillover(tinyRealJpeg);
        Assert.True(padded.Length >= MuseDeviceTools.MinMuseSpilloverJpegBytes);
        Assert.True(padded.Length <= MuseDeviceTools.MaxCameraJpegBytes);
        using (SKBitmap? decoded = SKBitmap.Decode(padded))
        {
            Assert.NotNull(decoded);
            Assert.Equal(64, decoded!.Width);
            Assert.Equal(48, decoded.Height);
        }

        // 1b. Plafonnement sous 150 Ko JPEG (limite 256 Ko base64 sur /api/gadget/control)
        Assert.Equal(150 * 1024, MuseDeviceTools.MaxCameraJpegBytes);
        using (var noisy = new SKBitmap(1280, 960))
        {
            var rng = new Random(123);
            var px = new byte[1280 * 960 * 4];
            rng.NextBytes(px);
            System.Runtime.InteropServices.Marshal.Copy(px, 0, noisy.GetPixels(), px.Length);
            byte[]? fitted = MuseDeviceTools.EncodeBitmapUnderBudget(noisy, MuseDeviceTools.MaxCameraJpegBytes);
            Assert.NotNull(fitted);
            Assert.True(fitted!.Length <= MuseDeviceTools.MaxCameraJpegBytes);
            Assert.True(fitted.Length >= 10_000);
        }

        // 2. Sanitization des blobs base64 dans muse-agent-trace.log
        string bigB64 = new string('A', 200);
        string sanitized = MuseLiveLink.SanitizeForAgentTrace("{\"data_base64\":\"" + bigB64 + "\",\"ok\":true}\nline2");
        Assert.Contains("<base64 redacted>", sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain(bigB64, sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain("\n", sanitized, StringComparison.Ordinal);

        // 3. Journalisation des événements agent (/chat/subscribe) hors delta.text_append dans muse-agent-trace.log
        string dir = NewTempDir();
        try
        {
            var store = new MuseCredentialStore(dir);
            await using var link = new MuseLiveLink(store, new MuseApiClient(), new MuseAvatarSync(store), sideChatSessionId: null);
            var buffers = new System.Collections.Concurrent.ConcurrentDictionary<string, System.Text.StringBuilder>(StringComparer.Ordinal);

            link.ProcessChatEventLine("""{"type":"event","event":"task.status","payload":{"task_id":"t1","status":"running","title":"Reprendre photo du dessin"}}""", buffers);
            link.ProcessChatEventLine("""{"type":"event","event":"subagent.step","payload":{"step":"decode_image","detail":"ok"}}""", buffers);
            link.ProcessChatEventLine("""{"type":"event","event":"delta.text_append","payload":{"message_id":"m1","text":"A"}}""", buffers);

            Assert.True(File.Exists(store.AgentTraceLogPath));
            string trace = File.ReadAllText(store.AgentTraceLogPath, System.Text.Encoding.UTF8);
            Assert.Contains("event=task.status", trace, StringComparison.Ordinal);
            Assert.Contains("Reprendre photo du dessin", trace, StringComparison.Ordinal);
            Assert.Contains("event=subagent.step", trace, StringComparison.Ordinal);
            Assert.DoesNotContain("delta.text_append", trace, StringComparison.Ordinal);

            // 4. Guide par défaut ≤ 4096 o UTF-8 et inclut la consigne d'amélioration IA photo + extraction dessin
            Assert.True(System.Text.Encoding.UTF8.GetByteCount(MuseCredentialStore.DefaultGuideMarkdown) <= MuseCredentialStore.MaxGuideUtf8Bytes);
            Assert.Contains("ombres nettoyées", MuseCredentialStore.DefaultGuideMarkdown, StringComparison.Ordinal);
        }
        finally
        {
            DeleteTempDir(dir);
        }
    }

    [Fact]
    public async Task ProgressiveDisclosure_DynamicVoiceContextNote_RoutesOnlyRelevantDomains_And_KeepsGuideCompact()
    {
        // 1. Le guide par défaut tient sous la vraie limite dure Muse/SDK pour device.guide
        //    (4096 o UTF-8, cf. muse-gadget-sdk linux/AGENTS.md) — index compact renvoyant aux schémas commands_v2.
        //    L'ancien seuil de 3000 o était un budget interne « compact », pas une limite Muse.
        int guideBytes = System.Text.Encoding.UTF8.GetByteCount(MuseCredentialStore.DefaultGuideMarkdown);
        Assert.True(guideBytes <= MuseCredentialStore.MaxGuideUtf8Bytes, $"DefaultGuideMarkdown is {guideBytes} B (> {MuseCredentialStore.MaxGuideUtf8Bytes} B SDK limit)");
        Assert.Contains("commands_v2", MuseCredentialStore.DefaultGuideMarkdown, StringComparison.Ordinal);

        // 2. Zéro faux positif sur des mots français courants (« petit poisson content sérieux animal »)
        Assert.Empty(MuseLiveLink.MatchDomainHints("Coucou Patate ! Je suis contente, j'ai un petit poisson sérieux comme animal !"));

        // 3. Routage ciblé par domaine (diacritiques tolérés)
        Assert.Contains(MuseLiveLink.MatchDomainHints("Mets-moi une histoire de Passe-Partout"), h => h.Contains("spotify.play_story"));
        Assert.DoesNotContain(MuseLiveLink.MatchDomainHints("Mets-moi une histoire de Passe-Partout"), h => h.Contains("camera.capture"));
        Assert.Contains(MuseLiveLink.MatchDomainHints("Prends une photo de mon dessin"), h => h.Contains("camera.capture"));
        Assert.Contains(MuseLiveLink.MatchDomainHints("Imprime en coloriage"), h => h.Contains("printer.print_image"));
        Assert.Contains(MuseLiveLink.MatchDomainHints("Mets Demon Slayer sur la télé du bas"), h => h.Contains("tv.now_playing"));
        Assert.Contains(MuseLiveLink.MatchDomainHints("Tourne la tête à gauche et fais un prout"), h => h.Contains("head.move") && h.Contains("sound.play"));

        string dir = NewTempDir();
        try
        {
            var store = new MuseCredentialStore(dir);
            var tools = new MuseDeviceTools(appsDirectory: Path.Combine(dir, "apps"));
            await using var link = new MuseLiveLink(store, new MuseApiClient(), new MuseAvatarSync(store), deviceTools: tools, sideChatSessionId: null);

            // 4. Tour conversationnel banal : contexte ultra-léger (aucun pavé de 25 outils)
            string casualNote = link.BuildVoiceContextNote(userTranscript: "Coucou Patate, comment ça va ?");
            Assert.True(casualNote.Length < 550, $"Casual voice note too long ({casualNote.Length} chars): {casualNote}");
            Assert.DoesNotContain("spotify.play_story", casualNote);
            Assert.DoesNotContain("camera.capture", casualNote);
            Assert.Contains("service de garde", casualNote);
            Assert.Contains("[SILENCE]", casualNote);

            // 5. Tour ciblé Spotify : injecte uniquement Spotify
            string storyNote = link.BuildVoiceContextNote(userTranscript: "Raconte une histoire");
            Assert.Contains("spotify.play_story", storyNote);
            Assert.DoesNotContain("camera.capture", storyNote);
            Assert.DoesNotContain("tv.now_playing", storyNote);

            // 6. État dynamique : boîte à messages non vide -> rappel inbox.consume
            tools.Inbox.Add("Nouvel épisode", "Sœurs de sort saison 2 est sorti !", expiresAfterHours: 24);
            string withInbox = link.BuildVoiceContextNote(userTranscript: "Coucou Patate");
            Assert.Contains("inbox.consume", withInbox);
        }
        finally
        {
            DeleteTempDir(dir);
        }
    }

    [Fact]
    public void HeadSettingsTab_ParseSaveAndHitTest()
    {
        Assert.True(MuseHeadController.TryParseHostAndPort("192.168.0.137", out string h1, out int p1));
        Assert.Equal("192.168.0.137", h1);
        Assert.Equal(9080, p1);

        Assert.True(MuseHeadController.TryParseHostAndPort("tcp://raspberrypi.local:9123/", out string h2, out int p2));
        Assert.Equal("raspberrypi.local", h2);
        Assert.Equal(9123, p2);

        Assert.False(MuseHeadController.TryParseHostAndPort("", out _, out _));
        Assert.False(MuseHeadController.TryParseHostAndPort("192.168.0.1:99999", out _, out _));
        Assert.False(MuseHeadController.TryParseHostAndPort("bad host", out _, out _));

        string dir = NewTempDir();
        try
        {
            string path = Path.Combine(dir, "motion.json");
            MuseHeadController.SaveMotionConfig("192.168.0.137", 9080, path);
            string json = File.ReadAllText(path);
            Assert.Contains("\"TargetHost\":\"192.168.0.137\"", json, StringComparison.Ordinal);
            Assert.Contains("\"Port\":9080", json, StringComparison.Ordinal);
        }
        finally
        {
            DeleteTempDir(dir);
        }

        const int W = 1024;
        const int H = 720;
        using var panel = new MuseSettingsPanel();
        SKRect headTab = MuseSettingsPanel.TabRect(W, SettingsTab.Head);
        Assert.Equal(SettingsHitKind.TabHead, panel.HitTest(headTab.MidX, headTab.MidY, W, H).Kind);
        panel.ActiveTab = SettingsTab.Head;
        Assert.Equal(SettingsHitKind.HeadEdit, panel.HitTest(MuseSettingsPanel.HeadEditRect(W).MidX, MuseSettingsPanel.HeadEditRect(W).MidY, W, H).Kind);
        Assert.Equal(SettingsHitKind.HeadPaste, panel.HitTest(MuseSettingsPanel.HeadPasteRect(W).MidX, MuseSettingsPanel.HeadPasteRect(W).MidY, W, H).Kind);
        Assert.Equal(SettingsHitKind.HeadTest, panel.HitTest(MuseSettingsPanel.HeadTestRect(W).MidX, MuseSettingsPanel.HeadTestRect(W).MidY, W, H).Kind);
        Assert.Equal(SettingsHitKind.HeadGoRest, panel.HitTest(MuseSettingsPanel.HeadActionButtonRect(W, 0).MidX, MuseSettingsPanel.HeadActionButtonRect(W, 0).MidY, W, H).Kind);
        Assert.Equal(SettingsHitKind.HeadGoSleep, panel.HitTest(MuseSettingsPanel.HeadActionButtonRect(W, 1).MidX, MuseSettingsPanel.HeadActionButtonRect(W, 1).MidY, W, H).Kind);
        Assert.Equal(SettingsHitKind.HeadRelax, panel.HitTest(MuseSettingsPanel.HeadActionButtonRect(W, 2).MidX, MuseSettingsPanel.HeadActionButtonRect(W, 2).MidY, W, H).Kind);

        using var surface = SKSurface.Create(new SKImageInfo(W, H));
        panel.Draw(surface.Canvas, W, H);
    }

    private static string NewTempDir() =>
        Path.Combine(Path.GetTempPath(), "musetablet-audio-" + Guid.NewGuid().ToString("N"));

    private static void DeleteTempDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        catch
        {
        }
    }
}
