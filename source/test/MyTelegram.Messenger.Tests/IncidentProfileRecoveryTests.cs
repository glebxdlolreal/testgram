using MyTelegram.Domain.Aggregates.User;

namespace MyTelegram.Messenger.Tests;

public sealed class IncidentProfileRecoveryTests
{
    private readonly RequestInfo _request = RequestInfo.Empty with { UserId = 42, RequestId = Guid.NewGuid() };
    private sealed class TestUser() : UserAggregate(UserId.Create(42))
    {
        public Task<UserSnapshot> Snapshot() => CreateSnapshotAsync(default);
    }

    private readonly TestUser _user = new();
    private readonly RestoreAccountProfileCommandHandler _handler = new();
    private static readonly IncidentProfile Before = new("Changed", "Name", "Changed bio");
    private static readonly IncidentProfile After = new("Original", "", "");

    public IncidentProfileRecoveryTests()
    {
        _user.CreateUser(RequestInfo.Empty, 42, 1, "0", After.FirstName);
        _user.UpdateProfile(RequestInfo.Empty, Before.FirstName, Before.LastName, Before.About);
    }

    private RestoreAccountProfileCommand Plan() => new(_user.Id, _request, _user.Version, Before, After);

    private async Task Reject(RestoreAccountProfileCommand plan)
    {
        var version = _user.Version;
        await Assert.ThrowsAsync<InvalidOperationException>(() => _handler.ExecuteAsync(_user, plan, default));
        Assert.Equal(version, _user.Version);
    }

    [Fact]
    public async Task Restores_only_profile_fields_once_with_the_journal_request_id()
    {
        var plan = Plan();
        var version = _user.Version;
        await _handler.ExecuteAsync(_user, plan, default);
        Assert.Equal(version + 1, _user.Version);
        var update = Assert.IsType<UserProfileUpdatedEvent>(_user.UncommittedEvents.Last().AggregateEvent);
        Assert.Equal(_request.RequestId, update.RequestInfo.RequestId);
        Assert.Equal(42, update.UserId);
        Assert.Equal(After.FirstName, update.FirstName);
        Assert.Null(update.LastName);
        Assert.Equal("", update.About);
        await Reject(plan);
    }

    [Fact]
    public async Task Rejects_a_later_edit_even_if_the_profile_looks_identical_again()
    {
        var plan = Plan();
        _user.UpdateAbout("New");
        _user.UpdateAbout(Before.About);
        await Reject(plan);
    }

    [Fact]
    public async Task Rejects_wrong_user_missing_journal_id_or_stale_projection()
    {
        await Reject(new(_user.Id, _request with { UserId = 43 }, _user.Version, Before, After));
        await Reject(new(_user.Id, _request with { RequestId = Guid.Empty }, _user.Version, Before, After));
        await Reject(new(_user.Id, _request, _user.Version, Before with { About = "" }, After));
    }

    [Fact]
    public async Task Rejects_protected_and_deleted_users_even_at_current_version()
    {
        _user.SetSupport(true);
        await Reject(Plan());
        _user.SetSupport(false);
        _user.DeleteAccount(RequestInfo.Empty, "", 1);
        await Reject(new(_user.Id, _request, _user.Version, new("", "", ""), After));
    }

    [Fact]
    public async Task Support_protection_survives_a_snapshot()
    {
        _user.SetSupport(true);
        var state = new UserState();
        state.LoadFromSnapshot(await _user.Snapshot());
        Assert.True(state.Support);
    }
}
