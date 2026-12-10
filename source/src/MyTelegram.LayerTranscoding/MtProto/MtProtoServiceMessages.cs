namespace MyTelegram.LayerTranscoding.MtProto;

/// <summary>
/// MTProto transport/service message constructor IDs (mtproto.tl) that are invariant across all API layers
/// and must pass through untouched.
/// </summary>
public static class MtProtoServiceMessages
{
    public const uint MsgContainer = 0x73f1f8dc;
    public const uint GzipPacked = 0x3072cfa1;
    public const uint RpcResult = 0xf35c6d01;
    public const uint RpcError = 0x2144ca19;

    /// <summary>
    /// Zero-argument, read-only, anonymous+user+bot-allowed method used as a safe SessionServer carrier
    /// when GatewayServer needs to return a synthetic RPC error without desyncing SessionServer's seq_no.
    /// </summary>
    public static readonly byte[] HelpGetConfigCarrierBytes = [0x6b, 0x18, 0xf9, 0xc4]; // help.getConfig#c4f9186b

    private static readonly FrozenSet<uint> PassThroughIds = new HashSet<uint>
    {
        // Service messages & protocol control
        0x2144ca19, // rpc_error
        0x58e4a740, // rpc_drop_answer
        0x5e2ad36e, // rpc_answer_unknown
        0xcd78e586, // rpc_answer_dropped_running
        0xa43ad8b7, // rpc_answer_dropped
        0xb921bd04, // get_future_salts
        0x0949d9dc, // future_salt
        0xae500895, // future_salts
        0x7abe77ec, // ping
        0xf3427b8c, // ping_delay_disconnect
        0x347773c5, // pong
        0xe7512126, // destroy_session
        0xe22045fc, // destroy_session_ok
        0x62d350c9, // destroy_session_none
        0x9ec20908, // new_session_created
        0xa7eff811, // bad_msg_notification
        0xedab447b, // bad_server_salt
        0x62d6b459, // msgs_ack
        0x7d861a08, // msg_resend_req
        0x8610baeb, // msg_resend_ans_req
        0xda69fb52, // msgs_state_req
        0x04deb57d, // msgs_state_info
        0x8cc0d131, // msgs_all_info
        0x276d3ec6, // msg_detailed_info
        0x809db6df, // msg_new_detailed_info
        0xd1435160, // destroy_auth_key
        0xf660e1d4, // destroy_auth_key_ok
        0x0a9f2259, // destroy_auth_key_none
        0xea109b13, // destroy_auth_key_fail
        0x9299359f, // http_wait
        0xcdd42a05, // auth.bindTempAuthKey (invariant across all PFS layers; inner blob is MTProto 1.0 encrypted)
        0x3fedd339, // true
        0x997275b5, // boolTrue
        0xbc799737, // boolFalse
        // Layer-invariant binary media transfer constructors (verified unchanged across bundled layers):
        // skipping TL tree parsing, gzip-compression of already-compressed media, and AES-IGE re-encryption
        // eliminates ~50-90ms overhead per 512KB media chunk for non-canonical layer clients.
        0x096a18d5, // upload.file (Layers 2..237; all storage.file* subtypes also Layers 2..237)
        0x21e753bc, // upload.webFile (Layers 65..237)
        0xa99fca4f, // upload.cdnFile (Layers 66..237)
        0xeea8e46e, // upload.cdnFileReuploadNeeded (Layers 66..237)
        0xb304a621, // upload.saveFilePart (Layers 2..237; returns Bool)
        0xde7b673d, // upload.saveBigFilePart (Layers 9..237; returns Bool)
    }.ToFrozenSet();

    public static bool IsPassThrough(uint constructorId) => PassThroughIds.Contains(constructorId);
}
