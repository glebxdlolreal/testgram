using MyTelegram.Messenger.Services.HistoryTTL;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;
/// <summary>
/// Creates a new chat.
/// Possible errors
/// Code Type Description
/// 500 CHAT_ID_GENERATE_FAILED Failure while generating the chat ID.
/// 400 CHAT_INVALID Invalid chat.
/// 400 CHAT_MEMBER_ADD_FAILED Could not add participants.
/// 400 CHAT_TITLE_EMPTY No chat title provided.
/// 400 INPUT_USER_DEACTIVATED The specified user was deleted.
/// 400 TTL_PERIOD_INVALID The specified TTL period is invalid.
/// 400 USERS_TOO_FEW Not enough users (to create a chat, for example).
/// 406 USER_RESTRICTED You're spamreported, you can't create channels or chats.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.createChat"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class CreateChatHandler(
    ICommandBus commandBus,
    IIdGenerator idGenerator,
    IRandomHelper randomHelper,
    IQueryProcessor queryProcessor,
    IPeerHelper peerHelper,
    IPrivacyAppService privacyAppService,
    IBlockCacheAppService blockCacheAppService,
    IUserDefaultHistoryTtlStore? defaultHistoryTtlStore = null) : RpcResultObjectHandler<Schema.Messages.RequestCreateChat, Schema.Messages.IInvitedUsers>
{
    protected override async Task<Schema.Messages.IInvitedUsers> HandleCoreAsync(IRequestInput input, RequestCreateChat obj)
    {
        if (obj.TtlPeriod.HasValue && (obj.TtlPeriod.Value < 0 || obj.TtlPeriod.Value > SetDefaultHistoryTTLHandler.MaxTtlPeriodSeconds))
        {
            RpcErrors.RpcErrors400.TtlPeriodInvalid.ThrowRpcError();
        }

        var ttl = obj.TtlPeriod is > 0 ? obj.TtlPeriod : null;
        var ttlFromDefaultSetting = false;
        if (!obj.TtlPeriod.HasValue && defaultHistoryTtlStore != null)
        {
            var defaultTtl = await defaultHistoryTtlStore.GetAsync(input.UserId);
            if (defaultTtl > 0)
            {
                ttl = defaultTtl;
                ttlFromDefaultSetting = true;
            }
        }

        var memberUserIds = new List<long>();
        var botUserIds = new List<long>();
        foreach (var inputUser in obj.Users)
        {
            if (inputUser is TInputUser u)
            {
                memberUserIds.Add(u.UserId);
                if (peerHelper.IsBotUser(u.UserId))
                {
                    botUserIds.Add(u.UserId);
                }
            }
        }

        memberUserIds = memberUserIds.Distinct().ToList();
        var channelId = await idGenerator.NextLongIdAsync(IdType.ChannelId);
        var accessHash = randomHelper.NextInt64();
        var date = DateTime.UtcNow.ToTimestamp();
        var privacyRestrictedUserIdList = new List<long>();
        var blockedByTargets = await blockCacheAppService.GetBlockedByUserIdsAsync(input.UserId, memberUserIds) ?? [];
        if (blockedByTargets.Count > 0)
        {
            privacyRestrictedUserIdList.AddRange(blockedByTargets);
            memberUserIds.RemoveAll(blockedByTargets.Contains);
            botUserIds.RemoveAll(blockedByTargets.Contains);
        }

        await privacyAppService.ApplyPrivacyListAsync(input.UserId, memberUserIds, (_, restrictedUserId) => privacyRestrictedUserIdList.Add(restrictedUserId), new List<PrivacyType> { PrivacyType.ChatInvite });
        memberUserIds.RemoveAll(privacyRestrictedUserIdList.Contains);
        if (botUserIds.Count > 0)
        {
            // GetBotListQuery has no handler, so asking it failed every createChat that included a bot.
            // Bots whose owner turned groups off with @BotFather's /setjoingroups are left out.
            var botReadModels = await queryProcessor.ProcessAsync(new GetUsersByUserIdListQuery(botUserIds));
            var needRemoveUserIdsFromList = botReadModels.Where(p => p.BotNochats).Select(p => p.UserId).ToList();

            botUserIds.RemoveAll(needRemoveUserIdsFromList.Contains);
            memberUserIds.RemoveAll(needRemoveUserIdsFromList.Contains);
        }

        var createChannelCommand = new CreateChannelCommand(ChannelId.Create(channelId), input.ToRequestInfo(), channelId, input.UserId, //obj.Broadcast,
 false, true, obj.Title, string.Empty, null, null, accessHash, date, randomHelper.NextInt64(), new TMessageActionChannelCreate { Title = obj.Title }, ttl, false, null, null, null, true, ttlFromDefaultSetting, memberUserIds, botUserIds,
            // Users whose privacy settings forbid the invite are reported back as missingInvitee
            // instead of failing the whole request.
            missingInviteeUserIds: privacyRestrictedUserIdList);
        await commandBus.PublishAsync(createChannelCommand);
        return null!;
    }
}