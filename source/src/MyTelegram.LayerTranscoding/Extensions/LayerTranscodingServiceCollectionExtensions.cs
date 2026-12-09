using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MyTelegram.LayerTranscoding.MtProto;
using MyTelegram.LayerTranscoding.Schema;
using MyTelegram.LayerTranscoding.Transcoding;

namespace MyTelegram.LayerTranscoding.Extensions;

public static class LayerTranscodingServiceCollectionExtensions
{
    public static IServiceCollection AddMyTelegramLayerTranscoding(this IServiceCollection services)
    {
        services.TryAddSingleton<ITlLayerRegistry, TlLayerRegistry>();
        services.TryAddSingleton<Id32Mapper>();
        services.TryAddSingleton<SemanticRuleEngine>();
        services.TryAddSingleton<LayerTranscoder>();
        services.TryAddSingleton<MtProtoEnvelopeCrypto>();
        services.TryAddSingleton<MtProtoLayerProxy>();
        return services;
    }
}
