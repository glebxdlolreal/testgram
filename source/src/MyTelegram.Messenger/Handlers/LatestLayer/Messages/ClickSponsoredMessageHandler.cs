using MyTelegram.Messenger.Services.ActionBar;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;
/// <summary>
/// Informs the server that the user has interacted with a sponsored message in <a href="https://corefork.telegram.org/api/sponsored-messages#clicking-on-sponsored-messages">one of the ways listed here »</a>.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.clickSponsoredMessage"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class ClickSponsoredMessageHandler(
    ISponsoredMessagesService sponsoredMessagesService)
    : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestClickSponsoredMessage, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Messages.RequestClickSponsoredMessage obj)
    {
        if (obj.RandomId.IsEmpty)
        {
            RpcErrors.RpcErrors400.RandomIdEmpty.ThrowRpcError();
        }

        var flagsSummary = $"media={obj.Media};fullscreen={obj.Fullscreen}";
        await sponsoredMessagesService.RecordInteractionAsync(
            input.UserId,
            "click",
            obj.RandomId.ToArray(),
            option: flagsSummary,
            CurrentDate);

        return new TBoolTrue();
    }
}