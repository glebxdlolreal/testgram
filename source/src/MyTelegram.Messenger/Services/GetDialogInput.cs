namespace MyTelegram.Messenger.Services;

public class GetDialogInput : GetPagedListInput
{
    public int? FolderId { get; set; }

    public int OffsetDate { get; set; }

    public Peer? OffsetPeer { get; set; }

    public long OwnerId { get; set; }

    public List<long>? PeerIdList { get; set; }
    public bool? Pinned { get; set; }

    /// <summary>
    /// When true (takeout export with no explicit <c>folder_id</c>), includes dialogs from all folders
    /// (both main and archived) as plain dialogs without inserting a <c>dialogFolder</c>.
    /// </summary>
    public bool IncludeAllFolders { get; set; }

    /// <summary>Inclusive lower bound from <c>invokeWithMessagesRange</c>.</summary>
    public int RangeMinId { get; set; }

    /// <summary>Inclusive upper bound from <c>invokeWithMessagesRange</c>.</summary>
    public int RangeMaxId { get; set; }

    /// <summary>True when takeout session flags explicitly restrict exported chat categories.</summary>
    public bool FilterByTakeoutFlags { get; set; }
    public bool AllowUsers { get; set; }
    public bool AllowChats { get; set; }
    public bool AllowMegagroups { get; set; }
    public bool AllowChannels { get; set; }
}
