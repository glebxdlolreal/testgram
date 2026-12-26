namespace MyTelegram.Domain.Aggregates.Temp;

public class TempState : AggregateState<TempAggregate, TempId, TempState>,
    IApply<DeleteMessagesStartedEvent>,
    IApply<DeleteHistoryStartedEvent>,
    IApply<DeleteChannelMessagesStartedEvent>,
    IApply<DeleteParticipantHistoryStartedEvent>,
    IApply<SetChannelDiscussionGroupStartedEvent>,
    IApply<DeleteReplyMessagesStartedEvent>,
    IApply<ForwardMessagesStartedEvent>,
    IApply<PinForwardedChannelMessageStartedEvent>,
    IApply<UnpinAllMessagesStartedEvent>,
    IApply<UpdateMessagePinnedStartedEvent>,
    IApply<EditPeerFoldersStartedEvent>,
    IApply<SendMessageStartedEvent>,
    IApply<DraftDeletedEvent>,
    IApply<JoinChannelStartedEvent>,
    IApply<InviteToChannelStartedEvent>
{
    public void Apply(DeleteMessagesStartedEvent aggregateEvent)
    {

    }

    public void Apply(DeleteHistoryStartedEvent aggregateEvent)
    {

    }

    public void Apply(DeleteChannelMessagesStartedEvent aggregateEvent)
    {

    }

    public void Apply(DeleteParticipantHistoryStartedEvent aggregateEvent)
    {

    }

    public void Apply(SetChannelDiscussionGroupStartedEvent aggregateEvent)
    {

    }

    public void Apply(DeleteReplyMessagesStartedEvent aggregateEvent)
    {

    }

    public void Apply(ForwardMessagesStartedEvent aggregateEvent)
    {

    }

    public void Apply(PinForwardedChannelMessageStartedEvent aggregateEvent)
    {

    }

    public void Apply(UnpinAllMessagesStartedEvent aggregateEvent)
    {

    }

    public void Apply(UpdateMessagePinnedStartedEvent aggregateEvent)
    {

    }
    public void Apply(EditPeerFoldersStartedEvent aggregateEvent)
    {

    }

    public void Apply(SendMessageStartedEvent aggregateEvent)
    {

    }

    public void Apply(DraftDeletedEvent aggregateEvent)
    {

    }

    public void Apply(JoinChannelStartedEvent aggregateEvent)
    {

    }

    public void Apply(InviteToChannelStartedEvent aggregateEvent)
    {

    }
}

/// <summary>
/// Add this temp aggregate only for triggering a domain event to start new saga
/// All domain events will not be saved
/// </summary>
[EnableAutoGeneration]
public class TempAggregate : AggregateRoot<TempAggregate, TempId>, ISkipAggregateEvents
{
    private readonly TempState _state = new();
    /// <summary>
    /// Add this temp aggregate only for triggering a domain event to start new saga
    /// All domain events will not be saved
    /// </summary>
    /// <param name="id"></param>
    public TempAggregate(TempId id) : base(id)
    {
        Register(_state);
    }

    public void StartInviteToChannel(RequestInfo requestInfo,
        long channelId,
        bool isBroadcast,
        bool hasLink,
        long inviterId,
        int channelHistoryMinId,
        int maxMessageId,
        List<long> memberUserIds,
        List<long> botUserIds,
        ChatJoinType chatJoinType,
        List<long> missingInviteeUserIds
    )
    {
        Emit(new InviteToChannelStartedEvent(requestInfo, channelId, isBroadcast, hasLink, inviterId, channelHistoryMinId, maxMessageId, memberUserIds, botUserIds, chatJoinType, missingInviteeUserIds));
    }

    public void StartJoinChannel(RequestInfo requestInfo, long channelId, bool broadcast, int topMessageId, int channelHistoryMinId)
    {
        Emit(new JoinChannelStartedEvent(requestInfo, channelId, broadcast, topMessageId, channelHistoryMinId));
    }

    public void DeleteDraft(long ownerPeerId, Peer toPeer)
    {
        Emit(new DraftDeletedEvent(ownerPeerId, toPeer));
    }
    public void StartSendMessage(RequestInfo requestInfo, List<SendMessageItem> sendMessageItems,
        bool isSendQuickReplyMessages = false,
        bool isSendGroupedMessages = false,
        bool clearDraft = false)
    {
        Emit(new SendMessageStartedEvent(requestInfo, sendMessageItems, isSendQuickReplyMessages, isSendGroupedMessages,
            clearDraft));
    }

    public void StartEditPeerFolders(RequestInfo requestInfo, IEnumerable<MyTelegram.Schema.IInputFolderPeer> folderPeers)
    {
        Emit(new EditPeerFoldersStartedEvent(requestInfo, folderPeers));
    }

    public void StartUpdatePinnedMessages(RequestInfo requestInfo, IReadOnlyCollection<SimpleMessageItem> messageItems,
        Peer toPeer, bool pinned, bool pmOneSide, bool silent)
    {
        Emit(new UpdateMessagePinnedStartedEvent(requestInfo, messageItems, toPeer, pinned, pmOneSide, silent));
    }

    public void StartUnpinAllMessages(RequestInfo requestInfo, IReadOnlyCollection<SimpleMessageItem> messageItems, Peer toPeer, bool lastBatch)
    {
        Emit(new UnpinAllMessagesStartedEvent(requestInfo, messageItems, toPeer, lastBatch));
    }

    public void StartForwardMessages(RequestInfo requestInfo, bool silent, bool background, bool withMyScore, bool dropAuthor,
        bool dropMediaCaptions, bool noForwards, Peer fromPeer, Peer toPeer,
        List<int> messageIds, List<long> randomIds, int? scheduleDate, Peer? sendAs, bool forwardFromLinkedChannel, bool post,
        Dictionary<long, string>? fromNames, int? videoTimestamp = null, int? topMsgId = null, long? effect = null,
        long? paidMessageStars = null, Dictionary<long, long>? groupIds = null)
    {
        int? ttlPeriod = null;
        Emit(new ForwardMessagesStartedEvent(requestInfo, silent, background, withMyScore, dropAuthor, dropMediaCaptions,
            noForwards, fromPeer, toPeer, messageIds, randomIds, scheduleDate, sendAs, forwardFromLinkedChannel, post, ttlPeriod, fromNames,
            videoTimestamp, topMsgId, effect, paidMessageStars, groupIds));
    }

    public void StartDeleteReplyMessages(RequestInfo requestInfo, long channelId, List<int> messageIds, int newTopMessageId)
    {
        Emit(new DeleteReplyMessagesStartedEvent(requestInfo, channelId, messageIds, newTopMessageId));
    }

    public void StartSetChannelDiscussionGroup(RequestInfo requestInfo, long broadcastChannelId, long? discussionGroupChannelId)
    {
        Emit(new SetChannelDiscussionGroupStartedEvent(requestInfo, broadcastChannelId, discussionGroupChannelId));
    }

    public void StartPinForwardedChannelMessage(RequestInfo requestInfo, long channelId, int messageId)
    {
        Emit(new PinForwardedChannelMessageStartedEvent(requestInfo, channelId, messageId));
    }

    public void StartDeleteMessages(RequestInfo requestInfo, IReadOnlyCollection<MessageItemToBeDeleted> messageItems, bool revoke, bool deleteGroupMessagesForEveryone, int? newTopMessageId, int? newTopMessageIdForOtherParticipant, bool isSavedMessages = false, bool hasSavedReactionTags = false)
    {
        Emit(new DeleteMessagesStartedEvent(requestInfo, messageItems, revoke, deleteGroupMessagesForEveryone, newTopMessageId, newTopMessageIdForOtherParticipant, isSavedMessages, hasSavedReactionTags));
    }

    public void StartDeleteHistory(RequestInfo requestInfo, IReadOnlyCollection<MessageItemToBeDeleted> messageItems, bool revoke, bool deleteGroupMessagesForEveryone, bool isDeletePhoneCallHistory, int? newTopMessageId = null, bool isLastBatch = false, bool isSavedMessages = false, bool hasSavedReactionTags = false, int? newTopMessageIdForOtherParticipant = null, bool removeEmptyDialog = false)
    {
        Emit(new DeleteHistoryStartedEvent(requestInfo, messageItems, revoke, deleteGroupMessagesForEveryone, isDeletePhoneCallHistory, newTopMessageId, isLastBatch, isSavedMessages, hasSavedReactionTags, newTopMessageIdForOtherParticipant, removeEmptyDialog));
    }

    public void StartDeleteChannelMessages(RequestInfo requestInfo,
        long channelId,
        List<int> messageIds,
        int newTopMessageId,
        int? newTopMessageIdForDiscussionGroup,
        long? discussionGroupChannelId,
        IReadOnlyCollection<int>? repliesMessageIds,
        IReadOnlyList<MyTelegram.Schema.IMessage>? messagesToLog,
        int? expectedAggregateVersion = null)
    {
        Emit(new DeleteChannelMessagesStartedEvent(requestInfo, channelId, messageIds, newTopMessageId, newTopMessageIdForDiscussionGroup, discussionGroupChannelId, repliesMessageIds, messagesToLog, expectedAggregateVersion));
    }

    public void StartDeleteParticipantHistory(RequestInfo requestInfo, long channelId, List<int> messageIds, int newTopMessageId, bool isLastBatch = false, bool isDeleteHistoryForEveryone = false)
    {
        Emit(new DeleteParticipantHistoryStartedEvent(requestInfo, channelId, messageIds, newTopMessageId, isLastBatch, isDeleteHistoryForEveryone));
    }
}