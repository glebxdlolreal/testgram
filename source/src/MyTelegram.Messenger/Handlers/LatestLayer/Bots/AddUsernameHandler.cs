using MongoDB.Driver;
using MyTelegram.Messenger.Services.Fragment;
using MyTelegram.Messenger.Services.Bots;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Bots;

/// <summary>See https://corefork.telegram.org/method/bots.addUsername</summary>
internal sealed class AddUsernameHandler(IOwnedBotResolver bots, ICommandBus commands, IMongoDatabase database,
    IFragmentCollectibleCatalog catalog, IAppConfigHelper config)
    : RpcResultObjectHandler<Schema.Bots.RequestAddUsername, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(IRequestInput input, Schema.Bots.RequestAddUsername obj)
    {
        var bot = await bots.GetOwnedBotAsync(input, obj.Bot);
        var peer = new Peer(PeerType.User, bot.UserId);
        var current = UsernameListEditor.Effective(bot.Usernames.ToUsernameItems(), bot.UserName);
        var name = await CheckUsernameHandler.EnsureAvailableAsync(obj.Username, database, catalog, config);
        var updated = UsernameListEditor.AddBotAlias(current, name, config.GetInt32Value("bot_additional_usernames_limit", 0));
        var id = UserNameId.Create(name.ToLowerInvariant());
        await commands.PublishAsync(new CreateUserNameCommand(id, peer, name, CurrentDate, true));
        try
        {
            await commands.PublishAsync(new SetUsernamesCommand(UserId.Create(bot.UserId), input.ToRequestInfo(), updated, current));
        }
        catch (RpcException)
        {
            await commands.PublishAsync(new DeleteUserNameCommand(id, peer));
            throw;
        }
        return new TBoolTrue();
    }
}
