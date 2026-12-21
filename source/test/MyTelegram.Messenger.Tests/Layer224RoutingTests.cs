using Microsoft.Extensions.DependencyInjection;
using MyTelegram.Abstractions;
using MyTelegram.Messenger.Handlers.LatestLayer.Messages;
using MyTelegram.Services.Services;

namespace MyTelegram.Messenger.Tests;

public class Layer224RoutingTests
{
    [Fact]
    public void ReleaseRequestsHaveExactlyOneRegisteredHandlerAfterTranscoding()
    {
        Type[] requests =
        [
            typeof(Schema.Messages.RequestGetPollResults), typeof(Schema.Messages.RequestTranslateText),
            typeof(Schema.Messages.RequestSendBotRequestedPeer), typeof(Schema.Messages.RequestSummarizeText),
            typeof(Schema.Messages.RequestComposeMessageWithAI), typeof(Schema.Messages.RequestReportReadMetrics),
            typeof(Schema.Messages.RequestReportMusicListen), typeof(Schema.Messages.RequestAddPollAnswer),
            typeof(Schema.Messages.RequestDeletePollAnswer), typeof(Schema.Messages.RequestGetUnreadPollVotes),
            typeof(Schema.Messages.RequestReadPollVotes), typeof(Schema.Bots.RequestCheckUsername),
            typeof(Schema.Bots.RequestCreateBot), typeof(Schema.Bots.RequestExportBotToken),
            typeof(Schema.Bots.RequestRequestWebViewButton), typeof(Schema.Bots.RequestGetRequestedWebViewButton),
            typeof(Schema.Stories.RequestSendStory), typeof(Schema.Stories.RequestEditStory),
            typeof(Schema.Payments.RequestGetResaleStarGifts)
        ];
        IServiceCollection services = new ServiceCollection();
        services.RegisterServices(typeof(AddPollAnswerHandler).Assembly);
        var handlers = services.Where(d => d.ServiceType == typeof(IObjectHandler))
            .Select(d => d.ImplementationType?.BaseType?.GetGenericArguments().FirstOrDefault()).ToList();
        foreach (var request in requests)
            handlers.Count(t => t == request).ShouldBe(1, request.FullName);
    }
}
