using System.Text;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>
/// Report a message in a chat for violation of Telegram's Terms of Service using the multi-step
/// report menu flow (<c>reportResultChooseOption</c> -> sub-options -> <c>reportResultAddComment</c>
/// -> <c>reportResultReported</c>).
/// Possible errors
/// Code Type Description
/// 400 CHANNEL_INVALID The provided channel is invalid.
/// 400 CHANNEL_PRIVATE You haven't joined this channel/supergroup.
/// 400 MESSAGE_ID_INVALID The provided message id is invalid.
/// 400 MESSAGE_REQUIRED A report comment is required for the selected option.
/// 400 OPTION_INVALID Invalid option selected.
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.report"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class ReportHandler(
    IPeerHelper peerHelper,
    IAccessHashHelper2 accessHashHelper2,
    IUserAppService userAppService,
    IChannelAppService channelAppService,
    IQueryProcessor queryProcessor,
    IMongoDatabase mongoDatabase)
    : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestReport, MyTelegram.Schema.IReportResult>
{
    public const string CollectionName = "message_reports";
    private const string SubmitPrefix = "submit:";

    protected override async Task<MyTelegram.Schema.IReportResult> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Messages.RequestReport obj)
    {
        if (obj.Peer is null or TInputPeerEmpty)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        await accessHashHelper2.CheckAccessHashAsync(input, obj.Peer);
        var peer = peerHelper.GetPeer(obj.Peer, input.UserId);
        if (peer == null || peer.PeerId <= 0 || peer.PeerType == PeerType.Empty)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        if (peer!.PeerType == PeerType.User)
        {
            var targetUser = await userAppService.GetAsync((long?)peer.PeerId);
            if (targetUser == null)
            {
                RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
            }
        }
        else if (peer.PeerType == PeerType.Channel)
        {
            var channel = await channelAppService.GetAsync((long?)peer.PeerId);
            if (channel == null || channel.IsDeleted)
            {
                RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
            }

            if (await channelAppService.SendRpcErrorIfNoReadAccessAsync(input, channel!))
            {
                return null!;
            }
        }

        if (obj.Id == null || obj.Id.Count == 0 || obj.Id.Any(id => id <= 0))
        {
            RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
        }

        var messageIds = obj.Id!.Distinct().ToList();
        var ownerPeerId = peer.PeerType == PeerType.Channel ? peer.PeerId : input.UserId;
        var existingMessages = await queryProcessor.ProcessAsync(
            new GetMessagesByOwnerAndMessageIdListQuery(ownerPeerId, messageIds));

        var validMessages = peer.PeerType == PeerType.Channel
            ? existingMessages
            : existingMessages
                .Where(m => m.ToPeerId == peer.PeerId || m.SenderUserId == peer.PeerId)
                .ToList();

        if (validMessages.Count == 0)
        {
            RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
        }

        return await ReportAsync(mongoDatabase, input, peer, validMessages.Select(m => m.MessageId).Distinct().ToList(),
            obj.Option, obj.Message);
    }

    internal static async Task<IReportResult> ReportAsync(IMongoDatabase database, IRequestInput input, Peer peer,
        List<int> reportedIds, ReadOnlyMemory<byte> option, string comment, long? ephemeralAuthor = null)
    {
        // Step 1: initial empty option -> top-level categories.
        if (option.Length == 0)
        {
            return BuildChooseOption("Report", ReportMenu.TopLevel);
        }

        var optionKey = Encoding.UTF8.GetString(option.Span);

        // Step 4: final submission after comment step.
        if (optionKey.StartsWith(SubmitPrefix, StringComparison.Ordinal))
        {
            var reasonKey = optionKey[SubmitPrefix.Length..];
            var leaf = ReportMenu.FindLeaf(reasonKey);
            if (leaf == null)
            {
                RpcErrors.RpcErrors400.OptionInvalid.ThrowRpcError();
            }

            if (leaf!.Value.CommentRequired && string.IsNullOrWhiteSpace(comment))
            {
                new RpcError(400, "MESSAGE_REQUIRED").ThrowRpcError();
            }

            var report = new BsonDocument
            {
                ["reporter_user_id"] = input.UserId,
                ["peer_type"] = (int)peer.PeerType,
                ["peer_id"] = peer.PeerId,
                ["message_ids"] = new BsonArray(reportedIds),
                ["reason"] = reasonKey,
                ["message"] = comment ?? string.Empty,
                ["date"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                ["created_at"] = DateTime.UtcNow
            };
            if (ephemeralAuthor.HasValue)
            {
                report["ephemeral"] = true;
                report["author_id"] = ephemeralAuthor.Value;
            }
            await database.GetCollection<BsonDocument>(CollectionName).InsertOneAsync(report);
            return new TReportResultReported();
        }

        // Step 2: category with sub-options -> return sub-option menu.
        if (ReportMenu.TryGetSubOptions(optionKey, out var subTitle, out var subOptions))
        {
            return BuildChooseOption(subTitle, subOptions);
        }

        // Step 3: leaf option -> prompt for optional/required comment.
        var selectedLeaf = ReportMenu.FindLeaf(optionKey);
        if (selectedLeaf != null)
        {
            return new TReportResultAddComment
            {
                Optional = !selectedLeaf.Value.CommentRequired,
                Option = Encoding.UTF8.GetBytes($"{SubmitPrefix}{selectedLeaf.Value.Id}")
            };
        }

        RpcErrors.RpcErrors400.OptionInvalid.ThrowRpcError();
        return null!;
    }

    private static TReportResultChooseOption BuildChooseOption(string title, IReadOnlyList<ReportMenu.MenuOption> options)
    {
        var items = new TVector<IMessageReportOption>();
        foreach (var option in options)
        {
            items.Add(new TMessageReportOption
            {
                Text = option.Text,
                Option = Encoding.UTF8.GetBytes(option.Id)
            });
        }

        return new TReportResultChooseOption
        {
            Title = title,
            Options = items
        };
    }

    private static class ReportMenu
    {
        internal readonly record struct MenuOption(string Id, string Text);
        internal readonly record struct LeafOption(string Id, bool CommentRequired);

        internal static readonly MenuOption[] TopLevel =
        [
            new("spam", "Spam"),
            new("violence", "Violence"),
            new("pornography", "Pornography"),
            new("child_abuse", "Child Abuse"),
            new("scam", "Fraud or Scam"),
            new("copyright", "Copyright"),
            new("illegal_drugs", "Illegal Drugs"),
            new("personal_details", "Personal Details"),
            new("other", "Other")
        ];

        private static readonly Dictionary<string, (string Title, MenuOption[] Options)> SubMenus = new(StringComparer.Ordinal)
        {
            ["violence"] = ("Violence",
            [
                new("violence:threats", "Threats of Violence"),
                new("violence:graphic", "Graphic Violence"),
                new("violence:terrorism", "Terrorism")
            ]),
            ["pornography"] = ("Pornography",
            [
                new("pornography:explicit", "Explicit Content"),
                new("pornography:non_consensual", "Non-Consensual Content")
            ]),
            ["child_abuse"] = ("Child Abuse",
            [
                new("child_abuse:exploitation", "Child Exploitation"),
                new("child_abuse:grooming", "Child Grooming")
            ]),
            ["scam"] = ("Fraud or Scam",
            [
                new("scam:phishing", "Phishing"),
                new("scam:impersonation", "Impersonation"),
                new("scam:fake_goods", "Fake Goods or Services")
            ])
        };

        private static readonly Dictionary<string, LeafOption> Leaves = new(StringComparer.Ordinal)
        {
            ["spam"] = new("spam", CommentRequired: false),
            ["violence:threats"] = new("violence:threats", CommentRequired: false),
            ["violence:graphic"] = new("violence:graphic", CommentRequired: false),
            ["violence:terrorism"] = new("violence:terrorism", CommentRequired: false),
            ["pornography:explicit"] = new("pornography:explicit", CommentRequired: false),
            ["pornography:non_consensual"] = new("pornography:non_consensual", CommentRequired: false),
            ["child_abuse:exploitation"] = new("child_abuse:exploitation", CommentRequired: false),
            ["child_abuse:grooming"] = new("child_abuse:grooming", CommentRequired: false),
            ["scam:phishing"] = new("scam:phishing", CommentRequired: false),
            ["scam:impersonation"] = new("scam:impersonation", CommentRequired: false),
            ["scam:fake_goods"] = new("scam:fake_goods", CommentRequired: false),
            ["copyright"] = new("copyright", CommentRequired: true),
            ["illegal_drugs"] = new("illegal_drugs", CommentRequired: false),
            ["personal_details"] = new("personal_details", CommentRequired: false),
            ["other"] = new("other", CommentRequired: true)
        };

        internal static bool TryGetSubOptions(string id, out string title, out MenuOption[] options)
        {
            if (SubMenus.TryGetValue(id, out var entry))
            {
                title = entry.Title;
                options = entry.Options;
                return true;
            }

            title = string.Empty;
            options = [];
            return false;
        }

        internal static LeafOption? FindLeaf(string id) =>
            Leaves.TryGetValue(id, out var leaf) ? leaf : null;
    }
}
