using System.Numerics;
using System.Security.Cryptography;

namespace ChatProto.Crypto;

/// <summary>
/// Ed25519 signatures (RFC 8032), implemented so the identity and authentication chain in
/// SPEC/11-identity.md can be exercised for real on a platform whose BCL ships ML-DSA but not
/// Ed25519.
///
/// NOT constant-time: scalars and field elements are BigInteger and the scalar multiplication
/// is a plain double-and-add. This is a protocol test tool, not a hardening target — do not use
/// it to protect real secrets.
/// </summary>
public static class Ed25519
{
    public const int SeedSize = 32;
    public const int PublicKeySize = 32;
    public const int SignatureSize = 64;

    private static readonly BigInteger P = (BigInteger.One << 255) - 19;
    private static readonly BigInteger L = (BigInteger.One << 252) + BigInteger.Parse("27742317777372353535851937790883648493");
    private static readonly BigInteger D;
    private static readonly BigInteger D2;
    private static readonly BigInteger SqrtM1;
    private static readonly Point BasePoint;

    /// <summary>Encoding of the standard base point; used to prove the derived constants are right.</summary>
    public static string BasePointEncoding => Convert.ToHexStringLower(Encode(BasePoint));

    static Ed25519()
    {
        D = Mod(-121665 * ModInverse(121666));
        D2 = Mod(2 * D);
        SqrtM1 = BigInteger.ModPow(2, (P - 1) / 4, P);

        // B has y = 4/5 and an even x (RFC 8032 §5.1).
        var by = Mod(4 * ModInverse(5));
        if (!TryRecoverX(by, sign: false, out var bx))
            throw new InvalidOperationException("failed to derive the Ed25519 base point");
        BasePoint = new Point(bx, by, BigInteger.One, Mod(bx * by));

        // The base point is universally known to encode as 5866...66; if this ever fails the
        // field constants above are wrong.
        if (BasePointEncoding != "5866666666666666666666666666666666666666666666666666666666666666")
            throw new InvalidOperationException("Ed25519 base point encoding mismatch");
    }

    // ------------------------------------------------------------------ public API

    public static byte[] GenerateSeed() => RandomNumberGenerator.GetBytes(SeedSize);

    /// <summary>The 32-byte "secret key" in RFC 8032 is a seed; this is an alias for readability.</summary>
    public static byte[] PrivateKeyFromSeed(byte[] seed)
    {
        if (seed.Length != SeedSize) throw new ArgumentException($"seed must be {SeedSize} bytes", nameof(seed));
        return seed;
    }

    public static byte[] PublicKeyFromSecret(byte[] secret)
    {
        var (scalar, _) = Expand(secret);
        return Encode(MultiplyBase(scalar));
    }

    public static byte[] Sign(byte[] secret, ReadOnlySpan<byte> message)
    {
        var (scalar, prefix) = Expand(secret);
        var publicKey = Encode(MultiplyBase(scalar));

        var r = ScalarFromHash(prefix, message.ToArray());
        var encodedR = Encode(MultiplyBase(r));

        var k = ScalarFromHash(encodedR, publicKey, message.ToArray());
        var s = ModL(r + k * scalar);

        var signature = new byte[SignatureSize];
        encodedR.CopyTo(signature, 0);
        ToLittleEndian(s, 32).CopyTo(signature, 32);
        return signature;
    }

    public static bool Verify(byte[] publicKey, ReadOnlySpan<byte> message, byte[] signature)
    {
        if (publicKey.Length != PublicKeySize || signature.Length != SignatureSize) return false;

        var encodedR = signature.AsSpan(0, 32).ToArray();
        if (!TryDecode(encodedR, out var rPoint)) return false;
        if (!TryDecode(publicKey, out var aPoint)) return false;

        var s = FromLittleEndian(signature.AsSpan(32, 32));
        if (s >= L) return false;

        var k = ScalarFromHash(encodedR, publicKey, message.ToArray());

        // Check [S]B == R + [k]A.  Using the encoded-R point (rather than re-encoding) matches
        // the RFC's verification equation.
        var left = MultiplyBase(s);
        var right = Add(rPoint, Multiply(aPoint, k));
        return Equal(left, right);
    }

    // ------------------------------------------------------------------ internals

    private readonly record struct Point(BigInteger X, BigInteger Y, BigInteger Z, BigInteger T)
    {
        public static Point Identity => new(BigInteger.Zero, BigInteger.One, BigInteger.One, BigInteger.Zero);
    }

    private static (BigInteger Scalar, byte[] Prefix) Expand(byte[] secret)
    {
        if (secret.Length != SeedSize) throw new ArgumentException($"secret must be {SeedSize} bytes", nameof(secret));

        var hash = SHA512.HashData(secret);
        var clamped = hash[..32];
        clamped[0] &= 248;
        clamped[31] &= 127;
        clamped[31] |= 64;
        return (FromLittleEndian(clamped), hash[32..]);
    }

    private static BigInteger ScalarFromHash(params byte[][] parts)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
        foreach (var part in parts) sha.AppendData(part);
        var hash = sha.GetHashAndReset();
        return ModL(FromLittleEndian(hash));
    }

    private static BigInteger ModL(BigInteger value)
    {
        var r = value % L;
        return r.Sign < 0 ? r + L : r;
    }

    private static Point Add(Point p, Point q)
    {
        var a = Mod((p.Y - p.X) * (q.Y - q.X));
        var b = Mod((p.Y + p.X) * (q.Y + q.X));
        var c = Mod(p.T * D2 * q.T);
        var d = Mod(p.Z * 2 * q.Z);
        var e = Mod(b - a);
        var f = Mod(d - c);
        var g = Mod(d + c);
        var h = Mod(b + a);
        return new Point(Mod(e * f), Mod(g * h), Mod(f * g), Mod(e * h));
    }

    private static Point Double(Point p)
    {
        var a = Mod(p.X * p.X);
        var b = Mod(p.Y * p.Y);
        var c = Mod(2 * p.Z * p.Z);
        var d = Mod(-a);
        var e = Mod((p.X + p.Y) * (p.X + p.Y) - a - b);
        var g = Mod(d + b);
        var f = Mod(g - c);
        var h = Mod(d - b);
        return new Point(Mod(e * f), Mod(g * h), Mod(f * g), Mod(e * h));
    }

    private static Point Multiply(Point p, BigInteger scalar)
    {
        var result = Point.Identity;
        var addend = p;
        var k = scalar;
        while (k > BigInteger.Zero)
        {
            if (!(k & BigInteger.One).IsZero) result = Add(result, addend);
            addend = Double(addend);
            k >>= 1;
        }
        return result;
    }

    private static Point MultiplyBase(BigInteger scalar) => Multiply(BasePoint, ModL(scalar));

    private static bool Equal(Point p, Point q)
    {
        // Compare in affine coordinates via a cross-multiplication to avoid field inversions.
        var pxy = Mod(p.X * q.Z);
        var qxy = Mod(q.X * p.Z);
        var pyy = Mod(p.Y * q.Z);
        var qyy = Mod(q.Y * p.Z);
        return pxy == qxy && pyy == qyy;
    }

    private static byte[] Encode(Point p)
    {
        var zInv = ModInverse(p.Z);
        var x = Mod(p.X * zInv);
        var y = Mod(p.Y * zInv);
        var bytes = ToLittleEndian(y, 32);
        if (!(x & BigInteger.One).IsZero) bytes[31] |= 0x80;
        return bytes;
    }

    private static bool TryDecode(ReadOnlySpan<byte> data, out Point point)
    {
        point = Point.Identity;
        if (data.Length != 32) return false;

        var bytes = data.ToArray();
        var sign = (bytes[31] & 0x80) != 0;
        bytes[31] &= 0x7F;

        var y = FromLittleEndian(bytes);
        if (y >= P) return false;
        if (!TryRecoverX(y, sign, out var x)) return false;

        point = new Point(x, y, BigInteger.One, Mod(x * y));
        return true;
    }

    private static bool TryRecoverX(BigInteger y, bool sign, out BigInteger x)
    {
        x = BigInteger.Zero;
        var y2 = Mod(y * y);
        var u = Mod(y2 - 1);
        var v = Mod(D * y2 + 1);
        if (v.IsZero) return false;

        // x = u * v^3 * (u * v^7)^((p-5)/8)
        var candidate = Mod(u * Mod(v * v * v) * BigInteger.ModPow(Mod(u * BigInteger.ModPow(v, 7, P)), (P - 5) / 8, P));

        if (!Mod(v * candidate * candidate - u).IsZero)
            candidate = Mod(candidate * SqrtM1);

        if (!Mod(v * candidate * candidate - u).IsZero) return false;

        if (candidate.IsZero && sign) return false;

        var isOdd = !(candidate & BigInteger.One).IsZero;
        x = isOdd == sign ? candidate : Mod(-candidate);
        return true;
    }

    private static BigInteger Mod(BigInteger value)
    {
        var r = value % P;
        return r.Sign < 0 ? r + P : r;
    }

    private static BigInteger ModInverse(BigInteger value)
    {
        var v = Mod(value);
        if (v.IsZero) throw new InvalidOperationException("field element 0 has no inverse");
        return BigInteger.ModPow(v, P - 2, P);
    }

    private static BigInteger FromLittleEndian(ReadOnlySpan<byte> bytes)
    {
        Span<byte> big = stackalloc byte[bytes.Length];
        for (var i = 0; i < bytes.Length; i++) big[i] = bytes[bytes.Length - 1 - i];
        return new BigInteger(big, isUnsigned: true, isBigEndian: true);
    }

    private static byte[] ToLittleEndian(BigInteger value, int size)
    {
        var raw = value.ToByteArray(isUnsigned: true, isBigEndian: false);
        var result = new byte[size];
        Array.Copy(raw, result, Math.Min(raw.Length, size));
        return result;
    }

    // ------------------------------------------------------------------ RFC 8032 vectors

    public sealed record Vector(string Id, string SecretKeyHex, string PublicKeyHex, string MessageHex, string SignatureHex);

    /// <summary>RFC 8032 §7.1 TEST 1–3.</summary>
    public static Vector[] Rfc8032Vectors() =>
    [
        new("TEST 1",
            "9d61b19deffd5a60ba844af492ec2cc44449c5697b326919703bac031cae7f60",
            "d75a980182b10ab7d54bfed3c964073a0ee172f3daa62325af021a68f707511a",
            "",
            "e5564300c360ac729086e2cc806e828a84877f1eb8e5d974d873e065224901555fb8821590a33bacc61e39701cf9b46bd25bf5f0595bbe24655141438e7a100b"),
        new("TEST 2",
            "4ccd089b28ff96da9db6c346ec114e0f5b8a319f35aba624da8cf6ed4fb8a6fb",
            "3d4017c3e843895a92b70aa74d1b7ebc9c982ccf2ec4968cc0cd55f12af4660c",
            "72",
            "92a009a9f0d4cab8720e820b5f642540a2b27b5416503f8fb3762223ebdb69da085ac1e43e15996e458f3613d0f11d8c387b2eaeb4302aeeb00d291612bb0c00"),
        new("TEST 3",
            "c5aa8df43f9f837bedb7442f31dcb7b166d38535076f094b85ce3a2e0b4458f7",
            "fc51cd8e6218a1a38da47ed00230f0580816ed13ba3303ac5deb911548908025",
            "af82",
            "6291d657deec24024827e69c3abe01a30ce548a284743a445e3680d7db5ac3ac18ff9b538d16f290ae67f760984dc6594a7c15e9716ed28dc027beceea1ec40a")
    ];
}
