namespace MyTelegram.Messenger.Services.Takeout;

public readonly record struct TakeoutOtherDataChunk(byte[] Bytes, int Mtime);

/// <summary>
/// Builds and serves chunks of the JSON dump downloaded via <c>inputTakeoutFileLocation</c>
/// (<see href="https://corefork.telegram.org/api/takeout#other-data" />).
/// </summary>
public interface ITakeoutOtherDataService
{
    /// <summary>
    /// Reads up to <paramref name="limit"/> bytes starting at <paramref name="offset"/>.
    /// Returns <c>null</c> when the user has no additional data to export (caller throws
    /// <c>400 TAKEOUT_FILE_EMPTY</c>); returns an empty byte array when <paramref name="offset"/>
    /// is at or past EOF of a non-empty export.
    /// </summary>
    Task<TakeoutOtherDataChunk?> ReadChunkAsync(long userId, long takeoutId, long offset, int limit);

    /// <summary>Evicts any cached payload when a takeout session finishes.</summary>
    void Invalidate(long userId, long takeoutId);
}
