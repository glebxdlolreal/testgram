using MyTelegram.Schema;

namespace MyTelegram.Messenger.Services.WebPages;

/// <summary>
/// Collects every user and channel ID referenced inside a <see cref="TWebPage"/> (stories,
/// unique Star Gifts, gift auctions) so responses (<c>messages.webPage</c>,
/// <c>messages.webPagePreview</c>, <c>messages.messages</c>, real-time <c>updates</c>) and
/// <see cref="MessagePeerReferences"/> always include the backing <c>users</c> and <c>chats</c>.
/// </summary>
public static class WebPagePeerCollector
{
    public static (HashSet<long> UserIds, HashSet<long> ChannelIds) Collect(MyTelegram.Schema.IWebPage? webPage)
    {
        var userIds = new HashSet<long>();
        var channelIds = new HashSet<long>();
        CollectInto(webPage, userIds, channelIds);
        return (userIds, channelIds);
    }

    public static void CollectInto(IMessageMedia? media, ISet<long> userIds, ISet<long> channelIds)
    {
        if (media is TMessageMediaWebPage webPageMedia)
        {
            CollectInto(webPageMedia.Webpage, userIds, channelIds);
        }
    }

    public static void CollectInto(MyTelegram.Schema.IWebPage? webPage, ISet<long> userIds, ISet<long> channelIds)
    {
        if (webPage is not Schema.TWebPage { Attributes.Count: > 0 } page)
        {
            return;
        }

        foreach (var attribute in page.Attributes)
        {
            switch (attribute)
            {
                case TWebPageAttributeStory storyAttr:
                    AddPeer(storyAttr.Peer, userIds, channelIds);
                    if (storyAttr.Story is TStoryItem storyItem)
                    {
                        AddPeer(storyItem.FromId, userIds, channelIds);
                        AddPeer(storyItem.FwdFrom?.From, userIds, channelIds);
                        if (storyItem.Entities != null)
                        {
                            foreach (var mention in storyItem.Entities.OfType<TMessageEntityMentionName>())
                            {
                                if (mention.UserId > 0)
                                {
                                    userIds.Add(mention.UserId);
                                }
                            }
                        }

                        if (storyItem.MediaAreas != null)
                        {
                            foreach (var channelPost in storyItem.MediaAreas.OfType<TMediaAreaChannelPost>())
                            {
                                if (channelPost.ChannelId > 0)
                                {
                                    channelIds.Add(channelPost.ChannelId);
                                }
                            }
                        }
                    }
                    break;

                case TWebPageAttributeUniqueStarGift uniqueGiftAttr
                    when uniqueGiftAttr.Gift is TStarGiftUnique uniqueGift:
                    AddPeer(uniqueGift.OwnerId, userIds, channelIds);
                    AddPeer(uniqueGift.HostId, userIds, channelIds);
                    AddPeer(uniqueGift.ThemePeer, userIds, channelIds);
                    AddPeer(uniqueGift.ReleasedBy, userIds, channelIds);
                    if (uniqueGift.Attributes != null)
                    {
                        foreach (var orig in uniqueGift.Attributes.OfType<TStarGiftAttributeOriginalDetails>())
                        {
                            AddPeer(orig.SenderId, userIds, channelIds);
                            AddPeer(orig.RecipientId, userIds, channelIds);
                        }
                    }
                    break;

                case TWebPageAttributeStarGiftAuction auctionAttr
                    when auctionAttr.Gift is TStarGift auctionGift:
                    AddPeer(auctionGift.ReleasedBy, userIds, channelIds);
                    break;
            }
        }
    }

    public static bool ReferencesUser(IMessageMedia? media, long userId)
    {
        if (userId <= 0 || media is not TMessageMediaWebPage { Webpage: Schema.TWebPage { Attributes.Count: > 0 } })
        {
            return false;
        }

        var (userIds, _) = Collect(((TMessageMediaWebPage)media).Webpage);
        return userIds.Contains(userId);
    }

    public static bool ReferencesChannel(IMessageMedia? media, long channelId)
    {
        if (channelId <= 0 || media is not TMessageMediaWebPage { Webpage: Schema.TWebPage { Attributes.Count: > 0 } })
        {
            return false;
        }

        var (_, channelIds) = Collect(((TMessageMediaWebPage)media).Webpage);
        return channelIds.Contains(channelId);
    }

    private static void AddPeer(IPeer? peer, ISet<long> userIds, ISet<long> channelIds)
    {
        switch (peer)
        {
            case TPeerUser u when u.UserId > 0:
                userIds.Add(u.UserId);
                break;
            case TPeerChannel ch when ch.ChannelId > 0:
                channelIds.Add(ch.ChannelId);
                break;
        }
    }
}
