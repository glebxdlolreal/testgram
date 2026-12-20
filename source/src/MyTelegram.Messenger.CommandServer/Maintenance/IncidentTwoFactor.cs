using Microsoft.Extensions.Configuration;
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.TwoFactor;

namespace MyTelegram.Messenger.CommandServer.Maintenance;

internal static partial class IncidentAccountCommand
{
    internal const string ResetJournal = "incident-two-factor-recovery";

    public static async Task<int> RunTwoFactorAsync(IServiceProvider services, IConfigurationSection config)
    {
        try
        {
            var db = services.GetRequiredService<IMongoDatabase>();
            var settings = services.GetRequiredService<IConfiguration>();
            var name = db.DatabaseNamespace.DatabaseName;
            Check(settings["App:DatabaseName"] == name && settings["App:ReadModelDatabaseName"] == name);
            var status = await db.RunCommandAsync<BsonDocument>(new BsonDocument("connectionStatus", 1));
            var auth = status["authInfo"].AsBsonDocument;
            var principal = auth["authenticatedUsers"].AsBsonArray.Single().AsBsonDocument;
            Check(auth["authenticatedUserRoles"].AsBsonArray.Any(r =>
                r["db"] == name && r["role"] == "incidentTwoFactorOperator"));
            var actor = $"{principal["db"].AsString}/{principal["user"].AsString}";
            var support = services.GetRequiredService<IOptionsMonitor<MyTelegramMessengerServerOptions>>()
                .CurrentValue.SupportUserId;
            var uid = config.GetValue<long>("User");
            Check(!long.TryParse(support, out var supportId) || uid != supportId);
            var service = (TwoFactorService)services.GetRequiredService<ITwoFactorService>();
            var user = await db.GetCollection<BsonDocument>("eventflow-userreadmodel")
                .Find(F.Eq("UserId", uid)).SingleAsync();
            await ProcessResetAsync(db, service, user, actor, config["Mode"], config["Ticket"],
                config.GetValue<bool>("WritersStopped"));
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"2FA maintenance refused or incomplete ({ex.GetType().Name}); check review and journal.");
            return 1;
        }
    }

    internal static async Task ProcessResetAsync(IMongoDatabase db, TwoFactorService service, BsonDocument user,
        string actor, string? mode, string? ticket, bool stopped)
    {
        var uid = user["UserId"].ToInt64();
        Check(mode is "status" or "apply" or "verify" && uid > 0 && !PeerKindHelper.IsSystemUserId(uid));
        Check(user["_id"] == UserId.Create(uid).Value && user["Bot"] == false && user["Support"] == false &&
              user.GetValue("IsDeleted", BsonNull.Value) is BsonNull or BsonBoolean { Value: false });
        var password = await service.GetPasswordAsync(uid);
        if (mode == "status")
        {
            Console.WriteLine($"{uid}: enabled={password != null}, version={password?.PasswordUpdatedAt:O}, projected={user["HasPassword"]}");
            return;
        }

        Check(Guid.TryParseExact(ticket, "D", out var id) && id != Guid.Empty);
        var journal = db.GetCollection<BsonDocument>(ResetJournal).WithWriteConcern(WriteConcern.WMajority);
        var key = F.Eq("_id", id.ToString("D"));
        var entry = await journal.Find(key).SingleOrDefaultAsync();
        if (mode == "verify")
        {
            Check(entry != null && entry["User"] == uid && entry["Stage"] == "completed" &&
                  password == null && user["HasPassword"] == false);
            foreach (var collection in new[] { "tmp_passwords", "passport_values", "passport_errors",
                         "passport_phones", "passport_emails", "passport_files" })
                Check(!await db.GetCollection<BsonDocument>(collection)
                    .Find(F.Eq(collection == "passport_files" ? "OwnerUserId" : "UserId", uid)).AnyAsync());
            Console.WriteLine($"{uid}: reset verified, notification queued={entry.Contains("NotifiedAt")}");
            return;
        }

        Check(stopped);
        var review = await db.GetCollection<BsonDocument>("incident-two-factor-owner-reviews").Find(key).SingleAsync();
        var now = DateTime.UtcNow;
        var version = review["PasswordUpdatedAt"].ToUniversalTime();
        var reviewed = review["ReviewedAt"].ToUniversalTime();
        Check(review["User"] == uid && review["Approved"] == true && review["OwnerVerified"] == true &&
              review["PassportLossAccepted"] == true && review["Operator"] == actor &&
              !string.IsNullOrWhiteSpace(Field(review, "Reviewer")) && review["Reviewer"] != actor &&
              reviewed <= now && version <= reviewed);
        if (entry == null)
        {
            Check(reviewed >= now.AddMinutes(-30) && password?.PasswordUpdatedAt == version && user["HasPassword"] == true);
            entry = new BsonDocument
            {
                ["_id"] = id.ToString("D"), ["User"] = uid, ["PasswordUpdatedAt"] = version,
                ["Operator"] = actor, ["Reviewer"] = review["Reviewer"], ["ReviewedAt"] = reviewed,
                ["StartedAt"] = now, ["Stage"] = "claimed", ["MessageId"] = Random.Shared.NextInt64(1, long.MaxValue)
            };
            await journal.InsertOneAsync(entry);
        }
        Check(entry["User"] == uid && entry["Operator"] == actor && entry["Reviewer"] == review["Reviewer"] &&
              entry["PasswordUpdatedAt"] == version && entry["ReviewedAt"] == reviewed &&
              entry["Stage"].AsString is "claimed" or "removed");

        // Only the reviewed version may be removed. A retry after deletion can finish cleanup, never remove a new password.
        if (password != null)
        {
            Check(entry["Stage"] == "claimed" && reviewed >= now.AddMinutes(-30) &&
                  password.PasswordUpdatedAt == version && user["HasPassword"] == true);
            var removed = await db.GetCollection<UserPasswordDocument>("user-password")
                .WithWriteConcern(WriteConcern.WMajority)
                .DeleteOneAsync(p => p.Id == uid && p.PasswordUpdatedAt == version);
            Check(removed.DeletedCount == 1);
        }
        var lease = Guid.NewGuid().ToString("D");
        var claim = await journal.UpdateOneAsync(key & F.In("Stage", new[] { "claimed", "removed" }) &
            (F.Exists("LeaseUntil", false) | F.Lt("LeaseUntil", now)),
            Builders<BsonDocument>.Update.Set("Stage", "removed").Set("Lease", lease).Set("LeaseUntil", now.AddMinutes(5)));
        Check(claim.ModifiedCount == 1 && !await service.HasPasswordAsync(uid));
        await service.FinishRecoveryAsync(uid, false);
        var done = await journal.UpdateOneAsync(key & F.Eq("Lease", lease),
            Builders<BsonDocument>.Update.Set("Stage", "completed").Set("CompletedAt", DateTime.UtcNow)
                .Unset("Lease").Unset("LeaseUntil"));
        Check(done.ModifiedCount == 1);
        Console.WriteLine($"{uid}: reset applied; verify after projection catches up.");
    }
}
