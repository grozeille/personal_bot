using System.Text.Json;
using MuseTablet.Muse;
using TabletApp.UI;
using Xunit;

namespace MuseTablet.Tests;

public class MuseIdlePresenceTests
{
    private static IdlePresenceGuardInput AllOkGuards() => new(
        IsDocked: true,
        IsSleeping: false,
        HeadReachable: true,
        OverlayOpen: false,
        MediaPlaying: false,
        IsBusy: false,
        IsAmbientDark: false,
        FaceDown: false,
        CameraBusy: false,
        OnLowBattery: false,
        QuietHoursActive: false,
        ProbeActive: false);

    [Fact]
    public void Machine_DisabledByDefault_AndRespectsAfterMinutesAndBoundedJitter()
    {
        DateTime t0 = new(2027, 1, 1, 10, 0, 0, DateTimeKind.Utc);
        var machine = new IdlePresenceMachine(utcNow: t0);
        Assert.False(machine.Config.Enabled);
        Assert.Equal("disabled", machine.StateLabel);
        Assert.Equal(IdlePresenceAction.None, machine.PollDue(t0.AddHours(1), AllOkGuards()).Action);

        machine.Configure(new IdlePresenceConfig(Enabled: true, AfterMinutes: 3.0, IntervalMinutes: 5.0), t0);
        Assert.Equal("idle", machine.StateLabel);

        // Pas de cycle avant 3 min
        Assert.Equal(IdlePresenceAction.None, machine.PollDue(t0.AddMinutes(2.99), AllOkGuards()).Action);

        // Cycle dû exactement à 3 min
        Assert.Equal(IdlePresenceAction.StartScan, machine.PollDue(t0.AddMinutes(3.0), AllOkGuards()).Action);

        // Rien trouvé -> resting + intervalle avec jitter borné ±30%
        machine.BeginScan();
        Assert.Equal("scanning", machine.StateLabel);
        Assert.Null(machine.RecordScanResult(t0.AddMinutes(3.2), t0.AddMinutes(3.2), found: false, 0, 45, jitterUnitRandom: -1.0));
        Assert.Equal("resting", machine.StateLabel);
        // -30% de 5 min = 3.5 min
        Assert.Equal(t0.AddMinutes(3.2 + 3.5), machine.NextScanUtc);

        machine.BeginScan();
        Assert.Null(machine.RecordScanResult(t0.AddMinutes(10.0), t0.AddMinutes(10.0), found: false, 0, 45, jitterUnitRandom: +1.0));
        // +30% de 5 min = 6.5 min
        Assert.Equal(t0.AddMinutes(10.0 + 6.5), machine.NextScanUtc);

        // Jitter hors bornes toujours clampé à ±30%
        Assert.Equal(TimeSpan.FromMinutes(3.5), IdlePresenceMachine.ComputeJitteredInterval(5.0, -99.0));
        Assert.Equal(TimeSpan.FromMinutes(6.5), IdlePresenceMachine.ComputeJitteredInterval(5.0, +99.0));
    }

    [Theory]
    [InlineData("quiet_hours")]
    [InlineData("sleeping")]
    [InlineData("face_down")]
    [InlineData("ambient_dark")]
    [InlineData("low_battery")]
    [InlineData("detached")]
    [InlineData("dock_probe")]
    [InlineData("head_unreachable")]
    [InlineData("overlay_open")]
    [InlineData("media_playing")]
    [InlineData("busy")]
    [InlineData("camera_busy")]
    public void Machine_EveryGuardBlocksWithExactReason(string blockedGuard)
    {
        DateTime t0 = new(2027, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var machine = new IdlePresenceMachine(new IdlePresenceConfig(Enabled: true, AfterMinutes: 3.0), t0);

        IdlePresenceGuardInput g = blockedGuard switch
        {
            "quiet_hours" => AllOkGuards() with { QuietHoursActive = true },
            "sleeping" => AllOkGuards() with { IsSleeping = true },
            "face_down" => AllOkGuards() with { FaceDown = true },
            "ambient_dark" => AllOkGuards() with { IsAmbientDark = true },
            "low_battery" => AllOkGuards() with { OnLowBattery = true },
            "detached" => AllOkGuards() with { IsDocked = false },
            "dock_probe" => AllOkGuards() with { ProbeActive = true },
            "head_unreachable" => AllOkGuards() with { HeadReachable = false },
            "overlay_open" => AllOkGuards() with { OverlayOpen = true },
            "media_playing" => AllOkGuards() with { MediaPlaying = true },
            "busy" => AllOkGuards() with { IsBusy = true },
            "camera_busy" => AllOkGuards() with { CameraBusy = true },
            _ => throw new ArgumentOutOfRangeException(nameof(blockedGuard)),
        };

        var (action, reason) = machine.PollDue(t0.AddMinutes(5), g);
        Assert.Equal(IdlePresenceAction.Blocked, action);
        Assert.Equal(blockedGuard, reason);
        Assert.Equal($"blocked:{blockedGuard}", machine.StateLabel);
    }

    [Fact]
    public void QuietHours_HandlesWrapMidnightSameDayEmptyAndInvalid()
    {
        Assert.True(IdlePresenceMachine.TryParseQuietHours("21:00-07:00", out _, out _));
        Assert.True(IdlePresenceMachine.TryParseQuietHours("", out _, out _));
        Assert.False(IdlePresenceMachine.TryParseQuietHours("bad", out _, out _));
        Assert.False(IdlePresenceMachine.TryParseQuietHours("25:00-07:00", out _, out _));

        Assert.True(IdlePresenceMachine.IsWithinQuietHours(new DateTime(2027, 1, 1, 22, 30, 0), "21:00-07:00"));
        Assert.True(IdlePresenceMachine.IsWithinQuietHours(new DateTime(2027, 1, 1, 6, 59, 0), "21:00-07:00"));
        Assert.False(IdlePresenceMachine.IsWithinQuietHours(new DateTime(2027, 1, 1, 7, 0, 0), "21:00-07:00"));
        Assert.False(IdlePresenceMachine.IsWithinQuietHours(new DateTime(2027, 1, 1, 14, 0, 0), "21:00-07:00"));
        Assert.True(IdlePresenceMachine.IsWithinQuietHours(new DateTime(2027, 1, 1, 13, 15, 0), "13:00-14:00"));
        Assert.False(IdlePresenceMachine.IsWithinQuietHours(new DateTime(2027, 1, 1, 23, 0, 0), ""));
    }

    [Fact]
    public void Machine_ConfirmedFaceEntersWatching_TwoMissesReturnToRest_AndActivityInterrupts()
    {
        DateTime t0 = new(2027, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var machine = new IdlePresenceMachine(new IdlePresenceConfig(Enabled: true, AfterMinutes: 3.0, IntervalMinutes: 5.0), t0);

        // Interruption pendant scan
        machine.BeginScan();
        Assert.Equal("scanning", machine.StateLabel);
        machine.NotifyActivity(t0.AddMinutes(3.1));
        Assert.Equal("idle", machine.StateLabel);
        Assert.False(machine.IsPresenceHeld);

        // Confirmation visage -> watching + presenceHeld
        machine.BeginScan();
        Assert.Null(machine.RecordScanResult(t0.AddMinutes(6.2), t0.AddMinutes(6.2), found: true, yaw: -35.0, pitch: 45.0));
        Assert.Equal("watching", machine.StateLabel);
        Assert.True(machine.IsPresenceHeld);
        Assert.Equal(-35.0, machine.LastFaceYaw);

        // Avant 20 s : pas de check
        Assert.Equal(IdlePresenceAction.None, machine.PollDue(t0.AddMinutes(6.2).AddSeconds(19), AllOkGuards()).Action);
        // À 20 s : CheckWatch
        Assert.Equal(IdlePresenceAction.CheckWatch, machine.PollDue(t0.AddMinutes(6.2).AddSeconds(20), AllOkGuards()).Action);

        // 1er échec : reste en watching
        Assert.False(machine.RecordWatchCheck(t0.AddMinutes(6.2).AddSeconds(20), found: false, -35.0, 45.0));
        Assert.Equal("watching", machine.StateLabel);
        Assert.Equal(1, machine.ConsecutiveWatchMisses);
        Assert.True(machine.IsPresenceHeld);

        // 2e échec : retour repos (true) et release presenceHeld
        Assert.True(machine.RecordWatchCheck(t0.AddMinutes(6.2).AddSeconds(40), found: false, -35.0, 45.0));
        Assert.Equal("resting", machine.StateLabel);
        Assert.False(machine.IsPresenceHeld);
    }

    [Fact]
    public void Machine_ReunionEvent_EmitsOnceAfterThreshold_NotBefore_NotTwice_NotAtNight()
    {
        DateTime t0 = new(2027, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var machine = new IdlePresenceMachine(new IdlePresenceConfig(Enabled: true, ReunionHours: 12.0, QuietHours: "21:00-07:00"), t0);

        // À 11h59 : pas de retrouvaille
        machine.BeginScan();
        Assert.Null(machine.RecordScanResult(
            t0.AddHours(11).AddMinutes(59),
            new DateTime(2027, 1, 2, 12, 0, 0),
            found: true, yaw: 10.0, pitch: 45.0));

        // Reset pour tester directement le seuil 12h la nuit
        var nightMachine = new IdlePresenceMachine(new IdlePresenceConfig(Enabled: true, ReunionHours: 12.0, QuietHours: "21:00-07:00"), t0);
        nightMachine.BeginScan();
        Assert.Null(nightMachine.RecordScanResult(
            t0.AddHours(13),
            new DateTime(2027, 1, 2, 23, 0, 0),
            found: true, yaw: 10.0, pitch: 45.0));
        Assert.Null(nightMachine.LastReunionAtUtc);

        // En journée après 12h : émis une fois !
        var dayMachine = new IdlePresenceMachine(new IdlePresenceConfig(Enabled: true, ReunionHours: 12.0, QuietHours: "21:00-07:00"), t0);
        dayMachine.BeginScan();
        IdlePresenceReunionEvent? evt = dayMachine.RecordScanResult(
            t0.AddHours(14),
            new DateTime(2027, 1, 2, 10, 0, 0),
            found: true, yaw: -20.5, pitch: 48.0);
        Assert.NotNull(evt);
        Assert.Equal(14.0, evt!.LastSeenHoursAgo);
        Assert.Equal(-20.5, evt.Yaw);
        Assert.Equal(48.0, evt.Pitch);

        // Seconde détection peu après (même si simulateur recule lastSeen) : anti-spam bloque la 2e émission
        dayMachine.HydratePersistedTimestamps(null, null, null, dayMachine.LastReunionAtUtc, t0);
        dayMachine.BeginScan();
        Assert.Null(dayMachine.RecordScanResult(
            t0.AddHours(15),
            new DateTime(2027, 1, 2, 11, 0, 0),
            found: true, yaw: -20.5, pitch: 48.0));

        // Après encore >= 12h : autorisé à nouveau
        dayMachine.BeginScan();
        Assert.NotNull(dayMachine.RecordScanResult(
            t0.AddHours(27),
            new DateTime(2027, 1, 3, 11, 0, 0),
            found: true, yaw: 5.0, pitch: 45.0));
    }

    [Fact]
    public void IdleController_PresenceHeld_DefersTiredAndSleep_ThenResumes()
    {
        var idle = new IdleController(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10));
        idle.NotifyActivity(TimeSpan.Zero);

        // Présence suivie : tired et sleep différés même après 15 min
        Assert.False(idle.PollTired(TimeSpan.FromMinutes(6), presenceHeld: true));
        Assert.False(idle.IsTiredShown);
        Assert.False(idle.SleepDue(TimeSpan.FromMinutes(15), presenceHeld: true));

        // Présence relâchée : tired et sleep reprennent immédiatement
        Assert.True(idle.PollTired(TimeSpan.FromMinutes(15), presenceHeld: false));
        Assert.True(idle.IsTiredShown);
        Assert.True(idle.SleepDue(TimeSpan.FromMinutes(15), presenceHeld: false));
    }

    [Fact]
    public void BuildSweepPoses_PrioritizesLastFaceYaw_AndAddsCentralHighPitchPass()
    {
        var poses = IdlePresenceMachine.BuildSweepPoses(lastFaceYaw: 33.0);
        Assert.Equal((33.0, 45.0), poses[0]);
        // +35° dédupliqué (écart < 10° avec 33°)
        Assert.DoesNotContain(poses, p => p.Pitch == 45.0 && Math.Abs(p.Yaw - 35.0) < 0.1);
        // Passage haut central présent à +54° (évite de fixer le plafond)
        Assert.Contains((0.0, 54.0), poses);
        Assert.Contains((-35.0, 54.0), poses);
        Assert.Contains((35.0, 54.0), poses);
        Assert.DoesNotContain((-65.0, 54.0), poses);
        Assert.DoesNotContain((65.0, 54.0), poses);
    }

    [Fact]
    public async Task HeadIdleScanTool_ReadsPersistsAndRejectsInvalidArguments()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "musetablet-idle-presence-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            using var svc = new MuseIdlePresenceService(tmpDir);
            var tools = new MuseDeviceTools();
            tools.SetIdlePresenceService(svc);

            // Lecture sans argument : désactivé par défaut, aucun fichier créé
            using (JsonDocument empty = JsonDocument.Parse("{}"))
            {
                var r = await tools.TryExecuteAsync("head.idle_scan", empty.RootElement, CancellationToken.None);
                Assert.NotNull(r);
                Assert.Equal(true, r!["ok"]);
                var p = Assert.IsType<Dictionary<string, object?>>(r["payload"]);
                Assert.Equal(false, p["enabled"]);
                Assert.Equal(3.0, p["after_minutes"]);
                Assert.Equal(5.0, p["interval_minutes"]);
                Assert.Equal("21:00-07:00", p["quiet_hours"]);
                Assert.Equal("disabled", p["state"]);
            }

            // Activation + réglages persistés
            using (JsonDocument enable = JsonDocument.Parse("{\"enabled\":true,\"after_minutes\":2.5,\"interval_minutes\":4,\"quiet_hours\":\"22:00-06:30\"}"))
            {
                var r = await tools.TryExecuteAsync("head.idle_scan", enable.RootElement, CancellationToken.None);
                Assert.Equal(true, r?["ok"]);
                var p = Assert.IsType<Dictionary<string, object?>>(r!["payload"]);
                Assert.Equal(true, p["enabled"]);
                Assert.Equal(2.5, p["after_minutes"]);
                Assert.Equal(4.0, p["interval_minutes"]);
                Assert.Equal("22:00-06:30", p["quiet_hours"]);
                Assert.Equal("idle", p["state"]);
            }

            // Rechargement depuis le disque -> état persisté
            using (var svc2 = new MuseIdlePresenceService(tmpDir))
            {
                var snap = svc2.GetSnapshot();
                Assert.True(snap.Enabled);
                Assert.Equal(2.5, snap.AfterMinutes);
                Assert.Equal(4.0, snap.IntervalMinutes);
                Assert.Equal("22:00-06:30", snap.QuietHours);
            }

            // Valeurs invalides rejetées proprement sans crash
            foreach (string bad in new[]
            {
                "{\"enabled\":\"yes\"}",
                "{\"after_minutes\":-1}",
                "{\"interval_minutes\":999}",
                "{\"quiet_hours\":\"nuit\"}",
            })
            {
                using JsonDocument doc = JsonDocument.Parse(bad);
                var r = await tools.TryExecuteAsync("head.idle_scan", doc.RootElement, CancellationToken.None);
                Assert.NotNull(r);
                Assert.Equal(false, r!["ok"]);
            }

            // Désactivation
            using (JsonDocument disable = JsonDocument.Parse("{\"enabled\":false}"))
            {
                var r = await tools.TryExecuteAsync("head.idle_scan", disable.RootElement, CancellationToken.None);
                Assert.Equal(true, r?["ok"]);
                var p = Assert.IsType<Dictionary<string, object?>>(r!["payload"]);
                Assert.Equal(false, p["enabled"]);
                Assert.Equal("disabled", p["state"]);
            }
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Machine_SoundTrigger_RespectsQuietHoursSleepWatchingAndCooldown()
    {
        DateTime t0 = new(2027, 1, 1, 14, 0, 0, DateTimeKind.Utc);
        var machine = new IdlePresenceMachine(new IdlePresenceConfig(Enabled: true), t0);

        // Bloqué pendant les heures calmes (soir)
        Assert.Equal((IdlePresenceAction.Blocked, "quiet_hours"),
            machine.TryTriggerFromSound(t0, AllOkGuards() with { QuietHoursActive = true }));

        // Bloqué pendant le sommeil profond
        Assert.Equal((IdlePresenceAction.Blocked, "sleeping"),
            machine.TryTriggerFromSound(t0, AllOkGuards() with { IsSleeping = true }));

        // Bloqué si détachée / webapp ouverte
        Assert.Equal((IdlePresenceAction.Blocked, "detached"),
            machine.TryTriggerFromSound(t0, AllOkGuards() with { IsDocked = false }));
        Assert.Equal((IdlePresenceAction.Blocked, "overlay_open"),
            machine.TryTriggerFromSound(t0, AllOkGuards() with { OverlayOpen = true }));

        // Bloqué juste après une activité utilisateur (< 30 s)
        Assert.Equal((IdlePresenceAction.None, "recent_activity"),
            machine.TryTriggerFromSound(t0.AddSeconds(10), AllOkGuards()));

        // En journée, éveillée et idle (>= 30 s après activité) -> déclenche un balayage curieux !
        DateTime t1 = t0.AddSeconds(35);
        Assert.Equal((IdlePresenceAction.StartScan, null),
            machine.TryTriggerFromSound(t1, AllOkGuards()));

        // Anti-spam cooldown 10 min
        Assert.Equal((IdlePresenceAction.None, "cooldown"),
            machine.TryTriggerFromSound(t1.AddSeconds(60), AllOkGuards()));
        Assert.Equal((IdlePresenceAction.None, "cooldown"),
            machine.TryTriggerFromSound(t1.AddMinutes(9), AllOkGuards()));
        Assert.Equal((IdlePresenceAction.StartScan, null),
            machine.TryTriggerFromSound(t1.AddMinutes(10), AllOkGuards()));

        // Ne relance pas si déjà en scanning ou watching
        machine.BeginScan();
        Assert.Equal((IdlePresenceAction.None, "active"),
            machine.TryTriggerFromSound(t1.AddMinutes(21), AllOkGuards()));
        machine.RecordScanResult(t1.AddMinutes(21).AddSeconds(2), t1.AddMinutes(21).AddSeconds(2), found: true, yaw: 0, pitch: 45);
        Assert.Equal((IdlePresenceAction.None, "active"),
            machine.TryTriggerFromSound(t1.AddMinutes(32), AllOkGuards()));

        // Bloqué juste après un balayage minuteur ou annulé (cooldown recent_cycle 10 min)
        var m2 = new IdlePresenceMachine(new IdlePresenceConfig(Enabled: true, AfterMinutes: 5.0, IntervalMinutes: 15.0), t0);
        m2.BeginScan();
        m2.AbortScan(t0.AddMinutes(5));
        Assert.Equal((IdlePresenceAction.None, "recent_cycle"),
            m2.TryTriggerFromSound(t0.AddMinutes(5).AddSeconds(6), AllOkGuards()));
        Assert.Equal((IdlePresenceAction.StartScan, null),
            m2.TryTriggerFromSound(t0.AddMinutes(15), AllOkGuards()));
    }

    [Fact]
    public void BuildSweepPoses_UsesCeilingPitchAsReferenceWithMargin()
    {
        Assert.Equal(54.0, IdlePresenceMachine.ResolveHighSearchPitchDeg(null));
        Assert.Equal(54.0, IdlePresenceMachine.ResolveHighSearchPitchDeg(62.0));
        Assert.Equal(62.0, IdlePresenceMachine.ResolveHighSearchPitchDeg(70.0));
        Assert.Equal(48.0, IdlePresenceMachine.ResolveHighSearchPitchDeg(50.0)); // clamp min
        Assert.Equal(68.0, IdlePresenceMachine.ResolveHighSearchPitchDeg(85.0)); // clamp max

        var poses = IdlePresenceMachine.BuildSweepPoses(null, ceilingPitchDeg: 70.0);
        Assert.Contains((0.0, 62.0), poses);
        Assert.Contains((-35.0, 62.0), poses);
        Assert.Contains((35.0, 62.0), poses);
    }

    [Fact]
    public void RoomMapStore_PersistsCeilingPitch_WithoutWipingLandmarksOrSummary()
    {
        string dir = Path.Combine(Path.GetTempPath(), "MuseCeilingTest_" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new MuseRoomMapStore(dir);
            var (saved, _) = store.SaveRoom(
                "Bureau",
                new[] { new MuseRoomLandmark { Label = "TV", Camera = "front", Yaw = -30, Pitch = 26 } },
                summary: "Bureau au sous-sol");
            Assert.Null(saved.CeilingPitchDeg);

            var updated = store.SetCeilingPitch(64.4);
            Assert.NotNull(updated);
            Assert.Equal(64.4, updated!.CeilingPitchDeg);
            Assert.Single(updated.Landmarks);
            Assert.Equal("Bureau au sous-sol", updated.Summary);

            // Rechargement depuis disque
            var reloaded = new MuseRoomMapStore(dir);
            var cur = reloaded.GetCurrentRoom();
            Assert.NotNull(cur);
            Assert.Equal(64.4, cur!.CeilingPitchDeg);
            Assert.Contains("Plafond ≈ 64°", reloaded.BuildContextSummary());
            Assert.Contains("pas une limite", reloaded.BuildContextSummary());

            // Mise à jour via SaveRoom sans ceiling_pitch => conserve la valeur mémorisée
            var (resaved, matched) = reloaded.SaveRoom("Bureau", cur.Landmarks, roomId: cur.Id);
            Assert.True(matched);
            Assert.Equal(64.4, resaved.CeilingPitchDeg);

            // Clamping [24, 90]
            Assert.Equal(90.0, reloaded.SetCeilingPitch(120.0)!.CeilingPitchDeg);
            Assert.Equal(24.0, reloaded.SetCeilingPitch(5.0)!.CeilingPitchDeg);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void IsFaceComfortablyVisible_SkipsUnnecessaryMicroAdjustments()
    {
        // Image 640x480 : visage bien visible décalé (cx ≈ 0.35, cy ≈ 0.55) => pas de micro-ajustement
        var offCenterOk = new DetectedFace(160, 200, 128, 150, 0.9f, 0, 0, 0, 0, 0, 0);
        Assert.True(IdlePresenceMachine.IsFaceComfortablyVisible(offCenterOk, 640, 480));

        // Visage trop à gauche (cx ≈ 0.12) => recadrer
        var tooLeft = new DetectedFace(20, 180, 120, 140, 0.9f, 0, 0, 0, 0, 0, 0);
        Assert.False(IdlePresenceMachine.IsFaceComfortablyVisible(tooLeft, 640, 480));

        // Visage centré horizontalement mais proche du bord haut (coupé) => recadrer
        var clippedTop = new DetectedFace(260, 5, 120, 140, 0.9f, 0, 0, 0, 0, 0, 0);
        Assert.False(IdlePresenceMachine.IsFaceComfortablyVisible(clippedTop, 640, 480));

        // Visage trop bas (cy ≈ 0.85) => recadrer
        var tooLow = new DetectedFace(260, 340, 120, 120, 0.9f, 0, 0, 0, 0, 0, 0);
        Assert.False(IdlePresenceMachine.IsFaceComfortablyVisible(tooLow, 640, 480));
    }
}
