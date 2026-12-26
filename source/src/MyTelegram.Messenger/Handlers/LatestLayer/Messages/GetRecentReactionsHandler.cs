using MyTelegram.Messenger.Helpers;
using MyTelegram.Messenger.Services.Impl;
using MyTelegram.Schema.Messages;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;
/// <summary>
/// Get recently used message reactions.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.getRecentReactions"/> </c></para>
/// </summary>
internal sealed class GetRecentReactionsHandler(IQueryProcessor queryProcessor)
    : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestGetRecentReactions, MyTelegram.Schema.Messages.IReactions>
{
    protected override async Task<MyTelegram.Schema.Messages.IReactions> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Messages.RequestGetRecentReactions obj)
    {
        var limit = obj.Limit > 0 ? Math.Min(obj.Limit, ReactionConfigHelper.RecentLimit) : 8;
        var config = await queryProcessor.ProcessAsync(new GetUserConfigByKeyQuery(input.UserId, ReactionConfigHelper.RecentKey));
        var reactions = ReactionConfigHelper.ReadRecent(config?.Value).Take(limit).ToList();
        var hash = SavedReactionTagAppService.ComputeDefaultTagReactionsHashStatic(reactions);
        if (obj.Hash != 0 && obj.Hash == hash)
        {
            return new TReactionsNotModified();
        }

        return new TReactions { Hash = hash, Reactions = new TVector<IReaction>(reactions) };
    }
}
