using MyTelegram.Messenger.Services.Boosts;
using MyTelegram.Schema.Premium;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Premium;

/// <summary>
/// Obtain which peers we are currently <a href="https://corefork.telegram.org/api/boost">boosting</a>,
/// and how many <a href="https://corefork.telegram.org/api/boost">boost slots</a> we have left.
/// <para><c>See <a href="https://corefork.telegram.org/method/premium.getMyBoosts"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetMyBoostsHandler(IBoostService boostService)
    : RpcResultObjectHandler<RequestGetMyBoosts, IMyBoosts>
{
    protected override async Task<IMyBoosts> HandleCoreAsync(IRequestInput input, RequestGetMyBoosts obj)
    {
        await boostService.EnsureSubscriptionSlotsAsync(input.UserId);
        var activeSlots = await boostService.GetUserActiveSlotsAsync(input.UserId);

        return await boostService.BuildMyBoostsResponseAsync(input, activeSlots);
    }
}
