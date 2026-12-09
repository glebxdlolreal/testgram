using MyTelegram.Messenger.Services.Bots;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Bots;

/// <summary>
/// Delete <a href="https://corefork.telegram.org/api/bots/webapps#main-mini-app-previews">main mini app previews, see here »</a> for more info.
/// Only owners of bots with a configured Main Mini App can use this method.
/// Possible errors
/// Code Type Description
/// 400 BOT_INVALID This is not a valid bot.
/// 400 MEDIA_INVALID The provided media is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/bots.deletePreviewMedia"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class DeletePreviewMediaHandler(
    IOwnedBotResolver ownedBotResolver,
    IBotPreviewMediaService previewMediaService)
    : RpcResultObjectHandler<MyTelegram.Schema.Bots.RequestDeletePreviewMedia, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Bots.RequestDeletePreviewMedia obj)
    {
        var bot = await ownedBotResolver.GetOwnedBotAsync(input, obj.Bot);
        await previewMediaService.DeleteAsync(bot.UserId, obj.LangCode, obj.Media?.ToList() ?? []);
        return new TBoolTrue();
    }
}
