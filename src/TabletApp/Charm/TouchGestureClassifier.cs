namespace TabletApp.Charm;

/// <summary>Type de geste tactile classifié sur l'avatar Muse Charm.</summary>
internal enum TouchGestureKind
{
    None,
    Tap,
    Pet,
    Tickle,
    SwipeFromRightEdge,
    SwipeDown,
}

/// <summary>Résultat de classification d'un geste tactile avec coordonnées normalisées [0..1].</summary>
internal readonly record struct TouchGestureResult(TouchGestureKind Kind, double NormX, double NormY);

/// <summary>
/// Classificateur tactile Fidget pur et testable (temps injecté) :
/// - Tap court (&lt; 250 ms, déplacement &lt; 25 px)
/// - Tickle / Tapotage rapide (3 taps en &lt; 900 ms)
/// - Pet / Caresse (glissement doux &gt; 80 px, vitesse modérée, hors bord)
/// - Swipe depuis le bord droit (ouvre le panneau personnalisation/tâches)
/// - Swipe vers le bas (capture photo rapide « Montrer à l'avatar »).
/// </summary>
internal sealed class TouchGestureClassifier
{
    private const double TapMaxDurationMs = 250.0;
    private const double TapMaxDistancePx = 25.0;
    private const double PetMinDistancePx = 80.0;
    private const double PetMaxSpeedPxPerSec = 1500.0;
    private const double TickleWindowMs = 900.0;
    private const double TickleMaxSpreadPx = 160.0;
    private const double EdgeZonePx = 56.0;
    private const double RightSwipeMinDxPx = 65.0;
    private const double DownSwipeMinDyPx = 110.0;

    private bool _pointerDown;
    private float _startX;
    private float _startY;
    private float _lastX;
    private float _lastY;
    private double _pathLength;
    private TimeSpan _downAt;
    private bool _emittedMoveGesture;

    private readonly Queue<(float X, float Y, TimeSpan At)> _recentTaps = new();

    public void Reset()
    {
        _pointerDown = false;
        _emittedMoveGesture = false;
        _recentTaps.Clear();
    }

    public void OnPointerDown(float x, float y, TimeSpan now)
    {
        _pointerDown = true;
        _startX = x;
        _startY = y;
        _lastX = x;
        _lastY = y;
        _pathLength = 0.0;
        _downAt = now;
        _emittedMoveGesture = false;
    }

    public TouchGestureResult OnPointerMove(float x, float y, int width, int height, TimeSpan now)
    {
        if (!_pointerDown || _emittedMoveGesture)
        {
            return default;
        }

        double seg = Hypot(x - _lastX, y - _lastY);
        _pathLength += seg;
        _lastX = x;
        _lastY = y;

        double dx = x - _startX;
        double dy = y - _startY;
        double elapsedSec = Math.Max(0.01, (now - _downAt).TotalSeconds);

        // 1. Swipe depuis le bord droit vers la gauche
        if (_startX >= width - EdgeZonePx && dx <= -RightSwipeMinDxPx && Math.Abs(dx) > Math.Abs(dy) * 1.2)
        {
            _emittedMoveGesture = true;
            return new TouchGestureResult(TouchGestureKind.SwipeFromRightEdge, Norm(x, width), Norm(y, height));
        }

        // 2. Swipe rapide vers le bas (hors zone haute)
        if (dy >= DownSwipeMinDyPx && Math.Abs(dy) > Math.Abs(dx) * 1.5 && elapsedSec <= 0.6)
        {
            _emittedMoveGesture = true;
            return new TouchGestureResult(TouchGestureKind.SwipeDown, Norm(x, width), Norm(y, height));
        }

        return default;
    }

    public TouchGestureResult OnPointerUp(float x, float y, int width, int height, TimeSpan now)
    {
        if (!_pointerDown)
        {
            return default;
        }
        _pointerDown = false;

        if (_emittedMoveGesture)
        {
            _emittedMoveGesture = false;
            return default;
        }

        double seg = Hypot(x - _lastX, y - _lastY);
        _pathLength += seg;

        double dx = x - _startX;
        double dy = y - _startY;
        double dist = Hypot(dx, dy);
        double elapsedMs = Math.Max(1.0, (now - _downAt).TotalMilliseconds);
        double speed = _pathLength / (elapsedMs / 1000.0);

        double nx = Norm(x, width);
        double ny = Norm(y, height);

        // 1. Swipe bord droit (si pas encore déclenché au Move)
        if (_startX >= width - EdgeZonePx && dx <= -RightSwipeMinDxPx && Math.Abs(dx) > Math.Abs(dy) * 1.2)
        {
            return new TouchGestureResult(TouchGestureKind.SwipeFromRightEdge, nx, ny);
        }

        // 2. Swipe bas
        if (dy >= DownSwipeMinDyPx && Math.Abs(dy) > Math.Abs(dx) * 1.5 && elapsedMs <= 600.0)
        {
            return new TouchGestureResult(TouchGestureKind.SwipeDown, nx, ny);
        }

        // 3. Caresse (Pet) : glissement doux > 80 px, vitesse modérée
        if ((_pathLength >= PetMinDistancePx || dist >= PetMinDistancePx) && speed <= PetMaxSpeedPxPerSec)
        {
            _recentTaps.Clear();
            return new TouchGestureResult(TouchGestureKind.Pet, nx, ny);
        }

        // 4. Tap court (< 250 ms, < 25 px) ou Tapotage rapide (Tickle : 3 taps en < 900 ms)
        if (elapsedMs < TapMaxDurationMs && dist < TapMaxDistancePx && _pathLength < TapMaxDistancePx * 1.6)
        {
            while (_recentTaps.Count > 0 && (now - _recentTaps.Peek().At).TotalMilliseconds > TickleWindowMs)
            {
                _recentTaps.Dequeue();
            }

            bool closeToPrev = _recentTaps.Count == 0
                || Hypot(x - _recentTaps.Peek().X, y - _recentTaps.Peek().Y) <= TickleMaxSpreadPx;
            if (!closeToPrev)
            {
                _recentTaps.Clear();
            }

            _recentTaps.Enqueue((x, y, now));
            if (_recentTaps.Count >= 3)
            {
                _recentTaps.Clear();
                return new TouchGestureResult(TouchGestureKind.Tickle, nx, ny);
            }

            return new TouchGestureResult(TouchGestureKind.Tap, nx, ny);
        }

        return default;
    }

    private static double Hypot(double dx, double dy) => Math.Sqrt(dx * dx + dy * dy);

    private static double Norm(float v, int max) =>
        max > 0 ? Math.Clamp(v / (double)max, 0.0, 1.0) : 0.5;
}
