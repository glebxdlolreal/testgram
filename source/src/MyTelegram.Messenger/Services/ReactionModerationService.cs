using EventFlow.Exceptions;
using MongoDB.Driver;
using MyTelegram.Messenger.Extensions;
using MyTelegram.Messenger.Services.Ai;

namespace MyTelegram.Messenger.Services;

public sealed class ReactionModerationService(IPeerHelper peers, IAccessHashHelper2 hashes,
    IFromMessagePeerResolver contexts, IChannelAppService channels, IChannelAdminRightsChecker admins,
    IQueryProcessor queries, IMongoDatabase database, ICommandBus commands) : ITransientDependency
{
    public async Task RemoveAsync(IRequestInput input, IInputPeer raw, IInputPeer participant, int? messageId)
    {
        var chat = await AiMessageAccess.ResolvePeerAsync(input, raw, peers, hashes, contexts);
        if (chat.PeerType != PeerType.Channel) RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        var channel = await channels.GetAsync((long?)chat.PeerId);
        if (channel == null || channel.IsDeleted || !await channels.IsChannelMemberAsync(input.UserId, chat.PeerId))
            RpcErrors.RpcErrors400.ChannelPrivate.ThrowRpcError();
        await admins.CheckAdminRightAsync(chat.PeerId, input.UserId, rights => rights.DeleteMessages);
        var target = await AiMessageAccess.ResolvePeerAsync(input, participant, peers, hashes, contexts);
        if (target.PeerType == PeerType.Self) target = new Peer(PeerType.User, input.UserId);
        if (target.PeerType is not (PeerType.User or PeerType.Channel) || target.PeerId <= 0)
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();

        async Task RemoveFromAsync(int id)
        {
            try
            {
                await commands.PublishAsync(new UpdateMessageReactionsCommand(MessageId.Create(chat.PeerId, id),
                    input.ToRequestInfo(), input.UserId, [], null, null, target, messageId == null));
            }
            catch (DomainError)
            {
                RpcErrors.RpcErrors400.MsgIdInvalid.ThrowRpcError();
            }
        }

        if (messageId is int single)
        {
            var message = await queries.ProcessAsync(new GetMessageByPeerIdAndMessageIdQuery(chat.PeerId, single));
            if (single <= 0 || message == null || !AiMessageAccess.Matches(message, chat.PeerId, chat))
                RpcErrors.RpcErrors400.MsgIdInvalid.ThrowRpcError();
            await RemoveFromAsync(single);
            return;
        }

        // RecentReactions2 stores the full projection. Recheck the visible peer on the aggregate
        // because a sender may have switched identities since this cursor was opened.
        var messages = database.GetCollection<MessageReadModel>("eventflow-messagereadmodel");
        var filter = Builders<MessageReadModel>.Filter;
        var affected = filter.Where(m => m.OwnerPeerId == chat.PeerId && m.ToPeerId == chat.PeerId &&
            !m.IsQuickReplyMessage) & filter.ElemMatch(m => m.RecentReactions2!,
            r => r.PeerId.PeerId == target.PeerId && r.PeerId.PeerType == target.PeerType);
        using var cursor = await messages.Find(affected, new FindOptions { BatchSize = 100 })
            .Project(m => m.MessageId).ToCursorAsync();
        while (await cursor.MoveNextAsync())
            foreach (var id in cursor.Current)
                await RemoveFromAsync(id);
    }
}
