using MyTelegram.Messenger.Services.Bots;
using MyTelegram.Schema.Bots;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Bots;

/// <summary>
/// Get localized main mini app preview media and available language codes for an owned bot.
/// Possible errors
/// Code Type Description
/// 400 BOT_INVALID This is not a valid bot.
/// <para><c>See <a href="https://corefork.telegram.org/method/bots.getPreviewInfo"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetPreviewInfoHandler(
    IOwnedBotResolver ownedBotResolver,
    IBotPreviewMediaService previewMediaService)
    : RpcResultObjectHandler<RequestGetPreviewInfo, IPreviewInfo>
{
    protected override async Task<IPreviewInfo> HandleCoreAsync(
        IRequestInput input,
        RequestGetPreviewInfo obj)
    {
        var bot = await ownedBotResolver.GetOwnedBotAsync(input, obj.Bot);
        var (media, langCodes) = await previewMediaService.GetPreviewInfoAsync(bot.UserId, obj.LangCode);
        return new TPreviewInfo
        {
            Media = media,
            LangCodes = langCodes
        };
    }
}
