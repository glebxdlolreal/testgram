using System.Text.RegularExpressions;
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.Fragment;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Bots;

/// <summary>
/// Check whether a bot username is valid and available.
/// Possible errors:
/// 400 USERNAME_INVALID The provided username is not valid.
/// 400 USERNAME_SUFFIX_MISSING Bot usernames must end with "bot".
/// 400 USERNAME_OCCUPIED The provided username is already occupied.
/// <para><c>See <a href="https://corefork.telegram.org/method/bots.checkUsername"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✔] [Anonymous ✖]
/// </remarks>
internal sealed partial class CheckUsernameHandler(
    IMongoDatabase mongoDatabase,
    IFragmentCollectibleCatalog collectibleCatalog,
    IAppConfigHelper? appConfigHelper = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Bots.RequestCheckUsername, IBool>
{
    private static readonly RpcError UsernameSuffixMissing = new(400, "USERNAME_SUFFIX_MISSING");

    [GeneratedRegex("^[a-zA-Z][a-zA-Z0-9_]{3,31}$", RegexOptions.CultureInvariant)]
    private static partial Regex ValidUsernameSyntaxRegex();

    protected override async Task<IBool> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Bots.RequestCheckUsername obj)
    {
        await EnsureAvailableAsync(obj.Username, mongoDatabase, collectibleCatalog, appConfigHelper);
        return new TBoolTrue();
    }

    internal static async Task<string> EnsureAvailableAsync(string? value, IMongoDatabase database,
        IFragmentCollectibleCatalog catalog, IAppConfigHelper? config)
    {
        var username = (value ?? string.Empty).Trim();
        if (username.Length is < 5 or > 32 || !ValidUsernameSyntaxRegex().IsMatch(username))
        {
            RpcErrors.RpcErrors400.UsernameInvalid.ThrowRpcError();
        }

        var allowedSuffixes = config?.GetStringListValue("bot_allowed_suffixes");
        if (allowedSuffixes == null || allowedSuffixes.Count == 0)
        {
            allowedSuffixes = ["bot"];
        }
        if (!allowedSuffixes.Any(s => username.EndsWith(s, StringComparison.OrdinalIgnoreCase)))
        {
            UsernameSuffixMissing.ThrowRpcError();
        }

        var lower = username.ToLowerInvariant();
        var taken = await database.GetCollection<BsonDocument>("eventflow-usernamereadmodel")
            .Find(Builders<BsonDocument>.Filter.Or(
                Builders<BsonDocument>.Filter.Eq("_id", $"username-{lower}"),
                Builders<BsonDocument>.Filter.Regex("UserName", new BsonRegularExpression($"^{Regex.Escape(lower)}$", "i"))))
            .Limit(1)
            .AnyAsync();

        if (taken)
        {
            RpcErrors.RpcErrors400.UsernameOccupied.ThrowRpcError();
        }

        if (await catalog.FindUsernameAsync(lower) != null)
        {
            RpcErrors.RpcErrors400.UsernameOccupied.ThrowRpcError();
        }

        return username;
    }
}
