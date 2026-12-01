namespace MyTelegram.Messenger.Services.StarsSubscriptions;

/// <summary>
/// The updates that tell a client it has just joined a channel through its Star subscription.
/// Android's <c>StarsController.payAfterConfirmed</c> looks for <c>updateChannel</c> in
/// <c>payments.paymentResult.updates</c> to open the channel it paid for; without it, it only shows a
/// toast. See https://corefork.telegram.org/api/subscriptions#channel-subscriptions
/// </summary>
public static class StarsSubscriptionJoinUpdates
{
    /// <summary>
    /// Request info for a command the server issues on its own behalf (a join paid for in
    /// <c>payments.sendStarsForm</c>, a renewal, a removal). Request commands are de-duplicated by
    /// <c>ReqMsgId</c>, so it must be unique per operation — a constant would make the second join
    /// through the same link, or the second renewal of the same member, a duplicate operation. No
    /// connection or auth key is attached, so whatever the sagas answer is delivered to no one and
    /// never becomes a second <c>rpc_result</c> for the client's own request.
    /// </summary>
    public static RequestInfo Detached(RequestInfo requestInfo) => requestInfo with
    {
        ReqMsgId = Random.Shared.NextInt64(1, long.MaxValue),
        RequestId = Guid.NewGuid(),
        ConnectionId = string.Empty,
        SessionId = 0,
        AuthKeyId = 0,
        PermAuthKeyId = 0
    };

    public static async Task<TUpdates> BuildAsync(IChatConverterService chatConverterService,
        IRequestWithAccessHashKeyId request,
        long channelId,
        int layer)
    {
        // The membership is being created by the import saga right now, so the chat is rendered as
        // joined rather than read back from a read model that may not have caught up yet.
        var channel = await chatConverterService.GetChannelAsync(request, channelId, false, false, layer);

        return new TUpdates
        {
            Updates = [new TUpdateChannel { ChannelId = channelId }],
            Users = [],
            Chats = [channel],
            Date = DateTime.UtcNow.ToTimestamp(),
            Seq = 0
        };
    }
}
