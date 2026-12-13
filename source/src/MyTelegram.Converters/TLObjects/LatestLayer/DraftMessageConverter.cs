namespace MyTelegram.Converters.TLObjects.LatestLayer;

internal sealed class DraftMessageConverter(IObjectMapper objectMapper) : IDraftMessageConverter, ITransientDependency
{
    public int Layer => Layers.LayerLatest;

    public IDraftMessage ToDraftMessage(IDraftReadModel draftReadModel)
    {
        return ToDraftMessage(draftReadModel.Draft);
    }

    public IDraftMessage ToDraftMessage(Draft draft)
    {
        var style = draft.AiStyle.ToTObject<IInputAiComposeStyle>();
        if (draft.StyleOnly) return new TDraftMessageEmpty { Date = draft.Date, AiStyle = style };
        var result = objectMapper.Map<Draft, TDraftMessage>(draft);
        result.RichMessage = draft.RichMessage.ToTObject<IRichMessage>();
        result.AiStyle = style;
        return result;

    }
}