namespace MyTelegram.Messenger.Converters.ConverterServices;

public interface IUserConverterService
{
    /// <remarks>
    /// <paramref name="skipPrivacy"/> defaults to <c>false</c> so that callers get
    /// privacy-filtered users unless they explicitly opt out. It used to default to
    /// <c>true</c>, which silently leaked last seen, profile photos and phone numbers from
    /// every call site that forgot to pass the flag.
    /// </remarks>
    Task<TUser> GetUserAsync(IRequestWithAccessHashKeyId request, long userId, bool skipSetContactProperties = true,
        bool skipPrivacy = false);

    /// <inheritdoc cref="GetUserAsync"/>
    Task<List<TUser>> GetUserListAsync(IRequestWithAccessHashKeyId request, List<long> userIds, bool skipSetContactProperties = true,
        bool skipCheckPrivacy = false);

    Task<IUserFull> GetUserFullAsync(IRequestWithAccessHashKeyId request, long userId);

    IUserFull ToUserFull(IRequestWithAccessHashKeyId request,
        IUserReadModel userReadModel,
        IReadOnlyCollection<IPhotoReadModel>? photoReadModels,
        IReadOnlyCollection<IContactReadModel>? contactReadModels,
        IReadOnlyCollection<IPrivacyReadModel>? privacyReadModels);
    TUser ToUser(IRequestWithAccessHashKeyId request, IUserReadModel userReadModel, IReadOnlyCollection<IPhotoReadModel>? photoReadModels = null,
        IContactReadModel? contactReadModel = null, IContactReadModel? targetUserContactReadModel = null, IReadOnlyCollection<IPrivacyReadModel>? privacyReadModels = null);

    List<TUser> ToUserList(IRequestWithAccessHashKeyId request, IReadOnlyCollection<IUserReadModel> userReadModels,
        IReadOnlyCollection<IPhotoReadModel> photoReadModels,
        IReadOnlyCollection<IContactReadModel> contactReadModels,
        IReadOnlyCollection<IPrivacyReadModel> privacyReadModels);

    Task<List<TUser>> ToUserListAsync(IRequestWithAccessHashKeyId request,
        IReadOnlyCollection<IUserReadModel> userReadModels,
        IReadOnlyCollection<IPhotoReadModel>? photoReadModels = null,
        IReadOnlyCollection<IContactReadModel>? contactReadModels = null,
        IReadOnlyCollection<IPrivacyReadModel>? privacyReadModels = null) =>
        Task.FromResult(ToUserList(request, userReadModels, photoReadModels ?? [], contactReadModels ?? [], privacyReadModels ?? []));

    Task ApplyStatusReciprocityAsync(long selfUserId, IReadOnlyCollection<TUser> users,
        IReadOnlyCollection<IContactReadModel>? contactReadModels) => Task.CompletedTask;
}