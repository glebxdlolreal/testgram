using MyTelegram.Domain.Aggregates.Poll;
using MyTelegram.Messenger.Services.Premium;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;
/// <summary>
/// Append a new answer to an <a href="https://corefork.telegram.org/api/poll">open poll »</a>,
/// i.e. one created with <c>open_answers</c>, which lets members contribute their own options.
/// Possible errors
/// Code Type Description
/// 400 MESSAGE_ID_INVALID The provided message id is invalid.
/// 400 MESSAGE_POLL_CLOSED Poll closed.
/// 400 OPTIONS_TOO_MUCH Too many options provided.
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// 400 POLL_ANSWER_INVALID The specified poll answer is invalid.
/// 400 POLL_OPTION_DUPLICATE Duplicate poll options provided.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.addPollAnswer"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class AddPollAnswerHandler(
    IQueryProcessor queryProcessor,
    ICommandBus commandBus,
    IPeerHelper peerHelper,
    IMessageAppService messageAppService,
    IChannelAppService channelAppService,
    IMediaHelper mediaHelper,
    IAccessHashHelper2 hashes,
    IMessageEntityService entities,
    IPremiumLimitGuard limits,
    IAppConfigHelper? appConfigHelper = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestAddPollAnswer, MyTelegram.Schema.IUpdates>
{
    /// <summary>Official per-option text limit for poll answers.</summary>
    private const int MaxAnswerLength = 100;

    protected override async Task<MyTelegram.Schema.IUpdates> HandleCoreAsync(IRequestInput input,
        MyTelegram.Schema.Messages.RequestAddPollAnswer obj)
    {
        await hashes.CheckAccessHashAsync(input, obj.Peer);
        var peer = peerHelper.GetPeer(obj.Peer, input.UserId);
        if (peer.PeerType == PeerType.Channel)
        {
            var membershipChannel = await channelAppService.GetAsync((long?)peer.PeerId);
            if (membershipChannel == null)
            {
                RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
            }

            // Adding an answer writes into the channel's poll and broadcasts a service message, so it
            // requires membership even for open-answer polls. GetPeer validates no access hash.
            if (await channelAppService.SendRpcErrorIfNotChannelMemberAsync(input, membershipChannel!))
            {
                return null!;
            }
        }

        var ownerPeerId = peer.PeerType == PeerType.Channel ? peer.PeerId : input.UserId;
        var pollId = await queryProcessor.ProcessAsync(new GetPollIdByMessageIdQuery(peer.PeerId, obj.MsgId, ownerPeerId));
        if (pollId == null)
        {
            RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
        }

        var pollReadModel = await queryProcessor.ProcessAsync(new GetPollQuery(pollId!.Value));
        if (pollReadModel == null)
        {
            RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
        }

        if (!pollReadModel!.OpenAnswers) RpcErrors.RpcErrors400.PollAnswerInvalid.ThrowRpcError();
        if (pollReadModel.Closed || pollReadModel.CloseDate > 0 && pollReadModel.CloseDate <= CurrentDate)
            RpcErrors.RpcErrors400.MessagePollClosed.ThrowRpcError();
        var text = obj.Answer.Text;
        if (text == null || string.IsNullOrWhiteSpace(text.Text))
        {
            RpcErrors.RpcErrors400.PollAnswerInvalid.ThrowRpcError();
        }

        // Official option-text limit (poll_answer_length_max); without a cap a multi-megabyte answer is stored,
        // pushed to every member and re-broadcast as a service message.
        var maxAnswerLength = appConfigHelper?.GetInt32Value("poll_answer_length_max", MaxAnswerLength) ?? MaxAnswerLength;
        if (text!.Text.Length > maxAnswerLength)
        {
            RpcErrors.RpcErrors400.PollAnswerInvalid.ThrowRpcError();
        }

        // Option ids are server-assigned and never reused, so a removed answer's id can't
        // collide with a later one. Existing ids are numeric strings from creation time.
        var nextOptionId = pollReadModel!.Answers
            .Select(p => int.TryParse(p.Option, out var value) ? value : -1)
            .DefaultIfEmpty(-1)
            .Max() + 1;

        text.Entities = entities.ValidateAndNormalize(text.Text, text.Entities) ?? [];
        var rawMedia = (obj.Answer as TInputPollAnswer)?.Media;
        await limits.EnsureUploadPartsAsync(input.UserId, rawMedia);
        var attachment = await PollMediaResolver.ResolveAsync(input, rawMedia, mediaHelper, hashes);
        var answer = new PollAnswer(
            text!.Text,
            nextOptionId.ToString(),
            text.Entities.ToBytes(),
            input.UserId,
            CurrentDate, attachment.ToBytes());

        var maxVoteOptions = appConfigHelper?.GetInt32Value("poll_answers_max", MyTelegramConsts.MaxVoteOptions) ?? MyTelegramConsts.MaxVoteOptions;

        // The aggregate enforces open_answers, the closed state, the option cap and duplicates,
        // and assigns the monotonic option id from PollState.NextOptionIndex.
        await commandBus.PublishAsync(new AddAnswerCommand(
            PollId.Create(pollReadModel.PollId),
            input.ToRequestInfo(),
            input.UserId,
            answer,
            CurrentDate,
            maxVoteOptions));

        var updatedPollReadModel = await queryProcessor.ProcessAsync(new GetPollQuery(pollReadModel.PollId));
        var assignedAnswer = updatedPollReadModel?.Answers
            .LastOrDefault(p => p.AddedByPeerId == input.UserId &&
                                string.Equals(p.Text.Trim(), text.Text.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? answer;

        // Service message announcing the contribution, mirroring how todo list appends work.
        var action = new TMessageActionPollAppendAnswer
        {
            Answer = new TPollAnswer
            {
                Option = assignedAnswer.Option,
                Media = attachment,
                Text = new TTextWithEntities
                {
                    Text = assignedAnswer.Text,
                    Entities = text.Entities ?? []
                },
                AddedBy = new TPeerUser { UserId = input.UserId },
                Date = CurrentDate
            }
        };

        var sendInput = new SendMessageInput(
            input.ToRequestInfo() with { ReqMsgId = 0 },
            input.UserId,
            peer,
            string.Empty,
            Random.Shared.NextInt64(),
            sendMessageType: SendMessageType.MessageService,
            messageType: MessageType.Text,
            messageAction: action
        );
        await messageAppService.SendMessageAsync([sendInput]);

        // The refreshed poll reaches clients via updateMessagePoll pushed from the
        // PollAnswerAdded domain event handler.
        return null!;
    }
}
