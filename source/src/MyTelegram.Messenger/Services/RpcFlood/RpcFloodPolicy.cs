using MessagesApi = MyTelegram.Schema.Messages;

namespace MyTelegram.Messenger.Services.RpcFlood;

internal enum RpcGroup { Global, Send, Edit, Search }

internal static class RpcFloodPolicy
{
    public static RpcGroup? Classify(long userId, IObject request)
    {
        if (userId <= 0 || userId is >= MyTelegramConsts.BotUserInitId and <= MyTelegramConsts.ChatIdInitId)
            return null;

        while (request is IHasSubQuery wrapper)
            request = wrapper.Query;

        return request switch
        {
            TMsgsAck or TMsgsStateReq or TMsgResendReq
                or RequestPing or RequestPingDelayDisconnect or RequestDestroyAuthKey or RequestDestroySession
                or RequestHttpWait or RequestGetFutureSalts or RequestRpcDropAnswer or RequestBindTempAuthKey
                or Schema.Auth.LayerN.RequestSendCode => null,
            MessagesApi.RequestSendMessage or MessagesApi.RequestSendMedia or MessagesApi.RequestSendMultiMedia
                or MessagesApi.RequestForwardMessages or MessagesApi.LayerN.RequestForwardMessages => RpcGroup.Send,
            MessagesApi.RequestEditMessage => RpcGroup.Edit,
            MessagesApi.RequestSearch or MessagesApi.RequestSearchGlobal or Schema.Contacts.RequestSearch
                or Schema.Channels.RequestSearchPosts => RpcGroup.Search,
            _ => RpcGroup.Global
        };
    }
}
