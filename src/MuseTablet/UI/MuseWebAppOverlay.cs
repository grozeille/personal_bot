using System.Collections.Concurrent;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

using MuseTablet.Muse;

namespace MuseTablet.UI;

internal sealed record MuseWebAppRequest(string Title, string Html);
internal sealed record MuseWebUrlRequest(string Url, string? Title);
internal sealed record MuseWebLogEntry(string Time, string Level, string Message, string? Source = null);
internal sealed record MuseWebDiagnostics(
    bool Open,
    string Mode,
    string Title,
    string? Url,
    int ErrorCount,
    List<MuseWebLogEntry> Logs,
    List<string> BlockedUrls,
    Dictionary<string, object?>? DomSummary);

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

    private const string BridgeScriptCore = """
        (function() {
          if (window.__patateBridgeLoaded) return;
          window.__patateBridgeLoaded = true;

          function post(obj) {
            try {
              var topWv = (window.top && window.top !== window && window.top.chrome && window.top.chrome.webview)
                ? window.top.chrome.webview
                : null;
              var selfWv = (window.chrome && window.chrome.webview) ? window.chrome.webview : null;
              var wv = topWv || selfWv;
              if (wv) {
                wv.postMessage(JSON.stringify(obj));
              }
            } catch (e) {}
          }
          function fmtArg(a) {
            if (a === null) return 'null';
            if (a === undefined) return 'undefined';
            if (a instanceof Error) return (a.message || String(a)) + (a.stack ? ' | ' + String(a.stack).slice(0, 220) : '');
            if (typeof a === 'object') {
              try { return JSON.stringify(a).slice(0, 260); } catch (e) { return String(a); }
            }
            return String(a);
          }
          function sendLog(level, msg, src) {
            post({ type: 'log', level: level, message: String(msg || '').slice(0, 400), source: src ? String(src).slice(0, 140) : '' });
          }

          window.patate = {
            send: function(text) { post({ type: 'say', text: String(text || '') }); },
            close: function() { post({ type: 'close' }); },
            action: function(name, data) { post({ type: 'action', name: String(name || ''), data: data || {} }); },
            registerActions: function(spec) { post({ type: 'register_actions', spec: spec || {} }); },
            listen: function(opts) { post({ type: 'listen', prompt: (opts && opts.prompt) ? String(opts.prompt) : '' }); }
          };

          window.__patateDispatchAction = function(callId, name, params) {
            function reply(res) {
              post({ type: 'action_result', callId: String(callId || ''), result: res });
            }
            try {
              var handler = window.patate && typeof window.patate.onAction === 'function' ? window.patate.onAction : null;
              if (!handler) {
                var frames = document.querySelectorAll('iframe');
                for (var i = 0; i < frames.length; i++) {
                  try {
                    var fw = frames[i].contentWindow;
                    if (fw && fw.patate && typeof fw.patate.onAction === 'function') {
                      handler = fw.patate.onAction.bind(fw.patate);
                      break;
                    }
                  } catch (e) {}
                }
              }
              if (!handler) {
                reply({ ok: false, error: 'window.patate.onAction non défini dans la webapp.' });
                return;
              }
              Promise.resolve(handler(name, params || {})).then(function(out) {
                if (out && typeof out === 'object') reply(out);
                else reply({ ok: true, value: out });
              }).catch(function(err) {
                reply({ ok: false, error: String(err && err.message ? err.message : err) });
              });
            } catch (err) {
              reply({ ok: false, error: String(err && err.message ? err.message : err) });
            }
          };

          ['log', 'warn', 'error'].forEach(function(lvl) {
            var orig = console[lvl];
            console[lvl] = function() {
              try {
                var parts = [];
                for (var i = 0; i < arguments.length; i++) parts.push(fmtArg(arguments[i]));
                sendLog(lvl, parts.join(' '), 'console');
              } catch (e) {}
              if (orig) return orig.apply(console, arguments);
            };
          });

          window.addEventListener('error', function(ev) {
            try {
              if (ev && ev.target && ev.target !== window && (ev.target.src || ev.target.href)) {
                sendLog('error', 'Resource failed to load: ' + (ev.target.tagName || '') + ' ' + (ev.target.src || ev.target.href), 'resource');
              } else if (ev) {
                var loc = (ev.filename ? ev.filename.split('/').pop() : '') + (ev.lineno ? ':' + ev.lineno + ':' + (ev.colno || 0) : '');
                sendLog('error', (ev.message || 'Script error') + (ev.error && ev.error.stack ? ' | ' + String(ev.error.stack).slice(0, 220) : ''), loc || 'window.onerror');
              }
            } catch (e) {}
          }, true);

          window.addEventListener('unhandledrejection', function(ev) {
            try {
              var r = ev ? ev.reason : '';
              sendLog('error', 'Unhandled promise rejection: ' + fmtArg(r), 'promise');
            } catch (e) {}
          });

          var lastActMs = 0;
          function pingActivity() {
            var now = Date.now();
            if (now - lastActMs >= 10000) {
              lastActMs = now;
              post({ type: 'activity' });
            }
          }
          ['pointerdown', 'touchstart', 'wheel', 'keydown'].forEach(function(evt) {
            window.addEventListener(evt, pingActivity, { passive: true, capture: true });
          });

          if (window === window.top && typeof HTMLIFrameElement !== 'undefined') {
            try {
              var desc = Object.getOwnPropertyDescriptor(HTMLIFrameElement.prototype, 'srcdoc');
              if (desc && typeof desc.set === 'function') {
                var origSet = desc.set;
                Object.defineProperty(HTMLIFrameElement.prototype, 'srcdoc', {
                  configurable: true,
                  enumerable: desc.enumerable,
                  get: desc.get,
                  set: function(val) {
                    try {
                      var s = String(val === null || val === undefined ? '' : val);
                      if (s.indexOf('__patateBridgeLoaded') === -1 && window.__patateBridgeSource) {
                        var tag = '<script>' + window.__patateBridgeSource + '<\/script>';
                        if (/<head[^>]*>/i.test(s)) {
                          s = s.replace(/<head[^>]*>/i, function(m) { return m + tag; });
                        } else if (/<html[^>]*>/i.test(s)) {
                          s = s.replace(/<html[^>]*>/i, function(m) { return m + tag; });
                        } else {
                          s = tag + s;
                        }
                        val = s;
                      }
                    } catch (e) {}
                    return origSet.call(this, val);
                  }
                });
              }
            } catch (e) {}
          }
        })();
        """;

    private static string BuildBridgeBootstrapScript() =>
        $"window.__patateBridgeSource = {JsonSerializer.Serialize(BridgeScriptCore)};\n{BridgeScriptCore}";

    internal static string BridgeScriptForTests => BridgeScriptCore;

    private const string DomInspectScript = """
        (function() {
          var imgs = Array.prototype.slice.call(document.querySelectorAll('img'));
          var broken = imgs.filter(function(i) { return i.complete && i.naturalWidth === 0; }).map(function(i) { return (i.src || '').slice(0, 120); }).slice(0, 5);
          return {
            viewport: window.innerWidth + 'x' + window.innerHeight,
            readyState: document.readyState || '',
            bodyTextLen: (document.body && document.body.innerText ? document.body.innerText.trim().length : 0),
            canvasCount: document.querySelectorAll('canvas').length,
            svgCount: document.querySelectorAll('svg').length,
            imgCount: imgs.length,
            brokenImages: broken
          };
        })()
        """;

    private const string VirtualMediaHost = "media.musetablet.local";
    private const string VirtualMediaOrigin = "https://media.musetablet.local/";
    private const string VirtualMuseFsHost = "musefs.musetablet.local";
    internal const string VirtualMuseFsOrigin = "https://musefs.musetablet.local/";
    private const int MaxCachedAssetBytes = 8 * 1024 * 1024;

    private static readonly Regex MetaVmMediaRegex = new(
        @"https://[a-zA-Z0-9._-]+\.metaaivm\.com/(?:media|fs)/raw/",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex DirectMuseAssetRegex = new(
        @"https://musefs\.musetablet\.local/[^\s""'`<>()]+\.(?:jpe?g|png|webp|gif|svg)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex MuseBaseDirRegex = new(
        @"""(https://musefs\.musetablet\.local/[^\s""'`<>()]+/)""|'(https://musefs\.musetablet\.local/[^\s""'`<>()]+/)'",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex QuotedImageFileRegex = new(
        @"""([A-Za-z0-9._/\-]+\.(?:jpe?g|png|webp|gif|svg))""|'([A-Za-z0-9._/\-]+\.(?:jpe?g|png|webp|gif|svg))'",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly string _userDataFolder;
    private readonly string _mediaFolder;
    private readonly string _museFsCacheFolder;
    private readonly MuseUrlSafetyFilter _urlFilter;
    private readonly object _logsLock = new();
    private readonly Queue<MuseWebLogEntry> _webLogs = new();
    private readonly HashSet<string> _blockedUrls = new(StringComparer.OrdinalIgnoreCase);
    private const int MaxWebLogs = 80;
    private readonly SemaphoreSlim _assetFetchGate = new(4, 4);
    private readonly ConcurrentDictionary<string, Task<byte[]?>> _inFlightAssets = new(StringComparer.Ordinal);
    private readonly Panel _topBar;
    private readonly RoundedChipButton _backButton;
    private readonly Panel _navBackSpacer;
    private readonly RoundedChipButton _navBackButton;
    private readonly Label _titleLabel;
    private readonly RoundedChipButton _talkButton;
    private readonly Panel _hostPanel;
    private readonly Label _loadingLabel;

    private WebView2? _webView;
    private CoreWebView2Environment? _env;
    private Task<CoreWebView2Environment>? _envInitTask;
    private CancellationTokenSource? _prefetchCts;
    private TaskCompletionSource<bool>? _navCompletedTcs;
    private string? _allowedExternalRootHost;
    private string? _currentExternalUrl;
    private string _currentMode = "closed";
    private bool _isOpen;
    private bool _isSpotifyBackground;
    private bool _spotifyWidevineReady;
    private bool _spotifyWidevineWarmingTriggered;
    private bool _isVideoPlaying;
    private bool _subresourceFilterActive;
    private bool _lastWebSiteOrAppOpen;
    private DateTime _lastActivityUtc = DateTime.UtcNow;
    private long _faceStreamGen;
    private long _lastFacePushErrTicks;
    private bool _disposed;

    public bool IsOpen => _isOpen && !_isSpotifyBackground;
    public bool IsVideoPlaying => _isOpen && _isVideoPlaying;
    public bool IsWebSiteOrAppOpen => _isOpen && (_currentMode is "url" or "html");
    public DateTime LastActivityUtc => _lastActivityUtc;
    public void TouchActivity() => _lastActivityUtc = DateTime.UtcNow;
    public bool IsSpotifyOpen => _isOpen && string.Equals(_currentMode, "spotify", StringComparison.Ordinal);
    public bool IsSpotifyBackground => _isOpen && _isSpotifyBackground && string.Equals(_currentMode, "spotify", StringComparison.Ordinal);
    public bool IsSpotifyWidevineReady => IsSpotifyOpen && _spotifyWidevineReady;
    public bool IsSpotifyOAuthOpen => _isOpen && string.Equals(_currentMode, "spotify_oauth", StringComparison.Ordinal);
    public Func<int>? SpotifyWarmupTargetPosProvider { get; set; }
    public MuseUrlSafetyFilter UrlFilter => _urlFilter;

    public event Action? Closed;
    public event Action<bool>? WebSiteOrAppOpenChanged;

    private void NotifyWebSiteOrAppOpenChanged()
    {
        bool now = IsWebSiteOrAppOpen;
        if (now == _lastWebSiteOrAppOpen) return;
        _lastWebSiteOrAppOpen = now;
        WebSiteOrAppOpenChanged?.Invoke(now);
    }

    private void SyncSubresourceFilter(CoreWebView2 core)
    {
        // En mode "url" (sites externes comme Boukili), couper l'interception IPC "*" sur chaque
        // sous-ressource évite des allers-retours vers le thread UI C# (NavigationStarting filtre toujours).
        bool needAllFilter = !string.Equals(_currentMode, "url", StringComparison.Ordinal);
        if (needAllFilter == _subresourceFilterActive) return;
        try
        {
            if (needAllFilter)
            {
                core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
                _subresourceFilterActive = true;
            }
            else
            {
                core.RemoveWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
                _subresourceFilterActive = false;
            }
        }
        catch (Exception ex)
        {
            LogMessage?.Invoke($"WebResourceFilter sync warning (need={needAllFilter}): {ex.Message}");
        }
    }
    public event Action? SpotifyPlayerClosed;
    public event Action? SpotifyOAuthClosed;
    public event Action? TalkRequested;
    public event Action<string?>? WebListenRequested;
    public event Action<string>? WebMessageToPatate;
    public event Action<string, string>? WebActionRequested;
    public event Action<string>? FaceTrackingShouldStop;
    public event Action<string>? LogMessage;

    public long CurrentFaceStreamGeneration => Volatile.Read(ref _faceStreamGen);

    private void InvalidateFaceTracking(string reason)
    {
        Interlocked.Increment(ref _faceStreamGen);
        FaceTrackingShouldStop?.Invoke(reason);
    }

    public void PushFaceSample(FaceSample sample, long? expectedGeneration = null)
    {
        if (_disposed || !_isOpen || sample is null) return;
        long gen = expectedGeneration ?? Volatile.Read(ref _faceStreamGen);
        if (Volatile.Read(ref _faceStreamGen) != gen) return;
        if (_webView?.CoreWebView2 is null) return;

        string script = MuseFaceTracker.BuildPushScript(sample);

        void DispatchOnUi()
        {
            try
            {
                if (_disposed || !_isOpen || Volatile.Read(ref _faceStreamGen) != gen) return;
                CoreWebView2? core = _webView?.CoreWebView2;
                if (core is null) return;
                _ = core.ExecuteScriptAsync(script);
            }
            catch (Exception ex)
            {
                LogFacePushErrorThrottled(ex);
            }
        }

        try
        {
            if (InvokeRequired)
            {
                if (!IsHandleCreated) return;
                BeginInvoke(new Action(DispatchOnUi));
            }
            else
            {
                DispatchOnUi();
            }
        }
        catch (Exception ex)
        {
            LogFacePushErrorThrottled(ex);
        }
    }

    private void LogFacePushErrorThrottled(Exception ex)
    {
        long nowTicks = DateTime.UtcNow.Ticks;
        long prevTicks = Interlocked.Read(ref _lastFacePushErrTicks);
        if (nowTicks - prevTicks < TimeSpan.TicksPerSecond) return;
        if (Interlocked.CompareExchange(ref _lastFacePushErrTicks, nowTicks, prevTicks) == prevTicks)
        {
            LogMessage?.Invoke($"WebApp face push error: {ex.GetType().Name}: {ex.Message}");
        }
    }

    internal sealed record WebAppDeclaredAction(string Name, string Description, string ParamsSummary);
    internal sealed record WebAppActionSpec(string App, IReadOnlyList<WebAppDeclaredAction> Actions);

    private readonly object _actionSpecLock = new();
    private WebAppActionSpec? _activeActionSpec;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<Dictionary<string, object?>>> _pendingActionCalls = new();
    private int _actionCallSeq;

    internal WebAppActionSpec? ActiveActionSpec
    {
        get { lock (_actionSpecLock) return _activeActionSpec; }
    }

    public string? BuildActiveWebAppContextHint()
    {
        if (!_isOpen) return null;
        WebAppActionSpec? spec = ActiveActionSpec;
        if (spec is null || spec.Actions.Count == 0) return null;
        var sb = new StringBuilder();
        sb.Append($"[WebApp active : {spec.App}. Actions vocales disponibles via webapp.call_action :\n");
        foreach (WebAppDeclaredAction act in spec.Actions)
        {
            string sig = string.IsNullOrWhiteSpace(act.ParamsSummary) ? $"{act.Name}()" : $"{act.Name}({act.ParamsSummary})";
            sb.Append($"- {sig} : {act.Description}\n");
        }
        sb.Append("RÈGLE : si l'action retourne `spokenLine`, dis exactement cette phrase à voix haute. Si `needsInput` est renseigné, pose cette question (`spokenLine`), écoute la réponse puis rappelle l'action complétée.]");
        return sb.ToString();
    }

    public async Task<Dictionary<string, object?>> CallActionAsync(string name, string paramsJson, CancellationToken ct = default)
    {
        if (!_isOpen)
        {
            return new Dictionary<string, object?> { ["ok"] = false, ["error"] = "aucune webapp active sur la tablette." };
        }
        WebAppActionSpec? spec = ActiveActionSpec;
        if (spec is null || spec.Actions.Count == 0)
        {
            return new Dictionary<string, object?> { ["ok"] = false, ["error"] = "la webapp active n'a déclaré aucune action vocale (window.patate.registerActions)." };
        }
        if (!spec.Actions.Any(a => string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            string avail = string.Join(", ", spec.Actions.Select(a => a.Name));
            return new Dictionary<string, object?> { ["ok"] = false, ["error"] = $"action inconnue '{name}'. Actions disponibles : {avail}" };
        }

        string callId = "act-" + Interlocked.Increment(ref _actionCallSeq);
        var tcs = new TaskCompletionSource<Dictionary<string, object?>>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingActionCalls[callId] = tcs;
        try
        {
            string jsCallId = JsonSerializer.Serialize(callId);
            string jsName = JsonSerializer.Serialize(name);
            string safeParams = string.IsNullOrWhiteSpace(paramsJson) ? "{}" : paramsJson;
            string script = $"window.__patateDispatchAction && window.__patateDispatchAction({jsCallId}, {jsName}, {safeParams});";

            void DispatchOnUi()
            {
                try
                {
                    if (!_isOpen || _webView?.CoreWebView2 is null)
                    {
                        tcs.TrySetResult(new Dictionary<string, object?> { ["ok"] = false, ["error"] = "aucune webapp active sur la tablette." });
                        return;
                    }
                    _ = _webView.CoreWebView2.ExecuteScriptAsync(script);
                }
                catch (Exception ex)
                {
                    tcs.TrySetResult(new Dictionary<string, object?> { ["ok"] = false, ["error"] = ex.Message });
                }
            }

            if (InvokeRequired)
            {
                BeginInvoke(new Action(DispatchOnUi));
            }
            else
            {
                DispatchOnUi();
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
            using var reg = timeoutCts.Token.Register(() => tcs.TrySetCanceled(timeoutCts.Token));
            Dictionary<string, object?> result = await tcs.Task.ConfigureAwait(false);
            bool ok = result.TryGetValue("ok", out object? okVal) && okVal is bool b ? b : true;
            AddWebLog(ok ? "log" : "warn", $"webapp.call_action({name}) ok={ok}", "bridge");
            return result;
        }
        catch (OperationCanceledException)
        {
            AddWebLog("warn", $"webapp.call_action({name}) timeout (5s)", "bridge");
            return new Dictionary<string, object?> { ["ok"] = false, ["error"] = $"la webapp n'a pas répondu à l'action '{name}' (timeout 5 s)." };
        }
        catch (Exception ex)
        {
            AddWebLog("error", $"webapp.call_action({name}) erreur: {ex.Message}", "bridge");
            return new Dictionary<string, object?> { ["ok"] = false, ["error"] = ex.Message };
        }
        finally
        {
            _pendingActionCalls.TryRemove(callId, out _);
        }
    }

    private void ClearActionSpecAndPending()
    {
        lock (_actionSpecLock) _activeActionSpec = null;
        foreach (var kv in _pendingActionCalls)
        {
            if (_pendingActionCalls.TryRemove(kv.Key, out var tcs))
            {
                tcs.TrySetResult(new Dictionary<string, object?> { ["ok"] = false, ["error"] = "webapp fermée ou rechargée." });
            }
        }
    }

    private void HandleRegisterActionsMessage(JsonElement root)
    {
        if (!root.TryGetProperty("spec", out JsonElement specEl) || specEl.ValueKind != JsonValueKind.Object) return;
        string app = specEl.TryGetProperty("app", out JsonElement appEl) && appEl.ValueKind == JsonValueKind.String
            ? (appEl.GetString() ?? "").Trim()
            : (_titleLabel.Text ?? "webapp");
        var list = new List<WebAppDeclaredAction>();
        if (specEl.TryGetProperty("actions", out JsonElement arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in arr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                string? name = item.TryGetProperty("name", out JsonElement nEl) && nEl.ValueKind == JsonValueKind.String ? nEl.GetString()?.Trim() : null;
                if (string.IsNullOrWhiteSpace(name)) continue;
                string desc = item.TryGetProperty("description", out JsonElement dEl) && dEl.ValueKind == JsonValueKind.String ? (dEl.GetString() ?? "").Trim() : "";
                string paramsSummary = "";
                if (item.TryGetProperty("params", out JsonElement pEl) && pEl.ValueKind == JsonValueKind.Object)
                {
                    paramsSummary = string.Join(", ", pEl.EnumerateObject().Select(p => p.Name));
                }
                list.Add(new WebAppDeclaredAction(name, desc, paramsSummary));
            }
        }
        lock (_actionSpecLock)
        {
            _activeActionSpec = new WebAppActionSpec(app, list);
        }
        AddWebLog("log", $"registerActions({app}): {list.Count} action(s) [{string.Join(", ", list.Select(a => a.Name))}]", "bridge");
        LogMessage?.Invoke($"WebApp '{app}' registered {list.Count} voice action(s).");
    }

    private void HandleActionResultMessage(JsonElement root)
    {
        string? callId = root.TryGetProperty("callId", out JsonElement idEl) && idEl.ValueKind == JsonValueKind.String ? idEl.GetString() : null;
        if (string.IsNullOrWhiteSpace(callId) || !_pendingActionCalls.TryRemove(callId, out var tcs)) return;
        var dict = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        if (root.TryGetProperty("result", out JsonElement resEl) && resEl.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty prop in resEl.EnumerateObject())
            {
                dict[prop.Name] = prop.Value.Clone();
            }
        }
        if (!dict.ContainsKey("ok")) dict["ok"] = true;
        tcs.TrySetResult(dict);
    }

    /// <summary>Téléchargeur asynchrone d'assets VM Muse (/fs/raw/...) via Noise_XX pour les mini-apps.</summary>
    public Func<string, CancellationToken, Task<byte[]?>>? MuseAssetFetcher { get; set; }

    public MuseWebAppOverlay(string stateDirectory, MuseUrlSafetyFilter? urlFilter = null)
    {
        _userDataFolder = Path.Combine(stateDirectory, "webview2-cache");
        _mediaFolder = Path.Combine(stateDirectory, "media-tmp");
        _museFsCacheFolder = Path.Combine(stateDirectory, "musefs-cache");
        _urlFilter = urlFilter ?? new MuseUrlSafetyFilter(stateDirectory);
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

        _navBackSpacer = new Panel
        {
            Dock = DockStyle.Left,
            Width = 10,
            BackColor = Color.Black,
            Visible = false,
        };

        _navBackButton = new RoundedChipButton
        {
            Text = "◀ Précédent",
            Dock = DockStyle.Left,
            Width = 136,
            ChipColor = ChipNormal,
            CornerRadius = 14,
            Font = new Font("Segoe UI", 11.5f, FontStyle.Regular),
            ForeColor = Color.White,
            Visible = false,
        };
        _navBackButton.Click += (_, _) =>
        {
            TouchActivity();
            if (_webView?.CoreWebView2 is { CanGoBack: true } core)
            {
                core.GoBack();
            }
        };

        _talkButton = new RoundedChipButton
        {
            Text = "Parler",
            Dock = DockStyle.Right,
            Width = 148,
            ChipColor = ChipNormal,
            CornerRadius = 14,
            ShowMicIcon = true,
            Font = new Font("Segoe UI", 11.5f, FontStyle.Regular),
            ForeColor = Color.White,
        };
        _talkButton.Click += (_, _) =>
        {
            TouchActivity();
            TalkRequested?.Invoke();
        };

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
        _topBar.Controls.Add(_navBackButton);
        _topBar.Controls.Add(_navBackSpacer);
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
        if (_talkButton.Text != nextText || _talkButton.ChipColor != nextColor || _talkButton.MicActive != listening)
        {
            _talkButton.Text = nextText;
            _talkButton.ChipColor = nextColor;
            _talkButton.MicActive = listening;
        }
    }

    public async Task ShowHtmlAsync(string html, string? title)
    {
        if (_disposed) return;
        InvalidateFaceTracking("show_html");
        NotifyIfLeavingSpotifyMode();
        TouchActivity();
        _isOpen = true;
        _isSpotifyBackground = false;
        _isVideoPlaying = false;
        _currentMode = "html";
        NotifyWebSiteOrAppOpenChanged();
        _allowedExternalRootHost = null;
        _currentExternalUrl = null;
        ClearActionSpecAndPending();
        ResetDiagnostics();
        _navCompletedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        UpdateNavBackVisibility(false);
        _titleLabel.Text = string.IsNullOrWhiteSpace(title) ? "Mini-app Patate" : title.Trim();
        Visible = true;
        BringToFront();

        try
        {
            Directory.CreateDirectory(_mediaFolder);
            string preparedHtml = RewriteMuseAssetUrls(WrapIfFragment(html));
            string stamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString();
            string appPath = Path.Combine(_mediaFolder, "app.html");
            await File.WriteAllTextAsync(appPath, preparedHtml, new UTF8Encoding(false)).ConfigureAwait(true);

            WebView2 wv = await EnsureWebViewAsync().ConfigureAwait(true);
            if (!_isOpen || _disposed || wv.CoreWebView2 is null) return;

            SyncSubresourceFilter(wv.CoreWebView2);
            _loadingLabel.Visible = false;
            wv.Visible = true;
            wv.CoreWebView2.Navigate($"{VirtualMediaOrigin}app.html?v={stamp}");
            LogMessage?.Invoke($"WebApp opened: title='{_titleLabel.Text}' bytes={html.Length}");
            StartBackgroundPrefetch(preparedHtml);
        }
        catch (Exception ex)
        {
            AddWebLog("error", $"WebApp init failed: {ex.Message}", "host");
            _navCompletedTcs?.TrySetResult(false);
            LogMessage?.Invoke($"WebApp init failed: {ex.GetType().Name}: {ex.Message}");
            _loadingLabel.Visible = true;
            _loadingLabel.Text = $"Impossible d'ouvrir WebView2 : {ex.Message}\nAppuie sur « ← Retour Patate ».";
        }
    }

    public async Task ShowUrlAsync(string url, string? title)
    {
        if (_disposed || string.IsNullOrWhiteSpace(url)) return;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out Uri? uri)) return;

        InvalidateFaceTracking("show_url");
        NotifyIfLeavingSpotifyMode();
        TouchActivity();
        _isOpen = true;
        _isSpotifyBackground = false;
        _isVideoPlaying = false;
        _currentMode = "url";
        NotifyWebSiteOrAppOpenChanged();
        _allowedExternalRootHost = uri.IdnHost.Trim().TrimEnd('.').ToLowerInvariant();
        _currentExternalUrl = uri.AbsoluteUri;
        ResetDiagnostics();
        _navCompletedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        UpdateNavBackVisibility(false);
        _titleLabel.Text = string.IsNullOrWhiteSpace(title) ? _allowedExternalRootHost : title.Trim();
        _loadingLabel.Text = $"Chargement de {_titleLabel.Text}…";
        _loadingLabel.Visible = true;
        Visible = true;
        BringToFront();

        try
        {
            CancelPrefetch();
            WebView2 wv = await EnsureWebViewAsync().ConfigureAwait(true);
            if (!_isOpen || _disposed || wv.CoreWebView2 is null) return;

            SyncSubresourceFilter(wv.CoreWebView2);
            _loadingLabel.Visible = false;
            wv.Visible = true;
            wv.CoreWebView2.Navigate(uri.AbsoluteUri);
            LogMessage?.Invoke($"WebUrl opened: title='{_titleLabel.Text}' url={uri.AbsoluteUri}");
        }
        catch (Exception ex)
        {
            AddWebLog("error", $"WebUrl init failed: {ex.Message}", "host");
            _navCompletedTcs?.TrySetResult(false);
            LogMessage?.Invoke($"WebUrl init failed: {ex.GetType().Name}: {ex.Message}");
            _loadingLabel.Visible = true;
            _loadingLabel.Text = $"Impossible d'ouvrir la page : {ex.Message}\nAppuie sur « ← Retour Patate ».";
        }
    }

    public Task ShowSpotifyPlayerAsync(string loopbackPlayerUrl, string title = "Spotify Patate")
        => ShowSpotifyPlayerCoreAsync(loopbackPlayerUrl, title, background: false);

    public Task ShowSpotifyPlayerInBackgroundAsync(string loopbackPlayerUrl, string title = "Spotify Patate")
        => ShowSpotifyPlayerCoreAsync(loopbackPlayerUrl, title, background: true);

    private async Task ShowSpotifyPlayerCoreAsync(string loopbackPlayerUrl, string title, bool background)
    {
        if (_disposed || string.IsNullOrWhiteSpace(loopbackPlayerUrl)) return;

        bool alreadyShowingSpotify = _isOpen && string.Equals(_currentMode, "spotify", StringComparison.Ordinal) && _webView is not null;
        if (!alreadyShowingSpotify)
        {
            InvalidateFaceTracking("show_spotify");
        }
        TouchActivity();
        _isOpen = true;
        _isSpotifyBackground = background;
        _isVideoPlaying = false;
        _currentMode = "spotify";
        NotifyWebSiteOrAppOpenChanged();
        _allowedExternalRootHost = null;
        _currentExternalUrl = loopbackPlayerUrl;
        UpdateNavBackVisibility(false);
        _titleLabel.Text = string.IsNullOrWhiteSpace(title) ? "Spotify Patate" : title.Trim();
        // Garde Visible = true même en arrière-plan pour éviter le throttling Chromium/Widevine.
        Visible = true;
        if (background)
        {
            SendToBack();
        }
        else
        {
            BringToFront();
        }

        if (alreadyShowingSpotify)
        {
            SetSpotifyBackgroundMode(background);
            SetSingClockPoll(background);
            return;
        }

        ResetDiagnostics();
        _navCompletedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _loadingLabel.Text = "Connexion au lecteur Spotify…";
        _loadingLabel.Visible = !background;

        try
        {
            CancelPrefetch();
            WebView2 wv = await EnsureWebViewAsync().ConfigureAwait(true);
            if (!_isOpen || _disposed || wv.CoreWebView2 is null) return;

            SyncSubresourceFilter(wv.CoreWebView2);
            _loadingLabel.Visible = false;
            wv.Visible = true;
            if (_isSpotifyBackground)
            {
                SendToBack();
            }
            else
            {
                BringToFront();
            }
            wv.CoreWebView2.Navigate(loopbackPlayerUrl);
            LogMessage?.Invoke($"Spotify player opened (bg={background}): {loopbackPlayerUrl}");
        }
        catch (Exception ex)
        {
            AddWebLog("error", $"Spotify player init failed: {ex.Message}", "host");
            _navCompletedTcs?.TrySetResult(false);
            LogMessage?.Invoke($"Spotify player init failed: {ex.GetType().Name}: {ex.Message}");
            if (!_isSpotifyBackground)
            {
                _loadingLabel.Visible = true;
                _loadingLabel.Text = $"Impossible d'ouvrir le lecteur Spotify : {ex.Message}\nAppuie sur « ← Retour Patate ».";
            }
        }
    }

    public void SetSpotifyBackgroundMode(bool background)
    {
        if (!IsSpotifyOpen || _disposed) return;
        _isSpotifyBackground = background;
        Visible = true;
        if (background)
        {
            SendToBack();
        }
        else
        {
            BringToFront();
        }
        if (_webView?.CoreWebView2 is { } core)
        {
            try
            {
                string flag = background ? "true" : "false";
                _ = core.ExecuteScriptAsync($"window.__patateSetBackgroundMode && window.__patateSetBackgroundMode({flag});");
            }
            catch
            {
            }
        }
    }

    public void SetSingClockPoll(bool enabled)
    {
        if (!IsSpotifyOpen || _webView?.CoreWebView2 is null || _disposed) return;
        try
        {
            string flag = enabled ? "true" : "false";
            _ = _webView.CoreWebView2.ExecuteScriptAsync($"window.__patateSetSingClockPoll && window.__patateSetSingClockPoll({flag});");
        }
        catch
        {
        }
    }

    public void SetSingFullVolume(bool enabled)
    {
        if (!IsSpotifyOpen || _webView?.CoreWebView2 is null || _disposed) return;
        try
        {
            string flag = enabled ? "true" : "false";
            _ = _webView.CoreWebView2.ExecuteScriptAsync($"window.__patateSetSingFullVolume && window.__patateSetSingFullVolume({flag});");
        }
        catch
        {
        }
    }

    public void BeginSpotifyWidevineWarmup(int targetPosMs = 0)
    {
        if (!IsSpotifyOpen || _spotifyWidevineReady || _webView?.CoreWebView2 is null || _disposed) return;
        try
        {
            int safePos = Math.Max(0, targetPosMs);
            _ = _webView.CoreWebView2.ExecuteScriptAsync($"window.__patateBeginWidevineWarmup && window.__patateBeginWidevineWarmup({safePos});");
        }
        catch
        {
        }
    }

    public void PauseSpotifyIfOpen()
    {
        if (!IsSpotifyOpen || _webView?.CoreWebView2 is null || _disposed) return;
        try
        {
            _ = _webView.CoreWebView2.ExecuteScriptAsync("window.__patateSpotifyPause && window.__patateSpotifyPause();");
        }
        catch
        {
        }
    }

    public bool ResumeSpotifyIfOpen()
    {
        if (!IsSpotifyOpen || _webView?.CoreWebView2 is null || _disposed) return false;
        try
        {
            _ = _webView.CoreWebView2.ExecuteScriptAsync("window.__patateSpotifyResume && window.__patateSpotifyResume();");
            return true;
        }
        catch
        {
            return false;
        }
    }

    public async Task ShowSpotifyOAuthAsync(string authUrl, string title = "Connexion Spotify (lecture seule)")
    {
        if (_disposed || string.IsNullOrWhiteSpace(authUrl)) return;
        InvalidateFaceTracking("show_spotify_oauth");
        NotifyIfLeavingSpotifyMode();
        TouchActivity();

        _isOpen = true;
        _isSpotifyBackground = false;
        _isVideoPlaying = false;
        _currentMode = "spotify_oauth";
        NotifyWebSiteOrAppOpenChanged();
        _allowedExternalRootHost = null;
        _currentExternalUrl = authUrl;
        ResetDiagnostics();
        _navCompletedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        UpdateNavBackVisibility(false);
        _titleLabel.Text = title;
        _loadingLabel.Text = "Ouverture de la connexion Spotify…";
        _loadingLabel.Visible = true;
        Visible = true;
        BringToFront();

        try
        {
            CancelPrefetch();
            WebView2 wv = await EnsureWebViewAsync().ConfigureAwait(true);
            if (!_isOpen || _disposed || wv.CoreWebView2 is null) return;

            SyncSubresourceFilter(wv.CoreWebView2);
            _loadingLabel.Visible = false;
            wv.Visible = true;
            wv.CoreWebView2.Navigate(authUrl);
            LogMessage?.Invoke("Spotify OAuth opened in embedded WebView2.");
        }
        catch (Exception ex)
        {
            AddWebLog("error", $"Spotify OAuth init failed: {ex.Message}", "host");
            _navCompletedTcs?.TrySetResult(false);
            LogMessage?.Invoke($"Spotify OAuth init failed: {ex.GetType().Name}: {ex.Message}");
            _loadingLabel.Visible = true;
            _loadingLabel.Text = $"Impossible d'ouvrir la connexion Spotify : {ex.Message}\nAppuie sur « ← Retour Patate ».";
        }
    }

    internal static bool IsSpotifyLicenseUrlRequest(string? method, string? rawUri, int statusCode)
        => statusCode == 200
            && string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(rawUri)
            && rawUri.Contains("/melody/v1/license_url", StringComparison.OrdinalIgnoreCase);

    internal static bool IsSpotifyWidevineLicenseSuccess(string? method, string? rawUri, int statusCode)
        => statusCode == 200
            && string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(rawUri)
            && rawUri.Contains("/widevine-license/", StringComparison.OrdinalIgnoreCase);

    private static string ShortenDiagUrl(string rawUri)
    {
        if (Uri.TryCreate(rawUri, UriKind.Absolute, out Uri? u))
        {
            string s = u.Host + u.AbsolutePath;
            return s.Length > 110 ? s[..110] : s;
        }
        return rawUri.Length > 110 ? rawUri[..110] : rawUri;
    }

    internal static bool IsTrustedSpotifyHost(string rawUri)
    {
        if (!Uri.TryCreate(rawUri, UriKind.Absolute, out Uri? u)) return false;
        string host = u.IdnHost.ToLowerInvariant();
        if (host == "127.0.0.1" && u.Port == MuseSpotifyClient.LoopbackPort) return true;
        return host == "scdn.co" || host.EndsWith(".scdn.co", StringComparison.Ordinal)
            || host == "spotify.com" || host.EndsWith(".spotify.com", StringComparison.Ordinal)
            || host == "spotifycdn.com" || host.EndsWith(".spotifycdn.com", StringComparison.Ordinal)
            || host.EndsWith(".akamaized.net", StringComparison.Ordinal);
    }

    internal static bool IsTrustedSpotifyOAuthHost(string rawUri)
    {
        if (IsTrustedSpotifyHost(rawUri)) return true;
        if (!Uri.TryCreate(rawUri, UriKind.Absolute, out Uri? u)) return false;
        if (!string.Equals(u.Scheme, "https", StringComparison.OrdinalIgnoreCase)) return false;
        string host = u.IdnHost.ToLowerInvariant();
        return host == "accounts.google.com" || host.EndsWith(".google.com", StringComparison.Ordinal)
            || host == "gstatic.com" || host.EndsWith(".gstatic.com", StringComparison.Ordinal)
            || host == "googleapis.com" || host.EndsWith(".googleapis.com", StringComparison.Ordinal)
            || host == "googleusercontent.com" || host.EndsWith(".googleusercontent.com", StringComparison.Ordinal)
            || host == "appleid.apple.com" || host.EndsWith(".apple.com", StringComparison.Ordinal)
            || host == "facebook.com" || host.EndsWith(".facebook.com", StringComparison.Ordinal)
            || host == "fbcdn.net" || host.EndsWith(".fbcdn.net", StringComparison.Ordinal)
            || host == "recaptcha.net" || host.EndsWith(".recaptcha.net", StringComparison.Ordinal)
            || host == "hcaptcha.com" || host.EndsWith(".hcaptcha.com", StringComparison.Ordinal)
            || host == "cloudflare.com" || host.EndsWith(".cloudflare.com", StringComparison.Ordinal)
            || host.EndsWith(".arkoselabs.com", StringComparison.Ordinal)
            || host.EndsWith(".funcaptcha.com", StringComparison.Ordinal);
    }

    public async Task<MuseWebDiagnostics> WaitForInitialDiagnosticsAsync(int settleMs = 1200, CancellationToken ct = default)
    {
        TaskCompletionSource<bool>? navTcs = _navCompletedTcs;
        if (navTcs is not null)
        {
            try
            {
                await navTcs.Task.WaitAsync(TimeSpan.FromMilliseconds(2200), ct).ConfigureAwait(false);
            }
            catch
            {
            }
        }
        if (settleMs > 0)
        {
            try { await Task.Delay(settleMs, ct).ConfigureAwait(false); } catch { }
        }
        return await GetDiagnosticsAsync(clearLogs: false, ct).ConfigureAwait(false);
    }

    public async Task<MuseWebDiagnostics> GetDiagnosticsAsync(bool clearLogs = false, CancellationToken ct = default)
    {
        Dictionary<string, object?>? domSummary = null;
        if (_isOpen && !_disposed)
        {
            domSummary = await InspectDomOnUiThreadAsync(ct).ConfigureAwait(false);
        }

        List<MuseWebLogEntry> logsCopy;
        List<string> blockedCopy;
        int errorCount;
        lock (_logsLock)
        {
            logsCopy = _webLogs.ToList();
            errorCount = logsCopy.Count(e => string.Equals(e.Level, "error", StringComparison.OrdinalIgnoreCase));
            blockedCopy = _blockedUrls.Take(20).ToList();
            if (clearLogs)
            {
                _webLogs.Clear();
            }
        }

        return new MuseWebDiagnostics(
            Open: _isOpen,
            Mode: _currentMode,
            Title: _titleLabel.Text ?? "",
            Url: _currentExternalUrl,
            ErrorCount: errorCount,
            Logs: logsCopy,
            BlockedUrls: blockedCopy,
            DomSummary: domSummary);
    }

    private async Task<Dictionary<string, object?>?> InspectDomOnUiThreadAsync(CancellationToken ct)
    {
        if (_disposed || !IsHandleCreated) return null;
        var tcs = new TaskCompletionSource<Dictionary<string, object?>?>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            BeginInvoke(new Action(async () =>
            {
                try
                {
                    if (_disposed || !_isOpen || _webView?.CoreWebView2 is null)
                    {
                        tcs.TrySetResult(null);
                        return;
                    }
                    string raw = await _webView.CoreWebView2.ExecuteScriptAsync(DomInspectScript).ConfigureAwait(true);
                    if (string.IsNullOrWhiteSpace(raw) || raw == "null")
                    {
                        tcs.TrySetResult(null);
                        return;
                    }
                    using JsonDocument doc = JsonDocument.Parse(raw);
                    if (doc.RootElement.ValueKind != JsonValueKind.Object)
                    {
                        tcs.TrySetResult(null);
                        return;
                    }
                    var dict = new Dictionary<string, object?>();
                    foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
                    {
                        dict[prop.Name] = prop.Value.ValueKind switch
                        {
                            JsonValueKind.String => prop.Value.GetString(),
                            JsonValueKind.Number => prop.Value.TryGetInt64(out long l) ? l : prop.Value.GetDouble(),
                            JsonValueKind.True => true,
                            JsonValueKind.False => false,
                            JsonValueKind.Array => prop.Value.EnumerateArray().Select(x => x.ToString()).ToList(),
                            _ => prop.Value.ToString(),
                        };
                    }
                    tcs.TrySetResult(dict);
                }
                catch
                {
                    tcs.TrySetResult(null);
                }
            }));
            return await tcs.Task.WaitAsync(TimeSpan.FromMilliseconds(1500), ct).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }

    private void UpdateNavBackVisibility(bool? force = null)
    {
        if (_disposed) return;
        bool show = force ?? (!_isVideoPlaying && _isOpen && _webView?.CoreWebView2 is { CanGoBack: true });
        if (_navBackButton.Visible != show)
        {
            _navBackButton.Visible = show;
            _navBackSpacer.Visible = show;
        }
    }

    private void ResetDiagnostics()
    {
        lock (_logsLock)
        {
            _webLogs.Clear();
            _blockedUrls.Clear();
        }
    }

    private void AddWebLog(string level, string message, string? source = null)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        string cleanLevel = string.IsNullOrWhiteSpace(level) ? "log" : level.Trim().ToLowerInvariant();
        string cleanMsg = message.Trim();
        if (cleanMsg.Length > 400) cleanMsg = cleanMsg[..400];
        var entry = new MuseWebLogEntry(DateTime.Now.ToString("HH:mm:ss.fff"), cleanLevel, cleanMsg, source);
        lock (_logsLock)
        {
            while (_webLogs.Count >= MaxWebLogs) _webLogs.Dequeue();
            _webLogs.Enqueue(entry);
        }
        if (cleanLevel == "error")
        {
            LogMessage?.Invoke($"WebApp JS error ({source ?? "?"}): {cleanMsg}");
        }
        else if (cleanLevel == "warn"
            && string.Equals(_currentMode, "spotify", StringComparison.Ordinal))
        {
            LogMessage?.Invoke($"Spotify JS warn ({source ?? "?"}): {cleanMsg}");
        }
    }

    private void RecordBlockedUrl(string uri)
    {
        try
        {
            string label = Uri.TryCreate(uri, UriKind.Absolute, out Uri? u) ? u.IdnHost : uri;
            if (label.Length > 120) label = label[..120];
            lock (_logsLock)
            {
                if (_blockedUrls.Count < 40) _blockedUrls.Add(label);
            }
        }
        catch
        {
        }
    }

    public async Task ShowVideoAsync(byte[] videoBytes, string? mimeType, string? title, bool autoCloseOnEnd = true)
    {
        if (_disposed || videoBytes is not { Length: > 0 }) return;
        InvalidateFaceTracking("show_video");
        NotifyIfLeavingSpotifyMode();
        TouchActivity();
        _isOpen = true;
        _isSpotifyBackground = false;
        _isVideoPlaying = true;
        _currentMode = "video";
        NotifyWebSiteOrAppOpenChanged();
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

            SyncSubresourceFilter(wv.CoreWebView2);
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

    private void NotifyIfLeavingSpotifyMode()
    {
        if (_isOpen && string.Equals(_currentMode, "spotify", StringComparison.Ordinal))
        {
            _isSpotifyBackground = false;
            _spotifyWidevineReady = false;
            _spotifyWidevineWarmingTriggered = false;
            _currentMode = "transition";
            _loadingLabel.Text = "Chargement…";
            _loadingLabel.Visible = true;
            // Détruit le WebView2 Spotify (préchauffage Widevine) pour éviter tout flash
            // de l'interface Spotify et libérer la RAM de son renderer avant la nouvelle page.
            DestroyWebView();
            SpotifyPlayerClosed?.Invoke();
        }
    }

    public void CloseApp()
    {
        InvalidateFaceTracking("close_app");
        if (!_isOpen && _webView is null) return;
        bool wasSpotify = string.Equals(_currentMode, "spotify", StringComparison.Ordinal);
        bool wasSpotifyOAuth = string.Equals(_currentMode, "spotify_oauth", StringComparison.Ordinal);
        _isOpen = false;
        _isSpotifyBackground = false;
        _spotifyWidevineReady = false;
        _spotifyWidevineWarmingTriggered = false;
        _isVideoPlaying = false;
        _currentMode = "closed";
        NotifyWebSiteOrAppOpenChanged();
        _allowedExternalRootHost = null;
        _currentExternalUrl = null;
        _navCompletedTcs?.TrySetResult(false);
        UpdateNavBackVisibility(false);
        CancelPrefetch();
        Visible = false;
        DestroyWebView();
        CleanupMediaFiles();
        LogMessage?.Invoke("WebApp closed (WebView2 disposed).");
        if (wasSpotify) SpotifyPlayerClosed?.Invoke();
        if (wasSpotifyOAuth) SpotifyOAuthClosed?.Invoke();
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

    public async Task PrewarmEnvironmentAsync()
    {
        if (_disposed || _env is not null) return;
        try
        {
            await EnsureEnvironmentAsync().ConfigureAwait(true);
            LogMessage?.Invoke("WebView2 environment prewarmed.");
        }
        catch (Exception ex)
        {
            LogMessage?.Invoke($"WebView2 prewarm skipped: {ex.Message}");
        }
    }

    private Task<CoreWebView2Environment> EnsureEnvironmentAsync()
    {
        if (_env is not null) return Task.FromResult(_env);
        if (_envInitTask is not null && !_envInitTask.IsFaulted && !_envInitTask.IsCanceled)
        {
            return _envInitTask;
        }
        Directory.CreateDirectory(_userDataFolder);
        Directory.CreateDirectory(_mediaFolder);
        var opts = new CoreWebView2EnvironmentOptions(
            "--autoplay-policy=no-user-gesture-required " +
            "--ignore-gpu-blocklist " +
            "--enable-gpu-rasterization " +
            "--renderer-process-limit=1 " +
            "--disable-background-timer-throttling " +
            "--disable-renderer-backgrounding " +
            "--disable-backgrounding-occluded-windows " +
            "--disable-features=HardwareSecureDecryption,HardwareSecureDecryptionExperiment,MediaFoundationClearPlayback " +
            "--enable-features=msDisablePlayReadyHardwareDrm");
        _envInitTask = CreateEnvCoreAsync(opts);
        return _envInitTask;
    }

    private async Task<CoreWebView2Environment> CreateEnvCoreAsync(CoreWebView2EnvironmentOptions opts)
    {
        CoreWebView2Environment created = await CoreWebView2Environment.CreateAsync(null, _userDataFolder, opts).ConfigureAwait(true);
        _env = created;
        return created;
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

        CoreWebView2Environment env = await EnsureEnvironmentAsync().ConfigureAwait(true);
        if (!_isOpen || _disposed)
        {
            return _webView ?? new WebView2();
        }

        var wv = new WebView2
        {
            Dock = DockStyle.Fill,
            Visible = false,
            DefaultBackgroundColor = Color.Black,
        };
        _webView = wv;
        _hostPanel.Controls.Add(wv);

        await wv.EnsureCoreWebView2Async(env).ConfigureAwait(true);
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

        // Protection enfant encadrée (Option 1) :
        // - Zéro popup / nouvel onglet / téléchargement de fichier
        // - En mode `ui.open_url`, la navigation top-level reste verrouillée au domaine du site ouvert
        // - Les sous-ressources externes sûres (CDN, images, sons, APIs) sont autorisées ; seuls les pubs/trackers et sites bloqués sont filtrés.
        core.NewWindowRequested += (_, e) =>
        {
            e.Handled = true;
            if (string.Equals(_currentMode, "spotify_oauth", StringComparison.Ordinal)
                && !string.IsNullOrWhiteSpace(e.Uri)
                && IsTrustedSpotifyOAuthHost(e.Uri))
            {
                core.Navigate(e.Uri);
            }
        };
        core.DownloadStarting += (_, e) =>
        {
            e.Cancel = true;
            AddWebLog("warn", $"Download blocked: {e.DownloadOperation?.Uri ?? "(unknown)"}", "sandbox");
        };
        core.NavigationStarting += (_, e) =>
        {
            string uri = e.Uri ?? "";
            if (uri.StartsWith("about:", StringComparison.OrdinalIgnoreCase)
                || uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
                || uri.StartsWith("blob:", StringComparison.OrdinalIgnoreCase)
                || uri.StartsWith(VirtualMediaOrigin, StringComparison.OrdinalIgnoreCase))
            {
                InvalidateFaceTracking("navigation");
                return;
            }

            if (string.Equals(_currentMode, "spotify_oauth", StringComparison.Ordinal))
            {
                if (!IsTrustedSpotifyOAuthHost(uri))
                {
                    e.Cancel = true;
                    RecordBlockedUrl(uri);
                    AddWebLog("warn", $"Spotify OAuth navigation blocked: {uri}", "nav");
                }
                else
                {
                    InvalidateFaceTracking("navigation");
                }
                return;
            }

            if (string.Equals(_currentMode, "spotify", StringComparison.Ordinal))
            {
                if (!IsTrustedSpotifyHost(uri))
                {
                    e.Cancel = true;
                    RecordBlockedUrl(uri);
                    AddWebLog("warn", $"Spotify navigation blocked: {uri}", "nav");
                }
                else
                {
                    InvalidateFaceTracking("navigation");
                }
                return;
            }

            if (!string.IsNullOrEmpty(_allowedExternalRootHost))
            {
                if (!_urlFilter.IsAllowedInSiteNavigation(uri, _allowedExternalRootHost))
                {
                    e.Cancel = true;
                    RecordBlockedUrl(uri);
                    AddWebLog("warn", $"Navigation blocked outside {_allowedExternalRootHost}: {uri}", "nav");
                }
                else
                {
                    InvalidateFaceTracking("navigation");
                }
                return;
            }

            // En mode mini-app HTML : bloque les URLs non-HTTPS ou filtrées child-safe/pub
            if (!uri.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || _urlFilter.IsSubresourceBlocked(uri))
            {
                e.Cancel = true;
                RecordBlockedUrl(uri);
                AddWebLog("warn", $"Navigation blocked: {uri}", "nav");
            }
            else
            {
                InvalidateFaceTracking("navigation");
            }
        };
        core.HistoryChanged += (_, _) => UpdateNavBackVisibility();
        core.NavigationCompleted += (_, e) =>
        {
            if (!e.IsSuccess)
            {
                AddWebLog("error", $"Navigation failed: {e.WebErrorStatus}", "navigation");
            }
            UpdateNavBackVisibility();
            _navCompletedTcs?.TrySetResult(e.IsSuccess);
        };
        SyncSubresourceFilter(core);
        core.WebResourceRequested += async (_, e) =>
        {
            string uri = e.Request.Uri ?? "";
            if (TryExtractMuseFsPath(uri) is { } fsRawPath)
            {
                CoreWebView2Deferral deferral = e.GetDeferral();
                try
                {
                    byte[]? data = await FetchOrReadCachedMuseAssetAsync(fsRawPath).ConfigureAwait(true);
                    if (!_disposed && _env is not null)
                    {
                        if (data is { Length: > 0 })
                        {
                            string mime = GuessMimeType(fsRawPath);
                            string cacheHeader = IsHtmlAssetPath(fsRawPath) ? "no-store" : "public, max-age=86400";
                            var ms = new MemoryStream(data, writable: false);
                            e.Response = _env.CreateWebResourceResponse(
                                ms,
                                200,
                                "OK",
                                $"Content-Type: {mime}\r\nCache-Control: {cacheHeader}\r\nAccess-Control-Allow-Origin: *");
                        }
                        else
                        {
                            LogMessage?.Invoke($"MuseFs asset not found: {fsRawPath}");
                            AddWebLog("error", $"MuseFs asset not found (404): {fsRawPath}", "musefs");
                            e.Response = _env.CreateWebResourceResponse(null, 404, "Not Found", "Access-Control-Allow-Origin: *");
                        }
                    }
                }
                catch (Exception ex)
                {
                    LogMessage?.Invoke($"MuseFs proxy error ({fsRawPath}): {ex.Message}");
                    AddWebLog("error", $"MuseFs proxy error ({fsRawPath}): {ex.Message}", "musefs");
                    if (!_disposed && _env is not null)
                    {
                        e.Response = _env.CreateWebResourceResponse(null, 502, "Proxy Error", "");
                    }
                }
                finally
                {
                    try { deferral.Complete(); } catch { }
                }
                return;
            }

            if (string.Equals(_currentMode, "spotify_oauth", StringComparison.Ordinal))
            {
                return;
            }

            if (string.Equals(_currentMode, "spotify", StringComparison.Ordinal) && IsTrustedSpotifyHost(uri))
            {
                return;
            }

            if (_urlFilter.IsSubresourceBlocked(uri))
            {
                RecordBlockedUrl(uri);
                if (string.Equals(_currentMode, "spotify", StringComparison.Ordinal))
                {
                    LogMessage?.Invoke($"Spotify blocked URL: {uri}");
                }
                if (_env is not null)
                {
                    e.Response = _env.CreateWebResourceResponse(null, 403, "Blocked", "");
                }
            }
        };
        core.WebResourceResponseReceived += (_, e) =>
        {
            if (!string.Equals(_currentMode, "spotify", StringComparison.Ordinal)) return;
            try
            {
                int code = e.Response?.StatusCode ?? 0;
                string reqUri = e.Request?.Uri ?? "";
                string method = e.Request?.Method ?? "";
                if (!_spotifyWidevineReady && !_spotifyWidevineWarmingTriggered && IsSpotifyLicenseUrlRequest(method, reqUri, code))
                {
                    _spotifyWidevineWarmingTriggered = true;
                    int targetPos = SpotifyWarmupTargetPosProvider?.Invoke() ?? 0;
                    LogMessage?.Invoke($"Spotify Widevine warmup started (license_url HTTP 200, targetPos={targetPos}ms)");
                    BeginSpotifyWidevineWarmup(targetPos);
                }
                else if (IsSpotifyWidevineLicenseSuccess(method, reqUri, code))
                {
                    bool firstTime = !_spotifyWidevineReady;
                    _spotifyWidevineReady = true;
                    _spotifyWidevineWarmingTriggered = false;
                    if (firstTime)
                    {
                        LogMessage?.Invoke("Spotify Widevine DRM ready (license HTTP 200)");
                    }
                    _ = core.ExecuteScriptAsync("window.__patateOnWidevineReady && window.__patateOnWidevineReady();");
                }
                else if (code >= 400 && !reqUri.EndsWith("/favicon.ico", StringComparison.OrdinalIgnoreCase))
                {
                    LogMessage?.Invoke($"Spotify HTTP {code}: {ShortenDiagUrl(reqUri)}");
                }
            }
            catch
            {
            }
        };

        await core.AddScriptToExecuteOnDocumentCreatedAsync(BuildBridgeBootstrapScript()).ConfigureAwait(true);
        core.WebMessageReceived += (_, e) => HandleWebMessage(e.TryGetWebMessageAsString());
        core.FrameCreated += (_, e) =>
        {
            try
            {
                e.Frame.WebMessageReceived += (_, fe) =>
                {
                    if (_disposed) return;
                    try { HandleWebMessage(fe.TryGetWebMessageAsString()); } catch { }
                };
            }
            catch
            {
            }
        };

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
            else if (type == "activity")
            {
                TouchActivity();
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
            else if (type == "action"
                && root.TryGetProperty("name", out JsonElement actEl)
                && actEl.ValueKind == JsonValueKind.String
                && actEl.GetString() is { Length: > 0 } actName)
            {
                string dataJson = root.TryGetProperty("data", out JsonElement dataEl) ? dataEl.GetRawText() : "{}";
                WebActionRequested?.Invoke(actName.Trim(), dataJson);
            }
            else if (type == "register_actions")
            {
                HandleRegisterActionsMessage(root);
            }
            else if (type == "action_result")
            {
                HandleActionResultMessage(root);
            }
            else if (type == "listen")
            {
                string? prompt = root.TryGetProperty("prompt", out JsonElement prEl) && prEl.ValueKind == JsonValueKind.String
                    ? prEl.GetString()?.Trim()
                    : null;
                if (WebListenRequested is not null)
                    WebListenRequested.Invoke(string.IsNullOrWhiteSpace(prompt) ? null : prompt);
                else
                    TalkRequested?.Invoke();
            }
            else if (type == "log"
                && root.TryGetProperty("message", out JsonElement msgEl)
                && msgEl.ValueKind == JsonValueKind.String)
            {
                string level = root.TryGetProperty("level", out JsonElement lvlEl) && lvlEl.ValueKind == JsonValueKind.String
                    ? (lvlEl.GetString() ?? "log")
                    : "log";
                string? src = root.TryGetProperty("source", out JsonElement srcEl) && srcEl.ValueKind == JsonValueKind.String
                    ? srcEl.GetString()
                    : null;
                AddWebLog(level, msgEl.GetString() ?? "", src);
            }
        }
        catch
        {
        }
    }

    private void DestroyWebView()
    {
        InvalidateFaceTracking("destroy_webview");
        ClearActionSpecAndPending();
        _subresourceFilterActive = false;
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

    internal static string RewriteMuseAssetUrls(string html)
    {
        if (string.IsNullOrEmpty(html)) return html;
        string rewritten = Regex.Replace(html, @"sandbox://", VirtualMuseFsOrigin, RegexOptions.IgnoreCase);
        rewritten = MetaVmMediaRegex.Replace(rewritten, VirtualMuseFsOrigin);
        return rewritten;
    }

    internal static string? TryExtractMuseFsPath(string uri)
    {
        if (string.IsNullOrWhiteSpace(uri)) return null;
        if (!Uri.TryCreate(uri, UriKind.Absolute, out Uri? parsed)) return null;

        if (string.Equals(parsed.Host, VirtualMuseFsHost, StringComparison.OrdinalIgnoreCase))
        {
            string rel = parsed.AbsolutePath.TrimStart('/');
            if (string.IsNullOrWhiteSpace(rel)) return null;
            if (rel.StartsWith("fs/raw/", StringComparison.OrdinalIgnoreCase)) return "/" + rel;
            if (rel.StartsWith("media/raw/", StringComparison.OrdinalIgnoreCase)) return "/fs/raw/" + rel["media/raw/".Length..];
            return "/fs/raw/" + rel;
        }

        if (parsed.Host.EndsWith(".metaaivm.com", StringComparison.OrdinalIgnoreCase)
            || string.Equals(parsed.Host, VirtualMediaHost, StringComparison.OrdinalIgnoreCase))
        {
            string p = parsed.AbsolutePath;
            if (p.StartsWith("/media/raw/", StringComparison.OrdinalIgnoreCase))
            {
                return "/fs/raw/" + p["/media/raw/".Length..].TrimStart('/');
            }
            if (p.StartsWith("/fs/raw/", StringComparison.OrdinalIgnoreCase))
            {
                return p;
            }
        }

        return null;
    }

    internal static string GuessMimeType(string path)
    {
        string clean = path.Split('?', '#')[0];
        return Path.GetExtension(clean).ToLowerInvariant() switch
        {
            ".html" or ".htm" => "text/html; charset=utf-8",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".png" => "image/png",
            ".webp" => "image/webp",
            ".gif" => "image/gif",
            ".svg" => "image/svg+xml",
            ".ico" => "image/x-icon",
            ".bmp" => "image/bmp",
            ".mp3" => "audio/mpeg",
            ".wav" => "audio/wav",
            ".ogg" => "audio/ogg",
            ".mp4" => "video/mp4",
            ".webm" => "video/webm",
            ".js" or ".mjs" => "application/javascript; charset=utf-8",
            ".css" => "text/css; charset=utf-8",
            ".json" => "application/json; charset=utf-8",
            ".woff2" => "font/woff2",
            ".woff" => "font/woff",
            ".ttf" => "font/ttf",
            _ => "application/octet-stream",
        };
    }

    internal static IReadOnlyList<string> ExtractPrefetchMuseFsPaths(string preparedHtml, int maxCount = 24)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(preparedHtml)) return result;

        void TryAddUrl(string url)
        {
            if (result.Count >= maxCount) return;
            if (TryExtractMuseFsPath(url) is { } p && seen.Add(p))
            {
                result.Add(p);
            }
        }

        foreach (Match m in DirectMuseAssetRegex.Matches(preparedHtml))
        {
            TryAddUrl(m.Value);
        }

        var baseDirs = new List<string>();
        foreach (Match m in MuseBaseDirRegex.Matches(preparedHtml))
        {
            string dir = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
            if (!string.IsNullOrWhiteSpace(dir) && !baseDirs.Any(d => d.Equals(dir, StringComparison.OrdinalIgnoreCase)))
            {
                baseDirs.Add(dir);
            }
        }

        if (baseDirs.Count > 0)
        {
            foreach (Match m in QuotedImageFileRegex.Matches(preparedHtml))
            {
                if (result.Count >= maxCount) break;
                string file = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
                if (string.IsNullOrWhiteSpace(file)
                    || file.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                    || file.StartsWith('/'))
                {
                    continue;
                }
                TryAddUrl(baseDirs[0] + file);
            }
        }

        return result;
    }

    private void CancelPrefetch()
    {
        CancellationTokenSource? prev = Interlocked.Exchange(ref _prefetchCts, null);
        if (prev is not null)
        {
            try { prev.Cancel(); } catch { }
            prev.Dispose();
        }
    }

    private void StartBackgroundPrefetch(string preparedHtml)
    {
        CancelPrefetch();
        if (MuseAssetFetcher is null) return;
        IReadOnlyList<string> paths = ExtractPrefetchMuseFsPaths(preparedHtml);
        if (paths.Count == 0) return;

        var cts = new CancellationTokenSource();
        _prefetchCts = cts;
        CancellationToken ct = cts.Token;

        _ = Task.Run(async () =>
        {
            int fetched = 0;
            foreach (string fsRawPath in paths)
            {
                if (ct.IsCancellationRequested || _disposed) break;
                string cacheFile = GetMuseCacheFilePath(fsRawPath);
                if (File.Exists(cacheFile)) continue;
                try
                {
                    byte[]? data = await FetchOrReadCachedMuseAssetAsync(fsRawPath, ct).ConfigureAwait(false);
                    if (data is { Length: > 0 }) fetched++;
                }
                catch
                {
                }
            }
            if (fetched > 0)
            {
                LogMessage?.Invoke($"MuseFs prefetch cached {fetched}/{paths.Count} asset(s).");
            }
        }, ct);
    }

    private string GetMuseCacheFilePath(string fsRawPath) =>
        Path.Combine(
            _museFsCacheFolder,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fsRawPath))) + ".bin");

    private static bool IsHtmlAssetPath(string fsRawPath)
    {
        string clean = fsRawPath.Split('?', '#')[0];
        string ext = Path.GetExtension(clean);
        return ext.Equals(".html", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".htm", StringComparison.OrdinalIgnoreCase);
    }

    private Task<byte[]?> FetchOrReadCachedMuseAssetAsync(string fsRawPath, CancellationToken ct = default)
    {
        string cacheFile = GetMuseCacheFilePath(fsRawPath);
        bool isHtml = IsHtmlAssetPath(fsRawPath);
        // Ne jamais servir indéfiniment un .html/.htm depuis musefs-cache : toujours re-télécharger la dernière version
        // (les images/sons/polices restent en cache disque pour un chargement instantané).
        if (!isHtml)
        {
            try
            {
                if (File.Exists(cacheFile))
                {
                    byte[] cached = File.ReadAllBytes(cacheFile);
                    if (cached.Length > 0) return Task.FromResult<byte[]?>(cached);
                }
            }
            catch
            {
            }
        }

        Task<byte[]?> task = _inFlightAssets.GetOrAdd(fsRawPath, key => FetchAndCacheSingleAssetAsync(key, cacheFile, bypassCacheRead: isHtml));
        return ct.CanBeCanceled ? task.WaitAsync(ct) : task;
    }

    private async Task<byte[]?> FetchAndCacheSingleAssetAsync(string fsRawPath, string cacheFile, bool bypassCacheRead = false)
    {
        try
        {
            Func<string, CancellationToken, Task<byte[]?>>? fetcher = MuseAssetFetcher;
            if (fetcher is null) return null;

            await _assetFetchGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!bypassCacheRead && File.Exists(cacheFile))
                {
                    byte[] cached = await File.ReadAllBytesAsync(cacheFile).ConfigureAwait(false);
                    if (cached.Length > 0) return cached;
                }

                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(18));
                byte[]? fetched = await fetcher(fsRawPath, cts.Token).ConfigureAwait(false);
                if (fetched is { Length: > 0 and <= MaxCachedAssetBytes })
                {
                    try
                    {
                        Directory.CreateDirectory(_museFsCacheFolder);
                        await File.WriteAllBytesAsync(cacheFile, fetched).ConfigureAwait(false);
                    }
                    catch
                    {
                    }
                    return fetched;
                }

                // Repli hors-ligne : si la VM ne répond plus pour un HTML, utiliser la dernière copie en cache.
                if (bypassCacheRead && File.Exists(cacheFile))
                {
                    try
                    {
                        byte[] fallback = await File.ReadAllBytesAsync(cacheFile).ConfigureAwait(false);
                        if (fallback.Length > 0) return fallback;
                    }
                    catch
                    {
                    }
                }
                return fetched;
            }
            finally
            {
                _assetFetchGate.Release();
            }
        }
        finally
        {
            _inFlightAssets.TryRemove(fsRawPath, out _);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (!_disposed && disposing)
        {
            _disposed = true;
            CancelPrefetch();
            DestroyWebView();
            CleanupMediaFiles();
            _assetFetchGate.Dispose();
        }
        base.Dispose(disposing);
    }

    /// <summary>Bouton pilule arrondi bleu foncé assorti aux boutons SkiaSharp de DrawTopChrome.</summary>
    private sealed class RoundedChipButton : Control
    {
        private Color _chipColor = Color.FromArgb(22, 32, 52);
        private bool _pressed;
        private bool _micActive;

        public Color ChipColor
        {
            get => _chipColor;
            set { _chipColor = value; Invalidate(); }
        }

        public int CornerRadius { get; set; } = 14;
        public bool ShowMicIcon { get; set; }
        public bool MicActive
        {
            get => _micActive;
            set { if (_micActive != value) { _micActive = value; Invalidate(); } }
        }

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

            if (ShowMicIcon)
            {
                Size textSize = TextRenderer.MeasureText(Text, Font, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
                const float iconW = 18f;
                const float gap = 8f;
                float totalW = iconW + gap + textSize.Width;
                float startX = (Width - totalW) * 0.5f;
                DrawMicIcon(g, startX + iconW * 0.5f, Height * 0.5f, ForeColor, _micActive);

                var textRect = new Rectangle(
                    (int)Math.Round(startX + iconW + gap),
                    0,
                    Math.Max(1, Width - (int)Math.Round(startX + iconW + gap) - 6),
                    Height);
                TextRenderer.DrawText(
                    g,
                    Text,
                    Font,
                    textRect,
                    ForeColor,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
            }
            else
            {
                TextRenderer.DrawText(
                    g,
                    Text,
                    Font,
                    ClientRectangle,
                    ForeColor,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
            }
        }

        private static void DrawMicIcon(Graphics g, float cx, float cy, Color color, bool active)
        {
            using var fill = new SolidBrush(color);
            using var pen = new Pen(color, 1.9f)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
            };

            // Capsule micro arrondie
            float capW = 7.4f;
            float capH = 12.2f;
            float capX = cx - capW * 0.5f;
            float capY = cy - 9.2f;
            using (var capPath = new GraphicsPath())
            {
                capPath.AddArc(capX, capY, capW, capW, 180, 180);
                capPath.AddArc(capX, capY + capH - capW, capW, capW, 0, 180);
                capPath.CloseFigure();
                g.FillPath(fill, capPath);
            }

            // Support en U + pied
            float arcR = 6.2f;
            g.DrawArc(pen, cx - arcR, cy - 3.6f, arcR * 2f, arcR * 2f - 1.5f, 15, 150);
            g.DrawLine(pen, cx, cy + 5.6f, cx, cy + 9.2f);
            g.DrawLine(pen, cx - 4.2f, cy + 9.2f, cx + 4.2f, cy + 9.2f);

            // Petites ondes sonores en mode écoute active
            if (active)
            {
                using var wavePen = new Pen(Color.FromArgb(215, color), 1.6f)
                {
                    StartCap = LineCap.Round,
                    EndCap = LineCap.Round,
                };
                g.DrawArc(wavePen, cx - 10.5f, cy - 8.5f, 6f, 10f, 130, 100);
                g.DrawArc(wavePen, cx + 4.5f, cy - 8.5f, 6f, 10f, -50, 100);
            }
        }
    }
}
