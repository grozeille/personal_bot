using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using MuseTablet.Muse;
using MuseTablet.UI;

namespace MuseTablet;

internal static class Program
{
    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int processId);

    [STAThread]
    private static void Main(string[] args)
    {
        Velopack.VelopackApp.Build().Run();
        AttachConsole(-1);

        if (args.Contains("--reset-audio"))
        {
            Environment.ExitCode = MuseAudioRecovery.RunElevatedAudioResetCommand();
            return;
        }

        string? stateDir = ReadOption(args, "--state-dir");
        string? vmId = ReadOption(args, "--vm-id");
        bool mainChat = args.Contains("--main-chat");
        string? sideChatSessionId = mainChat ? null : (ReadOption(args, "--session-id") ?? MuseLiveLink.DefaultSideChatSessionId);
        bool startWithAvatar = args.Contains("--avatar");
        string displayName = ReadOption(args, "--name") ?? "Patate";
        bool wakeWordEnabled = !args.Contains("--no-wake-word");
        float wakeThreshold = ParseRange(ReadOption(args, "--wake-threshold"), 0.05f, 0.99f, 0.70f);
        float pitchFactor = ParseRange(ReadOption(args, "--pitch"), 0.5f, 2.0f, MuseVoiceNoteClient.DefaultPitchFactor);
        float robotMix = ParseRange(ReadOption(args, "--robot"), 0.0f, 1.0f, MuseVoiceNoteClient.DefaultRobotMix);
        // --windowed : fenêtre bordée centrée (test local) au lieu du plein écran sans bordure ;
        // --size WxH explicite reste prioritaire.
        Size? windowSize = ParseSize(ReadOption(args, "--size"))
            ?? (args.Contains("--windowed") ? new Size(1024, 720) : null);
        string? updateSource = ReadOption(args, "--update-source");
        string? sttUrl = ReadOption(args, "--stt-url");
        bool autoTestPhoto = args.Contains("--test-photo");
        string? previewEmotion = ReadOption(args, "--preview-emotion");

        var store = new MuseCredentialStore(stateDir);

        if (args.Contains("--info"))
        {
            MuseIdentityRecord? id = store.LoadIdentity();
            MusePairingRecord? pairing = store.LoadPairing();
            Console.WriteLine($"StateDir  : {store.StateDirectory}");
            Console.WriteLine($"Paired    : {(pairing is not null ? "OUI" : "NON")}");
            Console.WriteLine($"SideChat  : {(sideChatSessionId ?? "(discussion principale)")}");
            if (id is not null) Console.WriteLine($"DeviceId  : {id.DeviceId}");
            if (pairing is not null)
            {
                Console.WriteLine($"NodeId    : {pairing.NodeId}");
                Console.WriteLine($"Username  : {pairing.Username}");
                Console.WriteLine($"NoiseHost : {MuseApiClient.ResolveNoiseHost(pairing.NoiseHost)}");
                Console.WriteLine($"ApiRoot   : {MuseApiClient.ResolveApiRoot(pairing.ApiUrlV2)}");
            }
            return;
        }

        string? deleteAppName = ReadOption(args, "--delete-app");
        if (deleteAppName is not null || args.Contains("--list-apps"))
        {
            var tools = new MuseDeviceTools(appsDirectory: Path.Combine(store.StateDirectory, "apps"));
            tools.WebAppCloseRequested += () => Console.WriteLine("WebAppCloseRequested (appli ouverte fermée)");
            string command = deleteAppName is not null ? "ui.delete_app" : "ui.list_apps";
            string json = deleteAppName is not null
                ? System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string> { ["name"] = deleteAppName })
                : "{}";
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var result = tools.TryExecuteAsync(command, doc.RootElement, CancellationToken.None).GetAwaiter().GetResult();
            Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(result));
            Environment.ExitCode = result is not null && result.TryGetValue("ok", out var ok) && ok is true ? 0 : 1;
            return;
        }

        if (ReadOption(args, "--tv-switch-input") is { } tvInput)
        {
            var tools = new MuseDeviceTools(appsDirectory: Path.Combine(store.StateDirectory, "apps"));
            string json = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string> { ["input"] = tvInput });
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var result = tools.TryExecuteAsync("tv.switch_input", doc.RootElement, CancellationToken.None).GetAwaiter().GetResult();
            Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(result));
            Environment.ExitCode = result is not null && result.TryGetValue("ok", out var ok) && ok is true ? 0 : 1;
            return;
        }

        if (args.Contains("--test-face-frame"))
        {
            string outPath = ReadOption(args, "--test-face-frame") ?? Path.Combine(store.StateDirectory, "face-frame-test.jpg");
            string logPath = Path.Combine(store.StateDirectory, "face-frame-test.log");
            Directory.CreateDirectory(store.StateDirectory);
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath)) ?? store.StateDirectory);
            object logLock = new();
            File.WriteAllText(logPath, "");
            void WriteLog(string msg)
            {
                string line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {msg}";
                Console.WriteLine(line);
                lock (logLock)
                {
                    File.AppendAllText(logPath, line + Environment.NewLine);
                }
            }

            bool resetHead = args.Contains("--reset-head");
            var head = new MuseHeadController();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            try
            {
                if (resetHead)
                {
                    MuseHeadCommandResult resetRes = head.SendPoseAsync(0.0, MuseHeadController.ActiveRestPitchDeg, null, cts.Token).GetAwaiter().GetResult();
                    WriteLog($"Reset head yaw=0 pitch={MuseHeadController.ActiveRestPitchDeg:F1}: connected={resetRes.Connected} ({resetRes.ReplyOrReason})");
                    if (resetRes.Connected)
                    {
                        Task.Delay(1200, cts.Token).GetAwaiter().GetResult();
                    }
                }

                MuseCameraCaptureResult? result = MuseFaceFramer.CaptureWithFaceFramingAsync(
                    TabletApp.Vision.CameraFacing.Front,
                    head,
                    allowHeadMove: true,
                    ct: cts.Token,
                    log: WriteLog).GetAwaiter().GetResult();

                if (result is not null && result.JpegBytes.Length > 0)
                {
                    File.WriteAllBytes(outPath, result.JpegBytes);
                    WriteLog(string.Format(
                        System.Globalization.CultureInfo.InvariantCulture,
                        "RESULT ok=true face_framed={0} faces={1} head={2} yaw={3} pitch={4} bytes={5} path={6}",
                        result.FaceFramed,
                        result.FacesCount,
                        result.HeadConnected,
                        result.FinalYaw.HasValue ? result.FinalYaw.Value.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) : "null",
                        result.FinalPitch.HasValue ? result.FinalPitch.Value.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) : "null",
                        result.JpegBytes.Length,
                        outPath));
                }
                else
                {
                    WriteLog("RESULT ok=false");
                    Environment.ExitCode = 1;
                }
            }
            catch (Exception ex)
            {
                WriteLog($"RESULT ok=false error={ex.GetType().Name}: {ex.Message}");
                Environment.ExitCode = 1;
            }
            return;
        }

        if (args.Contains("--test-speaker-look"))
        {
            string logPath = Path.Combine(store.StateDirectory, "speaker-look-test.log");
            Directory.CreateDirectory(store.StateDirectory);
            object logLock = new();
            File.WriteAllText(logPath, "");
            void WriteLog(string msg)
            {
                string line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {msg}";
                Console.WriteLine(line);
                lock (logLock)
                {
                    File.AppendAllText(logPath, line + Environment.NewLine);
                }
            }

            bool resetHead = args.Contains("--reset-head");
            bool testNod = args.Contains("--test-nod");
            var head = new MuseHeadController();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try
            {
                if (resetHead)
                {
                    MuseHeadCommandResult resetRes = head.SendPoseAsync(0.0, MuseHeadController.ActiveRestPitchDeg, null, cts.Token).GetAwaiter().GetResult();
                    WriteLog($"Reset head yaw=0 pitch={MuseHeadController.ActiveRestPitchDeg:F1}: connected={resetRes.Connected} ({resetRes.ReplyOrReason})");
                    if (resetRes.Connected)
                    {
                        Task.Delay(1200, cts.Token).GetAwaiter().GetResult();
                    }
                }

                MuseSpeakerLookResult? result = MuseFaceFramer.LookAtSpeakerAsync(head, cts.Token, WriteLog).GetAwaiter().GetResult();
                if (result is not null)
                {
                    WriteLog(string.Format(
                        System.Globalization.CultureInfo.InvariantCulture,
                        "RESULT ok=true found={0} head={1} yaw={2:F1} pitch={3:F1} anchor_yaw={4:F1}",
                        result.FoundFace,
                        result.HeadConnected,
                        result.Yaw,
                        result.Pitch,
                        head.GestureAnchorYawDeg));
                    if (testNod && result.FoundFace && MuseHeadController.TryGetGesture("nod_yes", out MuseHeadGesture nod))
                    {
                        MuseHeadCommandResult nodRes = head.SendMovesAsync(nod.MovesJson, cts.Token).GetAwaiter().GetResult();
                        WriteLog($"TEST_NOD connected={nodRes.Connected} anchor_yaw={head.GestureAnchorYawDeg:F1} ({nodRes.ReplyOrReason})");
                    }
                }
                else
                {
                    WriteLog("RESULT ok=false");
                    Environment.ExitCode = 1;
                }
            }
            catch (Exception ex)
            {
                WriteLog($"RESULT ok=false error={ex.GetType().Name}: {ex.Message}");
                Environment.ExitCode = 1;
            }
            return;
        }

        if (ReadOption(args, "--test-room-look") is { } lookTargetsRaw)
        {
            string logPath = Path.Combine(store.StateDirectory, "room-look-test.log");
            Directory.CreateDirectory(store.StateDirectory);
            object logLock = new();
            File.WriteAllText(logPath, "");
            void WriteLog(string msg)
            {
                string line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {msg}";
                Console.WriteLine(line);
                lock (logLock)
                {
                    File.AppendAllText(logPath, line + Environment.NewLine);
                }
            }

            double simOffset = 0.0;
            if (ReadOption(args, "--sim-offset") is { } simRaw
                && double.TryParse(simRaw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double parsedSim)
                && double.IsFinite(parsedSim))
            {
                simOffset = parsedSim;
            }
            bool captureAfter = args.Contains("--capture-after");
            bool keepPose = args.Contains("--keep-pose");

            var head = new MuseHeadController();
            var roomMaps = new MuseRoomMapStore(store.StateDirectory);
            if (Math.Abs(simOffset) > 0.01)
            {
                roomMaps.SetCurrentYawOffset(simOffset);
            }
            var tools = new MuseDeviceTools(
                appsDirectory: Path.Combine(store.StateDirectory, "apps"),
                headController: head,
                roomMapStore: roomMaps);
            tools.DiagnosticLog = WriteLog;

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            try
            {
                WriteLog($"START room='{roomMaps.GetCurrentRoom()?.Name}' simOffset={simOffset:+0.0;-0.0;0.0}° targets='{lookTargetsRaw}'");
                string[] targets = lookTargetsRaw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                for (int i = 0; i < targets.Length; i++)
                {
                    string target = targets[i];
                    string json = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object?> { ["landmark"] = target });
                    using var doc = System.Text.Json.JsonDocument.Parse(json);
                    var res = tools.TryExecuteAsync("room.look_at", doc.RootElement, cts.Token).GetAwaiter().GetResult();
                    if (res is not null && res.TryGetValue("payload", out object? pObj) && pObj is Dictionary<string, object?> payload)
                    {
                        payload.TryGetValue("message", out object? msgObj);
                        payload.TryGetValue("yaw", out object? yawObj);
                        payload.TryGetValue("yaw_offset", out object? offObj);
                        payload.TryGetValue("visual_adjusted", out object? adjObj);
                        payload.TryGetValue("visual_fallback", out object? fbObj);
                        WriteLog($"STEP[{i}] target='{target}' yaw={yawObj} offset={offObj} adjusted={adjObj} fallback={fbObj} msg={msgObj}");
                    }
                    else
                    {
                        WriteLog($"STEP[{i}] target='{target}' raw={System.Text.Json.JsonSerializer.Serialize(res)}");
                    }

                    if (captureAfter)
                    {
                        Task.Delay(600, cts.Token).GetAwaiter().GetResult();
                        TabletApp.Vision.CapturedPhoto afterPhoto = TabletApp.Vision.CameraCapture
                            .CaptureJpegWithInfoAsync(TabletApp.Vision.CameraFacing.Front, maxDimension: 640, quality: 82, ct: cts.Token)
                            .GetAwaiter().GetResult();
                        if (afterPhoto.Jpeg.Length > 0)
                        {
                            string afterFile = $"room-look-test-{i}-after.jpg";
                            string? savedAfter = roomMaps.SaveDebugJpeg(afterFile, afterPhoto.Jpeg);
                            WriteLog($"STEP[{i}] capturedAfter={savedAfter} bytes={afterPhoto.Jpeg.Length}");
                        }
                    }
                }

                if (!keepPose)
                {
                    MuseHeadCommandResult restRes = head.SendPoseAsync(0.0, MuseHeadController.ActiveRestPitchDeg, null, cts.Token).GetAwaiter().GetResult();
                    WriteLog($"REST yaw=0.0° pitch={MuseHeadController.ActiveRestPitchDeg:F1}° connected={restRes.Connected} ({restRes.ReplyOrReason})");
                }
            }
            catch (Exception ex)
            {
                WriteLog($"ERROR {ex.GetType().Name}: {ex.Message}");
                Environment.ExitCode = 1;
            }
            return;
        }

        if (ReadOption(args, "--test-wake") is { } pcmPath && File.Exists(pcmPath))
        {
            using var engine = OpenWakeWordEngine.CreateDefault(store.StateDirectory, threshold: wakeThreshold, patience: 3);
            byte[] raw = File.ReadAllBytes(pcmPath);
            // Pad 0.8s silence before and 0.4s after (same as Python evaluation)
            byte[] padPre = new byte[(int)(0.8 * OpenWakeWordEngine.SampleRate) * 2];
            byte[] padPost = new byte[(int)(0.4 * OpenWakeWordEngine.SampleRate) * 2];
            byte[] full = new byte[padPre.Length + raw.Length + padPost.Length];
            Buffer.BlockCopy(raw, 0, full, padPre.Length, raw.Length);
            var (detected, maxScore) = engine.FeedPcm16Bytes(full);
            Console.WriteLine($"Model={engine.ModelName} Threshold={wakeThreshold:F2} Detected={detected} MaxScore={maxScore:F6}");
            return;
        }

        if (args.Contains("--wake-collect"))
        {
            MuseAudioSelection.Load(store.StateDirectory, sttUrl);
            int count = (int)Math.Round(ParseRange(ReadOption(args, "--wake-collect"), 1f, 15f, 5f));
            ApplicationConfiguration.Initialize();
            Application.Run(new MuseWakeCollectorForm(store.StateDirectory, count, sharedMic: null, windowSize: windowSize));
            return;
        }

        // Verrou mono-instance : empêche de lancer 2 instances de MuseTablet (évite les conflits micro/caméra/WebView2).
        // Placé après les commandes CLI (--info, --list-apps, --reset-audio, etc.) pour qu'elles restent utilisables.
        using var singleInstanceMutex = new Mutex(initiallyOwned: false, name: @"Local\MuseTablet.SingleInstance");
        bool ownsMutex = false;
        try
        {
            try
            {
                ownsMutex = singleInstanceMutex.WaitOne(0, exitContext: false);
            }
            catch (AbandonedMutexException)
            {
                // L'instance précédente s'est arrêtée brutalement : on reprend le verrou proprement.
                ownsMutex = true;
            }

            if (!ownsMutex)
            {
                Console.WriteLine("MuseTablet est déjà en cours d'exécution (instance unique).");
                return;
            }

            ApplicationConfiguration.Initialize();
            Application.Run(new MuseTabletForm(
                store, windowSize, vmId, sideChatSessionId,
                useEveFace: !startWithAvatar,
                pitchFactor: pitchFactor,
                robotMix: robotMix,
                wakeWordEnabled: wakeWordEnabled,
                wakeThreshold: wakeThreshold,
                displayName: displayName,
                updateSource: updateSource,
                sttUrl: sttUrl,
                autoTestPhoto: autoTestPhoto,
            previewEmotion: previewEmotion));
        }
        finally
        {
            if (ownsMutex)
            {
                try { singleInstanceMutex.ReleaseMutex(); } catch { }
            }
        }
    }

    private static float ParseRange(string? raw, float min, float max, float fallback) =>
        float.TryParse(raw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float v) && v >= min && v <= max
            ? v
            : fallback;

    private static string? ReadOption(string[] args, string flag)
    {
        int idx = Array.IndexOf(args, flag);
        if (idx >= 0 && idx + 1 < args.Length && !args[idx + 1].StartsWith("--"))
        {
            return args[idx + 1];
        }
        return null;
    }

    private static Size? ParseSize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string[] parts = raw.Split('x', 'X');
        if (parts.Length == 2
            && int.TryParse(parts[0], out int w) && int.TryParse(parts[1], out int h)
            && w >= 320 && h >= 240 && w <= 4096 && h <= 4096)
        {
            return new Size(w, h);
        }
        return null;
    }
}
