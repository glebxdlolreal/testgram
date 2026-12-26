using System.Text;
using MyTelegram.Domain.Aggregates.UserConfig;
using MyTelegram.Messenger.Handlers.LatestLayer.Messages;
using MyTelegram.Messenger.Helpers;
using MyTelegram.Messenger.Services.Boosts;
using MyTelegram.Messenger.Services.Bots;
using MyTelegram.Messenger.Services.Business;
using MyTelegram.Messenger.Services.Channels;
using MyTelegram.Messenger.Services.Entities;
using MyTelegram.Messenger.Services.HistoryTTL;
using MyTelegram.Messenger.Services.Scheduled;
using MyTelegram.Messenger.Services.VideoProcessing;
using MyTelegram.Messenger.Services.WebPages;

namespace MyTelegram.Messenger.Services.Impl;

public class MessageAppService(
    MyTelegram.Messenger.Services.Bots.IUrlAuthService urlAuthService,
    IQueryProcessor queryProcessor,
    ICommandBus commandBus,
    IObjectMapper objectMapper,
    IPeerHelper peerHelper,
    IPhotoAppService photoAppService,
    IChannelAppService channelAppService,
    IUserAppService userAppService,
    IPrivacyAppService privacyAppService,
    IContactAppService contactAppService,
    IOffsetHelper offsetHelper,
	IDataEncryptionHelper dataEncryptionHelper,
    IOptionsMonitor<MyTelegramMessengerServerOptions> options,
    IIdGenerator idGenerator,
    IPrivateChatNoForwardsService privateChatNoForwardsService,
    IObjectMessageSender objectMessageSender,
    IScheduledMessageStore scheduledMessageStore,
    IVideoProcessingService videoProcessingService,
    IMessageEntityService messageEntityService,
    IQuickReplyService quickReplyService,
    IBoostService boostService,
    ISlowModeTracker slowModeTracker,
    IUserDefaultHistoryTtlStore? defaultHistoryTtlStore = null,
    IAppConfigHelper? appConfigHelper = null,
    MyTelegram.Messenger.Services.Bots.IBotForumMessageRouter? botForums = null,
    BotCommunication? communication = null)
    : BaseAppService, IMessageAppService, ITransientDependency
{
    /// <summary>
    /// A deleted account, a bot deleted through BotFather included, receives nothing:
    /// <c>400 INPUT_USER_DEACTIVATED</c>, as messages.sendMessage documents.
    /// See https://corefork.telegram.org/method/messages.sendMessage
    /// </summary>
    public async Task CheckRecipientNotDeletedAsync(long requestUserId, Peer toPeer)
    {
        var business = BusinessConnectionScope.CurrentBotId;
        var sender = business ?? requestUserId;
        if (toPeer.PeerType == PeerType.User && communication != null && BotCommunication.IsBot(toPeer.PeerId))
            await communication.CheckAccessAsync(toPeer.PeerId, sender);
        if (toPeer.PeerType == PeerType.User && BotCommunication.IsBot(sender) && BotCommunication.IsBot(toPeer.PeerId))
        {
            if (communication == null) new RpcError(400, "USER_BOT_TO_BOT_DISABLED").ThrowRpcError();
            await communication!.CheckPrivateAsync(sender, toPeer.PeerId, business.HasValue);
        }
        if (toPeer.PeerType != PeerType.User || toPeer.PeerId == requestUserId ||
            PeerKindHelper.IsSystemUserId(toPeer.PeerId))
        {
            return;
        }

        var recipient = await userAppService.GetAsync(toPeer.PeerId);
        if (recipient?.IsDeleted == true)
        {
            RpcErrors.RpcErrors400.InputUserDeactivated.ThrowRpcError();
        }
    }

    public async Task<bool> CanSendAsPeerAsync(long channelId, long userId)
    {
        var channelReadModel = await channelAppService.GetAsync(channelId);
        var canSendAsPeer = false;

        // Channel: signature: true and hasAdminRights: true and canWriteToChat: true
        if (channelReadModel is { Broadcast: true, Signatures: true })
        {
            var channelAdmin = channelReadModel.AdminList.FirstOrDefault(p => p.UserId == userId);
            if (channelReadModel.CreatorId == userId || (channelAdmin?.AdminRights.PostMessages ?? false))
            {
                canSendAsPeer = true;
            }
        }

        if (!canSendAsPeer)
        {
            // Super group with linked channel/Public super group
            if (channelReadModel.MegaGroup && (!string.IsNullOrEmpty(channelReadModel.UserName) ||
                                               channelReadModel.LinkedChatId != null))
            {
                canSendAsPeer = true;
            }
        }

        return canSendAsPeer;
    }

    public async Task<bool> IsValidSendAsPeerAsync(long requestUserId, Peer toPeer, Peer? sendAsPeer)
    {
        if (sendAsPeer != null)
        {
            if (toPeer.PeerType != PeerType.Channel)
            {
                return false;
            }

            switch (sendAsPeer.PeerType)
            {
                case PeerType.User:
                case PeerType.Self:
                    if (sendAsPeer.PeerId != requestUserId)
                    {
                        return false;
                    }

                    break;

                case PeerType.Channel:
                    var canSendAsPeer = await CanSendAsPeerAsync(toPeer.PeerId, requestUserId);
                    if (!canSendAsPeer)
                    {
                        return false;
                    }

                    var sendAsChannelReadModel = await channelAppService.GetAsync((long?)sendAsPeer.PeerId);

                    // We can only use the public channels created by the current user as SendAsPeer
                    if (sendAsChannelReadModel is null or { IsDeleted: true } ||
                        sendAsChannelReadModel.CreatorId != requestUserId ||
                        (string.IsNullOrEmpty(sendAsChannelReadModel.UserName) &&
                         sendAsChannelReadModel.LinkedChatId != toPeer.PeerId &&
                         sendAsChannelReadModel.ChannelId != toPeer.PeerId))
                    {
                        return false;
                    }

                    break;
                default:
                    return false;
            }
        }

        return true;
    }

    public async Task<Peer?> GetDefaultSendAsAsync(long userId, Peer destination, bool rejectInvalid = false)
    {
        if (destination.PeerType != PeerType.Channel)
            return null;

        // The legacy global key has no destination and cannot safely be applied to any group.
        var config = await queryProcessor.ProcessAsync(
            new GetUserConfigByKeyQuery(userId, UserConfigId.SendAsKey(destination.PeerId)));
        if (config == null)
            return null;

        if (long.TryParse(config.Value, out var id))
        {
            var sender = peerHelper.GetPeer(id);
            if (await IsValidSendAsPeerAsync(userId, destination, sender))
                return sender;
        }

        if (rejectInvalid)
            RpcErrors.RpcErrors400.SendAsPeerInvalid.ThrowRpcError();

        return null;
    }

    public async Task CheckSendAsAsync(long requestUserId, Peer toPeer, Peer? sendAsPeer)
    {
        var isValid = await IsValidSendAsPeerAsync(requestUserId, toPeer, sendAsPeer);
        if (!isValid)
        {
            RpcErrors.RpcErrors400.SendAsPeerInvalid.ThrowRpcError();
        }
    }

    public async Task<Peer?> GetAnonymousSendAsPeerAsync(long channelId, long userId)
    {
        var channelReadModel = await channelAppService.GetAsync(channelId);
        var admin = channelReadModel?.AdminList.FirstOrDefault(p => p.UserId == userId);

        return admin is { AdminRights.Anonymous: true }
            ? channelId.ToChannelPeer()
            : null;
    }

    public async Task<GetMessageOutput> GetChannelDifferenceAsync(GetDifferenceInput input)
    {
        // Both GetDifferenceHandler and GetChannelDifferenceHandler already queried UpdatesReadModel
        // for Pts > clientPts and extracted the exact NewMessages IDs to hydrate.
        // When no new message IDs were found, never issue an unfiltered GetMessagesQuery (whose
        // MessageIdList predicate is skipped when empty, which would return the entire message history).
        if (input.MessageIds is not { Count: > 0 })
        {
            if (input.Users is not { Count: > 0 } && input.Chats is not { Count: > 0 })
            {
                return new GetMessageOutput(
                    [], [], [], [], [], [], [], [], [], [], [], [],
                    hasMoreData: false,
                    isSearchGlobal: false,
                    pts: input.Pts,
                    selfUserId: input.SelfUserId,
                    limit: input.Limit,
                    offsetInfo: null);
            }

            return await BuildMessageOutputInternalAsync(
                input.SelfUserId,
                [],
                input.Limit,
                isSearchGlobal: false,
                pts: input.Pts,
                offsetInfo: null,
                users: input.Users,
                chats: input.Chats,
                hasMoreData: false);
        }

        // Hydrate the exact message IDs from UpdatesReadModel, passing pts: 0 so
        // BuildMessageOutputInternalAsync resolves the authoritative latest PTS (max of message PTS
        // and channel PtsReadModel) instead of echoing back the caller's old request pts.
        return await GetMessagesInternalAsync(new GetMessagesQuery(input.OwnerPeerId,
            MessageType.Unknown,
            null,
            input.MessageIds,
            0,
            input.Limit,
            null,
            null,
            input.SelfUserId,
            0), input.Users, input.Chats);
    }

    public Task<GetMessageOutput> GetDifferenceAsync(GetDifferenceInput input)
    {
        return GetMessagesInternalAsync(new GetMessagesQuery(input.OwnerPeerId,
            MessageType.Unknown,
            null,
            null,
            0,
            input.Limit,
            null,
            null,
            input.SelfUserId,
            input.Pts), input.Users, input.Chats);
    }

    public Task<GetMessageOutput> GetHistoryAsync(GetHistoryInput input)
    {
        return GetMessagesCoreAsync(input);
    }

    public Task<GetMessageOutput> GetMessagesAsync(GetMessagesInput input)
    {
        // Messages are selected by id list, no pagination window is applied.
        return GetMessagesInternalAsync(objectMapper.Map<GetMessagesInput, GetMessagesQuery>(input));
    }

    public Task<GetMessageOutput> GetRepliesAsync(GetRepliesInput input)
    {
        return GetMessagesCoreAsync(input);
    }

    public async Task<GetMessageOutput> SearchAsync(SearchInput input)
    {
        var filterTokens = input.Tokens?.Count > 0 &&
                           (input.UrlOnly || input.MessageActionType.HasValue || input.FilterSenderChannelId > 0);
        if (!input.RoundVideoOnly && !input.RoundVoiceOnly && !input.PhoneCallMissedOnly &&
            !input.MyMentionsOnly && !filterTokens)
        {
            var result = await GetMessagesCoreAsync(input);
            return input.SavedReaction?.Count > 0 ? FilterBySavedReaction(result, input.SavedReaction) : result;
        }

        var query = objectMapper.Map<SearchInput, GetMessagesQuery>(input);
        var offset = offsetHelper.GetOffsetInfo(input);
        var self = input.MyMentionsOnly ? await userAppService.GetAsync(input.SelfUserId) : null;
        var names = self?.Usernames?.Where(p => p.Active).Select(p => p.Username).ToList() ?? [];

        async Task<List<IMessageReadModel>> ReadSideAsync(bool newer, int skip, int take)
        {
            var rows = new List<IMessageReadModel>(take);
            var anchor = offset.OffsetId;
            while (rows.Count < take)
            {
                var window = offsetHelper.GetOffsetInfo(newer ? -OffsetHelper.MaxLimit : 0, anchor,
                    OffsetHelper.MaxLimit, offset.MinId, offset.MaxId, offset.MinDate, offset.MaxDate, offset.OffsetDate);
                var batch = await queryProcessor.ProcessAsync(query with { Offset = window });
                var filtered = ApplyPostQuerySearchFilters(batch, input.RoundVideoOnly, input.RoundVoiceOnly,
                    input.PhoneCallMissedOnly);
                foreach (var row in newer ? filtered.Reverse() : filtered)
                {
                    if (input.MyMentionsOnly && !MentionsUser(row, input.SelfUserId, self?.UserName, names)) continue;
                    if (skip > 0)
                    {
                        skip--;
                        continue;
                    }

                    rows.Add(row);
                    if (rows.Count == take) break;
                }

                if (batch.Count < window.Limit) break;
                var lastId = newer ? batch.First().MessageId : batch.Last().MessageId;
                if (newer && lastId == int.MaxValue) break;
                var next = newer ? lastId + 1 : lastId;
                if (next <= 0 || next == anchor) break;
                anchor = next;
            }

            if (newer) rows.Reverse();
            return rows;
        }

        var messages = offset.NewerTake > 0
            ? await ReadSideAsync(true, offset.NewerSkip, offset.NewerTake + 1)
            : [];
        var older = offset.OlderTake > 0
            ? await ReadSideAsync(false, offset.OlderSkip, offset.OlderTake + 1)
            : [];
        var more = messages.Count > offset.NewerTake || older.Count > offset.OlderTake;
        if (messages.Count > offset.NewerTake) messages.RemoveAt(0);
        if (older.Count > offset.OlderTake) older.RemoveAt(offset.OlderTake);
        messages.AddRange(older);
        var output = await BuildMessageOutputInternalAsync(input.SelfUserId, messages, offset.Limit, false, 0,
            offset, hasMoreData: more);
        if (!more && offset.StartsFromTop) output.TotalCount = messages.Count;
        return input.SavedReaction?.Count > 0 ? FilterBySavedReaction(output, input.SavedReaction) : output;
    }

    /// <summary>
    /// Applies saved_reaction (saved messages tags). Reactions are stored as a nested polymorphic
    /// list, which cannot be matched inside the read model query, so the tag filter runs after the
    /// query. As with mentions, a page can come back shorter than the requested limit.
    /// See https://corefork.telegram.org/api/saved-messages#tags
    /// </summary>
    private static GetMessageOutput FilterBySavedReaction(GetMessageOutput output,
        TVector<IReaction> savedReactions)
    {
        if (output.MessageList.Count == 0)
        {
            return output;
        }

        var emoticons = savedReactions
            .OfType<TReactionEmoji>()
            .Select(p => SavedReactionTagAppService.RemoveEmojiSelectors(p.Emoticon))
            .ToHashSet(StringComparer.Ordinal);
        var customEmojiIds = savedReactions.OfType<TReactionCustomEmoji>().Select(p => p.DocumentId).ToHashSet();

        output.MessageList = output.MessageList
            .Where(p => p.Reactions?.Any(r =>
                (r.Emoticon != null && emoticons.Contains(SavedReactionTagAppService.RemoveEmojiSelectors(r.Emoticon))) ||
                (r.CustomEmojiDocumentId.HasValue && customEmojiIds.Contains(r.CustomEmojiDocumentId.Value))) == true)
            .ToList();

        return output;
    }

    public async Task<GetMessageOutput> SearchGlobalAsync(SearchGlobalInput input)
    {
        var offsetOwner = input.OffsetPeer switch
        {
            { PeerType: PeerType.Channel } channel => channel.PeerId,
            { PeerType: PeerType.User or PeerType.Chat or PeerType.Self } => input.SelfUserId,
            _ => 0
        };
        var query = objectMapper.Map<SearchGlobalInput, GetMessagesQuery>(input) with
        {
            Offset = offsetHelper.GetOffsetInfo(0, 0, input.Limit, 0, 0, input.MinDate, input.MaxDate),
            OffsetRateId = input.OffsetId > 0 ? input.OffsetId : int.MaxValue,
            OffsetOwnerPeerId = input.OffsetId > 0 ? offsetOwner : 0
        };
        if (input.FolderId.HasValue)
        {
            var peers = await queryProcessor.ProcessAsync(new GetDialogsByFolderIdQuery(input.SelfUserId, input.FolderId.Value));
            query = query with { FolderPeerIds = peers.Select(p => p.PeerId).Distinct().ToList() };
        }

        if (input.OffsetRate == 0 && input.OffsetId > 0 && offsetOwner != 0 &&
            (offsetOwner == input.SelfUserId || input.JoinedChannelList.Contains(offsetOwner)))
        {
            var anchor = await queryProcessor.ProcessAsync(new GetMessageByPeerIdAndMessageIdQuery(offsetOwner, input.OffsetId));
            if (anchor?.ToPeerId == input.OffsetPeer!.PeerId)
            {
                query.OffsetRate = anchor.Date;
            }
        }

        var needsFiltering = input.RoundVideoOnly || input.RoundVoiceOnly || input.PhoneCallMissedOnly ||
                             input.MyMentionsOnly || input.Tokens?.Count > 0 && (input.UrlOnly || input.MessageActionType.HasValue);
        var self = input.MyMentionsOnly ? await userAppService.GetAsync(input.SelfUserId) : null;
        var names = self?.Usernames?.Where(p => p.Active).Select(p => p.Username).ToList() ?? [];
        var matches = new List<IMessageReadModel>(input.Limit + 1);
        var page = query;
        while (matches.Count <= input.Limit)
        {
            var size = needsFiltering ? OffsetHelper.MaxLimit : input.Limit + 1 - matches.Count;
            page = page with { Offset = offsetHelper.GetOffsetInfo(0, 0, size, 0, 0, input.MinDate, input.MaxDate) };
            var candidates = await queryProcessor.ProcessAsync(page);
            var filtered = ApplyPostQuerySearchFilters(candidates, input.RoundVideoOnly, input.RoundVoiceOnly,
                input.PhoneCallMissedOnly);
            matches.AddRange(filtered.Where(row => !input.MyMentionsOnly ||
                MentionsUser(row, input.SelfUserId, self?.UserName, names)).Take(input.Limit + 1 - matches.Count));
            if (matches.Count > input.Limit || candidates.Count < page.Offset!.Limit) break;

            var last = candidates.Last();
            if (last.Date <= 0 || last.Date == page.OffsetRate && last.MessageId == page.OffsetRateId &&
                last.OwnerPeerId == page.OffsetOwnerPeerId) break;

            page = page with { OffsetRate = last.Date, OffsetRateId = last.MessageId, OffsetOwnerPeerId = last.OwnerPeerId };
        }

        var more = matches.Count > input.Limit;
        if (more) matches.RemoveAt(input.Limit);
        var output = await BuildMessageOutputInternalAsync(input.SelfUserId, matches, input.Limit, true, 0,
            query.Offset, hasMoreData: more);
        if (!more && query.OffsetRate == 0)
        {
            output.TotalCount = matches.Count;
        }
        else if (!needsFiltering)
        {
            output.TotalCount = await queryProcessor.ProcessAsync(new GetMessagesCountQuery(query));
        }

        return output;
    }

    private static IReadOnlyCollection<IMessageReadModel> ApplyPostQuerySearchFilters(
        IReadOnlyCollection<IMessageReadModel> messages,
        bool roundVideoOnly,
        bool roundVoiceOnly,
        bool phoneCallMissedOnly)
    {
        if (messages.Count == 0)
        {
            return messages;
        }

        if (roundVideoOnly)
        {
            messages = messages
                .Where(MessageFilterHelper.IsRoundVideoMessage)
                .ToList();
        }
        else if (roundVoiceOnly)
        {
            messages = messages
                .Where(m => m.MessageType == MessageType.Voice || MessageFilterHelper.IsRoundVideoMessage(m))
                .ToList();
        }

        if (phoneCallMissedOnly)
        {
            messages = messages
                .Where(MessageFilterHelper.IsMissedPhoneCallMessage)
                .ToList();
        }

        return messages;
    }

    private static bool MentionsUser(IMessageReadModel message, long selfUserId, string? userName,
        List<string> activeUserNames)
    {
        if (message.MentionedUserIds?.Contains(selfUserId) == true) return true;
        if (message.Entities2 != null)
        {
            foreach (var entity in message.Entities2)
            {
                switch (entity)
                {
                    case TMessageEntityMentionName mentionName when mentionName.UserId == selfUserId:
                        return true;

                    // messageEntityMention only carries offset/length, so the username has to be
                    // read back out of the message text.
                    case TMessageEntityMention mention:
                        if (ContainsOwnUserName(message.Message, mention.Offset, mention.Length, userName,
                                activeUserNames))
                        {
                            return true;
                        }

                        break;
                }
            }
        }

        return false;
    }

    private static bool ContainsOwnUserName(string? text, int offset, int length, string? userName,
        List<string> activeUserNames)
    {
        if (string.IsNullOrEmpty(text) || offset < 0 || length <= 0 || offset > text.Length - length)
        {
            return false;
        }

        var mentioned = text.Substring(offset, length).TrimStart('@');
        if (mentioned.Length == 0)
        {
            return false;
        }

        if (!string.IsNullOrEmpty(userName) && mentioned.Equals(userName, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return activeUserNames.Any(p => mentioned.Equals(p, StringComparison.OrdinalIgnoreCase));
    }

    internal static async Task<bool> ShouldQueueVideoAsync(SendMessageInput input, IVideoProcessingService service)
    {
        // Flush clears ScheduleDate, including when conversion exhausted its retries. Both outcomes
        // must deliver the message instead of creating a new job with a fresh retry budget.
        return !input.FromScheduled && !input.ScheduleDate.HasValue &&
               await service.ShouldProcessAsync(input.Media, input.ToPeer);
    }

    public async Task SendMessageAsync(List<SendMessageInput> inputs)
    {
        if (inputs.Count == 0)
        {
            throw new ArgumentException();
        }

        List<SendMessageItem> sendMessageItems = [];
        List<ScheduledQueueItem> scheduledItems = [];
        var firstInput = inputs.First();
        var requestInfo = firstInput.RequestInfo;

        await ValidateScheduledMessagesAsync(inputs);
        var quickReplies = new Dictionary<string, QuickReplyItem>(StringComparer.OrdinalIgnoreCase);

        var isMultiNonGroupedBatch = inputs.Count > 1 && !firstInput.IsSendGroupedMessage;
        foreach (var input in inputs)
        {
            await CheckRecipientNotDeletedAsync(input.RequestInfo.UserId, input.ToPeer);
            var botSender = input.RequestInfo.BusinessBotId ?? input.RequestInfo.UserId;
            if (communication != null && BotCommunication.IsBot(botSender) && input.MessageAction == null)
            {
                if (input.ToPeer.PeerType == PeerType.User && BotCommunication.IsBot(input.ToPeer.PeerId))
                {
                    if (input.RequestInfo.BusinessBotId.HasValue && !BusinessConnectionScope.CurrentBotId.HasValue)
                        await communication.CheckPrivateAsync(botSender, input.ToPeer.PeerId, true);
                    await communication.LimitAsync(botSender, input.ToPeer.PeerId);
                }
                else if (input.ToPeer.PeerType == PeerType.Channel &&
                         (await channelAppService.GetAsync((long?)input.ToPeer.PeerId))?.Broadcast == false)
                    await communication.LimitAsync(botSender, input.ToPeer.PeerId);
            }

            // A video posted to a big channel is converted server side before it is delivered, so it
            // goes through the schedule queue even though the client never asked for a schedule date.
            // See https://corefork.telegram.org/api/scheduled-messages#automatic-video-processing
            var videoProcessingPending = await ShouldQueueVideoAsync(input, videoProcessingService);
            var conversionDate = videoProcessingPending
                ? CurrentDate + videoProcessingService.EstimateConversionSeconds(input.Media)
                : (int?)null;

            var item = await CreateSendMessageItemAsync(input, conversionDate, quickReplies, isMultiNonGroupedBatch);

            // Separate scheduled messages from immediate messages
            if (item.MessageItem.ScheduleDate.HasValue)
            {
                scheduledItems.Add(new ScheduledQueueItem(item.MessageItem, input.ScheduleRepeatPeriod,
                    input.MessageId, videoProcessingPending));
            }
            else
            {
                sendMessageItems.Add(item);
            }
        }

        // Save scheduled messages to the schedule queue
        if (scheduledItems.Count > 0)
        {
            await SaveScheduledMessagesAsync(scheduledItems, requestInfo);
        }

        // Send immediate messages through command bus
        if (sendMessageItems.Count > 0)
        {
            // Record per-user slowmode timestamps right BEFORE publishing StartSendMessageCommand
            // (after every item in the batch passed validation) so an immediate GetFullChannel call
            // right after the RPC reply never races ahead of the slowmode write, while albums
            // (multiple items in one batch) still never trip slowmode against themselves.
            if (!requestInfo.IsSubRequest)
            {
                var recordedSlowModePairs = new HashSet<(long ChannelId, long UserId)>();
                foreach (var sent in sendMessageItems)
                {
                    var msg = sent.MessageItem;
                    if (msg.ToPeer.PeerType != PeerType.Channel
                        || msg.Post
                        || msg.SendMessageType == SendMessageType.MessageService
                        || !recordedSlowModePairs.Add((msg.ToPeer.PeerId, msg.SenderUserId)))
                    {
                        continue;
                    }

                    var ch = await channelAppService.GetAsync((long?)msg.ToPeer.PeerId);
                    if (ch is { SlowModeEnabled: true, Broadcast: false, IsMonoforum: false })
                    {
                        await slowModeTracker.RecordSendAsync(msg.ToPeer.PeerId, msg.SenderUserId, msg.Date);
                    }
                }
            }

            var command = new StartSendMessageCommand(TempId.New, requestInfo,
                sendMessageItems,
                isSendQuickReplyMessages: firstInput.IsSendQuickReplyMessage,
                isSendGroupedMessages: firstInput.IsSendGroupedMessage,
                clearDraft: firstInput.ClearDraft);

            await commandBus.PublishAsync(command);
        }
    }

    public async Task<SearchPostsResult> SearchPostsAsync(long selfUserId, SearchPostsQuery searchPostsQuery)
    {
        var messageReadModels = await queryProcessor.ProcessAsync(searchPostsQuery);
        HashSet<long> userIds = [];
        HashSet<long> channelIds = [];
        AddExtraPeerIds(messageReadModels, userIds, channelIds);
        var userIdList = userIds.ToList();
        var userReadModels = await userAppService.GetListAsync(userIdList);
        var channelReadModels = channelIds.Count == 0
            ? []
            : await channelAppService.GetListAsync(channelIds);
        var channelMemberReadModels = channelReadModels.Count == 0
            ? []
            : await queryProcessor.ProcessAsync(
                new GetChannelMemberListByChannelIdListQuery(selfUserId, channelIds.ToList()));
        var photoReadModels = await photoAppService.GetPhotosAsync(channelReadModels);

        return new SearchPostsResult(messageReadModels, channelReadModels, channelMemberReadModels, photoReadModels, userReadModels);
    }

    private static bool IsSystemGiveawayMessage(SendMessageInput input) =>
        input.Media is TMessageMediaGiveaway or TMessageMediaGiveawayResults
        || input.MessageAction is TMessageActionGiveawayLaunch or TMessageActionGiveawayResults;

    private async Task<IChannelReadModel?> CheckChannelBannedRightsAsync(SendMessageInput input, bool isMultiNonGroupedBatch = false)
    {
        if (input.ToPeer.PeerType != PeerType.Channel)
        {
            return null;
        }

        var isSystemGiveaway = IsSystemGiveawayMessage(input);
        var channelReadModel = await channelAppService.GetAsync((long?)input.ToPeer.PeerId);
        channelReadModel.ThrowExceptionIfChannelDeleted();
        if (channelReadModel!.Broadcast)
        {
            // Service messages (gifts, giveaway launch/results) and server-published giveaway media bypass post-right checks.
            if (input.SendMessageType != SendMessageType.MessageService && !isSystemGiveaway)
            {
                var admin = channelReadModel.AdminList.FirstOrDefault(p => p.UserId == input.SenderUserId);
                if (channelReadModel.CreatorId != input.SenderUserId && (admin == null || !admin.AdminRights.PostMessages))
                {
                    RpcErrors.RpcErrors403.ChatWriteForbidden.ThrowRpcError();
                }
            }
        }

        var channelMemberReadModel =
            await queryProcessor.ProcessAsync(new GetChannelMemberByUserIdQuery(channelReadModel.ChannelId,
                input.SenderUserId));

        // The chat importer account authors an imported history without ever joining the group, the
        // same way service messages and giveaway announcements are written by a peer that is not a member.
        // See https://corefork.telegram.org/api/import
        var isChatImporter = input.SenderUserId == MyTelegramConsts.ChatImporterBotUserId;

        var isSystemSender = input.SendMessageType == SendMessageType.MessageService
                             || isSystemGiveaway
                             || isChatImporter;

        // A user who was kicked or explicitly left must never send messages even if a stale AdminList entry remains.
        if (!isSystemSender && channelMemberReadModel is { Kicked: true })
        {
            RpcErrors.RpcErrors400.ChannelPrivate.ThrowRpcError();
        }

        if (!isSystemSender && channelMemberReadModel is { Left: true })
        {
            if (channelReadModel is not { Broadcast: false, LinkedChatId: not null, JoinToSend: false } && !channelReadModel.IsMonoforum)
            {
                RpcErrors.RpcErrors403.ChatGuestSendForbidden.ThrowRpcError();
            }
        }

        // Active admins and the owner are not subject to chat defaults or leftover restrictions,
        // and system/service messages (gifts, joins, …) are not sent on behalf of a restricted user.
        var isPrivilegedSender = isSystemSender
                                 || channelReadModel.CreatorId == input.SenderUserId
                                 || channelReadModel.AdminList.Any(p => p.UserId == input.SenderUserId);

        if (channelMemberReadModel is null && !isPrivilegedSender)
        {
            if (channelReadModel is { Broadcast: false, LinkedChatId: not null, JoinToSend: false } || channelReadModel.IsMonoforum)
            {
                // Auto-join the sender into the monoforum WITHOUT emitting a join service message.
                // We publish CreateChannelMemberCommand directly (bypassing JoinChannelSaga which
                // is what normally emits messageActionChatAddUser for non-broadcast channels).
                if (channelReadModel.IsMonoforum)
                {
                    await AutoJoinMonoforumSilentlyAsync(channelReadModel, input);
                }
            }
            else
            {
                RpcErrors.RpcErrors403.ChatGuestSendForbidden.ThrowRpcError();
            }
        }

        if (channelReadModel.IsMonoforum &&
            input.SavedPeerId != null &&
            input.SavedPeerId.PeerType == PeerType.User &&
            input.SavedPeerId.PeerId != input.SenderUserId)
        {
            var linkedChannelReadModel = channelReadModel.LinkedMonoforumId.HasValue
                ? await channelAppService.GetAsync((long?)channelReadModel.LinkedMonoforumId.Value)
                : null;
            var canManageDirect = linkedChannelReadModel != null &&
                                  (linkedChannelReadModel.CreatorId == input.SenderUserId ||
                                   linkedChannelReadModel.AdminList.Any(p =>
                                       p.UserId == input.SenderUserId && p.AdminRights.ManageDirectMessages));
            if (!canManageDirect)
            {
                RpcErrors.RpcErrors403.ChatAdminRequired.ThrowRpcError();
            }
        }

        if (!isPrivilegedSender)
        {
            var hasUnrestrictBoosts = !channelReadModel.Broadcast && !channelReadModel.IsMonoforum
                && await boostService.HasUnrestrictBoostsAsync(channelReadModel, input.SenderUserId);

            var bannedDefaultRights =
                channelReadModel.DefaultBannedRights ?? ChatBannedRights.CreateDefaultBannedRights();
            if (!hasUnrestrictBoosts && bannedDefaultRights.SendMessages)
            {
                RpcErrors.RpcErrors403.ChatWriteForbidden.ThrowRpcError();
            }

            // A member restriction only applies while its until_date has not passed yet.
            // Boosts bypass default chat restrictions and slow mode, never individual per-member bans.
            var activeChannelMemberReadModel = channelMemberReadModel is { Left: false } ? channelMemberReadModel : null;
            var memberBannedRights = BannedRightsHelper.GetEffectiveBannedRights(activeChannelMemberReadModel,
                DateTime.UtcNow.ToTimestamp());
            if (memberBannedRights?.SendMessages == true)
            {
                RpcErrors.RpcErrors400.UserBannedInChannel.ThrowRpcError();
            }

            // The chat defaults (unless bypassed by boosts) and the per-member restriction stack:
            // a right is denied when either of them denies it.
            var defaultBits = hasUnrestrictBoosts ? 0 : bannedDefaultRights.ToIntValue();
            var effectiveBannedRights = ChatBannedRights.FromValue(
                defaultBits | (memberBannedRights?.ToIntValue() ?? 0),
                memberBannedRights?.UntilDate ?? bannedDefaultRights.UntilDate);

            CheckContentBannedRights(input, effectiveBannedRights);

            if (channelReadModel.SlowModeEnabled
                && !channelReadModel.Broadcast
                && !channelReadModel.IsMonoforum
                && !hasUnrestrictBoosts
                && !input.ScheduleDate.HasValue
                && !input.RequestInfo.IsSubRequest)
            {
                if (isMultiNonGroupedBatch)
                {
                    RpcErrors.RpcErrors400.SlowModeMultiMsgsDisabled.ThrowRpcError();
                }

                var channelFull = await channelAppService.GetChannelFullAsync(channelReadModel.ChannelId);
                if (channelFull?.SlowModeSeconds is > 0)
                {
                    var waitSeconds = await slowModeTracker.GetWaitSecondsAsync(
                        channelReadModel.ChannelId,
                        input.SenderUserId,
                        channelFull.SlowModeSeconds.Value,
                        CurrentDate);
                    if (waitSeconds > 0)
                    {
                        RpcErrors.RpcErrors420.SlowModeWaitX.ThrowRpcError(waitSeconds);
                    }
                }
            }
        }

        return channelReadModel;
    }

    /// <summary>
    /// Applies the granular banned rights to the content of the message being sent.
    /// Every media type has a right of its own, so a group that allows photos but not voice
    /// messages has to be enforced here and not only in the client UI.
    /// See https://corefork.telegram.org/api/rights
    /// </summary>
    private static void CheckContentBannedRights(SendMessageInput input, ChatBannedRights bannedRights)
    {
        if (IsPoll(input))
        {
            if (bannedRights.SendPolls)
            {
                RpcErrors.RpcErrors403.ChatSendPollForbidden.ThrowRpcError();
            }

            return;
        }

        if (input.Media is not null and not TMessageMediaEmpty)
        {
            // send_media is the umbrella right: when it is denied no media of any kind may be sent.
            if (bannedRights.SendMedia)
            {
                RpcErrors.RpcErrors403.ChatSendMediaForbidden.ThrowRpcError();
            }

            GetMediaBannedRightsError(input.Media, bannedRights)?.ThrowRpcError();
        }
        else if (bannedRights.SendPlain)
        {
            // send_plain covers text-only messages; media captions are governed by the media rights.
            RpcErrors.RpcErrors403.ChatSendPlainForbidden.ThrowRpcError();
        }

        if (bannedRights.EmbedLinks && HasLink(input))
        {
            RpcErrors.RpcErrors403.ChatSendWebpageForbidden.ThrowRpcError();
        }
    }

    /// <summary>
    /// The error for the media-specific right that forbids this media, or <c>null</c> when the media
    /// is allowed. Media without a right of its own (contacts, geo, venues, web pages) is only
    /// governed by <c>send_media</c>, which the caller has already checked.
    /// </summary>
    internal static RpcError? GetMediaBannedRightsError(IMessageMedia media, ChatBannedRights bannedRights)
    {
        return media switch
        {
            TMessageMediaPhoto =>
                bannedRights.SendPhotos ? RpcErrors.RpcErrors403.ChatSendPhotosForbidden : null,
            TMessageMediaPaidMedia paidMedia => GetPaidMediaBannedRightsError(paidMedia, bannedRights),
            TMessageMediaDocument document => GetDocumentBannedRightsError(document, bannedRights),
            TMessageMediaGame =>
                bannedRights.SendGames ? RpcErrors.RpcErrors403.ChatSendGameForbidden : null,
            // A dice is governed by send_stickers, not send_games, however much it looks like a game:
            // TDLib refuses it with "Not enough rights to send dice to the chat" under can_send_stickers
            // (MessageContent.cpp), and Android gates the send on canSendStickers (SendMessagesHelper).
            // Under send_games a client would offer a dice the server then refuses, and vice versa.
            TMessageMediaDice =>
                bannedRights.SendStickers ? RpcErrors.RpcErrors403.ChatSendStickersForbidden : null,
            _ => null
        };
    }

    private static RpcError? GetPaidMediaBannedRightsError(TMessageMediaPaidMedia paidMedia, ChatBannedRights bannedRights)
    {
        var hasVideo = false;
        var hasPhoto = false;
        if (paidMedia.ExtendedMedia is { Count: > 0 })
        {
            foreach (var item in paidMedia.ExtendedMedia)
            {
                var isVideo = item switch
                {
                    TMessageExtendedMediaPreview preview => preview.VideoDuration.HasValue,
                    TMessageExtendedMedia { Media: TMessageMediaDocument } => true,
                    _ => false
                };
                if (isVideo)
                {
                    hasVideo = true;
                }
                else
                {
                    hasPhoto = true;
                }
            }
        }
        else
        {
            hasPhoto = true;
        }

        if (hasPhoto && bannedRights.SendPhotos)
        {
            return RpcErrors.RpcErrors403.ChatSendPhotosForbidden;
        }

        if (hasVideo && bannedRights.SendVideos)
        {
            return RpcErrors.RpcErrors403.ChatSendVideosForbidden;
        }

        return null;
    }

    /// <summary>
    /// Documents carry the actual kind in their attributes: stickers, GIFs, round video messages,
    /// voice notes, videos and music each map to a different banned right. The order follows the
    /// client's own classification (sticker → animation → round → voice → video → audio → file).
    /// </summary>
    private static RpcError? GetDocumentBannedRightsError(TMessageMediaDocument media,
        ChatBannedRights bannedRights)
    {
        var attributes = (media.Document as TDocument)?.Attributes;
        var video = attributes?.OfType<TDocumentAttributeVideo>().FirstOrDefault();
        var audio = attributes?.OfType<TDocumentAttributeAudio>().FirstOrDefault();

        if (attributes?.Any(p => p is TDocumentAttributeSticker or TDocumentAttributeCustomEmoji) == true)
        {
            return bannedRights.SendStickers ? RpcErrors.RpcErrors403.ChatSendStickersForbidden : null;
        }

        if (attributes?.Any(p => p is TDocumentAttributeAnimated) == true)
        {
            return bannedRights.SendGifs ? RpcErrors.RpcErrors403.ChatSendGifsForbidden : null;
        }

        if (media.Round || video?.RoundMessage == true)
        {
            return bannedRights.SendRoundVideos ? RpcErrors.RpcErrors403.ChatSendRoundvideosForbidden : null;
        }

        if (media.Voice || audio?.Voice == true)
        {
            return bannedRights.SendVoices ? RpcErrors.RpcErrors403.ChatSendVoicesForbidden : null;
        }

        if (media.Video || video != null)
        {
            return bannedRights.SendVideos ? RpcErrors.RpcErrors403.ChatSendVideosForbidden : null;
        }

        if (audio != null)
        {
            return bannedRights.SendAudios ? RpcErrors.RpcErrors403.ChatSendAudiosForbidden : null;
        }

        return bannedRights.SendDocs ? RpcErrors.RpcErrors403.ChatSendDocsForbidden : null;
    }

    /// <summary>
    /// True when the message contains a link, either as a text entity or as an attached web page
    /// preview, so the <c>embed_links</c> right applies.
    /// </summary>
    private static bool HasLink(SendMessageInput input)
    {
        if (input.Media is TMessageMediaWebPage)
        {
            return true;
        }

        return input.Entities?.Any(p => p is TMessageEntityUrl or TMessageEntityTextUrl) == true;
    }

    /// <summary>
    /// True when the message being sent is a poll, so the <c>send_polls</c> banned right
    /// applies. Covers both freshly created polls and forwarded ones.
    /// Checklists are governed by the same right — see TDLib
    /// <c>MessageContent.cpp</c>: <c>MessageContentType::ToDoList</c> requires
    /// <c>permissions.can_send_polls()</c>.
    /// </summary>
    private static bool IsPoll(SendMessageInput input)
    {
        return input.MessageType == MessageType.Poll
               || input.PollId != null
               || input.Media is TMessageMediaPoll or TMessageMediaToDo
               || input.InputMedia is TInputMediaPoll or TInputMediaTodo;
    }

    /// <summary>
    /// Adds the sender as a channel member of the monoforum WITHOUT emitting the
    /// <c>messageActionChatAddUser</c> service message. We publish
    /// <see cref="CreateChannelMemberCommand"/> directly so <see cref="MyTelegram.Domain.Sagas.JoinChannelSaga"/>
    /// (which is responsible for the join service message) never starts.
    /// </summary>
    private async Task AutoJoinMonoforumSilentlyAsync(IChannelReadModel channelReadModel, SendMessageInput input)
    {
        var channelId = channelReadModel.ChannelId;
        var userId = input.SenderUserId;
        var requestInfo = input.RequestInfo;
        var date = DateTime.UtcNow.ToTimestamp();

        try
        {
            await commandBus.PublishAsync(new CreateChannelMemberCommand(
                ChannelMemberId.Create(channelId, userId),
                requestInfo,
                channelId,
                userId,
                inviterId: userId,
                date,
                isBot: false,
                chatInviteId: null,
                isBroadcast: channelReadModel.Broadcast,
                subscriptionUntilDate: null,
                ChatJoinType.BySelf));

            await commandBus.PublishAsync(new IncrementParticipantCountCommand(ChannelId.Create(channelId)));

            var toPeer = new Peer(PeerType.Channel, channelId);
            await commandBus.PublishAsync(new CreateDialogCommand(
                DialogId.Create(userId, toPeer),
                requestInfo,
                userId,
                toPeer,
                channelHistoryMinId: channelReadModel.HiddenPreHistory ? channelReadModel.TopMessageId : 0,
                channelReadModel.TopMessageId));
        }
        catch (Exception ex) when (ex.GetType().Name == "UserAlreadyParticipantException"
                                    || ex.GetType().Name == "DuplicateOperationException")
        {
            // Race with another concurrent send — membership already exists.
        }
    }

    private async Task<Peer?> GetDefaultSendAsAsync(SendMessageInput input)
    {
        // Get the default SendAsPeer, follow the following rules
        // 1.If the client passes sendAs, verify the client's sendAs, if valid, use the value passed by the client
        // 2.If the client does not pass sendAs, query whether the user has set the default sendAsPeer, if set, use the set value
        // 3.If the client does not pass a value, the default SendAsPeer is not set, and in the discussion group, use discussion group as SendAsPeer
        if (input.ToPeer.PeerType == PeerType.Channel)
        {
            var monoforumReadModel = await channelAppService.GetAsync(input.ToPeer.PeerId);
            if (monoforumReadModel?.IsMonoforum == true)
            {
                // Respect explicit SendAs on server-emitted monoforum service messages (e.g.
                // messageActionSuggestedPostSuccess / Refund sent as the linked broadcast channel).
                if (input.SendMessageType == SendMessageType.MessageService &&
                    input.SendAs is { PeerType: PeerType.Channel } explicitChannelSendAs &&
                    monoforumReadModel.LinkedMonoforumId == explicitChannelSendAs.PeerId)
                {
                    return explicitChannelSendAs;
                }

                if (input.SavedPeerId != null &&
                    input.SavedPeerId.PeerId != input.SenderUserId &&
                    monoforumReadModel.LinkedMonoforumId.HasValue)
                {
                    return monoforumReadModel.LinkedMonoforumId.Value.ToChannelPeer();
                }

                return null;
            }
        }

        if (input.ToPeer.PeerType == PeerType.Channel &&
            IsSystemGiveawayMessage(input) &&
            input.SendAs is { PeerType: PeerType.Channel } giveawayChannelSendAs &&
            giveawayChannelSendAs.PeerId == input.ToPeer.PeerId)
        {
            return giveawayChannelSendAs;
        }

        if (input.SendAs != null)
        {
            if (await IsValidSendAsPeerAsync(input.RequestInfo.UserId, input.ToPeer, input.SendAs))
            {
                return input.SendAs;
            }
        }
        else if (input.ToPeer.PeerType == PeerType.Channel)
        {
            var channelReadModel = await channelAppService.GetAsync(input.ToPeer.PeerId);

            if (!await CanSendAsPeerAsync(input.ToPeer.PeerId, input.RequestInfo.UserId))
            {
                var admin = channelReadModel.AdminList.FirstOrDefault(p => p.UserId == input.SenderUserId);
                if (admin is { AdminRights.Anonymous: true })
                {
                    return channelReadModel.ChannelId.ToChannelPeer();
                }

                return null;
            }
            var sendAsPeer = await GetDefaultSendAsAsync(input.RequestInfo.UserId, input.ToPeer);
            if (sendAsPeer != null)
                return sendAsPeer;

            if (channelReadModel is { MegaGroup: true, LinkedChatId: not null })
            {
                sendAsPeer = channelReadModel.ChannelId.ToChannelPeer();
                if (await IsValidSendAsPeerAsync(input.RequestInfo.UserId, input.ToPeer, sendAsPeer))
                {
                    return sendAsPeer;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// A reply may target a single checklist item via <c>todo_item_id</c>. If the message being
    /// replied to is not a checklist, the field is meaningless and is dropped, so clients never
    /// receive a task reference pointing at a message without tasks — matching TDLib, which resets
    /// <c>checklist_task_id</c> in the same situation.
    /// See https://corefork.telegram.org/api/todo
    /// </summary>
    private async Task ClearTodoItemIdIfNotChecklistAsync(SendMessageInput input, long ownerPeerId, int? replyToMsgId)
    {
        if (input.InputReplyTo is not TInputReplyToMessage { TodoItemId: > 0 } replyToMessage)
        {
            return;
        }

        if (replyToMsgId is not > 0)
        {
            replyToMessage.TodoItemId = null;
            return;
        }

        var repliedMessage = await queryProcessor.ProcessAsync(
            new GetMessageByPeerIdAndMessageIdQuery(ownerPeerId, replyToMsgId.Value));
        if (repliedMessage?.Media2 is not TMessageMediaToDo todoMedia ||
            todoMedia.Todo.List.All(p => p.Id != replyToMessage.TodoItemId))
        {
            replyToMessage.TodoItemId = null;
        }
    }

    /// <param name="scheduleDateOverride">
    /// Set when the server itself queues the message (video processing), so it is queued at the
    /// estimated conversion date even though the client asked for an immediate send.
    /// </param>
    private async Task<SendMessageItem> CreateSendMessageItemAsync(SendMessageInput input,
        int? scheduleDateOverride = null,
        Dictionary<string, QuickReplyItem>? quickReplies = null,
        bool isMultiNonGroupedBatch = false)
    {
        // A message sent with quick_reply_shortcut is not delivered anywhere: it is stored as a message of
        // that shortcut. Clients address it to inputPeerSelf.
        // See https://corefork.telegram.org/api/business#quick-reply-shortcuts
        QuickReplyItem? quickReplyItem = null;
        if (input.InputQuickReplyShortcut != null)
        {
            if (input.ToPeer.PeerType is not (PeerType.Self or PeerType.User) ||
                input.ToPeer.PeerId != input.SenderUserId)
            {
                RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
            }

            quickReplyItem = await quickReplyService.ResolveForSendAsync(input.SenderUserId,
                input.InputQuickReplyShortcut, quickReplies ?? new(StringComparer.OrdinalIgnoreCase));
        }

        //await CheckSendAsAsync(input);
        await CheckGlobalPrivacySettingsAsync(input);
        await ValidateReplyToAsync(input.SenderUserId, input.ToPeer, input.InputReplyTo);
        var channelReadModel = await CheckChannelBannedRightsAsync(input, isMultiNonGroupedBatch);

        var entityResult = await ProcessMessageEntitiesAsync(input.Message, input.Entities, input.ToPeer);
        var entities = entityResult.Entities;
        var mentionedUserIds = entityResult.MentionedUserIds;
        var ownerPeerId = input.ToPeer.PeerType == PeerType.Channel ? input.ToPeer.PeerId : input.SenderUserId;
        var replyToMsgId = input.InputReplyTo.ToReplyToMsgId();
        var effectiveSavedPeerId = input.SavedPeerId ?? (channelReadModel?.IsMonoforum == true ? new Peer(PeerType.User, input.SenderUserId) : null);
        if (channelReadModel?.IsMonoforum == true &&
            replyToMsgId is > 0 &&
            effectiveSavedPeerId != null)
        {
            var repliedMonoforumMessage = await queryProcessor.ProcessAsync(
                new GetMessageByIdQuery(MessageId.Create(ownerPeerId, replyToMsgId.Value).Value));
            if (repliedMonoforumMessage?.SavedPeerId != null &&
                repliedMonoforumMessage.SavedPeerId.PeerId != effectiveSavedPeerId.PeerId)
            {
                RpcErrors.RpcErrors400.ReplyMessageIdInvalid.ThrowRpcError();
            }
        }

        await ClearTodoItemIdIfNotChecklistAsync(input, ownerPeerId, replyToMsgId);
        var botTopic = input.BotForumRoots ?? (botForums == null ? null : await botForums.ResolveMessageAsync(input));
        var topMsgId = botTopic?.Local ?? await ResolveThreadRootAsync(input, ownerPeerId);
        if (botTopic != null && input.InputReplyTo is TInputReplyToMessage replyToTopic)
            replyToTopic.TopMsgId = botTopic.Local;

        // Reply to group: ToPeerId=input.ToPeerId,SenderUserId=input.UserId
        // Reply to user:  ToPeerId=Input.UserId,OwnerPeerId=input.ToPeerId,MessageId=replyToMsgId

        var replyToMsgItems =
            await queryProcessor.ProcessAsync(new GetReplyToMsgIdListQuery(input.ToPeer, input.SenderUserId,
                replyToMsgId));
        var idType = IdType.MessageId;
        var subType = input.MessageSubType != MessageSubType.Normal
            ? input.MessageSubType
            : input.MessageAction is TMessageActionStarGift
                ? MessageSubType.StarGift
                : MessageSubType.Normal;
        var messageActionType = input.MessageAction switch
        {
            TMessageActionPhoneCall => MessageActionType.PhoneCall,
            TMessageActionConferenceCall => MessageActionType.PhoneCall,
            TMessageActionPaidMessagesPrice => MessageActionType.PaidMessagesPriceUpdated,
            TMessageActionSuggestedPostApproval => MessageActionType.ToggleSuggestedPostApproval,
            TMessageActionSuggestedPostSuccess => MessageActionType.SuggestedPostSuccess,
            TMessageActionSuggestedPostRefund => MessageActionType.SuggestedPostRefund,
            TMessageActionGiftStars => MessageActionType.GiftStars,
            TMessageActionPaidMessage => MessageActionType.PaidMessage,
            TMessageActionGiftCode => MessageActionType.GiftCode,
            TMessageActionPrizeStars => MessageActionType.PrizeStars,
            TMessageActionPaymentSentMe => MessageActionType.PaymentSentMe,
            TMessageActionPaymentSent => MessageActionType.PaymentSent,
            TMessageActionPaymentRefunded => MessageActionType.PaymentRefunded,
            TMessageActionNoForwardsToggle => MessageActionType.NoForwardsToggle,
            TMessageActionNoForwardsRequest => MessageActionType.NoForwardsRequest,
            TMessageActionBoostApply => MessageActionType.BoostApply,
            TMessageActionGiveawayLaunch => MessageActionType.GiveawayLaunch,
            TMessageActionGiveawayResults => MessageActionType.GiveawayResults,
            TMessageActionSetChatTheme => MessageActionType.SetChatTheme,
            _ => MessageActionType.None
        };
        var post = channelReadModel?.Broadcast ?? false;
        var linkedChannelId = channelReadModel?.Broadcast ?? false ? channelReadModel.LinkedChatId : null;
        var sendAs = await GetDefaultSendAsAsync(input);
        string? postAuthor = null;
        var isPublicPost = channelReadModel is { Broadcast: true, UserName: not null };
        int? views = null;
        if (channelReadModel?.Broadcast ?? false)
        {
            views = 1;
        }
        if (channelReadModel is { Signatures: true, Broadcast: true } && !IsSystemGiveawayMessage(input))
        {
            if (sendAs?.PeerType == PeerType.Channel)
            {
                var sendAsChannelReadModel = await channelAppService.GetAsync(sendAs.PeerId);
                postAuthor = sendAsChannelReadModel.Title;
            }
            else
            {
                var userReadModel = await userAppService.GetAsync(input.RequestInfo.UserId);
                postAuthor = $"{userReadModel.FirstName} {userReadModel.LastName}";
            }

            if (sendAs == null && channelReadModel.SignatureProfiles)
            {
                sendAs = input.RequestInfo.UserId.ToUserPeer();
            }
        }

        postAuthor = input.PostAuthor ?? postAuthor;
        views = input.Views ?? views;

        var scheduleDate = quickReplyItem != null ? null : scheduleDateOverride ?? input.ScheduleDate;
        if (scheduleDate.HasValue && !scheduleDateOverride.HasValue &&
            ScheduledMessageRules.ShouldSendImmediately(scheduleDate.Value, CurrentDate))
        {
            // "If the schedule_date is less than 10 seconds in the future, the message will be sent
            // immediately, generating a normal updateNewMessage/updateNewChannelMessage."
            // See https://corefork.telegram.org/api/scheduled-messages
            scheduleDate = null;
        }

        var pts = 0;
        MessageReply? reply = null;
        if (post && linkedChannelId.HasValue)
        {
            reply = new MessageReply(linkedChannelId, 0, 0, 0, []);
        }

        var messageId = input.MessageId ?? input.ScheduledMessageId ?? await idGenerator.NextIdAsync(idType, ownerPeerId);
        //var messageId = 0;
        int? scheduleMessageId = null;
        if (scheduleDate.HasValue)
        {
            // The id inside the schedule queue comes from the same per peer sequence as real message ids:
            // clients address a queued message with a plain message id (messages.editMessage,
            // messages.deleteScheduledMessages), so the two id spaces must never overlap.
            scheduleMessageId = input.ScheduledMessageId
                ?? (input.MessageId.HasValue
                    ? await idGenerator.NextIdAsync(IdType.MessageId, ownerPeerId)
                    : messageId);
        }

        // An imported message keeps the timestamp it had in the chat it came from, so the history
        // lands under its own day separators instead of all arriving "today".
        // See https://corefork.telegram.org/api/import
        var date = input.Date ?? CurrentDate;
        var hashtags = GetHashtags(input.Message);
        byte[]? encryptedData = null;
        byte[]? inboxMessageEncryptedData = null;
        var encryptionConfig = options.CurrentValue.EncryptionConfig;
        if (!string.IsNullOrEmpty(input.Message) &&
            encryptionConfig is { Enabled: true, MessageKeys.Count: > 0 })
        {
            var keyConfig = encryptionConfig.MessageKeys[0];
            var encryptionKey = Encoding.UTF8.GetBytes(keyConfig.Key);
            encryptedData = dataEncryptionHelper.Encrypt(keyConfig.Id, encryptionKey, ownerPeerId, input.Message);

            if (input.ToPeer.PeerType == PeerType.User && input.ToPeer.PeerId != input.SenderUserId)
            {
                inboxMessageEncryptedData =
                    dataEncryptionHelper.Encrypt(keyConfig.Id, encryptionKey, input.ToPeer.PeerId, input.Message);
            }
        }
        var canSetMessageNoForwards = input.NoForwards &&
            (peerHelper.IsBotUser(input.SenderUserId) ||
             (input.ViaBusinessBotId ?? input.RequestInfo.BusinessBotId).HasValue ||
             (await userAppService.GetAsync((long?)input.SenderUserId))?.Bot == true);
        int? fromBoostsApplied = null;
        if (input.SendMessageType != SendMessageType.MessageService
            && channelReadModel is { Broadcast: false, IsMonoforum: false }
            && (sendAs == null || sendAs.PeerType == PeerType.User))
        {
            var isAnonymousAdmin = channelReadModel.AdminList.Any(
                p => p.UserId == input.SenderUserId && p.AdminRights.Anonymous);
            if (!isAnonymousAdmin)
            {
                var applied = await boostService.GetUserActiveBoostCountAsync(
                    channelReadModel.ChannelId, input.SenderUserId);
                if (applied > 0)
                {
                    fromBoostsApplied = applied;
                }
            }
        }
        int? effectiveTtlPeriod = quickReplyItem != null ? null : input.TtlPeriod;
        var isTtlFromDefaultSetting = false;
        if (quickReplyItem == null && (!effectiveTtlPeriod.HasValue || effectiveTtlPeriod.Value <= 0))
        {
            if (input.ToPeer.PeerType == PeerType.Channel)
            {
                if (channelReadModel?.TtlPeriod is > 0)
                {
                    effectiveTtlPeriod = channelReadModel.TtlPeriod;
                }
            }
            else if (input.ToPeer.PeerType is PeerType.User or PeerType.Self &&
                     input.SendMessageType != SendMessageType.MessageService)
            {
                var existingDialog = await queryProcessor.ProcessAsync(
                    new GetDialogByIdQuery(DialogId.Create(input.SenderUserId, input.ToPeer).Value));
                if (existingDialog != null)
                {
                    if (existingDialog.TtlPeriod is > 0)
                    {
                        effectiveTtlPeriod = existingDialog.TtlPeriod;
                    }
                }
                else if (defaultHistoryTtlStore != null)
                {
                    var defaultTtl = await defaultHistoryTtlStore.GetAsync(input.SenderUserId);
                    if (defaultTtl > 0)
                    {
                        effectiveTtlPeriod = defaultTtl;
                        isTtlFromDefaultSetting = true;

                        // Mirror default TTL to the recipient's new dialog in a 1:1 chat.
                        if (input.ToPeer.PeerType == PeerType.User && input.ToPeer.PeerId != input.SenderUserId)
                        {
                            var recipientDialogId = DialogId.Create(input.ToPeer.PeerId, PeerType.User, input.SenderUserId);
                            var recipientDialog = await queryProcessor.ProcessAsync(new GetDialogByIdQuery(recipientDialogId.Value));
                            if (recipientDialog == null)
                            {
                                await commandBus.PublishAsync(new SetDialogTtlPeriodCommand(
                                    recipientDialogId,
                                    input.RequestInfo with { ReqMsgId = 0, RequestId = Guid.NewGuid() },
                                    input.ToPeer.PeerId,
                                    new Peer(PeerType.User, input.SenderUserId),
                                    defaultTtl));
                            }
                        }
                    }
                }
            }
        }

        var messageItem = new MessageItem(
            input.ToPeer with { PeerId = ownerPeerId /*, AccessHash = 0 */ },
            input.ToPeer,
            new Peer(PeerType.User, input.SenderUserId),
            input.SenderUserId,
            messageId,
            input.Message,
            date,
            input.RandomId,
            true,
            input.SendMessageType,
            //(MessageType)input.SendMessageType,
            input.MessageType,
            subType,
            input.InputReplyTo,
            //input.MessageActionData,
            input.MessageAction,
            messageActionType,
            entities,
            input.Media,
            input.GroupId,
            FwdHeader: input.FwdHeader,
            PollId: input.PollId,
            Post: post,
            // A bot's inputKeyboardButtonUrlAuth is input-only; clients get keyboardButtonUrlAuth.
            ReplyMarkup: await urlAuthService.NormalizeAsync(input.SenderUserId, input.ReplyMarkup),
            TopMsgId: topMsgId,
            ForumTopic: botTopic != null || (topMsgId.HasValue && channelReadModel?.Forum == true),
            PrivateTopicPeerRoot: botTopic?.Remote,
            PostAuthor: postAuthor,
            SendAs: sendAs,
            Effect: input.Effect,
            ReplyToMsgItems: replyToMsgItems?.ToList(),
            LinkedChannelId: linkedChannelId,
            Pts: pts,
            Silent: input.Silent,
            ScheduleDate: scheduleDate,
            ScheduleMessageId: scheduleMessageId,
            Reply: reply,
            InvertMedia: input.InvertMedia,
            PublicPosts: isPublicPost,
            Hashtags: hashtags,
            MentionedUserIds: mentionedUserIds,
            Views: views,
			EncryptedData: encryptedData,
            InboxMessageEncryptedData: inboxMessageEncryptedData,
            SavedPeerId: input.SavedPeerId ??
                (channelReadModel?.IsMonoforum == true
                    ? new Peer(PeerType.User, input.SenderUserId)
                    : quickReplyItem == null &&
                      input.SendMessageType != SendMessageType.MessageService &&
                      SavedMessagesHelper.IsSavedMessagesPeer(input.ToPeer, input.SenderUserId)
                        ? new Peer(PeerType.User, input.SenderUserId)
                        : null),
            PaidMessageStars: input.PaidMessageStars,
            RichMessage: input.RichMessage,
            SuggestedPost: input.SuggestedPost,
            PaidSuggestedPostStars: post && input.PaidSuggestedPostStars,
            PaidSuggestedPostTon: post && input.PaidSuggestedPostTon,
            TtlPeriod: effectiveTtlPeriod,
            IsTtlFromDefaultSetting: isTtlFromDefaultSetting,
            NoForwards: quickReplyItem == null && canSetMessageNoForwards,
            QuickReplyItem: quickReplyItem,
            IsBusinessAutoReply: input.IsBusinessAutoReply,
            ViaBotId: input.ViaBotId,
            GuestInlineId: input.GuestInlineId,
            BotInlineId: input.BotInlineId,
            ViaBusinessBotId: input.ViaBusinessBotId ?? input.RequestInfo.BusinessBotId,
            FromScheduled: input.FromScheduled,
            FromBoostsApplied: fromBoostsApplied,
            HasUrl: MessageContentUrlHelper.HasUrl(input.MessageType, input.Media, entities)
        );

        var sendMessageItem = new SendMessageItem(messageItem, input.ClearDraft, mentionedUserIds, []);

        return sendMessageItem;
    }

    /// <summary>
    /// Resolves the thread root a message belongs to. Clients normally send it as
    /// <c>inputReplyToMessage.top_msg_id</c>, but a reply posted from a plain message view carries only
    /// <c>reply_to_msg_id</c>; without the root, a reply to a comment would be invisible in the thread.
    /// The resolved value is also written back onto the request so the message keeps
    /// <c>reply_to_top_id</c>. See https://corefork.telegram.org/api/threads
    /// </summary>
    private async Task<int?> ResolveThreadRootAsync(SendMessageInput input, long ownerPeerId)
    {
        var inputReplyToMessage = input.InputReplyTo as TInputReplyToMessage;
        var topMsgId = input.TopMsgId ?? inputReplyToMessage?.TopMsgId;
        if (topMsgId.HasValue || inputReplyToMessage == null || input.ToPeer.PeerType != PeerType.Channel)
        {
            return topMsgId;
        }

        var repliedTo = await queryProcessor.ProcessAsync(
            new GetMessageByIdQuery(MessageId.Create(ownerPeerId, inputReplyToMessage.ReplyToMsgId).Value));

        // Only a reply to a message that is itself inside a thread inherits a root. A reply to a
        // top-level message keeps reply_to_msg_id alone, which already identifies the thread.
        topMsgId = repliedTo?.TopMsgId ?? (repliedTo?.ReplyToMsgId > 0 ? repliedTo.ReplyToMsgId : null);
        if (topMsgId.HasValue)
        {
            inputReplyToMessage.TopMsgId = topMsgId;
        }

        return topMsgId;
    }

    public async Task ValidateReplyToAsync(long senderUserId, Peer toPeer, IInputReplyTo? inputReplyTo)
    {
        if (senderUserId != MyTelegramConsts.RepliesServiceUserId)
        {
            MessageLengthHelper.ValidateQuote(inputReplyTo, appConfigHelper);
        }

        if (inputReplyTo is not TInputReplyToMessage { ReplyToPeerId: not null } replyTo ||
            senderUserId == MyTelegramConsts.RepliesServiceUserId)
        {
            return;
        }

        var replyToPeer = peerHelper.GetPeer(replyTo.ReplyToPeerId, senderUserId);
        if (replyToPeer == null)
        {
            return;
        }

        var normalizedReplyPeerType = replyToPeer.PeerType == PeerType.Self ? PeerType.User : replyToPeer.PeerType;
        var normalizedToPeerType = toPeer.PeerType == PeerType.Self ? PeerType.User : toPeer.PeerType;
        if (normalizedReplyPeerType == normalizedToPeerType && replyToPeer.PeerId == toPeer.PeerId)
        {
            return;
        }

        if (replyToPeer.PeerType is PeerType.Channel or PeerType.Chat)
        {
            var replyChannel = await queryProcessor.ProcessAsync(new GetChannelByIdQuery(replyToPeer.PeerId));
            if (replyChannel?.NoForwards == true)
            {
                RpcErrors.RpcErrors400.ChatForwardsRestricted.ThrowRpcError();
            }
        }
        else if (replyToPeer.PeerType == PeerType.User && replyToPeer.PeerId != senderUserId)
        {
            if (await privateChatNoForwardsService.IsProtectedAsync(senderUserId, replyToPeer.PeerId))
            {
                RpcErrors.RpcErrors400.ChatForwardsRestricted.ThrowRpcError();
            }
        }

        IMessageReadModel? repliedMsg = replyToPeer.PeerType switch
        {
            PeerType.Channel => await queryProcessor.ProcessAsync(
                new GetMessageByIdQuery(MessageId.Create(replyToPeer.PeerId, replyTo.ReplyToMsgId).Value)),
            PeerType.Chat => await queryProcessor.ProcessAsync(
                    new GetMessageByIdQuery(MessageId.Create(replyToPeer.PeerId, replyTo.ReplyToMsgId).Value))
                ?? await queryProcessor.ProcessAsync(
                    new GetMessageByIdQuery(MessageId.Create(senderUserId, replyTo.ReplyToMsgId).Value)),
            PeerType.User or PeerType.Self => await queryProcessor.ProcessAsync(
                new GetMessageByIdQuery(MessageId.Create(senderUserId, replyTo.ReplyToMsgId).Value)),
            _ => null
        };

        if (repliedMsg?.NoForwards == true)
        {
            RpcErrors.RpcErrors400.ChatForwardsRestricted.ThrowRpcError();
        }
    }

    public List<string> GetHashtags(string? message)
    {
        return messageEntityService.GetHashtags(message);
    }

    /// <summary>
    /// Puts the messages into the schedule queue of their peer and answers the client with the
    /// <c>updateNewScheduledMessage</c> updates it expects.
    /// See https://corefork.telegram.org/api/scheduled-messages
    /// </summary>
    private async Task SaveScheduledMessagesAsync(List<ScheduledQueueItem> scheduledItems, RequestInfo requestInfo)
    {
        var documents = await scheduledMessageStore.SaveAsync(scheduledItems, requestInfo);
        var updates = scheduledMessageStore.BuildNewScheduledUpdates(documents, requestInfo.UserId, requestInfo.Layer);

        // Nothing else answers the request: a scheduled message never reaches the send saga, so the
        // domain event handler that normally produces the rpc result never runs.
        if (requestInfo.ReqMsgId != 0)
        {
            await objectMessageSender.SendRpcMessageToClientAsync(requestInfo, updates);
        }

        // In a broadcast channel the queue is shared, so every admin allowed to post is notified; the
        // clients key scheduled messages by peer, so the post drops straight into their scheduled view.
        // See https://corefork.telegram.org/api/scheduled-messages
        var toPeer = scheduledItems[0].Item.ToPeer;
        var audience = await scheduledMessageStore.GetQueueAudienceAsync(toPeer, requestInfo.UserId);
        foreach (var userId in audience)
        {
            await objectMessageSender.PushMessageToPeerAsync(new Peer(PeerType.User, userId), updates,
                excludeAuthKeyId: requestInfo.ReqMsgId != 0 && userId == requestInfo.UserId ? requestInfo.AuthKeyId : null);
        }
    }

    /// <summary>
    /// Validates every scheduling request of the batch before anything is written.
    /// </summary>
    private async Task ValidateScheduledMessagesAsync(List<SendMessageInput> inputs)
    {
        var scheduledInputs = inputs.Where(p => p.ScheduleDate.HasValue).ToList();
        if (scheduledInputs.Count == 0)
        {
            return;
        }

        foreach (var input in scheduledInputs)
        {
            if (ScheduledMessageRules.ShouldSendImmediately(input.ScheduleDate!.Value, CurrentDate))
            {
                continue;
            }

            await scheduledMessageStore.ValidateAsync(input.SenderUserId, input.ToPeer, input.ScheduleDate.Value,
                input.ScheduleRepeatPeriod, scheduledInputs.Count,
                bypassBotCheck: input.IsServerScheduledSuggestedPost);
        }
    }

    private async Task CheckGlobalPrivacySettingsAsync(SendMessageInput input)
    {
        if (input.SendMessageType == SendMessageType.MessageService &&
            input.MessageAction is TMessageActionNoForwardsToggle or TMessageActionNoForwardsRequest)
        {
            return;
        }

        if (input.ToPeer.PeerType == PeerType.User && input.RequestInfo.UserId != input.ToPeer.PeerId)
        {
            var globalPrivacySettings = await privacyAppService.GetGlobalPrivacySettingsAsync(input.ToPeer.PeerId);
            if (globalPrivacySettings?.NewNoncontactPeersRequirePremium ?? false)
            {
                var userReadModel = await userAppService.GetAsync(input.RequestInfo.UserId);
                if (userReadModel.UserId != MyTelegramConsts.NotificationServiceUserId && !userReadModel.Premium)
                {
                    var contactType =
                        await contactAppService.GetContactTypeAsync(input.RequestInfo.UserId, input.ToPeer.PeerId);
                    if (contactType != ContactType.Mutual && contactType != ContactType.ContactOfTargetUser)
                    {
                        RpcErrors.RpcErrors406.PrivacyPremiumRequired.ThrowRpcError();
                    }
                }
            }
        }
    }

    public Task<MessageEntityProcessingResult> ProcessMessageEntitiesAsync(
        string? message,
        IEnumerable<IMessageEntity>? entities,
        Peer toPeer)
    {
        return messageEntityService.ProcessAsync(message, entities, toPeer);
    }

    private Task<GetMessageOutput> GetMessagesCoreAsync<TRequest>(TRequest input)
        where TRequest : GetPagedListInput
    {
        var query = objectMapper.Map<TRequest, GetMessagesQuery>(input);
        query.Offset = offsetHelper.GetOffsetInfo(input);

        return GetMessagesInternalAsync(query);
    }

    private async Task<(int? Count, int? OffsetIdOffset)> GetPaginationCountsAsync(GetMessagesQuery query,
        IReadOnlyCollection<IMessageReadModel> messageList)
    {
        var offset = query.Offset;
        if (offset == null || query.SortByPtsAscending || query.Pts > 0 || query.MessageIdList?.Count > 0)
        {
            return (null, null);
        }

        if (offset.StartsFromTop && messageList.Count < offset.OlderTake)
        {
            // All matched messages are returned
            return (messageList.Count, 0);
        }

        var count = await queryProcessor.ProcessAsync(new GetMessagesCountQuery(query));
        if (messageList.Count == 0)
        {
            return (count, null);
        }

        // offset_id_offset is the position of messages[0] (the newest returned message) in the whole list
        var newestMessageId = messageList.Max(p => p.MessageId);
        var offsetIdOffset = await queryProcessor.ProcessAsync(new GetMessagesCountQuery(query, newestMessageId));

        return (count, offsetIdOffset);
    }

    public Task<GetMessageOutput> BuildMessageOutputAsync(
        long selfUserId,
        IReadOnlyCollection<IMessageReadModel> messageList,
        int limit,
        IReadOnlyCollection<long>? extraUserIds = null,
        IReadOnlyCollection<long>? extraChannelIds = null,
        int pts = 0,
        bool? hasMoreData = null)
    {
        return BuildMessageOutputInternalAsync(
            selfUserId,
            messageList,
            limit,
            isSearchGlobal: false,
            pts: pts,
            offsetInfo: null,
            users: extraUserIds,
            chats: extraChannelIds,
            hasMoreData: hasMoreData);
    }

    private async Task<GetMessageOutput> GetMessagesInternalAsync(GetMessagesQuery query,
        IReadOnlyCollection<long>? users = null,
        IReadOnlyCollection<long>? chats = null)
    {
        var messageList = await queryProcessor.ProcessAsync(query);
        var (totalCount, offsetIdOffset) = await GetPaginationCountsAsync(query, messageList);
        var limit = query.Offset?.Limit ?? query.Limit;

        var output = await BuildMessageOutputInternalAsync(
            query.SelfUserId,
            messageList,
            limit,
            query.IsSearchGlobal,
            query.Pts,
            query.Offset,
            users,
            chats,
            hasMoreData: totalCount.HasValue ? totalCount.Value > messageList.Count : limit > 0 && limit == messageList.Count);

        output.TotalCount = totalCount;
        output.OffsetIdOffset = offsetIdOffset;

        return output;
    }

    private async Task<GetMessageOutput> BuildMessageOutputInternalAsync(
        long selfUserId,
        IReadOnlyCollection<IMessageReadModel> messageList,
        int limit,
        bool isSearchGlobal,
        int pts,
        OffsetInfo? offsetInfo,
        IReadOnlyCollection<long>? users = null,
        IReadOnlyCollection<long>? chats = null,
        bool? hasMoreData = null)
    {
        HashSet<long> userIds = users?.ToHashSet() ?? [];
        HashSet<long> channelIds = chats?.ToHashSet() ?? [];
        userIds.Add(selfUserId);

        AddExtraPeerIds(messageList, userIds, channelIds);
        var userIdList = userIds.ToList();

        var userList = await userAppService.GetListAsync(userIdList);

        var channelList = channelIds.Count == 0
            ? []
            : await channelAppService.GetListAsync(channelIds);

        var contactList = await queryProcessor
            .ProcessAsync(new GetContactListQuery(selfUserId, userIdList));

        var photoIds = new List<long>();
        photoIds.AddRange(channelList.Select(p => p.PhotoId ?? 0));
        photoIds.AddRange(userList.Select(p => p.PersonalPhotoId ?? 0));
        photoIds.AddRange(userList.Select(p => p.ProfilePhotoId ?? 0));
        photoIds.AddRange(userList.Select(p => p.FallbackPhotoId ?? 0));
        photoIds.AddRange(contactList.Select(p => p.PhotoId ?? 0));
        photoIds.RemoveAll(p => p == 0);

        var photoList = await photoAppService.GetListAsync(photoIds);

        IReadOnlyCollection<long> joinedChannelIdList = new List<long>();
        if (channelIds.Count > 0)
        {
            joinedChannelIdList = await queryProcessor
                .ProcessAsync(new GetJoinedChannelIdListQuery(selfUserId, [.. channelIds]));
        }

        var privacyList = await privacyAppService.GetPrivacyListAsync(userIdList);
        IReadOnlyCollection<IChannelMemberReadModel> channelMemberList = new List<IChannelMemberReadModel>();
        if (joinedChannelIdList.Count > 0)
        {
            channelMemberList = await queryProcessor
                .ProcessAsync(
                    new GetChannelMemberListByChannelIdListQuery(selfUserId, joinedChannelIdList.ToList()));
        }

        if (pts == 0 && messageList.Count > 0)
        {
            pts = messageList.Max(p => p.Pts);
            if (!isSearchGlobal && messageList.All(p => p.ToPeerType == PeerType.Channel))
            {
                var targetChannelId = messageList.First().ToPeerId;
                if (messageList.All(p => p.ToPeerId == targetChannelId))
                {
                    var channelPts = await queryProcessor.ProcessAsync(new GetPtsByPeerIdQuery(targetChannelId));
                    if (channelPts != null && channelPts.Pts > pts)
                    {
                        pts = channelPts.Pts;
                    }
                }
            }
        }

        var pollIdList = messageList.Where(p => p.PollId.HasValue).Select(p => p.PollId!.Value).ToList();
        IReadOnlyCollection<IPollReadModel>? pollReadModels = null;
        IReadOnlyCollection<IPollAnswerVoterReadModel>? chosenOptions = null;

        if (pollIdList.Count > 0)
        {
            pollReadModels = await queryProcessor.ProcessAsync(new GetPollsQuery(pollIdList));
            chosenOptions = await queryProcessor
                .ProcessAsync(new GetChosenVoteAnswersQuery(pollIdList, selfUserId));
        }

        return new GetMessageOutput(channelList,
            channelMemberList,
            [],
            contactList,
            joinedChannelIdList,
            messageList,
            privacyList,
            userList,
            photoList,
            pollReadModels,
            chosenOptions,
            [],
            hasMoreData ?? (limit == messageList.Count),
            isSearchGlobal,
            pts,
            selfUserId,
            limit,
            offsetInfo
        );
    }

    public (HashSet<long> userIds, HashSet<long> channelIds) GetExtraPeerIds(
        IReadOnlyCollection<IMessageReadModel> messageReadModels)
    {
        var userIds = new HashSet<long>();
        var channelIds = new HashSet<long>();
        AddExtraPeerIds(messageReadModels, userIds, channelIds);

        return (userIds, channelIds);
    }

    private void AddExtraPeerIds(IReadOnlyCollection<IMessageReadModel> messageReadModels, HashSet<long> userIds,
        HashSet<long> channelIds)
    {
        void AddPeerIdIfNeeded(Peer? peer)
        {
            switch (peer?.PeerType)
            {
                case PeerType.Channel:
                    channelIds.Add(peer.PeerId);
                    break;

                case PeerType.User:
                case PeerType.Self:
                    userIds.Add(peer.PeerId);
                    break;
            }
        }

        foreach (var messageReadModel in messageReadModels)
        {
            AddPeerIdIfNeeded(messageReadModel.SendAs);
            AddPeerIdIfNeeded(messageReadModel.SavedPeerId);
            if (!messageReadModel.Post && messageReadModel.RecentReactions2 != null)
            {
                foreach (var reaction in messageReadModel.RecentReactions2)
                    if (reaction.Reaction is not TReactionPaid)
                        AddPeerIdIfNeeded(reaction.PeerId);
            }
            if (SavedMessagesHelper.IsSavedMessagesMessage(
                    messageReadModel.OwnerPeerId,
                    messageReadModel.ToPeerType,
                    messageReadModel.ToPeerId,
                    messageReadModel.IsQuickReplyMessage,
                    messageReadModel.SendMessageType))
            {
                AddPeerIdIfNeeded(SavedMessagesHelper.ResolveEffectiveSavedPeer(
                    messageReadModel.OwnerPeerId,
                    messageReadModel.SavedPeerId,
                    messageReadModel.FwdHeader));
            }
            AddPeerIdIfNeeded(messageReadModel.FwdHeader?.SavedFromPeer);

            var fwd = messageReadModel.FwdHeader;
            AddPeerIdIfNeeded(fwd?.FromId);
            AddPeerIdIfNeeded(fwd?.SavedFromId);
            AddPeerIdIfNeeded(fwd?.SavedFromPeer);
            AddPeerIdIfNeeded(messageReadModel.SendAs);
            if (messageReadModel.ViaBotId is > 0)
            {
                userIds.Add(messageReadModel.ViaBotId.Value);
            }
            if (messageReadModel.ViaBusinessBotId is > 0)
            {
                userIds.Add(messageReadModel.ViaBusinessBotId.Value);
            }
            var senderPeer = peerHelper.GetPeer(messageReadModel.SenderPeerId);
            AddPeerIdIfNeeded(senderPeer);

            switch (messageReadModel.ToPeerType)
            {
                case PeerType.Channel:
                    channelIds.Add(messageReadModel.ToPeerId);
                    break;

                case PeerType.User:
                    userIds.Add(messageReadModel.ToPeerId);
                    break;
            }

            switch (messageReadModel.MessageAction)
            {
                case TMessageActionChatAddUser messageActionChatAddUser:
                    foreach (var userId in messageActionChatAddUser.Users)
                    {
                        userIds.Add(userId);
                    }
                    break;

                case TMessageActionChatJoinedByLink messageActionChatJoinedByLink:
                    userIds.Add(messageActionChatJoinedByLink.InviterId);
                    break;

                case TMessageActionChatJoinedByRequest:

                    break;

                case TMessageActionChatDeleteUser messageActionChatDeleteUser:
                    userIds.Add(messageActionChatDeleteUser.UserId);
                    break;

                case TMessageActionStarGift { FromId: TPeerUser starGiftFromUser }:
                    userIds.Add(starGiftFromUser.UserId);
                    break;

                case TMessageActionGiftCode { BoostPeer: TPeerChannel giftBoostChannel }:
                    channelIds.Add(giftBoostChannel.ChannelId);
                    break;

                case TMessageActionPrizeStars { BoostPeer: TPeerChannel prizeBoostChannel }:
                    channelIds.Add(prizeBoostChannel.ChannelId);
                    break;

                case TMessageActionManagedBotCreated managedBotCreated when managedBotCreated.BotId > 0:
                    userIds.Add(managedBotCreated.BotId);
                    break;

                case TMessageActionRequestedPeer requestedPeer:
                    foreach (var p in requestedPeer.Peers ?? [])
                    {
                        switch (p)
                        {
                            case TPeerUser pu:
                                userIds.Add(pu.UserId);
                                break;
                            case TPeerChannel pch:
                                channelIds.Add(pch.ChannelId);
                                break;
                        }
                    }
                    break;

                case TMessageActionRequestedPeerSentMe requestedPeerSentMe:
                    foreach (var rp in requestedPeerSentMe.Peers ?? [])
                    {
                        switch (rp)
                        {
                            case TRequestedPeerUser rpu:
                                userIds.Add(rpu.UserId);
                                break;
                            case TRequestedPeerChannel rpch:
                                channelIds.Add(rpch.ChannelId);
                                break;
                        }
                    }
                    break;
            }

            switch (messageReadModel.Media2)
            {
                case TMessageMediaGiveaway mediaGiveaway:
                    if (mediaGiveaway.Channels != null)
                    {
                        foreach (var cid in mediaGiveaway.Channels)
                        {
                            channelIds.Add(cid);
                        }
                    }
                    break;

                case TMessageMediaGiveawayResults mediaGiveawayResults:
                    channelIds.Add(mediaGiveawayResults.ChannelId);
                    if (mediaGiveawayResults.Winners != null)
                    {
                        foreach (var winnerId in mediaGiveawayResults.Winners)
                        {
                            userIds.Add(winnerId);
                        }
                    }
                    break;

                case TMessageMediaWebPage mediaWebPage:
                    WebPagePeerCollector.CollectInto(mediaWebPage.Webpage, userIds, channelIds);
                    break;
            }
        }
    }
}
