namespace MyTelegram;

/// <summary>
/// Hand-written RPC errors for <a href="https://corefork.telegram.org/api/themes">themes »</a>
/// that are not present in the generated <see cref="RpcErrors"/> (<c>RpcErrors.g.cs</c>).
/// Do not edit the generated file; it is regenerated and would lose manual edits.
///
/// <para>Both Telegram Desktop (<c>window_theme_editor_box.cpp</c>) and Telegram iOS/macOS
/// (<c>Themes.swift</c>) match <c>THEME_SLUG_OCCUPIED</c> literally to highlight the slug field
/// when the caller chooses a theme link that is already taken.</para>
/// </summary>
public static class ThemeExtraRpcErrors
{
    /// <summary>
    /// The specified theme slug is already in use by another theme.
    /// <code>
    /// account.createTheme
    /// account.updateTheme
    /// </code>
    /// </summary>
    public static readonly RpcError ThemeSlugOccupied = new(400, "THEME_SLUG_OCCUPIED");
}
