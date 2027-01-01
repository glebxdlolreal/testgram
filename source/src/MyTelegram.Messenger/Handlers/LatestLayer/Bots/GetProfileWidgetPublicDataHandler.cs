using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.Widgets;
using MyTelegram.Schema;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Bots;

/// <summary>
/// <para><c>See <a href="https://corefork.telegram.org/method/bots.getProfileWidgetPublicData" /> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ?] [Bot ?] [Anonymous ?]
/// </remarks>
internal sealed class GetProfileWidgetPublicDataHandler(
    IUserAppService userAppService,
    IAccessHashHelper2 accessHashHelper,
    IPeerHelper peerHelper,
    IFromMessagePeerResolver fromMessagePeerResolver,
    IMongoDatabase mongoDatabase)
    : RpcResultObjectHandler<MyTelegram.Schema.Bots.RequestGetProfileWidgetPublicData, MyTelegram.Schema.Messages.IWidgetPublicData>
{
    protected override async Task<MyTelegram.Schema.Messages.IWidgetPublicData> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Bots.RequestGetProfileWidgetPublicData obj)
    {
        var botId = await ResolveUserIdAsync(input, obj.Bot);
        if (await userAppService.GetAsync(botId) is not { Bot: true, IsDeleted: not true })
            RpcErrors.RpcErrors400.BotInvalid.ThrowRpcError();

        var document = await mongoDatabase.GetCollection<BsonDocument>(ProfileWidgetStore.CollectionName)
            .Find(ProfileWidgetStore.BotFilter(botId)).FirstOrDefaultAsync();
        var value = document == null ? null : ProfileWidgetStore.ReadString(document, "public_data");
        var hash = ProfileWidgetStore.Hash(value);
        var period = document == null ? ProfileWidgetStore.DefaultPeriod : ProfileWidgetStore.ReadPeriod(document);
        if (obj.Hash != 0 && obj.Hash == hash)
            return new MyTelegram.Schema.Messages.TWidgetPublicDataNotModified { Period = period };

        return new MyTelegram.Schema.Messages.TWidgetPublicData
        {
            Hash = hash,
            Data = value ?? string.Empty,
            Period = period
        };
    }

    private async Task<long> ResolveUserIdAsync(IRequestInput input, IInputUser user)
    {
        switch (user)
        {
            case TInputUserSelf:
                return input.UserId;
            case TInputUser value:
                await accessHashHelper.CheckAccessHashAsync(input, value.UserId, value.AccessHash, AccessHashType.User);
                return value.UserId;
            case TInputUserFromMessage from:
                return await fromMessagePeerResolver.ResolveUserIdAsync(input, from.Peer, from.MsgId, from.UserId);
            default:
                var peer = peerHelper.GetPeer(user, input.UserId);
                return peer.PeerType == PeerType.User ? peer.PeerId : 0;
        }
    }
}
