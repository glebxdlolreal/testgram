namespace MyTelegram.Messenger.Services.Stories;

internal static class StoryViewerWindow
{
    public static bool Expired(StoryDocument story, long now, IStoryConfigProvider? config) =>
        story.OwnerPeerType == StoryHelper.PeerTypeUser &&
        now >= story.ExpireDate + Math.Max(0, config?.GetInt("story_viewers_expire_period", 86400) ?? 86400);
}
