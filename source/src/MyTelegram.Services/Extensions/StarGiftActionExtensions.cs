namespace MyTelegram.Services.Extensions;

public static class StarGiftActionExtensions
{
    public static TMessageActionStarGiftUnique WithoutCooldowns(this TMessageActionStarGiftUnique action)
    {
        int? craftAt = action.CanCraftAt is > 0 && action.Gift is TStarGiftUnique { OwnerId: TPeerUser, Burned: false, Crafted: false, CraftChancePermille: > 0 and <= 1000 }
            ? 1 : null;
        if (action.CanTransferAt == null && action.CanResellAt == null && action.CanCraftAt == craftAt)
            return action;

        var result = action.ToBytes().ToTObject<TMessageActionStarGiftUnique>()!;
        result.CanTransferAt = null;
        result.CanResellAt = null;
        result.CanCraftAt = craftAt;
        return result;
    }
}
