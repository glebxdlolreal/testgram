namespace MyTelegram.Messenger.Services.Channels;

internal static class DiscussionAccess
{
    // A group without its own username can still host public comments. Check both
    // ends of the link so a stale group record cannot grant access after unlinking.
    internal static async Task<bool> IsPublicDiscussionAsync(
        this IChannelAppService channels, IChannelReadModel group)
    {
        if (group.Broadcast || !group.MegaGroup || group.IsDeleted || group.IsMonoforum ||
            group.LinkedChatId is not > 0)
        {
            return false;
        }

        var source = await channels.GetAsync((long?)group.LinkedChatId.Value);
        return source is { Broadcast: true, IsDeleted: false } &&
               source.LinkedChatId == group.ChannelId && !string.IsNullOrEmpty(source.UserName);
    }
}
