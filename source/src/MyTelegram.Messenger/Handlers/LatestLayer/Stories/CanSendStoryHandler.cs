using MongoDB.Driver;
using MyTelegram.Messenger.Services.Stories;
using MyTelegram.Schema.Stories;
using MyTelegram.Services.Services;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Stories;

/// <summary>
/// Check whether we can post stories as the specified peer, and how many more we may post right now.
/// Possible errors
/// Code Type Description
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// 400 STORIES_TOO_MUCH You have hit the maximum active stories limit.
/// <para><c>See <a href="https://corefork.telegram.org/method/stories.canSendStory"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class CanSendStoryHandler(
    IMongoDatabase mongoDatabase,
    IUserAppService userAppService,
    IStoryAccessService storyAccessService,
    IStoryConfigProvider storyConfigProvider,
    IBoostLevelCalculator boostLevelCalculator,
    IAccessHashHelper2 accessHashHelper2)
    : RpcResultObjectHandler<RequestCanSendStory, ICanSendStoryCount>
{
    private const int ChannelStoryWindowSeconds = 86400;

    private readonly IMongoCollection<StoryDocument> _storyCollection =
        mongoDatabase.GetCollection<StoryDocument>("stories");

    protected override async Task<ICanSendStoryCount> HandleCoreAsync(IRequestInput input, RequestCanSendStory obj)
    {
        await accessHashHelper2.CheckAccessHashAsync(input, obj.Peer);

        var (peerId, peerType) = StoryHelper.ResolvePeer(obj.Peer, input.UserId);
        var currentDate = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        if (peerType == StoryHelper.PeerTypeChannel)
        {
            await storyAccessService.ResolveOwnedPeerAsync(obj.Peer, input.UserId, StoryRight.Post);

            var level = await boostLevelCalculator.GetLevelAsync(peerId);
            if (level <= 0)
            {
                RpcErrors.RpcErrors400.BoostsRequired.ThrowRpcError();
            }

            // Channel story daily quota equals the channel's current boost level (1 story/day per level).
            var sentLast24h = await _storyCollection.CountDocumentsAsync(
                Builders<StoryDocument>.Filter.And(
                    Builders<StoryDocument>.Filter.Eq(s => s.OwnerPeerId, peerId),
                    Builders<StoryDocument>.Filter.Eq(s => s.OwnerPeerType, StoryHelper.PeerTypeChannel),
                    Builders<StoryDocument>.Filter.Eq(s => s.Deleted, false),
                    Builders<StoryDocument>.Filter.Gte(s => s.Date, currentDate - ChannelStoryWindowSeconds)));

            if (sentLast24h >= level)
            {
                RpcErrors.RpcErrors400.StoriesTooMuch.ThrowRpcError();
            }

            return new TCanSendStoryCount
            {
                CountRemains = Math.Max(0, level - (int)sentLast24h)
            };
        }

        // Same right as sendStory, but reported as a zero allowance rather than an error for user peers.
        if (!await storyAccessService.CanActAsPeerAsync(peerId, peerType, input.UserId, StoryRight.Post))
        {
            return new TCanSendStoryCount { CountRemains = 0 };
        }

        var userReadModel = await userAppService.GetAsync((long?)input.UserId);
        var limit = storyConfigProvider.GetExpiringLimit(userReadModel?.Premium ?? false);

        var activeCount = await _storyCollection.CountDocumentsAsync(
            Builders<StoryDocument>.Filter.And(
                Builders<StoryDocument>.Filter.Eq(s => s.OwnerPeerId, peerId),
                Builders<StoryDocument>.Filter.Eq(s => s.OwnerPeerType, peerType),
                Builders<StoryDocument>.Filter.Eq(s => s.Deleted, false),
                Builders<StoryDocument>.Filter.Gte(s => s.ExpireDate, currentDate)));

        return new TCanSendStoryCount
        {
            CountRemains = Math.Max(0, limit - (int)activeCount)
        };
    }
}
