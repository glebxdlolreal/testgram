using MongoDB.Driver;
using MyTelegram.Messenger.Extensions;
using MyTelegram.Messenger.Helpers;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>
/// Change the set of <a href="https://corefork.telegram.org/api/reactions">message reactions »</a> that
/// can be used in a certain group, supergroup or channel.
/// Possible errors
/// Code Type Description
/// 400 CHAT_ADMIN_REQUIRED You must be an admin in this chat to do this.
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// 400 REACTIONS_TOO_MANY Too many reactions were specified.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.setChatAvailableReactions"/> </c></para>
/// </summary>
internal sealed class SetChatAvailableReactionsHandler(
    ICommandBus commandBus,
    IQueryProcessor queryProcessor,
    IPeerHelper peerHelper,
    IChannelAdminRightsChecker channelAdminRightsChecker,
    IAccessHashHelper2 accessHashHelper,
    IFromMessagePeerResolver fromMessageResolver,
    IReactionListAppService reactionList,
    IBoostLevelCalculator boostLevelCalculator,
    IMongoDatabase mongoDatabase,
    IAppConfigHelper appConfigHelper) : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestSetChatAvailableReactions, MyTelegram.Schema.IUpdates>
{
    protected override async Task<IUpdates> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Messages.RequestSetChatAvailableReactions obj)
    {
        var peer = peerHelper.GetPeer(obj.Peer, input.UserId);
        if (peer.PeerType != PeerType.Channel)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        if (obj.Peer is TInputPeerChannelFromMessage from)
        {
            await fromMessageResolver.ResolveChannelIdAsync(input, from.Peer, from.MsgId, from.ChannelId);
        }
        else
        {
            await accessHashHelper.CheckAccessHashAsync(input, obj.Peer);
        }

        await channelAdminRightsChecker.CheckAdminRightAsync(peer.PeerId, input.UserId, r => r.ChangeInfo,
            RpcErrors.RpcErrors400.ChatAdminRequired);

        if (obj.ReactionsLimit is int limit && (limit < 1 || limit > appConfigHelper.GetInt32Value("reactions_uniq_max", 11)))
        {
            new RpcError(400, "LIMIT_PER_POST_INVALID").ThrowRpcError();
        }

        var channel = await queryProcessor.ProcessAsync(new GetChannelByIdQuery(peer.PeerId));
        var full = await queryProcessor.ProcessAsync(new GetChannelFullByIdQuery(peer.PeerId));
        if (channel == null || full == null)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        var (reactionType, availableReactions, allowCustom) = await ParseChatReactionsAsync(obj.AvailableReactions, channel!);

        // paid_enabled is optional: when the client omits it, keep whatever the channel had.
        if (obj.PaidEnabled == true && !appConfigHelper.GetBoolValue("stars_paid_reactions_available", true))
        {
            RpcErrors.RpcErrors400.ReactionsTooMany.ThrowRpcError();
        }
        var paidEnabled = obj.PaidEnabled ?? channel!.PaidReactionsEnabled;
        var prevReactions = ReactionConfigHelper.ToChatReactions(
            full!.ReactionType, full.AllowCustomReaction, full.AvailableReactions);
        var nextReactions = ReactionConfigHelper.ToChatReactions(reactionType, allowCustom, availableReactions);
        var listChanged = !SameReactions(prevReactions, nextReactions);
        if (!listChanged && paidEnabled == channel!.PaidReactionsEnabled &&
            (obj.ReactionsLimit == null || obj.ReactionsLimit == full.ReactionsLimit))
        {
            RpcErrors.RpcErrors400.ChatNotModified.ThrowRpcError();
        }

        var command = new SetAvailableReactionsCommand(
            ChannelId.Create(peer.PeerId),
            input.ToRequestInfo(),
            reactionType,
            availableReactions,
            allowCustom,
            paidEnabled,
            obj.ReactionsLimit);
        await commandBus.PublishAsync(command);

        if (listChanged)
        {
            await AdminLogHelper.LogChangeAvailableReactions(mongoDatabase, peer.PeerId, input.UserId,
                prevReactions, nextReactions);
        }

        // The updated channel is pushed by ChannelDomainEventHandler via updateChannel.
        return null!;
    }

    private static bool SameReactions(IChatReactions previous, IChatReactions next) => (previous, next) switch
    {
        (TChatReactionsNone, TChatReactionsNone) => true,
        (TChatReactionsAll a, TChatReactionsAll b) => a.AllowCustom == b.AllowCustom,
        (TChatReactionsSome a, TChatReactionsSome b) => a.Reactions.Select(r => r.GetReactionKey())
            .SequenceEqual(b.Reactions.Select(r => r.GetReactionKey())),
        _ => false
    };

    private async Task<(ReactionType, List<string>?, bool)> ParseChatReactionsAsync(
        IChatReactions chatReactions, IChannelReadModel channel)
    {
        switch (chatReactions)
        {
            case TChatReactionsAll all when !channel.Broadcast || !all.AllowCustom:
                return (ReactionType.ReactionAll, null, all.AllowCustom);
            case TChatReactionsNone:
                return (ReactionType.ReactionSome, [], false);
            case TChatReactionsSome some:
            {
                if (some.Reactions.Count > appConfigHelper.GetInt32Value("reactions_in_chat_max", 100))
                {
                    RpcErrors.RpcErrors400.ReactionsTooMany.ThrowRpcError();
                }

                var reactions = some.Reactions.DistinctBy(r => r.GetReactionKey()).ToList();
                var values = new List<string>(reactions.Count);
                foreach (var reaction in reactions)
                {
                    var value = ReactionConfigHelper.Encode(reaction);
                    if (value == null)
                    {
                        RpcErrors.RpcErrors400.ReactionInvalid.ThrowRpcError();
                    }

                    values.Add(value!);
                }

                await reactionList.ValidateEmoticonsAsync(reactions.OfType<TReactionEmoji>().Select(r => r.Emoticon));
                var customIds = reactions.OfType<TReactionCustomEmoji>().Select(r => r.DocumentId).ToList();
                if (!await reactionList.AreCustomEmojiAsync(customIds))
                {
                    RpcErrors.RpcErrors400.DocumentInvalid.ThrowRpcError();
                }

                if (channel.Broadcast && customIds.Count > 0 &&
                    customIds.Count > await boostLevelCalculator.GetLevelAsync(channel.ChannelId))
                {
                    RpcErrors.RpcErrors400.BoostsRequired.ThrowRpcError();
                }

                return (ReactionType.ReactionSome, values, false);
            }
            default:
                RpcErrors.RpcErrors400.ReactionInvalid.ThrowRpcError();
                return (ReactionType.ReactionNone, null, false);
        }
    }
}
