using System.Buffers;
using System.Buffers.Binary;
using System.Text;

namespace MyTelegram.Messenger.Services.Bots;

/// <summary>
/// Dispatches message/service-message sending from query-server-handled WebView/bot RPCs
/// (<c>messages.sendWebViewData</c>, <c>messages.sendWebViewResultMessage</c>,
/// <c>messages.sendInlineBotResult</c>, <c>bots.allowSendMessage</c>,
/// <c>messages.toggleBotInAttachMenu</c>, <c>messages.requestAppWebView</c>,
/// <c>messages.acceptUrlAuth</c>, <c>messages.setGameScore</c>) onto the command server so message
/// ids are always allocated from the command server's HiLo block without colliding.
/// </summary>
public sealed record SendWebViewMessageCommandEvent(
    long SenderUserId,
    long PermAuthKeyId,
    int Layer,
    Peer ToPeer,
    string Message,
    long RandomId,
    SendMessageType SendMessageType,
    MessageType MessageType,
    byte[]? EntitiesBytes = null,
    byte[]? MediaBytes = null,
    byte[]? ReplyMarkupBytes = null,
    byte[]? MessageActionBytes = null,
    byte[]? InputReplyToBytes = null,
    bool ClearDraft = false,
    bool Silent = false,
    int? ScheduleDate = null,
    Peer? SendAs = null,
    long? ViaBotId = null,
    long? NotifyWebViewResultUserId = null,
    long? NotifyWebViewQueryId = null,
    RequestInfo? ReplyRequestInfo = null,
    int? GuestInlineId = null,
    int? BotInlineId = null,
    StoredRichMessage? RichMessage = null,
    InlineSendOptions? InlineOptions = null);

public sealed record InlineSendOptions(long AllowPaidStars, byte[]? QuickReplyShortcut, long? SavedUserId,
    bool InvertMedia = false);

/// <inheritdoc />
public sealed class SendWebViewMessageCommandEventDataSerializer
    : IEventDataSerializer<SendWebViewMessageCommandEvent>, ITransientDependency
{
    public void Serialize(IBufferWriter<byte> writer, SendWebViewMessageCommandEvent data)
    {
        var msgBytes = Encoding.UTF8.GetBytes(data.Message ?? string.Empty);
        var entBytes = data.EntitiesBytes ?? [];
        var medBytes = data.MediaBytes ?? [];
        var rmkBytes = data.ReplyMarkupBytes ?? [];
        var actBytes = data.MessageActionBytes ?? [];
        var repBytes = data.InputReplyToBytes ?? [];
        var hasBody = data.RichMessage != null || data.InlineOptions != null;
        var shortcut = data.InlineOptions?.QuickReplyShortcut ?? [];
        var replyConnBytes = data.ReplyRequestInfo != null
            ? Encoding.UTF8.GetBytes(data.ReplyRequestInfo.ConnectionId ?? string.Empty)
            : [];

        var size =
            8 + 8 + 4 + // SenderUserId, PermAuthKeyId, Layer
            4 + 8 + // ToPeer
            8 + // RandomId
            4 + 4 + // SendMessageType, MessageType
            1 + // flags (ClearDraft, Silent, HasScheduleDate, HasSendAs, HasViaBotId, HasNotifyWebView, HasReplyRequestInfo)
            4 + // ScheduleDate
            4 + 8 + // SendAs
            8 + // ViaBotId
            8 + 8 + // NotifyWebViewResultUserId, NotifyWebViewQueryId
            4 + msgBytes.Length +
            4 + entBytes.Length +
            4 + medBytes.Length +
            4 + rmkBytes.Length +
            4 + actBytes.Length +
            4 + repBytes.Length +
            (data.GuestInlineId.HasValue ? 4 : 0) +
            (data.BotInlineId.HasValue || hasBody ? 4 : 0) +
            (hasBody ? 8 + 4 + (data.RichMessage?.Data.Length ?? 0) : 0) +
            (data.InlineOptions != null ? 8 + 8 + 4 + shortcut.Length + 1 : 0) +
            (data.ReplyRequestInfo != null ? RequestInfoSerializerHelper.GetSize(replyConnBytes.Length) : 0);

        var span = writer.GetSpan(size);
        var o = 0;
        BinaryPrimitives.WriteInt64LittleEndian(span[o..], data.SenderUserId); o += 8;
        BinaryPrimitives.WriteInt64LittleEndian(span[o..], data.PermAuthKeyId); o += 8;
        BinaryPrimitives.WriteInt32LittleEndian(span[o..], data.Layer); o += 4;
        BinaryPrimitives.WriteInt32LittleEndian(span[o..], (int)data.ToPeer.PeerType); o += 4;
        BinaryPrimitives.WriteInt64LittleEndian(span[o..], data.ToPeer.PeerId); o += 8;
        BinaryPrimitives.WriteInt64LittleEndian(span[o..], data.RandomId); o += 8;
        BinaryPrimitives.WriteInt32LittleEndian(span[o..], (int)data.SendMessageType); o += 4;
        BinaryPrimitives.WriteInt32LittleEndian(span[o..], (int)data.MessageType); o += 4;

        byte flags = 0;
        if (data.ClearDraft) flags |= 1 << 0;
        if (data.Silent) flags |= 1 << 1;
        if (data.ScheduleDate.HasValue) flags |= 1 << 2;
        if (data.SendAs != null) flags |= 1 << 3;
        if (data.ViaBotId.HasValue) flags |= 1 << 4;
        if (data.NotifyWebViewResultUserId.HasValue && data.NotifyWebViewQueryId.HasValue) flags |= 1 << 5;
        if (data.ReplyRequestInfo != null) flags |= 1 << 6;
        if (data.GuestInlineId.HasValue) flags |= 1 << 7;
        span[o++] = flags;

        BinaryPrimitives.WriteInt32LittleEndian(span[o..], data.ScheduleDate ?? 0); o += 4;
        BinaryPrimitives.WriteInt32LittleEndian(span[o..], (int)(data.SendAs?.PeerType ?? PeerType.Empty)); o += 4;
        BinaryPrimitives.WriteInt64LittleEndian(span[o..], data.SendAs?.PeerId ?? 0); o += 8;
        BinaryPrimitives.WriteInt64LittleEndian(span[o..], data.ViaBotId ?? 0); o += 8;
        BinaryPrimitives.WriteInt64LittleEndian(span[o..], data.NotifyWebViewResultUserId ?? 0); o += 8;
        BinaryPrimitives.WriteInt64LittleEndian(span[o..], data.NotifyWebViewQueryId ?? 0); o += 8;

        WriteBlob(span, ref o, msgBytes);
        WriteBlob(span, ref o, entBytes);
        WriteBlob(span, ref o, medBytes);
        WriteBlob(span, ref o, rmkBytes);
        WriteBlob(span, ref o, actBytes);
        WriteBlob(span, ref o, repBytes);

        if (data.ReplyRequestInfo != null)
        {
            RequestInfoSerializerHelper.Write(span, ref o, data.ReplyRequestInfo, replyConnBytes);
        }
        if (data.GuestInlineId is int guestId)
        {
            BinaryPrimitives.WriteInt32LittleEndian(span[o..], guestId);
            o += 4;
        }

        // Append after the legacy payload so older messages still decode without an inline id.
        if (data.BotInlineId.HasValue || hasBody)
        {
            BinaryPrimitives.WriteInt32LittleEndian(span[o..], data.BotInlineId ?? 0);
            o += 4;
        }
        if (hasBody)
        {
            BinaryPrimitives.WriteInt64LittleEndian(span[o..], data.RichMessage?.EncryptionOwnerId ?? 0);
            o += 8;
            WriteBlob(span, ref o, data.RichMessage?.Data ?? []);
        }
        if (data.InlineOptions is { } options)
        {
            BinaryPrimitives.WriteInt64LittleEndian(span[o..], options.AllowPaidStars);
            o += 8;
            BinaryPrimitives.WriteInt64LittleEndian(span[o..], options.SavedUserId ?? 0);
            o += 8;
            WriteBlob(span, ref o, shortcut);
            span[o++] = options.InvertMedia ? (byte)1 : (byte)0;
        }
        writer.Advance(o);
    }

    public SendWebViewMessageCommandEvent Deserialize(ReadOnlyMemory<byte> buffer)
    {
        var span = buffer.Span;
        var o = 0;
        var senderUserId = BinaryPrimitives.ReadInt64LittleEndian(span[o..]); o += 8;
        var permAuthKeyId = BinaryPrimitives.ReadInt64LittleEndian(span[o..]); o += 8;
        var layer = BinaryPrimitives.ReadInt32LittleEndian(span[o..]); o += 4;
        var toPeerType = (PeerType)BinaryPrimitives.ReadInt32LittleEndian(span[o..]); o += 4;
        var toPeerId = BinaryPrimitives.ReadInt64LittleEndian(span[o..]); o += 8;
        var randomId = BinaryPrimitives.ReadInt64LittleEndian(span[o..]); o += 8;
        var sendMessageType = (SendMessageType)BinaryPrimitives.ReadInt32LittleEndian(span[o..]); o += 4;
        var messageType = (MessageType)BinaryPrimitives.ReadInt32LittleEndian(span[o..]); o += 4;
        var flags = span[o++];
        var rawScheduleDate = BinaryPrimitives.ReadInt32LittleEndian(span[o..]); o += 4;
        var sendAsType = (PeerType)BinaryPrimitives.ReadInt32LittleEndian(span[o..]); o += 4;
        var sendAsId = BinaryPrimitives.ReadInt64LittleEndian(span[o..]); o += 8;
        var rawViaBotId = BinaryPrimitives.ReadInt64LittleEndian(span[o..]); o += 8;
        var rawNotifyUserId = BinaryPrimitives.ReadInt64LittleEndian(span[o..]); o += 8;
        var rawNotifyQueryId = BinaryPrimitives.ReadInt64LittleEndian(span[o..]); o += 8;

        var msgBytes = ReadBlob(span, ref o);
        var entBytes = ReadBlob(span, ref o);
        var medBytes = ReadBlob(span, ref o);
        var rmkBytes = ReadBlob(span, ref o);
        var actBytes = ReadBlob(span, ref o);
        var repBytes = ReadBlob(span, ref o);

        RequestInfo? replyRequestInfo = null;
        if ((flags & (1 << 6)) != 0)
        {
            replyRequestInfo = RequestInfoSerializerHelper.Read(span, ref o);
        }

        int? guestId = null;
        if ((flags & (1 << 7)) != 0)
        {
            guestId = BinaryPrimitives.ReadInt32LittleEndian(span[o..]);
            o += 4;
        }
        int? inlineId = null;
        StoredRichMessage? rich = null;
        if (o < span.Length)
        {
            var id = BinaryPrimitives.ReadInt32LittleEndian(span[o..]);
            o += 4;
            if (id != 0) inlineId = id;
        }
        if (o < span.Length)
        {
            var owner = BinaryPrimitives.ReadInt64LittleEndian(span[o..]);
            o += 8;
            var body = ReadBlob(span, ref o);
            if (body.Length > 0) rich = new StoredRichMessage(body, owner == 0 ? null : owner);
        }
        InlineSendOptions? options = null;
        if (o < span.Length)
        {
            var limit = BinaryPrimitives.ReadInt64LittleEndian(span[o..]);
            o += 8;
            var savedUserId = BinaryPrimitives.ReadInt64LittleEndian(span[o..]);
            o += 8;
            var shortcut = ReadBlob(span, ref o);
            var invertMedia = o < span.Length && span[o++] != 0;
            options = new InlineSendOptions(limit, shortcut.Length > 0 ? shortcut : null,
                savedUserId == 0 ? null : savedUserId, invertMedia);
        }
        return new SendWebViewMessageCommandEvent(
            senderUserId,
            permAuthKeyId,
            layer,
            new Peer(toPeerType, toPeerId),
            Encoding.UTF8.GetString(msgBytes),
            randomId,
            sendMessageType,
            messageType,
            entBytes.Length > 0 ? entBytes : null,
            medBytes.Length > 0 ? medBytes : null,
            rmkBytes.Length > 0 ? rmkBytes : null,
            actBytes.Length > 0 ? actBytes : null,
            repBytes.Length > 0 ? repBytes : null,
            ClearDraft: (flags & (1 << 0)) != 0,
            Silent: (flags & (1 << 1)) != 0,
            ScheduleDate: (flags & (1 << 2)) != 0 ? rawScheduleDate : null,
            SendAs: (flags & (1 << 3)) != 0 ? new Peer(sendAsType, sendAsId) : null,
            ViaBotId: (flags & (1 << 4)) != 0 ? rawViaBotId : null,
            NotifyWebViewResultUserId: (flags & (1 << 5)) != 0 ? rawNotifyUserId : null,
            NotifyWebViewQueryId: (flags & (1 << 5)) != 0 ? rawNotifyQueryId : null,
            ReplyRequestInfo: replyRequestInfo,
            GuestInlineId: guestId,
            BotInlineId: inlineId,
            RichMessage: rich,
            InlineOptions: options);
    }

    public object Deserialize(Type type, ReadOnlyMemory<byte> buffer) => Deserialize(buffer);

    private static void WriteBlob(Span<byte> span, ref int offset, byte[] bytes)
    {
        BinaryPrimitives.WriteInt32LittleEndian(span[offset..], bytes.Length);
        offset += 4;
        if (bytes.Length > 0)
        {
            bytes.CopyTo(span[offset..]);
            offset += bytes.Length;
        }
    }

    private static byte[] ReadBlob(ReadOnlySpan<byte> span, ref int offset)
    {
        var len = BinaryPrimitives.ReadInt32LittleEndian(span[offset..]);
        offset += 4;
        if (len <= 0) return [];
        var result = span.Slice(offset, len).ToArray();
        offset += len;
        return result;
    }
}

/// <summary>
/// Forwards a validated <c>bots.updateUserEmojiStatus</c> mutation to the command server so
/// <c>UserAggregate</c> commands run on the write host (which projects <c>UserReadModel</c> and
/// broadcasts <c>UserEmojiStatusUpdatedEvent</c> cleanly).
/// </summary>
public sealed record UpdateBotUserEmojiStatusCommandEvent(
    RequestInfo RequestInfo,
    long TargetUserId,
    EmojiStatus? EmojiStatus);

/// <inheritdoc />
public sealed class UpdateBotUserEmojiStatusCommandEventDataSerializer
    : IEventDataSerializer<UpdateBotUserEmojiStatusCommandEvent>, ITransientDependency
{
    public void Serialize(IBufferWriter<byte> writer, UpdateBotUserEmojiStatusCommandEvent data)
    {
        var connBytes = Encoding.UTF8.GetBytes(data.RequestInfo.ConnectionId ?? string.Empty);
        var size =
            RequestInfoSerializerHelper.GetSize(connBytes.Length) +
            8 + // TargetUserId
            1 + 8 + 4 + 8; // emojiStatusFlags, DocumentId, Until, CollectibleId

        var span = writer.GetSpan(size);
        var o = 0;
        RequestInfoSerializerHelper.Write(span, ref o, data.RequestInfo, connBytes);

        BinaryPrimitives.WriteInt64LittleEndian(span[o..], data.TargetUserId); o += 8;

        byte eFlags = 0;
        if (data.EmojiStatus != null)
        {
            eFlags |= 1 << 0;
            if (data.EmojiStatus.Until.HasValue) eFlags |= 1 << 1;
            if (data.EmojiStatus.CollectibleId.HasValue) eFlags |= 1 << 2;
        }
        span[o++] = eFlags;
        BinaryPrimitives.WriteInt64LittleEndian(span[o..], data.EmojiStatus?.DocumentId ?? 0); o += 8;
        BinaryPrimitives.WriteInt32LittleEndian(span[o..], data.EmojiStatus?.Until ?? 0); o += 4;
        BinaryPrimitives.WriteInt64LittleEndian(span[o..], data.EmojiStatus?.CollectibleId ?? 0); o += 8;

        writer.Advance(o);
    }

    public UpdateBotUserEmojiStatusCommandEvent Deserialize(ReadOnlyMemory<byte> buffer)
    {
        var span = buffer.Span;
        var o = 0;
        var requestInfo = RequestInfoSerializerHelper.Read(span, ref o);

        var targetUserId = BinaryPrimitives.ReadInt64LittleEndian(span[o..]); o += 8;
        var eFlags = span[o++];
        var docId = BinaryPrimitives.ReadInt64LittleEndian(span[o..]); o += 8;
        var until = BinaryPrimitives.ReadInt32LittleEndian(span[o..]); o += 4;
        var collectibleId = BinaryPrimitives.ReadInt64LittleEndian(span[o..]); o += 8;

        EmojiStatus? status = (eFlags & (1 << 0)) != 0
            ? new EmojiStatus(
                docId,
                (eFlags & (1 << 1)) != 0 ? until : null,
                (eFlags & (1 << 2)) != 0 ? collectibleId : null)
            : null;

        return new UpdateBotUserEmojiStatusCommandEvent(requestInfo, targetUserId, status);
    }

    public object Deserialize(Type type, ReadOnlyMemory<byte> buffer) => Deserialize(buffer);
}

internal static class RequestInfoSerializerHelper
{
    public static int GetSize(int connBytesLength) =>
        4 + connBytesLength +
        8 + 8 + 8 + 8 + 8 + 8 + // SessionId, ReqMsgId, UserId, AccessHashKeyId, AuthKeyId, PermAuthKeyId
        16 + // RequestId
        4 + 8 + 4 + 1 + 8; // Layer, Date, DeviceType, flags, BusinessBotId

    public static void Write(Span<byte> span, ref int o, RequestInfo r, byte[] connBytes)
    {
        BinaryPrimitives.WriteInt32LittleEndian(span[o..], connBytes.Length); o += 4;
        if (connBytes.Length > 0) { connBytes.CopyTo(span[o..]); o += connBytes.Length; }

        BinaryPrimitives.WriteInt64LittleEndian(span[o..], r.SessionId); o += 8;
        BinaryPrimitives.WriteInt64LittleEndian(span[o..], r.ReqMsgId); o += 8;
        BinaryPrimitives.WriteInt64LittleEndian(span[o..], r.UserId); o += 8;
        BinaryPrimitives.WriteInt64LittleEndian(span[o..], r.AccessHashKeyId); o += 8;
        BinaryPrimitives.WriteInt64LittleEndian(span[o..], r.AuthKeyId); o += 8;
        BinaryPrimitives.WriteInt64LittleEndian(span[o..], r.PermAuthKeyId); o += 8;
        r.RequestId.ToByteArray().CopyTo(span[o..]); o += 16;
        BinaryPrimitives.WriteInt32LittleEndian(span[o..], r.Layer); o += 4;
        BinaryPrimitives.WriteInt64LittleEndian(span[o..], r.Date); o += 8;
        BinaryPrimitives.WriteInt32LittleEndian(span[o..], (int)r.DeviceType); o += 4;

        byte rFlags = 0;
        if (r.AddRequestIdToCache) rFlags |= 1 << 0;
        if (r.IsSubRequest) rFlags |= 1 << 1;
        if (r.BusinessBotId.HasValue) rFlags |= 1 << 2;
        span[o++] = rFlags;
        BinaryPrimitives.WriteInt64LittleEndian(span[o..], r.BusinessBotId ?? 0); o += 8;
    }

    public static RequestInfo Read(ReadOnlySpan<byte> span, ref int o)
    {
        var connLen = BinaryPrimitives.ReadInt32LittleEndian(span[o..]); o += 4;
        var connId = connLen > 0 ? Encoding.UTF8.GetString(span.Slice(o, connLen)) : string.Empty;
        o += connLen;

        var sessionId = BinaryPrimitives.ReadInt64LittleEndian(span[o..]); o += 8;
        var reqMsgId = BinaryPrimitives.ReadInt64LittleEndian(span[o..]); o += 8;
        var userId = BinaryPrimitives.ReadInt64LittleEndian(span[o..]); o += 8;
        var accessHashKeyId = BinaryPrimitives.ReadInt64LittleEndian(span[o..]); o += 8;
        var authKeyId = BinaryPrimitives.ReadInt64LittleEndian(span[o..]); o += 8;
        var permAuthKeyId = BinaryPrimitives.ReadInt64LittleEndian(span[o..]); o += 8;
        var requestId = new Guid(span.Slice(o, 16)); o += 16;
        var layer = BinaryPrimitives.ReadInt32LittleEndian(span[o..]); o += 4;
        var date = BinaryPrimitives.ReadInt64LittleEndian(span[o..]); o += 8;
        var deviceType = (DeviceType)BinaryPrimitives.ReadInt32LittleEndian(span[o..]); o += 4;
        var rFlags = span[o++];
        var rawBusinessBotId = BinaryPrimitives.ReadInt64LittleEndian(span[o..]); o += 8;

        return new RequestInfo(
            connId, sessionId, reqMsgId, userId, accessHashKeyId, authKeyId, permAuthKeyId,
            requestId, layer, date, deviceType,
            AddRequestIdToCache: (rFlags & (1 << 0)) != 0,
            IsSubRequest: (rFlags & (1 << 1)) != 0,
            BusinessBotId: (rFlags & (1 << 2)) != 0 ? rawBusinessBotId : null);
    }
}
