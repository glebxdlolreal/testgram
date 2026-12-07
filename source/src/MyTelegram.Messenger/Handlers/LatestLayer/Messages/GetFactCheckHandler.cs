using MongoDB.Bson;
using MongoDB.Driver;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;
/// <summary>
/// Fetch one or more <a href="https://corefork.telegram.org/api/factcheck">factchecks, see here »</a> for the full flow.
/// Possible errors
/// Code Type Description
/// 400 BOT_METHOD_INVALID This method can't be used by a bot.
/// 400 CHANNEL_PRIVATE You haven't joined this channel/supergroup.
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.getFactCheck"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetFactCheckHandler(
    IPeerHelper peerHelper,
    IAccessHashHelper2 accessHashHelper,
    IChannelAppService channelAppService,
    IChatInvitePeekService chatInvitePeekService,
    IQueryProcessor queryProcessor,
    IMongoDatabase mongoDatabase)
    : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestGetFactCheck, TVector<MyTelegram.Schema.IFactCheck>>
{
    protected override async Task<TVector<MyTelegram.Schema.IFactCheck>> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Messages.RequestGetFactCheck obj)
    {
        if (peerHelper.IsBotUser(input.UserId))
        {
            RpcErrors.RpcErrors400.BotMethodInvalid.ThrowRpcError();
        }

        await accessHashHelper.CheckAccessHashAsync(input, obj.Peer);
        var peer = peerHelper.GetPeer(obj.Peer, input.UserId);
        if (peer == null || peer.PeerType == PeerType.Empty)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        IChannelReadModel? channel = null;
        if (peer!.PeerType == PeerType.Channel)
        {
            channel = await channelAppService.GetAsync((long?)peer.PeerId);
            if (channel == null)
            {
                RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
            }

            if (channel!.IsDeleted)
            {
                RpcErrors.RpcErrors400.ChannelPrivate.ThrowRpcError();
            }

            var member = await queryProcessor.ProcessAsync(
                new GetChannelMemberByUserIdQuery(channel.ChannelId, input.UserId));
            if (member is { Kicked: true })
            {
                RpcErrors.RpcErrors400.ChannelPrivate.ThrowRpcError();
            }

            if (channel.Broadcast && string.IsNullOrEmpty(channel.UserName))
            {
                var isActiveMember = member is { Left: false, Kicked: false };
                if (!isActiveMember &&
                    channel.CreatorId != input.UserId &&
                    !await chatInvitePeekService.HasActivePeekAsync(input.UserId, channel.ChannelId))
                {
                    RpcErrors.RpcErrors400.ChannelPrivate.ThrowRpcError();
                }
            }
            else if (await channelAppService.SendRpcErrorIfNoReadAccessAsync(input, channel))
            {
                return null!;
            }
        }

        if (obj.MsgId == null || obj.MsgId.Count == 0)
        {
            return new TVector<IFactCheck>();
        }

        if (obj.MsgId.Count > FactCheckHelper.MaxGetFactCheckBatchSize)
        {
            RpcErrors.RpcErrors400.MsgIdInvalid.ThrowRpcError();
        }

        var distinctIds = obj.MsgId.Where(id => id > 0).Distinct().ToList();
        var resolvedByMsgId = await ResolveFactChecksAsync(input, peer, channel, distinctIds);

        // Strict positional 1:1 contract: TDLib drops the entire batch if result.Count != msg_id.Count,
        // and iOS/tdesktop/Android/tweb/telegram-tt map entries by index. Missing or deleted fact-checks
        // are returned as empty factCheck(hash=0, need_check=false) sentinels.
        var result = new TVector<IFactCheck>();
        foreach (var messageId in obj.MsgId)
        {
            if (resolvedByMsgId.TryGetValue(messageId, out var doc))
            {
                result.Add(FactCheckHelper.ToFactCheck(doc, needCheck: false));
            }
            else
            {
                result.Add(FactCheckHelper.CreateEmptyFactCheck());
            }
        }

        return result;
    }

    private async Task<Dictionary<int, BsonDocument>> ResolveFactChecksAsync(
        IRequestInput input,
        Peer peer,
        IChannelReadModel? channel,
        List<int> distinctIds)
    {
        var resolved = new Dictionary<int, BsonDocument>();
        if (distinctIds.Count == 0)
        {
            return resolved;
        }

        var ownerPeerId = peer.PeerType == PeerType.Channel ? peer.PeerId : input.UserId;

        if (peer.PeerType == PeerType.Channel)
        {
            var canManageAllMonoforumTopics = channel?.IsMonoforum != true ||
                await MonoforumAccessHelper.CanManageAllTopicsAsync(channel, input.UserId, channelAppService);

            if (channel?.IsMonoforum != true)
            {
                var directDocs = await FactCheckHelper.FindManyAsync(mongoDatabase, ownerPeerId, distinctIds);
                foreach (var doc in directDocs)
                {
                    var msgId = FactCheckHelper.GetInt32(doc, "MessageId");
                    if (msgId > 0)
                    {
                        resolved[msgId] = doc;
                    }
                }
            }

            var missingIds = distinctIds.Where(id => !resolved.ContainsKey(id)).ToList();
            if (missingIds.Count > 0)
            {
                var messages = await LoadMessagesAsync(ownerPeerId, missingIds, input.UserId);
                var eligibleMessages = channel?.IsMonoforum == true && !canManageAllMonoforumTopics
                    ? messages.Where(m => m.SavedPeerId?.PeerId == input.UserId).ToList()
                    : messages.ToList();

                await ResolveForwardedFactChecksAsync(eligibleMessages, resolved);
            }

            return resolved;
        }

        // Private chats, Saved Messages, and basic groups all live under OwnerPeerId = input.UserId;
        // verify every requested msg_id belongs to obj.Peer before resolving direct or forwarded fact-checks.
        var userMessages = await LoadMessagesAsync(ownerPeerId, distinctIds, input.UserId);
        var scopedMessages = userMessages.Where(m => BelongsToPeer(m, peer, input.UserId)).ToList();
        if (scopedMessages.Count == 0)
        {
            return resolved;
        }

        var scopedIds = scopedMessages.Select(m => m.MessageId).ToList();
        var directUserDocs = await FactCheckHelper.FindManyAsync(mongoDatabase, ownerPeerId, scopedIds);
        foreach (var doc in directUserDocs)
        {
            var msgId = FactCheckHelper.GetInt32(doc, "MessageId");
            if (msgId > 0)
            {
                resolved[msgId] = doc;
            }
        }

        var remainingMessages = scopedMessages.Where(m => !resolved.ContainsKey(m.MessageId)).ToList();
        if (remainingMessages.Count > 0)
        {
            await ResolveForwardedFactChecksAsync(remainingMessages, resolved);
        }

        return resolved;
    }

    private async Task<IReadOnlyCollection<IMessageReadModel>> LoadMessagesAsync(
        long ownerPeerId,
        List<int> messageIds,
        long selfUserId)
    {
        return await queryProcessor.ProcessAsync(new GetMessagesQuery(
            OwnerPeerId: ownerPeerId,
            MessageType: MessageType.Unknown,
            Q: null,
            MessageIdList: messageIds,
            ChannelHistoryMinId: 0,
            Limit: messageIds.Count,
            Offset: null,
            Peer: null,
            SelfUserId: selfUserId,
            Pts: 0));
    }

    private async Task ResolveForwardedFactChecksAsync(
        IReadOnlyCollection<IMessageReadModel> messages,
        Dictionary<int, BsonDocument> resolved)
    {
        var msgToSourceKey = new Dictionary<int, (long OwnerPeerId, int MessageId)>();
        foreach (var message in messages)
        {
            if (!FactCheckHelper.CanMessageHaveFactCheck(message))
            {
                continue;
            }

            if (FactCheckHelper.TryGetForwardedChannelPostKey(message.FwdHeader, out var sourceKey))
            {
                msgToSourceKey[message.MessageId] = sourceKey;
            }
        }

        if (msgToSourceKey.Count == 0)
        {
            return;
        }

        var sourceDocs = await FactCheckHelper.FindManyAsync(
            mongoDatabase,
            msgToSourceKey.Values.Distinct().ToList());
        var bySourceKey = new Dictionary<string, BsonDocument>(StringComparer.Ordinal);
        foreach (var doc in sourceDocs)
        {
            var key = FactCheckHelper.Key(
                FactCheckHelper.GetInt64(doc, "OwnerPeerId"),
                FactCheckHelper.GetInt32(doc, "MessageId"));
            bySourceKey[key] = doc;
        }

        foreach (var (msgId, sourceKey) in msgToSourceKey)
        {
            if (bySourceKey.TryGetValue(FactCheckHelper.Key(sourceKey.OwnerPeerId, sourceKey.MessageId), out var doc))
            {
                resolved[msgId] = doc;
            }
        }
    }

    private static bool BelongsToPeer(IMessageReadModel msg, Peer peer, long selfUserId)
    {
        if (peer.PeerType == PeerType.Self || (peer.PeerType == PeerType.User && peer.PeerId == selfUserId))
        {
            return msg.ToPeerId == selfUserId && msg.ToPeerType is PeerType.Self or PeerType.User;
        }

        return msg.ToPeerType == peer.PeerType && msg.ToPeerId == peer.PeerId;
    }
}
