using MyTelegram.Messenger.Services.HistoryTTL;
using MyTelegram.Schema;
using MyTelegram.Schema.Messages;
using TDefaultHistoryTTL = MyTelegram.Schema.TDefaultHistoryTTL;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>
/// Gets the default value of the Time-To-Live setting, applied to all new chats.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.getDefaultHistoryTTL"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetDefaultHistoryTTLHandler(
    IUserDefaultHistoryTtlStore defaultHistoryTtlStore)
    : RpcResultObjectHandler<RequestGetDefaultHistoryTTL, IDefaultHistoryTTL>
{
    protected override async Task<IDefaultHistoryTTL> HandleCoreAsync(
        IRequestInput input,
        RequestGetDefaultHistoryTTL obj)
    {
        var period = await defaultHistoryTtlStore.GetAsync(input.UserId);
        return new TDefaultHistoryTTL { Period = period };
    }
}
