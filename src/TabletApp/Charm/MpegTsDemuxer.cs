namespace TabletApp.Charm;

/// <summary>
/// Démultiplexeur MPEG-TS léger (paquets 188 octets) pour flux H.264 Annex-B sur UDP.
/// Découvre le PID vidéo H.264 (stream_type 0x1B) via PAT/PMT ou détection automatique de start codes,
/// réassemble les paquets PES et émet chaque unité d'accès (Access Unit) complète.
/// </summary>
internal sealed class MpegTsDemuxer
{
    public const int PacketSize = 188;
    private const byte SyncByte = 0x47;
    private const int PatPid = 0x0000;
    private const byte H264StreamType = 0x1B;

    private readonly byte[] _pesBuffer = new byte[1024 * 1024];
    private int _pesLength;
    private int _pmtPid = -1;
    private int _videoPid = -1;
    private int _lastVideoCc = -1;
    private bool _pesCorrupted;
    private bool _inPes;

    public int VideoPid => _videoPid;
    public long PacketsParsed { get; private set; }
    public long AccessUnitsEmitted { get; private set; }
    public long Discontinuities { get; private set; }

    /// <summary>Appelé lorsqu'une unité d'accès H.264 Annex-B complète est prête à être décodée.</summary>
    public event Action<ReadOnlyMemory<byte>>? AccessUnitReady;

    public void Reset()
    {
        _pesLength = 0;
        _pmtPid = -1;
        _videoPid = -1;
        _lastVideoCc = -1;
        _pesCorrupted = false;
        _inPes = false;
    }

    /// <summary>Ingère un datagramme UDP contenant N paquets MPEG-TS de 188 octets.</summary>
    public void Feed(ReadOnlySpan<byte> datagram)
    {
        int offset = 0;
        while (offset + PacketSize <= datagram.Length)
        {
            if (datagram[offset] != SyncByte)
            {
                int next = datagram.Slice(offset + 1).IndexOf(SyncByte);
                if (next < 0)
                {
                    return;
                }
                offset += 1 + next;
                continue;
            }

            ProcessTsPacket(datagram.Slice(offset, PacketSize));
            offset += PacketSize;
            PacketsParsed++;
        }
    }

    /// <summary>Force l'émission du paquet PES en cours (utile en fin de flux ou tests).</summary>
    public void Flush()
    {
        if (_inPes && _pesLength > 0)
        {
            EmitCurrentPes();
        }
        _inPes = false;
        _pesLength = 0;
    }

    private void ProcessTsPacket(ReadOnlySpan<byte> pkt)
    {
        bool payloadStart = (pkt[1] & 0x40) != 0;
        int pid = ((pkt[1] & 0x1F) << 8) | pkt[2];
        int afc = (pkt[3] >> 4) & 0x03;

        if (afc == 0 || afc == 2)
        {
            return;
        }

        int pos = 4;
        if (afc == 3)
        {
            int adaptationLen = pkt[4];
            pos = 5 + adaptationLen;
            if (pos >= PacketSize)
            {
                return;
            }
        }

        ReadOnlySpan<byte> payload = pkt.Slice(pos);
        if (pid == PatPid)
        {
            ParsePat(payload, payloadStart);
            return;
        }
        if (pid == _pmtPid && _pmtPid > 0)
        {
            ParsePmt(payload, payloadStart);
            return;
        }

        if (_videoPid < 0 && payloadStart && payload.Length >= 9
            && payload[0] == 0x00 && payload[1] == 0x00 && payload[2] == 0x01
            && payload[3] >= 0xE0 && payload[3] <= 0xEF)
        {
            _videoPid = pid;
        }

        if (pid != _videoPid)
        {
            return;
        }

        int cc = pkt[3] & 0x0F;
        if (_lastVideoCc >= 0)
        {
            int expected = (_lastVideoCc + 1) & 0x0F;
            if (cc != expected && cc != _lastVideoCc)
            {
                Discontinuities++;
                _pesCorrupted = true;
            }
        }
        _lastVideoCc = cc;

        if (payloadStart)
        {
            if (_inPes && _pesLength > 0 && !_pesCorrupted)
            {
                EmitCurrentPes();
            }
            _pesLength = 0;
            _pesCorrupted = false;
            _inPes = true;
        }

        if (!_inPes || _pesCorrupted)
        {
            return;
        }

        if (_pesLength + payload.Length > _pesBuffer.Length)
        {
            _pesLength = 0;
            _inPes = false;
            return;
        }

        payload.CopyTo(_pesBuffer.AsSpan(_pesLength));
        _pesLength += payload.Length;
    }

    private void ParsePat(ReadOnlySpan<byte> payload, bool payloadStart)
    {
        if (!payloadStart || payload.Length < 13)
        {
            return;
        }
        int pointer = payload[0];
        int idx = 1 + pointer;
        if (idx + 8 >= payload.Length || payload[idx] != 0x00)
        {
            return;
        }
        int sectionLen = ((payload[idx + 1] & 0x0F) << 8) | payload[idx + 2];
        int end = Math.Min(payload.Length - 4, idx + 3 + sectionLen - 4);
        int cursor = idx + 8;
        while (cursor + 4 <= end)
        {
            int progNum = (payload[cursor] << 8) | payload[cursor + 1];
            int pid = ((payload[cursor + 2] & 0x1F) << 8) | payload[cursor + 3];
            if (progNum != 0)
            {
                _pmtPid = pid;
                return;
            }
            cursor += 4;
        }
    }

    private void ParsePmt(ReadOnlySpan<byte> payload, bool payloadStart)
    {
        if (!payloadStart || payload.Length < 17)
        {
            return;
        }
        int pointer = payload[0];
        int idx = 1 + pointer;
        if (idx + 12 >= payload.Length || payload[idx] != 0x02)
        {
            return;
        }
        int sectionLen = ((payload[idx + 1] & 0x0F) << 8) | payload[idx + 2];
        int progInfoLen = ((payload[idx + 10] & 0x0F) << 8) | payload[idx + 11];
        int end = Math.Min(payload.Length - 4, idx + 3 + sectionLen - 4);
        int cursor = idx + 12 + progInfoLen;
        while (cursor + 5 <= end)
        {
            byte streamType = payload[cursor];
            int elemPid = ((payload[cursor + 1] & 0x1F) << 8) | payload[cursor + 2];
            int esInfoLen = ((payload[cursor + 3] & 0x0F) << 8) | payload[cursor + 4];
            if (streamType == H264StreamType)
            {
                _videoPid = elemPid;
                return;
            }
            cursor += 5 + esInfoLen;
        }
    }

    private void EmitCurrentPes()
    {
        if (_pesLength < 9)
        {
            return;
        }
        if (_pesBuffer[0] != 0x00 || _pesBuffer[1] != 0x00 || _pesBuffer[2] != 0x01)
        {
            return;
        }
        int headerDataLen = _pesBuffer[8];
        int esOffset = 9 + headerDataLen;
        if (esOffset >= _pesLength)
        {
            return;
        }

        AccessUnitsEmitted++;
        AccessUnitReady?.Invoke(new ReadOnlyMemory<byte>(_pesBuffer, esOffset, _pesLength - esOffset));
    }
}
