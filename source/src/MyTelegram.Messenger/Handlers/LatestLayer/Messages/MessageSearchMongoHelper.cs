using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.Impl;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

internal static class MessageSearchMongoHelper
{
    public static (Peer Peer, Peer? SavedPeer, long OwnerPeerId) ResolveScope(
        IPeerHelper peerHelper,
        IRequestInput input,
        IInputPeer peer,
        IInputPeer? savedPeerId)
    {
        var resolvedPeer = peerHelper.GetPeer(peer, input.UserId);
        var resolvedSavedPeer = savedPeerId == null ? null : peerHelper.GetPeer(savedPeerId, input.UserId);
        var ownerPeerId = resolvedPeer.PeerType == PeerType.Channel ? resolvedPeer.PeerId : input.UserId;
        return (resolvedPeer, resolvedSavedPeer, ownerPeerId);
    }

    /// <summary>
    /// For a channel scope, verifies the caller is a member before any count/position/calendar query
    /// runs. <see cref="ResolveScope"/> derives <c>OwnerPeerId</c> from the client-supplied peer and
    /// <see cref="IPeerHelper.GetPeer"/> does not validate the access hash, so without this gate these
    /// read paths return message counts and dates for private channels the caller never joined —
    /// the same leak messages.getHistory already blocks. Returns true when an RPC error was sent.
    /// </summary>
    public static async Task<bool> SendRpcErrorIfNotVisibleAsync(
        IPeerHelper peerHelper,
        IChannelAppService channelAppService,
        IRequestInput input,
        IInputPeer peerInput)
    {
        var peer = peerHelper.GetPeer(peerInput, input.UserId);
        if (peer.PeerType != PeerType.Channel)
        {
            return false;
        }

        var channelReadModel = await channelAppService.GetAsync((long?)peer.PeerId);
        if (channelReadModel == null)
        {
            RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
        }

        return await channelAppService.SendRpcErrorIfNotChannelMemberAsync(input, channelReadModel!);
    }

    public static FilterDefinition<BsonDocument> BuildFilter(
        IRequestInput input,
        IPeerHelper peerHelper,
        IInputPeer peerInput,
        IInputPeer? savedPeerInput,
        int? topMsgId,
        IMessagesFilter? filter,
        int? offsetId = null,
        int? offsetDate = null)
    {
        var builder = Builders<BsonDocument>.Filter;
        var (peer, savedPeer, ownerPeerId) = ResolveScope(peerHelper, input, peerInput, savedPeerInput);
        var isSavedMessages = SavedMessagesHelper.IsSavedMessagesPeer(peer, input.UserId);
        var filterDef = isSavedMessages
            ? SavedDialogAppService.BuildSavedMessagesMongoFilter(input.UserId)
            : builder.And(
                builder.Eq("OwnerPeerId", ownerPeerId),
                builder.Ne("IsQuickReplyMessage", true),
                // Enums are persisted as their numeric value, not as their name.
                builder.Eq("ToPeerType", (int)peer.PeerType),
                builder.Eq("ToPeerId", peer.PeerId)
            );

        if (savedPeer != null)
        {
            var normalizedSaved = SavedMessagesHelper.NormalizeSavedPeer(savedPeer, input.UserId);
            if (isSavedMessages)
            {
                var explicitMatch = normalizedSaved.PeerType == PeerType.User && normalizedSaved.PeerId == input.UserId
                    ? builder.And(
                        builder.In("SavedPeerId.PeerType", new[] { (int)PeerType.User, (int)PeerType.Self }),
                        builder.Eq("SavedPeerId.PeerId", normalizedSaved.PeerId))
                    : builder.And(
                        builder.Eq("SavedPeerId.PeerType", (int)normalizedSaved.PeerType),
                        builder.Eq("SavedPeerId.PeerId", normalizedSaved.PeerId));

                FilterDefinition<BsonDocument> legacyNullMatch;
                if (normalizedSaved.PeerType == PeerType.User && normalizedSaved.PeerId == input.UserId)
                {
                    legacyNullMatch = builder.And(
                        builder.Eq("SavedPeerId", BsonNull.Value),
                        builder.Or(
                            builder.Eq("FwdHeader", BsonNull.Value),
                            builder.And(
                                builder.Eq("FwdHeader.SavedFromPeer", BsonNull.Value),
                                builder.Eq("FwdHeader.SavedFromName", BsonNull.Value),
                                builder.Or(
                                    builder.Ne("FwdHeader.FromId", BsonNull.Value),
                                    builder.Eq("FwdHeader.FromName", BsonNull.Value)))));
                }
                else if (normalizedSaved.PeerType == PeerType.User && normalizedSaved.PeerId == MyTelegramConsts.AnonymousUserId)
                {
                    legacyNullMatch = builder.And(
                        builder.Eq("SavedPeerId", BsonNull.Value),
                        builder.Ne("FwdHeader", BsonNull.Value),
                        builder.Eq("FwdHeader.SavedFromPeer", BsonNull.Value),
                        builder.Or(
                            builder.Ne("FwdHeader.SavedFromName", BsonNull.Value),
                            builder.And(
                                builder.Eq("FwdHeader.FromId", BsonNull.Value),
                                builder.Ne("FwdHeader.FromName", BsonNull.Value))));
                }
                else
                {
                    legacyNullMatch = builder.And(
                        builder.Eq("SavedPeerId", BsonNull.Value),
                        builder.Eq("FwdHeader.SavedFromPeer.PeerType", (int)normalizedSaved.PeerType),
                        builder.Eq("FwdHeader.SavedFromPeer.PeerId", normalizedSaved.PeerId));
                }

                filterDef &= builder.Or(explicitMatch, legacyNullMatch);
            }
            else
            {
                filterDef &= builder.Eq("SavedPeerId.PeerType", (int)normalizedSaved.PeerType);
                filterDef &= builder.Eq("SavedPeerId.PeerId", normalizedSaved.PeerId);
            }
        }
        else if (topMsgId.HasValue)
        {
            // A thread holds every message whose reply chain leads back to the root: a reply to a
            // comment carries the root in TopMsgId, while a direct reply to the root carries it in
            // ReplyToMsgId alone. Matching only one leg lost half the thread.
            // See https://corefork.telegram.org/api/threads
            filterDef &= builder.Or(
                builder.Eq("TopMsgId", topMsgId.Value),
                builder.Eq("ReplyToMsgId", topMsgId.Value));
        }

        if (offsetId.HasValue && offsetId.Value > 0)
        {
            filterDef &= builder.Lt("MessageId", offsetId.Value);
        }

        if (offsetDate.HasValue && offsetDate.Value > 0)
        {
            filterDef &= builder.Lte("Date", offsetDate.Value);
        }

        if (MessageFilterHelper.IsPinnedFilter(filter))
        {
            filterDef &= builder.Eq("Pinned", true);
        }
        else if (MessageFilterHelper.IsChatPhotosFilter(filter))
        {
            filterDef &= builder.Eq("MessageActionType", (int)MessageActionType.ChatEditPhoto);
        }
        else if (MessageFilterHelper.IsUrlFilter(filter))
        {
            filterDef &= builder.Or(
                builder.Eq("HasUrl", true),
                builder.Eq("MessageType", (int)MessageType.Url));
        }
        else
        {
            var messageTypes = MessageFilterHelper.GetMessageTypes(filter);
            if (messageTypes.Count > 0)
            {
                filterDef &= builder.In("MessageType", messageTypes.Select(p => (int)p));
            }
        }

        return filterDef;
    }

    public static long CalcHash(long hash, long id)
    {
        hash ^= hash >> 21;
        hash ^= hash << 35;
        hash ^= hash >> 4;
        return hash + id;
    }
}
