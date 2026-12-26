namespace MyTelegram.Messenger.Services.Impl;

public class DialogAppService(
    ICommandBus commandBus,
    IQueryProcessor queryProcessor,
    IPhotoAppService photoAppService,
    IPrivacyAppService privacyAppService,
    IChannelAppService channelAppService,
    IUserAppService userAppService,
    IPeerHelper peerHelper,
    IOffsetHelper offsetHelper)
    : BaseAppService, IDialogAppService, ITransientDependency
{
    public async Task<GetDialogOutput> GetDialogsAsync(GetDialogInput input)
    {
        var dialogReadModels = await GetDialogListAsync(input);
        var (messageReadModels, channelReadModels) = await GetTopMessagesAndChannelsAsync(input, dialogReadModels);
        var activeChannelDict = channelReadModels
            .Where(c => !c.IsDeleted)
            .ToDictionary(k => k.ChannelId, v => v);
        if (dialogReadModels.Any(d => d.ToPeerType == PeerType.Channel && !activeChannelDict.ContainsKey(d.ToPeerId)))
        {
            dialogReadModels = dialogReadModels
                .Where(d => d.ToPeerType != PeerType.Channel || activeChannelDict.ContainsKey(d.ToPeerId))
                .ToList();
        }

        // Exclude channels/supergroups the user has left or been kicked from in messages.getDialogs
        // (messages.getPeerDialogs passes an explicit PeerIdList and still needs them).
        if ((input.PeerIdList == null || input.PeerIdList.Count == 0) && activeChannelDict.Count > 0)
        {
            var dialogChannelIds = dialogReadModels
                .Where(d => d.ToPeerType == PeerType.Channel)
                .Select(d => d.ToPeerId)
                .Distinct()
                .ToList();
            if (dialogChannelIds.Count > 0)
            {
                var memberships = await queryProcessor.ProcessAsync(
                    new GetChannelMemberListByChannelIdListQuery(input.OwnerId, dialogChannelIds));
                if (memberships is { Count: > 0 })
                {
                    var leftOrKickedChannelIds = memberships
                        .Where(m => m.Left || m.Kicked)
                        .Select(m => m.ChannelId)
                        .ToHashSet();
                    if (leftOrKickedChannelIds.Count > 0)
                    {
                        dialogReadModels = dialogReadModels
                            .Where(d => d.ToPeerType != PeerType.Channel || !leftOrKickedChannelIds.Contains(d.ToPeerId))
                            .ToList();
                    }
                }
            }
        }

        // Apply invokeWithMessagesRange bounds when narrower than the full mailbox.
        var hasNarrowRange = input.RangeMinId > 1 || (input.RangeMaxId > 0 && input.RangeMaxId < int.MaxValue);
        if (hasNarrowRange && dialogReadModels.Count > 0)
        {
            var rangeResult = await queryProcessor.ProcessAsync(
                new GetDialogTopMessagesInRangeQuery(input.OwnerId, input.RangeMinId, input.RangeMaxId));
            if (rangeResult != null)
            {
                var includeChannels = input.RangeMaxId <= 0 ||
                                      input.RangeMaxId == int.MaxValue ||
                                      input.RangeMaxId >= rangeResult.MaxMailboxMessageId;
                var rangedDialogs = new List<IDialogReadModel>(dialogReadModels.Count);
                var extraTopMessageIds = new List<string>();
                foreach (var dialog in dialogReadModels)
                {
                    if (dialog.ToPeerType == PeerType.Channel)
                    {
                        if (includeChannels)
                        {
                            rangedDialogs.Add(dialog);
                        }

                        continue;
                    }

                    if (TryGetRangeTopMessage(rangeResult.TopMessageByPeer, input.OwnerId, dialog, out var rangedTopMsgId))
                    {
                        if (dialog.TopMessage != rangedTopMsgId)
                        {
                            dialog.TopMessage = rangedTopMsgId;
                            extraTopMessageIds.Add(MessageId.Create(dialog.OwnerId, rangedTopMsgId).Value);
                        }

                        rangedDialogs.Add(dialog);
                    }
                }

                dialogReadModels = rangedDialogs;
                if (extraTopMessageIds.Count > 0)
                {
                    var extraMessages = await queryProcessor.ProcessAsync(
                        new GetMessagesByIdListQuery(extraTopMessageIds));
                    if (extraMessages.Count > 0)
                    {
                        var merged = messageReadModels.ToDictionary(m => m.Id);
                        foreach (var extra in extraMessages)
                        {
                            merged[extra.Id] = extra;
                        }

                        messageReadModels = merged.Values.ToList();
                    }
                }
            }
        }

        // Apply explicit takeout chat-category flags when set on account.initTakeoutSession.
        if (input.FilterByTakeoutFlags && dialogReadModels.Count > 0)
        {
            dialogReadModels = dialogReadModels.Where(d => d.ToPeerType switch
            {
                PeerType.User or PeerType.Self => input.AllowUsers,
                PeerType.Chat => input.AllowChats,
                PeerType.Channel => activeChannelDict.TryGetValue(d.ToPeerId, out var ch) &&
                                    ((input.AllowMegagroups && ch.MegaGroup) ||
                                     (input.AllowChannels && ch.Broadcast) ||
                                     (!ch.MegaGroup && !ch.Broadcast && (input.AllowMegagroups || input.AllowChannels))),
                _ => false
            }).ToList();
        }

        foreach (var dialogReadModel in dialogReadModels)
        {
            if (dialogReadModel.ToPeerType == PeerType.Channel)
            {
                if (activeChannelDict.TryGetValue(dialogReadModel.ToPeerId, out var channelReadModel))
                {
                    dialogReadModel.TopMessage = channelReadModel.TopMessageId;
                }
            }
        }

        var messageByKey = new Dictionary<(long OwnerPeerId, int MessageId), IMessageReadModel>();
        foreach (var msg in messageReadModels)
        {
            messageByKey[(msg.OwnerPeerId, msg.MessageId)] = msg;
        }

        int GetTopMessageDate(IDialogReadModel dialog)
        {
            var ownerKey = dialog.ToPeerType == PeerType.Channel ? dialog.ToPeerId : dialog.OwnerId;
            if (messageByKey.TryGetValue((ownerKey, dialog.TopMessage), out var msg))
            {
                return msg.Date;
            }

            return dialog.CreationTime == default
                ? 0
                : (int)new DateTimeOffset(DateTime.SpecifyKind(dialog.CreationTime, DateTimeKind.Utc)).ToUnixTimeSeconds();
        }

        // Order deterministically: pinned dialogs first (unless excluded or in takeout flat list),
        // then newest top message date descending, then top message id descending.
        List<IDialogReadModel> orderedDialogs;
        if (input.Pinned == true)
        {
            orderedDialogs = dialogReadModels
                .OrderBy(p => p.PinnedOrder)
                .ThenByDescending(GetTopMessageDate)
                .ThenByDescending(p => p.TopMessage)
                .ThenByDescending(p => p.ToPeerId)
                .ToList();
        }
        else if (input.Pinned == false || input.IncludeAllFolders)
        {
            orderedDialogs = dialogReadModels
                .OrderByDescending(GetTopMessageDate)
                .ThenByDescending(p => p.TopMessage)
                .ThenByDescending(p => p.ToPeerId)
                .ToList();
        }
        else
        {
            orderedDialogs = dialogReadModels
                .OrderByDescending(p => p.Pinned)
                .ThenBy(p => p.Pinned ? p.PinnedOrder : int.MaxValue)
                .ThenByDescending(GetTopMessageDate)
                .ThenByDescending(p => p.TopMessage)
                .ThenByDescending(p => p.ToPeerId)
                .ToList();
        }

        var totalCount = orderedDialogs.Count;

        // Apply pagination cursor (offset_peer / offset_date / offset_id) and limit.
        IEnumerable<IDialogReadModel> pagedDialogs = orderedDialogs;
        var offsetPeer = input.OffsetPeer is { PeerType: not PeerType.Empty } ? input.OffsetPeer : null;
        var index = offsetPeer == null ? -1 : orderedDialogs.FindIndex(d => IsSamePeer(d, offsetPeer, input.OwnerId));
        var anchor = index >= 0 ? orderedDialogs[index] : null;
        if (anchor != null && (input.OffsetDate <= 0 || anchor.Pinned && !input.IncludeAllFolders ||
                               GetTopMessageDate(anchor) == input.OffsetDate &&
                               (input.OffsetId <= 0 || anchor.TopMessage == input.OffsetId)))
        {
            pagedDialogs = orderedDialogs.Skip(index + 1);
        }
        else if (input.OffsetDate > 0)
        {
            pagedDialogs = orderedDialogs.Where(d =>
            {
                if (d == anchor || d.Pinned && input.Pinned != true && !input.IncludeAllFolders)
                    return false;

                var date = GetTopMessageDate(d);
                if (date != input.OffsetDate) return date < input.OffsetDate;
                if (input.OffsetId <= 0) return false;
                return d.TopMessage < input.OffsetId ||
                       d.TopMessage == input.OffsetId && offsetPeer != null && d.ToPeerId < offsetPeer.PeerId;
            });
        }

        if (input.Limit > 0)
        {
            pagedDialogs = pagedDialogs.Take(input.Limit);
        }

        dialogReadModels = pagedDialogs.ToList();

        // Keep only the top messages belonging to the final page of dialogs.
        var pageMessageKeys = new HashSet<(long OwnerPeerId, int MessageId)>();
        foreach (var d in dialogReadModels)
        {
            var ownerKey = d.ToPeerType == PeerType.Channel ? d.ToPeerId : d.OwnerId;
            pageMessageKeys.Add((ownerKey, d.TopMessage));
        }

        messageReadModels = messageReadModels
            .Where(m => pageMessageKeys.Contains((m.OwnerPeerId, m.MessageId)))
            .ToList();

        HashSet<long> channelIds = [];
        HashSet<long> userIds = [];
        AddPeerIds(input, dialogReadModels, messageReadModels, userIds, channelIds);

        var userIdList = userIds.ToList();
        var userReadModels = await userAppService.GetListAsync(userIdList);
        var contactReadModels = await queryProcessor
            .ProcessAsync(new GetContactListQuery(input.OwnerId, userIdList));

        var privacyReadModels = await privacyAppService.GetPrivacyListAsync(userIdList);

        channelReadModels = channelIds.Count == 0
            ? []
            : await channelAppService.GetListAsync(channelIds);

        IReadOnlyCollection<IChannelMemberReadModel> channelMemberList = new List<IChannelMemberReadModel>();
        if (channelReadModels.Count > 0)
        {
            var channelIdList = channelReadModels.Select(p => p.ChannelId).ToList();
            channelMemberList = await queryProcessor
                .ProcessAsync(new GetChannelMemberListByChannelIdListQuery(input.OwnerId, channelIdList));
        }

        var pollIdList = messageReadModels.Where(p => p.PollId.HasValue).Select(p => p.PollId!.Value).ToList();
        IReadOnlyCollection<IPollReadModel>? pollReadModels = null;
        IReadOnlyCollection<IPollAnswerVoterReadModel>? chosenOptions = null;

        if (pollIdList.Count > 0)
        {
            pollReadModels =
                await queryProcessor.ProcessAsync(new GetPollsQuery(pollIdList));
            chosenOptions = await queryProcessor
                .ProcessAsync(new GetChosenVoteAnswersQuery(pollIdList, input.OwnerId));
        }

        // Add monoforums so clients can cache them
        var monoforumIds = channelReadModels
            .Where(c => c.LinkedMonoforumId.HasValue)
            .Select(c => c.LinkedMonoforumId!.Value)
            .Except(channelIds)
            .ToList();
        if (monoforumIds.Count > 0)
        {
            var monoforumReadModels = await channelAppService.GetListAsync(monoforumIds);
            channelReadModels = channelReadModels.Concat(monoforumReadModels).ToList();
        }

        var photoReadModels =
            await photoAppService.GetPhotosAsync(userReadModels, contactReadModels, channelReadModels);

        await SetDialogTtlPeriodAsync(dialogReadModels);

        Dictionary<long, int>? channelPtsByChannelId = null;
        if (channelReadModels.Count > 0)
        {
            var channelPtsList = await queryProcessor.ProcessAsync(
                new GetPtsByPeerIdListQuery(channelReadModels.Select(p => p.ChannelId).Distinct().ToList()));
            if (channelPtsList is { Count: > 0 })
            {
                channelPtsByChannelId = channelPtsList
                    .GroupBy(p => p.PeerId)
                    .ToDictionary(g => g.Key, g => g.Max(p => p.Pts));
            }
        }

        return new GetDialogOutput(input.OwnerId,
            dialogReadModels,
            messageReadModels,
            userReadModels,
            photoReadModels,
            [],
            channelReadModels,
            contactReadModels,
            privacyReadModels,
            channelMemberList,
            pollReadModels,
            chosenOptions,
            [],
            input.Limit
        )
        {
            ChannelPtsByChannelId = channelPtsByChannelId,
            TotalCount = totalCount
        };
    }

    public async Task ReorderPinnedDialogsAsync(ReorderPinnedDialogsInput input)
    {
        var order = 0;
        foreach (var peer in input.OrderedPeerList)
        {
            var command = new SetPinnedOrderCommand(DialogId.Create(input.SelfUserId, peer), order);
            await commandBus.PublishAsync(command, CancellationToken.None);
            order++;
        }
    }

    private static bool TryGetRangeTopMessage(
        IReadOnlyDictionary<(PeerType PeerType, long PeerId), int> topByPeer,
        long ownerId,
        IDialogReadModel dialog,
        out int topMessageId)
    {
        if (topByPeer.TryGetValue((dialog.ToPeerType, dialog.ToPeerId), out topMessageId))
        {
            return true;
        }

        if (dialog.ToPeerId == ownerId && dialog.ToPeerType is PeerType.User or PeerType.Self)
        {
            var altType = dialog.ToPeerType == PeerType.Self ? PeerType.User : PeerType.Self;
            if (topByPeer.TryGetValue((altType, dialog.ToPeerId), out topMessageId))
            {
                return true;
            }
        }

        topMessageId = 0;
        return false;
    }

    private static bool IsSamePeer(IDialogReadModel dialog, Peer peer, long ownerId)
    {
        if (dialog.ToPeerId != peer.PeerId)
        {
            return false;
        }

        if (dialog.ToPeerType == peer.PeerType)
        {
            return true;
        }

        return dialog.ToPeerId == ownerId &&
               dialog.ToPeerType is PeerType.User or PeerType.Self &&
               peer.PeerType is PeerType.User or PeerType.Self;
    }

    private void AddPeerIds(
        GetDialogInput input,
        IReadOnlyCollection<IDialogReadModel> dialogReadModels,
        IReadOnlyCollection<IMessageReadModel> messageReadModels,
        HashSet<long> userIds,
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
                    userIds.Add(peer.PeerId);
                    break;
            }
        }

        if (dialogReadModels.Count > 0 || messageReadModels.Count > 0)
        {
            userIds.Add(input.OwnerId);
        }

        if (input.PeerIdList?.Count > 0)
        {
            foreach (var peerId in input.PeerIdList)
            {
                if (peerHelper.IsChannelPeer(peerId))
                {
                    channelIds.Add(peerId);
                }
            }
        }

        foreach (var dialogReadModel in dialogReadModels)
        {
            switch (dialogReadModel.ToPeerType)
            {
                case PeerType.Channel:
                    channelIds.Add(dialogReadModel.ToPeerId);
                    break;
                case PeerType.User:
                    userIds.Add(dialogReadModel.ToPeerId);
                    break;
            }
        }

        foreach (var messageReadModel in messageReadModels)
        {
            AddPeerIdIfNeeded(messageReadModel.SendAs);
            AddPeerIdIfNeeded(messageReadModel.FwdHeader?.SavedFromPeer);

            var fwd = messageReadModel.FwdHeader;
            AddPeerIdIfNeeded(fwd?.FromId);
            AddPeerIdIfNeeded(fwd?.SavedFromId);
            AddPeerIdIfNeeded(fwd?.SavedFromPeer);
            AddPeerIdIfNeeded(messageReadModel.SendAs);

            switch (messageReadModel.ToPeerType)
            {
                case PeerType.Channel:
                    channelIds.Add(messageReadModel.ToPeerId);
                    channelIds.Add(messageReadModel.SenderPeerId);
                    break;

                case PeerType.User:
                    userIds.Add(messageReadModel.ToPeerId);
                    userIds.Add(messageReadModel.SenderUserId);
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
            }
        }
    }

    private async Task<IReadOnlyCollection<IDialogReadModel>> GetDialogListAsync(GetDialogInput input)
    {
        var offset = offsetHelper.GetOffsetInfo(input);
        var query = new GetDialogsQuery(
            input.OwnerId,
            input.Pinned,
            OffsetDate: null,
            offset,
            Limit: 0,
            input.PeerIdList,
            input.FolderId,
            input.IncludeAllFolders);

        return await queryProcessor.ProcessAsync(query);
    }

    private async Task<(IReadOnlyCollection<IMessageReadModel>, IReadOnlyCollection<IChannelReadModel>)>
        GetTopMessagesAndChannelsAsync(GetDialogInput input, IReadOnlyCollection<IDialogReadModel> dialogReadModels)
    {
        var channelIdList = dialogReadModels.Where(p => p.ToPeerType == PeerType.Channel).Select(p => p.ToPeerId)
            .ToList();
        if (input.PeerIdList?.Count > 0)
        {
            foreach (var peerId in input.PeerIdList)
            {
                if (peerHelper.IsChannelPeer(peerId))
                {
                    channelIdList.Add(peerId);
                }
            }
        }

        var channelList = channelIdList.Count == 0
            ? new List<IChannelReadModel>()
            : await channelAppService.GetListAsync(channelIdList);

        var topMessageIdList = dialogReadModels.Where(p => p.ToPeerType != PeerType.Channel)
            .Select(p => MessageId.Create(p.OwnerId, p.TopMessage).Value).ToList();
        topMessageIdList.AddRange(channelList.Select(p => MessageId.Create(p.ChannelId, p.TopMessageId).Value));
        var minIdList = dialogReadModels.Where(p => p.ChannelHistoryMinId > 0)
            .Select(p => MessageId.Create(input.OwnerId, p.ChannelHistoryMinId).Value).ToList();
        topMessageIdList.RemoveAll(minIdList.Contains);

        var messageReadModels = topMessageIdList.Count == 0
            ? []
            : await queryProcessor.ProcessAsync(new GetMessagesByIdListQuery(topMessageIdList));

        return (messageReadModels, channelList);
    }

    private Task SetDialogTtlPeriodAsync(IReadOnlyCollection<IDialogReadModel> dialogs)
    {
        return Task.CompletedTask;
    }
}
