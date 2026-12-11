using MuseTablet.Muse;
using MuseTablet.UI;
using SkiaSharp;
using Xunit;

namespace MuseTablet.Tests;

public sealed class MuseUpdateTests
{
    private const int W = 800;
    private const int H = 1280;

    private sealed class FakeUpdateSource : IMuseUpdateSource
    {
        public string SourcePath => "fake";
        public string? VersionToReport { get; set; }
        public bool ThrowOnCheck { get; set; }
        public bool ThrowOnDownload { get; set; }
        public List<int> ProgressSeen { get; } = new();

        public Task<string?> CheckForUpdateAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (ThrowOnCheck) throw new IOException("NAS hors-ligne");
            return Task.FromResult(VersionToReport);
        }

        public Task DownloadAndApplyAsync(Action<int>? progress, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (ThrowOnDownload) throw new IOException("hash invalide");
            foreach (int p in new[] { 10, 60, 100 })
            {
                ct.ThrowIfCancellationRequested();
                progress?.Invoke(p);
                ProgressSeen.Add(p);
            }
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task CheckAsync_SetsAvailableAndPending()
    {
        var updater = new MuseUpdater(new FakeUpdateSource { VersionToReport = "1.0.4" });

        await updater.CheckAsync();

        Assert.True(updater.UpdateAvailable);
        Assert.Equal("1.0.4", updater.PendingVersion);
    }

    [Fact]
    public async Task CheckAsync_NullOrThrowingSource_StaysSilent()
    {
        var upToDate = new MuseUpdater(new FakeUpdateSource { VersionToReport = null });
        await upToDate.CheckAsync();
        Assert.False(upToDate.UpdateAvailable);
        Assert.Null(upToDate.PendingVersion);

        // NAS hors-ligne : silencieux, version courante conservée
        var offline = new MuseUpdater(new FakeUpdateSource { ThrowOnCheck = true });
        await offline.CheckAsync();
        Assert.False(offline.UpdateAvailable);
        Assert.Null(offline.PendingVersion);
    }

    [Fact]
    public async Task CheckAsync_Cancelled_Throws()
    {
        var updater = new MuseUpdater(new FakeUpdateSource { VersionToReport = "1.0.4" });
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(() => updater.CheckAsync(cts.Token));
    }

    [Fact]
    public async Task DownloadAndApply_ReportsProgress_And_ReturnsTrue()
    {
        var source = new FakeUpdateSource();
        var updater = new MuseUpdater(source);
        var seen = new List<int>();

        bool ok = await updater.DownloadAndApplyAsync(CancellationToken.None, seen.Add);

        Assert.True(ok);
        Assert.Equal(new[] { 0, 10, 60, 100 }, seen);
        Assert.Equal(new[] { 10, 60, 100 }, source.ProgressSeen);
        Assert.Null(updater.DownloadPercent);
    }

    [Fact]
    public async Task DownloadAndApply_ThrowingSource_ReturnsFalse()
    {
        var updater = new MuseUpdater(new FakeUpdateSource { ThrowOnDownload = true });

        Assert.False(await updater.DownloadAndApplyAsync());
        Assert.Null(updater.DownloadPercent);
    }

    [Fact]
    public void Defaults_PointToMuseMaj_WithFiveMinuteInterval()
    {
        Assert.Equal(@"P:\MuseMaj", MuseUpdater.DefaultSource);
        Assert.Equal(TimeSpan.FromMinutes(5), MuseUpdater.DefaultCheckInterval);
    }

    [Fact]
    public void Panel_HitTest_ReconnectAndUpdateButtons()
    {
        using var panel = new MuseSettingsPanel();
        panel.SetDevicesForTests(Array.Empty<MuseAudioDeviceInfo>(), Array.Empty<MuseAudioDeviceInfo>(), H);

        SKRect reconnect = MuseSettingsPanel.BonusButtonRect(W, H, 2);
        Assert.Equal(SettingsHitKind.Reconnect, panel.HitTest(reconnect.MidX, reconnect.MidY, W, H).Kind);

        SKRect update = MuseSettingsPanel.UpdateButtonRect(W, H);
        Assert.Equal(SettingsHitKind.Update, panel.HitTest(update.MidX, update.MidY, W, H).Kind);
    }

    [Fact]
    public void Panel_BottomLayout_DoesNotOverlap_InOrder()
    {
        SKRect b0 = MuseSettingsPanel.BonusButtonRect(W, H, 0);
        SKRect b1 = MuseSettingsPanel.BonusButtonRect(W, H, 1);
        SKRect b2 = MuseSettingsPanel.BonusButtonRect(W, H, 2);
        SKRect update = MuseSettingsPanel.UpdateButtonRect(W, H);
        SKRect view = MuseSettingsPanel.ListViewport(W, H, 0);

        // 3 boutons côte à côte sans chevauchement, dans l'écran
        Assert.True(b0.Right <= b1.Left && b1.Right <= b2.Left);
        Assert.True(b0.Left >= 0 && b2.Right <= W);

        // Ordre vertical : listes, boutons, MAJ, pied de page
        Assert.True(view.Bottom <= b0.Top);
        Assert.True(b0.Bottom <= update.Top);
        Assert.True(update.Bottom <= H);
    }

    [Fact]
    public void Panel_Draw_WithUpdateAvailable_RendersWithoutThrowing()
    {
        using var panel = new MuseSettingsPanel();
        panel.SetDevicesForTests(
            new List<MuseAudioDeviceInfo> { new(0, "Speakers", true) },
            new List<MuseAudioDeviceInfo> { new(0, "Mic", true) },
            H);
        panel.SetUpdateState("MAJ 1.0.4 disponible — touche pour installer", true);
        using var surface = SKSurface.Create(new SKImageInfo(W, H));
        Assert.NotNull(surface);
        panel.Draw(surface.Canvas, W, H);
        panel.SetUpdateState("Téléchargement 42 %…", false);
        panel.Draw(surface.Canvas, W, H);
        using var snap = surface.Snapshot();
        Assert.Equal(H, snap.Height);
    }
}
