using MyTelegram.Messenger.Services.Profile;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Account;

/// <summary>
/// Changes the main profile tab of the current user, see <a href="https://corefork.telegram.org/api/profile#tabs">here »</a> for more info.
/// <para><c>See <a href="https://corefork.telegram.org/method/account.setMainProfileTab"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// Layer 223: account.setMainProfileTab#5dee78b0 tab:ProfileTab = Bool;
/// </remarks>
internal sealed class SetMainProfileTabHandler(ICommandBus commandBus)
    : RpcResultObjectHandler<MyTelegram.Schema.Account.RequestSetMainProfileTab, IBool>, IObjectHandler
{
    protected override async Task<IBool> HandleCoreAsync(IRequestInput input,
        MyTelegram.Schema.Account.RequestSetMainProfileTab obj)
    {
        var tabName = ProfileTabHelper.ToTabName(obj.Tab);
        if (tabName == null)
        {
            RpcErrors.RpcErrors400.InputConstructorInvalid.ThrowRpcError();
        }

        var command = new MyTelegram.Domain.Aggregates.User.SetMainProfileTabCommand(
            UserId.Create(input.UserId),
            input.ToRequestInfo(),
            tabName);
        await commandBus.PublishAsync(command);

        return null!;
    }
}
