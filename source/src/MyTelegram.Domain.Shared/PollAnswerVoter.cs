namespace MyTelegram;

public record PollAnswerVoter(bool Correct,
    string Option,
    int Voters)
{
    public int Voters { get; private set; } = Voters;
    public long[]? RecentVoterIds { get; init; }

    public void IncrementVoters()
    {
        Voters++;
    }

    public void DecrementVoters()
    {
        Voters--;
        if (Voters < 0)
        {
            Voters = 0;
        }
    }
}