using MongoDB.Driver;
using MyTelegram.Messenger.Handlers.LatestLayer.Messages;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Updates;

/// <summary>
/// Returns the difference between the current state of updates of a certain channel and transmitted.
/// Possible errors
/// Code Type Description
/// 400 CHANNEL_INVALID The provided channel is invalid.
/// 406 CHANNEL_PRIVATE You haven't joined this channel/supergroup.
/// 403 CHANNEL_PUBLIC_GROUP_NA channel/supergroup not available.
/// 400 CHAT_NOT_MODIFIED No changes were made to chat information because the new information you passed is identical to the current information.
/// 403 CHAT_WRITE_FORBIDDEN You can't write in this chat.
/// 400 FROM_MESSAGE_BOT_DISABLED Bots can't use fromMessage min constructors.
/// 400 FROZEN_PARTICIPANT_MISSING The current account is <a href="https://corefork.telegram.org/api/auth#frozen-accounts">frozen</a>, and cannot access the specified peer.
/// 400 MSG_ID_INVALID Invalid message ID provided.
/// 500 NEED_DOC_INVALID
/// 400 PERSISTENT_TIMESTAMP_EMPTY Persistent timestamp empty.
/// 400 PERSISTENT_TIMESTAMP_INVALID Persistent timestamp invalid.
/// 500 PERSISTENT_TIMESTAMP_OUTDATED Channel internal replication issues, try again later (treat this like an RPC_CALL_FAIL).
/// 400 PINNED_DIALOGS_TOO_MUCH Too many pinned dialogs.
/// 400 RANGES_INVALID Invalid range provided.
/// 400 USER_BANNED_IN_CHANNEL You're banned from sending messages in supergroups/channels.
/// <para><c>See <a href="https://corefork.telegram.org/method/updates.getChannelDifference"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✔] [Anonymous ✖]
/// </remarks>
internal sealed class GetChannelDifferenceHandler(
    IMessageAppService messageAppService,
    IQueryProcessor queryProcessor,
    IAckCacheService ackCacheService,
    IDifferenceConverterService differenceConverterService,
    ILogger<GetChannelDifferenceHandler> logger,
    IChannelAppService channelAppService,
    MyTelegram.Messenger.Services.Pts.IChannelPtsAllocator channelPtsAllocator,
    IChatInvitePeekService chatInvitePeekService,
    MyTelegram.Messenger.Services.Bots.IBotGroupPrivacyFilter botGroupPrivacyFilter,
    IAccessHashHelper2? accessHashHelper = null,
    IPtsHelper? ptsHelper = null,
    IChatConverterService? chatConverterService = null,
    IUserConverterService? userConverterService = null,
    IMessageConverterService? messageConverterService = null,
    ICommandBus? commandBus = null,
    IMongoDatabase? mongoDatabase = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Updates.RequestGetChannelDifference, MyTelegram.Schema.Updates.IChannelDifference>
{
    private readonly ILogger<GetChannelDifferenceHandler> _logger = logger;

    protected override async Task<MyTelegram.Schema.Updates.IChannelDifference> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Updates.RequestGetChannelDifference obj)
    {
        var channelId = obj.Channel switch
        {
            TInputChannel inputChannel => inputChannel.ChannelId,
            TInputChannelFromMessage inputChannelFromMessage => inputChannelFromMessage.ChannelId,
            _ => 0L,
        };

        if (obj.Channel is TInputChannel tInputChannel && accessHashHelper != null)
        {
            await accessHashHelper.CheckAccessHashAsync(
                input, tInputChannel.ChannelId, tInputChannel.AccessHash, AccessHashType.Channel);
        }
        else if (obj.Channel is TInputChannelFromMessage channelFromMessage)
        {
            await ValidateSourceMessageAsync(input, channelFromMessage.Peer, channelFromMessage.MsgId);
        }

        // Validate channelMessagesFilter ranges upfront (400 RANGES_INVALID).
        TChannelMessagesFilter? messagesFilter = null;
        if (obj.Filter is TChannelMessagesFilter channelFilter)
        {
            if (channelFilter.Ranges == null || channelFilter.Ranges.Count == 0)
            {
                RpcErrors.RpcErrors400.RangesInvalid.ThrowRpcError();
            }

            foreach (var range in channelFilter.Ranges)
            {
                if (range.MinId <= 0 || range.MaxId < range.MinId)
                {
                    RpcErrors.RpcErrors400.RangesInvalid.ThrowRpcError();
                }
            }

            messagesFilter = channelFilter;
        }

        if (channelId != 0)
        {
            // Gate membership BEFORE reading any updates or messages.
            var membershipCheckChannel = await channelAppService.GetAsync((long?)channelId);
            if (membershipCheckChannel == null)
            {
                RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
            }

            if (await channelAppService.SendRpcErrorIfNoReadAccessAsync(input, membershipCheckChannel!))
            {
                return null!;
            }

            var channelMemberReadModel = await queryProcessor.ProcessAsync(new GetChannelMemberByUserIdQuery(channelId, input.UserId));
            var isChannelMember = channelMemberReadModel is { Left: false, Kicked: false };
            if (channelMemberReadModel != null && channelMemberReadModel.Kicked)
            {
                RpcErrors.RpcErrors403.ChannelPublicGroupNa.ThrowRpcError();
            }

            if (!isChannelMember &&
                membershipCheckChannel!.Broadcast &&
                string.IsNullOrEmpty(membershipCheckChannel.UserName) &&
                !await chatInvitePeekService.HasActivePeekAsync(input.UserId, channelId))
            {
                RpcErrors.RpcErrors400.ChannelPrivate.ThrowRpcError();
            }

            if (!isChannelMember && mongoDatabase != null && input.PermAuthKeyId != 0)
                await ChannelWatch.RegisterAsync(mongoDatabase, input, channelId);

            // An unpublished native reservation must not be acknowledged as a readable cursor.
            if (await channelPtsAllocator.GetReadablePtsCeilingAsync(channelId) != null)
            {
                return new MyTelegram.Schema.Updates.TChannelDifferenceEmpty
                {
                    Pts = obj.Pts, Final = false, Timeout = 1
                };
            }

            var limit = obj.Limit <= 0 ? MyTelegramConsts.DefaultPtsTotalLimit : obj.Limit;
            limit = Math.Min(limit, MyTelegramConsts.DefaultPtsTotalLimit);
            var pts = obj.Pts;

            // Honor obj.Force: when Force is false and the caller's pts is far behind the channel's
            // current pts (or pts <= 0), return channelDifferenceTooLong with the latest messages and
            // dialog snapshot so the client can reset its local channel pts cleanly.
            var currentChannelPts = membershipCheckChannel!.Pts;
            if (ptsHelper != null)
            {
                var channelPtsItem = await ptsHelper.GetPtsForUserAsync(channelId);
                currentChannelPts = Math.Max(currentChannelPts, channelPtsItem?.Pts ?? ptsHelper.GetCachedPts(channelId));
            }
            if (!obj.Force &&
                messagesFilter == null &&
                currentChannelPts > 0 &&
                (pts <= 0 || currentChannelPts - pts > MyTelegramConsts.DifferenceTooLongPtsGap))
            {
                return await BuildChannelDifferenceTooLongAsync(
                    input, membershipCheckChannel, channelMemberReadModel, currentChannelPts, limit);
            }

            var rows = await queryProcessor.ProcessAsync(new GetUpdatesQuery(input.UserId, channelId, pts, 0, limit + 1, input.PermAuthKeyId));
            var updatesReadModels = rows.Take(limit).ToList();
            var messageIds = updatesReadModels.Where(p => p.UpdatesType == UpdatesType.NewMessages).Select(p => p.MessageId ?? 0).ToList();
            if (messagesFilter != null)
            {
                messageIds = messagesFilter.ExcludeNewMessages
                    ? []
                    : messageIds.Where(id => IsInRanges(id, messagesFilter.Ranges)).ToList();
            }

            var users = updatesReadModels.SelectMany(p => p.Users ?? []).ToList();
            var chats = updatesReadModels.SelectMany(p => p.Chats ?? []).ToList();
            chats.Add(channelId);
            // Add monoforum so client can cache it
            var channelReadModel = await channelAppService.GetAsync(channelId);
            if (channelReadModel?.LinkedMonoforumId.HasValue == true)
            {
                chats.Add(channelReadModel.LinkedMonoforumId.Value);
            }

            var dto = await messageAppService.GetChannelDifferenceAsync(
                new GetDifferenceInput(input.UserId, channelId, obj.Pts, limit, messageIds, users, chats));

            if (messagesFilter != null)
            {
                dto.MessageList = messagesFilter.ExcludeNewMessages
                    ? []
                    : dto.MessageList.Where(m => IsInRanges(m.MessageId, messagesFilter.Ranges)).ToList();
            }

            // A bot in group privacy mode catches up on the same messages it is pushed live.
            if (channelMemberReadModel is { IsBot: true } && channelReadModel != null)
            {
                dto.MessageList = await botGroupPrivacyFilter.FilterForBotAsync(input.UserId, channelReadModel,
                    channelMemberReadModel, dto.MessageList);
            }

            var maxPts = obj.Pts;
            if (updatesReadModels.Count > 0)
            {
                maxPts = updatesReadModels.Max(p => p.Pts);
            }

            var allUpdateList = StoredUpdateNormalizer.Normalize(
                updatesReadModels.Where(p => p.UpdatesType == UpdatesType.Updates).SelectMany(p => p.Updates ?? [])).ToList();

            await RestoreServiceMessagesAsync(input.UserId, channelId, allUpdateList);
            await StoredReactionUpdates.RefreshAsync(queryProcessor, input.UserId, allUpdateList);
            if (mongoDatabase != null) await StoredUpdateNormalizer.RefreshCraftAsync(mongoDatabase, allUpdateList);
            if (messagesFilter != null)
            {
                allUpdateList = FilterUpdatesByRanges(allUpdateList, messagesFilter);
            }

            if (channelMemberReadModel is { IsBot: true } && channelReadModel != null)
            {
                static int? EmbeddedId(IUpdate update) => update switch
                {
                    TUpdateNewChannelMessage added => added.Message.Id,
                    TUpdateEditChannelMessage edit => edit.Message.Id,
                    _ => null
                };
                var ids = allUpdateList.Select(EmbeddedId).OfType<int>().Distinct().ToList();
                if (ids.Count != 0)
                {
                    var messages = await queryProcessor.ProcessAsync(new GetMessagesByOwnerAndMessageIdListQuery(channelId, ids));
                    var allowed = await botGroupPrivacyFilter.FilterForBotAsync(input.UserId, channelReadModel, channelMemberReadModel, messages);
                    var visible = allowed.Select(m => m.MessageId).ToHashSet();
                    allUpdateList.RemoveAll(update => EmbeddedId(update) is int id && !visible.Contains(id));
                }
            }

            // Monoforum topic isolation: non-admins only receive messages and edits for their own topic.
            if (channelReadModel?.IsMonoforum == true &&
                !await MonoforumAccessHelper.CanManageAllTopicsAsync(channelReadModel, input.UserId, channelAppService))
            {
                dto.MessageList = dto.MessageList
                    .Where(m => m.SavedPeerId?.PeerId == input.UserId)
                    .ToList();
                allUpdateList = allUpdateList
                    .Where(u => IsAllowedMonoforumUpdateForUser(u, input.UserId))
                    .ToList();
            }

            // Recheck after materializing the response: a reservation may have begun during reads.
            if (await channelPtsAllocator.GetReadablePtsCeilingAsync(channelId) != null)
            {
                return new MyTelegram.Schema.Updates.TChannelDifferenceEmpty
                {
                    Pts = obj.Pts, Final = false, Timeout = 1
                };
            }

            var isFinal = rows.Count <= limit;
            if (dto.MessageList.Count == 0 && allUpdateList.Count == 0)
            {
                var emptyPts = updatesReadModels.Count > 0 && maxPts > obj.Pts
                    ? maxPts
                    : obj.Pts;
                return new MyTelegram.Schema.Updates.TChannelDifferenceEmpty
                {
                    Pts = emptyPts, Final = isFinal, Timeout = 30
                };
            }

            StoredUpdateNormalizer.RestoreChannelSends(input.UserId, updatesReadModels, allUpdateList);
            var r = differenceConverterService.ToChannelDifference(
                input, dto, isChannelMember, allUpdateList, maxPts, isFinal: isFinal);
            // A channel PTS never acknowledges the device stream.
            if (chatConverterService != null && r is MyTelegram.Schema.Updates.TChannelDifference channelDifference)
                await chatConverterService.ApplyChannelDecorationsAsync(input, channelDifference.Chats);
            return r;
        }

        RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
        return null!;
    }

    private async Task RestoreServiceMessagesAsync(long userId, long channelId, List<IUpdate> updates)
    {
        var incomplete = updates.Select(u => u switch
            {
                TUpdateNewChannelMessage n => n.Message as TMessageService,
                TUpdateEditChannelMessage e => e.Message as TMessageService,
                _ => null
            })
            .OfType<TMessageService>().Where(m => m.Action == null || m.PeerId == null).ToList();
        if (incomplete.Count == 0)
            return;

        var ids = incomplete.Select(m => m.Id).Distinct().Select(id => MessageId.Create(channelId, id).Value).ToList();
        var sources = (await queryProcessor.ProcessAsync(new GetMessagesByIdListQuery(ids)))
            .ToDictionary(m => m.MessageId);
        var unavailable = new HashSet<int>();
        foreach (var message in incomplete)
        {
            message.PeerId ??= new TPeerChannel { ChannelId = channelId };
            if (message.Action != null)
                continue;
            if (sources.TryGetValue(message.Id, out var source) &&
                (source.MessageAction != null || !string.IsNullOrEmpty(source.MessageActionData)) &&
                messageConverterService?.ToMessage(userId, source) is TMessageService restored)
            {
                message.Action = restored.Action;
                message.SavedPeerId ??= restored.SavedPeerId;
            }
            else
            {
                // A historic update can outlive its source message. The page still consumes its pts.
                unavailable.Add(message.Id);
            }
        }

        updates.RemoveAll(u => u switch
        {
            TUpdateNewChannelMessage { Message: TMessageService m } => m.Action == null && unavailable.Contains(m.Id),
            TUpdateEditChannelMessage { Message: TMessageService m } => m.Action == null && unavailable.Contains(m.Id),
            _ => false
        });
    }

    private async Task<MyTelegram.Schema.Updates.IChannelDifference> BuildChannelDifferenceTooLongAsync(
        IRequestInput input,
        IChannelReadModel channel,
        IChannelMemberReadModel? channelMember,
        int currentChannelPts,
        int limit)
    {
        var historyLimit = Math.Clamp(limit, 1, 100);
        var history = await messageAppService.GetHistoryAsync(new GetHistoryInput
        {
            OwnerPeerId = channel.ChannelId,
            SelfUserId = input.UserId,
            Peer = new Peer(PeerType.Channel, channel.ChannelId),
            Limit = historyLimit
        });

        if (history != null && channelMember is { IsBot: true })
            history.MessageList = await botGroupPrivacyFilter.FilterForBotAsync(input.UserId, channel, channelMember, history.MessageList);
        if (history != null && channel.IsMonoforum &&
            !await MonoforumAccessHelper.CanManageAllTopicsAsync(channel, input.UserId, channelAppService))
            history.MessageList = history.MessageList.Where(m => m.SavedPeerId?.PeerId == input.UserId).ToList();

        var messages = history != null && messageConverterService != null
            ? messageConverterService.ToMessageList(
                input.UserId,
                history.MessageList,
                history.PollList,
                history.ChosenPollOptions,
                history.UserReactionList)
            : [];

        var chats = history != null && chatConverterService != null
            ? await chatConverterService.ToChannelListResponseAsync(
                input,
                history.ChannelList,
                history.PhotoList,
                history.ChannelMemberList,
                history.JoinedChannelIdList)
            : [];

        var users = history != null && userConverterService != null
            ? userConverterService.ToUserList(
                input,
                history.UserList,
                history.PhotoList,
                history.ContactList,
                history.PrivacyList)
            : [];

        var topMessageId = history?.MessageList.Count > 0
            ? history.MessageList.Max(m => m.MessageId)
            : channel.TopMessageId;

        var stored = await queryProcessor.ProcessAsync(new GetDialogByIdQuery(
            DialogId.Create(input.UserId, PeerType.Channel, channel.ChannelId).Value));
        var dialog = new TDialog
        {
            Peer = new TPeerChannel { ChannelId = channel.ChannelId },
            TopMessage = topMessageId,
            ReadInboxMaxId = stored?.ReadInboxMaxId ?? 0,
            ReadOutboxMaxId = stored?.ReadOutboxMaxId ?? 0,
            UnreadCount = stored?.UnreadCount ?? 0,
            UnreadMentionsCount = stored?.UnreadMentionsCount ?? 0,
            UnreadReactionsCount = stored?.UnreadReactionsCount ?? 0,
            Pts = currentChannelPts,
            NotifySettings = new TPeerNotifySettings()
        };

        return new MyTelegram.Schema.Updates.TChannelDifferenceTooLong
        {
            Final = true,
            Timeout = 30,
            Dialog = dialog,
            Messages = new TVector<IMessage>(messages),
            Chats = new TVector<IChat>(chats),
            Users = new TVector<IUser>(users)
        };
    }

    private static List<IUpdate> FilterUpdatesByRanges(
        List<IUpdate> updates,
        TChannelMessagesFilter filter)
    {
        var filtered = new List<IUpdate>(updates.Count);
        foreach (var update in updates)
        {
            switch (update)
            {
                case TUpdateNewChannelMessage newMsg:
                    if (!filter.ExcludeNewMessages && newMsg.Message != null && IsInRanges(newMsg.Message.Id, filter.Ranges))
                    {
                        filtered.Add(newMsg);
                    }
                    break;

                case TUpdateEditChannelMessage editMsg:
                    if (editMsg.Message != null && IsInRanges(editMsg.Message.Id, filter.Ranges))
                    {
                        filtered.Add(editMsg);
                    }
                    break;

                case TUpdateDeleteChannelMessages delMsgs:
                    var matchingIds = delMsgs.Messages?.Where(id => IsInRanges(id, filter.Ranges)).ToList() ?? [];
                    if (matchingIds.Count > 0)
                    {
                        filtered.Add(new TUpdateDeleteChannelMessages
                        {
                            ChannelId = delMsgs.ChannelId,
                            Messages = new TVector<int>(matchingIds),
                            Pts = delMsgs.Pts,
                            PtsCount = delMsgs.PtsCount
                        });
                    }
                    break;

                case TUpdateChannelMessageViews viewsUpdate:
                    if (IsInRanges(viewsUpdate.Id, filter.Ranges))
                    {
                        filtered.Add(viewsUpdate);
                    }
                    break;

                default:
                    filtered.Add(update);
                    break;
            }
        }

        return filtered;
    }

    private static bool IsInRanges(int messageId, IEnumerable<IMessageRange> ranges)
    {
        foreach (var range in ranges)
        {
            if (messageId >= range.MinId && messageId <= range.MaxId)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsAllowedMonoforumUpdateForUser(IUpdate update, long userId)
    {
        IMessage? msg = update switch
        {
            TUpdateNewChannelMessage u => u.Message,
            TUpdateEditChannelMessage u => u.Message,
            _ => null
        };

        if (msg == null)
        {
            return true;
        }

        IPeer? savedPeer = msg switch
        {
            TMessage m => m.SavedPeerId,
            TMessageService ms => ms.SavedPeerId,
            _ => null
        };

        return savedPeer is TPeerUser peerUser && peerUser.UserId == userId;
    }

    private async Task ValidateSourceMessageAsync(IRequestInput input, IInputPeer peer, int messageId)
    {
        var ownerPeerId = GetOwnerPeerId(input, peer);
        if (ownerPeerId == null)
        {
            RpcErrors.RpcErrors400.MsgIdInvalid.ThrowRpcError();
        }

        var messageReadModel = await queryProcessor.ProcessAsync(new GetMessageByIdQuery(MessageId.Create(ownerPeerId.Value, messageId).Value));
        if (messageReadModel == null)
        {
            RpcErrors.RpcErrors400.MsgIdInvalid.ThrowRpcError();
        }
    }

    private static long? GetOwnerPeerId(IRequestInput input, IInputPeer peer) =>
        peer switch
        {
            TInputPeerChannel inputPeerChannel => inputPeerChannel.ChannelId,
            TInputPeerChat inputPeerChat => inputPeerChat.ChatId,
            TInputPeerUser or TInputPeerSelf => input.UserId,
            _ => null,
        };
}
