using AutoFixture;
using AutoFixture.AutoMoq;
using EventFlow.Queries;
using Moq;
using MyTelegram.Converters.TLObjects.Interfaces;
using MyTelegram.Messenger.Converters.ConverterServices;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Tests.Stats;
using MyTelegram.Queries;
using MyTelegram.ReadModel.Interfaces;
using MyTelegram.Schema;
using MyTelegram.Services.TLObjectConverters;

namespace MyTelegram.Messenger.Tests.Peers;

public class ChannelMembershipTests
{
    [RequiresMongoDbFact]
    public async Task Auxiliary_chats_and_participant_lookups_keep_the_viewers_membership()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var fixture = new Fixture().Customize(new AutoMoqCustomization());
        fixture.Inject(mongo.Database);
        var viewer = Mock.Of<IRequestWithAccessHashKeyId>(r => r.UserId == 7);
        var joined = Mock.Of<IChannelMemberReadModel>(m => m.ChannelId == 10 && m.UserId == 7);
        var former = Mock.Of<IChannelMemberReadModel>(m => m.ChannelId == 20 && m.UserId == 7 && m.Left);
        var models = new[] { 10L, 20L, 30L }.Select(id =>
        {
            var model = new Mock<IChannelReadModel>();
            model.SetupGet(c => c.ChannelId).Returns(id);
            model.SetupGet(c => c.AdminList).Returns([]);
            return model.Object;
        }).ToList();
        fixture.Freeze<Mock<IChannelAppService>>().Setup(s => s.GetListAsync(It.IsAny<IEnumerable<long>>()))
            .ReturnsAsync(models);
        fixture.Freeze<Mock<IPhotoAppService>>().Setup(s => s.GetPhotosAsync(models))
            .ReturnsAsync([]);
        var queries = fixture.Freeze<Mock<IQueryProcessor>>();
        queries.Setup(q => q.ProcessAsync(It.Is<GetChannelMemberListByChannelIdListQuery>(
                x => x.MemberUserId == 7 && x.ChannelIdList.Count == 3), It.IsAny<CancellationToken>()))
            .ReturnsAsync([joined, former]);
        fixture.Freeze<Mock<ILayeredService<IChannelConverter>>>()
            .Setup(s => s.GetConverter(It.IsAny<int>()).ToChannel(It.IsAny<IChannelReadModel>()))
            .Returns((IChannelReadModel c) => new TChannel { Id = c.ChannelId, Title = "group", Photo = new TChatPhotoEmpty() });
        fixture.Freeze<Mock<ILayeredService<IPhotoConverter>>>()
            .Setup(s => s.GetConverter(It.IsAny<int>())).Returns(Mock.Of<IPhotoConverter>());
        var converter = fixture.Create<ChatConverterService>();

        var chats = await converter.GetChannelListAsync(viewer, [10, 20, 30]);
        chats.Cast<TChannel>().Select(c => c.Left).ShouldBe([false, true, true]);
        await converter.GetChannelListAsync(viewer, [10, 20, 30], [joined, former]);
        queries.Verify(q => q.ProcessAsync(It.IsAny<GetChannelMemberListByChannelIdListQuery>(),
            It.IsAny<CancellationToken>()), Times.Once);

        var other = Mock.Of<IChannelMemberReadModel>(m => m.ChannelId == 10 && m.UserId == 8 && m.Left);
        var result = await converter.ToChannelParticipantAsync(viewer, models[0], null, other, joined,
            new TUser { Id = 8 });
        result.Participant.ShouldBeOfType<TChannelParticipantLeft>();
        result.ShouldBeOfType<Schema.Channels.TChannelParticipant>()
            .Chats.Single().ShouldBeOfType<TChannel>().Left.ShouldBeFalse();
    }
}
