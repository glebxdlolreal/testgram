using MyTelegram.Messenger.Services.Bots;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Bots;

/// <summary>
/// Add a <a href="https://corefork.telegram.org/api/bots/webapps#main-mini-app-previews">main mini app preview, see here »</a> for more info.
/// Only owners of bots with a configured Main Mini App can use this method.
/// Possible errors
/// Code Type Description
/// 400 BOT_INVALID This is not a valid bot.
/// 400 MEDIA_INVALID The provided media is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/bots.addPreviewMedia"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class AddPreviewMediaHandler(
    IOwnedBotResolver ownedBotResolver,
    IBotPreviewMediaService previewMediaService)
    : RpcResultObjectHandler<MyTelegram.Schema.Bots.RequestAddPreviewMedia, MyTelegram.Schema.IBotPreviewMedia>
{
    protected override async Task<MyTelegram.Schema.IBotPreviewMedia> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Bots.RequestAddPreviewMedia obj)
    {
        var bot = await ownedBotResolver.GetOwnedBotAsync(input, obj.Bot);
        return await previewMediaService.AddAsync(input, bot.UserId, obj.LangCode, obj.Media);
    }
}
