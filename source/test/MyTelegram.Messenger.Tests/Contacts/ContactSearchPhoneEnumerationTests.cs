using System.Linq.Expressions;
using EventFlow.Queries;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using MongoDB.Driver;
using MyTelegram.EventFlow.ReadStores;
using MyTelegram.Messenger.Tests.Stats;
using MyTelegram.Messenger.Services.Impl;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Queries;
using MyTelegram.QueryHandlers.MongoDB.User;
using MyTelegram.ReadModel.Interfaces;
using MyTelegram.ReadModel.MongoDB;
using MyTelegram.Services.Services;

namespace MyTelegram.Messenger.Tests.Contacts;

/// <summary>
/// contacts.search must not enumerate accounts by a partial phone number. Typing a prefix such as
/// "7999" used to return every non-contact whose number contained it. Non-contacts are discoverable
/// only by their complete number, and only when privacyKeyAddedByPhone allows the caller.
/// See https://corefork.telegram.org/method/contacts.search and
/// https://corefork.telegram.org/api/privacy
/// </summary>
public class ContactSearchPhoneEnumerationTests
{
    private const long SelfUserId = 1_000_001;

    private static readonly List<UserReadModel> Users =
    [
        User(2_000_001, "79991112233", "Alice"),
        User(2_000_002, "79994445566", "Bob"),
        User(2_000_003, "79990000000", "Carol"),
        User(2_000_004, "79995550001", "Alice Public", userName: "alicepub"),
        User(2_000_005, "79995550002", "Alice Collectible",
            usernames: [new UsernameInfo { Username = "alicenft", Editable = false, Active = true }]),
        User(2_000_006, "79995550003", "Alice Hidden",
            usernames: [new UsernameInfo { Username = "alicehidden", Editable = false, Active = false }])
    ];

    [Theory]
    [InlineData("7999")]
    [InlineData("+7999")]
    [InlineData("999111")]
    [InlineData("7999111223")]
    public async Task Global_keyword_search_never_matches_phone_numbers(string keyword)
    {
        var handler = new SearchUserByKeywordQueryHandler(CreateStore().Object);

        var found = await handler.ExecuteQueryAsync(new SearchUserByKeywordQuery(keyword, 50), CancellationToken.None);

        found.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("7999")]
    [InlineData("+7999")]
    [InlineData("+7 999")]
    [InlineData("7999111223")]
    public async Task Partial_phone_number_returns_no_users(string keyword)
    {
        var service = CreateService(addedByPhoneAllowed: true);

        var output = await service.SearchAsync(SelfUserId, keyword, 50);

        output.UserList.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("79991112233")]
    [InlineData("+79991112233")]
    [InlineData("+7 (999) 111-22-33")]
    public async Task Complete_phone_number_finds_user_when_privacy_allows(string keyword)
    {
        var service = CreateService(addedByPhoneAllowed: true);

        var output = await service.SearchAsync(SelfUserId, keyword, 50);

        output.UserList.Select(p => p.UserId).ShouldBe([2_000_001L]);
    }

    [Fact]
    public async Task Complete_phone_number_is_hidden_when_added_by_phone_privacy_denies()
    {
        var service = CreateService(addedByPhoneAllowed: false);

        var output = await service.SearchAsync(SelfUserId, "+79991112233", 50);

        output.UserList.ShouldBeEmpty();
    }

    [Fact]
    public async Task Name_search_finds_non_contacts_only_when_they_have_a_public_username()
    {
        var service = CreateService(addedByPhoneAllowed: true);

        var output = await service.SearchAsync(SelfUserId, "Alice", 50);

        output.UserList.Select(p => p.UserId).OrderBy(p => p).ShouldBe([2_000_004L, 2_000_005L]);
    }

    [Fact]
    public async Task Keyword_search_without_the_public_flag_still_matches_by_name()
    {
        var handler = new SearchUserByKeywordQueryHandler(CreateStore().Object);

        var found = await handler.ExecuteQueryAsync(new SearchUserByKeywordQuery("Alice", 50), CancellationToken.None);

        found.Select(p => p.UserId).OrderBy(p => p)
            .ShouldBe([2_000_001L, 2_000_004L, 2_000_005L, 2_000_006L]);
    }

    [RequiresMongoDbFact]
    public async Task Public_username_filter_translates_for_mongodb()
    {
        MongoDbTestSerializers.EnsureRegistered();
        using var mongo = EmbeddedMongoServer.Start();
        var collection = mongo.Database.GetCollection<UserReadModel>("eventflow-userreadmodel");
        await collection.InsertManyAsync(Users);

        var store = new Mock<IQueryOnlyReadModelStore<UserReadModel>>(MockBehavior.Strict);
        store
            .Setup(p => p.FindAsync(It.IsAny<Expression<Func<UserReadModel, bool>>>(), It.IsAny<int>(), It.IsAny<int>(),
                It.IsAny<SortOptions<UserReadModel>?>(), It.IsAny<CancellationToken>()))
            .Returns(async (Expression<Func<UserReadModel, bool>> filter, int skip, int limit,
                SortOptions<UserReadModel>? _, CancellationToken ct) =>
                (IReadOnlyCollection<UserReadModel>)await collection.Find(filter).Skip(skip).Limit(limit).ToListAsync(ct));
        var handler = new SearchUserByKeywordQueryHandler(store.Object);

        var found = await handler.ExecuteQueryAsync(new SearchUserByKeywordQuery("Alice", 50, OnlyPublicUsers: true),
            CancellationToken.None);
        var byPhone = await handler.ExecuteQueryAsync(new SearchUserByKeywordQuery("7999", 50), CancellationToken.None);

        found.Select(p => p.UserId).OrderBy(p => p).ShouldBe([2_000_004L, 2_000_005L]);
        byPhone.ShouldBeEmpty();
    }

    private static ContactAppService CreateService(bool addedByPhoneAllowed)
    {
        var store = CreateStore();
        var searchHandler = new SearchUserByKeywordQueryHandler(store.Object);
        var phoneHandler = new GetUserByPhoneNumberQueryHandler(store.Object);

        var queryProcessor = new Mock<IQueryProcessor>(MockBehavior.Loose) { DefaultValue = DefaultValue.Empty };
        queryProcessor
            .Setup(p => p.ProcessAsync(It.IsAny<SearchUserByKeywordQuery>(), It.IsAny<CancellationToken>()))
            .Returns((SearchUserByKeywordQuery q, CancellationToken ct) => searchHandler.ExecuteQueryAsync(q, ct));
        queryProcessor
            .Setup(p => p.ProcessAsync(It.IsAny<GetUserByPhoneNumberQuery>(), It.IsAny<CancellationToken>()))
            .Returns((GetUserByPhoneNumberQuery q, CancellationToken ct) => phoneHandler.ExecuteQueryAsync(q, ct));
        queryProcessor
            .Setup(p => p.ProcessAsync(It.IsAny<SearchContactQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<IContactReadModel>());
        queryProcessor
            .Setup(p => p.ProcessAsync(It.IsAny<SearchUserNameQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<IUserNameReadModel>());
        queryProcessor
            .Setup(p => p.ProcessAsync(It.IsAny<GetChannelIdsByKeywordQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<long>());

        var userAppService = new Mock<IUserAppService>(MockBehavior.Loose);
        userAppService.Setup(p => p.GetListAsync(It.IsAny<IEnumerable<long>>()))
            .ReturnsAsync((IEnumerable<long> ids) => Users.Where(u => ids.Contains(u.UserId)).ToList<IUserReadModel>());
        var channelAppService = new Mock<IChannelAppService>(MockBehavior.Loose);
        channelAppService.Setup(p => p.GetListAsync(It.IsAny<IEnumerable<long>>()))
            .ReturnsAsync(Array.Empty<IChannelReadModel>());
        var photoAppService = new Mock<IPhotoAppService>(MockBehavior.Loose);
        photoAppService.Setup(p => p.GetPhotosAsync(It.IsAny<IReadOnlyCollection<IUserReadModel>>(),
                It.IsAny<IReadOnlyCollection<IContactReadModel>?>(), It.IsAny<IReadOnlyCollection<IChannelReadModel>?>()))
            .ReturnsAsync(Array.Empty<IPhotoReadModel>());

        var privacy = new Mock<IPrivacyAppService>(MockBehavior.Loose) { DefaultValue = DefaultValue.Empty };
        privacy.Setup(p => p.GetPrivacyListAsync(It.IsAny<IReadOnlyList<long>>()))
            .ReturnsAsync(Array.Empty<IPrivacyReadModel>());
        privacy
            .Setup(p => p.ApplyPrivacyAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<Action<PrivacyValueType>>(),
                It.Is<List<PrivacyType>>(l => l.Contains(PrivacyType.AddedByPhone))))
            .Returns((long _, long _, Action<PrivacyValueType> onDenied, List<PrivacyType> _) =>
            {
                if (!addedByPhoneAllowed)
                {
                    onDenied(PrivacyValueType.DisallowAll);
                }

                return Task.CompletedTask;
            });

        var options = new Mock<IOptionsMonitor<MyTelegramMessengerServerOptions>>();
        options.Setup(p => p.CurrentValue).Returns(new MyTelegramMessengerServerOptions { EnableSearchNonContacts = true });

        return new ContactAppService(
            queryProcessor.Object,
            photoAppService.Object,
            channelAppService.Object,
            userAppService.Object,
            new Mock<IPeerHelper>(MockBehavior.Loose).Object,
            privacy.Object,
            NullLogger<ContactAppService>.Instance,
            options.Object);
    }

    private static Mock<IQueryOnlyReadModelStore<UserReadModel>> CreateStore()
    {
        var store = new Mock<IQueryOnlyReadModelStore<UserReadModel>>(MockBehavior.Strict);
        store
            .Setup(p => p.FindAsync(It.IsAny<Expression<Func<UserReadModel, bool>>>(), It.IsAny<int>(), It.IsAny<int>(),
                It.IsAny<SortOptions<UserReadModel>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Expression<Func<UserReadModel, bool>> filter, int skip, int limit,
                SortOptions<UserReadModel>? _, CancellationToken _) =>
            {
                var q = Users.AsQueryable().Where(filter).Skip(skip);
                return (limit > 0 ? q.Take(limit) : q).ToList();
            });
        store
            .Setup(p => p.FirstOrDefaultAsync(It.IsAny<Expression<Func<UserReadModel, bool>>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((Expression<Func<UserReadModel, bool>> filter, CancellationToken _) =>
                Users.AsQueryable().FirstOrDefault(filter));
        return store;
    }

    private static UserReadModel User(long userId, string phone, string firstName, string? userName = null,
        List<UsernameInfo>? usernames = null)
    {
        var user = new UserReadModel { Id = userId.ToString(), UserId = userId };
        Set(user, nameof(IUserReadModel.PhoneNumber), phone);
        Set(user, nameof(IUserReadModel.FirstName), firstName);
        Set(user, nameof(IUserReadModel.UserName), userName);
        Set(user, nameof(IUserReadModel.Usernames), usernames);
        return user;
    }

    private static void Set(UserReadModel user, string property, object? value) =>
        typeof(MyTelegram.ReadModel.Impl.UserReadModel).GetProperty(property)!.SetValue(user, value);
}
