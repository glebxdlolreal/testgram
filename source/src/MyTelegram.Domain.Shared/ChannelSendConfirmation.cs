namespace MyTelegram;

/// <summary>Sender-only correlation for replay of a single channel send. Never part of the member push.</summary>
public sealed record ChannelSendConfirmation(long UserId, long RandomId)
{
    public static ChannelSendConfirmation? ForMessage(RequestInfo request, MessageItem item) =>
        request.ReqMsgId != 0 && request.UserId > 0 && request.UserId == item.SenderUserId &&
        request.BusinessBotId == null && item.ToPeer.PeerType == PeerType.Channel &&
        item.MessageSubType == MessageSubType.Normal && item.SendMessageType == SendMessageType.Text &&
        item.RandomId != 0 && !item.FromScheduled && item.ScheduleDate == null
            ? new(request.UserId, item.RandomId)
            : null;
}
