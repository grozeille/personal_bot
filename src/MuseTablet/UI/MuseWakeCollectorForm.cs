using System.Drawing;
using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Windows.Forms;
using MuseTablet.Muse;
using NAudio.Wave;

namespace MuseTablet.UI;

internal sealed record WakeCollectSampleResult(
    int Index,
    string FileName,
    float MaxScore,
    bool Detected52,
    bool Detected70,
    double PeakRms,
    string? SttText);

/// <summary>
/// Assistant guidé plein écran pour enregistrer N tentatives de « Hey Patate » (défaut 5) :
/// - Enregistre SYSTÉMATIQUEMENT chaque WAV brut 16 kHz dans `%LOCALAPPDATA%\MuseTablet\wake-samples\`,
///   MÊME si openWakeWord retourne 0,00 (pour analyser tous les ratés !).
/// - Calcule le score exact openWakeWord (même gain x2,4 qu'en prod) + RMS + transcript PC STT si dispo.
/// - Accessible via CLI `MuseTablet.exe --wake-collect [5]` OU depuis Paramètres > STT.
/// </summary>
internal sealed class MuseWakeCollectorForm : Form
{
    private readonly string _stateDir;
    private readonly int _totalTrials;
    private readonly MuseWakeWordListener? _sharedMic;
    private readonly Action<string>? _log;
    private readonly CancellationTokenSource _cts = new();

    private readonly Label _titleLabel;
    private readonly Label _promptLabel;
    private readonly ProgressBar _levelBar;
    private readonly ProgressBar _timeBar;
    private readonly TextBox _resultsBox;
    private readonly Button _actionButton;

    public string SamplesDirectory => Path.Combine(_stateDir, "wake-samples");

    public MuseWakeCollectorForm(
        string stateDirectory,
        int trialCount = 5,
        MuseWakeWordListener? sharedMic = null,
        Action<string>? log = null,
        Size? windowSize = null)
    {
        _stateDir = stateDirectory;
        _totalTrials = Math.Clamp(trialCount, 1, 15);
        _sharedMic = sharedMic;
        _log = log;

        Text = "Collecte « Hey Patate » — Analyse WAV";
        BackColor = Color.FromArgb(10, 14, 24);
        ForeColor = Color.White;
        if (windowSize is { } sz)
        {
            FormBorderStyle = FormBorderStyle.Sizable;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = sz;
        }
        else
        {
            FormBorderStyle = FormBorderStyle.None;
            WindowState = FormWindowState.Maximized;
            TopMost = true;
        }

        _titleLabel = new Label
        {
            Text = $"Collecte « Hey Patate » ({_totalTrials} essais)",
            Font = new Font("Segoe UI", 22f, FontStyle.Bold),
            ForeColor = Color.White,
            TextAlign = ContentAlignment.MiddleCenter,
            Dock = DockStyle.Top,
            Height = 64,
        };

        _promptLabel = new Label
        {
            Text = "Préparation du micro…",
            Font = new Font("Segoe UI", 24f, FontStyle.Bold),
            ForeColor = Color.FromArgb(255, 178, 72),
            TextAlign = ContentAlignment.MiddleCenter,
            Dock = DockStyle.Top,
            Height = 110,
        };

        _levelBar = new ProgressBar
        {
            Dock = DockStyle.Top,
            Height = 28,
            Minimum = 0,
            Maximum = 100,
            Style = ProgressBarStyle.Continuous,
        };

        _timeBar = new ProgressBar
        {
            Dock = DockStyle.Top,
            Height = 16,
            Minimum = 0,
            Maximum = 100,
            Style = ProgressBarStyle.Continuous,
        };

        _resultsBox = new TextBox
        {
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            Dock = DockStyle.Fill,
            BackColor = Color.FromArgb(18, 24, 38),
            ForeColor = Color.FromArgb(215, 232, 250),
            Font = new Font("Consolas", 13f),
            BorderStyle = BorderStyle.FixedSingle,
        };

        _actionButton = new Button
        {
            Text = "Annuler",
            Dock = DockStyle.Bottom,
            Height = 68,
            BackColor = Color.FromArgb(46, 98, 200),
            ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat,
            Font = new Font("Segoe UI", 18f, FontStyle.Bold),
        };
        _actionButton.Click += (_, _) =>
        {
            _cts.Cancel();
            Close();
        };

        var host = new Panel { Dock = DockStyle.Fill, Padding = new Padding(24) };
        host.Controls.Add(_resultsBox);
        host.Controls.Add(_timeBar);
        host.Controls.Add(_levelBar);
        host.Controls.Add(_promptLabel);
        host.Controls.Add(_titleLabel);
        host.Controls.Add(_actionButton);
        Controls.Add(host);

        Shown += (_, _) => _ = RunCollectionAsync();
        FormClosing += (_, _) => _cts.Cancel();
    }

    private async Task RunCollectionAsync()
    {
        Directory.CreateDirectory(SamplesDirectory);
        string reportPath = Path.Combine(SamplesDirectory, "report.jsonl");
        var results = new List<WakeCollectSampleResult>(_totalTrials);
        OpenWakeWordEngine? evalEngine = null;

        try
        {
            evalEngine = OpenWakeWordEngine.CreateDefault(_stateDir, threshold: 0.52f, patience: 2);
        }
        catch (Exception ex)
        {
            AppendLine($"Note : moteur openWakeWord indisponible ({ex.Message}) — les WAV seront quand même enregistrés.");
        }

        using HttpClient http = new() { Timeout = TimeSpan.FromSeconds(4) };
        string? transcribeUrl = MuseAudioSelection.PcSttEnabled
            ? MuseAudioSelection.PcSttHealthUrl.Replace("/health", "/transcribe", StringComparison.OrdinalIgnoreCase)
            : null;

        try
        {
            for (int trial = 1; trial <= _totalTrials && !_cts.IsCancellationRequested; trial++)
            {
                SetPrompt($"Essai {trial} / {_totalTrials} — Prépare-toi…", Color.FromArgb(160, 205, 245), 0);
                await Task.Delay(1100, _cts.Token).ConfigureAwait(true);

                SetPrompt($"Essai {trial} / {_totalTrials} — Dis « Hey Patate » maintenant !", Color.FromArgb(255, 178, 72), 0);
                byte[] pcm = await CaptureRaw16kAsync(TimeSpan.FromMilliseconds(3500), _cts.Token).ConfigureAwait(true);

                SetPrompt($"Essai {trial} / {_totalTrials} — Analyse en cours…", Color.FromArgb(140, 220, 233), 100);

                var (peakRms, maxScore, det52, det70) = await Task.Run(() => EvaluateSample(pcm, evalEngine), _cts.Token).ConfigureAwait(true);
                byte[] wav = MuseVoiceNoteClient.BuildWavPcm16Mono(pcm, OpenWakeWordEngine.SampleRate);

                string scoreTag = ((int)Math.Round(Math.Clamp(maxScore, 0f, 1f) * 1000)).ToString("D3", CultureInfo.InvariantCulture);
                string fileName = $"sample_{DateTime.Now:yyyyMMdd_HHmmss}_{trial}of{_totalTrials}_s{scoreTag}.wav";
                string fullPath = Path.Combine(SamplesDirectory, fileName);
                File.WriteAllBytes(fullPath, wav);

                string? sttText = await TryTranscribeViaLocalServerAsync(http, transcribeUrl, wav, _cts.Token).ConfigureAwait(true);

                var sample = new WakeCollectSampleResult(trial, fileName, maxScore, det52, det70, peakRms, sttText);
                results.Add(sample);

                string jsonLine = JsonSerializer.Serialize(new
                {
                    ts = DateTime.UtcNow.ToString("O"),
                    trial,
                    total = _totalTrials,
                    wav = fileName,
                    maxScore = Math.Round(maxScore, 4),
                    detected52 = det52,
                    detected70 = det70,
                    peakRms = Math.Round(peakRms, 1),
                    sttText = sttText ?? "",
                    sttMatchesPatate = MuseWakePhraseMatcher.MatchesPatate(sttText),
                });
                File.AppendAllText(reportPath, jsonLine + Environment.NewLine, Encoding.UTF8);

                string status = det52 ? "OK (>=0.52)" : "RATE (<0.52)";
                string sttPart = sttText is not null ? $" | STT=\"{sttText}\"" : "";
                string line = $"[{trial}/{_totalTrials}] {status,-12} score={maxScore:F3} rms={peakRms:F0}{sttPart} -> {fileName}";
                AppendLine(line);
                _log?.Invoke($"WakeCollect: {line}");

                await Task.Delay(500, _cts.Token).ConfigureAwait(true);
            }

            int hit52 = results.Count(r => r.Detected52);
            int hit70 = results.Count(r => r.Detected70);
            SetPrompt($"Terminé : {results.Count}/{_totalTrials} WAV enregistrés ({hit52} ≥ 0.52 · {hit70} ≥ 0.70)",
                Color.FromArgb(118, 238, 180), 100);
            AppendLine($"Dossier : {SamplesDirectory}");
            _actionButton.Text = "Fermer";
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            SetPrompt($"Erreur collecte : {ex.Message}", Color.FromArgb(255, 120, 120), 0);
            AppendLine(ex.ToString());
            _actionButton.Text = "Fermer";
        }
        finally
        {
            evalEngine?.Dispose();
        }
    }

    private async Task<byte[]> CaptureRaw16kAsync(TimeSpan duration, CancellationToken ct)
    {
        var ms = new MemoryStream((int)(duration.TotalSeconds * 32000) + 8192);
        object bufLock = new();
        double lastRms = 0;

        void OnChunk(byte[] pcm)
        {
            lock (bufLock)
            {
                ms.Write(pcm, 0, pcm.Length);
            }
            var (rms, _) = MuseWakeWordListener.ComputePcm16Stats(pcm);
            lastRms = rms;
        }

        WaveInEvent? localMic = null;
        if (_sharedMic is not null)
        {
            if (!_sharedMic.BeginRecording(OnChunk))
            {
                throw new IOException("Micro partagé indisponible.");
            }
        }
        else
        {
            int micDev = MuseAudioSelection.ResolveMicDeviceNumber(_log);
            localMic = new WaveInEvent
            {
                DeviceNumber = micDev,
                WaveFormat = new WaveFormat(OpenWakeWordEngine.SampleRate, 16, 1),
                BufferMilliseconds = 80,
            };
            localMic.DataAvailable += (_, e) =>
            {
                if (e.BytesRecorded <= 0) return;
                byte[] copy = new byte[e.BytesRecorded];
                Buffer.BlockCopy(e.Buffer, 0, copy, 0, e.BytesRecorded);
                OnChunk(copy);
            };
            localMic.StartRecording();
        }

        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.Elapsed < duration && !ct.IsCancellationRequested)
            {
                int pct = Math.Clamp((int)(sw.Elapsed.TotalMilliseconds / duration.TotalMilliseconds * 100.0), 0, 100);
                int lvl = Math.Clamp((int)(lastRms / 18.0), 0, 100);
                if (!IsDisposed)
                {
                    _timeBar.Value = pct;
                    _levelBar.Value = lvl;
                }
                await Task.Delay(50, ct).ConfigureAwait(true);
            }
        }
        finally
        {
            if (_sharedMic is not null)
            {
                _sharedMic.EndRecording();
            }
            else if (localMic is not null)
            {
                try { localMic.StopRecording(); } catch { }
                try { localMic.Dispose(); } catch { }
            }
            if (!IsDisposed) _levelBar.Value = 0;
        }

        lock (bufLock) return ms.ToArray();
    }

    private static (double PeakRms, float MaxScore, bool Det52, bool Det70) EvaluateSample(byte[] rawPcm, OpenWakeWordEngine? engine)
    {
        double peakRms = 0;
        const int frameBytes = 2560; // 80 ms à 16 kHz
        for (int off = 0; off + frameBytes <= rawPcm.Length; off += frameBytes)
        {
            byte[] slice = new byte[frameBytes];
            Buffer.BlockCopy(rawPcm, off, slice, 0, frameBytes);
            var (rms, _) = MuseWakeWordListener.ComputePcm16Stats(slice);
            if (rms > peakRms) peakRms = rms;
        }

        if (engine is null || rawPcm.Length < frameBytes)
        {
            return (peakRms, 0f, false, false);
        }

        engine.Reset();
        // Applique le même gain doux x2,4 que MuseWakeWordListener sur une copie (sans modifier le WAV brut archivé)
        byte[] gained = new byte[rawPcm.Length];
        Buffer.BlockCopy(rawPcm, 0, gained, 0, rawPcm.Length);
        MuseWakeWordListener.ApplySoftGainInPlace(gained, 2.4f);

        float maxScore = 0f;
        int consec52 = 0, consec70 = 0;
        bool det52 = false, det70 = false;
        for (int off = 0; off + frameBytes <= gained.Length; off += frameBytes)
        {
            byte[] frame = new byte[frameBytes];
            Buffer.BlockCopy(gained, off, frame, 0, frameBytes);
            var (_, score) = engine.FeedPcm16Bytes(frame);
            if (score > maxScore) maxScore = score;
            if (score >= 0.52f) { if (++consec52 >= 2) det52 = true; } else consec52 = 0;
            if (score >= 0.70f) { if (++consec70 >= 3) det70 = true; } else consec70 = 0;
        }
        return (peakRms, maxScore, det52, det70);
    }

    private static async Task<string?> TryTranscribeViaLocalServerAsync(HttpClient http, string? transcribeUrl, byte[] wav, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(transcribeUrl)) return null;
        try
        {
            using var content = new ByteArrayContent(wav);
            using HttpResponseMessage resp = await http.PostAsync(transcribeUrl, content, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;
            string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.TryGetProperty("text", out JsonElement t) ? t.GetString() : null;
        }
        catch
        {
            return null;
        }
    }

    private void SetPrompt(string text, Color color, int progress)
    {
        if (IsDisposed) return;
        _promptLabel.Text = text;
        _promptLabel.ForeColor = color;
        _timeBar.Value = Math.Clamp(progress, 0, 100);
    }

    private void AppendLine(string line)
    {
        if (IsDisposed) return;
        _resultsBox.AppendText(line + Environment.NewLine);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _cts.Cancel();
            _cts.Dispose();
        }
        base.Dispose(disposing);
    }
}
