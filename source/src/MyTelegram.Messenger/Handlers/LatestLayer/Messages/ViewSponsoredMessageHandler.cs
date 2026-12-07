using MyTelegram.Messenger.Services.ActionBar;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;
/// <summary>
/// Mark a specific <a href="https://corefork.telegram.org/api/sponsored-messages">sponsored message »</a> as read
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.viewSponsoredMessage"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class ViewSponsoredMessageHandler(
    ISponsoredMessagesService sponsoredMessagesService,
    ISponsoredAdRevenueService? adRevenueService = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestViewSponsoredMessage, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Messages.RequestViewSponsoredMessage obj)
    {
        if (obj.RandomId.IsEmpty)
        {
            RpcErrors.RpcErrors400.RandomIdEmpty.ThrowRpcError();
        }

        var randomId = obj.RandomId.ToArray();
        var ad = await sponsoredMessagesService.ResolveActiveAdAsync(randomId, CurrentDate);
        if (ad == null || !ad.IsActive)
        {
            return new TBoolFalse();
        }

        var isNewView = await sponsoredMessagesService.RecordViewAsync(
            input.UserId,
            randomId,
            ad.Kind,
            CurrentDate);

        if (isNewView && adRevenueService != null)
        {
            await adRevenueService.RecordImpressionAndRevenueAsync(input.UserId, randomId, ad, CurrentDate);
        }

        return new TBoolTrue();
    }
}
