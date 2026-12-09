namespace MyTelegram.Messenger.Services.Impl;

public partial class UsernameHelper : IUsernameHelper, ITransientDependency
{
    // Starts with a letter, ends with a letter or digit, 5-32 characters, no consecutive underscores.
    // Note: does NOT reject *bot here because ResolveUsernameHandler uses IsValidUsername to resolve bots.
    [GeneratedRegex("^[a-z][a-z0-9_]{3,30}[a-z0-9]$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UsernameRegex();

    public bool IsValidUsername(string username)
    {
        if (string.IsNullOrEmpty(username) ||
            !UsernameRegex().IsMatch(username) ||
            username.Contains("__", StringComparison.Ordinal))
        {
            return false;
        }

        return true;
    }
}