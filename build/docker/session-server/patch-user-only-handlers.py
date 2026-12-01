#!/usr/bin/env python3
"""Lets bots reach payments.botCancelStarsSubscription through the closed session-server.

The session-server answers USER_REQUIRED for every constructor in the generated
RpcErrors.UserOnlyHandlers table before dispatching, and that table (copied from
core.telegram.org/api/errors.json "user_only") lists botCancelStarsSubscription#6dfa0622,
a method only bots can use (tdlib: editUserStarSubscription is CHECK_IS_BOT()). There is
no configuration switch for the table, so the key inserted for it in RpcErrors..cctor is
rewritten to an unused constructor id. The messenger handler enforces bot-only access.

The patch is pinned to one vendor build: any other binary is refused rather than guessed at.
"""
import hashlib
import sys

VENDOR_SHA256 = "115ba8f7bf46a1eff6fd5f847d36be2370e531412b72779c77647562796a17ae"
# mov esi, 0x6dfa0622 -> mov esi, 0x6dfa0623 inside MyTelegram.RpcErrors..cctor (UserOnlyHandlers)
OFFSET = 0x52E174
EXPECTED = bytes.fromhex("be2206fa6d488d15")
REPLACEMENT = bytes.fromhex("be2306fa6d488d15")

path = sys.argv[1]
data = bytearray(open(path, "rb").read())
digest = hashlib.sha256(data).hexdigest()
if digest != VENDOR_SHA256:
    sys.exit(f"unexpected session-server binary {digest}; re-derive the patch for this build")
if data[OFFSET:OFFSET + len(EXPECTED)] != EXPECTED:
    sys.exit("patch site does not match")
data[OFFSET:OFFSET + len(REPLACEMENT)] = REPLACEMENT
open(path, "wb").write(data)
print(f"patched {path}: {hashlib.sha256(data).hexdigest()}")
