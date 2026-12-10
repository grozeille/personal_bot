namespace MuseTablet.Protocol;

/// <summary>
/// Transport applicatif chiffré Noise (multiplexage HTTP / streaming sur WebSocket /v1/noise),
/// conforme à musegadget/noise/transport.py.
/// </summary>
internal sealed class NoiseTransport : IDisposable
{
    private readonly NoiseCipherState _send;
    private readonly NoiseCipherState _recv;
    private readonly NoiseFrameDecoder _decoder = new();
    private long _nextStreamId = 1;
    private bool _dead;

    public NoiseTransport(NoiseCipherState send, NoiseCipherState recv)
    {
        _send = send;
        _recv = recv;
    }

    public (long StreamId, List<byte[]> Frames) EncryptHttpRequest(
        string method,
        string path,
        byte[]? body = null,
        MuseServiceType service = MuseServiceType.ServiceDaemon,
        IReadOnlyList<MuseHeader>? headers = null) =>
        SendApplicationRequest(method, path, body ?? Array.Empty<byte>(), service, headers, endBody: true);

    public (long StreamId, List<byte[]> Frames) StartStreamRequest(
        string method,
        string path,
        MuseServiceType service = MuseServiceType.ServiceDaemon,
        IReadOnlyList<MuseHeader>? headers = null) =>
        SendApplicationRequest(method, path, Array.Empty<byte>(), service, headers, endBody: false);

    public List<byte[]> EncryptBodyChunk(
        long streamId,
        byte[] data,
        MuseServiceType service = MuseServiceType.ServiceDaemon,
        bool endBody = false)
    {
        AssertAlive();
        try
        {
            var frame = new MuseServiceFrame(streamId, MuseFrameKind.BodyChunk, BodyChunk: new MuseBodyChunk(data, endBody));
            return EncryptRequest(service, frame);
        }
        catch
        {
            _dead = true;
            throw;
        }
    }

    public List<byte[]> EncryptReset(
        long streamId,
        MuseServiceType service = MuseServiceType.ServiceDaemon,
        string reason = "",
        MuseResetCode code = MuseResetCode.Cancelled)
    {
        AssertAlive();
        try
        {
            var frame = new MuseServiceFrame(streamId, MuseFrameKind.Reset, Reset: new MuseReset(code, reason));
            return EncryptRequest(service, frame);
        }
        catch
        {
            _dead = true;
            throw;
        }
    }

    public MuseServiceFrame? DecryptFrame(ReadOnlySpan<byte> ciphertext)
    {
        AssertAlive();
        try
        {
            byte[] plainFrame = _recv.DecryptWithAd(ReadOnlySpan<byte>.Empty, ciphertext);
            byte[]? reassembled = _decoder.Decode(plainFrame);
            if (reassembled is null) return null;

            byte[] respPayload = NoiseProto.DecodeServiceResponse(reassembled);
            if (respPayload.Length == 0)
            {
                throw new NoiseProtocolException("empty ServiceResponse payload");
            }
            MuseServiceFrame frame = NoiseProto.DecodeServiceFrame(respPayload);
            if (frame.Kind == MuseFrameKind.Request)
            {
                throw new NoiseProtocolException("unexpected request frame from server");
            }
            return frame;
        }
        catch
        {
            _dead = true;
            throw;
        }
    }

    private (long StreamId, List<byte[]> Frames) SendApplicationRequest(
        string method,
        string path,
        byte[] body,
        MuseServiceType service,
        IReadOnlyList<MuseHeader>? headers,
        bool endBody)
    {
        AssertAlive();
        try
        {
            long streamId = _nextStreamId++;
            var req = new MuseApplicationRequest(method, path, headers ?? Array.Empty<MuseHeader>(), body, endBody);
            var frame = new MuseServiceFrame(streamId, MuseFrameKind.Request, Request: req);
            return (streamId, EncryptRequest(service, frame));
        }
        catch
        {
            _dead = true;
            throw;
        }
    }

    private List<byte[]> EncryptRequest(MuseServiceType service, MuseServiceFrame frame)
    {
        byte[] frameBytes = NoiseProto.EncodeServiceFrame(frame);
        byte[] reqBytes = NoiseProto.EncodeServiceRequest(service, frameBytes);
        List<byte[]> protoFrames = NoiseProto.EncodeNoiseFrames(reqBytes);
        var encrypted = new List<byte[]>(protoFrames.Count);
        foreach (byte[] pf in protoFrames)
        {
            encrypted.Add(_send.EncryptWithAd(ReadOnlySpan<byte>.Empty, pf));
        }
        return encrypted;
    }

    private void AssertAlive()
    {
        if (_dead) throw new NoiseProtocolException("NoiseTransport: dead after prior failure");
    }

    public void Dispose()
    {
        _send.Dispose();
        _recv.Dispose();
    }
}
