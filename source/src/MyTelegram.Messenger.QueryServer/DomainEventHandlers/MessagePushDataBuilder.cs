using MyTelegram.Core;
using MyTelegram.Messenger.QueryServer.Services;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Schema.Extensions;

namespace MyTelegram.Messenger.QueryServer.DomainEventHandlers;

/// <summary>
/// Builds a <see cref="PushData"/> (loc_key + loc_args + custom) for an incoming message, using the
/// same loc-key taxonomy official clients localise in <c>PushListenerController</c>
/// (<see href="https://corefork.telegram.org/api/push-updates">PUSH updates</see>).
/// <para>
/// The builder resolves the sender's display name on the fly (first name, or last name when only
/// that is set) so the client can substitute <c>{1}</c> in the localised string.
/// </para>
/// </summary>
public class MessagePushDataBuilder(IUserAppService userAppService, IMessageConverterService? messages = null) : ITransientDependency
{
    /// <summary>
    /// Builds a push for a 1:1 (user-to-user) message. Returns null when no push should be shown
    /// (e.g. service notifications that aren't user-visible).
    /// </summary>
    public async Task<PushData?> BuildForPersonalMessageAsync(MessageItem item, IReadOnlyList<MessageItem>? batch = null)
    {
        if (item is { SendMessageType: SendMessageType.MessageService } or
            { MessageActionType: not MessageActionType.None })
        {
            // Service actions (typing/created-chat/etc.) are not pushed for PMs in this pass.
            return null;
        }

        item = WithText(item);
        var senderName = await GetDisplayNameAsync(item.SenderUserId);
        var locKey = ResolvePersonalLocKey(item);
        var locArgs = BuildArgs(locKey, senderName, item.Message, item.Media);
        if (Album(item, batch) is { } album)
        {
            locKey = album.Key;
            locArgs = [senderName, album.Count];
        }
        var isMention = item.MentionedUserIds?.Count > 0;

        var custom = new PushNotificationCustomData
        {
            FromId = item.SenderUserId,
            MsgId = item.MessageId,
            RandomId = item.RandomId,
            Silent = item.Silent,
            Mention = isMention,
            Schedule = item.FromScheduled || item.ScheduleDate.HasValue,
            EditDate = item.EditDate,
            TopMsgId = item.TopMsgId,
            Attachb64 = ResolveAttachb64(item.Media)
        };

        if (item.ReportDeliveryUntilDate is { } personalReportUntil and not 0)
        {
            custom.ReportDeliveryUntilDate = personalReportUntil;
        }

        return new PushData(
            LocKey: locKey,
            LocArgs: locArgs,
            UserId: item.OwnerPeer.PeerId,
            Custom: custom,
            Sound: item.Silent ? null : "default");
    }

    /// <summary>
    /// Builds a channel/group push. <paramref name="chatName"/> is the channel/group title used as
    /// the first localisation argument for CHANNEL_*/CHAT_* keys.
    /// </summary>
    public async Task<PushData?> BuildForChannelMessageAsync(MessageItem item, string chatName, IReadOnlyList<MessageItem>? batch = null)
    {
        item = WithText(item);
        var senderName = await GetDisplayNameAsync(item.SenderUserId);
        var locKey = ResolveChannelLocKey(item);
        if (!item.Post) locKey = locKey.Replace("CHANNEL_", "CHAT_", StringComparison.Ordinal);
        var locArgs = BuildChannelArgs(locKey, senderName, chatName, item.Message, item.Media);
        if (Album(item, batch) is { } album)
        {
            locKey = (item.Post ? "CHANNEL_" : "CHAT_") + album.Key;
            locArgs = item.Post ? [chatName, album.Count] : [senderName, chatName, album.Count];
        }
        var isMention = item.MentionedUserIds?.Count > 0;

        var custom = new PushNotificationCustomData
        {
            ChannelId = item.ToPeer.PeerType == PeerType.Channel ? item.ToPeer.PeerId : null,
            ChatId = item.ToPeer.PeerType == PeerType.Chat ? item.ToPeer.PeerId : null,
            ChatFromId = item.Post ? null : item.SenderUserId,
            TopMsgId = item.TopMsgId,
            EditDate = item.EditDate,
            MsgId = item.MessageId,
            RandomId = item.RandomId,
            Silent = item.Silent,
            Mention = isMention,
            Schedule = item.FromScheduled || item.ScheduleDate.HasValue,
            Attachb64 = ResolveAttachb64(item.Media)
        };

        if (item.ReportDeliveryUntilDate is { } channelReportUntil and not 0)
        {
            custom.ReportDeliveryUntilDate = channelReportUntil;
        }

        return new PushData(
            LocKey: locKey,
            LocArgs: locArgs,
            UserId: 0, // resolved per-target in the dispatcher via OnlySendToUserId
            Custom: custom,
            Sound: item.Silent ? null : "default");
    }

    /// <summary>
    /// Builds a service (cancel) push telling the client that messages were deleted, so it can remove
    /// the corresponding notifications (<c>MESSAGE_DELETED</c>). <c>custom.messages</c> carries the
    /// comma-separated list of deleted message IDs.
    /// </summary>
    public PushData BuildMessageDeleted(long recipientUserId, Peer peer, IReadOnlyList<int> messageIds)
    {
        var custom = new PushNotificationCustomData
        {
            Messages = string.Join(",", messageIds)
        };
        ApplyPeerToCustom(custom, peer);

        return new PushData(
            LocKey: PushNotificationTypes.MessageDeleted,
            LocArgs: [],
            UserId: recipientUserId,
            Custom: custom,
            Sound: null);
    }

    /// <summary>
    /// Builds a service (cancel) push telling the client that the chat history was read up to
    /// <paramref name="maxId"/> (<c>READ_HISTORY</c>), so it can remove stale notifications for the chat.
    /// </summary>
    public PushData BuildReadHistory(long recipientUserId, Peer peer, int maxId)
    {
        var custom = new PushNotificationCustomData
        {
            MaxId = maxId
        };
        ApplyPeerToCustom(custom, peer);

        return new PushData(
            LocKey: PushNotificationTypes.ReadHistory,
            LocArgs: [],
            UserId: recipientUserId,
            Custom: custom,
            Sound: null);
    }

    /// <summary>
    /// Builds a service (cancel) push telling the client that reactions were read on the given messages
    /// (<c>READ_REACTION</c>). <c>custom.messages</c> carries the comma-separated list of message IDs.
    /// </summary>
    public PushData BuildReadReaction(long recipientUserId, Peer peer, IReadOnlyList<int> messageIds)
    {
        var custom = new PushNotificationCustomData
        {
            Messages = string.Join(",", messageIds)
        };
        ApplyPeerToCustom(custom, peer);

        return new PushData(
            LocKey: PushNotificationTypes.ReadReaction,
            LocArgs: [],
            UserId: recipientUserId,
            Custom: custom,
            Sound: null);
    }

    /// <summary>
    /// Builds a push telling the recipient that <paramref name="reactorName"/> reacted with
    /// <paramref name="reaction"/> to one of their messages. The <c>loc_key</c> is drawn from the
    /// <c>REACT_*</c> family for 1:1 chats and the <c>CHAT_REACT_*</c> family for groups/channels,
    /// matching the official client taxonomy. <c>custom.msg_id</c> carries the id of the message the
    /// reaction was placed on, and the chat-identifier (<c>from_id</c>/<c>chat_id</c>/<c>channel_id</c>)
    /// is set according to the peer type.
    /// </summary>
    public PushData BuildReaction(long recipientUserId, MessageItem reactedMessage, string reactorName,
        string reaction, string? chatName = null)
    {
        var isGroup = reactedMessage.ToPeer.PeerType is PeerType.Chat or PeerType.Channel;
        reactedMessage = WithText(reactedMessage);
        var locKey = ResolveReactionLocKey(reactedMessage, isGroup);

        var custom = new PushNotificationCustomData
        {
            MsgId = reactedMessage.MessageId,
            Silent = reactedMessage.Silent
        };
        ApplyPeerToCustom(custom, reactedMessage.ToPeer);

        custom.TopMsgId = reactedMessage.TopMsgId;

        var locArgs = locKey == PushNotificationTypes.ChatReactPaidMedia &&
                      reactedMessage.Media is TMessageMediaPaidMedia paidReactionMedia
            ? new[] { reactorName, chatName ?? string.Empty, reaction, paidReactionMedia.StarsAmount.ToString() }
            : isGroup
                ? new[] { reactorName, chatName ?? string.Empty, reaction }
                : new[] { reactorName, reaction };
        if (locKey is "REACT_TEXT" or "CHAT_REACT_TEXT") locArgs = [.. locArgs, reactedMessage.Message];
        if (reactedMessage.Media is TMessageMediaToDo todo) locArgs = [.. locArgs, todo.Todo.Title.Text];
        if (Sticker(reactedMessage.Media) is { } sticker) locArgs = [.. locArgs, sticker.Alt];
        if (reactedMessage.Media is TMessageMediaPoll poll) locArgs = [.. locArgs, poll.Poll.Question.Text];
        if (reactedMessage.Media is TMessageMediaContact contact)
            locArgs = [.. locArgs, $"{contact.FirstName} {contact.LastName}".Trim()];

        return new PushData(
            LocKey: locKey,
            LocArgs: locArgs,
            UserId: recipientUserId,
            Custom: custom,
            Sound: reactedMessage.Silent ? null : "default");
    }

    /// <summary>
    /// Resolves the reaction <c>loc_key</c> from the <c>REACT_*</c> (1:1) or <c>CHAT_REACT_*</c>
    /// (group/channel) family based on the reacted message's media/text content.
    /// </summary>
    private static string ResolveReactionLocKey(MessageItem item, bool isGroup)
    {
        if (item.Media is null)
        {
            if (string.IsNullOrWhiteSpace(item.Message))
            {
                return isGroup ? PushNotificationTypes.ChatReactNotext : PushNotificationTypes.ReactNotext;
            }
            return isGroup ? PushNotificationTypes.ChatReactText : PushNotificationTypes.ReactText;
        }

        if (Sticker(item.Media) != null) return isGroup ? PushNotificationTypes.ChatReactSticker : PushNotificationTypes.ReactSticker;
        if (Round(item.Media)) return isGroup ? PushNotificationTypes.ChatReactRound : PushNotificationTypes.ReactRound;
        if (item.Media is TMessageMediaGeoLive) return isGroup ? PushNotificationTypes.ChatReactGeolive : PushNotificationTypes.ReactGeolive;
        if (item.Media is TMessageMediaToDo) return isGroup ? PushNotificationTypes.ChatReactTodo : PushNotificationTypes.ReactTodo;
        if (item.Media is TMessageMediaPoll { Poll: TPoll { Quiz: true } }) return isGroup ? PushNotificationTypes.ChatReactQuiz : PushNotificationTypes.ReactQuiz;
        if (item.Media is TMessageMediaGiveaway) return isGroup ? PushNotificationTypes.ChatReactGiveaway : PushNotificationTypes.ReactGiveaway;

        if (item.Media is TMessageMediaPaidMedia)
        {
            return isGroup ? PushNotificationTypes.ChatReactPaidMedia : PushNotificationTypes.ReactPhoto;
        }

        return item.MessageType switch
        {
            MessageType.Photo => isGroup ? PushNotificationTypes.ChatReactPhoto : PushNotificationTypes.ReactPhoto,
            MessageType.Video => isGroup ? PushNotificationTypes.ChatReactVideo : PushNotificationTypes.ReactVideo,
            MessageType.Voice => isGroup ? PushNotificationTypes.ChatReactAudio : PushNotificationTypes.ReactAudio,
            MessageType.Gif => isGroup ? PushNotificationTypes.ChatReactGif : PushNotificationTypes.ReactGif,
            MessageType.Geo => isGroup ? PushNotificationTypes.ChatReactGeo : PushNotificationTypes.ReactGeo,
            MessageType.Game => isGroup ? PushNotificationTypes.ChatReactGame : PushNotificationTypes.ReactGame,
            MessageType.Poll => isGroup ? PushNotificationTypes.ChatReactPoll : PushNotificationTypes.ReactPoll,
            MessageType.Contacts => isGroup ? PushNotificationTypes.ChatReactContact : PushNotificationTypes.ReactContact,
            MessageType.Invoice => isGroup ? PushNotificationTypes.ChatReactInvoice : PushNotificationTypes.ReactInvoice,
            MessageType.Document => isGroup ? PushNotificationTypes.ChatReactDoc : PushNotificationTypes.ReactDoc,
            _ => isGroup ? PushNotificationTypes.ChatReactDoc : PushNotificationTypes.ReactDoc
        };
    }

    /// <summary>
    /// Builds an incoming-call push (<c>PHONE_CALL_REQUEST</c>). <c>custom.call_id</c> and
    /// <c>custom.call_ah</c> carry the call identifier and access hash, and <c>custom.updates</c>
    /// carries the base64url TL-serialization of the <c>Updates</c> object (containing
    /// <c>updatePhoneCall</c>) so the client can ring without an active session.
    /// </summary>
    public PushData BuildPhoneCall(long recipientUserId, long callId, long callAh, byte[] updatesTl)
    {
        var custom = new PushNotificationCustomData
        {
            CallId = callId,
            CallAh = callAh,
            Updates = updatesTl.ToBase64Url()
        };

        return new PushData(
            LocKey: PushNotificationTypes.PhoneCallRequest,
            LocArgs: [],
            UserId: recipientUserId,
            Custom: custom,
            Sound: null);
    }

    /// <summary>
    /// Populates the chat-identifier on <paramref name="custom"/> matching the official taxonomy:
    /// <c>channel_id</c> for channels/supergroups, <c>chat_id</c> for basic groups and <c>from_id</c> for PMs.
    /// </summary>
    private static void ApplyPeerToCustom(PushNotificationCustomData custom, Peer peer)
    {
        switch (peer.PeerType)
        {
            case PeerType.Channel:
                custom.ChannelId = peer.PeerId;
                break;
            case PeerType.Chat:
                custom.ChatId = peer.PeerId;
                break;
            default:
                custom.FromId = peer.PeerId;
                break;
        }
    }

    /// <summary>
    /// Builds the base64url TL-serialization of the media attachment (<c>custom.attachb64</c>) for a
    /// media message, per Requirement 4.8. Returns the base64url-encoded TL bytes of the underlying
    /// <c>Photo</c> (for <see cref="TMessageMediaPhoto"/>) or <c>Document</c> (for
    /// <see cref="TMessageMediaDocument"/>), or <c>null</c> when the message has no media attachment
    /// (or the media carries no Photo/Document object).
    /// </summary>
    private static string? ResolveAttachb64(IMessageMedia? media)
    {
        return media switch
        {
            TMessageMediaPhoto { Photo: { } photo } => photo.ToBytes().ToBase64Url(),
            TMessageMediaDocument { Document: { } document } => document.ToBytes().ToBase64Url(),
            _ => null
        };
    }

    internal async Task<string> GetDisplayNameAsync(long userId)
    {
        try
        {
            var user = await userAppService.GetAsync(userId);
            if (user == null)
            {
                return "Unknown";
            }
            if (!string.IsNullOrWhiteSpace(user.FirstName))
            {
                return string.IsNullOrWhiteSpace(user.LastName)
                    ? user.FirstName
                    : $"{user.FirstName} {user.LastName}";
            }
            return !string.IsNullOrWhiteSpace(user.LastName) ? user.LastName :
                   !string.IsNullOrWhiteSpace(user.UserName) ? user.UserName : "Unknown";
        }
        catch
        {
            return "Unknown";
        }
    }

    private MessageItem WithText(MessageItem item) =>
        item.EncryptedData is { Length: > 0 } && messages != null &&
        messages.TryDecryptMessage(item.OwnerPeer.PeerId, item.MessageId, item.EncryptedData, out var text)
            ? item with { Message = text } : item;

    internal static (string Key, string Count)? Album(MessageItem item, IReadOnlyList<MessageItem>? batch)
    {
        if (item.GroupId is null or 0 || batch is not { Count: > 1 } ||
            batch.Any(m => m.GroupId != item.GroupId || m.Media is TMessageMediaPaidMedia)) return null;
        var key = batch.All(m => m.MessageType == MessageType.Photo) ? PushNotificationTypes.MessagePhotos :
            batch.All(m => m.MessageType == MessageType.Video) ? PushNotificationTypes.MessageVideos :
            batch.All(m => m.MessageType == MessageType.Music) ? PushNotificationTypes.MessagePlaylist :
            PushNotificationTypes.MessageDocs;
        return (key, batch.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    private static TDocumentAttributeSticker? Sticker(IMessageMedia? media) =>
        (media as TMessageMediaDocument)?.Document is TDocument document
            ? document.Attributes?.OfType<TDocumentAttributeSticker>().FirstOrDefault() : null;

    private static bool Round(IMessageMedia? media) => media is TMessageMediaDocument doc &&
        (doc.Round || doc.Document is TDocument document && document.Attributes?.Any(a => a is TDocumentAttributeVideo { RoundMessage: true }) == true);

    private static string ResolvePersonalLocKey(MessageItem item)
    {
        // No media => text message. Otherwise map by media/document attribute type.
        if (item.Media is null)
        {
            return string.IsNullOrWhiteSpace(item.Message) ? PushNotificationTypes.MessageNotext : PushNotificationTypes.MessageText;
        }

        if (Sticker(item.Media) != null) return PushNotificationTypes.MessageSticker;
        if (Round(item.Media)) return PushNotificationTypes.MessageRound;
        if (item.Media is TMessageMediaGeoLive) return PushNotificationTypes.MessageGeolive;
        if (item.Media is TMessageMediaToDo) return PushNotificationTypes.MessageTodo;
        if (item.Media is TMessageMediaPoll { Poll: TPoll { Quiz: true } }) return PushNotificationTypes.MessageQuiz;
        if (item.Media is TMessageMediaGiveaway { Stars: > 0 }) return PushNotificationTypes.MessageGiveawayStars;
        if (item.Media is TMessageMediaGiveaway { Months: > 0 }) return PushNotificationTypes.MessageGiveaway;

        if (item.Media is TMessageMediaPaidMedia)
        {
            return PushNotificationTypes.MessagePaidMedia;
        }

        if (item.Media is TMessageMediaGiveaway or TMessageMediaGiveawayResults)
        {
            return PushNotificationTypes.MessageNotext;
        }

        return item.MessageType switch
        {
            MessageType.Photo => PushNotificationTypes.MessagePhoto,
            MessageType.Video => PushNotificationTypes.MessageVideo,
            MessageType.Voice => PushNotificationTypes.MessageAudio,
            MessageType.Music => PushNotificationTypes.MessageAudio,
            MessageType.Gif => PushNotificationTypes.MessageGif,
            MessageType.Geo => PushNotificationTypes.MessageGeo,
            MessageType.Game => PushNotificationTypes.MessageGame,
            MessageType.Poll => PushNotificationTypes.MessagePoll,
            MessageType.Contacts => PushNotificationTypes.MessageContact,
            MessageType.Invoice => PushNotificationTypes.MessageInvoice,
            MessageType.Document => PushNotificationTypes.MessageDoc,
            _ => PushNotificationTypes.MessageDoc
        };
    }

    private static string ResolveChannelLocKey(MessageItem item)
    {
        if (item.Media is null)
        {
            return string.IsNullOrWhiteSpace(item.Message) ? PushNotificationTypes.ChannelMessageNotext : PushNotificationTypes.ChannelMessageText;
        }

        if (Sticker(item.Media) != null) return PushNotificationTypes.ChannelMessageSticker;
        if (Round(item.Media)) return PushNotificationTypes.ChannelMessageRound;
        if (item.Media is TMessageMediaGeoLive) return PushNotificationTypes.ChannelMessageGeolive;
        if (item.Media is TMessageMediaToDo) return PushNotificationTypes.ChannelMessageTodo;
        if (item.Media is TMessageMediaPoll { Poll: TPoll { Quiz: true } }) return PushNotificationTypes.ChannelMessageQuiz;
        if (item.Media is TMessageMediaGiveaway { Stars: > 0 }) return PushNotificationTypes.ChannelMessageGiveawayStars;
        if (item.Media is TMessageMediaGiveaway { Months: > 0 }) return PushNotificationTypes.ChannelMessageGiveaway;
        if (!item.Post && item.Media is TMessageMediaInvoice) return PushNotificationTypes.ChatMessageInvoice;

        if (item.Media is TMessageMediaPaidMedia)
        {
            return item.Post ? PushNotificationTypes.ChannelMessagePaidMedia : PushNotificationTypes.ChatMessagePaidMedia;
        }

        if (item.Media is TMessageMediaGiveaway or TMessageMediaGiveawayResults)
        {
            return PushNotificationTypes.ChannelMessageNotext;
        }

        return item.MessageType switch
        {
            MessageType.Photo => PushNotificationTypes.ChannelMessagePhoto,
            MessageType.Video => PushNotificationTypes.ChannelMessageVideo,
            MessageType.Voice or MessageType.Music => PushNotificationTypes.ChannelMessageAudio,
            MessageType.Contacts => PushNotificationTypes.ChannelMessageContact,
            MessageType.Document => PushNotificationTypes.ChannelMessageDoc,
            MessageType.Gif => PushNotificationTypes.ChannelMessageGif,
            MessageType.Geo => PushNotificationTypes.ChannelMessageGeo,
            MessageType.Game => PushNotificationTypes.ChannelMessageGame,
            MessageType.Poll => PushNotificationTypes.ChannelMessagePoll,
            _ => PushNotificationTypes.ChannelMessageNotext
        };
    }

    private static string[] BuildArgs(string locKey, string name, string body, IMessageMedia? media = null)
    {
        if (Sticker(media) is { } sticker) return [name, sticker.Alt];
        if (media is TMessageMediaGiveaway giveaway && locKey.Contains("_GIVEAWAY", StringComparison.Ordinal))
        {
            var culture = System.Globalization.CultureInfo.InvariantCulture;
            var prize = giveaway.Stars is > 0 ? giveaway.Stars.Value : giveaway.Months.GetValueOrDefault();
            return [name, giveaway.Quantity.ToString(culture), prize.ToString(culture)];
        }
        var extra = media switch
        {
            TMessageMediaPaidMedia paid => paid.StarsAmount.ToString(System.Globalization.CultureInfo.InvariantCulture),
            TMessageMediaToDo todo => todo.Todo.Title.Text,
            TMessageMediaPoll poll => poll.Poll.Question.Text,
            TMessageMediaGame game when locKey.EndsWith("_GAME", StringComparison.Ordinal) => game.Game.Title,
            TMessageMediaContact contact => $"{contact.FirstName} {contact.LastName}".Trim(),
            TMessageMediaInvoice invoice when locKey.EndsWith("_INVOICE", StringComparison.Ordinal) => invoice.Title,
            _ => locKey.EndsWith("_TEXT", StringComparison.Ordinal) ? body : null
        };
        return extra == null ? [name] : [name, extra];
    }

    private static string[] BuildChannelArgs(string locKey, string senderName, string chatName, string body, IMessageMedia? media)
    {
        var args = BuildArgs(locKey, chatName, body, media);
        return locKey.StartsWith("CHAT_", StringComparison.Ordinal) ? [senderName, .. args] : args;
    }
}
