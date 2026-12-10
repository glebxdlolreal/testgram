using System.Diagnostics.CodeAnalysis;
using MyTelegram.Schema.Serializer;

namespace MyTelegram.Schema;

public delegate IObject LegacyTlDeserializer(ref ReadOnlyMemory<byte> buffer);

public static class SerializerObjectMappings
{
    private const uint VectorConstructorId = 0x1cb5c415;
    private static readonly ConcurrentDictionary<Type, Func<IObject>> GenericTypeOfTConstructors = new();
    private static readonly ConcurrentDictionary<uint, Type> TypeMappingDict = new();
    private static readonly ConcurrentDictionary<uint, Func<IObject>> TypeToConstructors = new();
    private static readonly ConcurrentDictionary<uint, LegacyTlDeserializer> LegacyDeserializers = new();

    static SerializerObjectMappings()
    {
        InitTypeMappings();
    }

    public static void CreateConstructIdToTypeMappingsFromAssembly(Assembly tlObjectInThisAssembly)
    {
        var types = tlObjectInThisAssembly.GetTypes();

        foreach (var type in types)
        {
            var attr = type.GetCustomAttribute<TlObjectAttribute>();
            if (attr != null)
            {
                TypeMappingDict.TryAdd(attr.ConstructorId, type);

                // TVector need process using other ways
                if (attr.ConstructorId != VectorConstructorId)
                {
                    TypeToConstructors.TryAdd(attr.ConstructorId,
                        MyReflectionHelper.CompileConstructor<IObject>(type));

                    //TypeToConstructors2.TryAdd(attr.ConstructorId,
                    //    MyReflectionHelper.CompileConstructor<IObject2>(type));
                }
            }
        }
    }

    private static void InitTypeMappings()
    {
        CreateConstructIdToTypeMappingsFromAssembly(typeof(IObject).Assembly);
        RegisterLegacyConstructorAliases();
    }

    /// <summary>
    /// Some persisted blobs (channel admin log events, saved messages, etc.) were
    /// serialized under an older layer constructor id. New layers add fields only
    /// behind unused flag bits, so the legacy payload is bit-compatible with the
    /// current Deserialize routine — we just need to teach the dispatcher to
    /// route the old id to the current type.
    /// </summary>
    private static void RegisterLegacyConstructorAliases()
    {
        // Bit-compatible additive-flag aliases (L221–L236 -> L237).
        // Every alias below has been verified to add only newly-guarded flag/flags2 bits
        // that were never set in older payloads, so the L237 Deserialize reads them verbatim.
        AliasConstructor(0x9cb490e9, typeof(TMessage));                      // L221-222 message
        AliasConstructor(0x3ae56482, typeof(TMessage));                      // L223-236 message
        AliasConstructor(0x1b97dd66, typeof(TMessageReplyHeader));           // L224 messageReplyHeader
        AliasConstructor(0x3bd4b7c2, typeof(TInputReplyToMessage));          // L224 inputReplyToMessage
        AliasConstructor(0xe6c31522, typeof(TMessageActionStarGiftUnique));  // L224 messageActionStarGiftUnique
        AliasConstructor(0x96eaa5eb, typeof(TDraftMessage));                 // L224 draftMessage
        AliasConstructor(0x1b0c841a, typeof(TDraftMessageEmpty));            // L224 draftMessageEmpty
        AliasConstructor(0x1c32b11c, typeof(TChannel));                      // L224 channel
        AliasConstructor(0xe4e0b29d, typeof(TChannelFull));                  // L224 channelFull
        AliasConstructor(0x31774388, typeof(TUser));                         // L224 user
        AliasConstructor(0x06cbe645, typeof(TUserFull));                     // L224 userFull
        AliasConstructor(0xb8425be9, typeof(TPoll));                         // L224 poll
        AliasConstructor(0xf47741f7, typeof(TPeerSettings));                 // L224 peerSettings
        AliasConstructor(0x85f0a9cd, typeof(TStarGiftUnique));               // L224 starGiftUnique
        AliasConstructor(0xcd64636c, typeof(TConnectedBot));                 // L224 connectedBot
        AliasConstructor(0x108d941f, typeof(TUpdateChannelTooLong));         // L224 updateChannelTooLong

        // Non-bit-compatible legacy constructors (replyInlineMarkup, keyboard buttons, bot verification, etc.)
        LegacyTlDeserializers.RegisterAll(RegisterLegacyDeserializer);
    }

    private static void AliasConstructor(uint legacyConstructorId, Type currentType)
    {
        if (TypeMappingDict.ContainsKey(legacyConstructorId)) return;
        TypeMappingDict.TryAdd(legacyConstructorId, currentType);
        TypeToConstructors.TryAdd(legacyConstructorId,
            MyReflectionHelper.CompileConstructor<IObject>(currentType));
    }

    private static void RegisterLegacyDeserializer(uint legacyConstructorId, Type targetType, LegacyTlDeserializer deserializer)
    {
        if (TypeMappingDict.ContainsKey(legacyConstructorId)) return;
        TypeMappingDict.TryAdd(legacyConstructorId, targetType);
        LegacyDeserializers.TryAdd(legacyConstructorId, deserializer);
    }

    public static void TryAddTlObjectFuncToCache(Type typeOfT,
        Func<IObject> func)
    {
        GenericTypeOfTConstructors.TryAdd(typeOfT, func);
    }

    public static bool TryGetTlObject(Type typeOfT,
        [NotNullWhen(true)] out Func<IObject>? func)
    {
        return GenericTypeOfTConstructors.TryGetValue(typeOfT, out func);
    }

    public static bool TryGetTlObject(uint constructorId,
        out Func<IObject>? func)
    {
        return TypeToConstructors.TryGetValue(constructorId, out func);
    }

    public static bool TryGetLegacyDeserializer(uint constructorId,
        [NotNullWhen(true)] out LegacyTlDeserializer? deserializer)
    {
        return LegacyDeserializers.TryGetValue(constructorId, out deserializer);
    }

    public static bool TryGetTlObjectType(uint constructorId, [NotNullWhen(true)] out Type? type)
    {
        return TypeMappingDict.TryGetValue(constructorId, out type);
    }
}
