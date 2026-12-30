namespace MyTelegram.Messenger.Services.Bots;

/// <summary>
/// Group privacy mode (@BotFather's /setprivacy): a bot that has it on is left out of the delivery of
/// group messages that are not meant for it.
/// See https://corefork.telegram.org/bots/features#privacy-mode
/// </summary>
public interface IBotGroupPrivacyFilter
{
    /// <summary>The bot members of <paramref name="channel"/> that must not receive <paramref name="item"/>.</summary>
    Task<List<long>> GetExcludedBotIdsAsync(IChannelReadModel channel, MessageItem item, IReadOnlyCollection<long>? mentionedUserIds);

    /// <summary>
    /// The part of <paramref name="messages"/> a bot catching up through getChannelDifference may see:
    /// the same rule the live delivery applies.
    /// </summary>
    Task<IReadOnlyCollection<IMessageReadModel>> FilterForBotAsync(long botUserId, IChannelReadModel channel,
        IChannelMemberReadModel member, IReadOnlyCollection<IMessageReadModel> messages);
}

/// <inheritdoc />
public class BotGroupPrivacyFilter(
    IQueryProcessor queryProcessor,
    IUserAppService userAppService, BotCommunication? communication = null,
    MyTelegram.Domain.Shared.IMessageEncryptionHelper? encryption = null) : IBotGroupPrivacyFilter, ITransientDependency
{
    private string Text(long owner, int id, string text, ReadOnlyMemory<byte>? data) =>
        string.IsNullOrEmpty(text) && data is { Length: > 0 } bytes && encryption != null
            ? encryption.Decrypt(owner, id, bytes) : text;

    public async Task<List<long>> GetExcludedBotIdsAsync(IChannelReadModel channel, MessageItem item,
        IReadOnlyCollection<long>? mentionedUserIds)
    {
        // Channels deliver every post to member bots, and service messages reach every bot.
        if (channel.Broadcast || item.MessageAction != null)
        {
            return [];
        }

        // "'Enable' - your bot will only receive messages that either start with the '/' symbol or
        // mention the bot by username." (real BotFather's /setprivacy prompt)
        var fromBot = BotCommunication.IsBot(item.SenderUserId);
        var bots = await queryProcessor.ProcessAsync(new GetBotMembersByChannelIdQuery(channel.ChannelId));
        if (bots.Count == 0) return [];
        var denied = communication == null ? [] :
            (await communication.RestrictionsAsync(bots.Select(b => b.UserId)))
                .Where(row => !BotCommunication.Allows(row, item.SenderUserId))
                .Select(row => row["BotUserId"].ToInt64()).ToList();
        if (!fromBot && StartsWithCommand(item)) return denied;
        var admins = channel.AdminList.Select(p => p.UserId).Append(channel.CreatorId).ToHashSet();
        if (fromBot)
        {
            var receivers = bots.Where(member => member.UserId != item.SenderUserId).ToList();
            if (receivers.Count == 0) return denied;
            var ids = receivers.Select(member => member.UserId).ToList();
            if (communication == null) return ids;
            var enabled = await communication.EnabledAsync(ids.Append(item.SenderUserId));
            var users = (await userAppService.GetListAsync(ids)).ToDictionary(user => user.UserId);
            var reply = item.InputReplyTo.ToReplyToMsgId();
            var target = reply is > 0 ? (await queryProcessor.ProcessAsync(
                new GetMessageByIdQuery(MessageId.Create(channel.ChannelId, reply.Value).Value)))?.SenderPeerId : null;
            var text = Text(channel.ChannelId, item.MessageId, item.Message, item.EncryptedData);
            return receivers.Where(member => !users.TryGetValue(member.UserId, out var user) ||
                !BotCommunication.Receives(enabled.Contains(item.SenderUserId), enabled.Contains(member.UserId),
                    member.IsAdmin || admins.Contains(member.UserId), user.BotPrivacyMode, target == member.UserId, text, user.UserName))
                .Select(member => member.UserId).Union(denied).ToList();
        }

        // Bot admins always receive all messages.
        var candidates = bots
            .Where(p => !p.IsAdmin && !admins.Contains(p.UserId) && p.UserId != item.SenderUserId)
            .Where(p => mentionedUserIds?.Contains(p.UserId) != true)
            .Select(p => p.UserId)
            .ToList();
        if (candidates.Count == 0) return denied;

        var excluded = (await userAppService.GetListAsync(candidates))
            .Where(p => p.Bot && p.BotPrivacyMode)
            .Select(p => p.UserId)
            .ToList();
        if (excluded.Count == 0)
        {
            return denied;
        }

        // Replies to the bot's own messages are meant for it.
        var replyToMsgId = item.InputReplyTo.ToReplyToMsgId();
        if (replyToMsgId is > 0)
        {
            var repliedTo = await queryProcessor.ProcessAsync(
                new GetMessageByIdQuery(MessageId.Create(channel.ChannelId, replyToMsgId.Value).Value));
            if (repliedTo != null)
            {
                excluded.Remove(repliedTo.SenderPeerId);
            }
        }

        return excluded.Union(denied).ToList();
    }

    public async Task<IReadOnlyCollection<IMessageReadModel>> FilterForBotAsync(long botUserId,
        IChannelReadModel channel, IChannelMemberReadModel member, IReadOnlyCollection<IMessageReadModel> messages)
    {
        if (channel.Broadcast || messages.Count == 0)
        {
            return messages;
        }

        var bot = await userAppService.GetAsync(botUserId);
        if (bot is not { Bot: true })
        {
            return messages;
        }

        if (communication != null && (await communication.RestrictionsAsync([botUserId])).FirstOrDefault() is { } restriction)
            messages = messages.Where(m => m.MessageAction != null || m.SenderPeerId == botUserId ||
                BotCommunication.Allows(restriction, m.SenderUserId)).ToList();

        var admin = member.IsAdmin || channel.CreatorId == botUserId || channel.AdminList.Any(entry => entry.UserId == botUserId);
        var senders = messages.Select(message => message.SenderUserId).Where(BotCommunication.IsBot).Distinct().ToList();
        if (senders.Count == 0 && (admin || !bot.BotPrivacyMode)) return messages;
        HashSet<long> enabled = communication == null || senders.Count == 0 ? [] : await communication.EnabledAsync(senders.Append(botUserId));
        var byId = messages.ToDictionary(p => p.MessageId, p => p.SenderPeerId);
        var missingReplyIds = messages.Where(p => p.ReplyToMsgId is > 0 && !byId.ContainsKey(p.ReplyToMsgId.Value))
            .Select(p => p.ReplyToMsgId!.Value).Distinct().ToList();
        if (missingReplyIds.Count != 0)
        {
            var replies = await queryProcessor.ProcessAsync(new GetMessagesByOwnerAndMessageIdListQuery(channel.ChannelId, missingReplyIds));
            foreach (var reply in replies) byId[reply.MessageId] = reply.SenderPeerId;
        }

        return messages.Where(message =>
        {
            if (message.MessageAction != null || message.SenderPeerId == botUserId) return true;
            var reply = message.ReplyToMsgId is > 0 && byId.GetValueOrDefault(message.ReplyToMsgId.Value) == botUserId;
            if (BotCommunication.IsBot(message.SenderUserId))
                return BotCommunication.Receives(enabled.Contains(message.SenderUserId), enabled.Contains(botUserId), admin,
                    bot.BotPrivacyMode, reply, Text(channel.ChannelId, message.MessageId, message.Message, message.EncryptedData), bot.UserName);
            return admin || !bot.BotPrivacyMode || reply || message.MentionedUserIds?.Contains(botUserId) == true ||
                   message.Entities2?.Any(entity => entity is TMessageEntityBotCommand { Offset: 0 }) == true || message.Message.StartsWith('/');
        }).ToList();
    }

    /// <summary>
    /// A leading /command. The command entity is detected on send and kept in clear even when the text
    /// itself is stored encrypted.
    /// </summary>
    internal static bool StartsWithCommand(MessageItem item) =>
        item.Entities?.Any(p => p is TMessageEntityBotCommand { Offset: 0 }) == true ||
        item.Message.StartsWith('/');
}
