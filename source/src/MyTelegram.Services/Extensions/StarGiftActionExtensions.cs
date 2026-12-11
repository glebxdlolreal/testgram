namespace MyTelegram.Services.Extensions;

public static class StarGiftActionExtensions
{
    public static TMessageActionStarGiftUnique WithoutCooldowns(this TMessageActionStarGiftUnique action)
    {
        if (action.CanTransferAt == null && action.CanResellAt == null && action.CanCraftAt == null)
            return action;

        var result = action.ToBytes().ToTObject<TMessageActionStarGiftUnique>()!;
        result.CanTransferAt = null;
        result.CanResellAt = null;
        result.CanCraftAt = null;
        return result;
    }
}
