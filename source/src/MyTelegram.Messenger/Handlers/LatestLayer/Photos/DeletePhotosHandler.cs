using MyTelegram.Domain.Aggregates.Photo;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Photos;

/// <summary>
/// Deletes profile photos. The method returns a list of successfully deleted photo IDs.
/// <para><c>See <a href="https://corefork.telegram.org/method/photos.deletePhotos"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class DeletePhotosHandler(
    IQueryProcessor queryProcessor,
    ICommandBus commandBus,
    IUserAppService userAppService,
    IAccessHashHelper2 accessHashHelper)
    : RpcResultObjectHandler<MyTelegram.Schema.Photos.RequestDeletePhotos, TVector<long>>
{
    protected override async Task<TVector<long>> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Photos.RequestDeletePhotos obj)
    {
        var requested = new Dictionary<long, long>();
        foreach (var inputPhoto in obj.Id)
        {
            if (inputPhoto is TInputPhoto inputPhoto1)
            {
                requested[inputPhoto1.Id] = inputPhoto1.AccessHash;
            }
        }

        if (requested.Count == 0)
        {
            return [];
        }

        var deletedIds = new List<long>();
        var photoReadModels = await queryProcessor.ProcessAsync(new GetPhotoListQuery(input.UserId, [.. requested.Keys]));

        foreach (var photoReadModel in photoReadModels)
        {
            // TDLib's DeleteProfilePhotoQuery sends access_hash = 0; when a non-zero hash is supplied it must
            // validate against the caller's per-session access hash.
            if (requested.TryGetValue(photoReadModel.PhotoId, out var expectedAccessHash) &&
                expectedAccessHash != 0 &&
                !await accessHashHelper.IsAccessHashValidAsync(input, photoReadModel.PhotoId, expectedAccessHash, AccessHashType.Photo))
            {
                continue;
            }

            var command = new DeletePhotoCommand(PhotoId.Create(photoReadModel.PhotoId), input.UserId);
            await commandBus.PublishAsync(command);
            deletedIds.Add(photoReadModel.PhotoId);
        }

        if (deletedIds.Count > 0)
        {
            var deletedSet = deletedIds.ToHashSet();
            var userReadModel = await userAppService.GetAsync(input.UserId);
            if (userReadModel != null)
            {
                var reqInfo = input.ToRequestInfo() with { ReqMsgId = 0 };

                if (userReadModel.FallbackPhotoId.HasValue && deletedSet.Contains(userReadModel.FallbackPhotoId.Value))
                {
                    await commandBus.PublishAsync(new UpdateProfilePhotoCommand(
                        UserId.Create(input.UserId), reqInfo with { RequestId = Guid.NewGuid() }, null, true));
                }

                if (userReadModel.ProfilePhotoId.HasValue && deletedSet.Contains(userReadModel.ProfilePhotoId.Value))
                {
                    var remaining = await queryProcessor.ProcessAsync(new GetUserProfilePhotosQuery(input.UserId));
                    var fallbackId = userReadModel.FallbackPhotoId;
                    var nextPhotoId = remaining
                        .Where(p => !deletedSet.Contains(p.PhotoId) && (!fallbackId.HasValue || p.PhotoId != fallbackId.Value))
                        .OrderByDescending(p => p.Date)
                        .ThenByDescending(p => p.PhotoId)
                        .Select(p => (long?)p.PhotoId)
                        .FirstOrDefault();

                    await commandBus.PublishAsync(new UpdateProfilePhotoCommand(
                        UserId.Create(input.UserId), reqInfo with { RequestId = Guid.NewGuid() }, nextPhotoId, false));
                }
            }
        }

        return [.. deletedIds];
    }
}
