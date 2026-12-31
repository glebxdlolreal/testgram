namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;
/// <summary>
/// Search for messages and peers globally
/// Possible errors
/// Code Type Description
/// 400 FOLDER_ID_INVALID Invalid folder ID.
/// 400 INPUT_FILTER_INVALID The specified filter is invalid.
/// 400 SEARCH_QUERY_EMPTY The search query is empty.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.searchGlobal"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class SearchGlobalHandler(
    IMessageAppService messageAppService,
    ITokenizer tokenizer,
    IQueryProcessor queryProcessor,
    IGetHistoryConverterService getHistoryConverterService,
    Services.Communities.CommunityService communities,
    IPeerHelper peerHelper) : RpcResultObjectHandler<RequestSearchGlobal, IMessages>
{
    private const int MinTextSearchLength = 2;
    private const int MaxSearchLimit = 100;

    protected override async Task<IMessages> HandleCoreAsync(IRequestInput input, RequestSearchGlobal obj)
    {
        if (obj.FolderId.HasValue && obj.FolderId is not (0 or MyTelegramConsts.ArchiveFolderId))
        {
            RpcErrors.RpcErrors400.FolderIdInvalid.ThrowRpcError();
        }

        var userId = input.UserId;
        var search = MessageSearch.Parse(obj.Q, hasChat: false);
        var q = search.Text;
        var messageTypes = MessageFilterHelper.GetMessageTypes(obj.Filter);
        var myMentionsOnly = MessageFilterHelper.IsMyMentionsFilter(obj.Filter);
        var messageActionType = MessageFilterHelper.GetMessageActionType(obj.Filter);
        var urlOnly = MessageFilterHelper.IsUrlFilter(obj.Filter);
        var roundVideoOnly = MessageFilterHelper.IsRoundVideoOnlyFilter(obj.Filter);
        var roundVoiceOnly = MessageFilterHelper.IsRoundVoiceFilter(obj.Filter);
        var phoneCallMissedOnly = MessageFilterHelper.IsPhoneCallMissedOnlyFilter(obj.Filter);
        var hasFilter = messageTypes.Count > 0 ||
                        myMentionsOnly ||
                        messageActionType.HasValue ||
                        urlOnly ||
                        MessageFilterHelper.IsPinnedFilter(obj.Filter);

        // The media/links/files/music/voice tabs of global search are pre-populated with an empty
        // query plus a filter, so an empty query is only an error when no filter narrows the search.
        // See https://corefork.telegram.org/api/search#global-search
        if (search.Mode == MessageSearchMode.Text && q.Length == 0 && !hasFilter)
        {
            RpcErrors.RpcErrors400.SearchQueryEmpty.ThrowRpcError();
        }

        if (search.Mode == MessageSearchMode.Text && q.Length is > 0 and < MinTextSearchLength)
        {
            if (!hasFilter)
            {
                RpcErrors.RpcErrors400.QueryTooShort.ThrowRpcError();
            }

            // Too short to tokenize, but the filter alone still yields a meaningful result set.
            q = string.Empty;
        }

        var channelIds = obj.Community == null
            ? await queryProcessor.ProcessAsync(new GetAllJoinedChannelIdListQuery(input.UserId, ActiveOnly: true))
            : await communities.SearchChannelsAsync(input, obj.Community);
        if (channelIds.Count > 0 && (obj.BroadcastsOnly || obj.GroupsOnly))
        {
            var channels = await queryProcessor.ProcessAsync(new GetChannelByChannelIdListQuery(channelIds.ToList()));
            channelIds = channels.Where(c => (!obj.BroadcastsOnly || c.Broadcast) && (!obj.GroupsOnly || !c.Broadcast))
                .Select(c => c.ChannelId).ToList();
        }

        var tokens = search.Mode == MessageSearchMode.Text ? tokenizer.BuildSearchTokens(q) : null;
        var getMessageOutput = await messageAppService.SearchGlobalAsync(new SearchGlobalInput
        {
            CommunityOnly = obj.Community != null,
            OwnerPeerId = userId,
            SelfUserId = userId,
            Limit = NormalizeLimit(obj.Limit),
            SearchMode = search.Mode,
            Q = q,
            FolderId = obj.FolderId,
            OffsetId = obj.OffsetId,
            OffsetPeer = peerHelper.GetPeer(obj.OffsetPeer, userId),
            MessageType = MessageFilterHelper.IsPinnedFilter(obj.Filter) ? MessageType.Pinned : MessageType.Unknown,
            JoinedChannelList = channelIds.ToList(),
            BroadcastsOnly = obj.BroadcastsOnly,
            GroupsOnly = obj.GroupsOnly,
            UsersOnly = obj.UsersOnly,
            Tokens = tokens,
            MessageTypes = urlOnly ? [] : messageTypes,
            MessageActionType = messageActionType,
            UrlOnly = urlOnly,
            RoundVideoOnly = roundVideoOnly,
            RoundVoiceOnly = roundVoiceOnly,
            PhoneCallMissedOnly = phoneCallMissedOnly,
            MyMentionsOnly = myMentionsOnly,
            MinDate = obj.MinDate,
            MaxDate = obj.MaxDate,
            OffsetRate = obj.OffsetRate
        });
        return await getHistoryConverterService.ToMessagesResponseAsync(input, getMessageOutput);
    }

    private static int NormalizeLimit(int limit)
    {
        return limit <= 0 ? 20 : Math.Min(limit, MaxSearchLimit);
    }
}
