namespace MyTelegram.Messenger.Services.Impl;

public class ChannelAppService(IQueryProcessor queryProcessor,
    IReadModelCacheHelper<IChannelReadModel> channelReadModelCacheHelper,
    IRpcErrorHelper rpcErrorHelper,
    IChatInvitePeekService chatInvitePeekService,
    IReadModelCacheHelper<IChannelFullReadModel> channelFullReadModelCacheHelper) :
    ReadModelWithCacheAppService<IChannelReadModel>(channelReadModelCacheHelper),
    IChannelAppService, ITransientDependency
{
    public Task<IChannelFullReadModel?> GetChannelFullAsync(long channelId)
    {
        return channelFullReadModelCacheHelper.GetOrCreateAsync(channelId,
            () => queryProcessor.ProcessAsync(new GetChannelFullByIdQuery(channelId)), p => p.Id);
    }

    public void InvalidateCache(long channelId)
    {
        channelReadModelCacheHelper.RemoveById(channelId);
        channelFullReadModelCacheHelper.RemoveById(channelId);
    }

    protected override Task<IChannelReadModel?> GetReadModelAsync(long id)
    {
        return queryProcessor.ProcessAsync(new GetChannelByIdQuery(id));
    }

    protected override string GetReadModelId(IChannelReadModel readModel) => readModel.Id;

    protected override long GetReadModelInt64Id(IChannelReadModel readModel) => readModel.ChannelId;
    protected override Task<IChannelReadModel?> CreateNonExistsReadModelAsync(long id)
    {
        return Task.FromResult<IChannelReadModel?>(null);
    }

    protected override bool IsValidReadModel(IChannelReadModel readModel) => !readModel.IsDeleted;

    protected override Task<IReadOnlyCollection<IChannelReadModel>> GetReadModelListAsync(List<long> ids)
    {
        return queryProcessor.ProcessAsync(new GetChannelByChannelIdListQuery(ids));
    }

    public async Task<bool> IsChannelMemberAsync(long userId, long channelId)
    {
        var channelMemberReadModel = await queryProcessor
            .ProcessAsync(new GetChannelMemberByUserIdQuery(channelId, userId));

        return channelMemberReadModel is { Left: false, Kicked: false };
    }



    public async Task<bool> SendRpcErrorIfNotChannelMemberAsync(IRequestInput input, long channelId)
    {
        var channelReadModel = await GetAsync((long?)channelId);
        if (channelReadModel == null)
        {
            await rpcErrorHelper.ThrowRpcErrorAsync(input, RpcErrors.RpcErrors400.ChannelInvalid);
            return true;
        }

        return await SendRpcErrorIfNotChannelMemberAsync(input, channelReadModel);
    }

    public async Task<bool> SendRpcErrorIfNotChannelMemberAsync(IRequestInput input, IChannelReadModel channelReadModel)
    {
        if (channelReadModel.IsDeleted)
        {
            await rpcErrorHelper.ThrowRpcErrorAsync(input, RpcErrors.RpcErrors400.ChannelPrivate);
            return true;
        }

        if (await RequiresMembershipAsync(channelReadModel))
        {
            if (!await IsChannelMemberAsync(input.UserId, channelReadModel.ChannelId))
            {
                await rpcErrorHelper.ThrowRpcErrorAsync(input, RpcErrors.RpcErrors400.ChannelPrivate);

                return true;
            }
        }

        return false;
    }

    public async Task CheckPrivateChannelAccessAsync(long userId, long channelId, bool allowPeek = false)
    {
        var channelReadModel = await GetAsync((long?)channelId);
        channelReadModel.ThrowExceptionIfChannelDeleted();

        if (!await RequiresMembershipAsync(channelReadModel!))
        {
            return;
        }

        if (await IsChannelMemberAsync(userId, channelReadModel!.ChannelId))
        {
            return;
        }

        if (allowPeek && await chatInvitePeekService.HasActivePeekAsync(userId, channelReadModel.ChannelId))
        {
            return;
        }

        RpcErrors.RpcErrors400.ChannelPrivate.ThrowRpcError();
    }

    public async Task<bool> SendRpcErrorIfNoReadAccessAsync(IRequestInput input, IChannelReadModel channelReadModel)
    {
        if (await HasReadAccessAsync(input.UserId, channelReadModel))
        {
            return false;
        }

        await rpcErrorHelper.ThrowRpcErrorAsync(input, RpcErrors.RpcErrors400.ChannelPrivate);

        return true;
    }

    public async Task<bool> HasReadAccessAsync(long userId, IChannelReadModel channelReadModel)
    {
        if (channelReadModel.IsDeleted)
        {
            return false;
        }

        if (!await RequiresMembershipAsync(channelReadModel))
        {
            return true;
        }

        if (await IsChannelMemberAsync(userId, channelReadModel.ChannelId))
        {
            return true;
        }

        // messages.checkChatInvite may hand a non-member temporary read-only access to the chat,
        // see https://corefork.telegram.org/constructor/chatInvitePeek
        return await chatInvitePeekService.HasActivePeekAsync(userId, channelReadModel.ChannelId);
    }

    /// <summary>
    /// Private broadcast channels, private supergroups, and discussion groups linked to a private
    /// broadcast channel all require active membership. Only public channels/groups, discussion
    /// groups linked to a public broadcast channel, and monoforums can be read without membership.
    /// </summary>
    private async Task<bool> RequiresMembershipAsync(IChannelReadModel channelReadModel)
    {
        if (channelReadModel.IsMonoforum || !string.IsNullOrEmpty(channelReadModel.UserName))
        {
            return false;
        }

        if (channelReadModel.Broadcast)
        {
            return true;
        }

        if (channelReadModel.LinkedChatId is > 0)
        {
            var linkedChannelReadModel = await GetAsync((long?)channelReadModel.LinkedChatId.Value);
            return linkedChannelReadModel is null or { IsDeleted: true } ||
                   string.IsNullOrEmpty(linkedChannelReadModel.UserName);
        }

        return true;
    }
}