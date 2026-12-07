using MyTelegram.Messenger.Services.Themes;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Account;

/// <summary>
/// Save a theme
/// Possible errors
/// Code Type Description
/// 400 THEME_INVALID Invalid theme provided.
/// <para><c>See <a href="https://corefork.telegram.org/method/account.saveTheme"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class SaveThemeHandler(ICloudThemeService cloudThemeService)
    : RpcResultObjectHandler<MyTelegram.Schema.Account.RequestSaveTheme, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Account.RequestSaveTheme obj)
    {
        await cloudThemeService.SaveThemeAsync(input, obj.Theme, obj.Unsave);
        return new TBoolTrue();
    }
}
