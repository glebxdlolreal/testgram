using MyTelegram.Messenger.Services.Bots;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Bots;

/// <summary>
/// Reorder <a href="https://corefork.telegram.org/api/bots/webapps#main-mini-app-previews">main mini app previews, see here »</a> for more info.
/// Only owners of bots with a configured Main Mini App can use this method.
/// Possible errors
/// Code Type Description
/// 400 BOT_INVALID This is not a valid bot.
/// 400 MEDIA_INVALID The provided media is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/bots.reorderPreviewMedias"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class ReorderPreviewMediasHandler(
    IOwnedBotResolver ownedBotResolver,
    IBotPreviewMediaService previewMediaService)
    : RpcResultObjectHandler<MyTelegram.Schema.Bots.RequestReorderPreviewMedias, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Bots.RequestReorderPreviewMedias obj)
    {
        var bot = await ownedBotResolver.GetOwnedBotAsync(input, obj.Bot);
        await previewMediaService.ReorderAsync(bot.UserId, obj.LangCode, obj.Order?.ToList() ?? []);
        return new TBoolTrue();
    }
}
