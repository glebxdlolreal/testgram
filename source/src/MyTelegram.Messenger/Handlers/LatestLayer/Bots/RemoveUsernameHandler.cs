using MyTelegram.Messenger.Services.Bots;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Bots;

/// <summary>See https://corefork.telegram.org/method/bots.removeUsername</summary>
internal sealed class RemoveUsernameHandler(IOwnedBotResolver bots, ICommandBus commands)
    : RpcResultObjectHandler<Schema.Bots.RequestRemoveUsername, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(IRequestInput input, Schema.Bots.RequestRemoveUsername obj)
    {
        var bot = await bots.GetOwnedBotAsync(input, obj.Bot);
        var peer = new Peer(PeerType.User, bot.UserId);
        var current = UsernameListEditor.Effective(bot.Usernames.ToUsernameItems(), bot.UserName);
        var updated = UsernameListEditor.RemoveBotAlias(current, obj.Username);
        await commands.PublishAsync(new SetUsernamesCommand(UserId.Create(bot.UserId), input.ToRequestInfo(), updated, current));
        await commands.PublishAsync(new DeleteUserNameCommand(UserNameId.Create(obj.Username.ToLowerInvariant()), peer));
        return new TBoolTrue();
    }
}
