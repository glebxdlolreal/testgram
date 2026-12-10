using MyTelegram.Messenger.Services.Bots;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Bots;

/// <summary>
/// Fetch a peer request button prepared by a bot via <a href="https://corefork.telegram.org/method/bots.requestWebViewButton">bots.requestWebViewButton</a>
/// when handling a <a href="https://corefork.telegram.org/api/web-events#web-app-request-chat">web_app_request_chat</a> event.
/// Possible errors
/// Code Type Description
/// 400 BOT_ID_INVALID The specified bot ID is invalid.
/// 400 WEBAPP_REQ_ID_INVALID The specified webapp_req_id is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/bots.getRequestedWebViewButton"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetRequestedWebViewButtonHandler(
    IQueryProcessor queryProcessor,
    IAccessHashHelper2 accessHashHelper,
    IBotRequestedButtonStore requestedButtonStore)
    : RpcResultObjectHandler<MyTelegram.Schema.Bots.RequestGetRequestedWebViewButton, MyTelegram.Schema.IKeyboardButton>
{
    protected override async Task<MyTelegram.Schema.IKeyboardButton> HandleCoreAsync(
        IRequestInput input, MyTelegram.Schema.Bots.RequestGetRequestedWebViewButton obj)
    {
        long botId;
        switch (obj.Bot)
        {
            case TInputUser u:
                await accessHashHelper.CheckAccessHashAsync(input, u.UserId, u.AccessHash);
                botId = u.UserId;
                break;
            case TInputUserFromMessage ufm:
                botId = ufm.UserId;
                break;
            default:
                WebEventsExtraRpcErrors.BotIdInvalid.ThrowRpcError();
                return null!;
        }

        var botReadModel = await queryProcessor.ProcessAsync(new GetUserByIdQuery(botId));
        if (botReadModel == null || !botReadModel.Bot || botReadModel.IsDeleted == true)
        {
            WebEventsExtraRpcErrors.BotIdInvalid.ThrowRpcError();
        }

        var stored = await requestedButtonStore.GetAsync(botId, input.UserId, obj.WebappReqId);
        if (stored == null)
        {
            WebEventsExtraRpcErrors.WebappReqIdInvalid.ThrowRpcError();
        }

        return new TKeyboardButton
        {
            Text = stored!.Text,
            Style = stored.Style,
            Type = new TButtonTypeRequestPeer
            {
                ButtonId = stored.ButtonId,
                PeerType = stored.PeerType,
                MaxQuantity = stored.MaxQuantity
            }
        };
    }
}
