using System.Text;
using Microsoft.Extensions.Options;
using MyTelegram.Domain.Shared;

namespace MyTelegram.Messenger.Services.Impl;

public class MessageEncryptionHelper(IDataEncryptionHelper dataEncryptionHelper, IOptionsMonitor<MyTelegramMessengerServerOptions> options, IMessageConverterService messageConverterService) : IMessageEncryptionHelper, ISingletonDependency
{
    public bool IsEnabled => options.CurrentValue.EncryptionConfig is { Enabled: true, MessageKeys.Count: > 0 };

    public byte[] Encrypt(long ownerPeerId, string message)
    {
        var key = options.CurrentValue.EncryptionConfig.MessageKeys[0];
        return dataEncryptionHelper.Encrypt(key.Id, Encoding.UTF8.GetBytes(key.Key), ownerPeerId, message);
    }

    public string Decrypt(long ownerPeerId, int messageId, ReadOnlyMemory<byte> encryptedData)
    {
        return messageConverterService.DecryptMessage(ownerPeerId, messageId, encryptedData);
    }
}
