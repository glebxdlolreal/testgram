using MongoDB.Driver;
using MyTelegram.Messenger.Services.Phone;
using MyTelegram.Schema;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Phone;
/// <summary>
/// Create and optionally join a new conference call.
/// <para><c>See <a href="https://corefork.telegram.org/method/phone.createConferenceCall"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class CreateConferenceCallHandler(
    IIdGenerator idGenerator,
    IMongoDatabase mongoDatabase,
    IPeerHelper peerHelper,
    IGroupCallMediaServer mediaServer,
    ILogger<CreateConferenceCallHandler> logger,
    IOptionsMonitor<MyTelegramMessengerServerOptions>? serverOptions = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Phone.RequestCreateConferenceCall, MyTelegram.Schema.IUpdates>
{
    private readonly IMongoCollection<GroupCallDocument> _groupCallCollection =
        mongoDatabase.GetCollection<GroupCallDocument>("group_calls");

    protected override async Task<MyTelegram.Schema.IUpdates> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Phone.RequestCreateConferenceCall obj)
    {
        var existing = await _groupCallCollection
            .Find(g => g.CreatorId == input.UserId && g.RandomId == obj.RandomId && g.Conference)
            .FirstOrDefaultAsync();
        if (existing != null)
        {
            return GroupCallStateHelper.Updates(GroupCallStateHelper.CreateCallUpdate(existing, input.UserId, peerHelper));
        }

        if (obj.Join)
        {
            GroupCallStateHelper.ValidateConferenceJoinMaterial(obj.PublicKey, obj.Block);
        }

        var callId = await idGenerator.NextIdAsync(IdType.MessageId, input.UserId);
        var call = new GroupCallDocument
        {
            Id = callId,
            CallId = callId,
            AccessHash = GroupCallStateHelper.CreateAccessHash(),
            RandomId = obj.RandomId,
            PeerId = input.UserId,
            PeerType = (int)PeerType.User,
            CreatorId = input.UserId,
            Conference = true,
            InviteHash = GroupCallStateHelper.CreateInviteHash(),
            Date = GroupCallStateHelper.CurrentDate()
        };
        call.InviteLink = TelegramDeepLinkHelper.GetConferenceCallLink(call.InviteHash, serverOptions?.CurrentValue.JoinChatDomain);

        GroupCallParticipantDoc? participant = null;
        GroupCallMediaJoinResult? media = null;
        if (obj.Join)
        {
            var ssrc = GroupCallStateHelper.CreateParticipantSource(obj.Params?.Data, call, input.UserId);
            if (mediaServer.IsConfigured)
            {
                media = await GroupCallMediaAllocation.AllocateAsync(
                    mediaServer,
                    logger,
                    call.CallId,
                    GroupCallMediaAllocation.CallKey(input.UserId),
                    obj.Params?.Data);
            }

            participant = new GroupCallParticipantDoc
            {
                UserId = input.UserId,
                PeerId = input.UserId,
                PeerType = (int)PeerType.User,
                Source = ssrc,
                Muted = obj.Muted,
                VideoStopped = obj.VideoStopped,
                Date = call.Date,
                ParamsJson = obj.Params?.Data,
                VideoEndpoint = media?.Endpoint,
                PublicKey = obj.PublicKey?.ToArray()
            };
            call.Participants.Add(participant);
            if (obj.Block is { } block)
            {
                call.ChainBlocks.Add(new GroupCallChainBlockDoc { SubChainId = 0, Block = block.ToArray() });
            }
        }

        await _groupCallCollection.InsertOneAsync(call);

        var updates = new List<IUpdate> { GroupCallStateHelper.CreateCallUpdate(call, input.UserId, peerHelper) };
        if (participant != null)
        {
            updates.Add(GroupCallStateHelper.CreateParticipantsUpdate(call, input.UserId, peerHelper, [participant], justJoined: true));
        }

        if (obj.Join && obj.Block is { } chainBlock)
        {
            updates.Add(GroupCallStateHelper.CreateChainBlocksUpdate(
                call,
                0,
                [chainBlock.ToArray()],
                call.ChainBlocks.Count(block => block.SubChainId == 0)));
        }

        if (media != null)
        {
            updates.Add(GroupCallStateHelper.CreateSfuConnectionUpdate(media));
        }

        return GroupCallStateHelper.Updates(updates.ToArray());
    }
}
