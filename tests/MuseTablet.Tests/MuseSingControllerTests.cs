using System.Text;
using System.Text.Json;
using MuseTablet.Muse;
using MuseTablet.UI;
using SkiaSharp;
using Xunit;

namespace MuseTablet.Tests;

public sealed class MuseSingControllerTests
{
    private const long FakeFreq = 1_000_000; // 1000 ticks/ms for deterministic clock tests

    private static (MuseSingController Controller, Action<double> AdvanceMs) CreateClockedController()
    {
        long ticks = 10_000;
        var ctrl = new MuseSingController(() => ticks, FakeFreq);
        void AdvanceMs(double ms) => ticks += (long)(ms * (FakeFreq / 1000.0));
        return (ctrl, AdvanceMs);
    }

    [Fact]
    public void RegisterMessage_And_Guide_ExposePatateSing_Within4096Bytes()
    {
        Dictionary<string, object?> msg = MuseLiveLink.BuildRegisterMessage("req-1", "node-1", "MuseTablet");
        var p = Assert.IsType<Dictionary<string, object?>>(msg["params"]);
        var cmds = Assert.IsType<Dictionary<string, object?>>(p["commands_v2"]);
        Assert.True(cmds.ContainsKey("patate.sing"));
        var singCmd = Assert.IsType<Dictionary<string, object?>>(cmds["patate.sing"]);
        Assert.Equal(45000, singCmd["timeout_ms"]);

        Assert.Contains("patate.sing", MuseCredentialStore.DefaultGuideMarkdown, StringComparison.Ordinal);
        int guideBytes = Encoding.UTF8.GetByteCount(MuseCredentialStore.DefaultGuideMarkdown);
        Assert.True(guideBytes <= MuseCredentialStore.MaxGuideUtf8Bytes,
            $"DefaultGuideMarkdown exceeds {MuseCredentialStore.MaxGuideUtf8Bytes} bytes ({guideBytes})");

        Assert.Contains(MuseLiveLink.MatchDomainHints("Patate, chante ta chanson !"),
            h => h.Contains("patate.sing", StringComparison.Ordinal));
        Assert.Contains(MuseLiveLink.MatchDomainHints("Chante-moi La Patate"),
            h => h.Contains("patate.sing", StringComparison.Ordinal));
    }

    [Fact]
    public void GuideMigration_UpdatesGuideMissingPatateSing()
    {
        string dir = Path.Combine(Path.GetTempPath(), "patate-sing-guide-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new MuseCredentialStore(dir);
            File.WriteAllText(
                store.GuidePath,
                "# MuseTablet — Patate (fil `muse-tablet` uniquement)\n" +
                "game.play_switch Postures de tête tête immobile ui.show_settings service de garde routine.set ombres nettoyées commands_v2",
                new UTF8Encoding(false));

            string loaded = store.EnsureAndLoadGuideMarkdown();
            Assert.Contains("patate.sing", loaded, StringComparison.Ordinal);
        }
        finally
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task DeviceTools_PatateSing_ReturnsClearErrorWhenSpotifyDisconnected()
    {
        string dir = Path.Combine(Path.GetTempPath(), "patate-sing-tool-" + Guid.NewGuid().ToString("N"));
        try
        {
            var tools = new MuseDeviceTools(appsDirectory: Path.Combine(dir, "apps"), spotifyClient: new MuseSpotifyClient(dir));
            using var doc = JsonDocument.Parse("""{"action":"start"}""");
            Dictionary<string, object?>? res = await tools.TryExecuteAsync("patate.sing", doc.RootElement, CancellationToken.None);
            Assert.NotNull(res);
            Assert.Equal(false, res!["ok"]);
            Assert.Contains("Spotify", res["error"]?.ToString() ?? "", StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SpotifyPlayerHtml_SupportsBackgroundModeAndClockPoll()
    {
        string dir = Path.Combine(Path.GetTempPath(), "patate-sing-html-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var sp = new MuseSpotifyClient(dir);
            string bgUrl = sp.GetPlayerPageUrl(autoResumeLast: false, singBackground: true);
            Assert.Contains("bg=1", bgUrl, StringComparison.Ordinal);

            string html = MuseSpotifyClient.BuildPlayerHtml("secret-1", "Patate (Tablette)", 30, initialBackgroundMode: true);
            Assert.Contains("let isBackgroundMode = true;", html, StringComparison.Ordinal);
            Assert.Contains("window.__patateSetBackgroundMode", html, StringComparison.Ordinal);
            Assert.Contains("window.__patateSetSingClockPoll", html, StringComparison.Ordinal);
            Assert.Contains("window.__patateSetSingFullVolume", html, StringComparison.Ordinal);
            Assert.Contains("window.__patateBeginWidevineWarmup", html, StringComparison.Ordinal);
            Assert.Contains("window.__patateOnWidevineReady", html, StringComparison.Ordinal);
            Assert.Contains("'spotify_widevine_warming'", html, StringComparison.Ordinal);
            Assert.Contains("'spotify_widevine_ready'", html, StringComparison.Ordinal);
            Assert.Contains("ensureCatalogLoaded", html, StringComparison.Ordinal);
            Assert.Contains("'spotify_clock'", html, StringComparison.Ordinal);
            Assert.Contains("loading: !!state.loading", html, StringComparison.Ordinal);
            Assert.Contains("sdk_timestamp_ms", html, StringComparison.Ordinal);
        }
        finally
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SingController_WaitsForRealBufferProgressionBeforePlaying()
    {
        var (ctrl, advanceMs) = CreateClockedController();
        int bufferStartCount = 0;
        int startedPos = -1;
        ctrl.BufferStarted += (pos, _) =>
        {
            bufferStartCount++;
            startedPos = pos;
        };

        ctrl.BeginBuffering();
        Assert.Equal(MuseSingState.Buffering, ctrl.State);
        Assert.True(ctrl.IsActive);
        Assert.False(ctrl.IsPlaying);

        // Stale previous track during initial buffering is ignored
        ctrl.UpdatePlaybackState("spotify:track:previous", playing: true, loading: false, positionMs: 50_000, durationMs: 180_000);
        Assert.Equal(MuseSingState.Buffering, ctrl.State);

        // Still loading or paused -> remains Buffering
        ctrl.UpdatePlaybackState(MuseSingController.TargetTrackUri, playing: true, loading: true, positionMs: 0, durationMs: 94_246);
        Assert.Equal(MuseSingState.Buffering, ctrl.State);
        ctrl.UpdatePlaybackState(MuseSingController.TargetTrackUri, playing: false, loading: false, positionMs: 0, durationMs: 94_246);
        Assert.Equal(MuseSingState.Buffering, ctrl.State);

        // First playing snapshot at 0 ms -> NOT started yet
        ctrl.UpdatePlaybackState(MuseSingController.TargetTrackUri, playing: true, loading: false, positionMs: 0, durationMs: 94_246);
        Assert.Equal(MuseSingState.Buffering, ctrl.State);
        Assert.Equal(0, bufferStartCount);

        // Stuck at 0 ms -> still NOT started
        advanceMs(400);
        ctrl.UpdatePlaybackState(MuseSingController.TargetTrackUri, playing: true, loading: false, positionMs: 0, durationMs: 94_246);
        Assert.Equal(MuseSingState.Buffering, ctrl.State);
        Assert.Equal(0, bufferStartCount);

        // Initial burst (< 500 ms) does NOT trigger Playing prematurely
        advanceMs(250);
        ctrl.UpdatePlaybackState(MuseSingController.TargetTrackUri, playing: true, loading: false, positionMs: 279, durationMs: 94_293);
        Assert.Equal(MuseSingState.Buffering, ctrl.State);
        Assert.Equal(0, bufferStartCount);

        // First real advance past initial burst (690 > 279 and >= 500) -> transitions to Playing and fires BufferStarted
        advanceMs(400);
        ctrl.UpdatePlaybackState(MuseSingController.TargetTrackUri, playing: true, loading: false, positionMs: 690, durationMs: 94_293);
        Assert.Equal(MuseSingState.Playing, ctrl.State);
        Assert.Equal(1, bufferStartCount);
        Assert.Equal(690, startedPos);

        // Local interpolation between polls
        advanceMs(150);
        Assert.InRange(ctrl.GetCurrentPositionMs(), 839.0, 841.0);

        // Small drift (<= 40 ms) keeps smooth interpolation
        ctrl.UpdatePlaybackState(MuseSingController.TargetTrackUri, playing: true, loading: false, positionMs: 860, durationMs: 94_293);
        advanceMs(10);
        Assert.InRange(ctrl.GetCurrentPositionMs(), 849.0, 851.0);

        // Large drift (> 40 ms) re-anchors immediately
        ctrl.UpdatePlaybackState(MuseSingController.TargetTrackUri, playing: true, loading: false, positionMs: 2_000, durationMs: 94_246);
        Assert.InRange(ctrl.GetCurrentPositionMs(), 1_999.0, 2_001.0);
    }

    [Fact]
    public void SingController_HandlesPauseResumeRebufferTrackChangeAndEnd()
    {
        var (ctrl, advanceMs) = CreateClockedController();
        int bufferStartCount = 0;
        bool ended = false;
        string? stopReason = null;
        ctrl.BufferStarted += (_, _) => bufferStartCount++;
        ctrl.Ended += () => ended = true;
        ctrl.Stopped += r => stopReason = r;

        // Start cleanly
        ctrl.BeginBuffering();
        ctrl.UpdatePlaybackState(MuseSingController.TargetTrackUri, playing: true, loading: false, positionMs: 0, durationMs: 94_293);
        ctrl.UpdatePlaybackState(MuseSingController.TargetTrackUri, playing: true, loading: false, positionMs: 650, durationMs: 94_293);
        Assert.Equal(MuseSingState.Playing, ctrl.State);
        Assert.Equal(1, bufferStartCount);

        // Pause freezes clock
        ctrl.UpdatePlaybackState(MuseSingController.TargetTrackUri, playing: false, loading: false, positionMs: 5_000, durationMs: 94_246);
        Assert.Equal(MuseSingState.Paused, ctrl.State);
        advanceMs(2_000);
        Assert.Equal(5_000.0, ctrl.GetCurrentPositionMs());

        // Resume waits for forward motion and does NOT re-fire BufferStarted
        ctrl.UpdatePlaybackState(MuseSingController.TargetTrackUri, playing: true, loading: false, positionMs: 5_000, durationMs: 94_246);
        Assert.Equal(MuseSingState.Paused, ctrl.State);
        ctrl.UpdatePlaybackState(MuseSingController.TargetTrackUri, playing: true, loading: false, positionMs: 5_400, durationMs: 94_246);
        Assert.Equal(MuseSingState.Playing, ctrl.State);
        Assert.Equal(1, bufferStartCount);

        // Rebuffering freezes clock
        advanceMs(200);
        ctrl.UpdatePlaybackState(MuseSingController.TargetTrackUri, playing: true, loading: true, positionMs: 5_600, durationMs: 94_246);
        Assert.Equal(MuseSingState.Buffering, ctrl.State);
        double frozen = ctrl.GetCurrentPositionMs();
        advanceMs(1_000);
        Assert.Equal(frozen, ctrl.GetCurrentPositionMs());

        // Natural end near duration
        ctrl.UpdatePlaybackState(MuseSingController.TargetTrackUri, playing: true, loading: false, positionMs: 94_000, durationMs: 94_246);
        Assert.True(ended);
        Assert.Equal(MuseSingState.Idle, ctrl.State);

        // Track change stops session
        ctrl.BeginBuffering();
        ctrl.UpdatePlaybackState(MuseSingController.TargetTrackUri, playing: true, loading: false, positionMs: 0, durationMs: 94_293);
        ctrl.UpdatePlaybackState(MuseSingController.TargetTrackUri, playing: true, loading: false, positionMs: 600, durationMs: 94_293);
        ctrl.UpdatePlaybackState("spotify:track:other", playing: true, loading: false, positionMs: 100, durationMs: 120_000);
        Assert.Equal("track_changed", stopReason);
        Assert.Equal(MuseSingState.Idle, ctrl.State);
    }

    [Fact]
    public void SingController_TimesOutIfBufferNeverAdvances()
    {
        var (ctrl, advanceMs) = CreateClockedController();
        string? stopReason = null;
        ctrl.Stopped += r => stopReason = r;

        ctrl.BeginBuffering();
        advanceMs(54_000);
        Assert.False(ctrl.CheckBufferingTimeout());
        Assert.Equal(MuseSingState.Buffering, ctrl.State);

        advanceMs(2_000);
        Assert.True(ctrl.CheckBufferingTimeout());
        Assert.Equal(MuseSingState.Idle, ctrl.State);
        Assert.Equal("buffer_timeout", stopReason);
    }

    [Fact]
    public void SingController_WidevineGate_HoldsUntilLicenseReadyAndPostSeekProgression()
    {
        var (ctrl, advanceMs) = CreateClockedController();
        int startedCount = 0;
        int startedPos = -1;
        ctrl.BufferStarted += (pos, _) =>
        {
            startedCount++;
            startedPos = pos;
        };

        ctrl.BeginBuffering(waitForWidevine: true);
        Assert.Equal(MuseSingState.Buffering, ctrl.State);
        Assert.True(ctrl.IsWaitingForWidevine);

        // During silent Widevine warmup, Spotify plays unencrypted intro 0..10s then stalls -> MUST stay Buffering
        ctrl.UpdatePlaybackState(MuseSingController.TargetTrackUri, playing: true, loading: false, positionMs: 0, durationMs: 94_293);
        advanceMs(1_500);
        ctrl.UpdatePlaybackState(MuseSingController.TargetTrackUri, playing: true, loading: false, positionMs: 1_500, durationMs: 94_293);
        advanceMs(8_500);
        ctrl.UpdatePlaybackState(MuseSingController.TargetTrackUri, playing: true, loading: false, positionMs: 10_003, durationMs: 94_293);
        Assert.Equal(MuseSingState.Buffering, ctrl.State);
        Assert.Equal(0, startedCount);

        // License finishes -> seek(0) pending -> MUST ignore stale pre-seek 23s position
        ctrl.NotifyWidevineReady(expectSeekToStart: true);
        Assert.False(ctrl.IsWaitingForWidevine);
        Assert.Equal(MuseSingState.Buffering, ctrl.State);
        ctrl.UpdatePlaybackState(MuseSingController.TargetTrackUri, playing: true, loading: false, positionMs: 23_375, durationMs: 94_293);
        advanceMs(400);
        ctrl.UpdatePlaybackState(MuseSingController.TargetTrackUri, playing: true, loading: false, positionMs: 23_775, durationMs: 94_293);
        Assert.Equal(MuseSingState.Buffering, ctrl.State);
        Assert.Equal(0, startedCount);

        // Post-seek progression from 0 -> cleanly starts Playing
        ctrl.UpdatePlaybackState(MuseSingController.TargetTrackUri, playing: true, loading: false, positionMs: 0, durationMs: 94_293);
        Assert.Equal(MuseSingState.Buffering, ctrl.State);
        advanceMs(650);
        ctrl.UpdatePlaybackState(MuseSingController.TargetTrackUri, playing: true, loading: false, positionMs: 650, durationMs: 94_293);
        Assert.Equal(MuseSingState.Playing, ctrl.State);
        Assert.Equal(1, startedCount);
        Assert.Equal(650, startedPos);
    }

    [Fact]
    public void WebAppOverlay_DetectsSpotifyWidevineLicenseEndpoints()
    {
        Assert.True(MuseWebAppOverlay.IsSpotifyLicenseUrlRequest(
            "GET",
            "https://gew4-spclient.spotify.com/melody/v1/license_url?keysystem=com.widevine.alpha&mediatype=audio",
            200));
        Assert.False(MuseWebAppOverlay.IsSpotifyLicenseUrlRequest(
            "POST",
            "https://gew4-spclient.spotify.com/melody/v1/license_url?keysystem=com.widevine.alpha",
            200));
        Assert.False(MuseWebAppOverlay.IsSpotifyLicenseUrlRequest(
            "GET",
            "https://gew4-spclient.spotify.com/melody/v1/license_url?keysystem=com.widevine.alpha",
            401));

        Assert.True(MuseWebAppOverlay.IsSpotifyWidevineLicenseSuccess(
            "POST",
            "https://api.spotify.com/v1/widevine-license/v1/audio/license",
            200));
        Assert.False(MuseWebAppOverlay.IsSpotifyWidevineLicenseSuccess(
            "OPTIONS",
            "https://api.spotify.com/v1/widevine-license/v1/audio/license",
            200));
        Assert.False(MuseWebAppOverlay.IsSpotifyWidevineLicenseSuccess(
            "POST",
            "https://api.spotify.com/v1/widevine-license/v1/audio/license",
            403));
    }

    [Fact]
    public void LyricsStore_ParsesLrcTimestampsOffsetsAndSyllables()
    {
        const string sampleLrc = """
            [ti:Chanson Test]
            [offset:200]
            [00:08.00] Bonjour les amis du robot
            [00:11.50] La la la, la la la
            [00:14.00] On danse tous ensemble !
            """;

        IReadOnlyList<MuseLyricLine> lines = MuseLyricsStore.ParseLrc(sampleLrc, durationMs: 20_000);
        Assert.Equal(3, lines.Count);
        Assert.InRange(lines[0].StartMs, 7_799, 7_801);
        Assert.False(lines[0].IsChantChorus);
        Assert.NotEmpty(lines[0].Syllables);

        Assert.InRange(lines[1].StartMs, 11_299, 11_301);
        Assert.True(lines[1].IsChantChorus);
        Assert.Equal(6, lines[1].Syllables.Count);

        Assert.InRange(lines[2].StartMs, 13_799, 13_801);
        Assert.True(lines[2].EndMs > lines[2].StartMs);
    }

    [Fact]
    public void LyricsStore_EstimateFrenchSyllableCount_HandlesSilentEAndDiphthongs()
    {
        Assert.Equal(2, MuseLyricsStore.EstimateFrenchSyllableCount("patate"));
        Assert.Equal(2, MuseLyricsStore.EstimateFrenchSyllableCount("paroles"));
        Assert.Equal(1, MuseLyricsStore.EstimateFrenchSyllableCount("eau"));
        Assert.Equal(1, MuseLyricsStore.EstimateFrenchSyllableCount("toi"));
        Assert.Equal(2, MuseLyricsStore.EstimateFrenchSyllableCount("robot"));
        Assert.Equal(2, MuseLyricsStore.EstimateFrenchSyllableCount("maison"));
    }

    [Fact]
    public void LyricsStore_PickBestLrclibMatch_PrefersSyncedWithClosestDuration()
    {
        const string fakeJson = """
            [
              {"trackName":"Demo Song","artistName":"Demo Artist","duration":94.0,"syncedLyrics":""},
              {"trackName":"Demo Song (Alt)","artistName":"Demo Artist","duration":120.0,"syncedLyrics":"[00:01.00] Trop loin"},
              {"trackName":"Demo Song","artistName":"Demo Artist","duration":94.1,"syncedLyrics":"[00:08.00] Bonjour"}
            ]
            """;

        MuseLyricsCacheFile? picked = MuseLyricsStore.PickBestLrclibMatch(
            fakeJson,
            "spotify:track:demo",
            "Demo Song",
            "Demo Artist",
            expectedDurationSec: 94.2);

        Assert.NotNull(picked);
        Assert.Equal("[00:08.00] Bonjour", picked!.SyncedLyrics);
        Assert.Equal(94.1, picked.DurationSec);
    }

    [Fact]
    public void SingLipSync_DrivesMouthOnlyDuringActiveLyricsAndRespectsSilences()
    {
        const string sampleLrc = """
            [00:08.00] Bonjour tout le monde
            [00:10.00] La la la la la la
            """;
        var doc = new MuseLyricsDocument
        {
            TrackUri = MuseSingController.TargetTrackUri,
            TrackName = "Demo",
            ArtistName = "Demo",
            DurationSec = 20,
            Lines = MuseLyricsStore.ParseLrc(sampleLrc, 20_000),
        };

        // Intro -> closed smiling mouth (Neutral Smile), no lyric text
        MuseSingVisualFrame intro = MuseSingLipSync.Evaluate(MuseSingState.Playing, 2_000, 2.0, doc);
        Assert.NotNull(intro.Mouth);
        Assert.Equal(TabletApp.UI.RobotExpression.Neutral, intro.Mouth!.Expression);
        Assert.Equal(TabletApp.UI.RobotExpression.Neutral, intro.Expression);
        Assert.Equal("", intro.ActiveLyricLine);

        // Active syllable -> Laugh mouth open
        double midSyl = (doc.Lines[0].Syllables[0].StartMs + doc.Lines[0].Syllables[0].EndMs) * 0.5;
        MuseSingVisualFrame singing = MuseSingLipSync.Evaluate(MuseSingState.Playing, midSyl, midSyl / 1000.0, doc);
        Assert.NotNull(singing.Mouth);
        Assert.Equal(TabletApp.UI.RobotExpression.Laugh, singing.Mouth!.Expression);
        Assert.True(singing.Mouth!.Openness > 0.3);
        Assert.Equal("Bonjour tout le monde", singing.ActiveLyricLine);

        // Pause -> Neutral closed smile, no mouth override
        MuseSingVisualFrame paused = MuseSingLipSync.Evaluate(MuseSingState.Paused, midSyl, midSyl / 1000.0, doc);
        Assert.Null(paused.Mouth);
        Assert.Equal(TabletApp.UI.RobotExpression.Neutral, paused.Expression);
        Assert.Equal("", paused.ActiveLyricLine);

        // Outro -> Love eyes with closed smile
        MuseSingVisualFrame outro = MuseSingLipSync.Evaluate(MuseSingState.Playing, 19_000, 19.0, doc);
        Assert.NotNull(outro.Mouth);
        Assert.Equal(TabletApp.UI.RobotExpression.Neutral, outro.Mouth!.Expression);
        Assert.Equal(TabletApp.UI.RobotExpression.Love, outro.Expression);

        // Missing lyrics -> rhythmic fallback mouth still animates
        MuseSingVisualFrame fallback = MuseSingLipSync.Evaluate(MuseSingState.Playing, 10_000, 10.0, lyrics: null);
        Assert.NotNull(fallback.Mouth);
        Assert.Equal("", fallback.ActiveLyricLine);
    }

    [Fact]
    public void LoopbackEnergyMonitor_ComputesNormalizedRmsForFloat32AndPcm16()
    {
        // Float32 constant 0.25 -> rms * 3.4 = 0.85
        byte[] f32 = new byte[4 * 40];
        for (int i = 0; i < 40; i++)
        {
            Buffer.BlockCopy(BitConverter.GetBytes(0.25f), 0, f32, i * 4, 4);
        }
        double fRms = MuseLoopbackEnergyMonitor.ComputeNormalizedRms(f32, f32.Length, NAudio.Wave.WaveFormatEncoding.IeeeFloat, 32);
        Assert.InRange(fRms, 0.84, 0.86);

        // PCM16 silence -> 0
        byte[] silence = new byte[80];
        Assert.Equal(0.0, MuseLoopbackEnergyMonitor.ComputeNormalizedRms(silence, silence.Length, NAudio.Wave.WaveFormatEncoding.Pcm, 16));
    }

    [Fact]
    public void LyricsStore_CapsShortLineBeforeLongInstrumentalGap()
    {
        const string sampleLrc = """
            [00:08.00] Petit robot
            [00:14.00] Deuxième phrase ici
            """;

        IReadOnlyList<MuseLyricLine> lines = MuseLyricsStore.ParseLrc(sampleLrc, durationMs: 20_000);
        Assert.Equal(2, lines.Count);
        // "Petit robot" = 4 syllables -> capped well before 14000ms instrumental gap
        Assert.True(lines[0].EndMs < 11_000.0, $"Expected short line to end before gap, got {lines[0].EndMs}");
    }

    [Fact]
    public void SingLipSync_ClosesMouthAtSyllableTailAndNeverUsesOpenLaughWhenClosed()
    {
        const string sampleLrc = """
            [00:08.00] La la la la la la !
            """;
        var doc = new MuseLyricsDocument
        {
            TrackUri = MuseSingController.TargetTrackUri,
            TrackName = "Demo",
            ArtistName = "Demo",
            DurationSec = 20,
            Lines = MuseLyricsStore.ParseLrc(sampleLrc, 20_000),
        };

        MuseLyricSyllable firstSyl = doc.Lines[0].Syllables[0];
        double tailPos = firstSyl.StartMs + (firstSyl.EndMs - firstSyl.StartMs) * 0.90;
        MuseSingVisualFrame tail = MuseSingLipSync.Evaluate(MuseSingState.Playing, tailPos, tailPos / 1000.0, doc);
        Assert.NotNull(tail.Mouth);
        Assert.Equal(TabletApp.UI.RobotExpression.Neutral, tail.Mouth!.Expression);
        // Eyes stay steadily ^^ (Laugh) during the entire chant chorus sequence
        Assert.Equal(TabletApp.UI.RobotExpression.Laugh, tail.Expression);
    }

    [Fact]
    public void SingLipSync_UsesCalibratedMouthTrackWithLatencyOffset()
    {
        const string json = """
            {
              "track_uri": "spotify:track:5BG9emFWI1TYbDldCYAtnj",
              "duration_ms": 94293,
              "offset_ms": -60,
              "segments": [[8000, 8600], [9200, 9500]]
            }
            """;
        MuseMouthTrack? track = MuseLyricsStore.ParseMouthTrackJson(json);
        Assert.NotNull(track);
        Assert.Equal(2, track!.Segments.Count);

        // Before offset-adjusted start (7940 ms) -> closed Neutral smile
        MuseSingVisualFrame before = MuseSingLipSync.Evaluate(MuseSingState.Playing, 7900, 7.9, lyrics: null, mouthTrack: track);
        Assert.NotNull(before.Mouth);
        Assert.Equal(TabletApp.UI.RobotExpression.Neutral, before.Mouth!.Expression);

        // Inside offset-adjusted hold [7940..8540] -> open Laugh mouth
        MuseSingVisualFrame during = MuseSingLipSync.Evaluate(MuseSingState.Playing, 8200, 8.2, lyrics: null, mouthTrack: track);
        Assert.NotNull(during.Mouth);
        Assert.Equal(TabletApp.UI.RobotExpression.Laugh, during.Mouth!.Expression);
        Assert.True(during.Mouth!.Openness > 0.5);

        // Between segments -> closed Neutral smile
        MuseSingVisualFrame gap = MuseSingLipSync.Evaluate(MuseSingState.Playing, 8800, 8.8, lyrics: null, mouthTrack: track);
        Assert.NotNull(gap.Mouth);
        Assert.Equal(TabletApp.UI.RobotExpression.Neutral, gap.Mouth!.Expression);
    }

    [Fact]
    public void SingHeadDance_TracesExpectedArc_AndRespectsMechanicalLimits()
    {
        double step = MuseSingHeadDance.StepMs;
        double anchorYaw = 10.0;
        double anchorPitch = 50.0;

        MuseSingHeadPose bl = MuseSingHeadDance.EvaluateArcPose(0, anchorYaw, anchorPitch);
        MuseSingHeadPose hc1 = MuseSingHeadDance.EvaluateArcPose(step, anchorYaw, anchorPitch);
        MuseSingHeadPose br = MuseSingHeadDance.EvaluateArcPose(step * 2.0, anchorYaw, anchorPitch);
        MuseSingHeadPose hc2 = MuseSingHeadDance.EvaluateArcPose(step * 3.0, anchorYaw, anchorPitch);
        MuseSingHeadPose bl2 = MuseSingHeadDance.EvaluateArcPose(step * 4.0, anchorYaw, anchorPitch);

        // bas-gauche -> haut-centre -> bas-droite -> haut-centre -> bas-gauche
        Assert.Equal(anchorYaw - MuseSingHeadDance.YawAmplitudeDeg, bl.Yaw);
        Assert.Equal(anchorPitch - MuseSingHeadDance.PitchAmplitudeDeg, bl.Pitch);
        Assert.Equal(anchorYaw, hc1.Yaw);
        Assert.Equal(anchorPitch + MuseSingHeadDance.PitchAmplitudeDeg, hc1.Pitch);
        Assert.Equal(anchorYaw + MuseSingHeadDance.YawAmplitudeDeg, br.Yaw);
        Assert.Equal(anchorPitch - MuseSingHeadDance.PitchAmplitudeDeg, br.Pitch);
        Assert.Equal(anchorYaw, hc2.Yaw);
        Assert.Equal(anchorPitch + MuseSingHeadDance.PitchAmplitudeDeg, hc2.Pitch);
        Assert.Equal(bl, bl2);

        // Garde-fou : jamais en dessous de MinDancePitchDeg (+45°), même si ancre basse (+40° ou +24°)
        MuseSingHeadPose lowSafe = MuseSingHeadDance.ComputeSafeAnchor(currentYaw: 88.0, currentPitch: 24.0);
        Assert.True(lowSafe.Yaw <= 90.0 - MuseSingHeadDance.YawAmplitudeDeg);
        Assert.True(lowSafe.Pitch >= MuseSingHeadDance.MinDancePitchDeg + MuseSingHeadDance.PitchAmplitudeDeg);
        MuseSingHeadPose lowVertex = MuseSingHeadDance.EvaluateArcPose(0, -47.0, 40.0);
        Assert.True(lowVertex.Pitch >= MuseSingHeadDance.MinDancePitchDeg);
        Assert.True(lowVertex.Yaw >= -90.0 && lowVertex.Yaw <= 90.0);
    }

    [Fact]
    public void SingHeadDance_BuildMovesChunkJson_EndsAtAnchorNearEndOfSong()
    {
        string json = MuseSingHeadDance.BuildMovesChunkJson(
            songPositionMs: 91_000,
            maxSongPositionMs: 94_200,
            anchorYaw: 5.0,
            anchorPitch: 50.0,
            chunkDurationMs: 120_000);

        using var doc = JsonDocument.Parse(json);
        Assert.Equal(JsonValueKind.Array, doc.RootElement.ValueKind);
        int count = doc.RootElement.GetArrayLength();
        Assert.True(count >= 3);
        Assert.Equal(0, doc.RootElement[0].GetProperty("t").GetInt32());

        JsonElement last = doc.RootElement[count - 1];
        Assert.Equal(5.0, last.GetProperty("yaw").GetDouble());
        Assert.Equal(50.0, last.GetProperty("pitch").GetDouble());
        Assert.Equal(0, last.GetProperty("roll").GetInt32());
    }

    [Fact]
    public async Task HeadController_SendAbsoluteMovesJson_PreservesAbsolutePitchAndRespectsBatteryGuard()
    {
        string? sentLine = null;
        var headPlugged = new MuseHeadController(
            tcpSender: (_, _, line, _) => { sentLine = line; return Task.FromResult("ok"); },
            endpointResolver: () => ("127.0.0.1", 9080),
            isOnExternalPower: () => true);

        MuseHeadCommandResult okRes = await headPlugged.SendAbsoluteMovesJsonAsync("""[{"yaw":-9,"pitch":-49.5,"roll":0,"t":0}]""");
        Assert.True(okRes.Connected);
        Assert.Equal("{\"moves\":[{\"yaw\":-9,\"pitch\":-49.5,\"roll\":0,\"t\":0}]}\n", sentLine);

        var headBattery = new MuseHeadController(
            tcpSender: (_, _, _, _) => Task.FromResult("ok"),
            endpointResolver: () => ("127.0.0.1", 9080),
            isOnExternalPower: () => false);
        MuseHeadCommandResult batRes = await headBattery.SendAbsoluteMovesJsonAsync("""[{"yaw":0,"pitch":-45,"roll":0,"t":0}]""");
        Assert.False(batRes.Connected);
    }

    [Fact]
    public void SingController_RejectsStalePreSeekPositionJump()
    {
        var (ctrl, _) = CreateClockedController();
        ctrl.BeginBuffering();

        // Simulate Spotify briefly reporting a stale position (42 s) before seeking to 0
        ctrl.UpdatePlaybackState(MuseSingController.TargetTrackUri, playing: true, loading: false, positionMs: 42_000, durationMs: 94_246);
        Assert.Equal(MuseSingState.Buffering, ctrl.State);

        // Seek lands at 0 -> not > 42000, stays Buffering
        ctrl.UpdatePlaybackState(MuseSingController.TargetTrackUri, playing: true, loading: false, positionMs: 0, durationMs: 94_246);
        Assert.Equal(MuseSingState.Buffering, ctrl.State);

        // Actual forward progression from 0 past initial burst -> starts cleanly
        ctrl.UpdatePlaybackState(MuseSingController.TargetTrackUri, playing: true, loading: false, positionMs: 680, durationMs: 94_293);
        Assert.Equal(MuseSingState.Playing, ctrl.State);
        Assert.Equal(680.0, ctrl.GetCurrentPositionMs());
    }

    [Fact]
    public void StopSingButtonRect_DoesNotOverlapTopBarButtons()
    {
        SKRect stop = MuseCanvasRenderer.StopSingButtonRect();
        Assert.False(stop.IntersectsWith(MuseCanvasRenderer.QuitButtonRect()));
        Assert.False(stop.IntersectsWith(MuseCanvasRenderer.SpotifyButtonRect(800)));
        Assert.False(stop.IntersectsWith(MuseCanvasRenderer.GamesButtonRect(800)));
        Assert.False(stop.IntersectsWith(MuseCanvasRenderer.SettingsButtonRect(800)));
    }

    [Fact]
    public void SingController_IgnoresObservedInitialBurstAndResetsToRealStart()
    {
        var (ctrl, _) = CreateClockedController();
        int startedPos = -1;
        ctrl.BufferStarted += (pos, _) => startedPos = pos;

        // Reproduces exact Dell tablet trace from 2026-12-25 10:46:00-10:46:04
        ctrl.BeginBuffering();
        ctrl.UpdatePlaybackState(MuseSingController.TargetTrackUri, playing: true, loading: true, positionMs: 0, durationMs: 94_246);
        ctrl.UpdatePlaybackState(MuseSingController.TargetTrackUri, playing: true, loading: true, positionMs: 467, durationMs: 94_246);
        ctrl.UpdatePlaybackState(MuseSingController.TargetTrackUri, playing: true, loading: true, positionMs: 3, durationMs: 94_246);
        ctrl.UpdatePlaybackState(MuseSingController.TargetTrackUri, playing: true, loading: false, positionMs: 0, durationMs: 94_293);
        ctrl.UpdatePlaybackState(MuseSingController.TargetTrackUri, playing: true, loading: false, positionMs: 279, durationMs: 94_293);
        Assert.Equal(MuseSingState.Buffering, ctrl.State);
        ctrl.UpdatePlaybackState(MuseSingController.TargetTrackUri, playing: true, loading: false, positionMs: 0, durationMs: 94_293);
        Assert.Equal(MuseSingState.Buffering, ctrl.State);

        ctrl.UpdatePlaybackState(MuseSingController.TargetTrackUri, playing: true, loading: false, positionMs: 1_157, durationMs: 94_293);
        Assert.Equal(MuseSingState.Playing, ctrl.State);
        Assert.Equal(1_157, startedPos);
    }
}
