using System.Buffers;
using System.Linq.Expressions;
using System.Reflection;
using EventFlow;
using EventFlow.Aggregates;
using EventFlow.Aggregates.ExecutionResults;
using EventFlow.Commands;
using EventFlow.Queries;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MongoDB.Driver;
using Moq;
using MyTelegram.Core;
using MyTelegram.Domain.Aggregates.Contact;
using MyTelegram.Domain.Aggregates.User;
using MyTelegram.EventFlow.ReadStores;
using MyTelegram.Messenger.Converters.ConverterServices;
using MyTelegram.Messenger.Converters.ConverterServices.Contacts;
using MyTelegram.Messenger.Handlers.LatestLayer.Account;
using MyTelegram.Messenger.Handlers.LatestLayer.Contacts;
using MyTelegram.Messenger.Services;
using MyTelegram.Messenger.Services.ActionBar;
using MyTelegram.Messenger.Services.Caching;
using MyTelegram.Messenger.Services.Contacts;
using MyTelegram.Messenger.Services.Hashing;
using MyTelegram.Messenger.Services.Impl;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Services.Privacy;
using MyTelegram.Messenger.Services.Profile;
using MyTelegram.Queries;
using MyTelegram.ReadModel.Impl;
using MyTelegram.ReadModel.Interfaces;
using MyTelegram.Schema;
using MyTelegram.Schema.Contacts;
using MyTelegram.Services.Services;

namespace MyTelegram.Messenger.Tests.Contacts;

public class ContactsApiHandlersTests
{
    private const long SelfId = 2_000_001;
    private const long UserBId = 2_000_002;
    private const long UserCId = 2_000_003;
    private const long BotId = MyTelegramConsts.BotUserInitId + 1;

    // ─────────────────────────── Helpers & Hashing ───────────────────────────

    [Theory]
    [InlineData("+7 (999) 123-45-67", "79991234567")]
    [InlineData(" +1-555.123.4567 ", "15551234567")]
    [InlineData("42777", "42777")]
    [InlineData("abc12345", "")]
    [InlineData("12", "")]
    [InlineData("+7+9991234567", "")]
    [InlineData("", "")]
    public void ContactPhoneHelper_normalizes_and_validates_phones(string input, string expected)
    {
        ContactPhoneHelper.NormalizePhone(input).ShouldBe(expected);
    }

    [Fact]
    public void ContactPhoneHelper_ComputeContactsHash_matches_TDLib_and_HashCalculator_is_unsigned()
    {
        long[] ids = [2_000_009, 2_000_002, 5_123_456_789, 2_000_002];
        var savedCount = 42;

        var actual = ContactPhoneHelper.ComputeContactsHash(savedCount, ids);
        var expected = VectorHashHelper.ComputeHash([42L, 2_000_002L, 2_000_009L, 5_123_456_789L]);
        actual.ShouldBe(expected);

        var calc = new HashCalculator();
        var bigSequence = new long[] { 10, 5_000_000_001L, 6_000_000_002L, 7_000_000_003L, 8_000_000_004L };
        calc.GetHash(bigSequence).ShouldBe(VectorHashHelper.ComputeHash(bigSequence));
    }

    [Fact]
    public void ContactNoteHelper_enforces_TDLib_entity_allowlist_and_clears_whitespace()
    {
        var note = new TTextWithEntities
        {
            Text = "Met at summit with link and code",
            Entities = new TVector<IMessageEntity>(
                new TMessageEntityBold { Offset = 0, Length = 3 },
                new TMessageEntityItalic { Offset = 4, Length = 2 },
                new TMessageEntityUnderline { Offset = 7, Length = 6 },
                new TMessageEntityStrike { Offset = 14, Length = 4 },
                new TMessageEntitySpoiler { Offset = 19, Length = 4 },
                new TMessageEntityCustomEmoji { Offset = 0, Length = 1, DocumentId = 12345 },
                new TMessageEntityBlockquote { Offset = 0, Length = 3 },
                new TMessageEntityTextUrl { Offset = 19, Length = 4, Url = "https://example.com" },
                new TMessageEntityCode { Offset = 28, Length = 4 },
                new TMessageEntityMention { Offset = 0, Length = 3 })
        };

        var (text, bytes) = ContactNoteHelper.Normalize(note);
        text.ShouldBe(note.Text);
        var entities = ContactNoteHelper.DeserializeEntities(bytes);
        entities.Count.ShouldBe(6);
        entities.Any(e => e is TMessageEntityBlockquote or TMessageEntityTextUrl or TMessageEntityCode or TMessageEntityMention).ShouldBeFalse();

        var (wsText, wsBytes) = ContactNoteHelper.Normalize(new TTextWithEntities { Text = "   \t\n ", Entities = [] });
        wsText.ShouldBeNull();
        wsBytes.ShouldBeNull();
    }

    // ─────────────────────────── getContacts / getContactIDs / getSaved ───────────────────────────

    [Fact]
    public async Task GetContactsHandler_computes_client_hash_excludes_self_and_returns_NotModified()
    {
        var contacts = new[]
        {
            MockContact(SelfId, UserCId, "Carol", "79990000003"),
            MockContact(SelfId, UserBId, "Bob", "79990000002")
        };
        var mutual = new[]
        {
            contacts[0],
            contacts[1],
            MockContact(UserBId, SelfId, "Me", "79990000001")
        };

        var qp = new Mock<IQueryProcessor>();
        qp.Setup(q => q.ProcessAsync(It.IsAny<GetContactsByUserIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(contacts);
        qp.Setup(q => q.ProcessAsync(It.IsAny<GetImportedContactCountByUserIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(7);
        qp.Setup(q => q.ProcessAsync(It.IsAny<GetContactListQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(mutual);

        var userApp = new Mock<IUserAppService>();
        userApp.Setup(u => u.GetListAsync(It.IsAny<IEnumerable<long>>()))
            .ReturnsAsync([MockUser(UserBId, "Bob"), MockUser(UserCId, "Carol")]);

        var converter = new Mock<IUserConverterService>();
        converter.Setup(c => c.GetUserListAsync(It.IsAny<IRequestWithAccessHashKeyId>(), It.IsAny<List<long>>(), false, false, 222))
            .ReturnsAsync([
                new TUser { Id = UserBId, FirstName = "Bob", Contact = true, MutualContact = true },
                new TUser { Id = UserCId, FirstName = "Carol", Contact = true }
            ]);

        var handler = new GetContactsHandler(qp.Object, converter.Object, userApp.Object);
        var res = await InvokeAsync<IContacts>(handler, SelfId, new RequestGetContacts { Hash = 0 });

        var tContacts = res.ShouldBeOfType<TContacts>();
        tContacts.SavedCount.ShouldBe(7);
        tContacts.Users.Select(u => u.Id).ShouldBe([UserBId, UserCId]); // self is NOT included
        tContacts.Contacts.Select(c => (c.UserId, c.Mutual)).ShouldBe([(UserBId, true), (UserCId, false)]);

        var clientHash = ContactPhoneHelper.ComputeContactsHash(7, [UserBId, UserCId]);
        var notMod = await InvokeAsync<IContacts>(handler, SelfId, new RequestGetContacts { Hash = clientHash });
        notMod.ShouldBeOfType<TContactsNotModified>();
    }

    [Fact]
    public async Task GetContactIDsHandler_includes_zeros_for_unresolved_imported_contacts()
    {
        var qp = new Mock<IQueryProcessor>();
        qp.Setup(q => q.ProcessAsync(It.IsAny<GetContactUserIdListQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([UserCId, UserBId]);
        qp.Setup(q => q.ProcessAsync(It.IsAny<GetImportedContactsByUserIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                MockImported(SelfId, UserBId, "79990000002", "Bob", 1700000000),
                MockImported(SelfId, 0, "79990009991", "Unreg1", 1700000001),
                MockImported(SelfId, 0, "79990009992", "Hidden", 1700000002)
            ]);

        var userApp = new Mock<IUserAppService>();
        userApp.Setup(u => u.GetListAsync(It.IsAny<IEnumerable<long>>()))
            .ReturnsAsync([MockUser(UserBId, "Bob"), MockUser(UserCId, "Carol")]);

        var handler = new GetContactIDsHandler(qp.Object, userApp.Object);
        var ids = await InvokeAsync<TVector<int>>(handler, SelfId, new RequestGetContactIDs { Hash = 0 });

        ids.ShouldBe([(int)UserBId, (int)UserCId, 0, 0]);
    }

    [Fact]
    public async Task GetSavedHandler_requires_takeout_and_returns_dates_and_deduplicated_contacts()
    {
        var qp = new Mock<IQueryProcessor>();
        qp.Setup(q => q.ProcessAsync(It.IsAny<GetImportedContactsByUserIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                MockImported(SelfId, UserBId, "79990000002", "Bob", 1712345678),
                MockImported(SelfId, UserBId, "+7 999 000 00 02", "Bob Dup", 1712345679),
                MockImported(SelfId, 0, "79990009999", "Unreg", 1712345999)
            ]);

        var handler = new GetSavedHandler(qp.Object);

        var ex = await Should.ThrowAsync<RpcException>(() =>
            InvokeAsync<TVector<ISavedContact>>(handler, SelfId, new RequestGetSaved()));
        ex.RpcError.Message.ShouldBe("TAKEOUT_REQUIRED");

        using (TakeoutContext.Enter(new TakeoutSessionScope(999, Contacts: true)))
        {
            var saved = await InvokeAsync<TVector<ISavedContact>>(handler, SelfId, new RequestGetSaved());
            saved.Count.ShouldBe(2);
            var list = saved.OfType<TSavedPhoneContact>().ToList();
            list.ShouldContain(c => c.Phone == "79990000002" && c.Date == 1712345678);
            list.ShouldContain(c => c.Phone == "79990009999" && c.Date == 1712345999);
        }
    }

    // ─────────────────────────── importContacts ───────────────────────────

    [Fact]
    public async Task ImportContactsHandler_resolves_via_db_enforces_privacy_computes_popular_invites_and_retry_contacts()
    {
        var cmdBus = new Mock<ICommandBus>();
        cmdBus.Setup(b => b.PublishAsync(It.IsAny<ICommand<ImportedContactAggregate, ImportedContactId, IExecutionResult>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ExecutionResult.Success());
        cmdBus.Setup(b => b.PublishAsync(It.IsAny<ICommand<ContactAggregate, ContactId, IExecutionResult>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ExecutionResult.Success());

        var qp = new Mock<IQueryProcessor>();
        qp.Setup(q => q.ProcessAsync(It.IsAny<GetUsersByPhoneNumberListQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                MockUser(UserBId, "Bob", phone: "79990000002"),
                MockUser(UserCId, "HiddenCarol", phone: "79990000003")
            ]);
        qp.Setup(q => q.ProcessAsync(It.IsAny<GetImportedContactCountsByPhonesQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, int> { ["79999998877"] = 5 });

        var privacy = new Mock<IPrivacyAppService>();
        privacy.Setup(p => p.ApplyPrivacyListAsync(SelfId, It.IsAny<IReadOnlyList<long>>(), It.IsAny<Action<PrivacyValueType, long>>(), It.IsAny<List<PrivacyType>>()))
            .Callback<long, IReadOnlyList<long>, Action<PrivacyValueType, long>, List<PrivacyType>>((_, _, cb, _) =>
            {
                // UserC disallows AddedByPhone
                cb(PrivacyValueType.DisallowAll, UserCId);
            })
            .Returns(Task.CompletedTask);

        var converter = new Mock<IUserConverterService>();
        converter.Setup(c => c.GetUserListAsync(It.IsAny<IRequestWithAccessHashKeyId>(), It.IsAny<List<long>>(), false, false, 222))
            .ReturnsAsync([new TUser { Id = UserBId, FirstName = "My Bob", Contact = true, MutualContact = true }]);

        var peerSettings = new Mock<IPeerSettingsService>();
        peerSettings.Setup(p => p.BuildAsync(It.IsAny<IRequestWithAccessHashKeyId>(), It.IsAny<Peer>(), 222))
            .ReturnsAsync(new PeerSettingsResult(new TPeerSettings(), [], []));

        var sender = new Mock<IObjectMessageSender>();
        var handler = new ImportContactsHandler(cmdBus.Object, qp.Object, privacy.Object, converter.Object, peerSettings.Object, sender.Object);

        // Empty list returns empty without throwing
        var emptyRes = await InvokeAsync<IImportedContacts>(handler, SelfId, new RequestImportContacts { Contacts = [] });
        var emptyTyped = emptyRes.ShouldBeOfType<TImportedContacts>();
        emptyTyped.Imported.ShouldBeEmpty();

        // Batch with formatted phone, privacy-hidden registered user, and unregistered phone
        var res = await InvokeAsync<IImportedContacts>(handler, SelfId, new RequestImportContacts
        {
            Contacts = new TVector<IInputContact>(
                new TInputPhoneContact { ClientId = 1, Phone = "+7 (999) 000-00-02", FirstName = "My Bob", LastName = "" },
                new TInputPhoneContact { ClientId = 2, Phone = "+7 999 000 00 03", FirstName = "Carol", LastName = "" },
                new TInputPhoneContact { ClientId = 3, Phone = "+7-999-999-88-77", FirstName = "Unregistered", LastName = "" })
        });

        var imported = res.ShouldBeOfType<TImportedContacts>();
        imported.Imported.Count.ShouldBe(1);
        imported.Imported[0].UserId.ShouldBe(UserBId);
        imported.Imported[0].ClientId.ShouldBe(1);
        imported.Users.Count.ShouldBe(1);
        imported.Users[0].ShouldBeOfType<TUser>().FirstName.ShouldBe("My Bob");
        // Only truly unregistered clientId=3 appears in popular_invites; privacy-hidden clientId=2 does NOT leak.
        imported.PopularInvites.Count.ShouldBe(1);
        imported.PopularInvites[0].ClientId.ShouldBe(3);
        imported.PopularInvites[0].Importers.ShouldBe(5);
        imported.RetryContacts.ShouldBeEmpty();
    }

    // ─────────────────────────── resolvePhone ───────────────────────────

    [Fact]
    public async Task ResolvePhoneHandler_normalizes_filters_deleted_and_uses_bidirectional_converter()
    {
        var qp = new Mock<IQueryProcessor>();
        qp.Setup(q => q.ProcessAsync(new GetUserByPhoneNumberQuery("79990000002"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(MockUser(UserBId, "Bob", phone: "79990000002"));
        qp.Setup(q => q.ProcessAsync(new GetUserByPhoneNumberQuery("79990000099"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(MockUser(2_000_099, "Deleted", phone: "79990000099", isDeleted: true));

        var privacy = new Mock<IPrivacyAppService>();
        var converter = new Mock<IUserConverterService>();
        converter.Setup(c => c.GetUserAsync(It.IsAny<IRequestWithAccessHashKeyId>(), UserBId, false, false, 222))
            .ReturnsAsync(new TUser { Id = UserBId, FirstName = "Bob", Contact = true, MutualContact = true });

        var handler = new ResolvePhoneHandler(qp.Object, privacy.Object, converter.Object);

        var resolved = await InvokeAsync<IResolvedPeer>(handler, SelfId, new RequestResolvePhone { Phone = "+7 (999) 000-00-02" });
        var typed = resolved.ShouldBeOfType<TResolvedPeer>();
        typed.Peer.ShouldBeOfType<TPeerUser>().UserId.ShouldBe(UserBId);
        typed.Users[0].ShouldBeOfType<TUser>().MutualContact.ShouldBeTrue();

        var deletedEx = await Should.ThrowAsync<RpcException>(() =>
            InvokeAsync<IResolvedPeer>(handler, SelfId, new RequestResolvePhone { Phone = "+7 999 000 00 99" }));
        deletedEx.RpcError.Message.ShouldBe("PHONE_NOT_OCCUPIED");
    }

    // ─────────────────────────── addContact / acceptContact ───────────────────────────

    [Fact]
    public async Task AddContactHandler_preserves_existing_phone_on_edit_and_does_not_retrigger_share_contact()
    {
        AddContactCommand? published = null;
        var cmdBus = new Mock<ICommandBus>();
        cmdBus.Setup(b => b.PublishAsync(It.IsAny<AddContactCommand>(), It.IsAny<CancellationToken>()))
            .Callback<ICommand<ContactAggregate, ContactId, IExecutionResult>, CancellationToken>((c, _) => published = (AddContactCommand)c)
            .ReturnsAsync(ExecutionResult.Success());

        var qp = new Mock<IQueryProcessor>();
        qp.Setup(q => q.ProcessAsync(It.IsAny<GetContactListBySelfIdAndTargetUserIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([MockContact(SelfId, UserBId, "Old Bob", "79990000002")]);

        var userApp = new Mock<IUserAppService>();
        userApp.Setup(u => u.GetAsync(UserBId)).ReturnsAsync(MockUser(UserBId, "Bob", phone: "79990000002"));

        var stateStore = new Mock<IPeerSettingsStateStore>();
        var peerSettings = new Mock<IPeerSettingsService>();
        peerSettings.Setup(p => p.IsPhoneVisibleToAsync(UserBId, SelfId)).ReturnsAsync(false);

        var handler = new AddContactHandler(
            cmdBus.Object,
            qp.Object,
            Mock.Of<IAccessHashHelper2>(),
            Mock.Of<IFromMessagePeerResolver>(),
            userApp.Object,
            Mock.Of<IPrivacyService>(),
            stateStore.Object,
            peerSettings.Object,
            Mock.Of<IObjectMessageSender>());

        await InvokeAsync<IUpdates>(handler, SelfId, new RequestAddContact
        {
            Id = new TInputUser { UserId = UserBId, AccessHash = 1 },
            FirstName = "  Renamed Bob  ",
            LastName = "",
            Phone = ""
        });

        published.ShouldNotBeNull();
        published!.FirstName.ShouldBe("Renamed Bob");
        published.Phone.ShouldBe("79990000002");
        stateStore.Verify(s => s.SetShareContactPendingAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<bool>(), It.IsAny<int>()), Times.Never);
    }

    // ─────────────────────────── getStatuses ───────────────────────────

    [Fact]
    public async Task GetStatusesHandler_masks_blocked_and_applies_batch_reciprocity_without_N_plus_1()
    {
        var qp = new Mock<IQueryProcessor>();
        qp.Setup(q => q.ProcessAsync(It.IsAny<GetContactsByUserIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                MockContact(SelfId, UserBId, "Bob", ""),
                MockContact(SelfId, UserCId, "Carol", "")
            ]);
        qp.Setup(q => q.ProcessAsync(It.IsAny<GetContactListQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([MockContact(SelfId, UserBId, "Bob", ""), MockContact(SelfId, UserCId, "Carol", "")]);

        var userApp = new Mock<IUserAppService>();
        userApp.Setup(u => u.GetListAsync(It.IsAny<IEnumerable<long>>()))
            .ReturnsAsync([MockUser(UserBId, "Bob"), MockUser(UserCId, "Carol")]);
        userApp.Setup(u => u.GetAsync(SelfId)).ReturnsAsync(MockUser(SelfId, "Self", premium: false));

        var statusCache = new Mock<IUserStatusCacheAppService>();
        statusCache.Setup(s => s.GetUserStatus(UserBId)).Returns(new TUserStatusOnline { Expires = 999999999 });
        statusCache.Setup(s => s.GetUserStatus(UserCId)).Returns(new TUserStatusOnline { Expires = 999999999 });

        var selfPrivacy = new Mock<IPrivacyReadModel>();
        selfPrivacy.SetupGet(p => p.PrivacyType).Returns(PrivacyType.StatusTimestamp);
        selfPrivacy.SetupGet(p => p.PrivacyValueDataList).Returns([new PrivacyValueData(PrivacyValueType.DisallowAll)]);

        var privacyApp = new Mock<IPrivacyAppService>();
        privacyApp.Setup(p => p.GetPrivacyListAsync(SelfId)).ReturnsAsync([selfPrivacy.Object]);

        var blockCache = new Mock<IBlockCacheAppService>();
        blockCache.Setup(b => b.IsBlockedAsync(UserCId, SelfId)).ReturnsAsync(true);
        blockCache.Setup(b => b.GetBlockedByUserIdsAsync(SelfId, It.IsAny<IReadOnlyCollection<long>>(), false))
            .ReturnsAsync([UserCId]);

        var handler = new GetStatusesHandler(
            statusCache.Object,
            qp.Object,
            privacyApp.Object,
            new PrivacyHelper(),
            new ContactHelper(),
            userApp.Object,
            blockCache.Object);

        var res = await InvokeAsync<TVector<IContactStatus>>(handler, SelfId, new RequestGetStatuses());
        res.Count.ShouldBe(2);
        res.Single(s => s.UserId == UserBId).Status.ShouldBeOfType<TUserStatusRecently>().ByMe.ShouldBeTrue();
        res.Single(s => s.UserId == UserCId).Status.ShouldBeOfType<TUserStatusEmpty>();
        privacyApp.Verify(p => p.ApplyPrivacyAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<Action<PrivacyValueType>>(), It.IsAny<PrivacyType>()), Times.Never);
    }

    // ─────────────────────────── deleteContacts / deleteByPhones / resetSaved ───────────────────────────

    [Fact]
    public async Task DeleteContactsHandler_handles_empty_noncontacts_and_multi_delete_in_one_TUpdates()
    {
        var deletedCmds = new List<DeleteContactCommand>();
        var cmdBus = new Mock<ICommandBus>();
        cmdBus.Setup(b => b.PublishAsync(It.IsAny<DeleteContactCommand>(), It.IsAny<CancellationToken>()))
            .Callback<ICommand<ContactAggregate, ContactId, IExecutionResult>, CancellationToken>((c, _) => deletedCmds.Add((DeleteContactCommand)c))
            .ReturnsAsync(ExecutionResult.Success());

        var qp = new Mock<IQueryProcessor>();
        qp.Setup(q => q.ProcessAsync(It.IsAny<GetContactListQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([MockContact(SelfId, UserBId, "Bob", ""), MockContact(SelfId, UserCId, "Carol", "")]);

        var converter = new Mock<IUserConverterService>();
        converter.Setup(c => c.GetUserListAsync(It.IsAny<IRequestWithAccessHashKeyId>(), It.IsAny<List<long>>(), false, false, 222))
            .ReturnsAsync([new TUser { Id = UserBId, FirstName = "Bob" }, new TUser { Id = UserCId, FirstName = "Carol" }]);

        var peerSettings = new Mock<IPeerSettingsService>();
        peerSettings.Setup(p => p.BuildAsync(It.IsAny<IRequestWithAccessHashKeyId>(), It.IsAny<Peer>(), 222))
            .ReturnsAsync(new PeerSettingsResult(new TPeerSettings { AddContact = true }, [], []));

        var handler = new DeleteContactsHandler(
            cmdBus.Object,
            qp.Object,
            new PeerHelper(),
            Mock.Of<IAccessHashHelper2>(),
            Mock.Of<IFromMessagePeerResolver>(),
            converter.Object,
            peerSettings.Object,
            Mock.Of<IPeerSettingsStateStore>(),
            Mock.Of<IObjectMessageSender>(),
            Mock.Of<IMongoDatabase>());

        // Empty list returns valid empty TUpdates (never hangs)
        var empty = await InvokeAsync<IUpdates>(handler, SelfId, new RequestDeleteContacts { Id = [] });
        empty.ShouldBeOfType<TUpdates>().Updates.ShouldBeEmpty();

        // Multi-delete returns ONE consolidated TUpdates with both users and ReqMsgId=0 detached commands
        var multi = await InvokeAsync<IUpdates>(handler, SelfId, new RequestDeleteContacts
        {
            Id = new TVector<IInputUser>(
                new TInputUser { UserId = UserBId, AccessHash = 1 },
                new TInputUser { UserId = UserCId, AccessHash = 2 },
                new TInputUserSelf())
        });

        var updates = multi.ShouldBeOfType<TUpdates>();
        updates.Updates.Count.ShouldBe(2);
        updates.Users.Count.ShouldBe(2);
        deletedCmds.Count.ShouldBe(2);
        deletedCmds.All(c => c.RequestInfo.ReqMsgId == 0).ShouldBeTrue();
    }

    [Fact]
    public async Task DeleteByPhonesHandler_synchronously_deletes_imported_and_registered_contacts()
    {
        var deletedImported = new List<DeleteImportedContactCommand>();
        var deletedContacts = new List<DeleteContactCommand>();
        var cmdBus = new Mock<ICommandBus>();
        cmdBus.Setup(b => b.PublishAsync(It.IsAny<DeleteImportedContactCommand>(), It.IsAny<CancellationToken>()))
            .Callback<ICommand<ImportedContactAggregate, ImportedContactId, IExecutionResult>, CancellationToken>((c, _) => deletedImported.Add((DeleteImportedContactCommand)c))
            .ReturnsAsync(ExecutionResult.Success());
        cmdBus.Setup(b => b.PublishAsync(It.IsAny<DeleteContactCommand>(), It.IsAny<CancellationToken>()))
            .Callback<ICommand<ContactAggregate, ContactId, IExecutionResult>, CancellationToken>((c, _) => deletedContacts.Add((DeleteContactCommand)c))
            .ReturnsAsync(ExecutionResult.Success());

        var qp = new Mock<IQueryProcessor>();
        qp.Setup(q => q.ProcessAsync(It.IsAny<GetImportedContactsByPhonesQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                MockImported(SelfId, 0, "79990009999", "Unreg", 1712345678),
                MockImported(SelfId, UserBId, "79990000002", "Bob", 1712345678)
            ]);
        qp.Setup(q => q.ProcessAsync(It.IsAny<GetContactsByUserIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([MockContact(SelfId, UserBId, "Bob", "")]);
        qp.Setup(q => q.ProcessAsync(It.IsAny<GetUsersByPhoneNumberListQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([MockUser(UserBId, "Bob", phone: "79990000002")]);

        var converter = new Mock<IUserConverterService>();
        converter.Setup(c => c.GetUserListAsync(It.IsAny<IRequestWithAccessHashKeyId>(), It.IsAny<List<long>>(), false, false, 222))
            .ReturnsAsync([new TUser { Id = UserBId, FirstName = "Bob" }]);

        var peerSettings = new Mock<IPeerSettingsService>();
        peerSettings.Setup(p => p.BuildAsync(It.IsAny<IRequestWithAccessHashKeyId>(), It.IsAny<Peer>(), 222))
            .ReturnsAsync(new PeerSettingsResult(new TPeerSettings(), [], []));

        var handler = new DeleteByPhonesHandler(
            cmdBus.Object,
            qp.Object,
            converter.Object,
            peerSettings.Object,
            Mock.Of<IPeerSettingsStateStore>(),
            Mock.Of<IObjectMessageSender>(),
            Mock.Of<IMongoDatabase>());

        var res = await InvokeAsync<IBool>(handler, SelfId, new RequestDeleteByPhones
        {
            Phones = new TVector<string>("+7 (999) 000-99-99", "+7 999 000 00 02")
        });

        res.ShouldBeOfType<TBoolTrue>();
        deletedImported.Count.ShouldBe(2);
        deletedContacts.Count.ShouldBe(1);
        deletedContacts[0].TargetUserId.ShouldBe(UserBId);
    }

    [Fact]
    public async Task ResetSavedHandler_deletes_all_imported_contacts_and_pushes_updateContactsReset()
    {
        var deletedImported = new List<DeleteImportedContactCommand>();
        var cmdBus = new Mock<ICommandBus>();
        cmdBus.Setup(b => b.PublishAsync(It.IsAny<DeleteImportedContactCommand>(), It.IsAny<CancellationToken>()))
            .Callback<ICommand<ImportedContactAggregate, ImportedContactId, IExecutionResult>, CancellationToken>((c, _) => deletedImported.Add((DeleteImportedContactCommand)c))
            .ReturnsAsync(ExecutionResult.Success());

        var qp = new Mock<IQueryProcessor>();
        qp.Setup(q => q.ProcessAsync(It.IsAny<GetImportedContactsByUserIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                MockImported(SelfId, 0, "79990009991", "A", 1),
                MockImported(SelfId, UserBId, "79990000002", "B", 2)
            ]);

        var sender = new Mock<IObjectMessageSender>();
        var handler = new ResetSavedHandler(cmdBus.Object, qp.Object, sender.Object);

        var res = await InvokeAsync<IBool>(handler, SelfId, new RequestResetSaved());
        res.ShouldBeOfType<TBoolTrue>();
        deletedImported.Count.ShouldBe(2);
        sender.Verify(s => s.PushMessageToPeerAsync(
            It.Is<Peer>(p => p.PeerId == SelfId),
            It.Is<TUpdates>(u => u.Updates.Any(x => x is TUpdateContactsReset)),
            It.IsAny<long?>(), It.IsAny<long?>(), It.IsAny<long?>(), It.IsAny<long?>(),
            It.IsAny<int>(), It.IsAny<int?>(), It.IsAny<long>(), It.IsAny<PushData?>(), It.IsAny<List<long>?>()), Times.Once);
    }

    // ─────────────────────────── Search & Side Bugs ───────────────────────────

    [Fact]
    public async Task SearchContactQueryHandler_is_case_insensitive_for_TitleCase_and_Unicode()
    {
        var contacts = new List<MyTelegram.ReadModel.MongoDB.ContactReadModel>
        {
            CreateContactRm(SelfId, UserBId, "Alice", "Smith", "79990000002"),
            CreateContactRm(SelfId, UserCId, "Иван", "Петров", "79990000003")
        };

        var store = new Mock<IQueryOnlyReadModelStore<MyTelegram.ReadModel.MongoDB.ContactReadModel>>();
        store.Setup(s => s.FindAsync(It.IsAny<Expression<Func<MyTelegram.ReadModel.MongoDB.ContactReadModel, bool>>>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<SortOptions<MyTelegram.ReadModel.MongoDB.ContactReadModel>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Expression<Func<MyTelegram.ReadModel.MongoDB.ContactReadModel, bool>> f, int _, int _,
                SortOptions<MyTelegram.ReadModel.MongoDB.ContactReadModel>? _, CancellationToken _) =>
                contacts.AsQueryable().Where(f).ToList());

        var handler = new MyTelegram.QueryHandlers.MongoDB.Contact.SearchContactQueryHandler(store.Object);

        var latin = await handler.ExecuteQueryAsync(new SearchContactQuery(SelfId, "alice", 20), CancellationToken.None);
        latin.Select(c => c.TargetUserId).ShouldBe([UserBId]);

        var cyrillic = await handler.ExecuteQueryAsync(new SearchContactQuery(SelfId, "иван пет", 20), CancellationToken.None);
        cyrillic.Select(c => c.TargetUserId).ShouldBe([UserCId]);
    }

    [Fact]
    public async Task SearchConverterService_separates_MyResults_and_Results_without_duplicates()
    {
        var userConverter = new Mock<IUserConverterService>();
        userConverter.Setup(u => u.ToUserListAsync(It.IsAny<IRequestWithAccessHashKeyId>(), It.IsAny<IReadOnlyCollection<IUserReadModel>>(),
                It.IsAny<IReadOnlyCollection<IPhotoReadModel>?>(), It.IsAny<IReadOnlyCollection<IContactReadModel>?>(),
                It.IsAny<IReadOnlyCollection<IPrivacyReadModel>?>(), 222))
            .ReturnsAsync([
                new TUser { Id = UserBId, FirstName = "MyContact", Contact = true },
                new TUser { Id = UserCId, FirstName = "GlobalStranger" }
            ]);

        var chatConverter = new Mock<IChatConverterService>();
        chatConverter.Setup(c => c.ToChannelList(It.IsAny<IRequestWithAccessHashKeyId>(),
                It.Is<IReadOnlyCollection<IChannelReadModel>>(l => l.Any(x => x.ChannelId == 100)),
                It.IsAny<IReadOnlyCollection<IPhotoReadModel>>(), It.IsAny<IReadOnlyCollection<IChannelMemberReadModel>>(),
                It.IsAny<IReadOnlyCollection<long>?>(), 222))
            .Returns([new TChannel { Id = 100, Title = "Joined" }]);
        chatConverter.Setup(c => c.ToChannelList(It.IsAny<IRequestWithAccessHashKeyId>(),
                It.Is<IReadOnlyCollection<IChannelReadModel>>(l => l.Any(x => x.ChannelId == 200)),
                It.IsAny<IReadOnlyCollection<IPhotoReadModel>>(), It.IsAny<IReadOnlyCollection<IChannelMemberReadModel>>(),
                It.IsAny<IReadOnlyCollection<long>?>(), 222))
            .Returns([new TChannel { Id = 200, Title = "Public" }]);

        var chJoined = new Mock<IChannelReadModel>();
        chJoined.SetupGet(c => c.ChannelId).Returns(100);
        var chPublic = new Mock<IChannelReadModel>();
        chPublic.SetupGet(c => c.ChannelId).Returns(200);

        var output = new SearchContactOutput(
            SelfId,
            [MockUser(UserBId, "MyContact"), MockUser(UserCId, "GlobalStranger")],
            [],
            [],
            [chJoined.Object],
            [chPublic.Object],
            [],
            [],
            myUserIdList: [UserBId],
            globalUserIdList: [UserCId]);

        var svc = new SearchConverterService(userConverter.Object, chatConverter.Object);
        var req = new Mock<IRequestWithAccessHashKeyId>();
        req.SetupGet(r => r.UserId).Returns(SelfId);
        var found = (await svc.ToFoundAsync(req.Object, output, 222)).ShouldBeOfType<TFound>();

        found.MyResults.Count.ShouldBe(2);
        found.MyResults.Any(p => p is TPeerUser { UserId: UserBId }).ShouldBeTrue();
        found.MyResults.Any(p => p is TPeerChannel { ChannelId: 100 }).ShouldBeTrue();

        found.Results.Count.ShouldBe(2);
        found.Results.Any(p => p is TPeerUser { UserId: UserCId }).ShouldBeTrue();
        found.Results.Any(p => p is TPeerChannel { ChannelId: 200 }).ShouldBeTrue();

        found.Chats.Count.ShouldBe(2);
        found.Users.Count.ShouldBe(2);
    }

    [Fact]
    public async Task SideBug_GetContactUserIdListByTargetUserIdListQueryHandler_returns_SelfUserId_not_TargetUserId()
    {
        var contacts = new List<MyTelegram.ReadModel.MongoDB.ContactReadModel>
        {
            CreateContactRm(UserBId, SelfId, "Viewer", "", ""),
            CreateContactRm(UserCId, 999999, "Other", "", "")
        };

        var store = new Mock<IQueryOnlyReadModelStore<MyTelegram.ReadModel.MongoDB.ContactReadModel>>();
        store.Setup(s => s.FindAsync(
                It.IsAny<Expression<Func<MyTelegram.ReadModel.MongoDB.ContactReadModel, bool>>>(),
                It.IsAny<Expression<Func<MyTelegram.ReadModel.MongoDB.ContactReadModel, long>>>(),
                It.IsAny<int>(), It.IsAny<int>(),
                It.IsAny<SortOptions<MyTelegram.ReadModel.MongoDB.ContactReadModel>?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((Expression<Func<MyTelegram.ReadModel.MongoDB.ContactReadModel, bool>> filter,
                Expression<Func<MyTelegram.ReadModel.MongoDB.ContactReadModel, long>> proj,
                int _, int _, SortOptions<MyTelegram.ReadModel.MongoDB.ContactReadModel>? _, CancellationToken _) =>
                contacts.AsQueryable().Where(filter).Select(proj).ToList());

        var handler = new MyTelegram.QueryHandlers.MongoDB.Contact.GetContactUserIdListByTargetUserIdListQueryHandler(store.Object);
        var owners = await handler.ExecuteQueryAsync(
            new GetContactUserIdListByTargetUserIdListQuery(SelfId, [UserBId, UserCId]),
            CancellationToken.None);

        owners.ShouldBe([UserBId]);
    }

    [Fact]
    public void SideBug_BotMethodPolicy_blocks_all_user_only_contacts_methods_and_CommandServer_routes_ResetSaved()
    {
        IObject[] forbiddenForBots =
        [
            new RequestImportContacts { Contacts = [] },
            new RequestResolvePhone { Phone = "79990000001" },
            new RequestGetContacts { Hash = 0 },
            new RequestGetContactIDs { Hash = 0 },
            new RequestGetSaved(),
            new RequestSearch { Q = "abc", Limit = 10 },
            new MyTelegram.Schema.Contacts.LayerN.RequestSearch { Q = "abc", Limit = 10, Broadcasts = true },
            new MyTelegram.Schema.Contacts.LayerN.RequestAddContact { Id = new TInputUserEmpty(), FirstName = "A", LastName = "", Phone = "" },
            new RequestDeleteContacts { Id = [] },
            new RequestDeleteByPhones { Phones = [] },
            new RequestResetSaved(),
            new RequestExportContactToken(),
            new RequestImportContactToken { Token = "abc" },
            new RequestEditCloseFriends { Id = [] },
            new RequestGetBlocked(),
            new RequestSetBlocked { Id = [] },
            new RequestBlockFromReplies()
        ];

        foreach (var req in forbiddenForBots)
        {
            BotMethodPolicy.IsForbiddenForBot(BotId, req).ShouldBeTrue($"Expected {req.GetType().FullName} to be forbidden for bots");
            BotMethodPolicy.IsForbiddenForBot(SelfId, req).ShouldBeFalse();
        }

        ObjectIdConsts.CommandServerHandlers.ContainsKey(0x879537f1).ShouldBeTrue();
        ObjectIdConsts.CommandServerHandlers.ContainsKey(0x139f63fb).ShouldBeTrue();
        ObjectIdConsts.CommandServerHandlers.ContainsKey(0x94c65c76).ShouldBeTrue();
        ObjectIdConsts.CommandServerHandlers.ContainsKey(0x29a8962c).ShouldBeTrue();
    }

    [Fact]
    public void LayerN_contacts_constructors_roundtrip_serialization()
    {
        // inputPhoneContact#f392b7f4
        var inputContact = new MyTelegram.Schema.LayerN.TInputPhoneContactLayerN
        {
            ClientId = 123,
            Phone = "+79991112233",
            FirstName = "Alice",
            LastName = "Smith"
        };
        var w1 = new ArrayBufferWriter<byte>();
        inputContact.Serialize(w1);
        ReadOnlyMemory<byte> b1 = w1.WrittenMemory;
        System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(b1.Span).ShouldBe(0xf392b7f4u);
        b1 = b1[4..];
        var parsed1 = new MyTelegram.Schema.LayerN.TInputPhoneContactLayerN();
        parsed1.Deserialize(ref b1);
        parsed1.ClientId.ShouldBe(123);
        parsed1.Phone.ShouldBe("+79991112233");
        parsed1.FirstName.ShouldBe("Alice");
        parsed1.Note.ShouldBeNull();

        // contacts.search#05f58d0f
        var searchReq = new MyTelegram.Schema.Contacts.LayerN.RequestSearch
        {
            Broadcasts = true,
            Bots = false,
            Q = "news",
            Limit = 25
        };
        var w2 = new ArrayBufferWriter<byte>();
        searchReq.Serialize(w2);
        ReadOnlyMemory<byte> b2 = w2.WrittenMemory;
        System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(b2.Span).ShouldBe(0x05f58d0fu);
        b2 = b2[4..];
        var parsed2 = new MyTelegram.Schema.Contacts.LayerN.RequestSearch();
        parsed2.Deserialize(ref b2);
        parsed2.Broadcasts.ShouldBeTrue();
        parsed2.Bots.ShouldBeFalse();
        parsed2.Q.ShouldBe("news");
        parsed2.Limit.ShouldBe(25);
    }

    // ─────────────────────────── Helpers ───────────────────────────

    private static IContactReadModel MockContact(long selfId, long targetId, string firstName, string phone)
    {
        var m = new Mock<IContactReadModel>();
        m.SetupGet(c => c.SelfUserId).Returns(selfId);
        m.SetupGet(c => c.TargetUserId).Returns(targetId);
        m.SetupGet(c => c.FirstName).Returns(firstName);
        m.SetupGet(c => c.LastName).Returns(string.Empty);
        m.SetupGet(c => c.Phone).Returns(phone);
        return m.Object;
    }

    private static IImportedContactReadModel MockImported(long selfId, long targetId, string phone, string firstName, int date)
    {
        var m = new Mock<IImportedContactReadModel>();
        m.SetupGet(c => c.SelfUserId).Returns(selfId);
        m.SetupGet(c => c.TargetUserId).Returns(targetId);
        m.SetupGet(c => c.Phone).Returns(phone);
        m.SetupGet(c => c.FirstName).Returns(firstName);
        m.SetupGet(c => c.LastName).Returns(string.Empty);
        m.SetupGet(c => c.Date).Returns(date);
        return m.Object;
    }

    private static IUserReadModel MockUser(long userId, string firstName, string phone = "", bool isDeleted = false, bool bot = false, bool premium = false)
    {
        var m = new Mock<IUserReadModel>();
        m.SetupGet(u => u.UserId).Returns(userId);
        m.SetupGet(u => u.FirstName).Returns(firstName);
        m.SetupGet(u => u.LastName).Returns(string.Empty);
        m.SetupGet(u => u.PhoneNumber).Returns(phone);
        m.SetupGet(u => u.IsDeleted).Returns(isDeleted);
        m.SetupGet(u => u.Bot).Returns(bot);
        m.SetupGet(u => u.Premium).Returns(premium);
        return m.Object;
    }

    private static MyTelegram.ReadModel.MongoDB.ContactReadModel CreateContactRm(
        long selfId, long targetId, string firstName, string lastName, string phone)
    {
        var rm = new MyTelegram.ReadModel.MongoDB.ContactReadModel();
        typeof(ContactReadModel).GetProperty(nameof(ContactReadModel.SelfUserId))!.SetValue(rm, selfId);
        typeof(ContactReadModel).GetProperty(nameof(ContactReadModel.TargetUserId))!.SetValue(rm, targetId);
        typeof(ContactReadModel).GetProperty(nameof(ContactReadModel.FirstName))!.SetValue(rm, firstName);
        typeof(ContactReadModel).GetProperty(nameof(ContactReadModel.LastName))!.SetValue(rm, lastName);
        typeof(ContactReadModel).GetProperty(nameof(ContactReadModel.Phone))!.SetValue(rm, phone);
        return rm;
    }

    private static async Task<TResult> InvokeAsync<TResult>(object handler, long userId, object request)
    {
        var input = new Mock<IRequestInput>(MockBehavior.Loose);
        input.SetupGet(i => i.UserId).Returns(userId);
        input.SetupGet(i => i.Layer).Returns(222);
        input.SetupGet(i => i.PermAuthKeyId).Returns(42L);
        var method = handler.GetType().GetMethod("HandleCoreAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var task = (Task<TResult>)method.Invoke(handler, [input.Object, request])!;
        return await task;
    }
}
