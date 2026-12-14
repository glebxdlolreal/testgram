using MyTelegram.Messenger.Services.SecretChat;
using MongoDB.Driver;
using MyTelegram.Schema.Updates;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Updates;
/// <summary>
/// Returns a current state of updates.
/// <para><c>See <a href="https://corefork.telegram.org/method/updates.getState"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✔] [Anonymous ✖]
/// </remarks>
internal sealed class GetStateHandler(IPtsHelper ptsHelper, ISecretChatMessageStore secretChatMessageStore, MyTelegram.Messenger.Services.Bots.IBotQtsCounter botQtsCounter, IQueryProcessor? queries = null, IMongoDatabase? database = null) : RpcResultObjectHandler<MyTelegram.Schema.Updates.RequestGetState, MyTelegram.Schema.Updates.IState>
{
    protected override async Task<IState> HandleCoreAsync(IRequestInput input, RequestGetState obj)
    {
        if (input.UserId == 0)
        {
            RpcErrors.RpcErrors403.UserInvalid.ThrowRpcError();

        }

        var cacheItem = await ptsHelper.GetPtsForUserAsync(input.UserId);
        var persisted = queries == null ? null : await queries.ProcessAsync(new GetPtsByPeerIdQuery(input.UserId));
        var qts = await secretChatMessageStore.GetHighestQtsAsync(input.UserId, input.PermAuthKeyId);
        if (await botQtsCounter.GetAsync(input.UserId) > 0 && database != null)
            qts = await PublishedUpdates.HighestAsync(database, input.UserId, bot: true);
        var pts = persisted?.Pts ?? cacheItem.Pts;
        if (database != null) pts = await PublishedUpdates.HighestAsync(database, input.UserId, bot: false, pts);
        var state = new TState
        {
            Date = CurrentDate,
            Pts = Math.Max(MyTelegramConsts.PtsInitId, pts),
            Qts = qts,
            Seq = Math.Max(1, persisted?.Seq ?? cacheItem.Seq),
            UnreadCount = Math.Max(0, persisted?.UnreadCount ?? cacheItem.UnreadCount)
        };
        return state;
    }
}