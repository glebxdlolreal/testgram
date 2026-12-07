using MyTelegram.Messenger.Services.Profile;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Account;

/// <summary>
/// Adds or removes a song from the current user's profile <a href="https://corefork.telegram.org/api/profile#music">see here »</a> for more info on the music tab of the profile page.
/// Possible errors
/// Code Type Description
/// 400 DOCUMENT_INVALID The specified document is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/account.saveMusic"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class SaveMusicHandler(ISavedMusicService savedMusicService)
    : RpcResultObjectHandler<MyTelegram.Schema.Account.RequestSaveMusic, IBool>, IObjectHandler
{
    protected override async Task<IBool> HandleCoreAsync(IRequestInput input,
        MyTelegram.Schema.Account.RequestSaveMusic obj)
    {
        if (obj.Id is not TInputDocument inputDoc || inputDoc.Id == 0)
        {
            RpcErrors.RpcErrors400.DocumentInvalid.ThrowRpcError();
            return null!;
        }

        long? afterDocumentId = obj.AfterId switch
        {
            TInputDocument afterDoc when afterDoc.Id != 0 => afterDoc.Id,
            TInputDocument => 0L,
            _ => null
        };

        var saved = await savedMusicService.SaveAsync(
            input,
            inputDoc.Id,
            inputDoc.AccessHash,
            afterDocumentId,
            obj.Unsave);

        return saved ? new TBoolTrue() : new TBoolFalse();
    }
}
