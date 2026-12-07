using MyTelegram.Messenger.Services.Themes;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Account;

/// <summary>
/// Update theme
/// Possible errors
/// Code Type Description
/// 400 THEME_FILE_INVALID Invalid theme file provided.
/// 400 THEME_FORMAT_INVALID Invalid theme format provided.
/// 400 THEME_INVALID Invalid theme provided.
/// 400 THEME_MIME_INVALID The theme's MIME type is invalid.
/// 400 THEME_SLUG_INVALID The specified theme slug is invalid.
/// 400 THEME_SLUG_OCCUPIED The specified theme slug is already taken.
/// 400 THEME_TITLE_INVALID The specified theme title is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/account.updateTheme"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class UpdateThemeHandler(ICloudThemeService cloudThemeService)
    : RpcResultObjectHandler<MyTelegram.Schema.Account.RequestUpdateTheme, MyTelegram.Schema.ITheme>
{
    protected override Task<MyTelegram.Schema.ITheme> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Account.RequestUpdateTheme obj)
    {
        return cloudThemeService.UpdateThemeAsync(
            input,
            obj.Format,
            obj.Theme,
            obj.Slug,
            obj.Title,
            obj.Document,
            obj.Settings);
    }
}
