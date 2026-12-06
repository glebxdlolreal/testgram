using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using MyTelegram.Messenger.Services.Hashing;
using MyTelegram.Messenger.Services.Impl;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Schema;
using Shouldly;

namespace MyTelegram.Messenger.Tests.SavedMessages;

public class SavedReactionTagHashTests
{
    [Fact]
    public void RemoveEmojiSelectors_strips_FE0F_variation_selector()
    {
        SavedReactionTagAppService.RemoveEmojiSelectors("❤️").ShouldBe("❤");
        SavedReactionTagAppService.RemoveEmojiSelectors("❤").ShouldBe("❤");
        SavedReactionTagAppService.RemoveEmojiSelectors("👍").ShouldBe("👍");
        SavedReactionTagAppService.GetCanonicalKey(new TReactionEmoji { Emoticon = "❤️" })
            .ShouldBe(SavedReactionTagAppService.GetCanonicalKey(new TReactionEmoji { Emoticon = "❤" }));
    }

    [Fact]
    public void ComputeTagsHash_matches_official_spec_and_TDLib_algorithm()
    {
        var heartWithSelector = new TReactionEmoji { Emoticon = "❤️" };
        var heartWithoutSelector = new TReactionEmoji { Emoticon = "❤" };
        var customEmoji = new TReactionCustomEmoji { DocumentId = 5368324170671202286L };

        var tagsA = new List<SavedReactionTagItem>
        {
            new(heartWithSelector, "Work", 5),
            new(customEmoji, null, 2)
        };
        var tagsB = new List<SavedReactionTagItem>
        {
            new(heartWithoutSelector, "Work", 5),
            new(customEmoji, null, 2)
        };

        var hashA = SavedReactionTagAppService.ComputeTagsHashStatic(tagsA);
        var hashB = SavedReactionTagAppService.ComputeTagsHashStatic(tagsB);
        hashA.ShouldBe(hashB);

        // Manually compute expected hash per https://corefork.telegram.org/api/saved-messages#tags
        static ulong Md5Be64(string s)
        {
            var digest = MD5.HashData(Encoding.UTF8.GetBytes(s));
            return BinaryPrimitives.ReadUInt64BigEndian(digest.AsSpan(0, 8));
        }

        ulong acc = 0;
        acc = VectorHashHelper.Mix(acc, (long)Md5Be64("❤"));
        acc = VectorHashHelper.Mix(acc, (long)Md5Be64("Work"));
        acc = VectorHashHelper.Mix(acc, 5L);
        acc = VectorHashHelper.Mix(acc, 5368324170671202286L);
        // Title == null MUST NOT push 0 into accumulator!
        acc = VectorHashHelper.Mix(acc, 2L);

        hashA.ShouldBe((long)acc);
    }

    [Fact]
    public void SortTags_orders_by_count_desc_then_unsigned_reaction_hash_desc()
    {
        // Pick two custom emoji IDs where one has bit 63 set (negative as signed long, larger as ulong)
        // or distinct ulong hashes to verify unsigned ordering.
        var low = new TReactionCustomEmoji { DocumentId = 100L };
        var high = new TReactionCustomEmoji { DocumentId = 500L };
        var mostUsed = new TReactionEmoji { Emoticon = "🔥" };

        var sorted = SavedReactionTagAppService.SortTags([
            new SavedReactionTagItem(low, null, 3),
            new SavedReactionTagItem(high, null, 3),
            new SavedReactionTagItem(mostUsed, "Hot", 10)
        ]);

        sorted[0].Reaction.ShouldBe(mostUsed);
        sorted[1].Reaction.ShouldBe(high);
        sorted[2].Reaction.ShouldBe(low);
    }

    [Fact]
    public void ComputeDefaultTagReactionsHash_matches_TDLib_get_reaction_types_hash()
    {
        var reactions = new List<IReaction>
        {
            new TReactionEmoji { Emoticon = "❤️" },
            new TReactionEmoji { Emoticon = "👍" },
            new TReactionCustomEmoji { DocumentId = 5368324170671202286L }
        };

        var actual = SavedReactionTagAppService.ComputeDefaultTagReactionsHashStatic(reactions);

        ulong acc = 0;
        foreach (var r in reactions)
        {
            if (r is TReactionCustomEmoji c)
            {
                var id = (ulong)c.DocumentId;
                acc = VectorHashHelper.Mix(acc, (long)(id >> 32));
                acc = VectorHashHelper.Mix(acc, (long)(id & 0xFFFFFFFFUL));
            }
            else if (r is TReactionEmoji e)
            {
                var norm = e.Emoticon.Replace("\uFE0F", "");
                var md5 = MD5.HashData(Encoding.UTF8.GetBytes(norm));
                int signed32 = BinaryPrimitives.ReadInt32BigEndian(md5.AsSpan(0, 4));
                acc = VectorHashHelper.Mix(acc, 0L);
                acc = VectorHashHelper.Mix(acc, signed32);
            }
        }

        actual.ShouldBe((long)acc);
    }

    [Fact]
    public void CleanTitle_and_CountRunes_handle_emoji_and_control_characters()
    {
        SavedReactionTagAppService.CleanTitle("  \n\t ").ShouldBeNull();
        SavedReactionTagAppService.CleanTitle("Work\nNotes").ShouldBe("Work Notes");

        // 12 surrogate-pair emojis => 24 UTF-16 chars, exactly 12 Unicode runes.
        var twelveEmojis = string.Concat(Enumerable.Repeat("😀", 12));
        twelveEmojis.Length.ShouldBe(24);
        SavedReactionTagAppService.CountRunes(twelveEmojis).ShouldBe(12);

        var thirteenEmojis = string.Concat(Enumerable.Repeat("😀", 13));
        SavedReactionTagAppService.CountRunes(thirteenEmojis).ShouldBe(13);
    }
}
