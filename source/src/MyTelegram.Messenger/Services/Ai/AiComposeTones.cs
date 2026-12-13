using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Schema.AiCompose;

namespace MyTelegram.Messenger.Services.Ai;

public interface IAiComposeTones
{
    Task<IAiComposeTone> CreateAsync(IRequestInput input, RequestCreateTone request);
    Task<ITones> GetAsync(IRequestInput input, IInputAiComposeTone? reference, long hash);
    Task<IAiComposeTone> UpdateAsync(IRequestInput input, RequestUpdateTone request);
    Task<IBool> SaveAsync(IRequestInput input, IInputAiComposeTone reference, bool remove);
    Task<IBool> DeleteAsync(IRequestInput input, IInputAiComposeTone reference);
    Task<IAiComposeToneExample> ExampleAsync(IRequestInput input, IInputAiComposeTone reference, int index);
    Task<TAiComposeTone?> PreviewAsync(string slug);
    Task<string> PromptAsync(IRequestInput input, IInputAiComposeTone reference);
}

internal sealed class AiComposeTones(IMongoDatabase db, IAppConfigHelper config, IUserAppService users,
    IUserConverterService converter, IAccessHashHelper2 hashes, IAiTextService ai,
    ITranslationCache cache, IObjectMessageSender updates) : IAiComposeTones, ITransientDependency
{
    private readonly IMongoCollection<BsonDocument> accounts = db.GetCollection<BsonDocument>("ai_compose_tones");
    private static readonly FilterDefinitionBuilder<BsonDocument> F = Builders<BsonDocument>.Filter;
    private static readonly UpdateDefinitionBuilder<BsonDocument> U = Builders<BsonDocument>.Update;
    private static readonly RpcError Invalid = new(400, "AICOMPOSE_TONE_INVALID");

    public async Task<IAiComposeTone> CreateAsync(IRequestInput input, RequestCreateTone request)
    {
        Validate(request.Title, request.Prompt);
        var id = Random.Shared.NextInt64(1, long.MaxValue);
        var tone = new BsonDocument
        {
            ["Id"] = id, ["Slug"] = Guid.NewGuid().ToString("N"), ["Title"] = request.Title,
            ["Prompt"] = request.Prompt, ["EmojiId"] = request.EmojiId == 0 ? AiToneCatalog.DefaultIcon : request.EmojiId, ["DisplayAuthor"] = request.DisplayAuthor,
            ["Owner"] = input.UserId
        };
        await AddAsync(input.UserId, tone);
        await NotifyAsync([input.UserId]);
        var created = ToTl(tone, input.UserId);
        created.InstallsCount = 0;
        return WithAccessHash(input, created);
    }

    private void Validate(string? title, string? prompt)
    {
        if (title != null && (string.IsNullOrWhiteSpace(title) || title.EnumerateRunes().Count() >
            config.GetInt32Value("aicompose_tone_title_length_max", 12)))
            new RpcError(400, "AICOMPOSE_TONE_TITLE_INVALID").ThrowRpcError();
        if (prompt != null && (string.IsNullOrWhiteSpace(prompt) || prompt.EnumerateRunes().Count() >
            config.GetInt32Value("aicompose_tone_prompt_length_max", 1024)))
            RpcErrors.RpcErrors400.InputTextTooLong.ThrowRpcError();
    }

    private static IEnumerable<BsonDocument> Entries(BsonDocument? account) =>
        account?["Entries"].AsBsonArray.Select(v => v.AsBsonDocument) ?? [];

    private static TAiComposeTone ToTl(BsonDocument tone, long viewer)
    {
        var owner = tone["Owner"].ToInt64();
        var icon = tone["EmojiId"].ToInt64();
        return new TAiComposeTone
        {
            Creator = owner == viewer, AuthorId = tone["DisplayAuthor"].AsBoolean ? owner : null,
            Id = tone["Id"].ToInt64(), Slug = tone["Slug"].AsString,
            Title = tone["Title"].AsString, EmojiId = icon != 0 ? icon : null,
            Prompt = owner == viewer ? tone["Prompt"].AsString : null
        };
    }

    private TAiComposeTone WithAccessHash(IRequestInput input, TAiComposeTone tone)
    {
        tone.AccessHash = hashes.GenerateAccessHash(input.UserId, input.AccessHashKeyId, tone.Id, AccessHashType.AiComposeTone);
        return tone;
    }

    private async Task<BsonDocument> ResolveAsync(IRequestInput input, IInputAiComposeTone reference)
    {
        if (reference is TInputAiComposeToneID byId && (byId.AccessHash == 0 ||
            !await hashes.IsAccessHashValidAsync(input, byId.Id, byId.AccessHash, AccessHashType.AiComposeTone)))
            Invalid.ThrowRpcError();

        var match = reference switch
        {
            TInputAiComposeToneID id => F.Eq("Id", id.Id) & F.Exists("Owner"),
            TInputAiComposeToneSlug slug => F.Eq("Slug", slug.Slug),
            _ => null
        };
        if (match == null) Invalid.ThrowRpcError();
        var element = F.ElemMatch("Entries", match!);
        var row = await accounts.Find(element).Project(Builders<BsonDocument>.Projection.ElemMatch("Entries", match!))
            .FirstOrDefaultAsync();
        if (row == null) Invalid.ThrowRpcError();
        return Entries(row).Single();
    }

    public async Task<string> PromptAsync(IRequestInput input, IInputAiComposeTone reference) =>
        (await ResolveAsync(input, reference))["Prompt"].AsString;

    public async Task<ITones> GetAsync(IRequestInput input, IInputAiComposeTone? reference, long hash)
    {
        TVector<IAiComposeTone> tones = [];
        if (reference != null)
        {
            tones.Add(reference is TInputAiComposeToneDefault builtin ? ((await ai.GetDefaultTonesAsync()).FirstOrDefault(t => t.Tone == builtin.Tone) ?? throw new RpcException(Invalid))
                : ToTl(await ResolveAsync(input, reference), input.UserId));
        }
        else
        {
            foreach (var builtin in await ai.GetDefaultTonesAsync()) tones.Add(builtin);
            var entries = Entries(await accounts.Find(F.Eq("_id", input.UserId)).FirstOrDefaultAsync())
                .Where(e => !e.TryGetValue("Owner", out var owner) || owner == input.UserId)
                .Reverse().ToList();
            var ids = entries.Where(e => !e.Contains("Owner")).Select(e => e["Id"].ToInt64()).ToArray();
            var installed = new Dictionary<long, BsonDocument>();
            if (ids.Length > 0)
            {
                var authors = await accounts.Find(F.In("Entries.Id", ids)).ToListAsync();
                installed = authors.SelectMany(Entries).Where(e => e.Contains("Owner") && ids.Contains(e["Id"].ToInt64()))
                    .ToDictionary(e => e["Id"].ToInt64());
            }
            foreach (var entry in entries)
            {
                var tone = entry.Contains("Owner") ? entry : installed.GetValueOrDefault(entry["Id"].ToInt64());
                if (tone != null) tones.Add(ToTl(tone, input.UserId));
            }
        }
        var custom = tones.OfType<TAiComposeTone>().ToList();
        if (custom.Count > 0)
        {
            var ids = custom.Select(t => t.Id).ToHashSet();
            var rows = await accounts.Find(F.In("Entries.Id", ids))
                .Project(Builders<BsonDocument>.Projection.Include("Entries.Id").Include("Entries.Owner")).ToListAsync();
            var counts = rows.SelectMany(Entries).Where(e => !e.Contains("Owner") && ids.Contains(e["Id"].ToInt64()))
                .GroupBy(e => e["Id"].ToInt64()).ToDictionary(g => g.Key, g => g.Count());
            foreach (var tone in custom) tone.InstallsCount = counts.GetValueOrDefault(tone.Id);
        }
        // Hash the ordered visible fields before stamping session-specific access hashes.
        var version = BinaryPrimitives.ReadInt64LittleEndian(SHA256.HashData(tones.ToBytes()!));
        if (version == 0) version = 1;
        if (reference == null && hash == version) return new TTonesNotModified();
        foreach (var tone in tones.OfType<TAiComposeTone>()) WithAccessHash(input, tone);
        var authorIds = tones.OfType<TAiComposeTone>().Where(t => t.AuthorId.HasValue)
            .Select(t => t.AuthorId!.Value).Distinct().ToList();
        return new TTones { Hash = version, Tones = tones,
            Users = authorIds.Count == 0 ? [] : [.. await converter.GetUserListAsync(input, authorIds)] };
    }

    private async Task AddAsync(long owner, BsonDocument entry)
    {
        var premium = (await users.GetAsync(owner))?.Premium == true;
        var limit = premium ? config.GetInt32Value("aicompose_tone_saved_limit_premium", 20)
            : config.GetInt32Value("aicompose_tone_saved_limit_default", 5);
        var account = F.Eq("_id", owner);
        await accounts.UpdateOneAsync(account, U.SetOnInsert("Entries", new BsonArray()), new UpdateOptions { IsUpsert = true });
        if (limit > 0)
        {
            var updated = await accounts.UpdateOneAsync(account & F.Exists($"Entries.{limit - 1}", false) &
                F.Ne("Entries.Id", entry["Id"]), U.Push("Entries", entry));
            if (updated.ModifiedCount > 0 || await accounts.Find(account & F.Eq("Entries.Id", entry["Id"])).AnyAsync()) return;
        }
        new RpcError(400, "AICOMPOSE_TONES_TOO_MANY").ThrowRpcError();
    }

    public async Task<IBool> SaveAsync(IRequestInput input, IInputAiComposeTone reference, bool remove)
    {
        var tone = await ResolveAsync(input, reference);
        if (tone["Owner"].ToInt64() == input.UserId) new RpcError(400, "AICOMPOSE_TONE_CREATOR").ThrowRpcError();
        if (remove)
            await accounts.UpdateOneAsync(F.Eq("_id", input.UserId), U.PullFilter("Entries", F.Eq("Id", tone["Id"])));
        else
            await AddAsync(input.UserId, new BsonDocument("Id", tone["Id"]));
        await NotifyAsync((await ViewersAsync(tone["Id"])).Append(input.UserId));
        return new TBoolTrue();
    }

    public async Task<IAiComposeTone> UpdateAsync(IRequestInput input, RequestUpdateTone request)
    {
        Validate(request.Title, request.Prompt);
        var tone = await ResolveAsync(input, request.Tone);
        if (tone["Owner"].ToInt64() != input.UserId) Invalid.ThrowRpcError();
        var updates = new List<UpdateDefinition<BsonDocument>>();
        if (request.Title != null) updates.Add(U.Set("Entries.$.Title", request.Title));
        if (request.Prompt != null) updates.Add(U.Set("Entries.$.Prompt", request.Prompt));
        if (request.EmojiId is { } icon) updates.Add(U.Set("Entries.$.EmojiId", icon));
        if (request.DisplayAuthor is { } display) updates.Add(U.Set("Entries.$.DisplayAuthor", display));
        if (updates.Count == 0) new RpcError(400, "AICOMPOSE_CHANGES_EMPTY").ThrowRpcError();
        var result = await accounts.UpdateOneAsync(F.Eq("_id", input.UserId) & F.Eq("Entries.Id", tone["Id"]), U.Combine(updates));
        if (result.MatchedCount == 0) Invalid.ThrowRpcError();
        if (result.ModifiedCount == 0) new RpcError(400, "AICOMPOSE_CHANGES_EMPTY").ThrowRpcError();
        await NotifyAsync(await ViewersAsync(tone["Id"]));
        return ((TTones)await GetAsync(input, request.Tone, 0)).Tones.Single();
    }

    public async Task<IBool> DeleteAsync(IRequestInput input, IInputAiComposeTone reference)
    {
        var tone = await ResolveAsync(input, reference);
        if (tone["Owner"].ToInt64() != input.UserId) Invalid.ThrowRpcError();
        var viewers = await ViewersAsync(tone["Id"]);
        await accounts.UpdateManyAsync(F.Eq("Entries.Id", tone["Id"]), U.PullFilter("Entries", F.Eq("Id", tone["Id"])));
        await NotifyAsync(viewers);
        return new TBoolTrue();
    }

    private async Task<List<long>> ViewersAsync(BsonValue id) =>
        (await accounts.Find(F.Eq("Entries.Id", id)).Project(Builders<BsonDocument>.Projection.Include("_id"))
            .ToListAsync()).Select(r => r["_id"].ToInt64()).ToList();

    private async Task NotifyAsync(IEnumerable<long> userIds)
    {
        var update = new TUpdateShort { Update = new TUpdateAiComposeTones(), Date = DateTime.UtcNow.ToTimestamp() };
        foreach (var id in userIds.Distinct()) await updates.PushMessageToPeerAsync(id.ToUserPeer(), update);
    }

    public async Task<TAiComposeTone?> PreviewAsync(string slug)
    {
        var match = F.Eq("Slug", slug) & F.Exists("Owner");
        var row = await accounts.Find(F.ElemMatch("Entries", match))
            .Project(Builders<BsonDocument>.Projection.ElemMatch("Entries", match)).FirstOrDefaultAsync();
        return row == null ? null : ToTl(Entries(row).Single(), 0);
    }

    private static readonly string[] Samples =
    [
        "Can we meet tomorrow to talk about the project?",
        "Thanks for your help today. I really appreciate it.",
        "The train is running late, so I will be there in ten minutes."
    ];

    public async Task<IAiComposeToneExample> ExampleAsync(IRequestInput input, IInputAiComposeTone reference, int index)
    {
        if ((uint)index >= Samples.Length) Invalid.ThrowRpcError();
        if (reference is TInputAiComposeToneDefault builtin)
            return await ai.GetDefaultExampleAsync(builtin.Tone, index);
        var prompt = await PromptAsync(input, reference);
        var original = new TTextWithEntities { Text = Samples[index], Entities = [] };
        var key = cache.BuildKey(original.Text, null, "ai-local-tone-example", prompt, true);
        var cached = await cache.GetAsync(key);
        ITextWithEntities transformed;
        if (cached != null) transformed = new TTextWithEntities { Text = cached.Text, Entities = cached.Entities };
        else
        {
            transformed = (await ai.ComposeAsync(original, new AiEdit(false, false, null, null, prompt))).ResultText;
            await cache.SetAsync(key, new TranslatedText(transformed.Text, transformed.Entities));
        }
        return new TAiComposeToneExample { From = original, To = transformed };
    }
}
