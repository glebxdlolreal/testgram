using MongoDB.Driver;
using MyTelegram.Messenger.Services.Help;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Help;

/// <summary>
/// Internal use
/// Possible errors
/// Code Type Description
/// 400 ENTITY_BOUNDS_INVALID A specified <a href="https://corefork.telegram.org/api/entities#entity-length">entity offset or length</a> is invalid, see <a href="https://corefork.telegram.org/api/entities#entity-length">here »</a> for info on how to properly compute the entity offset/length.
/// 403 USER_INVALID Invalid user provided.
/// <para><c>See <a href="https://corefork.telegram.org/method/help.editUserInfo"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class EditUserInfoHandler(
    IMongoDatabase mongoDatabase,
    IUserAppService userAppService,
    IAccessHashHelper2 accessHashHelper,
    IOptionsMonitor<MyTelegramMessengerServerOptions> options,
    IFromMessagePeerResolver? fromMessagePeerResolver = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Help.RequestEditUserInfo, MyTelegram.Schema.Help.IUserInfo>
{
    protected override async Task<MyTelegram.Schema.Help.IUserInfo> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Help.RequestEditUserInfo obj)
    {
        var caller = await HelpUserInfoHelper.EnsureSupportStaffAsync(input, userAppService, options);
        var targetUserId = await HelpUserInfoHelper.ResolveTargetUserIdAsync(
            input, obj.UserId, accessHashHelper, userAppService, fromMessagePeerResolver);

        var message = obj.Message ?? string.Empty;
        var entities = obj.Entities ?? [];
        HelpUserInfoHelper.ValidateEntityBounds(message, entities);

        var collection = mongoDatabase.GetCollection<HelpUserInfoDocument>(HelpUserInfoHelper.CollectionName);

        if (string.IsNullOrEmpty(message))
        {
            await collection.DeleteOneAsync(x => x.UserId == targetUserId);
            return new TUserInfoEmpty();
        }

        var now = CurrentDate;
        var author = HelpUserInfoHelper.FormatAuthor(caller, input.UserId);
        var doc = new HelpUserInfoDocument
        {
            UserId = targetUserId,
            Message = message,
            EntitiesBytes = entities.Count > 0 ? entities.ToBytes() : null,
            Author = author,
            AuthorUserId = input.UserId,
            Date = now
        };

        await collection.ReplaceOneAsync(
            x => x.UserId == targetUserId,
            doc,
            new ReplaceOptions { IsUpsert = true });

        return new TUserInfo
        {
            Message = doc.Message,
            Entities = entities,
            Author = doc.Author,
            Date = doc.Date
        };
    }
}
