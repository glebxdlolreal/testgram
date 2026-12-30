using MongoDB.Driver;
using MyTelegram.Messenger.Services.PaidMessages;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Contacts;

/// <summary>Exports a QR exemption for paid messages. See https://corefork.telegram.org/method/contacts.exportNoPaidMessagesToken</summary>
internal sealed class ExportNoPaidMessagesTokenHandler(IMongoDatabase database, IUserAppService users,
    IOptions<MyTelegramMessengerServerOptions> options)
    : RpcResultObjectHandler<RequestExportNoPaidMessagesToken, IExportedNoPaidMessagesToken>
{
    protected override async Task<IExportedNoPaidMessagesToken> HandleCoreAsync(IRequestInput input, RequestExportNoPaidMessagesToken obj)
    {
        var owner = await users.GetAsync(input.UserId);
        if (owner == null || owner.IsDeleted == true)
            RpcErrors.RpcErrors400.UserIdInvalid.ThrowRpcError();
        return await NoPaidMessagesTokens.ExportAsync(database, input.UserId, owner!.UserName,
            ExportContactTokenHandler.NormalizeDomain(options.Value.JoinChatDomain), obj.Temporary, obj.Revoke, CurrentDate);
    }
}
