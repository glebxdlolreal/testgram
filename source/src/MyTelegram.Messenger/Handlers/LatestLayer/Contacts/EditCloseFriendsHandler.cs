using MongoDB.Driver;
using MyTelegram.Messenger.Services.Stories;
using MyTelegram.Schema;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Contacts;

/// <summary>
/// Edit the <a href="https://corefork.telegram.org/api/privacy">close friends list, see here »</a> for more info.
/// <para><c>See <a href="https://corefork.telegram.org/method/contacts.editCloseFriends"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// <para>
/// The request carries the complete list, so it replaces whatever was stored. The list is read back when
/// evaluating the <c>privacyValueAllowCloseFriends</c> story privacy rule and setting <c>user.close_friend</c>.
/// </para>
/// </remarks>
internal sealed class EditCloseFriendsHandler(
    IMongoDatabase mongoDatabase,
    IQueryProcessor queryProcessor,
    IObjectMessageSender objectMessageSender)
    : RpcResultObjectHandler<MyTelegram.Schema.Contacts.RequestEditCloseFriends, IBool>
{
    private readonly IMongoCollection<CloseFriendDocument> _closeFriendCollection =
        mongoDatabase.GetCollection<CloseFriendDocument>("close_friends");

    protected override async Task<IBool> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Contacts.RequestEditCloseFriends obj)
    {
        var contactIds = (await queryProcessor.ProcessAsync(new GetContactUserIdListQuery(input.UserId)))
            .ToHashSet();

        // Only existing contacts may be close friends (TDLib enforces !contact => !close_friend).
        var userIds = obj.Id?
            .Where(id => id > 0 && id != input.UserId && contactIds.Contains(id))
            .Distinct()
            .ToList() ?? [];

        var existingDoc = await _closeFriendCollection
            .Find(p => p.SelfUserId == input.UserId)
            .FirstOrDefaultAsync();
        var previousIds = existingDoc?.UserIds?.ToHashSet() ?? [];

        var doc = new CloseFriendDocument
        {
            Id = CloseFriendDocument.BuildId(input.UserId),
            SelfUserId = input.UserId,
            UserIds = userIds
        };

        await _closeFriendCollection.ReplaceOneAsync(
            p => p.SelfUserId == input.UserId,
            doc,
            new ReplaceOptions { IsUpsert = true });

        var changedIds = previousIds.SymmetricExceptWithCopy(userIds);
        if (changedIds.Count > 0)
        {
            var updates = new TVector<IUpdate>(changedIds.Select(id => (IUpdate)new TUpdateUser { UserId = id }));
            await objectMessageSender.PushMessageToPeerAsync(
                new Peer(PeerType.User, input.UserId),
                new TUpdates
                {
                    Updates = updates,
                    Users = new TVector<IUser>(),
                    Chats = new TVector<IChat>(),
                    Date = CurrentDate,
                    Seq = 0
                },
                excludeAuthKeyId: input.PermAuthKeyId);
        }

        return new TBoolTrue();
    }
}

file static class HashSetDiffExtensions
{
    public static List<long> SymmetricExceptWithCopy(this HashSet<long> previous, List<long> current)
    {
        var diff = new HashSet<long>(previous);
        diff.SymmetricExceptWith(current);
        return [.. diff];
    }
}
