using Microsoft.Extensions.Options;
using Twilio;
using Twilio.Rest.Api.V2010.Account;
using Twilio.Types;

namespace MyTelegram.SmsSender;

public class TwilioSmsSender : ISmsSender, ITransientDependency
{
    private readonly ILogger<TwilioSmsSender> _logger;
    private readonly IOptionsMonitor<TwilioSmsOptions> _options;
    private readonly SemaphoreSlim _semaphore = new(1);
    private bool _isTwilioClientInited;

    public TwilioSmsSender(IOptionsMonitor<TwilioSmsOptions> optionsSnapshot,
        ILogger<TwilioSmsSender> logger)
    {
        _options = optionsSnapshot;
        _logger = logger;
    }

    public bool Enabled => _options.CurrentValue.Enabled;

    public async Task SendAsync(SmsMessage smsMessage)
    {
        var cfg = _options.CurrentValue;
        if (!cfg.Enabled)
        {
            _logger.LogWarning("Twilio sms sender disabled, the code will not be sent. PhoneNumber: {To} Text: {Text}",
                smsMessage.PhoneNumber, smsMessage.Text);
            return;
        }

        await InitTwilioClientIfNeededAsync(cfg);
        if (!_isTwilioClientInited)
        {
            return;
        }

        var phoneNumber = smsMessage.PhoneNumber;
        if (!phoneNumber.StartsWith("+"))
        {
            phoneNumber = $"+{phoneNumber}";
        }

        var resource =
                string.IsNullOrWhiteSpace(cfg.MessagingServiceSId)
                    ? await MessageResource.CreateAsync(new PhoneNumber(phoneNumber),
                        from: new PhoneNumber(cfg.FromNumber),
                        body: smsMessage.Text)
                    : await MessageResource.CreateAsync(new PhoneNumber(phoneNumber),
                        messagingServiceSid: cfg.MessagingServiceSId,
                        body: smsMessage.Text);

        _logger.LogDebug("Send SMS result: {@Resource}", resource);
        _logger.LogInformation(
            "Send SMS completed, To={To}, Status={Status} DateSent={DateSent} ErrorCode={ErrorCode} ErrorMessage={ErrorMessage} ",
            resource.To,
            resource.Status,
            resource.DateSent,
            resource.ErrorCode,
            resource.ErrorMessage);
    }

    internal static void ValidateOptions(TwilioSmsOptions cfg)
    {
        if (string.IsNullOrWhiteSpace(cfg.AccountSId))
        {
            throw new ArgumentException("AccountSId can not be null", nameof(cfg.AccountSId));
        }

        if (string.IsNullOrWhiteSpace(cfg.AuthToken))
        {
            throw new ArgumentException("AuthToken can not be null", nameof(cfg.AuthToken));
        }

        if (string.IsNullOrWhiteSpace(cfg.FromNumber) && string.IsNullOrWhiteSpace(cfg.MessagingServiceSId))
        {
            throw new ArgumentException(
                "Either FromNumber or MessagingServiceSId must be configured for Twilio SMS.",
                nameof(cfg.FromNumber));
        }
    }

    private async Task InitTwilioClientIfNeededAsync(TwilioSmsOptions cfg)
    {
        if (!cfg.Enabled || _isTwilioClientInited)
        {
            return;
        }

        await _semaphore.WaitAsync();
        try
        {
            if (_isTwilioClientInited)
            {
                return;
            }

            ValidateOptions(cfg);
            TwilioClient.Init(cfg.AccountSId, cfg.AuthToken);
            _isTwilioClientInited = true;
        }
        finally
        {
            _semaphore.Release();
        }
    }
}
