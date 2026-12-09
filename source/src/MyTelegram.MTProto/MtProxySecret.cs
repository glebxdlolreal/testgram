using System.Text;

namespace MyTelegram.MTProto;

/// <summary>
/// Parses MTProxy secrets configured on the gateway server:
/// <list type="bullet">
/// <item>16 raw bytes (32 hex chars): standard MTProxy obfuscated2 secret.</item>
/// <item>17 bytes starting with <c>0xdd</c>: random-padding MTProxy secret.</item>
/// <item>17+ bytes starting with <c>0xee</c>: FakeTLS secret (<c>0xee</c> + 16-byte key + UTF-8 domain).</item>
/// </list>
/// Mirrors TDLib <c>ProxySecret</c>.
/// </summary>
public sealed class MtProxySecret
{
    public byte[] RawSecret16 { get; }
    public bool IsFakeTls { get; }
    public bool UseRandomPadding { get; }
    public string Domain { get; }

    private MtProxySecret(byte[] rawSecret16, bool isFakeTls, bool useRandomPadding, string domain)
    {
        RawSecret16 = rawSecret16;
        IsFakeTls = isFakeTls;
        UseRandomPadding = useRandomPadding;
        Domain = domain;
    }

    public static bool TryParse(string? encoded, out MtProxySecret? secret)
    {
        secret = null;
        if (string.IsNullOrWhiteSpace(encoded))
        {
            return false;
        }

        var trimmed = encoded.Trim();
        if (!TryDecodeBytes(trimmed, out var raw) || raw.Length < 16)
        {
            return false;
        }

        if (raw.Length == 16)
        {
            secret = new MtProxySecret(raw, isFakeTls: false, useRandomPadding: false, domain: string.Empty);
            return true;
        }

        if (raw[0] == 0xdd && raw.Length == 17)
        {
            secret = new MtProxySecret(raw[1..17], isFakeTls: false, useRandomPadding: true, domain: string.Empty);
            return true;
        }

        if (raw[0] == 0xee && raw.Length >= 17)
        {
            var domain = raw.Length > 17 ? Encoding.UTF8.GetString(raw, 17, raw.Length - 17) : string.Empty;
            secret = new MtProxySecret(raw[1..17], isFakeTls: true, useRandomPadding: true, domain: domain);
            return true;
        }

        return false;
    }

    private static bool TryDecodeBytes(string s, out byte[] bytes)
    {
        bytes = [];
        if (s.Length % 2 == 0 && IsHex(s))
        {
            try
            {
                bytes = Convert.FromHexString(s);
                return true;
            }
            catch (FormatException)
            {
                return false;
            }
        }

        // Fallback: base64url encoded secret (Telegram t.me/proxy links allow base64url).
        try
        {
            var padded = s.Replace('-', '+').Replace('_', '/');
            padded = (padded.Length % 4) switch
            {
                2 => padded + "==",
                3 => padded + "=",
                _ => padded
            };
            bytes = Convert.FromBase64String(padded);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static bool IsHex(string s)
    {
        foreach (var c in s)
        {
            if (!Uri.IsHexDigit(c))
            {
                return false;
            }
        }

        return true;
    }
}
