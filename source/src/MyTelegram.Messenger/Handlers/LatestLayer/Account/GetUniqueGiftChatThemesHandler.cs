using MyTelegram.Messenger.Services.Themes;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Account;

/// <summary>
/// Obtain all chat themes associated to owned or hosted collectible gifts.
/// <para><c>See <a href="https://corefork.telegram.org/method/account.getUniqueGiftChatThemes"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetUniqueGiftChatThemesHandler(IChatThemeService chatThemeService)
    : RpcResultObjectHandler<MyTelegram.Schema.Account.RequestGetUniqueGiftChatThemes, MyTelegram.Schema.Account.IChatThemes>
{
    protected override Task<MyTelegram.Schema.Account.IChatThemes> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Account.RequestGetUniqueGiftChatThemes obj)
    {
        return chatThemeService.GetUniqueGiftChatThemesAsync(input, obj.Offset, obj.Limit, obj.Hash);
    }
}
