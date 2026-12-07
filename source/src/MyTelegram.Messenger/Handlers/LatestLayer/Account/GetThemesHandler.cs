using MyTelegram.Messenger.Services.Themes;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Account;

/// <summary>
/// Get installed themes
/// Possible errors
/// Code Type Description
/// 400 THEME_FORMAT_INVALID Invalid theme format provided.
/// <para><c>See <a href="https://corefork.telegram.org/method/account.getThemes"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetThemesHandler(ICloudThemeService cloudThemeService)
    : RpcResultObjectHandler<MyTelegram.Schema.Account.RequestGetThemes, MyTelegram.Schema.Account.IThemes>
{
    protected override Task<MyTelegram.Schema.Account.IThemes> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Account.RequestGetThemes obj)
    {
        return cloudThemeService.GetThemesAsync(input.UserId, obj.Format, obj.Hash);
    }
}
