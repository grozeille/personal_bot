using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using TabletApp.AI;
using TabletApp.Charm;
using TabletApp.Gestures;
using TabletApp.UI;
using TabletApp.Update;

namespace TabletApp;

internal sealed class MainForm : Form
{
    // Touches 1-9,0 : même ordre que les visages du dessin de référence (lecture 1-10).
    private static readonly RobotExpression[] ExpressionKeys =
    {
        RobotExpression.Neutral,
        RobotExpression.Dead,
        RobotExpression.Mean,
        RobotExpression.Dizzy,
        RobotExpression.Happy,
        RobotExpression.Tired,
        RobotExpression.Love,
        RobotExpression.Laugh,
        RobotExpression.Wink,
        RobotExpression.Sleep,
    };

    private readonly RobotFaceRenderer _face;
    private readonly CharmOptions _charmOptions;
    private readonly CharmAvatarView _charmView;
    private readonly CharmEventsClient _charmEvents;
    private readonly DeviceSensors _sensors;
    private readonly TouchGestureClassifier _touchClassifier = new();
    private readonly Stopwatch _uiClock = Stopwatch.StartNew();
    private readonly System.Windows.Forms.Timer _titleTimer;
    private readonly System.Windows.Forms.Timer _updateTimer;
    private readonly System.Windows.Forms.Timer _approvalTimer;
    private DateTime _conversationStartedAtUtc = DateTime.MinValue;
    private readonly ConfirmDialog _confirm = new();
    private readonly RobotUpdater _updater;
    private readonly TapMessageFilter _tapFilter;
    private readonly WikipediaSearch _wiki = new();
    private readonly DeviceLocationService _location;
    private readonly WeatherService _weather;
    private readonly Lazy<TabletApp.Data.PokedexReader?> _pokedex = new(() => TabletApp.Data.PokedexReader.LoadDefault());
    private readonly Random _draw = new();
    private readonly TabletApp.Uno.UnoGame _uno = new();
    private readonly TabletApp.Uno.UnoRepeatGuard _unoGuard = new();
    private readonly UnoSessionTracker _unoSession = new();
    private readonly MemoryStore _memory = new();
    private readonly PauseTracker _pause = new();
    private bool _applying;
    private bool _iconPreview;
    private bool _voiceRunning;
    private bool _chatRunning;
    private CancellationTokenSource? _chatCts;
    private bool _pendingCalibration;
    private LiveSession? _liveSession;
    private Conversation? _conversation;
    private WakeWordListener? _wake;

    // Empêche la mise en veille de l'écran / du système (tête de robot allumée en continu).
    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint esFlags);

    private const uint ES_CONTINUOUS = 0x80000000;
    private const uint ES_DISPLAY_REQUIRED = 0x00000002;
    private const uint ES_SYSTEM_REQUIRED = 0x00000001;

    // Désactive le "clic droit sur appui long" tactile dans notre fenêtre.
    private const int WM_TABLET_QUERYSYSTEMGESTURESTATUS = 0x02CC;
    private const int TABLET_DISABLE_PRESSANDHOLD = 0x00000001;

    public MainForm()
    {
        _location = new DeviceLocationService();
        _weather = new WeatherService(_location);
        Text = "Robot Companion";
        BackColor = Color.Black;
        if (Program.FaceSize is { } faceSize)
        {
            // Mode dev : fenetre aux dimensions de la tablette (logs + simu visibles a cote).
            FormBorderStyle = FormBorderStyle.Sizable;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = faceSize;
            TopMost = false;
        }
        else
        {
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            WindowState = FormWindowState.Maximized;
            TopMost = true;
        }

        _face = new RobotFaceRenderer { Dock = DockStyle.Fill };
        _charmOptions = CharmOptions.Load(
            cliHostOverride: Program.CharmHostOverride,
            cliDisabled: Program.CharmDisabled);
        if (Program.CharmDebugHud)
        {
            _charmOptions = _charmOptions with { DebugHud = true };
        }
        _charmView = new CharmAvatarView(_charmOptions, _face);
        Controls.Add(_charmView);

        _face.YawnStarted += () =>
        {
            _ = PlaySoundAsync("baillement");
            _charmView.NotifyExpression(RobotExpression.Tired);
        };
        _face.WokeUp += () =>
        {
            _ = PlaySoundAsync("reveil");
            _charmView.NotifyExpression(RobotExpression.Neutral);
        };

        _charmEvents = new CharmEventsClient(_charmOptions);
        _charmEvents.ConnectionChanged += connected => Ui(() => _charmView.SetEventsConnected(connected));
        _charmEvents.ProactivePingReceived += ping => Ui(() => OnProactivePingReceived(ping));
        _charmEvents.ApprovalRequestReceived += req => Ui(() => OnApprovalRequestReceived(req));
        _charmEvents.TasksUpdated += tasks => Ui(() =>
        {
            _charmView.Overlay.SetTasks(tasks);
            _charmView.RefreshOverlay();
        });
        _charmEvents.AvatarStateReceived += (emotion, speaking, rms) => Ui(() =>
        {
            _charmView.NotifyEmotion(emotion);
            _charmView.NotifySpeech(speaking, rms);
        });
        if (_charmOptions.Enabled)
        {
            _charmEvents.Start();
        }

        _sensors = new DeviceSensors(_charmOptions.ShakeThresholdG);
        _sensors.Shaken += intensity => Ui(() => OnDeviceShaken(intensity));
        _sensors.FlipChanged += faceDown => Ui(() => OnDeviceFlipChanged(faceDown));
        _sensors.OrientationChanged += angle => Ui(() => OnDeviceOrientationChanged(angle));
        _sensors.PowerChanged += (plugged, pct, lowAlert) => Ui(() => OnDevicePowerChanged(plugged, pct, lowAlert));
        if (_charmOptions.SensorsEnabled)
        {
            _sensors.Start();
        }
        _charmView.SetSensorHudSummary(_sensors.BuildHudSummary());

        _approvalTimer = new System.Windows.Forms.Timer { Interval = 250 };
        _approvalTimer.Tick += (_, _) => CheckApprovalExpiration();
        _approvalTimer.Start();

        UpdateOptions options = UpdateOptions.Load();
        _updater = new RobotUpdater(new VelopackUpdateSource(options.Source));
        _face.Idle = IdleOptions.Load();

        KeyPreview = true;
        KeyDown += (_, e) =>
        {
            if (e.KeyCode != Keys.S)
            {
                // Toute touche est une activité (réarme l'endormissement,
                // réveille). S gère son cas plus bas (pas de réveil).
                _face.NotifyActivity();
            }
            if (e.KeyCode == Keys.Escape)
            {
                Close();
            }
            else if (e.KeyCode == Keys.S)
            {
                _face.NotifyActivity(wake: false);
                _face.FallAsleep();
                _charmView.NotifyExpression(RobotExpression.Sleep);
            }
            else if (e.KeyCode == Keys.W)
            {
                _face.WakeUp();
                _charmView.NotifyExpression(RobotExpression.Neutral);
            }
            else if (e.KeyCode == Keys.F3)
            {
                _charmView.ToggleDebugHud();
            }
            else if (e.KeyCode == Keys.F6)
            {
                _sensors.SimulateShake(1.8);
            }
            else if (e.KeyCode == Keys.F7)
            {
                _sensors.SimulateFlipToggle();
            }
            else if (e.KeyCode == Keys.F8)
            {
                _sensors.SimulatePowerToggle();
            }
            else if (e.KeyCode == Keys.F9)
            {
                _ = TriggerDevProactivePingAsync();
            }
            else if (e.KeyCode == Keys.F11)
            {
                _confirm.Cancel();
                SetFaceAndCharmExpression(RobotExpression.Thinking);
            }
            else if (e.KeyCode == Keys.F12)
            {
                _confirm.Cancel();
                SetFaceAndCharmExpression(RobotExpression.Shocked);
            }
            else if (e.KeyCode == Keys.U)
            {
                // Dev : forcer une vérification de maj (le robot le fait seul toutes les 5 min).
                _ = CheckForUpdatesAsync();
            }
            else if (e.KeyCode == Keys.E)
            {
                // Enrôlement : recalibrer le wake word sur la voix.
                _ = RunEnrollAsync();
            }
            else if (e.KeyCode == Keys.C)
            {
                _confirm.Cancel();
                SetFaceAndCharmExpression(RobotExpression.Confirm);
            }
            else if (e.KeyCode == Keys.B)
            {
                // Dev : aperçu du visage occupé (l'enrôlement l'affiche seul).
                _confirm.Cancel();
                SetFaceAndCharmExpression(RobotExpression.Busy);
            }
            else if (e.KeyCode == Keys.I)
            {
                // Dev : aperçu de l'icône de maj (sans NAS), tap icône puis
                // yeux testables comme une vraie maj. Sans effet sur la détection.
                _iconPreview = !_iconPreview;
                UpdateFaceIcon();
            }
            else if (e.KeyCode == Keys.T)
            {
                _ = RunVoiceTestAsync();
            }
            else if (e.KeyCode == Keys.H)
            {
                // Dev : geste tete + visage couples (simu Godot ou Pi sur HEAD_SIM_HOST:HEAD_SIM_PORT).
                _ = RunHeadTestAsync("tilt_curious");
            }
            else if (e.KeyCode == Keys.D)
            {
                ToggleConversation();
            }
            else if (Digit(e.KeyCode) is { } digit)
            {
                _confirm.Cancel();
                SetFaceAndCharmExpression(ExpressionKeys[digit]);
            }
        };

        _titleTimer = new System.Windows.Forms.Timer { Interval = 1000 };
        _titleTimer.Tick += (_, _) =>
        {
            string charmTag = _charmOptions.Enabled
                ? (_charmView.Is3DActive ? $"3D {_charmView.DisplayFps:F0} FPS (vid {_charmView.VideoFps:F0})" : $"2D Repli {_face.Fps} FPS")
                : $"{_face.Fps} FPS";
            Text = $"Muse Charm — {charmTag}"
                + (_updater.UpdateAvailable ? " — MAJ !" : "")
                + (_iconPreview ? " — APERÇU" : "");
            if (!_chatRunning && _face.UnoTable is not null && !_unoSession.ShouldKeepTableVisible(_uno, DateTime.Now))
            {
                _face.UnoTable = null;
                VoiceLog.Info("Uno : 15 min sans coup, retour au visage.");
            }
        };
        _titleTimer.Start();

        _updateTimer = new System.Windows.Forms.Timer
        {
            Interval = Math.Max(60_000, (int)options.CheckInterval.TotalMilliseconds),
        };
        _updateTimer.Tick += (_, _) => _ = CheckForUpdatesAsync();
        _updateTimer.Start();

        _tapFilter = new TapMessageFilter(this);
        Application.AddMessageFilter(_tapFilter);

        // Premier contrôle peu après le démarrage (silencieux si NAS hors-ligne).
        Shown += (_, _) =>
        {
            _ = CheckForUpdatesAsync();
            PromptApiKeyIfMissing();
            StartWakeWord();
            if (!WakeEnrollment.IsCalibrated() && WakeWordOptions.Load().AutoEnroll)
            {
                _ = RunEnrollAsync();
            }
            if (Program.AutoHeadTest)
            {
                _ = RunHeadTestAsync();
            }
            if (Program.AutoVoiceTest)
            {
                _ = RunVoiceTestAsync();
            }
            if (Program.AutoDiscuss)
            {
                _ = RunConversationAsync();
            }
        };
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        if (Program.FaceSize is null)
        {
            // Vrai plein écran : couvre aussi la barre des tâches (Maximized seul la respecte).
            WindowState = FormWindowState.Normal;
            Bounds = Screen.FromControl(this).Bounds;
            Cursor.Hide();
        }
        SetThreadExecutionState(ES_CONTINUOUS | ES_DISPLAY_REQUIRED | ES_SYSTEM_REQUIRED);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_TABLET_QUERYSYSTEMGESTURESTATUS)
        {
            m.Result = (IntPtr)TABLET_DISABLE_PRESSANDHOLD;
            return;
        }
        base.WndProc(ref m);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _approvalTimer.Stop();
        _approvalTimer.Dispose();
        _sensors.Dispose();
        _charmEvents.Dispose();
        _wake?.Dispose();
        _wake = null;
        Application.RemoveMessageFilter(_tapFilter);
        SetThreadExecutionState(ES_CONTINUOUS);
        Cursor.Show();
        base.OnFormClosed(e);
    }

    private static int? Digit(Keys key) => key switch
    {
        >= Keys.D1 and <= Keys.D9 => (int)(key - Keys.D1),
        Keys.D0 => 9,
        >= Keys.NumPad1 and <= Keys.NumPad9 => (int)(key - Keys.NumPad1),
        Keys.NumPad0 => 9,
        _ => null,
    };

    private async Task CheckForUpdatesAsync()
    {
        if (_applying)
        {
            return;
        }
        await _updater.CheckAsync().ConfigureAwait(true);
        UpdateFaceIcon();
        if (!_updater.UpdateAvailable && _confirm.Active && !_applying)
        {
            // Maj disparue (NAS débranché) : on referme le dialogue.
            _confirm.Cancel();
            _face.SetExpression(_confirm.Previous);
        }
    }

    private void UpdateFaceIcon() =>
        _face.UpdateAvailable = _updater.UpdateAvailable || _iconPreview;

    /// <summary>
    /// Première installation : demande la clé Gemini si absente et la stocke.
    /// Ne bloque jamais le démarrage (annuler = continuer sans voix).
    /// </summary>
    private void PromptApiKeyIfMissing()
    {
        try
        {
            if (GeminiKey.Resolve() is not null || LiveProtocol.IsCustomEndpoint())
            {
                return;
            }
            Cursor.Show();
            try
            {
                using var dialog = new ApiKeyDialog();
                if (dialog.ShowDialog(this) == DialogResult.OK
                    && !string.IsNullOrWhiteSpace(dialog.ApiKey))
                {
                    GeminiKey.StoreApiKey(GeminiKey.SecretsPath(), dialog.ApiKey);
                }
            }
            finally
            {
                Cursor.Hide();
            }
        }
        catch
        {
            // Dialogue impossible : l'app démarre quand même.
        }
    }

    private async Task DownloadAndApplyAsync()
    {
        _applying = true;
        RobotExpression previous = _confirm.Previous;
        _confirm.Cancel();
        _face.BusyDots = true;
        await _updater.DownloadAndApplyAsync().ConfigureAwait(true);
        // Succès = Velopack a relancé l'app (on ne revient pas ici).
        // Échec = on restaure le visage, la maj reste proposée.
        _face.BusyDots = false;
        _face.SetExpression(previous);
        UpdateFaceIcon();
        _applying = false;
    }

    /// <summary>
    /// Test tete (touche H, flag --head-test) : geste + visage couples.
    /// Tilt_curious par defaut : visage Thinking + piste TCP vers simu/Pi.
    /// </summary>
    private async Task RunHeadTestAsync(string? gesture = null)
    {
        gesture ??= Program.AutoHeadGesture;
        try
        {
            string result = await HeadTest.PlayAsync(_face, gesture, PlaySoundAsync).ConfigureAwait(true);
            VoiceLog.Info(result);
        }
        catch (Exception ex)
        {
            VoiceLog.Error(ex.Message);
        }
    }

    /// <summary>Tool move_head : pose directe (le simu/Pi borne, pas de limite côté app).</summary>
    private async Task MoveHeadAsync(double? yaw, double? pitch, double? roll)
    {
        try
        {
            var head = new TabletApp.Gestures.HeadTcpClient(
                TabletApp.Gestures.HeadTcpClient.Host, TabletApp.Gestures.HeadTcpClient.Port);
            string reply = await head.SendPoseAsync(yaw, pitch, roll).ConfigureAwait(true);
            VoiceLog.Info($"Tête -> yaw={yaw?.ToString() ?? "-"} pitch={pitch?.ToString() ?? "-"} " +
                $"roll={roll?.ToString() ?? "-"} : {reply}");
        }
        catch (Exception ex)
        {
            VoiceLog.Error(ex.Message);
        }
    }

    /// <summary>
    /// Test voix #5 (touche T, flag --voice-test) : dit bonjour (TTS Gemini),
    /// écoute 10 s (STT Gemini), visage cœur si « bonjour » entendu. Visage
    /// mort 2 s si échec (clé, micro, réseau). Tourne sur le thread UI.
    /// </summary>
    private async Task RunVoiceTestAsync()
    {
        if (_voiceRunning || _chatRunning)
        {
            return;
        }
        _voiceRunning = true;
        _face.Concentrated = true;
        _wake?.Stop();
        RobotExpression previous = _face.CurrentExpression;
        try
        {
            string key = GeminiKey.Resolve()
                ?? throw new InvalidOperationException("Clé Gemini manquante.");
            var speech = new GeminiSpeech(key);
            var test = new VoiceTest(
                (text, ct) => SpeakAsync(speech, text, ct),
                (duration, ct) => ListenAsync(speech, duration, ct),
                expr => Ui(() => _face.SetExpression(expr)));
            string? heard = await test.RunAsync(previous, CancellationToken.None);
            VoiceLog.Info(VoiceTest.HearsBonjour(heard) ? "Bonjour détecté → cœur." : "Pas de bonjour.");
        }
        catch (Exception ex)
        {
            VoiceLog.Error(ex.Message);
            _ = PlaySoundAsync("erreur");
            _face.SetExpression(RobotExpression.Dead);
            await Task.Delay(TimeSpan.FromSeconds(2));
            _face.SetExpression(previous);
        }
        finally
        {
            _face.Concentrated = false;
            _wake?.Start();
            _voiceRunning = false;
        }
    }

    /// <summary>
    /// Enrôlement (1er lancement sans calibration, touche E, flag --enroll) :
    /// le robot se présente et calibre le wake word sur la voix (prises
    /// parlées + sweep offline). Micro wake libéré pendant, comme le test voix.
    /// </summary>
    private async Task RunEnrollAsync()
    {
        if (_voiceRunning || _chatRunning)
        {
            return;
        }
        _voiceRunning = true;
        _face.Concentrated = true;
        _wake?.Stop();
        RobotExpression previous = _face.CurrentExpression;
        try
        {
            string key = GeminiKey.Resolve()
                ?? throw new InvalidOperationException("Clé Gemini manquante.");
            var speech = new GeminiSpeech(key);
            WakeEnrollment.EnrollPhase enrollPhase = WakeEnrollment.EnrollPhase.Ambient;
            await WakeEnrollment.RunWizardAsync(
                (text, ct) => SpeakAsync(speech, text, ct),
                async (seconds, ct) =>
                {
                    // Halo seulement pour les prises (pas le silence ambiant).
                    bool halo = enrollPhase == WakeEnrollment.EnrollPhase.Takes;
                    if (halo)
                    {
                        Ui(() => _face.Glow = VoiceGlow.Listening);
                    }
                    try
                    {
                        return await NAudioVoice.RecordAsync(TimeSpan.FromSeconds(seconds), ct);
                    }
                    finally
                    {
                        if (halo)
                        {
                            Ui(() => _face.Glow = VoiceGlow.None);
                        }
                    }
                },
                (wav, ct) => speech.TranscribeAsync(wav, ct),
                VoiceLog.Info,
                phase => Ui(() =>
                {
                    enrollPhase = phase;
                    switch (phase)
                    {
                        case WakeEnrollment.EnrollPhase.Ambient:
                        case WakeEnrollment.EnrollPhase.Takes:
                        case WakeEnrollment.EnrollPhase.Thinking:
                            // Visage occupé animé (les ... plein écran sont
                            // réservés à la mise à jour) + halo en analyse.
                            _face.SetExpression(RobotExpression.Busy);
                            _face.Glow = phase == WakeEnrollment.EnrollPhase.Thinking
                                ? VoiceGlow.Thinking
                                : VoiceGlow.None;
                            break;
                        case WakeEnrollment.EnrollPhase.DoneOk:
                            _face.SetExpression(RobotExpression.Happy);
                            _face.Glow = VoiceGlow.None;
                            break;
                        case WakeEnrollment.EnrollPhase.DoneKo:
                            _face.SetExpression(previous);
                            _face.Glow = VoiceGlow.None;
                            break;
                    }
                }),
                CalibrationPaths.Default,
                CancellationToken.None);
            _face.SetExpression(previous);
        }
        catch (Exception ex)
        {
            VoiceLog.Error(ex.Message);
            _ = PlaySoundAsync("erreur");
            _face.SetExpression(RobotExpression.Dead);
            await Task.Delay(TimeSpan.FromSeconds(2));
            _face.SetExpression(previous);
        }
        finally
        {
            _face.Concentrated = false;
            _face.Glow = VoiceGlow.None;
            _face.BusyDots = false;
            _wake?.Start();
            _voiceRunning = false;
        }
    }

    private void StartWakeWord()
    {
        try
        {
            WakeWordOptions options = WakeWordOptions.Load();
            if (!SherpaWakeDetector.TryCreate(
                options.Threshold, options.Score,
                out SherpaWakeDetector? detector) || detector is null)
            {
                VoiceLog.Info("Wake word désactivé : modèle absent ou invalide.");
                return;
            }
            var listener = new WakeWordListener(detector, gateRms: options.GateRms);
            listener.Detected += () => BeginInvoke(new Action(OnWakeWord));

            listener.Tick += tick =>
            {
                if (tick.FeedingStarted) { VoiceLog.Info("Wake : parole entendue, analyse..."); }
                if (tick.FeedingStopped) { VoiceLog.Info("Wake : silence, pas de réveil."); }
                if (tick.Detected) { VoiceLog.Info("Wake : motif reconnu."); }
            };            _wake = listener;
            listener.Start();
            VoiceLog.Info("Wake word « Hey Patate » en écoute.");

            VoiceLog.Info($"Wake : porte {options.GateRms:F0} RMS, seuil {options.Threshold:F2}, " +
                $"modèle {SherpaWakeDetector.ResolveModelDir()}.");        }
        catch (Exception ex)
        {
            VoiceLog.Error("Wake word : " + ex.Message);
            _wake?.Dispose();
            _wake = null;
        }
    }

    private void OnWakeWord()
    {
        if (_chatRunning || _voiceRunning || _confirm.Active || _applying)
        {
            return;
        }
        VoiceLog.Info("Hey Patate détecté.");
        _face.NotifyActivity();
        _ = RunConversationAsync();
    }

    private void ToggleConversation()
    {
        if (_chatRunning && _chatCts is not null)
        {
            _chatCts.Cancel();
            return;
        }
        if (_chatRunning || _voiceRunning)
        {
            return;
        }
        _ = RunConversationAsync();
    }

    /// <summary>
    /// Discussion libre (touche D, flag --discuter) : salutations, boucle
    /// écoute → pense → répond avec émotion, adieux après 2 silences ou D.
    /// </summary>
    /// <returns>Vrai si les envois ont lâché (repli unaire demandé).</returns>
    /// <summary>Consolidation mémoire en fin de discussion (best effort, fond).</summary>
    private async Task ConsolidateMemoryAsync(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return;
        }
        try
        {
            string? updated = await MemoryStore.ConsolidateAsync(
                _memory,
                (mem, journal, ct) => new GeminiBrain(key).SummarizeMemoryAsync(mem, journal, ct),
                CancellationToken.None).ConfigureAwait(false);
            if (updated is not null)
            {
                VoiceLog.Info("Mémoire consolidée.");
            }
        }
        catch (Exception ex)
        {
            VoiceLog.Info($"Mémoire non consolidée : {ex.GetType().Name}.");
        }
    }

    private async Task<bool> RunLiveAsync(string key, CancellationToken ct)
    {
        await using var socket = new LiveClientWebSocket();
        using var mic = new LiveMic();
        using var player = new LivePlayer();
        DateTime now = DateTime.Now;
        bool pausedResume = _pause.TryResume(now);
        bool recentMemory = _memory.HasRecentActivity(now, PauseTracker.ResumeWindow);
        bool resumingUno = _unoSession.CanResume(_uno, now);
        bool resume = pausedResume || recentMemory || resumingUno;
        VoiceLog.Info(resumingUno
            ? "Uno : reprise de partie en cours (cartes réaffichées)."
            : (resume ? "Reprise de discussion (mémoire courte < 10 min)." : "Nouvelle discussion (Salut !)."));
        string livePrompt = GeminiBrain.BuildLivePrompt(
            GeminiBrain.Personality, new TabletApp.Skills.SkillLibrary().List(), _memory.BuildBlock());
        if (resumingUno)
        {
            UnoTableState? restoredTable = _unoSession.LastTable;
            Ui(() => _face.UnoTable = restoredTable);
            string? unoContext = _unoSession.BuildResumeContext(_uno, now);
            if (!string.IsNullOrEmpty(unoContext))
            {
                livePrompt += "\n\n" + unoContext;
            }
        }
        var session = new LiveSession(
            key, livePrompt, GeminiBrain.EmotionNames, RobotSounds.Names, GeminiBrain.GestureNames,
            socket, mic, player,
            new LiveCallbacks(
                OnEmotion: emotion => Ui(() =>
                {
                    if (ExpressionController.TryParse(emotion, out RobotExpression parsed))
                    {
                        _face.SetExpression(parsed);
                    }
                    _charmView.NotifyEmotion(emotion);
                    VoiceLog.Info($"Emotion : {emotion}.");
                }),
                OnGesture: gesture => { _ = RunHeadTestAsync(gesture); },
                OnSound: sound =>
                {
                    byte[]? pcm = RobotSounds.Render(sound);
                    if (pcm is not null)
                    {
                        player.PlayRaw(pcm);
                    }
                    else
                    {
                        VoiceLog.Info($"Son inconnu ignoré : {sound}.");
                    }
                },
                OnHeardTranscript: text =>
                {
                    _memory.AppendHeard(text);
                    VoiceLog.Info($"Entendu : '{text}'.");
                },
                OnRobotTranscript: text =>
                {
                    _memory.AppendRobot(text);
                    VoiceLog.Info($"Robot : {text}");
                },
                OnSpeaking: speaking => Ui(() =>
                {
                    _face.Speaking = speaking;
                    _charmView.NotifySpeech(speaking, speaking ? 0.25 : 0.0);
                }),
                OnGlow: glow => Ui(() =>
                {
                    _face.Glow = glow;
                    _charmView.NotifyListening(glow == VoiceGlow.Listening);
                    if (glow == VoiceGlow.Thinking)
                    {
                        _charmView.NotifyEmotion("thinking");
                    }
                }),
                OnUserSpeech: () => Ui(() => _face.NotifyActivity()),
                OnLog: VoiceLog.Info,
                OnTakePhoto: async (camera, ct) =>
                {
                    var facing = string.Equals(camera, "back", StringComparison.OrdinalIgnoreCase)
                        ? TabletApp.Vision.CameraFacing.Back
                        : TabletApp.Vision.CameraFacing.Front;
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    var photo = await TabletApp.Vision.CameraCapture.CaptureJpegWithInfoAsync(facing, ct: ct).ConfigureAwait(false);
                    VoiceLog.Info($"Photo ({camera}, {photo.DeviceName}) : {photo.Jpeg.Length / 1024} Ko en {watch.Elapsed.TotalSeconds:F1} s.");
                    return photo.Jpeg;
                },
                OnCalibrationRequested: () => _pendingCalibration = true,
                OnMoveHead: (yaw, pitch, roll) => { _ = MoveHeadAsync(yaw, pitch, roll); },
                OnSearchWikipedia: async (query, ct) =>
                {
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    string? summary = await _wiki.SearchSummaryAsync(query, ct).ConfigureAwait(false);
                    VoiceLog.Info($"Recherche Wikipédia « {query} » en {watch.Elapsed.TotalSeconds:F1} s.");
                    return summary ?? $"Je n'ai rien trouvé sur {query}.";
                },
                OnGetDateTime: () =>
                {
                    string dt = LocalDateTimeTool.FormatNow();
                    VoiceLog.Info($"Date/heure : {dt}");
                    return dt;
                },
                OnGetLocation: async ct =>
                {
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    DeviceLocation? loc = await _location.GetLocationAsync(ct).ConfigureAwait(false);
                    if (loc is null)
                    {
                        VoiceLog.Info($"Localisation indisponible ({watch.Elapsed.TotalSeconds:F1} s).");
                        return "Je n'arrive pas à me localiser pour le moment.";
                    }
                    VoiceLog.Info($"Localisation : {loc.PlaceLabel} ({loc.Source}, {watch.Elapsed.TotalSeconds:F1} s).");
                    return loc.FormatSummary();
                },
                OnGetWeather: async (city, day, ct) =>
                {
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    string summary = await _weather.GetWeatherSummaryAsync(city, ct, day).ConfigureAwait(false);
                    VoiceLog.Info($"Météo ({city ?? "locale"}, {day ?? "today"}) en {watch.Elapsed.TotalSeconds:F1} s : {summary}");
                    return summary;
                },
                OnLoadSkill: slug =>
                {
                    var lib = new TabletApp.Skills.SkillLibrary();
                    if (lib.TryGet(slug, out TabletApp.Skills.Skill skill))
                    {
                        VoiceLog.Info($"Skill : {skill.Slug}.");
                        if (string.Equals(skill.Slug, "uno", StringComparison.OrdinalIgnoreCase))
                        {
                            DateTime loadNow = DateTime.Now;
                            if (_unoSession.CanResume(_uno, loadNow))
                            {
                                UnoTableState? restored = _unoSession.LastTable;
                                Ui(() => _face.UnoTable = restored);
                                string? ctx = _unoSession.BuildResumeContext(_uno, loadNow);
                                VoiceLog.Info("Uno : skill chargée sur partie en cours (cartes réaffichées).");
                                return string.IsNullOrEmpty(ctx) ? skill.Body : skill.Body + "\n\n" + ctx;
                            }
                        }
                        else
                        {
                            EndUnoGame($"changement d'activité -> {skill.Slug}");
                        }
                        return skill.Body;
                    }
                    VoiceLog.Info($"Skill inconnue : {slug}.");
                    return $"Skill '{slug}' inconnue. Disponibles : {string.Join(", ", lib.List().Select(s => s.Slug))}.";
                },
                OnSearchPokemon: query =>
                {
                    EndUnoGame("jeu Pokémon");
                    string? fiche = _pokedex.Value?.FindSummary(query);
                    VoiceLog.Info($"Pokédex : {query}.");
                    return fiche ?? "Pokédex indisponible.";
                },
                OnDrawPokemon: () =>
                {
                    EndUnoGame("jeu Pokémon");
                    string? fiche = _pokedex.Value?.RandomSummary(_draw);
                    VoiceLog.Info("Pokédex : tirage.");
                    return fiche ?? "Pokédex indisponible.";
                },
                OnUnoNewGame: players =>
                {
                    DateTime ts = DateTime.Now;
                    string? replay = _unoGuard.CheckNewGame(ts);
                    if (replay is not null)
                    {
                        if (players is >= 2)
                        {
                            _uno.SetPlayerCount((int)Math.Round(players.Value));
                        }
                        UnoTableState? existing = _unoSession.LastTable;
                        if (existing is not null)
                        {
                            Ui(() => _face.UnoTable = existing);
                        }
                        VoiceLog.Info("Uno : re-donne ignorée (doublon).");
                        return replay;
                    }
                    int? playerCount = players is >= 2 ? (int)Math.Round(players.Value) : null;
                    var hand = _uno.NewGame(_draw, playerCount);
                    UnoTableState table = _unoSession.RecordNewGame(hand.Count, ts);
                    Ui(() =>
                    {
                        _face.NotifyActivity();
                        _face.UnoTable = table;
                    });
                    VoiceLog.Info($"Uno : nouvelle partie ({_uno.PlayerCount} joueurs, affichage 15 min).");
                    string message = playerCount is { } p
                        ? $"[SPEAK] Super, c'est parti pour un Uno à {p} joueurs ! J'ai mes 8 cartes secrètes. Qui commence ?"
                        : "[SPEAK] Super, c'est parti pour le Uno ! J'ai mes 8 cartes secrètes. On est combien de joueurs avec moi, et qui commence ?";
                    _unoGuard.NoteNewGame(ts, message);
                    return message;
                },
                OnUnoSetPlayers: players =>
                {
                    if (players is null or < 2)
                    {
                        return "[SPEAK] Dis-moi combien de joueurs on est en me comptant, par exemple 2 ou 3 !";
                    }
                    _uno.SetPlayerCount((int)Math.Round(players.Value));
                    VoiceLog.Info($"Uno : nombre de joueurs réglé sur {_uno.PlayerCount}.");
                    return _unoSession.EffectiveTop is null
                        ? $"[SPEAK] Compris, on joue à {_uno.PlayerCount} joueurs ! Qui commence ?"
                        : $"[SPEAK] Compris, on joue à {_uno.PlayerCount} joueurs !";
                },
                OnUnoTurn: (topText, stack, colorText, players) =>
                {
                    DateTime ts = DateTime.Now;
                    if (players is >= 2)
                    {
                        _uno.SetPlayerCount((int)Math.Round(players.Value));
                        VoiceLog.Info($"Uno : nombre de joueurs mis à jour ({_uno.PlayerCount}).");
                    }
                    TabletApp.Uno.UnoCard? top = null;
                    TabletApp.Uno.UnoColor? color = null;
                    if (!string.IsNullOrWhiteSpace(topText))
                    {
                        if (!TabletApp.Uno.UnoCard.TryParseTopWithColor(
                            topText, out TabletApp.Uno.UnoCard parsed, out TabletApp.Uno.UnoColor? implicitColor))
                        {
                            VoiceLog.Info($"Uno : dessus non compris '{topText}'.");
                            return "[SPEAK] Pardon, je n'ai pas bien compris quelle carte est sur la pile. Tu peux me la redire ?";
                        }
                        top = parsed;
                        color = implicitColor;
                    }
                    if (!string.IsNullOrWhiteSpace(colorText))
                    {
                        if (TabletApp.Uno.UnoCard.TryParseColor(colorText, out TabletApp.Uno.UnoColor parsedColor)
                            && parsedColor != TabletApp.Uno.UnoColor.Wild)
                        {
                            color = parsedColor;
                        }
                    }
                    // Si le joueur a pioché/passé son tour (top vide en cours de partie), on joue sur le sommet courant de la pile (ex. notre propre joker rouge).
                    if (top is null && _unoSession.EffectiveTop is not null)
                    {
                        top = _unoSession.EffectiveTop;
                        color ??= _unoSession.EffectiveColor;
                    }
                    string? dupe = _unoGuard.CheckPlay(ts);
                    if (dupe is not null)
                    {
                        VoiceLog.Info("Uno : tour doublon ignoré.");
                        return dupe;
                    }
                    var turn = _uno.PlayAutoTurn(top, color, (int)(stack ?? 0), _draw);
                    UnoTableState table = _unoSession.RecordAutoTurn(turn, ts);
                    Ui(() =>
                    {
                        _face.NotifyActivity();
                        _face.UnoTable = table;
                    });
                    string response = "[SPEAK] " + turn.SpokenLine;
                    if (!turn.NeedsInput)
                    {
                        string playedDesc = turn.Played.Count > 0
                            ? string.Join(", ", turn.Played.Select(c => c.ToFrench()))
                            : "pioche";
                        _unoGuard.NotePlay(ts, playedDesc, replay: false);
                        if (turn.Won)
                        {
                            _ = PlaySoundAsync("giggle");
                            Ui(() => _face.SetExpression(RobotExpression.Happy));
                        }
                        else
                        {
                            _liveSession?.PauseAfterCurrentTurn();
                        }
                        VoiceLog.Info($"Uno auto ({_uno.PlayerCount}j) : {playedDesc} sur {top?.ToFrench() ?? "(départ)"} (reste {turn.HandCount}).");
                    }
                    else
                    {
                        VoiceLog.Info($"Uno auto : attente précision ({turn.SpokenLine}).");
                    }
                    return response;
                },
                OnUnoUndo: (players, retry, topText, colorText) =>
                {
                    DateTime ts = DateTime.Now;
                    if (players is >= 2)
                    {
                        _uno.SetPlayerCount((int)Math.Round(players.Value));
                        VoiceLog.Info($"Uno : nombre de joueurs corrigé ({_uno.PlayerCount}).");
                    }
                    TabletApp.Uno.UnoTurnSnapshot? snap = _uno.UndoLastTurn();
                    if (snap is null)
                    {
                        VoiceLog.Info("Uno : annulation demandée mais aucun coup précédent.");
                        return players is >= 2
                            ? $"[SPEAK] Compris, je note qu'on est {_uno.PlayerCount} joueurs ! Par contre je n'ai pas de coup précédent à annuler."
                            : "[SPEAK] Je n'ai pas de dernier coup à annuler.";
                    }
                    _unoGuard.ResetPlay();
                    UnoTableState restored = _unoSession.RestorePreviousTurn(_uno.Hand.Count, ts);
                    Ui(() =>
                    {
                        _face.NotifyActivity();
                        _face.UnoTable = restored;
                    });
                    VoiceLog.Info($"Uno : dernier coup annulé (reste {_uno.Hand.Count}, {_uno.PlayerCount}j).");
                    if (retry == true)
                    {
                        TabletApp.Uno.UnoCard? top = snap.InputTop;
                        TabletApp.Uno.UnoColor? color = snap.InputColor;
                        int stack = snap.InputStack;
                        if (!string.IsNullOrWhiteSpace(topText))
                        {
                            if (!TabletApp.Uno.UnoCard.TryParseTopWithColor(
                                topText, out TabletApp.Uno.UnoCard parsed, out TabletApp.Uno.UnoColor? implicitColor))
                            {
                                return "[SPEAK] J'ai annulé mon dernier coup, mais je n'ai pas compris la carte sur la pile. Tu peux me la redire ?";
                            }
                            top = parsed;
                            color = implicitColor;
                            stack = 0;
                        }
                        if (!string.IsNullOrWhiteSpace(colorText)
                            && TabletApp.Uno.UnoCard.TryParseColor(colorText, out TabletApp.Uno.UnoColor parsedColor)
                            && parsedColor != TabletApp.Uno.UnoColor.Wild)
                        {
                            color = parsedColor;
                        }
                        var turn = _uno.PlayAutoTurn(top, color, stack, _draw);
                        UnoTableState table = _unoSession.RecordAutoTurn(turn, ts);
                        Ui(() =>
                        {
                            _face.NotifyActivity();
                            _face.UnoTable = table;
                        });
                        if (!turn.NeedsInput)
                        {
                            string playedDesc = turn.Played.Count > 0
                                ? string.Join(", ", turn.Played.Select(c => c.ToFrench()))
                                : "pioche";
                            _unoGuard.NotePlay(ts, playedDesc, replay: false);
                            if (turn.Won)
                            {
                                _ = PlaySoundAsync("giggle");
                                Ui(() => _face.SetExpression(RobotExpression.Happy));
                            }
                            else
                            {
                                _liveSession?.PauseAfterCurrentTurn();
                            }
                            VoiceLog.Info($"Uno corrigé ({_uno.PlayerCount}j) : {playedDesc} sur {top?.ToFrench() ?? "(départ)"} (reste {turn.HandCount}).");
                        }
                        return $"[SPEAK] Oups pardon, je corrige ! {turn.SpokenLine}";
                    }
                    return $"[SPEAK] Oups pardon, j'ai annulé mon dernier coup et repris mes cartes ! Il me reste {_uno.Hand.Count} cartes. On fait quoi ?";
                },
                OnUnoPlay: (cardsText, topText, stack, colorText) =>
                {
                    DateTime ts = DateTime.Now;
                    var cards = TabletApp.Uno.UnoCard.TryParseMany(cardsText);
                    if (cards is null)
                    {
                        return $"Je n'ai pas compris les cartes « {cardsText} ». " +
                            "Noms français séparés par des virgules, ex. '1 vert, 1 bleu'.";
                    }
                    TabletApp.Uno.UnoCard? top = null;
                    if (!string.IsNullOrWhiteSpace(topText))
                    {
                        if (!TabletApp.Uno.UnoCard.TryParse(topText, out TabletApp.Uno.UnoCard parsed))
                        {
                            return $"Je n'ai pas compris le dessus « {topText} ». Ex. '1 rouge'.";
                        }
                        top = parsed;
                    }
                    TabletApp.Uno.UnoColor? color = null;
                    if (!string.IsNullOrWhiteSpace(colorText))
                    {
                        if (!TabletApp.Uno.UnoCard.TryParseColor(colorText, out TabletApp.Uno.UnoColor parsedColor)
                            || parsedColor == TabletApp.Uno.UnoColor.Wild)
                        {
                            return $"Couleur « {colorText} » inconnue : rouge, jaune, vert ou bleu.";
                        }
                        color = parsedColor;
                    }
                    string? dupe = _unoGuard.CheckPlay(ts);
                    if (dupe is not null)
                    {
                        VoiceLog.Info("Uno : coup doublon ignoré.");
                        return dupe;
                    }
                    var result = _uno.Play(cards, top, (int)(stack ?? 0), color);
                    if (result.Ok && result.Top is not null)
                    {
                        _unoGuard.NotePlay(ts, result.Top.ToFrench(), result.Replay);
                    }
                    UnoTableState table = _unoSession.RecordPlay(cards, top, color, result, ts);
                    Ui(() =>
                    {
                        _face.NotifyActivity();
                        _face.UnoTable = table;
                    });
                    if (result.Ok && !result.Replay && !result.Won)
                    {
                        _liveSession?.PauseAfterCurrentTurn();
                    }
                    VoiceLog.Info($"Uno : {cardsText} sur {topText ?? "(départ)"} -> {(result.Ok ? "ok" : "refusé")}.");
                    return result.Message;
                },
                OnUnoDraw: (count, topText) =>
                {
                    DateTime ts = DateTime.Now;
                    if (!_uno.Started)
                    {
                        return "Aucune partie en cours : appelle uno_new_game.";
                    }
                    string? replay = _unoGuard.CheckDraw(ts);
                    if (replay is not null)
                    {
                        VoiceLog.Info("Uno : pioche doublon ignorée.");
                        return replay;
                    }
                    TabletApp.Uno.UnoCard? top = null;
                    if (!string.IsNullOrWhiteSpace(topText))
                    {
                        if (!TabletApp.Uno.UnoCard.TryParse(topText, out TabletApp.Uno.UnoCard parsed))
                        {
                            return $"Je n'ai pas compris le dessus « {topText} ». Ex. '1 rouge'.";
                        }
                        top = parsed;
                    }
                    var drawn = _uno.Draw((int)(count ?? 1), _draw);
                    UnoTableState table = _unoSession.RecordDraw(top, _uno.Hand.Count, ts);
                    Ui(() =>
                    {
                        _face.NotifyActivity();
                        _face.UnoTable = table;
                    });
                    _liveSession?.PauseAfterCurrentTurn();
                    VoiceLog.Info($"Uno : pioche {drawn.Count}.");
                    string message = "Tu as pioché " + string.Join(", ", drawn.Select(c => $"« {c.ToFrench()} »"))
                        + ". Tu n'as PAS posé de carte ce tour-ci : annonce à voix haute que tu pioches et passe ton tour. "
                        + $"Ta main ({_uno.Hand.Count}) : "
                        + string.Join(", ", _uno.Hand.Select(c => $"« {c.ToFrench()} »")) + ".";
                    _unoGuard.NoteDraw(ts, message);
                    return message;
                },
                OnUnoSetPile: (topText, colorText) =>
                {
                    DateTime ts = DateTime.Now;
                    if (!_uno.Started)
                    {
                        return "Aucune partie en cours : appelle uno_new_game.";
                    }
                    if (!TabletApp.Uno.UnoCard.TryParse(topText, out TabletApp.Uno.UnoCard top))
                    {
                        return $"Je n'ai pas compris la pile « {topText} ». Redemande ou montre-la moi.";
                    }
                    TabletApp.Uno.UnoColor? color = null;
                    if (!string.IsNullOrWhiteSpace(colorText))
                    {
                        if (!TabletApp.Uno.UnoCard.TryParseColor(colorText, out TabletApp.Uno.UnoColor parsedColor)
                            || parsedColor == TabletApp.Uno.UnoColor.Wild)
                        {
                            return $"Couleur « {colorText} » inconnue : rouge, jaune, vert ou bleu.";
                        }
                        color = parsedColor;
                    }
                    UnoTableState table = _unoSession.RecordSetPile(top, color, _uno.Hand.Count, ts);
                    Ui(() =>
                    {
                        _face.NotifyActivity();
                        _face.UnoTable = table;
                    });
                    VoiceLog.Info($"Uno : pile {top.ToFrench()}.");
                    if (top.IsWild && color is null)
                    {
                        return $"Compris, la pile est « {top.ToFrench()} ». Demande la couleur choisie avant de jouer.";
                    }
                    var playable = _uno.PlayableCards(top, color);
                    if (playable.Count > 0)
                    {
                        string list = string.Join(", ", playable.Select(c => $"« {c.ToFrench()} »"));
                        return $"Compris, la pile est « {top.ToFrench()} ». Cartes jouables de ta main ({_uno.Hand.Count}) : {list}. "
                            + $"Appelle uno_play_cards avec l'une d'elles et top='{top.ToFrench()}'.";
                    }
                    return $"Compris, la pile est « {top.ToFrench()} ». Aucune carte jouable dans ta main ({_uno.Hand.Count}) : "
                        + $"appelle uno_draw(count=1, top='{top.ToFrench()}') et annonce que tu pioches.";
                },
                OnUnoEndGame: () =>
                {
                    EndUnoGame("demandé par l'enfant");
                    return "Les cartes de Uno sont rangées et ton visage est de nouveau affiché.";
                },
                OnSpeechRms: rms => _charmView.NotifySpeech(true, rms),
                OnCustomizeAvatar: (avatar, outfit, theme) => Ui(() =>
                {
                    _charmView.Client.SendCustomize(avatar, outfit, theme);
                    _ = _charmEvents.UpdateProfileAsync(avatar, outfit, theme);
                })),
            voiceName: LiveProtocol.ResolveVoice());
        _liveSession = session;
        session.Greeting = LiveSession.SelectGreeting(resume, resumingUno);
        using TurnRecorder? debugRecorder =
            Program.RecordDebug || DebugOptions.Load().RecordAudio ? new TurnRecorder() : null;
        if (debugRecorder is not null)
        {
            VoiceLog.Info($"Debug audio : {TurnRecorder.DefaultDir}.");
        }
        session.Recorder = debugRecorder;
        try
        {
            await session.RunAsync(ct);
            return session.SendFailed;
        }
        finally
        {
            _liveSession = null;
            DateTime endedAt = DateTime.Now;
            if (session.EndedByTool)
            {
                EndUnoGame("fin de discussion");
            }
            if (session.PausedByTool)
            {
                _pause.Pause(endedAt);
                bool keepUnoTable = _unoSession.ShouldKeepTableVisible(_uno, endedAt);
                if (!keepUnoTable)
                {
                    Ui(() => _face.SetExpression(RobotExpression.Tired, clearUnoTable: true));
                    _ = PlaySoundAsync("pause");
                }
                Ui(() => _face.Glow = VoiceGlow.None);
                VoiceLog.Info(keepUnoTable
                    ? "Uno : en attente du prochain tour (cartes affichées 15 min, micro coupé)."
                    : "Discussion en pause (contexte gardé 10 min).");
            }
            else
            {
                _ = ConsolidateMemoryAsync(key);
            }
        }
    }

    private async Task RunUnaryAsync(string key, RobotExpression previous, CancellationToken ct)
    {
        var speech = new GeminiSpeech(key);
        var brain = new GeminiBrain(key);
        var chat = new Conversation(
            (duration, _) => ListenAsync(speech, duration, ct),
            async (history, heard, _) =>
            {
                Ui(() => _face.SetExpression(RobotExpression.Thinking));
                Ui(() => _face.Glow = VoiceGlow.Thinking);
                Ui(() => _face.NotifyActivity());
                _memory.AppendHeard(heard);
                var watch = System.Diagnostics.Stopwatch.StartNew();
                var thought = await brain.ThinkAsync(history, heard, ct, _memory.BuildBlock());
                string son = thought.Sound is null ? "" : $" + son {thought.Sound}";
                VoiceLog.Info($"Pense : '{thought.Reply ?? "(rien)"}' + " +
                    $"{thought.Emotion ?? "(neutre)"}{son} ({watch.Elapsed.TotalSeconds:F1} s).");
                return thought;
            },
            async (text, _) =>
            {
                _memory.AppendRobot(text);
                await SpeakAsync(speech, text, ct).ConfigureAwait(false);
            },
            expr => Ui(() => _face.SetExpression(expr)),
            playSound: (sound, _) => PlaySoundAsync(sound));
        _conversation = chat;
        try
        {
            await chat.RunAsync(previous, ct);
        }
        finally
        {
            _conversation = null;
            _ = ConsolidateMemoryAsync(key);
        }
    }

    /// <summary>Tap pendant une discussion : retour écoute ou fin, selon l'état visible.</summary>
    internal enum ConversationTapAction
    {
        BackToListening,
        EndDiscussion,
    }

    internal static ConversationTapAction ConversationTap(VoiceGlow glow, bool speaking) =>
        glow == VoiceGlow.Thinking || speaking
            ? ConversationTapAction.BackToListening
            : ConversationTapAction.EndDiscussion;

    private void TapConversation()
    {
        if (!_chatRunning)
        {
            return;
        }
        if (ConversationTap(_face.Glow, _face.Speaking) == ConversationTapAction.BackToListening)
        {
            _liveSession?.InterruptToListening();
            _conversation?.CancelTurn();
            VoiceLog.Info("Tap : retour à l'écoute.");
        }
        else if (_chatCts is not null)
        {
            VoiceLog.Info("Tap : fin de discussion.");
            _chatCts.Cancel();
        }
    }

    private void EndUnoGame(string reason)
    {
        bool hadUno = _uno.Started || _unoSession.LastTable is not null || _face.UnoTable is not null;
        _uno.Reset();
        _unoSession.Clear();
        _liveSession?.SetIdleTimeout(TimeSpan.FromSeconds(60));
        Ui(() => _face.UnoTable = null);
        if (hadUno)
        {
            VoiceLog.Info($"Uno : fin de partie ({reason}), retour au visage.");
        }
    }

    private void Ui(Action action)
    {
        try
        {
            if (InvokeRequired)
            {
                BeginInvoke(action);
            }
            else
            {
                action();
            }
        }
        catch (ObjectDisposedException)
        {
        }
        catch (InvalidOperationException)
        {
        }
    }

    private async Task RunConversationAsync()
    {
        if (_chatRunning)
        {
            return;
        }
        _chatRunning = true;
        _conversationStartedAtUtc = DateTime.UtcNow;
        _charmView.Overlay.SetInConversation(true);
        _charmView.RefreshOverlay();
        _chatCts = new CancellationTokenSource();
        _confirm.Cancel();
        _face.Concentrated = true;
        _wake?.Stop();
        VoiceLog.Info($"Prompt voix v{GeminiBrain.PromptVersion} (" +
            (GeminiBrain.PersonalityCustom ? "personnalisé" : "défaut") + ").");
        RobotExpression previous = _face.CurrentExpression;
        try
        {
            string endpoint = LiveProtocol.ResolveEndpoint();
            bool customEndpoint = LiveProtocol.IsCustomEndpoint(endpoint);
            string? resolvedKey = GeminiKey.Resolve();
            if (!customEndpoint && string.IsNullOrWhiteSpace(resolvedKey))
            {
                throw new InvalidOperationException("Clé Gemini manquante.");
            }
            string key = resolvedKey ?? "";
            if (customEndpoint)
            {
                VoiceLog.Info($"Live : endpoint local {endpoint}.");
            }
            try
            {
                if (await RunLiveAsync(key, _chatCts.Token))
                {
                    if (!string.IsNullOrWhiteSpace(key))
                    {
                        VoiceLog.Info("Live : envois en échec, repli unaire.");
                        await RunUnaryAsync(key, previous, _chatCts.Token);
                    }
                    else
                    {
                        VoiceLog.Info("Live : envois en échec (pas de clé Gemini pour repli unaire).");
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (!string.IsNullOrWhiteSpace(key))
                {
                    VoiceLog.Error($"Live : {ex.Message} - repli unaire.");
                    await RunUnaryAsync(key, previous, _chatCts.Token);
                }
                else
                {
                    throw;
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            VoiceLog.Error(ex.Message);
            _ = PlaySoundAsync("erreur");
            _face.SetExpression(RobotExpression.Dead);
            await Task.Delay(TimeSpan.FromSeconds(2));
            _face.SetExpression(previous);
        }
        finally
        {
            _face.Concentrated = false;
            if (!_unoSession.ShouldKeepTableVisible(_uno, DateTime.Now))
            {
                _face.UnoTable = null;
            }
            _wake?.Start();
            _chatRunning = false;
            _charmView.Overlay.SetInConversation(false);
            _charmView.NotifyListening(false);
            _charmView.NotifySpeech(false, 0.0);
            _charmView.RefreshOverlay();
            _chatCts?.Dispose();
            _chatCts = null;
            if (_pendingCalibration)
            {
                _pendingCalibration = false;
                _ = RunEnrollAsync();
            }
        }
    }

    /// <summary>Joue un petit son robot (nom inconnu ignoré, jamais d'exception).</summary>
    private async Task PlaySoundAsync(string name)
    {
        try
        {
            byte[]? pcm = RobotSounds.Render(name);
            if (pcm is null)
            {
                VoiceLog.Info($"Son inconnu ignoré : {name}.");
                return;
            }
            await NAudioVoice.PlayAsync(RobotSounds.ToWav(pcm, 24000), CancellationToken.None, raw: true);
        }
        catch (Exception ex)
        {
            VoiceLog.Info($"Son {name} impossible : {ex.Message}.");
        }
    }

    private async Task SpeakAsync(GeminiSpeech speech, string text, CancellationToken ct)
    {
        VoiceLog.Info($"Robot : {text}");
        Ui(() => _face.Glow = VoiceGlow.None);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        byte[]? asset = WakeEnrollment.LoadPrompt(text);
        byte[] wav;
        if (asset is not null)
        {
            wav = asset;
        }
        else if (await TrySpeakViaLocalServerAsync(text, ct) is { Length: > 44 } localWav)
        {
            wav = localWav;
            VoiceLog.Info($"Synthèse locale : {watch.Elapsed.TotalSeconds:F1} s.");
        }
        else
        {
            wav = await speech.SpeakAsync(text, ct);
            VoiceLog.Info($"Synthèse : {watch.Elapsed.TotalSeconds:F1} s.");
        }
        watch.Restart();
        Ui(() => _face.Speaking = true);
        try
        {
            await NAudioVoice.PlayAsync(wav, ct);
        }
        finally
        {
            Ui(() => _face.Speaking = false);
        }
        VoiceLog.Info($"Lecture : {watch.Elapsed.TotalSeconds:F1} s.");
    }

    private static async Task<byte[]?> TrySpeakViaLocalServerAsync(string text, CancellationToken ct)
    {
        string endpoint = LiveProtocol.ResolveEndpoint();
        if (!LiveProtocol.IsCustomEndpoint(endpoint))
        {
            return null;
        }
        try
        {
            if (!Uri.TryCreate(endpoint, UriKind.Absolute, out Uri? wsUri))
            {
                return null;
            }
            string scheme = wsUri.Scheme.Equals("wss", StringComparison.OrdinalIgnoreCase) ? "https" : "http";
            string url = $"{scheme}://{wsUri.Authority}/api/tts";
            using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            string payload = System.Text.Json.JsonSerializer.Serialize(new { text });
            using var content = new System.Net.Http.StringContent(payload, System.Text.Encoding.UTF8, "application/json");
            using var resp = await http.PostAsync(url, content, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return null;
            }
            return await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }

    private async Task<string?> ListenAsync(GeminiSpeech speech, TimeSpan duration, CancellationToken ct)
    {
        _face.Glow = VoiceGlow.Listening;
        try
        {
            // Laisse mourir l'écho de notre propre voix avant d'enregistrer.
            await Task.Delay(400, ct);
            VoiceClip clip = await NAudioVoice.RecordAsync(duration, ct);
            VoiceLog.Info($"Écoute : {clip.RecordedFor.TotalSeconds:F1} s, " +
                $"parole={(clip.HadSpeech ? "oui" : "non")}, RMS max {clip.PeakRms:F0}.");
            if (!clip.HadSpeech)
            {
                return null;
            }
            _face.Glow = VoiceGlow.Thinking;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            string? heard = await speech.TranscribeAsync(clip.Wav, ct);
            VoiceLog.Info($"Entendu : '{heard ?? "(rien)"}' (STT {watch.Elapsed.TotalSeconds:F1} s).");
            return heard;
        }
        finally
        {
            Ui(() => _face.Glow = VoiceGlow.None);
        }
    }

    private void SetFaceAndCharmExpression(RobotExpression expr)
    {
        _face.SetExpression(expr);
        _charmView.NotifyExpression(expr);
    }

    private void OnDeviceShaken(double intensity)
    {
        VoiceLog.Info($"Capteur : secousse détectée ({intensity:F2} G).");
        _face.NotifyActivity();
        SetFaceAndCharmExpression(RobotExpression.Dizzy);
        _charmView.Client.SendShake(intensity);
        _charmView.SetSensorHudSummary(_sensors.BuildHudSummary());
        _ = PlaySoundAsync("oops");
    }

    private void OnDeviceFlipChanged(bool faceDown)
    {
        VoiceLog.Info(faceDown ? "Capteur : tablette retournée face contre table (mode silencieux/veille)." : "Capteur : tablette relevée.");
        _charmView.Client.SendFlip(faceDown);
        _charmView.SetSensorHudSummary(_sensors.BuildHudSummary());
        _ = _charmEvents.SendContextUpdateAsync(_sensors.BatteryPercent, _sensors.IsPlugged, faceDown ? "face_down" : "awake");
        if (faceDown)
        {
            _face.FallAsleep();
            _charmView.Client.SendSleepMode(true);
            if (_chatRunning && _chatCts is not null)
            {
                _chatCts.Cancel();
            }
        }
        else
        {
            _face.WakeUp();
            _charmView.Client.SendSleepMode(false);
        }
    }

    private void OnDeviceOrientationChanged(int angle)
    {
        VoiceLog.Info($"Capteur : orientation {angle}°.");
        _charmView.Client.SendOrientation(angle);
        _charmView.SetSensorHudSummary(_sensors.BuildHudSummary());
        if (angle == 180)
        {
            SetFaceAndCharmExpression(RobotExpression.Shocked);
            _ = PlaySoundAsync("oops");
        }
    }

    private void OnDevicePowerChanged(bool plugged, int batteryPct, bool lowBatteryAlert)
    {
        VoiceLog.Info($"Capteur : chargeur={(plugged ? "branché" : "débranché")}, batterie={batteryPct}%.");
        _charmView.Client.SendPower(plugged, batteryPct);
        _charmView.SetSensorHudSummary(_sensors.BuildHudSummary());
        _ = _charmEvents.SendContextUpdateAsync(batteryPct, plugged, _sensors.IsFaceDown ? "face_down" : "awake");
        if (plugged)
        {
            _face.NotifyActivity();
            SetFaceAndCharmExpression(RobotExpression.Happy);
            _charmView.NotifyEmotion("charging", 3200);
            _ = PlaySoundAsync("giggle");
        }
        else if (lowBatteryAlert)
        {
            SetFaceAndCharmExpression(RobotExpression.Tired);
            _ = PlaySoundAsync("sad");
            _ = SpeakCharmTextAsync("Oups, ma batterie est un peu fatiguée. Tu peux me brancher ?");
        }
    }

    private void OnProactivePingReceived(CharmProactivePing ping)
    {
        VoiceLog.Info($"Charm ping proactif [{ping.Kind}] : {ping.Title}");
        _face.NotifyActivity();
        _charmView.Overlay.SetPendingPing(ping);
        _charmView.RefreshOverlay();
        _charmView.NotifyEmotion(ping.Emotion, 4000);
        _charmView.Client.SendAlert(true, ping.Kind);
        if (ExpressionController.TryParse(ping.Emotion, out RobotExpression parsed))
        {
            _face.SetExpression(parsed);
        }
        if (!string.IsNullOrWhiteSpace(ping.Sound))
        {
            _ = PlaySoundAsync(ping.Sound);
        }
        if (ping.AutoSpeak && !_chatRunning && !_voiceRunning && !string.IsNullOrWhiteSpace(ping.SpokenSummary))
        {
            _ = OpenPendingPingAsync(ping);
        }
    }

    private async Task OpenPendingPingAsync(CharmProactivePing ping)
    {
        _charmView.Overlay.SetPendingPing(null);
        _charmView.RefreshOverlay();
        _charmView.Client.SendAlert(false, ping.Kind);
        _ = _charmEvents.SendPingAckAsync(ping.Id, "opened");
        if (!string.IsNullOrWhiteSpace(ping.SpokenSummary))
        {
            await SpeakCharmTextAsync(ping.SpokenSummary).ConfigureAwait(false);
        }
    }

    private void OnApprovalRequestReceived(CharmApprovalRequest req)
    {
        VoiceLog.Info($"Charm approbation demandée [{req.Id}] : {req.Title} ({req.TimeoutSeconds}s)");
        _face.NotifyActivity();
        _charmView.Overlay.SetActiveApproval(req);
        _charmView.RefreshOverlay();
        SetFaceAndCharmExpression(RobotExpression.Confirm);
        _ = PlaySoundAsync("curious");
        if (!_chatRunning && !_voiceRunning && !string.IsNullOrWhiteSpace(req.Summary))
        {
            _ = SpeakCharmTextAsync(req.Summary);
        }
    }

    private void ResolveActiveApproval(bool approved)
    {
        CharmApprovalRequest? active = _charmView.Overlay.Capture().ActiveApproval;
        if (active is null)
        {
            return;
        }
        _charmView.Overlay.SetActiveApproval(null);
        _charmView.RefreshOverlay();
        _ = _charmEvents.SendApprovalResponseAsync(active.Id, approved);
        SetFaceAndCharmExpression(approved ? RobotExpression.Happy : RobotExpression.Neutral);
        _ = PlaySoundAsync(approved ? "giggle" : "sad");
        VoiceLog.Info($"Charm approbation [{active.Id}] : {(approved ? "APPROUVÉE" : "REFUSÉE")}.");
    }

    private void CheckApprovalExpiration()
    {
        CharmApprovalRequest? active = _charmView.Overlay.Capture().ActiveApproval;
        if (active is not null && active.IsExpired(DateTime.UtcNow))
        {
            _charmView.Overlay.SetActiveApproval(null);
            _charmView.RefreshOverlay();
            SetFaceAndCharmExpression(RobotExpression.Neutral);
            VoiceLog.Info($"Charm approbation [{active.Id}] expirée (fail-safe 30 s).");
        }
    }

    private async Task TriggerDevProactivePingAsync()
    {
        bool sentViaServer = await _charmEvents.TriggerTestPingAsync().ConfigureAwait(true);
        if (!sentViaServer)
        {
            // Mode hors-ligne : simule localement un ping proactif pour tester le badge cloche & la lecture au tap.
            OnProactivePingReceived(new CharmProactivePing(
                Id: $"dev_{Guid.NewGuid():N}"[..10],
                Kind: "reminder",
                Title: "Goûter dans 5 minutes",
                SpokenSummary: "Coucou ! Il est l'heure du goûter dans cinq minutes.",
                Emotion: "happy",
                Sound: "giggle",
                AutoSpeak: false,
                ReceivedAtUtc: DateTime.UtcNow));
        }
    }

    private async Task SpeakCharmTextAsync(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }
        try
        {
            byte[]? wav = await TrySpeakViaLocalServerAsync(text, CancellationToken.None).ConfigureAwait(false);
            if (wav is null && GeminiKey.Resolve() is { Length: > 0 } key)
            {
                wav = await new GeminiSpeech(key).SpeakAsync(text, CancellationToken.None).ConfigureAwait(false);
            }
            if (wav is { Length: > 44 })
            {
                Ui(() =>
                {
                    _face.Speaking = true;
                    _charmView.NotifySpeech(true, 0.45);
                });
                try
                {
                    await NAudioVoice.PlayAsync(wav, CancellationToken.None).ConfigureAwait(false);
                }
                finally
                {
                    Ui(() =>
                    {
                        _face.Speaking = false;
                        _charmView.NotifySpeech(false, 0.0);
                    });
                }
            }
        }
        catch (Exception ex)
        {
            VoiceLog.Info($"Synthèse proactive impossible : {ex.Message}");
        }
    }

    private async Task CaptureQuickPhotoAsync()
    {
        try
        {
            VoiceLog.Info("Photo rapide : capture caméra arrière (Back)...");
            _ = PlaySoundAsync("curious");
            var photo = await TabletApp.Vision.CameraCapture.CaptureJpegWithInfoAsync(
                TabletApp.Vision.CameraFacing.Back, ct: CancellationToken.None).ConfigureAwait(false);
            VoiceLog.Info($"Photo rapide capturée ({photo.DeviceName}) : {photo.Jpeg.Length / 1024} Ko.");
            if (_liveSession is { } live)
            {
                await live.SendQuickPhotoAsync(photo.Jpeg, "Regarde ce que je viens de te montrer en photo !").ConfigureAwait(false);
            }
            else if (!_chatRunning && !_voiceRunning)
            {
                // Lance une session vocale si aucune n'était active.
                Ui(() => _ = RunConversationAsync());
            }
        }
        catch (Exception ex)
        {
            VoiceLog.Info($"Photo rapide impossible : {ex.Message}");
            _ = PlaySoundAsync("oops");
        }
    }

    private void OnPointerDown(Point location)
    {
        _face.NotifyActivity();

        // 1. Overlays prioritaires (approbation ✗ / ✓, tiroir personnalisation, cloche, caméra rapide)
        CharmOverlayHit hit = CharmOverlayPainter.HitTest(_charmView.Overlay, location.X, location.Y, ClientSize.Width, ClientSize.Height);
        if (hit.Kind != CharmOverlayHitKind.None)
        {
            HandleOverlayHit(hit);
            _touchClassifier.Reset();
            return;
        }
        if (_charmView.Overlay.Capture().ActiveApproval is not null)
        {
            // Bloque les autres taps tant qu'une approbation modale est affichée.
            _touchClassifier.Reset();
            return;
        }

        // 2. Dialogue de confirmation système existant (Quitter / MAJ) + zones coins
        if (_confirm.Active)
        {
            (float vx, float vy) = FacePainter.ToView(
                location.X, location.Y, ClientSize.Width, ClientSize.Height);
            switch (_confirm.Tap(vx, vy))
            {
                case ConfirmTap.Cancelled:
                    SetFaceAndCharmExpression(_confirm.Previous);
                    break;
                case ConfirmTap.Confirmed:
                    if (_confirm.Purpose == ConfirmPurpose.Quit)
                    {
                        Close();
                    }
                    else
                    {
                        SetFaceAndCharmExpression(_confirm.Previous);
                        if (!_applying)
                        {
                            _ = DownloadAndApplyAsync();
                        }
                    }
                    break;
                case ConfirmTap.Ignored:
                    break;
            }
            _touchClassifier.Reset();
            return;
        }

        if (ConfirmDialog.QuitHit(location))
        {
            _confirm.Show(_face.CurrentExpression, ConfirmPurpose.Quit);
            SetFaceAndCharmExpression(RobotExpression.Confirm);
            _touchClassifier.Reset();
            return;
        }
        if (_face.UpdateAvailable && !_applying && ConfirmDialog.IconHit(location, ClientSize.Width))
        {
            _confirm.Show(_face.CurrentExpression, ConfirmPurpose.Update);
            SetFaceAndCharmExpression(RobotExpression.Confirm);
            _touchClassifier.Reset();
            return;
        }

        _touchClassifier.OnPointerDown(location.X, location.Y, _uiClock.Elapsed);
    }

    private void OnPointerMove(Point location)
    {
        TouchGestureResult res = _touchClassifier.OnPointerMove(location.X, location.Y, ClientSize.Width, ClientSize.Height, _uiClock.Elapsed);
        if (res.Kind != TouchGestureKind.None)
        {
            HandleTouchGesture(res);
        }
    }

    private void OnPointerUp(Point location)
    {
        TouchGestureResult res = _touchClassifier.OnPointerUp(location.X, location.Y, ClientSize.Width, ClientSize.Height, _uiClock.Elapsed);
        if (res.Kind != TouchGestureKind.None)
        {
            HandleTouchGesture(res);
        }
    }

    private void HandleOverlayHit(CharmOverlayHit hit)
    {
        switch (hit.Kind)
        {
            case CharmOverlayHitKind.ApprovalReject:
                ResolveActiveApproval(false);
                break;
            case CharmOverlayHitKind.ApprovalConfirm:
                ResolveActiveApproval(true);
                break;
            case CharmOverlayHitKind.BellBadge:
                if (_charmView.Overlay.Capture().PendingPing is { } ping)
                {
                    _ = OpenPendingPingAsync(ping);
                }
                break;
            case CharmOverlayHitKind.QuickPhotoButton:
                _ = CaptureQuickPhotoAsync();
                break;
            case CharmOverlayHitKind.DrawerClose:
                _charmView.Overlay.SetDrawerOpen(false);
                _charmView.RefreshOverlay();
                break;
            case CharmOverlayHitKind.SelectAvatar when !string.IsNullOrWhiteSpace(hit.Value):
                _charmView.Overlay.SetCustomization(hit.Value, "", "");
                _charmView.Client.SendCustomize(avatar: hit.Value);
                _ = _charmEvents.UpdateProfileAsync(avatar: hit.Value);
                _charmView.RefreshOverlay();
                break;
            case CharmOverlayHitKind.SelectOutfit when !string.IsNullOrWhiteSpace(hit.Value):
                _charmView.Overlay.SetCustomization("", hit.Value, "");
                _charmView.Client.SendCustomize(outfit: hit.Value);
                _ = _charmEvents.UpdateProfileAsync(outfit: hit.Value);
                _charmView.RefreshOverlay();
                break;
            case CharmOverlayHitKind.SelectTheme when !string.IsNullOrWhiteSpace(hit.Value):
                _charmView.Overlay.SetCustomization("", "", hit.Value);
                _charmView.Client.SendCustomize(theme: hit.Value);
                _ = _charmEvents.UpdateProfileAsync(theme: hit.Value);
                _charmView.RefreshOverlay();
                break;
            case CharmOverlayHitKind.CancelTask when !string.IsNullOrWhiteSpace(hit.Value):
                _ = CancelDrawerTaskAsync(hit.Value);
                break;
        }
    }

    private async Task CancelDrawerTaskAsync(string taskId)
    {
        await _charmEvents.CancelTaskAsync(taskId).ConfigureAwait(true);
        IReadOnlyList<CharmTaskCard> refreshed = await _charmEvents.FetchTasksAsync().ConfigureAwait(true);
        _charmView.Overlay.SetTasks(refreshed);
        _charmView.RefreshOverlay();
    }

    private void HandleTouchGesture(TouchGestureResult gesture)
    {
        switch (gesture.Kind)
        {
            case TouchGestureKind.SwipeFromRightEdge:
                bool nextOpen = !_charmView.Overlay.Capture().DrawerOpen;
                _charmView.Overlay.SetDrawerOpen(nextOpen);
                _charmView.RefreshOverlay();
                if (nextOpen)
                {
                    _ = RefreshDrawerTasksAsync();
                }
                break;

            case TouchGestureKind.SwipeDown:
                _ = CaptureQuickPhotoAsync();
                break;

            case TouchGestureKind.Pet:
                VoiceLog.Info($"Fidget : caresse ({gesture.NormX:F2}, {gesture.NormY:F2}).");
                _charmView.Client.SendTouch("pet", gesture.NormX, gesture.NormY);
                SetFaceAndCharmExpression(RobotExpression.Love);
                _ = PlaySoundAsync("giggle");
                break;

            case TouchGestureKind.Tickle:
                VoiceLog.Info($"Fidget : chatouille ({gesture.NormX:F2}, {gesture.NormY:F2}).");
                // Si le premier tap vient à peine de lancer la voix (< 900 ms), on l'annule pour rester en mode jeu/fidget.
                if (_chatRunning && (DateTime.UtcNow - _conversationStartedAtUtc).TotalMilliseconds < 1100 && _chatCts is not null)
                {
                    _chatCts.Cancel();
                }
                _charmView.Client.SendTouch("tickle", gesture.NormX, gesture.NormY);
                SetFaceAndCharmExpression(RobotExpression.Laugh);
                _ = PlaySoundAsync("giggle");
                break;

            case TouchGestureKind.Tap:
                if (_charmView.Overlay.Capture().PendingPing is { } ping)
                {
                    _ = OpenPendingPingAsync(ping);
                    return;
                }
                if (_chatRunning)
                {
                    TapConversation();
                }
                else if (!_voiceRunning && !_applying)
                {
                    _ = RunConversationAsync();
                }
                break;
        }
    }

    private async Task RefreshDrawerTasksAsync()
    {
        IReadOnlyList<CharmTaskCard> tasks = await _charmEvents.FetchTasksAsync().ConfigureAwait(true);
        _charmView.Overlay.SetTasks(tasks);
        _charmView.RefreshOverlay();
    }

    /// <summary>
    /// Les touchers/clics arrivent au contrôle sous le doigt (canvas 2D ou D3D11), pas au
    /// formulaire : ce filtre intercepte DOWN/MOVE/UP au niveau applicatif pour les gestes Fidget,
    /// overlays tactiles et coins système.
    /// </summary>
    private sealed class TapMessageFilter : IMessageFilter
    {
        private const int WM_LBUTTONDOWN = 0x0201;
        private const int WM_MOUSEMOVE = 0x0200;
        private const int WM_LBUTTONUP = 0x0202;

        private readonly MainForm _form;

        public TapMessageFilter(MainForm form)
        {
            _form = form;
        }

        public bool PreFilterMessage(ref Message m)
        {
            if (m.Msg is WM_LBUTTONDOWN or WM_MOUSEMOVE or WM_LBUTTONUP)
            {
                Control? target = Control.FromHandle(m.HWnd);
                if (target is null || (target != _form && !_form.Contains(target)))
                {
                    return false;
                }
                Point location = _form.PointToClient(MousePosition);
                if (m.Msg == WM_LBUTTONDOWN)
                {
                    _form.OnPointerDown(location);
                }
                else if (m.Msg == WM_MOUSEMOVE)
                {
                    _form.OnPointerMove(location);
                }
                else if (m.Msg == WM_LBUTTONUP)
                {
                    _form.OnPointerUp(location);
                }
            }
            return false;
        }
    }
}
