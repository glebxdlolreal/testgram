using System.Diagnostics.CodeAnalysis;

namespace MyTelegram.Converters.Mappers.LatestLayer;

internal sealed class MessageServiceMapper
    : IObjectMapper<IMessageReadModel, TMessageService>,
        IObjectMapper<MessageItem, TMessageService>,
        ILayeredMapper,
        ITransientDependency
{
    public int Layer => Layers.LayerLatest;

    /// <summary>
    /// A Telegram Passport submission is one service message with two renderings: the receiving bot
    /// gets <c>messageActionSecureValuesSentMe</c> with the encrypted documents and credentials, while
    /// the user who sent them sees <c>messageActionSecureValuesSent</c>, which only names the document
    /// types. Sending the "...SentMe" form to the user would hand their own client a payload it has no
    /// rendering for - and there is no reason to ship the credentials back to their author.
    /// See https://corefork.telegram.org/api/passport
    /// </summary>
    private static IMessageAction ForViewer(IMessageAction action, bool isOut, bool isSelf)
    {
        if (action is TMessageActionStarGiftUnique gift)
            return gift.WithoutCooldowns();

        // Android uses the hash to prepay another person's upgrade. Preserve the sender's copy.
        if (action is TMessageActionStarGift { PrepaidUpgradeHash: not null } received && (!isOut || isSelf))
        {
            var copy = received.ToBytes().ToTObject<TMessageActionStarGift>()!;
            copy.PrepaidUpgradeHash = null;
            return copy;
        }

        if (!isOut)
        {
            return action;
        }

        switch (action)
        {
            case TMessageActionSecureValuesSentMe sentMe:
            {
                var types = new TVector<ISecureValueType>();
                foreach (var value in sentMe.Values ?? [])
                {
                    if (value is TSecureValue secureValue)
                    {
                        types.Add(secureValue.Type);
                    }
                }

                return new TMessageActionSecureValuesSent { Types = types };
            }

            // A settled payment is stored once, as the bot's "...SentMe" view. The buyer, who is the
            // sender, gets the trimmed messageActionPaymentSent instead: the order payload and the
            // charge ids are the bot's side of the transaction and have no rendering in the buyer's
            // client. See https://corefork.telegram.org/api/payments#5-checkout
            case TMessageActionPaymentSentMe paymentSentMe:
                // invoice_slug stays unset: messageActionPaymentSentMe has no such field to carry it
                // over, and it is optional for the client.
                return new TMessageActionPaymentSent
                {
                    Currency = paymentSentMe.Currency,
                    TotalAmount = paymentSentMe.TotalAmount,
                    SubscriptionUntilDate = paymentSentMe.SubscriptionUntilDate,
                    RecurringInit = paymentSentMe.RecurringInit,
                    RecurringUsed = paymentSentMe.RecurringUsed
                };

            // A keyboard-button Mini App submission (messages.sendWebViewData) is stored once as
            // messageActionWebViewDataSentMe for the receiving bot. The user who sent it must see
            // messageActionWebViewDataSent (without data): TDLib logs an error and drops the message
            // if a non-bot receives messageActionWebViewDataSentMe.
            // See https://corefork.telegram.org/api/bots/webapps#keyboard-button-mini-apps
            case TMessageActionWebViewDataSentMe webViewDataSentMe:
                return new TMessageActionWebViewDataSent
                {
                    Text = webViewDataSentMe.Text
                };

            // Peer request submissions carry extra peer details (name/username/photo) to the bot via
            // messageActionRequestedPeerSentMe; the user sees messageActionRequestedPeer with bare peers.
            // See https://corefork.telegram.org/api/bots/buttons#peer-requests
            case TMessageActionRequestedPeerSentMe requestedPeerSentMe:
            {
                var peers = new TVector<IPeer>();
                foreach (var requested in requestedPeerSentMe.Peers ?? [])
                {
                    switch (requested)
                    {
                        case TRequestedPeerUser user:
                            peers.Add(new TPeerUser { UserId = user.UserId });
                            break;
                        case TRequestedPeerChat chat:
                            peers.Add(new TPeerChat { ChatId = chat.ChatId });
                            break;
                        case TRequestedPeerChannel channel:
                            peers.Add(new TPeerChannel { ChannelId = channel.ChannelId });
                            break;
                    }
                }

                return new TMessageActionRequestedPeer
                {
                    ButtonId = requestedPeerSentMe.ButtonId,
                    Peers = peers
                };
            }

            default:
                return action;
        }
    }

    public TMessageService Map(IMessageReadModel source)
    {
        return Map(source, new TMessageService());
    }

    public TMessageService Map(
        IMessageReadModel source,
        TMessageService destination
    )
    {
        destination.Out = source.Out;
        //destination.Mentioned = source.Mentioned;
        //destination.MediaUnread = source.MediaUnread;
        //destination.ReactionsArePossible = source.ReactionsArePossible;
        destination.Silent = source.Silent;
        destination.Post = source.Post;
        //destination.Legacy = source.Legacy;
        destination.Id = source.MessageId;
        //destination.FromId = source.FromId;

        var peer = new Peer(source.ToPeerType, source.ToPeerId);
        destination.PeerId = peer.ToPeer();

        destination.ReplyTo = source.ReplyTo.ToMessageReplyHeader(source.ForumTopic);
        destination.Date = source.Date;
        destination.Action = ForViewer(
            source.MessageAction ?? source.MessageActionData?.ToBytes().ToTObject<IMessageAction>() ?? new TMessageActionEmpty(),
            source.Out, source.ToPeerType == PeerType.Self || source.ToPeerId == source.OwnerPeerId);
        //destination.Reactions = source.Reactions;
        destination.TtlPeriod = source.TtlPeriod;

        //if (destination.Action is TMessageActionChatAddUser)
        //{
        //    destination.ReactionsArePossible = true;
        //}
        switch (destination.Action)
        {
            case TMessageActionChatAddUser:
            case TMessageActionChatEditPhoto:
            case TMessageActionChatEditTitle:
            case TMessageActionChatJoinedByLink:
            case TMessageActionChatJoinedByRequest:
            case TMessageActionSetChatWallPaper:
            case TMessageActionSetChatTheme:
                destination.ReactionsArePossible = true;
                break;
        }

        return destination;
    }

    [return: NotNullIfNotNull("source")]
    public TMessageService? Map(MessageItem source)
    {
        return Map(source, new TMessageService());
    }

    [return: NotNullIfNotNull("source")]
    public TMessageService? Map(MessageItem source, TMessageService destination)
    {
        destination.Out = source.IsOut;
        //destination.Mentioned = source.Mentioned;
        //destination.MediaUnread = source.MediaUnread;
        //destination.ReactionsArePossible = source.ReactionsArePossible;
        destination.Silent = source.Silent;
        destination.Post = source.Post; // source.Post;
        //destination.Legacy = source.Legacy;
        destination.Id = source.MessageId;
        //destination.FromId = source.FromId;

        destination.PeerId = source.ToPeer.ToPeer();

        destination.ReplyTo = source.InputReplyTo.ToMessageReplyHeader(source.ForumTopic);
        destination.Date = source.Date;
        destination.Action = ForViewer(source.MessageAction ?? new TMessageActionEmpty(), source.IsOut,
            source.ToPeer.PeerType == PeerType.Self || source.ToPeer.PeerId == source.OwnerPeer.PeerId);
        //destination.Reactions = source.Reactions;
        destination.TtlPeriod = source.TtlPeriod;

        switch (destination.Action)
        {
            case TMessageActionChatAddUser:
            case TMessageActionChatEditPhoto:
            case TMessageActionChatEditTitle:
            case TMessageActionChatJoinedByLink:
            case TMessageActionChatJoinedByRequest:
            case TMessageActionSetChatWallPaper:
            case TMessageActionSetChatTheme:
                destination.ReactionsArePossible = true;
                break;
        }

        return destination;
    }
}