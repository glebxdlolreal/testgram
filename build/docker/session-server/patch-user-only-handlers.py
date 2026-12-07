#!/usr/bin/env python3
"""Binary patches for the closed vendor MyTelegram.SessionServer (NativeAOT x86-64).

1. RpcErrors.UserOnlyHandlers (RpcErrors..cctor):
   - payments.botCancelStarsSubscription#6dfa0622 -> unused #6dfa0623:
     That method is bot-only (tdlib: editUserStarSubscription is CHECK_IS_BOT()), but
     errors.json lists it as user_only, causing session-server to answer bots USER_REQUIRED
     before dispatch. Removing it lets the messenger handler enforce bot-only access.
   - messages.toggleNoForwards#b2081a35 -> unused #b2081a36 and all 24 user-only contacts.*
     constructors -> unused (cid ^ 1):
     Removing them from session-server's pre-dispatch USER_REQUIRED check lets bot callers reach
     messenger's BotMethodPolicy, which answers 400 BOT_METHOD_INVALID per Telegram's spec.

2. RequestInvokeWithTakeout#aca9fd2e forwarding (SessionDataDispatcher.DispatchSessionDataAsync):
   SessionDataDispatcher checks `data is IHasSubQuery` and only exempts
   RequestInvokeWithBusinessConnection#dd289f8e from local HandlerHelper.TryGetHandler, causing
   invokeWithTakeout#aca9fd2e to throw NotImplementedException (500 API NotImplemented) before it
   can reach messenger-query-server's InvokeWithTakeoutHandler. Two leaf patches (zero moved/added
   call instructions; reusing the constructorId already returned in %eax at 0xa4297a instead of
   calling get_ConstructorId a second time at 0xa42995) exempt both #dd289f8e and #aca9fd2e so
   invokeWithTakeout forwards to messenger-query-server cleanly.

3. Legacy messages.toggleNoForwards#b11eafa2 (Layers 135-222 -> Layer 223+ #b2081a35):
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
    # Remove all 24 user-only contacts.* methods from UserOnlyHandlers so bots reach BotMethodPolicy (BOT_METHOD_INVALID).
    ("RpcErrors..cctor: remove contacts.acceptContact#f831a20f", 0x52DFCB, bytes.fromhex("be0fa231f8488d15"), bytes.fromhex("be0ea231f8488d15")),
    ("RpcErrors..cctor: remove contacts.addContact#d9ba2e54", 0x52E07A, bytes.fromhex("be542ebad9488d15"), bytes.fromhex("be552ebad9488d15")),
    ("RpcErrors..cctor: remove contacts.block#2e2e8734", 0x52E142, bytes.fromhex("be34872e2e488d15"), bytes.fromhex("be35872e2e488d15")),
    ("RpcErrors..cctor: remove contacts.blockFromReplies#29a8962c", 0x52E15B, bytes.fromhex("be2c96a829488d15"), bytes.fromhex("be2d96a829488d15")),
    ("RpcErrors..cctor: remove contacts.deleteByPhones#1013fd9e", 0x52E6A1, bytes.fromhex("be9efd1310488d15"), bytes.fromhex("be9ffd1310488d15")),
    ("RpcErrors..cctor: remove contacts.deleteContacts#096a0e00", 0x52E705, bytes.fromhex("be000e6a09488d15"), bytes.fromhex("be010e6a09488d15")),
    ("RpcErrors..cctor: remove contacts.editCloseFriends#ba6705f0", 0x52E9C1, bytes.fromhex("bef00567ba488d15"), bytes.fromhex("bef10567ba488d15")),
    ("RpcErrors..cctor: remove contacts.exportContactToken#f8654027", 0x52EAED, bytes.fromhex("be274065f8488d15"), bytes.fromhex("be264065f8488d15")),
    ("RpcErrors..cctor: remove contacts.getBirthdays#daeda864", 0x52EE58, bytes.fromhex("be64a8edda488d15"), bytes.fromhex("be65a8edda488d15")),
    ("RpcErrors..cctor: remove contacts.getBlocked#9a868f80", 0x52EE71, bytes.fromhex("be808f869a488d15"), bytes.fromhex("be818f869a488d15")),
    ("RpcErrors..cctor: remove contacts.getContactIDs#7adc669d", 0x52F097, bytes.fromhex("be9d66dc7a488d15"), bytes.fromhex("be9c66dc7a488d15")),
    ("RpcErrors..cctor: remove contacts.getContacts#5dd69e12", 0x52F0B0, bytes.fromhex("be129ed65d488d15"), bytes.fromhex("be139ed65d488d15")),
    ("RpcErrors..cctor: remove contacts.getLocated#d348bc44", 0x52F641, bytes.fromhex("be44bc48d3488d15"), bytes.fromhex("be45bc48d3488d15")),
    ("RpcErrors..cctor: remove contacts.getSaved#82f1e39f", 0x52FBD2, bytes.fromhex("be9fe3f182488d15"), bytes.fromhex("be9ee3f182488d15")),
    ("RpcErrors..cctor: remove contacts.getSponsoredPeers#b6c8c393", 0x52FDDF, bytes.fromhex("be93c3c8b6488d15"), bytes.fromhex("be92c3c8b6488d15")),
    ("RpcErrors..cctor: remove contacts.getStatuses#c4a353ee", 0x52FFA1, bytes.fromhex("beee53a3c4488d15"), bytes.fromhex("beef53a3c4488d15")),
    ("RpcErrors..cctor: remove contacts.importContacts#2c800be5", 0x53033E, bytes.fromhex("bee50b802c488d15"), bytes.fromhex("bee40b802c488d15")),
    ("RpcErrors..cctor: remove contacts.importContactToken#13005788", 0x530357, bytes.fromhex("be88570013488d15"), bytes.fromhex("be89570013488d15")),
    ("RpcErrors..cctor: remove contacts.resetSaved#879537f1", 0x530C08, bytes.fromhex("bef1379587488d15"), bytes.fromhex("bef0379587488d15")),
    ("RpcErrors..cctor: remove contacts.resolvePhone#8af94344", 0x530C9E, bytes.fromhex("be4443f98a488d15"), bytes.fromhex("be4543f98a488d15")),
    ("RpcErrors..cctor: remove contacts.search#11f812d8", 0x530E79, bytes.fromhex("bed812f811488d15"), bytes.fromhex("bed912f811488d15")),
    ("RpcErrors..cctor: remove contacts.setBlocked#94c65c76", 0x5311E4, bytes.fromhex("be765cc694488d15"), bytes.fromhex("be775cc694488d15")),
    ("RpcErrors..cctor: remove contacts.unblock#b550d328", 0x53186F, bytes.fromhex("be28d350b5488d15"), bytes.fromhex("be29d350b5488d15")),
    ("RpcErrors..cctor: remove contacts.updateContactNote#139f63fb", 0x5319B4, bytes.fromhex("befb639f13488d15"), bytes.fromhex("befa639f13488d15")),
    (
        "SessionDataDispatcher.DispatchSessionDataAsync: jump IHasSubQuery check to shared #dd289f8e/#aca9fd2e bypass",
        0xA42962,
        # cmp eax, 0xdd289f8e; jne 0xa4299f
        bytes.fromhex("3d8e9f28dd7536"),
        # jmp 0xa4298d; nop x 5
        bytes.fromhex("eb299090909090"),
    ),
    (
        "SessionDataDispatcher.DispatchSessionDataAsync: forward invokeWithTakeout#aca9fd2e alongside invokeWithBusinessConnection#dd289f8e",
        0xA4297D,
        # Original gzip check + redundant get_ConstructorId call + msg_container check (34B)
        bytes.fromhex(
            "3da1cf7230741b"
            "488bbd60ffffff488b3f4c8d1d0b3f770341ff13"
            "3ddcf8f1737530"
        ),
        # Reuse eax from 0xa4297a for gzip/msg_container; check #dd289f8e and #aca9fd2e for IHasSubQuery at 0xa4298d
        bytes.fromhex(
            "3da1cf7230741b"
            "3ddcf8f1737414"
            "eb42"
            "3d8e9f28dd743b"
            "3d2efda9ac7434"
            "eb02"
            "9090"
        ),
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
