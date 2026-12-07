using System.Reflection;
using EventFlow;
using EventFlow.Aggregates;
using EventFlow.Aggregates.ExecutionResults;
using EventFlow.Commands;
using EventFlow.Queries;
using EventFlow.ReadStores;
using Moq;
using MyTelegram.Domain.Aggregates.Contact;
using MyTelegram.Domain.Aggregates.User;
using MyTelegram.Messenger.Handlers.LatestLayer.Account;
using MyTelegram.Messenger.Handlers.LatestLayer.Contacts;
using MyTelegram.Messenger.Services;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Services.Premium;
using MyTelegram.Messenger.Services.Profile;
using MyTelegram.Queries;
using MyTelegram.ReadModel.Impl;
using MyTelegram.ReadModel.Interfaces;
using MyTelegram.Schema;
using MyTelegram.Schema.Account;
using MyTelegram.Schema.Contacts;
using MyTelegram.Services.Services;

namespace MyTelegram.Messenger.Tests.Profile;

public class ProfileUpdateAndContactNoteTests
{
    private const long SelfId = 1001;
    private const long TargetId = 1002;

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task UpdateProfile_rejects_empty_or_whitespace_first_name(string firstName)
    {
        var handler = new UpdateProfileHandler(Mock.Of<ICommandBus>(), Mock.Of<IPremiumLimitResolver>());

        var ex = await Should.ThrowAsync<RpcException>(() =>
            InvokeAsync(handler, SelfId, new RequestUpdateProfile { FirstName = firstName }));

        ex.RpcError.Message.ShouldBe("FIRSTNAME_INVALID");
    }

    [Fact]
    public async Task UpdateProfile_rejects_first_name_over_64_runes()
    {
        var handler = new UpdateProfileHandler(Mock.Of<ICommandBus>(), Mock.Of<IPremiumLimitResolver>());
        var tooLong = new string('a', 65);

        var ex = await Should.ThrowAsync<RpcException>(() =>
            InvokeAsync(handler, SelfId, new RequestUpdateProfile { FirstName = tooLong }));

        ex.RpcError.Message.ShouldBe("FIRSTNAME_INVALID");
    }

    [Fact]
    public async Task UpdateProfile_allows_64_astral_emoji_runes_and_truncates_last_name_to_64_runes()
    {
        UpdateProfileCommand? published = null;
        var commandBus = new Mock<ICommandBus>();
        commandBus.Setup(b => b.PublishAsync(It.IsAny<UpdateProfileCommand>(), It.IsAny<CancellationToken>()))
            .Callback<ICommand<UserAggregate, UserId, IExecutionResult>, CancellationToken>((cmd, _) => published = (UpdateProfileCommand)cmd)
            .ReturnsAsync(ExecutionResult.Success());

        var limits = new Mock<IPremiumLimitResolver>();
        limits.Setup(l => l.GetLimitAsync(SelfId, PremiumLimit.AboutLength)).ReturnsAsync(70);
        var handler = new UpdateProfileHandler(commandBus.Object, limits.Object);
        var firstName64 = string.Concat(Enumerable.Repeat("😀", 64));
        var lastName70 = string.Concat(Enumerable.Repeat("🔥", 70));

        await InvokeAsync(handler, SelfId, new RequestUpdateProfile
        {
            FirstName = firstName64,
            LastName = lastName70,
            About = ""
        });

        published.ShouldNotBeNull();
        published!.FirstName.ShouldBe(firstName64);
        published.LastName!.EnumerateRunes().Count().ShouldBe(64);
        published.About.ShouldBe("");
    }

    [Fact]
    public void UserAggregate_UpdateProfile_tracks_name_and_about_changes_and_clears_empty_fields()
    {
        var agg = new UserAggregate(UserId.Create(SelfId));
        agg.CreateUser(RequestInfo.Empty, SelfId, 123, "79990001122", "Alice", "Smith", null, false);
        agg.UpdateProfile(RequestInfo.Empty, null, null, "Hello world");

        var events = agg.UncommittedEvents.Select(e => e.AggregateEvent).ToList();
        var bioEvent = events.OfType<UserProfileUpdatedEvent>().Last();
        bioEvent.FirstName.ShouldBe("Alice");
        bioEvent.LastName.ShouldBe("Smith");
        bioEvent.About.ShouldBe("Hello world");
        bioEvent.NameChanged.ShouldBeFalse();
        bioEvent.AboutChanged.ShouldBeTrue();

        // Clear last name and about explicitly with empty strings
        agg.UpdateProfile(RequestInfo.Empty, null, "", "");
        var clearEvent = agg.UncommittedEvents.Select(e => e.AggregateEvent).OfType<UserProfileUpdatedEvent>().Last();
        clearEvent.FirstName.ShouldBe("Alice");
        clearEvent.LastName.ShouldBeNull();
        clearEvent.About.ShouldBe("");
        clearEvent.NameChanged.ShouldBeTrue();
        clearEvent.AboutChanged.ShouldBeTrue();
    }

    [Fact]
    public void ContactNoteHelper_enforces_128_rune_limit_strips_blockquotes_and_roundtrips_entities()
    {
        var note = new TTextWithEntities
        {
            Text = "Met at summit 🎉",
            Entities = new TVector<IMessageEntity>(
                new TMessageEntityBold { Offset = 0, Length = 3 },
                new TMessageEntityBlockquote { Offset = 4, Length = 2 },
                new TMessageEntityItalic { Offset = 7, Length = 6 })
        };

        var (text, entityBytes) = ContactNoteHelper.Normalize(note);
        text.ShouldBe("Met at summit 🎉");
        entityBytes.ShouldNotBeNull();

        var roundTripped = ContactNoteHelper.ToTextWithEntities(text, entityBytes);
        roundTripped.ShouldNotBeNull();
        roundTripped!.Text.ShouldBe("Met at summit 🎉");
        roundTripped.Entities.Count.ShouldBe(2);
        roundTripped.Entities[0].ShouldBeOfType<TMessageEntityBold>();
        roundTripped.Entities[1].ShouldBeOfType<TMessageEntityItalic>();

        // 128 runes allowed
        var exact128 = new TTextWithEntities { Text = string.Concat(Enumerable.Repeat("⭐", 128)), Entities = [] };
        ContactNoteHelper.Normalize(exact128).Text.ShouldBe(exact128.Text);

        // > 128 runes truncated cleanly to 128 code points
        var tooLong = new TTextWithEntities { Text = string.Concat(Enumerable.Repeat("⭐", 135)), Entities = [] };
        ContactNoteHelper.Normalize(tooLong).Text!.EnumerateRunes().Count().ShouldBe(128);

        // Empty note clears to null
        var (emptyText, emptyEntities) = ContactNoteHelper.Normalize(new TTextWithEntities { Text = "", Entities = [] });
        emptyText.ShouldBeNull();
        emptyEntities.ShouldBeNull();
        ContactNoteHelper.ToTextWithEntities(null, null).ShouldBeNull();
    }

    [Fact]
    public async Task UpdateContactNoteHandler_rejects_missing_contact_and_publishes_for_existing_contact()
    {
        var accessHashHelper = new Mock<IAccessHashHelper2>();
        var targetUser = new Mock<IUserReadModel>();
        targetUser.SetupGet(u => u.UserId).Returns(TargetId);
        var userAppService = new Mock<IUserAppService>();
        userAppService.Setup(u => u.GetAsync(TargetId)).ReturnsAsync(targetUser.Object);

        var queryProcessor = new Mock<IQueryProcessor>();
        queryProcessor.Setup(q => q.ProcessAsync(It.IsAny<GetContactQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IContactReadModel?)null);

        var commandBus = new Mock<ICommandBus>();
        var handler = new UpdateContactNoteHandler(
            commandBus.Object,
            queryProcessor.Object,
            accessHashHelper.Object,
            Mock.Of<IFromMessagePeerResolver>(),
            userAppService.Object);

        var missingEx = await Should.ThrowAsync<RpcException>(() =>
            InvokeAsync(handler, SelfId, new RequestUpdateContactNote
            {
                Id = new TInputUser { UserId = TargetId, AccessHash = 1 },
                Note = new TTextWithEntities { Text = "VIP", Entities = [] }
            }));
        missingEx.RpcError.Message.ShouldBe("CONTACT_MISSING");

        // Now contact exists
        var existingContact = new Mock<IContactReadModel>();
        queryProcessor.Setup(q => q.ProcessAsync(It.IsAny<GetContactQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(existingContact.Object);

        UpdateContactNoteCommand? published = null;
        commandBus.Setup(b => b.PublishAsync(It.IsAny<UpdateContactNoteCommand>(), It.IsAny<CancellationToken>()))
            .Callback<ICommand<ContactAggregate, ContactId, IExecutionResult>, CancellationToken>((cmd, _) => published = (UpdateContactNoteCommand)cmd)
            .ReturnsAsync(ExecutionResult.Success());

        await InvokeAsync(handler, SelfId, new RequestUpdateContactNote
        {
            Id = new TInputUser { UserId = TargetId, AccessHash = 1 },
            Note = new TTextWithEntities
            {
                Text = "Work friend",
                Entities = new TVector<IMessageEntity>(new TMessageEntityBold { Offset = 0, Length = 4 })
            }
        });

        published.ShouldNotBeNull();
        published!.NoteText.ShouldBe("Work friend");
        published.NoteEntities.ShouldNotBeNull();
    }

    [Fact]
    public async Task ContactAggregate_and_ReadModel_persist_note_across_events()
    {
        var contactId = ContactId.Create(SelfId, TargetId);
        var agg = new ContactAggregate(contactId);
        agg.AddContact(RequestInfo.Empty, SelfId, TargetId, "79990001122", "Bob", null, false, true, "Initial", null);
        agg.UpdateContactNote(RequestInfo.Empty, SelfId, TargetId, "Updated note", [1, 2, 3]);

        var noteEvent = agg.UncommittedEvents.Select(e => e.AggregateEvent).OfType<ContactNoteUpdatedEvent>().Single();
        noteEvent.NoteText.ShouldBe("Updated note");
        noteEvent.NoteEntities.ShouldBe(new byte[] { 1, 2, 3 });

        var rm = new ContactReadModel();
        var ctx = Mock.Of<IReadModelContext>();
        var meta = new Metadata();
        await rm.ApplyAsync(ctx, new DomainEvent<ContactAggregate, ContactId, ContactAddedEvent>(
            agg.UncommittedEvents.Select(e => e.AggregateEvent).OfType<ContactAddedEvent>().Single(),
            meta, DateTimeOffset.UtcNow, contactId, 1), CancellationToken.None);
        rm.NoteText.ShouldBe("Initial");

        await rm.ApplyAsync(ctx, new DomainEvent<ContactAggregate, ContactId, ContactNoteUpdatedEvent>(
            noteEvent, meta, DateTimeOffset.UtcNow, contactId, 2), CancellationToken.None);
        rm.NoteText.ShouldBe("Updated note");
        rm.NoteEntities.ShouldBe(new byte[] { 1, 2, 3 });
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
