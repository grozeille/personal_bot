using System.Drawing;
using System.Text.Json;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace MuseTablet.UI;

internal sealed record MuseWebAppRequest(string Title, string Html);

/// <summary>
/// Panneau plein écran WebView2 (Edge Chromium win-x86) créé à la demande et détruit dès la fermeture
/// (0 Mo de RAM en veille sur les 2 Go de la Dell Venue 8 Pro) :
/// - Barre supérieure tactile native toujours accessible (« ← Retour Patate » + « Parler »)
/// - Sandbox enfant hors-ligne (navigation externe, popups et requêtes réseau bloquées)
/// - Pont JS bidirectionnel : window.patate.send(texte) et window.patate.close().
/// </summary>
internal sealed class MuseWebAppOverlay : Panel
{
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

    private readonly string _userDataFolder;
    private readonly Panel _topBar;
    private readonly Button _backButton;
    private readonly Label _titleLabel;
    private readonly Button _talkButton;
    private readonly Panel _hostPanel;
    private readonly Label _loadingLabel;

    private WebView2? _webView;
    private CoreWebView2Environment? _env;
    private bool _isOpen;
    private bool _disposed;

    public bool IsOpen => _isOpen;

    public event Action? Closed;
    public event Action? TalkRequested;
    public event Action<string>? WebMessageToPatate;
    public event Action<string>? LogMessage;

    public MuseWebAppOverlay(string stateDirectory)
    {
        _userDataFolder = Path.Combine(stateDirectory, "webview2-cache");
        Dock = DockStyle.Fill;
        BackColor = Color.FromArgb(14, 20, 34);
        Visible = false;

        _topBar = new Panel
        {
            Dock = DockStyle.Top,
            Height = 60,
            BackColor = Color.FromArgb(16, 24, 42),
            Padding = new Padding(10, 8, 10, 8),
        };

        _backButton = new Button
        {
            Text = "← Retour Patate",
            Dock = DockStyle.Left,
            Width = 195,
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(32, 58, 96),
            ForeColor = Color.White,
            Font = new Font("Segoe UI", 12f, FontStyle.Bold),
            Cursor = Cursors.Hand,
        };
        _backButton.FlatAppearance.BorderSize = 0;
        _backButton.Click += (_, _) => CloseApp();

        _talkButton = new Button
        {
            Text = "Parler",
            Dock = DockStyle.Right,
            Width = 135,
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(24, 96, 118),
            ForeColor = Color.White,
            Font = new Font("Segoe UI", 12f, FontStyle.Bold),
            Cursor = Cursors.Hand,
        };
        _talkButton.FlatAppearance.BorderSize = 0;
        _talkButton.Click += (_, _) => TalkRequested?.Invoke();

        _titleLabel = new Label
        {
            Text = "Mini-app Patate",
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleCenter,
            ForeColor = Color.FromArgb(225, 240, 255),
            Font = new Font("Segoe UI", 13f, FontStyle.Bold),
            AutoEllipsis = true,
        };

        _topBar.Controls.Add(_titleLabel);
        _topBar.Controls.Add(_backButton);
        _topBar.Controls.Add(_talkButton);

        _hostPanel = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = Color.FromArgb(10, 14, 24),
        };

        _loadingLabel = new Label
        {
            Text = "Chargement de la mini-app…",
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleCenter,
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
        if (listening)
        {
            _talkButton.Text = "Écoute…";
            _talkButton.BackColor = Color.FromArgb(22, 148, 175);
        }
        else if (working)
        {
            _talkButton.Text = "Patate…";
            _talkButton.BackColor = Color.FromArgb(88, 72, 140);
        }
        else
        {
            _talkButton.Text = "Parler";
            _talkButton.BackColor = Color.FromArgb(24, 96, 118);
        }
    }

    public async Task ShowHtmlAsync(string html, string? title)
    {
        if (_disposed) return;
        _isOpen = true;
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

    public void CloseApp()
    {
        if (!_isOpen && _webView is null) return;
        _isOpen = false;
        Visible = false;
        DestroyWebView();
        LogMessage?.Invoke("WebApp closed (WebView2 disposed).");
        Closed?.Invoke();
    }

    private async Task<WebView2> EnsureWebViewAsync()
    {
        if (_webView is { CoreWebView2: not null })
        {
            return _webView;
        }

        DestroyWebView();
        _loadingLabel.Text = "Chargement de la mini-app…";
        _loadingLabel.Visible = true;

        Directory.CreateDirectory(_userDataFolder);
        _env ??= await CoreWebView2Environment.CreateAsync(null, _userDataFolder).ConfigureAwait(true);

        var wv = new WebView2
        {
            Dock = DockStyle.Fill,
            Visible = false,
            DefaultBackgroundColor = Color.FromArgb(14, 20, 34),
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

        // Sandbox enfant : bloque toute navigation externe, popup et requête réseau http(s)
        core.NewWindowRequested += (_, e) => e.Handled = true;
        core.NavigationStarting += (_, e) =>
        {
            string uri = e.Uri ?? "";
            if (!uri.StartsWith("about:", StringComparison.OrdinalIgnoreCase)
                && !uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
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
        }
        base.Dispose(disposing);
    }
}
