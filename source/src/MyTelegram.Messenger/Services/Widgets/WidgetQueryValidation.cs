using System.Text;
using System.Text.Json;
using MyTelegram.Schema;

namespace MyTelegram.Messenger.Services.Widgets;

internal static class WidgetQueryValidation
{
    public static bool Validate(IWidgetQueryType queryType, long botId)
    {
        switch (queryType)
        {
            case TWidgetQueryTypeData data:
                return data.WithWallet;
            case TWidgetQueryTypeSignData sign:
                ValidateWallet(sign.Wallet);
                ValidateSignature(sign.SignData, sign.Wallet, botId);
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

    private static void ValidateSignature(IDataJSON? signData, IUserWallet wallet, long botId)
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
            if (root.ValueKind != JsonValueKind.Object ||
                !TryGetString(root, "signature", out signature) ||
                !TryGetString(root, "address", out address) ||
                !root.TryGetProperty("timestamp", out var timestamp) ||
                timestamp.ValueKind != JsonValueKind.Number || !timestamp.TryGetInt64(out var timestampValue) || timestampValue <= 0 ||
                !TryGetString(root, "domain", out domain) ||
                !root.TryGetProperty("payload", out _))
            {
                RpcErrors.RpcErrors400.DataInvalid.ThrowRpcError();
                return;
            }

            var signatureBytes = Convert.FromBase64String(signature!);
            if (signatureBytes.Length != 64 ||
                !string.Equals(address, wallet.Address, StringComparison.Ordinal) ||
                !string.Equals(domain, $"bot{botId}", StringComparison.Ordinal))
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
}
