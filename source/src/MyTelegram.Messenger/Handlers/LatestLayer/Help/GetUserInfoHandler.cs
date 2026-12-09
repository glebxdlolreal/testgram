using MongoDB.Driver;
using MyTelegram.Messenger.Services.Help;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Help;

/// <summary>
/// Can only be used by TSF members to obtain internal information.
/// Possible errors
/// Code Type Description
/// 403 USER_INVALID Invalid user provided.
/// <para><c>See <a href="https://corefork.telegram.org/method/help.getUserInfo"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetUserInfoHandler(
    IMongoDatabase mongoDatabase,
    IUserAppService userAppService,
    IAccessHashHelper2 accessHashHelper,
    IOptionsMonitor<MyTelegramMessengerServerOptions> options,
    IFromMessagePeerResolver? fromMessagePeerResolver = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Help.RequestGetUserInfo, MyTelegram.Schema.Help.IUserInfo>
{
    protected override async Task<MyTelegram.Schema.Help.IUserInfo> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Help.RequestGetUserInfo obj)
    {
        await HelpUserInfoHelper.EnsureSupportStaffAsync(input, userAppService, options);
        var targetUserId = await HelpUserInfoHelper.ResolveTargetUserIdAsync(
            input, obj.UserId, accessHashHelper, userAppService, fromMessagePeerResolver);

        var collection = mongoDatabase.GetCollection<HelpUserInfoDocument>(HelpUserInfoHelper.CollectionName);
        var doc = await collection.Find(x => x.UserId == targetUserId).FirstOrDefaultAsync();
        if (doc == null || string.IsNullOrEmpty(doc.Message))
        {
            return new TUserInfoEmpty();
        }

        return new TUserInfo
        {
            Message = doc.Message,
            Entities = HelpUserInfoHelper.DeserializeEntities(doc.EntitiesBytes),
            Author = doc.Author,
            Date = doc.Date
        };
    }
}
