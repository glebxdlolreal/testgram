using EventFlow.Exceptions;
using MyTelegram.Domain.Aggregates.UserConfig;
using MyTelegram.Messenger.Extensions;
using MyTelegram.Messenger.Helpers;
using MyTelegram.Messenger.Services.Impl;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;
/// <summary>
/// React to message.
/// Possible errors
/// Code Type Description
/// 403 ANONYMOUS_REACTIONS_DISABLED Sorry, anonymous administrators cannot leave reactions or participate in polls.
/// 400 CUSTOM_REACTIONS_TOO_MANY Too many custom reactions were specified.
/// 400 MSG_ID_INVALID Invalid message ID provided.
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// 403 PREMIUM_ACCOUNT_REQUIRED A premium account is required to execute this action.
/// 400 REACTIONS_TOO_MANY The message already has exactly reactions_uniq_max reaction emojis.
/// 400 REACTION_INVALID The specified reaction is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.sendReaction"/> </c></para>
/// </summary>
internal sealed class SendReactionHandler(
    ICommandBus commandBus,
    IMessageAppService messageAppService,
    IAccessHashHelper2 accessHashHelper,
    IFromMessagePeerResolver fromMessageResolver,
    IQueryProcessor queryProcessor,
    IPeerHelper peerHelper,
    IUserAppService userAppService,
    IChannelAppService channelAppService,
    IAppConfigHelper appConfigHelper,
    IReactionListAppService reactionList,
    IObjectMessageSender objectMessageSender)
    : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestSendReaction, MyTelegram.Schema.IUpdates>
{
    protected override async Task<MyTelegram.Schema.IUpdates> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Messages.RequestSendReaction obj)
    {
        var peer = peerHelper.GetPeer(obj.Peer, input.UserId);

        // For private chats, OwnerPeerId is the current user
        var ownerPeerId = peer.PeerType == PeerType.Channel ? peer.PeerId : input.UserId;
        if (peer.PeerType == PeerType.Channel)
        {
            if (obj.Peer is TInputPeerChannelFromMessage ch)
                await fromMessageResolver.ResolveChannelIdAsync(input, ch.Peer, ch.MsgId, ch.ChannelId);
            else
                await accessHashHelper.CheckAccessHashAsync(input, obj.Peer);
            var membershipChannel = await channelAppService.GetAsync((long?)peer.PeerId);
            if (membershipChannel == null)
            {
                RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
            }

            // Reacting writes into the channel's message and is broadcast to members, so it requires
            // membership. GetPeer validates no access hash; resolve membership explicitly.
            if (await channelAppService.SendRpcErrorIfNotChannelMemberAsync(input, membershipChannel!))
            {
                return null!;
            }
            if (obj.Reaction is { Count: > 0 })
                await BannedRightsHelper.CheckReactionsAsync(queryProcessor, membershipChannel!, input.UserId, CurrentDate);
        }

        var messageReadModel = await queryProcessor.ProcessAsync(new GetMessageByPeerIdAndMessageIdQuery(ownerPeerId, obj.MsgId)) as MessageReadModel;
        if (messageReadModel == null ||
            (peer.PeerType is PeerType.User or PeerType.Self && messageReadModel.ToPeerId != peer.PeerId))
        {
            RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
        }

        var previousOwnReactions = messageReadModel!.RecentReactions2?
            .Where(r => r.SenderUserId == input.UserId && r.Reaction is not TReactionPaid)
            .Select(r => r.Reaction)
            .ToList() ?? [];

        var newUserReactions = ParseRequestedReactions(obj);
        var added = newUserReactions.ExceptBy(
            previousOwnReactions.Select(SavedReactionTagAppService.GetCanonicalKey),
            SavedReactionTagAppService.GetCanonicalKey).ToList();
        var isSavedMessages = SavedMessagesHelper.IsSavedMessagesPeer(peer, input.UserId);
        await ValidateAsync(input, peer, isSavedMessages, messageReadModel!, added, newUserReactions);

        // Clearing reactions must still work after losing access to the selected channel.
        var sender = newUserReactions.Count == 0 ? null
            : await messageAppService.GetDefaultSendAsAsync(input.UserId, peer, rejectInvalid: true);
        var ownReactions = newUserReactions.Select(r => (r switch
        {
            TReactionEmoji emoji => new Reaction(input.UserId, emoji.Emoticon, null, CurrentDate, obj.Big),
            TReactionCustomEmoji custom => new Reaction(input.UserId, null, custom.DocumentId, CurrentDate, obj.Big),
            _ => throw new InvalidOperationException("Unsupported reaction type")
        }) with { SendAsChannelId = sender?.PeerType == PeerType.Channel ? sender.PeerId : null }).ToList();

        var otherMessageId = 0;
        if (!isSavedMessages && peer.PeerType == PeerType.User)
        {
            if (messageReadModel.Out)
            {
                var copies = await queryProcessor.ProcessAsync(new GetReplyToMsgIdListQuery(peer, input.UserId, obj.MsgId));
                otherMessageId = copies?.FirstOrDefault(copy => copy.UserId == peer.PeerId)?.MessageId ?? 0;
            }
            else
            {
                otherMessageId = messageReadModel.SenderMessageId;
            }
        }

        await PublishReactionsAsync(MessageId.Create(ownerPeerId, obj.MsgId), input, ownReactions);
        if (otherMessageId > 0)
        {
            await PublishReactionsAsync(MessageId.Create(peer.PeerId, otherMessageId), input, ownReactions);
        }

        // Saved Messages tags must not pollute recent_reactions (matches TDLib MessagesManager).
        if (!isSavedMessages && obj.AddToRecent && added.Count > 0)
        {
            await UpdateRecentReactionsAsync(input, added);
        }

        return null!;
    }

    private static List<IReaction> ParseRequestedReactions(MyTelegram.Schema.Messages.RequestSendReaction obj)
    {
        var reactions = new List<IReaction>();
        if (obj.Reaction == null)
        {
            return reactions;
        }

        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var reaction in obj.Reaction)
        {
            switch (reaction)
            {
                case TReactionEmoji emoji:
                    if (string.IsNullOrEmpty(emoji.Emoticon))
                    {
                        RpcErrors.RpcErrors400.ReactionEmpty.ThrowRpcError();
                    }

                    if (seenKeys.Add(SavedReactionTagAppService.GetCanonicalKey(emoji)))
                    {
                        reactions.Add(emoji);
                    }
                    break;
                case TReactionCustomEmoji custom:
                    if (custom.DocumentId <= 0)
                    {
                        RpcErrors.RpcErrors400.ReactionInvalid.ThrowRpcError();
                    }

                    if (seenKeys.Add(SavedReactionTagAppService.GetCanonicalKey(custom)))
                    {
                        reactions.Add(custom);
                    }
                    break;
                case TReactionEmpty:
                    // reactionEmpty inside the vector means "remove all", handled by an empty list.
                    break;
                default:
                    RpcErrors.RpcErrors400.ReactionInvalid.ThrowRpcError();
                    break;
            }
        }

        return reactions;
    }

    /// <summary>
    /// Enforces the client configuration limits documented at
    /// https://corefork.telegram.org/api/config#client-configuration plus the per-chat reaction whitelist.
    /// </summary>
    private async Task ValidateAsync(IRequestInput input, Peer peer, bool isSavedMessages, MessageReadModel messageReadModel,
        List<IReaction> added, List<IReaction> newUserReactions)
    {
        if (added.Count == 0)
        {
            return;
        }

        var user = await userAppService.GetAsync(input.UserId);
        if (user == null)
        {
            RpcErrors.RpcErrors400.UserIdInvalid.ThrowRpcError();
        }

        var isPremium = user!.Premium;

        if (isSavedMessages && !isPremium)
        {
            RpcErrors.RpcErrors403.PremiumAccountRequired.ThrowRpcError();
        }

        var userMax = isPremium
            ? appConfigHelper.GetInt32Value("reactions_user_max_premium", 3)
            : appConfigHelper.GetInt32Value("reactions_user_max_default", 1);
        if (newUserReactions.Count > userMax)
        {
            if (!isPremium)
            {
                RpcErrors.RpcErrors403.PremiumAccountRequired.ThrowRpcError();
            }

            RpcErrors.RpcErrors400.ReactionsTooMany.ThrowRpcError();
        }

        var customReactions = newUserReactions.OfType<TReactionCustomEmoji>().ToList();
        if (customReactions.Count > 0 && !isPremium)
        {
            RpcErrors.RpcErrors403.PremiumAccountRequired.ThrowRpcError();
        }

        if (customReactions.Count > userMax)
        {
            RpcErrors.RpcErrors400.CustomReactionsTooMany.ThrowRpcError();
        }

        if (!await reactionList.AreKnownEmoticonsAsync(added.OfType<TReactionEmoji>().Select(r => r.Emoticon)))
        {
            RpcErrors.RpcErrors400.ReactionInvalid.ThrowRpcError();
        }

        if (!await reactionList.AreCustomEmojiAsync(added.OfType<TReactionCustomEmoji>().Select(r => r.DocumentId)))
        {
            RpcErrors.RpcErrors400.DocumentInvalid.ThrowRpcError();
        }

        await ValidateChatWhitelistAsync(input, peer, added, added.Any(r => r is TReactionCustomEmoji));
        ValidateUniqueReactionLimit(input, messageReadModel, newUserReactions);
    }

    private async Task ValidateChatWhitelistAsync(IRequestInput input, Peer peer, List<IReaction> newUserReactions,
        bool hasCustomReactions)
    {
        if (peer.PeerType != PeerType.Channel)
        {
            return;
        }

        var channel = await channelAppService.GetAsync(peer.PeerId);
        if (channel == null)
        {
            RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
        }

        // Anonymous administrators have no peer to attribute the reaction to.
        var admin = channel!.AdminList?.FirstOrDefault(p => p.UserId == input.UserId);
        if (admin?.AdminRights?.Anonymous == true)
        {
            RpcErrors.RpcErrors403.AnonymousReactionsDisabled.ThrowRpcError();
        }

        var channelFull = await channelAppService.GetChannelFullAsync(peer.PeerId);
        if (channelFull == null)
        {
            return;
        }

        switch (channelFull.ReactionType)
        {
            // Not explicitly configured: everything is allowed, matching ChannelFullMapper.
            case ReactionType.ReactionNone:
                return;

            case ReactionType.ReactionAll:
                if (hasCustomReactions && !channelFull.AllowCustomReaction)
                {
                    RpcErrors.RpcErrors400.ReactionInvalid.ThrowRpcError();
                }

                return;

            case ReactionType.ReactionSome:
            {
                // Custom emoji are never part of a chatReactionsSome whitelist.
                if (hasCustomReactions)
                {
                    RpcErrors.RpcErrors400.ReactionInvalid.ThrowRpcError();
                }

                var allowed = channelFull.AvailableReactions;
                foreach (var reaction in newUserReactions.OfType<TReactionEmoji>())
                {
                    var emoji = ReactionKey.Normalize(reaction.Emoticon);
                    if (allowed == null || !allowed.Any(value => ReactionKey.Normalize(value) == emoji))
                    {
                        RpcErrors.RpcErrors400.ReactionInvalid.ThrowRpcError();
                    }
                }

                return;
            }
        }
    }

    private void ValidateUniqueReactionLimit(IRequestInput input, MessageReadModel messageReadModel,
        List<IReaction> newUserReactions)
    {
        var uniqMax = appConfigHelper.GetInt32Value("reactions_uniq_max", 11);

        // Count distinct reactions that will remain on the message: everyone else's, plus ours.
        var reactionIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var existing in messageReadModel.RecentReactions2 ?? [])
        {
            if (existing.SenderUserId == input.UserId && existing.Reaction is not TReactionPaid)
            {
                // Our own non-paid reactions are being replaced by this request.
                continue;
            }

            reactionIds.Add(existing.Reaction.GetReactionKey());
        }

        foreach (var reaction in newUserReactions)
        {
            reactionIds.Add(reaction.GetReactionKey());
        }

        if (reactionIds.Count > uniqMax)
        {
            RpcErrors.RpcErrors400.ReactionsTooMany.ThrowRpcError();
        }
    }

    private async Task PublishReactionsAsync(MessageId messageId, IRequestInput input, List<Reaction> ownReactions)
    {
        try
        {
            await commandBus.PublishAsync(new UpdateMessageReactionsCommand(messageId, input.ToRequestInfo(), input.UserId, ownReactions));
        }
        catch (DomainError)
        {
            RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
        }
    }

    private async Task UpdateRecentReactionsAsync(IRequestInput input, List<IReaction> newUserReactions)
    {
        const string key = ReactionConfigHelper.RecentKey;
        var recentConfig = await queryProcessor.ProcessAsync(new GetUserConfigByKeyQuery(input.UserId, key));
        var recent = newUserReactions.AsEnumerable().Reverse()
            .Concat(ReactionConfigHelper.ReadRecent(recentConfig?.Value))
            .DistinctBy(SavedReactionTagAppService.GetCanonicalKey)
            .Take(ReactionConfigHelper.RecentLimit)
            .Select(ReactionConfigHelper.Encode);
        var value = string.Join(',', recent);
        if (recentConfig?.Value == value)
        {
            return;
        }

        var configId = UserConfigId.Create(input.UserId, key);
        await commandBus.PublishAsync(new UpdateUserConfigCommand(configId, input.ToRequestInfo(), input.UserId, key, value));

        // Tell the user's other sessions the recent list changed.
        var updates = new TUpdates
        {
            Updates = new TVector<IUpdate>(new TUpdateRecentReactions()),
            Users = new TVector<IUser>(),
            Chats = new TVector<IChat>(),
            Date = CurrentDate,
            Seq = 0
        };
        await objectMessageSender.PushMessageToPeerAsync(new Peer(PeerType.User, input.UserId), updates,
            excludeAuthKeyId: input.PermAuthKeyId);
    }
}
