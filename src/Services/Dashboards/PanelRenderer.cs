/*
 * NodeGuard
 * Copyright (C) 2023  Elenpay
 *
 * This program is free software: you can redistribute it and/or modify
 * it under the terms of the GNU Affero General Public License as published by
 * the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 *
 * This program is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
 * GNU Affero General Public License for more details.
 *
 * You should have received a copy of the GNU Affero General Public License
 * along with this program.  If not, see http://www.gnu.org/licenses/.
 *
 */

using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;

namespace NodeGuard.Services.Dashboards;

/// <summary>
/// Turns a panel's processed frames into a <see cref="PanelView"/>: Grafana's stat, gauge, bar gauge and table
/// logic, and ECharts options mirroring the time series, bar chart, pie chart and XY chart panels.
/// </summary>
public static class PanelRenderer
{
    public static readonly IReadOnlySet<string> SupportedPanelTypes = new HashSet<string>
    {
        "row", "stat", "gauge", "bargauge", "table", "timeseries", "barchart", "piechart", "xychart",
    };

    public static PanelView Render(GrafanaPanel panel, List<DataFrame> frames, DashboardTimeRange range, DisplayContext context,
        Func<string, string> interpolate)
    {
        if (frames.Count == 0 || frames.All(f => f.Fields.Count == 0 || f.Length == 0))
        {
            return new NoDataView();
        }

        return panel.Type switch
        {
            "stat" => Stat(panel, frames, context, interpolate),
            "gauge" => Gauge(panel, frames, context, interpolate),
            "bargauge" => BarGauge(panel, frames, context, interpolate),
            "table" => Table(panel, frames, context),
            "timeseries" => TimeSeries(panel, frames, range, context),
            "barchart" => BarChart(panel, frames, context),
            "piechart" => PieChart(panel, frames, context, interpolate),
            "xychart" => XyChart(panel, frames, context),
            _ => new NoDataView($"Panel type '{panel.Type}' is not supported"),
        };
    }

    // ---------------------------------------------------------------- stat / gauge / bar gauge

    private static PanelView Stat(GrafanaPanel panel, List<DataFrame> frames, DisplayContext context, Func<string, string> interpolate)
    {
        var items = FieldDisplayValues.Get(frames, panel.Options["reduceOptions"] as JsonObject, panel.Overrides, context, interpolate);
        if (items.Count == 0) return new NoDataView();
        var textMode = Json.String(panel.Options["textMode"]) ?? "auto";
        var showTitles = textMode switch
        {
            "value_and_name" or "name" => true,
            "value" or "none" => false,
            _ => items.Count > 1,
        };
        var orientation = Json.String(panel.Options["orientation"]) ?? "auto";
        var vertical = orientation == "vertical" || (orientation == "auto" && panel.GridPos.H * 38 > panel.GridPos.W * 70);
        return new StatView(
            items.Select(i => new StatItemView(i.Title, i.Display.Formatted, i.Display.Color)).ToList(),
            Json.String(panel.Options["colorMode"]) ?? "value",
            showTitles,
            vertical);
    }

    private static PanelView Gauge(GrafanaPanel panel, List<DataFrame> frames, DisplayContext context, Func<string, string> interpolate)
    {
        var items = FieldDisplayValues.Get(frames, panel.Options["reduceOptions"] as JsonObject, panel.Overrides, context, interpolate);
        if (items.Count == 0) return new NoDataView();
        var field = items[0].Field;
        var range = field.State.Range ?? FieldReducers.MinMaxAndDelta(field);
        var min = range.Min ?? 0;
        var max = range.Max ?? 100;
        var bands = new List<GaugeBand>();
        var steps = field.Config.Thresholds?.Steps ?? new List<ThresholdStep>();
        for (var i = 0; i < steps.Count; i++)
        {
            var from = double.IsNegativeInfinity(steps[i].Value) ? min : steps[i].Value;
            var to = i + 1 < steps.Count ? steps[i + 1].Value : max;
            var fromPercent = Percent(from, min, max);
            var toPercent = Percent(to, min, max);
            if (toPercent > fromPercent)
            {
                bands.Add(new GaugeBand(fromPercent, toPercent, GrafanaColors.Resolve(steps[i].Color)));
            }
        }

        return new GaugeView(
            items.Select(i => new GaugeItemView(i.Title, i.Display.Formatted, i.Display.Color, Percent(i.Display.Numeric, min, max))).ToList(),
            bands,
            Json.Bool(panel.Options["showThresholdMarkers"]) ?? true,
            items.Count > 1);
    }

    private static PanelView BarGauge(GrafanaPanel panel, List<DataFrame> frames, DisplayContext context, Func<string, string> interpolate)
    {
        var items = FieldDisplayValues.Get(frames, panel.Options["reduceOptions"] as JsonObject, panel.Overrides, context, interpolate);
        if (items.Count == 0) return new NoDataView();
        var displayMode = Json.String(panel.Options["displayMode"]) ?? "gradient";
        var views = new List<BarGaugeItemView>();
        foreach (var item in items)
        {
            var range = item.Field.State.Range ?? FieldReducers.MinMaxAndDelta(item.Field);
            var min = range.Min ?? 0;
            var max = range.Max ?? 100;
            var percent = Percent(item.Display.Numeric, min, max);
            var gradient = displayMode == "gradient" ? ThresholdGradient(item.Field, min, max) : item.Display.Color;
            views.Add(new BarGaugeItemView(item.Title, item.Display.Formatted, item.Display.Color, percent, gradient));
        }

        return new BarGaugeView(views, Json.Bool(panel.Options["showUnfilled"]) ?? true, displayMode);
    }

    private static string ThresholdGradient(DataField field, double min, double max)
    {
        var steps = field.Config.Thresholds?.Steps ?? new List<ThresholdStep>();
        if (steps.Count == 0) return GrafanaColors.Fallback;
        var stops = new List<string>();
        foreach (var step in steps)
        {
            var at = double.IsNegativeInfinity(step.Value) ? 0 : Percent(step.Value, min, max) * 100;
            stops.Add($"{GrafanaColors.Resolve(step.Color)} {at.ToString("0.##", CultureInfo.InvariantCulture)}%");
        }

        return stops.Count == 1 ? $"linear-gradient(90deg, {stops[0]}, {stops[0]})" : $"linear-gradient(90deg, {string.Join(", ", stops)})";
    }

    private static double Percent(double value, double min, double max)
    {
        if (double.IsNaN(value) || max <= min) return 0;
        return Math.Clamp((value - min) / (max - min), 0, 1);
    }

    // ---------------------------------------------------------------- table

    private static PanelView Table(GrafanaPanel panel, List<DataFrame> frames, DisplayContext context)
    {
        // Grafana 12.4 tables have no footer from the legacy options.footer: it is only migrated for panels saved with
        // an older Grafana (DashboardDefinitionProvider flags those), so a 12.4 panel shows none.
        var frame = frames.First(f => f.Fields.Count > 0);
        var fields = frame.Fields.Where(f => f.Config.GetBool("custom.hidden") != true).ToList();
        var columns = fields
            .Select(field =>
            {
                var cellType = field.Config.GetString("custom.cellOptions.type") ?? "auto";
                return new TableColumnView(FieldDisplayNames.Get(field, frame, frames), TextAlign(field, cellType), cellType);
            })
            .ToList();

        int? sortColumn = null;
        var sortDescending = false;
        if (panel.Options["sortBy"] is JsonArray sortBy && sortBy.FirstOrDefault() is JsonObject sort)
        {
            var name = Json.String(sort["displayName"]);
            var index = columns.FindIndex(c => c.Header == name);
            if (index >= 0)
            {
                sortColumn = index;
                sortDescending = Json.Bool(sort["desc"]) ?? false;
            }
        }

        TableCellView Cell(int row, int column)
        {
            var field = fields[column];
            var value = field.Values[row];
            var display = DisplayProcessor.Display(field, value, context);
            var text = value is null ? string.Empty : display.Formatted;
            // Grafana 12.4 colours only color-text and color-background cells; any other type, including the legacy
            // "color-background-solid" written into cellOptions, renders as a plain cell.
            return columns[column].CellType switch
            {
                "color-text" => new TableCellView(text, display.Color, null, null),
                "color-background" when value is not null =>
                    new TableCellView(text, null, field.Config.GetString("custom.cellOptions.mode") != "basic"
                        ? $"linear-gradient(120deg, color-mix(in srgb, {display.Color} 72%, white), {display.Color})"
                        : display.Color, ContrastText(display.Color)),
                _ => new TableCellView(text, null, null, null),
            };
        }

        IComparable? SortKey(int row, int column)
        {
            return fields[column].Values[row] switch
            {
                double d => d,
                DateTime t => t,
                bool b => b,
                string s => s,
                null => null,
                var other => other.ToString(),
            };
        }

        return new TableView(columns, frame.Length, sortColumn, sortDescending, Json.String(panel.Options["cellHeight"]) ?? "sm", Cell, SortKey);
    }

    /// <summary>TableNG getAlignment: custom.align when set, otherwise numbers in plain or coloured text cells go right.</summary>
    private static string TextAlign(DataField field, string cellType) =>
        field.Config.GetString("custom.align") is { } align and not "auto"
            ? align
            : field.Type == DataFieldType.Number && cellType is "auto" or "color-text" or "color-background" ? "right" : "left";

    /// <summary>Readable text color on a colored cell (Grafana's getTextColorForAlphaBackground).</summary>
    public static string ContrastText(string color)
    {
        var (r, g, b) = Rgb(color);
        var luminance = (0.299 * r + 0.587 * g + 0.114 * b) / 255;
        return luminance > 0.55 ? "rgb(36, 41, 46)" : "#ffffff";
    }

    private static (double R, double G, double B) Rgb(string color)
    {
        if (color.StartsWith('#') && color.Length >= 7)
        {
            return (Convert.ToInt32(color.Substring(1, 2), 16), Convert.ToInt32(color.Substring(3, 2), 16), Convert.ToInt32(color.Substring(5, 2), 16));
        }

        var numbers = System.Text.RegularExpressions.Regex.Matches(color, @"[\d.]+").Select(m => double.Parse(m.Value, CultureInfo.InvariantCulture)).ToArray();
        return numbers.Length >= 3 ? (numbers[0], numbers[1], numbers[2]) : (128, 128, 128);
    }

    // ---------------------------------------------------------------- time series

    private static PanelView TimeSeries(GrafanaPanel panel, List<DataFrame> frames, DashboardTimeRange range, DisplayContext context)
    {
        var useUtc = Json.Strings(panel.Options["timezone"]).Contains("utc");
        var axes = new List<(string Key, JsonObject Axis)>();
        var hasLeft = false;
        var rightAxes = 0;
        var series = new JsonArray();
        var legendNames = new JsonArray();
        var legendItems = new List<LegendItemView>();
        var legendOptions = panel.Options["legend"] as JsonObject;
        var legendCalcs = Json.Strings(legendOptions?["calcs"]).ToList();
        var usedNames = new HashSet<string>();
        var deselected = new JsonObject();

        foreach (var frame in frames)
        {
            var timeField = frame.Fields.FirstOrDefault(f => f.Type == DataFieldType.Time);
            if (timeField is null) continue;
            foreach (var field in frame.Fields)
            {
                if (field.Type != DataFieldType.Number) continue;
                var hiddenFromViz = field.Config.GetBool("custom.hideFrom.viz") == true;
                var name = Unique(FieldDisplayNames.Get(field, frame, frames), usedNames);
                var color = DisplayProcessor.SeriesColor(field);
                var axisKey = ScaleKey(field);
                var axisIndex = axes.FindIndex(a => a.Key == axisKey);
                if (axisIndex < 0)
                {
                    var placement = field.Config.GetString("custom.axisPlacement") ?? "auto";
                    if (placement == "auto") placement = hasLeft ? "right" : "left";
                    if (placement == "left") hasLeft = true;
                    var axis = ValueAxis(field, placement, axes.Count == 0);
                    if (placement == "right")
                    {
                        axis["offset"] = rightAxes * 72;
                        rightAxes++;
                    }

                    axes.Add((axisKey, axis));
                    axisIndex = axes.Count - 1;
                }

                series.Add(TimeSeriesSeries(field, timeField, name, color, axisIndex));
                if (hiddenFromViz) deselected[name] = false;
                if (field.Config.GetBool("custom.hideFrom.legend") != true)
                {
                    legendNames.Add(name);
                    legendItems.Add(new LegendItemView(name, color, LegendValues(field, legendCalcs, context), hiddenFromViz));
                }
            }
        }

        if (series.Count == 0) return new NoDataView();

        var tooltipOptions = panel.Options["tooltip"] as JsonObject;
        var tooltipMode = Json.String(tooltipOptions?["mode"]) ?? "single";
        var option = new JsonObject
        {
            ["animation"] = false,
            ["useUTC"] = useUtc,
            ["grid"] = new JsonObject { ["left"] = 8, ["right"] = 8, ["top"] = 24, ["bottom"] = 8, ["outerBoundsMode"] = "same", ["outerBoundsContain"] = "all" },
            ["tooltip"] = new JsonObject
            {
                ["show"] = tooltipMode != "hidden" && tooltipMode != "none",
                ["trigger"] = "axis",
                ["confine"] = true,
                ["order"] = TooltipOrder(Json.String(tooltipOptions?["sort"])),
                ["axisPointer"] = new JsonObject { ["type"] = "line" },
            },
            ["legend"] = new JsonObject { ["show"] = false, ["data"] = legendNames, ["selected"] = deselected },
            ["xAxis"] = new JsonObject
            {
                ["type"] = "time",
                ["min"] = Ms(range.From),
                ["max"] = Ms(range.To),
                ["splitLine"] = new JsonObject { ["show"] = true, ["lineStyle"] = new JsonObject { ["opacity"] = 0.35 } },
                ["axisLabel"] = new JsonObject { ["hideOverlap"] = true, ["formatter"] = TimeAxisLabels(range) },
            },
            ["yAxis"] = new JsonArray(axes.Select(a => (JsonNode)a.Axis).ToArray()),
            ["series"] = series,
        };

        return new ChartView("timeseries", option.ToJsonString(), Legend(legendOptions, legendCalcs, legendItems));
    }

    /// <summary>
    /// Tick labels in Grafana's formats (uPlot formatTime with systemDateFormats): HH:mm within a day, MM/DD within a
    /// year (with the time for sub-day ticks), YYYY-MM beyond. One format per tick level, so no bare day numbers or
    /// month names in between.
    /// </summary>
    private static JsonObject TimeAxisLabels(DashboardTimeRange range)
    {
        var span = range.To - range.From;
        var (day, subDay) = span <= TimeSpan.FromDays(1) ? ("{HH}:{mm}", "{HH}:{mm}")
            : span < TimeSpan.FromDays(365) ? ("{MM}/{dd}", "{MM}/{dd} {HH}:{mm}")
            : ("{yyyy}-{MM}", "{yyyy}-{MM}");
        return new JsonObject
        {
            ["year"] = day,
            ["month"] = day,
            ["day"] = day,
            ["hour"] = subDay,
            ["minute"] = subDay,
            ["second"] = subDay,
            ["millisecond"] = subDay,
            ["none"] = subDay,
        };
    }

    private static string Unique(string name, HashSet<string> used)
    {
        var candidate = name;
        var n = 2;
        while (!used.Add(candidate))
        {
            candidate = $"{name} ({n++})";
        }

        return candidate;
    }

    /// <summary>Grafana's buildScaleKey: fields share a y axis when these properties match.</summary>
    private static string ScaleKey(DataField field)
    {
        var c = field.Config;
        string Part(double? v) => v?.ToString(CultureInfo.InvariantCulture) ?? "na";
        var distribution = c.GetString("custom.scaleDistribution.type") ?? "linear";
        if (distribution == "log") distribution += c.GetDouble("custom.scaleDistribution.log")?.ToString(CultureInfo.InvariantCulture);
        var label = c.GetString("custom.axisLabel");
        return string.Join("/", c.Unit ?? "__fixed", $"{Part(c.Min)}-{Part(c.Max)}",
            $"{Part(c.GetDouble("custom.axisSoftMin"))}-{Part(c.GetDouble("custom.axisSoftMax"))}",
            c.GetString("custom.axisPlacement") ?? "auto", distribution, string.IsNullOrEmpty(label) ? "na" : label, field.Type);
    }

    private static JsonObject ValueAxis(DataField field, string placement, bool showGrid)
    {
        var c = field.Config;
        var isLog = c.GetString("custom.scaleDistribution.type") == "log";
        var axis = new JsonObject
        {
            ["type"] = isLog ? "log" : "value",
            ["position"] = placement == "right" ? "right" : "left",
            ["show"] = placement != "hidden",
            ["scale"] = true,
            ["splitLine"] = new JsonObject { ["show"] = showGrid && c.GetBool("custom.axisGridShow") != false, ["lineStyle"] = new JsonObject { ["opacity"] = 0.35 } },
            ["axisLabel"] = new JsonObject { ["hideOverlap"] = true },
            ["__ng"] = new JsonObject
            {
                ["fmt"] = Fmt(field),
                ["softMin"] = c.GetDouble("custom.axisSoftMin"),
                ["softMax"] = c.GetDouble("custom.axisSoftMax"),
                ["centeredZero"] = c.GetBool("custom.axisCenteredZero") == true,
            },
        };
        if (isLog) axis["logBase"] = c.GetDouble("custom.scaleDistribution.log") ?? 2;
        if (c.Min is { } min) axis["min"] = min;
        if (c.Max is { } max) axis["max"] = max;
        if (c.GetString("custom.axisLabel") is { Length: > 0 } label)
        {
            axis["name"] = label;
            axis["nameLocation"] = "middle";
            axis["nameGap"] = 14;
        }

        return axis;
    }

    private static JsonObject Fmt(DataField field) => new()
    {
        ["unit"] = field.Config.Unit,
        ["decimals"] = field.Config.Decimals,
    };

    private static JsonObject TimeSeriesSeries(DataField field, DataField timeField, string name, string color, int axisIndex)
    {
        var c = field.Config;
        var drawStyle = c.GetString("custom.drawStyle") ?? "line";
        var lineWidth = c.GetDouble("custom.lineWidth") ?? 1;
        var fillOpacity = (c.GetDouble("custom.fillOpacity") ?? 0) / 100.0;
        var pointSize = c.GetDouble("custom.pointSize") ?? 5;
        var showPoints = c.GetString("custom.showPoints") ?? "auto";
        var interpolation = c.GetString("custom.lineInterpolation") ?? "linear";
        var spanNulls = c.Get("custom.spanNulls");
        var dash = c.Get("custom.lineStyle.dash") as JsonArray;
        var lineFill = c.GetString("custom.lineStyle.fill") ?? "solid";
        var stacking = c.GetString("custom.stacking.mode") ?? "none";

        var times = timeField.Values.Select(v => v is DateTime t ? Ms(t) : (double?)null).ToList();
        double shift = 0;
        if (drawStyle == "bars")
        {
            var alignment = c.GetDouble("custom.barAlignment") ?? 0;
            if (alignment != 0)
            {
                var deltas = times.Zip(times.Skip(1), (a, b) => a is { } x && b is { } y ? y - x : (double?)null).Where(d => d > 0).ToList();
                if (deltas.Count > 0) shift = alignment * deltas.Min()!.Value / 2;
            }
        }

        var data = new JsonArray();
        for (var i = 0; i < field.Values.Count; i++)
        {
            if (times[i] is not { } t) continue;
            var value = field.Values[i] is double d && !double.IsNaN(d) && !double.IsInfinity(d) ? d : (double?)null;
            data.Add(new JsonArray(t + shift, value));
        }

        var series = new JsonObject
        {
            ["name"] = name,
            ["yAxisIndex"] = axisIndex,
            ["data"] = data,
            ["color"] = color,
            ["emphasis"] = new JsonObject { ["focus"] = "none", ["disabled"] = true },
            ["__ng"] = new JsonObject { ["fmt"] = Fmt(field) },
        };

        if (stacking == "normal")
        {
            series["stack"] = c.GetString("custom.stacking.group") ?? "A";
        }

        if (drawStyle == "bars")
        {
            series["type"] = "bar";
            series["barGap"] = "-100%";
            series["barWidth"] = ((c.GetDouble("custom.barWidthFactor") ?? 0.6) * 100).ToString("0.#", CultureInfo.InvariantCulture) + "%";
            series["itemStyle"] = new JsonObject { ["color"] = color, ["opacity"] = fillOpacity > 0 ? fillOpacity : 1, ["borderColor"] = color, ["borderWidth"] = lineWidth > 0 ? 1 : 0 };
            if (data.Count > 2000) series["large"] = true;
            return series;
        }

        series["type"] = "line";
        series["symbolSize"] = pointSize;
        series["lineStyle"] = new JsonObject
        {
            ["width"] = drawStyle == "points" ? 0 : lineWidth,
            ["type"] = lineFill == "solid" || dash is null ? "solid" : dash.DeepClone(),
        };
        if (drawStyle == "points" || showPoints == "always")
        {
            series["showSymbol"] = true;
        }
        else if (showPoints == "never")
        {
            series["showSymbol"] = false;
        }
        else
        {
            series["showSymbol"] = false;
            ((JsonObject)series["__ng"]!)["autoPoints"] = true;
        }

        if (fillOpacity > 0)
        {
            series["areaStyle"] = new JsonObject { ["opacity"] = fillOpacity };
        }

        switch (interpolation)
        {
            case "smooth":
                series["smooth"] = true;
                break;
            case "stepBefore":
                series["step"] = "start";
                break;
            case "stepAfter":
                series["step"] = "end";
                break;
        }

        series["connectNulls"] = Json.Bool(spanNulls) == true || Json.Double(spanNulls) is > 0;
        return series;
    }

    private static string TooltipOrder(string? sort) => sort switch
    {
        "asc" => "valueAsc",
        "desc" => "valueDesc",
        _ => "seriesAsc",
    };

    private static IReadOnlyList<string> LegendValues(DataField field, List<string> calcs, DisplayContext context)
    {
        if (calcs.Count == 0) return Array.Empty<string>();
        var reduced = FieldReducers.Reduce(field, calcs);
        return calcs.Select(calc => reduced[calc] is null ? "-" : DisplayProcessor.Display(field, reduced[calc], context).Formatted).ToList();
    }

    private static LegendView? Legend(JsonObject? legend, List<string> calcs, List<LegendItemView> items)
    {
        if (legend is null || Json.Bool(legend["showLegend"]) == false || Json.String(legend["displayMode"]) == "hidden" || items.Count == 0)
        {
            return null;
        }

        return new LegendView(
            Json.String(legend["placement"]) ?? "bottom",
            Json.String(legend["displayMode"]) == "table",
            calcs.Select(c => FieldReducers.DisplayNames.TryGetValue(c, out var n) ? n : c).ToList(),
            items);
    }

    private static double Ms(DateTime utc) => (utc - DateTime.UnixEpoch).TotalMilliseconds;

    // ---------------------------------------------------------------- bar chart

    private static PanelView BarChart(GrafanaPanel panel, List<DataFrame> frames, DisplayContext context)
    {
        var frame = frames.FirstOrDefault(f => f.Fields.Count > 0 && f.Length > 0);
        if (frame is null) return new NoDataView();
        var xName = Json.String(panel.Options["xField"]);
        var xField = (xName is not null ? frame.Fields.FirstOrDefault(f => FieldDisplayNames.Get(f, frame, frames) == xName) : null)
                     ?? frame.Fields.FirstOrDefault(f => f.Type == DataFieldType.String)
                     ?? frame.Fields.FirstOrDefault(f => f.Type == DataFieldType.Time);
        if (xField is null) return new NoDataView("Bar charts require a string or time field");

        var categories = new JsonArray(xField.Values.Select(v => (JsonNode?)(xField.Type == DataFieldType.Time
            ? DisplayProcessor.Display(xField, v, context).Text
            : v?.ToString() ?? string.Empty)).ToArray());
        var horizontal = Json.String(panel.Options["orientation"]) == "horizontal";
        var stacking = Json.String(panel.Options["stacking"]) ?? "none";
        var showValue = Json.String(panel.Options["showValue"]) ?? "auto";
        var groupWidth = Json.Double(panel.Options["groupWidth"]) ?? 0.7;
        var barWidth = Json.Double(panel.Options["barWidth"]) ?? 0.97;
        var valueFields = frame.Fields.Where(f => !ReferenceEquals(f, xField) && f.Type == DataFieldType.Number).ToList();
        if (valueFields.Count == 0) return new NoDataView();

        var showLabels = showValue == "always" || (showValue == "auto" && categories.Count * valueFields.Count <= 24);
        var series = new JsonArray();
        var legendNames = new JsonArray();
        var legendItems = new List<LegendItemView>();
        var usedNames = new HashSet<string>();
        var deselected = new JsonObject();
        foreach (var field in valueFields)
        {
            var name = Unique(FieldDisplayNames.Get(field, frame, frames), usedNames);
            var hiddenFromViz = field.Config.GetBool("custom.hideFrom.viz") == true;
            if (hiddenFromViz) deselected[name] = false;
            var color = DisplayProcessor.SeriesColor(field);
            var opacity = (field.Config.GetDouble("custom.fillOpacity") ?? 80) / 100.0;
            var item = new JsonObject
            {
                ["name"] = name,
                ["type"] = "bar",
                ["data"] = new JsonArray(field.Values.Select(v => (JsonNode?)(v is double d && !double.IsNaN(d) ? d : null)).ToArray()),
                ["color"] = color,
                ["itemStyle"] = new JsonObject { ["color"] = color, ["opacity"] = opacity, ["borderColor"] = color, ["borderWidth"] = 1 },
                ["barCategoryGap"] = ((1 - groupWidth) * 100).ToString("0.#", CultureInfo.InvariantCulture) + "%",
                ["barGap"] = (valueFields.Count > 1 ? (1 - barWidth) * 100 : 0).ToString("0.#", CultureInfo.InvariantCulture) + "%",
                ["label"] = new JsonObject { ["show"] = showLabels, ["position"] = horizontal ? "right" : "top", ["fontSize"] = 10 },
                ["emphasis"] = new JsonObject { ["disabled"] = true },
                ["__ng"] = new JsonObject { ["fmt"] = Fmt(field), ["labelFmt"] = true },
            };
            if (stacking != "none") item["stack"] = "A";
            series.Add(item);
            if (field.Config.GetBool("custom.hideFrom.legend") != true)
            {
                legendNames.Add(name);
                legendItems.Add(new LegendItemView(name, color, Array.Empty<string>(), hiddenFromViz));
            }
        }

        var first = valueFields[0];
        var valueAxis = ValueAxis(first, "auto", true);
        valueAxis.Remove("position");
        if (first.Config.GetString("custom.thresholdsStyle.mode") is "line" or "dashed" && first.Config.Thresholds is { } thresholds)
        {
            var lines = new JsonArray();
            foreach (var step in thresholds.Steps.Where(s => !double.IsInfinity(s.Value)))
            {
                lines.Add(new JsonObject
                {
                    [horizontal ? "xAxis" : "yAxis"] = step.Value,
                    ["lineStyle"] = new JsonObject { ["color"] = GrafanaColors.Resolve(step.Color), ["type"] = "dashed", ["width"] = 1 },
                    ["label"] = new JsonObject { ["show"] = false },
                });
            }

            ((JsonObject)series[0]!)["markLine"] = new JsonObject { ["symbol"] = "none", ["silent"] = true, ["data"] = lines };
        }

        var categoryAxis = new JsonObject
        {
            ["type"] = "category",
            ["data"] = categories,
            ["inverse"] = horizontal,
            ["axisLabel"] = new JsonObject { ["hideOverlap"] = true, ["width"] = 260, ["overflow"] = "truncate" },
        };
        var option = new JsonObject
        {
            ["animation"] = false,
            ["grid"] = new JsonObject { ["left"] = 8, ["right"] = 24, ["top"] = 16, ["bottom"] = 8, ["outerBoundsMode"] = "same", ["outerBoundsContain"] = "all" },
            ["tooltip"] = new JsonObject { ["trigger"] = "axis", ["confine"] = true, ["axisPointer"] = new JsonObject { ["type"] = "shadow" } },
            ["legend"] = new JsonObject { ["show"] = false, ["data"] = legendNames, ["selected"] = deselected },
            ["xAxis"] = horizontal ? valueAxis : categoryAxis,
            ["yAxis"] = horizontal ? categoryAxis : valueAxis,
            ["series"] = series,
        };
        return new ChartView("barchart", option.ToJsonString(), Legend(panel.Options["legend"] as JsonObject, new List<string>(), legendItems));
    }

    // ---------------------------------------------------------------- pie chart

    private static PanelView PieChart(GrafanaPanel panel, List<DataFrame> frames, DisplayContext context, Func<string, string> interpolate)
    {
        var items = FieldDisplayValues.Get(frames, panel.Options["reduceOptions"] as JsonObject, panel.Overrides, context, interpolate)
            .Where(i => i.Field.Config.GetBool("custom.hideFrom.viz") != true && !double.IsNaN(i.Display.Numeric))
            .ToList();
        if (items.Count == 0) return new NoDataView();
        var sort = Json.String(panel.Options["sort"]) ?? "desc";
        items = sort switch
        {
            "desc" => items.OrderByDescending(i => i.Display.Numeric).ToList(),
            "asc" => items.OrderBy(i => i.Display.Numeric).ToList(),
            _ => items,
        };

        var total = items.Sum(i => i.Display.Numeric);
        var donut = Json.String(panel.Options["pieType"]) == "donut";
        var labels = Json.Strings(panel.Options["displayLabels"]).ToList();
        var data = new JsonArray();
        foreach (var item in items)
        {
            data.Add(new JsonObject
            {
                ["name"] = item.Title,
                ["value"] = item.Display.Numeric,
                ["itemStyle"] = new JsonObject { ["color"] = item.Display.Color },
                ["tip"] = item.Display.Formatted,
                ["pct"] = total != 0 ? ((item.Display.Numeric / total) * 100).ToString("0", CultureInfo.InvariantCulture) + "%" : "-",
            });
        }

        var option = new JsonObject
        {
            ["animation"] = false,
            ["tooltip"] = new JsonObject { ["trigger"] = "item", ["confine"] = true, ["__ng"] = new JsonObject { ["pieTip"] = true } },
            ["legend"] = new JsonObject { ["show"] = false },
            ["series"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "pie",
                    ["radius"] = donut ? new JsonArray("45%", "80%") : new JsonArray("0%", "80%"),
                    ["center"] = new JsonArray("50%", "52%"),
                    ["data"] = data,
                    ["label"] = new JsonObject { ["show"] = labels.Count > 0, ["__ng"] = new JsonObject { ["pieLabels"] = new JsonArray(labels.Select(l => (JsonNode?)l).ToArray()) } },
                    ["itemStyle"] = new JsonObject { ["borderColor"] = "#fff", ["borderWidth"] = 1 },
                    ["emphasis"] = new JsonObject { ["scale"] = false },
                },
            },
        };

        var legendOptions = panel.Options["legend"] as JsonObject;
        LegendView? legend = null;
        if (legendOptions is not null && Json.Bool(legendOptions["showLegend"]) != false && Json.String(legendOptions["displayMode"]) != "hidden")
        {
            // PieChartPanel getLegend: the value always comes before the percent, whatever the configured order.
            var configured = Json.Strings(legendOptions["values"]).ToHashSet();
            var values = new[] { "value", "percent" }.Where(configured.Contains).ToList();
            var decimals = items[0].Field.Config.Decimals ?? 0;
            var legendItems = items
                .Where(i => i.Field.Config.GetBool("custom.hideFrom.legend") != true)
                .Select(i => new LegendItemView(i.Title, i.Display.Color, values.Select(v => v switch
                {
                    // PieChartPanel: percentOfTotal.toFixed(field.decimals ?? 0) + '%'
                    "percent" => total != 0
                        ? (i.Display.Numeric / total * 100).ToString("F" + Math.Clamp(decimals, 0, 15), CultureInfo.InvariantCulture) + "%"
                        : "-",
                    _ => i.Display.Formatted,
                }).ToList()))
                .ToList();
            legend = new LegendView(
                Json.String(legendOptions["placement"]) ?? "right",
                Json.String(legendOptions["displayMode"]) == "table",
                values.Select(v => v == "percent" ? "Percent" : "Value").ToList(),
                legendItems,
                ShowHeader: false);
        }

        return new ChartView("piechart", option.ToJsonString(), legend);
    }

    // ---------------------------------------------------------------- XY chart

    private sealed record XySeries(string Name, DataField X, DataField Y, DataField? Size, DataFrame Frame, List<DataField> Rest);

    private static PanelView XyChart(GrafanaPanel panel, List<DataFrame> frames, DisplayContext context)
    {
        var config = (panel.Options["series"] as JsonArray)?.FirstOrDefault() as JsonObject ?? new JsonObject();
        var manual = Json.String(panel.Options["mapping"]) == "manual";
        var xMatcher = FieldMatchers.Create(config["x"]?["matcher"]) ?? FieldMatchers.Create("byType", JsonValue.Create("number"))!;
        var yMatcher = FieldMatchers.Create(config["y"]?["matcher"]) ?? FieldMatchers.Create("byType", JsonValue.Create("number"))!;
        var sizeMatcher = config["size"]?["matcher"] is { } sm ? FieldMatchers.Create(sm) : null;
        var colorMatcher = config["color"]?["matcher"] is { } cm ? FieldMatchers.Create(cm) : null;
        var fixedName = Json.String(config["name"]?["fixed"]);

        var all = new List<XySeries>();
        foreach (var frame in frames)
        {
            var numericOrTime = frame.Fields.Where(f => f.Type is DataFieldType.Number or DataFieldType.Time).ToList();
            var x = numericOrTime.FirstOrDefault(f => xMatcher(f, frame, frames));
            if (x is null) continue;
            var numeric = numericOrTime.Where(f => f.Type == DataFieldType.Number).ToList();
            var color = colorMatcher is null ? null : numeric.FirstOrDefault(f => colorMatcher(f, frame, frames));
            var size = sizeMatcher is null ? null : numeric.FirstOrDefault(f => sizeMatcher(f, frame, frames));
            var frameSeries = new List<XySeries>();
            foreach (var field in numeric)
            {
                if (ReferenceEquals(field, x)) continue;
                if (!manual && (ReferenceEquals(field, color) || ReferenceEquals(field, size))) continue;
                if (manual && frameSeries.Count > 0) continue;
                if (!yMatcher(field, frame, frames) || field.Config.GetBool("custom.hideFrom.viz") == true) continue;
                frameSeries.Add(new XySeries(fixedName ?? FieldDisplayNames.Get(field, frame, frames), x, field, size, frame, new List<DataField>()));
            }

            foreach (var s in frameSeries)
            {
                s.Rest.AddRange(frame.Fields.Where(f => frameSeries.All(o => !ReferenceEquals(o.X, f) && !ReferenceEquals(o.Y, f) && !ReferenceEquals(o.Size, f))));
            }

            all.AddRange(frameSeries);
        }

        if (all.Count == 0) return new NoDataView();
        var names = AutoNames(all.Select(s => s.Name).ToList());
        var paletteIndex = 0;
        // scatter.ts getGlobalRanges: one size range over every series' size field.
        var sizeValues = all.Where(s => s.Size is not null)
            .SelectMany(s => Enumerable.Range(0, s.Size!.Values.Count).Select(row => s.Size!.NumberAt(row)))
            .OfType<double>()
            .ToList();
        var sizeLo = sizeValues.Count > 0 ? sizeValues.Min() : double.PositiveInfinity;
        var sizeHi = sizeValues.Count > 0 ? sizeValues.Max() : double.NegativeInfinity;

        var series = new JsonArray();
        var legendItems = new List<LegendItemView>();
        for (var i = 0; i < all.Count; i++)
        {
            var s = all[i];
            var colorMode = s.Y.Config.ColorMode ?? "palette-classic";
            var color = colorMode == "fixed"
                ? GrafanaColors.Resolve(s.Y.Config.FixedColor)
                : GrafanaColors.PaletteColor(paletteIndex++);
            var show = s.Y.Config.GetString("custom.show") ?? "points";
            var fixedSize = s.Y.Config.GetDouble("custom.pointSize.fixed") ?? 5;
            var sizeMin = s.Size?.Config.GetDouble("custom.pointSize.min") ?? 5;
            var sizeMax = s.Size?.Config.GetDouble("custom.pointSize.max") ?? 100;
            var data = new JsonArray();
            for (var row = 0; row < s.Frame.Length; row++)
            {
                if (s.X.NumberAt(row) is not { } xv && s.X.Values[row] is not DateTime) continue;
                if (s.Y.NumberAt(row) is not { } yv || double.IsNaN(yv)) continue;
                var xValue = s.X.Values[row] is DateTime t ? Ms(t) : s.X.NumberAt(row)!.Value;
                var symbolSize = fixedSize;
                if (s.Size is not null)
                {
                    // Area scales with the value (quadratic). A null counts as 0, and a range of one value gives NaN,
                    // which Grafana's canvas does not draw; both as in Grafana.
                    var pct = ((s.Size.NumberAt(row) ?? 0) - sizeLo) / (sizeHi - sizeLo);
                    var diameter = Math.Sqrt(sizeMin * sizeMin + pct * (sizeMax * sizeMax - sizeMin * sizeMin));
                    symbolSize = double.IsFinite(diameter) ? diameter : 0;
                }

                data.Add(new JsonObject
                {
                    ["value"] = new JsonArray(xValue, yv),
                    ["symbolSize"] = Math.Round(symbolSize, 1),
                    ["tip"] = XyTooltip(names[i], s, row, context),
                });
            }

            var fillOpacity = (s.Y.Config.GetDouble("custom.fillOpacity") ?? 50) / 100.0;
            series.Add(new JsonObject
            {
                ["name"] = names[i],
                ["type"] = show == "points" ? "scatter" : "line",
                ["showSymbol"] = show != "lines",
                ["data"] = data,
                ["color"] = color,
                ["itemStyle"] = new JsonObject { ["color"] = color, ["opacity"] = fillOpacity, ["borderColor"] = color, ["borderWidth"] = s.Y.Config.GetDouble("custom.pointStrokeWidth") ?? 1 },
                ["emphasis"] = new JsonObject { ["focus"] = "series" },
            });
            legendItems.Add(new LegendItemView(names[i], color, Array.Empty<string>()));
        }

        var xAxis = XyAxis(all[0].X, all[0].Frame, frames);
        var yAxis = XyAxis(all[0].Y, all[0].Frame, frames, all.Select(s => s.Y.Name).Distinct().Count() == 1);
        var option = new JsonObject
        {
            ["animation"] = false,
            ["grid"] = new JsonObject { ["left"] = 16, ["right"] = 24, ["top"] = 24, ["bottom"] = 24, ["outerBoundsMode"] = "same", ["outerBoundsContain"] = "all" },
            ["tooltip"] = new JsonObject { ["trigger"] = "item", ["confine"] = true, ["__ng"] = new JsonObject { ["tipField"] = true } },
            ["legend"] = new JsonObject { ["show"] = false, ["data"] = new JsonArray(names.Select(n => (JsonNode?)n).ToArray()) },
            ["xAxis"] = xAxis,
            ["yAxis"] = yAxis,
            ["series"] = series,
        };
        return new ChartView("xychart", option.ToJsonString(), Legend(panel.Options["legend"] as JsonObject, new List<string>(), legendItems));
    }

    private static JsonObject XyAxis(DataField field, DataFrame frame, IReadOnlyList<DataFrame> frames, bool nameFromField = true)
    {
        var axis = new JsonObject
        {
            ["type"] = field.Config.GetString("custom.scaleDistribution.type") == "log" ? "log" : "value",
            ["scale"] = true,
            ["splitLine"] = new JsonObject { ["lineStyle"] = new JsonObject { ["opacity"] = 0.35 } },
            ["axisLabel"] = new JsonObject { ["hideOverlap"] = true },
            ["__ng"] = new JsonObject { ["fmt"] = Fmt(field) },
        };
        if (field.Config.Min is { } min) axis["min"] = min;
        if (field.Config.Max is { } max) axis["max"] = max;
        var label = field.Config.GetString("custom.axisLabel");
        if (string.IsNullOrEmpty(label) && nameFromField) label = field.Name;
        if (!string.IsNullOrEmpty(label))
        {
            axis["name"] = label;
            axis["nameLocation"] = "middle";
            axis["nameGap"] = 14;
        }

        return axis;
    }

    private static string XyTooltip(string seriesName, XySeries s, int row, DisplayContext context)
    {
        var lines = new List<string> { $"<b>{WebUtility.HtmlEncode(seriesName)}</b>" };
        void Add(DataField field)
        {
            var display = DisplayProcessor.Display(field, field.Values[row], context);
            lines.Add($"{WebUtility.HtmlEncode(field.Name)}: {WebUtility.HtmlEncode(display.Formatted)}");
        }

        Add(s.X);
        Add(s.Y);
        if (s.Size is not null) Add(s.Size);
        foreach (var field in s.Rest) Add(field);
        return string.Join("<br/>", lines);
    }

    /// <summary>XY chart autoNameSeries: strips tokens common to every series name (Grafana's quirks included).</summary>
    public static List<string> AutoNames(List<string> names)
    {
        var tokens = names.Select(n => System.Text.RegularExpressions.Regex.Split(n, @"\s+")).ToList();
        if (tokens.Count == 0) return names;
        var shortest = tokens[0];
        for (var i = 1; i < tokens.Count; i++)
        {
            if (tokens[i].Length < shortest.Length) shortest = tokens[i];
        }

        var prefix = int.MaxValue;
        var suffix = int.MaxValue;
        for (var i = 1; i < tokens.Count; i++)
        {
            var segs = tokens[i];
            if (ReferenceEquals(segs, shortest)) continue;
            var pre = 0;
            for (var j = 0; j < shortest.Length; j++)
            {
                if (j < segs.Length && segs[j] == shortest[j]) pre++;
                else break;
            }

            prefix = Math.Min(prefix, pre);
            var suf = 0;
            for (var j = shortest.Length - 1; j >= 0; j--)
            {
                if (j < segs.Length && segs[j] == shortest[j]) suf++;
                else break;
            }

            suffix = Math.Min(suffix, suf);
        }

        if (prefix == int.MaxValue && suffix == int.MaxValue) return names;
        return tokens.Select(t =>
        {
            var start = Math.Min(prefix, t.Length);
            var end = Math.Max(start, t.Length - suffix);
            return string.Join(' ', t[start..end]);
        }).ToList();
    }
}
