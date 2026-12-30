using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MyTelegram.Messenger.Services.Bots;

/// <summary>
/// Builds and signs Telegram Mini App <c>tgWebAppData</c> fragments and
/// <c>getRequestedContact</c> payloads using the documented HMAC-SHA256(<c>"WebAppData"</c>, token)
/// scheme, and validates <c>theme_params</c> JSON payloads.
/// See https://corefork.telegram.org/bots/webapps#validating-data-received-via-the-mini-app
/// </summary>
public static class WebAppInitDataBuilder
{
    private static readonly byte[] WebAppDataKeyPrefix = Encoding.UTF8.GetBytes("WebAppData");

    /// <summary>
    /// Validates an optional <c>theme_params</c> <see cref="IDataJSON"/> argument. Throws
    /// <c>400 THEME_PARAMS_INVALID</c> when non-empty and not a JSON object.
    /// </summary>
    public static void ValidateThemeParamsOrThrow(IDataJSON? themeParams)
    {
        if (themeParams == null)
        {
            return;
        }

        var data = (themeParams as TDataJSON)?.Data;
        if (string.IsNullOrEmpty(data))
        {
            return;
        }

        try
        {
            using var doc = JsonDocument.Parse(data);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                RpcErrors.RpcErrors400.ThemeParamsInvalid.ThrowRpcError();
            }
        }
        catch (JsonException)
        {
            RpcErrors.RpcErrors400.ThemeParamsInvalid.ThrowRpcError();
        }
    }

    /// <summary>
    /// Builds the URL-encoded <c>initData</c> string signed with <paramref name="botToken"/>.
    /// When <paramref name="botToken"/> is missing/empty (e.g. legacy seeded bots without a
    /// BotFather token), fields are still emitted without a forged signature.
    /// </summary>
    public static string BuildInitData(
        IUserReadModel user,
        int authDate,
        string? botToken,
        long? queryId = null,
        string? chatType = null,
        string? chatInstance = null,
        string? startParam = null,
        bool? allowsWriteToPm = null,
        string? languageCode = null)
    {
        var fields = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["auth_date"] = authDate.ToString(CultureInfo.InvariantCulture),
            ["user"] = SerializeUserJson(user, allowsWriteToPm, languageCode)
        };

        if (queryId.HasValue && queryId.Value != 0)
        {
            fields["query_id"] = queryId.Value.ToString(CultureInfo.InvariantCulture);
        }

        if (!string.IsNullOrEmpty(chatType))
        {
            fields["chat_type"] = chatType;
        }

        if (!string.IsNullOrEmpty(chatInstance))
        {
            fields["chat_instance"] = chatInstance;
        }

        if (!string.IsNullOrEmpty(startParam))
        {
            fields["start_param"] = startParam;
        }

        return SignAndEncodeQueryString(fields, botToken);
    }

    /// <summary>
    /// Builds the signed query string returned by <c>bots.invokeWebViewCustomMethod</c> for
    /// <c>getRequestedContact</c> (<c>auth_date=...&amp;contact=...&amp;hash=...</c>).
    /// </summary>
    public static string BuildRequestedContactPayload(
        string phoneNumber,
        string firstName,
        string? lastName,
        long userId,
        int authDate,
        string? botToken)
    {
        var contactJson = SerializeContactJson(phoneNumber, firstName, lastName, userId);
        var fields = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["auth_date"] = authDate.ToString(CultureInfo.InvariantCulture),
            ["contact"] = contactJson
        };

        return SignAndEncodeQueryString(fields, botToken);
    }

    /// <summary>
    /// Computes the Telegram Mini App HMAC-SHA256 signature over sorted <c>key=value</c> lines.
    /// </summary>
    public static string ComputeHash(IReadOnlyDictionary<string, string> fields, string botToken)
    {
        var dataCheckString = string.Join("\n", fields
            .Where(p => p.Key != "hash")
            .OrderBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => $"{p.Key}={p.Value}"));

        var secretKey = HMACSHA256.HashData(WebAppDataKeyPrefix, Encoding.UTF8.GetBytes(botToken));
        return Convert.ToHexStringLower(HMACSHA256.HashData(secretKey, Encoding.UTF8.GetBytes(dataCheckString)));
    }

    /// <summary>
    /// Appends <c>tgWebAppData=&lt;escaped&gt;</c> into the URL fragment (<c>#...</c>) while
    /// preserving any existing query string and fragment parameters.
    /// </summary>
    public static string AppendInitDataFragment(string baseUrl, string initData)
    {
        if (string.IsNullOrEmpty(initData))
        {
            return baseUrl;
        }

        var encoded = Uri.EscapeDataString(initData);
        var hashIdx = baseUrl.IndexOf('#');
        if (hashIdx < 0)
        {
            return $"{baseUrl}#tgWebAppData={encoded}";
        }

        var prefix = baseUrl[..hashIdx];
        var existingFragment = baseUrl[(hashIdx + 1)..];
        if (string.IsNullOrEmpty(existingFragment))
        {
            return $"{prefix}#tgWebAppData={encoded}";
        }

        return $"{prefix}#{existingFragment}&tgWebAppData={encoded}";
    }

    /// <summary>
    /// Computes a deterministic, per-(bot, chat) signed 64-bit string identifier for
    /// <c>chat_instance</c> as exposed in <c>WebAppInitData</c>.
    /// </summary>
    public static string ComputeChatInstance(long botId, Peer peer, string? botToken)
    {
        var key = Encoding.UTF8.GetBytes(string.IsNullOrEmpty(botToken) ? $"chat-instance:{botId}" : botToken);
        var payload = Encoding.UTF8.GetBytes($"{botId}:{(int)peer.PeerType}:{peer.PeerId}");
        var digest = HMACSHA256.HashData(key, payload);
        var value = BitConverter.ToInt64(digest, 0);
        return value.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>Maps the peer context of a Mini App launch into Telegram's <c>chat_type</c>.</summary>
    public static string ResolveChatType(Peer peer, long selfUserId, long botId, IChannelReadModel? channel = null)
    {
        return peer.PeerType switch
        {
            PeerType.Self => "sender",
            PeerType.User when peer.PeerId == selfUserId => "sender",
            PeerType.User when peer.PeerId == botId => "sender",
            PeerType.User => "private",
            PeerType.Chat => "group",
            PeerType.Channel => channel?.Broadcast == true ? "channel" : "supergroup",
            _ => "sender"
        };
    }

    private static string SignAndEncodeQueryString(SortedDictionary<string, string> fields, string? botToken)
    {
        var pairs = new List<string>(fields.Count + 1);
        foreach (var kv in fields)
        {
            pairs.Add($"{kv.Key}={Uri.EscapeDataString(kv.Value)}");
        }

        if (!string.IsNullOrEmpty(botToken))
        {
            var hash = ComputeHash(fields, botToken);
            pairs.Add($"hash={hash}");
        }

        return string.Join("&", pairs);
    }

    private static string SerializeUserJson(IUserReadModel user, bool? allowsWriteToPm, string? languageCode)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteNumber("id", user.UserId);
            writer.WriteString("first_name", user.FirstName ?? string.Empty);
            writer.WriteString("last_name", user.LastName ?? string.Empty);
            if (!string.IsNullOrEmpty(user.UserName))
            {
                writer.WriteString("username", user.UserName);
            }

            if (!string.IsNullOrEmpty(languageCode))
            {
                writer.WriteString("language_code", languageCode);
            }

            if (user.Premium)
            {
                writer.WriteBoolean("is_premium", true);
            }

            if (allowsWriteToPm.HasValue)
            {
                writer.WriteBoolean("allows_write_to_pm", allowsWriteToPm.Value);
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static string SerializeContactJson(string phoneNumber, string firstName, string? lastName, long userId)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteNumber("user_id", userId);
            writer.WriteString("phone_number", phoneNumber ?? string.Empty);
            writer.WriteString("first_name", firstName ?? string.Empty);
            if (!string.IsNullOrEmpty(lastName))
            {
                writer.WriteString("last_name", lastName);
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }
}
