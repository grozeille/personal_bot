using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;
using TabletApp.UI;

namespace TabletApp.Charm;

/// <summary>
/// Vue hybride 3D/2D Muse Charm :
/// - Héberge le contrôle D3D11 plein cadre (décodeur 2-device D3D11VA + CharmDisplay.hlsl)
/// - Héberge le repli 2D SkiaSharp existant (<see cref="RobotFaceRenderer"/>)
/// - Bascule silencieusement en ≤ 3 s (watchdog) entre 3D et 2D dès que le flux démarre/s'interrompt
/// - Affiche la table Uno en 2D automatiquement lorsqu'une partie est en cours.
/// </summary>
internal sealed class CharmAvatarView : UserControl
{
    private readonly CharmOptions _options;
    private readonly RobotFaceRenderer _face2D;
    private readonly CharmAvatarClient _client;
    private readonly CharmFallbackWatchdog _watchdog;
    private readonly CharmOverlayState _overlay = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly System.Windows.Forms.Timer _watchdogTimer;

    private CharmD3DControl? _d3d;
    private bool _disposed;
    private string _sensorHudSummary = "capteurs: off";
    private bool _eventsConnected;

    public RobotFaceRenderer Face2D => _face2D;
    public CharmAvatarClient Client => _client;
    public CharmOverlayState Overlay => _overlay;
    public CharmRenderMode Mode => _watchdog.Mode;
    public bool Is3DActive => _watchdog.Mode == CharmRenderMode.Stream3D && _d3d is { Visible: true };
    public CharmOptions Options => _options;

    public double DisplayFps => Is3DActive && _d3d is not null ? _d3d.RenderFps : _face2D.Fps;
    public double VideoFps => _d3d?.Receiver?.VideoFps ?? 0.0;
    public double DecodeMs => _d3d?.Receiver?.DecodeMs ?? 0.0;

    public event Action<CharmRenderMode>? ModeChanged;

    public CharmAvatarView(CharmOptions options, RobotFaceRenderer face2D)
    {
        _options = options;
        _face2D = face2D;
        _client = new CharmAvatarClient(options);
        _watchdog = new CharmFallbackWatchdog(options.FallbackTimeout);
        _overlay.SetDebugHud(options.DebugHud);

        BackColor = Color.Black;
        Dock = DockStyle.Fill;

        _face2D.Dock = DockStyle.Fill;
        _face2D.ExtraOverlayPainter = (canvas, w, h) =>
            CharmOverlayPainter.Draw(canvas, w, h, _overlay, _clock.Elapsed.TotalSeconds);
        Controls.Add(_face2D);

        if (_options.Enabled)
        {
            _d3d = new CharmD3DControl(_options, (canvas, w, h) =>
                CharmOverlayPainter.Draw(canvas, w, h, _overlay, _clock.Elapsed.TotalSeconds))
            {
                Dock = DockStyle.Fill,
                Visible = false,
            };
            Controls.Add(_d3d);
            _d3d.BringToFront();

            _client.AckReceived += ack =>
            {
                _overlay.SetCustomization(ack.Avatar, ack.Outfit, ack.Theme);
                _d3d?.RequestOverlayRefresh();
            };
            _client.Start();
        }

        _watchdog.ModeChanged += OnWatchdogModeChanged;

        _watchdogTimer = new System.Windows.Forms.Timer { Interval = 250 };
        _watchdogTimer.Tick += (_, _) => TickWatchdog();
        _watchdogTimer.Start();
    }

    public void SetSensorHudSummary(string summary) => _sensorHudSummary = summary;
    public void SetEventsConnected(bool connected) => _eventsConnected = connected;

    public void ToggleDebugHud()
    {
        bool next = !_overlay.Capture().DebugHud;
        _overlay.SetDebugHud(next);
        _d3d?.RequestOverlayRefresh();
    }

    public void RefreshOverlay() => _d3d?.RequestOverlayRefresh();

    public void NotifyExpression(RobotExpression expr)
    {
        if (!_options.Enabled) return;
        string name = expr switch
        {
            RobotExpression.Neutral => "neutral",
            RobotExpression.Dead => "shocked",
            RobotExpression.Mean => "shocked",
            RobotExpression.Dizzy => "dizzy",
            RobotExpression.Happy => "happy",
            RobotExpression.Laugh => "laugh",
            RobotExpression.Love => "love",
            RobotExpression.Wink => "happy",
            RobotExpression.Sleep => "sleep",
            RobotExpression.Tired => "tired",
            RobotExpression.Thinking => "thinking",
            RobotExpression.Shocked => "shocked",
            RobotExpression.Confirm => "confirm",
            RobotExpression.Busy => "thinking",
            _ => "neutral",
        };
        _client.SendEmotion(name);
        if (expr == RobotExpression.Sleep)
        {
            _client.SendSleepMode(true);
        }
        else if (expr != RobotExpression.Tired)
        {
            _client.SendSleepMode(false);
        }
    }

    public void NotifyEmotion(string emotion, int durationMs = 0)
    {
        if (!_options.Enabled) return;
        _client.SendEmotion(emotion, durationMs);
    }

    public void NotifySpeech(bool speaking, double rms)
    {
        if (!_options.Enabled) return;
        _client.SendSpeech(speaking, rms);
    }

    public void NotifyListening(bool active)
    {
        if (!_options.Enabled) return;
        _client.SendListening(active);
    }

    private void TickWatchdog()
    {
        if (_disposed)
        {
            return;
        }

        // Pendant une partie de Uno, on affiche le plateau 2D SkiaSharp.
        bool force2D = !_options.Enabled
            || _d3d is null
            || _d3d.InitError is not null
            || _face2D.UnoTable is not null
            || _face2D.BusyDots;

        if (force2D)
        {
            _watchdog.ForceFallback2D();
        }
        else
        {
            CharmVideoReceiver? rx = _d3d?.Receiver;
            var (hasFrame, age) = rx is not null ? rx.GetLatestFrameInfo() : (false, null);
            _watchdog.Update(_clock.Elapsed, hasFrame, age, _client.IsConnected);
        }

        _overlay.SetUpdateAvailable(_face2D.UpdateAvailable);
        _overlay.SetFallback2DIndicator(_options.Enabled && _watchdog.Mode == CharmRenderMode.Fallback2D);

        if (_overlay.Capture().DebugHud)
        {
            CharmVideoReceiver? rx = _d3d?.Receiver;
            string decoder = rx?.DecoderStatus ?? "Off";
            string hud =
                $"Mode: {(_watchdog.Mode == CharmRenderMode.Stream3D ? "3D D3D11VA" : "2D Skia (Repli)")} | Écran: {DisplayFps:F0} FPS\n" +
                $"Vidéo: {VideoFps:F1} FPS | Décode: {DecodeMs:F1} ms ({decoder}) | Frames: {rx?.FramesDecoded ?? 0}\n" +
                $"TCP :{_options.AvatarControlPort}={(_client.IsConnected ? "OK" : "OFF")} | WS Events={(_eventsConnected ? "OK" : "OFF")} | {_sensorHudSummary}";
            _overlay.SetDebugText(hud);
        }

        if (_d3d is not null)
        {
            _d3d.OverlayActive = _overlay.HasAnyVisibleOverlay;
            _d3d.RequestOverlayRefresh();
        }
    }

    private void OnWatchdogModeChanged(CharmRenderMode mode)
    {
        if (IsDisposed)
        {
            return;
        }
        bool show3D = mode == CharmRenderMode.Stream3D && _d3d is not null;
        if (_d3d is not null)
        {
            _d3d.Visible = show3D;
            if (show3D)
            {
                _d3d.BringToFront();
            }
        }
        _face2D.Visible = !show3D;
        ModeChanged?.Invoke(mode);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            _watchdogTimer.Stop();
            _watchdogTimer.Dispose();
            _client.Dispose();
            _d3d?.Dispose();
            _d3d = null;
        }
        base.Dispose(disposing);
    }
}
