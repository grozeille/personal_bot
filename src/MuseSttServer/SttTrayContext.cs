using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

namespace MuseSttServer;

internal enum TrayState
{
    Loading,
    Ready,
    Busy,
    Error,
}

/// <summary>
/// Icône systray WinForms pour MuseSttServer (zéro fenêtre console) :
/// pastille colorée (jaune=chargement CUDA, vert=prêt, bleu=transcription, rouge=erreur)
/// + menu clic droit : Statut, Ouvrir enregistrements 24h, Démarrer avec Windows, Quitter.
/// </summary>
internal sealed class SttTrayContext : ApplicationContext
{
    private const string RunRegistryPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "MuseSttServer";

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    private readonly SynchronizationContext _uiSync;
    private readonly NotifyIcon _notifyIcon;
    private readonly ToolStripMenuItem _statusItem;
    private readonly ToolStripMenuItem _lastTextItem;
    private readonly ToolStripMenuItem _autostartItem;
    private readonly string _recordingsDir;
    private readonly string _logPath;
    private readonly Action _requestShutdown;
    private readonly Icon _iconLoading;
    private readonly Icon _iconReady;
    private readonly Icon _iconBusy;
    private readonly Icon _iconError;
    private int _utteranceCount;

    public SttTrayContext(string recordingsDir, string logPath, Action requestShutdown)
    {
        _uiSync = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        _recordingsDir = recordingsDir;
        _logPath = logPath;
        _requestShutdown = requestShutdown;

        _iconLoading = CreateBadgeIcon(Color.FromArgb(240, 190, 40));
        _iconReady = CreateBadgeIcon(Color.FromArgb(46, 204, 113));
        _iconBusy = CreateBadgeIcon(Color.FromArgb(65, 165, 255));
        _iconError = CreateBadgeIcon(Color.FromArgb(235, 75, 75));

        _statusItem = new ToolStripMenuItem("MuseSttServer — Chargement CUDA…") { Enabled = false };
        _lastTextItem = new ToolStripMenuItem("Aucune phrase transcrite") { Enabled = false };

        var openRecs = new ToolStripMenuItem("Ouvrir les enregistrements (24 h)", null, (_, _) => OpenFolder(_recordingsDir));
        var openLog = new ToolStripMenuItem("Ouvrir le journal (server.log)", null, (_, _) => OpenFile(_logPath));

        _autostartItem = new ToolStripMenuItem("Démarrer avec Windows")
        {
            CheckOnClick = true,
            Checked = IsAutostartEnabled(),
        };
        _autostartItem.Click += (_, _) => SetAutostart(_autostartItem.Checked);

        var exitItem = new ToolStripMenuItem("Quitter", null, (_, _) => TriggerExit());

        var menu = new ContextMenuStrip();
        menu.Items.Add(_statusItem);
        menu.Items.Add(_lastTextItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(openRecs);
        menu.Items.Add(openLog);
        menu.Items.Add(_autostartItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(exitItem);

        _notifyIcon = new NotifyIcon
        {
            Icon = _iconLoading,
            Text = "MuseSttServer — Chargement CUDA…",
            ContextMenuStrip = menu,
            Visible = true,
        };
        _notifyIcon.DoubleClick += (_, _) => OpenFolder(_recordingsDir);
    }

    public void UpdateState(TrayState state, string statusLine, string? lastTranscript = null)
    {
        _uiSync.Post(_ =>
        {
            if (_notifyIcon.Visible == false) return;
            _notifyIcon.Icon = state switch
            {
                TrayState.Ready => _iconReady,
                TrayState.Busy => _iconBusy,
                TrayState.Error => _iconError,
                _ => _iconLoading,
            };
            _statusItem.Text = statusLine;
            if (!string.IsNullOrWhiteSpace(lastTranscript))
            {
                _utteranceCount++;
                string trimmed = lastTranscript.Trim();
                if (trimmed.Length > 52) trimmed = trimmed[..51] + "…";
                _lastTextItem.Text = $"#{_utteranceCount} : {trimmed}";
            }
            string tip = statusLine.Length > 62 ? statusLine[..61] + "…" : statusLine;
            _notifyIcon.Text = tip;
        }, null);
    }

    public void TriggerExit()
    {
        _uiSync.Post(_ =>
        {
            _notifyIcon.Visible = false;
            _requestShutdown();
            ExitThread();
        }, null);
    }

    public static bool IsAutostartEnabled()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunRegistryPath, writable: false);
            string? val = key?.GetValue(RunValueName)?.ToString();
            return !string.IsNullOrWhiteSpace(val);
        }
        catch
        {
            return false;
        }
    }

    public static void SetAutostart(bool enabled, string? executablePath = null)
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunRegistryPath, writable: true);
            if (key is null) return;
            if (enabled)
            {
                string exe = string.IsNullOrWhiteSpace(executablePath)
                    ? (Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName ?? "")
                    : executablePath;
                if (!string.IsNullOrWhiteSpace(exe) && exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    key.SetValue(RunValueName, $"\"{exe}\"");
                }
            }
            else
            {
                key.DeleteValue(RunValueName, throwOnMissingValue: false);
            }
        }
        catch
        {
        }
    }

    private static void OpenFolder(string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo("explorer.exe", dir) { UseShellExecute = true });
        }
        catch
        {
        }
    }

    private static void OpenFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            }
            else
            {
                OpenFolder(Path.GetDirectoryName(path) ?? Environment.CurrentDirectory);
            }
        }
        catch
        {
        }
    }

    private static Icon CreateBadgeIcon(Color accent)
    {
        using var bmp = new Bitmap(32, 32);
        using (Graphics g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using var bg = new SolidBrush(Color.FromArgb(16, 22, 36));
            using var ring = new Pen(accent, 3.2f);
            g.FillEllipse(bg, 2, 2, 28, 28);
            g.DrawEllipse(ring, 3, 3, 26, 26);

            // Petit micro stylisé au centre
            using var micBrush = new SolidBrush(accent);
            using var micPen = new Pen(accent, 2.2f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            g.FillRectangle(micBrush, 13, 8, 6, 10);
            g.FillEllipse(micBrush, 13, 6, 6, 5);
            g.FillEllipse(micBrush, 13, 15, 6, 5);
            g.DrawArc(micPen, 10, 11, 12, 11, 0, 180);
            g.DrawLine(micPen, 16, 22, 16, 25);
            g.DrawLine(micPen, 12, 25, 20, 25);
        }
        IntPtr hIcon = bmp.GetHicon();
        try
        {
            return (Icon)Icon.FromHandle(hIcon).Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();
            _iconLoading.Dispose();
            _iconReady.Dispose();
            _iconBusy.Dispose();
            _iconError.Dispose();
        }
        base.Dispose(disposing);
    }
}
