using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace MuseTablet.Protocol;

internal sealed class NoiseProtocolException : Exception
{
    public NoiseProtocolException(string message) : base(message) { }
    public NoiseProtocolException(string message, Exception inner) : base(message, inner) { }
}

/// <summary>
/// Implémentation exacte de Noise_XX_25519_AESGCM_SHA256 conforme à
/// facebookincubator/muse-gadget-sdk (linux/src/musegadget/noise/noise_xx.py).
/// </summary>
internal sealed class NoiseCipherState : IDisposable
{
    public const int AeadTagLen = 16;
    private const ulong MaxSafeNonce = (1UL << 53) - 1;

    private readonly object _lock = new();
    private AesGcm? _aesGcm;
    private bool _keyed;
    private ulong _nonce;
    private bool _poisoned;

    public bool HasKey => _keyed;

    public void InitializeKey(ReadOnlySpan<byte> key)
    {
        AssertAlive();
        if (key.Length != 32)
        {
            throw new NoiseProtocolException("CipherState: AES-GCM key must be 32 bytes");
        }
        _aesGcm?.Dispose();
        _aesGcm = new AesGcm(key, AeadTagLen);
        _keyed = true;
        _nonce = 0;
    }

    public byte[] EncryptWithAd(ReadOnlySpan<byte> ad, ReadOnlySpan<byte> plaintext)
    {
        lock (_lock)
        {
            AssertAlive();
            if (!_keyed)
            {
                return plaintext.ToArray();
            }
            ulong n = NextNonce();
            Span<byte> iv = stackalloc byte[12];
            BuildNonceIv(n, iv);

            byte[] output = new byte[plaintext.Length + AeadTagLen];
            try
            {
                _aesGcm!.Encrypt(
                    iv,
                    plaintext,
                    output.AsSpan(0, plaintext.Length),
                    output.AsSpan(plaintext.Length, AeadTagLen),
                    ad);
                return output;
            }
            catch (Exception ex)
            {
                _poisoned = true;
                throw new NoiseProtocolException("CipherState: encrypt failed", ex);
            }
        }
    }

    public byte[] DecryptWithAd(ReadOnlySpan<byte> ad, ReadOnlySpan<byte> ciphertext)
    {
        lock (_lock)
        {
            AssertAlive();
            if (!_keyed)
            {
                return ciphertext.ToArray();
            }
            if (ciphertext.Length < AeadTagLen)
            {
                _poisoned = true;
                throw new NoiseProtocolException("CipherState: ciphertext shorter than AEAD tag");
            }
            ulong n = NextNonce();
            Span<byte> iv = stackalloc byte[12];
            BuildNonceIv(n, iv);

            int plainLen = ciphertext.Length - AeadTagLen;
            byte[] plaintext = new byte[plainLen];
            try
            {
                _aesGcm!.Decrypt(
                    iv,
                    ciphertext.Slice(0, plainLen),
                    ciphertext.Slice(plainLen, AeadTagLen),
                    plaintext,
                    ad);
                return plaintext;
            }
            catch (CryptographicException ex)
            {
                _poisoned = true;
                throw new NoiseProtocolException("CipherState: decrypt failed", ex);
            }
            catch (Exception ex)
            {
                _poisoned = true;
                throw new NoiseProtocolException("CipherState: decrypt error", ex);
            }
        }
    }

    public static void BuildNonceIv(ulong nonce, Span<byte> dest12)
    {
        dest12.Clear();
        BinaryPrimitives.WriteUInt64BigEndian(dest12.Slice(4, 8), nonce);
    }

    private ulong NextNonce()
    {
        if (_nonce >= MaxSafeNonce)
        {
            _poisoned = true;
            throw new NoiseProtocolException("CipherState: nonce exhausted");
        }
        return _nonce++;
    }

    private void AssertAlive()
    {
        if (_poisoned)
        {
            throw new NoiseProtocolException("CipherState: poisoned after prior failure");
        }
    }

    public void Dispose()
    {
        _aesGcm?.Dispose();
        _aesGcm = null;
    }
}

internal sealed class NoiseSymmetricState
{
    private static readonly byte[] ProtocolName = Encoding.ASCII.GetBytes("Noise_XX_25519_AESGCM_SHA256");

    private byte[] _ck = new byte[32];
    private byte[] _h = new byte[32];
    private NoiseCipherState _cipher = new();

    public void Initialize()
    {
        byte[] padded = new byte[32];
        Buffer.BlockCopy(ProtocolName, 0, padded, 0, ProtocolName.Length);
        _h = padded;
        _ck = (byte[])padded.Clone();
        MixHash(ReadOnlySpan<byte>.Empty);
    }

    public void MixHash(ReadOnlySpan<byte> data)
    {
        byte[] combined = new byte[_h.Length + data.Length];
        Buffer.BlockCopy(_h, 0, combined, 0, _h.Length);
        data.CopyTo(combined.AsSpan(_h.Length));
        _h = SHA256.HashData(combined);
    }

    public void MixKey(ReadOnlySpan<byte> ikm)
    {
        (byte[] ck, byte[] tempK) = Hkdf2(_ck, ikm);
        _ck = ck;
        _cipher.Dispose();
        _cipher = new NoiseCipherState();
        _cipher.InitializeKey(tempK);
    }

    public byte[] EncryptAndHash(ReadOnlySpan<byte> plaintext)
    {
        byte[] ct = _cipher.EncryptWithAd(_h, plaintext);
        MixHash(ct);
        return ct;
    }

    public byte[] DecryptAndHash(ReadOnlySpan<byte> ciphertext)
    {
        byte[] pt = _cipher.DecryptWithAd(_h, ciphertext);
        MixHash(ciphertext);
        return pt;
    }

    public (NoiseCipherState C1, NoiseCipherState C2) Split()
    {
        (byte[] k1, byte[] k2) = Hkdf2(_ck, ReadOnlySpan<byte>.Empty);
        Array.Clear(_ck);
        Array.Clear(_h);
        _cipher.Dispose();
        var c1 = new NoiseCipherState();
        c1.InitializeKey(k1);
        var c2 = new NoiseCipherState();
        c2.InitializeKey(k2);
        return (c1, c2);
    }

    public byte[] HandshakeHash => (byte[])_h.Clone();

    private static (byte[] Out1, byte[] Out2) Hkdf2(ReadOnlySpan<byte> chainingKey, ReadOnlySpan<byte> ikm)
    {
        byte[] tempKey = HMACSHA256.HashData(chainingKey, ikm);
        byte[] out1 = HMACSHA256.HashData(tempKey, new byte[] { 0x01 });
        byte[] in2 = new byte[out1.Length + 1];
        Buffer.BlockCopy(out1, 0, in2, 0, out1.Length);
        in2[^1] = 0x02;
        byte[] out2 = HMACSHA256.HashData(tempKey, in2);
        return (out1, out2);
    }
}

internal enum NoisePhase
{
    Created,
    Initialized,
    Msg1Sent,
    Msg2Read,
    Msg3Sent,
    Split,
    Dead,
}

/// <summary>Initiateur Noise_XX_25519_AESGCM_SHA256 (côté client Muse Gadget).</summary>
internal sealed class NoiseXXInitiator
{
    private const int DhKeyLen = X25519.KeyLength;
    private const int TagLen = NoiseCipherState.AeadTagLen;
    private const int MinMsg2Len = DhKeyLen + (DhKeyLen + TagLen) + TagLen;

    private readonly NoiseSymmetricState _ss = new();
    private (byte[] Priv, byte[] Pub)? _e;
    private (byte[] Priv, byte[] Pub)? _s;
    private byte[]? _re;
    private byte[]? _rs;
    private NoisePhase _phase = NoisePhase.Created;

    public byte[]? RemoteStaticPublicKey => _rs is null ? null : (byte[])_rs.Clone();
    public byte[] HandshakeHash => _ss.HandshakeHash;

    public void Initialize()
    {
        RequirePhase(NoisePhase.Created, nameof(Initialize));
        _ss.Initialize();
        _phase = NoisePhase.Initialized;
    }

    public byte[] WriteMessage1()
    {
        RequirePhase(NoisePhase.Initialized, nameof(WriteMessage1));
        try
        {
            _e = X25519.GenerateKeyPair();
            _ss.MixHash(_e.Value.Pub);
            _ss.EncryptAndHash(ReadOnlySpan<byte>.Empty);
            _phase = NoisePhase.Msg1Sent;
            return (byte[])_e.Value.Pub.Clone();
        }
        catch
        {
            _phase = NoisePhase.Dead;
            throw;
        }
    }

    public byte[] ReadMessage2(ReadOnlySpan<byte> msg)
    {
        RequirePhase(NoisePhase.Msg1Sent, nameof(ReadMessage2));
        if (msg.Length < MinMsg2Len)
        {
            _phase = NoisePhase.Dead;
            throw new NoiseProtocolException($"NoiseXX: message 2 too short ({msg.Length} < {MinMsg2Len})");
        }
        try
        {
            int off = 0;
            _re = msg.Slice(off, DhKeyLen).ToArray();
            _ss.MixHash(_re);
            off += DhKeyLen;

            byte[] ee = X25519.DiffieHellman(_e!.Value.Priv, _re);
            _ss.MixKey(ee);

            _rs = _ss.DecryptAndHash(msg.Slice(off, DhKeyLen + TagLen));
            off += DhKeyLen + TagLen;

            byte[] es = X25519.DiffieHellman(_e.Value.Priv, _rs);
            _ss.MixKey(es);

            byte[] payload = _ss.DecryptAndHash(msg.Slice(off));
            _phase = NoisePhase.Msg2Read;
            return payload;
        }
        catch
        {
            _phase = NoisePhase.Dead;
            throw;
        }
    }

    public byte[] WriteMessage3()
    {
        RequirePhase(NoisePhase.Msg2Read, nameof(WriteMessage3));
        try
        {
            _s = X25519.GenerateKeyPair();
            byte[] encS = _ss.EncryptAndHash(_s.Value.Pub);

            byte[] se = X25519.DiffieHellman(_s.Value.Priv, _re!);
            _ss.MixKey(se);

            byte[] encPayload = _ss.EncryptAndHash(ReadOnlySpan<byte>.Empty);
            _phase = NoisePhase.Msg3Sent;

            byte[] outMsg = new byte[encS.Length + encPayload.Length];
            Buffer.BlockCopy(encS, 0, outMsg, 0, encS.Length);
            Buffer.BlockCopy(encPayload, 0, outMsg, encS.Length, encPayload.Length);
            return outMsg;
        }
        catch
        {
            _phase = NoisePhase.Dead;
            throw;
        }
    }

    public (NoiseCipherState Send, NoiseCipherState Recv) Split()
    {
        RequirePhase(NoisePhase.Msg3Sent, nameof(Split));
        _phase = NoisePhase.Split;
        var res = _ss.Split();
        _e = null;
        _s = null;
        _re = null;
        _rs = null;
        return res;
    }

    private void RequirePhase(NoisePhase expected, string method)
    {
        if (_phase == NoisePhase.Dead)
        {
            throw new NoiseProtocolException($"NoiseXX: {method} called on dead handshake");
        }
        if (_phase != expected)
        {
            throw new NoiseProtocolException($"NoiseXX: {method} called in wrong phase (expected {expected}, got {_phase})");
        }
    }
}

/// <summary>Répondeur Noise_XX_25519_AESGCM_SHA256 (pour les tests unitaires/loopback).</summary>
internal sealed class NoiseXXResponder
{
    private const int DhKeyLen = X25519.KeyLength;
    private const int TagLen = NoiseCipherState.AeadTagLen;
    private const int MinMsg3Len = DhKeyLen + TagLen + TagLen;

    private readonly NoiseSymmetricState _ss = new();
    private readonly byte[] _payload;
    private (byte[] Priv, byte[] Pub)? _e;
    private (byte[] Priv, byte[] Pub)? _s;
    private byte[]? _re;
    private NoisePhase _phase = NoisePhase.Created;

    public byte[] HandshakeHash => _ss.HandshakeHash;

    public NoiseXXResponder(byte[]? payload = null)
    {
        _payload = payload ?? Array.Empty<byte>();
    }

    public void Initialize()
    {
        _ss.Initialize();
        _phase = NoisePhase.Initialized;
    }

    public byte[] ReadMessage1AndWriteMessage2(ReadOnlySpan<byte> msg1)
    {
        if (_phase != NoisePhase.Initialized || msg1.Length < DhKeyLen)
        {
            _phase = NoisePhase.Dead;
            throw new NoiseProtocolException("NoiseXX responder: invalid msg1");
        }
        _re = msg1.Slice(0, DhKeyLen).ToArray();
        _ss.MixHash(_re);
        _ss.DecryptAndHash(msg1.Slice(DhKeyLen));

        _e = X25519.GenerateKeyPair();
        _ss.MixHash(_e.Value.Pub);

        byte[] ee = X25519.DiffieHellman(_e.Value.Priv, _re);
        _ss.MixKey(ee);

        _s = X25519.GenerateKeyPair();
        byte[] encS = _ss.EncryptAndHash(_s.Value.Pub);

        byte[] es = X25519.DiffieHellman(_s.Value.Priv, _re);
        _ss.MixKey(es);

        byte[] encPayload = _ss.EncryptAndHash(_payload);
        _phase = NoisePhase.Msg2Read;

        byte[] msg2 = new byte[_e.Value.Pub.Length + encS.Length + encPayload.Length];
        int off = 0;
        Buffer.BlockCopy(_e.Value.Pub, 0, msg2, off, _e.Value.Pub.Length); off += _e.Value.Pub.Length;
        Buffer.BlockCopy(encS, 0, msg2, off, encS.Length); off += encS.Length;
        Buffer.BlockCopy(encPayload, 0, msg2, off, encPayload.Length);
        return msg2;
    }

    public void ReadMessage3(ReadOnlySpan<byte> msg3)
    {
        if (_phase != NoisePhase.Msg2Read || msg3.Length < MinMsg3Len)
        {
            _phase = NoisePhase.Dead;
            throw new NoiseProtocolException("NoiseXX responder: invalid msg3");
        }
        byte[] rs = _ss.DecryptAndHash(msg3.Slice(0, DhKeyLen + TagLen));
        byte[] se = X25519.DiffieHellman(_e!.Value.Priv, rs);
        _ss.MixKey(se);
        _ss.DecryptAndHash(msg3.Slice(DhKeyLen + TagLen));
        _phase = NoisePhase.Msg3Sent;
    }

    public (NoiseCipherState Send, NoiseCipherState Recv) Split()
    {
        var (c1, c2) = _ss.Split();
        _phase = NoisePhase.Split;
        return (c2, c1);
    }
}
