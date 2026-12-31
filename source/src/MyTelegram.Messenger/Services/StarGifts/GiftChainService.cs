using System.Security.Cryptography;
using System.Text.Json;
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.Wallets;
using MyTelegram.Messenger.Services.Themes;
using MyTelegram.Schema.Payments;
using MyTelegram.ReadModel.Interfaces;
using MyTelegram.Services.Services;

namespace MyTelegram.Messenger.Services.StarGifts;

public sealed class GiftChainJob
{
    public long Operation { get; set; } = Random.Shared.NextInt64(1, long.MaxValue);
    public string Kind { get; set; } = "";
    public string Network { get; set; } = "testnet";
    public string Wallet { get; set; } = "";
    public long Caller { get; set; }
    public long User { get; set; }
    public long Channel { get; set; }
    public bool Hidden { get; set; }
    public string? LinkHash { get; set; }
    public long Expires { get; set; }
    public long NextCheck { get; set; }
    public ObjectId SavedId { get; set; } = ObjectId.GenerateNewId();
}

public interface IGiftChainService
{
    Task<string?> Withdraw(IRequestInput input, SavedStarGiftDocument gift, bool keep, bool link);
    Task<IStarGiftDepositPayload> Deposit(IRequestInput input, RequestDepositStarGift request);
    Task Display(IRequestInput input, RequestDisplayStarGift request);
}

public sealed class GiftChainService(IMongoDatabase database, WalletRegistry wallets, IGiftIssuer issuer,
    IQueryProcessor queries, IAccessHashHelper2 hashes, IChatThemeService themes, IMessageAppService messages)
    : IGiftChainService, ITransientDependency
{
    private IMongoCollection<UniqueStarGiftDocument> Gifts => database.GetCollection<UniqueStarGiftDocument>("unique-star-gifts");
    private IMongoCollection<SavedStarGiftDocument> Saved => database.GetCollection<SavedStarGiftDocument>("saved-star-gifts");
    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    private async Task<UniqueStarGiftDocument> Find(string slug)
    {
        var gift = await Gifts.Find(g => g.Slug == slug && !g.Burned).FirstOrDefaultAsync();
        if (gift == null) StarGiftErrors.NotFound();
        if (!issuer.Supports(gift!.GiftId)) StarGiftErrors.Throw("STARGIFT_EXPORT_UNAVAILABLE");
        return gift;
    }

    private async Task<string> Wallet(long userId, bool provision = false)
    {
        var registry = await wallets.Read();
        if (registry.Active(userId) is { } wallet) return wallet.Address;
        if (!provision || !(await wallets.Eligible([userId])).Contains(userId)) StarGiftErrors.NotOwner();
        return (await wallets.Provision(registry, [userId], CancellationToken.None)).Single().Address;
    }

    private async Task<JsonElement> Call(string action, UniqueStarGiftDocument gift, GiftChainJob job)
    {
        object? provenance = null;
        if (action == "withdraw" && !gift.OriginalDetailsDropped)
        {
            var senderId = gift.NameHidden ? 0 : gift.FromUserId;
            var recipientId = gift.OriginalRecipientUserId;
            var ids = new[] { senderId, recipientId }.Where(id => id > 0).Distinct().ToList();
            var users = ids.Count == 0 ? [] : await queries.ProcessAsync(new GetUsersByUserIdListQuery(ids));
            provenance = new
            {
                senderName = DisplayName(users.FirstOrDefault(u => u.UserId == senderId)),
                senderTelegramId = senderId,
                recipientName = DisplayName(users.FirstOrDefault(u => u.UserId == recipientId)),
                recipientTelegramId = recipientId,
                gift.Date, gift.MessageText, gift.NameHidden
            };
        }
        var attributes = gift.Attributes.Select(a => new {
            type = a.Type,
            name = a.Name,
            documentId = a.DocumentId,
            backdropId = a.BackdropId,
            centerColor = a.CenterColor,
            edgeColor = a.EdgeColor,
            patternColor = a.PatternColor,
            textColor = a.TextColor
        }).ToArray();
        return await issuer.Call(action, new { giftId = gift.GiftId.ToString(), num = gift.Num.ToString(),
            operation = job.Operation.ToString(), job.Wallet, gift.Title, gift.Slug, provenance, attributes });
    }

    private static string? DisplayName(IUserReadModel? user)
    {
        if (user == null) return null;
        var name = $"{user.FirstName} {user.LastName}".Trim();
        return string.IsNullOrWhiteSpace(name) ? null : name;
    }

    private async Task Reserve(UniqueStarGiftDocument gift, GiftChainJob job)
    {
        var now = Now;
        var filter = Builders<UniqueStarGiftDocument>.Filter.Where(g => g.Id == gift.Id && !g.Burned && g.NftJob == null &&
            g.OwnerUserId == gift.OwnerUserId && g.OwnerChannelId == gift.OwnerChannelId &&
            g.NftOwnerAddress == gift.NftOwnerAddress && g.NftAddress == gift.NftAddress &&
            (g.IncidentHoldUntil == null || g.IncidentHoldUntil <= now) &&
            (g.TransferLockedUntil == null || g.TransferLockedUntil <= now));
        var updated = await Gifts.UpdateOneAsync(filter & UniqueStarGiftDocument.Unlisted,
            Builders<UniqueStarGiftDocument>.Update.Set(g => g.NftJob, job));
        if (updated.ModifiedCount != 1) StarGiftErrors.OwnerInvalid();
    }

    public async Task<string?> Withdraw(IRequestInput input, SavedStarGiftDocument saved, bool keep, bool link)
    {
        if (saved.Converted || string.IsNullOrWhiteSpace(saved.UniqueSlug)) StarGiftErrors.NotFound();
        var gift = await Find(saved.UniqueSlug!);
        if (gift.OwnerUserId != saved.OwnerUserId || gift.OwnerChannelId != saved.OwnerChannelId ||
            gift.NftOwnerAddress != null || gift.ResellStars != 0 || gift.ResellTon != 0 ||
            saved.CanTransferAt > Now || gift.TransferLockedUntil > Now) StarGiftErrors.OwnerInvalid();
        gift.EnsureMovable();
        var job = new GiftChainJob {
            Kind = link ? "link" : "withdraw", Network = WalletNetwork.IsMainnet ? "mainnet" : "testnet",
            Caller = input.UserId, Wallet = await Wallet(input.UserId, true),
            User = keep ? saved.OwnerUserId : 0, Channel = keep ? saved.OwnerChannelId : 0,
            SavedId = saved.Id
        };
        string? url = null;
        if (link)
        {
            var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
            job.LinkHash = Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(token)));
            job.Expires = Now + 600;
            await issuer.Call("link", new { hash = job.LinkHash, job.Expires, job.Wallet });
            url = issuer.Origin + "/withdraw#" + token;
        }
        await Reserve(gift, job);
        return url;
    }

    private async Task<GiftChainJob> Request(IRequestInput input, IInputPeer? peer, string kind)
    {
        var job = new GiftChainJob { Kind = kind, Network = WalletNetwork.IsMainnet ? "mainnet" : "testnet",
            Caller = input.UserId, Wallet = await Wallet(input.UserId) };
        if (peer == null && kind == "display") return job;
        if (peer is TInputPeerSelf) job.User = input.UserId;
        else if (peer is TInputPeerUser u)
        {
            await hashes.CheckAccessHashAsync(input, u);
            var user = await queries.ProcessAsync(new GetUserByIdQuery(u.UserId));
            if (user == null || user.Bot || user.IsDeleted == true || PeerKindHelper.IsSystemUserId(u.UserId) ||
                (kind == "display" && u.UserId != input.UserId)) StarGiftErrors.PeerInvalid();
            if (u.UserId != input.UserId &&
                (await queries.ProcessAsync(new GetGlobalPrivacySettingsQuery(u.UserId)))?.DisallowUniqueStargifts == true)
                RpcErrors.RpcErrors403.UserPrivacyRestricted.ThrowRpcError();
            job.User = u.UserId;
        }
        else if (peer is TInputPeerChannel c)
        {
            await hashes.CheckAccessHashAsync(input, c);
            var channel = await queries.ProcessAsync(new GetChannelByIdQuery(c.ChannelId));
            if (channel is not { Broadcast: true } || (kind == "display" && channel.CreatorId != input.UserId))
                StarGiftErrors.PeerInvalid();
            job.Channel = c.ChannelId;
        }
        else StarGiftErrors.PeerInvalid();
        return job;
    }

    public async Task<IStarGiftDepositPayload> Deposit(IRequestInput input, RequestDepositStarGift request)
    {
        var gift = await Find(request.Slug);
        if (gift.NftOwnerAddress == null) StarGiftErrors.NotOwner();
        var job = await Request(input, request.Peer, "deposit");
        job.Hidden = request.HideSender;
        if (gift.NftJob is { } previous)
        {
            if (previous.Kind != job.Kind || previous.Wallet != job.Wallet || previous.Caller != job.Caller ||
                previous.User != job.User || previous.Channel != job.Channel || previous.Hidden != job.Hidden)
                StarGiftErrors.OwnerInvalid();
            job = previous;
        }
        var response = await Call("deposit", gift, job);
        if (response.Text("item") != gift.NftAddress) StarGiftErrors.NotFound();
        if (gift.NftJob == null) await Reserve(gift, job);
        return new TStarGiftDepositPayload { NftAddress = gift.NftAddress!,
            Payload = response.GetProperty("payload").GetBytesFromBase64(), Amount = response.Number("amount") };
    }

    public async Task Display(IRequestInput input, RequestDisplayStarGift request)
    {
        var gift = await Find(request.Slug);
        if (gift.NftOwnerAddress == null) StarGiftErrors.NotOwner();
        var job = await Request(input, request.Peer, "display");
        var response = await Call("owned", gift, job);
        if (!response.GetProperty("owned").GetBoolean() || response.Text("item") != gift.NftAddress)
            StarGiftErrors.NotOwner();
        await Reserve(gift, job);
    }

    private static FilterDefinition<UniqueStarGiftDocument> Pending(UniqueStarGiftDocument gift, GiftChainJob job) =>
        Builders<UniqueStarGiftDocument>.Filter.Where(g => g.Id == gift.Id && g.NftJob!.Operation == job.Operation);

    public Task<bool> ProcessNext(bool mainnet = false) => mainnet
        ? WalletNetwork.RunMainnet(ProcessNextCore)
        : ProcessNextCore();

    private async Task<bool> ProcessNextCore()
    {
        var now = Now;
        var network = WalletNetwork.IsMainnet ? "mainnet" : "testnet";
        var gift = await Gifts.FindOneAndUpdateAsync(g => g.NftJob != null && g.NftJob.Network == network && g.NftJob.NextCheck <= now,
            Builders<UniqueStarGiftDocument>.Update.Set(g => g.NftJob!.NextCheck, now + 120),
            new FindOneAndUpdateOptions<UniqueStarGiftDocument> { Sort = Builders<UniqueStarGiftDocument>.Sort.Ascending(g => g.NftJob!.NextCheck) });
        if (gift == null) return false;
        var job = gift.NftJob!;
        var filter = Pending(gift, job);
        var update = Builders<UniqueStarGiftDocument>.Update;
        if (job.Kind == "link")
        {
            if (job.Expires <= Now || (await wallets.Read()).Active(job.Caller)?.Address != job.Wallet)
            {
                await Gifts.UpdateOneAsync(filter, update.Unset(g => g.NftJob));
                return true;
            }
            if (!(await issuer.Call("confirmed", new { hash = job.LinkHash })).GetProperty("confirmed").GetBoolean())
            {
                await Gifts.UpdateOneAsync(filter, update.Set(g => g.NftJob!.NextCheck, Now + 3));
                return true;
            }
            await Gifts.UpdateOneAsync(filter, update.Set(g => g.NftJob!.Kind, "withdraw").Set(g => g.NftJob!.NextCheck, 0L));
            return true;
        }
        if (job.Kind == "withdraw")
        {
            var proof = await Call("withdraw", gift, job);
            if (proof.GetProperty("chain").Text("owner") != job.Wallet ||
                (gift.NftAddress != null && proof.Text("item") != gift.NftAddress))
                StarGiftErrors.NotFound();
            gift.NftAddress = proof.Text("item");
            gift.NftOwnerAddress = job.Wallet;
            gift.NftTransaction = proof.GetProperty("chain").Text("tx");
        }
        else if (job.Kind == "deposit")
        {
            var proof = await Call("receipt", gift, job);
            if (proof.Optional("tx") is not { } tx || proof.Text("item") != gift.NftAddress)
            {
                await Gifts.UpdateOneAsync(filter, update.Set(g => g.NftJob!.NextCheck, Now + 30));
                return true;
            }
            gift.NftTransaction = tx;
            gift.NftOwnerAddress = null;
        }
        else if (job.Kind == "display")
        {
            if (!(await Call("owned", gift, job)).GetProperty("owned").GetBoolean())
            {
                await Gifts.UpdateOneAsync(filter, update.Unset(g => g.NftJob));
                return true;
            }
            gift.NftOwnerAddress = job.Wallet;
        }
        else throw new InvalidOperationException("Unknown gift operation");
        await ApplyProfile(gift, job);
        await Gifts.UpdateOneAsync(filter, update
            .Set(g => g.OwnerUserId, gift.OwnerUserId).Set(g => g.OwnerChannelId, gift.OwnerChannelId)
            .Set(g => g.NftOwnerAddress, gift.NftOwnerAddress).Set(g => g.NftAddress, gift.NftAddress)
            .Set(g => g.NftTransaction, gift.NftTransaction).Set(g => g.WasOnBlockchain, true)
            .Set(g => g.IsFromBlockchain, job.Kind == "deposit").Unset(g => g.NftJob));
        return true;
    }

    private async Task ApplyProfile(UniqueStarGiftDocument gift, GiftChainJob job)
    {
        var deposit = job.Kind == "deposit";
        gift.OwnerUserId = deposit ? job.User : 0;
        gift.OwnerChannelId = deposit ? job.Channel : 0;
        if (job.Kind == "withdraw") await themes.ClearGiftThemeForGiftAsync(gift.Slug);
        var previous = await Saved.Find(s => s.IsUnique && s.UniqueSlug == gift.Slug).FirstOrDefaultAsync();
        if (previous != null && (previous.OwnerChannelId != job.Channel || previous.OwnerUserId != job.User || deposit))
        {
            var owner = new StarGiftOwner(previous.OwnerUserId, previous.OwnerChannelId, true);
            await database.GetCollection<StarGiftCollectionDocument>("star-gift-collections")
                .UpdateManyAsync(owner.CollectionFilter, Builders<StarGiftCollectionDocument>.Update
                    .PullFilter(c => c.Items, i => i.Slug == gift.Slug));
            if (previous.Id != job.SavedId || job.User + job.Channel == 0)
                await Saved.DeleteOneAsync(s => s.Id == previous.Id);
        }
        if (job.User + job.Channel == 0) return;
        if (!deposit && previous != null && previous.OwnerChannelId == job.Channel && previous.OwnerUserId == job.User)
        {
            await Saved.UpdateOneAsync(s => s.Id == previous.Id, Builders<SavedStarGiftDocument>.Update.Set(s => s.Saved, true));
            return;
        }
        var saved = new SavedStarGiftDocument {
            Id = job.SavedId, OwnerUserId = job.User, OwnerChannelId = job.Channel, GiftId = gift.GiftId,
            Saved = true, IsUnique = true, UniqueSlug = gift.Slug, GiftNum = gift.Num,
            RandomId = job.Operation, Date = (int)Now, FromUserId = deposit && !job.Hidden ? job.Caller : 0,
            MessageRandomId = deposit ? job.Operation : 0, NameHidden = job.Hidden,
            DocumentId = gift.DocumentId, DocumentAccessHash = gift.DocumentAccessHash, FileReference = gift.FileReference,
            DocumentDate = gift.DocumentDate, MimeType = gift.MimeType, DocumentSize = gift.DocumentSize, DcId = gift.DcId
        };
        if (previous?.Id != saved.Id) await Saved.InsertOneAsync(saved);
        if (!deposit) return;
        var info = RequestInfo.Empty with { UserId = MyTelegramConsts.NotificationServiceUserId,
            Layer = MyTelegramConsts.Layer, Date = saved.Date, RequestId = new Guid(job.SavedId.ToByteArray().Concat(new byte[4]).ToArray()) };
        var target = job.User != 0 ? new Peer(PeerType.User, job.User) : new Peer(PeerType.Channel, job.Channel);
        await messages.SendMessageAsync([new SendMessageInput(info, info.UserId, target, string.Empty, job.Operation,
            sendMessageType: SendMessageType.MessageService, messageType: MessageType.Text,
            messageAction: new TMessageActionStarGiftUnique {
                Gift = UniqueStarGiftHelper.ToTl(gift), Assigned = true, Saved = true, NameHidden = job.Hidden,
                FromId = job.Hidden ? null : new TPeerUser { UserId = job.Caller },
                Peer = new StarGiftOwner(job.User, job.Channel, false).ToPeer(),
                SavedId = job.Channel != 0 ? job.Operation : null
            })]);
    }
}
