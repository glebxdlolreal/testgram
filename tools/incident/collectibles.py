"""Offline, single-operator collectible compensation. Requires pymongo and a restored historical database."""
import argparse
import hashlib
import json
import os
import sys
import time

from bson import BSON, Int64, json_util
from pymongo import MongoClient
from pymongo.write_concern import WriteConcern

UNIQUE = "unique-star-gifts"
SAVED = "saved-star-gifts"
SETS = "star-gift-collections"
THEMES = "user_chat_themes"
TYPES = "star-gifts"
JOURNAL = "incident-collectibles"
ALLOWED = {UNIQUE, SAVED, SETS, THEMES, TYPES}


def require(ok, why):
    if not ok:
        raise ValueError(why)


def digest(document):
    return hashlib.sha256(BSON.encode(document)).hexdigest()


def one(db, name, selector):
    rows = list(db[name].find(selector).limit(2))
    require(len(rows) == 1, "Missing or ambiguous " + name)
    return rows[0]


def owner(row):
    return row["OwnerUserId"], row.get("OwnerChannelId", 0)


def read_group(db, slugs):
    groups = {}
    for name, path in [(UNIQUE, "Slug"), (SAVED, "UniqueSlug"), (SETS, "Items.Slug"), (THEMES, "GiftSlug")]:
        groups[name] = {row["_id"]: row for row in db[name].find({path: {"$in": slugs}}).sort("_id")}
    return groups


TOMBSTONE = "deleted-owner-transfer"
CHANNEL_OFFER = "offer-recipient-channel"
SINGLE_LOSS = "single-auction-loss"
EVENT_CASES = ("self-craft-transfer", "incoming-transfer", "upgrade-transfer", TOMBSTONE, CHANNEL_OFFER, SINGLE_LOSS)


def deleted_anchor(db, case):
    """Return only the original saved-gift reference. Never recreate a message or enable login."""
    uid = Int64(case["owner"])
    delivery, departure = case["events"]
    ids = [delivery, case["inbox"], case["link"], case["removed"], case["defacement"],
           departure, case["deletion"]]
    require(ids == sorted(set(ids)) and all(type(i) is int and i > 0 for i in ids), "Invalid history")
    events = list(db["eventflow.events"].find({"_id": {"$in": ids}}).sort("_id"))
    require([json.loads(e["Metadata"])["event_name"] for e in events] == [
        "OutboxMessageCreatedEvent", "InboxMessageCreatedEvent", "InboxItemsAddedToOutboxMessageEvent",
        "MessageDeleted4Event", "UserProfileUpdatedEvent", "OutboxMessageCreatedEvent", "UserDeletedEvent"
    ], "Missing delivery or deletion evidence")
    out, inbox, link, removed, mark, sent, deleted = [json.loads(e["Data"]) for e in events]
    source, copy = out["OutboxMessageItem"], inbox["InboxMessageItem"]
    sender, msg = source["SenderPeer"]["PeerId"], copy["MessageId"]
    require(events[0]["AggregateId"] == events[2]["AggregateId"] and
            events[1]["AggregateId"] == events[3]["AggregateId"] and
            events[4]["AggregateId"] == events[6]["AggregateId"] and
            uid == copy["OwnerPeer"]["PeerId"] == removed["OwnerPeerId"] == source["ToPeer"]["PeerId"] and
            sender == copy["SenderPeer"]["PeerId"] == removed["SenderPeerId"] and
            inbox["SenderMessageId"] == source["MessageId"] == removed["SenderMessageId"] and
            msg == removed["MessageId"] > 0 and not removed.get("IsOut") and
            link["InboxItems"] == [{"InboxOwnerPeerId": uid, "InboxMessageId": msg}] and
            all(copy[k] == source[k] for k in ("Date", "RandomId", "MessageAction")) and
            source["MessageAction"]["Gift"]["Slug"] == case["slugs"][0], "Delivery mismatch")
    history = db["eventflow.events"].find({"AggregateId": events[1]["AggregateId"]}, {"_id": 1}).sort("_id")
    require([e["_id"] for e in history] == [case["inbox"], case["removed"]] and
            not db["eventflow-messagereadmodel"].find_one({"OwnerPeerId": uid, "MessageId": msg}),
            "Inbox history changed")
    request = sent["RequestInfo"]
    require(uid == mark["UserId"] == deleted["UserId"] == request["UserId"] and
            all(mark["RequestInfo"][k] == request[k] and request[k] for k in
                ("UserId", "PermAuthKeyId", "AuthKeyId", "SessionId", "ConnectionId")) and
            all(deleted["RequestInfo"][k] == request[k] for k in ("UserId", "PermAuthKeyId", "AuthKeyId")),
            "Different incident")
    one(db, "authkey-owner-registry", {"PermAuthKeyId": request["PermAuthKeyId"], "State": "Retired"})
    one(db, "eventflow-userreadmodel", {"UserId": uid, "Bot": False, "IsDeleted": True,
                                         "PhoneNumber": "", "HasPassword": False})
    require(not any(db[n].find_one({"UserId": uid, "IsActive": True}) for n in
                    ("eventflow-devicereadmodel", "eventflow-authkeyreadmodel")), "Active authorization")
    return msg


def upgrade_links(db, gift, uid, msg, peer, notice_date):
    """Prove both sides of a non-auction upgrade from another user's gift."""
    messages = "eventflow-messagereadmodel"
    other = one(db, messages, {"OwnerPeerId": peer, "SenderPeerId": uid,
                               "SenderMessageId": msg, "Out": False, "Date": notice_date,
                               "MessageAction.Upgrade": True, "MessageAction.Gift.Slug": gift["Slug"],
                               "MessageAction.Gift._id": gift["UniqueId"]})
    original = one(db, messages, {"OwnerPeerId": uid, "SenderPeerId": peer, "Out": False,
                                  "MessageAction.UpgradeMsgId": msg, "MessageAction.Upgraded": True})
    action = original["MessageAction"]
    require(original["Date"] <= gift["Date"] and gift["FromUserId"] == peer != uid and
            gift["OriginalRecipientUserId"] == uid and action["Saved"] and
            not action.get("Refunded") and not action.get("Converted") and
            not action["Gift"].get("Auction") and action["Gift"]["_id"] == gift["GiftId"] and
            action["Gift"]["Stars"] == gift["InitialSaleStars"] > 0 and
            min(other["MessageId"], original["MessageId"], original["SenderMessageId"]) > 0,
            "Inconsistent original gift or upgrade")
    require(not db[SAVED].find_one({"$or": [
        {"SenderMessageOwnerId": peer, "SenderMessageId": other["MessageId"]},
        {"OwnerUserId": uid, "MessageId": original["MessageId"]},
        {"OwnerUserId": uid, "UpgradedFromMessageId": original["MessageId"]},
        {"UpgradedFromSenderOwnerId": peer, "UpgradedFromSenderMessageId": original["SenderMessageId"]}]}),
        "Upgrade reference conflict")
    return dict(FromUserId=Int64(0), Date=gift["Date"], MessagePeerUserId=peer, SenderMessageOwnerId=peer,
                SenderMessageId=other["MessageId"], GiftNum=None,
                UpgradedFromMessageId=original["MessageId"], UpgradedFromSenderOwnerId=peer,
                UpgradedFromSenderMessageId=original["SenderMessageId"])


def plan_delivery(db, case):
    """Re-anchor an intact gift using its actual delivery event."""
    incoming = case["kind"] in ("incoming-transfer", TOMBSTONE)
    upgrade = case["kind"] == "upgrade-transfer"
    slug, = case["slugs"]
    ids = case["events"]
    require(case["evidence"].strip() and len(ids) >= 2 and ids == sorted(set(ids)) and
            all(type(i) is int and i > 0 for i in ids), "Ordered delivery and transfer events required")
    live = read_group(db, [slug])
    require(not live[SETS] and not live[THEMES], "Linked theme or collection")
    gift, = live[UNIQUE].values()
    saved, = live[SAVED].values()
    require(owner(gift) == owner(saved) and owner(gift)[1] == 0 and saved["IsUnique"] and
            (incoming or gift["Crafted"] == (not upgrade)) and not gift["Burned"] and not gift["IsFromBlockchain"] and
            not gift["WasOnBlockchain"] and not gift["ThemePeerId"] and not gift["ResellStars"] and
            not gift["ResellTon"] and not saved["Stars"] and not saved["PinnedToTop"] and
            saved["RandomId"] == gift["UniqueId"] and saved["GiftId"] == gift["GiftId"],
            "Not an intact personal gift")
    previous = None
    for i in ids:
        event = one(db, "eventflow.events", {"_id": i})
        require(json.loads(event["Metadata"])["event_name"] == "OutboxMessageCreatedEvent", "Wrong event")
        data = json.loads(event["Data"])
        item = data["OutboxMessageItem"]
        action = item["MessageAction"]
        obj = action["Gift"]
        sender = item["SenderPeer"]["PeerId"]
        recipient = item["ToPeer"]["PeerId"]
        owner_id = sender if upgrade and previous is None else recipient
        require(sender == data["RequestInfo"]["UserId"] == item["OwnerPeer"]["PeerId"] and
                owner_id == obj["OwnerId"]["UserId"] and not action.get("ResaleAmount") and
                not action.get("FromOffer") and not action.get("Refunded") and
                obj["Id"] == gift["UniqueId"] and obj["GiftId"] == gift["GiftId"] and
                obj["Num"] == gift["Num"] and obj["Slug"] == slug and
                bool(obj.get("Crafted")) == gift["Crafted"], "Inconsistent chain")
        if previous is None:
            require(action.get("Saved") and owner_id == case["owner"], "Invalid original recipient")
            if incoming:
                require(action.get("Transferred") and not action.get("TransferStars") and sender != recipient
                        and action["FromId"]["UserId"] == sender and not action.get("Craft")
                        and item["Date"] >= gift["Date"], "Invalid incoming transfer")
            elif upgrade:
                require(action.get("Upgrade") and not action.get("Craft") and not action.get("Transferred")
                        and not action.get("PrepaidUpgrade") and 0 <= item["Date"] - gift["Date"] <= 1
                        and not saved.get("IsAuction"), "Invalid original upgrade")
            else:
                require(action.get("Craft") and sender == recipient and
                        item["Date"] == gift["Date"], "Invalid original delivery")
            original = item
            attrs = obj["Attributes"]
            require(len(attrs) == len(gift["Attributes"]) > 0 and all(
                a.get("Name") == b.get("Name") and a.get("Document", {}).get("Id") == b.get("DocumentId")
                for a, b in zip(attrs, gift["Attributes"])), "Attributes changed")
        else:
            if previous == case["owner"] and i == ids[1]:
                departure = item["Date"]
            require(action.get("Transferred") and previous == sender and sender != recipient and
                    obj["Attributes"] == attrs and not action.get("TransferStars"), "Transfer chain broken")
        previous = owner_id
    require(previous == saved["OwnerUserId"] != case["owner"] and
            item["RandomId"] == saved["MessageRandomId"] and item["MessageId"] == saved["SenderMessageId"] and
            saved["SenderMessageOwnerId"] == sender and saved["Date"] == item["Date"], "Later movement")
    uid = Int64(case["owner"])
    originator = Int64(original["SenderPeer"]["PeerId"])
    if case["kind"] != TOMBSTONE:
        one(db, "eventflow-userreadmodel", {"UserId": uid, "IsDeleted": {"$ne": True}, "Bot": False})
    anchor = {"OwnerPeerId": uid, "MessageAction.Gift.Slug": slug, "MessageAction.Gift._id": gift["UniqueId"]}
    if incoming:
        anchor.update({"Out": False, "SenderPeerId": originator, "SenderMessageId": original["MessageId"],
                       "MessageAction.Transferred": True, "Date": original["Date"]})
    elif upgrade:
        anchor.update({"Out": True, "MessageId": original["MessageId"], "Date": original["Date"],
                       "ToPeerId": original["ToPeer"]["PeerId"], "MessageAction.Upgrade": True})
    else:
        anchor.update({"MessageId": original["MessageId"], "MessageAction.Craft": True})
    msg = deleted_anchor(db, case) if case["kind"] == TOMBSTONE else one(
        db, "eventflow-messagereadmodel", anchor)["MessageId"]
    require(msg > 0, "Missing original message")
    if incoming:
        require(not db[SAVED].find_one({"SenderMessageOwnerId": originator,
                                        "SenderMessageId": original["MessageId"]}), "Sender reference conflict")
    require(not db[SAVED].find_one({"$or": [{"OwnerUserId": uid, "MessageId": msg},
            {"MessageRandomId": original["RandomId"]}]}) and not db[SETS].find_one({"$or": [
            {"OwnerUserId": uid, "Items.MsgId": msg},
            {"OwnerUserId": previous, "Items.MsgId": saved["MessageId"]}]}), "Message reference conflict")
    # Prior offers while the confirmed original owner held the gift do not accompany its movement.
    since = {"$gte": departure}
    for name in ("star-transactions", "ton-transactions"):
        require(not db[name].find_one({"Date": since, "$or": [{"StargiftSlug": slug}, {"Gift.Slug": slug}]}),
                "Review related payments separately")
    restored = dict(saved, OwnerUserId=uid, FromUserId=originator, MessageId=msg, MessagePeerUserId=originator,
                    MessageRandomId=Int64(original["RandomId"]), SenderMessageId=original["MessageId"] if incoming else 0,
                    SenderMessageOwnerId=originator if incoming else Int64(0),
                    Stars=Int64(0 if incoming else gift["InitialSaleStars"]), Saved=True, Date=original["Date"])
    if upgrade:
        restored.update(upgrade_links(db, gift, uid, msg, Int64(original["ToPeer"]["PeerId"]), original["Date"]))
    return dict(case=case, scope={k: list(v.values()) for k, v in live.items()},
                steps=[dict(name=UNIQUE, before=gift, after=dict(gift, OwnerUserId=uid)),
                       dict(name=SAVED, before=saved, after=restored)])


def plan_offer_channel(db, case, initial=None):
    """Recover an intact accepted offer sent on to the recipient's own new single-member channel."""
    slug, = case["slugs"]
    uid = Int64(case["owner"])
    ids = case["events"]
    types = ["MessageServiceActionUpdatedEvent", "OutboxMessageCreatedEvent", "InboxMessageCreatedEvent",
             "OutboxMessageCreatedEvent", "UserNameChangedEvent", "ChannelCreatedEvent",
             "ChannelUserNameChangedEvent", "UserProfileUpdatedEvent", "OutboxMessageCreatedEvent"]
    require(case["evidence"].strip() and ids == sorted(set(ids)) and len(ids) == len(types)
            and all(type(i) is int and i > 0 for i in ids), "Missing chain")
    rows = list(db["eventflow.events"].find({"_id": {"$in": ids}}).sort("_id"))
    require([json.loads(r["Metadata"])["event_name"] for r in rows] == types, "Wrong evidence")
    accepted, sale, inbox, sent, released, created, renamed, mark, notice = [json.loads(r["Data"]) for r in rows]
    out, copy = sale["OutboxMessageItem"], inbox["InboxMessageItem"]
    move, alert = sent["OutboxMessageItem"], notice["OutboxMessageItem"]
    seller = Int64(out["SenderPeer"]["PeerId"])
    recipient = move["ToPeer"]["PeerId"]
    channel = created["ChannelId"]
    actor = sent["RequestInfo"]
    require(len({seller, uid, recipient}) == 3 and uid == actor["UserId"] == move["SenderPeer"]["PeerId"]
            == move["OwnerPeer"]["PeerId"] == released["Peer"]["PeerId"] == mark["UserId"] and
            all(e["RequestInfo"][k] == actor[k] and actor[k] for e in (released, mark)
                for k in ("UserId", "SessionId", "ConnectionId", "PermAuthKeyId", "AuthKeyId")),
            "Unrelated incident")
    one(db, "authkey-owner-registry", {"PermAuthKeyId": actor["PermAuthKeyId"], "State": "Retired"})
    one(db, "eventflow-userreadmodel", {"UserId": uid, "IsDeleted": {"$ne": True}, "Bot": False})
    require(recipient == created["CreatorId"] == created["RequestInfo"]["UserId"] ==
            renamed["RequestInfo"]["UserId"] == alert["ToPeer"]["PeerId"] and
            created["RequestInfo"]["SessionId"] == renamed["RequestInfo"]["SessionId"] and
            rows[5]["AggregateId"] == rows[6]["AggregateId"] and channel == renamed["ChannelId"] and
            not released.get("UserName") and released["OldUserName"] == renamed["UserName"] and
            0 <= renamed["RequestInfo"]["Date"] - released["RequestInfo"]["Date"] <= 60000,
            "New channel not linked to recipient and released name")
    ch = one(db, "eventflow-channelreadmodel", {"ChannelId": channel, "CreatorId": recipient,
             "ParticipantsCount": 1, "UserName": renamed["UserName"], "IsDeleted": False})
    require([d["UserId"] for d in ch["AdminList"]] == [recipient] and
            not db["channel-revenue-transactions"].find_one({"PeerId": channel}), "Channel rights changed")
    # On resume the two ownership records may already disagree. Reconstruct from
    # the reviewed images; execute() independently checks each actual record.
    live = read_group(db, [slug]) if initial is None else {
        k: {r["_id"]: r for r in records} for k, records in initial.items()}
    gift, = live[UNIQUE].values()
    saved, = live[SAVED].values()
    require(not live[SETS] and not live[THEMES] and not db[SETS].find_one({"$or": [
        {"OwnerUserId": {"$in": [uid, recipient]}}, {"OwnerChannelId": channel}]}),
        "Review collections or themes")

    require(owner(gift) == owner(saved) == (0, channel) and saved["FromUserId"] == recipient and
            saved["IsUnique"] and saved["Saved"] and saved["RandomId"] == gift["UniqueId"] and
            saved["Date"] == alert["Date"] and saved["GiftId"] == gift["GiftId"] and
            saved["GiftNum"] == gift["Num"] and not any(saved.get(k) for k in
                ("Stars", "MessageId", "SenderMessageId", "LocalMsgId", "Converted", "PinnedToTop")) and
            not any(gift.get(k) for k in ("Burned", "IsFromBlockchain", "WasOnBlockchain", "ThemePeerId",
                                         "ResellStars", "ResellTon", "TransferLockedUntil")) and
            (gift.get("ResaleListedAt") or 0) < move["Date"], "Changed channel gift")
    purchase = out["MessageAction"]
    attrs = purchase["Gift"]["Attributes"]
    require(len(attrs) == len(gift["Attributes"]) > 0 and all(
        a.get("Name") == b.get("Name") and a.get("Document", {}).get("Id") == b.get("DocumentId")
        for a, b in zip(attrs, gift["Attributes"])), "Attributes changed")
    for item, sender, field, target in [(out, seller, "UserId", uid), (move, uid, "UserId", recipient),
                                         (alert, recipient, "ChannelId", channel)]:
        action = item["MessageAction"]
        obj = action["Gift"]
        require(action["Transferred"] and action["Saved"] and not action.get("Refunded") and
                not action.get("TransferStars") and action["FromId"]["UserId"] == sender and
                obj["OwnerId"][field] == target and obj["Slug"] == slug and obj["Id"] == gift["UniqueId"]
                and obj["GiftId"] == gift["GiftId"] and obj["Num"] == gift["Num"] and
                bool(obj.get("Crafted")) == gift["Crafted"] and obj["Attributes"] == attrs and
                (item is out or not (action.get("ResaleAmount") or action.get("FromOffer"))),
                "Inconsistent chain or later purchase")
    require(alert["MessageAction"]["Peer"]["ChannelId"] == channel and
            alert["MessageAction"]["SavedId"] == gift["UniqueId"] and alert["SenderPeer"]["PeerId"] == 777000
            and out["Date"] < move["Date"] <= created["Date"] <= alert["Date"], "Wrong channel notification")
    price = purchase["ResaleAmount"]["Amount"]
    accept = accepted["MessageAction"]
    require(accept["Accepted"] and accept["Gift"]["Slug"] == slug and accept["Gift"]["Id"] == gift["UniqueId"]
            and accepted["MessageItem"]["OwnerPeer"]["PeerId"] == uid and purchase["FromOffer"] and
            price == accept["Price"]["Amount"] == gift["LastResaleStars"] > 0, "Not the original sale")
    offer = one(db, "star-gift-offers", {"Slug": slug, "SenderUserId": uid, "RecipientUserId": seller,
                "SenderMessageId": accepted["MessageItem"]["MessageId"], "Resolved": True,
                "PriceAmount": price, "Ton": False})
    one(db, "star-transactions", {"UserId": uid, "PeerUserId": seller, "Date": offer["Date"],
        "Amount": -price, "StargiftSlug": slug, "Offer": True, "Refund": False})
    one(db, "star-transactions", {"UserId": seller, "PeerUserId": uid, "Date": out["Date"],
        "Amount": {"$gt": 0, "$lte": price}, "StargiftSlug": slug, "Offer": True, "Refund": False})

    for n in ("star-transactions", "ton-transactions"):
        require(not db[n].find_one({"Date": {"$gte": move["Date"]}, "$or": [
            {"StargiftSlug": slug}, {"Gift.Slug": slug}, {"PeerChannelId": channel}]}), "Review later payment")
    msg = copy["MessageId"]
    require(out["ToPeer"]["PeerId"] == copy["OwnerPeer"]["PeerId"] == uid and
            sale["RequestInfo"]["UserId"] == copy["SenderPeer"]["PeerId"] == out["OwnerPeer"]["PeerId"] == seller
            and copy["MessageAction"] == purchase and copy["Date"] == out["Date"] and
            copy["RandomId"] == out["RandomId"] and inbox["SenderMessageId"] == out["MessageId"] > 0 and msg > 0,
            "Missing purchase anchor")
    for owner_id, number, outgoing in [(seller, out["MessageId"], True), (uid, msg, False)]:
        one(db, "eventflow-messagereadmodel", {"OwnerPeerId": owner_id, "MessageId": number, "Out": outgoing,
            "SenderPeerId": seller, "SenderMessageId": out["MessageId"], "MessageAction.FromOffer": True,
            "MessageAction.Gift.Slug": slug, "MessageAction.Gift._id": gift["UniqueId"],
            "MessageAction.Saved": True, "Date": out["Date"]})
    require(not db[SAVED].find_one({"_id": {"$ne": saved["_id"]}, "$or": [
        {"MessageRandomId": out["RandomId"]}, {"SenderMessageOwnerId": seller, "SenderMessageId": out["MessageId"]},
        {"OwnerUserId": uid, "$or": [{"MessageId": msg}, {"LocalMsgId": msg}, {"RandomId": msg}]}]}),
        "Conflicting message number")
    restored = dict(saved, OwnerUserId=uid, OwnerChannelId=Int64(0), FromUserId=seller, MessageId=msg,
                    MessagePeerUserId=seller, MessageRandomId=Int64(out["RandomId"]), SenderMessageId=out["MessageId"],
                    SenderMessageOwnerId=seller, Stars=Int64(price), Date=out["Date"])
    return dict(case=case, scope={k: list(v.values()) for k, v in live.items()},
                steps=[dict(name=UNIQUE, before=gift, after=dict(gift, OwnerUserId=uid, OwnerChannelId=Int64(0))),
                       dict(name=SAVED, before=saved, after=restored)])


def single_loss(db, case, prior=None):
    """Prove a failed one-input craft of a self-upgraded auction win after a free transfer."""
    from itertools import combinations

    slug, = case["slugs"]
    uid = Int64(case["owner"])
    require(uid > 0 and case["evidence"].strip(), "Missing original owner or evidence")
    live = read_group(db, [slug])
    require(not live[SETS] and not live[THEMES], "Linked theme or collection")
    gift = (prior["steps"][0]["before"] if prior else next(iter(live[UNIQUE].values())))
    require(len(live[UNIQUE]) == 1 and gift["Slug"] == slug and gift["Burned"] and
            not any(gift.get(k) for k in ("Crafted", "OwnerChannelId", "IsFromBlockchain",
                "WasOnBlockchain", "TransferStars", "LastResaleStars", "LastResaleTon", "ThemePeerId",
                "ResellStars", "ResellTon", "Until")) and
            gift["OriginalRecipientUserId"] == gift["FromUserId"] == uid != gift["OwnerUserId"] > 0,
            "Not an isolated burned auction gift")
    gid, num, recipient = gift["GiftId"], gift["Num"], gift["OwnerUserId"]
    one(db, "eventflow-userreadmodel", {"UserId": uid, "IsDeleted": {"$in": [None, False]}, "Bot": False})
    ids = case["events"]
    require(len(ids) == 4 and ids == sorted(set(ids)) and all(type(i) is int and i > 0 for i in ids),
            "Expected auction delivery, upgrade, link and transfer")
    events = list(db["eventflow.events"].find({"_id": {"$in": ids}}).sort("_id"))
    require([json.loads(e["Metadata"])["event_name"] for e in events] == [
        "InboxMessageCreatedEvent", "OutboxMessageCreatedEvent", "MessageServiceActionUpdatedEvent",
        "OutboxMessageCreatedEvent"], "Wrong event history")
    receipt, upgraded, linked, moved = [json.loads(e["Data"]) for e in events]
    inbox, notice, sent = receipt["InboxMessageItem"], upgraded["OutboxMessageItem"], moved["OutboxMessageItem"]
    msg, old = notice["MessageId"], inbox["MessageId"]
    link = linked["MessageAction"]
    require(0 < old < msg and inbox["OwnerPeer"]["PeerId"] == linked["MessageItem"]["OwnerPeer"]["PeerId"] == uid
            and inbox["SenderPeer"]["PeerId"] == 777000 and old == linked["MessageItem"]["MessageId"]
            and inbox["MessageAction"]["GiftNum"] == link["GiftNum"] == num
            and inbox["MessageAction"]["Gift"]["Id"] == link["Gift"]["Id"] == gid
            and link["AuctionAcquired"] and link["Saved"] and link["Upgraded"] and link["UpgradeMsgId"] == msg,
            "Wrong auction delivery")
    for row, item, target, flag in [(upgraded, notice, uid, "Upgrade"), (moved, sent, recipient, "Transferred")]:
        action = item["MessageAction"]
        obj = action["Gift"]
        require(row["RequestInfo"]["UserId"] == item["SenderPeer"]["PeerId"] == uid and
                item["ToPeer"]["PeerId"] == obj["OwnerId"]["UserId"] == target and
                action[flag] and action["Saved"] and not action.get("TransferStars") and
                not action.get("ResaleAmount") and not action.get("FromOffer") and not obj.get("Crafted") and
                (obj["Id"], obj["GiftId"], obj["Slug"], obj["Num"]) == (gift["UniqueId"], gid, slug, num) and
                obj["Attributes"] == notice["MessageAction"]["Gift"]["Attributes"] and
                [(v["Name"], v["RarityPermille"]) for v in obj["Attributes"]] ==
                [(v["Name"], v["RarityPermille"]) for v in gift["Attributes"]], "Wrong upgrade or transfer")
    require(gift["Date"] == notice["Date"] < sent["Date"], "Wrong upgrade date")
    one(db, "eventflow-messagereadmodel", {"OwnerPeerId": uid, "MessageId": old, "Out": False,
        "SenderPeerId": 777000, "SenderMessageId": receipt["SenderMessageId"], "MessageAction.GiftNum": num,
        "MessageAction.UpgradeMsgId": msg, "MessageAction.Upgraded": True, "MessageAction.Saved": True})
    one(db, "eventflow-messagereadmodel", {"OwnerPeerId": uid, "MessageId": msg, "Out": True,
        "MessageAction.Upgrade": True, "MessageAction.Gift.Slug": slug,
        "MessageAction.Gift._id": gift["UniqueId"], "MessageAction.Saved": True})
    require(not db[SETS].find_one({"OwnerUserId": {"$in": [uid, recipient]}}) and
            not db["star-gift-offers"].find_one({"Slug": slug}), "Collection or offer requires review")
    for currency in ("star-transactions", "ton-transactions"):
        require(not db[currency].find_one({"Date": {"$gte": sent["Date"]}, "$or": [
            {"StargiftSlug": slug}, {"Gift.Slug": slug}, {"UserId": uid, "PeerUserId": recipient},
            {"UserId": recipient, "PeerUserId": uid}]}), "Review later payments")

    # Each success reuses its first serial and sums all original bids. A consumed serial
    # stays burned under the crafter. Require a unique, disjoint solution for every result.
    auction = one(db, "star-gift-auctions", {"GiftId": gid, "Finished": True})
    catalogue = prior["steps"][1]["before"] if prior else one(db, TYPES, {"GiftId": gid})
    bids = list(db["star-gift-auction-acquired"].find({"GiftId": gid}))
    prices = {r["GiftNum"]: r["BidAmount"] for r in bids}
    require(len(prices) == len(bids) == auction["AvailabilityTotal"] - auction["GiftsLeft"] and
            all(p > 0 for p in prices.values()) and catalogue["AvailabilityRemains"] == auction["GiftsLeft"]
            and any(r["GiftNum"] == num and r["UserId"] == r["PeerUserId"] == uid and
                    r["Date"] == inbox["Date"] for r in bids), "Incomplete auction ledger")
    series = list(db[UNIQUE].find({"GiftId": gid}))
    by_num = {v["Num"]: v for v in series}
    require(len(by_num) == len(series) and by_num[num]["_id"] == gift["_id"], "Duplicate serial")
    by_num[num] = gift  # normalize an interrupted run; execute checks the actual step prefix
    burned = {n for n, v in by_num.items() if v["Burned"]}
    results = {n for n, v in by_num.items() if v.get("Crafted")}
    require(len(burned) <= 64 and not burned & results and
            auction["AvailabilityTotal"] - len(burned) == catalogue["AvailabilityTotal"] and
            all(v["InitialSaleStars"] == prices[n] for n, v in by_num.items() if n not in results)
            and [n for n in burned if owner(by_num[n]) == (recipient, 0)] == [num],
            "Inconsistent supply, prices or multiple losses under this owner")
    solutions, used = {}, set()
    for event_id in case["results"]:
        row = one(db, "eventflow.events", {"_id": event_id})
        require(json.loads(row["Metadata"])["event_name"] == "OutboxMessageCreatedEvent", "Not a craft notice")
        data = json.loads(row["Data"])
        act = data["OutboxMessageItem"]["MessageAction"]
        item, crafter = act["Gift"], data["RequestInfo"]["UserId"]
        n = item["Num"]
        require(act["Craft"] and n in results and str(n) not in solutions and item["GiftId"] == gid and
                item["Id"] == by_num[n]["UniqueId"] and item["OwnerId"]["UserId"] == crafter != recipient,
                "Missing craft or possible surviving result from this recipient")
        pool = sorted(j for j in burned if owner(by_num[j]) == (crafter, 0))
        delta = by_num[n]["InitialSaleStars"] - prices[n]
        choices = [list(part) for size in range(4) for part in combinations(pool, size)
                   if sum(prices[j] for j in part) == delta]
        require(len(choices) == 1 and not used.intersection(choices[0]), "Ambiguous craft inputs")
        solutions[str(n)] = choices[0]
        used.update(choices[0])
    require(len(solutions) == len(results) and num not in used, "Incomplete craft accounting")
    # A new storage key is required; the public identity and both historical message anchors are retained.
    saved = dict(_id=gift["_id"], OwnerUserId=uid, OwnerChannelId=Int64(0), FromUserId=Int64(0),
        MessageId=msg, SenderMessageId=0, SenderMessageOwnerId=Int64(0), MessagePeerUserId=uid,
        PinnedOrder=0, UpgradeSeparate=False, Converted=False, UpgradedFromMessageId=old,
        UpgradedFromSenderMessageId=0, UpgradedFromSenderOwnerId=Int64(0), FromChannelId=Int64(0),
        LocalMsgId=0, GiftId=gid, Stars=gift["InitialSaleStars"], ConvertStars=Int64(0), UpgradeStars=None,
        NameHidden=False, Saved=True, Date=gift["Date"], MessageText=None, MessageEntities=None,
        RandomId=gift["UniqueId"], MessageRandomId=Int64(notice["RandomId"]), PinnedToTop=False,
        ChatNotificationsEnabled=None, IsUnique=True, UniqueSlug=slug, IsAuction=True, GiftNum=num,
        PrepaidUpgrade=False, PrepaidUpgradeHash=None, CanTransferAt=None, CanResellAt=None, CanCraftAt=None)
    for field in ("DocumentId", "DocumentAccessHash", "FileReference", "DocumentDate", "MimeType", "DocumentSize", "DcId"):
        saved[field] = gift[field]
    require(not db[SAVED].find_one({"_id": {"$ne": saved["_id"]}, "$or": [
        {"RandomId": gift["UniqueId"]}, {"MessageRandomId": saved["MessageRandomId"]},
        {"GiftId": gid, "GiftNum": num}, {"OwnerUserId": uid, "$or": [
            {"MessageId": {"$in": [old, msg]}}, {"LocalMsgId": {"$in": [old, msg]}},
            {"UpgradedFromMessageId": old}]}]}), "Saved gift reference collision")
    scope = {UNIQUE: [gift], SAVED: [], SETS: [], THEMES: []}
    return dict(case=case, scope=scope, crafts=solutions, steps=[
        dict(name=UNIQUE, before=gift, after=dict(gift, OwnerUserId=uid, Burned=False)),
        dict(name=TYPES, before=catalogue, after=dict(catalogue, AvailabilityTotal=catalogue["AvailabilityTotal"] + 1)),
        dict(name=SAVED, before=None, after=saved)])


def plan_group(db, source, case):
    if case["kind"] == SINGLE_LOSS:
        return single_loss(db, case)
    if case["kind"] == CHANNEL_OFFER:
        return plan_offer_channel(db, case)
    if case["kind"] in EVENT_CASES:
        return plan_delivery(db, case)
    slugs = sorted(case["slugs"])
    require(slugs and all(isinstance(x, str) and x for x in slugs) and
            len(slugs) == len(set(slugs)) <= 4, "Expected one transfer or one craft group")
    require(case["evidence"].strip() and case["snapshot"].strip(), "Missing evidence")
    require(case["kind"] in ("transfer", "craft") and
            (case["kind"] == "craft" or len(slugs) == 1), "Unsupported group")
    old, live = read_group(source, slugs), read_group(db, slugs)
    steps = []

    def add(name, before, after):
        if before != after:
            steps.append(dict(name=name, before=before, after=after))

    def by_slug(group, name, path, slug):
        matches = [r for r in group[name].values() if r[path] == slug]
        require(len(matches) <= 1, "Duplicate " + name)
        return next(iter(matches), None)

    type_ids = set()
    burned = crafted = 0
    for slug in slugs:
        original = by_slug(old, UNIQUE, "Slug", slug)
        current = by_slug(live, UNIQUE, "Slug", slug)
        require(original and current and not original.get("Burned"), "Missing historical collectible")
        require(all(original[k] == current[k] for k in ("_id", "GiftId", "UniqueId", "Slug", "Num")),
                "Collectible identity changed")
        type_ids.add(current["GiftId"])
        if case["kind"] == "craft":
            require(not original.get("Crafted") and bool(current.get("Crafted")) != bool(current.get("Burned")),
                    "Expected consumed input or reused craft result")
            crafted += int(bool(current.get("Crafted")))
            burned += int(bool(current.get("Burned")))
        else:
            require(not current.get("Burned") and owner(current) != owner(original) and
                    current.get("Crafted") == original.get("Crafted") and
                    current.get("Attributes") == original.get("Attributes"), "Not a simple transfer")
        original_saved = by_slug(old, SAVED, "UniqueSlug", slug)
        current_saved = by_slug(live, SAVED, "UniqueSlug", slug)
        require(original_saved and original_saved["IsUnique"] and owner(original_saved) == owner(original)
                and original_saved["GiftId"] == original["GiftId"], "Invalid previous saved gift")
        require((not current_saved and current.get("Burned")) or
                (current_saved and not current.get("Burned") and owner(current_saved) == owner(current)),
                "Invalid current saved gift")
        # Later upgrades advance issuance for every gift of this type. Neither
        # a transfer nor a craft reversal may rewind the catalogue or a hold.
        restored = dict(original)
        for field in ("AvailabilityIssued", "AvailabilityTotal", "IncidentHoldUntil"):
            if field in current:
                restored[field] = current[field]
            else:
                restored.pop(field, None)
        if case["kind"] == "transfer":
            # Only MoveCollectibleAsync's ownership and cleared fields may differ.
            # A new listing, theme or unrelated edit needs separate review.
            expected = dict(restored, OwnerUserId=current["OwnerUserId"],
                            OwnerChannelId=current["OwnerChannelId"])
            for field, cleared in (("ResellStars", 0), ("ResellTon", 0), ("ResaleTonOnly", False),
                                   ("Until", None), ("ThemePeerType", None), ("ThemePeerId", None),
                                   ("ThemeOwnerUserId", None)):
                if field in current or field in expected:
                    expected[field] = cleared
            require(expected == current, "Later change to transferred collectible")
        add(UNIQUE, current, restored)

    require(len(type_ids) == 1 and crafted <= 1, "Inconsistent craft group")
    if case["kind"] == "craft":
        require(set(case["consumed"]) == {s for s in slugs if
                by_slug(live, UNIQUE, "Slug", s)["Burned"]} and
                case["result"] == next((s for s in slugs if
                by_slug(live, UNIQUE, "Slug", s).get("Crafted")), None),
                "Review all inputs and the craft result together")
        if burned:
            catalogue = one(db, TYPES, {"GiftId": next(iter(type_ids))})
            if catalogue.get("AvailabilityTotal") is not None:
                restored = dict(catalogue, AvailabilityTotal=catalogue["AvailabilityTotal"] + burned)
                add(TYPES, catalogue, restored)

    for name in (SAVED, THEMES, SETS):
        for key in sorted(set(old[name]) | set(live[name]), key=str):
            previous = old[name].get(key)
            current = live[name].get(key)
            if not current:
                current = db[name].find_one({"_id": key})
            if name == SETS:
                require(previous and current and owner(previous) == owner(current),
                        "Collection deleted or newly assigned")
                def without(row):
                    return [i for i in row["Items"] if i.get("Slug") not in slugs]
                require(without(previous) == without(current), "Collection contents changed")
                previous = dict(current, Items=previous["Items"])
            elif name == THEMES:
                require(not current or current == previous, "New theme in use")
            elif current:
                require(current["UniqueSlug"] in slugs, "Saved gift ID reused")
            add(name, current, previous)
    # Remove current saved copies before restoring old copies with the same slug.
    steps.sort(key=lambda step: 0 if step["after"] is None else 1)
    require(steps, "No compensation needed")
    scope = {name: list(group.values()) for name, group in live.items()}
    return {"case": case, "scope": scope, "steps": steps}


def execute(db, source, case, mode, approved, attestation):
    require(not db["star-gift-offers"].find_one({"Slug": {"$in": case["slugs"]}, "Resolved": False}),
            "Open purchase offer")
    db = db.with_options(write_concern=WriteConcern(w="majority", j=True))
    journal = db[JOURNAL]
    key = digest(dict(slugs=sorted(case["slugs"])))
    require(not journal.find_one({"_id": {"$ne": key}, "plan.case.slugs": {"$in": case["slugs"]}}),
            "Another recovery already covers this collectible")
    entry = journal.find_one({"_id": key})
    if entry and case["kind"] == TOMBSTONE:
        deleted_anchor(db, case)
    plan = entry["plan"] if entry else plan_group(db, source, case)
    sha = digest(plan)
    require(case == plan["case"] and (not entry or sha == entry["digest"]), "Journal mismatch")
    if entry and not entry["complete"] and case["kind"] == SINGLE_LOSS:
        require(digest(single_loss(db, case, plan)) == sha, "Auction or craft evidence changed")
    if entry and not entry["complete"] and case["kind"] == CHANNEL_OFFER:
        require(digest(plan_offer_channel(db, case, plan["scope"])) == sha, "Channel evidence changed")
    require(mode == "dry-run" or sha == approved, "Review the dry-run digest")
    pending = []
    expected = {name: {r["_id"]: r for r in rows} for name, rows in plan["scope"].items()}
    for step in plan["steps"]:
        name, before, after = step["name"], step["before"], step["after"]
        require(name in ALLOWED, "Unknown collection")
        row_id = (before or after)["_id"]
        actual = db[name].find_one({"_id": row_id})
        if actual == after:
            require(entry and not pending, "Unexpected operation order")
            if name in expected:
                if after is None:
                    expected[name].pop(row_id, None)
                else:
                    expected[name][row_id] = after
        else:
            require(actual == before, "Concurrent change in " + name)
            pending.append(step)
    for name, group in read_group(db, case["slugs"]).items():
        require(group == expected[name], "Linked records changed")
    require(not entry or not entry["complete"] or not pending, "Completed case drifted")
    if mode == "dry-run":
        return sha, plan, len(pending)
    if mode == "verify":
        require(entry and entry["complete"] and not pending, "Incomplete journal")
        return sha, plan, 0
    require(mode == "apply" and case["classification"] == "confirmed" and attestation,
            "Attribution and writer freeze required")
    if not entry:
        journal.create_index("plan.case.slugs", unique=True)
        journal.insert_one({"_id": key, "digest": sha, "attestation": attestation, "plan": plan,
                            "complete": False, "started": int(time.time())})
    for step in pending:
        collection = db[step["name"]]
        before, after = step["before"], step["after"]
        if before is None:
            collection.insert_one(dict(after))
            continue
        guard = {"_id": before["_id"], "$expr": {"$eq": ["$$ROOT", {"$literal": before}]}}
        if after is None:
            require(collection.delete_one(guard).deleted_count == 1, "Delete conflict")
        else:
            require(collection.replace_one(guard, after).modified_count == 1, "Replace conflict")
    if not entry or not entry["complete"]:
        journal.update_one({"_id": key, "digest": sha}, {"$set": {"complete": True}})
    return execute(db, source, case, "verify", sha, None)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("mode", choices=["dry-run", "apply", "verify"])
    parser.add_argument("case_file")
    parser.add_argument("--database", required=True)
    parser.add_argument("--snapshot-db")
    parser.add_argument("--digest")
    parser.add_argument("--attestation")
    args = parser.parse_args()
    with open(args.case_file, encoding="utf8") as f:
        case = json.load(f)
    from contextlib import ExitStack
    with ExitStack() as stack:
        target = stack.enter_context(MongoClient(os.environ["INCIDENT_MONGO_URI"]))
        source = None
        if case["kind"] not in EVENT_CASES:
            require(args.snapshot_db, "Snapshot required")
            source = stack.enter_context(MongoClient(os.environ["SNAPSHOT_MONGO_URI"]))[args.snapshot_db]
        sha, plan, count = execute(target[args.database], source, case, args.mode,
                                   args.digest, args.attestation)
        print(json_util.dumps(dict(digest=sha, pending=count, plan=plan if args.mode == "dry-run" else None),
                              json_options=json_util.CANONICAL_JSON_OPTIONS))


if __name__ == "__main__":
    try:
        main()
    except Exception as error:
        # Connection exceptions may contain credentials; duplicate-key details can contain personal data.
        sys.exit(str(error) if type(error) is ValueError else type(error).__name__)
