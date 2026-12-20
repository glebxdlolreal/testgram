using Microsoft.Extensions.Configuration;
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger;
using MyTelegram.Messenger.Services.AccountDeletion;

namespace MyTelegram.Messenger.CommandServer.Maintenance;

internal static partial class IncidentAccountCommand
{
    public static async Task<int> RunPhoneAsync(IServiceProvider services, IConfigurationSection config)
    {
        try
        {
            var mode = config["Mode"];
            Check(mode is "status" or "apply" or "verify");
            var db = services.GetRequiredService<IMongoDatabase>();
            var settings = services.GetRequiredService<IConfiguration>();
            Check(settings["App:DatabaseName"] == db.DatabaseNamespace.DatabaseName &&
                  settings["App:ReadModelDatabaseName"] == db.DatabaseNamespace.DatabaseName);
            var options = services.GetRequiredService<IOptionsMonitor<MyTelegramMessengerServerOptions>>().CurrentValue;
            var uid = config.GetValue<long>("User");
            var (deletion, version) = ReactivateDeletedProfileCommand.Target(uid);
            var identity = UserId.Create(uid).Value;
            var events = db.GetCollection<BsonDocument>("eventflow.events");
            var users = db.GetCollection<BsonDocument>("eventflow-userreadmodel");
            var journal = db.GetCollection<BsonDocument>("incident-phone-recovery").WithWriteConcern(WriteConcern.WMajority);
            var stream = await events.Find(F.Eq("AggregateId", identity))
                .SortBy(x => x["AggregateSequenceNumber"]).ToListAsync();
            var removed = stream.Single(e => Name(e) == nameof(UserDeletedEvent));
            var restored = stream[version];
            Check(removed["_id"].ToInt64() == deletion && Data(removed)["UserId"].ToInt64() == uid &&
                  Name(restored) == nameof(DeletedProfileReactivatedEvent) &&
                  Data(restored)["OperationId"] == DeletedProfileReactivatedEvent.Operation &&
                  Data(restored)["Deletion"].ToInt64() == deletion && Data(restored)["UserId"].ToInt64() == uid);
            var phone = Field(Data(removed), "PhoneNumber").ToPhoneNumber();
            Check(phone.Length is >= 5 and <= 15 && phone.All(char.IsAsciiDigit));
            var user = await users.Find(F.Eq("UserId", uid)).SingleAsync();
            Check(user["_id"] == identity && user["IsDeleted"] == false && user["Bot"] == false &&
                  user["Support"] == false && user["HistoricalProfile"]["Deletion"].ToInt64() == deletion &&
                  user["Version"].ToInt64() == stream.Count &&
                  stream.Select((e, i) => e["AggregateSequenceNumber"].ToInt32() == i + 1).All(x => x));
            var occupied = F.Eq("PhoneNumber", phone) | F.Eq("PhoneNumber", "+" + phone);
            if (mode == "verify")
            {
                var audit = await journal.Find(F.Eq("_id", uid)).SingleAsync();
                Check(audit["Deletion"].ToInt64() == deletion && stream.Count == version + 2 &&
                      Name(stream[^1]) == nameof(UserPhoneNumberChangedEvent) &&
                      Data(stream[^1])["PhoneNumber"] == phone && user["PhoneNumber"] == phone &&
                      (await users.Find(occupied).SingleAsync())["_id"] == identity);
                Console.WriteLine($"{uid}: binding verified");
                return 0;
            }

            Check(stream.Count == version + 1 && string.IsNullOrEmpty(Field(user, "PhoneNumber")) &&
                  string.IsNullOrEmpty(Field(user, "Email")) && user["HasPassword"] == false &&
                  !await users.Find(occupied).AnyAsync() && !await journal.Find(F.Eq("_id", uid)).AnyAsync());
            try
            {
                await services.GetRequiredService<IRegistrationCooldown>().EnsureAvailableAsync(phone);
            }
            catch (MyTelegram.RpcException ex) when (ex.Message.StartsWith("FLOOD_WAIT_", StringComparison.Ordinal))
            {
                Console.Error.WriteLine($"{uid}: registration cooldown active");
                return 2;
            }
            if (mode == "status")
            {
                Console.WriteLine($"{uid}: unbound, owner review and fresh code required");
                return 0;
            }

            // The on-call reviewer checks account ownership separately from possession
            // of the SIM. Never accept a phone, OTP or auth key supplied in the case.
            Check(string.IsNullOrWhiteSpace(options.FixedVerifyCode) && config.GetValue<bool>("WritersStopped"));
            var review = BsonDocument.Parse(await File.ReadAllTextAsync(config["Case"]!));
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var ticket = Guid.Parse(Field(review, "OwnerReview"));
            Check(review["User"].ToInt64() == uid && review["Deletion"].ToInt64() == deletion &&
                  ticket != Guid.Empty &&
                  review["ReviewedAt"].ToInt64() <= now && review["ReviewedAt"].ToInt64() >= now - 1800);
            var approval = await db.GetCollection<BsonDocument>("incident-phone-owner-reviews")
                .Find(F.Eq("_id", ticket.ToString("D"))).SingleAsync();
            Check(approval["User"].ToInt64() == uid && approval["Deletion"].ToInt64() == deletion &&
                  approval["ReviewedAt"].ToInt64() == review["ReviewedAt"].ToInt64() &&
                  approval["Approved"] == true && !string.IsNullOrWhiteSpace(Field(approval, "Reviewer")));
            var proofId = review["ProofEvent"].ToInt64();
            Check(proofId > restored["_id"].ToInt64());
            var proof = await events.Find(F.Eq("_id", proofId)).SingleAsync();
            var appId = proof["AggregateId"].AsString;
            var challenge = await events.Find(F.Eq("AggregateId", appId))
                .SortBy(x => x["AggregateSequenceNumber"]).Limit(3).ToListAsync();
            // Require a fresh, first-attempt login on the same device, not a
            // resend, a password reset, an email challenge or a completed signup.
            Check(challenge.Count == 2 && challenge[1]["_id"] == proof["_id"] &&
                  Name(challenge[0]) == nameof(AppCodeCreatedEvent) &&
                  Name(proof) == nameof(CheckSignInCodeCompletedEvent));
            var sent = Data(challenge[0]);
            var accepted = Data(proof);
            var hash = Field(sent, "PhoneCodeHash");
            var expires = sent["Expire"].ToInt64();
            Check(sent["PhoneNumber"] == phone && !string.IsNullOrWhiteSpace(hash) &&
                  AppCodeId.Create(phone, hash).Value == appId &&
                  sent["AppCodeType"].ToInt32() == (int)AppCodeType.SignInSmsCode &&
                  sent.GetValue("UserId", 0).ToInt64() == 0 && accepted.GetValue("UserId", 0).ToInt64() == 0 &&
                  accepted["IsCodeValid"] == true && sent["CreationTime"].ToInt64() >= review["ReviewedAt"].ToInt64() &&
                  sent["CreationTime"].ToInt64() <= now && expires > now && expires <= now + 600 &&
                  sent["RequestInfo"]["PermAuthKeyId"].ToInt64() != 0 &&
                  sent["RequestInfo"]["PermAuthKeyId"] == accepted["RequestInfo"]["PermAuthKeyId"]);
            Check(!await db.GetCollection<BsonDocument>("eventflow-devicereadmodel")
                .Find(F.Eq("UserId", uid) & F.Ne("IsActive", false)).AnyAsync() &&
                  !await db.GetCollection<BsonDocument>("eventflow-authkeyreadmodel")
                .Find(F.Eq("UserId", uid) & F.Ne("IsActive", false)).AnyAsync() &&
                  !await db.GetCollection<BsonDocument>("passkey-readmodel").Find(F.Eq("UserId", uid)).AnyAsync());
            var bus = services.GetRequiredService<ICommandBus>();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var publisher = (MyTelegram.EventBus.RabbitMQ.RabbitMqEventBus)services.GetRequiredService<IEventBus>();
            await publisher.ConnectPublisherOnlyAsync(timeout.Token);
            await journal.InsertOneAsync(new BsonDocument
            {
                { "_id", uid }, { "Deletion", deletion }, { "OwnerReview", ticket.ToString("D") },
                { "ProofEvent", proofId }, { "StartedAt", now }
            });
            await bus.PublishAsync(new CancelCodeCommand(AppCodeId.Create(phone, hash),
                RequestInfo.Empty with { RequestId = Guid.NewGuid() }, phone, hash), timeout.Token);
            var final = await events.Find(F.Eq("AggregateId", appId)).SortByDescending(x => x["AggregateSequenceNumber"])
                .FirstAsync();
            Check(final["AggregateSequenceNumber"].ToInt32() == 3 && Name(final) == nameof(AppCodeCanceledEvent) &&
                  !await users.Find(occupied).AnyAsync());
            await bus.PublishAsync(new RestoreVerifiedPhoneCommand(uid, phone, proofId, expires), timeout.Token);
            Check((await users.Find(occupied).SingleAsync())["_id"] == identity);
            Console.WriteLine($"{uid}: bound, fresh login required");
            return 0;
        }
        catch (Exception error)
        {
            // Database and command exception messages can contain personal data.
            Console.Error.WriteLine($"Phone recovery stopped: {error.GetBaseException().GetType().Name}");
            return 1;
        }
    }
}
