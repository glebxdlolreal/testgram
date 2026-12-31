namespace MyTelegram.Messenger.Converters.ConverterServices.Contacts;

internal sealed class SearchConverterService(
    IUserConverterService userConverterService,
    IChatConverterService chatConverterService)
    : ISearchConverterService, ITransientDependency
{
    public IFound ToFound(IRequestWithAccessHashKeyId request, SearchContactOutput output)
    {
        var users = userConverterService.ToUserList(
            request,
            output.UserList,
            output.PhotoList,
            output.ContactList,
            output.PrivacyList);

        var myChannels = chatConverterService.ToChannelList(request, output.MyChannelList, output.PhotoList,
            output.ChannelMemberList);
        var myChannelIdSet = output.MyChannelList.Select(c => c.ChannelId).ToHashSet();
        var otherChannels = chatConverterService.ToChannelList(request,
            output.ChannelList.Where(c => !myChannelIdSet.Contains(c.ChannelId)).ToList(), output.PhotoList, [], null);
        return BuildFound(output, users, myChannels, otherChannels);
    }

    public async Task<IFound> ToFoundAsync(IRequestWithAccessHashKeyId request, SearchContactOutput output)
    {
        var users = await userConverterService.ToUserListAsync(
            request,
            output.UserList,
            output.PhotoList,
            output.ContactList,
            output.PrivacyList);

        if (request.UserId > 0 && users.Count > 0)
        {
            await userConverterService.ApplyStatusReciprocityAsync(request.UserId, users, output.ContactList);
        }

        var myChannels = await chatConverterService.ToChannelListResponseAsync(
            request, output.MyChannelList, output.PhotoList, output.ChannelMemberList);
        var myChannelIdSet = output.MyChannelList.Select(c => c.ChannelId).ToHashSet();
        var otherChannels = await chatConverterService.ToChannelListResponseAsync(
            request, output.ChannelList.Where(c => !myChannelIdSet.Contains(c.ChannelId)).ToList(),
            output.PhotoList, [], null);
        return BuildFound(output, users, myChannels, otherChannels);
    }

    private IFound BuildFound(
        SearchContactOutput output,
        List<TUser> users,
        List<IChat> myChannels,
        List<IChat> otherChannels)
    {
        var chatsById = new Dictionary<long, IChat>();
        foreach (var ch in myChannels)
        {
            chatsById[ch.Id] = ch;
        }

        foreach (var ch in otherChannels)
        {
            chatsById.TryAdd(ch.Id, ch);
        }

        var usersById = users.DistinctBy(u => u.Id).ToDictionary(u => u.Id);

        var myResults = new List<IPeer>();
        var myResultKeys = new HashSet<(PeerType, long)>();

        foreach (var uid in output.MyUserIdList)
        {
            if (usersById.ContainsKey(uid) && myResultKeys.Add((PeerType.User, uid)))
            {
                myResults.Add(new TPeerUser { UserId = uid });
            }
        }

        foreach (var ch in output.MyChannelList)
        {
            if (chatsById.ContainsKey(ch.ChannelId) && myResultKeys.Add((PeerType.Channel, ch.ChannelId)))
            {
                myResults.Add(new TPeerChannel { ChannelId = ch.ChannelId });
            }
        }

        var globalResults = new List<IPeer>();
        var globalResultKeys = new HashSet<(PeerType, long)>();

        foreach (var uid in output.GlobalUserIdList)
        {
            if (usersById.ContainsKey(uid) &&
                !myResultKeys.Contains((PeerType.User, uid)) &&
                globalResultKeys.Add((PeerType.User, uid)))
            {
                globalResults.Add(new TPeerUser { UserId = uid });
            }
        }

        foreach (var ch in otherChannels)
        {
            if (chatsById.ContainsKey(ch.Id) &&
                !myResultKeys.Contains((PeerType.Channel, ch.Id)) &&
                globalResultKeys.Add((PeerType.Channel, ch.Id)))
            {
                globalResults.Add(new TPeerChannel { ChannelId = ch.Id });
            }
        }

        return new TFound
        {
            Chats = [.. chatsById.Values],
            MyResults = [.. myResults],
            Results = [.. globalResults],
            Users = [.. usersById.Values]
        };
    }
}
