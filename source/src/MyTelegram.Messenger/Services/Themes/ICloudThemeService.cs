namespace MyTelegram.Messenger.Services.Themes;

/// <summary>
/// Theme metadata, format documents, and settings assembled for a <c>telegram_theme</c> webpage preview.
/// </summary>
public sealed record ThemeWebPageData(
    string Title,
    string Slug,
    List<MyTelegram.Schema.IDocument> Documents,
    MyTelegram.Schema.IThemeSettings? Settings);

/// <summary>
/// Manages cloud themes (<c>account.uploadTheme</c>, <c>account.createTheme</c>,
/// <c>account.updateTheme</c>, <c>account.saveTheme</c>, <c>account.installTheme</c>,
/// <c>account.getTheme</c>, <c>account.getThemes</c>) and <c>updateTheme</c> broadcasts.
/// <para>See https://corefork.telegram.org/api/themes</para>
/// </summary>
public interface ICloudThemeService
{
    Task RecordUploadedDocumentAsync(long userId, MyTelegram.Schema.TDocument document, string format);

    Task<MyTelegram.Schema.ITheme> CreateThemeAsync(
        IRequestInput input,
        string slug,
        string title,
        MyTelegram.Schema.IInputDocument? document,
        TVector<MyTelegram.Schema.IInputThemeSettings>? settings);

    Task<MyTelegram.Schema.ITheme> UpdateThemeAsync(
        IRequestInput input,
        string format,
        MyTelegram.Schema.IInputTheme inputTheme,
        string? slug,
        string? title,
        MyTelegram.Schema.IInputDocument? document,
        TVector<MyTelegram.Schema.IInputThemeSettings>? settings);

    Task<MyTelegram.Schema.ITheme> GetThemeAsync(
        IRequestInput input,
        string format,
        MyTelegram.Schema.IInputTheme inputTheme);

    Task<MyTelegram.Schema.Account.IThemes> GetThemesAsync(
        long userId,
        string format,
        long hash);

    Task<bool> SaveThemeAsync(
        IRequestInput input,
        MyTelegram.Schema.IInputTheme inputTheme,
        bool unsave);

    Task<bool> InstallThemeAsync(
        IRequestInput input,
        bool dark,
        MyTelegram.Schema.IInputTheme? inputTheme,
        string? format,
        MyTelegram.Schema.IBaseTheme? baseTheme);

    Task<ThemeWebPageData?> GetThemeForWebPageAsync(
        string slug,
        long selfUserId,
        CancellationToken cancellationToken = default);
}
