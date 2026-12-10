using System.Security.Cryptography;
using System.Text;

namespace MuseTablet.Protocol;

internal enum MuseServiceType
{
    ServiceDaemon = 0,
    ServiceSentinel = 1,
    ServiceVault = 2,
    ServiceAuthd = 3,
    ServiceGadget = 6,
}

internal enum MuseResetCode
{
    CodeUnspecified = 0,
    Cancelled = 1,
    Timeout = 2,
    ProtocolError = 3,
    RefusedStream = 4,
    InternalError = 5,
    ServiceUnavailable = 6,
}

internal sealed record MuseHeader(string Key, string Value);

internal sealed record MuseApplicationRequest(
    string Verb,
    string Path,
    IReadOnlyList<MuseHeader> Headers,
    byte[] Body,
    bool EndBody);

internal sealed record MuseApplicationResponse(
    int Status,
    IReadOnlyList<MuseHeader> Headers,
    byte[] Body,
    bool EndBody);

internal sealed record MuseBodyChunk(byte[] Data, bool EndBody);

internal sealed record MuseReset(MuseResetCode Code, string Reason);

internal enum MuseFrameKind { None, Request, Response, BodyChunk, Reset }

internal sealed record MuseServiceFrame(
    long StreamId,
    MuseFrameKind Kind,
    MuseApplicationRequest? Request = null,
    MuseApplicationResponse? Response = null,
    MuseBodyChunk? BodyChunk = null,
    MuseReset? Reset = null);

internal sealed record NoiseTransportFrame(long ChunkId, uint ChunkIndex, uint TotalChunks, byte[] Payload);

/// <summary>
/// Codec protobuf léger conforme octet-par-octet à musegadget/noise/_proto.py, framing.py et envelope.py.
/// </summary>
internal static class NoiseProto
{
    private const int WireVarint = 0;
    private const int WireFixed64 = 1;
    private const int WireDelimited = 2;
    private const int WireFixed32 = 5;

    public const int MaxChunkPayload = 65489;
    public const int MaxTotalChunks = 256;
    public const int MaxAssemblyBytes = 16 * 1024 * 1024;

    public static byte[] EncodeNoiseFrame(NoiseTransportFrame frame)
    {
        using var ms = new MemoryStream();
        if (frame.ChunkId != 0) WriteInt64Field(ms, 1, frame.ChunkId);
        if (frame.ChunkIndex != 0) WriteVarintField(ms, 2, frame.ChunkIndex);
        if (frame.TotalChunks != 0) WriteVarintField(ms, 3, frame.TotalChunks);
        if (frame.Payload.Length > 0) WriteDelimitedField(ms, 4, frame.Payload);
        return ms.ToArray();
    }

    public static List<byte[]> EncodeNoiseFrames(ReadOnlySpan<byte> data, long? chunkId = null)
    {
        long id = chunkId ?? RandomInt64();
        int total = Math.Max(1, (data.Length + MaxChunkPayload - 1) / MaxChunkPayload);
        if (total > MaxTotalChunks)
        {
            throw new NoiseProtocolException($"payload too large ({data.Length} bytes, {total} chunks)");
        }
        var frames = new List<byte[]>(total);
        if (data.Length == 0)
        {
            frames.Add(EncodeNoiseFrame(new NoiseTransportFrame(id, 0, 1, Array.Empty<byte>())));
            return frames;
        }
        for (int i = 0; i < total; i++)
        {
            int start = i * MaxChunkPayload;
            int len = Math.Min(MaxChunkPayload, data.Length - start);
            frames.Add(EncodeNoiseFrame(new NoiseTransportFrame(id, (uint)i, (uint)total, data.Slice(start, len).ToArray())));
        }
        return frames;
    }

    public static NoiseTransportFrame DecodeNoiseFrame(ReadOnlySpan<byte> data)
    {
        long chunkId = 0;
        uint chunkIndex = 0;
        uint totalChunks = 1;
        byte[] payload = Array.Empty<byte>();
        int off = 0;
        while (off < data.Length)
        {
            (int field, int wire, off) = ReadKey(data, off);
            switch (field)
            {
                case 1:
                    EnsureWire(wire, WireVarint);
                    (ulong v1, off) = ReadVarint(data, off);
                    chunkId = unchecked((long)v1);
                    break;
                case 2:
                    EnsureWire(wire, WireVarint);
                    (ulong v2, off) = ReadVarint(data, off);
                    chunkIndex = checked((uint)v2);
                    break;
                case 3:
                    EnsureWire(wire, WireVarint);
                    (ulong v3, off) = ReadVarint(data, off);
                    totalChunks = checked((uint)v3);
                    break;
                case 4:
                    EnsureWire(wire, WireDelimited);
                    (payload, off) = ReadDelimited(data, off);
                    break;
                default:
                    off = SkipField(data, off, wire);
                    break;
            }
        }
        return new NoiseTransportFrame(chunkId, chunkIndex, totalChunks, payload);
    }

    public static byte[] EncodeServiceRequest(MuseServiceType service, ReadOnlySpan<byte> payload)
    {
        using var ms = new MemoryStream();
        if (service != MuseServiceType.ServiceDaemon)
        {
            WriteVarintField(ms, 1, (ulong)service);
        }
        if (payload.Length > 0)
        {
            WriteDelimitedField(ms, 2, payload);
        }
        return ms.ToArray();
    }

    public static (MuseServiceType Service, byte[] Payload) DecodeServiceRequest(ReadOnlySpan<byte> data)
    {
        MuseServiceType service = MuseServiceType.ServiceDaemon;
        byte[] payload = Array.Empty<byte>();
        int off = 0;
        while (off < data.Length)
        {
            (int field, int wire, off) = ReadKey(data, off);
            if (field == 1)
            {
                EnsureWire(wire, WireVarint);
                (ulong v, off) = ReadVarint(data, off);
                service = (MuseServiceType)checked((int)v);
            }
            else if (field == 2)
            {
                EnsureWire(wire, WireDelimited);
                (payload, off) = ReadDelimited(data, off);
            }
            else
            {
                off = SkipField(data, off, wire);
            }
        }
        return (service, payload);
    }

    public static byte[] EncodeServiceResponse(ReadOnlySpan<byte> payload)
    {
        if (payload.Length == 0) return Array.Empty<byte>();
        using var ms = new MemoryStream();
        WriteDelimitedField(ms, 1, payload);
        return ms.ToArray();
    }

    public static byte[] DecodeServiceResponse(ReadOnlySpan<byte> data)
    {
        byte[] payload = Array.Empty<byte>();
        int off = 0;
        while (off < data.Length)
        {
            (int field, int wire, off) = ReadKey(data, off);
            if (field == 1)
            {
                EnsureWire(wire, WireDelimited);
                (payload, off) = ReadDelimited(data, off);
            }
            else
            {
                off = SkipField(data, off, wire);
            }
        }
        return payload;
    }

    public static byte[] EncodeServiceFrame(MuseServiceFrame frame)
    {
        using var ms = new MemoryStream();
        if (frame.StreamId != 0) WriteInt64Field(ms, 1, frame.StreamId);
        switch (frame.Kind)
        {
            case MuseFrameKind.Request when frame.Request is not null:
                WriteDelimitedField(ms, 2, EncodeApplicationRequest(frame.Request));
                break;
            case MuseFrameKind.Response when frame.Response is not null:
                WriteDelimitedField(ms, 3, EncodeApplicationResponse(frame.Response));
                break;
            case MuseFrameKind.BodyChunk when frame.BodyChunk is not null:
                WriteDelimitedField(ms, 4, EncodeBodyChunk(frame.BodyChunk));
                break;
            case MuseFrameKind.Reset when frame.Reset is not null:
                WriteDelimitedField(ms, 5, EncodeReset(frame.Reset));
                break;
        }
        return ms.ToArray();
    }

    public static MuseServiceFrame DecodeServiceFrame(ReadOnlySpan<byte> data)
    {
        long streamId = 0;
        MuseFrameKind kind = MuseFrameKind.None;
        MuseApplicationRequest? req = null;
        MuseApplicationResponse? resp = null;
        MuseBodyChunk? chunk = null;
        MuseReset? reset = null;
        int off = 0;
        while (off < data.Length)
        {
            (int field, int wire, off) = ReadKey(data, off);
            switch (field)
            {
                case 1:
                    EnsureWire(wire, WireVarint);
                    (ulong v, off) = ReadVarint(data, off);
                    streamId = unchecked((long)v);
                    break;
                case 2:
                    EnsureWire(wire, WireDelimited);
                    (byte[] rBytes, off) = ReadDelimited(data, off);
                    kind = MuseFrameKind.Request;
                    req = DecodeApplicationRequest(rBytes);
                    break;
                case 3:
                    EnsureWire(wire, WireDelimited);
                    (byte[] respBytes, off) = ReadDelimited(data, off);
                    kind = MuseFrameKind.Response;
                    resp = DecodeApplicationResponse(respBytes);
                    break;
                case 4:
                    EnsureWire(wire, WireDelimited);
                    (byte[] bcBytes, off) = ReadDelimited(data, off);
                    kind = MuseFrameKind.BodyChunk;
                    chunk = DecodeBodyChunk(bcBytes);
                    break;
                case 5:
                    EnsureWire(wire, WireDelimited);
                    (byte[] rstBytes, off) = ReadDelimited(data, off);
                    kind = MuseFrameKind.Reset;
                    reset = DecodeReset(rstBytes);
                    break;
                default:
                    off = SkipField(data, off, wire);
                    break;
            }
        }
        return new MuseServiceFrame(streamId, kind, req, resp, chunk, reset);
    }

    private static byte[] EncodeHeader(MuseHeader h)
    {
        using var ms = new MemoryStream();
        if (!string.IsNullOrEmpty(h.Key)) WriteStringField(ms, 1, h.Key);
        if (!string.IsNullOrEmpty(h.Value)) WriteStringField(ms, 2, h.Value);
        return ms.ToArray();
    }

    private static MuseHeader DecodeHeader(ReadOnlySpan<byte> data)
    {
        string key = "";
        string value = "";
        int off = 0;
        while (off < data.Length)
        {
            (int field, int wire, off) = ReadKey(data, off);
            if (field == 1) { EnsureWire(wire, WireDelimited); (byte[] b, off) = ReadDelimited(data, off); key = Encoding.UTF8.GetString(b); }
            else if (field == 2) { EnsureWire(wire, WireDelimited); (byte[] b, off) = ReadDelimited(data, off); value = Encoding.UTF8.GetString(b); }
            else off = SkipField(data, off, wire);
        }
        return new MuseHeader(key, value);
    }

    private static byte[] EncodeApplicationRequest(MuseApplicationRequest req)
    {
        using var ms = new MemoryStream();
        if (!string.IsNullOrEmpty(req.Verb)) WriteStringField(ms, 1, req.Verb);
        if (!string.IsNullOrEmpty(req.Path)) WriteStringField(ms, 2, req.Path);
        foreach (MuseHeader h in req.Headers) WriteDelimitedField(ms, 3, EncodeHeader(h));
        if (req.Body.Length > 0) WriteDelimitedField(ms, 4, req.Body);
        if (req.EndBody) WriteVarintField(ms, 5, 1);
        return ms.ToArray();
    }

    private static MuseApplicationRequest DecodeApplicationRequest(ReadOnlySpan<byte> data)
    {
        string verb = "", path = "";
        var headers = new List<MuseHeader>();
        byte[] body = Array.Empty<byte>();
        bool endBody = false;
        int off = 0;
        while (off < data.Length)
        {
            (int field, int wire, off) = ReadKey(data, off);
            switch (field)
            {
                case 1: EnsureWire(wire, WireDelimited); (byte[] b1, off) = ReadDelimited(data, off); verb = Encoding.UTF8.GetString(b1); break;
                case 2: EnsureWire(wire, WireDelimited); (byte[] b2, off) = ReadDelimited(data, off); path = Encoding.UTF8.GetString(b2); break;
                case 3: EnsureWire(wire, WireDelimited); (byte[] b3, off) = ReadDelimited(data, off); headers.Add(DecodeHeader(b3)); break;
                case 4: EnsureWire(wire, WireDelimited); (body, off) = ReadDelimited(data, off); break;
                case 5: EnsureWire(wire, WireVarint); (ulong v5, off) = ReadVarint(data, off); endBody = v5 != 0; break;
                default: off = SkipField(data, off, wire); break;
            }
        }
        return new MuseApplicationRequest(verb, path, headers, body, endBody);
    }

    private static byte[] EncodeApplicationResponse(MuseApplicationResponse resp)
    {
        using var ms = new MemoryStream();
        if (resp.Status != 0) WriteInt32Field(ms, 1, resp.Status);
        foreach (MuseHeader h in resp.Headers) WriteDelimitedField(ms, 2, EncodeHeader(h));
        if (resp.Body.Length > 0) WriteDelimitedField(ms, 3, resp.Body);
        if (resp.EndBody) WriteVarintField(ms, 4, 1);
        return ms.ToArray();
    }

    private static MuseApplicationResponse DecodeApplicationResponse(ReadOnlySpan<byte> data)
    {
        int status = 0;
        var headers = new List<MuseHeader>();
        byte[] body = Array.Empty<byte>();
        bool endBody = false;
        int off = 0;
        while (off < data.Length)
        {
            (int field, int wire, off) = ReadKey(data, off);
            switch (field)
            {
                case 1: EnsureWire(wire, WireVarint); (ulong v1, off) = ReadVarint(data, off); status = unchecked((int)v1); break;
                case 2: EnsureWire(wire, WireDelimited); (byte[] b2, off) = ReadDelimited(data, off); headers.Add(DecodeHeader(b2)); break;
                case 3: EnsureWire(wire, WireDelimited); (body, off) = ReadDelimited(data, off); break;
                case 4: EnsureWire(wire, WireVarint); (ulong v4, off) = ReadVarint(data, off); endBody = v4 != 0; break;
                default: off = SkipField(data, off, wire); break;
            }
        }
        return new MuseApplicationResponse(status, headers, body, endBody);
    }

    private static byte[] EncodeBodyChunk(MuseBodyChunk bc)
    {
        using var ms = new MemoryStream();
        if (bc.Data.Length > 0) WriteDelimitedField(ms, 1, bc.Data);
        if (bc.EndBody) WriteVarintField(ms, 2, 1);
        return ms.ToArray();
    }

    private static MuseBodyChunk DecodeBodyChunk(ReadOnlySpan<byte> data)
    {
        byte[] bytes = Array.Empty<byte>();
        bool endBody = false;
        int off = 0;
        while (off < data.Length)
        {
            (int field, int wire, off) = ReadKey(data, off);
            if (field == 1) { EnsureWire(wire, WireDelimited); (bytes, off) = ReadDelimited(data, off); }
            else if (field == 2) { EnsureWire(wire, WireVarint); (ulong v, off) = ReadVarint(data, off); endBody = v != 0; }
            else off = SkipField(data, off, wire);
        }
        return new MuseBodyChunk(bytes, endBody);
    }

    private static byte[] EncodeReset(MuseReset r)
    {
        using var ms = new MemoryStream();
        if (r.Code != MuseResetCode.CodeUnspecified) WriteInt32Field(ms, 1, (int)r.Code);
        if (!string.IsNullOrEmpty(r.Reason)) WriteStringField(ms, 2, r.Reason);
        return ms.ToArray();
    }

    private static MuseReset DecodeReset(ReadOnlySpan<byte> data)
    {
        MuseResetCode code = MuseResetCode.CodeUnspecified;
        string reason = "";
        int off = 0;
        while (off < data.Length)
        {
            (int field, int wire, off) = ReadKey(data, off);
            if (field == 1) { EnsureWire(wire, WireVarint); (ulong v, off) = ReadVarint(data, off); code = (MuseResetCode)unchecked((int)v); }
            else if (field == 2) { EnsureWire(wire, WireDelimited); (byte[] b, off) = ReadDelimited(data, off); reason = Encoding.UTF8.GetString(b); }
            else off = SkipField(data, off, wire);
        }
        return new MuseReset(code, reason);
    }

    private static void WriteVarint(Stream s, ulong value)
    {
        while (true)
        {
            byte b = (byte)(value & 0x7F);
            value >>= 7;
            if (value != 0) s.WriteByte((byte)(b | 0x80));
            else { s.WriteByte(b); return; }
        }
    }

    private static void WriteVarintField(Stream s, int field, ulong value)
    {
        WriteVarint(s, (ulong)((field << 3) | WireVarint));
        WriteVarint(s, value);
    }

    private static void WriteInt64Field(Stream s, int field, long value) =>
        WriteVarintField(s, field, unchecked((ulong)value));

    private static void WriteInt32Field(Stream s, int field, int value) =>
        WriteVarintField(s, field, unchecked((ulong)(long)value));

    private static void WriteDelimitedField(Stream s, int field, ReadOnlySpan<byte> payload)
    {
        WriteVarint(s, (ulong)((field << 3) | WireDelimited));
        WriteVarint(s, (ulong)payload.Length);
        s.Write(payload);
    }

    private static void WriteStringField(Stream s, int field, string value) =>
        WriteDelimitedField(s, field, Encoding.UTF8.GetBytes(value));

    private static (ulong Value, int NextOffset) ReadVarint(ReadOnlySpan<byte> data, int off)
    {
        ulong val = 0;
        int shift = 0;
        for (int i = 0; i < 10; i++)
        {
            if (off >= data.Length) throw new NoiseProtocolException("truncated varint");
            byte b = data[off++];
            if (i == 9 && (b & 0xFE) != 0) throw new NoiseProtocolException("malformed varint");
            val |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0) return (val, off);
            shift += 7;
        }
        throw new NoiseProtocolException("malformed varint");
    }

    private static (int Field, int WireType, int NextOffset) ReadKey(ReadOnlySpan<byte> data, int off)
    {
        (ulong key, off) = ReadVarint(data, off);
        int field = (int)(key >> 3);
        int wire = (int)(key & 0x07);
        if (field <= 0) throw new NoiseProtocolException("invalid field number");
        return (field, wire, off);
    }

    private static (byte[] Payload, int NextOffset) ReadDelimited(ReadOnlySpan<byte> data, int off)
    {
        (ulong lenU, off) = ReadVarint(data, off);
        int len = checked((int)lenU);
        if (len < 0 || off + len > data.Length) throw new NoiseProtocolException("truncated delimited field");
        return (data.Slice(off, len).ToArray(), off + len);
    }

    private static int SkipField(ReadOnlySpan<byte> data, int off, int wire) => wire switch
    {
        WireVarint => ReadVarint(data, off).NextOffset,
        WireFixed64 => off + 8 <= data.Length ? off + 8 : throw new NoiseProtocolException("truncated fixed64"),
        WireDelimited => ReadDelimited(data, off).NextOffset,
        WireFixed32 => off + 4 <= data.Length ? off + 4 : throw new NoiseProtocolException("truncated fixed32"),
        _ => throw new NoiseProtocolException("invalid wire type"),
    };

    private static void EnsureWire(int actual, int expected)
    {
        if (actual != expected) throw new NoiseProtocolException($"unexpected wire type {actual} != {expected}");
    }

    private static long RandomInt64()
    {
        Span<byte> b = stackalloc byte[8];
        RandomNumberGenerator.Fill(b);
        return BitConverter.ToInt64(b);
    }
}

/// <summary>Réassembleur de fragments NoiseTransportFrame (identique à NoiseFrameDecoder).</summary>
internal sealed class NoiseFrameDecoder
{
    private sealed class Assembly
    {
        public Dictionary<uint, byte[]> Chunks { get; } = new();
        public uint Total { get; init; }
        public int TotalBytes { get; set; }
        public DateTime CreatedAt { get; } = DateTime.UtcNow;
    }

    private const int MaxPending = 16;
    private readonly Dictionary<long, Assembly> _pending = new();
    private bool _poisoned;

    public byte[]? Decode(ReadOnlySpan<byte> frameBytes)
    {
        if (_poisoned) throw new NoiseProtocolException("NoiseFrameDecoder: poisoned");
        try
        {
            NoiseTransportFrame frame = NoiseProto.DecodeNoiseFrame(frameBytes);
            if (frame.TotalChunks < 1 || frame.TotalChunks > NoiseProto.MaxTotalChunks)
                throw new NoiseProtocolException($"invalid totalChunks {frame.TotalChunks}");
            if (frame.ChunkIndex >= frame.TotalChunks)
                throw new NoiseProtocolException($"chunkIndex {frame.ChunkIndex} out of range");
            if (frame.Payload.Length > NoiseProto.MaxChunkPayload)
                throw new NoiseProtocolException("payload too large");

            EvictExpired();
            if (!_pending.TryGetValue(frame.ChunkId, out Assembly? asm))
            {
                if (_pending.Count >= MaxPending) throw new NoiseProtocolException("too many pending assemblies");
                asm = new Assembly { Total = frame.TotalChunks };
                _pending[frame.ChunkId] = asm;
            }
            if (asm.Total != frame.TotalChunks) throw new NoiseProtocolException("inconsistent totalChunks");
            if (asm.Chunks.ContainsKey(frame.ChunkIndex)) throw new NoiseProtocolException("duplicate chunkIndex");

            asm.TotalBytes += frame.Payload.Length;
            if (asm.TotalBytes > NoiseProto.MaxAssemblyBytes) throw new NoiseProtocolException("assembly exceeded byte budget");

            asm.Chunks[frame.ChunkIndex] = frame.Payload;
            if (asm.Chunks.Count < asm.Total) return null;

            _pending.Remove(frame.ChunkId);
            if (asm.Total == 1) return asm.Chunks[0];

            byte[] merged = new byte[asm.TotalBytes];
            int pos = 0;
            for (uint i = 0; i < asm.Total; i++)
            {
                byte[] part = asm.Chunks[i];
                Buffer.BlockCopy(part, 0, merged, pos, part.Length);
                pos += part.Length;
            }
            return merged;
        }
        catch
        {
            _poisoned = true;
            throw;
        }
    }

    private void EvictExpired()
    {
        DateTime cutoff = DateTime.UtcNow.AddSeconds(-60);
        foreach (long id in _pending.Where(kv => kv.Value.CreatedAt < cutoff).Select(kv => kv.Key).ToList())
        {
            _pending.Remove(id);
        }
    }
}
