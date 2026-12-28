using IAuthorization = MyTelegram.Schema.Auth.IAuthorization;
using System.Buffers.Text;
using System.Security.Cryptography;
using JsonSerializer = System.Text.Json.JsonSerializer;
using MyTelegram.Messenger.Handlers.LatestLayer.Auth;
using MyTelegram.Messenger.Services.AccountDeletion;
using MyTelegram.Messenger.Services.ApiApps;
using MyTelegram.Messenger.Services.TwoFactor;
using StackExchange.Redis;

namespace MyTelegram.Messenger.Services.Auth;

internal sealed class FirebasePnvLogin(IFirebasePnvProvider provider, IApiAppService apps, IConnectionMultiplexer redis,
    IAuthKeyBindingGuard guard, IQueryProcessor queries, ITwoFactorService twoFactor, IEventBus events,
    IPhotoAppService photos, IUserConverterService users, ILayeredService<IAuthorizationConverter> converters,
    IRegistrationCooldown cooldown, IIdGenerator ids, ICommandBus commands, IRandomHelper random) : ITransientDependency
{
    private sealed record Intent(string Nonce, bool AllowSignup, long[] ExceptIds);
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);
    private static RedisKey Key(IRequestInput input) => $"auth:pnv:{input.PermAuthKeyId}";

    // Both stages share a TTL key. A replay of finish must not delete the pending sign-up.
    private static async Task<string?> ConsumeAsync(IDatabase db, IRequestInput input, bool intent)
    {
        const string take = """
            local value = redis.call('GET', KEYS[1])
            if not value or (string.sub(value, 1, 1) == '{') ~= (ARGV[1] == 'intent') then return nil end
            redis.call('DEL', KEYS[1])
            return value
            """;
        return (string?)await db.ScriptEvaluateAsync(take, [Key(input)], [intent ? "intent" : "signup"]);
    }

    public async Task<IFirebasePnvIntent> InitAsync(IRequestInput input, RequestInitFirebasePnvLogin obj)
    {
        await guard.EnsureLoginKeyAsync(input.PermAuthKeyId);
        await LoginAttemptLimit.CheckAsync(redis, input.PermAuthKeyId, "pnv", 10, 3600);
        var app = await apps.ValidateAuthAppAsync(obj.ApiId, obj.ApiHash);
        var nonce = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        var payload = await provider.GetPayloadAsync(nonce);
        var state = new Intent(nonce, app?.CanSignUp != false, obj.ExceptIds?.ToArray() ?? []);
        await redis.GetDatabase().StringSetAsync(Key(input), JsonSerializer.Serialize(state), Lifetime);
        return new TFirebasePnvIntent { Nonce = nonce, DigitalCredentialPayload = payload };
    }

    public async Task<IAuthorization> FinishAsync(IRequestInput input, RequestFinishFirebasePnvLogin obj)
    {
        await guard.EnsureLoginKeyAsync(input.PermAuthKeyId);
        var db = redis.GetDatabase();
        var value = await ConsumeAsync(db, input, intent: true);
        if (string.IsNullOrEmpty(value) || string.IsNullOrWhiteSpace(obj.GoogleToken)
            || obj.GoogleToken.Length > 65536) RpcErrors.RpcErrors400.CredentialInvalid.ThrowRpcError();
        var intent = JsonSerializer.Deserialize<Intent>(value!)!;
        var phone = await provider.VerifyAsync(intent.Nonce, obj.GoogleToken);
        var user = await queries.ProcessAsync(new GetUserByPhoneNumberQuery(phone));
        if (user == null || user.IsDeleted == true)
        {
            if (!intent.AllowSignup) RpcErrors.RpcErrors400.PhoneNumberAppSignupForbidden.ThrowRpcError();
            await guard.EnsureAlternativeLoginAsync(input.PermAuthKeyId, 0);
            if (!await db.StringSetAsync(Key(input), phone, Lifetime, keepTtl: false, when: When.NotExists))
                RpcErrors.RpcErrors500.AuthRestart.ThrowRpcError();
            return converters.GetConverter(input.Layer).CreateSignUpAuthorization();
        }
        if (user.Bot || user.UserId == MyTelegramConsts.NotificationServiceUserId || intent.ExceptIds.Contains(user.UserId))
            RpcErrors.RpcErrors400.PhoneNumberInvalid.ThrowRpcError();
        return await FinishPasskeyLoginHandler.CompleteLoginAsync(input, user, guard, twoFactor, events, photos, users, converters);
    }

    public async Task<IAuthorization> SignUpAsync(IRequestInput input, RequestFirebasePnvSignUp obj)
    {
        await guard.EnsureAlternativeLoginAsync(input.PermAuthKeyId, 0);
        var first = obj.FirstName.Trim();
        var last = obj.LastName.Trim();
        if (first.Length is 0 or > 64) RpcErrors.RpcErrors400.FirstnameInvalid.ThrowRpcError();
        if (last.Length > 64) RpcErrors.RpcErrors400.LastnameInvalid.ThrowRpcError();

        var db = redis.GetDatabase();
        var phone = await ConsumeAsync(db, input, intent: false) ?? "";
        if (phone.Length is < 5 or > 15 || !phone.All(char.IsAsciiDigit))
            RpcErrors.RpcErrors400.PhoneCodeExpired.ThrowRpcError();
        await cooldown.EnsureAvailableAsync(phone);
        if (await queries.ProcessAsync(new GetUserByPhoneNumberQuery(phone)) is { IsDeleted: not true } ||
            !await db.StringSetAsync($"auth:pnv:register:{phone}", 1, TimeSpan.FromMinutes(1), keepTtl: false, when: When.NotExists))
            RpcErrors.RpcErrors400.PhoneNumberOccupied.ThrowRpcError();

        var id = await ids.NextLongIdAsync(IdType.UserId);
        await commands.PublishAsync(new CreateUserCommand(UserId.Create(id), input.ToRequestInfo() with { UserId = 0 },
            id, random.NextInt64(), phone, first, last, noJoinedNotifications: obj.NoJoinedNotifications));
        // UserCreatedEvent binds the verified key and sends auth.authorization.
        return null!;
    }
}
