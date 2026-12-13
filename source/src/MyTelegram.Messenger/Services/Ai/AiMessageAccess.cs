using MyTelegram.Messenger.Handlers.LatestLayer.Messages;

namespace MyTelegram.Messenger.Services.Ai;

public interface IAiMessageAccess
{
    Task<(Peer Peer, List<IMessageReadModel> Messages)> ReadAsync(IRequestInput input, IInputPeer raw, IList<int> ids);
}

internal sealed class AiMessageAccess(IPeerHelper peers, IAccessHashHelper2 hashes, IFromMessagePeerResolver contexts,
    IChannelAppService channels, IQueryProcessor queries) : IAiMessageAccess, ITransientDependency
{
    internal static async Task<Peer> ResolvePeerAsync(IRequestInput input, IInputPeer raw, IPeerHelper peers,
        IAccessHashHelper2 hashes, IFromMessagePeerResolver contexts)
    {
        if (raw is TInputPeerUserFromMessage u) await contexts.ResolveUserIdAsync(input, u.Peer, u.MsgId, u.UserId);
        else if (raw is TInputPeerChannelFromMessage c) await contexts.ResolveChannelIdAsync(input, c.Peer, c.MsgId, c.ChannelId);
        else await hashes.CheckAccessHashAsync(input, raw);
        var peer = peers.GetPeer(raw, input.UserId);
        if (peer?.PeerType is not (PeerType.User or PeerType.Self or PeerType.Channel or PeerType.Chat))
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        return peer!;
    }

    public async Task<(Peer Peer, List<IMessageReadModel> Messages)> ReadAsync(IRequestInput input, IInputPeer raw, IList<int> ids)
    {
        var peer = await ResolvePeerAsync(input, raw, peers, hashes, contexts);
        bool ownTopic = false;
        if (peer.PeerType is PeerType.Channel or PeerType.Chat)
        {
            var channel = await channels.GetAsync((long?)peer.PeerId);
            if (channel == null || channel.IsDeleted || !await channels.HasReadAccessAsync(input.UserId, channel))
                RpcErrors.RpcErrors400.ChannelPrivate.ThrowRpcError();
            ownTopic = channel!.IsMonoforum && !await MonoforumAccessHelper.CanManageAllTopicsAsync(channel, input.UserId, channels);
        }
        if (ids.Count == 0 || ids.Any(id => id <= 0 || (peer.PeerType != PeerType.Channel && MessageRangeContext.CurrentRange?.Contains(id) == false)))
            RpcErrors.RpcErrors400.MsgIdInvalid.ThrowRpcError();
        var owner = peer.PeerType == PeerType.Channel ? peer.PeerId : input.UserId;
        var rows = await queries.ProcessAsync(new GetMessagesByIdListQuery(ids.Distinct().Select(id => MessageId.Create(owner, id).Value).ToList()));
        var byId = rows.ToDictionary(m => m.MessageId);
        List<IMessageReadModel> messages = [];
        foreach (var id in ids)
        {
            if (!byId.TryGetValue(id, out var m) || !Matches(m, owner, peer) || (ownTopic && !MonoforumAccessHelper.IsOwnTopic(m.SavedPeerId, input.UserId)))
                RpcErrors.RpcErrors400.MsgIdInvalid.ThrowRpcError();
            messages.Add(m!);
        }
        return (peer, messages);
    }

    internal static bool Matches(IMessageReadModel m, long owner, Peer peer) =>
        m.OwnerPeerId == owner && !m.IsQuickReplyMessage && m.ToPeerId == peer.PeerId &&
        (m.ToPeerType == peer.PeerType || (m.ToPeerType is PeerType.User or PeerType.Self && peer.PeerType is PeerType.User or PeerType.Self));
}
