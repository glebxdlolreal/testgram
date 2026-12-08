using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Core;
using MyTelegram.EventBus;
using StackExchange.Redis;

namespace MyTelegram.MyPortal.Services;

public sealed record PortalSession(
    string Token,
    long UserId,
    string PhoneDigits,
    string FirstName,
    string LastName,
    string CsrfHash,
    long CreatedAt)
{
    public string RawPhone => "+" + PhoneDigits;

    public string Initials
    {
        get
        {
            var a = FirstName.Trim().FirstOrDefault();
            var b = LastName.Trim().FirstOrDefault();
            if (a != default && b != default)
            {
                return $"{char.ToUpperInvariant(a)}{char.ToUpperInvariant(b)}";
            }

            if (a != default)
            {
                return char.ToUpperInvariant(a).ToString();
            }

            return PhoneDigits.Length >= 2 ? PhoneDigits[^2..] : "TG";
        }
    }
}

public sealed record SendCodeResult(bool Ok, string? RandomHash, int StatusCode, string? ErrorText);
public sealed record VerifyCodeResult(bool Ok, PortalSession? Session, int StatusCode, string? ErrorText, string? ErrorField);

public interface IPortalAuthService
{
    Task<SendCodeResult> SendLoginCodeAsync(string? phone, string clientIp, string preferredLang, CancellationToken cancellationToken = default);
    Task<VerifyCodeResult> VerifyLoginCodeAsync(string? phone, string? randomHash, string? code, CancellationToken cancellationToken = default);
    Task<PortalSession?> GetSessionAsync(string? token, CancellationToken cancellationToken = default);
    Task RevokeSessionAsync(string? token, CancellationToken cancellationToken = default);
}

public sealed class PortalAuthService(
    IMongoDatabase database,
    IConnectionMultiplexer redis,
    IEventBus eventBus,
    IPortalCommandWaiter commandWaiter,
    IOptionsMonitor<PortalOptions> options,
    ILogger<PortalAuthService> logger) : IPortalAuthService
{
    private const string UsersCollection = "eventflow-userreadmodel";
    private const string AuthChallengePrefix = "myportal:auth:";
    private const string SessionPrefix = "myportal:session:";
    private const string RateLimitPhonePrefix = "myportal:rl:send:phone:";
    private const string RateLimitIpPrefix = "myportal:rl:send:ip:";

    public async Task<SendCodeResult> SendLoginCodeAsync(
        string? phone,
        string clientIp,
        string preferredLang,
        CancellationToken cancellationToken = default)
    {
        var digits = NormalizePhoneDigits(phone);
        if (digits.Length is < 5 or > 15)
        {
            return new SendCodeResult(false, null, StatusCodes.Status400BadRequest, "Invalid phone number.");
        }

        var cfg = options.CurrentValue;
        var db = redis.GetDatabase();

        if (!await CheckRateLimitAsync(db, RateLimitPhonePrefix + digits, cfg.SendCodeRateLimitPer15Min, TimeSpan.FromMinutes(15)) ||
            !await CheckRateLimitAsync(db, RateLimitIpPrefix + (clientIp ?? "unknown"), cfg.SendCodeRateLimitPer15Min * 3, TimeSpan.FromMinutes(15)))
        {
            return new SendCodeResult(false, null, StatusCodes.Status429TooManyRequests, "Too many tries. Please try again later.");
        }

        var userDoc = await FindActiveUserByPhoneAsync(digits, cancellationToken);
        if (userDoc == null)
        {
            return new SendCodeResult(
                false,
                null,
                StatusCodes.Status400BadRequest,
                $"Sorry, this phone number is not registered in {cfg.BrandName}.");
        }

        var userId = userDoc["UserId"].ToInt64();
        var firstName = userDoc.GetValue("FirstName", string.Empty).IsString ? userDoc["FirstName"].AsString : string.Empty;
        var lastName = userDoc.GetValue("LastName", string.Empty).IsString ? userDoc["LastName"].AsString : string.Empty;

        var randomHash = Convert.ToHexString(RandomNumberGenerator.GetBytes(9)).ToLowerInvariant();
        var code = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(8)); // 11 chars, e.g. ac_0RVYaTp0
        var challenge = new AuthChallengeRecord(
            userId,
            digits,
            firstName,
            lastName,
            ComputeSha256Hex(code),
            0);

        var challengeKey = AuthChallengePrefix + randomHash;
        var ttl = TimeSpan.FromSeconds(Math.Max(60, cfg.CodeTtlSeconds));
        await db.StringSetAsync(challengeKey, JsonSerializer.Serialize(challenge), ttl);

        var correlationId = Guid.NewGuid();
        var ev = new WebPortalLoginCodeRequestedEvent(
            correlationId,
            userId,
            code,
            cfg.PublicDomain,
            cfg.BrandName,
            string.IsNullOrWhiteSpace(preferredLang) ? "en" : preferredLang);

        var deliveryResult = await commandWaiter.WaitForResultAsync(
            correlationId,
            () => eventBus.PublishAsync(ev),
            cancellationToken);

        if (!string.Equals(deliveryResult, "ok", StringComparison.Ordinal))
        {
            await db.KeyDeleteAsync(challengeKey);
            logger.LogWarning("Web portal code delivery failed for user {UserId}: {Result}", userId, deliveryResult ?? "timeout");

            if (string.Equals(deliveryResult, "error:ACCOUNT_UNAVAILABLE", StringComparison.Ordinal))
            {
                return new SendCodeResult(
                    false,
                    null,
                    StatusCodes.Status400BadRequest,
                    $"Sorry, this phone number is not registered in {cfg.BrandName}.");
            }

            return new SendCodeResult(
                false,
                null,
                StatusCodes.Status503ServiceUnavailable,
                "Unable to send the confirmation code right now. Please try again.");
        }

        return new SendCodeResult(true, randomHash, StatusCodes.Status200OK, null);
    }

    public async Task<VerifyCodeResult> VerifyLoginCodeAsync(
        string? phone,
        string? randomHash,
        string? code,
        CancellationToken cancellationToken = default)
    {
        var digits = NormalizePhoneDigits(phone);
        var trimmedHash = (randomHash ?? string.Empty).Trim();
        var trimmedCode = (code ?? string.Empty).Trim();

        if (string.IsNullOrEmpty(trimmedCode))
        {
            return new VerifyCodeResult(false, null, StatusCodes.Status400BadRequest, "Invalid confirmation code.", "password");
        }

        if (string.IsNullOrEmpty(trimmedHash) || trimmedHash.Length > 64)
        {
            return new VerifyCodeResult(false, null, StatusCodes.Status400BadRequest, "Confirmation code expired. Please request a new one.", null);
        }

        var db = redis.GetDatabase();
        var challengeKey = AuthChallengePrefix + trimmedHash;
        var raw = await db.StringGetAsync(challengeKey);
        if (!raw.HasValue)
        {
            return new VerifyCodeResult(false, null, StatusCodes.Status400BadRequest, "Confirmation code expired. Please request a new one.", null);
        }

        var challenge = JsonSerializer.Deserialize<AuthChallengeRecord>(raw.ToString());
        if (challenge == null || !string.Equals(challenge.PhoneDigits, digits, StringComparison.Ordinal))
        {
            return new VerifyCodeResult(false, null, StatusCodes.Status400BadRequest, "Invalid confirmation code.", "password");
        }

        var cfg = options.CurrentValue;
        var expectedHash = Encoding.UTF8.GetBytes(challenge.CodeSha256Hex);
        var actualHash = Encoding.UTF8.GetBytes(ComputeSha256Hex(trimmedCode));
        var isMatch = expectedHash.Length == actualHash.Length &&
                      CryptographicOperations.FixedTimeEquals(expectedHash, actualHash);

        if (!isMatch)
        {
            var nextAttempts = challenge.Attempts + 1;
            if (nextAttempts >= Math.Max(1, cfg.MaxCodeVerifyAttempts))
            {
                await db.KeyDeleteAsync(challengeKey);
                return new VerifyCodeResult(false, null, StatusCodes.Status400BadRequest, "Too many failed attempts. Please request a new code.", null);
            }

            var remaining = await db.KeyTimeToLiveAsync(challengeKey) ?? TimeSpan.FromMinutes(5);
            await db.StringSetAsync(
                challengeKey,
                JsonSerializer.Serialize(challenge with { Attempts = nextAttempts }),
                remaining);

            return new VerifyCodeResult(false, null, StatusCodes.Status400BadRequest, "Invalid confirmation code.", "password");
        }

        await db.KeyDeleteAsync(challengeKey);

        // Re-verify account is still active before issuing session.
        var activeUser = await FindActiveUserByIdAsync(challenge.UserId, cancellationToken);
        if (activeUser == null)
        {
            return new VerifyCodeResult(false, null, StatusCodes.Status400BadRequest, "Account is no longer available.", null);
        }

        var firstName = activeUser.GetValue("FirstName", string.Empty).IsString ? activeUser["FirstName"].AsString : challenge.FirstName;
        var lastName = activeUser.GetValue("LastName", string.Empty).IsString ? activeUser["LastName"].AsString : challenge.LastName;
        var currentPhone = activeUser.GetValue("PhoneNumber", challenge.PhoneDigits).IsString
            ? NormalizePhoneDigits(activeUser["PhoneNumber"].AsString)
            : challenge.PhoneDigits;

        var sessionToken = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var csrfHash = Convert.ToHexString(RandomNumberGenerator.GetBytes(9)).ToLowerInvariant();
        var session = new PortalSession(
            sessionToken,
            challenge.UserId,
            string.IsNullOrEmpty(currentPhone) ? challenge.PhoneDigits : currentPhone,
            firstName,
            lastName,
            csrfHash,
            DateTimeOffset.UtcNow.ToUnixTimeSeconds());

        await db.StringSetAsync(
            SessionPrefix + sessionToken,
            JsonSerializer.Serialize(session),
            TimeSpan.FromDays(Math.Max(1, cfg.SessionTtlDays)));

        return new VerifyCodeResult(true, session, StatusCodes.Status200OK, null, null);
    }

    public async Task<PortalSession?> GetSessionAsync(string? token, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > 128)
        {
            return null;
        }

        var db = redis.GetDatabase();
        var raw = await db.StringGetAsync(SessionPrefix + token.Trim());
        if (!raw.HasValue)
        {
            return null;
        }

        var session = JsonSerializer.Deserialize<PortalSession>(raw.ToString());
        if (session == null)
        {
            return null;
        }

        var userDoc = await FindActiveUserByIdAsync(session.UserId, cancellationToken);
        if (userDoc == null)
        {
            await db.KeyDeleteAsync(SessionPrefix + token.Trim());
            return null;
        }

        var livePhone = userDoc.GetValue("PhoneNumber", string.Empty).IsString
            ? NormalizePhoneDigits(userDoc["PhoneNumber"].AsString)
            : session.PhoneDigits;
        var liveFirst = userDoc.GetValue("FirstName", string.Empty).IsString ? userDoc["FirstName"].AsString : session.FirstName;
        var liveLast = userDoc.GetValue("LastName", string.Empty).IsString ? userDoc["LastName"].AsString : session.LastName;

        return session with
        {
            PhoneDigits = string.IsNullOrEmpty(livePhone) ? session.PhoneDigits : livePhone,
            FirstName = liveFirst,
            LastName = liveLast
        };
    }

    public async Task RevokeSessionAsync(string? token, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return;
        }

        await redis.GetDatabase().KeyDeleteAsync(SessionPrefix + token.Trim());
    }

    public static string NormalizePhoneDigits(string? phone)
    {
        if (string.IsNullOrWhiteSpace(phone))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(phone.Length);
        foreach (var ch in phone)
        {
            if (char.IsAsciiDigit(ch))
            {
                sb.Append(ch);
            }
        }

        return sb.ToString();
    }

    private async Task<BsonDocument?> FindActiveUserByPhoneAsync(string digits, CancellationToken cancellationToken)
    {
        var filter = Builders<BsonDocument>.Filter.And(
            Builders<BsonDocument>.Filter.Eq("PhoneNumber", digits),
            Builders<BsonDocument>.Filter.Ne("IsDeleted", true),
            Builders<BsonDocument>.Filter.Ne("Bot", true));

        var doc = await database.GetCollection<BsonDocument>(UsersCollection)
            .Find(filter)
            .FirstOrDefaultAsync(cancellationToken);

        if (doc == null || !doc.TryGetValue("UserId", out var uidVal) || !uidVal.IsNumeric)
        {
            return null;
        }

        var uid = uidVal.ToInt64();
        if (IsSystemOrNotificationAccount(uid))
        {
            return null;
        }

        return doc;
    }

    private async Task<BsonDocument?> FindActiveUserByIdAsync(long userId, CancellationToken cancellationToken)
    {
        var filter = Builders<BsonDocument>.Filter.And(
            Builders<BsonDocument>.Filter.Eq("UserId", userId),
            Builders<BsonDocument>.Filter.Ne("IsDeleted", true),
            Builders<BsonDocument>.Filter.Ne("Bot", true));

        return await database.GetCollection<BsonDocument>(UsersCollection)
            .Find(filter)
            .FirstOrDefaultAsync(cancellationToken);
    }

    private static bool IsSystemOrNotificationAccount(long userId) =>
        userId is MyTelegramConsts.NotificationServiceUserId
            or 42777
            or 777000
            or 569999
            or 1087968824
            or 136817688
            or 1271266957;

    private static async Task<bool> CheckRateLimitAsync(IDatabase db, string key, int maxAttempts, TimeSpan window)
    {
        var count = await db.StringIncrementAsync(key);
        if (count == 1)
        {
            await db.KeyExpireAsync(key, window);
        }

        return count <= Math.Max(1, maxAttempts);
    }

    private static string ComputeSha256Hex(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private sealed record AuthChallengeRecord(
        long UserId,
        string PhoneDigits,
        string FirstName,
        string LastName,
        string CodeSha256Hex,
        int Attempts);
}
