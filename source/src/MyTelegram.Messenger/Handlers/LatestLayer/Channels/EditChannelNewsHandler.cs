using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.Channels;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Channels;

/// <summary>
/// Toggles whether posts from the specified channel appear in the current user's news feed.
/// Possible errors
/// Code Type Description
/// 400 CHANNEL_INVALID The provided channel is invalid.
/// 400 CHANNEL_PRIVATE You haven't joined this channel/supergroup.
/// <para><c>See <a href="https://corefork.telegram.org/method/channels.editChannelNews" /> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class EditChannelNewsHandler(
    IChannelInputResolver channelInputResolver,
    IChannelAppService channelAppService,
    IPhotoAppService photoAppService,
    IQueryProcessor queryProcessor,
    IChatConverterService chatConverterService,
    IMongoDatabase mongoDatabase,
    IObjectMessageSender objectMessageSender)
    : RpcResultObjectHandler<MyTelegram.Schema.Channels.RequestEditChannelNews, MyTelegram.Schema.IUpdates>
{
    public const string CollectionName = "user_channel_news";

    protected override async Task<MyTelegram.Schema.IUpdates> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Channels.RequestEditChannelNews obj)
    {
        var channelId = await channelInputResolver.ResolveChannelIdAsync(input, obj.Channel);
        var channelReadModel = await channelAppService.GetAsync((long?)channelId);
        if (channelReadModel == null || channelReadModel.IsDeleted)
        {
            RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
        }

        if (await channelAppService.SendRpcErrorIfNoReadAccessAsync(input, channelReadModel!))
        {
            return null!;
        }

        var collection = mongoDatabase.GetCollection<BsonDocument>(CollectionName);
        var docId = $"{input.UserId}:{channelId}";
        var document = new BsonDocument
        {
            ["_id"] = docId,
            ["user_id"] = input.UserId,
            ["channel_id"] = channelId,
            ["in_news"] = obj.News,
            ["date"] = CurrentDate,
            ["updated_at"] = DateTime.UtcNow
        };

        await collection.ReplaceOneAsync(
            Builders<BsonDocument>.Filter.Eq("_id", docId),
            document,
            new ReplaceOptions { IsUpsert = true });

        var photoReadModel = await photoAppService.GetAsync(channelReadModel!.PhotoId);
        var channelMemberReadModel =
            await queryProcessor.ProcessAsync(new GetChannelMemberByUserIdQuery(channelId, input.UserId));
        var chat = await chatConverterService.ToChannelResponseAsync(
            input,
            channelReadModel,
            photoReadModel,
            channelMemberReadModel,
            channelMemberReadModel == null || channelMemberReadModel.Left);

        if (chat is TChannel tChannel)
        {
            tChannel.InNews = obj.News;
        }

        var update = new TUpdateChannel { ChannelId = channelId };

        // Push a session-agnostic channel invalidation to the user's other sessions (avoiding leaking
        // the caller session's AccessHash inside the Chat constructor).
        var pushUpdates = new TUpdates
        {
            Updates = new TVector<IUpdate> { update },
            Chats = new TVector<IChat>(),
            Users = new TVector<IUser>(),
            Date = CurrentDate,
            Seq = 0
        };

        await objectMessageSender.PushMessageToPeerAsync(
            input.UserId.ToUserPeer(),
            pushUpdates,
            excludeAuthKeyId: input.PermAuthKeyId);

        return new TUpdates
        {
            Updates = new TVector<IUpdate> { update },
            Chats = new TVector<IChat> { chat },
            Users = new TVector<IUser>(),
            Date = CurrentDate,
            Seq = 0
        };
    }
}
