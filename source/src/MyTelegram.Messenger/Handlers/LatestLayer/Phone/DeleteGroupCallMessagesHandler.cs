using MongoDB.Driver;
using MyTelegram.Messenger.Services.Phone;
using MyTelegram.Services.Services;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Phone;
/// <summary>
/// Possible errors
/// Code Type Description
/// 400 GROUPCALL_INVALID The specified group call is invalid.
/// 403 GROUPCALL_FORBIDDEN Not authorized to delete the specified messages.
/// <para><c>See <a href="https://corefork.telegram.org/method/phone.deleteGroupCallMessages"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class DeleteGroupCallMessagesHandler(
    IMongoDatabase mongoDatabase,
    IAccessHashHelper2 accessHashHelper2,
    IObjectMessageSender objectMessageSender,
    IChannelAdminRightsChecker channelAdminRightsChecker)
    : RpcResultObjectHandler<MyTelegram.Schema.Phone.RequestDeleteGroupCallMessages, MyTelegram.Schema.IUpdates>, IObjectHandler
{
    private readonly IMongoCollection<GroupCallDocument> _groupCallCollection =
        mongoDatabase.GetCollection<GroupCallDocument>("group_calls");
    private readonly IMongoCollection<GroupCallStoredMessageDocument> _messagesCollection =
        mongoDatabase.GetCollection<GroupCallStoredMessageDocument>("group_call_messages");

    protected override async Task<MyTelegram.Schema.IUpdates> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Phone.RequestDeleteGroupCallMessages obj)
    {
        var filter = GroupCallStateHelper.Filter(obj.Call, input, accessHashHelper2);
        var groupCall = await _groupCallCollection.Find(filter).FirstOrDefaultAsync();
        if (groupCall == null || !groupCall.Active)
        {
            RpcErrors.RpcErrors400.GroupcallInvalid.ThrowRpcError();
            return null!;
        }

        var canManage = await GroupCallStateHelper.CanManageCallAsync(groupCall, input.UserId, channelAdminRightsChecker);
        if (!canManage && !GroupCallStateHelper.IsJoinedByUser(groupCall, input.UserId))
        {
            RpcErrors.RpcErrors403.GroupcallForbidden.ThrowRpcError();
            return null!;
        }

        var ids = obj.Messages.ToHashSet();
        var targets = groupCall.Messages.Where(message => ids.Contains(message.Id)).ToList();
        if (!canManage)
        {
            foreach (var message in targets)
            {
                var ownsMessage =
                    (message.FromPeerType == (int)PeerType.User && message.FromPeerId == input.UserId) ||
                    (message.FromPeerType == (int)PeerType.Channel &&
                     await channelAdminRightsChecker.HasChatAdminRightAsync(message.FromPeerId, input.UserId, _ => true));
                if (!ownsMessage)
                {
                    RpcErrors.RpcErrors403.GroupcallForbidden.ThrowRpcError();
                    return null!;
                }
            }
        }

        foreach (var message in targets)
        {
            message.Deleted = true;
        }

        groupCall.Version++;
        await _groupCallCollection.ReplaceOneAsync(filter, groupCall);

        if (ids.Count > 0)
        {
            var storedFilter = Builders<GroupCallStoredMessageDocument>.Filter.And(
                Builders<GroupCallStoredMessageDocument>.Filter.Eq(m => m.CallId, groupCall.CallId),
                Builders<GroupCallStoredMessageDocument>.Filter.In(m => m.MessageId, ids));
            await _messagesCollection.UpdateManyAsync(
                storedFilter,
                Builders<GroupCallStoredMessageDocument>.Update.Set(m => m.Deleted, true));
        }

        var updates = GroupCallStateHelper.Updates(GroupCallStateHelper.CreateDeleteMessagesUpdate(groupCall, obj.Messages));
        await GroupCallStateHelper.PushUpdatesToCallSubscribersAsync(
            objectMessageSender,
            groupCall,
            updates,
            input.UserId);

        return updates;
    }
}
