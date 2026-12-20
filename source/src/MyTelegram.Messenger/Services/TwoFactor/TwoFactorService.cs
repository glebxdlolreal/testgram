using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.Caching;
using MyTelegram.Messenger.Services.Passport;

namespace MyTelegram.Messenger.Services.TwoFactor;

public interface ITwoFactorService
{
    Task<UserPasswordDocument?> GetPasswordAsync(long userId);
    Task<bool> HasPasswordAsync(long userId);
    string GenerateNumericCode();
    Task SetPasswordAsync(long userId, byte[] newAlgoSalt1, byte[] newAlgoSalt2, byte[] newPasswordHash, string? hint);
    Task RemovePasswordAsync(long userId);
    Task<(byte[] SrpB, long SrpId)> GenerateSrpParamsAsync(long userId);
    Task<bool> VerifySrpAsync(long userId, long srpId, byte[] a, byte[] m1);
    Task<long?> GetUserIdBySrpIdAsync(long srpId);
    Task SetRecoveryEmailAsync(long userId, string email, string code);
    Task<string?> GetUnconfirmedRecoveryEmailAsync(long userId);
    Task<RecoveryCodeCheckResult> ConfirmUnconfirmedEmailAsync(long userId, string code);
    Task<bool> ConfirmRecoveryEmailAsync(long userId, string code);
    Task CancelRecoveryEmailAsync(long userId);
    Task ClearRecoveryEmailAsync(long userId);
    Task<string?> GetRecoveryEmailAsync(long userId);
    Task<bool> SetPasswordRecoveryCodeAsync(UserPasswordDocument password, string code);
    Task<RecoveryCodeCheckResult> RecoverAsync(long userId, string code, RecoveryPassword? replacement);
    Task<bool> DeclinePasswordResetAsync(long userId);
    Task<bool> TryCompletePasswordResetAsync(long userId, DateTime requestedAt);
    Task<DateTime?> StartPasswordResetAsync(long userId, DateTime? passwordUpdatedAt);
    Task<DateTime?> GetPasswordResetStateAsync(long userId);
    Task ClearPasswordResetStateAsync(long userId);
    Task<bool> HasPendingRecoveryEmailCodeAsync(long userId);
    Task<RecoveryCodeCheckResult> CheckRecoveryCodeAsync(long userId, string code);
    string? GetRecoveryEmailPattern(string? email);

    /// <summary>
    /// Creates a CSPRNG 32-byte temporary payment password, stores its SHA-256 hash in <c>tmp_passwords</c>,
    /// and returns the raw bytes with its Unix expiration timestamp.
    /// </summary>
    Task<(byte[] TmpPassword, int ValidUntil)> CreateTmpPasswordAsync(long userId, int periodSeconds);

    /// <summary>
    /// Validates a temporary payment password against <c>tmp_passwords</c> for the given user.
    /// </summary>
    Task<bool> ValidateTmpPasswordAsync(long userId, ReadOnlyMemory<byte> tmpPassword);

    /// <summary>
    /// The stored <c>secureSecretSettings</c>, or null when the user has never set up Telegram Passport.
    /// See https://corefork.telegram.org/passport/encryption
    /// </summary>
    Task<SecureSecretSetting?> GetSecureSettingsAsync(long userId);

    Task SetSecureSettingsAsync(long userId, byte[] salt, byte[] secureSecret, long secureSecretId);

    Task ClearSecureSettingsAsync(long userId);
}

public sealed record RecoveryPassword(byte[] Salt1, byte[] Salt2, byte[] Hash, string? Hint,
    string? Email, string? ConfirmationCode);

public enum RecoveryCodeCheckResult
{
    Ok,
    CodeInvalid,
    ExpiredOrMissing
}

public class TwoFactorService(
    IMongoDatabase mongoDatabase,
    ICacheManager<SrpSessionCache> cacheManager,
    ICommandBus? commandBus = null,
    IUserAppService? userAppService = null,
    IEventBus? eventBus = null,
    IPassportValueStore? values = null,
    IPassportErrorStore? errors = null,
    IPassportVerificationStore? verifications = null)
    : ITwoFactorService, ISingletonDependency
{
    private const string CollectionName = "user-password";
    private const string TmpPasswordsCollectionName = "tmp_passwords";
    internal static readonly TimeSpan ResetDelay = TimeSpan.FromDays(7);

    /// <summary>Wrong recovery-code guesses tolerated before the pending code is discarded.</summary>
    private const int MaxRecoveryCodeFailedCount = 5;

    private static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(10);

    private int _tmpPasswordIndexEnsured;

    private IMongoCollection<UserPasswordDocument> Collection =>
        mongoDatabase.GetCollection<UserPasswordDocument>(CollectionName);

    private IMongoCollection<TmpPasswordDocument> TmpPasswordsCollection =>
        mongoDatabase.GetCollection<TmpPasswordDocument>(TmpPasswordsCollectionName);

    public async Task<UserPasswordDocument?> GetPasswordAsync(long userId) =>
        await Collection.Find(p => p.Id == userId).FirstOrDefaultAsync();

    public async Task<bool> HasPasswordAsync(long userId) =>
        await Collection.Find(p => p.Id == userId).AnyAsync();

    public string GenerateNumericCode() =>
        RandomNumberGenerator.GetInt32(100000, 1000000).ToString();

    public async Task SetPasswordAsync(long userId, byte[] salt1, byte[] salt2, byte[] passwordHash, string? hint)
    {
        var existing = await Collection.Find(p => p.Id == userId).FirstOrDefaultAsync();
        var doc = new UserPasswordDocument
        {
            Id = userId,
            Salt1 = salt1,
            Salt2 = salt2,
            PasswordHash = passwordHash,
            Hint = hint,
            // The verifier the client just sent was derived from the g/p advertised as new_algo by
            // account.getPassword, i.e. the current constants - carrying over the previously stored pair
            // would persist a verifier that can never verify against it.
            G = SrpConstants.G,
            P = SrpConstants.P2048,
            PasswordUpdatedAt = DateTime.UtcNow,
            RecoveryEmail = existing?.RecoveryEmail,
            UnconfirmedRecoveryEmail = existing?.UnconfirmedRecoveryEmail,
            UnconfirmedEmailCode = existing?.UnconfirmedEmailCode,
            UnconfirmedEmailCodeExpire = existing?.UnconfirmedEmailCodeExpire,
            UnconfirmedEmailCodeFailedCount = existing?.UnconfirmedEmailCodeFailedCount ?? 0,
            // A pending reset belongs only to the previous password.
            PasswordResetRetryAt = existing?.PasswordResetRetryAt,
            // A client changing the password re-encrypts the passport secret and sends the new
            // secureSecretSettings in the same account.updatePasswordSettings call, which lands after
            // this write. Carrying the old triple over keeps a client that only changed the hint (or
            // that has no passport data at all) from silently losing its Passport.
            SecureAlgoSalt = existing?.SecureAlgoSalt,
            SecureSecret = existing?.SecureSecret,
            SecureSecretId = existing?.SecureSecretId ?? 0
        };
        await Collection.ReplaceOneAsync(p => p.Id == userId, doc, new ReplaceOptions { IsUpsert = true });
        await TmpPasswordsCollection.DeleteManyAsync(p => p.UserId == userId);
        await SyncHasPasswordAsync(userId, hasPassword: true);
    }

    public async Task RemovePasswordAsync(long userId)
    {
        var deleteResult = await Collection.DeleteOneAsync(p => p.Id == userId);
        await TmpPasswordsCollection.DeleteManyAsync(p => p.UserId == userId);
        if (deleteResult.DeletedCount > 0)
        {
            await SyncHasPasswordAsync(userId, hasPassword: false);
        }
    }

    public async Task<(byte[] SrpB, long SrpId)> GenerateSrpParamsAsync(long userId)
    {
        var doc = await GetPasswordAsync(userId) ?? throw new InvalidOperationException("No password set");

        var p = new BigInteger(doc.P, isUnsigned: true, isBigEndian: true);
        var g = new BigInteger(doc.G);
        var v = new BigInteger(doc.PasswordHash, isUnsigned: true, isBigEndian: true);

        // k = H(p | g)
        var pBytes = ToPaddedBytes(p, 256);
        var gBytes = ToPaddedBytes(g, 256);
        var k = new BigInteger(SHA256.HashData([.. pBytes, .. gBytes]), isUnsigned: true, isBigEndian: true);

        // b = random 256 bytes
        var bBytes = new byte[256];
        RandomNumberGenerator.Fill(bBytes);
        var b = new BigInteger(bBytes, isUnsigned: true, isBigEndian: true) % p;

        // g_b = (k*v + g^b mod p) mod p
        var gb = BigInteger.ModPow(g, b, p);
        var srpB = ((k * v % p) + gb) % p;

        var srpId = BitConverter.ToInt64(RandomNumberGenerator.GetBytes(8));
        var session = new SrpSessionCache { B = ToPaddedBytes(b, 256), SrpId = srpId, UserId = userId };
        await cacheManager.SetAsync($"srp:{srpId}", session, 300);

        return (ToPaddedBytes(srpB, 256), srpId);
    }

    public async Task<long?> GetUserIdBySrpIdAsync(long srpId)
    {
        var session = await cacheManager.GetAsync($"srp:{srpId}");
        return session?.UserId;
    }

    public async Task<bool> VerifySrpAsync(long userId, long srpId, byte[] aBytes, byte[] m1Bytes)
    {
        var session = await cacheManager.GetAsync($"srp:{srpId}");
        if (session == null || session.UserId != userId) return false;

        var doc = await GetPasswordAsync(userId);
        if (doc == null) return false;

        var p = new BigInteger(doc.P, isUnsigned: true, isBigEndian: true);
        var g = new BigInteger(doc.G);
        var v = new BigInteger(doc.PasswordHash, isUnsigned: true, isBigEndian: true);
        var b = new BigInteger(session.B, isUnsigned: true, isBigEndian: true);

        // A is a 2048-bit number, so anything longer is malformed. Bounding it before the BigInteger
        // multiplication below also keeps a client from forcing arbitrarily expensive arithmetic.
        if (aBytes.Length > 256)
        {
            return false;
        }

        var a = new BigInteger(aBytes, isUnsigned: true, isBigEndian: true);

        // A mod p == 0 (A = 0, A = p, A = 2p, ...) collapses S to zero no matter what the verifier v is,
        // which makes K = SHA256(0^256) a public constant. Every other M1 input (p, g, salt1, salt2, srp_B)
        // is handed to the client by account.getPassword, so without this check anyone could forge M1 and
        // pass 2FA without knowing the password. https://corefork.telegram.org/api/srp
        if ((a % p).IsZero)
        {
            return false;
        }

        // The security guidelines additionally require 1 < A < p-1. A = 1 removes the client's
        // contribution from the exchange (S becomes a function of the public verifier and the
        // server's own B), and A = p-1 forces S into the order-2 subgroup so it takes one of two
        // known values — both reduce the proof to something forgeable without the password.
        // https://corefork.telegram.org/mtproto/security_guidelines
        if (a <= BigInteger.One || a >= p - BigInteger.One)
        {
            return false;
        }

        var pBytes = ToPaddedBytes(p, 256);
        var gBytes = ToPaddedBytes(g, 256);
        var k = new BigInteger(SHA256.HashData([.. pBytes, .. gBytes]), isUnsigned: true, isBigEndian: true);

        var gb = BigInteger.ModPow(g, b, p);
        var srpB = ((k * v % p) + gb) % p;
        var srpBBytes = ToPaddedBytes(srpB, 256);

        // Clients hash the zero-padded 256-byte A, so normalise before hashing rather than using the wire
        // bytes verbatim - a client that stripped leading zeros would otherwise fail a legitimate login.
        var paddedABytes = ToPaddedBytes(a, 256);

        // u = H(A | B)
        var u = new BigInteger(SHA256.HashData([.. paddedABytes, .. srpBBytes]), isUnsigned: true, isBigEndian: true);

        // S = (A * v^u mod p)^b mod p
        var vu = BigInteger.ModPow(v, u, p);
        var s = BigInteger.ModPow(a * vu % p, b, p);
        var sBytes = ToPaddedBytes(s, 256);

        // K = H(S)
        var kA = SHA256.HashData(sBytes);

        // M1 = H(H(p) xor H(g) | H(salt1) | H(salt2) | A | B | K)
        var hp = SHA256.HashData(pBytes);
        var hg = SHA256.HashData(gBytes);
        var hpXorHg = hp.Zip(hg, (x, y) => (byte)(x ^ y)).ToArray();
        var expectedM1 = SHA256.HashData([
            .. hpXorHg,
            .. SHA256.HashData(doc.Salt1),
            .. SHA256.HashData(doc.Salt2),
            .. paddedABytes,
            .. srpBBytes,
            .. kA
        ]);

        // Burn the session on every outcome: srp_B (and therefore b) must not be reused across attempts,
        // otherwise a wrong guess costs the attacker nothing and yields another sample against the same b.
        await cacheManager.RemoveAsync($"srp:{srpId}");

        return CryptographicOperations.FixedTimeEquals(expectedM1, m1Bytes);
    }

    public async Task SetRecoveryEmailAsync(long userId, string email, string code)
    {
        // Keep confirmed RecoveryEmail untouched until the new address is confirmed via account.confirmPasswordEmail.
        await Collection.UpdateOneAsync(p => p.Id == userId, Builders<UserPasswordDocument>.Update
            .Set(p => p.UnconfirmedRecoveryEmail, email).Set(p => p.UnconfirmedEmailCode, code)
            .Set(p => p.UnconfirmedEmailCodeExpire, DateTime.UtcNow.Add(CodeLifetime))
            .Set(p => p.UnconfirmedEmailCodeFailedCount, 0));
    }

    public async Task<string?> GetUnconfirmedRecoveryEmailAsync(long userId)
    {
        var doc = await Collection.Find(p => p.Id == userId).FirstOrDefaultAsync();
        if (doc == null || string.IsNullOrEmpty(doc.UnconfirmedRecoveryEmail) || string.IsNullOrEmpty(doc.UnconfirmedEmailCode))
        {
            return null;
        }

        if (doc.UnconfirmedEmailCodeExpire.HasValue && doc.UnconfirmedEmailCodeExpire.Value < DateTime.UtcNow)
        {
            return null;
        }

        return doc.UnconfirmedRecoveryEmail;
    }

    public async Task<RecoveryCodeCheckResult> ConfirmUnconfirmedEmailAsync(long userId, string code)
    {
        var doc = await Collection.Find(p => p.Id == userId).FirstOrDefaultAsync();
        if (doc == null || string.IsNullOrEmpty(doc.UnconfirmedRecoveryEmail) || string.IsNullOrEmpty(doc.UnconfirmedEmailCode))
        {
            return RecoveryCodeCheckResult.ExpiredOrMissing;
        }

        if (doc.UnconfirmedEmailCodeExpire.HasValue && doc.UnconfirmedEmailCodeExpire.Value < DateTime.UtcNow)
        {
            return RecoveryCodeCheckResult.ExpiredOrMissing;
        }

        if (doc.UnconfirmedEmailCodeFailedCount >= MaxRecoveryCodeFailedCount)
        {
            return RecoveryCodeCheckResult.ExpiredOrMissing;
        }

        var isValid = CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(doc.UnconfirmedEmailCode),
            Encoding.UTF8.GetBytes(code ?? string.Empty));

        var active = Builders<UserPasswordDocument>.Filter.Where(p => p.Id == userId &&
            p.PasswordUpdatedAt == doc.PasswordUpdatedAt && p.UnconfirmedRecoveryEmail == doc.UnconfirmedRecoveryEmail &&
            p.UnconfirmedEmailCode == doc.UnconfirmedEmailCode && p.UnconfirmedEmailCodeExpire == doc.UnconfirmedEmailCodeExpire &&
            p.UnconfirmedEmailCodeFailedCount < MaxRecoveryCodeFailedCount);
        if (!isValid)
        {
            await Collection.UpdateOneAsync(active, Builders<UserPasswordDocument>.Update.Inc(p => p.UnconfirmedEmailCodeFailedCount, 1));
            return RecoveryCodeCheckResult.CodeInvalid;
        }

        var result = await Collection.UpdateOneAsync(active, ClearPendingEmail()
            .Set(p => p.RecoveryEmail, doc.UnconfirmedRecoveryEmail)
            .Set(p => p.RecoveryEmailCode, null).Set(p => p.RecoveryEmailCodeExpire, null)
            .Set(p => p.RecoveryEmailCodeFailedCount, 0));
        return result.ModifiedCount == 1 ? RecoveryCodeCheckResult.Ok : RecoveryCodeCheckResult.ExpiredOrMissing;
    }

    public async Task<bool> ConfirmRecoveryEmailAsync(long userId, string code) =>
        await ConfirmUnconfirmedEmailAsync(userId, code) == RecoveryCodeCheckResult.Ok;

    private static UpdateDefinition<UserPasswordDocument> ClearPendingEmail() =>
        Builders<UserPasswordDocument>.Update.Set(p => p.UnconfirmedRecoveryEmail, null)
            .Set(p => p.UnconfirmedEmailCode, null).Set(p => p.UnconfirmedEmailCodeExpire, null)
            .Set(p => p.UnconfirmedEmailCodeFailedCount, 0);

    public Task CancelRecoveryEmailAsync(long userId) =>
        Collection.UpdateOneAsync(p => p.Id == userId, ClearPendingEmail());

    public Task ClearRecoveryEmailAsync(long userId) =>
        Collection.UpdateOneAsync(p => p.Id == userId, ClearPendingEmail()
            .Set(p => p.RecoveryEmail, null).Set(p => p.RecoveryEmailCode, null)
            .Set(p => p.RecoveryEmailCodeExpire, null).Set(p => p.RecoveryEmailCodeFailedCount, 0));

    public async Task<string?> GetRecoveryEmailAsync(long userId)
    {
        var doc = await Collection.Find(p => p.Id == userId).FirstOrDefaultAsync();
        return doc?.RecoveryEmail;
    }

    public async Task<bool> SetPasswordRecoveryCodeAsync(UserPasswordDocument password, string code)
    {
        if (string.IsNullOrWhiteSpace(password.RecoveryEmail)) return false;
        var result = await Collection.UpdateOneAsync(p => p.Id == password.Id &&
            p.PasswordUpdatedAt == password.PasswordUpdatedAt && p.RecoveryEmail == password.RecoveryEmail &&
            p.RecoveryEmailCodeExpire == password.RecoveryEmailCodeExpire,
            Builders<UserPasswordDocument>.Update.Set(p => p.RecoveryEmailCode, code)
                .Set(p => p.RecoveryEmailCodeExpire, DateTime.UtcNow.AddMinutes(5))
                .Set(p => p.RecoveryEmailCodeFailedCount, 0));
        return result.ModifiedCount == 1;
    }

    public async Task<RecoveryCodeCheckResult> RecoverAsync(long userId, string code, RecoveryPassword? replacement)
    {
        var doc = await GetPasswordAsync(userId);
        var result = await CheckCodeAsync(doc, code);
        if (result != RecoveryCodeCheckResult.Ok) return result;

        // Spending the challenge and changing the credential must be one conditional write.
        var filter = ActiveCode(doc!);
        if (replacement == null)
        {
            if ((await Collection.DeleteOneAsync(filter)).DeletedCount != 1)
                return RecoveryCodeCheckResult.ExpiredOrMissing;
        }
        else
        {
            var updated = new UserPasswordDocument
            {
                Id = userId, Salt1 = replacement.Salt1, Salt2 = replacement.Salt2,
                PasswordHash = replacement.Hash, Hint = replacement.Hint, PasswordUpdatedAt = DateTime.UtcNow,
                RecoveryEmail = replacement.Email == "" ? null : doc!.RecoveryEmail,
                UnconfirmedRecoveryEmail = replacement.ConfirmationCode == null ? null : replacement.Email,
                UnconfirmedEmailCode = replacement.ConfirmationCode,
                UnconfirmedEmailCodeExpire = replacement.ConfirmationCode == null ? null : DateTime.UtcNow.Add(CodeLifetime)
            };
            if ((await Collection.ReplaceOneAsync(filter, updated)).MatchedCount != 1)
                return RecoveryCodeCheckResult.ExpiredOrMissing;
        }
        await FinishRecoveryAsync(userId, replacement != null);
        return RecoveryCodeCheckResult.Ok;
    }

    internal async Task FinishRecoveryAsync(long userId, bool hasPassword)
    {
        await TmpPasswordsCollection.DeleteManyAsync(p => p.UserId == userId);
        await SyncHasPasswordAsync(userId, hasPassword);
        if (values != null) await values.DeleteAllAsync(userId);
        if (errors != null) await errors.ClearAllAsync(userId);
        if (verifications != null) await verifications.ClearAsync(userId);
    }

    public async Task<bool> TryCompletePasswordResetAsync(long userId, DateTime requestedAt)
    {
        if (requestedAt > DateTime.UtcNow - ResetDelay) return false;
        var result = await Collection.DeleteOneAsync(p => p.Id == userId && p.IsPasswordResetRequested &&
            p.PasswordResetRequestedAt == requestedAt &&
            (p.PasswordUpdatedAt == null || p.PasswordUpdatedAt <= requestedAt));
        if (result.DeletedCount != 1) return false;
        await FinishRecoveryAsync(userId, false);
        return true;
    }

    public async Task<bool> DeclinePasswordResetAsync(long userId)
    {
        var requestedAt = await GetPasswordResetStateAsync(userId);
        if (!requestedAt.HasValue) return false;
        var result = await Collection.UpdateOneAsync(p => p.Id == userId && p.IsPasswordResetRequested &&
            p.PasswordResetRequestedAt == requestedAt, Builders<UserPasswordDocument>.Update
                .Set(p => p.IsPasswordResetRequested, false)
                .Set(p => p.PasswordResetRequestedAt, null)
                .Set(p => p.PasswordResetRetryAt, requestedAt.Value + ResetDelay));
        return result.ModifiedCount == 1;
    }

    public async Task<DateTime?> StartPasswordResetAsync(long userId, DateTime? passwordUpdatedAt)
    {
        var now = DateTime.UtcNow;
        var result = await Collection.UpdateOneAsync(p => p.Id == userId && p.PasswordUpdatedAt == passwordUpdatedAt &&
            p.IsPasswordResetRequested != true && (p.PasswordResetRetryAt == null || p.PasswordResetRetryAt <= now),
            Builders<UserPasswordDocument>.Update
                .Set(p => p.IsPasswordResetRequested, true)
                .Set(p => p.PasswordResetRequestedAt, now)
                .Set(p => p.PasswordResetRetryAt, null));
        return result.ModifiedCount == 1 ? now : null;
    }

    public async Task<DateTime?> GetPasswordResetStateAsync(long userId)
    {
        var doc = await Collection.Find(p => p.Id == userId).FirstOrDefaultAsync();
        if (doc == null || !doc.IsPasswordResetRequested || !doc.PasswordResetRequestedAt.HasValue)
            return null;
        return doc.PasswordResetRequestedAt.Value;
    }

    public async Task ClearPasswordResetStateAsync(long userId)
    {
        await Collection.UpdateOneAsync(p => p.Id == userId, Builders<UserPasswordDocument>.Update
            .Set(p => p.IsPasswordResetRequested, false)
            .Set(p => p.PasswordResetRequestedAt, null)
            .Set(p => p.PasswordResetRetryAt, null));
    }

    public async Task<bool> HasPendingRecoveryEmailCodeAsync(long userId)
    {
        return await GetUnconfirmedRecoveryEmailAsync(userId) != null;
    }

    public async Task<RecoveryCodeCheckResult> CheckRecoveryCodeAsync(long userId, string code) =>
        await CheckCodeAsync(await GetPasswordAsync(userId), code);

    private static FilterDefinition<UserPasswordDocument> ActiveCode(UserPasswordDocument doc)
    {
        var now = DateTime.UtcNow;
        return Builders<UserPasswordDocument>.Filter.Where(p => p.Id == doc.Id &&
            p.PasswordUpdatedAt == doc.PasswordUpdatedAt && p.RecoveryEmail == doc.RecoveryEmail &&
            p.RecoveryEmailCode == doc.RecoveryEmailCode && p.RecoveryEmailCodeExpire == doc.RecoveryEmailCodeExpire &&
            p.RecoveryEmailCodeExpire > now && p.RecoveryEmailCodeFailedCount < MaxRecoveryCodeFailedCount);
    }

    private async Task<RecoveryCodeCheckResult> CheckCodeAsync(UserPasswordDocument? doc, string code)
    {
        if (doc == null || string.IsNullOrEmpty(doc.RecoveryEmailCode) || string.IsNullOrEmpty(doc.RecoveryEmail) ||
            !(doc.RecoveryEmailCodeExpire > DateTime.UtcNow) || doc.RecoveryEmailCodeFailedCount >= MaxRecoveryCodeFailedCount)
        {
            return RecoveryCodeCheckResult.ExpiredOrMissing;
        }

        // Constant-time compare: an ordinal string comparison short-circuits on the first differing
        // character, which leaks a prefix oracle that turns an exhaustive search into a linear one.
        var isValid = CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(doc.RecoveryEmailCode),
            Encoding.UTF8.GetBytes(code ?? string.Empty));

        if (!isValid)
        {
            await Collection.UpdateOneAsync(ActiveCode(doc), Builders<UserPasswordDocument>.Update
                .Inc(p => p.RecoveryEmailCodeFailedCount, 1));
            return RecoveryCodeCheckResult.CodeInvalid;
        }

        return RecoveryCodeCheckResult.Ok;
    }

    public string? GetRecoveryEmailPattern(string? email)
    {
        if (string.IsNullOrWhiteSpace(email))
        {
            return null;
        }

        var atIndex = email.IndexOf('@');
        if (atIndex <= 0 || atIndex >= email.Length - 1)
        {
            return null;
        }

        return $"{email[0]}{new string('*', Math.Max(1, atIndex - 1))}@{email[(atIndex + 1)..]}";
    }

    public async Task<(byte[] TmpPassword, int ValidUntil)> CreateTmpPasswordAsync(long userId, int periodSeconds)
    {
        await EnsureTmpPasswordIndexesAsync();

        var rawBytes = RandomNumberGenerator.GetBytes(32);
        var hash = SHA256.HashData(rawBytes);
        var now = DateTime.UtcNow;
        var validUntil = now.AddSeconds(periodSeconds);

        var doc = new TmpPasswordDocument
        {
            Id = Convert.ToHexString(hash),
            UserId = userId,
            PasswordHash = hash,
            CreatedAt = now,
            ValidUntil = validUntil
        };

        await TmpPasswordsCollection.InsertOneAsync(doc);
        return (rawBytes, (int)new DateTimeOffset(validUntil).ToUnixTimeSeconds());
    }

    public async Task<bool> ValidateTmpPasswordAsync(long userId, ReadOnlyMemory<byte> tmpPassword)
    {
        if (tmpPassword.Length != 32)
        {
            return false;
        }

        var hash = SHA256.HashData(tmpPassword.Span);
        var id = Convert.ToHexString(hash);
        var doc = await TmpPasswordsCollection
            .Find(p => p.Id == id && p.UserId == userId)
            .FirstOrDefaultAsync();

        if (doc == null || doc.ValidUntil <= DateTime.UtcNow)
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(doc.PasswordHash, hash);
    }

    public async Task<SecureSecretSetting?> GetSecureSettingsAsync(long userId)
    {
        var doc = await Collection.Find(p => p.Id == userId).FirstOrDefaultAsync();
        if (doc?.SecureSecret is not { Length: > 0 } || doc.SecureAlgoSalt is not { Length: > 0 })
        {
            return null;
        }

        return new SecureSecretSetting(doc.SecureAlgoSalt, doc.SecureSecret, doc.SecureSecretId);
    }

    public async Task SetSecureSettingsAsync(long userId, byte[] salt, byte[] secureSecret, long secureSecretId)
    {
        await Collection.UpdateOneAsync(p => p.Id == userId,
            Builders<UserPasswordDocument>.Update
                .Set(p => p.SecureAlgoSalt, salt)
                .Set(p => p.SecureSecret, secureSecret)
                .Set(p => p.SecureSecretId, secureSecretId));
    }

    public async Task ClearSecureSettingsAsync(long userId)
    {
        await Collection.UpdateOneAsync(p => p.Id == userId,
            Builders<UserPasswordDocument>.Update
                .Set(p => p.SecureAlgoSalt, null)
                .Set(p => p.SecureSecret, null)
                .Set(p => p.SecureSecretId, 0L));
    }

    private async Task SyncHasPasswordAsync(long userId, bool hasPassword)
    {
        if (commandBus != null)
        {
            await commandBus.PublishAsync(new UpdateUserHasPasswordCommand(UserId.Create(userId), hasPassword));
        }

        userAppService?.InvalidateCache(userId);

        if (eventBus != null)
        {
            await eventBus.PublishAsync(new UserCacheInvalidatedEvent(userId));
        }
    }

    private async Task EnsureTmpPasswordIndexesAsync()
    {
        if (Interlocked.CompareExchange(ref _tmpPasswordIndexEnsured, 1, 0) != 0)
        {
            return;
        }

        try
        {
            var ttlIndex = new CreateIndexModel<TmpPasswordDocument>(
                Builders<TmpPasswordDocument>.IndexKeys.Ascending(p => p.ValidUntil),
                new CreateIndexOptions { Name = "tmp_passwords_valid_until_ttl", ExpireAfter = TimeSpan.Zero });
            var userIndex = new CreateIndexModel<TmpPasswordDocument>(
                Builders<TmpPasswordDocument>.IndexKeys.Ascending(p => p.UserId),
                new CreateIndexOptions { Name = "tmp_passwords_user_id" });
            await TmpPasswordsCollection.Indexes.CreateManyAsync([ttlIndex, userIndex]);
        }
        catch
        {
            Interlocked.Exchange(ref _tmpPasswordIndexEnsured, 0);
        }
    }

    private static byte[] ToPaddedBytes(BigInteger n, int size)
    {
        var bytes = n.ToByteArray(isUnsigned: true, isBigEndian: true);
        if (bytes.Length >= size) return bytes[^size..];
        var padded = new byte[size];
        bytes.CopyTo(padded, size - bytes.Length);
        return padded;
    }
}

public class SrpSessionCache
{
    public byte[] B { get; set; } = null!;
    public long SrpId { get; set; }
    public long UserId { get; set; }
}
