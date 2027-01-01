namespace MyTelegram.Messenger.Handlers.LatestLayer.Feed;

/// <summary>
/// <para><c>See <a href="https://corefork.telegram.org/method/feed.getSponsoredMessages" /> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ?] [Bot ?] [Anonymous ?]
/// </remarks>
internal sealed class GetSponsoredMessagesHandler : RpcResultObjectHandler<MyTelegram.Schema.Feed.RequestGetSponsoredMessages, MyTelegram.Schema.Messages.ISponsoredMessages>
{
    protected override Task<MyTelegram.Schema.Messages.ISponsoredMessages> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Feed.RequestGetSponsoredMessages obj) =>
        Task.FromResult<MyTelegram.Schema.Messages.ISponsoredMessages>(new TSponsoredMessagesEmpty());
}
