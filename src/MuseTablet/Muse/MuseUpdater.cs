using Velopack;
using Velopack.Sources;

namespace MuseTablet.Muse;

/// <summary>
/// Source de mises à jour (Velopack en production, faux en tests).
/// <c>CheckForUpdateAsync</c> rend la version disponible, ou null si à jour.
/// <c>DownloadAndApplyAsync</c> télécharge, applique et redémarre l'app
/// (ne revient pas en cas de succès ; le hash est vérifié par Velopack).
/// </summary>
internal interface IMuseUpdateSource
{
    string SourcePath { get; }

    Task<string?> CheckForUpdateAsync(CancellationToken ct);

    Task DownloadAndApplyAsync(Action<int>? progress, CancellationToken ct);
}

/// <summary>
/// Source Velopack sur dossier réseau : le NAS monté en P: au même chemin
/// sur le PC et la tablette. Les exceptions (NAS hors-ligne, hash invalide)
/// remontent à <see cref="MuseUpdater"/> qui les traite en silence.
/// </summary>
internal sealed class VelopackFileUpdateSource : IMuseUpdateSource
{
    public string SourcePath { get; }

    public VelopackFileUpdateSource(string sourcePath)
    {
        SourcePath = sourcePath;
    }

    public async Task<string?> CheckForUpdateAsync(CancellationToken ct)
    {
        UpdateManager manager = CreateManager();
        UpdateInfo? info = await manager.CheckForUpdatesAsync().ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return info?.TargetFullRelease.Version.ToString();
    }

    public async Task DownloadAndApplyAsync(Action<int>? progress, CancellationToken ct)
    {
        UpdateManager manager = CreateManager();
        UpdateInfo? info = await manager.CheckForUpdatesAsync().ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (info is null)
        {
            return;
        }
        await manager.DownloadUpdatesAsync(info, progress, ct).ConfigureAwait(false);
        manager.ApplyUpdatesAndRestart(info);
    }

    private UpdateManager CreateManager() =>
        new(new SimpleFileSource(new DirectoryInfo(SourcePath)));
}

/// <summary>
/// État de l'auto-update NAS : vérifie périodiquement la source et expose
/// <see cref="UpdateAvailable"/> pour le panneau Paramètres. Toute erreur
/// (NAS hors-ligne, dépôt vide, hash invalide) est silencieuse : on garde
/// la version courante et on réessaiera au prochain cycle.
/// </summary>
internal sealed class MuseUpdater
{
    public const string DefaultSource = @"P:\MuseMaj";

    public static readonly TimeSpan DefaultCheckInterval = TimeSpan.FromMinutes(5);

    private readonly IMuseUpdateSource _source;

    public bool UpdateAvailable { get; private set; }

    public string? PendingVersion { get; private set; }

    /// <summary>0-100 pendant le téléchargement, null hors téléchargement.</summary>
    public int? DownloadPercent { get; private set; }

    public MuseUpdater(IMuseUpdateSource source)
    {
        _source = source;
    }

    public async Task CheckAsync(CancellationToken ct = default)
    {
        try
        {
            string? version = await _source.CheckForUpdateAsync(ct).ConfigureAwait(false);
            PendingVersion = version;
            UpdateAvailable = version is not null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // NAS hors-ligne ou dépôt invalide : silencieux, on réessaie plus tard.
            PendingVersion = null;
            UpdateAvailable = false;
        }
    }

    /// <summary>
    /// Télécharge et applique la maj (redémarre l'app si succès).
    /// Rend false (sans lever) si le téléchargement échoue ou est refusé.
    /// </summary>
    public async Task<bool> DownloadAndApplyAsync(CancellationToken ct = default, Action<int>? progress = null)
    {
        try
        {
            DownloadPercent = 0;
            progress?.Invoke(0);
            await _source.DownloadAndApplyAsync(p =>
            {
                DownloadPercent = p;
                progress?.Invoke(p);
            }, ct).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Hash invalide, NAS parti en cours de route, ... : on reste
            // sur la version courante, la maj reste proposée au prochain cycle.
            return false;
        }
        finally
        {
            DownloadPercent = null;
        }
    }
}
