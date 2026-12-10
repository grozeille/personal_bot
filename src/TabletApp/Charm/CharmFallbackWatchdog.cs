namespace TabletApp.Charm;

/// <summary>Mode d'affichage actif de Muse Charm (avatar 3D streamé vs repli 2D SkiaSharp).</summary>
internal enum CharmRenderMode
{
    Fallback2D,
    Stream3D,
}

/// <summary>
/// Watchdog déterministe (temps injectable) pilotant la bascule automatique et silencieuse
/// entre l'avatar 3D streamé (D3D11VA) et le visage 2D SkiaSharp en cas de perte du serveur PC.
/// </summary>
internal sealed class CharmFallbackWatchdog
{
    private readonly TimeSpan _timeout;
    private TimeSpan? _lastFrameAt;

    public CharmRenderMode Mode { get; private set; } = CharmRenderMode.Fallback2D;

    public event Action<CharmRenderMode>? ModeChanged;

    public CharmFallbackWatchdog(TimeSpan? timeout = null)
    {
        _timeout = timeout is { } t && t > TimeSpan.Zero ? t : TimeSpan.FromSeconds(3);
    }

    public TimeSpan Timeout => _timeout;

    /// <summary>Met à jour l'état en fonction de la fraîcheur de la dernière frame décodée et de la connexion.</summary>
    public CharmRenderMode Update(TimeSpan now, bool hasDecodedFrame, TimeSpan? lastFrameAge, bool controlConnected)
    {
        if (hasDecodedFrame && lastFrameAge is { } age && age <= _timeout)
        {
            _lastFrameAt = now - age;
            return TransitionTo(CharmRenderMode.Stream3D);
        }

        if (_lastFrameAt is { } last && (now - last) <= _timeout && controlConnected)
        {
            return TransitionTo(CharmRenderMode.Stream3D);
        }

        return TransitionTo(CharmRenderMode.Fallback2D);
    }

    /// <summary>Force un retour immédiat en 2D (ex. affichage table Uno ou erreur D3D11).</summary>
    public void ForceFallback2D()
    {
        _lastFrameAt = null;
        TransitionTo(CharmRenderMode.Fallback2D);
    }

    private CharmRenderMode TransitionTo(CharmRenderMode next)
    {
        if (Mode != next)
        {
            Mode = next;
            ModeChanged?.Invoke(next);
        }
        return Mode;
    }
}
