using MyTelegram.Messenger.Handlers.LatestLayer.Updates;
using MyTelegram.Messenger.Tests.Stats;
using MyTelegram.Schema.Updates;
using Shouldly;
using Xunit;

namespace MyTelegram.Messenger.Tests.SecretChat;

public class DifferencePagingTests
{
    [Theory]
    [InlineData(1, 1)]
    [InlineData(10, 10)]
    [InlineData(100, 100)]
    [InlineData(500, 500)]
    [InlineData(501, 500)]
    public void Total_limit_is_a_threshold_independent_of_page_size(int requested, int expected)
    {
        GetDifferenceHandler.PageLimit(requested).ShouldBe(expected);
        GetDifferenceHandler.NeedsReset(DeviceType.Android, 11, 1, 10).ShouldBeFalse();
        GetDifferenceHandler.NeedsReset(DeviceType.Android, 12, 1, 10).ShouldBeTrue();
        GetDifferenceHandler.NeedsReset(DeviceType.Desktop, 12, 1, 10).ShouldBeFalse();
    }

    [Fact]
    public async Task Lost_response_replays_unsequenced_page_until_client_echoes_state()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var first = new DifferenceCheckpoint(mongo.Database, 7, 8);
        var request = new RequestGetDifference { Pts = 12, Qts = 4, Date = 100 };
        var response = new TState { Pts = 12, Qts = 4, Date = 100 };
        await first.RecordAsync(request, response, 2, 19);
        var restarted = new DifferenceCheckpoint(mongo.Database, 7, 8);
        (await restarted.ResumeAsync(request, 19)).ShouldBe(2);
        request.Date = response.Date;
        (await restarted.ResumeAsync(request, 2)).ShouldBe(19);
        (await new DifferenceCheckpoint(mongo.Database, 7, 9).ResumeAsync(request, 5)).ShouldBe(5);
    }

    [Fact]
    public async Task Desktop_without_qts_acknowledges_page_by_echoing_date()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var checkpoint = new DifferenceCheckpoint(mongo.Database, 7, 8);
        var request = new RequestGetDifference { Pts = 12, Qts = -1, Date = 100 };
        var response = new TState { Pts = 12, Qts = 0, Date = 100 };
        await checkpoint.RecordAsync(request, response, 2, 19);
        response.Date.ShouldBe(101);
        (await checkpoint.ResumeAsync(request, 19)).ShouldBe(2);
        request.Date = response.Date;
        (await checkpoint.ResumeAsync(request, 2)).ShouldBe(19);
    }
}
