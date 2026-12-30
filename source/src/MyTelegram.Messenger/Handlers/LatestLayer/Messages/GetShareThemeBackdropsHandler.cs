using MongoDB.Driver;
using MyTelegram.Messenger.Services.Themes;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>Returns the collectible backdrop palette. See https://corefork.telegram.org/method/messages.getShareThemeBackdrops</summary>
internal sealed class GetShareThemeBackdropsHandler(IMongoDatabase database)
    : RpcResultObjectHandler<RequestGetShareThemeBackdrops, IShareThemeBackdrops>
{
    protected override Task<IShareThemeBackdrops> HandleCoreAsync(IRequestInput input, RequestGetShareThemeBackdrops obj) =>
        ShareThemeStore.BackdropsAsync(database, obj.Hash);
}
