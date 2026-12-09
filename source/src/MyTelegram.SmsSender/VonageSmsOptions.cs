namespace MyTelegram.SmsSender;

public class VonageSmsOptions
{
    public bool Enabled { get; set; }
    public string BrandName { get; set; } = string.Empty;
    public string ApiKey { get; set; } = string.Empty;
    public string ApiSecret { get; set; } = string.Empty;
    public string ApiBaseUrl { get; set; } = "https://rest.nexmo.com/sms/json";
    public int TimeoutSeconds { get; set; } = 15;
}
