namespace MyTelegram;

public class OffsetInfo
{
    public int MaxId { get; set; }

    public int FromId { get; set; }
    public LoadType LoadType { get; set; }

    public int OffsetId { get; set; }
    public int StartOffsetId { get; set; }

    public int AddOffset { get; set; }

    /// <summary>
    /// Whether the boundary (<see cref="FromId"/> for <see cref="LoadType.Forward"/> or
    /// <see cref="MaxId"/> for <see cref="LoadType.Backward"/>) is inclusive (<c>&gt;=</c> / <c>&lt;=</c>)
    /// rather than strict (<c>&gt;</c> / <c>&lt;</c>).
    /// </summary>
    public bool Inclusive { get; set; }

    /// <summary>Number of rows to skip after applying the boundary filter (positive <c>add_offset</c>).</summary>
    public int Skip { get; set; }

    public override string ToString()
    {
        return
            $"MaxId={MaxId},FromId={FromId},LoadType={LoadType},StartOffsetId={StartOffsetId},AddOffset={AddOffset},Inclusive={Inclusive},Skip={Skip}";
    }
}
