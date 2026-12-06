using System.Text.RegularExpressions;
using EventFlow.Queries;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Bson.Serialization.Serializers;
using MongoDB.Driver;
using Moq;
using MyTelegram.Converters.Mappers.LatestLayer;
using MyTelegram.Domain.Shared;
using MyTelegram.Messenger.Converters.ConverterServices;
using MyTelegram.Messenger.Services.ActionBar;
using MyTelegram.Messenger.Services.Business;
using MyTelegram.Messenger.Services.Caching;
using MyTelegram.Messenger.Services.Impl;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Services.PaidMessages;
using MyTelegram.Messenger.Services.Phone;
using MyTelegram.Messenger.Services.Privacy;
using MyTelegram.Queries;
using MyTelegram.ReadModel.Interfaces;
using MyTelegram.Schema;
using MyTelegram.Services.Services;
using Shouldly;
using TPeerSettings = MyTelegram.Schema.TPeerSettings;

namespace MyTelegram.Messenger.Tests.ActionBar;

/// <summary>
/// Verifies all 4 orthogonal planes of <see cref="PeerSettingsService"/> and asserts TDLib's
/// <c>DialogActionBar::fix</c> / <c>BusinessBotManageBar</c> wire invariants on every output.
/// </summary>
public class PeerSettingsServiceTests
{
    private const long SelfUserId = 2_010_001;
    private const long OtherUserId = 2_010_002;
    private const long BotUserId = MyTelegramConsts.BotUserInitId + 77;
    private const long ChannelId = 800_000_200_001;
    private static readonly Regex Iso2Regex = new("^[A-Z]{2}$", RegexOptions.Compiled);

    private static void AssertTdLibInvariants(TPeerSettings s)
    {
        if (s.PhoneCountry != null)
        {
            Iso2Regex.IsMatch(s.PhoneCountry).ShouldBeTrue(
                $"phone_country '{s.PhoneCountry}' must be 2 uppercase ASCII letters");
        }

        if (!s.BlockContact)
        {
            s.RegistrationMonth.ShouldBeNull("registration_month requires block_contact=true");
            s.PhoneCountry.ShouldBeNull("phone_country requires block_contact=true");
            s.NameChangeDate.ShouldBeNull("name_change_date requires block_contact=true");
            s.PhotoChangeDate.ShouldBeNull("photo_change_date requires block_contact=true");
        }
        else
        {
            s.ReportSpam.ShouldBeTrue("block_contact requires report_spam=true");
            s.AddContact.ShouldBeTrue("block_contact requires add_contact=true");
        }

        if (s.ShareContact)
        {
            s.ReportSpam.ShouldBeFalse("share_contact is mutually exclusive with report_spam");
            s.AddContact.ShouldBeFalse("share_contact is mutually exclusive with add_contact");
            s.BlockContact.ShouldBeFalse("share_contact is mutually exclusive with block_contact");
            s.Autoarchived.ShouldBeFalse("share_contact is mutually exclusive with autoarchived");
            s.RequestChatTitle.ShouldBeNull("share_contact is mutually exclusive with request_chat_*");
        }

        // Shared flag bit 9: request_chat_title & request_chat_date must be set together.
        (s.RequestChatTitle != null).ShouldBe(s.RequestChatDate.HasValue);
        // Shared flag bit 13: business_bot_id & business_bot_manage_url must be set together.
        s.BusinessBotId.HasValue.ShouldBe(s.BusinessBotManageUrl != null);
    }

    private sealed class Harness
    {
        public Mock<IQueryProcessor> QueryProcessor { get; } = new(MockBehavior.Loose);
        public Mock<IUserAppService> UserAppService { get; } = new(MockBehavior.Loose);
        public Mock<IChannelAppService> ChannelAppService { get; } = new(MockBehavior.Loose);
        public Mock<IBlockCacheAppService> BlockCache { get; } = new(MockBehavior.Loose);
        public Mock<IPeerSettingsAppService> LegacyPeerSettings { get; } = new(MockBehavior.Loose);
        public Mock<IPeerSettingsStateStore> StateStore { get; } = new(MockBehavior.Loose);
        public Mock<IPaidMessagesPolicyService> PaidMessages { get; } = new(MockBehavior.Loose);
        public Mock<IBusinessBotNotifier> BusinessBot { get; } = new(MockBehavior.Loose);
        public Mock<IPrivacyAppService> PrivacyApp { get; } = new(MockBehavior.Loose);
        public Mock<IUserConverterService> UserConverter { get; } = new(MockBehavior.Loose);
        public Mock<IUserAccessHashKeyCache> AccessHashCache { get; } = new(MockBehavior.Loose);
        public Mock<IObjectMessageSender> Sender { get; } = new(MockBehavior.Loose);
        public List<BsonDocument> Messages { get; } = [];

        public Harness()
        {
            var self = MockUser(SelfUserId, "79990000001");
            var other = MockUser(OtherUserId, "79990000002",
                createdAt: new DateTime(2024, 5, 10, 0, 0, 0, DateTimeKind.Utc),
                nameChangeDate: 1_710_000_000,
                photoChangeDate: 1_720_000_000);
            var bot = MockUser(BotUserId, "", bot: true);

            UserAppService.Setup(x => x.GetAsync(SelfUserId)).ReturnsAsync(self.Object);
            UserAppService.Setup(x => x.GetAsync(OtherUserId)).ReturnsAsync(other.Object);
            UserAppService.Setup(x => x.GetAsync(BotUserId)).ReturnsAsync(bot.Object);
            QueryProcessor.Setup(x => x.ProcessAsync(It.IsAny<GetContactListBySelfIdAndTargetUserIdQuery>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(Array.Empty<IContactReadModel>());
            QueryProcessor.Setup(x => x.ProcessAsync(It.IsAny<GetJoinRequestsByUserIdQuery>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(Array.Empty<IJoinChannelRequestReadModel>());
            PrivacyApp.Setup(x => x.GetPrivacyListAsync(It.IsAny<long>()))
                .ReturnsAsync(Array.Empty<IPrivacyReadModel>());
        }

        public PeerSettingsService Build()
        {
            var msgCol = CreateInMemoryBsonCollection(Messages);
            var db = new Mock<IMongoDatabase>(MockBehavior.Loose);
            db.Setup(x => x.GetCollection<BsonDocument>("eventflow-messagereadmodel", It.IsAny<MongoCollectionSettings>()))
                .Returns(msgCol.Object);

            return new PeerSettingsService(
                QueryProcessor.Object,
                UserAppService.Object,
                ChannelAppService.Object,
                BlockCache.Object,
                LegacyPeerSettings.Object,
                StateStore.Object,
                PaidMessages.Object,
                BusinessBot.Object,
                PrivacyApp.Object,
                new PrivacyHelper(),
                UserConverter.Object,
                AccessHashCache.Object,
                Sender.Object,
                db.Object);
        }

        public void AddPrivateMessage(long ownerPeerId, long toPeerId, bool isOut)
        {
            Messages.Add(new BsonDocument
            {
                ["_id"] = ObjectId.GenerateNewId().ToString(),
                ["OwnerPeerId"] = ownerPeerId,
                ["ToPeerId"] = toPeerId,
                ["ToPeerType"] = (int)PeerType.User,
                ["Out"] = isOut
            });
        }

        public void AddChannelMessage(long channelId, long senderPeerId)
        {
            Messages.Add(new BsonDocument
            {
                ["_id"] = ObjectId.GenerateNewId().ToString(),
                ["OwnerPeerId"] = channelId,
                ["ToPeerId"] = channelId,
                ["ToPeerType"] = (int)PeerType.Channel,
                ["SenderPeerId"] = senderPeerId
            });
        }
    }

    internal static Mock<IMongoCollection<BsonDocument>> CreateInMemoryBsonCollection(List<BsonDocument> docs)
    {
        var col = new Mock<IMongoCollection<BsonDocument>>(MockBehavior.Loose);
        col.Setup(c => c.FindAsync(
                It.IsAny<FilterDefinition<BsonDocument>>(),
                It.IsAny<FindOptions<BsonDocument, BsonDocument>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((FilterDefinition<BsonDocument> filter,
                FindOptions<BsonDocument, BsonDocument>? _,
                CancellationToken _) =>
            {
                var rendered = filter.Render(
                    new RenderArgs<BsonDocument>(BsonDocumentSerializer.Instance, BsonSerializer.SerializerRegistry));
                var matched = docs.Where(d => MatchesSimpleFilter(d, rendered)).ToList();
                return CreateCursor(matched);
            });
        return col;
    }

    private static bool MatchesSimpleFilter(BsonDocument doc, BsonDocument filter)
    {
        foreach (var el in filter.Elements)
        {
            if (el.Name == "$and" && el.Value.IsBsonArray)
            {
                if (!el.Value.AsBsonArray.All(sub => MatchesSimpleFilter(doc, sub.AsBsonDocument)))
                    return false;
            }
            else if (el.Name == "$or" && el.Value.IsBsonArray)
            {
                if (!el.Value.AsBsonArray.Any(sub => MatchesSimpleFilter(doc, sub.AsBsonDocument)))
                    return false;
            }
            else
            {
                if (!doc.TryGetValue(el.Name, out var actual)) return false;
                if (actual != el.Value) return false;
            }
        }
        return true;
    }

    internal static IAsyncCursor<T> CreateCursor<T>(IReadOnlyList<T> items)
    {
        var cursor = new Mock<IAsyncCursor<T>>(MockBehavior.Loose);
        var moved = false;
        cursor.Setup(c => c.MoveNextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                if (moved) return false;
                moved = true;
                return items.Count > 0;
            });
        cursor.Setup(c => c.MoveNext(It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                if (moved) return false;
                moved = true;
                return items.Count > 0;
            });
        cursor.SetupGet(c => c.Current).Returns(items);
        return cursor.Object;
    }

    private static Mock<IUserReadModel> MockUser(
        long id,
        string phone,
        bool bot = false,
        bool deleted = false,
        bool support = false,
        DateTime? createdAt = null,
        int? nameChangeDate = null,
        int? photoChangeDate = null)
    {
        var m = new Mock<IUserReadModel>(MockBehavior.Loose);
        m.SetupGet(u => u.UserId).Returns(id);
        m.SetupGet(u => u.PhoneNumber).Returns(phone);
        m.SetupGet(u => u.FirstName).Returns($"User{id}");
        m.SetupGet(u => u.Bot).Returns(bot);
        m.SetupGet(u => u.IsDeleted).Returns(deleted);
        m.SetupGet(u => u.Support).Returns(support);
        m.SetupGet(u => u.CreationTime).Returns(createdAt ?? new DateTime(2024, 1, 15, 0, 0, 0, DateTimeKind.Utc));
        m.SetupGet(u => u.NameChangeDate).Returns(nameChangeDate);
        m.SetupGet(u => u.ProfilePhotoUpdateDate).Returns(photoChangeDate);
        return m;
    }

    private static IContactReadModel MockContact(long selfId, long targetId, string phone = "")
    {
        var c = new Mock<IContactReadModel>(MockBehavior.Loose);
        c.SetupGet(x => x.SelfUserId).Returns(selfId);
        c.SetupGet(x => x.TargetUserId).Returns(targetId);
        c.SetupGet(x => x.Phone).Returns(phone);
        return c.Object;
    }

    [Fact]
    public async Task SuspiciousStrangerIncoming_SetsFullBlockReportAddAndAccountInfo()
    {
        var h = new Harness();
        h.AddPrivateMessage(SelfUserId, OtherUserId, isOut: false);
        h.StateStore.Setup(s => s.GetAsync(SelfUserId, It.IsAny<Peer>()))
            .ReturnsAsync(new PeerSettingsStateDocument { Autoarchived = true, GeoDistance = 350 });
        var dialog = new Mock<IDialogReadModel>(MockBehavior.Loose);
        dialog.SetupGet(d => d.FolderId).Returns(1);
        h.QueryProcessor.Setup(q => q.ProcessAsync(It.IsAny<GetDialogByIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(dialog.Object);

        var res = await h.Build().BuildForOwnerAsync(SelfUserId, 1, new Peer(PeerType.User, OtherUserId));

        AssertTdLibInvariants(res.Settings);
        res.Settings.ReportSpam.ShouldBeTrue();
        res.Settings.AddContact.ShouldBeTrue();
        res.Settings.BlockContact.ShouldBeTrue();
        res.Settings.Autoarchived.ShouldBeTrue();
        res.Settings.GeoDistance.ShouldBe(350);
        res.Settings.RegistrationMonth.ShouldBe("05.2024");
        res.Settings.PhoneCountry.ShouldBe("RU");
        res.Settings.NameChangeDate.ShouldBe(1_710_000_000);
        res.Settings.PhotoChangeDate.ShouldBe(1_720_000_000);
        res.Settings.ShareContact.ShouldBeFalse();
    }

    [Fact]
    public async Task OutgoingReply_ClearsSpamBlockAndAccountInfo_LeavesAddContactOnly()
    {
        var h = new Harness();
        h.AddPrivateMessage(SelfUserId, OtherUserId, isOut: false);
        h.AddPrivateMessage(SelfUserId, OtherUserId, isOut: true);

        var res = await h.Build().BuildForOwnerAsync(SelfUserId, 1, new Peer(PeerType.User, OtherUserId));

        AssertTdLibInvariants(res.Settings);
        res.Settings.AddContact.ShouldBeTrue();
        res.Settings.ReportSpam.ShouldBeFalse();
        res.Settings.BlockContact.ShouldBeFalse();
        res.Settings.RegistrationMonth.ShouldBeNull();
        res.Settings.PhoneCountry.ShouldBeNull();
        res.Settings.NameChangeDate.ShouldBeNull();
        res.Settings.PhotoChangeDate.ShouldBeNull();
    }

    [Fact]
    public async Task JoinRequestAdmin_OverridesSpamAndAddContact()
    {
        var h = new Harness();
        h.AddPrivateMessage(SelfUserId, OtherUserId, isOut: false);
        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var jr = new Mock<IJoinChannelRequestReadModel>(MockBehavior.Loose);
        jr.SetupGet(x => x.ChannelId).Returns(ChannelId);
        jr.SetupGet(x => x.Date).Returns(now - 120);
        h.QueryProcessor.Setup(q => q.ProcessAsync(It.IsAny<GetJoinRequestsByUserIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { jr.Object });

        var ch = new Mock<IChannelReadModel>(MockBehavior.Loose);
        ch.SetupGet(c => c.ChannelId).Returns(ChannelId);
        ch.SetupGet(c => c.Title).Returns("Private Broadcast");
        ch.SetupGet(c => c.Broadcast).Returns(true);
        ch.SetupGet(c => c.CreatorId).Returns(OtherUserId);
        ch.SetupGet(c => c.AdminList).Returns([]);
        h.ChannelAppService.Setup(c => c.GetAsync(ChannelId)).ReturnsAsync(ch.Object);

        var res = await h.Build().BuildForOwnerAsync(SelfUserId, 1, new Peer(PeerType.User, OtherUserId));

        AssertTdLibInvariants(res.Settings);
        res.Settings.RequestChatTitle.ShouldBe("Private Broadcast");
        res.Settings.RequestChatDate.ShouldBe(now - 120);
        res.Settings.RequestChatBroadcast.ShouldBeTrue();
        res.Settings.ReportSpam.ShouldBeFalse();
        res.Settings.BlockContact.ShouldBeFalse();
        res.Settings.AddContact.ShouldBeFalse();
    }

    [Fact]
    public async Task ShareContact_ShownWithoutAddContact_WhenTargetAddedUsWithoutPhone()
    {
        var h = new Harness();
        // Target added us without phone; no unsolicited spam message; our default phone privacy is AllowContacts
        // so target cannot see our phone yet.
        h.QueryProcessor.Setup(q => q.ProcessAsync(It.IsAny<GetContactListBySelfIdAndTargetUserIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { MockContact(OtherUserId, SelfUserId, phone: "") });
        h.StateStore.Setup(s => s.GetAsync(SelfUserId, It.IsAny<Peer>()))
            .ReturnsAsync(new PeerSettingsStateDocument { ShareContactPending = true });

        var res = await h.Build().BuildForOwnerAsync(SelfUserId, 1, new Peer(PeerType.User, OtherUserId));

        AssertTdLibInvariants(res.Settings);
        res.Settings.ShareContact.ShouldBeTrue();
        res.Settings.AddContact.ShouldBeFalse();
        res.Settings.ReportSpam.ShouldBeFalse();
        res.Settings.BlockContact.ShouldBeFalse();
    }

    [Fact]
    public async Task HiddenBar_SuppressesMainBar_ButKeepsOrthogonalPlanes()
    {
        var h = new Harness();
        h.AddPrivateMessage(SelfUserId, OtherUserId, isOut: false);
        h.StateStore.Setup(s => s.GetAsync(SelfUserId, It.IsAny<Peer>()))
            .ReturnsAsync(new PeerSettingsStateDocument { BarHidden = true });

        // Self phone privacy is DisallowAll -> need_contacts_exception = true
        var phonePrivacy = new Mock<IPrivacyReadModel>(MockBehavior.Loose);
        phonePrivacy.SetupGet(p => p.PrivacyType).Returns(PrivacyType.PhoneNumber);
        phonePrivacy.SetupGet(p => p.PrivacyValueDataList)
            .Returns([new PrivacyValueData(PrivacyValueType.DisallowAll)]);
        h.PrivacyApp.Setup(p => p.GetPrivacyListAsync(SelfUserId)).ReturnsAsync([phonePrivacy.Object]);

        // Target must pay us 25 Stars -> charge_paid_message_stars = 25
        h.PaidMessages.Setup(p => p.GetRequiredStarsToSendAsync(OtherUserId, SelfUserId)).ReturnsAsync(25L);

        // Connected business bot
        h.BusinessBot.Setup(b => b.FillPeerSettingsAsync(It.IsAny<IPeerSettings>(), SelfUserId, OtherUserId))
            .Callback<IPeerSettings, long, long>((s, _, _) =>
            {
                if (s is TPeerSettings ts)
                {
                    ts.BusinessBotId = BotUserId;
                    ts.BusinessBotManageUrl = "https://t.me/mybizbot";
                    ts.BusinessBotCanReply = true;
                    ts.BusinessBotPaused = false;
                }
            })
            .Returns(Task.CompletedTask);
        var botTlUser = new TUser { Id = BotUserId, Bot = true, FirstName = "BizBot" };
        h.UserConverter.Setup(c => c.GetUserAsync(It.IsAny<IRequestWithAccessHashKeyId>(), BotUserId, true, false, 0))
            .ReturnsAsync(botTlUser);

        var res = await h.Build().BuildForOwnerAsync(SelfUserId, 1, new Peer(PeerType.User, OtherUserId));

        AssertTdLibInvariants(res.Settings);
        // Main bar suppressed
        res.Settings.ReportSpam.ShouldBeFalse();
        res.Settings.AddContact.ShouldBeFalse();
        res.Settings.BlockContact.ShouldBeFalse();
        res.Settings.ShareContact.ShouldBeFalse();
        // Orthogonal planes preserved
        res.Settings.NeedContactsException.ShouldBeTrue();
        res.Settings.ChargePaidMessageStars.ShouldBe(25L);
        res.Settings.BusinessBotId.ShouldBe(BotUserId);
        res.Settings.BusinessBotManageUrl.ShouldBe("https://t.me/mybizbot");
        res.Settings.BusinessBotCanReply.ShouldBeTrue();
        res.Users.Any(u => u is TUser tu && tu.Id == BotUserId).ShouldBeTrue();
    }

    [Fact]
    public async Task DeletedAndBotUsers_NeverEmitAddContactOrNeedContactsException()
    {
        var h = new Harness();
        var deletedId = 2_010_999L;
        h.UserAppService.Setup(x => x.GetAsync(deletedId))
            .ReturnsAsync(MockUser(deletedId, "", deleted: true).Object);
        h.AddPrivateMessage(SelfUserId, BotUserId, isOut: false);
        h.AddPrivateMessage(SelfUserId, deletedId, isOut: false);

        var botRes = await h.Build().BuildForOwnerAsync(SelfUserId, 1, new Peer(PeerType.User, BotUserId));
        var delRes = await h.Build().BuildForOwnerAsync(SelfUserId, 1, new Peer(PeerType.User, deletedId));

        AssertTdLibInvariants(botRes.Settings);
        AssertTdLibInvariants(delRes.Settings);
        botRes.Settings.ReportSpam.ShouldBeTrue();
        botRes.Settings.AddContact.ShouldBeFalse();
        botRes.Settings.BlockContact.ShouldBeFalse();
        botRes.Settings.NeedContactsException.ShouldBeFalse();
        delRes.Settings.ReportSpam.ShouldBeTrue();
        delRes.Settings.AddContact.ShouldBeFalse();
        delRes.Settings.BlockContact.ShouldBeFalse();
        delRes.Settings.NeedContactsException.ShouldBeFalse();
    }

    [Fact]
    public async Task BlockedUser_SuppressesAllMainBarFlags()
    {
        var h = new Harness();
        h.AddPrivateMessage(SelfUserId, OtherUserId, isOut: false);
        h.BlockCache.Setup(b => b.IsBlockedAsync(SelfUserId, OtherUserId)).ReturnsAsync(true);

        var res = await h.Build().BuildForOwnerAsync(SelfUserId, 1, new Peer(PeerType.User, OtherUserId));

        AssertTdLibInvariants(res.Settings);
        res.Settings.ReportSpam.ShouldBeFalse();
        res.Settings.AddContact.ShouldBeFalse();
        res.Settings.BlockContact.ShouldBeFalse();
        res.Settings.ShareContact.ShouldBeFalse();
    }

    [Fact]
    public async Task Channel_LocationGroup_SetsReportGeoForNonAdminOnly()
    {
        var h = new Harness();
        var ch = new Mock<IChannelReadModel>(MockBehavior.Loose);
        ch.SetupGet(c => c.ChannelId).Returns(ChannelId);
        ch.SetupGet(c => c.Broadcast).Returns(false);
        ch.SetupGet(c => c.CreatorId).Returns(OtherUserId);
        ch.SetupGet(c => c.AdminList).Returns([]);
        ch.SetupGet(c => c.GeoPoint).Returns(new GeoPoint(55.75, 37.61, 0));
        h.ChannelAppService.Setup(c => c.GetAsync(ChannelId)).ReturnsAsync(ch.Object);

        var nonAdminRes = await h.Build().BuildForOwnerAsync(SelfUserId, 1, new Peer(PeerType.Channel, ChannelId));
        var adminRes = await h.Build().BuildForOwnerAsync(OtherUserId, 1, new Peer(PeerType.Channel, ChannelId));

        AssertTdLibInvariants(nonAdminRes.Settings);
        nonAdminRes.Settings.ReportGeo.ShouldBeTrue();
        adminRes.Settings.ReportGeo.ShouldBeFalse();
    }

    [Fact]
    public async Task Channel_NewSmallGroup_SetsInviteMembersForCreator()
    {
        var h = new Harness();
        var ch = new Mock<IChannelReadModel>(MockBehavior.Loose);
        ch.SetupGet(c => c.ChannelId).Returns(ChannelId);
        ch.SetupGet(c => c.Broadcast).Returns(false);
        ch.SetupGet(c => c.CreatorId).Returns(SelfUserId);
        ch.SetupGet(c => c.AdminList).Returns([]);
        ch.SetupGet(c => c.Date).Returns((int)DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 60);
        ch.SetupGet(c => c.ParticipantsCount).Returns(2);
        h.ChannelAppService.Setup(c => c.GetAsync(ChannelId)).ReturnsAsync(ch.Object);

        var res = await h.Build().BuildForOwnerAsync(SelfUserId, 1, new Peer(PeerType.Channel, ChannelId));

        AssertTdLibInvariants(res.Settings);
        res.Settings.InviteMembers.ShouldBeTrue();
    }

    [Fact]
    public async Task Channel_InvitedByNonContact_SetsReportSpamUntilUserSendsMessage()
    {
        var h = new Harness();
        var ch = new Mock<IChannelReadModel>(MockBehavior.Loose);
        ch.SetupGet(c => c.ChannelId).Returns(ChannelId);
        ch.SetupGet(c => c.Broadcast).Returns(false);
        ch.SetupGet(c => c.CreatorId).Returns(OtherUserId);
        ch.SetupGet(c => c.AdminList).Returns([]);
        ch.SetupGet(c => c.ParticipantsCount).Returns(50);
        h.ChannelAppService.Setup(c => c.GetAsync(ChannelId)).ReturnsAsync(ch.Object);

        var member = new Mock<IChannelMemberReadModel>(MockBehavior.Loose);
        member.SetupGet(m => m.ChatJoinType).Returns(ChatJoinType.InvitedByAdmin);
        member.SetupGet(m => m.InviterId).Returns(OtherUserId);
        h.QueryProcessor.Setup(q => q.ProcessAsync(It.IsAny<GetChannelMemberByUserIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(member.Object);

        var beforeSend = await h.Build().BuildForOwnerAsync(SelfUserId, 1, new Peer(PeerType.Channel, ChannelId));
        beforeSend.Settings.ReportSpam.ShouldBeTrue();

        h.AddChannelMessage(ChannelId, SelfUserId);
        var afterSend = await h.Build().BuildForOwnerAsync(SelfUserId, 1, new Peer(PeerType.Channel, ChannelId));
        afterSend.Settings.ReportSpam.ShouldBeFalse();
    }

    [Fact]
    public void PeerSettingsMapper_MapsAllActionBarFields()
    {
        var mapper = new PeerSettingsMapper();
        var src = new MyTelegram.PeerSettings
        {
            ReportSpam = true,
            AddContact = true,
            BlockContact = true,
            Autoarchived = true,
            InviteMembers = false,
            GeoDistance = 420,
            BusinessBotPaused = true,
            BusinessBotCanReply = true,
            BusinessBotId = BotUserId,
            BusinessBotManageUrl = "https://t.me/biz"
        };

        var dst = mapper.Map(src);
        dst.ReportSpam.ShouldBeTrue();
        dst.AddContact.ShouldBeTrue();
        dst.BlockContact.ShouldBeTrue();
        dst.Autoarchived.ShouldBeTrue();
        dst.GeoDistance.ShouldBe(420);
        dst.BusinessBotPaused.ShouldBeTrue();
        dst.BusinessBotCanReply.ShouldBeTrue();
        dst.BusinessBotId.ShouldBe(BotUserId);
        dst.BusinessBotManageUrl.ShouldBe("https://t.me/biz");
    }
}
