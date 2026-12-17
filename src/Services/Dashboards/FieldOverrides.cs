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
using System.Text.RegularExpressions;

namespace NodeGuard.Services.Dashboards;

/// <summary>Port of Grafana's getFieldDisplayName / calculateFieldDisplayName (field/fieldState.ts).</summary>
public static class FieldDisplayNames
{
    public const string TimeFieldName = "Time";
    public const string ValueFieldName = "Value";

    public static string Get(DataField field, DataFrame? frame, IReadOnlyList<DataFrame>? allFrames = null)
    {
        var multipleFrames = allFrames is { Count: > 1 };
        if (field.State.DisplayName is { Length: > 0 } existing && field.State.MultipleFrames == multipleFrames)
        {
            return existing;
        }

        var displayName = Calculate(field, frame, allFrames);
        field.State.DisplayName = displayName;
        field.State.MultipleFrames = multipleFrames;
        return displayName;
    }

    public static string Calculate(DataField field, DataFrame? frame, IReadOnlyList<DataFrame>? allFrames)
    {
        if (field.Config.DisplayName is { Length: > 0 } configured) return configured;
        if (frame is not null && field.Config.DisplayNameFromDS is { Length: > 0 } fromDs) return fromDs;
        if (field.Type == DataFieldType.Time && field.Labels is null)
        {
            return string.IsNullOrEmpty(field.Name) ? TimeFieldName : field.Name;
        }

        var parts = new List<string>();
        var frameNamesDiffer = false;
        if (allFrames is { Count: > 1 })
        {
            for (var i = 1; i < allFrames.Count; i++)
            {
                if (allFrames[i].Name != allFrames[i - 1].Name)
                {
                    frameNamesDiffer = true;
                    break;
                }
            }
        }

        var frameNameAdded = false;
        var labelsAdded = false;
        if (frameNamesDiffer && !string.IsNullOrEmpty(frame?.Name))
        {
            parts.Add(frame!.Name!);
            frameNameAdded = true;
        }

        if (!string.IsNullOrEmpty(field.Name) && field.Name != ValueFieldName)
        {
            parts.Add(field.Name);
        }

        if (field.Labels is not null && frame is not null)
        {
            var singleLabelName = SingleLabelName(allFrames ?? new[] { frame });
            if (singleLabelName is null)
            {
                var all = FormatLabels(field.Labels);
                if (all.Length > 0)
                {
                    parts.Add(all);
                    labelsAdded = true;
                }
            }
            else if (field.Labels.TryGetValue(singleLabelName, out var labelValue) && labelValue.Length > 0)
            {
                parts.Add(labelValue);
                labelsAdded = true;
            }
        }

        if (frame is not null && !frameNameAdded && !labelsAdded && field.Name == ValueFieldName && !string.IsNullOrEmpty(frame.Name))
        {
            parts.Add(frame.Name!);
        }

        string displayName;
        if (parts.Count > 0)
        {
            displayName = string.Join(' ', parts);
        }
        else if (!string.IsNullOrEmpty(field.Name))
        {
            displayName = field.Name;
        }
        else
        {
            displayName = ValueFieldName;
        }

        if (displayName == field.Name)
        {
            displayName = UniqueFieldName(field, frame);
        }

        return displayName;
    }

    public static string FormatLabels(IReadOnlyDictionary<string, string> labels)
    {
        if (labels.Count == 0) return string.Empty;
        var keys = labels.Keys.OrderBy(k => k, StringComparer.Ordinal);
        return "{" + string.Join(", ", keys.Select(k => $"{k}=\"{labels[k]}\"")) + "}";
    }

    private static string UniqueFieldName(DataField field, DataFrame? frame)
    {
        var dupeCount = 0;
        var foundSelf = false;
        if (frame is not null)
        {
            foreach (var other in frame.Fields)
            {
                if (ReferenceEquals(field, other))
                {
                    foundSelf = true;
                    if (dupeCount > 0)
                    {
                        dupeCount++;
                        break;
                    }
                }
                else if (field.Name == other.Name)
                {
                    dupeCount++;
                    if (foundSelf) break;
                }
            }
        }

        return dupeCount > 0 ? $"{field.Name} {dupeCount}" : field.Name;
    }

    private static string? SingleLabelName(IEnumerable<DataFrame> frames)
    {
        string? single = null;
        foreach (var frame in frames)
        {
            foreach (var field in frame.Fields)
            {
                if (field.Labels is null) continue;
                foreach (var key in field.Labels.Keys)
                {
                    if (single is null)
                    {
                        single = key;
                    }
                    else if (key != single)
                    {
                        return null;
                    }
                }
            }
        }

        return single;
    }

    /// <summary>Grafana's getFrameDisplayName.</summary>
    public static string FrameDisplayName(DataFrame frame, int? index = null)
    {
        if (!string.IsNullOrEmpty(frame.Name)) return frame.Name!;
        var valueNames = new List<string>();
        foreach (var field in frame.Fields)
        {
            if (field.Type == DataFieldType.Time) continue;
            if (valueNames.Count > 1) break;
            valueNames.Add(Get(field, frame));
        }

        if (valueNames.Count == 1) return valueNames[0];
        if (index is null && frame.Fields.Count > 0)
        {
            return string.Join(", ", frame.Fields.Where(f => f.Type != DataFieldType.Time).Select(f => Get(f, frame)));
        }

        return frame.RefId is { Length: > 0 } refId ? $"Series ({refId})" : $"Series ({index})";
    }
}

/// <summary>Grafana field matchers used by the dashboard (byName, byNames, byRegexp, byType, numeric).</summary>
public static class FieldMatchers
{
    public delegate bool FieldMatcher(DataField field, DataFrame frame, IReadOnlyList<DataFrame> allFrames);

    public static readonly IReadOnlySet<string> SupportedIds = new HashSet<string> { "byName", "byNames", "byRegexp", "byType", "numeric" };

    public static FieldMatcher? Create(JsonNode? matcher)
    {
        var id = Json.String(matcher?["id"]);
        var options = matcher?["options"];
        return Create(id, options);
    }

    public static FieldMatcher? Create(string? id, JsonNode? options)
    {
        switch (id)
        {
            case "byName":
                {
                    var name = Json.String(options) ?? string.Empty;
                    return (field, frame, all) => name == field.Name || name == FieldDisplayNames.Get(field, frame, all);
                }
            case "byNames":
                {
                    var names = new HashSet<string>(Json.Strings(options?["names"]));
                    var exclude = Json.String(options?["mode"]) == "exclude";
                    return (field, frame, all) =>
                    {
                        var match = names.Contains(field.Name) || names.Contains(FieldDisplayNames.Get(field, frame, all));
                        return exclude ? !match : match;
                    };
                }
            case "byRegexp":
                {
                    var regex = ToJsRegex(Json.String(options));
                    return (field, frame, all) => regex is not null && regex.IsMatch(FieldDisplayNames.Get(field, frame, all));
                }
            case "byType":
                {
                    var type = Json.String(options);
                    return (field, _, _) => type switch
                    {
                        "number" => field.Type == DataFieldType.Number,
                        "string" => field.Type == DataFieldType.String,
                        "time" => field.Type == DataFieldType.Time,
                        "boolean" => field.Type == DataFieldType.Boolean,
                        _ => false,
                    };
                }
            case "numeric":
                return (field, _, _) => field.Type == DataFieldType.Number;
            default:
                return null;
        }
    }

    /// <summary>Grafana's stringToJsRegex: "/pattern/flags" or an anchored ^pattern$.</summary>
    public static Regex? ToJsRegex(string? pattern)
    {
        if (string.IsNullOrEmpty(pattern)) return null;
        try
        {
            if (!pattern.StartsWith('/'))
            {
                return new Regex("^" + pattern + "$");
            }

            var match = Regex.Match(pattern, "^/(.*?)/(g?i?m?y?s?)$");
            if (!match.Success) return null;
            var flags = match.Groups[2].Value;
            var options = RegexOptions.None;
            if (flags.Contains('i')) options |= RegexOptions.IgnoreCase;
            if (flags.Contains('m')) options |= RegexOptions.Multiline;
            if (flags.Contains('s')) options |= RegexOptions.Singleline;
            return new Regex(match.Groups[1].Value, options);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }
}

/// <summary>Port of Grafana's applyFieldOverrides (field/fieldOverrides.ts) for one panel.</summary>
public static class FieldOverrides
{
    /// <summary>Field config properties Grafana treats as panel-wide standard options.</summary>
    private static readonly string[] StandardProperties =
    {
        "unit", "decimals", "min", "max", "displayName", "noValue", "color", "thresholds", "mappings", "links", "fieldMinMax", "filterable", "writeable",
    };

    public static List<DataFrame> Apply(IReadOnlyList<DataFrame> frames, JsonObject defaults, JsonArray overrides, string panelType)
    {
        var effectiveDefaults = (JsonObject)defaults.DeepClone();
        ApplyRegistryDefaults(effectiveDefaults, panelType);

        var rules = new List<(FieldMatchers.FieldMatcher Matcher, JsonArray Properties)>();
        foreach (var rule in overrides.OfType<JsonObject>())
        {
            var matcher = FieldMatchers.Create(rule["matcher"]);
            if (matcher is not null && rule["properties"] is JsonArray props)
            {
                rules.Add((matcher, props));
            }
        }

        var seriesIndex = 0;
        NumericRange? globalRange = null;
        var result = new List<DataFrame>();
        foreach (var original in frames)
        {
            var frame = new DataFrame(original.Name, original.Fields.Select(f => f.Clone()).ToList())
            {
                RefId = original.RefId,
                Meta = original.Meta.Clone(),
            };
            result.Add(frame);
        }

        foreach (var frame in result)
        {
            foreach (var field in frame.Fields)
            {
                var config = field.Config;
                SetDefaults(config, effectiveDefaults);
                // The display name used by matchers is computed once (Grafana caches it on field.state).
                foreach (var (matcher, properties) in rules)
                {
                    if (!matcher(field, frame, result)) continue;
                    foreach (var property in properties.OfType<JsonObject>())
                    {
                        var id = Json.String(property["id"]);
                        if (string.IsNullOrEmpty(id)) continue;
                        var value = property["value"];
                        if (value is null)
                        {
                            RemovePath(config, id);
                        }
                        else
                        {
                            config.Set(id, value);
                        }
                    }
                }

                Validate(config);
                var (range, newGlobal) = CalculateRange(config, field, globalRange, result);
                globalRange = newGlobal;
                field.State.DisplayName = null;
                field.State.MultipleFrames = null;
                field.State.SeriesIndex = seriesIndex;
                field.State.Range = range;
                if (field.Type != DataFieldType.Time)
                {
                    seriesIndex++;
                }
            }
        }

        return result;
    }

    /// <summary>Standard option defaults Grafana fills into a panel's field config when it loads.</summary>
    private static void ApplyRegistryDefaults(JsonObject defaults, string panelType)
    {
        if (defaults["thresholds"] is null)
        {
            defaults["thresholds"] = JsonNode.Parse("""{"mode":"absolute","steps":[{"color":"green","value":null},{"color":"red","value":80}]}""");
        }

        if (defaults["color"] is null)
        {
            var mode = panelType is "timeseries" or "barchart" or "piechart" or "xychart" ? "palette-classic" : "thresholds";
            defaults["color"] = new JsonObject { ["mode"] = mode };
        }

        if (defaults["mappings"] is null)
        {
            defaults["mappings"] = new JsonArray();
        }
    }

    private static void SetDefaults(FieldConfig config, JsonObject defaults)
    {
        var raw = config.Raw;
        // Absolute thresholds without a base step inherit the default's base step.
        if (raw["thresholds"] is JsonObject thresholds && Json.String(thresholds["mode"]) == "absolute" &&
            thresholds["steps"] is JsonArray steps && steps.OfType<JsonObject>().All(s => s["value"] is not null) &&
            defaults["thresholds"]?["steps"] is JsonArray defaultSteps &&
            defaultSteps.OfType<JsonObject>().FirstOrDefault(s => s["value"] is null) is { } baseStep)
        {
            steps.Insert(0, baseStep.DeepClone());
        }

        foreach (var (key, value) in defaults)
        {
            if (key == "custom")
            {
                if (value is not JsonObject defaultCustom) continue;
                if (raw["custom"] is not JsonObject custom)
                {
                    custom = new JsonObject();
                    raw["custom"] = custom;
                }

                foreach (var (customKey, customValue) in defaultCustom)
                {
                    if (custom[customKey] is null && customValue is not null)
                    {
                        custom[customKey] = customValue.DeepClone();
                    }
                }

                continue;
            }

            if (raw[key] is null && value is not null && StandardProperties.Contains(key))
            {
                raw[key] = value.DeepClone();
            }
        }
    }

    private static void RemovePath(FieldConfig config, string path)
    {
        var parts = path.Split('.');
        JsonObject? current = config.Raw;
        for (var i = 0; i < parts.Length - 1 && current is not null; i++)
        {
            current = current[parts[i]] as JsonObject;
        }

        current?.Remove(parts[^1]);
    }

    private static void Validate(FieldConfig config)
    {
        var raw = config.Raw;
        if (raw["color"] is null)
        {
            if (raw["thresholds"] is not null)
            {
                raw["color"] = new JsonObject { ["mode"] = "thresholds" };
            }
        }
        else if (Json.String(raw["color"]?["mode"]) is null)
        {
            raw.Remove("color");
        }

        if (config.Min is { } min && config.Max is { } max && min > max)
        {
            raw["min"] = max;
            raw["max"] = min;
        }
    }

    private static (NumericRange? Range, NumericRange? Global) CalculateRange(FieldConfig config, DataField field, NumericRange? globalRange, IReadOnlyList<DataFrame> data)
    {
        if (config.Min is { } min && config.Max is { } max)
        {
            var range = new NumericRange(min, max);
            return (range, globalRange ?? range);
        }

        if (field.Type != DataFieldType.Number)
        {
            return (null, globalRange);
        }

        if (config.FieldMinMax)
        {
            var local = FieldReducers.MinMax(field);
            return (new NumericRange(config.Min ?? local.Min, config.Max ?? local.Max), globalRange);
        }

        var global = globalRange ?? FindNumericFieldMinMax(data);
        return (new NumericRange(config.Min ?? global.Min, config.Max ?? global.Max), global);
    }

    private static NumericRange FindNumericFieldMinMax(IReadOnlyList<DataFrame> data)
    {
        double? min = null;
        double? max = null;
        foreach (var frame in data)
        {
            foreach (var field in frame.Fields)
            {
                if (field.Type != DataFieldType.Number) continue;
                var stats = FieldReducers.MinMax(field);
                if (min is null || stats.Min < min) min = stats.Min;
                if (max is null || stats.Max > max) max = stats.Max;
            }
        }

        return new NumericRange(min, max);
    }
}
