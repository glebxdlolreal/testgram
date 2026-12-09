using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;

namespace MyTelegram.EventBus;

public class EventBusSubscriptionInfo
{
    public Dictionary<string, Type> EventTypes { get; } = [];
    public HashSet<string> RawDataHandledEventTypes { get; } = [];

    private readonly ConcurrentDictionary<Type, List<Func<object, IServiceProvider, Task>>> _handlers = new();
    public void Register<TEvent>() where TEvent : class
    {
        var eventType = typeof(TEvent);
        var handler = new Func<object, IServiceProvider, Task>(async (obj, sp) =>
        {
            // Resolve from the root provider rather than a short-lived scope: event handlers
            // frequently enqueue commands/work (e.g. EventFlow ICommandBus, MessageQueueProcessor)
            // that outlive HandleEventAsync; disposing a scope on return triggers ObjectDisposedException.
            var typedHandlers = sp.GetKeyedServices<IEventHandler<TEvent>>(typeof(TEvent));
            foreach (var eventHandler in typedHandlers)
            {
                await eventHandler.HandleEventAsync((TEvent)obj).ConfigureAwait(false);
            }
        });
        _handlers.AddOrUpdate(eventType, _ => [handler], (_, list) =>
        {
            // Keep one dispatcher per TEvent since GetKeyedServices fans out to all registered handlers.
            return list;
        });
    }

    public void Register<TEvent, THandler>()
        where TEvent : class
        where THandler : class, IEventHandler<TEvent>
    {
        var eventType = typeof(TEvent);
        var handlerKey = typeof(THandler);
        var handler = new Func<object, IServiceProvider, Task>((obj, sp) =>
        {
            var resolved = sp.GetRequiredKeyedService<IEventHandler<TEvent>>(handlerKey);
            return resolved.HandleEventAsync((TEvent)obj);
        });
        _handlers.AddOrUpdate(eventType, _ => [handler], (_, list) =>
        {
            list.Add(handler);
            return list;
        });
    }

    public bool TryGetHandlers(Type eventType, out List<Func<object, IServiceProvider, Task>>? handlers)
    {
        return _handlers.TryGetValue(eventType, out handlers);
    }
}