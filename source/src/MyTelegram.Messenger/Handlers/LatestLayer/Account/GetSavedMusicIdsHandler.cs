using MyTelegram.Messenger.Services.Profile;
using MyTelegram.Schema.Account;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Account;

/// <summary>
/// Fetch the full list of only the IDs of <a href="https://corefork.telegram.org/api/profile#music">songs currently added to the profile, see here »</a> for more info.
/// <para><c>See <a href="https://corefork.telegram.org/method/account.getSavedMusicIds"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetSavedMusicIdsHandler(ISavedMusicService savedMusicService)
    : RpcResultObjectHandler<MyTelegram.Schema.Account.RequestGetSavedMusicIds, MyTelegram.Schema.Account.ISavedMusicIds>,
        IObjectHandler
{
    protected override async Task<MyTelegram.Schema.Account.ISavedMusicIds> HandleCoreAsync(IRequestInput input,
        MyTelegram.Schema.Account.RequestGetSavedMusicIds obj)
    {
        var sortedIds = await savedMusicService.GetIdsSortedAsync(input.UserId);
        var hash = VectorHashHelper.ComputeHash(sortedIds);

        if (obj.Hash != 0 && obj.Hash == hash)
        {
            return new TSavedMusicIdsNotModified();
        }

        return new TSavedMusicIds
        {
            Ids = new TVector<long>(sortedIds)
        };
    }
}
