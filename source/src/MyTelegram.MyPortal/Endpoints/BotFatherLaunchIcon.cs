using System.Xml;
using System.Xml.Linq;
using MyTelegram.Core;

namespace MyTelegram.MyPortal.Endpoints;

internal static partial class BotFatherEndpoints
{
    internal static string? ReadIcon(Stream input)
    {
        try
        {
            using var reader = XmlReader.Create(input, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 102400
            });
            var svg = XElement.Load(reader);
            var ns = svg.Name.Namespace;
            if (ns.NamespaceName is not ("" or "http://www.w3.org/2000/svg") || svg.Name != ns + "svg" ||
                svg.Elements().ToArray() is not [var path] || path.Name != ns + "path" || path.HasElements ||
                svg.Attribute("transform") != null || path.Attribute("transform") != null) return null;
            if (svg.Attribute("viewBox") is { } box)
            {
                if (box.Value.Split([' ', ',', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries)
                    is not ["0", "0", "512", "512"]) return null;
            }
            else if ((string?)svg.Attribute("width") != "512" || (string?)svg.Attribute("height") != "512") return null;
            return BotLaunchIcon.Normalize((string?)path.Attribute("d"));
        }
        catch (XmlException) { return null; }
    }

    private static IResult LaunchIconPreview(Stream input)
    {
        if (ReadIcon(input) is not { } path) return WebError("Use a 512x512 SVG with a single path.");
        XNamespace ns = "http://www.w3.org/2000/svg";
        var svg = new XElement(ns + "svg", new XAttribute("width", 80), new XAttribute("height", 80),
            new XAttribute("viewBox", "0 0 512 512"), new XElement(ns + "path", new XAttribute("fill", "currentColor"), new XAttribute("d", path)));
        return Results.Ok(new { ok = true, path, svg = svg.ToString(SaveOptions.DisableFormatting) });
    }
}
