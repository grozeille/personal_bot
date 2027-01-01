using MuseTablet.Muse;
using System.Text.RegularExpressions;
using SkiaSharp;
using TabletApp.UI;

namespace MuseTablet.UI;

/// <summary>
/// Rendu SkiaSharp optimisé pour Intel Atom Z3745D (Dell Venue 8 Pro win-x86) :
/// - Mode visage EVE animé (par défaut) : réutilise directement FacePainter + Blink/Gaze/Expression/Sleep
///   piloté par Bob via la commande `face.set_expression` + bouche synchronisée sur la voix RMS.
/// - Mode avatar Bob (bascule bouton ou touche V) : image circulaire pré-mise à l'échelle une seule fois
///   (zéro allocation SKImage par frame, zéro dégradé logiciel plein écran).
/// </summary>
internal sealed class MuseCanvasRenderer : IDisposable
{
    private readonly object _lock = new();
    private SKImage? _cachedAvatarDisc;
    private SKImage? _overlayImage;
    private SKImage? _overlayScaledCache;
    private int _overlayScaledW;
    private int _overlayScaledH;
    private int _overlayDrawX;
    private int _overlayDrawY;
    private string? _overlayCaption;
    private TimeSpan _overlayShownAt = TimeSpan.Zero;
    private TimeSpan _overlayUntil = TimeSpan.Zero;
    private bool _overlayPinned;
    private string _cachedCaptionText = "";
    private int _cachedCaptionWidth;
    private List<string>? _cachedCaptionLines;
    private double _smoothRms;
    private double _petPulse;

    // Icones SVG (SVG Repo) parsées une fois : caca plein (evenodd), flash contour, manette Ionicons contour + boutons pleins.
    private static readonly SKPath PoopSvgPath = ParseSvgPath("M35.656 135.492C28.695 127.235 30.609 112.676 41.664 109.749C45.63 123.761 61.838 128.696 76.968 128.696C92.091 128.696 103.92 122.848 106.238 111.654C116.933 114.091 122.695 125.035 114.645 135.393C99.38 155.039 49.508 151.924 35.656 135.492ZM76.769 122.779C63.98 122.779 47.905 116.783 47.905 106.388C47.905 93.332 71.701 92.908 69.594 77.166C79.33 78.813 84.058 83.512 84.058 90.939C84.058 99.058 77.554 102.047 77.554 102.047L80.443 105.987C80.443 105.987 88.094 101.146 90.468 99.834C96.762 100.688 100.332 104.154 100.332 109.654C100.332 117.688 87.387 122.781 76.769 122.779Z", evenOdd: true);
    private static readonly SKPath FlashSvgPath = ParseSvgPath("M13 2L4.09344 12.6879C3.74463 13.1064 3.57023 13.3157 3.56756 13.4925C3.56524 13.6461 3.63372 13.7923 3.75324 13.8889C3.89073 14 4.16316 14 4.70802 14H12L11 22L19.9065 11.3121C20.2553 10.8936 20.4297 10.3539 20.4324 10.5075C20.4347 10.3539 20.3663 10.2077 20.2467 10.1111C20.1092 10 19.8368 10 19.292 10H12L13 2Z");
    private static readonly SKPath GamepadBodyPath = ParseSvgPath("M467.51,248.83c-18.4-83.18-45.69-136.24-89.43-149.17A91.5,91.5,0,0,0,352,96c-26.89,0-48.11,16-96,16s-69.15-16-96-16a99.09,99.09,0,0,0-27.2,3.66C89,112.59,61.94,165.7,43.33,248.83c-19,84.91-15.56,152,21.58,164.88,26,9,49.25-9.61,71.27-37,25-31.2,55.79-40.8,119.82-40.8s93.62,9.6,118.66,40.8c22,27.41,46.11,45.79,71.42,37.16C487.1,399.86,486.52,334.74,467.51,248.83Z");
    private static readonly SKPath GamepadButtonPath = ParseSvgPath("M336,288a20,20,0,1,1,20-19.95A20,20,0,0,1,336,288Z");
    private double _shakePulse;
    private bool _faceDown;
    private bool _ambientDark;
    private TimeSpan _ambientWakeUntil = TimeSpan.Zero;

    // Inactivité visage EVE : tête fatiguée après 45 min, endormissement après 1 h
    internal static readonly TimeSpan IdleTiredAfter = TimeSpan.FromMinutes(45);
    internal static readonly TimeSpan IdleSleepAfter = TimeSpan.FromMinutes(60);

    // Contrôleurs du visage EVE (logique pure 100 % issue de TabletApp)
    private readonly BlinkController _blink = new();
    private readonly GazeController _gaze = new();
    private readonly ExpressionController _expression = new();
    private readonly SleepController _sleep = new();
    private readonly IdleController _idle = new(IdleTiredAfter, IdleSleepAfter);
    private double _calmX;
    private double _calmY;
    private bool _wasConcentrated;
    private TimeSpan _emotionOverrideUntil = TimeSpan.Zero;
    private RobotExpression _lastAutomaticExpr = ExpressionController.DefaultFor(DateTime.Now);
    private TimeSpan _captionSetAt = TimeSpan.Zero;
    private string _captionText = "";

    // Polices & pinceaux réutilisés (zéro GC par frame)
    private readonly SKFont _nameFont = new(SKTypeface.Default, 26f);
    private readonly SKFont _statusFont = new(SKTypeface.Default, 17f);
    private readonly SKFont _captionFont = new(SKTypeface.Default, 20f);
    private readonly SKFont _iconFont = new(SKTypeface.Default, 22f);
    private readonly SKFont _smallFont = new(SKTypeface.Default, 14f);
    private readonly SKPaint _whitePaint = new() { Color = SKColors.White, IsAntialias = true };
    private readonly SKPaint _mutedPaint = new() { Color = new SKColor(175, 200, 230), IsAntialias = true };
    private readonly SKPaint _chipBgPaint = new() { Color = new SKColor(22, 32, 52, 175), IsAntialias = true };
    private readonly SKPaint _captionBgPaint = new() { Color = new SKColor(10, 14, 24, 205), IsAntialias = true };
    private readonly SKPaint _imgPaint = new() { IsAntialias = true };
    private readonly SKPaint _glowStrokePaint = new() { Style = SKPaintStyle.Stroke, IsAntialias = true };
    private readonly SKPaint _orangeStatusPaint = new() { Color = new SKColor(255, 176, 82), IsAntialias = true };
    private readonly SKColorFilter _orangeFaceFilter = SKColorFilter.CreateColorMatrix(new float[]
    {
        0.10f, 0.00f, 1.05f, 0f, 0f,
        0.00f, 0.65f, 0.02f, 0f, 0f,
        0.10f, 0.02f, 0.00f, 0f, 0f,
        0f,    0f,    0f,    1f, 0f,
    });
    private readonly SKPaint _orangeFacePaint = new();

    public MuseCanvasRenderer()
    {
        _orangeFacePaint.ColorFilter = _orangeFaceFilter;
    }

    public bool IsPaired { get; set; }
    /// <summary>Aperçu local (--preview-emotion) : dessine le visage même non appairé (test sans compte Muse).</summary>
    public bool PreviewMode { get; set; }
    public bool IsOnline { get; set; }
    public bool UseEveFace { get; set; } = true;
    public bool HasPendingAnnouncement { get; set; }
    /// <summary>Pensée en attente (bulle « … » sur le visage, spec réflexe §5.2 ; tap dédié dans le Form).</summary>
    public bool HasPendingThought { get; set; }
    public int InboxCount { get; set; }
    public string MuseName { get; set; } = "Patate";
    public string StatusText { get; set; } = "Connexion à Muse…";
    public string StateDirectory { get; set; } = "";
    public MuseCallState CallState { get; set; } = MuseCallState.Idle;
    public bool IsListeningActive { get; set; }
    public bool IsSinging { get; set; }
    public bool IsSingBuffering { get; set; }
    public MouthOverride? SingMouthOverride { get; set; }
    public RobotExpression? SingExpressionOverride { get; set; }
    public string SingLyricText { get; set; } = "";
    public double TargetRms { get; set; }
    public UnoTableState? UnoTable { get; set; }

    public string CaptionText
    {
        get => _captionText;
        set
        {
            _captionText = value ?? "";
            _captionSetAt = TimeSpan.Zero; // horodaté au prochain Draw
        }
    }

    public RobotExpression CurrentExpression => _expression.Current;
    public bool IsSleeping => !_sleep.IsAwake;
    public bool IsIdleTired => _idle.IsTiredShown;
    public bool PresenceHeld { get; set; }

    public bool HasOverlayImage
    {
        get { lock (_lock) return _overlayImage is not null; }
    }

    public bool IsOverlayPinned
    {
        get { lock (_lock) return _overlayImage is not null && _overlayPinned; }
    }

    public bool SetOverlayImage(byte[] imageBytes, string? caption, TimeSpan now, double durationSeconds = 12.0, bool keepOpen = false)
    {
        if (imageBytes is not { Length: > 0 }) return false;
        try
        {
            using SKBitmap? decoded = SKBitmap.Decode(imageBytes);
            if (decoded is null || decoded.Width <= 0 || decoded.Height <= 0) return false;
            SKImage snap = SKImage.FromBitmap(decoded);
            bool pinned = keepOpen || durationSeconds <= 0.0;
            lock (_lock)
            {
                _overlayImage?.Dispose();
                _overlayImage = snap;
                _overlayScaledCache?.Dispose();
                _overlayScaledCache = null;
                _overlayScaledW = 0;
                _overlayScaledH = 0;
                _overlayCaption = string.IsNullOrWhiteSpace(caption) ? null : caption.Trim();
                _overlayShownAt = now;
                _overlayPinned = pinned;
                _overlayUntil = pinned
                    ? TimeSpan.MaxValue
                    : now + TimeSpan.FromSeconds(Math.Clamp(durationSeconds, 3.0, 120.0));
            }
            WakeUp(now);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void ClearOverlayImage()
    {
        lock (_lock)
        {
            _overlayImage?.Dispose();
            _overlayImage = null;
            _overlayScaledCache?.Dispose();
            _overlayScaledCache = null;
            _overlayScaledW = 0;
            _overlayScaledH = 0;
            _overlayCaption = null;
            _overlayPinned = false;
            _overlayShownAt = TimeSpan.Zero;
            _overlayUntil = TimeSpan.Zero;
        }
    }

    public void ExtendOverlayImage(TimeSpan now, double extraSeconds = 12.0, string? caption = null, bool pin = false)
    {
        lock (_lock)
        {
            if (_overlayImage is null) return;
            if (pin) _overlayPinned = true;
            _overlayUntil = _overlayPinned
                ? TimeSpan.MaxValue
                : now + TimeSpan.FromSeconds(Math.Clamp(extraSeconds, 4.0, 120.0));
            if (!string.IsNullOrWhiteSpace(caption))
            {
                _overlayCaption = caption.Trim();
            }
        }
    }

    public void SetAvatarBytes(byte[]? imageBytes)
    {
        SKImage? prepared = null;
        if (imageBytes is { Length: > 0 })
        {
            try
            {
                using SKBitmap? decoded = SKBitmap.Decode(imageBytes);
                if (decoded is not null && decoded.Width > 0 && decoded.Height > 0)
                {
                    prepared = BuildCircularAvatarCache(decoded, diameter: 360);
                }
            }
            catch
            {
                prepared = null;
            }
        }
        lock (_lock)
        {
            _cachedAvatarDisc?.Dispose();
            _cachedAvatarDisc = prepared;
        }
    }

    public bool SetEmotionFromMuse(string emotion, TimeSpan now, double holdSeconds = 15.0)
    {
        if (!TryResolveExpression(emotion, out RobotExpression expr))
        {
            return false;
        }
        _sleep.WakeUp(now);
        _idle.NotifyActivity(now);
        _expression.SetExpression(expr, now);
        _emotionOverrideUntil = now + TimeSpan.FromSeconds(holdSeconds);
        return true;
    }

    internal static bool TryResolveExpression(string? emotion, out RobotExpression expr)
    {
        if (string.IsNullOrWhiteSpace(emotion))
        {
            expr = RobotExpression.Neutral;
            return false;
        }
        if (ExpressionController.TryParse(emotion, out expr))
        {
            return true;
        }
        string mapped = emotion.Trim().ToLowerInvariant() switch
        {
            "sad" or "triste" or "deçu" or "decu" or "déçu" or "ennui" or "fatigué" or "fatigue" => "tired",
            "fâché" or "fache" or "colère" or "colere" or "énervé" or "enerve" or "méchant" or "mechant" or "grumpy" or "mad" => "mean",
            "content" or "heureux" or "joie" or "sourire" or "smile" or "excited" or "excité" or "excite" => "happy",
            "rire" or "rigole" or "mdr" or "hilarious" or "funny" or "giggle" => "laugh",
            "amour" or "amoureux" or "coeur" or "cœur" or "cute" or "heart" or "kiss" => "love",
            "clin" or "clin d'oeil" or "clin d'œil" or "clindoeil" or "playful" or "mischievous" => "wink",
            "choqué" or "choque" or "surpris" or "surprise" or "wow" or "amazed" or "scared" or "peur" => "shocked",
            "réfléchit" or "reflechit" or "pense" or "curious" or "curieux" or "confused" or "confus" or "hmm" => "thinking",
            "étourdi" or "etourdi" or "vertige" or "fou" or "crazy" or "silly" => "dizzy",
            "dort" or "dodo" or "sommeil" or "endormi" or "sleeping" => "sleep",
            "mort" or "ko" or "dead" => "dead",
            "occupé" or "occupe" or "travaille" or "loading" => "busy",
            "neutre" or "normal" or "calme" or "calm" => "neutral",
            _ => "",
        };
        return mapped.Length > 0 && ExpressionController.TryParse(mapped, out expr);
    }

    public void WakeUp(TimeSpan now)
    {
        _sleep.WakeUp(now);
        _idle.NotifyActivity(now);
        if (_ambientDark)
        {
            _ambientWakeUntil = now + TimeSpan.FromSeconds(15.0);
        }
    }

    public void SetAmbientDark(bool dark, TimeSpan now)
    {
        _ambientDark = dark;
        if (dark)
        {
            _ambientWakeUntil = TimeSpan.Zero;
            if (CallState == MuseCallState.Idle && !_faceDown && now >= _emotionOverrideUntil)
            {
                _sleep.FallAsleep(now);
            }
        }
        else if (!_faceDown)
        {
            _sleep.WakeUp(now);
            _idle.NotifyActivity(now);
            _expression.SetExpression(RobotExpression.Happy, now);
            _emotionOverrideUntil = now + TimeSpan.FromSeconds(2.0);
        }
    }

    public void TriggerPet(TimeSpan now)
    {
        _petPulse = 1.0;
        _sleep.WakeUp(now);
        _idle.NotifyActivity(now);
        _expression.SetExpression(RobotExpression.Love, now);
        _emotionOverrideUntil = now + TimeSpan.FromSeconds(2.5);
    }

    public void TriggerTickle(TimeSpan now)
    {
        _petPulse = 1.0;
        _sleep.WakeUp(now);
        _idle.NotifyActivity(now);
        _expression.SetExpression(RobotExpression.Laugh, now);
        _emotionOverrideUntil = now + TimeSpan.FromSeconds(2.8);
    }

    public void TriggerShake(TimeSpan now)
    {
        _shakePulse = 1.0;
        _sleep.WakeUp(now);
        _idle.NotifyActivity(now);
        _expression.SetExpression(RobotExpression.Dizzy, now);
        _emotionOverrideUntil = now + TimeSpan.FromSeconds(2.4);
    }

    public void SetFaceDown(bool faceDown, TimeSpan now)
    {
        _faceDown = faceDown;
        if (faceDown)
        {
            _expression.SetExpression(RobotExpression.Sleep, now);
            _emotionOverrideUntil = TimeSpan.MaxValue;
        }
        else
        {
            _emotionOverrideUntil = TimeSpan.Zero;
            _sleep.WakeUp(now);
            _idle.NotifyActivity(now);
            _expression.SetExpression(ExpressionController.DefaultFor(DateTime.Now), now);
        }
    }

    public static SKRect QuitButtonRect() => new(16f, 16f, 68f, 68f);
    public static SKRect StopSingButtonRect() => new(108f, 16f, 224f, 68f);
    public static SKRect InboxButtonRect(int width) => new(width - 196f, 16f, width - 144f, 68f);
    public static SKRect PhotoButtonRect(int width) => new(width - 132f, 16f, width - 80f, 68f);
    public static SKRect SettingsButtonRect(int width) => new(width - 68f, 16f, width - 16f, 68f);
    public static SKRect GamesButtonRect(int width) => new(width - 260f, 16f, width - 208f, 68f);
    public static SKRect SpotifyButtonRect(int width) => new(width - 324f, 16f, width - 272f, 68f);
    public static SKRect HungerNeedRect(int width) => new(width - 68f, 84f, width - 16f, 136f);
    public static SKRect BathroomNeedRect(int width) => new(width - 68f, 148f, width - 16f, 200f);
    /// <summary>Zone tactile généreuse de la bulle de pensée (coin haut-gauche, sous le bouton ×).</summary>
    public static SKRect ThoughtButtonRect() => new(16f, 76f, 72f, 132f);
    public static SKRect CloseOverlayButtonRect(int width) => new(width - 244f, 16f, width - 144f, 68f);
    public static SKRect PrintOverlayButtonRect(int width) => new(width - 134f, 16f, width - 16f, 68f);
    public static SKRect ColoringOverlayButtonRect(int width) => new(width - 390f, 16f, width - 254f, 68f);

    public MuseSettingsPanel SettingsPanel { get; } = new();
    public bool SettingsOpen { get; set; }

    /// <summary>Faim (à partir de midi, non nourri aujourd'hui) : affiche l'éclair unique en colonne droite.</summary>
    public bool HungerActive { get; set; }

    /// <summary>Envie de toilette (échéance +30 min après le repas) : affiche l'icône toilette en colonne droite.</summary>
    public bool BathroomActive { get; set; }

    /// <summary>Si dans le futur, garde le visage de Patate heureux (Happy) au repos (ex. 10 min après un repas ou toilette).</summary>
    public DateTime HappyUntilUtc { get; set; } = DateTime.MinValue;

    public void Draw(SKCanvas canvas, int width, int height, double timeSec, double dtSec)
    {
        TimeSpan now = TimeSpan.FromSeconds(timeSec);
        _smoothRms += (TargetRms - _smoothRms) * Math.Min(1.0, dtSec * 14.0);
        _petPulse = Math.Max(0.0, _petPulse - dtSec * 1.4);
        _shakePulse = Math.Max(0.0, _shakePulse - dtSec * 1.1);

        if (!string.IsNullOrEmpty(_captionText) && _captionSetAt == TimeSpan.Zero)
        {
            _captionSetAt = now;
        }
        // Efface automatiquement les sous-titres 12 s après la fin de parole en mode Idle
        if (!string.IsNullOrEmpty(_captionText)
            && CallState == MuseCallState.Idle
            && _captionSetAt != TimeSpan.Zero
            && (now - _captionSetAt).TotalSeconds > 12.0)
        {
            _captionText = "";
        }

        if (SettingsOpen)
        {
            SettingsPanel.Draw(canvas, width, height);
            return;
        }

        if (!IsPaired && !PreviewMode)
        {
            canvas.Clear(new SKColor(10, 14, 24));
            DrawUnpairedGuide(canvas, width, height);
            DrawTopChrome(canvas, width, timeSec);
            return;
        }

        if (TryDrawOverlayImage(canvas, width, height, now, timeSec))
        {
            DrawTopChrome(canvas, width, timeSec);
            return;
        }

        if (UnoTable is { } unoTable)
        {
            UnoTablePainter.DrawTable(canvas, width, height, unoTable);
            if (CallState == MuseCallState.Listening || IsListeningActive)
            {
                DrawFastBorderGlow(canvas, width, height, VoiceGlow.Listening, timeSec);
            }
        }
        else if (UseEveFace)
        {
            DrawEveFace(canvas, width, height, now, timeSec, dtSec);
        }
        else
        {
            DrawBobAvatar(canvas, width, height, timeSec);
        }

        // Sous-titres temps réel (captions ou paroles karaoké pendant la chanson)
        if (!string.IsNullOrWhiteSpace(_captionText))
        {
            DrawCaptions(canvas, width, height, _captionText);
        }
        else if (IsSinging && !string.IsNullOrWhiteSpace(SingLyricText))
        {
            DrawCaptions(canvas, width, height, SingLyricText);
        }
        else if (CallState != MuseCallState.Idle || !IsOnline || HasPendingAnnouncement || IsSinging)
        {
            // Barre de statut discrète quand actif, en connexion, en mode chanson ou avec une annonce orange en attente
            SKPaint statusPaint = HasPendingAnnouncement && CallState == MuseCallState.Idle ? _orangeStatusPaint : _mutedPaint;
            canvas.DrawText(SanitizeSingleLine(StatusText), width * 0.5f, height - 26f, SKTextAlign.Center, _statusFont, statusPaint);
        }

        DrawTopChrome(canvas, width, timeSec);
    }

    private void DrawEveFace(SKCanvas canvas, int width, int height, TimeSpan now, double timeSec, double dtSec)
    {
        bool active = IsSinging || CallState is MuseCallState.Listening or MuseCallState.Working or MuseCallState.Speaking or MuseCallState.Connecting;
        bool pendingOrange = HasPendingAnnouncement && CallState == MuseCallState.Idle && !_faceDown && !_ambientDark;
        if (active || pendingOrange)
        {
            _sleep.WakeUp(now);
            _idle.NotifyActivity(now);
        }

        // Expression automatique selon l'état si Bob n'a pas posé d'expression explicite
        if (!_faceDown && now >= _emotionOverrideUntil)
        {
            RobotExpression desired = pendingOrange
                ? RobotExpression.Shocked
                : CallState switch
                {
                    MuseCallState.Working => RobotExpression.Thinking,
                    MuseCallState.Connecting => RobotExpression.Thinking,
                    MuseCallState.Error => RobotExpression.Shocked,
                    _ => IsSinging && SingExpressionOverride is { } singExpr
                        ? singExpr
                        : (DateTime.UtcNow < HappyUntilUtc ? RobotExpression.Happy : ExpressionController.DefaultFor(DateTime.Now)),
                };
            if (desired != _lastAutomaticExpr || (_expression.Current != desired && _sleep.IsAwake && _expression.Current != RobotExpression.Tired))
            {
                _lastAutomaticExpr = desired;
                if (_sleep.IsAwake)
                {
                    _expression.SetExpression(desired, now);
                }
            }
        }

        bool busy = active || pendingOrange || _faceDown || now < _emotionOverrideUntil;
        if (!busy && _sleep.IsAwake)
        {
            if (_ambientDark && now >= _ambientWakeUntil)
            {
                _sleep.FallAsleep(now);
            }
            else
            {
                if (_idle.PollTired(now, PresenceHeld))
                {
                    _expression.SetExpression(RobotExpression.Tired, now);
                }
                if (_idle.SleepDue(now, PresenceHeld))
                {
                    _sleep.FallAsleep(now);
                }
            }
        }

        _sleep.Update(now);
        _expression.Update(now);

        double open;
        double gazeX = 0;
        double gazeY = 0;
        MouthOverride? mouthOverride = null;

        bool concentrated = CallState is MuseCallState.Listening or MuseCallState.Speaking;
        if (_sleep.IsAwake)
        {
            if (concentrated)
            {
                if (!_wasConcentrated)
                {
                    _calmX = _gaze.X;
                    _calmY = _gaze.Y;
                    _wasConcentrated = true;
                }
                double k = Math.Min(1.0, Math.Max(0.0, dtSec) * 6.0);
                _calmX += (0 - _calmX) * k;
                _calmY += (0 - _calmY) * k;
                gazeX = _calmX;
                gazeY = _calmY;
                open = 1.0;
            }
            else
            {
                _wasConcentrated = false;
                _blink.Update(now);
                _gaze.Update(now);
                gazeX = _gaze.X;
                gazeY = _gaze.Y;
                open = FacePainter.Blinks(_expression.Current) ? _blink.OpenAmount : 1.0;
            }
        }
        else if (_sleep.Current == SleepController.State.Waking)
        {
            open = _sleep.EyeOpen;
            mouthOverride = new MouthOverride(RobotExpression.Sleep, 1.0);
        }
        else if (_sleep.Current == SleepController.State.Yawning)
        {
            open = 1.0;
            mouthOverride = new MouthOverride(RobotExpression.Shocked, Math.Max(0.08, _sleep.MouthOpen));
        }
        else
        {
            open = 1.0;
            _expression.SetExpression(RobotExpression.Sleep, now);
        }

        // Bouche synchronisée sur la voix RMS de Bob quand il parle, ou sur la chanson « La Patate »
        if (mouthOverride is null && _sleep.IsAwake)
        {
            if (CallState == MuseCallState.Speaking)
            {
                double mouthOpen = Math.Clamp(0.22 + _smoothRms * 1.15, 0.15, 1.0);
                mouthOverride = new MouthOverride(RobotExpression.Laugh, mouthOpen);
            }
            else if (IsSinging && SingMouthOverride is { } singMouth)
            {
                mouthOverride = singMouth;
            }
        }

        bool showListeningGlow = CallState == MuseCallState.Listening || IsListeningActive;

        // Légère secousse horizontale sur shake
        float shakeX = (float)(Math.Sin(timeSec * 36.0) * _shakePulse * 14.0);
        if (Math.Abs(shakeX) > 0.2f)
        {
            canvas.Save();
            canvas.Translate(shakeX, 0);
        }

        // enableGlow: false évite le SKMaskFilter.CreateBlur(26f) logiciel sur chaque œil/bouche
        // (~120 % CPU sur Atom Z3745D) tout en gardant un visage EVE net et le halo vectoriel rapide.
        if (pendingOrange)
        {
            canvas.SaveLayer(_orangeFacePaint);
        }

        FacePainter.DrawFace(
            canvas, width, height,
            open, gazeX, gazeY, _sleep.Yawn, timeSec,
            _expression.Current, _expression.Previous, _expression.Progress,
            mouthOverride, _sleep.IsAwake,
            enableGlow: false, updateAvailable: false, glow: VoiceGlow.None, busyDots: false);

        if (pendingOrange)
        {
            canvas.Restore();
        }

        if (Math.Abs(shakeX) > 0.2f)
        {
            canvas.Restore();
        }

        if (showListeningGlow)
        {
            DrawFastBorderGlow(canvas, width, height, VoiceGlow.Listening, timeSec);
        }
        else if (pendingOrange)
        {
            DrawFastBorderGlow(canvas, width, height, VoiceGlow.Listening, timeSec, new SKColor(255, 148, 24));
        }

        if (HasPendingThought)
        {
            DrawThoughtBubble(canvas, timeSec);
        }

        if (_petPulse > 0.05)
        {
            DrawPetSparkles(canvas, width * 0.5f, height * 0.45f, Math.Min(width, height) * 0.30f, _petPulse, timeSec);
        }
    }

    /// <summary>Bulle de pensée discrète (cyan du visage, pulsation très lente, aucun clignotement agressif).</summary>
    private void DrawThoughtBubble(SKCanvas canvas, double timeSec)
    {
        SKRect zone = ThoughtButtonRect();
        var rect = new SKRect(zone.Left + 5f, zone.Top + 6f, zone.Right - 5f, zone.Bottom - 14f);
        double pulse = 0.78 + 0.22 * Math.Sin(timeSec * 1.6);
        byte alpha = (byte)Math.Clamp(Math.Round(255.0 * pulse), 120, 255);
        using var fill = new SKPaint { IsAntialias = true, Color = new SKColor(22, 32, 52, 205) };
        using var stroke = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 3f, Color = new SKColor(142, 220, 233, alpha) };
        using var dot = new SKPaint { IsAntialias = true, Color = new SKColor(142, 220, 233, alpha) };
        canvas.DrawRoundRect(rect, 14f, 14f, fill);
        canvas.DrawRoundRect(rect, 14f, 14f, stroke);
        // Petite queue de bulle en bas à gauche.
        using var tailPath = new SKPath();
        tailPath.MoveTo(rect.Left + 10f, rect.Bottom - 2f);
        tailPath.LineTo(rect.Left + 4f, rect.Bottom + 9f);
        tailPath.LineTo(rect.Left + 24f, rect.Bottom - 2f);
        tailPath.Close();
        canvas.DrawPath(tailPath, fill);
        float cy = (rect.Top + rect.Bottom) * 0.5f;
        float cx = (rect.Left + rect.Right) * 0.5f;
        foreach (float dx in new[] { -12f, 0f, 12f })
        {
            canvas.DrawCircle(cx + dx, cy, 4.2f, dot);
        }
    }

    private void DrawFastBorderGlow(SKCanvas canvas, int width, int height, VoiceGlow glow, double timeSeconds, SKColor? customColor = null)
    {
        // Halo néon multi-passes sans flou gaussien plein écran (< 0,5 ms CPU sur Atom Z3745D).
        double breathe = glow == VoiceGlow.Thinking
            ? 0.5 + 0.5 * Math.Sin(timeSeconds * Math.PI * 2.0)
            : 0.72 + 0.28 * Math.Sin(timeSeconds * Math.PI * 1.4);

        float baseStroke = Math.Max(4f, Math.Min(width, height) * 0.012f) * (float)(0.75 + 0.55 * breathe);
        SKColor baseColor = customColor ?? (glow == VoiceGlow.Thinking
            ? new SKColor(142, 220, 233)
            : new SKColor(58, 225, 255));

        // 5 passes concentriques décroissantes en largeur et croissantes en opacité = dégradé doux sans blur
        ReadOnlySpan<(float WidthMul, byte Alpha)> passes = stackalloc (float, byte)[]
        {
            (3.4f, 18),
            (2.5f, 34),
            (1.75f, 58),
            (1.15f, 95),
            (0.55f, 155),
        };

        float inset = Math.Max(10f, baseStroke * 1.6f);
        var rect = new SKRect(inset, inset, width - inset, height - inset);
        foreach (var (mul, alpha) in passes)
        {
            _glowStrokePaint.StrokeWidth = baseStroke * mul;
            _glowStrokePaint.Color = baseColor.WithAlpha((byte)(alpha * (0.65 + 0.35 * breathe)));
            canvas.DrawRoundRect(rect, 22f, 22f, _glowStrokePaint);
        }
    }

    private void DrawBobAvatar(SKCanvas canvas, int width, int height, double timeSec)
    {
        // Fond uni ultra-rapide (zéro dégradé logiciel sur 1M de pixels à chaque frame)
        canvas.Clear(new SKColor(10, 14, 24));

        float cx = width * 0.5f;
        float cy = height * 0.43f;
        float baseR = Math.Min(width, height) * 0.27f;

        float breath = 1.0f + (float)Math.Sin(timeSec * 2.1) * 0.015f;
        float rmsBoost = CallState == MuseCallState.Speaking ? (float)(_smoothRms * 0.085) : 0f;
        float petBoost = (float)(Math.Sin(_petPulse * Math.PI) * 0.075);
        float shakeX = (float)(Math.Sin(timeSec * 36.0) * _shakePulse * 14.0);
        float r = baseR * (breath + rmsBoost + petBoost);

        DrawStateRing(canvas, cx + shakeX, cy, r, timeSec);

        SKImage? disc;
        lock (_lock) { disc = _cachedAvatarDisc; }
        if (disc is not null)
        {
            var dst = new SKRect(cx + shakeX - r, cy - r, cx + shakeX + r, cy + r);
            canvas.DrawImage(disc, dst, new SKSamplingOptions(SKFilterMode.Linear), _imgPaint);
        }
        else
        {
            using var fallback = new SKPaint { Color = new SKColor(46, 98, 200), IsAntialias = true };
            canvas.DrawCircle(cx + shakeX, cy, r, fallback);
        }

        if (_petPulse > 0.05)
        {
            DrawPetSparkles(canvas, cx, cy, r, _petPulse, timeSec);
        }

        float textY = cy + baseR + 46f;
        canvas.DrawText(MuseName, cx, textY, SKTextAlign.Center, _nameFont, _whitePaint);
    }

    private void DrawStateRing(SKCanvas canvas, float cx, float cy, float r, double time)
    {
        SKColor color = CallState switch
        {
            MuseCallState.Connecting => new SKColor(90, 195, 255),
            MuseCallState.Listening => new SKColor(38, 225, 255),
            MuseCallState.Working => new SKColor(255, 192, 62),
            MuseCallState.Speaking => new SKColor(125, 175, 255),
            MuseCallState.Error => new SKColor(255, 95, 95),
            _ => new SKColor(85, 120, 215),
        };

        float glowExtra = CallState == MuseCallState.Speaking
            ? 14f + (float)(_smoothRms * 28.0)
            : (CallState == MuseCallState.Listening ? 14f + (float)Math.Sin(time * 4.0) * 6f : 8f);

        using var outer = new SKPaint
        {
            Color = color.WithAlpha(65),
            Style = SKPaintStyle.Stroke,
            StrokeWidth = glowExtra,
            IsAntialias = true,
        };
        canvas.DrawCircle(cx, cy, r + glowExtra * 0.5f + 4f, outer);

        using var ring = new SKPaint
        {
            Color = color.WithAlpha(225),
            Style = SKPaintStyle.Stroke,
            StrokeWidth = CallState == MuseCallState.Speaking ? 5.5f + (float)(_smoothRms * 4.0) : 4f,
            IsAntialias = true,
        };
        canvas.DrawCircle(cx, cy, r + 5f, ring);

        if (CallState is MuseCallState.Working or MuseCallState.Connecting)
        {
            using var orb = new SKPaint { Color = color, IsAntialias = true };
            for (int i = 0; i < 3; i++)
            {
                double a = time * 3.4 + i * (Math.PI * 2.0 / 3.0);
                canvas.DrawCircle(cx + (float)Math.Cos(a) * (r + 18f), cy + (float)Math.Sin(a) * (r + 18f), 7f, orb);
            }
        }
    }

    private static SKImage BuildCircularAvatarCache(SKBitmap source, int diameter)
    {
        var info = new SKImageInfo(diameter, diameter, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        SKCanvas c = surface.Canvas;
        c.Clear(SKColors.Transparent);

        using var pb = new SKPathBuilder();
        pb.AddCircle(diameter * 0.5f, diameter * 0.5f, diameter * 0.5f);
        using SKPath clip = pb.Detach();
        c.ClipPath(clip, SKClipOperation.Intersect, true);

        float scale = Math.Max((float)diameter / source.Width, (float)diameter / source.Height);
        float dw = source.Width * scale;
        float dh = source.Height * scale;
        var dst = new SKRect((diameter - dw) * 0.5f, (diameter - dh) * 0.5f, (diameter + dw) * 0.5f, (diameter + dh) * 0.5f);

        using SKImage srcImg = SKImage.FromBitmap(source);
        using var paint = new SKPaint { IsAntialias = true };
        c.DrawImage(srcImg, dst, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear), paint);
        return surface.Snapshot();
    }

    private static void DrawPetSparkles(SKCanvas canvas, float cx, float cy, float r, double pulse, double time)
    {
        using var pink = new SKPaint { Color = new SKColor(255, 115, 175, (byte)(pulse * 220)), IsAntialias = true };
        for (int i = 0; i < 6; i++)
        {
            double a = i * (Math.PI / 3.0) + time * 1.2;
            float dist = r + 18f + (float)((1.0 - pulse) * 48.0);
            canvas.DrawCircle(cx + (float)Math.Cos(a) * dist, cy + (float)Math.Sin(a) * dist, 7f * (float)pulse, pink);
        }
    }

    private void DrawCaptions(SKCanvas canvas, int width, int height, string text)
    {
        List<string> lines;
        if (_cachedCaptionLines is not null
            && string.Equals(text, _cachedCaptionText, StringComparison.Ordinal)
            && width == _cachedCaptionWidth)
        {
            lines = _cachedCaptionLines;
        }
        else
        {
            string cleaned = StripMarkdownForCaption(text);
            if (cleaned.Length > 260) cleaned = "…" + cleaned[^259..];
            lines = WrapText(cleaned, _captionFont, width - 110f, maxLines: 3);
            _cachedCaptionText = text;
            _cachedCaptionWidth = width;
            _cachedCaptionLines = lines;
        }
        if (lines.Count == 0) return;
        float boxH = 22f + lines.Count * 26f;
        var rect = new SKRect(36f, height - boxH - 18f, width - 36f, height - 18f);
        canvas.DrawRoundRect(rect, 16f, 16f, _captionBgPaint);

        for (int i = 0; i < lines.Count; i++)
        {
            canvas.DrawText(lines[i], width * 0.5f, rect.Top + 29f + i * 26f, SKTextAlign.Center, _captionFont, _whitePaint);
        }
    }

    private static readonly Regex MdImageOrLinkRegex = new(@"!?\[([^\]]+)\]\([^)]*\)", RegexOptions.Compiled);
    private static readonly Regex MdHeadingRegex = new(@"(?m)^\s*#{1,6}\s+", RegexOptions.Compiled);
    private static readonly Regex MdQuoteRegex = new(@"(?m)^\s*>\s?", RegexOptions.Compiled);
    private static readonly Regex MdBulletRegex = new(@"(?m)^\s*[-*+]\s+", RegexOptions.Compiled);
    private static readonly Regex MdCodeFenceRegex = new(@"```[a-zA-Z0-9_-]*\s*", RegexOptions.Compiled);
    private static readonly Regex MdBoldItalicStarRegex = new(@"\*{2,3}(.+?)\*{2,3}", RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex MdBoldUnderscoreRegex = new(@"__(.+?)__", RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex MdStrikeRegex = new(@"~~(.+?)~~", RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex MdItalicStarRegex = new(@"(?<!\w)\*(?!\s)(.+?)(?<!\s)\*(?!\w)", RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex MdItalicUnderscoreRegex = new(@"(?<!\w)_(?!\s)(.+?)(?<!\s)_(?!\w)", RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex MdDanglingEmphasisRegex = new(@"(\*{2,3}|__|~~|`)", RegexOptions.Compiled);

    /// <summary>
    /// Retire la syntaxe Markdown (gras, italique, code, titres, liens, puces) pour un affichage propre en sous-titres,
    /// y compris sur les fragments en cours de streaming où une balise ** n'est pas encore refermée.
    /// </summary>
    internal static string StripMarkdownForCaption(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        string s = text.Replace("\r\n", "\n").Replace('\r', '\n');
        s = MdCodeFenceRegex.Replace(s, "");
        s = MdImageOrLinkRegex.Replace(s, "$1");
        s = MdHeadingRegex.Replace(s, "");
        s = MdQuoteRegex.Replace(s, "");
        s = MdBulletRegex.Replace(s, "• ");
        s = MdBoldItalicStarRegex.Replace(s, "$1");
        s = MdBoldUnderscoreRegex.Replace(s, "$1");
        s = MdStrikeRegex.Replace(s, "$1");
        s = MdItalicStarRegex.Replace(s, "$1");
        s = MdItalicUnderscoreRegex.Replace(s, "$1");
        s = MdDanglingEmphasisRegex.Replace(s, "");
        return s.Trim();
    }

    private void DrawUnpairedGuide(SKCanvas canvas, int width, int height)
    {
        float cx = width * 0.5f;
        float cy = height * 0.46f;
        float cardW = Math.Min(width - 80f, 760f);
        float cardH = 320f;
        var card = new SKRect(cx - cardW * 0.5f, cy - cardH * 0.5f, cx + cardW * 0.5f, cy + cardH * 0.5f);

        using var cardBg = new SKPaint { Color = new SKColor(16, 24, 42, 235), IsAntialias = true };
        using var border = new SKPaint { Color = new SKColor(75, 195, 255), Style = SKPaintStyle.Stroke, StrokeWidth = 2.5f, IsAntialias = true };
        canvas.DrawRoundRect(card, 22f, 22f, cardBg);
        canvas.DrawRoundRect(card, 22f, 22f, border);

        float y = card.Top + 56f;
        canvas.DrawText("MuseTablet — Appairage requis (1 seule fois)", cx, y, SKTextAlign.Center, _nameFont, _whitePaint);
        y += 50f;
        canvas.DrawText("1. Lancez .\\Appairer-MuseWsl.cmd sur le PC fixe", card.Left + 36f, y, SKTextAlign.Left, _statusFont, _mutedPaint);
        y += 38f;
        canvas.DrawText("2. Copiez identity.json et pairing.json dans :", card.Left + 36f, y, SKTextAlign.Left, _statusFont, _mutedPaint);
        y += 32f;
        canvas.DrawText(StateDirectory, card.Left + 46f, y, SKTextAlign.Left, _smallFont, _whitePaint);
        y += 44f;
        canvas.DrawText("Puis appuyez sur ↻ en haut à droite (ou touche R).", cx, y, SKTextAlign.Center, _statusFont, _whitePaint);
    }

    private static SKPath ParseSvgPath(string pathData, bool evenOdd = false)
    {
        var path = SKPath.ParseSvgPathData(pathData);
        if (evenOdd) path.FillType = SKPathFillType.EvenOdd;
        return path;
    }

    /// <summary>Dessine une icône SVG (coordonnées source) centrée dans la cible, en conservant les proportions.</summary>
    private static void DrawSvgIcon(SKCanvas canvas, SKRect target, SKRect source, Action draw)
    {
        float scale = Math.Min(target.Width / source.Width, target.Height / source.Height);
        canvas.Save();
        canvas.Translate(target.MidX, target.MidY);
        canvas.Scale(scale, scale);
        canvas.Translate(-source.MidX, -source.MidY);
        draw();
        canvas.Restore();
    }

    private void DrawTopChrome(SKCanvas canvas, int width, double timeSec = 0.0)
    {
        using var iconStroke = new SKPaint
        {
            Color = SKColors.White,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 2.6f,
            StrokeCap = SKStrokeCap.Round,
            StrokeJoin = SKStrokeJoin.Round,
            IsAntialias = true,
        };

        // Bouton quitter (× vectoriel propre)
        SKRect quit = QuitButtonRect();
        canvas.DrawRoundRect(quit, 14f, 14f, _chipBgPaint);
        float qx = quit.MidX;
        float qy = quit.MidY;
        const float qr = 8.5f;
        canvas.DrawLine(qx - qr, qy - qr, qx + qr, qy + qr, iconStroke);
        canvas.DrawLine(qx + qr, qy - qr, qx - qr, qy + qr, iconStroke);

        // Pastille d'état en ligne discrète à côté de ×
        using var dotPaint = new SKPaint
        {
            Color = IsOnline ? new SKColor(72, 220, 130) : new SKColor(235, 175, 65),
            IsAntialias = true,
        };
        canvas.DrawCircle(quit.Right + 16f, quit.MidY, 5.5f, dotPaint);

        // Bouton contextuel « Arrêter » quand Patate chante en arrière-plan Spotify
        if (IsPaired && !HasOverlayImage && IsSinging)
        {
            SKRect stopBtn = StopSingButtonRect();
            using var stopBg = new SKPaint { Color = new SKColor(185, 58, 68, 225), IsAntialias = true };
            canvas.DrawRoundRect(stopBtn, 14f, 14f, stopBg);
            using var stopIcon = new SKPaint { Color = SKColors.White, Style = SKPaintStyle.Fill, IsAntialias = true };
            canvas.DrawRoundRect(new SKRect(stopBtn.Left + 16f, stopBtn.MidY - 7f, stopBtn.Left + 30f, stopBtn.MidY + 7f), 2.5f, 2.5f, stopIcon);
            canvas.DrawText("Arrêter", stopBtn.Left + 40f, stopBtn.MidY + 5f, SKTextAlign.Left, _smallFont, _whitePaint);
        }

        // Bouton contextuel « Fermer / Ranger Uno » + bouton « Imprimer » sur une image plein écran
        if (HasOverlayImage || UnoTable is not null)
        {
            SKRect closeOverlay = CloseOverlayButtonRect(width);
            canvas.DrawRoundRect(closeOverlay, 14f, 14f, _chipBgPaint);
            string closeLabel = HasOverlayImage ? "Fermer" : "Ranger Uno";
            canvas.DrawText(closeLabel, closeOverlay.MidX, closeOverlay.MidY + 5f, SKTextAlign.Center, _smallFont, _whitePaint);
        }

        if (HasOverlayImage)
        {
            SKRect colorBtn = ColoringOverlayButtonRect(width);
            using var colorBg = new SKPaint { Color = new SKColor(92, 54, 148, 225), IsAntialias = true };
            canvas.DrawRoundRect(colorBtn, 14f, 14f, colorBg);
            // Mini icône crayon vectorielle à gauche du libellé « Coloriage »
            float cx = colorBtn.Left + 21f;
            float cy = colorBtn.MidY;
            canvas.DrawLine(cx - 7f, cy + 7f, cx + 6f, cy - 6f, iconStroke);
            canvas.DrawLine(cx + 3f, cy - 9f, cx + 9f, cy - 3f, iconStroke);
            canvas.DrawLine(cx - 9f, cy + 9f, cx - 5f, cy + 8f, iconStroke);
            canvas.DrawText("Coloriage", colorBtn.Left + 38f, colorBtn.MidY + 5f, SKTextAlign.Left, _smallFont, _whitePaint);

            SKRect printBtn = PrintOverlayButtonRect(width);
            using var printBg = new SKPaint { Color = new SKColor(24, 96, 148, 225), IsAntialias = true };
            canvas.DrawRoundRect(printBtn, 14f, 14f, printBg);
            // Mini icône vectorielle imprimante à gauche du libellé
            float ix = printBtn.Left + 21f;
            float iy = printBtn.MidY;
            canvas.DrawRect(ix - 6f, iy - 10f, 12f, 6f, iconStroke);
            canvas.DrawRoundRect(new SKRect(ix - 10f, iy - 4f, ix + 10f, iy + 5f), 2f, 2f, iconStroke);
            canvas.DrawRect(ix - 6f, iy + 3f, 12f, 7f, iconStroke);
            canvas.DrawText("Imprimer", printBtn.Left + 38f, printBtn.MidY + 5f, SKTextAlign.Left, _smallFont, _whitePaint);
        }

        // Boutons notification (clignotant si messages en file) + photo + paramètres quand appairé
        if (IsPaired && !HasOverlayImage)
        {
            if (InboxCount > 0)
            {
                SKRect inbox = InboxButtonRect(width);
                float blink = 0.5f + 0.5f * MathF.Sin((float)(timeSec * 5.2));
                // Halo lumineux pulsant autour de l'enveloppe pour donner envie de cliquer
                using var glowPaint = new SKPaint
                {
                    Color = new SKColor(255, 180, 45, (byte)(55 + 145 * blink)),
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = 3.5f + 3.0f * blink,
                    IsAntialias = true,
                };
                SKRect haloRect = inbox;
                haloRect.Inflate(2.5f + 2.5f * blink, 2.5f + 2.5f * blink);
                canvas.DrawRoundRect(haloRect, 16f, 16f, glowPaint);

                using var inboxBg = new SKPaint
                {
                    Color = new SKColor(
                        (byte)(195 + 55 * blink),
                        (byte)(108 + 52 * blink),
                        (byte)(18 + 20 * blink),
                        245),
                    IsAntialias = true,
                };
                canvas.DrawRoundRect(inbox, 14f, 14f, inboxBg);

                // Icône enveloppe vectorielle blanche
                float ex = inbox.MidX;
                float ey = inbox.MidY + 1f;
                var envRect = new SKRect(ex - 12f, ey - 8.5f, ex + 12f, ey + 8.5f);
                canvas.DrawRoundRect(envRect, 3f, 3f, iconStroke);
                canvas.DrawLine(envRect.Left + 1.5f, envRect.Top + 1.5f, ex, ey + 1.5f, iconStroke);
                canvas.DrawLine(envRect.Right - 1.5f, envRect.Top + 1.5f, ex, ey + 1.5f, iconStroke);

                // Pastille rouge avec compteur de messages en haut à droite du bouton
                using var badgeBg = new SKPaint { Color = new SKColor(235, 52, 62), IsAntialias = true };
                float bx = inbox.Right - 3f;
                float by = inbox.Top + 3f;
                canvas.DrawCircle(bx, by, 10.5f, badgeBg);
                string countLabel = InboxCount > 9 ? "9+" : InboxCount.ToString();
                using var badgeFont = new SKFont(SKTypeface.FromFamilyName("Segoe UI", SKFontStyle.Bold), 12f);
                canvas.DrawText(countLabel, bx, by + 4.5f, SKTextAlign.Center, badgeFont, _whitePaint);
            }

            SKRect photo = PhotoButtonRect(width);
            canvas.DrawRoundRect(photo, 14f, 14f, _chipBgPaint);
            float px = photo.MidX;
            float py = photo.MidY + 1.5f;
            canvas.DrawRoundRect(new SKRect(px - 11.5f, py - 7.5f, px + 11.5f, py + 8.5f), 3.5f, 3.5f, iconStroke);
            canvas.DrawLine(px - 5f, py - 10.5f, px + 5f, py - 10.5f, iconStroke);
            canvas.DrawCircle(px, py + 0.5f, 4.2f, iconStroke);

            // Bouton paramètres (engrenage vectoriel) : son, reconnect et MAJ,
            // filet de sécurité tactile si Patate n'écoute plus
            SKRect settings = SettingsButtonRect(width);
            canvas.DrawRoundRect(settings, 14f, 14f, _chipBgPaint);
            using var iconFill = new SKPaint { Color = SKColors.White, IsAntialias = true };
            canvas.Save();
            canvas.Translate(settings.MidX, settings.MidY);
            for (int i = 0; i < 8; i++)
            {
                canvas.DrawRect(-3f, -16f, 6f, 6f, iconFill);
                canvas.RotateDegrees(45f);
            }
            canvas.DrawCircle(0f, 0f, 11f, iconStroke);
            canvas.DrawCircle(0f, 0f, 4.5f, iconStroke);
            canvas.Restore();

            // Bouton jeux 🎮 (menu des webapps patate-*) — masqué pendant Uno (chevauchement avec « Ranger Uno »)
            if (UnoTable is null)
            {
                SKRect games = GamesButtonRect(width);
                canvas.DrawRoundRect(games, 14f, 14f, _chipBgPaint);
                // Manette SVG Repo (Ionicons outline) : corps + croix en contour épais, boutons pleins
                using var controllerStroke = new SKPaint { Color = SKColors.White, Style = SKPaintStyle.Stroke, StrokeWidth = 32f, StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round, IsAntialias = true };
                using var controllerFill = new SKPaint { Color = SKColors.White, IsAntialias = true };
                var controllerBox = new SKRect(games.Left + 6f, games.Top + 6f, games.Right - 6f, games.Bottom - 6f);
                DrawSvgIcon(canvas, controllerBox, new SKRect(0f, 0f, 512f, 512f), () =>
                {
                    canvas.DrawPath(GamepadBodyPath, controllerStroke);
                    canvas.DrawPath(GamepadButtonPath, controllerFill);
                    canvas.DrawCircle(292f, 224f, 20f, controllerFill);
                    canvas.DrawCircle(336f, 180f, 20f, controllerFill);
                    canvas.DrawCircle(380f, 224f, 20f, controllerFill);
                    canvas.DrawLine(160f, 176f, 160f, 272f, controllerStroke);
                    canvas.DrawLine(208f, 224f, 112f, 224f, controllerStroke);
                });

                // Bouton Spotify (icône note de musique — ouvre directement le lecteur, ou Réglages > Spotify si non connecté)
                SKRect spotify = SpotifyButtonRect(width);
                canvas.DrawRoundRect(spotify, 14f, 14f, _chipBgPaint);
                using var noteFill = new SKPaint { Color = SKColors.White, Style = SKPaintStyle.Fill, IsAntialias = true };
                using var noteStem = new SKPaint { Color = SKColors.White, Style = SKPaintStyle.Stroke, StrokeWidth = 2.8f, StrokeCap = SKStrokeCap.Round, IsAntialias = true };
                canvas.Save();
                canvas.Translate(spotify.MidX, spotify.MidY);
                // Double croche propre et lisible (têtes ovales légèrement inclinées + 2 tiges + barre oblique)
                canvas.Save();
                canvas.Translate(-7f, 8.5f);
                canvas.RotateDegrees(-20f);
                canvas.DrawOval(new SKRect(-5.2f, -3.7f, 5.2f, 3.7f), noteFill);
                canvas.Restore();
                canvas.Save();
                canvas.Translate(7.5f, 5.5f);
                canvas.RotateDegrees(-20f);
                canvas.DrawOval(new SKRect(-5.2f, -3.7f, 5.2f, 3.7f), noteFill);
                canvas.Restore();
                using var noteBeam = new SKPaint { Color = SKColors.White, Style = SKPaintStyle.Stroke, StrokeWidth = 4.2f, StrokeCap = SKStrokeCap.Round, IsAntialias = true };
                canvas.DrawLine(-2.6f, 7.2f, -2.6f, -9.2f, noteStem);
                canvas.DrawLine(11.9f, 4.2f, 11.9f, -12.2f, noteStem);
                canvas.DrawLine(-2.6f, -9.2f, 11.9f, -12.2f, noteBeam);
                canvas.Restore();
            }

            // Besoins Patate : colonne verticale à droite de l'écran (header déjà chargé, footer = statut/STT).
            // Une icône par besoin actif ; tap dessus = lance le jeu lié (voir MuseTabletForm).
            if (UnoTable is null && (HungerActive || BathroomActive))
            {
                float pulse = 0.72f + 0.28f * MathF.Sin((float)(timeSec * 3.2));
                if (HungerActive)
                {
                    SKRect need = HungerNeedRect(width);
                    using var hungerBg = new SKPaint { Color = new SKColor(232, 132, 26, (byte)(235 * pulse)), IsAntialias = true };
                    canvas.DrawRoundRect(need, 14f, 14f, hungerBg);
                    using var boltPaint = new SKPaint { Color = SKColors.White, Style = SKPaintStyle.Stroke, StrokeWidth = 2f, StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round, IsAntialias = true };
                    var boltBox = new SKRect(need.Left + 8f, need.Top + 8f, need.Right - 8f, need.Bottom - 8f);
                    DrawSvgIcon(canvas, boltBox, FlashSvgPath.Bounds, () => canvas.DrawPath(FlashSvgPath, boltPaint));
                }
                if (BathroomActive)
                {
                    SKRect need = BathroomNeedRect(width);
                    using var bathBg = new SKPaint { Color = new SKColor(35, 110, 190, (byte)(235 * pulse)), IsAntialias = true };
                    canvas.DrawRoundRect(need, 14f, 14f, bathBg);
                    using var poopFill = new SKPaint { Color = SKColors.White, IsAntialias = true };
                    var poopBox = new SKRect(need.Left + 7f, need.Top + 7f, need.Right - 7f, need.Bottom - 7f);
                    DrawSvgIcon(canvas, poopBox, PoopSvgPath.Bounds, () => canvas.DrawPath(PoopSvgPath, poopFill));
                }
            }
        }
    }

    private bool TryDrawOverlayImage(SKCanvas canvas, int width, int height, TimeSpan now, double timeSec)
    {
        SKImage? cached;
        int drawX;
        int drawY;
        string? caption;
        TimeSpan shownAt;
        TimeSpan until;
        bool pinned;
        lock (_lock)
        {
            SKImage? img = _overlayImage;
            if (img is null) return false;
            pinned = _overlayPinned;
            if (!pinned)
            {
                if (CallState == MuseCallState.Speaking && now + TimeSpan.FromSeconds(4.0) > _overlayUntil)
                {
                    _overlayUntil = now + TimeSpan.FromSeconds(4.0);
                }
                if (now >= _overlayUntil)
                {
                    _overlayImage.Dispose();
                    _overlayImage = null;
                    _overlayScaledCache?.Dispose();
                    _overlayScaledCache = null;
                    _overlayScaledW = 0;
                    _overlayScaledH = 0;
                    _overlayCaption = null;
                    return false;
                }
            }
            if (_overlayScaledCache is null || _overlayScaledW != width || _overlayScaledH != height)
            {
                float scale = Math.Min((float)height / img.Height, (float)width / img.Width);
                int targetW = Math.Max(1, (int)Math.Round(img.Width * scale));
                int targetH = Math.Max(1, (int)Math.Round(img.Height * scale));
                int targetX = (width - targetW) / 2;
                int targetY = (height - targetH) / 2;
                var info = new SKImageInfo(targetW, targetH, SKColorType.Bgra8888, SKAlphaType.Premul);
                using SKSurface surface = SKSurface.Create(info);
                surface.Canvas.Clear(SKColors.Black);
                surface.Canvas.DrawImage(img, new SKRect(0f, 0f, targetW, targetH), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear), _imgPaint);
                SKImage snap = surface.Snapshot();
                if (ReferenceEquals(_overlayImage, img))
                {
                    _overlayScaledCache?.Dispose();
                    _overlayScaledCache = snap;
                    _overlayScaledW = width;
                    _overlayScaledH = height;
                    _overlayDrawX = targetX;
                    _overlayDrawY = targetY;
                }
                else
                {
                    snap.Dispose();
                    return false;
                }
            }
            cached = _overlayScaledCache;
            drawX = _overlayDrawX;
            drawY = _overlayDrawY;
            caption = _overlayCaption;
            shownAt = _overlayShownAt;
            until = _overlayUntil;
        }

        // Fond noir pur + blit 1:1 en pixels entiers (zéro rééchantillonnage CPU par frame)
        canvas.Clear(SKColors.Black);
        if (cached is not null)
        {
            canvas.DrawImage(cached, drawX, drawY);
        }

        // Légende discrète si présente
        if (!string.IsNullOrWhiteSpace(caption))
        {
            DrawCaptions(canvas, width, height, caption);
        }

        // Barre de temps discret (4 px en bas) avant retour automatique au visage EVE
        if (!pinned)
        {
            double total = Math.Max(0.5, (until - shownAt).TotalSeconds);
            float remainingFrac = (float)Math.Clamp((until - now).TotalSeconds / total, 0.0, 1.0);
            using var barPaint = new SKPaint { Color = new SKColor(142, 220, 233, 190), IsAntialias = false };
            canvas.DrawRect(0f, height - 4f, width * remainingFrac, 4f, barPaint);
        }

        if (CallState == MuseCallState.Listening || IsListeningActive)
        {
            DrawFastBorderGlow(canvas, width, height, VoiceGlow.Listening, timeSec);
        }

        return true;
    }

    internal static string SanitizeSingleLine(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var sb = new System.Text.StringBuilder(text.Length);
        bool lastWasSpace = true;
        foreach (char c in text)
        {
            if (char.IsControl(c) || c == '\u2028' || c == '\u2029' || char.IsWhiteSpace(c))
            {
                if (!lastWasSpace)
                {
                    sb.Append(' ');
                    lastWasSpace = true;
                }
            }
            else
            {
                sb.Append(c);
                lastWasSpace = false;
            }
        }
        if (sb.Length > 0 && sb[^1] == ' ') sb.Length--;
        return sb.ToString();
    }

    internal static List<string> WrapText(string text, SKFont font, float maxWidth, int maxLines)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(text) || maxLines <= 0) return result;

        string normalized = text.Replace("\r\n", "\n").Replace('\r', '\n').Replace('\u2028', '\n').Replace('\u2029', '\n');
        string[] paragraphs = normalized.Split('\n');
        bool truncated = false;

        foreach (string rawPara in paragraphs)
        {
            string para = SanitizeSingleLine(rawPara);
            if (para.Length == 0) continue;

            if (result.Count >= maxLines)
            {
                truncated = true;
                break;
            }

            string[] words = para.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            string current = "";
            foreach (string w in words)
            {
                string candidate = current.Length == 0 ? w : $"{current} {w}";
                if (font.MeasureText(candidate) <= maxWidth)
                {
                    current = candidate;
                }
                else
                {
                    if (result.Count >= maxLines - 1)
                    {
                        if (current.Length == 0) current = w;
                        result.Add(current);
                        current = "";
                        truncated = true;
                        break;
                    }
                    if (current.Length > 0) result.Add(current);
                    current = w;
                }
            }

            if (current.Length > 0)
            {
                if (result.Count < maxLines) result.Add(current);
                else truncated = true;
            }
        }

        if (truncated && result.Count > 0)
        {
            string last = result[^1].TrimEnd('…', ' ');
            while (last.Length > 1 && font.MeasureText(last + "…") > maxWidth)
            {
                last = last[..^1].TrimEnd();
            }
            result[^1] = last + "…";
        }

        return result;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _cachedAvatarDisc?.Dispose();
            _cachedAvatarDisc = null;
            _overlayImage?.Dispose();
            _overlayImage = null;
            _overlayScaledCache?.Dispose();
            _overlayScaledCache = null;
            _overlayScaledW = 0;
            _overlayScaledH = 0;
        }
        SettingsPanel.Dispose();
        _nameFont.Dispose();
        _statusFont.Dispose();
        _captionFont.Dispose();
        _iconFont.Dispose();
        _smallFont.Dispose();
        _whitePaint.Dispose();
        _mutedPaint.Dispose();
        _chipBgPaint.Dispose();
        _captionBgPaint.Dispose();
        _imgPaint.Dispose();
        _glowStrokePaint.Dispose();
        _orangeStatusPaint.Dispose();
        _orangeFacePaint.Dispose();
        _orangeFaceFilter.Dispose();
    }
}
