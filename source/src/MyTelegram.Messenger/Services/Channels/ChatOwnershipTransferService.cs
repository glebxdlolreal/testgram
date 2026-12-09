using MongoDB.Driver;
using MyTelegram.Messenger.Extensions;
using MyTelegram.Messenger.Helpers;
using MyTelegram.Messenger.Services.Caching;
using MyTelegram.Messenger.Services.Premium;
using MyTelegram.Messenger.Services.TwoFactor;

namespace MyTelegram.Messenger.Services.Channels;

/// <summary>
/// Shared implementation of channel/supergroup/chat ownership transfer
/// (<c>channels.editCreator</c>, <c>messages.editChatCreator</c>) and future-creator lookup
/// (<c>channels.getFutureCreatorAfterLeave</c>, <c>messages.getFutureChatCreatorAfterLeave</c>).
/// See https://corefork.telegram.org/method/channels.editCreator
/// </summary>
public interface IChatOwnershipTransferService
{
    Task<IUpdates> TransferOwnershipAsync(
        IRequestInput input,
        long channelId,
        IInputUser targetInputUser,
        IInputCheckPasswordSRP password);

    Task<IUser> GetFutureCreatorAfterLeaveAsync(
        IRequestInput input,
        long channelId);

    Task<long> ResolvePeerToChannelIdAsync(
        IRequestInput input,
        IInputPeer? inputPeer);
}

public sealed class ChatOwnershipTransferService(
    IChannelAppService channelAppService,
    IUserAppService userAppService,
    IAccessHashHelper2 accessHashHelper2,
    IFromMessagePeerResolver fromMessagePeerResolver,
    IQueryProcessor queryProcessor,
    IPremiumLimitGuard premiumLimitGuard,
    ITwoFactorService twoFactorService,
    ICommandBus commandBus,
    IEventBus eventBus,
    IChatConverterService chatConverterService,
    IUserConverterService userConverterService,
    IObjectMessageSender objectMessageSender,
    IMongoDatabase mongoDatabase)
    : IChatOwnershipTransferService, ITransientDependency
{
    public async Task<long> ResolvePeerToChannelIdAsync(IRequestInput input, IInputPeer? inputPeer)
    {
        if (inputPeer == null || inputPeer is TInputPeerEmpty)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        switch (inputPeer)
        {
            case TInputPeerChannel inputPeerChannel:
                await accessHashHelper2.CheckAccessHashAsync(input, inputPeerChannel);
                return inputPeerChannel.ChannelId;

            case TInputPeerChannelFromMessage fromMessage:
                return await fromMessagePeerResolver.ResolveChannelIdAsync(
                    input,
                    fromMessage.Peer,
                    fromMessage.MsgId,
                    fromMessage.ChannelId);

            case TInputPeerChat inputPeerChat:
                if (inputPeerChat.ChatId <= 0)
                {
                    RpcErrors.RpcErrors400.ChatIdInvalid.ThrowRpcError();
                }

                return inputPeerChat.ChatId;

            default:
                RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
                return 0;
        }
    }

    public async Task<IUpdates> TransferOwnershipAsync(
        IRequestInput input,
        long channelId,
        IInputUser targetInputUser,
        IInputCheckPasswordSRP password)
    {
        var channel = await channelAppService.GetAsync((long?)channelId);
        if (channel == null)
        {
            RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
            return null!;
        }

        if (channel.IsDeleted)
        {
            RpcErrors.RpcErrors400.ChannelPrivate.ThrowRpcError();
        }

        if (channel.IsMonoforum)
        {
            RpcErrors.RpcErrors400.ChannelMonoforumUnsupported.ThrowRpcError();
        }

        if (channel.CreatorId != input.UserId)
        {
            RpcErrors.RpcErrors400.ChatAdminRequired.ThrowRpcError();
        }

        var targetUserId = await ResolveTargetUserIdAsync(input, targetInputUser);

        if (targetUserId == input.UserId || targetUserId == channel.CreatorId)
        {
            RpcErrors.RpcErrors400.ChatNotModified.ThrowRpcError();
        }

        var targetUser = await userAppService.GetAsync((long?)targetUserId);
        if (targetUser == null)
        {
            RpcErrors.RpcErrors400.UserIdInvalid.ThrowRpcError();
            return null!;
        }

        if (targetUser.IsDeleted == true)
        {
            RpcErrors.RpcErrors400.InputUserDeactivated.ThrowRpcError();
        }

        if (targetUser.Bot)
        {
            RpcErrors.RpcErrors400.UserIdInvalid.ThrowRpcError();
        }

        // Verify target user is an active participant in the channel/supergroup.
        var member = await queryProcessor.ProcessAsync(new GetChannelMemberByUserIdQuery(channelId, targetUserId));
        if (member == null || member.Left || member.Kicked)
        {
            RpcErrors.RpcErrors400.UserNotParticipant.ThrowRpcError();
        }

        // Public channels count against the recipient's channels_public_limit.
        var isPublic = !string.IsNullOrEmpty(channel.UserName) ||
                       channel.Usernames?.Any(u => u.Active) == true;
        if (isPublic)
        {
            await premiumLimitGuard.EnsureCanOwnPublicChannelAsync(targetUserId);
        }

        // 2FA verification (mandatory per Telegram protocol). Checking password state before SRP
        // proof also supports the client pre-check flow with inputCheckPasswordEmpty.
        var passwordDoc = await twoFactorService.GetPasswordAsync(input.UserId);
        if (passwordDoc == null || passwordDoc.PasswordHash == null || passwordDoc.PasswordHash.Length == 0)
        {
            RpcErrors.RpcErrors400.PasswordMissing.ThrowRpcError();
        }

        if (password is not TInputCheckPasswordSRP srp)
        {
            RpcErrors.RpcErrors400.PasswordHashInvalid.ThrowRpcError();
            return null!;
        }

        var srpValid = await twoFactorService.VerifySrpAsync(input.UserId, srp.SrpId, srp.A.ToArray(), srp.M1.ToArray());
        if (!srpValid)
        {
            RpcErrors.RpcErrors400.PasswordHashInvalid.ThrowRpcError();
        }

        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var existingTargetAdmin = channel.AdminList.FirstOrDefault(p => p.UserId == targetUserId);
        var existingTargetRank = existingTargetAdmin?.Rank ?? member?.Rank ?? string.Empty;
        var prevParticipant = BuildAdminLogParticipant(channel, member, existingTargetAdmin, targetUserId, now);

        var requestInfo = input.ToRequestInfo();
        var editCreatorCommand = new EditChannelCreatorCommand(
            ChannelId.Create(channelId),
            requestInfo,
            targetUserId,
            existingTargetRank,
            now);
        await commandBus.PublishAsync(editCreatorCommand);

        // Ensure the new owner's ChannelMemberReadModel reflects full creator admin rights.
        var creatorRightsFlags = ChatAdminRights.GetCreatorRights().GetFlags().ToInt32();
        var editMemberAdminCommand = new EditChannelAdminCommand2(
            ChannelMemberId.Create(channelId, targetUserId),
            requestInfo with { RequestId = Guid.NewGuid() },
            channelId,
            targetUserId,
            creatorRightsFlags,
            existingTargetRank);
        await commandBus.PublishAsync(editMemberAdminCommand);

        var newParticipant = new TChannelParticipantCreator
        {
            UserId = targetUserId,
            AdminRights = ChatAdminRights.GetCreatorRights().ToChatAdminRights(),
            Rank = string.IsNullOrEmpty(existingTargetRank) ? null : existingTargetRank
        };
        await AdminLogHelper.LogEditAdmin(mongoDatabase, channelId, input.UserId, prevParticipant, newParticipant);

        channelAppService.InvalidateCache(channelId);
        await eventBus.PublishAsync(new ChannelCacheInvalidatedEvent(channelId));

        var updatedChannel = await chatConverterService.GetChannelAsync(input, channelId, false, false, input.Layer);
        var usersList = await userConverterService.GetUserListAsync(input, [input.UserId, targetUserId], layer: input.Layer);

        var updateChannel = new TUpdateChannel { ChannelId = channelId };
        var responseUpdates = new TUpdates
        {
            Updates = new TVector<IUpdate>(updateChannel),
            Chats = new TVector<IChat>(updatedChannel),
            Users = new TVector<IUser>(usersList.Cast<IUser>()),
            Date = now,
            Seq = 0
        };

        // Push to caller's other sessions.
        await objectMessageSender.PushMessageToPeerAsync(
            new Peer(PeerType.User, input.UserId),
            responseUpdates,
            excludeAuthKeyId: input.PermAuthKeyId);

        // Push bare updateChannel to channel members (each recipient refreshes with its own access_hash).
        var broadcastUpdates = new TUpdates
        {
            Updates = new TVector<IUpdate>(updateChannel),
            Chats = new TVector<IChat>(),
            Users = new TVector<IUser>(),
            Date = now,
            Seq = 0
        };
        await objectMessageSender.PushMessageToPeerAsync(
            new Peer(PeerType.Channel, channelId),
            broadcastUpdates,
            excludeUserId: input.UserId);

        return responseUpdates;
    }

    public async Task<IUser> GetFutureCreatorAfterLeaveAsync(IRequestInput input, long channelId)
    {
        var channel = await channelAppService.GetAsync((long?)channelId);
        if (channel == null)
        {
            RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
            return null!;
        }

        if (channel.IsDeleted)
        {
            RpcErrors.RpcErrors400.ChannelPrivate.ThrowRpcError();
        }

        if (channel.CreatorId != input.UserId)
        {
            RpcErrors.RpcErrors400.ChatAdminRequired.ThrowRpcError();
        }

        var futureCreatorUserId = await queryProcessor.ProcessAsync(
            new GetFutureCreatorAfterLeaveQuery(channelId, input.UserId));

        if (!futureCreatorUserId.HasValue || futureCreatorUserId.Value <= 0)
        {
            return new TUserEmpty { Id = 0 };
        }

        var futureCreatorUser = await userAppService.GetAsync((long?)futureCreatorUserId.Value);
        if (futureCreatorUser == null || futureCreatorUser.IsDeleted == true || futureCreatorUser.Bot)
        {
            return new TUserEmpty { Id = 0 };
        }

        return await userConverterService.GetUserAsync(input, futureCreatorUserId.Value, layer: input.Layer);
    }

    private async Task<long> ResolveTargetUserIdAsync(IRequestInput input, IInputUser? inputUser)
    {
        switch (inputUser)
        {
            case TInputUserSelf:
                return input.UserId;

            case TInputUser user:
                if (user.UserId <= 0)
                {
                    RpcErrors.RpcErrors400.UserIdInvalid.ThrowRpcError();
                }

                await accessHashHelper2.CheckAccessHashAsync(input, user);
                return user.UserId;

            case TInputUserFromMessage fromMessage:
                return await fromMessagePeerResolver.ResolveUserIdAsync(
                    input,
                    fromMessage.Peer,
                    fromMessage.MsgId,
                    fromMessage.UserId);

            default:
                RpcErrors.RpcErrors400.UserIdInvalid.ThrowRpcError();
                return 0;
        }
    }

    private static MyTelegram.Schema.IChannelParticipant BuildAdminLogParticipant(
        IChannelReadModel channel,
        IChannelMemberReadModel? member,
        ChatAdmin? existingAdmin,
        long targetUserId,
        int now)
    {
        if (existingAdmin != null)
        {
            return new TChannelParticipantAdmin
            {
                UserId = targetUserId,
                PromotedBy = existingAdmin.PromotedBy,
                CanEdit = existingAdmin.CanEdit,
                Date = member?.Date ?? now,
                AdminRights = existingAdmin.AdminRights.ToChatAdminRights(),
                Rank = string.IsNullOrEmpty(existingAdmin.Rank) ? null : existingAdmin.Rank
            };
        }

        return new MyTelegram.Schema.TChannelParticipant
        {
            UserId = targetUserId,
            Date = member?.Date ?? now
        };
    }
}
