#!/usr/bin/env python3
"""Binary patches for the closed vendor MyTelegram.SessionServer 1.49.237.1209 (NativeAOT x86-64).

In 1.49.237.1209, upstream already fixed:
- RpcErrors.UserOnlyHandlers now returns 400 BOT_METHOD_INVALID (instead of USER_REQUIRED),
  so the old contacts.* and messages.toggleNoForwards bypasses are no longer needed.
- invokeWithTakeout#aca9fd2e is natively supported via TakeoutCacheItem / TakeoutId.
- Legacy messages.toggleNoForwards#b11eafa2 is transcoded to #b2081a35 by GatewayServer
  LayerTranscoding before reaching session-server.

Remaining false positives in RpcErrors.UserOnlyHandlers (RpcErrors..cctor):
- payments.botCancelStarsSubscription#6dfa0622 -> unused #6dfa0623:
  Bot-only method (TDLib: editUserStarSubscription has CHECK_IS_BOT(); Bot API:
  editUserStarSubscription), mistakenly listed as user_only in corefork errors.json.
- payments.getUniqueStarGift#a1974d72 -> unused #a1974d73:
  Allowed for bots (Bot API: getUniqueGift -> TDLib: getUpgradedGift ->
  payments.getUniqueStarGift), mistakenly listed as user_only in corefork errors.json.

Every patch site is pinned to one vendor build by SHA-256 and exact original bytes: any other
binary is refused rather than guessed at.
"""
import hashlib
import sys

VENDOR_SHA256 = "d91640a827a25a284e679ca0ed3201c924221c81b363a4d1b914e8f0322422d0"

PATCHES = [
    (
        "RpcErrors..cctor: remove payments.botCancelStarsSubscription#6dfa0622 from UserOnlyHandlers",
        0x5C080D,
        # mov esi, 0x6dfa0622; lea rdx, [rip+...] -> mov esi, 0x6dfa0623; ...
        bytes.fromhex("be2206fa6d488d15"),
        bytes.fromhex("be2306fa6d488d15"),
    ),
    (
        "RpcErrors..cctor: remove payments.getUniqueStarGift#a1974d72 from UserOnlyHandlers",
        0x5C2A09,
        # mov esi, 0xa1974d72; lea rdx, [rip+...] -> mov esi, 0xa1974d73; ...
        bytes.fromhex("be724d97a1488d15"),
        bytes.fromhex("be734d97a1488d15"),
    ),
]

path = sys.argv[1]
data = bytearray(open(path, "rb").read())
digest = hashlib.sha256(data).hexdigest()
if digest != VENDOR_SHA256:
    sys.exit(f"unexpected session-server binary {digest}; re-derive the patch for this build")

for desc, offset, expected, replacement in PATCHES:
    if len(expected) != len(replacement):
        sys.exit(f"patch length mismatch for {desc}")
    actual = bytes(data[offset:offset + len(expected)])
    if actual != expected:
        sys.exit(f"patch site {hex(offset)} does not match ({desc})")

for desc, offset, expected, replacement in PATCHES:
    data[offset:offset + len(replacement)] = replacement
    print(f"applied {hex(offset)} ({len(replacement)}B): {desc}")

open(path, "wb").write(data)
print(f"patched {path}: {hashlib.sha256(data).hexdigest()}")
