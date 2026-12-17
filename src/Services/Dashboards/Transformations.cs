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
using System.Text.Json.Nodes;

namespace NodeGuard.Services.Dashboards;

/// <summary>
/// Port of the Grafana transformations the dashboard uses: calculateField (binary mode), organize,
/// groupingToMatrix and partitionByValues.
/// </summary>
public static class Transformations
{
    public static readonly IReadOnlySet<string> Supported = new HashSet<string> { "calculateField", "organize", "groupingToMatrix", "partitionByValues" };

    public static List<DataFrame> Apply(IReadOnlyList<GrafanaTransformation> transformations, List<DataFrame> frames)
    {
        foreach (var transformation in transformations)
        {
            if (transformation.Disabled) continue;
            frames = transformation.Id switch
            {
                "calculateField" => CalculateField(transformation.Options, frames),
                "organize" => Organize(transformation.Options, frames),
                "groupingToMatrix" => GroupingToMatrix(transformation.Options, frames),
                "partitionByValues" => PartitionByValues(transformation.Options, frames),
                _ => throw new DashboardQueryException($"Unsupported transformation '{transformation.Id}'"),
            };
        }

        return frames;
    }

    /// <summary>calculateField, binary operation mode with a fixed or field operand.</summary>
    public static List<DataFrame> CalculateField(JsonObject options, List<DataFrame> frames)
    {
        var mode = Json.String(options["mode"]) ?? "reduceRow";
        if (mode != "binary")
        {
            throw new DashboardQueryException($"Unsupported calculateField mode '{mode}'");
        }

        var binary = options["binary"] as JsonObject ?? new JsonObject();
        var fieldNames = frames.SelectMany(f => f.Fields.Select(x => x.Name)).ToList();
        var left = Operand(binary["left"], fieldNames);
        var right = Operand(binary["right"], fieldNames);
        var op = Json.String(binary["operator"]) ?? "+";
        var alias = Json.String(options["alias"]);
        var replaceFields = Json.Bool(options["replaceFields"]) ?? false;
        var name = !string.IsNullOrEmpty(alias) ? alias! : BinaryName(left, right, op);

        var output = new List<DataFrame>();
        foreach (var frame in frames)
        {
            var leftValues = Values(frame, left, frames);
            var rightValues = Values(frame, right, frames);
            if (leftValues is null || rightValues is null)
            {
                if (!replaceFields) output.Add(frame);
                continue;
            }

            var values = new List<object?>(leftValues.Count);
            for (var i = 0; i < leftValues.Count; i++)
            {
                values.Add(BinaryOperation(op, leftValues[i], rightValues[i]));
            }

            var field = new DataField(name, DataFieldType.Number, values);
            if (!string.IsNullOrEmpty(alias)) field.Config.Raw["displayName"] = alias;
            if (replaceFields)
            {
                var time = frame.Fields.FirstOrDefault(f => f.Type == DataFieldType.Time);
                frame.Fields = time is not null && Json.Bool(options["timeSeries"]) != false
                    ? new List<DataField> { time, field }
                    : new List<DataField> { field };
            }
            else
            {
                frame.Fields.Add(field);
            }

            output.Add(frame);
        }

        return output;
    }

    private sealed record BinaryOperand(string? FieldName, string? Fixed);

    private static BinaryOperand Operand(JsonNode? node, List<string> fieldNames)
    {
        if (node is JsonValue)
        {
            var text = Json.String(node) ?? string.Empty;
            if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out _) || fieldNames.Contains(text))
            {
                return new BinaryOperand(text, null);
            }

            return new BinaryOperand(null, text);
        }

        var matcherName = Json.String(node?["matcher"]?["options"]);
        var fixedValue = Json.String(node?["fixed"]);
        return Json.String(node?["matcher"]?["id"]) == "byName" ? new BinaryOperand(matcherName, null) : new BinaryOperand(null, fixedValue ?? matcherName);
    }

    private static string BinaryName(BinaryOperand left, BinaryOperand right, string op)
    {
        var l = left.FieldName ?? left.Fixed ?? string.Empty;
        var r = right.FieldName ?? right.Fixed ?? string.Empty;
        if (l.Contains('$') || r.Contains('$')) return string.Empty;
        return l.Length > 0 && r.Length > 0 ? $"{l} {op} {r}" : string.Empty;
    }

    private static List<object?>? Values(DataFrame frame, BinaryOperand operand, IReadOnlyList<DataFrame> allFrames)
    {
        if (operand.FieldName is { } name)
        {
            foreach (var field in frame.Fields)
            {
                if (name == FieldDisplayNames.Get(field, frame, allFrames))
                {
                    return field.Type == DataFieldType.Boolean
                        ? field.Values.Select(v => (object?)(v is true ? 1.0 : 0.0)).ToList()
                        : field.Values;
                }
            }
        }

        var text = operand.Fixed ?? operand.FieldName;
        if (text is not null && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var constant))
        {
            return Enumerable.Repeat((object?)constant, frame.Length).ToList();
        }

        return null;
    }

    /// <summary>JavaScript arithmetic on possibly-null operands (null coerces to 0).</summary>
    private static object? BinaryOperation(string op, object? left, object? right)
    {
        var a = ToJsNumber(left);
        var b = ToJsNumber(right);
        return op switch
        {
            "+" => a + b,
            "-" => a - b,
            "*" => a * b,
            "/" => a / b,
            "%" => a % b,
            "^" => Math.Pow(a, b),
            _ => throw new DashboardQueryException($"Unsupported binary operator '{op}'"),
        };
    }

    private static double ToJsNumber(object? value) => value switch
    {
        null => 0,
        double d => d,
        bool b => b ? 1 : 0,
        string s => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ? parsed : double.NaN,
        DateTime t => (t - DateTime.UnixEpoch).TotalMilliseconds,
        _ => double.NaN,
    };

    /// <summary>organize: exclude/include by name, reorder, rename.</summary>
    public static List<DataFrame> Organize(JsonObject options, List<DataFrame> frames)
    {
        var exclude = (options["excludeByName"] as JsonObject)?.Where(kv => Json.Bool(kv.Value) == true).Select(kv => kv.Key).ToHashSet() ?? new HashSet<string>();
        var include = (options["includeByName"] as JsonObject)?.Where(kv => Json.Bool(kv.Value) == true).Select(kv => kv.Key).ToHashSet() ?? new HashSet<string>();
        var index = (options["indexByName"] as JsonObject)?.ToDictionary(kv => kv.Key, kv => Json.Int(kv.Value) ?? int.MaxValue) ?? new Dictionary<string, int>();
        var rename = (options["renameByName"] as JsonObject)?.ToDictionary(kv => kv.Key, kv => Json.String(kv.Value) ?? string.Empty) ?? new Dictionary<string, string>();

        foreach (var frame in frames)
        {
            var fields = frame.Fields.Where(f =>
            {
                var name = FieldDisplayNames.Get(f, frame, frames);
                if (include.Count > 0 && !include.Contains(name) && !include.Contains(f.Name)) return false;
                return !exclude.Contains(name) && !exclude.Contains(f.Name);
            }).ToList();

            if (index.Count > 0)
            {
                fields = fields
                    .Select((f, i) => (f, i))
                    .OrderBy(x => index.TryGetValue(FieldDisplayNames.Get(x.f, frame, frames), out var order) ? order : int.MaxValue)
                    .ThenBy(x => x.i)
                    .Select(x => x.f)
                    .ToList();
            }

            foreach (var field in fields)
            {
                var name = FieldDisplayNames.Get(field, frame, frames);
                if (rename.TryGetValue(name, out var newName) && newName.Length > 0)
                {
                    field.Config.Raw["displayName"] = newName;
                    field.State.DisplayName = null;
                }
            }

            frame.Fields = fields;
        }

        return frames;
    }

    /// <summary>groupingToMatrix: pivot a single frame (rowField x columnField -> valueField).</summary>
    public static List<DataFrame> GroupingToMatrix(JsonObject options, List<DataFrame> frames)
    {
        if (frames.Count != 1) return frames;
        var columnName = Json.String(options["columnField"]) is { Length: > 0 } c ? c : "Time";
        var rowName = Json.String(options["rowField"]) is { Length: > 0 } r ? r : "Time";
        var valueName = Json.String(options["valueField"]) is { Length: > 0 } v ? v : "Value";
        var emptyValue = SpecialValue(Json.String(options["emptyValue"]) ?? "empty");

        var frame = frames[0];
        DataField? Find(string name) => frame.Fields.FirstOrDefault(f => f.Name == name || FieldDisplayNames.Get(f, frame, frames) == name);
        var columnField = Find(columnName);
        var rowField = Find(rowName);
        var valueField = Find(valueName);
        if (columnField is null || rowField is null || valueField is null) return frames;

        var columns = Distinct(columnField.Values);
        var rows = Distinct(rowField.Values);
        var matrix = new Dictionary<object, Dictionary<object, object?>>(new ValueKeyComparer());
        for (var i = 0; i < valueField.Values.Count; i++)
        {
            var column = columnField.Values[i] ?? NullKey.Instance;
            var row = rowField.Values[i] ?? NullKey.Instance;
            if (!matrix.TryGetValue(column, out var byRow))
            {
                byRow = new Dictionary<object, object?>(new ValueKeyComparer());
                matrix[column] = byRow;
            }

            byRow[row] = valueField.Values[i];
        }

        var fields = new List<DataField>
        {
            new($"{rowName}\\{columnName}", rowField.Type, rows.Select(x => x is NullKey ? null : x).ToList()) { Config = rowField.Config.Clone() },
        };

        foreach (var column in columns)
        {
            var values = new List<object?>(rows.Count);
            foreach (var row in rows)
            {
                values.Add(matrix[column].TryGetValue(row, out var value) && value is not null ? value : emptyValue);
            }

            var config = valueField.Config.Clone();
            config.Remove("displayName");
            fields.Add(new DataField(column is NullKey ? "null" : ValueText(column), valueField.Type, values) { Config = config });
        }

        return new List<DataFrame> { new(null, fields) };
    }

    private static object? SpecialValue(string specialValue) => specialValue switch
    {
        "false" => false,
        "true" => true,
        "null" => null,
        "zero" => 0.0,
        _ => string.Empty,
    };

    private sealed class NullKey
    {
        public static readonly NullKey Instance = new();
    }

    private sealed class ValueKeyComparer : IEqualityComparer<object>
    {
        public new bool Equals(object? x, object? y) => x is not null && x.Equals(y);

        public int GetHashCode(object obj) => obj.GetHashCode();
    }

    private static List<object> Distinct(List<object?> values)
    {
        var seen = new HashSet<object>(new ValueKeyComparer());
        var result = new List<object>();
        foreach (var value in values)
        {
            var key = value ?? NullKey.Instance;
            if (seen.Add(key)) result.Add(key);
        }

        return result;
    }

    private static string ValueText(object value) => value switch
    {
        double d => ValueFormatter.JsNumber(d),
        bool b => b ? "true" : "false",
        DateTime t => ((long)(t - DateTime.UnixEpoch).TotalMilliseconds).ToString(CultureInfo.InvariantCulture),
        _ => value.ToString() ?? string.Empty,
    };

    /// <summary>partitionByValues: split a frame by the values of key fields; labels carry the key (asLabels).</summary>
    public static List<DataFrame> PartitionByValues(JsonObject options, List<DataFrame> frames)
    {
        if (frames.Count == 0) return frames;
        var names = Json.Strings(options["fields"]).ToHashSet();
        var keepFields = Json.Bool(options["keepFields"]) ?? false;
        var asLabels = Json.Bool(options["naming"]?["asLabels"]) ?? true;
        var frame = frames[0];

        // Fields renamed through config use that name while partitioning (Grafana restores it afterwards).
        var restore = new Dictionary<DataField, string>();
        foreach (var field in frame.Fields)
        {
            var renameTo = field.Config.DisplayNameFromDS ?? field.Config.DisplayName;
            if (!string.IsNullOrEmpty(renameTo))
            {
                restore[field] = field.Name;
                field.Name = renameTo!;
                field.Config.Remove("displayName");
                field.Config.Remove("displayNameFromDS");
                field.State.DisplayName = null;
            }
        }

        var keyFields = frame.Fields.Where(f => names.Contains(f.Name) || names.Contains(FieldDisplayNames.Get(f, frame, frames))).ToList();
        if (keyFields.Count == 0) return new List<DataFrame> { frame };

        var groups = new List<(object?[] Key, List<int> Rows)>();
        var lookup = new Dictionary<string, int>();
        for (var row = 0; row < frame.Length; row++)
        {
            var key = keyFields.Select(f => f.Values[row]).ToArray();
            var keyText = string.Join("\u0001", key.Select(k => k is null ? "\u0000" : k.GetType().Name + ":" + ValueText(k)));
            if (!lookup.TryGetValue(keyText, out var groupIndex))
            {
                groupIndex = groups.Count;
                lookup[keyText] = groupIndex;
                groups.Add((key, new List<int>()));
            }

            groups[groupIndex].Rows.Add(row);
        }

        var keyNames = keyFields.Select(f => f.Name).ToHashSet();
        var output = new List<DataFrame>();
        foreach (var (key, rows) in groups)
        {
            var frameName = frame.Name;
            Dictionary<string, string>? labels = null;
            if (asLabels)
            {
                labels = new Dictionary<string, string>();
                for (var i = 0; i < keyFields.Count; i++)
                {
                    labels[keyFields[i].Name] = key[i] is null ? string.Empty : ValueText(key[i]!);
                }
            }
            else
            {
                frameName = string.Join(" ", key.Select(k => k is null ? string.Empty : ValueText(k)));
            }

            var fields = frame.Fields.Where(f => keepFields || !keyNames.Contains(f.Name)).Select(f =>
            {
                var copy = f.CloneEmpty();
                copy.Values = rows.Select(r => f.Values[r]).ToList();
                if (labels is not null)
                {
                    copy.Labels = new Dictionary<string, string>(f.Labels ?? new Dictionary<string, string>());
                    foreach (var (k, v) in labels) copy.Labels[k] = v;
                }

                return copy;
            }).ToList();

            output.Add(new DataFrame(frameName, fields) { RefId = $"{frame.RefId}-{frameName}", Meta = frame.Meta.Clone() });
        }

        // cacheFieldDisplayNames, then restore the original names with the computed display name.
        foreach (var partition in output)
        {
            foreach (var field in partition.Fields)
            {
                var displayName = FieldDisplayNames.Get(field, partition, output);
                var original = restore.FirstOrDefault(kv => kv.Key.Name == field.Name).Value;
                if (original is not null)
                {
                    field.Name = original;
                    field.Config.Raw["displayName"] = displayName;
                }

                field.State.DisplayName = null;
                field.State.MultipleFrames = null;
            }
        }

        return output;
    }
}
