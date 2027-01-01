using System.Text;
using System.Text.Json;
using MyTelegram.Schema;

namespace MyTelegram.Messenger.Services.Widgets;

internal static class WidgetQueryValidation
{
    private const long SignatureMaxAgeSeconds = 300;
    private const long SignatureFutureSkewSeconds = 60;

    public static bool Validate(IWidgetQueryType queryType, long botId, string? signDomainTemplate = null)
    {
        switch (queryType)
        {
            case TWidgetQueryTypeData data:
                return data.WithWallet;
            case TWidgetQueryTypeSignData sign:
                ValidateWallet(sign.Wallet);
                ValidateSignature(sign.SignData, sign.Wallet, botId, signDomainTemplate);
                return false;
            case TWidgetQueryTypeSentTransaction transaction:
                ValidateWallet(transaction.Wallet);
                ValidateString(transaction.MsgHash, 64);
                if (!IsMessageHash(transaction.MsgHash)) RpcErrors.RpcErrors400.DataInvalid.ThrowRpcError();
                return false;
            default:
                RpcErrors.RpcErrors400.DataInvalid.ThrowRpcError();
                return false;
        }
    }

    private static bool IsMessageHash(string hash)
    {
        if (hash.Length == 64) return hash.All(char.IsAsciiHexDigit);
        if (hash.Length is not (43 or 44) || hash.Any(char.IsWhiteSpace)) return false;
        Span<byte> bytes = stackalloc byte[32];
        var encoded = hash.Replace('-', '+').Replace('_', '/').PadRight(44, '=');
        return Convert.TryFromBase64String(encoded, bytes, out var length) && length == bytes.Length;
    }

    private static void ValidateWallet(IUserWallet? wallet)
    {
        if (wallet is not TUserWallet || !IsValidString(wallet.Address, 128) || wallet.Balance < 0 ||
            !wallet.PublicKey.HasValue || !wallet.StateInit.HasValue ||
            wallet.PublicKey is { Length: 0 } || wallet.StateInit is { Length: 0 })
        {
            RpcErrors.RpcErrors400.DataInvalid.ThrowRpcError();
        }
    }

    private static void ValidateSignature(IDataJSON? signData, IUserWallet wallet, long botId,
        string? signDomainTemplate)
    {
        var data = signData as TDataJSON;
        if (data == null || !IsValidString(data.Data, 32 * 1024))
        {
            RpcErrors.RpcErrors400.DataInvalid.ThrowRpcError();
            return;
        }

        try
        {
            using var document = JsonDocument.Parse(data.Data);
            var root = document.RootElement;
            string? signature = null;
            string? address = null;
            string? domain = null;
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (root.ValueKind != JsonValueKind.Object ||
                !TryGetString(root, "signature", out signature) ||
                !TryGetString(root, "address", out address) ||
                !root.TryGetProperty("timestamp", out var timestamp) ||
                timestamp.ValueKind != JsonValueKind.Number || !timestamp.TryGetInt64(out var timestampValue) ||
                timestampValue < now - SignatureMaxAgeSeconds || timestampValue > now + SignatureFutureSkewSeconds ||
                !TryGetString(root, "domain", out domain) ||
                root.TryGetProperty("payload", out var payload) &&
                (payload.ValueKind != JsonValueKind.String || !IsValidOptionalString(payload.GetString(), 32 * 1024)))
            {
                RpcErrors.RpcErrors400.DataInvalid.ThrowRpcError();
                return;
            }

            var signatureBytes = Convert.FromBase64String(signature!);
            var expectedDomain = (string.IsNullOrWhiteSpace(signDomainTemplate) ? "bot{botId}" : signDomainTemplate)
                .Replace("{botId}", botId.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
            if (signatureBytes.Length != 64 ||
                !string.Equals(address, wallet.Address, StringComparison.Ordinal) ||
                !string.Equals(domain, expectedDomain, StringComparison.OrdinalIgnoreCase))
            {
                RpcErrors.RpcErrors400.DataInvalid.ThrowRpcError();
            }
        }
        catch (JsonException)
        {
            RpcErrors.RpcErrors400.DataInvalid.ThrowRpcError();
        }
        catch (FormatException)
        {
            RpcErrors.RpcErrors400.DataInvalid.ThrowRpcError();
        }
    }

    private static bool TryGetString(JsonElement root, string name, out string? value)
    {
        value = null;
        return root.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String &&
               IsValidString(value = property.GetString(), 4096);
    }

    private static void ValidateString(string? value, int maxBytes)
    {
        if (!IsValidString(value, maxBytes))
            RpcErrors.RpcErrors400.DataInvalid.ThrowRpcError();
    }

    private static bool IsValidString(string? value, int maxBytes)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Contains('\0')) return false;
        try
        {
            return new UTF8Encoding(false, true).GetByteCount(value) <= maxBytes;
        }
        catch (EncoderFallbackException)
        {
            return false;
        }
    }

    private static bool IsValidOptionalString(string? value, int maxBytes)
    {
        if (value == null || value.Contains('\0')) return false;
        try
        {
            return new UTF8Encoding(false, true).GetByteCount(value) <= maxBytes;
        }
        catch (EncoderFallbackException)
        {
            return false;
        }
    }
}
