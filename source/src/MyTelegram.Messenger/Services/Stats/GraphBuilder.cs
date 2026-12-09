using System.Text.Json;
using System.Text.Json.Nodes;
using MyTelegram.Messenger.Services.Interfaces;

namespace MyTelegram.Messenger.Services.Stats;

/// <summary>
/// The Graph_Builder. Serializes a <see cref="GraphSpec"/> into the Telegram Statistics_Graph_JSON wire
/// format and produces <c>statsGraph</c>/<c>statsGraphError</c> objects. Colors are resolved from a light
/// or dark palette keyed by <see cref="GraphSeries.ColorKey"/>.
/// </summary>
/// <remarks>
/// A graph whose every series is entirely zero is likewise emitted as a <c>statsGraphError</c>: it would
/// render as an empty card. A multi-series <see cref="GraphKind.Line"/> graph additionally rejects any
/// single series without a positive value, because <c>DoubleLinearChartData</c> scales each series against
/// the largest one's maximum and a zero maximum divides by zero (<c>ArithmeticException</c>, which takes
/// down the whole statistics screen).
///
/// Wire format (verified against the reference clients — DrKLO <c>ChartData</c>, telegram-tt/tweb chart
/// parsers, tdlib):
/// <code>
/// {
///   "columns": [ ["x", t0, t1, ...], ["y0", v0, v1, ...], ... ],
///   "types":   { "x": "x", "y0": "line", ... },
///   "names":   { "y0": "Series 0", ... },
///   "colors":  { "y0": "#RRGGBB", ... }
/// }
/// </code>
/// The first column id is always <c>"x"</c> with Unix-millisecond timestamps in strictly ascending order,
/// followed by one array per data series. Client chart parsers (DrKLO <c>ChartData.measure</c>,
/// <c>StackBarChartData</c>) require at least 2 x points and at least one aligned data column and crash
/// otherwise, so <see cref="BuildInlineAsync"/> emits a <c>statsGraphError</c> for any spec with fewer
/// than 2 x points, no data series, or a series whose length differs from the x axis.
/// <see cref="SerializeGraphJson"/> itself stays total: it serializes any well-formed spec verbatim.
/// </remarks>
public sealed class GraphBuilder(IAsyncGraphStore asyncGraphStore) : IGraphBuilder, ISingletonDependency
{
    /// <summary>
    /// Palette keyed by <see cref="GraphSeries.ColorKey"/>, in the wire form real Telegram uses:
    /// <c>NAME#RRGGBB</c>. The client parses the payload with <c>Pattern.compile("(.*)(#.*)")</c> and turns
    /// the name into the theme key <c>statisticChartLine_&lt;name lowercased&gt;</c>, falling back to the
    /// literal hex for the raw color — so a bare <c>#RRGGBB</c> still draws, but loses theme awareness
    /// (notably the dark-theme variants the client picks per key). Values verified against
    /// <c>stats.getBroadcastStats</c> on production.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> Palette =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["primary"] = "BLUE#007AFF",
            ["secondary"] = "LIGHTBLUE#5AC8FA",
            ["tertiary"] = "LIGHTGREEN#7ED321",
            ["quaternary"] = "ORANGE#FF9500",
            ["quinary"] = "GREEN#34C759",
            ["senary"] = "RED#FF3B30",
            ["septenary"] = "INDIGO#5E5CE6",
            ["golden"] = "GOLDEN#FFCC00",
            ["joined"] = "GREEN#34C759",
            ["left"] = "RED#FF3B30",
            ["default"] = "BLUE#007AFF"
        };

    /// <summary>
    /// Category palette in the order real Telegram assigns it to the series of a breakdown graph
    /// (languages, views-by-source, new-followers-by-source).
    /// </summary>
    public static readonly IReadOnlyList<string> CategoryColorKeys =
        ["primary", "secondary", "tertiary", "quaternary", "quinary", "senary", "septenary"];

    /// <summary>
    /// Kept for compatibility with callers that still ask for a themed palette; real Telegram serves the
    /// same <c>NAME#RRGGBB</c> strings regardless of the <c>dark</c> flag and lets the client resolve the
    /// theme variant from the name.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> LightPalette = Palette;

    /// <inheritdoc cref="LightPalette"/>
    public static readonly IReadOnlyDictionary<string, string> DarkPalette = Palette;

    private const string DefaultColorKey = "default";

    /// <summary>User-visible text shown in the chart slot when a graph has too little data to render.</summary>
    private const string NoDataError = "Not enough data to display this graph.";

    public async Task<IStatsGraph> BuildInlineAsync(GraphSpec spec, bool dark, string snapshotId, int nowUnix)
    {
        try
        {
            // Client chart parsers construct the chart before validating it and crash on x.length < 2,
            // zero data columns, or columns misaligned with the x axis — never wrap such a spec into a
            // statsGraph.
            var xCount = spec?.XAxisMillis?.Count ?? 0;
            if (xCount < 2
                || spec!.Series is not { Count: > 0 }
                || spec.Series.Any(s => s?.Values is null || s.Values.Count != xCount))
            {
                return new TStatsGraphError { Error = NoDataError };
            }

            // An all-zero graph carries no information: clients render an empty card.
            if (spec.Series.All(s => s.Values.All(v => v == 0)))
            {
                return new TStatsGraphError { Error = NoDataError };
            }

            // A multi-series paired-scale line graph is rendered by DoubleLinearChartData (graph type 1 —
            // the views+shares, IV interactions, story interactions, and actions pairs), which scales each
            // series against the largest one: linesK[i] = max / series.maxValue. The client's maxValue
            // starts at 0 and only grows on positive samples, so emitting a series whose values are all
            // <= 0 would leave maxValue == 0 and divide by zero (ArithmeticException).
            //
            // Rather than discarding the whole graph when e.g. views > 0 and shares == 0, filter out any
            // non-positive series so the remaining positive series still renders safely (with y_scaled set
            // to false when only one series survives). If no series has a positive value, emit "no data".
            var effectiveSpec = spec;
            if (IsMultiSeriesLine(spec)
                && spec.Series.Any(s => s.Values.All(v => v <= 0)))
            {
                var positiveSeries = spec.Series.Where(s => s.Values.Any(v => v > 0)).ToList();
                if (positiveSeries.Count == 0)
                {
                    return new TStatsGraphError { Error = NoDataError };
                }

                effectiveSpec = spec with
                {
                    Series = positiveSeries,
                    PairedScale = positiveSeries.Count > 1
                };
            }

            var json = SerializeGraphJson(effectiveSpec, dark);
            var graph = new TStatsGraph
            {
                Json = new TDataJSON { Data = json }
            };

            // When the spec has an associated zoomed series, register it in the Async_Graph_Store and
            // carry the returned (non-empty) token as zoom_token; otherwise leave zoom_token unset
            // (Requirement 8.5). The token resolves to the zoomed series when supplied with its zoom x.
            if (effectiveSpec.Zoom != null)
            {
                graph.ZoomToken = await asyncGraphStore.IssueTokenAsync(effectiveSpec, snapshotId, dark, effectiveSpec.Zoom, nowUnix);
            }

            return graph;
        }
        catch (Exception ex)
        {
            return new TStatsGraphError { Error = "STATS_GRAPH_SERIALIZE_FAILED: " + ex.Message };
        }
    }

    public async Task<IStatsGraph> BuildAsyncPlaceholderAsync(GraphSpec spec, bool dark, string snapshotId, int nowUnix)
    {
        ArgumentNullException.ThrowIfNull(spec);

        // Register the spec (with any zoomed series) and return a statsGraphAsync carrying the opaque,
        // non-empty token issued by the Async_Graph_Store (Requirements 8.5, 9.1).
        var token = await asyncGraphStore.IssueTokenAsync(spec, snapshotId, dark, spec.Zoom, nowUnix);
        return new TStatsGraphAsync { Token = token };
    }

    public string SerializeGraphJson(GraphSpec spec, bool dark)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(spec.XAxisMillis);
        ArgumentNullException.ThrowIfNull(spec.Series);

        var columns = new JsonArray();

        // First column is always the x axis: ["x", t0, t1, ...].
        var xColumn = new JsonArray { (JsonNode)"x" };
        foreach (var millis in spec.XAxisMillis)
        {
            xColumn.Add(millis);
        }

        columns.Add(xColumn);

        var types = new JsonObject { ["x"] = "x" };
        var names = new JsonObject();
        var colors = new JsonObject();

        var typeName = KindToType(spec.Kind);

        foreach (var series in spec.Series)
        {
            ArgumentNullException.ThrowIfNull(series);
            ArgumentNullException.ThrowIfNull(series.Values);

            var column = new JsonArray { (JsonNode)series.Id };
            foreach (var value in series.Values)
            {
                column.Add(value);
            }

            columns.Add(column);
            types[series.Id] = typeName;
            names[series.Id] = series.Name;
            colors[series.Id] = ResolveColor(series.ColorKey, dark);
        }

        var root = new JsonObject
        {
            ["title"] = "",
            ["columns"] = columns,
            ["types"] = types,
            ["names"] = names,
            ["colors"] = colors,
            // Real Telegram always sends these; the Android parser tolerates their absence but the
            // web/desktop chart code and the subchart (range selector) rely on them, so mirror the
            // production payload rather than emitting the bare minimum.
            ["hidden"] = new JsonArray(),
            ["subchart"] = BuildSubchart(spec.XAxisMillis, spec.ShowSubchart),
            ["strokeWidth"] = 2,
            ["xTickFormatter"] = spec.XTickFormatter ?? "statsFormat('day')",
            ["xTooltipFormatter"] = spec.XTooltipFormatter ?? "statsTooltipFormat('day')",
            ["xRangeFormatter"] = "null",
            ["yTickFormatter"] = spec.YTickFormatter ?? "null",
            ["yTooltipFormatter"] = spec.YTooltipFormatter ?? "statsFormatTooltipValue",
            ["tooltipSort"] = null,
            ["stacked"] = spec.Kind == GraphKind.StackedBar,
            // Two series on different scales are drawn against independent y axes (views vs shares).
            ["y_scaled"] = IsMultiSeriesLine(spec),
        };

        return root.ToJsonString();
    }

    /// <summary>
    /// True for a graph the clients render with <c>DoubleLinearChartData</c> (graph type 1), which scales
    /// each series against the largest one. Driven by <see cref="GraphSpec.PairedScale"/> rather than the
    /// series type, because a two-series line chart can also be read as plain <c>ChartData</c>
    /// (<c>followers_graph</c>), where a zero series is harmless.
    /// </summary>
    private static bool IsMultiSeriesLine(GraphSpec spec) =>
        spec.PairedScale && spec.Series.Count > 1;

    /// <summary>
    /// Builds the <c>subchart</c> block (the range selector under the chart). Real Telegram shows it and
    /// defaults the zoom to roughly the last month of the axis, which is what the clients open on.
    /// </summary>
    private static JsonObject BuildSubchart(IReadOnlyList<long> xAxisMillis, bool show = true)
    {
        var subchart = new JsonObject { ["show"] = show };
        if (xAxisMillis.Count == 0)
        {
            return subchart;
        }

        const long defaultZoomDays = 30;
        const long millisPerDay = 86_400_000L;

        var last = xAxisMillis[^1];
        var first = xAxisMillis[0];
        var from = Math.Max(first, last - defaultZoomDays * millisPerDay);

        subchart["defaultZoom"] = new JsonArray { from, last };
        return subchart;
    }

    public GraphSpec? ParseGraphJson(string json)
    {
        if (string.IsNullOrEmpty(json))
        {
            return null;
        }

        try
        {
            if (JsonNode.Parse(json) is not JsonObject root)
            {
                return null;
            }

            if (root["columns"] is not JsonArray columns || columns.Count == 0)
            {
                return null;
            }

            var types = root["types"] as JsonObject;
            var names = root["names"] as JsonObject;
            var colors = root["colors"] as JsonObject;

            // First column must be the x axis.
            if (columns[0] is not JsonArray xColumn
                || xColumn.Count == 0
                || xColumn[0]?.GetValue<string>() != "x")
            {
                return null;
            }

            var xAxis = new List<long>(xColumn.Count - 1);
            for (var i = 1; i < xColumn.Count; i++)
            {
                xAxis.Add(xColumn[i]!.GetValue<long>());
            }

            var series = new List<GraphSeries>(columns.Count - 1);
            var kind = GraphKind.Line;
            var kindResolved = false;

            for (var c = 1; c < columns.Count; c++)
            {
                if (columns[c] is not JsonArray column || column.Count == 0)
                {
                    return null;
                }

                var id = column[0]?.GetValue<string>();
                if (id is null)
                {
                    return null;
                }

                var values = new List<long>(column.Count - 1);
                for (var i = 1; i < column.Count; i++)
                {
                    values.Add(column[i]!.GetValue<long>());
                }

                if (!kindResolved)
                {
                    kind = TypeToKind(types?[id]?.GetValue<string>());
                    kindResolved = true;
                }

                var name = names?[id]?.GetValue<string>() ?? id;
                var colorKey = colors?[id]?.GetValue<string>() ?? DefaultColorKey;

                series.Add(new GraphSeries(id, name, colorKey, values));
            }

            return new GraphSpec(kind, xAxis, series);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Resolves a <see cref="GraphSeries.ColorKey"/> to a wire color. A value that already carries a hex
    /// color — either bare (<c>#RRGGBB</c>) or in Telegram's <c>NAME#RRGGBB</c> form, e.g. produced by a
    /// previous serialization and fed back through <see cref="ParseGraphJson"/> — is returned unchanged so
    /// the JSON round-trips; otherwise the palette entry for the key is used, falling back to the palette's
    /// <c>default</c> entry for unknown keys.
    /// </summary>
    private static string ResolveColor(string colorKey, bool dark)
    {
        if (!string.IsNullOrEmpty(colorKey) && CarriesHexColor(colorKey))
        {
            return colorKey;
        }

        if (!string.IsNullOrEmpty(colorKey) && Palette.TryGetValue(colorKey, out var color))
        {
            return color;
        }

        return Palette[DefaultColorKey];
    }

    /// <summary>
    /// True when the value already carries a literal color: either a bare <c>#RRGGBB</c>/<c>#RGB</c> or
    /// Telegram's <c>NAME#RRGGBB</c> form.
    /// </summary>
    private static bool CarriesHexColor(string value)
    {
        var hash = value.IndexOf('#');
        return hash >= 0 && IsHexColor(value[hash..]);
    }

    private static bool IsHexColor(string value)
    {
        if (value.Length is not (4 or 7) || value[0] != '#')
        {
            return false;
        }

        for (var i = 1; i < value.Length; i++)
        {
            var ch = value[i];
            var isHex = ch is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F';
            if (!isHex)
            {
                return false;
            }
        }

        return true;
    }

    private static string KindToType(GraphKind kind) => kind switch
    {
        GraphKind.Line => "line",
        GraphKind.Bar => "bar",
        GraphKind.StackedBar => "bar",
        GraphKind.Area => "area",
        GraphKind.Step => "step",
        GraphKind.Pie => "line",
        _ => "line"
    };

    private static GraphKind TypeToKind(string? type) => type switch
    {
        "line" => GraphKind.Line,
        "bar" => GraphKind.Bar,
        "area" => GraphKind.Area,
        "step" => GraphKind.Step,
        _ => GraphKind.Line
    };
}
