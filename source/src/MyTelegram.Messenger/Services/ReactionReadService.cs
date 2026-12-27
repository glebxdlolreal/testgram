using System.Globalization;
using EventFlow.Exceptions;
using MyTelegram.Domain.Aggregates.UserConfig;

namespace MyTelegram.Messenger.Services;

/// <summary>
/// Marks reactions as read when a client reports the messages as viewed. Telegram Desktop does this with
/// readMessageContents and calls messages.readReactions only for a whole chat.
/// </summary>
public class ReactionReadService(IQueryProcessor queryProcessor, ICommandBus commandBus) : ITransientDependency
{
    public async Task ReadAsync(IRequestInput input, IReadOnlyCollection<IMessageReadModel> messages)
    {
        var candidates = messages.Where(m => m.SenderUserId == input.UserId && !m.Post &&
            m.RecentReactions2?.Any(r => r.SenderUserId != input.UserId && r.Reaction is not TReactionPaid) == true).ToList();
        if (candidates.Count == 0)
        {
            return;
        }

        var dates = await queryProcessor.ProcessAsync(GetReactionReadDatesQuery.ForMessages(input.UserId, candidates));
        var unread = candidates.Where(m => m.RecentReactions2!.Any(r => r.Reaction is not TReactionPaid &&
            ReactionReadState.IsUnread(r, input.UserId, dates.GetDate(m)))).ToList();
        var readAt = DateTime.UtcNow.ToTimestamp().ToString(CultureInfo.InvariantCulture);
        foreach (var group in unread.GroupBy(m => new Peer(m.ToPeerType, m.ToPeerId)))
        {
            foreach (var message in group)
            {
                var key = ReactionReadState.GetMessageKey(group.Key, message.MessageId);
                await commandBus.PublishAsync(new UpdateUserConfigCommand(UserConfigId.Create(input.UserId, key),
                    input.ToRequestInfo(), input.UserId, key, readAt));
            }

            try
            {
                await commandBus.PublishAsync(new ReadUnreadReactionsCommand(DialogId.Create(input.UserId, group.Key),
                    group.Select(m => m.MessageId).ToList()));
            }
            catch (DomainError)
            {
                // No dialog aggregate (for example a legacy chat): nothing to clear.
            }
        }
    }
}
