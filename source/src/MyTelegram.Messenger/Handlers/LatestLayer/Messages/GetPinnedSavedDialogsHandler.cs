namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>
/// Get pinned <a href="https://corefork.telegram.org/api/saved-messages">saved dialogs, see here »</a> for more info.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.getPinnedSavedDialogs"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetPinnedSavedDialogsHandler(
    IQueryProcessor queryProcessor,
    IMessageAppService messageAppService,
    IGetHistoryConverterService getHistoryConverterService,
    ISavedDialogAppService savedDialogAppService) : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestGetPinnedSavedDialogs, MyTelegram.Schema.Messages.ISavedDialogs>
{
    protected override async Task<MyTelegram.Schema.Messages.ISavedDialogs> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Messages.RequestGetPinnedSavedDialogs obj)
    {
        var pinned = await savedDialogAppService.GetPinnedSavedDialogsAsync(input.UserId);
        return await GetSavedDialogsHandler.BuildSavedDialogsResponseAsync(
            input,
            pinned,
            pinned.Count,
            asSlice: false,
            queryProcessor,
            messageAppService,
            getHistoryConverterService);
    }
}
