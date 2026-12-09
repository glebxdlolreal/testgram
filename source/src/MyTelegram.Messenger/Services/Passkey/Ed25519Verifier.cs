using System.Numerics;
using System.Security.Cryptography;

namespace MyTelegram.Messenger.Services.Passkey;

/// <summary>
/// Pure-C# RFC 8032 Ed25519 signature verifier for WebAuthn COSE EdDSA (<c>alg = -8</c>, <c>crv = Ed25519</c>) passkeys.
/// </summary>
public static class Ed25519Verifier
{
    private static readonly BigInteger P = (BigInteger.One << 255) - 19;
    private static readonly BigInteger L = (BigInteger.One << 252) + BigInteger.Parse("27742317777372353535851937790883648493");
    private static readonly BigInteger D = Mod(-121665 * ModInverse(121666));
    private static readonly BigInteger SqrtM1 = BigInteger.ModPow(2, (P - 1) / 4, P);
    private static readonly BigInteger PMinus5Over8 = (P - 5) / 8;

    private static readonly ExtendedPoint BasePoint = CreateBasePoint();
    private static readonly ExtendedPoint IdentityPoint = new(BigInteger.Zero, BigInteger.One, BigInteger.One, BigInteger.Zero);

    public static bool Verify(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature)
    {
        if (publicKey.Length != 32 || signature.Length != 64)
        {
            return false;
        }

        if (!TryDecodePoint(publicKey, out var aPoint))
        {
            return false;
        }

        if (!TryDecodePoint(signature[..32], out var rPoint))
        {
            return false;
        }

        var s = new BigInteger(signature[32..64], isUnsigned: true, isBigEndian: false);
        if (s >= L)
        {
            return false;
        }

        // h = SHA-512(R_bytes || publicKey || message) mod L
        var hInput = new byte[32 + 32 + message.Length];
        signature[..32].CopyTo(hInput.AsSpan(0, 32));
        publicKey.CopyTo(hInput.AsSpan(32, 32));
        message.CopyTo(hInput.AsSpan(64));
        var digest = SHA512.HashData(hInput);
        var k = new BigInteger(digest, isUnsigned: true, isBigEndian: false) % L;

        // Verify [S]B == R + [k]A (equivalently [8][S]B == [8](R + [k]A) per RFC 8032 §5.1.7)
        var lhs = ScalarMultiply(BasePoint, s);
        var rhs = Add(rPoint, ScalarMultiply(aPoint, k));
        return PointsEqual(lhs, rhs);
    }

    private static ExtendedPoint CreateBasePoint()
    {
        var by = Mod(4 * ModInverse(5));
        // Positive (even) x coordinate for B
        var u = Mod(by * by - 1);
        var v = Mod(D * by * by + 1);
        var bx = RecoverX(u, v, signBit: 0)!.Value;
        return new ExtendedPoint(bx, by, BigInteger.One, Mod(bx * by));
    }

    private static bool TryDecodePoint(ReadOnlySpan<byte> encoded, out ExtendedPoint point)
    {
        point = IdentityPoint;
        if (encoded.Length != 32)
        {
            return false;
        }

        Span<byte> yBytes = stackalloc byte[32];
        encoded.CopyTo(yBytes);
        var signBit = (yBytes[31] >> 7) & 1;
        yBytes[31] &= 0x7F;

        var y = new BigInteger(yBytes, isUnsigned: true, isBigEndian: false);
        if (y >= P)
        {
            return false;
        }

        var y2 = Mod(y * y);
        var u = Mod(y2 - 1);
        var v = Mod(D * y2 + 1);
        var x = RecoverX(u, v, signBit);
        if (!x.HasValue)
        {
            return false;
        }

        point = new ExtendedPoint(x.Value, y, BigInteger.One, Mod(x.Value * y));
        return true;
    }

    private static BigInteger? RecoverX(BigInteger u, BigInteger v, int signBit)
    {
        var v2 = Mod(v * v);
        var v3 = Mod(v2 * v);
        var v7 = Mod(v3 * v3 * v);
        var x = Mod(u * v3 * BigInteger.ModPow(Mod(u * v7), PMinus5Over8, P));

        var vx2 = Mod(v * x * x);
        if (vx2 != u)
        {
            if (vx2 == Mod(-u))
            {
                x = Mod(x * SqrtM1);
            }
            else
            {
                return null;
            }
        }

        if (x.IsZero && signBit == 1)
        {
            return null;
        }

        if ((x.IsEven ? 0 : 1) != signBit)
        {
            x = P - x;
        }

        return x;
    }

    private static ExtendedPoint Add(ExtendedPoint p1, ExtendedPoint p2)
    {
        var a = Mod((p1.Y - p1.X) * (p2.Y - p2.X));
        var b = Mod((p1.Y + p1.X) * (p2.Y + p2.X));
        var c = Mod(2 * p1.T * p2.T * D);
        var d = Mod(2 * p1.Z * p2.Z);
        var e = Mod(b - a);
        var f = Mod(d - c);
        var g = Mod(d + c);
        var h = Mod(b + a);
        return new ExtendedPoint(
            Mod(e * f),
            Mod(g * h),
            Mod(f * g),
            Mod(e * h));
    }

    private static ExtendedPoint ScalarMultiply(ExtendedPoint point, BigInteger scalar)
    {
        var result = IdentityPoint;
        var current = point;
        var n = scalar;
        while (n > 0)
        {
            if (!n.IsEven)
            {
                result = Add(result, current);
            }

            current = Add(current, current);
            n >>= 1;
        }

        return result;
    }

    private static bool PointsEqual(ExtendedPoint p1, ExtendedPoint p2)
    {
        var xEq = Mod(p1.X * p2.Z - p2.X * p1.Z).IsZero;
        var yEq = Mod(p1.Y * p2.Z - p2.Y * p1.Z).IsZero;
        return xEq && yEq;
    }

    private static BigInteger Mod(BigInteger x)
    {
        var r = x % P;
        return r.Sign < 0 ? r + P : r;
    }

    private static BigInteger ModInverse(BigInteger x) =>
        BigInteger.ModPow(Mod(x), P - 2, P);

    private readonly record struct ExtendedPoint(BigInteger X, BigInteger Y, BigInteger Z, BigInteger T);
}
