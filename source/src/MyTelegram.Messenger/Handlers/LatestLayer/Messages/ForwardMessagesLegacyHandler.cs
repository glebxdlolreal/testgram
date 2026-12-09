using MyTelegram.Schema.Messages;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>
/// Maps legacy <see cref="RequestForwardMessagesLegacy"/> (constructor <c>0x41d41ade</c>) into
/// the latest <see cref="RequestForwardMessages"/> without registering a duplicate
/// <see cref="IObjectHandler"/> for <c>0x41d41ade</c> (which is solely owned by
/// <see cref="MyTelegram.Messenger.Handlers.LatestLayer.LayerN.Messages.ForwardMessagesHandler"/>)
/// and without double-wrapping <see cref="TRpcResult"/>.
/// </summary>
public static class ForwardMessagesLegacyMapper
{
    public static RequestForwardMessages ToLatestRequest(RequestForwardMessagesLegacy obj)
    {
        return new RequestForwardMessages
        {
            Flags = obj.Flags,
            Silent = obj.Silent,
            Background = obj.Background,
            WithMyScore = obj.WithMyScore,
            DropAuthor = obj.DropAuthor,
            DropMediaCaptions = obj.DropMediaCaptions,
            Noforwards = obj.Noforwards,
            FromPeer = obj.FromPeer,
            Id = obj.Id,
            RandomId = obj.RandomId,
            ToPeer = obj.ToPeer,
            TopMsgId = obj.TopMsgId,
            ScheduleDate = obj.ScheduleDate,
            ScheduleRepeatPeriod = obj.ScheduleRepeatPeriod,
            SendAs = obj.SendAs,
            QuickReplyShortcut = obj.QuickReplyShortcut,
            ReplyTo = obj.ReplyTo,
            VideoTimestamp = obj.VideoTimestamp,
            AllowPaidStars = obj.AllowPaidStars,
            SuggestedPost = obj.SuggestedPost
        };
    }
}
