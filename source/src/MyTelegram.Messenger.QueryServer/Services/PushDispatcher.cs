using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MyTelegram.Messenger;
using MyTelegram.ReadModel;

namespace MyTelegram.Messenger.QueryServer.Services;

/// <summary>
/// Routes a push payload to the correct provider sender based on
/// <see cref="IPushDeviceReadModel.TokenType"/>. Mirrors the token-type table in
/// <see href="https://corefork.telegram.org/api/push-updates"/>.
/// </summary>
public class PushDispatcher : IPushDispatcher, ITransientDependency
{
    private readonly IPushFcmSender _fcm;
    private readonly IPushApnsSender _apns;
    private readonly IPushWebPushSender _webPush;
    private readonly IPushHmsSender? _hms;
    private readonly IPushWnsSender? _wns;
    private readonly IPushInternalSender? _internalPush;
    private readonly IAppPushCredentialsProvider? _appCredentialsProvider;
    private readonly IOptions<MyTelegramMessengerServerOptions> _options;
    private readonly ILogger<PushDispatcher> _logger;

    public PushDispatcher(
        IPushFcmSender fcm,
        IPushApnsSender apns,
        IPushWebPushSender webPush,
        IOptions<MyTelegramMessengerServerOptions> options,
        ILogger<PushDispatcher> logger)
        : this(fcm, apns, webPush, hms: null, wns: null, internalPush: null, appCredentialsProvider: null, options, logger)
    {
    }

    [ActivatorUtilitiesConstructor]
    public PushDispatcher(
        IPushFcmSender fcm,
        IPushApnsSender apns,
        IPushWebPushSender webPush,
        IPushHmsSender? hms,
        IPushWnsSender? wns,
        IPushInternalSender? internalPush,
        IAppPushCredentialsProvider? appCredentialsProvider,
        IOptions<MyTelegramMessengerServerOptions> options,
        ILogger<PushDispatcher> logger)
    {
        _fcm = fcm;
        _apns = apns;
        _webPush = webPush;
        _hms = hms;
        _wns = wns;
        _internalPush = internalPush;
        _appCredentialsProvider = appCredentialsProvider;
        _options = options;
        _logger = logger;
    }

    public Task<PushSendOutcome> SendAsync(IPushDeviceReadModel device, string base64Payload)
        => SendAsync(device, base64Payload, isSilent: false);

    public async Task<PushSendOutcome> SendAsync(IPushDeviceReadModel device, string base64Payload, bool isSilent)
    {
        var cfg = _options.Value.Push;
        try
        {
            switch (device.TokenType)
            {
                case PushTokenType.Fcm:
                    if (cfg.Fcm.Enabled || await HasPerAppFcmAsync(device.PermAuthKeyId))
                    {
                        return await _fcm.SendAsync(device, base64Payload);
                    }
                    return LogUnsupported(device);

                case PushTokenType.Apns:
                case PushTokenType.ApnsVoip:
                    if (cfg.Apns.Enabled)
                    {
                        return await _apns.SendAsync(device, base64Payload, isSilent);
                    }
                    return LogUnsupported(device);

                case PushTokenType.WebPush:
                    if (cfg.WebPush.Enabled)
                    {
                        return await _webPush.SendAsync(device, base64Payload);
                    }
                    return LogUnsupported(device);

                case PushTokenType.Huawei:
                    if (_hms != null && cfg.Hms.Enabled)
                    {
                        return await _hms.SendAsync(device, base64Payload);
                    }
                    return LogUnsupported(device);

                case PushTokenType.Wns:
                    if (_wns != null && (cfg.Wns.Enabled || await HasPerAppWnsAsync(device.PermAuthKeyId)))
                    {
                        return await _wns.SendAsync(device, base64Payload);
                    }
                    return LogUnsupported(device);

                case PushTokenType.InternalPush:
                    if (_internalPush != null && cfg.Internal.Enabled)
                    {
                        return await _internalPush.SendAsync(device, base64Payload);
                    }
                    return LogUnsupported(device);

                default:
                    // Legacy/discontinued token types (MPNS, Ubuntu, BlackBerry, Tizen).
                    return LogUnsupported(device);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Push dispatcher error type={Type} token={Token}",
                device.TokenType, Mask(device.Token));
            return PushSendOutcome.TransientFailure;
        }
    }

    private async Task<bool> HasPerAppFcmAsync(long permAuthKeyId)
    {
        if (_appCredentialsProvider == null)
        {
            return false;
        }

        var creds = await _appCredentialsProvider.GetForDeviceAsync(permAuthKeyId);
        return !string.IsNullOrWhiteSpace(creds?.FcmServiceAccountJson);
    }

    private async Task<bool> HasPerAppWnsAsync(long permAuthKeyId)
    {
        if (_appCredentialsProvider == null)
        {
            return false;
        }

        var creds = await _appCredentialsProvider.GetForDeviceAsync(permAuthKeyId);
        return creds?.Wns != null;
    }

    private PushSendOutcome LogUnsupported(IPushDeviceReadModel device)
    {
        _logger.LogDebug("Push token type {Type} is not enabled or supported; skip push to permAuthKeyId={PermAuthKeyId}",
            device.TokenType, device.PermAuthKeyId);
        return PushSendOutcome.Delivered;
    }

    private static string Mask(string token) =>
        string.IsNullOrEmpty(token) ? "" : token[..Math.Min(8, token.Length)] + "***";
}
