namespace MyTelegram.Messenger.Services.Impl;

public class OffsetHelper : IOffsetHelper, ITransientDependency
{
    public OffsetInfo GetOffsetInfo(GetPagedListInput input)
    {
        return GetOffsetInfo(input.AddOffset, input.OffsetId, input.Limit, input.MinId, input.MaxId, input.MinDate,
            input.MaxDate);
    }

    public OffsetInfo GetOffsetInfo(int addOffset, int offsetId, int limit, int minId, int maxId, int minDate, int maxDate)
    {
        var effectiveLimit = limit > 0 ? limit : 20;
        var loadType = GetOffsetLoadType(effectiveLimit, addOffset);
        var newMaxId = 0;
        var fromId = 0;
        var inclusive = false;
        var skip = 0;

        switch (loadType)
        {
            case LoadType.Backward:
                if (offsetId > 0)
                {
                    if (addOffset == -1)
                    {
                        newMaxId = offsetId;
                        inclusive = true;
                    }
                    else
                    {
                        newMaxId = offsetId;
                        inclusive = false;
                    }

                    fromId = Math.Max(0, offsetId - effectiveLimit);
                }

                if (addOffset > 0)
                {
                    skip = addOffset;
                }

                break;

            case LoadType.Forward:
                fromId = offsetId;
                // Per https://corefork.telegram.org/api/offsets: offsetFromID(id) is inclusive of id.
                // add_offset == -limit shifts the window up by `limit` items ending at id, so the
                // result starts AT id (inclusive: MessageId >= offsetId).
                // add_offset == -limit - 1 starts strictly above id (MessageId > offsetId).
                if (addOffset == -effectiveLimit)
                {
                    inclusive = true;
                }
                else if (addOffset < -effectiveLimit)
                {
                    inclusive = false;
                    skip = (-addOffset) - effectiveLimit - 1;
                }
                else
                {
                    inclusive = true;
                }

                break;

            case LoadType.FirstUnread:
                break;

            case LoadType.AroundMessage:
                fromId = offsetId + addOffset;
                newMaxId = offsetId + addOffset + effectiveLimit;
                break;

            case LoadType.AroundDate:
                break;

            case LoadType.LimitIs1:
                break;

            case LoadType.FromUnread:
                break;

            default:
                throw new ArgumentOutOfRangeException($"Unsupported load type: {loadType}");
        }

        return new OffsetInfo
        {
            OffsetId = offsetId,
            MaxId = newMaxId,
            FromId = fromId,
            LoadType = loadType,
            AddOffset = addOffset,
            Inclusive = inclusive,
            Skip = skip
        };
    }

    private static LoadType GetOffsetLoadType(int limit, int addOffset)
    {
        // Order matters: when limit == 1 and addOffset == -1 (e.g. tdesktop's checkFirstMessageDate
        // calling offset_id=1, add_offset=-1, limit=1), addOffset == -limit MUST resolve to Forward
        // rather than falling into the backward addOffset == -1 arm.
        if (addOffset >= 0)
        {
            return LoadType.Backward;
        }

        if (addOffset <= -limit)
        {
            return LoadType.Forward;
        }

        if (addOffset == -1)
        {
            return LoadType.Backward;
        }

        if (addOffset == -limit / 2 || addOffset == -(limit / 2 + 1))
        {
            return LoadType.AroundMessage;
        }

        if (addOffset == -limit + 5)
        {
            return LoadType.AroundDate;
        }

        if (addOffset == -limit + 10 || addOffset == -limit + 6)
        {
            return LoadType.FromUnread;
        }

        return LoadType.AroundMessage;
    }
}
