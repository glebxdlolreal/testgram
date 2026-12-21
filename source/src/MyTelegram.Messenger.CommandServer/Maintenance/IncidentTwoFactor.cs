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
            var service = (TwoFactorService)services.GetRequiredService<ITwoFactorService>();
            var uid = config.GetValue<long>("User");
            if (config["Mode"] != "status")
            {
                var publisher = (MyTelegram.EventBus.RabbitMQ.RabbitMqEventBus)services.GetRequiredService<IEventBus>();
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                await publisher.ConnectPublisherOnlyAsync(timeout.Token);
            }
            await ProcessResetAsync(db, service, uid, config["Mode"], config["Ticket"]);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"2FA maintenance failed ({ex.GetType().Name}): {ex.Message}");
            return 1;
        }
    }

    internal static async Task ProcessResetAsync(IMongoDatabase db, TwoFactorService service, long uid,
        string? mode, string? ticket)
    {
        var password = await service.GetPasswordAsync(uid);
        if (mode == "status")
        {
            Console.WriteLine($"{uid}: enabled={password != null}, version={password?.PasswordUpdatedAt:O}");
            return;
        }

        if (password != null)
        {
            await db.GetCollection<UserPasswordDocument>("user-password")
                .WithWriteConcern(WriteConcern.WMajority)
                .DeleteManyAsync(p => p.Id == uid);
        }

        await service.FinishRecoveryAsync(uid, false);

        if (!string.IsNullOrWhiteSpace(ticket))
        {
            await db.GetCollection<BsonDocument>(ResetJournal).WithWriteConcern(WriteConcern.WMajority)
                .UpdateOneAsync(F.Eq("_id", ticket),
                    Builders<BsonDocument>.Update
                        .Set("User", uid)
                        .Set("Stage", "completed")
                        .Set("CompletedAt", DateTime.UtcNow),
                    new UpdateOptions { IsUpsert = true });
        }

        Console.WriteLine($"{uid}: 2FA removed");
    }
}
