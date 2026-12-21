using MongoDB.Driver;

namespace MyTelegram.Messenger.Services.Communities;

/// <summary>Service messages reference a community even after the chat has been unlinked.</summary>
public static class CommunityMessagePeers
{
    public static async Task<List<TCommunity>> LoadAsync(IMongoDatabase database, IEnumerable<long> ids)
    {
        var distinct = ids.Distinct().ToList();
        if (distinct.Count == 0) return [];
        var rows = await database.GetCollection<Community>("communities")
            .Find(Builders<Community>.Filter.In(r => r.CommunityId, distinct))
            .Project(r => new { r.CommunityId, r.Title, r.Date }).ToListAsync();
        // This peer may be shared by all channel members, so don't copy the
        // sender's privileges, access hash, or personal collapsed state.
        return rows.Select(r => new TCommunity
        {
            Id = r.CommunityId, Title = r.Title, Date = (int)r.Date, Min = true, Photo = new TChatPhotoEmpty()
        }).ToList();
    }

    internal static async Task AddAsync(IMongoDatabase database, IObject result)
    {
        (TVector<IMessage>? messages, TVector<IChat>? chats) = result switch
        {
            TChannelMessages r => (r.Messages, r.Chats),
            TMessages r => (r.Messages, r.Chats),
            TMessagesSlice r => (r.Messages, r.Chats),
            TDialogs r => (r.Messages, r.Chats),
            TDialogsSlice r => (r.Messages, r.Chats),
            TPeerDialogs r => (r.Messages, r.Chats),
            Schema.Updates.TChannelDifference r => (r.NewMessages, r.Chats),
            Schema.Updates.TChannelDifferenceTooLong r => (r.Messages, r.Chats),
            Schema.Updates.TDifference r => (r.NewMessages, r.Chats),
            Schema.Updates.TDifferenceSlice r => (r.NewMessages, r.Chats),
            _ => (null, null)
        };
        if (messages == null || chats == null) return;
        var ids = messages.OfType<TMessageService>().Select(m => m.Action).OfType<TMessageActionChangeCommunity>()
            .Select(a => a.CommunityId).OfType<long>().Where(id => chats.All(c => c.Id != id));
        chats.AddRange(await LoadAsync(database, ids));
    }
}
