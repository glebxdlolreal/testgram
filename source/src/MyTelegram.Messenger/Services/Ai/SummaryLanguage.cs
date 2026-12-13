using LanguageDetection;

namespace MyTelegram.Messenger.Services.Ai;

internal static class SummaryLanguage
{
    private static readonly Lazy<LanguageDetector> Model = new(() =>
    {
        var detector = new LanguageDetector();
        detector.AddAllLanguages();
        return detector;
    });
    // ISO 639-3 names used by the detector's built-in profiles. Invariant globalization
    // builds do not ship ICU culture metadata.
    private static readonly IReadOnlyDictionary<string, string> IsoCodes = new Dictionary<string, string>
    {
        ["afr"]="af", ["ara"]="ar", ["ben"]="bn", ["bul"]="bg", ["cat"]="ca", ["ces"]="cs",
        ["cym"]="cy", ["dan"]="da", ["deu"]="de", ["ell"]="el", ["eng"]="en", ["est"]="et",
        ["fas"]="fa", ["fin"]="fi", ["fra"]="fr", ["guj"]="gu", ["heb"]="he", ["hin"]="hi",
        ["hrv"]="hr", ["hun"]="hu", ["ind"]="id", ["ita"]="it", ["jpn"]="ja", ["kan"]="kn",
        ["kor"]="ko", ["lav"]="lv", ["lit"]="lt", ["mal"]="ml", ["mar"]="mr", ["mkd"]="mk",
        ["nep"]="ne", ["nld"]="nl", ["nor"]="no", ["nob"]="nb", ["pan"]="pa", ["pol"]="pl",
        ["por"]="pt", ["ron"]="ro", ["rus"]="ru", ["slk"]="sk", ["slv"]="sl", ["som"]="so",
        ["spa"]="es", ["sqi"]="sq", ["srp"]="sr", ["swa"]="sw", ["swe"]="sv", ["tam"]="ta",
        ["tel"]="te", ["tgl"]="tl", ["tha"]="th", ["tur"]="tr", ["ukr"]="uk", ["urd"]="ur",
        ["vie"]="vi", ["zho"]="zh", ["cmn"]="zh"
    };

    internal static string? Detect(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || !text.Any(char.IsLetter)) return null;
        var model = Model.Value;
        lock (model)
        {
            var code = model.Detect(text.Length > 2000 ? text[..2000] : text);
            return code == null ? null : IsoCodes.GetValueOrDefault(code, code);
        }
    }

    // Limit the UI hint to substantial text. Direct RPCs can also summarize a short message.
    internal static string? Hint(string text) => text?.Length >= 160 ? Detect(text) : null;
}
