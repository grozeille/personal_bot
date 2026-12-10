using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace TabletApp.Charm;

/// <summary>
/// Client TCP JSON (\n) persistant vers CharmAvatarServer (:9060) avec reconnexion automatique,
/// handshake hello (IP locale routable vers le PC), heartbeat ping et limitation du débit RMS.
/// </summary>
internal sealed class CharmAvatarClient : IDisposable
{
    private readonly CharmOptions _options;
    private readonly string _clientName;
    private readonly ConcurrentQueue<string> _sendQueue = new();
    private readonly SemaphoreSlim _signal = new(0);
    private readonly CancellationTokenSource _cts = new();

    private Task? _workerTask;
    private volatile bool _connected;
    private CharmAck? _lastAck;
    private long _lastSpeechSentTicks;
    private bool _disposed;

    public bool IsConnected => _connected;
    public CharmAck? LastAck => _lastAck;

    public event Action<bool>? ConnectionChanged;
    public event Action<CharmAck>? AckReceived;

    public CharmAvatarClient(CharmOptions options, string clientName = "tablet")
    {
        _options = options;
        _clientName = clientName;
    }

    public void Start()
    {
        if (_workerTask is not null || _disposed)
        {
            return;
        }
        _workerTask = Task.Run(() => WorkerLoopAsync(_cts.Token));
    }

    public void SendEmotion(string name, int durationMs = 0) =>
        Enqueue(CharmProtocol.BuildEmotion(name, durationMs));

    public void SendSpeech(bool speaking, double rms)
    {
        long now = Environment.TickCount64;
        // Throttle à ~25 Hz pendant la parole ; toujours immédiat à l'arrêt.
        if (speaking && now - Interlocked.Read(ref _lastSpeechSentTicks) < 40)
        {
            return;
        }
        Interlocked.Exchange(ref _lastSpeechSentTicks, now);
        Enqueue(CharmProtocol.BuildSpeech(speaking, rms));
    }

    public void SendListening(bool active) =>
        Enqueue(CharmProtocol.BuildListening(active));

    public void SendTouch(string gesture, double x, double y) =>
        Enqueue(CharmProtocol.BuildTouch(gesture, x, y));

    public void SendShake(double intensity) =>
        Enqueue(CharmProtocol.BuildShake(intensity));

    public void SendFlip(bool faceDown) =>
        Enqueue(CharmProtocol.BuildFlip(faceDown));

    public void SendOrientation(int angle) =>
        Enqueue(CharmProtocol.BuildOrientation(angle));

    public void SendPower(bool plugged, int batteryPct) =>
        Enqueue(CharmProtocol.BuildPower(plugged, batteryPct));

    public void SendCustomize(string? avatar = null, string? outfit = null, string? theme = null) =>
        Enqueue(CharmProtocol.BuildCustomize(avatar, outfit, theme));

    public void SendAlert(bool active, string kind = "reminder", string priority = "normal") =>
        Enqueue(CharmProtocol.BuildAlert(active, kind, priority));

    public void SendSleepMode(bool sleeping) =>
        Enqueue(CharmProtocol.BuildSleepMode(sleeping));

    internal void Enqueue(string jsonLine)
    {
        if (_disposed || string.IsNullOrWhiteSpace(jsonLine))
        {
            return;
        }
        // Évite toute accumulation mémoire si le serveur est hors-ligne.
        while (_sendQueue.Count >= 64)
        {
            _sendQueue.TryDequeue(out _);
        }
        _sendQueue.Enqueue(jsonLine);
        try
        {
            _signal.Release();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async Task WorkerLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient? tcp = null;
            try
            {
                tcp = new TcpClient { NoDelay = true };
                using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                connectCts.CancelAfter(TimeSpan.FromSeconds(2));
                await tcp.ConnectAsync(_options.ServerHost, _options.AvatarControlPort, connectCts.Token)
                    .ConfigureAwait(false);

                string localIp = ResolveLocalVideoIp(tcp, _options.ServerHost);
                using NetworkStream stream = tcp.GetStream();
                using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
                using var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };

                SetConnected(true);

                // Handshake hello immédiat pour démarrer/calibrer le flux UDP NVENC vers notre IP locale.
                string hello = CharmProtocol.BuildHello(
                    _clientName, localIp, _options.AvatarVideoPort,
                    _options.StreamWidth, _options.StreamHeight, _options.StreamFps);
                await SendAndReadAckAsync(writer, reader, hello, ct).ConfigureAwait(false);

                long lastPingAt = Environment.TickCount64;
                while (!ct.IsCancellationRequested && tcp.Connected)
                {
                    if (_sendQueue.TryDequeue(out string? msg))
                    {
                        await SendAndReadAckAsync(writer, reader, msg, ct).ConfigureAwait(false);
                        lastPingAt = Environment.TickCount64;
                        continue;
                    }

                    bool signaled = await _signal.WaitAsync(1500, ct).ConfigureAwait(false);
                    if (!signaled && Environment.TickCount64 - lastPingAt >= 4000)
                    {
                        await SendAndReadAckAsync(writer, reader, CharmProtocol.BuildPing(), ct).ConfigureAwait(false);
                        lastPingAt = Environment.TickCount64;
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch
            {
                SetConnected(false);
            }
            finally
            {
                tcp?.Dispose();
            }

            try
            {
                await Task.Delay(1500, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
        SetConnected(false);
    }

    private async Task SendAndReadAckAsync(StreamWriter writer, StreamReader reader, string jsonLine, CancellationToken ct)
    {
        await writer.WriteLineAsync(jsonLine.AsMemory(), ct).ConfigureAwait(false);
        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        readCts.CancelAfter(TimeSpan.FromSeconds(2));
        string? reply = await reader.ReadLineAsync(readCts.Token).ConfigureAwait(false);
        if (reply is null)
        {
            throw new IOException("Connexion TCP CharmAvatarServer fermée.");
        }
        if (CharmProtocol.TryParseAck(reply, out CharmAck ack))
        {
            _lastAck = ack;
            AckReceived?.Invoke(ack);
        }
    }

    private void SetConnected(bool value)
    {
        if (_connected != value)
        {
            _connected = value;
            ConnectionChanged?.Invoke(value);
        }
    }

    private static string ResolveLocalVideoIp(TcpClient tcp, string serverHost)
    {
        if (serverHost is "127.0.0.1" or "localhost" or "::1")
        {
            return "127.0.0.1";
        }
        if (tcp.Client.LocalEndPoint is IPEndPoint ep && ep.Address.AddressFamily == AddressFamily.InterNetwork)
        {
            return ep.Address.ToString();
        }
        return "127.0.0.1";
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        try
        {
            _cts.Cancel();
        }
        catch
        {
        }
        try
        {
            _workerTask?.Wait(1000);
        }
        catch
        {
        }
        _cts.Dispose();
        _signal.Dispose();
    }
}
