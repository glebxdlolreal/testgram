#!/usr/bin/env python3
"""Binary patches for the closed vendor MyTelegram.SessionServer (NativeAOT x86-64).

1. RpcErrors.UserOnlyHandlers (RpcErrors..cctor):
   - payments.botCancelStarsSubscription#6dfa0622 -> unused #6dfa0623:
     That method is bot-only (tdlib: editUserStarSubscription is CHECK_IS_BOT()), but
     errors.json lists it as user_only, causing session-server to answer bots USER_REQUIRED
     before dispatch. Removing it lets the messenger handler enforce bot-only access.
   - messages.toggleNoForwards#b2081a35 -> unused #b2081a36:
     Removing it from session-server's pre-dispatch USER_REQUIRED check lets bot callers reach
     messenger's BotMethodPolicy / ToggleNoForwardsHandler, which answers 400 BOT_METHOD_INVALID
     per https://corefork.telegram.org/method/messages.toggleNoForwards.

2. Legacy messages.toggleNoForwards#b11eafa2 (Layers 135-222 -> Layer 223+ #b2081a35):
   The vendor session-server only knows the Layer 223+ constructor #b2081a35
   (flags:# peer:InputPeer enabled:Bool request_msg_id:flags.0?int), so older clients sending
   #b11eafa2 (peer:InputPeer enabled:Bool) fail with 400 "Not supported request" (top-level)
   or NotSupportedException (inside msg_container / wrappers).
   Four in-place leaf patches (zero moved/added call instructions; exact NativeAOT GC/EH tables
   preserved) normalize #b11eafa2 into RequestToggleNoForwards { Flags = 0, Peer, Enabled,
   RequestMsgId = null }:
   - EncryptedMessageProcessor.ProcessUnknownMessageAsync: map #b11eafa2 -> #b2081a35 in %edx
     so top-level requests pass the ObjectIdConsts.AllHandlers check.
   - ObjectSerializer<Canon>.Deserialize (lookup): drop the duplicated static-init check and
     look up #b2081a35 when constructorId == #b11eafa2 (keeping %r13d == #b11eafa2).
   - ObjectSerializer<Canon>.Deserialize (post-alloc): reuse the identical CheckCastAny epilogue
     at 0x14b101e to make room in-method for setting RequestToggleNoForwards.Flags = 1 as a
     sentinel before calling IObject.Deserialize when %r13d == #b11eafa2.
   - RequestToggleNoForwards.Deserialize: when Flags != 0 on entry (sentinel), reset Flags = 0
     and skip reading the flags int32 from the wire, proceeding straight to Peer and Enabled.

Every patch site is pinned to one vendor build by SHA-256 and exact original bytes: any other
binary is refused rather than guessed at.
"""
import hashlib
import sys

VENDOR_SHA256 = "115ba8f7bf46a1eff6fd5f847d36be2370e531412b72779c77647562796a17ae"

PATCHES = [
    (
        "RpcErrors..cctor: remove payments.botCancelStarsSubscription#6dfa0622 from UserOnlyHandlers",
        0x52E174,
        # mov esi, 0x6dfa0622; lea rdx, [rip+...] -> mov esi, 0x6dfa0623; ...
        bytes.fromhex("be2206fa6d488d15"),
        bytes.fromhex("be2306fa6d488d15"),
    ),
    (
        "RpcErrors..cctor: remove messages.toggleNoForwards#b2081a35 from UserOnlyHandlers",
        0x5315FE,
        # mov esi, 0xb2081a35; lea rdx, [rip+...] -> mov esi, 0xb2081a36; ...
        bytes.fromhex("be351a08b2488d15"),
        bytes.fromhex("be361a08b2488d15"),
    ),
    (
        "EncryptedMessageProcessor.ProcessUnknownMessageAsync: accept #b11eafa2 as #b2081a35",
        0xA39BCA,
        # Original zero-init + state-machine store (58B before call AsyncMethodBuilderCore.Start @ 0xa39c04)
        bytes.fromhex(
            "450f57c0"
            "440f2945c0"
            "440f2945d0"
            "440f2945e0"
            "440f2945f0"
            "48897dc0"
            "488975c8"
            "8955e4"
            "48894dd0"
            "4c8945d8"
            "44894de8"
            "c745e0ffffffff"
            "488d7dc0"
        ),
        # Compact zero-init (skip slots overwritten right below) + if (edx == 0xb11eafa2) edx = 0xb2081a35
        bytes.fromhex(
            "0f57c0"
            "0f2945e0"
            "0f2945f0"
            "48897dc0"
            "488975c8"
            "81faa2af1eb1"
            "7505"
            "ba351a08b2"
            "8955e4"
            "48894dd0"
            "4c8945d8"
            "44894de8"
            "c745e0ffffffff"
            "488d7dc0"
        ),
    ),
    (
        "ObjectSerializer<Canon>.Deserialize: map #b11eafa2 lookup to #b2081a35",
        0x14B0D06,
        # Original redundant cctor check + dict lookup setup (45B before call TryGetValue @ 0x14b0d33)
        bytes.fromhex(
            "488d0d9bd7cb02"
            "488379f800"
            "0f859c030000"
            "488b0d212b7f02"
            "48898d58ffffff"
            "488b7918"
            "488d55c8"
            "418bf5"
            "393f"
        ),
        # Load GCStatics, if (esi == 0xb11eafa2) esi = 0xb2081a35 (r13d stays 0xb11eafa2)
        bytes.fromhex(
            "488b0d332b7f02"
            "48898d58ffffff"
            "488b7918"
            "488d55c8"
            "418bf5"
            "81fea2af1eb1"
            "7505"
            "be351a08b2"
            "9090909090"
            "393f"
        ),
    ),
    (
        "ObjectSerializer<Canon>.Deserialize: jump to #b11eafa2 sentinel setter before Deserialize",
        0x14B1067,
        # mov r14, rax; mov rdi, r14; mov rsi, rbx (9B before lea r11 / call [r11] @ 0x14b1077)
        bytes.fromhex("4c8bf0498bfe488bf3"),
        # jmp 0x14b107c; nop x 7
        bytes.fromhex("eb1390909090909090"),
    ),
    (
        "ObjectSerializer<Canon>.Deserialize: share epilogue and set Flags=1 sentinel for #b11eafa2",
        0x14B107A,
        # Original CheckCastAny + epilogue (38B, byte-identical to 0x14b101e..0x14b1043)
        bytes.fromhex(
            "498bc6"
            "498bfc"
            "483938"
            "7408"
            "498bf6"
            "e8d33d8cff"
            "90"
            "4881c488000000"
            "5b415c415d415e415f5dc3"
        ),
        # 0x14b107a: jmp 0x14b101e
        # 0x14b107c: mov r14,rax; mov rdi,rax; mov rsi,rbx; if (r13d==0xb11eafa2) [rax+0x10]=1; jmp 0x14b1070
        bytes.fromhex(
            "eba2"
            "4c8bf0"
            "4889c7"
            "488bf3"
            "4181fda2af1eb1"
            "7507"
            "c7401001000000"
            "ebd9"
            "909090909090909090"
        ),
    ),
    (
        "RequestToggleNoForwards.Deserialize: skip wire Flags int32 when #b11eafa2 sentinel is set",
        0x6856B2,
        # Original BufferExtensions cctor check + GCStatics load (21B before Int32Serializer.Deserialize @ 0x6856d0)
        bytes.fromhex(
            "488d05f78dae03"
            "488378f800"
            "7577"
            "4c8b3589e16103"
        ),
        # Load BufferExtensions GCStatics; if ([rbx+0x10] != 0) { [rbx+0x10] = 0; jmp 0x6856d8; }
        bytes.fromhex(
            "4c8b3597e16103"
            "31c0"
            "394310"
            "7407"
            "894310"
            "eb13"
            "9090"
        ),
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
