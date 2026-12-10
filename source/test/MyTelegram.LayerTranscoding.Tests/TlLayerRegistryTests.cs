namespace MyTelegram.LayerTranscoding.Tests;

public sealed class TlLayerRegistryTests
{
    private static readonly TlLayerRegistry Registry = new();

    [Fact]
    public void Registry_LoadsAll189Layers_FromLayer2ToLayer237()
    {
        Registry.CanonicalLayer.ShouldBe(237);
        Registry.MinSupportedLayer.ShouldBe(2);
        Registry.MaxSupportedLayer.ShouldBe(237);
        Registry.ExactLayers.Count.ShouldBe(189);
        Registry.ExactLayers[0].ShouldBe(2);
        Registry.ExactLayers[^1].ShouldBe(237);

        // Verify every exact layer parses cleanly and contains core primitives + help.getConfig
        foreach (var layer in Registry.ExactLayers)
        {
            var schema = Registry.GetSchema(layer);
            schema.Layer.ShouldBe(layer);
            schema.TypesByName.Count.ShouldBeGreaterThan(150);
            schema.FunctionsByName.Count.ShouldBeGreaterThan(50);
            schema.TryGetFunction("help.getConfig", out _).ShouldBeTrue($"help.getConfig missing in layer {layer}");
            schema.TryGetType("config", out _).ShouldBeTrue($"config missing in layer {layer}");
        }
    }

    [Theory]
    [InlineData(19, 18)]
    [InlineData(22, 18)]
    [InlineData(24, 23)]
    [InlineData(45, 23)]
    [InlineData(61, 46)]
    [InlineData(69, 68)]
    [InlineData(94, 93)]
    [InlineData(141, 140)]
    [InlineData(157, 156)]
    public void UnpublishedIntermediateLayers_ResolveToNearestPrecedingLayer(int requested, int expectedEffective)
    {
        Registry.IsValidLayer(requested).ShouldBeTrue();
        Registry.ResolveEffectiveLayer(requested).ShouldBe(expectedEffective);
        Registry.GetSchema(requested).Layer.ShouldBe(expectedEffective);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(238)]
    [InlineData(99999)]
    public void OutOfRangeLayers_AreRejectedAsInvalid(int invalidLayer)
    {
        Registry.IsValidLayer(invalidLayer).ShouldBeFalse();
        Should.Throw<ArgumentOutOfRangeException>(() => Registry.ResolveEffectiveLayer(invalidLayer));
    }

    [Fact]
    public void CanonicalServerSchema_MatchesMyTelegramSchemaCoreConstructors()
    {
        var canonical = Registry.CanonicalServerSchema;
        canonical.TryGetById(new TUser().ConstructorId, out _).ShouldBeTrue();
        canonical.TryGetById(new TMessage().ConstructorId, out _).ShouldBeTrue();
        canonical.TryGetById(new TConfig().ConstructorId, out _).ShouldBeTrue();
        canonical.TryGetById(new TDialog().ConstructorId, out _).ShouldBeTrue();
        canonical.TryGetById(new TChannel().ConstructorId, out _).ShouldBeTrue();
        canonical.TryGetById(0xe39a8f03, out var uploadWp).ShouldBeTrue();
        uploadWp!.Name.ShouldBe("account.uploadWallPaper");
        canonical.FunctionsByName["account.uploadWallPaper"].ConstructorId.ShouldBe(0xe39a8f03u);
        canonical.TryGetById(0x55fb0996, out var pch).ShouldBeTrue();
        pch!.Name.ShouldBe("messages.getPersonalChannelHistory");
        canonical.FunctionsByName["messages.getPersonalChannelHistory"].ConstructorId.ShouldBe(0x55fb0996u);
    }
}
