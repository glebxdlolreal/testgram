namespace MyTelegram.Domain.Aggregates.Poll;

[EnableAutoGeneration]
public class PollAggregate : AggregateRoot<PollAggregate, PollId>
{
    private readonly PollState _state = new();

    public PollAggregate(PollId id) : base(id)
    {
        Register(_state);
    }

    public void Vote(RequestInfo requestInfo, long voteUserPeerId, IReadOnlyCollection<string> options)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        if (_state.IsClosed(DateTime.UtcNow.ToTimestamp()))
        {
            RpcErrors.RpcErrors400.MessagePollClosed.ThrowRpcError();
        }

        var previousOptions = _state.GetVoteOptionsByUserId(voteUserPeerId);
        if ((previousOptions.Count > 0 || _state.VotedPeerIds.Contains(voteUserPeerId)) &&
            (_state.Quiz || _state.RevotingDisabled))
        {
            // Quizzes never allow changing or retracting an answer. RevotingDisabled extends the same
            // rule to regular polls when the creator asked for it.
            RpcErrors.RpcErrors400.RevoteNotAllowed.ThrowRpcError();
        }

        var newOptions = options.Distinct(StringComparer.Ordinal).ToList();
        if (!_state.MultipleChoice && newOptions.Count > 1)
        {
            RpcErrors.RpcErrors400.OptionInvalid.ThrowRpcError();
        }

        foreach (var option in newOptions)
        {
            if (!_state.Options.Contains(option))
            {
                RpcErrors.RpcErrors400.OptionInvalid.ThrowRpcError();
            }
        }

        List<string>? retractVoteOptions = previousOptions.Except(newOptions, StringComparer.Ordinal).ToList();
        List<string>? addedOptions = newOptions.Except(previousOptions, StringComparer.Ordinal).ToList();

        var clonedAnswerVoters = _state.AnswerVoters
            .Select(p => new PollAnswerVoter(p.Correct, p.Option, p.Voters))
            .ToList();
        foreach (var answerVoter in clonedAnswerVoters)
        {
            if (retractVoteOptions.Contains(answerVoter.Option))
            {
                answerVoter.DecrementVoters();
            }
            else if (addedOptions.Contains(answerVoter.Option))
            {
                answerVoter.IncrementVoters();
            }
        }

        int? totalVoters = _state.VotedPeerIds.Count;
        if (newOptions.Count == 0)
        {
            if (previousOptions.Count > 0)
            {
                totalVoters = Math.Max(0, totalVoters.Value - 1);
            }
        }
        else if (previousOptions.Count == 0)
        {
            totalVoters++;
        }

        options = newOptions;
        IReadOnlyCollection<PollAnswerVoter> answerVoters = clonedAnswerVoters;

        Emit(new VoteSucceededEvent(
            requestInfo,
            _state.PollId,
            voteUserPeerId,
            options,
            _state.Answers,
            _state.CorrectAnswers,
            answerVoters,
            _state.ToPeer,
            retractVoteOptions,
            addedOptions,
            totalVoters
        ));
    }

    public void ClosePoll(int closeDate)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);

        // Closing an already closed poll is a no-op: clients re-send the "stop poll"
        // edit on retry, and the auto-close background service may race with a manual
        // stop. Emitting a second PollClosedEvent would overwrite CloseDate and push a
        // redundant updateMessagePoll to every member.
        if (_state.Closed)
        {
            return;
        }

        Emit(new PollClosedEvent(_state.ToPeer, _state.PollId, closeDate));
    }

    public void CreatePoll(Peer toPeer,
        long pollId,
        bool multipleChoice,
        bool quiz,
        bool publicVoters,
        string question,
        List<PollAnswer> answers,
        IReadOnlyCollection<string>? correctAnswers,
        string? solution,
        //byte[]? solutionEntities,
        //byte[]? questionEntities
        IList<IMessageEntity>? solutionEntities,
        IList<IMessageEntity>? questionEntities,
        long creatorUserId,
        int? closePeriod = null,
        int? closeDate = null,
        bool openAnswers = false,
        bool revotingDisabled = false,
        bool shuffleAnswers = false,
        bool hideResultsUntilClose = false,
        int maxVoteOptions = MyTelegramConsts.MaxVoteOptions,
        int maxClosePeriod = MyTelegramConsts.MaxPollClosePeriod,
        byte[]? attachedMedia = null,
        byte[]? solutionMedia = null,
        bool subscribersOnly = false,
        string[]? countriesIso2 = null
        )
    {
        Specs.AggregateIsNew.ThrowDomainErrorIfNotSatisfied(this);
        var effectiveMaxVoteOptions = maxVoteOptions > 0 ? maxVoteOptions : MyTelegramConsts.MaxVoteOptions;
        if (answers.Count > effectiveMaxVoteOptions)
        {
            RpcErrors.RpcErrors400.OptionsTooMuch.ThrowRpcError();
        }

        if (answers.Count == 0)
        {
            RpcErrors.RpcErrors400.PollAnswersInvalid.ThrowRpcError();
        }

        var options = answers.Select(p => p.Option).ToList();
        if (options.Any(string.IsNullOrEmpty) || options.Distinct(StringComparer.Ordinal).Count() != options.Count)
        {
            RpcErrors.RpcErrors400.PollAnswersInvalid.ThrowRpcError();
        }

        if (quiz)
        {
            if (correctAnswers == null || correctAnswers.Count == 0)
            {
                RpcErrors.RpcErrors400.QuizCorrectAnswersEmpty.ThrowRpcError();
            }

            if (!multipleChoice && correctAnswers!.Count > 1)
            {
                RpcErrors.RpcErrors400.QuizCorrectAnswersTooMuch.ThrowRpcError();
            }

            if (correctAnswers!.Any(p => !options.Contains(p)))
            {
                RpcErrors.RpcErrors400.QuizCorrectAnswerInvalid.ThrowRpcError();
            }
        }

        var effectiveMaxClosePeriod = maxClosePeriod >= MyTelegramConsts.MinPollClosePeriod
            ? maxClosePeriod
            : MyTelegramConsts.MaxPollClosePeriod;
        if (closePeriod.HasValue && (closePeriod.Value < MyTelegramConsts.MinPollClosePeriod || closePeriod.Value > effectiveMaxClosePeriod))
        {
            RpcErrors.RpcErrors400.PollOptionInvalid.ThrowRpcError();
        }

        Emit(new PollCreatedEvent(toPeer,
            pollId,
            multipleChoice,
            quiz,
            publicVoters,
            question,
            answers,
            correctAnswers,
            solution,
            solutionEntities,
            questionEntities,
            creatorUserId,
            closePeriod,
            closeDate,
            openAnswers,
            revotingDisabled,
            shuffleAnswers,
            hideResultsUntilClose,
            attachedMedia,
            solutionMedia,
            subscribersOnly,
            countriesIso2
            ));
    }

    public void CreateVoteAnswer(long pollId,
        long voterPeerId,
        string option,
        bool correct)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        var date = DateTime.UtcNow.ToTimestamp();
        Emit(new VoteAnswerCreatedEvent(pollId, voterPeerId, option, correct, date));
    }

    public void DeleteVoteAnswer(long pollId,
        long voterPeerId,
        string option)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        Emit(new VoteAnswerDeletedEvent(pollId, voterPeerId, option));
    }

    /// <summary>
    /// Appends a new answer to an open poll (<c>open_answers</c>), on behalf of a member.
    /// </summary>
    public void AddAnswer(RequestInfo requestInfo, long addedByPeerId, PollAnswer answer, int date, int maxVoteOptions = MyTelegramConsts.MaxVoteOptions)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);

        if (_state.IsClosed(DateTime.UtcNow.ToTimestamp()))
        {
            RpcErrors.RpcErrors400.MessagePollClosed.ThrowRpcError();
        }

        if (!_state.OpenAnswers)
        {
            RpcErrors.RpcErrors400.PollAnswerInvalid.ThrowRpcError();
        }

        if (string.IsNullOrWhiteSpace(answer.Text))
        {
            RpcErrors.RpcErrors400.PollAnswerInvalid.ThrowRpcError();
        }

        var effectiveMaxVoteOptions = maxVoteOptions > 0 ? maxVoteOptions : MyTelegramConsts.MaxVoteOptions;
        if (_state.Answers.Count >= effectiveMaxVoteOptions)
        {
            RpcErrors.RpcErrors400.OptionsTooMuch.ThrowRpcError();
        }

        // The option id is server-assigned, so a duplicate can only be detected by text.
        var trimmedText = answer.Text.Trim();
        if (_state.Answers.Any(p => string.Equals(p.Text.Trim(), trimmedText, StringComparison.OrdinalIgnoreCase)))
        {
            RpcErrors.RpcErrors400.PollOptionDuplicate.ThrowRpcError();
        }

        answer = answer with { Option = _state.NextOptionIndex.ToString() };

        Emit(new PollAnswerAddedEvent(requestInfo, _state.PollId, _state.ToPeer, addedByPeerId, answer, date));
    }

    /// <summary>
    /// Removes an answer from an open poll (<c>open_answers</c>).
    /// </summary>
    public void DeleteAnswer(RequestInfo requestInfo, long requestedByPeerId, string option, int deletePeriod = MyTelegramConsts.PollAnswerDeletePeriod)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);

        if (_state.IsClosed(DateTime.UtcNow.ToTimestamp()))
        {
            RpcErrors.RpcErrors400.MessagePollClosed.ThrowRpcError();
        }

        if (!_state.OpenAnswers)
        {
            RpcErrors.RpcErrors400.PollAnswerInvalid.ThrowRpcError();
        }

        var answer = _state.Answers.FirstOrDefault(p => string.Equals(p.Option, option, StringComparison.Ordinal));
        if (answer == null)
        {
            RpcErrors.RpcErrors400.OptionInvalid.ThrowRpcError();
        }

        // Original poll options cannot be deleted; only contributed answers may be removed.
        if (answer!.AddedByPeerId == null)
        {
            RpcErrors.RpcErrors400.PollOptionInvalid.ThrowRpcError();
        }

        // Only whoever contributed the answer (within the delete window), the poll creator,
        // or a channel admin (presented as creator by the handler) may remove it.
        var isCreator = _state.CreatorUid == requestedByPeerId;
        if (!isCreator)
        {
            if (answer.AddedByPeerId != requestedByPeerId)
            {
                RpcErrors.RpcErrors400.PollAnswerInvalid.ThrowRpcError();
            }

            var effectiveDeletePeriod = deletePeriod > 0 ? deletePeriod : MyTelegramConsts.PollAnswerDeletePeriod;
            if ((answer.Date ?? 0) + effectiveDeletePeriod < DateTime.UtcNow.ToTimestamp())
            {
                RpcErrors.RpcErrors400.MessageEditTimeExpired.ThrowRpcError();
            }
        }

        var allVoterPeerIds = _state.GetVoterPeerIdsByOption(option);

        // Only voters whose *sole* pick was this option stop being voters of the poll.
        // A multiple-choice voter who also picked something else stays counted, so the
        // read model can subtract exactly this list from TotalVoters, while the locator
        // uses allVoterPeerIds to cascade-delete every vote document for the option.
        var voterPeerIds = allVoterPeerIds
            .Where(voterPeerId => _state.GetVoteOptionsByUserId(voterPeerId).Count == 1)
            .ToList();

        Emit(new PollAnswerRemovedEvent(requestInfo, _state.PollId, _state.ToPeer, requestedByPeerId, answer, voterPeerIds, allVoterPeerIds));
    }
}