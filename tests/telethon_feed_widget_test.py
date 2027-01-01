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
import time
import uuid
import zlib
from typing import Callable, Iterable

from telethon import TelegramClient, events, functions, types
from telethon.tl.types import Updates
from telethon.crypto import rsa
from telethon.errors import RPCError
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


def _peer_id(peer: TLObject | None) -> int | None:
    if peer is None:
        return None
    for field in ("channel_id", "chat_id", "user_id"):
        value = getattr(peer, field, None)
        if value is not None:
            return int(value)
    return None


def _feed_page_hash(feed: FeedMessages, request: GetFeedRequest) -> int:
    settings = feed.settings
    values = [request.filter_id, request.limit, request.add_offset, int(request.offset_to_max_read)]
    for position in (request.max_position, request.min_position, request.offset_position):
        values.extend([
            position.date if position else 0,
            position.id if position else 0,
            _peer_id(position.peer) if position else 0,
        ])
    values.extend([
        int(settings.exclude_archive), int(settings.open_added), int(settings.expanded_view),
        len(settings.filter_ids), *settings.filter_ids,
    ])
    for language in (settings.for_you_translate_to_lang or "",):
        values.append(len(language))
        values.extend(ord(char) for char in language)
    languages = settings.for_you_do_not_translate_langs or []
    values.append(len(languages))
    for language in languages:
        values.append(len(language))
        values.extend(ord(char) for char in language)
    read_position = feed.read_max_position
    values.extend([
        read_position.date if read_position else 0,
        read_position.id if read_position else 0,
        _peer_id(read_position.peer) if read_position else 0,
    ])
    for message in feed.messages:
        values.extend([
            message.date,
            _peer_id(message.peer_id) or 0,
            message.id,
            message.edit_date if message.edit_date is not None else message.date,
        ])
    return _vector_hash(values)


def _for_you_messages(feed: ForYouFeed) -> list[TLObject]:
    messages = []
    for item in feed.items:
        if isinstance(item, FeedItemMessage):
            messages.append(item.message)
        elif isinstance(item, FeedItemMessageGroup):
            messages.extend(item.messages)
    return messages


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
        flags = (1 if self.exclude_archive else 0) | (2 if self.filter_ids is not None else 0)
        return struct.pack("<II", self.CONSTRUCTOR_ID, flags) + (
            _vector(self.filter_ids, lambda value: _int(int(value))) if self.filter_ids is not None else b""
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


class UpdateReadFeed(TLObject):
    CONSTRUCTOR_ID = 0x74585FB1

    @classmethod
    def from_reader(cls, reader):
        obj = cls()
        obj.flags = reader.read_int()
        obj.filter_id = reader.read_int()
        obj.max_position = reader.tgread_object()
        obj.unread_count = reader.read_int() if obj.flags & 1 else None
        obj.unread_muted_count = reader.read_int() if obj.flags & 1 else None
        return obj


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


class GetSettingsRequest(TLRequest):
    CONSTRUCTOR_ID = 0xC840BDC7
    SUBCLASS_OF_ID = 0xA2F17B57

    def _bytes(self):
        return struct.pack("<I", self.CONSTRUCTOR_ID)


class SetSelectedTabRequest(TLRequest):
    CONSTRUCTOR_ID = 0xFC22DBD8
    SUBCLASS_OF_ID = 0xA2F17B57

    def __init__(self, open_added: bool):
        self.open_added = open_added

    def _bytes(self):
        boolean = 0x997275B5 if self.open_added else 0xBC799737
        return struct.pack("<II", self.CONSTRUCTOR_ID, boolean)


class SetExpandedViewRequest(TLRequest):
    CONSTRUCTOR_ID = 0xD09BF9B7
    SUBCLASS_OF_ID = 0xA2F17B57

    def __init__(self, expanded_view: bool):
        self.expanded_view = expanded_view

    def _bytes(self):
        boolean = 0x997275B5 if self.expanded_view else 0xBC799737
        return struct.pack("<II", self.CONSTRUCTOR_ID, boolean)


class SetForYouSettingsRequest(TLRequest):
    CONSTRUCTOR_ID = 0xDE270467
    SUBCLASS_OF_ID = 0xA2F17B57

    def __init__(self, translate_to_lang: str | None, do_not_translate_langs: list[str] | None):
        self.translate_to_lang = translate_to_lang
        self.do_not_translate_langs = do_not_translate_langs

    def _bytes(self):
        flags = (1 if self.translate_to_lang is not None else 0) | (
            2 if self.do_not_translate_langs is not None else 0
        )
        body = struct.pack("<II", self.CONSTRUCTOR_ID, flags)
        if self.translate_to_lang is not None:
            body += TLObject.serialize_bytes(self.translate_to_lang)
        if self.do_not_translate_langs is not None:
            body += _vector(self.do_not_translate_langs, TLObject.serialize_bytes)
        return body


class ReadFeedRequest(TLRequest):
    CONSTRUCTOR_ID = 0xB436C1FF
    SUBCLASS_OF_ID = 0xA2F17B57

    def __init__(self, filter_id: int, max_position: FeedPosition):
        self.filter_id = filter_id
        self.max_position = max_position

    def _bytes(self):
        return struct.pack("<Ii", self.CONSTRUCTOR_ID, self.filter_id) + self.max_position._bytes()


class UpdateForYouSettings(TLObject):
    CONSTRUCTOR_ID = 0xB61725AE

    @classmethod
    def from_reader(cls, reader):
        obj = cls()
        obj.settings = reader.tgread_object()
        return obj


class TextWithEntities(TLObject):
    CONSTRUCTOR_ID = 0x751F3146

    @classmethod
    def from_reader(cls, reader):
        obj = cls()
        obj.text = reader.tgread_string()
        obj.entities = _read_vector(reader, reader.tgread_object)
        return obj


class MessageEntityBold(TLObject):
    CONSTRUCTOR_ID = 0xBD610BC9

    def __init__(self, offset: int, length: int):
        self.offset = offset
        self.length = length

    def _bytes(self):
        return struct.pack("<Iii", self.CONSTRUCTOR_ID, self.offset, self.length)

    @classmethod
    def from_reader(cls, reader):
        return cls(reader.read_int(), reader.read_int())


class HiddenChannel(TLObject):
    CONSTRUCTOR_ID = 0xB1E5B0C4

    @classmethod
    def from_reader(cls, reader):
        obj = cls()
        obj.peer = reader.tgread_object()
        obj.hidden_at = reader.read_int()
        return obj


class HiddenChannels(TLObject):
    CONSTRUCTOR_ID = 0x0A5C48FA

    @classmethod
    def from_reader(cls, reader):
        obj = cls()
        obj.count = reader.read_int()
        obj.items = _read_vector(reader, reader.tgread_object)
        obj.chats = _read_vector(reader, reader.tgread_object)
        obj.users = _read_vector(reader, reader.tgread_object)
        obj.next_offset = reader.tgread_string()
        return obj


class GetHiddenChannelsRequest(TLRequest):
    CONSTRUCTOR_ID = 0xED7BF82B
    SUBCLASS_OF_ID = 0xA2F17B57

    def __init__(self, offset: str = "", limit: int = 100, query: str | None = None):
        self.offset = offset
        self.limit = limit
        self.query = query

    def _bytes(self):
        flags = 1 if self.query is not None else 0
        body = struct.pack("<II", self.CONSTRUCTOR_ID, flags)
        if self.query is not None:
            body += TLObject.serialize_bytes(self.query)
        return body + TLObject.serialize_bytes(self.offset) + _int(self.limit)


class SetChannelHiddenRequest(TLRequest):
    CONSTRUCTOR_ID = 0x1E9646F1
    SUBCLASS_OF_ID = 0x87A72F9A

    def __init__(self, channel_id: int, access_hash: int, hidden: bool):
        self.channel_id = channel_id
        self.access_hash = access_hash
        self.hidden = hidden

    def _bytes(self):
        boolean = 0x997275B5 if self.hidden else 0xBC799737
        return struct.pack("<I I q q I", self.CONSTRUCTOR_ID, 0xF35AEC28,
                           self.channel_id, self.access_hash, boolean)


class SponsoredMessagesEmpty(TLObject):
    CONSTRUCTOR_ID = 0x1839490F

    @classmethod
    def from_reader(cls, reader):
        return cls()


class GetSponsoredMessagesRequest(TLRequest):
    CONSTRUCTOR_ID = 0x87AF16D4
    SUBCLASS_OF_ID = 0xA2F17B57

    def __init__(self, for_you: bool):
        self.for_you = for_you

    def _bytes(self):
        return struct.pack("<II", self.CONSTRUCTOR_ID, 1 if self.for_you else 0)


class InputFeedPostText(TLObject):
    CONSTRUCTOR_ID = 0xEBBCCFCE

    def __init__(self, text: str, entities: list[TLObject] | None = None):
        self.text = text
        self.entities = entities or []

    def _bytes(self):
        return struct.pack("<I", self.CONSTRUCTOR_ID) + struct.pack("<I", 0x751F3146) + \
            TLObject.serialize_bytes(self.text) + _vector(self.entities, lambda item: item._bytes())


class InputFeedPost(TLObject):
    CONSTRUCTOR_ID = 0x86083459

    def __init__(self, channel_id: int, access_hash: int, message_id: int):
        self.channel_id = channel_id
        self.access_hash = access_hash
        self.message_id = message_id

    def _bytes(self):
        return struct.pack("<I I q q i", self.CONSTRUCTOR_ID, 0x27BCBBFC,
                           self.channel_id, self.access_hash, self.message_id)


class TranslatedText(TLObject):
    CONSTRUCTOR_ID = 0x33DB32F8

    @classmethod
    def from_reader(cls, reader):
        obj = cls()
        obj.result = _read_vector(reader, reader.tgread_object)
        return obj


class TranslatePostsRequest(TLRequest):
    CONSTRUCTOR_ID = 0xE6D7795E
    SUBCLASS_OF_ID = 0xD4CA2A

    def __init__(self, posts: list[TLObject], to_lang: str):
        self.posts = posts
        self.to_lang = to_lang

    def _bytes(self):
        return struct.pack("<I", self.CONSTRUCTOR_ID) + _vector(self.posts, lambda item: item._bytes()) + \
            TLObject.serialize_bytes(self.to_lang)


class ReportFeedEventsRequest(TLRequest):
    CONSTRUCTOR_ID = 0xE4A2D5D0
    SUBCLASS_OF_ID = 0x87A72F9A

    def __init__(self, events: list[TLObject]):
        self.events = events

    def _bytes(self):
        return struct.pack("<I", self.CONSTRUCTOR_ID) + _vector(self.events, lambda item: item._bytes())


class InputFeedEvent(TLObject):
    CONSTRUCTOR_ID = 0x6F89170E

    def __init__(self, channel_id: int, access_hash: int, message_id: int,
                 action: str, recommendation_id: int | None = None, role: str | None = None,
                 rank: int | None = None, surface: str = "feed"):
        self.channel_id = channel_id
        self.access_hash = access_hash
        self.message_id = message_id
        self.action = action
        self.recommendation_id = recommendation_id
        self.role = role
        self.rank = rank
        self.surface = surface

    def _bytes(self):
        flags = (1 if self.recommendation_id is not None else 0) | \
                (2 if self.rank is not None else 0) | (4 if self.role is not None else 0)
        body = struct.pack("<I I q q i", self.CONSTRUCTOR_ID, 0x27BCBBFC,
                           self.channel_id, self.access_hash, self.message_id)
        body += TLObject.serialize_bytes(self.action) + TLObject.serialize_bytes(self.surface) + _int(flags)
        if self.recommendation_id is not None:
            body += _long(self.recommendation_id)
        if self.rank is not None:
            body += _int(self.rank)
        if self.role is not None:
            body += TLObject.serialize_bytes(self.role)
        return body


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
        obj.invert_media = bool(obj.flags & (1 << 27))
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
            obj.access_hash = reader.read_long()
        else:
            obj.access_hash = None
        obj.title = reader.tgread_string()
        if flags & (1 << 6):
            obj.username = reader.tgread_string()
        else:
            obj.username = None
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


class Layer237User(types.User):
    CONSTRUCTOR_ID = 0xB1B8CC83

    @classmethod
    def from_reader(cls, reader):
        reader.read_int()
        flags2 = reader.read_int()
        reader.seek(-8)
        obj = super().from_reader(reader)
        if flags2 & (1 << 21):
            obj.linked_community_id = reader.read_long()
        return obj


class InlineWidgetInput(TLObject):
    CONSTRUCTOR_ID = 0xF597A3F0
    HTML = "<html><body>Feed widget smoke</body></html>"

    def _bytes(self):
        return (struct.pack("<IIii", self.CONSTRUCTOR_ID, 0x6F, 240, 90)
                + self.serialize_bytes(self.HTML) + self.serialize_bytes("initial")
                + self.serialize_bytes("private") + self.serialize_bytes("widget")
                + _vector([], lambda item: item._bytes()))


class InlineWidgetById(TLObject):
    CONSTRUCTOR_ID = 0xFE8B792B

    def __init__(self, widget_id):
        self.widget_id = widget_id

    def _bytes(self):
        return (struct.pack("<IIq", self.CONSTRUCTOR_ID, 9, self.widget_id)
                + self.serialize_bytes("reused") + self.serialize_bytes("widget"))


class InlineWidget(TLObject):
    CONSTRUCTOR_ID = 0xBAA17834

    @classmethod
    def from_reader(cls, reader):
        obj = cls()
        flags = reader.read_int()
        obj.invert_media = bool(flags & 32)
        obj.width, obj.height = reader.read_int(), reader.read_int()
        obj.payload = reader.tgread_bytes()
        obj.public_data = reader.tgread_string() if flags & 1 else None
        obj.public_data_hash = reader.read_long() if flags & 1 else None
        obj.chat_data = reader.tgread_string() if flags & 2 else None
        obj.reply_markup = reader.tgread_object() if flags & 4 else None
        obj.widget_id = reader.read_long() if flags & 8 else None
        obj.message = reader.tgread_string()
        obj.entities = _read_vector(reader, reader.tgread_object) if flags & 16 else []
        return obj


class WidgetMedia(TLObject):
    CONSTRUCTOR_ID = 0x2238F214

    @classmethod
    def from_reader(cls, reader):
        obj = cls()
        flags = reader.read_int()
        obj.is_copy, obj.can_query, obj.background_query = (bool(flags & bit) for bit in (1, 2, 4))
        obj.width, obj.height = reader.read_int(), reader.read_int()
        obj.payload = reader.tgread_bytes()
        obj.public_data = reader.tgread_string() if flags & 8 else None
        obj.public_data_hash = reader.read_long() if flags & 8 else None
        obj.chat_data = reader.tgread_string() if flags & 16 else None
        obj.widget_id = reader.read_long() if flags & 32 else None
        return obj


class WidgetData(TLObject):
    CONSTRUCTOR_ID = 0x04493BFF

    @classmethod
    def from_reader(cls, reader):
        obj = cls()
        obj.hash, obj.data, obj.period = reader.read_long(), reader.tgread_string(), reader.read_int()
        return obj


class WidgetUnchanged(TLObject):
    CONSTRUCTOR_ID = 0xB9196E57

    @classmethod
    def from_reader(cls, reader):
        obj = cls()
        obj.period = reader.read_int()
        return obj


class WidgetQueryData(TLObject):
    CONSTRUCTOR_ID = 0x16D8CF0B

    @classmethod
    def from_reader(cls, reader):
        obj = cls()
        obj.with_wallet = bool(reader.read_int() & 1)
        return obj


class InlineWidgetQuery(TLObject):
    CONSTRUCTOR_ID = 0xA5F07E08

    @classmethod
    def from_reader(cls, reader):
        obj = cls()
        flags = reader.read_int()
        obj.query_id = reader.read_long()
        obj.query_type = reader.tgread_object()
        obj.user_id = reader.read_long()
        if cls is InlineWidgetQuery:
            obj.inline_id = reader.tgread_object()
            obj.chat_instance, obj.chat_type = reader.read_long(), reader.tgread_string()
        obj.data = reader.tgread_bytes()
        obj.widget_id = reader.read_long() if cls is CopyWidgetQuery or flags & 1 else None
        obj.wallet_card = reader.tgread_object() if flags & 2 else None
        return obj


class CopyWidgetQuery(InlineWidgetQuery):
    CONSTRUCTOR_ID = 0xFA89BEF7


class WidgetRequest(TLRequest):
    def __init__(self, constructor, body):
        self.CONSTRUCTOR_ID = constructor
        self.body = body

    def _bytes(self):
        return struct.pack("<I", self.CONSTRUCTOR_ID) + self.body

    def to_dict(self):
        return {"_": "WidgetRequest", "constructor": self.CONSTRUCTOR_ID}


def _register(*classes):
    for cls in classes:
        alltlobjects.tlobjects[cls.CONSTRUCTOR_ID] = cls


_register(
    Layer237User, InlineWidget, WidgetMedia, WidgetData, WidgetUnchanged,
    InlineWidgetQuery, CopyWidgetQuery, WidgetQueryData,
    FeedSourcesSettings,
    FeedPosition,
    UpdateReadFeed,
    FeedSettings,
    FeedMessages,
    FeedMessagesNotModified,
    InterestCategory,
    InterestCategories,
    InterestCategoriesNotModified,
    UpdateForYouSettings,
    TextWithEntities,
    MessageEntityBold,
    HiddenChannel,
    HiddenChannels,
    SponsoredMessagesEmpty,
    TranslatedText,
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


def _error_is(error, name):
    return name in error.message or type(error).__name__.lower() == name.replace("_", "").lower() + "error"


async def _connect_file(key):
    client = TelegramClient(_session_from_file(_required(key)), int(_required("TG_API_ID")),
                            _required("TG_API_HASH"), connection=ConnectionTcpAbridged, catch_up=False)
    await client.connect()
    if not await client.is_user_authorized():
        await client.disconnect()
        raise RuntimeError(f"{key} is not authorized")
    return client


async def _inline_result(client, bot, value, foreign_id=None):
    identity = await bot.get_me()
    assert identity.bot and identity.username
    peer = await client.get_input_entity("@" + identity.username)
    nonce = uuid.uuid4().hex
    received = asyncio.get_running_loop().create_future()

    async def on_query(update):
        if isinstance(update, types.UpdateBotInlineQuery) and update.query == nonce and not received.done():
            received.set_result(update.query_id)

    bot.add_event_handler(on_query, events.Raw)
    fetch = asyncio.ensure_future(client(functions.messages.GetInlineBotResultsRequest(
        bot=types.InputUser(peer.user_id, peer.access_hash), peer=types.InputPeerSelf(), query=nonce, offset=""
    )))
    try:
        query_id = await asyncio.wait_for(received, 8)

        async def submit(send_message):
            result = types.InputBotInlineResult(id=nonce, type="article", title="Widget", send_message=send_message)
            return await bot(functions.messages.SetInlineBotResultsRequest(
                query_id=query_id, results=[result], cache_time=0, private=True))

        if foreign_id is not None:
            try:
                await submit(InlineWidgetById(foreign_id))
            except RPCError as error:
                assert _error_is(error, "WIDGET_ID_INVALID"), type(error)
            else:
                raise AssertionError("foreign widget was accepted")
        assert await submit(value)
        answer = await asyncio.wait_for(fetch, 8)
        assert answer.query_id == query_id and len(answer.results) == 1
        preview = answer.results[0].send_message
        assert isinstance(preview, InlineWidget) and preview.invert_media
        if isinstance(value, InlineWidgetById):
            assert preview.widget_id == value.widget_id
        else:
            assert preview.widget_id is None
        assert zlib.decompress(preview.payload).decode() == InlineWidgetInput.HTML
        return answer.query_id, nonce, preview
    finally:
        bot.remove_event_handler(on_query, events.Raw)
        if not fetch.done():
            fetch.cancel()
        await asyncio.gather(fetch, return_exceptions=True)


def _sent_widget(updates):
    messages = [u.message for u in updates.updates if isinstance(u, types.UpdateNewMessage)]
    assert len(messages) == 1 and isinstance(messages[0].media, WidgetMedia)
    return messages[0]


async def _check_widgets(client, bot, other):
    assert (await bot.get_me()).id != (await other.get_me()).id
    peer = types.InputPeerSelf()
    foreign_query, foreign_result_id, foreign = await _inline_result(client, other, InlineWidgetInput())
    assert foreign.widget_id is None
    foreign_sent = _sent_widget(await client(functions.messages.SendInlineBotResultRequest(
        peer=peer, query_id=foreign_query, id=foreign_result_id)))
    foreign_widget_id = foreign_sent.media.widget_id
    assert foreign_widget_id

    for _ in range(100):
        _, _, preview = await _inline_result(client, bot, InlineWidgetInput())
        assert preview.widget_id is None, "inline previews must not allocate shared widget documents"

    widget_id = None
    for chat_data in ("private", "reused"):
        value = InlineWidgetById(widget_id) if widget_id else InlineWidgetInput()
        query, result_id, preview = await _inline_result(
            client, bot, value, foreign_widget_id if not widget_id else None)
        sent = _sent_widget(await client(functions.messages.SendInlineBotResultRequest(
            peer=peer, query_id=query, id=result_id)))
        widget_id = widget_id or sent.media.widget_id
        assert sent.invert_media and sent.media.widget_id == widget_id != foreign_widget_id
        assert sent.media.can_query and not sent.media.background_query and not sent.media.is_copy
        assert sent.media.chat_data == chat_data and sent.media.public_data == "initial"
        assert sent.media.public_data_hash == preview.public_data_hash and sent.media.payload == preview.payload

    copy = _sent_widget(await client(functions.messages.ForwardMessagesRequest(
        from_peer=peer, to_peer=peer, id=[sent.id], drop_author=True)))
    assert copy.media.is_copy and copy.media.widget_id == widget_id and copy.media.can_query
    assert not copy.media.background_query and copy.media.chat_data is None
    assert await bot(WidgetRequest(0xEAC343C0, _int(1) + _long(widget_id)
                                   + TLObject.serialize_bytes("changed") + _int(73)))
    get_data = bytes(peer) + _int(sent.id)
    data = await client(WidgetRequest(0x6FC53181, get_data + _long(0)))
    assert isinstance(data, WidgetData) and data.data == "changed" and data.period == 73
    unchanged = await client(WidgetRequest(0x6FC53181, get_data + _long(data.hash)))
    assert isinstance(unchanged, WidgetUnchanged) and unchanged.period == 73

    queries = asyncio.Queue()

    async def on_widget(update):
        if isinstance(update, InlineWidgetQuery) and update.widget_id == widget_id:
            queries.put_nowait(update)

    bot.add_event_handler(on_widget, events.Raw)
    try:
        for message, expected in ((sent, InlineWidgetQuery), (copy, CopyWidgetQuery)):
            body = bytes(peer) + _int(message.id) + struct.pack("<II", 0x16D8CF0B, 0)
            request = WidgetRequest(0x5C550579, body + TLObject.serialize_bytes(b"timeout"))
            try:
                await asyncio.wait_for(client(request), 25)
            except RPCError as error:
                assert _error_is(error, "BOT_RESPONSE_TIMEOUT"), type(error)
            else:
                raise AssertionError("unanswered widget query did not time out")
            update = await asyncio.wait_for(queries.get(), 2)
            assert type(update) is expected and update.data == b"timeout"
            assert update.user_id == (await client.get_me()).id
            if expected is InlineWidgetQuery:
                assert update.chat_instance and update.chat_type and update.inline_id
    finally:
        bot.remove_event_handler(on_widget, events.Raw)


async def run_one(session, label: str, same_account_watcher=None):
    api_id = int(_required("TG_API_ID"))
    api_hash = _required("TG_API_HASH")
    client = TelegramClient(
        session, api_id, api_hash, connection=ConnectionTcpAbridged, catch_up=False
    )
    await client.connect()
    if not await client.is_user_authorized():
        raise RuntimeError(f"{label}: session is not authorized")
    if same_account_watcher is not None and (await same_account_watcher.get_me()).id != (await client.get_me()).id:
        raise RuntimeError("TG_SESSION_SAME_ACCOUNT_FILE must belong to the reader account")

    initial_settings = await client(GetSettingsRequest())
    assert isinstance(initial_settings, FeedSettings), type(initial_settings)
    assert not initial_settings.exclude_archive
    assert not initial_settings.open_added
    assert not initial_settings.expanded_view

    selected = await client(SetSelectedTabRequest(True))
    assert isinstance(selected, FeedSettings) and selected.open_added
    assert (await client(GetSettingsRequest())).open_added
    selected = await client(SetSelectedTabRequest(False))
    assert isinstance(selected, FeedSettings) and not selected.open_added
    expanded = await client(SetExpandedViewRequest(True))
    assert isinstance(expanded, FeedSettings) and expanded.expanded_view
    expanded = await client(SetExpandedViewRequest(False))
    assert isinstance(expanded, FeedSettings) and not expanded.expanded_view

    update_future = None
    update_handler = None
    if same_account_watcher is not None:
        update_future = asyncio.get_running_loop().create_future()

        async def on_update(update):
            if isinstance(update, UpdateForYouSettings) and not update_future.done():
                update_future.set_result(update.settings)

        update_handler = on_update
        same_account_watcher.add_event_handler(update_handler, events.Raw)

    fyou_settings = await client(SetForYouSettingsRequest("en", ["ru"]))
    assert isinstance(fyou_settings, FeedSettings)
    assert fyou_settings.for_you_translate_to_lang == "en"
    assert fyou_settings.for_you_do_not_translate_langs == ["ru"]
    persisted_settings = await client(GetSettingsRequest())
    assert persisted_settings.for_you_translate_to_lang == "en"
    assert persisted_settings.for_you_do_not_translate_langs == ["ru"]
    partial_settings = await client(SetForYouSettingsRequest(None, ["fr"]))
    assert partial_settings.for_you_translate_to_lang is None
    assert partial_settings.for_you_do_not_translate_langs == ["fr"]
    restored = await client(SetForYouSettingsRequest("EN", None))
    assert restored.for_you_translate_to_lang == "en" and restored.for_you_do_not_translate_langs == ["fr"]
    if update_future is not None:
        pushed = await asyncio.wait_for(update_future, timeout=8)
        assert pushed.for_you_translate_to_lang == "en"
        assert pushed.for_you_do_not_translate_langs == ["ru"]
        same_account_watcher.remove_event_handler(update_handler, events.Raw)

    try:
        await client(SetForYouSettingsRequest("x!", None))
    except RPCError as error:
        assert error.code == 400 and _error_is(error, "LANGUAGE_INVALID"), (error.code, error.message)
    else:
        raise AssertionError("invalid feed language must return LANGUAGE_INVALID")

    categories = await client(GetInterestCategoriesRequest(0))
    assert isinstance(categories, InterestCategories), type(categories)
    assert len(categories.categories) > 0, "interest catalogue must not be empty"
    if categories.selected:
        await client(SetInterestCategoriesRequest([]))
        categories = await client(GetInterestCategoriesRequest(0))
    assert len(categories.selected) == 0, "unable to clear test account interests"
    no_interest_feed = await client(GetForYouRequest(limit=10, refresh=True))
    assert isinstance(no_interest_feed, ForYouFeed), type(no_interest_feed)
    assert no_interest_feed.items and isinstance(no_interest_feed.items[0], FeedItemInterestCategories)

    selected_result = await client(SetInterestCategoriesRequest([categories.categories[0].id]))
    assert selected_result is True, type(selected_result)
    categories_after = await client(GetInterestCategoriesRequest(0))
    assert categories_after.selected == [categories.categories[0].id]
    category_hash = _vector_hash(
        [category.id for category in categories_after.categories]
        + [0]
        + categories_after.selected
    )
    unchanged_categories = await client(GetInterestCategoriesRequest(category_hash))
    assert isinstance(unchanged_categories, InterestCategoriesNotModified), type(unchanged_categories)

    feed_request = GetFeedRequest(limit=5)
    feed = await client(feed_request)
    assert isinstance(feed, FeedMessages), type(feed)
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
        page_hash = _feed_page_hash(feed, feed_request)
        unchanged_feed = await client(GetFeedRequest(limit=5, hash=page_hash))
        assert isinstance(unchanged_feed, FeedMessagesNotModified), type(unchanged_feed)

        if len(feed.messages) >= 3:
            offset_item = feed.messages[2]
            for add_offset in (-1, -2, -5, -(1 << 31)):
                shifted_page = await asyncio.wait_for(client(GetFeedRequest(
                    limit=2,
                    offset_position=FeedPosition(offset_item.date, offset_item.peer_id, offset_item.id),
                    add_offset=add_offset,
                )), timeout=15)
                assert isinstance(shifted_page, FeedMessages), type(shifted_page)
                assert len(shifted_page.messages) <= 2
                if add_offset == -2:
                    expected_keys = [
                        (_peer_id(message.peer_id), message.id)
                        for message in feed.messages[1:3]
                    ]
                    actual_keys = [
                        (_peer_id(message.peer_id), message.id)
                        for message in shifted_page.messages
                    ]
                    assert actual_keys == expected_keys, "negative add_offset must start at the requested relative position"

        page_keys = {
            (_peer_id(message.peer_id), message.id)
            for message in feed.messages
        }
        cursor = feed.min_position
        page_count = 1
        while cursor is not None and page_count < 8:
            next_page = await client(GetFeedRequest(limit=5, offset_position=cursor))
            if not isinstance(next_page, FeedMessages) or not next_page.messages:
                break
            next_keys = {(_peer_id(message.peer_id), message.id) for message in next_page.messages}
            assert page_keys.isdisjoint(next_keys), "feed pagination repeated a post"
            page_keys.update(next_keys)
            cursor = next_page.min_position
            page_count += 1
        assert page_count > 1, "feed pagination fixture needs more than one page"

        read_old = await client(ReadFeedRequest(0, feed.min_position))
        assert isinstance(read_old, Updates), type(read_old)
        read_update = next(update for update in read_old.updates if isinstance(update, UpdateReadFeed))
        assert read_update.unread_count is not None and read_update.unread_muted_count is not None
        assert read_update.unread_count >= 0 and read_update.unread_muted_count >= 0
        read_new = await client(ReadFeedRequest(0, feed.max_position))
        assert isinstance(read_new, Updates), type(read_new)
        newer_update = next(update for update in read_new.updates if isinstance(update, UpdateReadFeed))
        assert newer_update.unread_count <= read_update.unread_count
        stale_read = await client(ReadFeedRequest(0, feed.min_position))
        stale_update = next(update for update in stale_read.updates if isinstance(update, UpdateReadFeed))
        assert stale_update.max_position.date == newer_update.max_position.date
        assert _peer_id(stale_update.max_position.peer) == _peer_id(newer_update.max_position.peer)
        assert stale_update.max_position.id == newer_update.max_position.id
        offset_read_feed = await client(GetFeedRequest(limit=5, offset_to_max_read=True))
        assert isinstance(offset_read_feed, (FeedMessages, FeedMessagesNotModified))

    for for_you_slot in (False, True):
        sponsored = await client(GetSponsoredMessagesRequest(for_you_slot))
        assert isinstance(sponsored, SponsoredMessagesEmpty), type(sponsored)

    for_you = await client(GetForYouRequest(limit=10, refresh=True))
    assert isinstance(for_you, ForYouFeed), type(for_you)
    assert len(for_you.items) <= 10
    assert all(not isinstance(item, FeedItemInterestCategories) for item in for_you.items)
    assert for_you.recommendation_id is not None and for_you.recommendation_id > 0
    reused = await client(GetForYouRequest(limit=10, refresh=False))
    assert reused.recommendation_id == for_you.recommendation_id
    refreshed = await client(GetForYouRequest(limit=10, refresh=True))
    assert refreshed.recommendation_id != for_you.recommendation_id

    message_items = _for_you_messages(refreshed)
    channel_by_id = {
        chat.id: chat for chat in getattr(feed, "chats", [])
        if getattr(chat, "access_hash", None) is not None
    }
    hidden_candidates = []
    if isinstance(feed, FeedMessages):
        for message in feed.messages:
            channel_id = _peer_id(message.peer_id)
            chat = channel_by_id.get(channel_id)
            if chat is not None and all(item[0] != channel_id for item in hidden_candidates):
                hidden_candidates.append((channel_id, chat))
    assert len(hidden_candidates) >= 2, "hidden-channel pagination fixture needs two feed channels"
    prior_hidden = await client(GetHiddenChannelsRequest(limit=100))
    prior_hidden_ids = {item.peer.channel_id for item in prior_hidden.items}
    to_hide = [(channel_id, chat) for channel_id, chat in hidden_candidates if channel_id not in prior_hidden_ids][:2]
    assert len(to_hide) == 2, "test account needs two visible channels to hide"
    try:
        for channel_id, chat in to_hide:
            result = await client(SetChannelHiddenRequest(channel_id, chat.access_hash, True))
            assert result is True

        hidden_page = await client(GetHiddenChannelsRequest(limit=1))
        assert hidden_page.count >= 2
        assert hidden_page.items and all(item.hidden_at > 0 for item in hidden_page.items)
        seen_hidden = []
        offset = ""
        for _ in range(100):
            page = await client(GetHiddenChannelsRequest(offset=offset, limit=1))
            seen_hidden.extend(item.peer.channel_id for item in page.items)
            if not page.next_offset:
                break
            offset = page.next_offset
        assert len(seen_hidden) == len(set(seen_hidden)), "hidden-channel cursor repeated an item"
        assert len(seen_hidden) == hidden_page.count, "hidden-channel cursor lost an item"

        search_chat = to_hide[0][1]
        search_query = getattr(search_chat, "username", None) or search_chat.title
        searched = await client(GetHiddenChannelsRequest(query=search_query, limit=1))
        assert to_hide[0][0] in {item.peer.channel_id for item in searched.items}

        hidden_feed = await client(GetFeedRequest(limit=100))
        assert isinstance(hidden_feed, FeedMessages)
        assert not any(_peer_id(message.peer_id) in {id for id, _ in to_hide} for message in hidden_feed.messages)
        hidden_for_you = await client(GetForYouRequest(limit=10, refresh=True))
        assert not any(_peer_id(message.peer_id) in {id for id, _ in to_hide}
                       for message in _for_you_messages(hidden_for_you))
    finally:
        for channel_id, chat in to_hide:
            await client(SetChannelHiddenRequest(channel_id, chat.access_hash, False))

    restored_feed = await client(GetFeedRequest(limit=100))
    restored_ids = {_peer_id(message.peer_id) for message in restored_feed.messages}
    assert all(channel_id in restored_ids for channel_id, _ in to_hide)

    if message_items:
        selected_message = message_items[0]
        selected_channel_id = _peer_id(selected_message.peer_id)
        selected_chat = channel_by_id.get(selected_channel_id)
        if selected_chat is None:
            selected_chat = next((chat for chat in refreshed.chats if chat.id == selected_channel_id), None)
        assert selected_chat is not None and selected_chat.access_hash is not None
        report = await client(ReportFeedEventsRequest([
            InputFeedEvent(selected_channel_id, selected_chat.access_hash, selected_message.id,
                           "open_post", refreshed.recommendation_id, "opened", 1, "channel")
        ]))
        assert report is True
        unknown_report = await client(ReportFeedEventsRequest([
            InputFeedEvent(selected_channel_id, selected_chat.access_hash, selected_message.id,
                           "open_post", 9223372036854770000, "opened", 1, "channel")
        ]))
        assert unknown_report is True

    if isinstance(restored_feed, FeedMessages) and restored_feed.messages:
        source_message = next((message for message in restored_feed.messages if message.message),
                              restored_feed.messages[0])
        source_channel_id = _peer_id(source_message.peer_id)
        all_chat_by_id = {
            chat.id: chat for chat in restored_feed.chats
            if getattr(chat, "access_hash", None) is not None
        }
        source_chat = all_chat_by_id.get(source_channel_id)
        assert source_chat is not None and source_chat.access_hash is not None
        media_message = next((message for message in restored_feed.messages if not message.message), None)
        assert media_message is not None, "translation fixture needs a media-only feed post"
        media_channel_id = _peer_id(media_message.peer_id)
        media_chat = all_chat_by_id.get(media_channel_id)
        assert media_chat is not None and media_chat.access_hash is not None

        try:
            await client(TranslatePostsRequest([InputFeedPostText("Hello")], "x!"))
        except RPCError as error:
            assert error.code == 400 and _error_is(error, "TO_LANG_INVALID"), (error.code, error.message)
        else:
            raise AssertionError("invalid translation language must return TO_LANG_INVALID")

        translated = await client(TranslatePostsRequest([
            InputFeedPostText("Hello world", [MessageEntityBold(6, 5)]),
            InputFeedPost(source_channel_id, source_chat.access_hash, source_message.id),
            InputFeedPost(media_channel_id, media_chat.access_hash, media_message.id),
        ], "ru"))
        assert isinstance(translated, TranslatedText), type(translated)
        assert len(translated.result) == 3
        assert translated.result[0].text
        assert translated.result[2].text == ""
        for result in translated.result:
            for entity in result.entities:
                assert entity.offset >= 0 and entity.length > 0
                assert entity.offset + entity.length <= len(result.text.encode("utf-16-le")) // 2
        me = await client.get_me()
        if getattr(me, "premium", False):
            assert len(translated.result[0].entities) == 1

    message_ids = [item.id for item in message_items]
    print(
        f"{label}: categories={len(categories.categories)} feed={len(getattr(feed, 'messages', []))} "
        f"for_you={len(refreshed.items)} messages={message_ids} chats={len(refreshed.chats)}"
    )
    await client(SetInterestCategoriesRequest([]))
    if label == "reader":
        bot = await _connect_file("TG_SESSION_BOT_FILE")
        try:
            other = await _connect_file("TG_SESSION_OTHER_BOT_FILE")
            try:
                await _check_widgets(client, bot, other)
            finally:
                await other.disconnect()
        finally:
            await bot.disconnect()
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
    watcher = None
    watcher_file = os.environ.get("TG_SESSION_SAME_ACCOUNT_FILE")
    if watcher_file:
        watcher = TelegramClient(
            _session_from_file(watcher_file), int(_required("TG_API_ID")), _required("TG_API_HASH"),
            connection=ConnectionTcpAbridged, catch_up=False,
        )
        await watcher.connect()
        if not await watcher.is_user_authorized():
            raise RuntimeError("same-account watcher session is not authorized")
    try:
        await run_one(session, "reader", watcher)
    finally:
        if watcher is not None:
            await watcher.disconnect()
    if watcher is None:
        print("same-session update push: skipped (set TG_SESSION_SAME_ACCOUNT_FILE)")
    author_file = os.environ.get("TG_SESSION_AUTHOR_FILE")
    if author_file:
        await run_one(_session_from_file(author_file), "author")


if __name__ == "__main__":
    asyncio.run(main())
