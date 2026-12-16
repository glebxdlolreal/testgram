namespace MyTelegram.DataSeeder;

public class MyTelegramDataSeederOptions
{
    public string? BotFatherDomain { get; set; }
    public bool UploadNewDocumentFiles { get; set; }
    public MyTelegramBotOptions MyTelegramBotOptions { get; set; } = null!;
    public bool CreateTestUsers { get; set; }
    public string? SeedDataDirectory { get; set; }

    /// <summary>
    /// When true, runs <see cref="DataSeeders.ContentManifestDataSeeder"/> to idempotently ensure
    /// missing collection indexes and upsert missing content-manifest entries without overwriting
    /// existing data. Defaults to false.
    /// </summary>
    public bool AutoSeedContent { get; set; } = false;

    /// <summary>
    /// Optional path to a JSON content manifest file containing collection entries to upsert via
    /// <c>$setOnInsert</c> when <see cref="AutoSeedContent"/> is enabled.
    /// </summary>
    public string? ContentManifestPath { get; set; }
}
