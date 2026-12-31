using MyTelegram.Messenger.Services.Hashing;
using MyTelegram.Messenger.Services;
using MyTelegram.Messenger.Services.Takeout;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>
/// Returns the current user dialog list.
/// Possible errors
/// Code Type Description
/// 400 CHAT_NOT_MODIFIED No changes were made to chat information because the new information you passed is identical to the current information.
/// 403 CHAT_WRITE_FORBIDDEN You can't write in this chat.
/// 400 FOLDER_ID_INVALID Invalid folder ID.
/// 400 OFFSET_PEER_ID_INVALID The provided offset peer is invalid.
/// 400 PINNED_DIALOGS_TOO_MUCH Too many pinned dialogs.
/// 400 TAKEOUT_INVALID The specified takeout ID is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.getDialogs"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
///
/// <para>An absent <c>folder_id</c> means the main list, exactly as <c>folder_id = 0</c> does — measured against
/// the live service, whose two answers are identical and whose archived chats appear only under
/// <c>folder_id = 1</c>. A pinned archive is prepended as a <c>dialogFolder</c>; an unpinned one is not
/// announced at all, again matching what the live service sends.</para>
/// </remarks>
internal sealed class GetDialogsHandler(
    IDialogAppService dialogAppService,
    IPeerHelper peerHelper,
    IArchiveFolderService archiveFolderService,
    IDialogConverterService dialogConverterService,
    IChatConverterService chatConverterService,
    ITakeoutSessionResolver? takeoutSessionResolver = null, Services.Communities.CommunityService? communities = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestGetDialogs, MyTelegram.Schema.Messages.IDialogs>
{
    private const int MaxDialogsLimit = 100;

    protected override async Task<IDialogs> HandleCoreAsync(IRequestInput input, RequestGetDialogs obj)
    {
        if (obj.FolderId.HasValue && obj.FolderId is not (0 or MyTelegramConsts.ArchiveFolderId))
        {
            RpcErrors.RpcErrors400.FolderIdInvalid.ThrowRpcError();
        }

        var userId = input.UserId;
        var offsetPeer = peerHelper.GetPeer(obj.OffsetPeer, userId);
        bool? pinned = null;
        if (obj.ExcludePinned)
        {
            pinned = false;
        }

        var takeout = TakeoutContext.CurrentSession ??
                      (takeoutSessionResolver != null ? await takeoutSessionResolver.ResolveAsync(input) : null);
        var range = MessageRangeContext.CurrentRange;
        var limit = obj.Limit is <= 0 or > MaxDialogsLimit ? MaxDialogsLimit : obj.Limit;

        var getDialogOutput = await dialogAppService.GetDialogsAsync(new GetDialogInput
        {
            FolderId = obj.FolderId,
            Limit = limit,
            Pinned = pinned,
            OwnerId = userId,
            OffsetPeer = offsetPeer,
            OffsetDate = obj.OffsetDate,
            OffsetId = obj.OffsetId,
            IncludeAllFolders = takeout != null && !obj.FolderId.HasValue,
            RangeMinId = range?.MinId ?? 0,
            RangeMaxId = range?.MaxId ?? 0,
            FilterByTakeoutFlags = takeout is { HasAnyMessageTypeFilter: true },
            AllowUsers = takeout?.MessageUsers ?? false,
            AllowChats = takeout?.MessageChats ?? false,
            AllowMegagroups = takeout?.MessageMegagroups ?? false,
            AllowChannels = takeout?.MessageChannels ?? false
        });
        var dialogs = dialogConverterService.ToDialogs(input, getDialogOutput);
        var responseChats = dialogs switch
        {
            TDialogs all => all.Chats,
            TDialogsSlice slice => slice.Chats,
            _ => new TVector<IChat>()
        };
        await chatConverterService.ApplyChannelDecorationsAsync(input, responseChats);

        var isFirstPage = obj.OffsetDate == 0 &&
                          obj.OffsetId == 0 &&
                          (offsetPeer == null || offsetPeer.PeerType == PeerType.Empty);
        if (takeout == null && isFirstPage && (obj.FolderId ?? 0) == 0 && !obj.ExcludePinned)
        {
            var archive = await archiveFolderService.GetPinnedArchiveDialogAsync(userId);
            if (archive != null)
            {
                switch (dialogs)
                {
                    case TDialogs allDialogs:
                        allDialogs.Dialogs.Insert(0, archive);
                        break;
                    case TDialogsSlice slice:
                        slice.Dialogs.Insert(0, archive);
                        slice.Count++;
                        break;
                }
            }
        }

        if (communities != null && input.Layer >= 228 && takeout == null)
        {
            if (dialogs is TDialogs all) await communities.AddDialogsAsync(input, all.Dialogs, all.Chats, all.Users);
            if (dialogs is TDialogsSlice page) await communities.AddDialogsAsync(input, page.Dialogs, page.Chats, page.Users);
        }

        if (obj.Hash != 0)
        {
            switch (dialogs)
            {
                case TDialogs full when DialogHash(full.Dialogs) == obj.Hash:
                    return new TDialogsNotModified { Count = full.Dialogs.Count };
                case TDialogsSlice slice when DialogHash(slice.Dialogs) == obj.Hash:
                    return new TDialogsNotModified { Count = slice.Count };
            }
        }

        return dialogs;
    }

    private static long DialogHash(IEnumerable<IDialog> dialogs)
    {
        var hash = 0UL;
        foreach (var dialog in dialogs)
        {
            var id = dialog switch
            {
                TDialog chat => chat.Peer.ToPeerId(),
                TDialogFolder folder => folder.Folder.Id,
                TDialogCommunity community => community.CommunityId,
                _ => null
            };
            if (!id.HasValue)
            {
                return 0;
            }

            hash = VectorHashHelper.Mix(hash, id.Value);
        }

        return (long)hash;
    }
}
