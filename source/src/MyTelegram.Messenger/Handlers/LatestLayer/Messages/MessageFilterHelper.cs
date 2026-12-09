namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>
/// Single source of truth for mapping a TL <see cref="IMessagesFilter"/> to the internal
/// <see cref="MessageType"/> values it should match.
/// See https://corefork.telegram.org/api/search#filtering-by-message-type
/// </summary>
/// <remarks>
/// <c>MediaHelper.GeMessageType</c> classifies document media granularly into
/// <see cref="MessageType.Video"/>, <see cref="MessageType.Gif"/>, <see cref="MessageType.Voice"/>,
/// <see cref="MessageType.Music"/>, and <see cref="MessageType.Document"/>, so each media filter
/// maps directly to its matching message type(s) without pulling unrelated generic documents.
/// </remarks>
internal static class MessageFilterHelper
{
    /// <summary>
    /// Message types matching the filter. An empty set means "do not filter by type"
    /// (either no filter, <c>inputMessagesFilterEmpty</c>, or a filter expressed through
    /// a flag instead of a type — see <see cref="IsPinnedFilter"/> and <see cref="IsMyMentionsFilter"/>).
    /// </summary>
    public static List<MessageType> GetMessageTypes(IMessagesFilter? filter)
    {
        return filter switch
        {
            null => [],
            TInputMessagesFilterEmpty => [],
            TInputMessagesFilterPinned => [],
            TInputMessagesFilterMyMentions => [],
            // ChatPhotos selects MessageActionType.ChatEditPhoto service messages, not regular photo messages.
            TInputMessagesFilterChatPhotos => [],

            TInputMessagesFilterPhotos => [MessageType.Photo],
            TInputMessagesFilterVideo => [MessageType.Video],
            TInputMessagesFilterRoundVideo => [MessageType.Video],
            TInputMessagesFilterPhotoVideo => [MessageType.Photo, MessageType.Video],
            TInputMessagesFilterDocument => [MessageType.Document],
            TInputMessagesFilterGif => [MessageType.Gif],
            TInputMessagesFilterVoice => [MessageType.Voice],
            TInputMessagesFilterRoundVoice => [MessageType.Voice, MessageType.Video],
            TInputMessagesFilterMusic => [MessageType.Music],
            TInputMessagesFilterUrl => [MessageType.Url],
            TInputMessagesFilterPhoneCalls => [MessageType.PhoneCall],
            TInputMessagesFilterGeo => [MessageType.Geo],
            TInputMessagesFilterContacts => [MessageType.Contacts],
            TInputMessagesFilterPoll => [MessageType.Poll],

            _ => ThrowInvalidFilter()
        };
    }

    /// <summary>
    /// <c>inputMessagesFilterPinned</c> selects by the <c>Pinned</c> flag, not by message type.
    /// </summary>
    public static bool IsPinnedFilter(IMessagesFilter? filter)
    {
        return filter is TInputMessagesFilterPinned;
    }

    /// <summary>
    /// <c>inputMessagesFilterMyMentions</c> selects messages mentioning the current user,
    /// which is resolved from message entities rather than a stored message type.
    /// </summary>
    public static bool IsMyMentionsFilter(IMessagesFilter? filter)
    {
        return filter is TInputMessagesFilterMyMentions;
    }

    /// <summary>
    /// <c>inputMessagesFilterChatPhotos</c> selects chat photo edit service messages (<c>MessageActionType.ChatEditPhoto</c>).
    /// </summary>
    public static bool IsChatPhotosFilter(IMessagesFilter? filter)
    {
        return filter is TInputMessagesFilterChatPhotos;
    }

    public static MessageActionType? GetMessageActionType(IMessagesFilter? filter)
    {
        return filter is TInputMessagesFilterChatPhotos ? MessageActionType.ChatEditPhoto : null;
    }

    public static bool IsUrlFilter(IMessagesFilter? filter)
    {
        return filter is TInputMessagesFilterUrl;
    }

    public static bool IsRoundVideoOnlyFilter(IMessagesFilter? filter)
    {
        return filter is TInputMessagesFilterRoundVideo;
    }

    public static bool IsRoundVoiceFilter(IMessagesFilter? filter)
    {
        return filter is TInputMessagesFilterRoundVoice;
    }

    public static bool IsPhoneCallMissedOnlyFilter(IMessagesFilter? filter)
    {
        return filter is TInputMessagesFilterPhoneCalls { Missed: true };
    }

    public static bool IsRoundVideoMessage(IMessageReadModel message)
    {
        var media = message.Media2 ?? message.Media.ToTObject<IMessageMedia>();
        if (media is not TMessageMediaDocument docMedia)
        {
            return false;
        }

        if (docMedia.Round)
        {
            return true;
        }

        if (docMedia.Document is TDocument doc && doc.Attributes != null)
        {
            return doc.Attributes.OfType<TDocumentAttributeVideo>().Any(a => a.RoundMessage);
        }

        return false;
    }

    public static bool IsMissedPhoneCallMessage(IMessageReadModel message)
    {
        return message.MessageAction is TMessageActionPhoneCall { Reason: TPhoneCallDiscardReasonMissed };
    }

    /// <summary>
    /// <c>messages.getSearchResultsPositions</c> and <c>messages.getSearchResultsCalendar</c>
    /// explicitly reject <c>inputMessagesFilterEmpty</c> and <c>inputMessagesFilterMyMentions</c>.
    /// </summary>
    public static bool IsSupportedByPositionsAndCalendar(IMessagesFilter? filter)
    {
        return filter is not null and not TInputMessagesFilterEmpty and not TInputMessagesFilterMyMentions;
    }

    /// <summary>
    /// Validates the filter, throwing <c>INPUT_FILTER_INVALID</c> for unknown constructors.
    /// </summary>
    public static void EnsureValidFilter(IMessagesFilter? filter)
    {
        GetMessageTypes(filter);
    }

    private static List<MessageType> ThrowInvalidFilter()
    {
        RpcErrors.RpcErrors400.InputFilterInvalid.ThrowRpcError();
        return [];
    }
}
