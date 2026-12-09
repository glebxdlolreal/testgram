using MyTelegram.Messenger.Services.Bots;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Bots;

/// <summary>
/// Fetch <a href="https://corefork.telegram.org/api/bots/webapps#main-mini-app-previews">main mini app previews, see here »</a> for more info.
/// Possible errors
/// Code Type Description
/// 400 BOT_INVALID This is not a valid bot.
/// <para><c>See <a href="https://corefork.telegram.org/method/bots.getPreviewMedias"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetPreviewMediasHandler(
    IBotWriteAccessService botWriteAccessService,
    IBotPreviewMediaService previewMediaService,
    IQueryProcessor queryProcessor)
    : RpcResultObjectHandler<MyTelegram.Schema.Bots.RequestGetPreviewMedias, TVector<MyTelegram.Schema.IBotPreviewMedia>>
{
    protected override async Task<TVector<MyTelegram.Schema.IBotPreviewMedia>> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Bots.RequestGetPreviewMedias obj)
    {
        var bot = await botWriteAccessService.ResolveValidBotAsync(input, obj.Bot);
        var device = await queryProcessor.ProcessAsync(new GetDeviceByAuthKeyIdQuery(input.PermAuthKeyId));
        return await previewMediaService.GetForViewerAsync(bot.UserId, device?.LangCode);
    }
}
