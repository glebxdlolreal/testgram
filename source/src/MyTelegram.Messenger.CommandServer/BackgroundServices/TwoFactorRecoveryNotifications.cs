using Microsoft.Extensions.Hosting;
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.CommandServer.Maintenance;

namespace MyTelegram.Messenger.CommandServer.BackgroundServices;

// Maintenance runs without message workers. Deliver its journal outbox on normal startup.
internal sealed class TwoFactorRecoveryNotifications(IMongoDatabase database, IMessageAppService messages,
    ILogger<TwoFactorRecoveryNotifications> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var journal = database.GetCollection<BsonDocument>(IncidentAccountCommand.ResetJournal);
        var f = Builders<BsonDocument>.Filter;
        var pending = f.Eq("Stage", "completed") & f.Exists("NotifiedAt", false);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var now = DateTime.UtcNow;
                var entry = await journal.FindOneAndUpdateAsync(pending &
                    (f.Exists("SendingUntil", false) | f.Lt("SendingUntil", now)),
                    Builders<BsonDocument>.Update.Set("SendingUntil", now.AddMinutes(1)), cancellationToken: stoppingToken);
                if (entry == null)
                {
                    if (!await journal.Find(pending).AnyAsync(stoppingToken)) return;
                }
                else
                {
                    var sender = MyTelegramConsts.NotificationServiceUserId;
                    var messageId = entry["MessageId"].ToInt64();
                    var request = RequestInfo.Empty with
                    {
                        UserId = sender, Layer = MyTelegramConsts.Layer, Date = now.ToTimestamp(),
                        DeviceType = DeviceType.Android, ReqMsgId = messageId, RequestId = Guid.Parse(entry["_id"].AsString)
                    };
                    await messages.SendMessageAsync([new SendMessageInput(request, sender,
                        new Peer(PeerType.User, entry["User"].ToInt64()),
                        "Support reset your Two-Step Verification password. Set a new password in Settings. " +
                        "If you did not request this, review your devices and contact support immediately.", messageId)]);
                    await journal.UpdateOneAsync(f.Eq("_id", entry["_id"]),
                        Builders<BsonDocument>.Update.Set("NotifiedAt", DateTime.UtcNow).Unset("SendingUntil"),
                        cancellationToken: stoppingToken);
                    continue;
                }
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("2FA recovery notification pending ({ErrorType})", ex.GetType().Name);
            }
            await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
        }
    }
}
