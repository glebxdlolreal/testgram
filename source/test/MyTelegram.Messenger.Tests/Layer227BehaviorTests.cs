using EventFlow.Queries;
using Moq;
using MyTelegram.Messenger.Handlers.LatestLayer.Account;
using MyTelegram.Messenger.Services;
using MyTelegram.Messenger.Services.Business;
using MyTelegram.Messenger.Tests.Stats;
using MyTelegram.Schema;
using MyTelegram.Schema.Account;
using MyTelegram.Services.Services;

namespace MyTelegram.Messenger.Tests;

public sealed class Layer227BehaviorTests
{
    [RequiresMongoDbFact]
    public async Task Browser_changes_are_account_scoped_and_preserve_concurrent_additions()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var sender = new Mock<IObjectMessageSender>();
        var browser = new WebBrowserSettingsService(mongo.Database, sender.Object);
        var caller = Mock.Of<IRequestInput>(i => i.UserId == 42 && i.Layer == 227 && i.PermAuthKeyId == 900);
        var original = (await browser.GetAsync(42, 0)).ShouldBeOfType<TWebBrowserSettings>();
        original.Hash.ShouldNotBe(0);
        (await browser.GetAsync(42, original.Hash)).ShouldBeOfType<TWebBrowserSettingsNotModified>();

        var toggle = new ToggleWebBrowserSettingsExceptionHandler(browser);
        await Task.WhenAll(Enumerable.Range(1, 4).Select(i => toggle.HandleAsync(caller,
            new RequestToggleWebBrowserSettingsException { Url = $"https://SITE{i}.test/private?token=x", OpenExternalBrowser = true })));
        var changed = (await browser.GetAsync(42, original.Hash)).ShouldBeOfType<TWebBrowserSettings>();
        changed.ExternalExceptions.Count.ShouldBe(4);
        changed.ExternalExceptions.Cast<TWebDomainException>().All(e => e.Url == $"https://{e.Domain}/").ShouldBeTrue();
        (await browser.GetAsync(43, 0)).ShouldBeOfType<TWebBrowserSettings>().ExternalExceptions.ShouldBeEmpty();

        await toggle.HandleAsync(caller, new RequestToggleWebBrowserSettingsException { Url = "site1.test", OpenExternalBrowser = false });
        sender.Verify(s => s.PushMessageToPeerAsync(It.Is<Peer>(p => p.PeerId == 42),
            It.Is<TUpdates>(u => ((TUpdateWebBrowserException)u.Updates.Single()).OpenExternalBrowser == false),
            900, null, null, null, 0, null, 0, null, null), Times.Once());
        await new UpdateWebBrowserSettingsHandler(browser).HandleAsync(caller, new RequestUpdateWebBrowserSettings { OpenExternalBrowser = true });
        var moved = (await browser.GetAsync(42, changed.Hash)).ShouldBeOfType<TWebBrowserSettings>();
        moved.ExternalExceptions.Count.ShouldBe(3);
        moved.InappExceptions.Single().ShouldBeOfType<TWebDomainException>().Domain.ShouldBe("site1.test");
        await new DeleteWebBrowserSettingsExceptionsHandler(browser).HandleAsync(caller, new RequestDeleteWebBrowserSettingsExceptions());
        var cleared = (await browser.GetAsync(42, moved.Hash)).ShouldBeOfType<TWebBrowserSettings>();
        cleared.OpenExternalBrowser.ShouldBeTrue();
        cleared.InappExceptions.ShouldBeEmpty();
        cleared.ExternalExceptions.ShouldBeEmpty();
        sender.Verify(s => s.PushMessageToPeerAsync(It.Is<Peer>(p => p.PeerId == 42),
            It.Is<TUpdates>(u => u.Updates.Count == 4), 900, null, null, null, 0, null, 0, null, null), Times.Once());
    }

    [RequiresMongoDbFact]
    public async Task Review_only_confirms_the_current_connection_for_the_caller()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var store = new BusinessConnectionStore(mongo.Database, Mock.Of<IQueryProcessor>());
        var connection = new BusinessConnection(42, 51, "current", new(true, true, true, true, false, []),
            [], BusinessBotRightsItem.None, 100, "Phone", "Location", false);
        await store.SaveAsync(connection);
        (await store.ConfirmAsync(42, 51, "previous")).ShouldBeFalse();
        var handler = new ConfirmBotConnectionHandler(store, Mock.Of<IAccessHashHelper2>(),
            Mock.Of<IFromMessagePeerResolver>());
        var request = new RequestConfirmBotConnection { BotId = new TInputUser { UserId = 51, AccessHash = 1 } };
        await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(Mock.Of<IRequestInput>(i => i.UserId == 43), request));
        (await store.GetByUserAsync(42))!.Confirmed.ShouldBeFalse();
        await handler.HandleAsync(Mock.Of<IRequestInput>(i => i.UserId == 42), request);
        var saved = await store.GetByUserAsync(42);
        saved!.Confirmed.ShouldBeTrue();
        saved.ConnectionId.ShouldBe("current");
        saved.Device.ShouldBe("Phone");
    }
}
