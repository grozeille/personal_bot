using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Threading.Channels;
using MuseTablet.Protocol;

namespace MuseTablet.Muse;

internal sealed record MuseHttpReply(int Status, IReadOnlyList<MuseHeader> Headers, byte[] Body)
{
    public bool IsSuccess => Status is >= 200 and < 300;
    public string BodyText => Encoding.UTF8.GetString(Body);
}

internal interface IMuseStream : IAsyncDisposable
{
    long StreamId { get; }
    Task<int> WaitResponseStatusAsync(CancellationToken ct);
    Task SendBodyAsync(byte[] data, bool endBody = false, CancellationToken ct = default);
    IAsyncEnumerable<byte[]> ReadChunksAsync(CancellationToken ct = default);
    IAsyncEnumerable<string> ReadLinesAsync(CancellationToken ct = default);
}

internal interface IMuseNoiseSession : IAsyncDisposable
{
    bool IsOpen { get; }

    Task<MuseHttpReply> RequestAsync(
        string method,
        string path,
        byte[]? body = null,
        MuseServiceType service = MuseServiceType.ServiceDaemon,
        IReadOnlyList<MuseHeader>? headers = null,
        CancellationToken ct = default);

    Task<IMuseStream> StartStreamRequestAsync(
        string method,
        string path,
        MuseServiceType service = MuseServiceType.ServiceDaemon,
        IReadOnlyList<MuseHeader>? headers = null,
        CancellationToken ct = default);

    Task<IMuseStream> StartHttpStreamAsync(
        string method,
        string path,
        byte[]? body = null,
        MuseServiceType service = MuseServiceType.ServiceDaemon,
        IReadOnlyList<MuseHeader>? headers = null,
        CancellationToken ct = default);
}

/// <summary>
/// Session WebSocket chiffrée Noise_XX vers une VM Muse (`wss://{noise_host}/v1/noise?vm_id=...&app_id=hatch-web`).
/// Multiplexe requêtes HTTP classiques (ex. GET /api/gadget/identity, POST /voice/end-call)
/// et flux bidirectionnels NDJSON (POST /voice/realtime).
/// </summary>
internal sealed class MuseNoiseSession : IMuseNoiseSession
{
    private sealed class PendingRequest
    {
        public int Status { get; set; }
        public IReadOnlyList<MuseHeader> Headers { get; set; } = Array.Empty<MuseHeader>();
        public MemoryStream Body { get; } = new();
        public TaskCompletionSource<MuseHttpReply> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class ActiveStream : IMuseStream
    {
        private readonly MuseNoiseSession _session;
        private readonly MuseServiceType _service;
        private readonly TaskCompletionSource<int> _statusTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Channel<byte[]> _chunks = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(256)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait,
        });
        private bool _ended;

        public long StreamId { get; }

        public ActiveStream(MuseNoiseSession session, long streamId, MuseServiceType service)
        {
            _session = session;
            StreamId = streamId;
            _service = service;
        }

        public void OnResponse(MuseApplicationResponse resp)
        {
            _statusTcs.TrySetResult(resp.Status);
            if (resp.Body.Length > 0) _chunks.Writer.TryWrite(resp.Body);
            if (resp.EndBody) Complete();
        }

        public void OnBodyChunk(MuseBodyChunk chunk)
        {
            if (chunk.Data.Length > 0) _chunks.Writer.TryWrite(chunk.Data);
            if (chunk.EndBody) Complete();
        }

        public void OnReset(MuseReset reset)
        {
            Exception ex = new IOException($"Flux Muse réinitialisé ({reset.Code}: {reset.Reason})");
            _statusTcs.TrySetException(ex);
            _chunks.Writer.TryComplete(ex);
            _ended = true;
        }

        public void Complete(Exception? error = null)
        {
            if (_ended) return;
            _ended = true;
            if (error is not null)
            {
                _statusTcs.TrySetException(error);
                _chunks.Writer.TryComplete(error);
            }
            else
            {
                _statusTcs.TrySetException(new IOException("Flux Muse fermé avant la réponse."));
                _chunks.Writer.TryComplete();
            }
        }

        public Task<int> WaitResponseStatusAsync(CancellationToken ct) =>
            _statusTcs.Task.WaitAsync(ct);

        public Task SendBodyAsync(byte[] data, bool endBody = false, CancellationToken ct = default) =>
            _session.SendStreamChunkAsync(StreamId, data, _service, endBody, ct);

        public async IAsyncEnumerable<byte[]> ReadChunksAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            await foreach (byte[] chunk in _chunks.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                yield return chunk;
            }
        }

        public async IAsyncEnumerable<string> ReadLinesAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            var sb = new StringBuilder();
            await foreach (byte[] chunk in _chunks.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                sb.Append(Encoding.UTF8.GetString(chunk));
                while (true)
                {
                    string current = sb.ToString();
                    int nl = current.IndexOf('\n');
                    if (nl < 0) break;
                    string line = current[..nl].Trim();
                    sb.Remove(0, nl + 1);
                    if (line.Length > 0)
                    {
                        yield return line;
                    }
                }
            }
            string tail = sb.ToString().Trim();
            if (tail.Length > 0)
            {
                yield return tail;
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (!_ended)
            {
                _ended = true;
                await _session.ResetStreamBestEffortAsync(StreamId, _service).ConfigureAwait(false);
            }
            _session.RemoveStream(StreamId);
        }
    }

    private readonly ClientWebSocket _ws = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly ConcurrentDictionary<long, PendingRequest> _requests = new();
    private readonly ConcurrentDictionary<long, ActiveStream> _streams = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly byte[] _rxBuf = new byte[65536];
    private readonly MemoryStream _rxStream = new(65536);

    private NoiseTransport? _transport;
    private Task? _readLoop;
    private bool _disposed;

    public bool IsOpen => !_disposed && _transport is not null && _ws.State == WebSocketState.Open;

    public static string BuildNoiseUrl(string noiseHost, string vmId, string? appId = "hatch-web")
    {
        string url = $"wss://{noiseHost}/v1/noise?vm_id={Uri.EscapeDataString(vmId)}";
        if (!string.IsNullOrWhiteSpace(appId))
        {
            url += "&app_id=" + Uri.EscapeDataString(appId.Trim());
        }
        return url;
    }

    public async Task ConnectAsync(string noiseHost, string vmId, string vmAuthToken, string? appId = "hatch-web", CancellationToken ct = default)
    {
        string url = BuildNoiseUrl(noiseHost, vmId, appId);
        _ws.Options.SetRequestHeader("Authorization", $"Bearer {vmAuthToken}");
        _ws.Options.SetRequestHeader("User-Agent", MuseApiClient.UserAgent);
        _ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        _ws.Options.SetBuffer(65536, 65536);

        using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        connectCts.CancelAfter(TimeSpan.FromSeconds(20));
        await _ws.ConnectAsync(new Uri(url), connectCts.Token).ConfigureAwait(false);

        // Handshake Noise_XX_25519_AESGCM_SHA256 sur trames WebSocket binaires.
        var initiator = new NoiseXXInitiator();
        initiator.Initialize();

        byte[] msg1 = initiator.WriteMessage1();
        await _ws.SendAsync(msg1, WebSocketMessageType.Binary, endOfMessage: true, connectCts.Token).ConfigureAwait(false);

        byte[] msg2 = await ReceiveBinaryMessageAsync(connectCts.Token).ConfigureAwait(false);
        initiator.ReadMessage2(msg2);

        byte[] msg3 = initiator.WriteMessage3();
        await _ws.SendAsync(msg3, WebSocketMessageType.Binary, endOfMessage: true, connectCts.Token).ConfigureAwait(false);

        var (sendCipher, recvCipher) = initiator.Split();
        _transport = new NoiseTransport(sendCipher, recvCipher);
        _readLoop = Task.Run(() => ReadLoopAsync(_cts.Token));
    }

    public async Task<MuseHttpReply> RequestAsync(
        string method,
        string path,
        byte[]? body = null,
        MuseServiceType service = MuseServiceType.ServiceDaemon,
        IReadOnlyList<MuseHeader>? headers = null,
        CancellationToken ct = default)
    {
        EnsureConnected();
        var allHeaders = BuildHeaders(headers);
        var pending = new PendingRequest();
        long streamId;

        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            (streamId, List<byte[]> frames) = _transport!.EncryptHttpRequest(method, path, body, service, allHeaders);
            _requests[streamId] = pending;
            foreach (byte[] f in frames)
            {
                await _ws.SendAsync(f, WebSocketMessageType.Binary, endOfMessage: true, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _sendLock.Release();
        }

        try
        {
            return await pending.Done.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _requests.TryRemove(streamId, out _);
        }
    }

    public async Task<IMuseStream> StartStreamRequestAsync(
        string method,
        string path,
        MuseServiceType service = MuseServiceType.ServiceDaemon,
        IReadOnlyList<MuseHeader>? headers = null,
        CancellationToken ct = default)
    {
        EnsureConnected();
        var allHeaders = BuildHeaders(headers);
        ActiveStream stream;

        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            (long streamId, List<byte[]> frames) = _transport!.StartStreamRequest(method, path, service, allHeaders);
            stream = new ActiveStream(this, streamId, service);
            _streams[streamId] = stream;
            foreach (byte[] f in frames)
            {
                await _ws.SendAsync(f, WebSocketMessageType.Binary, endOfMessage: true, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _sendLock.Release();
        }

        return stream;
    }

    public async Task<IMuseStream> StartHttpStreamAsync(
        string method,
        string path,
        byte[]? body = null,
        MuseServiceType service = MuseServiceType.ServiceDaemon,
        IReadOnlyList<MuseHeader>? headers = null,
        CancellationToken ct = default)
    {
        EnsureConnected();
        var allHeaders = BuildHeaders(headers);
        ActiveStream stream;

        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            (long streamId, List<byte[]> frames) = _transport!.EncryptHttpRequest(method, path, body, service, allHeaders);
            stream = new ActiveStream(this, streamId, service);
            _streams[streamId] = stream;
            foreach (byte[] f in frames)
            {
                await _ws.SendAsync(f, WebSocketMessageType.Binary, endOfMessage: true, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _sendLock.Release();
        }

        return stream;
    }

    private async Task SendStreamChunkAsync(long streamId, byte[] data, MuseServiceType service, bool endBody, CancellationToken ct)
    {
        EnsureConnected();
        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            List<byte[]> frames = _transport!.EncryptBodyChunk(streamId, data, service, endBody);
            foreach (byte[] f in frames)
            {
                await _ws.SendAsync(f, WebSocketMessageType.Binary, endOfMessage: true, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private async Task ResetStreamBestEffortAsync(long streamId, MuseServiceType service)
    {
        if (_transport is null || _ws.State != WebSocketState.Open) return;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            await _sendLock.WaitAsync(timeout.Token).ConfigureAwait(false);
            try
            {
                List<byte[]> frames = _transport.EncryptReset(streamId, service, "stream closed");
                foreach (byte[] f in frames)
                {
                    await _ws.SendAsync(f, WebSocketMessageType.Binary, endOfMessage: true, timeout.Token).ConfigureAwait(false);
                }
            }
            finally
            {
                _sendLock.Release();
            }
        }
        catch
        {
        }
    }

    private void RemoveStream(long streamId) => _streams.TryRemove(streamId, out _);

    private async Task ReadLoopAsync(CancellationToken ct)
    {
        Exception? failure = null;
        try
        {
            while (!ct.IsCancellationRequested && _ws.State == WebSocketState.Open)
            {
                byte[]? cipher = await TryReceiveBinaryMessageAsync(ct).ConfigureAwait(false);
                if (cipher is null) break;

                MuseServiceFrame? frame = _transport!.DecryptFrame(cipher);
                if (frame is null) continue;

                if (_requests.TryGetValue(frame.StreamId, out PendingRequest? pending))
                {
                    if (frame.Kind == MuseFrameKind.Response && frame.Response is { } resp)
                    {
                        pending.Status = resp.Status;
                        pending.Headers = resp.Headers;
                        if (resp.Body.Length > 0) pending.Body.Write(resp.Body);
                        if (resp.EndBody)
                        {
                            pending.Done.TrySetResult(new MuseHttpReply(pending.Status, pending.Headers, pending.Body.ToArray()));
                        }
                    }
                    else if (frame.Kind == MuseFrameKind.BodyChunk && frame.BodyChunk is { } bc)
                    {
                        if (bc.Data.Length > 0) pending.Body.Write(bc.Data);
                        if (bc.EndBody)
                        {
                            pending.Done.TrySetResult(new MuseHttpReply(pending.Status, pending.Headers, pending.Body.ToArray()));
                        }
                    }
                    else if (frame.Kind == MuseFrameKind.Reset && frame.Reset is { } rst)
                    {
                        pending.Done.TrySetException(new IOException($"Requête Muse réinitialisée ({rst.Code}: {rst.Reason})"));
                    }
                }
                else if (_streams.TryGetValue(frame.StreamId, out ActiveStream? stream))
                {
                    if (frame.Kind == MuseFrameKind.Response && frame.Response is { } resp)
                        stream.OnResponse(resp);
                    else if (frame.Kind == MuseFrameKind.BodyChunk && frame.BodyChunk is { } bc)
                        stream.OnBodyChunk(bc);
                    else if (frame.Kind == MuseFrameKind.Reset && frame.Reset is { } rst)
                        stream.OnReset(rst);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            failure = ex;
        }
        finally
        {
            Exception closedEx = failure ?? new IOException("Session Muse Noise fermée.");
            foreach (PendingRequest r in _requests.Values) r.Done.TrySetException(closedEx);
            foreach (ActiveStream s in _streams.Values) s.Complete(failure);
        }
    }

    private async Task<byte[]> ReceiveBinaryMessageAsync(CancellationToken ct)
    {
        byte[]? data = await TryReceiveBinaryMessageAsync(ct).ConfigureAwait(false);
        return data ?? throw new IOException("Connexion Noise fermée pendant le handshake.");
    }

    private async Task<byte[]?> TryReceiveBinaryMessageAsync(CancellationToken ct)
    {
        _rxStream.SetLength(0);
        while (true)
        {
            WebSocketReceiveResult res = await _ws.ReceiveAsync(_rxBuf, ct).ConfigureAwait(false);
            if (res.MessageType == WebSocketMessageType.Close) return null;
            if (res.MessageType != WebSocketMessageType.Binary)
                throw new NoiseProtocolException("Trame WebSocket texte inattendue sur /v1/noise.");
            if (res.EndOfMessage && _rxStream.Length == 0)
            {
                // Chemin rapide : trame complète en un seul ReceiveAsync -> 1 seule copie exacte
                byte[] direct = new byte[res.Count];
                Buffer.BlockCopy(_rxBuf, 0, direct, 0, res.Count);
                return direct;
            }
            _rxStream.Write(_rxBuf, 0, res.Count);
            if (res.EndOfMessage) return _rxStream.ToArray();
        }
    }

    private static List<MuseHeader> BuildHeaders(IReadOnlyList<MuseHeader>? extra)
    {
        var list = new List<MuseHeader>();
        if (extra is not null) list.AddRange(extra);
        list.Add(new MuseHeader("x-request-id", Guid.NewGuid().ToString()));
        list.Add(new MuseHeader("x-app-id", "musegadget"));
        return list;
    }

    private void EnsureConnected()
    {
        if (_transport is null || _ws.State != WebSocketState.Open)
        {
            throw new InvalidOperationException("Session Muse Noise non connectée.");
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        try { _cts.Cancel(); } catch { }
        if (_ws.State == WebSocketState.Open)
        {
            try
            {
                using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", closeCts.Token).ConfigureAwait(false);
            }
            catch { }
        }
        if (_readLoop is not null)
        {
            try { await _readLoop.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
        }
        _transport?.Dispose();
        _ws.Dispose();
        _sendLock.Dispose();
        _cts.Dispose();
    }
}
