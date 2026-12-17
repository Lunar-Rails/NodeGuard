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

using System.Text.Json.Nodes;

namespace NodeGuard.Services.Dashboards;

/// <summary>Port of Grafana's field reducers (transformations/fieldReducer.ts) for the calcs in use.</summary>
public static class FieldReducers
{
    public static readonly IReadOnlySet<string> Supported = new HashSet<string>
    {
        "lastNotNull", "last", "firstNotNull", "first", "sum", "mean", "max", "min", "count", "range", "diff", "delta", "logmin", "allIsNull", "allIsZero", "nonNullCount",
    };

    public static readonly IReadOnlyDictionary<string, string> DisplayNames = new Dictionary<string, string>
    {
        ["lastNotNull"] = "Last *",
        ["last"] = "Last",
        ["firstNotNull"] = "First *",
        ["first"] = "First",
        ["sum"] = "Total",
        ["mean"] = "Mean",
        ["max"] = "Max",
        ["min"] = "Min",
        ["count"] = "Count",
        ["range"] = "Range",
        ["diff"] = "Difference",
        ["delta"] = "Delta",
        ["nonNullCount"] = "Count",
    };

    /// <summary>doStandardCalcs (nulls ignored, Grafana's default nullValueMode).</summary>
    public static Dictionary<string, object?> StandardCalcs(DataField field)
    {
        double sum = 0, max = -double.MaxValue, min = double.MaxValue, logmin = double.MaxValue, delta = 0, step = double.MaxValue;
        object? first = null, last = null;
        double? lastNotNull = null, firstNotNull = null;
        var count = 0;
        var nonNullCount = 0;
        var allIsNull = true;
        var allIsZero = true;
        var previousDeltaUp = true;
        var isNumberField = field.Type is DataFieldType.Number or DataFieldType.Time;

        for (var i = 0; i < field.Values.Count; i++)
        {
            var raw = field.Values[i];
            if (i == 0) first = raw;
            last = raw;
            if (raw is null) continue;
            count++;
            double? current = raw switch
            {
                double d => d,
                DateTime t => (t - DateTime.UnixEpoch).TotalMilliseconds,
                bool b => b ? 1 : 0,
                _ => null,
            };
            if (current is not { } value || double.IsNaN(value))
            {
                if (raw is string s && s.Length > 0) allIsZero = false;
                continue;
            }

            var isFirst = firstNotNull is null;
            if (isFirst) firstNotNull = value;
            if (isNumberField)
            {
                sum += value;
                allIsNull = false;
                nonNullCount++;
                if (!isFirst)
                {
                    var s = value - lastNotNull!.Value;
                    if (step > s) step = s;
                    if (lastNotNull > value)
                    {
                        previousDeltaUp = false;
                    }
                    else
                    {
                        if (previousDeltaUp) delta += s;
                        previousDeltaUp = true;
                    }
                }

                if (value > max) max = value;
                if (value < min) min = value;
                if (value < logmin && value > 0) logmin = value;
            }

            if (value != 0) allIsZero = false;
            lastNotNull = value;
        }

        double? maxResult = max == -double.MaxValue ? null : max;
        double? minResult = min == double.MaxValue ? null : min;
        double? mean = nonNullCount > 0 ? sum / nonNullCount : null;
        if (allIsNull) allIsZero = false;

        return new Dictionary<string, object?>
        {
            ["sum"] = sum,
            ["max"] = maxResult,
            ["min"] = minResult,
            ["logmin"] = logmin == double.MaxValue ? null : logmin,
            ["mean"] = mean,
            ["first"] = first,
            ["last"] = last,
            ["firstNotNull"] = firstNotNull,
            ["lastNotNull"] = lastNotNull,
            ["count"] = (double)count,
            ["nonNullCount"] = (double)nonNullCount,
            ["allIsNull"] = allIsNull,
            ["allIsZero"] = allIsZero,
            ["range"] = maxResult is { } mx && minResult is { } mn ? mx - mn : null,
            ["diff"] = firstNotNull is { } f && lastNotNull is { } l ? l - f : null,
            ["delta"] = delta,
            ["step"] = step == double.MaxValue ? null : step,
        };
    }

    /// <summary>reduceField for the requested calcs. lastNotNull / last / first / firstNotNull use their dedicated reducers.</summary>
    public static Dictionary<string, object?> Reduce(DataField field, IEnumerable<string> calcs)
    {
        var standard = StandardCalcs(field);
        var result = new Dictionary<string, object?>();
        foreach (var calc in calcs)
        {
            result[calc] = calc switch
            {
                "lastNotNull" => LastNotNull(field),
                "firstNotNull" => FirstNotNull(field),
                "last" => field.Values.Count > 0 ? field.Values[^1] : null,
                "first" => field.Values.Count > 0 ? field.Values[0] : null,
                _ => standard.TryGetValue(calc, out var v) ? v : null,
            };
        }

        return result;
    }

    public static object? LastNotNull(DataField field)
    {
        for (var i = field.Values.Count - 1; i >= 0; i--)
        {
            var v = field.Values[i];
            if (v is not null && !(v is double d && double.IsNaN(d))) return v;
        }

        return null;
    }

    public static object? FirstNotNull(DataField field)
    {
        foreach (var v in field.Values)
        {
            if (v is not null && !(v is double d && double.IsNaN(d))) return v;
        }

        return null;
    }

    public static NumericRange MinMax(DataField field)
    {
        var calcs = StandardCalcs(field);
        return new NumericRange(calcs["min"] as double?, calcs["max"] as double?);
    }

    /// <summary>scale.ts getMinMaxAndDelta for fields without a precomputed range.</summary>
    public static NumericRange MinMaxAndDelta(DataField field)
    {
        if (field.Type != DataFieldType.Number) return new NumericRange(0, 100);
        var min = field.Config.Min;
        var max = field.Config.Max;
        if (min is null || max is null)
        {
            if (field.Values.Count > 0)
            {
                var stats = MinMax(field);
                min ??= stats.Min;
                max ??= stats.Max;
            }
            else
            {
                min = 0;
                max = 100;
            }
        }

        return new NumericRange(min, max);
    }
}

/// <summary>One value shown by a stat / gauge / bar gauge / pie (Grafana's FieldDisplay).</summary>
public sealed record FieldDisplayItem(string Title, DisplayValue Display, DataField Field, DataFrame Frame, int? RowIndex);

/// <summary>Port of Grafana's getFieldDisplayValues (field/fieldDisplay.ts).</summary>
public static class FieldDisplayValues
{
    public const int DefaultLimit = 25;

    public static List<FieldDisplayItem> Get(IReadOnlyList<DataFrame> frames, JsonObject? reduceOptions, JsonArray overrides,
        DisplayContext context, Func<string, string>? interpolate = null)
    {
        var calcs = Json.Strings(reduceOptions?["calcs"]).ToList();
        if (calcs.Count == 0) calcs.Add("last");
        var showAllValues = Json.Bool(reduceOptions?["values"]) ?? false;
        var limit = Json.Int(reduceOptions?["limit"]) is { } l and > 0 ? l : DefaultLimit;
        var fieldsPattern = Json.String(reduceOptions?["fields"]);
        var matcher = string.IsNullOrEmpty(fieldsPattern)
            ? FieldMatchers.Create("numeric", null)!
            : FieldMatchers.Create("byRegexp", JsonValue.Create(fieldsPattern))!;

        var values = new List<FieldDisplayItem>();
        foreach (var frame in frames)
        {
            foreach (var field in frame.Fields)
            {
                if (!matcher(field, frame, frames)) continue;
                var configured = field.Config.DisplayName;
                if (showAllValues)
                {
                    for (var row = 0; row < field.Values.Count; row++)
                    {
                        var display = DisplayProcessor.Display(WithSeriesIndex(field, values.Count), field.Values[row], context);
                        var rowName = SmartDisplayNameForRow(frame, field, row, context, interpolate);
                        var overrideColor = RowColorFromOverride(rowName, overrides);
                        values.Add(new FieldDisplayItem(rowName, overrideColor is null ? display : display with { Color = overrideColor }, field, frame, row));
                        if (values.Count >= limit) return values;
                    }
                }
                else
                {
                    var reduced = FieldReducers.Reduce(field, calcs);
                    foreach (var calc in calcs)
                    {
                        var display = DisplayProcessor.Display(field, reduced[calc], context);
                        var title = !string.IsNullOrEmpty(configured)
                            ? interpolate?.Invoke(configured!) ?? configured!
                            : FieldDisplayNames.Get(field, frame, frames);
                        values.Add(new FieldDisplayItem(title, display, field, frame, frame.Length == 1 ? 0 : null));
                    }
                }
            }
        }

        return values;
    }

    private static DataField WithSeriesIndex(DataField field, int index)
    {
        field.State.SeriesIndex = index;
        return field;
    }

    private static string SmartDisplayNameForRow(DataFrame frame, DataField field, int row, DisplayContext context, Func<string, string>? interpolate)
    {
        if (field.Config.DisplayName is { Length: > 0 } configured)
        {
            return interpolate?.Invoke(configured) ?? configured;
        }

        var parts = new List<string>();
        var otherNumeric = 0;
        foreach (var other in frame.Fields)
        {
            if (ReferenceEquals(other, field)) continue;
            if (other.Type == DataFieldType.String)
            {
                var value = other.Values[row] as string ?? string.Empty;
                var mapped = other.Config.Mappings is { Count: > 0 } ? DisplayProcessor.Display(other, value, context).Text : value;
                if (mapped.Length > 0) parts.Add(mapped);
            }
            else if (other.Type == DataFieldType.Number)
            {
                otherNumeric++;
            }
        }

        if (otherNumeric > 0 || parts.Count == 0)
        {
            parts.Add(FieldDisplayNames.Get(field, frame));
        }

        return string.Join(' ', parts);
    }

    private static string? RowColorFromOverride(string displayName, JsonArray overrides)
    {
        foreach (var rule in overrides.OfType<JsonObject>())
        {
            if (Json.String(rule["matcher"]?["id"]) != "byName" || Json.String(rule["matcher"]?["options"]) != displayName) continue;
            if (rule["properties"] is not JsonArray properties) continue;
            foreach (var property in properties.OfType<JsonObject>())
            {
                if (Json.String(property["id"]) == "color" && Json.String(property["value"]?["fixedColor"]) is { } fixedColor)
                {
                    return GrafanaColors.Resolve(fixedColor);
                }
            }
        }

        return null;
    }
}
