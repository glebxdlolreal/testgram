using MyTelegram.Messenger.Services.Themes;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Account;

/// <summary>
/// Install a theme
/// Possible errors
/// Code Type Description
/// 400 THEME_FORMAT_INVALID Invalid theme format provided.
/// 400 THEME_INVALID Invalid theme provided.
/// <para><c>See <a href="https://corefork.telegram.org/method/account.installTheme"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class InstallThemeHandler(ICloudThemeService cloudThemeService)
    : RpcResultObjectHandler<MyTelegram.Schema.Account.RequestInstallTheme, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Account.RequestInstallTheme obj)
    {
        await cloudThemeService.InstallThemeAsync(
            input,
            obj.Dark,
            obj.Theme,
            obj.Format,
            obj.BaseTheme);
        return new TBoolTrue();
    }
}
