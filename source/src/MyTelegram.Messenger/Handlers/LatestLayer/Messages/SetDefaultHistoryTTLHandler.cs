using MyTelegram.Messenger.Services.HistoryTTL;
using MyTelegram.Schema;
using MyTelegram.Schema.Messages;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>
/// Changes the default value of the Time-To-Live setting, applied to all new chats.
/// Possible errors
/// Code Type Description
/// 400 TTL_PERIOD_INVALID The specified TTL period is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.setDefaultHistoryTTL"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class SetDefaultHistoryTTLHandler(
    IUserDefaultHistoryTtlStore defaultHistoryTtlStore)
    : RpcResultObjectHandler<RequestSetDefaultHistoryTTL, IBool>
{
    public const int MaxTtlPeriodSeconds = 31536000;

    protected override async Task<IBool> HandleCoreAsync(
        IRequestInput input,
        RequestSetDefaultHistoryTTL obj)
    {
        if (obj.Period < 0 || obj.Period > MaxTtlPeriodSeconds)
        {
            RpcErrors.RpcErrors400.TtlPeriodInvalid.ThrowRpcError();
        }

        await defaultHistoryTtlStore.SetAsync(input.UserId, obj.Period);
        return new TBoolTrue();
    }
}
