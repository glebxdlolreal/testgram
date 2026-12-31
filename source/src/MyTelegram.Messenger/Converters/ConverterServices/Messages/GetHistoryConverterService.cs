namespace MyTelegram.Messenger.Converters.ConverterServices.Messages;

internal sealed class GetHistoryConverterService(IUserConverterService userConverterService, IChatConverterService chatConverterService,
    IMessageConverterService messageConverterService,
    IMinConstructorReducer minConstructorReducer
    ) : IGetHistoryConverterService, ITransientDependency
{
    public async Task<IMessages> ToMessagesResponseAsync(IRequestWithAccessHashKeyId request, GetMessageOutput output)
    {
        var result = ToMessages(request, output);
        var chats = result switch
        {
            MyTelegram.Schema.Messages.TMessages messages => messages.Chats,
            MyTelegram.Schema.Messages.TMessagesSlice slice => slice.Chats,
            TChannelMessages channelMessages => channelMessages.Chats,
            _ => new TVector<IChat>()
        };
        await chatConverterService.ApplyChannelDecorationsAsync(request, chats);
        return result;
    }

    public IMessages ToMessages(IRequestWithAccessHashKeyId request, GetMessageOutput output)
    {
        var messages = messageConverterService.ToMessageList(output.SelfUserId,
            output.MessageList,
            output.PollList,
            output.ChosenPollOptions,
            output.UserReactionList);

        var users = userConverterService.ToUserList(request,
            output.UserList,
            output.PhotoList,
            output.ContactList,
            output.PrivacyList);

        var channels = chatConverterService.ToChannelList(request,
            output.ChannelList,
            output.PhotoList,
            output.ChannelMemberList,
            output.JoinedChannelIdList);

        // Peers the caller only sees because somebody else's message named them go out as min, so they
        // carry no relationship the caller does not have and get addressed through an
        // input*FromMessage citation later. See https://corefork.telegram.org/api/min
        minConstructorReducer.Reduce(request, output.MessageList, users, channels);

        var hasMessages = messages.Count > 0;
        var paged = output.IsSearchGlobal || output.OffsetInfo != null;
        var minimumCount = paged && output.HasMoreData && !output.TotalCount.HasValue ? messages.Count + 1 : messages.Count;
        var totalCount = Math.Max(output.TotalCount ?? 0, minimumCount);

        if (hasMessages && output.MessageList.All(p => p.ToPeerType == PeerType.Channel) && !output.IsSearchGlobal)
        {
            var targetChannelId = output.MessageList.First().ToPeerId;
            var channelReadModelPts = output.ChannelList.FirstOrDefault(p => p.ChannelId == targetChannelId)?.Pts ?? 0;
            var channelPts = Math.Max(channelReadModelPts, output.Pts);

            return new TChannelMessages
            {
                Chats = [.. channels],
                Messages = [.. messages],
                Users = [.. users],
                Pts = channelPts,
                Count = totalCount,
                OffsetIdOffset = output.OffsetIdOffset,
                Topics = [],
                Inexact = paged && !output.TotalCount.HasValue
            };
        }

        var isSlice = output.TotalCount.HasValue
            ? output.TotalCount.Value > messages.Count
            : paged ? output.HasMoreData : output.Limit > 0 && messages.Count == output.Limit;
        if (isSlice)
        {
            int? nextRate = null;
            if (output.IsSearchGlobal && output.HasMoreData && hasMessages)
            {
                // The client passes it back as offset_rate together with the peer and id of the last message
                // See https://corefork.telegram.org/method/messages.searchGlobal
                nextRate = output.MessageList.Min(p => p.Date);
            }

            return new TMessagesSlice
            {
                Chats = [.. channels],
                Count = totalCount,
                Inexact = !output.TotalCount.HasValue,
                NextRate = nextRate,
                Messages = [.. messages],
                Users = [.. users],
                OffsetIdOffset = output.OffsetIdOffset,
                Topics = []
            };
        }

        return new TMessages
        {
            Chats = [.. channels],
            Messages = [.. messages],
            Users = [.. users],
            Topics = []
        };
    }
}
