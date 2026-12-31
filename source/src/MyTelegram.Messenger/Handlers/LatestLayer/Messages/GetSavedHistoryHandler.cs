using MyTelegram.Messenger.Services.Hashing;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

internal sealed class GetSavedHistoryHandler(
    IMessageAppService messageAppService,
    IQueryProcessor queryProcessor,
    IPeerHelper peerHelper,
    IAccessHashHelper2 accessHashHelper,
    IChannelAppService channelAppService,
    ISavedDialogAppService savedDialogAppService,
    IGetHistoryConverterService getHistoryConverterService) : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestGetSavedHistory, MyTelegram.Schema.Messages.IMessages>
{
    protected override async Task<MyTelegram.Schema.Messages.IMessages> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Messages.RequestGetSavedHistory obj)
    {
        if (obj.ParentPeer != null)
        {
            await accessHashHelper.CheckAccessHashAsync(input, obj.ParentPeer);
            await accessHashHelper.CheckAccessHashAsync(input, obj.Peer);
            var monoforumPeer = peerHelper.GetPeer(obj.ParentPeer, input.UserId);
            var topicPeer = peerHelper.GetPeer(obj.Peer, input.UserId);
            var monoforumReadModel = await queryProcessor.ProcessAsync(new GetChannelByIdQuery(monoforumPeer.PeerId));
            if (monoforumReadModel == null || !monoforumReadModel.IsMonoforum || topicPeer == null)
            {
                RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
            }

            // The topic peer is client-supplied: without this check any user could name a third party
            // and read that person's private conversation with the channel.
            await MonoforumAccessHelper.EnsureCanReadTopicAsync(
                monoforumReadModel!, topicPeer, input.UserId, channelAppService);

            var r = await messageAppService.GetHistoryAsync(new GetHistoryInput
            {
                OwnerPeerId = monoforumPeer.PeerId,
                SelfUserId = input.UserId,
                AddOffset = obj.AddOffset,
                Limit = obj.Limit,
                MaxId = obj.MaxId,
                MinId = obj.MinId,
                OffsetId = obj.OffsetId,
                OffsetDate = obj.OffsetDate,
                Peer = monoforumPeer,
                SavedPeerId = topicPeer
            });
            return await getHistoryConverterService.ToMessagesResponseAsync(input, r);
        }

        if (obj.Peer is TInputPeerEmpty)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        await accessHashHelper.CheckAccessHashAsync(input, obj.Peer);
        var savedPeer = peerHelper.GetPeer(obj.Peer, input.UserId);
        if (savedPeer == null || savedPeer.PeerType == PeerType.Empty)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        var normalizedPeer = SavedMessagesHelper.NormalizeSavedPeer(savedPeer!, input.UserId);
        var page = await savedDialogAppService.GetSavedHistoryAsync(
            input.UserId,
            normalizedPeer,
            obj.OffsetId,
            obj.OffsetDate,
            obj.AddOffset,
            obj.Limit,
            obj.MaxId,
            obj.MinId);

        if (obj.Hash != 0)
        {
            var hash = VectorHashHelper.ComputeHash(page.MessageIds.Select(id => (long)id));
            if (obj.Hash == hash)
            {
                return new TMessagesNotModified { Count = page.TotalCount };
            }
        }

        if (page.MessageIds.Count == 0)
        {
            return new TMessages
            {
                Chats = new TVector<IChat>(),
                Messages = new TVector<IMessage>(),
                Users = new TVector<IUser>(),
                Topics = new TVector<IForumTopic>()
            };
        }

        var loaded = await queryProcessor.ProcessAsync(new GetMessagesQuery(
            input.UserId,
            MessageType.Unknown,
            null,
            page.MessageIds,
            0,
            page.MessageIds.Count,
            null,
            null,
            input.UserId,
            0));

        var byId = loaded.ToDictionary(m => m.MessageId);
        var orderedMessages = page.MessageIds
            .Where(byId.ContainsKey)
            .Select(id => byId[id])
            .ToList();

        var extraUsers = new HashSet<long> { input.UserId };
        var extraChannels = new HashSet<long>();
        if (normalizedPeer.PeerType == PeerType.Channel)
        {
            extraChannels.Add(normalizedPeer.PeerId);
        }
        else if (normalizedPeer.PeerType is PeerType.User or PeerType.Self)
        {
            extraUsers.Add(normalizedPeer.PeerId);
        }

        var output = await messageAppService.BuildMessageOutputAsync(
            input.UserId,
            orderedMessages,
            orderedMessages.Count + 1,
            extraUsers,
            extraChannels,
            hasMoreData: false);

        var converted = await getHistoryConverterService.ToMessagesResponseAsync(input, output);
        var (messageList, chatList, userList) = GetSavedDialogsHandler.ExtractMessages(converted);

        if (page.HasMore || page.TotalCount > messageList.Count)
        {
            return new TMessagesSlice
            {
                Count = page.TotalCount,
                Inexact = false,
                Messages = [.. messageList],
                Chats = [.. chatList],
                Users = [.. userList],
                Topics = new TVector<IForumTopic>()
            };
        }

        return new TMessages
        {
            Messages = [.. messageList],
            Chats = [.. chatList],
            Users = [.. userList],
            Topics = new TVector<IForumTopic>()
        };
    }
}
