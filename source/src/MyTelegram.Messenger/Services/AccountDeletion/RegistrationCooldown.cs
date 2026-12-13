using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MyTelegram.Messenger.Services.AccountDeletion;

public interface IRegistrationCooldown
{
    Task RecordAsync(long userId, string phone, CancellationToken ct);
    Task EnsureAvailableAsync(string phone);
}

public sealed class RegistrationCooldown(IMongoDatabase database, IConfiguration configuration,
    IOptionsMonitor<MyTelegramMessengerServerOptions> options) : IRegistrationCooldown, ISingletonDependency
{
    private IMongoCollection<BsonDocument> Limits => database.GetCollection<BsonDocument>("registration_cooldowns")
        .WithWriteConcern(WriteConcern.WMajority);

    private string Key(string phone)
    {
        var secret = configuration["App:AccessHashSecretKey"];
        ArgumentException.ThrowIfNullOrWhiteSpace(secret);
        return Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret),
            Encoding.UTF8.GetBytes("registration-cooldown:" + phone.ToPhoneNumber())));
    }

    public async Task RecordAsync(long userId, string phone, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(phone)) return;
        var settings = options.CurrentValue.AccountDeletion;
        var now = DateTime.UtcNow;
        var until = now.AddDays(Math.Clamp(settings.ReRegistrationDelayDays, 0, 365));
        // Terminal anti-spam jobs are retained for 30 days. Only actual deletions have a confirmation date.
        var spamDays = Math.Clamp(settings.SpamDelayDays, 0, 30);
        if (now.AddDays(spamDays) > until)
        {
            var latest = await database.GetCollection<BsonDocument>("antispam_jobs")
                .Find(new BsonDocument { ["sender"] = userId, ["confirmed_date"] = new BsonDocument("$gt", until.AddDays(-spamDays)) })
                .Sort(new BsonDocument("confirmed_date", -1)).Project(new BsonDocument("confirmed_date", 1))
                .FirstOrDefaultAsync(ct);
            if (latest != null) until = latest["confirmed_date"].ToUniversalTime().AddDays(spamDays);
        }
        if (until <= now) return;
        await Limits.Indexes.CreateOneAsync(new CreateIndexModel<BsonDocument>(
            Builders<BsonDocument>.IndexKeys.Ascending("expires"), new CreateIndexOptions { ExpireAfter = TimeSpan.Zero }), cancellationToken: ct);
        await Limits.UpdateOneAsync(new BsonDocument("_id", Key(phone)),
            Builders<BsonDocument>.Update.Max("expires", until), new UpdateOptions { IsUpsert = true }, ct);
    }

    public async Task EnsureAvailableAsync(string phone)
    {
        var limit = await Limits.Find(new BsonDocument("_id", Key(phone))).FirstOrDefaultAsync();
        if (limit == null) return;
        // TTL cleanup is asynchronous.
        var remaining = (limit["expires"].ToUniversalTime() - DateTime.UtcNow).TotalSeconds;
        if (remaining > 0) RpcErrors.RpcErrors420.FloodWaitX.ThrowRpcError((int)Math.Ceiling(remaining));
    }
}
