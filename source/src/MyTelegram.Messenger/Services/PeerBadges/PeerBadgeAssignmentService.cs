using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MyTelegram.Messenger.Services.PeerBadges;

/// <summary>
/// Applies the badges the administrator requested with <c>scripts/set-peer-badge.sh</c>: the
/// <c>verified</c> flag of a user and the <c>fake</c> flag of a channel. The script only records the
/// request; the change goes through the aggregate, so it survives a read model rebuild.
/// </summary>
public class PeerBadgeAssignmentService(
    IMongoDatabase database,
    ICommandBus commandBus,
    IQueryProcessor queryProcessor,
    IUserAppService userAppService,
    IChannelUpdateNotifier channelUpdateNotifier,
    IObjectMessageSender objectMessageSender,
    ILogger<PeerBadgeAssignmentService> logger) : BackgroundService
{
    internal const string CollectionName = "peer_badge_requests";

    private readonly TimeSpan _checkInterval = TimeSpan.FromSeconds(5);

    private IMongoCollection<BsonDocument> Requests => database.GetCollection<BsonDocument>(CollectionName);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ProcessPendingAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Error while applying peer badge requests");
            }

            await Task.Delay(_checkInterval, stoppingToken);
        }
    }

    internal async Task ProcessPendingAsync(CancellationToken cancellationToken)
    {
        var pending = await Requests.Find(Builders<BsonDocument>.Filter.Eq("state", "pending"))
            .ToListAsync(cancellationToken);

        foreach (var request in pending)
        {
            string? error;
            try
            {
                error = await ApplyAsync(request["peer_type"].AsString, request["peer_id"].ToInt64(),
                    request["badge"].AsString, request["enabled"].AsBoolean);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Could not apply the badge request {Id}", request["_id"]);
                error = ex.Message;
            }

            var update = Builders<BsonDocument>.Update
                .Set("state", error == null ? "applied" : "failed")
                .Set("updated_at", DateTime.UtcNow.ToTimestamp());
            update = error == null ? update.Unset("error") : update.Set("error", error);

            // Only the request that was read is closed, so a newer one is not overwritten.
            await Requests.UpdateOneAsync(
                Builders<BsonDocument>.Filter.Eq("_id", request["_id"]) &
                Builders<BsonDocument>.Filter.Eq("state", "pending") &
                Builders<BsonDocument>.Filter.Eq("enabled", request["enabled"]),
                update, cancellationToken: cancellationToken);
        }
    }

    private async Task<string?> ApplyAsync(string peerType, long peerId, string badge, bool enabled)
    {
        switch (peerType, badge)
        {
            case ("user", "verified"):
                var user = await queryProcessor.ProcessAsync(new GetUserByIdQuery(peerId));
                if (user == null || user.IsDeleted == true)
                {
                    return $"User {peerId} does not exist";
                }

                await commandBus.PublishAsync(new SetVerifiedCommand(UserId.Create(peerId), enabled));
                await NotifyUserChangedAsync(peerId);
                break;

            case ("channel", "fake"):
                var channel = await queryProcessor.ProcessAsync(new GetChannelByIdQuery(peerId));
                if (channel == null || channel.IsDeleted)
                {
                    return $"Channel {peerId} does not exist";
                }

                await commandBus.PublishAsync(new SetFakeCommand(ChannelId.Create(peerId), enabled));
                await channelUpdateNotifier.NotifyChannelChangedAsync(
                    RequestInfo.Empty with { UserId = channel.CreatorId }, peerId);
                break;

            default:
                return $"The badge '{badge}' is not supported for a {peerType}";
        }

        logger.LogInformation("Set the badge {Badge} of {PeerType} {PeerId} to {Enabled}", badge, peerType, peerId,
            enabled);

        return null;
    }

    private async Task NotifyUserChangedAsync(long userId)
    {
        userAppService.InvalidateCache(userId);

        var updates = new TUpdates
        {
            Updates = new TVector<IUpdate>(new TUpdateUser { UserId = userId }),
            Users = new TVector<IUser>(),
            Chats = new TVector<IChat>(),
            Date = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds()
        };

        var contactUserIds = await queryProcessor.ProcessAsync(new GetContactSelfUserIdListByTargetUserIdQuery(userId));
        foreach (var recipientId in contactUserIds.Append(userId).Distinct())
        {
            await objectMessageSender.PushMessageToPeerAsync(new Peer(PeerType.User, recipientId), updates);
        }
    }
}
