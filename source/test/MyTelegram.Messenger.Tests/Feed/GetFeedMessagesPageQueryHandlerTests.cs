using System.Linq.Expressions;
using EventFlow.ReadStores;
using MyTelegram.EventFlow.ReadStores;
using MyTelegram.Queries;
using MyTelegram.QueryHandlers.MongoDB.Messaging;
using MyTelegram.ReadModel.MongoDB;

namespace MyTelegram.Messenger.Tests.Feed;

public sealed class GetFeedMessagesPageQueryHandlerTests
{
    [Fact]
    public async Task Cursor_and_add_offset_preserve_global_feed_order()
    {
        var posts = new[]
        {
            Post(10, 1, 100),
            Post(10, 2, 90),
            Post(20, 1, 100),
            Post(20, 2, 80)
        };
        var handler = new GetFeedMessagesPageQueryHandler(new MessageStore(posts));

        var page = await handler.ExecuteQueryAsync(new GetFeedMessagesPageQuery(
            [10, 20], null, null, new FeedCursor(100, 20, 1), 0, 10), CancellationToken.None);
        Assert.Equal([(10L, 1), (10L, 2), (20L, 2)], page.Select(post => (post.OwnerPeerId, post.MessageId)));

        var shiftedOlder = await handler.ExecuteQueryAsync(new GetFeedMessagesPageQuery(
            [10, 20], null, null, new FeedCursor(100, 10, 1), 1, 10), CancellationToken.None);
        Assert.Equal([(20L, 2)], shiftedOlder.Select(post => (post.OwnerPeerId, post.MessageId)));

        var shiftedNewer = await handler.ExecuteQueryAsync(new GetFeedMessagesPageQuery(
            [10, 20], null, null, new FeedCursor(90, 10, 2), -2, 3), CancellationToken.None);
        Assert.Equal([(10L, 1), (10L, 2), (20L, 2)],
            shiftedNewer.Select(post => (post.OwnerPeerId, post.MessageId)));
    }

    private static MessageReadModel Post(long peerId, int messageId, int date)
    {
        var post = new MessageReadModel();
        Set(post, nameof(MessageReadModel.OwnerPeerId), peerId);
        Set(post, nameof(MessageReadModel.MessageId), messageId);
        Set(post, nameof(MessageReadModel.Date), date);
        Set(post, nameof(MessageReadModel.Post), true);
        Set(post, nameof(MessageReadModel.ToPeerType), PeerType.Channel);
        Set(post, nameof(MessageReadModel.IsQuickReplyMessage), false);
        return post;
    }

    private static void Set<T>(T target, string name, object value)
    {
        for (var type = typeof(T); type != null; type = type.BaseType)
        {
            var property = type.GetProperty(name, System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic |
                System.Reflection.BindingFlags.DeclaredOnly);
            if (property?.SetMethod != null)
            {
                property.SetValue(target, value);
                return;
            }
        }

        throw new InvalidOperationException($"Writable property '{name}' not found.");
    }

    private sealed class MessageStore(IReadOnlyCollection<MessageReadModel> posts)
        : IQueryOnlyReadModelStore<MessageReadModel>
    {
        public IQueryable<MessageReadModel> GetAll() => posts.AsQueryable();

        public Task<IReadOnlyCollection<MessageReadModel>> FindAsync(
            Expression<Func<MessageReadModel, bool>> filter, int skip = 0, int limit = 0,
            SortOptions<MessageReadModel>? sort = null, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyCollection<MessageReadModel>>(
                Apply(posts.Where(filter.Compile()), skip, limit, sort).ToArray());

        public Task<IReadOnlyCollection<TResult>> FindAsync<TResult>(
            Expression<Func<MessageReadModel, bool>> filter,
            Expression<Func<MessageReadModel, TResult>> createResult, int skip = 0, int limit = 0,
            SortOptions<MessageReadModel>? sort = null, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyCollection<TResult>>(
                Apply(posts.Where(filter.Compile()), skip, limit, sort).Select(createResult.Compile()).ToArray());

        public Task<MessageReadModel?> FirstOrDefaultAsync(Expression<Func<MessageReadModel, bool>> filter,
            CancellationToken cancellationToken = default)
            => Task.FromResult(posts.FirstOrDefault(filter.Compile()));

        public Task<TResult?> FirstOrDefaultAsync<TResult>(Expression<Func<MessageReadModel, bool>> filter,
            Expression<Func<MessageReadModel, TResult>> createResult, SortOptions<MessageReadModel>? sort = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(Apply(posts.Where(filter.Compile()), 0, 1, sort)
                .Select(createResult.Compile()).FirstOrDefault());

        public Task<long> CountAsync(Expression<Func<MessageReadModel, bool>> filter,
            CancellationToken cancellationToken = default)
            => Task.FromResult(posts.LongCount(filter.Compile()));

        public Task<List<TResult>> GroupByAsync<TKey, TResult>(
            Expression<Func<MessageReadModel, bool>>? filter,
            Expression<Func<MessageReadModel, TKey>> keySelector,
            Expression<Func<IGrouping<TKey, MessageReadModel>, TResult>> resultSelector)
            => Task.FromResult((filter == null ? posts.AsEnumerable() : posts.Where(filter.Compile()))
                .GroupBy(keySelector.Compile()).Select(resultSelector.Compile()).ToList());

        private static IEnumerable<MessageReadModel> Apply(IEnumerable<MessageReadModel> source, int skip, int limit,
            SortOptions<MessageReadModel>? sort)
        {
            IOrderedEnumerable<MessageReadModel>? ordered = null;
            foreach (var option in sort?.GetAll() ?? [])
            {
                var selector = option.Sort.Compile();
                ordered = ordered == null
                    ? option.SortType == SortType.Ascending
                        ? source.OrderBy(selector)
                        : source.OrderByDescending(selector)
                    : option.SortType == SortType.Ascending
                        ? ordered.ThenBy(selector)
                        : ordered.ThenByDescending(selector);
            }

            var result = (IEnumerable<MessageReadModel>?)ordered ?? source;
            if (skip > 0) result = result.Skip(skip);
            if (limit > 0) result = result.Take(limit);
            return result;
        }
    }
}
