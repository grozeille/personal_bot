using System.Drawing;
using System.Drawing.Drawing2D;
using System.Text;
using System.Text.Json;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace MuseTablet.UI;

internal sealed record MuseWebAppRequest(string Title, string Html);

/// <summary>
/// Panneau plein écran WebView2 (Edge Chromium win-x86) créé à la demande et détruit dès la fermeture
/// (0 Mo de RAM en veille sur les 2 Go de la Dell Venue 8 Pro) :
/// - Barre supérieure noire assortie au visage EVE avec boutons pilules bleu foncé arrondis (« ← Retour Patate » + « Parler »)
/// - Sandbox enfant hors-ligne (navigation externe, popups et requêtes réseau bloquées, sauf Google Fonts)
/// - Pont JS bidirectionnel : window.patate.send(texte) et window.patate.close().
/// </summary>
internal sealed class MuseWebAppOverlay : Panel
{
    private static readonly Color ChipNormal = Color.FromArgb(22, 32, 52);
    private static readonly Color ChipListening = Color.FromArgb(22, 128, 155);
    private static readonly Color ChipWorking = Color.FromArgb(62, 52, 108);

    private const string BridgeScript = """
        window.patate = {
          send: function(text) {
            try {
              if (window.chrome && window.chrome.webview) {
                window.chrome.webview.postMessage(JSON.stringify({ type: 'say', text: String(text || '') }));
              }
            } catch (e) {}
          },
          close: function() {
            try {
              if (window.chrome && window.chrome.webview) {
                window.chrome.webview.postMessage(JSON.stringify({ type: 'close' }));
              }
            } catch (e) {}
          }
        };
        """;

    private const string VirtualMediaHost = "media.musetablet.local";
    private const string VirtualMediaOrigin = "https://media.musetablet.local/";

    private readonly string _userDataFolder;
    private readonly string _mediaFolder;
    private readonly Panel _topBar;
    private readonly RoundedChipButton _backButton;
    private readonly Label _titleLabel;
    private readonly RoundedChipButton _talkButton;
    private readonly Panel _hostPanel;
    private readonly Label _loadingLabel;

    private WebView2? _webView;
    private CoreWebView2Environment? _env;
    private bool _isOpen;
    private bool _isVideoPlaying;
    private bool _disposed;

    public bool IsOpen => _isOpen;
    public bool IsVideoPlaying => _isOpen && _isVideoPlaying;

    public event Action? Closed;
    public event Action? TalkRequested;
    public event Action<string>? WebMessageToPatate;
    public event Action<string>? LogMessage;

    public MuseWebAppOverlay(string stateDirectory)
    {
        _userDataFolder = Path.Combine(stateDirectory, "webview2-cache");
        _mediaFolder = Path.Combine(stateDirectory, "media-tmp");
        Dock = DockStyle.Fill;
        BackColor = Color.Black;
        Visible = false;

        _topBar = new Panel
        {
            Dock = DockStyle.Top,
            Height = 72,
            BackColor = Color.Black,
            Padding = new Padding(16, 10, 16, 10),
        };

        _backButton = new RoundedChipButton
        {
            Text = "← Retour Patate",
            Dock = DockStyle.Left,
            Width = 185,
            ChipColor = ChipNormal,
            CornerRadius = 14,
            Font = new Font("Segoe UI", 11.5f, FontStyle.Regular),
            ForeColor = Color.White,
        };
        _backButton.Click += (_, _) => CloseApp();

        _talkButton = new RoundedChipButton
        {
            Text = "Parler",
            Dock = DockStyle.Right,
            Width = 128,
            ChipColor = ChipNormal,
            CornerRadius = 14,
            Font = new Font("Segoe UI", 11.5f, FontStyle.Regular),
            ForeColor = Color.White,
        };
        _talkButton.Click += (_, _) => TalkRequested?.Invoke();

        _titleLabel = new Label
        {
            Text = "Mini-app Patate",
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleCenter,
            BackColor = Color.Black,
            ForeColor = Color.FromArgb(200, 220, 240),
            Font = new Font("Segoe UI", 12.5f, FontStyle.Regular),
            AutoEllipsis = true,
        };

        _topBar.Controls.Add(_titleLabel);
        _topBar.Controls.Add(_backButton);
        _topBar.Controls.Add(_talkButton);

        _hostPanel = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = Color.Black,
        };

        _loadingLabel = new Label
        {
            Text = "Chargement de la mini-app…",
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleCenter,
            BackColor = Color.Black,
            ForeColor = Color.FromArgb(160, 210, 235),
            Font = new Font("Segoe UI", 14f, FontStyle.Regular),
        };
        _hostPanel.Controls.Add(_loadingLabel);

        Controls.Add(_hostPanel);
        Controls.Add(_topBar);
    }

    public void SetTalkState(bool listening, bool working)
    {
        if (_disposed) return;
        string nextText = listening ? "Écoute…" : (working ? "Patate…" : "Parler");
        Color nextColor = listening ? ChipListening : (working ? ChipWorking : ChipNormal);
        if (_talkButton.Text != nextText || _talkButton.ChipColor != nextColor)
        {
            _talkButton.Text = nextText;
            _talkButton.ChipColor = nextColor;
        }
    }

    public async Task ShowHtmlAsync(string html, string? title)
    {
        if (_disposed) return;
        _isOpen = true;
        _isVideoPlaying = false;
        _titleLabel.Text = string.IsNullOrWhiteSpace(title) ? "Mini-app Patate" : title.Trim();
        Visible = true;
        BringToFront();

        try
        {
            WebView2 wv = await EnsureWebViewAsync().ConfigureAwait(true);
            if (!_isOpen || _disposed || wv.CoreWebView2 is null) return;

            _loadingLabel.Visible = false;
            wv.Visible = true;
            wv.CoreWebView2.NavigateToString(WrapIfFragment(html));
            LogMessage?.Invoke($"WebApp opened: title='{_titleLabel.Text}' bytes={html.Length}");
        }
        catch (Exception ex)
        {
            LogMessage?.Invoke($"WebApp init failed: {ex.GetType().Name}: {ex.Message}");
            _loadingLabel.Visible = true;
            _loadingLabel.Text = $"Impossible d'ouvrir WebView2 : {ex.Message}\nAppuie sur « ← Retour Patate ».";
        }
    }

    public async Task ShowVideoAsync(byte[] videoBytes, string? mimeType, string? title, bool autoCloseOnEnd = true)
    {
        if (_disposed || videoBytes is not { Length: > 0 }) return;
        _isOpen = true;
        _isVideoPlaying = true;
        _titleLabel.Text = string.IsNullOrWhiteSpace(title) ? "Vidéo Patate" : title.Trim();
        _loadingLabel.Text = "Chargement de la vidéo…";
        Visible = true;
        BringToFront();

        try
        {
            Directory.CreateDirectory(_mediaFolder);
            CleanupMediaFiles();

            string stamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString();
            string ext = mimeType?.ToLowerInvariant() switch
            {
                "video/webm" => ".webm",
                "video/ogg" => ".ogv",
                _ => ".mp4",
            };
            string videoFileName = $"clip_{stamp}{ext}";
            string videoPath = Path.Combine(_mediaFolder, videoFileName);
            await File.WriteAllBytesAsync(videoPath, videoBytes).ConfigureAwait(true);

            string playerHtml = BuildVideoPlayerHtml(videoFileName, autoCloseOnEnd);
            string playerPath = Path.Combine(_mediaFolder, "player.html");
            await File.WriteAllTextAsync(playerPath, playerHtml, new UTF8Encoding(false)).ConfigureAwait(true);

            WebView2 wv = await EnsureWebViewAsync().ConfigureAwait(true);
            if (!_isOpen || _disposed || wv.CoreWebView2 is null) return;

            _loadingLabel.Visible = false;
            wv.Visible = true;
            wv.CoreWebView2.Navigate($"{VirtualMediaOrigin}player.html?v={stamp}");
            LogMessage?.Invoke($"VideoPlayer opened: title='{_titleLabel.Text}' bytes={videoBytes.Length} mime={mimeType ?? "video/mp4"} autoClose={autoCloseOnEnd}");
        }
        catch (Exception ex)
        {
            _isVideoPlaying = false;
            LogMessage?.Invoke($"VideoPlayer failed: {ex.GetType().Name}: {ex.Message}");
            _loadingLabel.Visible = true;
            _loadingLabel.Text = $"Impossible de lire la vidéo : {ex.Message}\nAppuie sur « ← Retour Patate ».";
        }
    }

    internal static string BuildVideoPlayerHtml(string videoFileName, bool autoCloseOnEnd)
    {
        string autoCloseJs = autoCloseOnEnd ? "true" : "false";
        return $$"""
            <!doctype html>
            <html lang="fr">
            <head>
              <meta charset="utf-8" />
              <meta name="viewport" content="width=device-width, initial-scale=1, maximum-scale=1, user-scalable=no" />
              <style>
                html, body {
                  margin: 0;
                  padding: 0;
                  width: 100vw;
                  height: 100vh;
                  overflow: hidden;
                  background: #000;
                  display: flex;
                  align-items: center;
                  justify-content: center;
                  touch-action: manipulation;
                }
                video {
                  width: 100%;
                  height: 100%;
                  object-fit: contain;
                  background: #000;
                  outline: none;
                }
              </style>
            </head>
            <body>
              <video id="v" src="{{videoFileName}}" autoplay playsinline controls></video>
              <script>
                (function() {
                  var v = document.getElementById('v');
                  var autoClose = {{autoCloseJs}};
                  var p = v.play();
                  if (p && typeof p.catch === 'function') {
                    p.catch(function() {
                      v.muted = true;
                      v.play().catch(function() {});
                    });
                  }
                  v.addEventListener('ended', function() {
                    if (autoClose && window.patate) {
                      setTimeout(function() { window.patate.close(); }, 1500);
                    }
                  });
                })();
              </script>
            </body>
            </html>
            """;
    }

    public void CloseApp()
    {
        if (!_isOpen && _webView is null) return;
        _isOpen = false;
        _isVideoPlaying = false;
        Visible = false;
        DestroyWebView();
        CleanupMediaFiles();
        LogMessage?.Invoke("WebApp closed (WebView2 disposed).");
        Closed?.Invoke();
    }

    private void CleanupMediaFiles()
    {
        try
        {
            if (!Directory.Exists(_mediaFolder)) return;
            foreach (string file in Directory.GetFiles(_mediaFolder, "clip_*.*"))
            {
                try { File.Delete(file); } catch { }
            }
        }
        catch
        {
        }
    }

    private async Task<WebView2> EnsureWebViewAsync()
    {
        if (_webView is { CoreWebView2: not null })
        {
            return _webView;
        }

        DestroyWebView();
        _loadingLabel.Text = _isVideoPlaying ? "Chargement de la vidéo…" : "Chargement de la mini-app…";
        _loadingLabel.Visible = true;

        Directory.CreateDirectory(_userDataFolder);
        Directory.CreateDirectory(_mediaFolder);
        if (_env is null)
        {
            var opts = new CoreWebView2EnvironmentOptions("--autoplay-policy=no-user-gesture-required");
            _env = await CoreWebView2Environment.CreateAsync(null, _userDataFolder, opts).ConfigureAwait(true);
        }

        var wv = new WebView2
        {
            Dock = DockStyle.Fill,
            Visible = false,
            DefaultBackgroundColor = Color.Black,
        };
        _webView = wv;
        _hostPanel.Controls.Add(wv);

        await wv.EnsureCoreWebView2Async(_env).ConfigureAwait(true);
        if (!_isOpen || _disposed || wv.CoreWebView2 is null)
        {
            return wv;
        }

        CoreWebView2 core = wv.CoreWebView2;
        core.Settings.AreDevToolsEnabled = false;
        core.Settings.AreDefaultContextMenusEnabled = false;
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.IsZoomControlEnabled = false;
        core.Settings.AreBrowserAcceleratorKeysEnabled = false;
        core.Settings.IsScriptEnabled = true;
        core.Settings.IsWebMessageEnabled = true;

        core.SetVirtualHostNameToFolderMapping(
            VirtualMediaHost,
            _mediaFolder,
            CoreWebView2HostResourceAccessKind.Allow);

        // Sandbox enfant : bloque toute navigation externe, popup et requête réseau http(s)
        // (seul le dossier média local virtuel media.musetablet.local + Google Fonts sont autorisés)
        core.NewWindowRequested += (_, e) => e.Handled = true;
        core.NavigationStarting += (_, e) =>
        {
            string uri = e.Uri ?? "";
            if (!uri.StartsWith("about:", StringComparison.OrdinalIgnoreCase)
                && !uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
                && !uri.StartsWith(VirtualMediaOrigin, StringComparison.OrdinalIgnoreCase))
            {
                e.Cancel = true;
            }
        };
        core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
        core.WebResourceRequested += (_, e) =>
        {
            string uri = e.Request.Uri ?? "";
            if ((uri.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                || uri.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                && !uri.StartsWith(VirtualMediaOrigin, StringComparison.OrdinalIgnoreCase)
                && !uri.StartsWith("https://fonts.googleapis.com/", StringComparison.OrdinalIgnoreCase)
                && !uri.StartsWith("https://fonts.gstatic.com/", StringComparison.OrdinalIgnoreCase))
            {
                e.Response = _env.CreateWebResourceResponse(null, 403, "Blocked", "");
            }
        };

        await core.AddScriptToExecuteOnDocumentCreatedAsync(BridgeScript).ConfigureAwait(true);
        core.WebMessageReceived += (_, e) => HandleWebMessage(e.TryGetWebMessageAsString());

        return wv;
    }

    private void HandleWebMessage(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(raw);
            JsonElement root = doc.RootElement;
            string? type = root.TryGetProperty("type", out JsonElement t) && t.ValueKind == JsonValueKind.String
                ? t.GetString()
                : null;
            if (type == "close")
            {
                CloseApp();
            }
            else if (type == "say"
                && root.TryGetProperty("text", out JsonElement txt)
                && txt.ValueKind == JsonValueKind.String
                && txt.GetString() is { Length: > 0 } msg)
            {
                string trimmed = msg.Trim();
                if (trimmed.Length > 400) trimmed = trimmed[..400];
                WebMessageToPatate?.Invoke(trimmed);
            }
        }
        catch
        {
        }
    }

    private void DestroyWebView()
    {
        WebView2? wv = _webView;
        _webView = null;
        if (wv is null) return;
        try
        {
            _hostPanel.Controls.Remove(wv);
            wv.Dispose();
        }
        catch
        {
        }
    }

    internal static string WrapIfFragment(string html)
    {
        string trimmed = html.Trim();
        if (trimmed.Contains("<html", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("<!doctype", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }
        return $$"""
            <!doctype html>
            <html lang="fr">
            <head>
              <meta charset="utf-8" />
              <meta name="viewport" content="width=device-width, initial-scale=1, maximum-scale=1, user-scalable=no" />
              <style>
                html, body { margin: 0; padding: 16px; background: #0e1422; color: #f5f9ff; font-family: 'Segoe UI', sans-serif; touch-action: manipulation; }
              </style>
            </head>
            <body>
            {{trimmed}}
            </body>
            </html>
            """;
    }

    protected override void Dispose(bool disposing)
    {
        if (!_disposed && disposing)
        {
            _disposed = true;
            DestroyWebView();
            CleanupMediaFiles();
        }
        base.Dispose(disposing);
    }

    /// <summary>Bouton pilule arrondi bleu foncé assorti aux boutons SkiaSharp de DrawTopChrome.</summary>
    private sealed class RoundedChipButton : Control
    {
        private Color _chipColor = Color.FromArgb(22, 32, 52);
        private bool _pressed;

        public Color ChipColor
        {
            get => _chipColor;
            set { _chipColor = value; Invalidate(); }
        }

        public int CornerRadius { get; set; } = 14;

        public RoundedChipButton()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            BackColor = Color.Black;
            ForeColor = Color.White;
            Cursor = Cursors.Hand;
        }

        protected override void OnTextChanged(EventArgs e)
        {
            base.OnTextChanged(e);
            Invalidate();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left) { _pressed = true; Invalidate(); }
            base.OnMouseDown(e);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (_pressed) { _pressed = false; Invalidate(); }
            base.OnMouseUp(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Black);

            var rect = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
            float d = Math.Min(CornerRadius * 2f, Math.Min(rect.Width, rect.Height));
            using var path = new GraphicsPath();
            path.AddArc(rect.Left, rect.Top, d, d, 180, 90);
            path.AddArc(rect.Right - d, rect.Top, d, d, 270, 90);
            path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
            path.AddArc(rect.Left, rect.Bottom - d, d, d, 90, 90);
            path.CloseFigure();

            Color fill = _pressed
                ? Color.FromArgb(Math.Min(255, _chipColor.R + 18), Math.Min(255, _chipColor.G + 22), Math.Min(255, _chipColor.B + 28))
                : _chipColor;
            using var brush = new SolidBrush(fill);
            g.FillPath(brush, path);

            TextRenderer.DrawText(
                g,
                Text,
                Font,
                ClientRectangle,
                ForeColor,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
        }
    }
}
