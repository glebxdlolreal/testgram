
using MyTelegram.Converters;
using MyTelegram.Messenger.Services.Ai;
using MyTelegram.Messenger.Services.Stats;
using MyTelegram.Schema.Stats;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Stats;

/// <summary>
/// <see href="https://corefork.telegram.org/method/stats.getPollStats"/>
/// </summary>
internal sealed class GetPollStatsHandler(IAiMessageAccess access, IQueryProcessor queries, IGraphBuilder graphs)
    : RpcResultObjectHandler<RequestGetPollStats, IPollStats>
{
    protected override async Task<IPollStats> HandleCoreAsync(IRequestInput input, RequestGetPollStats obj)
    {
        var (_, messages) = await access.ReadAsync(input, obj.Peer, [obj.MsgId]);
        var id = messages.Single().PollId;
        var poll = id.HasValue ? await queries.ProcessAsync(new GetPollQuery(id.Value)) : null;
        if (poll == null || !PollResultsBuilder.CanViewStats(poll, input.UserId))
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();

        var points = poll!.VoteTimeline!;
        var spec = new GraphSpec(GraphKind.Line, points.Select(p => p.UnixMilliseconds).ToArray(),
            [new GraphSeries("y0", "Votes", "primary", points.Select(p => (long)p.Voters).ToArray())]);
        return new TPollStats
        {
            VotesGraph = await graphs.BuildInlineAsync(spec, obj.Dark, $"poll:{id}", CurrentDate)
        };
    }
}
