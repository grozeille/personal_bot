using System.Numerics;
using System.Security.Cryptography;

namespace MuseTablet.Protocol;

/// <summary>
/// Implémentation managée pure de X25519 (RFC 7748, Curve25519), 0 DLL native,
/// 100 % compatible win-x86, avec rejet des points d'ordre faible identique à muse-gadget-sdk.
/// </summary>
internal static class X25519
{
    public const int KeyLength = 32;

    // p = 2^255 - 19
    private static readonly BigInteger P = (BigInteger.One << 255) - 19;
    private static readonly BigInteger A24 = 121665;
    private static readonly byte[] BasePoint = BuildBasePoint();

    private static readonly byte[][] LowOrderPoints =
    {
        new byte[32],
        BuildByte1(1),
        new byte[]
        {
            0xE0, 0xEB, 0x7A, 0x7C, 0x3B, 0x41, 0xB8, 0xAE,
            0x16, 0x56, 0xE3, 0xFA, 0xF1, 0x9F, 0xC4, 0x6A,
            0xDA, 0x09, 0x8D, 0xEB, 0x9C, 0x32, 0xB1, 0xFD,
            0x86, 0x62, 0x05, 0x16, 0x5F, 0x49, 0xB8, 0x00,
        },
        new byte[]
        {
            0x5F, 0x9C, 0x95, 0xBC, 0xA3, 0x50, 0x8C, 0x24,
            0xB1, 0xD0, 0xB1, 0x55, 0x9C, 0x83, 0xEF, 0x5B,
            0x04, 0x44, 0x5C, 0xC4, 0x58, 0x1C, 0x8E, 0x86,
            0xD8, 0x22, 0x4E, 0xDD, 0xD0, 0x9F, 0x11, 0x57,
        },
        new byte[]
        {
            0xEC, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF,
            0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF,
            0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF,
            0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x7F,
        },
        new byte[]
        {
            0xED, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF,
            0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF,
            0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF,
            0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x7F,
        },
        new byte[]
        {
            0xEE, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF,
            0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF,
            0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF,
            0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x7F,
        },
    };

    private static byte[] BuildBasePoint()
    {
        byte[] bp = new byte[32];
        bp[0] = 9;
        return bp;
    }

    private static byte[] BuildByte1(byte b0)
    {
        byte[] arr = new byte[32];
        arr[0] = b0;
        return arr;
    }

    public static (byte[] PrivateKey, byte[] PublicKey) GenerateKeyPair()
    {
        byte[] priv = RandomNumberGenerator.GetBytes(KeyLength);
        byte[] pub = ScalarMultBase(priv);
        return (priv, pub);
    }

    public static byte[] ScalarMultBase(ReadOnlySpan<byte> scalar) =>
        ScalarMult(scalar, BasePoint);

    public static byte[] DiffieHellman(ReadOnlySpan<byte> privateKey, ReadOnlySpan<byte> peerPublicKey)
    {
        if (peerPublicKey.Length != KeyLength)
        {
            throw new NoiseProtocolException("x25519: invalid public key length");
        }
        foreach (byte[] low in LowOrderPoints)
        {
            if (CryptographicOperations.FixedTimeEquals(peerPublicKey, low))
            {
                throw new NoiseProtocolException("x25519: rejected low-order public key");
            }
        }
        byte[] shared = ScalarMult(privateKey, peerPublicKey);
        if (CryptographicOperations.FixedTimeEquals(shared, LowOrderPoints[0]))
        {
            throw new NoiseProtocolException("x25519: DH produced all-zeros output");
        }
        return shared;
    }

    /// <summary>RFC 7748 Section 5: Montgomery ladder X25519(k, u).</summary>
    public static byte[] ScalarMult(ReadOnlySpan<byte> scalarBytes, ReadOnlySpan<byte> uBytes)
    {
        if (scalarBytes.Length != KeyLength || uBytes.Length != KeyLength)
        {
            throw new ArgumentException("X25519 inputs must be 32 bytes.");
        }

        byte[] k = scalarBytes.ToArray();
        k[0] &= 248;
        k[31] &= 127;
        k[31] |= 64;

        byte[] u = uBytes.ToArray();
        u[31] &= 127; // Masque le bit 255 selon RFC 7748 §5.

        BigInteger x1 = new BigInteger(u, isUnsigned: true, isBigEndian: false) % P;
        BigInteger x2 = BigInteger.One;
        BigInteger z2 = BigInteger.Zero;
        BigInteger x3 = x1;
        BigInteger z3 = BigInteger.One;
        int swap = 0;

        for (int t = 254; t >= 0; t--)
        {
            int kt = (k[t >> 3] >> (t & 7)) & 1;
            swap ^= kt;
            if (swap != 0)
            {
                (x2, x3) = (x3, x2);
                (z2, z3) = (z3, z2);
            }
            swap = kt;

            BigInteger a = Mod(x2 + z2);
            BigInteger aa = Mod(a * a);
            BigInteger b = Mod(x2 - z2);
            BigInteger bb = Mod(b * b);
            BigInteger e = Mod(aa - bb);
            BigInteger c = Mod(x3 + z3);
            BigInteger d = Mod(x3 - z3);
            BigInteger da = Mod(d * a);
            BigInteger cb = Mod(c * b);

            BigInteger x3Next = Mod(da + cb);
            x3 = Mod(x3Next * x3Next);
            BigInteger z3Diff = Mod(da - cb);
            z3 = Mod(x1 * Mod(z3Diff * z3Diff));
            x2 = Mod(aa * bb);
            z2 = Mod(e * Mod(aa + A24 * e));
        }

        if (swap != 0)
        {
            (x2, x3) = (x3, x2);
            (z2, z3) = (z3, z2);
        }

        BigInteger result = Mod(x2 * BigInteger.ModPow(z2, P - 2, P));
        byte[] raw = result.ToByteArray(isUnsigned: true, isBigEndian: false);
        byte[] output = new byte[KeyLength];
        Buffer.BlockCopy(raw, 0, output, 0, Math.Min(raw.Length, KeyLength));
        return output;
    }

    private static BigInteger Mod(BigInteger v)
    {
        BigInteger r = v % P;
        return r.Sign < 0 ? r + P : r;
    }
}
