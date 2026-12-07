using MyTelegram.Messenger.Services.Bots;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;
/// <summary>
/// Indicate to the server (from the user side) that the user is still using a web app.If the method returns a <code>QUERY_ID_INVALID</code> error, the webview must be closed.
/// Possible errors
/// Code Type Description
/// 400 BOT_INVALID This is not a valid bot.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.prolongWebView"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class ProlongWebViewHandler(
    IBotWriteAccessService botWriteAccessService,
    IPeerHelper peerHelper,
    IAccessHashHelper2 accessHashHelper,
    IWebViewSessionStore webViewSessionStore) : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestProlongWebView, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Messages.RequestProlongWebView obj)
    {
        var botReadModel = await botWriteAccessService.ResolveValidBotAsync(input, obj.Bot);

        Peer? sendAs = null;
        if (obj.SendAs != null)
        {
            await accessHashHelper.CheckAccessHashAsync(input, obj.SendAs);
            sendAs = peerHelper.GetPeer(obj.SendAs, input.UserId);
        }

        if (!await webViewSessionStore.ProlongSessionAsync(
                obj.QueryId,
                input.UserId,
                botReadModel.UserId,
                obj.Silent,
                obj.ReplyTo,
                sendAs))
        {
            RpcErrors.RpcErrors400.QueryIdInvalid.ThrowRpcError();
        }

        return new TBoolTrue();
    }
}
