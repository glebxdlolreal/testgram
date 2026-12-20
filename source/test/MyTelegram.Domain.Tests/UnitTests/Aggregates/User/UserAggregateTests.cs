namespace MyTelegram.Domain.Tests.UnitTests.Aggregates.User;

public class UserAggregateTests : TestsFor<UserAggregate>
{
    public UserAggregateTests()
    {
        Fixture.Customize<UserId>(c => c.FromFactory(() => UserId.Create(1)));
    }

    [Fact]
    public void Reactivation_requires_matching_history_and_cannot_replay_after_another_deletion()
    {
        var state = new UserState();
        var created = A<UserCreatedEvent>();
        state.Apply(created);
        var deleted = A<UserDeletedEvent>();
        state.Apply(deleted);
        var restored = new DeletedProfileReactivatedEvent(created.UserId, 42, "test");
        Assert.Throws<InvalidOperationException>(() => state.Apply(restored));

        var history = new DeletedProfileHistory(created.UserId, 42, "Archived", "Name", null,
            "released", null, null, "About", 365, true, null, null, null, null, null,
            [], null, null, null, null, null);
        state.Apply(new DeletedProfileHistoryAttachedEvent(history));
        Assert.Throws<InvalidOperationException>(() =>
            state.Apply(new DeletedProfileReactivatedEvent(created.UserId, 43, "test")));
        state.IsDeleted.ShouldBeTrue();
        state.Apply(restored);
        state.IsDeleted.ShouldBeFalse();
        state.FirstName.ShouldBe("Archived");
        state.LastName.ShouldBe("Name");
        state.About.ShouldBe("About");
        state.UserName.ShouldBeNull();
        state.PhoneNumber.ShouldBeEmpty();
        state.HasPassword.ShouldBeFalse();
        state.Premium.ShouldBeFalse();
        Assert.Throws<InvalidOperationException>(() => state.Apply(restored));
        state.Apply(deleted);
        Assert.Throws<InvalidOperationException>(() => state.Apply(restored));
    }

    [Fact]
    public async Task Reactivation_rejects_unlisted_and_missing_users()
    {
        var handler = new ReactivateDeletedProfileCommandHandler();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            handler.ExecuteAsync(Sut, new ReactivateDeletedProfileCommand(1, "test"), default));
        var missing = new UserAggregate(UserId.Create(1474613650));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            handler.ExecuteAsync(missing, new ReactivateDeletedProfileCommand(1474613650, "test"), default));
        missing.UncommittedEvents.ShouldBeEmpty();
    }

    [Fact]
    public async Task Reviewed_phone_requires_fresh_proof_and_unchanged_reactivated_profile()
    {
        const long id = 1474613685;
        var (deletion, version) = ReactivateDeletedProfileCommand.Target(id);
        var user = new UserAggregate(UserId.Create(id));
        user.CreateUser(RequestInfo.Empty, id, 42, "123456789", "Name");
        while (user.Version < version - 2)
            user.UpdateAbout($"Revision {user.Version}");
        user.DeleteAccount(RequestInfo.Empty, "test", 1);
        var history = new DeletedProfileHistory(id, deletion, "Name", null, null, null, null, null,
            null, 365, false, null, null, null, null, null, [], null, null, null, null, null);
        await new AttachDeletedProfileHistoryCommandHandler().ExecuteAsync(user,
            new AttachDeletedProfileHistoryCommand(user.Id, version - 1, history), default);
        var handler = new RestoreVerifiedPhoneCommandHandler();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        Task Restore(long proof, long expiry) => handler.ExecuteAsync(user,
            new RestoreVerifiedPhoneCommand(id, "123456789", proof, expiry), default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Restore(deletion + 5, now + 60));
        await new ReactivateDeletedProfileCommandHandler().ExecuteAsync(user,
            new ReactivateDeletedProfileCommand(id, "test"), default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Restore(deletion, now + 60));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Restore(deletion + 5, now - 1));
        await Restore(deletion + 5, now + 60);
        var changed = Assert.IsType<UserPhoneNumberChangedEvent>(user.UncommittedEvents.Last().AggregateEvent);
        Assert.Equal(id, changed.UserId);
        Assert.Equal("123456789", changed.PhoneNumber);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Restore(deletion + 5, now + 60));
    }

    [Fact]
    public void Create_User_With_Exists_PhoneNumber_Throws_Exception()
    {
        var aggregateEvent = A<UserCreatedEvent>();
        var domainEvent = ADomainEvent<UserAggregate, UserId, UserCreatedEvent>(aggregateEvent, 1);

        Sut.ApplyEvents(new[] { domainEvent });

        Assert.Throws<DomainError>(() => Sut.CreateUser(A<RequestInfo>(),
            1,
            0,
            aggregateEvent.PhoneNumber,
            "0"));
    }

    [Fact]
    public void Create_New_User_Success()
    {
        var phoneNumber = "0";
        var firstName = "0";
        var userId = 1;
        var accessHash = 1;

        Sut.CreateUser(A<RequestInfo>(), userId, accessHash, phoneNumber, firstName);

        Sut.Version.ShouldBe(1);
        Sut.UncommittedEvents.Count().ShouldBe(1);
        var uncommittedEvent = Sut.UncommittedEvents.Single();
        var userCreatedEvent = uncommittedEvent.AggregateEvent.ShouldBeOfType<UserCreatedEvent>();
        userCreatedEvent.PhoneNumber.ShouldBe(phoneNumber);
        userCreatedEvent.UserId.ShouldBe(userId);
        userCreatedEvent.FirstName.ShouldBe(firstName);
        userCreatedEvent.AccessHash.ShouldBe(accessHash);
        userCreatedEvent.Bot.ShouldBeFalse();
    }

    [Fact]
    public void Create_User_With_Empty_FirstName_Throws_Exception()
    {
        Assert.Throws<DomainError>(() => Sut.CreateUser(A<RequestInfo>(),
            1,
            0,
            "0",
            string.Empty));
    }
}