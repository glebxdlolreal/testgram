using MyTelegram.Schema.Updates;

namespace MyTelegram.Messenger.Converters.ConverterServices;

public class DifferenceConverterService(
    IObjectMapper objectMapper,
    IChatConverterService chatConverterService,
    IUserConverterService userConverterService,
    IMessageConverterService messageConverterService,
    IUpdatesResponseService updatesResponseService,
    IMinConstructorReducer minConstructorReducer,
    ILayeredService<IMessageConverter> messageLayeredService,
    ILayeredService<IEncryptedMessageConverter> encryptedMessageLayeredService) : IDifferenceConverterService, ITransientDependency
{
    public IChannelDifference ToChannelDifference(
        IRequestWithAccessHashKeyId request,
        GetMessageOutput output, bool isChannelMember, IList<IUpdate> updatesList,
        int updatesMaxPts = 0,
        bool resetLeftToFalse = false,
        int timeoutSeconds = 30,
        bool isFinal = true)
    {
        var timeout = timeoutSeconds;
        if (output.MessageList.Count == 0 && updatesList.Count == 0)
        {
            return new TChannelDifferenceEmpty { Final = true, Pts = output.Pts, Timeout = timeout };
        }

        var maxPts = updatesMaxPts;
        if (output.MessageList.Count > 0)
        {
            var boxMaxPts = output.MessageList.Max(p => p.Pts);
            maxPts = Math.Max(updatesMaxPts, boxMaxPts);
        }

        var messageList = messageConverterService.ToMessageList(output.SelfUserId, output.MessageList, output.PollList, output.ChosenPollOptions, output.UserReactionList);

        // Filter out null messages and TMessageService with null Action
        messageList = messageList.Where(m => m != null && !(m is TMessageService ms && ms.Action == null)).ToList();

        var channelList = chatConverterService.ToChannelList(request, output.ChannelList, output.PhotoList,
            output.ChannelMemberList, output.JoinedChannelIdList);
        var userList = userConverterService.ToUserList(request, output.UserList, output.PhotoList,
            output.ContactList, output.PrivacyList);

        // Senders and forwarded-from channels the caller has no relationship with go out as min, to be
        // addressed through an input*FromMessage citation. See https://corefork.telegram.org/api/min
        minConstructorReducer.Reduce(request, output.MessageList, userList, channelList);

        // In channelDifference clients apply updateMessageID from other_updates before
        // inserting new_messages. TDLib discards updateNewChannelMessage in other_updates.
        var otherUpdates = new List<IUpdate>();
        var confirmedMessages = new List<IMessage>();
        foreach (var update in updatesList)
        {
            if (update is TUpdateNewChannelMessage { Message: { } message })
            {
                confirmedMessages.Add(message);
                continue;
            }

            var layered = updatesResponseService.ToLayeredData(output.SelfUserId, request.AccessHashKeyId, update, Layers.LayerLatest);
            if (layered != null)
                otherUpdates.Add(layered);
        }

        if (confirmedMessages.Count > 0)
        {
            // A mixed page must contain each server ID once, in ascending order.
            messageList = confirmedMessages.Concat(messageList).DistinctBy(m => m.Id).OrderBy(m => m.Id).ToList();
        }

        return new TChannelDifference
        {
            Final = isFinal && output.Pts <= maxPts,
            Pts = maxPts,
            Users = new TVector<IUser>(userList ?? []),
            OtherUpdates = new TVector<IUpdate>(otherUpdates),
            Timeout = timeout,
            Chats = new TVector<IChat>(channelList ?? []),
            NewMessages = new TVector<IMessage>(messageList ?? [])
        };
    }

    public IDifference ToDifference(
        IRequestWithAccessHashKeyId request,
        GetMessageOutput output, IPtsReadModel? pts, int cachedPts, int limit, IList<IUpdate> updateList,
        IList<IChat> chatListFromUpdates, IReadOnlyCollection<IEncryptedMessageReadModel>? encryptedMessageReadModels,
        int secretChatQts = 0, bool encryptedMessagesTruncated = false, bool updatesTruncated = false,
        int clientPts = -1, int clientQts = -1)
    {
        var messageList = messageConverterService.ToMessageList(output.SelfUserId, output.MessageList, output.PollList,
            output.ChosenPollOptions, output.UserReactionList);

        var newEncryptedMessageList = ToEncryptedMessageList(encryptedMessageReadModels);

        // Filter out null messages and TMessageService with null Action
        messageList = messageList.Where(m => m != null && !(m is TMessageService ms && ms.Action == null)).ToList();
        var userList = userConverterService.ToUserList(request, output.UserList, output.PhotoList,
            output.ContactList, output.PrivacyList);
        var channelList = chatConverterService.ToChannelList(request, output.ChannelList, output.PhotoList,
            output.ChannelMemberList, output.JoinedChannelIdList);

        // As in ToChannelDifference: a peer the caller only sees through somebody else's message is
        // reduced to min. See https://corefork.telegram.org/api/min
        minConstructorReducer.Reduce(request, output.MessageList, userList, channelList);

        var qts = secretChatQts;
        var unreadCount = pts?.UnreadCount ?? 0;
        if (unreadCount < 0)
        {
            unreadCount = 0;
        }

        var filteredUpdates = updateList
            .Select(p => updatesResponseService.ToLayeredData(output.SelfUserId, request.AccessHashKeyId, p, Layers.LayerLatest))
            .Where(u => u != null && !IsInvalidUpdate(u))
            .ToList();

        // Inbox entries can be journaled as complete updates or as message IDs. Clients
        // apply updateMessageID first, then insert new_messages from both representations.
        var embedded = filteredUpdates.OfType<TUpdateNewMessage>().Select(update => update.Message).ToList();
        if (embedded.Count > 0)
        {
            messageList = messageList.Concat(embedded).DistinctBy(message => message.Id).OrderBy(message => message.Id).ToList();
            filteredUpdates.RemoveAll(update => update is TUpdateNewMessage);
        }

        var now = DateTime.UtcNow.ToTimestamp();

        // The slice form tells the client "there is more, ask again". Encrypted messages can be cut off
        // by the same limit independently of the other updates, so they must be able to force it too —
        // and once a second non-encrypted stream (the device-scoped secret-chat handshake replay) is
        // unioned, updateList.Count == limit is unreliable as a truncation signal (overshoot), so the
        // caller passes an explicit flag for it.
        if (encryptedMessagesTruncated || updatesTruncated)
        {
            var sliceState = BuildState(pts, cachedPts, qts, unreadCount, now, secretChatQts,
                clampQtsToSecretChat: encryptedMessagesTruncated);

            return new TDifferenceSlice
            {
                Chats = new TVector<IChat>(channelList ?? []),
                NewEncryptedMessages = new TVector<IEncryptedMessage>(newEncryptedMessageList),
                NewMessages = new TVector<IMessage>(messageList ?? []),
                OtherUpdates = new TVector<IUpdate>(filteredUpdates!),
                Users = new TVector<IUser>(userList ?? []),
                IntermediateState = sliceState
            };
        }

        var finalState = BuildState(pts, cachedPts, qts, unreadCount, now, secretChatQts,
            clampQtsToSecretChat: false);

        // Return updates.differenceEmpty when there is nothing to deliver AND the client's pts/qts
        // are already caught up (updates.differenceEmpty carries only date/seq and cannot advance pts/qts).
        if (messageList.Count == 0 &&
            filteredUpdates.Count == 0 &&
            newEncryptedMessageList.Count == 0 &&
            clientPts >= 0 &&
            clientQts >= 0 &&
            clientPts >= finalState.Pts &&
            clientQts >= finalState.Qts)
        {
            return new TDifferenceEmpty
            {
                Date = finalState.Date,
                Seq = finalState.Seq
            };
        }

        return new TDifference
        {
            Chats = new TVector<IChat>(channelList ?? []),
            NewEncryptedMessages = new TVector<IEncryptedMessage>(newEncryptedMessageList),
            NewMessages = new TVector<IMessage>(messageList ?? []),
            OtherUpdates = new TVector<IUpdate>(filteredUpdates!),
            Users = new TVector<IUser>(userList ?? []),
            State = finalState
        };
    }

    private TState BuildState(
        IPtsReadModel? pts,
        int cachedPts,
        int qts,
        int unreadCount,
        int now,
        int secretChatQts,
        bool clampQtsToSecretChat)
    {
        var state = pts == null
            ? new TState
            {
                Date = now,
                Qts = qts,
                Pts = MyTelegramConsts.PtsInitId,
                UnreadCount = unreadCount,
                Seq = 1
            }
            : objectMapper.Map<IPtsReadModel, TState>(pts) ?? new TState
            {
                Date = now,
                Qts = qts,
                Pts = Math.Max(pts.Pts, MyTelegramConsts.PtsInitId),
                UnreadCount = unreadCount,
                Seq = Math.Max(pts.Seq, 1)
            };

        if (cachedPts > (pts?.Pts ?? 0) && cachedPts > state.Pts)
        {
            state.Pts = cachedPts;
        }

        if (state.Pts < MyTelegramConsts.PtsInitId)
        {
            state.Pts = MyTelegramConsts.PtsInitId;
        }

        if (state.Seq < 1)
        {
            state.Seq = 1;
        }

        if (state.Date < now)
        {
            state.Date = now;
        }

        if (state.UnreadCount < 0)
        {
            state.UnreadCount = 0;
        }

        state.Qts = secretChatQts;

        return state;
    }

    private IReadOnlyList<IEncryptedMessage> ToEncryptedMessageList(
        IReadOnlyCollection<IEncryptedMessageReadModel>? encryptedMessageReadModels)
    {
        if (encryptedMessageReadModels == null || encryptedMessageReadModels.Count == 0)
        {
            return [];
        }

        var messageConverter = encryptedMessageLayeredService.GetConverter(Layers.LayerLatest);

        return encryptedMessageReadModels.Select(m =>
        {
            if (m.MessageType == SendMessageType.MessageService)
            {
                return messageConverter.ToEncryptedMessageService(m);
            }

            // A single unreadable file descriptor must not abort the caller's whole sync: fall back to
            // encryptedFileEmpty (the message body itself is still relayed verbatim).
            IEncryptedFile? file = null;
            if (m.File is { Length: > 0 })
            {
                try
                {
                    file = ((ReadOnlyMemory<byte>)m.File).ToTObject<IEncryptedFile>();
                }
                catch (Exception)
                {
                    file = null;
                }
            }

            return messageConverter.ToEncryptedMessage(m, file);
        }).ToList();
    }

    private static bool IsInvalidUpdate(IUpdate update)
    {
        return update switch
        {
            TUpdateNewChannelMessage { Message: TMessageService ms } when ms.Action == null => true,
            TUpdateNewMessage { Message: TMessageService ms } when ms.Action == null => true,
            TUpdateEditChannelMessage { Message: TMessageService ms } when ms.Action == null => true,
            TUpdateEditMessage { Message: TMessageService ms } when ms.Action == null => true,
            TUpdateNewChannelMessage { Message: null } => true,
            TUpdateNewMessage { Message: null } => true,
            _ => false
        };
    }
}