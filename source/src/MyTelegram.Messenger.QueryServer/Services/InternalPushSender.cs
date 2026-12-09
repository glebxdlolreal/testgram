using System.Globalization;
using MyTelegram.ReadModel;
using MyTelegram.Schema;
using MyTelegram.Services.Services;

namespace MyTelegram.Messenger.QueryServer.Services;

/// <summary>
/// Sends notifications for Android's internal MTProto push-session registration (token_type = 7).
/// The device token carries the dedicated push-session <c>auth_key_id</c> (decimal or hex int64);
/// delivering <c>updatesTooLong</c> wakes the client's persistent push connection to sync updates.
/// </summary>
public class InternalPushSender(
    IObjectMessageSender objectMessageSender,
    ILogger<InternalPushSender> logger) : IPushInternalSender, ITransientDependency
{
    public async Task<PushSendOutcome> SendAsync(IPushDeviceReadModel device, string base64Payload)
    {
        if (!TryParsePushAuthKeyId(device.Token, out var pushAuthKeyId))
        {
            logger.LogWarning("Invalid internal push token (expected 64-bit auth_key_id) for permAuthKeyId={PermAuthKeyId}",
                device.PermAuthKeyId);
            return PushSendOutcome.TokenInvalidated;
        }

        try
        {
            await objectMessageSender.PushSessionMessageToAuthKeyIdAsync(pushAuthKeyId, new TUpdatesTooLong());
            return PushSendOutcome.Delivered;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Internal MTProto push failed for pushAuthKeyId={PushAuthKeyId}", pushAuthKeyId);
            return PushSendOutcome.TransientFailure;
        }
    }

    internal static bool TryParsePushAuthKeyId(string? token, out long authKeyId)
    {
        authKeyId = 0;
        if (string.IsNullOrWhiteSpace(token))
        {
            return false;
        }

        var trimmed = token.Trim();
        if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            if (ulong.TryParse(trimmed[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hexVal) && hexVal != 0)
            {
                authKeyId = unchecked((long)hexVal);
                return true;
            }

            return false;
        }

        if (long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var signed) && signed != 0)
        {
            authKeyId = signed;
            return true;
        }

        if (ulong.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out var unsigned) && unsigned != 0)
        {
            authKeyId = unchecked((long)unsigned);
            return true;
        }

        return false;
    }
}

public interface IPushInternalSender
{
    Task<PushSendOutcome> SendAsync(IPushDeviceReadModel device, string base64Payload);
}
