using System.Reflection;
using EventFlow.Queries;
using Moq;
using MyTelegram.Core;
using MyTelegram.Messenger.Converters.ConverterServices;
using MyTelegram.Messenger.Handlers.LatestLayer.Contacts;
using MyTelegram.Messenger.Handlers.LatestLayer.Help;
using MyTelegram.Messenger.Handlers.LatestLayer.Users;
using MyTelegram.Messenger.Services;
using MyTelegram.Messenger.Services.Impl;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Services.Profile;
using MyTelegram.Queries;
using MyTelegram.ReadModel.Interfaces;
using MyTelegram.Schema;
using MyTelegram.Schema.Contacts;
using MyTelegram.Schema.Help;
using MyTelegram.Schema.Users;
using MyTelegram.Services.Services;

namespace MyTelegram.Messenger.Tests.Profile;

public class BirthdayAndSuggestionsTests
{
    private const long SelfId = 3001;
    private const long ContactId = 3002;
    private const long HiddenContactId = 3003;

    [Fact]
    public void BirthdayHelper_IsValid_enforces_calendar_leap_year_and_age_bounds()
    {
        var refDate = new DateTime(2026, 6, 15, 12, 0, 0, DateTimeKind.Utc);

        BirthdayHelper.IsValid(29, 2, null, refDate).ShouldBeTrue();
        BirthdayHelper.IsValid(29, 2, 2000, refDate).ShouldBeTrue();
        BirthdayHelper.IsValid(29, 2, 1999, refDate).ShouldBeFalse();
        BirthdayHelper.IsValid(30, 2, null, refDate).ShouldBeFalse();
        BirthdayHelper.IsValid(31, 4, null, refDate).ShouldBeFalse();
        BirthdayHelper.IsValid(15, 6, 2026, refDate).ShouldBeTrue();
        BirthdayHelper.IsValid(17, 6, 2026, refDate).ShouldBeFalse(); // future date (> today + 1 day UTC tolerance)
        BirthdayHelper.IsValid(15, 6, 1876, refDate).ShouldBeTrue(); // exact 150 years
        BirthdayHelper.IsValid(14, 6, 1875, refDate).ShouldBeFalse(); // > 150 years
        BirthdayHelper.IsValid(0, 5, 1990, refDate).ShouldBeFalse();
        BirthdayHelper.IsValid(10, 13, 1990, refDate).ShouldBeFalse();
    }

    [Fact]
    public void BirthdayHelper_IsWithinOneDay_handles_year_rollover_and_leap_day()
    {
        BirthdayHelper.IsWithinOneDay(31, 12, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)).ShouldBeTrue();
        BirthdayHelper.IsWithinOneDay(1, 1, new DateTime(2026, 12, 31, 0, 0, 0, DateTimeKind.Utc)).ShouldBeTrue();
        BirthdayHelper.IsWithinOneDay(29, 2, new DateTime(2026, 2, 28, 0, 0, 0, DateTimeKind.Utc)).ShouldBeTrue();
        BirthdayHelper.IsWithinOneDay(29, 2, new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc)).ShouldBeTrue();
        BirthdayHelper.IsWithinOneDay(29, 2, new DateTime(2026, 3, 2, 0, 0, 0, DateTimeKind.Utc)).ShouldBeFalse();
        BirthdayHelper.IsWithinOneDay(10, 6, new DateTime(2026, 6, 12, 0, 0, 0, DateTimeKind.Utc)).ShouldBeFalse();
    }

    [Fact]
    public async Task GetBirthdaysHandler_returns_only_contacts_within_one_day_and_allowed_by_privacy()
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var qp = new Mock<IQueryProcessor>();
        var c1 = new Mock<IContactReadModel>();
        c1.SetupGet(c => c.TargetUserId).Returns(ContactId);
        var c2 = new Mock<IContactReadModel>();
        c2.SetupGet(c => c.TargetUserId).Returns(HiddenContactId);
        qp.Setup(q => q.ProcessAsync(It.IsAny<GetContactsByUserIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<IContactReadModel>)[c1.Object, c2.Object]);

        var u1 = new Mock<IUserReadModel>();
        u1.SetupGet(u => u.UserId).Returns(ContactId);
        u1.SetupGet(u => u.Birthday).Returns(new Birthday(today.Day, today.Month, 1995));
        var u2 = new Mock<IUserReadModel>();
        u2.SetupGet(u => u.UserId).Returns(HiddenContactId);
        u2.SetupGet(u => u.Birthday).Returns(new Birthday(today.Day, today.Month, 1998));

        var userAppService = new Mock<IUserAppService>();
        userAppService.Setup(u => u.GetListAsync(It.IsAny<List<long>>()))
            .ReturnsAsync((IReadOnlyCollection<IUserReadModel>)[u1.Object, u2.Object]);

        var privacyAppService = new Mock<IPrivacyAppService>();
        privacyAppService.Setup(p => p.ApplyPrivacyListAsync(SelfId, It.IsAny<IReadOnlyList<long>>(),
                It.IsAny<Action<PrivacyValueType, long>>(), It.IsAny<List<PrivacyType>>()))
            .Callback<long, IReadOnlyList<long>, Action<PrivacyValueType, long>, List<PrivacyType>>((_, _, onNotMatch, _) =>
            {
                onNotMatch(PrivacyValueType.DisallowAll, HiddenContactId);
            })
            .Returns(Task.CompletedTask);

        var userConverter = new Mock<IUserConverterService>();
        userConverter.Setup(u => u.GetUserListAsync(It.IsAny<IRequestWithAccessHashKeyId>(), It.IsAny<List<long>>(),
                It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<int>()))
            .ReturnsAsync([new TUser { Id = ContactId }]);

        var handler = new GetBirthdaysHandler(qp.Object, userAppService.Object, privacyAppService.Object, userConverter.Object);
        var result = (TContactBirthdays)(await InvokeAsync(handler, SelfId, new RequestGetBirthdays()))!;

        result.Contacts.Count.ShouldBe(1);
        result.Contacts[0].ContactId.ShouldBe(ContactId);
        result.Contacts[0].Birthday.Day.ShouldBe(today.Day);
        result.Contacts[0].Birthday.Month.ShouldBe(today.Month);
        result.Users.Count.ShouldBe(1);
    }

    [Fact]
    public async Task SuggestBirthdayHandler_throws_BIRTHDAY_ALREADY_when_visible_and_rejects_self()
    {
        var peerHelper = new Mock<IPeerHelper>();
        peerHelper.Setup(p => p.GetPeer(It.Is<IInputUser>(u => u is TInputUserSelf), SelfId))
            .Returns(new Peer(PeerType.User, SelfId));
        peerHelper.Setup(p => p.GetPeer(It.Is<IInputUser>(u => u is TInputUser), SelfId))
            .Returns(new Peer(PeerType.User, ContactId));

        var targetUser = new Mock<IUserReadModel>();
        targetUser.SetupGet(u => u.UserId).Returns(ContactId);
        targetUser.SetupGet(u => u.Birthday).Returns(new Birthday(10, 5, 1995));
        var userAppService = new Mock<IUserAppService>();
        userAppService.Setup(u => u.GetAsync(ContactId)).ReturnsAsync(targetUser.Object);

        var handler = new SuggestBirthdayHandler(
            peerHelper.Object,
            Mock.Of<IAccessHashHelper2>(),
            Mock.Of<IFromMessagePeerResolver>(),
            userAppService.Object,
            Mock.Of<IPrivacyAppService>(),
            Mock.Of<IMessageAppService>());

        var selfEx = await Should.ThrowAsync<RpcException>(() =>
            InvokeAsync(handler, SelfId, new RequestSuggestBirthday
            {
                Id = new TInputUserSelf(),
                Birthday = new TBirthday { Day = 1, Month = 1 }
            }));
        selfEx.RpcError.Message.ShouldBe("USER_ID_INVALID");

        var alreadyEx = await Should.ThrowAsync<RpcException>(() =>
            InvokeAsync(handler, SelfId, new RequestSuggestBirthday
            {
                Id = new TInputUser { UserId = ContactId, AccessHash = 1 },
                Birthday = new TBirthday { Day = 1, Month = 1 }
            }));
        alreadyEx.RpcError.Message.ShouldBe("BIRTHDAY_ALREADY");
    }

    [Fact]
    public async Task AppConfig_serves_BIRTHDAY_SETUP_until_set_or_dismissed_and_inverted_BIRTHDAY_CONTACTS_TODAY()
    {
        var appConfigHelper = new AppConfigHelper();
        var userRm = new Mock<IUserReadModel>();
        userRm.SetupGet(u => u.UserId).Returns(SelfId);
        userRm.SetupGet(u => u.Birthday).Returns((Birthday?)null);
        var userAppService = new Mock<IUserAppService>();
        userAppService.Setup(u => u.GetAsync((long?)SelfId)).ReturnsAsync(userRm.Object);

        var dismissed = new HashSet<string>();
        var dismissedService = new Mock<IDismissedSuggestionAppService>();
        dismissedService.Setup(d => d.GetDismissedAsync(SelfId)).ReturnsAsync(() => new HashSet<string>(dismissed));

        var handler = new GetAppConfigHandler(
            appConfigHelper,
            Mock.Of<MyTelegram.Messenger.Services.Emoji.IEmojiSoundAppConfigBuilder>(),
            Mock.Of<MyTelegram.Messenger.Services.Transcription.ITranscriptionAppConfigBuilder>(),
            Mock.Of<MyTelegram.Messenger.Services.Premium.IPremiumPurchaseGate>(),
            Mock.Of<MyTelegram.Messenger.Services.Payments.IStarsPurchaseGate>(),
            Mock.Of<MyTelegram.Messenger.Services.StarsSubscriptions.IStarsSubscriptionSuggestionService>(),
            userAppService.Object,
            dismissedService.Object,
            Mock.Of<IFactCheckService>());

        static List<string> ExtractSuggestions(TAppConfig cfg) =>
            ((TJsonArray)((TJsonObject)cfg.Config).Value.OfType<TJsonObjectValue>()
                .Single(v => v.Key == "pending_suggestions").Value)
            .Value.OfType<TJsonString>().Select(s => s.Value).ToList();

        // Initially: BIRTHDAY_SETUP present, BIRTHDAY_CONTACTS_TODAY absent
        var first = (TAppConfig)(await InvokeAsync(handler, SelfId, new RequestGetAppConfig { Hash = 0 }))!;
        ExtractSuggestions(first).ShouldContain(BirthdayHelper.BirthdaySetupSuggestion);
        ExtractSuggestions(first).ShouldNotContain(BirthdayHelper.BirthdayContactsTodaySuggestion);

        // Dismiss both -> BIRTHDAY_SETUP gone, BIRTHDAY_CONTACTS_TODAY appears (inverted!)
        dismissed.Add(BirthdayHelper.BirthdaySetupSuggestion);
        dismissed.Add(BirthdayHelper.BirthdayContactsTodaySuggestion);
        var second = (TAppConfig)(await InvokeAsync(handler, SelfId, new RequestGetAppConfig { Hash = first.Hash }))!;
        ExtractSuggestions(second).ShouldNotContain(BirthdayHelper.BirthdaySetupSuggestion);
        ExtractSuggestions(second).ShouldContain(BirthdayHelper.BirthdayContactsTodaySuggestion);
        second.Hash.ShouldNotBe(first.Hash);

        // Passing second.Hash returns NotModified
        var notModified = await InvokeAsync(handler, SelfId, new RequestGetAppConfig { Hash = second.Hash });
        notModified.ShouldBeOfType<TAppConfigNotModified>();
    }

    [Fact]
    public async Task DismissSuggestionHandler_pushes_updateConfig_for_birthday_suggestions()
    {
        var dismissedService = new Mock<IDismissedSuggestionAppService>();
        var sender = new Mock<IObjectMessageSender>();
        var handler = new DismissSuggestionHandler(dismissedService.Object, Mock.Of<IPeerHelper>(), sender.Object);

        await InvokeAsync(handler, SelfId, new RequestDismissSuggestion
        {
            Peer = new TInputPeerEmpty(),
            Suggestion = BirthdayHelper.BirthdayContactsTodaySuggestion
        });

        dismissedService.Verify(d => d.DismissAsync(SelfId, null, BirthdayHelper.BirthdayContactsTodaySuggestion), Times.Once);
        sender.Verify(s => s.PushMessageToPeerAsync(
            It.Is<Peer>(p => p.PeerType == PeerType.User && p.PeerId == SelfId),
            It.Is<TUpdates>(u => u.Updates.OfType<TUpdateConfig>().Any()),
            It.IsAny<long?>(), It.IsAny<long?>(), It.IsAny<long?>(), It.IsAny<long?>(),
            It.IsAny<int>(), It.IsAny<int?>(), It.IsAny<long>(), It.IsAny<PushData?>(), It.IsAny<List<long>?>()), Times.Once);
    }

    private static async Task<object?> InvokeAsync(object handler, long userId, object request)
    {
        var input = new Mock<IRequestInput>(MockBehavior.Loose);
        input.SetupGet(i => i.UserId).Returns(userId);
        var method = handler.GetType().GetMethod("HandleCoreAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var task = (Task)method.Invoke(handler, [input.Object, request])!;
        await task;
        return task.GetType().GetProperty("Result")!.GetValue(task);
    }
}
