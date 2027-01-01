using MyTelegram.Domain.Shared;

namespace MyTelegram.Domain.Sagas;

public class MessageReplyCreatedSagaEvent(long postChannelId, int postMessageId, long channelId, int messageId)
    : AggregateEvent<ForwardMessageSaga, ForwardMessageSagaId>
{
    public long PostChannelId { get; } = postChannelId;
    public int PostMessageId { get; } = postMessageId;
    public long ChannelId { get; } = channelId;
    public int MessageId { get; } = messageId;
}

public class ForwardMessageSaga : MyInMemoryAggregateSaga<ForwardMessageSaga, ForwardMessageSagaId, ForwardMessageSagaLocator>,
        ISagaIsStartedBy<TempAggregate, TempId, ForwardMessagesStartedEvent>,
        ISagaHandles<MessageAggregate, MessageId, MessageForwardedEvent>
{
    private readonly IIdGenerator _idGenerator;
    private readonly IMessageEncryptionHelper _encryptionHelper;
    private readonly IForwardedReplyMarkupProvider _forwardedReplyMarkupProvider;
    private readonly IForwardedGameScoreCopier _forwardedGameScoreCopier;
    private readonly ForwardMessageState _state = new();

    public ForwardMessageSaga(ForwardMessageSagaId id, IEventStore eventStore, IIdGenerator idGenerator, IMessageEncryptionHelper encryptionHelper,
        IForwardedReplyMarkupProvider forwardedReplyMarkupProvider,
        IForwardedGameScoreCopier forwardedGameScoreCopier) : base(id, eventStore)
    {
        _idGenerator = idGenerator;
        _encryptionHelper = encryptionHelper;
        _forwardedReplyMarkupProvider = forwardedReplyMarkupProvider;
        _forwardedGameScoreCopier = forwardedGameScoreCopier;
        Register(_state);
    }

    public async Task HandleAsync(IDomainEvent<MessageAggregate, MessageId, MessageForwardedEvent> domainEvent,
        ISagaContext sagaContext,
        CancellationToken cancellationToken)
    {
        var outMessageId = await SendMessageToTargetPeerAsync(domainEvent.AggregateEvent);
        Emit(new ForwardSingleMessageSuccessSagaEvent());

        if (_state.ForwardFromLinkedChannel)
        {
            Emit(new MessageReplyCreatedSagaEvent(domainEvent.AggregateEvent.OriginalMessageItem.ToPeer.PeerId, domainEvent.AggregateEvent.OriginalMessageItem.MessageId, _state.ToPeer.PeerId, outMessageId));
        }

        await HandleForwardCompletedAsync();
    }


    public async Task HandleAsync(IDomainEvent<TempAggregate, TempId, ForwardMessagesStartedEvent> domainEvent, ISagaContext sagaContext, CancellationToken cancellationToken)
    {
        var e = domainEvent.AggregateEvent;
        var targetOwnerPeerId = e.ToPeer.PeerType == PeerType.Channel
            ? e.ToPeer.PeerId
            : e.RequestInfo.UserId;

        // Pre-allocate destination message IDs in batch order so intra-batch replies
        // (B replying to A in the same forward call) map reliably regardless of dispatch order.
        var sourceToNewMessageId = new Dictionary<int, int>();
        var idx = 0;
        foreach (var srcMessageId in e.MessageIds)
        {
            if (idx >= e.RandomIds.Count)
            {
                idx++;
                continue;
            }

            if (!sourceToNewMessageId.ContainsKey(srcMessageId))
            {
                sourceToNewMessageId[srcMessageId] = await _idGenerator.NextIdAsync(IdType.MessageId, targetOwnerPeerId);
            }

            idx++;
        }

        Emit(new ForwardMessageSagaStartedSagaEvent(e.RequestInfo,
            e.FromPeer,
            e.ToPeer,
            e.MessageIds,
            e.RandomIds,
            e.ForwardFromLinkedChannel,
            e.Post,
            e.TtlPeriod,
            e.FromNames,
            e.SendAs,
            e.DropAuthor,
            e.DropMediaCaptions,
            e.NoForwards,
            sourceToNewMessageId,
            e.WithMyScore,
            e.VideoTimestamp,
            e.Silent,
            e.TopMsgId,
            e.Effect,
            e.PaidMessageStars,
            e.GroupIds
        ));
        ForwardMessage(e);
    }

    private void ForwardMessage(ForwardMessagesStartedEvent aggregateEvent)
    {
        var ownerPeerId = _state.FromPeer.PeerType == PeerType.Channel
            ? _state.FromPeer.PeerId
            : _state.RequestInfo.UserId;
        
        var uniqueMessages = new HashSet<int>();
        var index = 0;
        foreach (var messageId in aggregateEvent.MessageIds)
        {
            if (index >= aggregateEvent.RandomIds.Count || !uniqueMessages.Add(messageId))
            {
                index++;
                continue;
            }
            var randomId = aggregateEvent.RandomIds[index];
            var command = new ForwardMessageCommand(MessageId.Create(ownerPeerId, messageId),
                aggregateEvent.RequestInfo,
                randomId);
            Publish(command);
            index++;
        }
    }

    private Task HandleForwardCompletedAsync()
    {
        if (_state.IsCompleted)
        {
            return CompleteAsync();
        }

        return Task.CompletedTask;
    }

    private async Task<int> SendMessageToTargetPeerAsync(MessageForwardedEvent aggregateEvent)
    {
        var item = aggregateEvent.OriginalMessageItem;
        var selfUserId = _state.RequestInfo.UserId;

        var shaped = SavedMessagesHelper.BuildForwardHeaderAndSavedPeer(
            selfUserId: selfUserId,
            fromPeer: _state.FromPeer,
            toPeer: _state.ToPeer,
            originalToPeer: item.ToPeer,
            originalSenderPeer: item.SenderPeer,
            originalSenderUserId: item.SenderUserId,
            originalMessageId: item.MessageId,
            originalDate: item.Date,
            originalPost: item.Post,
            originalPostAuthor: item.PostAuthor,
            originalSendAs: item.SendAs,
            originalFwdHeader: item.FwdHeader,
            forwardFromLinkedChannel: _state.ForwardFromLinkedChannel,
            dropAuthor: _state.DropAuthor && item.Media is not TMessageMediaWidget,
            requestedSendAs: _state.SendAs,
            hiddenAuthorNames: _state.FromNames);

        var fwd = shaped.FwdHeader;
        var savedPeerId = shaped.SavedPeerId;
        var sendAs = shaped.SendAs;
        var isOut = shaped.IsOut;
        var postChannelId = shaped.PostChannelId;
        var postMessageId = shaped.PostMessageId;

        var ownerPeerId = _state.ToPeer.PeerType == PeerType.Channel
            ? _state.ToPeer.PeerId
            : selfUserId;
        var senderPeer = new Peer(PeerType.User, selfUserId);
        if (_state.ForwardFromLinkedChannel)
        {
            senderPeer = item.ToPeer;
        }

        var outMessageId = _state.SourceToNewMessageId.TryGetValue(item.MessageId, out var preAllocatedId)
            ? preAllocatedId
            : await _idGenerator.NextIdAsync(IdType.MessageId, ownerPeerId);

        var ownerPeer = _state.ToPeer.PeerType == PeerType.Channel
            ? _state.ToPeer
            : senderPeer;
        var toPeer = _state.ToPeer;
        var message = item.Message;
        var entities = item.Entities;
        var invertMedia = item.InvertMedia;
        var dropCaption = _state.DropMediaCaptions && item.Media != null && item.Media is not TMessageMediaWebPage;
        if (dropCaption)
        {
            message = string.Empty;
            entities = null;
            invertMedia = false;
        }

        // Decrypt if message is stored encrypted (unless media captions were explicitly dropped)
        if (!dropCaption && string.IsNullOrEmpty(message) && item.EncryptedData != null)
        {
            message = _encryptionHelper.Decrypt(item.OwnerPeer.PeerId, item.MessageId, item.EncryptedData.Value);
        }

        // Skip forwarding if message, media and encrypted data are all empty
        if (string.IsNullOrEmpty(message) && (dropCaption || item.EncryptedData == null) && item.Media == null && item.RichMessage == null)
        {
            return outMessageId;
        }

        var media = item.Media is TMessageMediaWidget widgetMedia
            ? new TMessageMediaWidget
            {
                IsCopy = true,
                CanQuery = widgetMedia.CanQuery && widgetMedia.WidgetId.HasValue,
                BackgroundQuery = false,
                Width = widgetMedia.Width,
                Height = widgetMedia.Height,
                Payload = widgetMedia.Payload,
                PublicData = widgetMedia.PublicData,
                PublicDataHash = widgetMedia.PublicDataHash,
                WidgetId = widgetMedia.WidgetId
            }
            : item.Media;
        if (_state.VideoTimestamp.HasValue && media is TMessageMediaDocument { Video: true } messageMediaDocument)
        {
            media = WithVideoTimestamp(messageMediaDocument, _state.VideoTimestamp.Value);
        }

        // Preserve intra-batch reply links (e.g., forwarding messages A and B where B replies to A).
        IInputReplyTo? mappedReplyTo = null;
        if (item.InputReplyTo is TInputReplyToMessage { ReplyToPeerId: null } origReply &&
            _state.SourceToNewMessageId.TryGetValue(origReply.ReplyToMsgId, out var newReplyToMsgId))
        {
            mappedReplyTo = MapReplyToMessage(origReply, newReplyToMsgId, _state.TopMsgId ?? origReply.TopMsgId);
        }
        else if (_state.TopMsgId is int topicId)
        {
            mappedReplyTo = new TInputReplyToMessage { ReplyToMsgId = topicId };
        }

        long? mappedGroupId = _state.ForwardFromLinkedChannel ? item.GroupId : null;
        if (item.GroupId is long groupId && _state.GroupIds.TryGetValue(groupId, out var mapped))
            mappedGroupId = mapped;

        var sendMessageType = item.Media != null
            ? SendMessageType.Media
            : item.SendMessageType == SendMessageType.MessageService
                ? SendMessageType.Text
                : item.SendMessageType;
        var messageType = item.MessageType;

        var replyMarkup = await _forwardedReplyMarkupProvider.GetForwardedReplyMarkupAsync(item);

        var messageItem = new MessageItem(
            ownerPeer,
            toPeer,
            senderPeer,
            _state.ForwardFromLinkedChannel ? item.SenderUserId : selfUserId,
            outMessageId,
            message,
            DateTime.UtcNow.ToTimestamp(),
            aggregateEvent.RandomId,
            isOut,
            sendMessageType,
            messageType,
            MessageSubType.ForwardMessage,
            InputReplyTo: mappedReplyTo,
            Entities: entities,
            Media: media,
            GroupId: mappedGroupId,
            FwdHeader: fwd,
            Views: MessageForwardViewsHelper.ResolveForwardedViews(_state.Post, fwd),
            PollId: item.PollId,
            EditHide: _state.ForwardFromLinkedChannel,
            Reply: _state.ForwardFromLinkedChannel ? item.Reply : null,
            IsForwardFromChannelPost: _state.ForwardFromLinkedChannel,
            PostChannelId: postChannelId,
            PostMessageId: postMessageId,
            Post: _state.Post,
            SendAs: sendAs,
            TtlPeriod: _state.TtlPeriod,
            Pinned: _state.ForwardFromLinkedChannel,
            Silent: _state.ForwardFromLinkedChannel ? item.Silent : _state.Silent,
            TopMsgId: _state.TopMsgId,
            ForumTopic: _state.TopMsgId.HasValue,
            Effect: _state.Effect,
            PaidMessageStars: _state.PaidMessageStars,
            RichMessage: dropCaption ? null : item.RichMessage,
            SavedPeerId: savedPeerId,
            PostAuthor: _state.ForwardFromLinkedChannel ? item.PostAuthor : null,
            InvertMedia: invertMedia,
            EncryptedData: _encryptionHelper.IsEnabled && !string.IsNullOrEmpty(message) ? _encryptionHelper.Encrypt(ownerPeerId, message) : null,
            InboxMessageEncryptedData: _encryptionHelper.IsEnabled && !string.IsNullOrEmpty(message) && _state.ToPeer.PeerType == PeerType.User
                ? _encryptionHelper.Encrypt(_state.ToPeer.PeerId, message)
                : null,
            NoForwards: _state.NoForwards,
            ReplyMarkup: replyMarkup
        );

        var reqMsgId = _state.ForwardFromLinkedChannel ? 0 : _state.RequestInfo.ReqMsgId;

        // Only the first message uses reqMsgId to reply to the client's RPC request
        // Other messages are sent to the client via online push
        // If reqMsgId==0, a push message will be sent to the target peer
        if (_state.ForwardCount > 0)
        {
            reqMsgId = 0;
        }

        var command = new StartSendMessageCommand(TempId.New, aggregateEvent.RequestInfo with
        {
            RequestId = Guid.NewGuid(),
            ReqMsgId = reqMsgId
        },
            [new SendMessageItem(messageItem)]);

        Publish(command);

        if (_state.WithMyScore && item.Media is TMessageMediaGame)
        {
            await _forwardedGameScoreCopier.CopyScoreAsync(
                selfUserId,
                _state.FromPeer,
                item.MessageId,
                _state.ToPeer,
                outMessageId);
        }

        return outMessageId;
    }

    internal static TInputReplyToMessage MapReplyToMessage(TInputReplyToMessage replyTo, int replyToMsgId,
        int? topMsgId) => new()
    {
        ReplyToMsgId = replyToMsgId,
        TopMsgId = topMsgId,
        ReplyToPeerId = replyTo.ReplyToPeerId,
        QuoteText = replyTo.QuoteText,
        QuoteEntities = replyTo.QuoteEntities,
        QuoteOffset = replyTo.QuoteOffset,
        MonoforumPeerId = replyTo.MonoforumPeerId,
        TodoItemId = replyTo.TodoItemId,
        PollOption = replyTo.PollOption,
        QuoteRich = replyTo.QuoteRich
    };

    private static TMessageMediaDocument WithVideoTimestamp(TMessageMediaDocument media, int videoTimestamp) =>
        new()
        {
            Nopremium = media.Nopremium,
            Spoiler = media.Spoiler,
            Video = media.Video,
            Round = media.Round,
            Voice = media.Voice,
            Document = media.Document,
            AltDocuments = media.AltDocuments,
            VideoCover = media.VideoCover,
            VideoTimestamp = videoTimestamp,
            TtlSeconds = media.TtlSeconds
        };
}
