#!/usr/bin/env python3
"""MTProto smoke tests for the canonical Layer 237 feed surface.

Telethon 1.43.2 predates these constructors, so this file contains only the
small TL envelope classes required to send and decode the server's responses.
It deliberately takes sessions and API credentials from the environment.
"""

from __future__ import annotations

import asyncio
import os
import struct
from dataclasses import dataclass
from typing import Callable, Iterable

from telethon import TelegramClient
from telethon.crypto import rsa
from telethon.extensions.binaryreader import BinaryReader
from telethon.network import ConnectionTcpAbridged
from telethon.sessions import SQLiteSession, StringSession
from telethon.tl import alltlobjects
from telethon.tl.tlobject import TLRequest, TLObject


VECTOR_ID = 0x1CB5C415


def _vector_hash(numbers: Iterable[int]) -> int:
    """Match the server's unsigned VectorHashHelper.Mix implementation."""
    accumulator = 0
    for number in numbers:
        accumulator ^= accumulator >> 21
        accumulator ^= (accumulator << 35) & ((1 << 64) - 1)
        accumulator ^= accumulator >> 4
        accumulator = (accumulator + (number & ((1 << 64) - 1))) & ((1 << 64) - 1)
    if accumulator >= 1 << 63:
        accumulator -= 1 << 64
    return accumulator or 1


def _vector(values: Iterable[object], encode: Callable[[object], bytes]) -> bytes:
    values = list(values)
    return struct.pack("<II", VECTOR_ID, len(values)) + b"".join(encode(value) for value in values)


def _int(value: int) -> bytes:
    return struct.pack("<i", value)


def _long(value: int) -> bytes:
    return struct.pack("<q", value)


def _read_vector(reader: BinaryReader, read_item: Callable[[], object]) -> list[object]:
    if reader.read_int(signed=False) != VECTOR_ID:
        raise RuntimeError("invalid TL vector constructor")
    return [read_item() for _ in range(reader.read_int())]


class FeedSourcesSettings(TLObject):
    CONSTRUCTOR_ID = 0x13E71CBC

    def __init__(self, exclude_archive: bool = False, filter_ids: list[int] | None = None):
        self.exclude_archive = exclude_archive
        self.filter_ids = filter_ids

    def _bytes(self):
        flags = (1 if self.exclude_archive else 0) | (2 if self.filter_ids else 0)
        return struct.pack("<II", self.CONSTRUCTOR_ID, flags) + (
            _vector(self.filter_ids, lambda value: _int(int(value))) if self.filter_ids else b""
        )

    @classmethod
    def from_reader(cls, reader):
        flags = reader.read_int()
        filter_ids = _read_vector(reader, reader.read_int) if flags & 2 else None
        return cls(bool(flags & 1), filter_ids)

    def to_dict(self):
        return {"_": "feedSourcesSettings", "exclude_archive": self.exclude_archive, "filter_ids": self.filter_ids}


class FeedPosition(TLObject):
    CONSTRUCTOR_ID = 0x5059DC73

    def __init__(self, date: int, peer: TLObject, message_id: int):
        self.date = date
        self.peer = peer
        self.id = message_id

    @classmethod
    def from_reader(cls, reader):
        return cls(reader.read_int(), reader.tgread_object(), reader.read_int())

    def _bytes(self):
        return struct.pack("<Ii", self.CONSTRUCTOR_ID, self.date) + self.peer._bytes() + _int(self.id)

    def to_dict(self):
        return {"_": "feedPosition", "date": self.date, "peer": self.peer.to_dict(), "id": self.id}


class FeedSettings(TLObject):
    CONSTRUCTOR_ID = 0x721251FE

    @classmethod
    def from_reader(cls, reader):
        obj = cls()
        obj.flags = reader.read_int()
        obj.exclude_archive = bool(obj.flags & 1)
        obj.open_added = bool(obj.flags & 2)
        obj.expanded_view = bool(obj.flags & 16)
        obj.filter_ids = _read_vector(reader, reader.read_int)
        obj.for_you_translate_to_lang = reader.tgread_string() if obj.flags & 4 else None
        obj.for_you_do_not_translate_langs = (
            _read_vector(reader, reader.tgread_string) if obj.flags & 8 else None
        )
        return obj

    def to_dict(self):
        return {
            "_": "feedSettings",
            "exclude_archive": self.exclude_archive,
            "open_added": self.open_added,
            "filter_ids": self.filter_ids,
        }


class FeedMessagesNotModified(TLObject):
    CONSTRUCTOR_ID = 0xC7A196E2

    @classmethod
    def from_reader(cls, reader):
        obj = cls()
        obj.settings = reader.tgread_object()
        return obj

    def to_dict(self):
        return {"_": "feed.feedMessagesNotModified", "settings": self.settings.to_dict()}


class FeedMessages(TLObject):
    CONSTRUCTOR_ID = 0xB5704D14

    @classmethod
    def from_reader(cls, reader):
        obj = cls()
        obj.flags = reader.read_int()
        obj.settings = reader.tgread_object()
        obj.max_position = reader.tgread_object() if obj.flags & 1 else None
        obj.min_position = reader.tgread_object() if obj.flags & 2 else None
        obj.read_max_position = reader.tgread_object() if obj.flags & 4 else None
        obj.messages = _read_vector(reader, reader.tgread_object)
        obj.chats = _read_vector(reader, reader.tgread_object)
        obj.users = _read_vector(reader, reader.tgread_object)
        return obj

    def to_dict(self):
        return {
            "_": "feed.feedMessages",
            "messages": self.messages,
            "chats": self.chats,
            "users": self.users,
        }


class InterestCategory(TLObject):
    CONSTRUCTOR_ID = 0x6C4666E3

    @classmethod
    def from_reader(cls, reader):
        obj = cls()
        obj.flags = reader.read_int()
        obj.id = reader.read_int()
        obj.title = reader.tgread_string()
        obj.emoji = reader.tgread_string() if obj.flags & 1 else None
        obj.emoji_document_id = reader.read_long() if obj.flags & 2 else None
        return obj

    def to_dict(self):
        return {"_": "feed.interestCategory", "id": self.id, "title": self.title, "emoji": self.emoji}


class InterestCategories(TLObject):
    CONSTRUCTOR_ID = 0xECB62FA0

    @classmethod
    def from_reader(cls, reader):
        obj = cls()
        obj.categories = _read_vector(reader, reader.tgread_object)
        obj.selected = _read_vector(reader, reader.read_int)
        return obj

    def to_dict(self):
        return {"_": "feed.interestCategories", "categories": self.categories, "selected": self.selected}


class InterestCategoriesNotModified(TLObject):
    CONSTRUCTOR_ID = 0x79CF2195

    @classmethod
    def from_reader(cls, reader):
        return cls()

    def to_dict(self):
        return {"_": "feed.interestCategoriesNotModified"}


class Layer237Message(TLObject):
    """Minimal decoder for the server's layer-237 ``message`` constructor.

    Telethon 1.43 does not know constructor ``0x7600b9d3``.  The feed test only
    needs to walk the object and inspect its id/text, so optional nested values
    are decoded through Telethon's existing constructors and retained only when
    useful.
    """

    CONSTRUCTOR_ID = 0x7600B9D3

    @classmethod
    def from_reader(cls, reader):
        obj = cls()
        obj.flags = reader.read_int()
        obj.flags2 = reader.read_int()
        obj.id = reader.read_int()
        obj.from_id = reader.tgread_object() if obj.flags & (1 << 8) else None
        if obj.flags & (1 << 29):
            reader.read_int()
        if obj.flags2 & (1 << 12):
            reader.tgread_string()
        obj.peer_id = reader.tgread_object()
        if obj.flags & (1 << 28):
            reader.tgread_object()
        if obj.flags & (1 << 2):
            reader.tgread_object()
        if obj.flags & (1 << 11):
            reader.read_long()
        if obj.flags2 & 1:
            reader.read_long()
        if obj.flags2 & (1 << 19):
            reader.tgread_object()
        if obj.flags & (1 << 3):
            reader.tgread_object()
        obj.date = reader.read_int()
        obj.message = reader.tgread_string()
        if obj.flags & (1 << 9):
            obj.media = reader.tgread_object()
        if obj.flags & (1 << 6):
            reader.tgread_object()
        if obj.flags & (1 << 7):
            _read_vector(reader, reader.tgread_object)
        if obj.flags & (1 << 10):
            obj.views = reader.read_int()
            obj.forwards = reader.read_int()
        if obj.flags & (1 << 23):
            reader.tgread_object()
        if obj.flags & (1 << 15):
            obj.edit_date = reader.read_int()
        else:
            obj.edit_date = None
        if obj.flags & (1 << 16):
            reader.tgread_string()
        if obj.flags & (1 << 17):
            reader.read_long()
        if obj.flags & (1 << 20):
            reader.tgread_object()
        if obj.flags & (1 << 22):
            _read_vector(reader, reader.tgread_object)
        if obj.flags & (1 << 25):
            reader.read_int()
        if obj.flags & (1 << 30):
            reader.read_int()
        if obj.flags2 & (1 << 2):
            reader.read_long()
        if obj.flags2 & (1 << 3):
            reader.tgread_object()
        if obj.flags2 & (1 << 5):
            reader.read_int()
        if obj.flags2 & (1 << 6):
            reader.read_long()
        if obj.flags2 & (1 << 7):
            reader.tgread_object()
        if obj.flags2 & (1 << 10):
            reader.read_int()
        if obj.flags2 & (1 << 11):
            reader.tgread_string()
        if obj.flags2 & (1 << 13):
            reader.tgread_object()
        return obj

    def to_dict(self):
        return {"_": "message", "id": self.id, "message": self.message}


class Layer237ReplyHeader(TLObject):
    CONSTRUCTOR_ID = 0xDDB5AB75

    @classmethod
    def from_reader(cls, reader):
        obj = cls()
        flags = reader.read_int()
        if flags & (1 << 4):
            reader.read_int()
        if flags & 1:
            reader.tgread_object()
        if flags & (1 << 5):
            reader.tgread_object()
        if flags & (1 << 8):
            reader.tgread_object()
        if flags & (1 << 1):
            reader.read_int()
        if flags & (1 << 6):
            reader.tgread_string()
        if flags & (1 << 7):
            _read_vector(reader, reader.tgread_object)
        if flags & (1 << 10):
            reader.read_int()
        if flags & (1 << 11):
            reader.read_int()
        if flags & (1 << 12):
            reader.tgread_bytes()
        if flags & (1 << 14):
            _read_vector(reader, reader.tgread_object)
        return obj


class Layer237Replies(TLObject):
    CONSTRUCTOR_ID = 0x83D60FC2

    @classmethod
    def from_reader(cls, reader):
        obj = cls()
        flags = reader.read_int()
        reader.read_int()
        reader.read_int()
        if flags & (1 << 1):
            _read_vector(reader, reader.tgread_object)
        if flags & 1:
            reader.read_long()
        if flags & (1 << 2):
            reader.read_int()
        if flags & (1 << 3):
            reader.read_int()
        return obj


class Layer237Poll(TLObject):
    CONSTRUCTOR_ID = 0x966E2DBF

    @classmethod
    def from_reader(cls, reader):
        reader.read_long()
        flags = reader.read_int()
        reader.tgread_object()
        _read_vector(reader, reader.tgread_object)
        if flags & (1 << 4):
            reader.read_int()
        if flags & (1 << 5):
            reader.read_int()
        if flags & (1 << 12):
            _read_vector(reader, reader.tgread_string)
        reader.read_long()
        return cls()


class Layer237MessageMediaPoll(TLObject):
    CONSTRUCTOR_ID = 0x773F4E66

    @classmethod
    def from_reader(cls, reader):
        flags = reader.read_int()
        reader.tgread_object()
        reader.tgread_object()
        if flags & 1:
            reader.tgread_object()
        return cls()


class Layer237Channel(TLObject):
    CONSTRUCTOR_ID = 0x7AD15240

    @classmethod
    def from_reader(cls, reader):
        obj = cls()
        flags = reader.read_int()
        flags2 = reader.read_int()
        obj.id = reader.read_long()
        if flags & (1 << 13):
            reader.read_long()
        reader.tgread_string()
        if flags & (1 << 6):
            reader.tgread_string()
        reader.tgread_object()
        reader.read_int()
        if flags & (1 << 9):
            _read_vector(reader, reader.tgread_object)
        if flags & (1 << 14):
            reader.tgread_object()
        if flags & (1 << 15):
            reader.tgread_object()
        if flags & (1 << 18):
            reader.tgread_object()
        if flags & (1 << 17):
            reader.read_int()
        if flags2 & 1:
            _read_vector(reader, reader.tgread_object)
        if flags2 & (1 << 4):
            reader.tgread_object()
        if flags2 & (1 << 7):
            reader.tgread_object()
        if flags2 & (1 << 8):
            reader.tgread_object()
        if flags2 & (1 << 9):
            reader.tgread_object()
        if flags2 & (1 << 10):
            reader.read_int()
        if flags2 & (1 << 11):
            reader.read_int()
        if flags2 & (1 << 13):
            reader.read_long()
        if flags2 & (1 << 14):
            reader.read_long()
        if flags2 & (1 << 18):
            reader.read_long()
        if flags2 & (1 << 20):
            reader.read_long()
        if flags2 & (1 << 22):
            reader.read_int()
        return obj


class FeedItemMessage(TLObject):
    CONSTRUCTOR_ID = 0x7E73B3A5

    @classmethod
    def from_reader(cls, reader):
        obj = cls()
        obj.message = reader.tgread_object()
        return obj

    def to_dict(self):
        return {"_": "feedItemMessage", "message": self.message}


class FeedItemMessageGroup(TLObject):
    CONSTRUCTOR_ID = 0x652F4C71

    @classmethod
    def from_reader(cls, reader):
        obj = cls()
        obj.messages = _read_vector(reader, reader.tgread_object)
        return obj

    def to_dict(self):
        return {"_": "feedItemMessageGroup", "messages": self.messages}


class FeedItemInterestCategories(TLObject):
    CONSTRUCTOR_ID = 0x6BE7187B

    @classmethod
    def from_reader(cls, reader):
        return cls()

    def to_dict(self):
        return {"_": "feedItemInterestCategories"}


class ForYouFeed(TLObject):
    CONSTRUCTOR_ID = 0xBEA16EBD

    @classmethod
    def from_reader(cls, reader):
        obj = cls()
        obj.flags = reader.read_int()
        obj.items = _read_vector(reader, reader.tgread_object)
        obj.chats = _read_vector(reader, reader.tgread_object)
        obj.users = _read_vector(reader, reader.tgread_object)
        obj.recommendation_id = reader.read_long() if obj.flags & 1 else None
        return obj

    def to_dict(self):
        return {"_": "feed.forYouFeed", "items": self.items, "chats": self.chats, "users": self.users}


class GetInterestCategoriesRequest(TLRequest):
    CONSTRUCTOR_ID = 0xBA7A1DBA
    SUBCLASS_OF_ID = 0xA2F17B57

    def __init__(self, hash: int = 0):
        self.hash = hash

    def _bytes(self):
        return struct.pack("<Iq", self.CONSTRUCTOR_ID, self.hash)

    def to_dict(self):
        return {"_": "feed.getInterestCategories", "hash": self.hash}


class SetInterestCategoriesRequest(TLRequest):
    CONSTRUCTOR_ID = 0x9F2958DC
    SUBCLASS_OF_ID = 0x87A72F9A

    def __init__(self, category_ids: list[int]):
        self.category_ids = category_ids

    def _bytes(self):
        return struct.pack("<I", self.CONSTRUCTOR_ID) + _vector(self.category_ids, lambda value: _int(int(value)))

    def to_dict(self):
        return {"_": "feed.setInterestCategories", "category_ids": self.category_ids}


class GetForYouRequest(TLRequest):
    CONSTRUCTOR_ID = 0x33B8E5EB
    SUBCLASS_OF_ID = 0xA2F17B57

    def __init__(self, limit: int = 20, query: str | None = None, refresh: bool = True):
        self.limit = limit
        self.query = query
        self.refresh = refresh

    def _bytes(self):
        flags = (1 if self.query is not None else 0) | (2 if self.refresh else 0)
        body = struct.pack("<II", self.CONSTRUCTOR_ID, flags)
        if self.query is not None:
            body += TLObject.serialize_bytes(self.query)
        return body + _int(self.limit)

    def to_dict(self):
        return {"_": "feed.getForYou", "query": self.query, "limit": self.limit, "refresh": self.refresh}


class GetFeedRequest(TLRequest):
    CONSTRUCTOR_ID = 0x9BE28F71
    SUBCLASS_OF_ID = 0xA2F17B57

    def __init__(
        self,
        filter_id: int = 0,
        limit: int = 20,
        hash: int = 0,
        settings=None,
        offset_position=None,
        add_offset: int = 0,
        max_position=None,
        min_position=None,
        offset_to_max_read: bool = False,
    ):
        self.filter_id = filter_id
        self.limit = limit
        self.hash = hash
        self.settings = settings
        self.offset_position = offset_position
        self.add_offset = add_offset
        self.max_position = max_position
        self.min_position = min_position
        self.offset_to_max_read = offset_to_max_read

    def _bytes(self):
        flags = (1 << 3 if self.offset_to_max_read else 0)
        flags |= 1 << 4 if self.settings is not None else 0
        flags |= 1 if self.offset_position is not None else 0
        flags |= 1 << 1 if self.max_position is not None else 0
        flags |= 1 << 2 if self.min_position is not None else 0
        body = struct.pack("<III", self.CONSTRUCTOR_ID, flags, self.filter_id)
        if self.settings is not None:
            body += self.settings._bytes()
        if self.offset_position is not None:
            body += self.offset_position._bytes()
        body += struct.pack("<ii", self.add_offset, self.limit)
        if self.max_position is not None:
            body += self.max_position._bytes()
        if self.min_position is not None:
            body += self.min_position._bytes()
        return body + struct.pack("<q", self.hash)

    def to_dict(self):
        return {"_": "feed.getFeed", "filter_id": self.filter_id, "limit": self.limit, "hash": self.hash}


def _register(*classes):
    for cls in classes:
        alltlobjects.tlobjects[cls.CONSTRUCTOR_ID] = cls


_register(
    FeedSourcesSettings,
    FeedPosition,
    FeedSettings,
    FeedMessages,
    FeedMessagesNotModified,
    InterestCategory,
    InterestCategories,
    InterestCategoriesNotModified,
    FeedItemMessage,
    FeedItemMessageGroup,
    FeedItemInterestCategories,
    ForYouFeed,
    Layer237Message,
    Layer237ReplyHeader,
    Layer237Replies,
    Layer237Poll,
    Layer237MessageMediaPoll,
    Layer237Channel,
)


def _required(name: str) -> str:
    value = os.environ.get(name, "")
    if not value:
        raise SystemExit(f"missing {name}")
    return value


def _session_from_file(path: str):
    """Accept either a Telethon SQLite session or a text StringSession file."""
    with open(path, "rb") as handle:
        prefix = handle.read(16)
    if prefix.startswith(b"SQLite format 3") or path.endswith(".session"):
        return SQLiteSession(path[:-8] if path.endswith(".session") else path)
    return StringSession(open(path, encoding="utf-8").read().strip())


async def run_one(session, label: str):
    api_id = int(_required("TG_API_ID"))
    api_hash = _required("TG_API_HASH")
    client = TelegramClient(
        session, api_id, api_hash, connection=ConnectionTcpAbridged, catch_up=False
    )
    await client.connect()
    if not await client.is_user_authorized():
        raise RuntimeError(f"{label}: session is not authorized")

    categories = await client(GetInterestCategoriesRequest(0))
    assert isinstance(categories, InterestCategories), type(categories)
    assert len(categories.categories) > 0, "interest catalogue must not be empty"
    if categories.selected:
        await client(SetInterestCategoriesRequest([]))
        categories = await client(GetInterestCategoriesRequest(0))
    assert len(categories.selected) == 0, "unable to clear test account interests"
    selected = await client(SetInterestCategoriesRequest([categories.categories[0].id]))
    assert selected is True, type(selected)
    categories_after = await client(GetInterestCategoriesRequest(0))
    assert categories_after.selected == [categories.categories[0].id]
    category_hash = _vector_hash(
        [category.id for category in categories_after.categories]
        + [0]
        + categories_after.selected
    )
    unchanged_categories = await client(GetInterestCategoriesRequest(category_hash))
    assert isinstance(unchanged_categories, InterestCategoriesNotModified), type(unchanged_categories)

    feed = await client(GetFeedRequest(limit=20))
    assert isinstance(feed, (FeedMessages, FeedMessagesNotModified)), type(feed)
    if isinstance(feed, FeedMessages):
        assert feed.settings is not None
        assert isinstance(feed.messages, list)
        assert isinstance(feed.chats, list)
        assert isinstance(feed.users, list)
        assert feed.messages, "Added feed must contain posts from active subscriptions"
        channel_ids = {
            getattr(message.peer_id, "channel_id", None)
            for message in feed.messages
        }
        assert None not in channel_ids, "feed message is missing its channel peer"
        assert len(channel_ids) <= len(feed.chats), "feed response is missing channel objects"
        positions = [
            (message.date, getattr(message.peer_id, "channel_id"), message.id)
            for message in feed.messages
        ]
        assert positions == sorted(positions, reverse=True), "feed must be newest-first"

        # The server hashes the exact page as date, peer, id, edit_date-or-date.
        page_hash_numbers = []
        for message in feed.messages:
            page_hash_numbers.extend(
                [
                    message.date,
                    getattr(message.peer_id, "channel_id"),
                    message.id,
                    message.edit_date if message.edit_date is not None else message.date,
                ]
            )
        page_hash = _vector_hash(page_hash_numbers)
        unchanged_feed = await client(GetFeedRequest(limit=20, hash=page_hash))
        assert isinstance(unchanged_feed, FeedMessagesNotModified), type(unchanged_feed)

    for_you = await client(GetForYouRequest(limit=10, query=""))
    assert isinstance(for_you, ForYouFeed), type(for_you)
    assert len(for_you.items) <= 10
    message_items = [item for item in for_you.items if isinstance(item, FeedItemMessage)]
    message_ids = [item.message.id for item in message_items]
    print(
        f"{label}: categories={len(categories.categories)} feed={len(getattr(feed, 'messages', []))} "
        f"for_you={len(for_you.items)} messages={message_ids} chats={len(for_you.chats)}"
    )
    await client(SetInterestCategoriesRequest([]))
    await client.disconnect()


async def main():
    rsa.add_key(open(_required("TG_SERVER_PUBKEY")).read(), old=False)
    session = os.environ.get("TG_SESSION_READER")
    if not session and os.environ.get("TG_SESSION_READER_FILE"):
        session = _session_from_file(os.environ["TG_SESSION_READER_FILE"])
    if not session:
        raise SystemExit("missing TG_SESSION_READER or TG_SESSION_READER_FILE")
    if isinstance(session, str):
        session = StringSession(session)
    await run_one(session, "reader")
    author_file = os.environ.get("TG_SESSION_AUTHOR_FILE")
    if author_file:
        await run_one(_session_from_file(author_file), "author")


if __name__ == "__main__":
    asyncio.run(main())
