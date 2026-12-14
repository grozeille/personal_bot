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
        using var doc = JsonDocument.Parse("{}");
        var tools = new MuseDeviceTools();
        bool raised = false;
        tools.SettingsRequested += () => raised = true;

        Dictionary<string, object?>? res = await tools.TryExecuteAsync("ui.show_settings", doc.RootElement, CancellationToken.None);

        Assert.NotNull(res);
        Assert.Equal(true, res["ok"]);
        Assert.True(raised);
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
            Assert.Equal("briefing-matin", initial[0].Id);
            Assert.Equal("08:30", initial[0].Time);
            Assert.True(File.Exists(store.FilePath));

            // Lundi 08:35 dans le noir -> bloqué par require_light=true
            DateTime monday835 = new(2026, 12, 14, 8, 35, 0);
            Assert.Null(store.FindNextDue(monday835, isAmbientDark: true));

            // Dès que la lumière s'allume dans la fenêtre (20 min) -> dû !
            MuseRoutine? due = store.FindNextDue(monday835, isAmbientDark: false);
            Assert.NotNull(due);
            Assert.Equal("briefing-matin", due!.Id);

            // Une fois marqué exécuté -> plus de doublon le même jour
            store.MarkFired(due.Id, monday835);
            Assert.Null(store.FindNextDue(monday835.AddMinutes(2), isAmbientDark: false));

            // Samedi 08:35 -> hors jours de semaine
            DateTime saturday835 = new(2026, 12, 19, 8, 35, 0);
            Assert.Null(store.FindNextDue(saturday835, isAmbientDark: false));

            // Outils routine.set (once) + routine.list + routine.delete
            var tools = new MuseDeviceTools(appsDirectory: Path.Combine(dir, "apps"), routineStore: store);
            using JsonDocument setDoc = JsonDocument.Parse("""{"id":"pyjama","time":"20h00","days":"once","prompt":"Dis bonne nuit !","require_light":false}""");
            var setRes = await tools.TryExecuteAsync("routine.set", setDoc.RootElement, CancellationToken.None);
            Assert.NotNull(setRes);
            Assert.Equal(true, setRes!["ok"]);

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

            // link.register + guide.md exposent routine.set sous 4096 octets
            Assert.Contains("routine.set", MuseCredentialStore.DefaultGuideMarkdown);
            Assert.True(Encoding.UTF8.GetByteCount(MuseCredentialStore.DefaultGuideMarkdown) <= MuseCredentialStore.MaxGuideUtf8Bytes);
            string regJson = JsonSerializer.Serialize(MuseLiveLink.BuildRegisterMessage("r1", "n1", "Patate"));
            Assert.Contains("\"routine.set\"", regJson);
            Assert.Contains("\"routine.list\"", regJson);
            Assert.Contains("\"routine.delete\"", regJson);
        }
        finally
        {
            DeleteTempDir(dir);
        }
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
